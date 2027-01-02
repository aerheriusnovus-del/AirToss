//! Cross-platform audio source trait and external PCM ring buffer with closed-loop
//! drift-compensated resampling, 10-band stereo biquad EQ, soft limiter, TPDF dither,
//! and click-free underrun/recovery fades. Zero Windows dependencies.

use crate::rtp::FRAMES;
use anyhow::{Result, ensure};
use rubato::{FastFixedIn, PolynomialDegree, Resampler};
use serde::Serialize;
use serde_json::Value as Json;
use std::{
    collections::VecDeque,
    f64::consts::PI,
    sync::{Arc, Mutex},
};
#[cfg(not(windows))]
use std::{sync::OnceLock, time::Instant};

#[derive(Clone, Debug)]
pub struct LatencyCommandSnapshot {
    pub generation: u64,
    pub extra_ms: u32,
    pub profile: String,
    pub request_id: String,
}

pub struct LatencyMailbox {
    state: Mutex<LatencyCommandSnapshot>,
}

impl Default for LatencyMailbox {
    fn default() -> Self {
        Self::new(0, "balanced")
    }
}

impl LatencyMailbox {
    pub fn new(initial_extra_ms: u32, initial_profile: &str) -> Self {
        Self {
            state: Mutex::new(LatencyCommandSnapshot {
                generation: 0,
                extra_ms: initial_extra_ms.min(crate::latency::MAX_EXTRA_MS),
                profile: initial_profile.to_owned(),
                request_id: String::new(),
            }),
        }
    }

    pub fn post(&self, extra_ms: u32, profile: &str, request_id: &str) -> u64 {
        let mut state = self.state.lock().unwrap_or_else(|p| p.into_inner());
        state.generation = state.generation.saturating_add(1);
        state.extra_ms = extra_ms.min(crate::latency::MAX_EXTRA_MS);
        state.profile = profile.to_owned();
        state.request_id = request_id.to_owned();
        state.generation
    }

    pub fn current(&self) -> LatencyCommandSnapshot {
        self.state.lock().unwrap_or_else(|p| p.into_inner()).clone()
    }
}

#[derive(Clone, Debug, Serialize)]
pub struct LatencyStatusView {
    pub phase: String,
    pub algorithm: String,
    pub target_extra_ms: f64,
    pub applied_extra_ms: f64,
    pub error_ms: f64,
    pub eta_ms: f64,
    pub rate_ratio: f64,
    pub drift_ppm: f64,
    pub algorithm_delay_ms: f64,
    pub buffered_queue_ms: f64,
    pub receiver_latency_ms: f64,
    pub estimated_effective_latency_ms: f64,
    pub smooth_min_ms: f64,
    pub user_target_ms: f64,
    pub is_settled: bool,
    pub applied_generation: u64,
    pub request_id: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub failure_reason: Option<String>,
}

pub trait AudioSource: Send {
    fn ready(&self) -> Result<bool>;
    fn trim_to_target(&self);
    fn discard_stale(&self);
    fn set_receiver_latency_ms(&self, _ms: f64) {}
    fn set_prefill_extra_ms(&self, _ms: u32) {}
    fn latency_status(&self) -> Option<LatencyStatusView> { None }
    fn packet_into(&self, gain: f32, out: &mut [u8]) -> Result<Option<u64>>;
    fn packet_with_envelope(&self, gain: f32, from: f32, to: f32, out: &mut [u8]) -> Result<Option<u64>> {
        let marker = self.packet_into(gain, out)?;
        if from != 1.0 || to != 1.0 {
            let count = (out.len() / 4).max(1) as f32;
            for (i, frame) in out.chunks_exact_mut(4).enumerate() {
                let level = from + (to - from) * (i as f32 / count);
                for sample in frame.chunks_exact_mut(2) {
                    let value = i16::from_be_bytes([sample[0], sample[1]]);
                    sample.copy_from_slice(&((value as f32 * level).round() as i16).to_be_bytes());
                }
            }
        }
        Ok(marker)
    }
    fn metrics(&self) -> Json;
}

pub fn monotonic_ns() -> u64 {
    #[cfg(windows)]
    {
        crate::wasapi::qpc_ns()
    }
    #[cfg(not(windows))]
    {
        static ORIGIN: OnceLock<Instant> = OnceLock::new();
        let origin = ORIGIN.get_or_init(Instant::now);
        origin.elapsed().as_nanos().min(u64::MAX as u128) as u64
    }
}

const FADE_FRAMES: usize = 32;
const EQ_FREQS: [f64; 10] = [
    32.0, 64.0, 125.0, 250.0, 500.0, 1000.0, 2000.0, 4000.0, 8000.0, 16000.0,
];
const EQ_Q: f64 = 1.414_213_562_373_095_1;

#[derive(Clone, Copy)]
struct TpdfDither {
    state: u64,
}
impl TpdfDither {
    const fn new(seed: u64) -> Self {
        Self {
            state: if seed == 0 {
                0x9E37_79B9_7F4A_7C15
            } else {
                seed
            },
        }
    }
    #[inline(always)]
    fn next_unit(&mut self) -> f32 {
        let mut x = self.state;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.state = x;
        (x >> 40) as f32 / 16_777_216.0
    }
    #[inline(always)]
    fn next_lsb(&mut self) -> f32 {
        self.next_unit() - self.next_unit()
    }
}

#[inline(always)]
fn soft_limit(x: f32) -> f32 {
    if !x.is_finite() {
        return 0.0;
    }
    let ax = x.abs();
    if ax <= 0.98 {
        return x;
    }
    x.signum() * (0.98 + 0.02 * ((ax - 0.98) / 0.02).tanh())
}

pub fn downmix_to_stereo(ch: &[f32]) -> (f32, f32) {
    const SQRT_HALF: f32 = std::f32::consts::FRAC_1_SQRT_2;
    const LFE_WEIGHT: f32 = 0.35;
    match ch.len() {
        0 => (0.0, 0.0),
        1 => (ch[0], ch[0]),
        2 => (ch[0], ch[1]),
        3 => {
            let norm = 1.0 / (1.0 + SQRT_HALF);
            (
                (ch[0] + SQRT_HALF * ch[2]) * norm,
                (ch[1] + SQRT_HALF * ch[2]) * norm,
            )
        }
        4 => {
            let norm = 1.0 / (1.0 + SQRT_HALF);
            (
                (ch[0] + SQRT_HALF * ch[2]) * norm,
                (ch[1] + SQRT_HALF * ch[3]) * norm,
            )
        }
        5 => {
            let norm = 1.0 / (1.0 + 2.0 * SQRT_HALF);
            (
                (ch[0] + SQRT_HALF * (ch[2] + ch[3])) * norm,
                (ch[1] + SQRT_HALF * (ch[2] + ch[4])) * norm,
            )
        }
        6 => (
            (ch[0] + SQRT_HALF * ch[2] + LFE_WEIGHT * ch[3] + SQRT_HALF * ch[4]) * 0.5,
            (ch[1] + SQRT_HALF * ch[2] + LFE_WEIGHT * ch[3] + SQRT_HALF * ch[5]) * 0.5,
        ),
        7 => (
            (ch[0] + SQRT_HALF * ch[2] + LFE_WEIGHT * ch[3] + 0.5 * (ch[4] + ch[6])) * 0.5,
            (ch[1] + SQRT_HALF * ch[2] + LFE_WEIGHT * ch[3] + 0.5 * (ch[5] + ch[6])) * 0.5,
        ),
        _ => (
            (ch[0] + SQRT_HALF * ch[2] + LFE_WEIGHT * ch[3] + 0.5 * (ch[4] + ch[6])) * 0.5,
            (ch[1] + SQRT_HALF * ch[2] + LFE_WEIGHT * ch[3] + 0.5 * (ch[5] + ch[7])) * 0.5,
        ),
    }
}

#[derive(Clone, Copy)]
struct BiquadCoeffs {
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
}
impl BiquadCoeffs {
    fn identity() -> Self {
        Self {
            b0: 1.0,
            b1: 0.0,
            b2: 0.0,
            a1: 0.0,
            a2: 0.0,
        }
    }
    fn peaking(sample_rate: f64, freq: f64, q: f64, gain_db: f64) -> Self {
        if gain_db.abs() < 0.01 || freq >= sample_rate * 0.48 {
            return Self::identity();
        }
        let a = 10.0_f64.powf(gain_db / 40.0);
        let w0 = 2.0 * PI * freq / sample_rate;
        let alpha = w0.sin() / (2.0 * q);
        let cos_w0 = w0.cos();
        let b0 = 1.0 + alpha * a;
        let b1 = -2.0 * cos_w0;
        let b2 = 1.0 - alpha * a;
        let a0 = 1.0 + alpha / a;
        let a1 = -2.0 * cos_w0;
        let a2 = 1.0 - alpha / a;
        Self {
            b0: b0 / a0,
            b1: b1 / a0,
            b2: b2 / a0,
            a1: a1 / a0,
            a2: a2 / a0,
        }
    }
}

#[derive(Default, Clone, Copy)]
struct BiquadState {
    z1: f64,
    z2: f64,
}
impl BiquadState {
    #[inline]
    fn process(&mut self, x: f64, c: BiquadCoeffs) -> f64 {
        let y = c.b0 * x + self.z1;
        self.z1 = c.b1 * x - c.a1 * y + self.z2;
        self.z2 = c.b2 * x - c.a2 * y;
        if !y.is_finite() {
            self.z1 = 0.0;
            self.z2 = 0.0;
            return 0.0;
        }
        y
    }
}

struct StereoEq {
    sample_rate: u32,
    gains_db: [f32; 11],
    preamp: f64,
    bypass: bool,
    coeffs: [BiquadCoeffs; 10],
    left: [BiquadState; 10],
    right: [BiquadState; 10],
}
impl StereoEq {
    fn new(sample_rate: u32) -> Self {
        Self {
            sample_rate,
            gains_db: [0.0; 11],
            preamp: 1.0,
            bypass: true,
            coeffs: [BiquadCoeffs::identity(); 10],
            left: [BiquadState::default(); 10],
            right: [BiquadState::default(); 10],
        }
    }

    fn set_gains(&mut self, gains: &[f32; 11]) {
        let mut clamped = [0.0f32; 11];
        let mut all_flat = true;
        for (i, &g) in gains.iter().enumerate() {
            let v = if g.is_finite() {
                g.clamp(-12.0, 12.0)
            } else {
                0.0
            };
            clamped[i] = v;
            if v.abs() >= 0.01 {
                all_flat = false;
            }
        }
        self.gains_db = clamped;
        self.preamp = 10.0_f64.powf(f64::from(clamped[0]) / 20.0);
        for (i, &freq) in EQ_FREQS.iter().enumerate() {
            self.coeffs[i] =
                BiquadCoeffs::peaking(f64::from(self.sample_rate), freq, EQ_Q, f64::from(clamped[i + 1]));
        }
        if all_flat {
            self.left = [BiquadState::default(); 10];
            self.right = [BiquadState::default(); 10];
        }
        self.bypass = all_flat;
    }

    #[inline]
    fn process(&mut self, l: f32, r: f32) -> (f32, f32) {
        if self.bypass {
            return (l, r);
        }
        let mut sl = f64::from(l) * self.preamp;
        let mut sr = f64::from(r) * self.preamp;
        for i in 0..10 {
            if self.gains_db[i + 1].abs() < 0.01 {
                continue;
            }
            let c = self.coeffs[i];
            sl = self.left[i].process(sl, c);
            sr = self.right[i].process(sr, c);
        }
        (sl as f32, sr as f32)
    }
}

const RESAMPLER_MAX_RELATIVE: f64 = 1.05;
const PLL_MAX_REL_ADJUST: f64 = 0.02;
const PLL_INTEGRAL_LIMIT: f64 = 0.015;
const DEFAULT_TARGET_MS: f64 = 16.0;

struct InputResampler {
    in_rate: u32,
    out_rate: u32,
    chunk: usize,
    resampler: FastFixedIn<f32>,
    pending_l: Vec<f32>,
    pending_r: Vec<f32>,
    pending_ts: Vec<u64>,
    skip_initial: usize,
    applied_rel: f64,
    ch_l: Vec<f32>,
    ch_r: Vec<f32>,
    out_l: Vec<f32>,
    out_r: Vec<f32>,
}
impl InputResampler {
    fn new(in_rate: u32, out_rate: u32) -> Result<Self> {
        let chunk = (in_rate as usize / 200).clamp(192, 1024);
        let ratio = f64::from(out_rate) / f64::from(in_rate);
        let resampler = FastFixedIn::<f32>::new(
            ratio,
            RESAMPLER_MAX_RELATIVE,
            PolynomialDegree::Linear,
            chunk,
            2,
        )
        .map_err(|e| anyhow::anyhow!("external resampler init failed: {e}"))?;
        let skip_initial = resampler.output_delay();
        Ok(Self {
            in_rate,
            out_rate,
            chunk,
            resampler,
            pending_l: Vec::with_capacity(chunk * 2),
            pending_r: Vec::with_capacity(chunk * 2),
            pending_ts: Vec::with_capacity(chunk * 2),
            skip_initial,
            applied_rel: 1.0,
            ch_l: vec![0.0; chunk],
            ch_r: vec![0.0; chunk],
            out_l: vec![0.0; chunk * 2 + 64],
            out_r: vec![0.0; chunk * 2 + 64],
        })
    }

    fn set_relative_ratio(&mut self, rel: f64) -> Result<()> {
        if (rel - self.applied_rel).abs() < 1e-6 {
            return Ok(());
        }
        self.resampler.set_resample_ratio_relative(rel, true)?;
        self.applied_rel = rel;
        Ok(())
    }

    fn process(
        &mut self,
        input: &[(f32, f32)],
        batch_now_ns: u64,
        emit: &mut impl FnMut(f32, f32, u64),
    ) -> Result<usize> {
        let n = input.len();
        let rate = u64::from(self.in_rate.max(1));
        for (i, &(l, r)) in input.iter().enumerate() {
            self.pending_l.push(l);
            self.pending_r.push(r);
            let back_ns = (n - 1 - i) as u64 * 1_000_000_000u64 / rate;
            self.pending_ts.push(batch_now_ns.saturating_sub(back_ns));
        }
        let mut consumed = 0usize;
        while self.pending_l.len() - consumed >= self.chunk {
            let start = consumed;
            self.ch_l.copy_from_slice(&self.pending_l[start..start + self.chunk]);
            self.ch_r.copy_from_slice(&self.pending_r[start..start + self.chunk]);
            let t0 = self.pending_ts[start];
            let t1 = self.pending_ts[start + self.chunk - 1];
            let block = [&self.ch_l[..self.chunk], &self.ch_r[..self.chunk]];
            let mut wave_out = [&mut self.out_l[..], &mut self.out_r[..]];
            let (_, out_len) =
                self.resampler.process_into_buffer(&block, &mut wave_out, None)?;
            let skip = self.skip_initial.min(out_len);
            self.skip_initial -= skip;
            let m = out_len - skip;
            let span_ns = t1.saturating_sub(t0);
            for j in 0..m {
                let ts = t0 + (span_ns as u128 * j as u128 / m.max(1) as u128) as u64;
                emit(self.out_l[skip + j], self.out_r[skip + j], ts);
            }
            consumed += self.chunk;
        }
        if consumed > 0 {
            self.pending_l.drain(..consumed);
            self.pending_r.drain(..consumed);
            self.pending_ts.drain(..consumed);
        }
        Ok(consumed)
    }
}

#[derive(Clone, Copy)]
struct PcmFrame {
    left: f32,
    right: f32,
    ts_ns: u64,
}

#[derive(Default, Clone, Serialize)]
pub struct ExternalMetrics {
    pub dropped_frames: u64,
    pub underrun_packets: u64,
    pub real_underruns: u64,
    pub capture_frames: u64,
    pub max_queue_age_ms: f64,
    pub capture_to_send_p95_ms: Option<f64>,
    pub last_audio_qpc_ns: u64,
    pub input_rate: u32,
    pub queue_frames: usize,
    pub target_queue_ms: f64,
    pub buffered_queue_ms: f64,
    pub init_path: &'static str,
}

struct ExternalState {
    frames: VecDeque<PcmFrame>,
    capacity: usize,
    target: usize,
    base_target_ms: f64,
    max_target_ms: f64,
    adaptive_bonus_ms: f64,
    prefill_extra_frames: usize,
    pll_integral: f64,
    pll_error_ema: f64,
    last_underrun_ns: u64,
    last_pll_now_ns: u64,
    now_override_ns: Option<u64>,
    out_rate: u32,
    last_push_ns: u64,
    dither: TpdfDither,
    last_sample: (f32, f32),
    in_underrun: bool,
    fade_in_remaining: usize,
    eq: StereoEq,
    resampler: Option<InputResampler>,
    scratch_stereo: Vec<(f32, f32)>,
    metrics: ExternalMetrics,
    age_max_window_ms: f64,
    age_samples: u64,
    age_buckets: [u32; 201],
}

impl ExternalState {
    fn sync_target(&mut self) {
        let extra_ms = self.prefill_extra_frames as f64 * 1000.0 / f64::from(self.out_rate.max(1));
        let target_ms = (self.base_target_ms + self.adaptive_bonus_ms + extra_ms).min(self.max_target_ms + extra_ms);
        self.target = (target_ms * f64::from(self.out_rate.max(1)) / 1000.0)
            .round()
            .max(FRAMES as f64) as usize;
        self.metrics.target_queue_ms = self.target as f64 * 1000.0 / f64::from(self.out_rate.max(1));
    }

    fn set_base_target_ms(&mut self, target_ms: f64) {
        let base = if target_ms.is_finite() { target_ms } else { DEFAULT_TARGET_MS };
        self.base_target_ms = base.clamp(8.0, 32.0);
        self.max_target_ms = (self.base_target_ms + 16.0).clamp(self.base_target_ms, 40.0);
        self.sync_target();
    }

    fn update_pll(&mut self, now_ns: u64) {
        if self.last_pll_now_ns == 0 {
            self.last_pll_now_ns = now_ns;
            return;
        }
        let elapsed_ns = now_ns.saturating_sub(self.last_pll_now_ns);
        if elapsed_ns < 10_000_000 {
            return;
        }
        let dt = (elapsed_ns.min(200_000_000) as f64 / 1e9).max(0.002);
        let target_frames = self.target.max(1) as f64;
        let error = (self.frames.len() as f64 - target_frames) / target_frames;
        let alpha = 1.0 - (-dt / 0.1).exp();
        self.pll_error_ema += alpha * (error - self.pll_error_ema);
        self.pll_integral = (self.pll_integral + 0.25 * self.pll_error_ema * dt)
            .clamp(-PLL_INTEGRAL_LIMIT, PLL_INTEGRAL_LIMIT);
        let u = (self.pll_integral + 0.12 * self.pll_error_ema)
            .clamp(-PLL_MAX_REL_ADJUST, PLL_MAX_REL_ADJUST);
        let rel = 1.0 - u;
        if let Some(resampler) = self.resampler.as_mut() {
            let _ = resampler.set_relative_ratio(rel);
        }
        if self.adaptive_bonus_ms > 0.0
            && self.last_underrun_ns > 0
            && now_ns.saturating_sub(self.last_underrun_ns) > 10_000_000_000
        {
            self.adaptive_bonus_ms = (self.adaptive_bonus_ms - dt).max(0.0);
        }
        self.last_pll_now_ns = now_ns;
        self.sync_target();
    }

    #[inline(always)]
    fn record_age(&mut self, age_ms: f64) {
        let clamped = if age_ms.is_finite() && age_ms > 0.0 {
            age_ms
        } else {
            0.0
        };
        let idx = ((clamped * 2.0).floor() as usize).min(200);
        self.age_buckets[idx] = self.age_buckets[idx].saturating_add(1);
        self.age_samples = self.age_samples.saturating_add(1);
        if clamped > self.age_max_window_ms {
            self.age_max_window_ms = clamped;
        }
    }

    fn take_p95(&mut self) -> Option<f64> {
        if self.age_samples == 0 {
            return self.metrics.capture_to_send_p95_ms;
        }
        let target = (self.age_samples * 95).div_ceil(100);
        let mut seen = 0u64;
        let mut p95 = self.age_max_window_ms;
        for (i, &bucket) in self.age_buckets.iter().enumerate() {
            seen += u64::from(bucket);
            if seen >= target {
                p95 = if i == 200 {
                    self.age_max_window_ms
                } else {
                    (i as f64 + 0.5) * 0.5
                };
                break;
            }
        }
        self.metrics.capture_to_send_p95_ms = Some(p95);
        self.age_buckets.fill(0);
        self.age_samples = 0;
        self.age_max_window_ms = 0.0;
        Some(p95)
    }

    fn push_processed(&mut self, left: f32, right: f32, ts_ns: u64) {
        let (el, er) = self.eq.process(left, right);
        if self.frames.len() >= self.capacity {
            self.frames.pop_front();
            self.metrics.dropped_frames += 1;
        }
        self.frames.push_back(PcmFrame {
            left: el,
            right: er,
            ts_ns,
        });
    }
}

fn lock_ext<T>(m: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

#[derive(Clone)]
pub struct ExternalPcmHandle {
    state: Arc<Mutex<ExternalState>>,
}

impl ExternalPcmHandle {
    pub fn push_i16(&self, samples: &[i16], input_rate: u32, channels: usize) -> Result<()> {
        self.push_i16_at(samples, input_rate, channels, monotonic_ns())
    }

    fn push_i16_at(
        &self,
        samples: &[i16],
        input_rate: u32,
        channels: usize,
        now_ns: u64,
    ) -> Result<()> {
        ensure!(
            (1..=8).contains(&channels) && (8000..=192000).contains(&input_rate),
            "unsupported PCM input format"
        );
        let frame_count = samples.len() / channels;
        if frame_count == 0 {
            return Ok(());
        }
        let mut s = lock_ext(&self.state);
        let now_ns = s.now_override_ns.unwrap_or(now_ns);
        s.last_push_ns = now_ns;
        s.metrics.input_rate = input_rate;
        s.metrics.capture_frames += frame_count as u64;

        let mut stereo = std::mem::take(&mut s.scratch_stereo);
        stereo.clear();
        stereo.reserve(frame_count);
        let mut ch_buf = [0.0f32; 8];
        for i in 0..frame_count {
            let base = i * channels;
            for c in 0..channels {
                ch_buf[c] = f32::from(samples[base + c]) / 32768.0;
            }
            stereo.push(downmix_to_stereo(&ch_buf[..channels]));
        }

        let need_new = s
            .resampler
            .as_ref()
            .is_none_or(|r| r.in_rate != input_rate || r.out_rate != s.out_rate);
        if need_new {
            s.resampler = Some(InputResampler::new(input_rate, s.out_rate)?);
        }
        let mut resampler = s.resampler.take().expect("resampler initialized");
        let result = {
            let s_inner: &mut ExternalState = &mut s;
            resampler.process(&stereo, now_ns, &mut |l, r, ts| {
                s_inner.push_processed(l, r, ts);
            })
        };
        s.resampler = Some(resampler);
        result?;

        stereo.clear();
        s.scratch_stereo = stereo;
        Ok(())
    }

    pub fn set_eq(&self, gains11: &[f32; 11]) {
        let mut s = lock_ext(&self.state);
        s.eq.set_gains(gains11);
    }

    pub fn queued_frames(&self) -> usize {
        lock_ext(&self.state).frames.len()
    }
}

pub struct ExternalPcmSource {
    state: Arc<Mutex<ExternalState>>,
}

impl ExternalPcmSource {
    pub fn new(sample_rate: u32, init_path: &'static str) -> (Self, ExternalPcmHandle) {
        Self::with_target_ms(sample_rate, init_path, DEFAULT_TARGET_MS)
    }

    pub fn with_target_ms(
        sample_rate: u32,
        init_path: &'static str,
        target_ms: f64,
    ) -> (Self, ExternalPcmHandle) {
        let mut state_inner = ExternalState {
            frames: VecDeque::new(),
            capacity: 0,
            target: 0,
            base_target_ms: DEFAULT_TARGET_MS,
            max_target_ms: 32.0,
            adaptive_bonus_ms: 0.0,
            prefill_extra_frames: 0,
            pll_integral: 0.0,
            pll_error_ema: 0.0,
            last_underrun_ns: 0,
            last_pll_now_ns: 0,
            now_override_ns: None,
            out_rate: sample_rate,
            last_push_ns: 0,
            dither: TpdfDither::new(0xA5A5_1234_9E37_79B9),
            last_sample: (0.0, 0.0),
            in_underrun: false,
            fade_in_remaining: 0,
            eq: StereoEq::new(sample_rate),
            resampler: None,
            scratch_stereo: Vec::with_capacity(1024),
            metrics: ExternalMetrics {
                input_rate: sample_rate,
                target_queue_ms: DEFAULT_TARGET_MS,
                init_path,
                ..ExternalMetrics::default()
            },
            age_max_window_ms: 0.0,
            age_samples: 0,
            age_buckets: [0; 201],
        };
        state_inner.set_base_target_ms(target_ms);
        let capacity = (sample_rate as usize * 150 / 1000).max(state_inner.target * 4);
        state_inner.capacity = capacity;
        state_inner.frames = VecDeque::with_capacity(capacity);
        let state = Arc::new(Mutex::new(state_inner));
        (
            Self {
                state: state.clone(),
            },
            ExternalPcmHandle { state },
        )
    }

    pub fn set_target_queue_ms(&self, target_ms: f64) {
        let mut s = lock_ext(&self.state);
        s.set_base_target_ms(target_ms);
    }

    pub fn set_prefill_extra_ms(&self, ms: u32) {
        let mut s = lock_ext(&self.state);
        let extra_frames = s.out_rate as usize * ms.min(crate::latency::MAX_EXTRA_MS) as usize / 1000;
        s.prefill_extra_frames = extra_frames;
        s.capacity = s.capacity.max(s.target + extra_frames + s.out_rate as usize * 80 / 1000);
        s.sync_target();
    }

    #[cfg(test)]
    fn set_test_time_ns(&self, now_ns: u64) {
        let mut s = lock_ext(&self.state);
        s.now_override_ns = Some(now_ns);
    }
}

impl AudioSource for ExternalPcmSource {
    fn set_prefill_extra_ms(&self, ms: u32) {
        self.set_prefill_extra_ms(ms)
    }

    fn ready(&self) -> Result<bool> {
        let s = lock_ext(&self.state);
        Ok(s.frames.len() >= s.target)
    }

    fn trim_to_target(&self) {
        let mut s = lock_ext(&self.state);
        let keep = s.target.max(FRAMES);
        while s.frames.len() > keep {
            s.frames.pop_front();
        }
    }

    fn discard_stale(&self) {
        let mut s = lock_ext(&self.state);
        let keep = s.target.max(FRAMES);
        if s.frames.len() <= keep {
            return;
        }
        let drop_count = s.frames.len() - keep;
        for _ in 0..drop_count {
            s.frames.pop_front();
            s.metrics.dropped_frames += 1;
        }
        let anchor = s.last_sample;
        let fade_len = s.frames.len().min(FADE_FRAMES);
        for i in 0..fade_len {
            let alpha = (i + 1) as f32 / (fade_len + 1) as f32;
            if let Some(f) = s.frames.get_mut(i) {
                f.left = anchor.0 + (f.left - anchor.0) * alpha;
                f.right = anchor.1 + (f.right - anchor.1) * alpha;
            }
        }
    }

    fn packet_into(&self, gain: f32, out: &mut [u8]) -> Result<Option<u64>> {
        ensure!(out.len() == FRAMES * 4, "wrong PCM output length");
        let now = {
            let s = lock_ext(&self.state);
            s.now_override_ns.unwrap_or_else(monotonic_ns)
        };
        let mut frames = [PcmFrame {
            left: 0.0,
            right: 0.0,
            ts_ns: now,
        }; FRAMES];
        let mut valid_count = 0usize;
        let mut underrun = false;
        let (mut dither, mut last_sample, mut in_underrun, mut fade_in_remaining) = {
            let mut s = lock_ext(&self.state);
            for frame in &mut frames {
                if let Some(v) = s.frames.pop_front() {
                    *frame = v;
                    valid_count += 1;
                } else {
                    underrun = true;
                }
            }
            (s.dither, s.last_sample, s.in_underrun, s.fade_in_remaining)
        };

        let mut marker = None;
        let mut last_audio = None;
        let mut max_age = 0.0f64;
        let mut ages = [0.0f64; FRAMES];
        let recovery_anchor = last_sample;
        let recovery_span = fade_in_remaining;

        for (i, frame) in frames.iter().enumerate() {
            if frame.left.abs().max(frame.right.abs()) > 0.004 {
                last_audio = Some(frame.ts_ns);
                marker.get_or_insert(frame.ts_ns);
            }
            let age = now.saturating_sub(frame.ts_ns) as f64 / 1e6;
            ages[i] = age;
            max_age = max_age.max(age);
            let (mut l, mut r) = (frame.left * gain, frame.right * gain);
            if i < valid_count {
                if in_underrun || fade_in_remaining > 0 {
                    if in_underrun {
                        in_underrun = false;
                        fade_in_remaining = FADE_FRAMES;
                    }
                    let span = recovery_span.max(FADE_FRAMES);
                    let done = span.saturating_sub(fade_in_remaining) + 1;
                    let alpha = (done as f32 / span as f32).clamp(0.0, 1.0);
                    l = recovery_anchor.0 + (l - recovery_anchor.0) * alpha;
                    r = recovery_anchor.1 + (r - recovery_anchor.1) * alpha;
                    fade_in_remaining = fade_in_remaining.saturating_sub(1);
                }
                last_sample = (l, r);
            } else {
                let k = i - valid_count;
                if k < FADE_FRAMES {
                    let env = 1.0 - ((k + 1) as f32 / FADE_FRAMES as f32);
                    l = last_sample.0 * env;
                    r = last_sample.1 * env;
                } else {
                    l = 0.0;
                    r = 0.0;
                }
                in_underrun = true;
                fade_in_remaining = FADE_FRAMES;
            }
            for (ch, raw) in [l, r].into_iter().enumerate() {
                let value = soft_limit(raw);
                let quantized = if value != 0.0 {
                    (value * 32767.0 + dither.next_lsb())
                        .round()
                        .clamp(-32768.0, 32767.0) as i16
                } else {
                    (value * 32767.0).round() as i16
                };
                let offset = i * 4 + ch * 2;
                let be = quantized.to_be_bytes();
                out[offset] = be[0];
                out[offset + 1] = be[1];
            }
        }
        if underrun {
            last_sample = (0.0, 0.0);
        }

        let mut s = lock_ext(&self.state);
        s.dither = dither;
        s.last_sample = last_sample;
        s.in_underrun = in_underrun;
        s.fade_in_remaining = fade_in_remaining;
        if let Some(ts) = last_audio {
            s.metrics.last_audio_qpc_ns = ts;
        }
        s.metrics.max_queue_age_ms = s.metrics.max_queue_age_ms.max(max_age);
        for i in 0..valid_count {
            s.record_age(ages[i]);
        }
        if underrun {
            s.metrics.underrun_packets += 1;
            let active = s.last_push_ns > 0 && now.saturating_sub(s.last_push_ns) <= 60_000_000;
            if active {
                s.metrics.real_underruns += 1;
                s.last_underrun_ns = now;
                let max_bonus = (s.max_target_ms - s.base_target_ms).max(0.0);
                s.adaptive_bonus_ms = (s.adaptive_bonus_ms + 3.0).min(max_bonus);
                s.sync_target();
            }
        }
        s.update_pll(now);
        Ok(marker)
    }

    fn metrics(&self) -> Json {
        let mut s = lock_ext(&self.state);
        let _ = s.take_p95();
        s.metrics.queue_frames = s.frames.len();
        s.metrics.buffered_queue_ms = s.frames.len() as f64 * 1000.0 / f64::from(s.out_rate.max(1));
        serde_json::to_value(&s.metrics).unwrap_or(Json::Null)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sine_i16(frames: usize, rate: u32, freq: f64, amp: f64) -> Vec<i16> {
        let mut out = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let v = (amp * (2.0 * PI * freq * i as f64 / f64::from(rate)).sin() * 32767.0)
                .round()
                .clamp(-32768.0, 32767.0) as i16;
            out.push(v);
            out.push(-v);
        }
        out
    }

    #[test]
    fn passthrough_preserves_stereo_and_soft_limits() {
        let (src, handle) = ExternalPcmSource::new(48000, "test");
        let input = sine_i16(FRAMES * 3, 48000, 1000.0, 0.5);
        handle.push_i16(&input, 48000, 2).unwrap();
        assert!(src.ready().unwrap());
        let mut pcm = vec![0u8; FRAMES * 4];
        src.packet_into(1.0, &mut pcm).unwrap();
        let l0 = i16::from_be_bytes([pcm[4], pcm[5]]);
        let r0 = i16::from_be_bytes([pcm[6], pcm[7]]);
        assert!((l0 + r0).abs() <= 2, "stereo polarity mismatch: l={l0} r={r0}");
        assert!(l0.abs() > 1000);
        assert_eq!(soft_limit(1.5), 1.0);
        assert_eq!(soft_limit(-1.5), -1.0);
        assert_eq!(soft_limit(0.5), 0.5);
    }

    #[test]
    fn resamples_48k_to_44100_cleanly() {
        let (src, handle) = ExternalPcmSource::new(44100, "test-resample");
        let input = sine_i16(4800, 48000, 997.0, 0.4);
        handle.push_i16(&input, 48000, 2).unwrap();
        let queued = handle.queued_frames();
        assert!(queued > 3000 && queued < 4600, "unexpected resampled frame count: {queued}");
        let m = src.metrics();
        assert_eq!(m["input_rate"], 48000);
    }

    #[test]
    fn eq_ten_band_attenuates_1khz_by_10db() {
        let (src, handle) = ExternalPcmSource::new(48000, "test-eq");
        let mut gains = [0.0f32; 11];
        gains[6] = -10.0; // index 6 = 1000 Hz (0 = preamp)
        handle.set_eq(&gains);

        let mut eq = StereoEq::new(48000);
        eq.set_gains(&gains);
        let mut in_sq = 0.0f64;
        let mut out_sq = 0.0f64;
        for i in 0..48000 {
            let x = (0.1 * (2.0 * PI * 1000.0 * i as f64 / 48000.0).sin()) as f32;
            let (y, _) = eq.process(x, 0.0);
            if i >= 24000 {
                in_sq += f64::from(x) * f64::from(x);
                out_sq += f64::from(y) * f64::from(y);
            }
        }
        let db = 10.0 * (out_sq / in_sq).log10();
        assert!((db + 10.0).abs() < 0.25, "expected ~-10 dB at 1 kHz, got {db:.3} dB");
        assert!(src.metrics()["init_path"] == "test-eq");
    }

    #[test]
    fn underrun_fades_and_overflow_bounds_queue() {
        let (src, handle) = ExternalPcmSource::new(48000, "test-bounds");
        let big = sine_i16(20000, 48000, 440.0, 0.6);
        handle.push_i16(&big, 48000, 2).unwrap();
        let max_cap = 48000 * 150 / 1000;
        assert!(handle.queued_frames() <= max_cap);
        assert!(src.metrics()["dropped_frames"].as_u64().unwrap() > 0);

        // Drain then trigger short underrun
        src.trim_to_target();
        let mut pcm = vec![0u8; FRAMES * 4];
        src.packet_into(1.0, &mut pcm).unwrap();
        src.packet_into(1.0, &mut pcm).unwrap();
        src.packet_into(1.0, &mut pcm).unwrap();
        assert!(src.metrics()["underrun_packets"].as_u64().unwrap() >= 1);
    }

    fn run_clock_drift_simulation(drift_ppm: i64) -> (u64, u64, f64, f64, usize, usize, f64) {
        let rate = 48000u32;
        let (src, handle) = ExternalPcmSource::new(rate, "drift-sim");
        let initial_target = lock_ext(&src.state).target;
        let t0 = 10_000_000_000u64;
        src.set_test_time_ns(t0);
        let prefill: Vec<i16> = sine_i16(initial_target, rate, 997.0, 0.4);
        handle.push_i16(&prefill, rate, 2).unwrap();
        src.trim_to_target();

        let total_packets: u64 = 163_636;
        let warmup_packets: u64 = 8_000;
        let period_ns_num = FRAMES as u128 * 1_000_000_000u128;
        let ppm_num = rate as i128 * (1_000_000 + drift_ppm) as i128;
        let denom = 1_000_000u128 * 1_000_000_000u128;
        let tone = sine_i16(4096, rate, 997.0, 0.4);
        let mut pushed = initial_target as u64;
        let mut out = vec![0u8; FRAMES * 4];
        let mut baseline = None;
        let mut min_q = usize::MAX;
        let mut max_q = 0usize;
        let mut max_p95 = 0.0f64;
        let start = std::time::Instant::now();

        for p in 0..total_packets {
            let t_ns = t0 + (p as u128 * period_ns_num / u128::from(rate)) as u64;
            src.set_test_time_ns(t_ns);
            let elapsed_ns = (t_ns - t0) as u128;
            let expected_in = ((elapsed_ns as i128 * ppm_num) / (denom as i128)).max(0) as u64;
            let due = expected_in.saturating_sub(pushed) as usize;
            if due > 0 {
                assert!(due <= 4096);
                handle.push_i16(&tone[..due * 2], rate, 2).unwrap();
                pushed += due as u64;
            }
            src.packet_into(1.0, &mut out).unwrap();
            if p == warmup_packets {
                let _ = src.metrics();
                let s = lock_ext(&src.state);
                baseline = Some((
                    s.metrics.dropped_frames,
                    s.metrics.underrun_packets,
                    s.metrics.real_underruns,
                ));
            }
            if p >= warmup_packets {
                if p % 16 == 0 {
                    let q = handle.queued_frames();
                    min_q = min_q.min(q);
                    max_q = max_q.max(q);
                }
                if p % 4096 == 0 {
                    if let Some(p95) = src.metrics()["capture_to_send_p95_ms"].as_f64() {
                        max_p95 = max_p95.max(p95);
                    }
                }
            }
        }
        let elapsed = start.elapsed().as_secs_f64();
        let s = lock_ext(&src.state);
        let (d0, u0, ru0) = baseline.unwrap();
        let rel = s.resampler.as_ref().unwrap().applied_rel;
        eprintln!(
            "drift {drift_ppm} ppm sim wall={elapsed:.2}s queue={}..{} target={} dropped+{} underrun+{} real_underrun+{} max_p95={max_p95:.2}ms rel={rel:.7}",
            min_q,
            max_q,
            s.target,
            s.metrics.dropped_frames - d0,
            s.metrics.underrun_packets - u0,
            s.metrics.real_underruns - ru0,
        );
        (
            s.metrics.dropped_frames - d0,
            s.metrics.underrun_packets - u0,
            max_p95,
            rel,
            min_q,
            max_q,
            elapsed,
        )
    }

    #[test]
    fn clock_drift_plus_100ppm_20min_simulation() {
        let (dropped, underruns, max_p95, rel, min_q, max_q, _) = run_clock_drift_simulation(100);
        let capacity = 48000 * 150 / 1000;
        assert_eq!(dropped, 0, "steady +100 ppm drift must not drip-drop");
        assert!(underruns <= 2, "unexpected underruns: {underruns}");
        assert!(min_q >= 500 && max_q <= 1200 && max_q < capacity / 4, "queue drifted: {min_q}..{max_q}");
        assert!(max_p95 < 30.0 && max_p95 > 8.0, "p95 out of range: {max_p95}");
        assert!((rel - 1.0).abs() < 0.01, "PLL ratio moved out of fine range: {rel}");
    }

    #[test]
    fn clock_drift_minus_100ppm_20min_simulation() {
        let (dropped, underruns, max_p95, rel, min_q, max_q, _) = run_clock_drift_simulation(-100);
        let capacity = 48000 * 150 / 1000;
        assert_eq!(dropped, 0, "steady -100 ppm drift must not drip-drop");
        assert!(underruns <= 2, "unexpected underruns: {underruns}");
        assert!(min_q >= 500 && max_q <= 1200 && max_q < capacity / 4, "queue drifted: {min_q}..{max_q}");
        assert!(max_p95 < 30.0 && max_p95 > 8.0, "p95 out of range: {max_p95}");
        assert!((rel - 1.0).abs() < 0.01, "PLL ratio moved out of fine range: {rel}");
    }

    #[test]
    fn batch_timestamps_are_spread_and_adaptive_target_recovers() {
        let (src, handle) = ExternalPcmSource::new(48000, "ts-test");
        let now = 5_000_000_000u64;
        src.set_test_time_ns(now);
        let batch = sine_i16(4800, 48000, 500.0, 0.3);
        handle.push_i16(&batch, 48000, 2).unwrap();
        {
            let s = lock_ext(&src.state);
            let first = s.frames.front().unwrap().ts_ns;
            let last = s.frames.back().unwrap().ts_ns;
            assert!(s.frames.iter().any(|f| f.ts_ns != first), "timestamps all equal");
            let span_ms = (last - first) as f64 / 1e6;
            assert!(span_ms > 50.0 && span_ms <= 100.5, "unexpected batch span: {span_ms} ms");
            assert!(first <= now && now - first <= 105_000_000);
        }

        src.set_target_queue_ms(20.0);
        assert!((src.metrics()["target_queue_ms"].as_f64().unwrap() - 20.0).abs() < 0.2);

        let mut out = vec![0u8; FRAMES * 4];
        src.trim_to_target();
        for i in 1..=8u64 {
            src.set_test_time_ns(now + i * 7_400_000);
            src.packet_into(1.0, &mut out).unwrap();
        }
        let target_after_underrun = src.metrics()["target_queue_ms"].as_f64().unwrap();
        assert!(target_after_underrun > 20.0 && target_after_underrun <= 40.0);

        let t_rec = now + 30_000_000_000;
        src.set_test_time_ns(t_rec);
        let prefill = sine_i16(960, 48000, 997.0, 0.3);
        handle.push_i16(&prefill, 48000, 2).unwrap();
        let mut pushed_in = 960u64;
        for i in 1..=4500u64 {
            let t = t_rec + (i as u128 * FRAMES as u128 * 1_000_000_000u128 / 48000u128) as u64;
            src.set_test_time_ns(t);
            let target_in = 960 + ((t - t_rec) as u128 * 48000u128 / 1_000_000_000u128) as u64;
            let due = target_in.saturating_sub(pushed_in) as usize;
            if due > 0 {
                handle.push_i16(&prefill[..due * 2], 48000, 2).unwrap();
                pushed_in += due as u64;
            }
            src.packet_into(1.0, &mut out).unwrap();
        }
        let recovered_target = src.metrics()["target_queue_ms"].as_f64().unwrap();
        assert!((recovered_target - 20.0).abs() < 0.2, "bonus did not decay: {recovered_target}");
    }
}
