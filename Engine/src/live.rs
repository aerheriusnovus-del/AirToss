//! Native loopback -> one resampler -> time-bounded PCM queue.
use crate::{
    audio_source::{LatencyMailbox, LatencyStatusView},
    latency::{LatencyPhase, LatencyProfile, MAX_EXTRA_MS, StereoSample, TransitionController},
    rtsp::Cancellation,
    rtp::FRAMES,
    wasapi::{Mmcss, qpc_ns},
};
use anyhow::{Context, Result, ensure};
use rubato::{
    Resampler, SincFixedIn, SincInterpolationParameters, SincInterpolationType, WindowFunction,
};
use serde::Serialize;
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU32, Ordering},
        mpsc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::{
    Win32::{
        Devices::FunctionDiscovery::PKEY_Device_FriendlyName,
        Foundation::{CloseHandle, WAIT_OBJECT_0},
        Media::Audio::*,
        System::{
            Com::{StructuredStorage::*, *},
            Threading::*,
        },
    },
    core::Interface,
};
#[derive(Clone, Copy)]
struct Frame {
    left: f32,
    right: f32,
    qpc: u64,
}
#[derive(Default, Clone, Serialize)]
pub struct Metrics {
    pub dropped_frames: u64,
    pub underrun_packets: u64,
    pub real_underruns: u64,
    pub capture_discontinuities: u64,
    pub capture_frames: u64,
    pub max_queue_age_ms: f64,
    pub capture_to_send_p95_ms: Option<f64>,
    pub capture_to_send_window_max_ms: Option<f64>,
    pub last_audio_qpc_ns: u64,
    pub input_rate: u32,
    pub requested_period_frames: u32,
    pub actual_period_frames: u32,
    pub target_queue_ms: f64,
    pub buffered_queue_ms: f64,
    pub experimental_extra_target_ms: u32,
    pub applied_extra_ms: f64,
    pub extra_target_ms: f64,
    pub receiver_latency_ms: f64,
    pub algorithm_latency_ms: f64,
    pub estimated_effective_latency_ms: f64,
    pub smooth_min_ms: f64,
    pub user_target_ms: f64,
    pub latency_state: String,
    pub latency_request_id: Option<String>,
    pub init_path: &'static str,
}
#[derive(Clone)]
struct LatencyCtrlStatus {
    phase: String,
    algorithm: String,
    rate_ratio: f64,
    eta_ms: f64,
    drift_ppm: f64,
    is_settled: bool,
    failure_reason: Option<String>,
    request_id: Option<String>,
}
struct AgeHistogram {
    buckets: [u32; 401],
    count: u64,
    window_max_ms: f64,
    last_p95_ms: Option<f64>,
}
impl Default for AgeHistogram {
    fn default() -> Self {
        Self {
            buckets: [0; 401],
            count: 0,
            window_max_ms: 0.0,
            last_p95_ms: None,
        }
    }
}
impl AgeHistogram {
    fn record(&mut self, age_ms: f64) {
        let clamped = if age_ms.is_finite() && age_ms > 0.0 {
            age_ms.min(100_000.0)
        } else {
            0.0
        };
        let idx = if clamped < 100.0 {
            (clamped * 2.0).floor() as usize
        } else if clamped < 2100.0 {
            200 + ((clamped - 100.0) / 10.0).floor() as usize
        } else {
            400
        };
        self.buckets[idx] = self.buckets[idx].saturating_add(1);
        self.count = self.count.saturating_add(1);
        if clamped > self.window_max_ms {
            self.window_max_ms = clamped;
        }
    }
    fn take_window(&mut self) -> (Option<f64>, Option<f64>) {
        if self.count == 0 {
            return (self.last_p95_ms, None);
        }
        let target = (self.count * 95).div_ceil(100);
        let mut seen = 0u64;
        let mut p95 = 2100.0;
        for (i, &bucket) in self.buckets.iter().enumerate() {
            seen += u64::from(bucket);
            if seen >= target {
                p95 = if i < 200 {
                    (i as f64 + 0.5) * 0.5
                } else if i < 400 {
                    100.0 + (i - 200) as f64 * 10.0 + 5.0
                } else {
                    2100.0
                };
                break;
            }
        }
        let max = self.window_max_ms;
        self.last_p95_ms = Some(p95);
        self.buckets.fill(0);
        self.count = 0;
        self.window_max_ms = 0.0;
        (Some(p95), Some(max))
    }
    #[cfg(test)]
    fn take_p95(&mut self) -> Option<f64> {
        self.take_window().0
    }
}
const FADE_FRAMES: usize = 32;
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
    fn next_unit(&mut self) -> f32 {
        let mut x = self.state;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.state = x;
        (x >> 40) as f32 / 16_777_216.0
    }
    fn next_lsb(&mut self) -> f32 {
        self.next_unit() - self.next_unit()
    }
}
/// Smooth C1 knee above -0.18 dBFS to tame Sinc inter-sample peaks without hard clipping.
pub(crate) fn soft_limit(x: f32) -> f32 {
    if !x.is_finite() {
        return 0.0;
    }
    let ax = x.abs();
    if ax <= 0.98 {
        return x;
    }
    x.signum() * (0.98 + 0.02 * ((ax - 0.98) / 0.02).tanh())
}
/// Standard energy-balanced downmix to stereo so 5.1/7.1 center, LFE, and surrounds are preserved.
pub(crate) fn downmix_to_stereo(ch: &[f32]) -> (f32, f32) {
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
struct State {
    frames: VecDeque<Frame>,
    extra_delay_ms: Arc<AtomicU32>,
    recovery_depth: Option<usize>,
    capacity: usize,
    target: usize,
    target_min: usize,
    learned_floor: usize,
    target_max: usize,
    rate: u32,
    last_capture_qpc_ns: u64,
    stable_packets: u32,
    audio_polish: bool,
    dither: TpdfDither,
    last_sample: (f32, f32),
    in_underrun: bool,
    fade_in_remaining: usize,
    fade_out_remaining: usize,
    session_base_ms: f64,
    commanded_extra_ms: u32,
    prefill_completed: bool,
    extra_target_ms: f64,
    applied_generation: u64,
    smoothed_queue_frames: f64,
    queue_sample_ns: u64,
    queue_last_raw_frames: usize,
    receiver_latency_ms: f64,
    algorithm_latency_ms: f64,
    recovery_pending: Option<String>,
    latency_ctrl: Option<LatencyCtrlStatus>,
    error: Option<String>,
    metrics: Metrics,
    histogram: AgeHistogram,
}
fn lock_state<T>(mutex: &Mutex<T>) -> std::sync::MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}
impl State {
    fn user_target_ms(&self) -> f64 {
        self.session_base_ms + f64::from(self.commanded_extra_ms)
    }

    fn smooth_min_ms(&self) -> f64 {
        let base_ms = self.target as f64 * 1000.0 / f64::from(self.rate.max(1));
        self.receiver_latency_ms + self.algorithm_latency_ms + base_ms
    }

    fn floor_clamped(&self) -> bool {
        self.prefill_completed && self.user_target_ms() < self.smooth_min_ms() - FLOOR_TARGET_TOLERANCE_MS
    }

    fn resolved_latency_state(
        &self,
        phase: LatencyPhase,
        controller_failure: Option<String>,
    ) -> (String, bool, Option<String>) {
        if self.floor_clamped() {
            let reason = format!(
                "目标 {:.0} ms 低于当前平滑下限约 {:.0} ms（音箱缓冲与算法固定延迟），已平滑降至最低可达延迟",
                self.user_target_ms(),
                self.smooth_min_ms().ceil()
            );
            let state_phase = if phase == LatencyPhase::Stable {
                LatencyPhase::Failed
            } else {
                phase
            };
            (state_phase.as_str().to_owned(), false, Some(reason))
        } else {
            (
                phase.as_str().to_owned(),
                phase == LatencyPhase::Stable,
                controller_failure,
            )
        }
    }

    fn desired_queue_total_frames(&self, user_target_ms: f64) -> usize {
        let rate = f64::from(self.rate.max(1));
        let base_ms = self.target as f64 * 1000.0 / rate;
        let desired_buffer_ms =
            (user_target_ms - self.receiver_latency_ms - self.algorithm_latency_ms).max(base_ms);
        (desired_buffer_ms * rate / 1000.0).round().clamp(self.target as f64, self.capacity as f64)
            as usize
    }

    fn desired_controller_extra_ms(&self, user_target_ms: f64) -> u32 {
        let desired_frames = self.desired_queue_total_frames(user_target_ms);
        let extra_frames = desired_frames.saturating_sub(self.target) as f64;
        (extra_frames * 1000.0 / f64::from(self.rate.max(1)))
            .round()
            .clamp(0.0, f64::from(MAX_EXTRA_MS)) as u32
    }

    fn sample_queue_frames(&mut self, raw_frames: usize) -> f64 {
        self.sample_queue_frames_at(raw_frames, qpc_ns())
    }

    /// Exponential moving average (tau = 80 ms) of the raw queue length.
    ///
    /// The raw length only changes at push/pop instants and stays constant in between, so
    /// each sample first credits the interval since the previous event with the value that
    /// actually held during it, then records the new raw value. Sampling that phase-locks
    /// with the 352-frame packet sawtooth therefore cannot bias the reading.
    fn sample_queue_frames_at(&mut self, raw_frames: usize, now_ns: u64) -> f64 {
        if self.queue_sample_ns == 0 {
            self.smoothed_queue_frames = raw_frames as f64;
            self.queue_last_raw_frames = raw_frames;
            self.queue_sample_ns = now_ns.max(1);
            return self.smoothed_queue_frames;
        }
        if now_ns > self.queue_sample_ns {
            let dt = (now_ns - self.queue_sample_ns) as f64 / 1e9;
            self.queue_sample_ns = now_ns;
            let alpha = 1.0 - (-dt / 0.08).exp();
            self.smoothed_queue_frames +=
                alpha * (self.queue_last_raw_frames as f64 - self.smoothed_queue_frames);
        }
        self.queue_last_raw_frames = raw_frames;
        self.smoothed_queue_frames
    }

    /// Drops stale queue-smoothing history after a discontinuity (prefill trim or recovery
    /// discard) so the controller sees the queue as it actually is now.
    fn reset_queue_smoothing(&mut self, now_ns: u64) {
        self.smoothed_queue_frames = self.frames.len() as f64;
        self.queue_last_raw_frames = self.frames.len();
        self.queue_sample_ns = now_ns.max(1);
    }

    fn push_frame(&mut self, frame: Frame) {
        if self.frames.len() >= self.capacity {
            self.frames.pop_front();
            self.metrics.dropped_frames += 1;
            if self.recovery_pending.is_none() {
                self.recovery_pending = Some("queue_capacity_overflow".to_owned());
            }
        }
        self.frames.push_back(frame);
    }
}
const FLOOR_TARGET_TOLERANCE_MS: f64 = 1.5;
const INTERNAL_RETARGET_DEADBAND_MS: u32 = 5;
const INTERNAL_RETARGET_COOLDOWN_SECS: f64 = 1.8;

/// Per-chunk latency control driving the capture worker's resampler and controller.
///
/// The controller regulates the external packet queue from a time-smoothed queue reading.
/// Startup is special: the capture worker may have buffered a lot of audio long before the
/// session thread trims the queue and starts draining packets, so the smoothing state is reset
/// at that discontinuity, the controller is told the fresh measured extra, and the target is
/// recomputed whenever the base protection queue or the measured fixed pipeline latency moves.
struct CaptureLatencyDriver {
    controller: TransitionController,
    extra_delay_ms: Arc<AtomicU32>,
    last_mb_generation: u64,
    last_atomic_extra_ms: u32,
    commanded_extra_ms: u32,
    last_applied_internal_ms: Option<u32>,
    last_full_target_ms: Option<u32>,
    last_applied_command_extra_ms: Option<u32>,
    last_internal_retarget_secs: f64,
    current_applied_generation: u64,
    marked_prefilled: bool,
    fixed_latency_ema_ms: f64,
    fixed_latency_control_ms: f64,
    fixed_latency_sample_ns: u64,
    fixed_latency_seen: bool,
}

struct DriverPlan {
    base_target_frames: usize,
    control_queue_frames: usize,
    current_extra_frames: f64,
    #[cfg(test)]
    smoothed_queue_frames: f64,
}

impl CaptureLatencyDriver {
    fn new(
        controller: TransitionController,
        extra_delay_ms: Arc<AtomicU32>,
        initial_extra_ms: u32,
        nominal_fixed_ms: f64,
    ) -> Self {
        Self {
            controller,
            extra_delay_ms,
            last_mb_generation: 0,
            last_atomic_extra_ms: initial_extra_ms,
            commanded_extra_ms: initial_extra_ms,
            last_applied_internal_ms: None,
            last_full_target_ms: None,
            last_applied_command_extra_ms: None,
            last_internal_retarget_secs: f64::NEG_INFINITY,
            current_applied_generation: 0,
            marked_prefilled: false,
            fixed_latency_ema_ms: nominal_fixed_ms,
            fixed_latency_control_ms: nominal_fixed_ms,
            fixed_latency_sample_ns: 0,
            fixed_latency_seen: false,
        }
    }

    /// Applies mailbox/atomic latency commands and a freshly sampled queue reading, then
    /// returns the base target and smoothed queue the controller should work with this chunk.
    fn plan_chunk(
        &mut self,
        s: &mut State,
        mb: &crate::audio_source::LatencyCommandSnapshot,
        atomic_ms: u32,
        now_secs: f64,
        now_ns: u64,
    ) -> DriverPlan {
        let atomic_ms = atomic_ms.min(MAX_EXTRA_MS);
        let mb_changed = mb.generation != self.last_mb_generation;
        if mb_changed {
            self.last_mb_generation = mb.generation;
            self.commanded_extra_ms = mb.extra_ms.min(MAX_EXTRA_MS);
            self.last_atomic_extra_ms = self.commanded_extra_ms;
            self.extra_delay_ms.store(self.commanded_extra_ms, Ordering::Relaxed);
        } else if atomic_ms != self.last_atomic_extra_ms {
            self.last_atomic_extra_ms = atomic_ms;
            self.commanded_extra_ms = atomic_ms;
        }
        s.commanded_extra_ms = self.commanded_extra_ms;
        let base_target = s.target;
        let prefill_done = s.prefill_completed;
        // Before streaming starts an overflowing queue is just prefill backlog that
        // `trim_to_target` discards later; it is not a playback recovery event.
        let overflow = if prefill_done {
            s.recovery_pending.take()
        } else {
            s.recovery_pending = None;
            None
        };
        let smoothed = s.sample_queue_frames_at(s.frames.len(), now_ns);
        let desired_internal = s.desired_controller_extra_ms(s.user_target_ms());
        let current_extra = smoothed - base_target as f64;
        if prefill_done && !self.marked_prefilled {
            self.controller.mark_prefilled_from(current_extra);
            self.marked_prefilled = true;
        }
        if let Some(reason) = overflow {
            self.controller.mark_recovering(&reason);
        }
        let command_changed = self.last_applied_command_extra_ms != Some(self.commanded_extra_ms);
        let first_plan = self.last_applied_internal_ms.is_none();
        let internal_delta_ms = self
            .last_full_target_ms
            .map_or(0, |prev| prev.abs_diff(desired_internal));
        // Deadband + cooldown gate full trajectory re-plans from automatic internal
        // drift only. Small 1..4 ms measurement changes just nudge the controller
        // target without resetting `traj` or `stable_hold_secs`. Explicit user
        // latency commands always run a full set_target immediately.
        let internal_retarget = !first_plan
            && !mb_changed
            && !command_changed
            && internal_delta_ms >= INTERNAL_RETARGET_DEADBAND_MS
            && now_secs - self.last_internal_retarget_secs >= INTERNAL_RETARGET_COOLDOWN_SECS;
        if first_plan || mb_changed || command_changed || internal_retarget {
            self.last_full_target_ms = Some(desired_internal);
            self.last_internal_retarget_secs = now_secs;
            self.last_applied_internal_ms = Some(desired_internal);
            self.last_applied_command_extra_ms = Some(self.commanded_extra_ms);
            self.last_internal_retarget_secs = now_secs;
            let profile = if mb_changed {
                LatencyProfile::parse(&mb.profile).unwrap_or(self.controller.profile())
            } else {
                self.controller.profile()
            };
            let req = if mb_changed {
                if mb.request_id.is_empty() {
                    None
                } else {
                    Some(mb.request_id.clone())
                }
            } else {
                self.controller.request_id().map(str::to_owned)
            };
            if mb_changed {
                self.current_applied_generation = mb.generation;
            }
            self.controller
                .set_target(desired_internal, profile, req, current_extra, now_secs);
        } else if self.last_applied_internal_ms != Some(desired_internal) {
            self.last_applied_internal_ms = Some(desired_internal);
            self.controller.update_target_ms(desired_internal);
        }
        let control_queue = smoothed.round().clamp(0.0, f64::from(s.rate) * 10.0) as usize;
        if self.controller.phase() == LatencyPhase::Recovering
            && self.controller.error_ms(control_queue, base_target).abs() <= 2.0
        {
            self.controller.clear_recovery(current_extra, now_secs);
        }
        DriverPlan {
            base_target_frames: base_target,
            control_queue_frames: control_queue,
            current_extra_frames: current_extra,
            #[cfg(test)]
            smoothed_queue_frames: smoothed,
        }
    }

    fn sinc_relative_ratio(&self, plan: &DriverPlan, now_secs: f64) -> f64 {
        self.controller
            .sinc_relative_ratio(plan.current_extra_frames, now_secs)
            .clamp(0.94, 1.06)
    }

    fn process(&mut self, now_secs: f64, plan: &DriverPlan, out: &mut Vec<StereoSample>) {
        self.controller
            .process(now_secs, plan.control_queue_frames, plan.base_target_frames, out);
    }

    /// Publishes produced frames into the shared queue and refreshes pipeline metrics.
    fn finish_chunk(
        &mut self,
        s: &mut State,
        now_ns: u64,
        plan: &DriverPlan,
        produced: &[StereoSample],
    ) {
        for frame in produced {
            s.push_frame(Frame {
                left: frame.left,
                right: frame.right,
                qpc: frame.qpc_ns,
            });
        }
        if let Some(last) = produced.last() {
            let raw_ms = now_ns.saturating_sub(last.qpc_ns) as f64 / 1e6;
            self.observe_fixed_latency(raw_ms, now_ns);
        }
        if self.fixed_latency_seen {
            s.algorithm_latency_ms = self.fixed_latency_control_ms;
            s.metrics.algorithm_latency_ms = self.fixed_latency_control_ms;
        }
        s.sample_queue_frames_at(s.frames.len(), now_ns);
        let eta_ms = self
            .controller
            .eta_ms(plan.control_queue_frames, plan.base_target_frames);
        s.extra_target_ms = f64::from(self.commanded_extra_ms);
        s.applied_generation = self.current_applied_generation;
        let (phase, is_settled, failure_reason) = s.resolved_latency_state(
            self.controller.phase(),
            self.controller.failure_reason().map(str::to_owned),
        );
        s.latency_ctrl = Some(LatencyCtrlStatus {
            phase,
            algorithm: self.controller.backend().as_str().to_owned(),
            rate_ratio: self.controller.ratio(),
            eta_ms,
            drift_ppm: self.controller.drift_ppm(),
            is_settled,
            failure_reason,
            request_id: self.controller.request_id().map(str::to_owned),
        });
    }

    /// Measures how old the newest produced frame already is when it reaches the external
    /// queue. That age is the real fixed pipeline latency (resampler delay, WSOLA lookahead,
    /// delivery jitter and the controller's internal dispense cushion), which the estimate
    /// must include instead of assuming only the nominal WSOLA lookahead.
    fn observe_fixed_latency(&mut self, raw_ms: f64, now_ns: u64) {
        if !raw_ms.is_finite() || !(0.0..300.0).contains(&raw_ms) {
            return;
        }
        if !self.fixed_latency_seen {
            self.fixed_latency_seen = true;
            self.fixed_latency_ema_ms = raw_ms;
            self.fixed_latency_control_ms = raw_ms;
            self.fixed_latency_sample_ns = now_ns;
            return;
        }
        if now_ns <= self.fixed_latency_sample_ns {
            return;
        }
        let dt = (now_ns - self.fixed_latency_sample_ns) as f64 / 1e9;
        self.fixed_latency_sample_ns = now_ns;
        let alpha = 1.0 - (-dt / 0.3).exp();
        self.fixed_latency_ema_ms += alpha * (raw_ms - self.fixed_latency_ema_ms);
        // Publish with hysteresis so the derived queue target does not chatter on noise.
        if (self.fixed_latency_ema_ms - self.fixed_latency_control_ms).abs() >= 1.0 {
            self.fixed_latency_control_ms = self.fixed_latency_ema_ms;
        }
    }
}
struct SignalOnDrop(mpsc::SyncSender<()>);
impl Drop for SignalOnDrop {
    fn drop(&mut self) {
        let _ = self.0.try_send(());
    }
}
pub(crate) fn validate_capture_format(
    channels: usize,
    rate: u32,
    tag: u16,
    bits: u16,
    block_align: usize,
) -> Result<()> {
    ensure!(
        channels > 0 && channels <= 8 && (8000..=192000).contains(&rate),
        "unsupported capture format"
    );
    ensure!(
        (tag == 3 && bits == 32) || (tag == 1 && [16, 24, 32].contains(&bits)),
        "unsupported capture sample type"
    );
    let min_block_align = channels.saturating_mul(bits as usize / 8);
    ensure!(block_align >= min_block_align, "unsupported capture block alignment");
    Ok(())
}
fn wait_startup(
    rx: &mpsc::Receiver<std::result::Result<(), String>>,
    done_rx: &mpsc::Receiver<()>,
    stop: &AtomicBool,
    worker: JoinHandle<()>,
    cancel: Option<&Cancellation>,
    timeout: Duration,
) -> Result<JoinHandle<()>> {
    let deadline = Instant::now() + timeout;
    loop {
        if cancel.is_some_and(Cancellation::is_cancelled) {
            stop.store(true, Ordering::Release);
            if done_rx.recv_timeout(Duration::from_millis(500)).is_ok() {
                let _ = worker.join();
            }
            return Err(crate::rtsp::WireError::Cancelled.into());
        }
        let slice = deadline
            .saturating_duration_since(Instant::now())
            .min(Duration::from_millis(50));
        match rx.recv_timeout(slice) {
            Ok(Ok(())) => return Ok(worker),
            Ok(Err(message)) => {
                stop.store(true, Ordering::Release);
                if done_rx.recv_timeout(Duration::from_millis(500)).is_ok() {
                    let _ = worker.join();
                }
                anyhow::bail!("loopback initialization: {message}");
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                if Instant::now() >= deadline {
                    stop.store(true, Ordering::Release);
                    if done_rx.recv_timeout(Duration::from_millis(500)).is_ok() {
                        let _ = worker.join();
                    }
                    anyhow::bail!("loopback initialization timed out");
                }
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                stop.store(true, Ordering::Release);
                if done_rx.recv_timeout(Duration::from_millis(500)).is_ok() {
                    let _ = worker.join();
                }
                anyhow::bail!("loopback initialization worker exited unexpectedly");
            }
        }
    }
}
pub struct Loopback {
    state: Arc<Mutex<State>>,
    stop: Arc<AtomicBool>,
    worker: Option<JoinHandle<()>>,
}
impl Loopback {
    pub fn start(endpoint: Option<String>, rate: u32) -> Result<Self> {
        Self::start_with_cancel(endpoint, rate, None, Arc::new(AtomicU32::new(0)))
    }
    pub fn start_with_cancel(
        endpoint: Option<String>,
        rate: u32,
        cancel: Option<Cancellation>,
        extra_delay_ms: Arc<AtomicU32>,
    ) -> Result<Self> {
        Self::start_with_config(
            endpoint,
            rate,
            cancel,
            extra_delay_ms,
            0,
            "balanced",
            Arc::new(LatencyMailbox::default()),
            120,
        )
    }
    pub fn start_with_config(
        endpoint: Option<String>,
        rate: u32,
        cancel: Option<Cancellation>,
        extra_delay_ms: Arc<AtomicU32>,
        initial_extra_ms: u32,
        profile: &str,
        mailbox: Arc<LatencyMailbox>,
        session_base_ms: u32,
    ) -> Result<Self> {
        let initial_extra_ms = initial_extra_ms.min(MAX_EXTRA_MS);
        extra_delay_ms.store(initial_extra_ms, Ordering::Relaxed);
        let capacity_ms = (MAX_EXTRA_MS as usize + 128).max(initial_extra_ms as usize + 192);
        let capacity = rate as usize * capacity_ms / 1000;
        let target = (rate as usize * 10 / 1000).max(FRAMES);
        let target_max = (rate as usize * 24 / 1000).max(target);
        let initial_profile = LatencyProfile::parse(profile).unwrap_or(LatencyProfile::Balanced);
        let state = Arc::new(Mutex::new(State {
            frames: VecDeque::with_capacity(capacity),
            extra_delay_ms: extra_delay_ms.clone(),
            recovery_depth: None,
            capacity,
            target,
            target_min: target,
            learned_floor: target,
            target_max,
            rate,
            last_capture_qpc_ns: 0,
            stable_packets: 0,
            audio_polish: true,
            dither: TpdfDither::new(0x9E37_79B9_7F4A_7C15),
            last_sample: (0.0, 0.0),
            in_underrun: false,
            fade_in_remaining: 0,
            fade_out_remaining: 0,
            session_base_ms: f64::from(session_base_ms),
            commanded_extra_ms: initial_extra_ms,
            prefill_completed: false,
            extra_target_ms: 0.0,
            applied_generation: 0,
            smoothed_queue_frames: 0.0,
            queue_sample_ns: 0,
            queue_last_raw_frames: 0,
            receiver_latency_ms: f64::from(session_base_ms),
            algorithm_latency_ms: 0.0,
            recovery_pending: None,
            latency_ctrl: None,
            error: None,
            metrics: Metrics {
                target_queue_ms: target as f64 * 1000.0 / f64::from(rate.max(1)),
                extra_target_ms: initial_extra_ms as f64,
                ..Metrics::default()
            },
            histogram: AgeHistogram::default(),
        }));
        let stop = Arc::new(AtomicBool::new(false));
        let child_stop = stop.clone();
        let child_state = state.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        let (done_tx, done_rx) = mpsc::sync_channel(1);
        let worker = thread::Builder::new()
            .name("wasapi-loopback".into())
            .spawn(move || {
                let _done = SignalOnDrop(done_tx);
                if let Err(e) = capture(
                    endpoint,
                    rate,
                    child_stop,
                    &child_state,
                    &tx,
                    extra_delay_ms,
                    initial_extra_ms,
                    initial_profile,
                    mailbox,
                ) {
                    let message = format!("{e:#}");
                    lock_state(&child_state).error = Some(message.clone());
                    let _ = tx.try_send(Err(message));
                }
            })?;
        let worker = wait_startup(
            &rx,
            &done_rx,
            &stop,
            worker,
            cancel.as_ref(),
            Duration::from_secs(3),
        )?;
        Ok(Self {
            state,
            stop,
            worker: Some(worker),
        })
    }
    pub fn ready(&self) -> Result<bool> {
        let s = lock_state(&self.state);
        if let Some(e) = &s.error {
            anyhow::bail!("{e}");
        }
        let target_frames = s.desired_queue_total_frames(s.user_target_ms());
        Ok(s.frames.len() >= target_frames && s.metrics.capture_frames > 0)
    }
    pub fn set_receiver_latency_ms(&self, ms: f64) {
        if ms.is_finite() && ms >= 0.0 {
            lock_state(&self.state).receiver_latency_ms = ms;
        }
    }
    pub fn set_prefill_extra_ms(&self, ms: u32) {
        let mut s = lock_state(&self.state);
        if !s.prefill_completed {
            s.commanded_extra_ms = ms.min(MAX_EXTRA_MS);
            s.extra_delay_ms.store(s.commanded_extra_ms, Ordering::Relaxed);
        }
    }
    pub fn latency_status(&self) -> Option<LatencyStatusView> {
        let s = lock_state(&self.state);
        let ctrl = s.latency_ctrl.as_ref()?;
        let rate = f64::from(s.rate.max(1));
        let buffered_ms = s.frames.len() as f64 * 1000.0 / rate;
        let algorithm_ms = s.algorithm_latency_ms;
        let estimated = s.receiver_latency_ms + s.smoothed_queue_frames * 1000.0 / rate + algorithm_ms;
        let target_extra_ms = f64::from(s.commanded_extra_ms);
        let applied_extra_ms = estimated - s.session_base_ms;
        Some(LatencyStatusView {
            phase: ctrl.phase.clone(),
            algorithm: ctrl.algorithm.clone(),
            target_extra_ms,
            applied_extra_ms,
            error_ms: target_extra_ms - applied_extra_ms,
            eta_ms: ctrl.eta_ms,
            rate_ratio: ctrl.rate_ratio,
            drift_ppm: ctrl.drift_ppm,
            algorithm_delay_ms: algorithm_ms,
            buffered_queue_ms: buffered_ms,
            receiver_latency_ms: s.receiver_latency_ms,
            estimated_effective_latency_ms: estimated,
            smooth_min_ms: s.smooth_min_ms(),
            user_target_ms: s.user_target_ms(),
            is_settled: ctrl.is_settled,
            applied_generation: s.applied_generation,
            request_id: ctrl.request_id.clone(),
            failure_reason: ctrl.failure_reason.clone(),
        })
    }
    pub fn packet_into(&self, gain: f32, out: &mut [u8]) -> Result<Option<u64>> {
        self.packet_with_envelope(gain, 1.0, 1.0, out)
    }

    pub fn packet_with_envelope(
        &self, gain: f32, first: f32, next: f32, out: &mut [u8],
    ) -> Result<Option<u64>> {
        ensure!(out.len() == FRAMES * 4, "wrong PCM output length");
        let now = qpc_ns();
        let mut frames = [Frame { left: 0.0, right: 0.0, qpc: now }; FRAMES];
        let mut valid_count = 0usize;
        let mut underrun = false;
        let (
            audio_polish, mut dither, mut last_sample, mut in_underrun,
            mut fade_in_remaining, mut fade_out_remaining,
        ) = {
            let mut s = lock_state(&self.state);
            if let Some(e) = &s.error { anyhow::bail!("capture stopped: {e}"); }
            for frame in &mut frames {
                if let Some(value) = s.frames.pop_front() {
                    *frame = value;
                    valid_count += 1;
                } else {
                    underrun = true;
                }
            }
            if !underrun { s.recovery_depth = Some(s.frames.len().saturating_add(FRAMES)); }
            (
                s.audio_polish,
                s.dither,
                s.last_sample,
                s.in_underrun,
                s.fade_in_remaining,
                s.fade_out_remaining,
            )
        };
        // Convert outside the capture lock, into the sender's reusable buffer.
        let mut marker = None;
        let mut last_audio = None;
        let mut ages = [0.0f64; FRAMES];
        let recovery_anchor = last_sample;
        let recovery_span = fade_in_remaining;
        for (i, frame) in frames.iter().enumerate() {
            if frame.left.abs().max(frame.right.abs()) > 0.004 {
                last_audio = Some(frame.qpc);
                marker.get_or_insert(frame.qpc);
            }
            let age = now.saturating_sub(frame.qpc) as f64 / 1e6;
            ages[i] = age;
            let (mut l, mut r) = (frame.left * gain, frame.right * gain);
            if audio_polish {
                if i < valid_count {
                    if in_underrun || fade_in_remaining > 0 {
                        if in_underrun {
                            in_underrun = false;
                            fade_in_remaining = FADE_FRAMES;
                            fade_out_remaining = 0;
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
                    if !in_underrun {
                        in_underrun = true;
                        fade_out_remaining = FADE_FRAMES;
                    }
                    if fade_out_remaining > 0 {
                        // Carry the taper and its last output across RTP packet boundaries.
                        let remaining = fade_out_remaining as f32;
                        let step = (remaining - 1.0) / remaining;
                        last_sample = (last_sample.0 * step, last_sample.1 * step);
                        fade_out_remaining -= 1;
                    }
                    (l, r) = last_sample;
                    fade_in_remaining = FADE_FRAMES;
                }
            }
            let envelope = if gain == 0.0 {
                0.0
            } else {
                first + (next - first) * (i as f32 / FRAMES as f32)
            };
            for (channel, raw) in [l * envelope, r * envelope].into_iter().enumerate() {
                let value = soft_limit(raw);
                let quantized = if audio_polish && value != 0.0 {
                    (value * 32767.0 + dither.next_lsb())
                        .round()
                        .clamp(-32768.0, 32767.0) as i16
                } else {
                    (value * 32767.0).round() as i16
                };
                let offset = i * 4 + channel * 2;
                out[offset..offset + 2].copy_from_slice(&quantized.to_be_bytes());
            }
        }
        let mut s = lock_state(&self.state);
        if audio_polish {
            s.dither = dither;
            s.last_sample = last_sample;
            s.in_underrun = in_underrun;
            s.fade_in_remaining = fade_in_remaining;
            s.fade_out_remaining = fade_out_remaining;
        }
        if let Some(qpc) = last_audio { s.metrics.last_audio_qpc_ns = qpc; }
        let raw_after_pop = s.frames.len();
        s.sample_queue_frames(raw_after_pop);
        let real_max_age = ages[..valid_count].iter().copied().fold(0.0f64, f64::max);
        if valid_count > 0 {
            s.metrics.max_queue_age_ms = s.metrics.max_queue_age_ms.max(real_max_age);
        }
        for age in &ages[..valid_count] {
            s.histogram.record(*age);
        }
        // Only treat an underrun as real (and raise queue depth) when WASAPI is actively delivering packets.
        let capture_active =
            s.last_capture_qpc_ns > 0 && now.saturating_sub(s.last_capture_qpc_ns) <= 50_000_000;
        if underrun {
            s.metrics.underrun_packets += 1;
            if capture_active {
                let step_1ms = (s.rate as usize / 1000).max(1);
                let step_2ms = (s.rate as usize / 500).max(1);
                s.metrics.real_underruns += 1;
                s.stable_packets = 0;
                s.learned_floor = (s.target + step_1ms).min(s.target_max).max(s.learned_floor);
                s.target = (s.target + step_2ms).min(s.target_max);
            }
        } else if capture_active && s.target > s.learned_floor {
            s.stable_packets = s.stable_packets.saturating_add(1);
            if s.stable_packets >= 12_000 {
                let step_1ms = (s.rate as usize / 1000).max(1);
                s.target = s.target.saturating_sub(step_1ms).max(s.learned_floor);
                s.stable_packets = 0;
            }
        }
        Ok(marker)
    }
    #[cfg(test)]
    fn packet(&self, gain: f32) -> Result<(Vec<u8>, Option<u64>)> {
        let mut out = vec![0; FRAMES * 4];
        let marker = self.packet_into(gain, &mut out)?;
        Ok((out, marker))
    }
    /// Restore the capture queue to its normal target after a scheduler stall without cutting intended extra delay.
    pub fn discard_stale(&self) {
        let mut s = lock_state(&self.state);
        let atomic_extra_ms = s.extra_delay_ms.load(Ordering::Relaxed).min(MAX_EXTRA_MS) as usize;
        let ctrl_extra_frames = (s.extra_target_ms * s.rate as f64 / 1000.0).round().max(0.0) as usize;
        let desired_extra = ctrl_extra_frames.max(atomic_extra_ms * s.rate as usize / 1000);
        let base_want = s.target.saturating_add(desired_extra);
        let recovery_target = base_want.max(s.recovery_depth.unwrap_or(0)).min(s.capacity);
        let target_ns = (recovery_target as u64).saturating_mul(1_000_000_000) / u64::from(s.rate.max(1));
        let cutoff = qpc_ns().saturating_sub(target_ns.max(12_000_000).saturating_add(30_000_000));
        let mut dropped = 0usize;
        while s.frames.front().is_some_and(|frame| frame.qpc < cutoff) || s.frames.len() > recovery_target {
            s.frames.pop_front();
            s.metrics.dropped_frames += 1;
            dropped += 1;
        }
        s.reset_queue_smoothing(qpc_ns());
        if s.audio_polish && dropped > 0 {
            let fade = s.frames.len().min(FADE_FRAMES);
            let anchor = s.last_sample;
            for i in 0..fade {
                let alpha = (i + 1) as f32 / (fade + 1) as f32;
                let frame = &mut s.frames[i];
                frame.left = anchor.0 + (frame.left - anchor.0) * alpha;
                frame.right = anchor.1 + (frame.right - anchor.1) * alpha;
            }
        }
    }
    /// Trim excess frames accumulated before streaming starts while keeping the full target cushion plus extra delay.
    pub fn trim_to_target(&self) {
        let mut s = lock_state(&self.state);
        let keep = s.desired_queue_total_frames(s.user_target_ms());
        while s.frames.len() > keep {
            s.frames.pop_front();
        }
        s.reset_queue_smoothing(qpc_ns());
        s.prefill_completed = true;
    }
    pub fn metrics(&self) -> Metrics {
        let mut s = lock_state(&self.state);
        let (p95, window_max) = s.histogram.take_window();
        let rate = f64::from(s.rate.max(1));
        let target_ms = s.target as f64 * 1000.0 / rate;
        let buffered_ms = s.frames.len() as f64 * 1000.0 / rate;
        let mut metrics = s.metrics.clone();
        metrics.capture_to_send_p95_ms = p95;
        metrics.capture_to_send_window_max_ms = window_max;
        metrics.target_queue_ms = target_ms;
        metrics.buffered_queue_ms = buffered_ms;
        metrics.experimental_extra_target_ms = s.extra_delay_ms.load(Ordering::Relaxed).min(MAX_EXTRA_MS);
        let estimated = s.receiver_latency_ms + s.smoothed_queue_frames * 1000.0 / rate + s.algorithm_latency_ms;
        metrics.extra_target_ms = f64::from(s.commanded_extra_ms);
        metrics.applied_extra_ms = estimated - s.session_base_ms;
        metrics.algorithm_latency_ms = s.algorithm_latency_ms;
        metrics.receiver_latency_ms = s.receiver_latency_ms;
        metrics.estimated_effective_latency_ms = estimated;
        metrics.smooth_min_ms = s.smooth_min_ms();
        metrics.user_target_ms = s.user_target_ms();
        if let Some(ctrl) = &s.latency_ctrl {
            metrics.latency_state = ctrl.phase.clone();
            metrics.latency_request_id = ctrl.request_id.clone();
        }
        metrics
    }
}
impl Drop for Loopback {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(w) = self.worker.take() {
            let _ = w.join();
        }
    }
}
struct ComGuard;
impl Drop for ComGuard {
    fn drop(&mut self) {
        unsafe { CoUninitialize() }
    }
}
struct AudioGuard(IAudioClient);
impl Drop for AudioGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = self.0.Stop();
        }
    }
}
struct EventGuard(windows::Win32::Foundation::HANDLE);
impl Drop for EventGuard {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseHandle(self.0);
        }
    }
}
pub(crate) fn choose_shared_period(
    default: u32,
    fundamental: u32,
    minimum: u32,
    maximum: u32,
    rate: u32,
) -> u32 {
    if default == 0 {
        return 0;
    }
    if minimum == 0 || minimum >= default {
        return default;
    }
    let floor = ((u64::from(rate) * 2) / 1000).max(1) as u32;
    let desired = minimum.max(floor).min(default);
    let aligned = if fundamental > 0 {
        desired.div_ceil(fundamental).saturating_mul(fundamental)
    } else {
        desired
    };
    if maximum >= minimum {
        aligned.clamp(minimum, maximum.min(default))
    } else {
        default
    }
}
pub(crate) fn choose_resampler_chunk(rate: u32, actual_period: u32) -> usize {
    let cap = ((rate / 250) as usize).max(64);
    if actual_period == 0 {
        return cap;
    }
    let p = actual_period as usize;
    if (64..=256).contains(&p) {
        return p;
    }
    for div in 2..=8 {
        if p % div == 0 && (64..=240).contains(&(p / div)) {
            return p / div;
        }
    }
    cap
}
pub(crate) fn choose_min_target_frames(stream_rate: u32, actual_period_out: usize) -> usize {
    let base_10ms = (stream_rate as usize * 10 / 1000).max(FRAMES);
    let period_floor = if actual_period_out > 0 {
        actual_period_out + FRAMES / 2
    } else {
        base_10ms
    };
    let cap_24ms = (stream_rate as usize * 24 / 1000).max(base_10ms);
    base_10ms.max(period_floor).min(cap_24ms)
}
fn find_device(enumerator: &IMMDeviceEnumerator, name: Option<&str>) -> Result<IMMDevice> {
    let Some(name) = name.filter(|s| !s.is_empty()) else {
        return Ok(unsafe { enumerator.GetDefaultAudioEndpoint(eRender, eConsole) }?);
    };
    let devices = unsafe { enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE) }?;
    for i in 0..unsafe { devices.GetCount() }? {
        let device = unsafe { devices.Item(i) }?;
        let id = unsafe { device.GetId() }?;
        let identifier = unsafe { id.to_string() }?;
        unsafe { CoTaskMemFree(Some(id.0.cast())) };
        if identifier == name {
            return Ok(device);
        }
        let store = unsafe { device.OpenPropertyStore(STGM_READ) }?;
        let mut value = unsafe { store.GetValue(&PKEY_Device_FriendlyName) }?;
        let text = unsafe { PropVariantToStringAlloc(&value) };
        let friendly = match text {
            Ok(text) => {
                let result = unsafe { text.to_string() };
                unsafe { CoTaskMemFree(Some(text.0.cast())) };
                result.ok()
            }
            Err(_) => None,
        };
        unsafe { PropVariantClear(&mut value) }?;
        if friendly.as_deref() == Some(name) {
            return Ok(device);
        }
    }
    anyhow::bail!("capture endpoint unavailable: {name}")
}
fn capture(
    endpoint: Option<String>,
    stream_rate: u32,
    stop: Arc<AtomicBool>,
    state: &Arc<Mutex<State>>,
    ready: &mpsc::SyncSender<std::result::Result<(), String>>,
    extra_delay_ms: Arc<AtomicU32>,
    initial_extra_ms: u32,
    initial_profile: LatencyProfile,
    mailbox: Arc<LatencyMailbox>,
) -> Result<()> {
    unsafe { CoInitializeEx(None, COINIT_MULTITHREADED).ok() }?;
    let _com = ComGuard;
    let _priority = Mmcss::new();
    let enumerator: IMMDeviceEnumerator =
        unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) }?;
    let device = find_device(&enumerator, endpoint.as_deref())?;
    let client: IAudioClient = unsafe { device.Activate(CLSCTX_ALL, None) }?;
    let pointer = unsafe { client.GetMixFormat() }?;
    let spec = unsafe { pointer.read_unaligned() };
    let channels = spec.nChannels as usize;
    let bits = spec.wBitsPerSample;
    let rate = spec.nSamplesPerSec;
    let tag = if spec.wFormatTag == 0xfffe {
        unsafe { (pointer as *const WAVEFORMATEXTENSIBLE).read_unaligned() }
            .SubFormat
            .data1 as u16
    } else {
        spec.wFormatTag
    };
    let flags = AUDCLNT_STREAMFLAGS_LOOPBACK
        | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
        | AUDCLNT_STREAMFLAGS_NOPERSIST;
    let event = EventGuard(unsafe { CreateEventW(None, false, false, None) }?);
    // Prefer a low-latency shared engine period (~2 ms floor), falling back to default and standard shared init.
    let mut requested_period_frames = 0u32;
    let mut actual_period_frames = 0u32;
    let mut init_path = "legacy_shared";
    let client3_opt = client.cast::<IAudioClient3>().ok();
    let initialized = if let Some(client3) = &client3_opt {
        let (mut default, mut fundamental, mut minimum, mut maximum) = (0, 0, 0, 0);
        unsafe {
            client3.GetSharedModeEnginePeriod(
                pointer,
                &mut default,
                &mut fundamental,
                &mut minimum,
                &mut maximum,
            )
        }
        .and_then(|_| {
            let preferred = choose_shared_period(default, fundamental, minimum, maximum, rate);
            requested_period_frames = preferred;
            let attempt =
                unsafe { client3.InitializeSharedAudioStream(flags, preferred, pointer, None) };
            if attempt.is_ok() {
                init_path = if preferred != default {
                    "shared_low_latency"
                } else {
                    "shared_default"
                };
                attempt
            } else if preferred != default {
                requested_period_frames = default;
                let fallback =
                    unsafe { client3.InitializeSharedAudioStream(flags, default, pointer, None) };
                if fallback.is_ok() {
                    init_path = "shared_default";
                }
                fallback
            } else {
                attempt
            }
        })
    } else {
        Err(windows::core::Error::from_hresult(windows::core::HRESULT(
            -1,
        )))
    };
    let initialized = initialized.or_else(|_| {
        init_path = "legacy_shared";
        unsafe { client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 200_000, 0, pointer, None) }
    });
    unsafe { CoTaskMemFree(Some(pointer.cast())) };
    initialized?;
    if let Some(client3) = &client3_opt {
        let mut current_fmt: *mut WAVEFORMATEX = std::ptr::null_mut();
        let mut current_period = 0u32;
        if unsafe { client3.GetCurrentSharedModeEnginePeriod(&mut current_fmt, &mut current_period) }
            .is_ok()
        {
            actual_period_frames = current_period;
            if !current_fmt.is_null() {
                unsafe { CoTaskMemFree(Some(current_fmt.cast())) };
            }
        }
    }
    validate_capture_format(channels, rate, tag, bits, spec.nBlockAlign as usize)?;
    if stop.load(Ordering::Acquire) {
        return Ok(());
    }
    unsafe { client.SetEventHandle(event.0) }?;
    let reader: IAudioCaptureClient = unsafe { client.GetService() }?;
    let chunk = choose_resampler_chunk(rate, actual_period_frames);
    let mut resampler = SincFixedIn::<f32>::new(
        stream_rate as f64 / rate as f64,
        1.06,
        SincInterpolationParameters {
            sinc_len: 128,
            f_cutoff: 0.945,
            interpolation: SincInterpolationType::Cubic,
            oversampling_factor: 256,
            window: WindowFunction::BlackmanHarris2,
        },
        chunk,
        2,
    )?;
    let mut input = vec![vec![0.0f32; chunk]; 2];
    let mut output = resampler.output_buffer_allocate(true);
    let controller = TransitionController::new(
        stream_rate,
        initial_extra_ms,
        initial_profile,
        None,
    );
    let sinc_delay_ms = resampler.output_delay() as f64 * 1000.0 / f64::from(stream_rate.max(1));
    let fixed_algorithm_delay_ms =
        sinc_delay_ms + controller.algorithm_delay_ms() + controller.cushion_delay_ms();
    let mut produced: Vec<StereoSample> = Vec::with_capacity(chunk * 2);
    let capture_clock = Instant::now();
    let mut driver = CaptureLatencyDriver::new(
        controller,
        extra_delay_ms.clone(),
        initial_extra_ms,
        fixed_algorithm_delay_ms,
    );
    let mut inputs = [VecDeque::<f32>::new(), VecDeque::<f32>::new()];
    let mut input_times = VecDeque::new();
    if stop.load(Ordering::Acquire) {
        return Ok(());
    }
    unsafe { client.Start() }?;
    let _audio = AudioGuard(client);
    {
        let effective_period = if actual_period_frames > 0 {
            actual_period_frames
        } else {
            rate / 100
        };
        let actual_period_out = (u64::from(effective_period) * u64::from(stream_rate)
            / u64::from(rate.max(1))) as usize;
        let min_target = choose_min_target_frames(stream_rate, actual_period_out);
        let mut s = lock_state(state);
        s.target_min = min_target;
        s.learned_floor = s.learned_floor.max(min_target);
        s.target = s.target.max(min_target);
        s.target_max = s.target_max.max(min_target);
        s.metrics.input_rate = rate;
        s.metrics.requested_period_frames = requested_period_frames;
        s.metrics.actual_period_frames = actual_period_frames;
        s.metrics.target_queue_ms = s.target as f64 * 1000.0 / f64::from(stream_rate.max(1));
        s.algorithm_latency_ms = fixed_algorithm_delay_ms;
        s.metrics.algorithm_latency_ms = fixed_algorithm_delay_ms;
        s.metrics.init_path = init_path;
    }
    let _ = ready.send(Ok(()));
    let mut last_packet = Instant::now();
    let mut received_packet = false;
    while !stop.load(Ordering::Acquire) {
        if unsafe { WaitForSingleObject(event.0, 50) } != WAIT_OBJECT_0 {
            // Silent render endpoints may emit no loopback packets. Sender pads silence.
            if last_packet.elapsed() > Duration::from_secs(2) {
                unsafe { reader.GetNextPacketSize() }.context("capture endpoint disconnected")?;
            }
            continue;
        }
        while unsafe { reader.GetNextPacketSize() }? > 0 {
            let (mut data, mut frames, mut flags, mut position, mut qpc) =
                (std::ptr::null_mut(), 0, 0, 0, 0);
            unsafe {
                reader.GetBuffer(
                    &mut data,
                    &mut frames,
                    &mut flags,
                    Some(&mut position),
                    Some(&mut qpc),
                )
            }?;
            let silent = flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 != 0;
            let timestamp = if flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR.0 as u32 != 0 {
                qpc_ns().saturating_sub(frames as u64 * 1_000_000_000 / rate as u64)
            } else {
                qpc * 100
            };
            let discontinuity = flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY.0 as u32 != 0;
            if discontinuity {
                inputs[0].clear();
                inputs[1].clear();
                input_times.clear();
                resampler.reset();
            }
            let frame_bytes = (frames as usize).saturating_mul(spec.nBlockAlign as usize);
            let bytes = if data.is_null() {
                &[][..]
            } else {
                unsafe { std::slice::from_raw_parts(data, frame_bytes) }
            };
            let mut frame_ch = [0.0f32; 8];
            let sample_bytes = bits as usize / 8;
            let block_align = spec.nBlockAlign as usize;
            for i in 0..frames as usize {
                let (left, right) = if silent || bytes.is_empty() {
                    (0.0, 0.0)
                } else {
                    let count = channels.min(8);
                    for (ch_idx, slot) in frame_ch[..count].iter_mut().enumerate() {
                        let offset = i * block_align + ch_idx * sample_bytes;
                        let b = &bytes[offset..offset + sample_bytes];
                        let value = match (tag, bits) {
                            (3, 32) => f32::from_le_bytes(b.try_into().unwrap()),
                            (1, 16) => i16::from_le_bytes(b.try_into().unwrap()) as f32 / 32768.0,
                            (1, 24) => {
                                i32::from_le_bytes([0, b[0], b[1], b[2]]) as f32 / 2147483648.0
                            }
                            (1, 32) => {
                                i32::from_le_bytes(b.try_into().unwrap()) as f32 / 2147483648.0
                            }
                            _ => unreachable!(),
                        };
                        *slot = if value.is_finite() { value } else { 0.0 };
                    }
                    downmix_to_stereo(&frame_ch[..count])
                };
                inputs[0].push_back(left);
                inputs[1].push_back(right);
                input_times.push_back(timestamp + i as u64 * 1_000_000_000 / rate as u64);
            }
            unsafe { reader.ReleaseBuffer(frames) }?;
            last_packet = Instant::now();
            {
                let mut s = lock_state(state);
                s.metrics.capture_frames += frames as u64;
                if received_packet && discontinuity {
                    s.metrics.capture_discontinuities += 1;
                }
                s.last_capture_qpc_ns = qpc_ns();
            }
            received_packet = true;
            while inputs[0].len() >= chunk {
                let start = input_times[0];
                for (buffer, queue) in input.iter_mut().zip(inputs.iter_mut()) {
                    for (sample, value) in buffer.iter_mut().zip(queue.drain(..chunk)) {
                        *sample = value;
                    }
                }
                input_times.drain(..chunk);
                let now_ns = qpc_ns();
                let now_secs = capture_clock.elapsed().as_secs_f64();
                let mb = mailbox.current();
                let atomic_ms = extra_delay_ms.load(Ordering::Relaxed);
                let plan = {
                    let mut s = lock_state(state);
                    driver.plan_chunk(&mut s, &mb, atomic_ms, now_secs, now_ns)
                };
                let sinc_rel = driver.sinc_relative_ratio(&plan, now_secs);
                resampler.set_resample_ratio_relative(sinc_rel, true)?;
                let (_, output_frames) = resampler.process_into_buffer(&input, &mut output, None)?;
                let delay = resampler.output_delay() as u64 * 1_000_000_000 / stream_rate as u64;
                produced.clear();
                for (i, (&left, &right)) in output[0][..output_frames].iter().zip(&output[1][..output_frames]).enumerate() {
                    let qpc = start.saturating_sub(delay) + i as u64 * chunk as u64 * 1_000_000_000 / (rate as u64 * output_frames.max(1) as u64);
                    driver.controller.push_input(StereoSample { left, right, qpc_ns: qpc });
                }
                driver.process(now_secs, &plan, &mut produced);
                let mut shared = lock_state(state);
                driver.finish_chunk(&mut shared, now_ns, &plan, &produced);
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn output_envelope_ramps_both_channels_and_obeys_mute() {
        let source = source();
        let mut pcm = vec![0; FRAMES * 4];
        for (gain, first, next) in [(1.0, 0.0, 1.0), (1.0, 1.0, 0.0), (0.0, 1.0, 0.0)] {
            {
                let mut state = source.state.lock().unwrap();
                for _ in 0..FRAMES {
                    state.push_frame(Frame { left: 0.5, right: -0.5, qpc: qpc_ns() });
                }
            }
            source.packet_with_envelope(gain, first, next, &mut pcm).unwrap();
            let sample = |frame: usize| {
                let i = frame * 4;
                (
                    i16::from_be_bytes([pcm[i], pcm[i + 1]]),
                    i16::from_be_bytes([pcm[i + 2], pcm[i + 3]]),
                )
            };
            match (gain, first) {
                (0.0, _) => assert!(pcm.iter().all(|&byte| byte == 0)),
                (_, 0.0) => {
                    assert_eq!(sample(0), (0, 0));
                    assert_eq!(sample(FRAMES / 2), (8192, -8192));
                    assert!(sample(FRAMES - 1).0 > 16000);
                }
                _ => {
                    assert_eq!(sample(0), (16384, -16384));
                    assert_eq!(sample(FRAMES / 2), (8192, -8192));
                    assert!(sample(FRAMES - 1).0 < 100);
                }
            }
        }
    }
    #[test]
    fn reusable_pcm_preserves_stereo_gain_clipping_padding_and_onset() {
        let source = source();
        let timestamp = qpc_ns().saturating_sub(10_000_000);
        {
            let mut state = source.state.lock().unwrap();
            state.push_frame(Frame { left: 1.5, right: -1.5, qpc: timestamp });
            state.push_frame(Frame { left: 0.25, right: -0.5, qpc: timestamp + 1 });
        }
        let mut output = vec![0xa5; FRAMES * 4];
        assert_eq!(source.packet_into(1.0, &mut output).unwrap(), Some(timestamp));
        let samples: Vec<i16> = output.chunks_exact(2).map(|v| i16::from_be_bytes([v[0], v[1]])).collect();
        assert_eq!(&samples[..4], &[32767, -32767, 8192, -16384]);
        assert!(samples[4..].iter().all(|&sample| sample == 0));
        assert_eq!(source.metrics().underrun_packets, 1);
        source.state.lock().unwrap().push_frame(Frame { left: 0.5, right: -0.5, qpc: timestamp });
        assert!(source.packet_into(0.5, &mut output[..4]).is_err());
        assert_eq!(source.state.lock().unwrap().frames.len(), 1);
        source.packet_into(0.5, &mut output).unwrap();
        assert_eq!(&output[..4], &[0x20, 0x00, 0xe0, 0x00]);
        source.packet_into(0.5, &mut output).unwrap();
        assert!(output.iter().all(|&value| value == 0));
    }
    #[test]
    fn experimental_resampler_slews_full_range_at_both_rates() {
        for rate in [44100u32, 48000] {
            let chunk = rate as usize / 100;
            let mut resampler = SincFixedIn::<f32>::new(1.0, 1.006,
                SincInterpolationParameters { sinc_len: 128, f_cutoff: 0.945,
                    interpolation: SincInterpolationType::Cubic, oversampling_factor: 256,
                    window: WindowFunction::BlackmanHarris2 }, chunk, 2).unwrap();
            let input = vec![vec![0.1f32; chunk]; 2];
            let mut output = resampler.output_buffer_allocate(true);
            let base = rate as f64 * 0.020;
            let mut queued = base;
            for block in 0..9000 {
                let extra = if block < 4500 { rate as f64 * 0.180 } else { 0.0 };
                let correction = ((base + extra - queued) / rate as f64 * 0.5).clamp(-0.005, 0.005);
                resampler.set_resample_ratio_relative(1.0 + correction, true).unwrap();
                let (_, written) = resampler.process_into_buffer(&input, &mut output, None).unwrap();
                queued += written as f64 - chunk as f64;
                assert!(queued > 0.0 && queued < rate as f64 * 0.3, "queue outside bounds at {rate}: {queued}");
                if block == 4499 { assert!((queued - base - extra).abs() < rate as f64 * 0.005); }
            }
            assert!((queued - base).abs() < rate as f64 * 0.005);
        }
    }
    #[test]
    fn reusable_resampling_matches_allocating_path_with_clock_correction() {
        for rate in [44100u32, 48000] {
            let chunk = ((rate / 250) as usize).max(64);
            let make = || SincFixedIn::<f32>::new(
                44100.0 / rate as f64, 1.001,
                SincInterpolationParameters { sinc_len: 128, f_cutoff: 0.945,
                    interpolation: SincInterpolationType::Cubic, oversampling_factor: 256,
                    window: WindowFunction::BlackmanHarris2 },
                chunk, 2).unwrap();
            let mut reference = make();
            let mut reusable = make();
            let mut output = reusable.output_buffer_allocate(true);
            let mut input = vec![vec![0.0f32; chunk]; 2];
            for block in 0..100 {
                for (channel, samples) in input.iter_mut().enumerate() {
                    for (i, sample) in samples.iter_mut().enumerate() {
                        *sample = ((i + block * 17 + channel * 3) as f32 * 0.05).sin() * 0.1;
                    }
                }
                let ratio = if block % 2 == 0 { 1.0005 } else { 0.9995 };
                reference.set_resample_ratio_relative(ratio, true).unwrap();
                reusable.set_resample_ratio_relative(ratio, true).unwrap();
                let expected = reference.process(&input, None).unwrap();
                let (used, written) = reusable.process_into_buffer(&input, &mut output, None).unwrap();
                assert_eq!(used, input[0].len());
                for channel in 0..2 {
                    assert_eq!(expected[channel].as_slice(), &output[channel][..written]);
                }
                if block == 50 { reference.reset(); reusable.reset(); }
            }
        }
    }
    const CAPACITY: usize = crate::rtp::RATE as usize * 60 / 1000;
    const TARGET: usize = crate::rtp::RATE as usize * 10 / 1000;
    const TARGET_MAX: usize = crate::rtp::RATE as usize * 24 / 1000;
    fn source() -> Loopback {
        Loopback {
            state: Arc::new(Mutex::new(State {
                frames: VecDeque::new(),
                extra_delay_ms: Arc::new(AtomicU32::new(0)),
                recovery_depth: None,
                capacity: CAPACITY,
                target: TARGET,
                target_min: TARGET,
                learned_floor: TARGET,
                target_max: TARGET_MAX,
                rate: crate::rtp::RATE,
                last_capture_qpc_ns: 0,
                stable_packets: 0,
                audio_polish: false,
                dither: TpdfDither::new(0x9E37_79B9_7F4A_7C15),
                last_sample: (0.0, 0.0),
                in_underrun: false,
                fade_in_remaining: 0,
                fade_out_remaining: 0,
                session_base_ms: 120.0,
                commanded_extra_ms: 0,
                prefill_completed: false,
                extra_target_ms: 0.0,
                applied_generation: 0,
                smoothed_queue_frames: 0.0,
                queue_sample_ns: 0,
                queue_last_raw_frames: 0,
                receiver_latency_ms: 120.0,
                algorithm_latency_ms: 0.0,
                recovery_pending: None,
                latency_ctrl: None,
                error: None,
                metrics: Metrics::default(),
                histogram: AgeHistogram::default(),
            })),
            stop: Arc::new(AtomicBool::new(false)),
            worker: None,
        }
    }
    #[test]
    fn experimental_recovery_retains_intended_extra_buffer() {
        let source = source();
        {
            let mut state = source.state.lock().unwrap();
            state.capacity = state.rate as usize * 300 / 1000;
            state.extra_delay_ms.store(180, Ordering::Relaxed);
            let frames = state.target + state.rate as usize * 180 / 1000;
            let now = qpc_ns();
            for _ in 0..frames { state.push_frame(Frame { left: 0.1, right: 0.1, qpc: now }); }
        }
        source.discard_stale();
        assert_eq!(source.metrics().dropped_frames, 0);
    }
    #[test]
    fn choose_shared_period_selects_low_latency_aligned_period() {
        assert_eq!(choose_shared_period(480, 48, 96, 480, 48000), 96);
        assert_eq!(choose_shared_period(480, 48, 48, 480, 48000), 96);
        assert_eq!(choose_shared_period(480, 64, 80, 480, 48000), 128);
        assert_eq!(choose_shared_period(480, 48, 480, 480, 48000), 480);
        assert_eq!(choose_shared_period(441, 0, 0, 441, 44100), 441);
    }
    #[test]
    fn choose_resampler_chunk_matches_low_latency_period_and_caps_large_period() {
        assert_eq!(choose_resampler_chunk(48000, 128), 128);
        assert_eq!(choose_resampler_chunk(48000, 240), 240);
        assert_eq!(choose_resampler_chunk(48000, 480), 240);
        assert_eq!(choose_resampler_chunk(44800, 448), 224);
        assert_eq!(choose_resampler_chunk(44100, 441), 147);
        assert_eq!(choose_resampler_chunk(96000, 960), 240);
        assert_eq!(choose_resampler_chunk(48000, 0), 192);
        assert_eq!(choose_resampler_chunk(44100, 160), 160);
    }
    #[test]
    fn choose_min_target_frames_scales_with_wasapi_period() {
        assert_eq!(choose_min_target_frames(48000, 128), 480);
        assert_eq!(choose_min_target_frames(48000, 480), 480 + FRAMES / 2);
        assert_eq!(choose_min_target_frames(48000, 0), 480);
        assert_eq!(choose_min_target_frames(44100, 441), 441 + FRAMES / 2);
    }
    #[test]
    fn silence_without_recent_capture_does_not_raise_target() {
        let source = source();
        let initial = source.state.lock().unwrap().target;
        for _ in 0..10 {
            let _ = source.packet(0.1).unwrap();
        }
        assert_eq!(source.state.lock().unwrap().target, initial);
        assert_eq!(source.metrics().real_underruns, 0);
        assert_eq!(source.metrics().underrun_packets, 10);
    }
    #[test]
    fn active_underrun_raises_target_and_stable_playback_decays_it() {
        let source = source();
        let initial = source.state.lock().unwrap().target;
        let step_1ms = (crate::rtp::RATE as usize / 1000).max(1);
        let step_2ms = (crate::rtp::RATE as usize / 500).max(1);
        source.state.lock().unwrap().last_capture_qpc_ns = qpc_ns();
        let _ = source.packet(0.1).unwrap();
        let after_one = source.state.lock().unwrap().target;
        let locked_floor = source.state.lock().unwrap().learned_floor;
        assert_eq!(after_one, initial + step_2ms);
        assert_eq!(locked_floor, initial + step_1ms);

        // Simulate 12000 consecutive clean packets (~90s) while capture is active.
        let feed_clean_decay = || {
            {
                let mut s = source.state.lock().unwrap();
                s.stable_packets = 11_999;
                s.last_capture_qpc_ns = qpc_ns();
                for _ in 0..FRAMES {
                    s.push_frame(Frame {
                        left: 0.1,
                        right: 0.1,
                        qpc: qpc_ns(),
                    });
                }
            }
            let _ = source.packet(0.1).unwrap();
        };
        feed_clean_decay();
        let decayed = source.state.lock().unwrap().target;
        assert_eq!(decayed, locked_floor, "decayed={decayed} floor={locked_floor}");

        // Further clean windows must not decay below the learned floor.
        feed_clean_decay();
        assert_eq!(source.state.lock().unwrap().target, locked_floor);

        source.state.lock().unwrap().last_capture_qpc_ns = qpc_ns();
        for _ in 0..20 {
            let _ = source.packet(0.1).unwrap();
        }
        let raised = source.state.lock().unwrap().target;
        assert!(raised > initial);
        assert_eq!(raised, TARGET_MAX);
        assert_eq!(source.metrics().real_underruns, 21);
    }
    #[test]
    fn latency_status_reports_consistent_pair_and_controller_request_id() {
        let source = source();
        {
            let mut s = source.state.lock().unwrap();
            s.session_base_ms = 120.0;
            s.commanded_extra_ms = 60;
            s.receiver_latency_ms = 120.0;
            s.algorithm_latency_ms = 25.0;
            s.applied_generation = 4;
            s.smoothed_queue_frames = s.rate as f64 * 35.0 / 1000.0;
            s.latency_ctrl = Some(LatencyCtrlStatus {
                phase: "Transitioning".into(),
                algorithm: "time_stretch".into(),
                rate_ratio: 1.04,
                eta_ms: 500.0,
                drift_ppm: 2.0,
                is_settled: false,
                failure_reason: None,
                request_id: Some("req-current".into()),
            });
        }
        let view = source.latency_status().unwrap();
        assert_eq!(view.request_id.as_deref(), Some("req-current"));
        assert_eq!(view.applied_generation, 4);
        assert!((view.target_extra_ms - 60.0).abs() < 1e-9);
        assert!((view.applied_extra_ms - 60.0).abs() < 0.05, "applied={}", view.applied_extra_ms);
        assert!((view.estimated_effective_latency_ms - 180.0).abs() < 0.05);
        assert!((view.user_target_ms - 180.0).abs() < 1e-9);
        assert!(view.error_ms.abs() < 0.05);
        assert_eq!(view.buffered_queue_ms, 0.0, "raw buffered_queue_ms must stay raw");
    }

    #[test]
    fn aligned_target_formula_accounts_for_receiver_and_algorithm_delay() {
        let source = source();
        let mut s = source.state.lock().unwrap();
        s.capacity = s.rate as usize * 3000 / 1000;
        s.session_base_ms = 120.0;
        s.commanded_extra_ms = 120;
        s.receiver_latency_ms = 120.0;
        s.algorithm_latency_ms = 26.0;
        s.target = s.rate as usize * 12 / 1000;
        let user_target = s.user_target_ms();
        assert!((user_target - 240.0).abs() < 1e-9);
        let q_ms = s.desired_queue_total_frames(user_target) as f64 * 1000.0 / s.rate as f64;
        assert!((q_ms - 94.0).abs() < 0.1, "q_ms={q_ms}");
        let internal_ms = s.desired_controller_extra_ms(user_target);
        let implied_local_ms = s.target as f64 * 1000.0 / s.rate as f64 + f64::from(internal_ms);
        let implied_est = s.receiver_latency_ms + implied_local_ms + s.algorithm_latency_ms;
        assert!((implied_est - 240.0).abs() <= 0.6, "implied_est={implied_est}");

        s.receiver_latency_ms = 135.0;
        let q_ms2 = s.desired_queue_total_frames(user_target) as f64 * 1000.0 / s.rate as f64;
        assert!((q_ms2 - 79.0).abs() < 0.1, "q_ms2={q_ms2}");

        s.commanded_extra_ms = 0;
        let floor_q = s.desired_queue_total_frames(s.user_target_ms());
        assert_eq!(floor_q, s.target, "minimum queue must never drop below local base cushion");
        assert_eq!(s.desired_controller_extra_ms(s.user_target_ms()), 0);
    }

    #[test]
    fn target_below_fixed_pipeline_floor_never_reports_false_settled() {
        let source = source();
        let mut s = source.state.lock().unwrap();
        s.session_base_ms = 120.0;
        s.commanded_extra_ms = 60;
        s.receiver_latency_ms = 120.0;
        s.algorithm_latency_ms = 87.0;
        s.target = (s.rate as usize * 10 / 1000).max(1);
        let floor_ms = s.smooth_min_ms();
        assert!((floor_ms - 217.0).abs() < 0.01, "floor={floor_ms}");
        assert!((s.user_target_ms() - 180.0).abs() < 1e-9);

        let (prefill_phase, _, prefill_reason) = s.resolved_latency_state(LatencyPhase::Stable, None);
        assert_eq!(prefill_phase, "Stable");
        assert!(prefill_reason.is_none(), "prefill must not be floor-clamped yet");

        s.prefill_completed = true;
        assert!(s.floor_clamped());
        let (draining_phase, draining_settled, draining_reason) =
            s.resolved_latency_state(LatencyPhase::Transitioning, None);
        assert_eq!(draining_phase, "Transitioning");
        assert!(!draining_settled);
        assert!(draining_reason.is_some());

        let (phase, settled, reason) = s.resolved_latency_state(LatencyPhase::Stable, None);
        assert_eq!(phase, "Failed");
        assert!(!settled);
        assert!(reason.as_deref().unwrap_or("").contains("平滑下限"));
        s.latency_ctrl = Some(LatencyCtrlStatus {
            phase,
            algorithm: "time_stretch".into(),
            rate_ratio: 1.0,
            eta_ms: 0.0,
            drift_ppm: 0.0,
            is_settled: settled,
            failure_reason: reason,
            request_id: Some("req-floor".into()),
        });
        let target_len = s.target;
        s.frames.resize(target_len, Frame { left: 0.0, right: 0.0, qpc: 0 });
        s.smoothed_queue_frames = s.target as f64;
        drop(s);
        let view = source.latency_status().unwrap();
        assert_eq!(view.phase, "Failed");
        assert!(!view.is_settled);
        assert!((view.smooth_min_ms - 217.0).abs() < 0.01);
        assert!((view.applied_extra_ms - 97.0).abs() < 0.1, "applied={}", view.applied_extra_ms);

        let mut s = source.state.lock().unwrap();
        s.commanded_extra_ms = 120;
        assert!(!s.floor_clamped());
        let (ok_phase, ok_settled, ok_reason) = s.resolved_latency_state(LatencyPhase::Stable, None);
        assert_eq!(ok_phase, "Stable");
        assert!(ok_settled);
        assert!(ok_reason.is_none());
    }

    #[test]
    fn smoothed_queue_feedback_attenuates_packet_pop_sawtooth() {
        let source = source();
        let mut s = source.state.lock().unwrap();
        s.frames.clear();
        for _ in 0..6000 {
            s.frames.push_back(Frame { left: 0.0, right: 0.0, qpc: 0 });
        }
        let step_ns = 4_000_000u64;
        let base_ns = 1_000_000_000u64;
        let mut min_tail = f64::INFINITY;
        let mut max_tail = f64::NEG_INFINITY;
        for tick in 0..500usize {
            let pop_phase = tick % 2 == 0;
            let raw = if pop_phase { 6000usize.saturating_sub(176) } else { 6000 };
            let smoothed = s.sample_queue_frames_at(raw, base_ns + tick as u64 * step_ns);
            if tick >= 250 {
                min_tail = min_tail.min(smoothed);
                max_tail = max_tail.max(smoothed);
            }
        }
        let ripple_ms = (max_tail - min_tail) * 1000.0 / s.rate as f64;
        assert!(ripple_ms < 0.5, "EMA sawtooth ripple too large: {ripple_ms} ms");
        assert!((min_tail + max_tail - 2.0 * 5900.0).abs() < 200.0, "smoothed mean drifted: {min_tail}..{max_tail}");
    }

    #[test]
    fn histogram_tracks_full_window_p95_across_spikes() {
        let mut h = AgeHistogram::default();
        for _ in 0..19000 {
            h.record(12.0);
        }
        for _ in 0..1000 {
            h.record(48.0);
        }
        let p95 = h.take_p95().unwrap();
        assert!((11.5..=13.0).contains(&p95), "p95={p95}");
        // Even if the spike is strictly above 95th percentile, a 6% spike pushes p95 up.
        for _ in 0..18000 {
            h.record(12.0);
        }
        for _ in 0..2000 {
            h.record(48.0);
        }
        let p95_spike = h.take_p95().unwrap();
        assert!((47.5..=48.5).contains(&p95_spike), "p95_spike={p95_spike}");
    }
    #[test]
    fn underrun_pads_silence_and_can_resume_audio() {
        let source = source();
        assert!(source.packet(0.1).unwrap().0.iter().all(|b| *b == 0));
        assert_eq!(source.metrics().underrun_packets, 1);
        for _ in 0..FRAMES {
            source.state.lock().unwrap().push_frame(Frame {
                left: 0.01,
                right: 0.01,
                qpc: qpc_ns(),
            });
        }
        assert!(source.packet(0.1).unwrap().0.iter().any(|b| *b != 0));
        assert_eq!(source.metrics().underrun_packets, 1);
    }
    #[test]
    fn trim_to_target_keeps_full_target_cushion_even_with_aged_timestamps() {
        let source = source();
        let old_qpc = qpc_ns().saturating_sub(30_000_000);
        {
            let mut s = source.state.lock().unwrap();
            for _ in 0..(TARGET + 500) {
                s.push_frame(Frame {
                    left: 0.2,
                    right: -0.2,
                    qpc: old_qpc,
                });
            }
        }
        source.trim_to_target();
        assert_eq!(source.state.lock().unwrap().frames.len(), TARGET);
        assert_eq!(source.metrics().dropped_frames, 0);
        let _ = source.packet(1.0).unwrap();
        assert_eq!(source.metrics().underrun_packets, 0);

        // When queue is below target with aged timestamps, trim_to_target must not drop anything.
        {
            let mut s = source.state.lock().unwrap();
            s.frames.clear();
            for _ in 0..100 {
                s.push_frame(Frame {
                    left: 0.1,
                    right: 0.1,
                    qpc: old_qpc,
                });
            }
        }
        source.trim_to_target();
        assert_eq!(source.state.lock().unwrap().frames.len(), 100);
        assert_eq!(source.metrics().dropped_frames, 0);
    }
    #[test]
    fn overflow_and_scheduler_recovery_drop_old_frames_without_failure() {
        let source = source();
        {
            let mut s = source.state.lock().unwrap();
            for _ in 0..CAPACITY + 100 {
                s.push_frame(Frame {
                    left: 0.01,
                    right: 0.01,
                    qpc: 0,
                });
            }
            assert_eq!(s.frames.len(), CAPACITY);
        }
        assert_eq!(source.metrics().dropped_frames, 100);
        source.discard_stale();
        assert_eq!(source.metrics().dropped_frames, (CAPACITY + 100) as u64);
        assert!(source.packet(0.1).unwrap().0.iter().all(|b| *b == 0));
        assert_eq!(source.metrics().underrun_packets, 1);
    }
    #[test]
    fn validate_capture_format_checks_bounds() {
        assert!(validate_capture_format(2, 48000, 3, 32, 8).is_ok());
        assert!(validate_capture_format(2, 44100, 1, 16, 4).is_ok());
        assert!(validate_capture_format(2, 44100, 1, 24, 6).is_ok());
        assert!(validate_capture_format(8, 192000, 1, 32, 32).is_ok());
        assert!(validate_capture_format(0, 48000, 3, 32, 8).is_err());
        assert!(validate_capture_format(9, 48000, 3, 32, 36).is_err());
        assert!(validate_capture_format(2, 4000, 3, 32, 8).is_err());
        assert!(validate_capture_format(2, 48000, 3, 16, 4).is_err());
        assert!(validate_capture_format(2, 48000, 1, 8, 2).is_err());
        assert!(validate_capture_format(2, 48000, 3, 32, 4).is_err());
    }
    #[test]
    fn wait_startup_does_not_hang_on_stuck_worker_or_cancel() {
        let stop_stuck = Arc::new(AtomicBool::new(false));
        let (tx_stuck, rx_stuck) = mpsc::sync_channel::<std::result::Result<(), String>>(1);
        let (done_tx, done_rx) = mpsc::sync_channel::<()>(1);
        let (release_tx, release_rx) = mpsc::channel::<()>();
        let worker = thread::spawn(move || {
            let _done = SignalOnDrop(done_tx);
            let _ = release_rx.recv_timeout(Duration::from_secs(5));
            drop(tx_stuck);
        });
        let started = Instant::now();
        let res = wait_startup(
            &rx_stuck,
            &done_rx,
            &stop_stuck,
            worker,
            None,
            Duration::from_millis(60),
        );
        assert!(res.is_err());
        assert!(stop_stuck.load(Ordering::Acquire));
        assert!(started.elapsed() < Duration::from_secs(2));
        let _ = release_tx.send(());

        let stop_cancel = Arc::new(AtomicBool::new(false));
        let (tx_cancel, rx_cancel) = mpsc::sync_channel::<std::result::Result<(), String>>(1);
        let (done_tx2, done_rx2) = mpsc::sync_channel::<()>(1);
        let cancel = Cancellation::default();
        let cancel_worker = stop_cancel.clone();
        let worker2 = thread::spawn(move || {
            let _done = SignalOnDrop(done_tx2);
            while !cancel_worker.load(Ordering::Acquire) {
                thread::sleep(Duration::from_millis(10));
            }
            drop(tx_cancel);
        });
        cancel.cancel();
        let res2 = wait_startup(
            &rx_cancel,
            &done_rx2,
            &stop_cancel,
            worker2,
            Some(&cancel),
            Duration::from_secs(3),
        );
        assert!(res2.is_err());
        assert!(stop_cancel.load(Ordering::Acquire));
    }
    #[test]
    fn downmix_to_stereo_preserves_stereo_mono_and_surround_channels() {
        assert_eq!(downmix_to_stereo(&[0.4]), (0.4, 0.4));
        assert_eq!(downmix_to_stereo(&[0.25, -0.75]), (0.25, -0.75));
        // 4.0 quad folds rear channels into corresponding sides
        let (ql, qr) = downmix_to_stereo(&[0.0, 0.0, 1.0, 0.0]);
        assert!(ql > 0.3 && qr == 0.0);
        // 5.1 preserves center dialogue on both channels and LFE gently
        let (cl, cr) = downmix_to_stereo(&[0.0, 0.0, 1.0, 0.0, 0.0, 0.0]);
        assert!((cl - cr).abs() < 1e-6 && cl > 0.3);
        let (ll, lr) = downmix_to_stereo(&[0.0, 0.0, 0.0, 1.0, 0.0, 0.0]);
        assert!((ll - lr).abs() < 1e-6 && ll > 0.1 && ll < 0.25);
        // 7.1 folds side and back surrounds without losing them
        let (sl, sr) = downmix_to_stereo(&[0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0]);
        assert!(sl > 0.2 && sr == 0.0);
    }
    #[test]
    fn soft_limit_is_linear_below_knee_and_smoothly_saturates_overshoots() {
        assert_eq!(soft_limit(0.5), 0.5);
        assert_eq!(soft_limit(-0.98), -0.98);
        assert_eq!(soft_limit(f32::NAN), 0.0);
        let over = soft_limit(1.01);
        assert!(over > 0.98 && over < 1.01);
        assert_eq!(soft_limit(1.5), 1.0);
        assert_eq!(soft_limit(-1.5), -1.0);
    }
    #[test]
    fn tpdf_dither_is_unbiased_within_one_lsb_and_silent_on_zero() {
        let mut d = TpdfDither::new(0x1234_5678);
        let mut sum = 0.0f64;
        for _ in 0..20_000 {
            let v = d.next_lsb();
            assert!((-1.0..=1.0).contains(&v));
            sum += f64::from(v);
        }
        assert!((sum / 20_000.0).abs() < 0.03);
        let source = source();
        source.state.lock().unwrap().audio_polish = true;
        let (pcm, _) = source.packet(1.0).unwrap();
        assert!(pcm.iter().all(|&b| b == 0));
    }
    #[test]
    fn underrun_fade_crosses_the_packet_boundary() {
        let source = source();
        let now = qpc_ns();
        {
            let mut state = source.state.lock().unwrap();
            state.audio_polish = true;
            for _ in 0..FRAMES - 1 {
                state.push_frame(Frame { left: 0.8, right: -0.8, qpc: now });
            }
        }

        let (first, _) = source.packet(1.0).unwrap();
        let (second, _) = source.packet(1.0).unwrap();
        let last_left = i16::from_be_bytes([first[(FRAMES - 1) * 4], first[(FRAMES - 1) * 4 + 1]]);
        let first_left = i16::from_be_bytes([second[0], second[1]]);
        let first_right = i16::from_be_bytes([second[2], second[3]]);
        assert!(first_left > 20_000 && first_right < -20_000);
        assert!((i32::from(last_left) - i32::from(first_left)).abs() < 1_000);
        assert!(second[(FADE_FRAMES - 1) * 4..].iter().all(|&byte| byte == 0));
    }

    #[test]
    fn underrun_and_discard_stale_apply_click_free_fades_when_polished() {
        let source = source();
        let now = qpc_ns();
        {
            let mut s = source.state.lock().unwrap();
            s.audio_polish = true;
            for _ in 0..10 {
                s.push_frame(Frame { left: 0.8, right: -0.8, qpc: now });
            }
        }
        let (pcm, _) = source.packet(1.0).unwrap();
        let samples: Vec<i16> = pcm.chunks_exact(2).map(|b| i16::from_be_bytes([b[0], b[1]])).collect();
        // Frame 10 starts fading out from ~26214 instead of snapping straight to 0.
        assert!(samples[20] > 20_000 && samples[20] < 26_214);
        assert!(samples[20 + 62] == 0);
        // Recovery from underrun ramps smoothly back up instead of snapping to full amplitude.
        {
            let mut s = source.state.lock().unwrap();
            for _ in 0..FRAMES {
                s.push_frame(Frame { left: 0.8, right: -0.8, qpc: now });
            }
        }
        let (rec, _) = source.packet(1.0).unwrap();
        let rec_samples: Vec<i16> = rec.chunks_exact(2).map(|b| i16::from_be_bytes([b[0], b[1]])).collect();
        assert!(rec_samples[0].abs() < 2_500);
        assert!(rec_samples[64] > 24_000);
        // discard_stale crossfades kept frames from last_sample instead of leaving a step edge.
        {
            let mut s = source.state.lock().unwrap();
            for _ in 0..CAPACITY {
                s.push_frame(Frame { left: -0.6, right: -0.6, qpc: qpc_ns() });
            }
        }
        source.discard_stale();
        let first_kept = source.state.lock().unwrap().frames.front().copied().unwrap();
        assert!(first_kept.left > 0.0, "expected crossfade from positive anchor, got {}", first_kept.left);
    }
    #[test]
    fn drop_stops_running_worker_cleanly() {
        let stop = Arc::new(AtomicBool::new(false));
        let child_stop = stop.clone();
        let exited = Arc::new(AtomicBool::new(false));
        let child_exited = exited.clone();
        let worker = thread::spawn(move || {
            while !child_stop.load(Ordering::Acquire) {
                thread::sleep(Duration::from_millis(10));
            }
            child_exited.store(true, Ordering::Release);
        });
        let mut lb = source();
        lb.stop = stop;
        lb.worker = Some(worker);
        drop(lb);
        assert!(exited.load(Ordering::Acquire));
    }
}

#[cfg(test)]
mod live_pipeline_sim_tests {
    use super::*;
    use crate::latency::{LatencyProfile, TransitionController};
    use rubato::{
        Resampler, SincFixedIn, SincInterpolationParameters, SincInterpolationType, WindowFunction,
    };

    #[derive(Clone, Copy)]
    struct SimConfig {
        input_rate: u32,
        stream_rate: u32,
        wake_frames: usize,
        setup_ms: u64,
        seconds: u64,
        /// (time_ms, extra_ms) mailbox commands posted while streaming.
        changes: &'static [(u64, u32)],
    }

    #[derive(Default)]
    struct SimReport {
        underrun_packets: u64,
        total_packets: u64,
        max_p95_ms: f64,
        tail_est_ms: Vec<f64>,
        tail_phase: Vec<String>,
        timeline: Vec<(u64, f64, String)>,
        settled_after_s: Option<f64>,
    }

    /// Reproduces the real capture -> resampler -> controller -> packet queue pipeline,
    /// including the case where the WASAPI capture thread runs for a while before the
    /// session thread finishes setup and starts draining packets.
    fn run_sim(cfg: SimConfig) -> SimReport {
        let input_rate = cfg.input_rate;
        let stream_rate = cfg.stream_rate;
        let chunk = choose_resampler_chunk(input_rate, cfg.wake_frames as u32);
        let mut resampler = SincFixedIn::<f32>::new(
            stream_rate as f64 / input_rate as f64,
            1.06,
            SincInterpolationParameters {
                sinc_len: 128,
                f_cutoff: 0.945,
                interpolation: SincInterpolationType::Cubic,
                oversampling_factor: 256,
                window: WindowFunction::BlackmanHarris2,
            },
            chunk,
            2,
        )
        .unwrap();
        let controller = TransitionController::new(
            stream_rate,
            120,
            LatencyProfile::Balanced,
            Some("sim".into()),
        );
        let alg_ms = resampler.output_delay() as f64 * 1000.0 / stream_rate as f64
            + controller.algorithm_delay_ms();
        let extra_atomic = Arc::new(AtomicU32::new(120));
        let mut driver = CaptureLatencyDriver::new(controller, extra_atomic.clone(), 120, alg_ms);
        let mut mb = crate::audio_source::LatencyCommandSnapshot {
            generation: 1,
            extra_ms: 120,
            profile: "balanced".into(),
            request_id: "sim".into(),
        };
        let mut next_change = 0usize;
        let target = (stream_rate as usize * 10 / 1000).max(FRAMES);
        let target_max = (stream_rate as usize * 24 / 1000).max(target);
        let capacity_ms = (MAX_EXTRA_MS as usize + 128).max(120 + 192);
        let mut s = State {
            frames: VecDeque::new(),
            extra_delay_ms: extra_atomic.clone(),
            recovery_depth: None,
            capacity: stream_rate as usize * capacity_ms / 1000,
            target,
            target_min: target,
            learned_floor: target,
            target_max,
            rate: stream_rate,
            last_capture_qpc_ns: 0,
            stable_packets: 0,
            audio_polish: false,
            dither: TpdfDither::new(1),
            last_sample: (0.0, 0.0),
            in_underrun: false,
            fade_in_remaining: 0,
            fade_out_remaining: 0,
            session_base_ms: 120.0,
            commanded_extra_ms: 120,
            prefill_completed: false,
            extra_target_ms: 120.0,
            applied_generation: 1,
            smoothed_queue_frames: 0.0,
            queue_sample_ns: 0,
            queue_last_raw_frames: 0,
            receiver_latency_ms: 120.0,
            algorithm_latency_ms: alg_ms,
            recovery_pending: None,
            latency_ctrl: None,
            error: None,
            metrics: Metrics::default(),
            histogram: AgeHistogram::default(),
        };
        s.metrics.input_rate = input_rate;
        s.metrics.requested_period_frames = cfg.wake_frames as u32;
        s.metrics.actual_period_frames = cfg.wake_frames as u32;
        s.metrics.algorithm_latency_ms = alg_ms;

        let mut input_buf = [vec![0.0f32; chunk], vec![0.0f32; chunk]];
        let mut output_buf = resampler.output_buffer_allocate(true);
        let mut in_l: VecDeque<f32> = VecDeque::new();
        let mut in_r: VecDeque<f32> = VecDeque::new();
        let mut in_t: VecDeque<u64> = VecDeque::new();
        let mut produced: Vec<StereoSample> = Vec::with_capacity(chunk * 2);

        let mut now_ns = 0u64;
        let mut next_wake_ns = 0u64;
        let mut next_pop_ns = 0u64;
        let mut next_poll_ns = cfg.setup_ms * 1_000_000;
        let mut device_ns = 0u64;
        let mut input_frames_total = 0u64;
        let mut streaming_started = false;
        let mut report = SimReport::default();
        let mut win_underruns = 0u64;
        let mut win_ages: Vec<f64> = Vec::new();
        let mut last_sec = 0u64;
        let mut settle_start: Option<u64> = None;
        let duration_ns = cfg.seconds * 1_000_000_000;
        let verbose = std::env::var("SIM_VERBOSE").is_ok();

        while now_ns < duration_ns {
            let t = if streaming_started {
                next_wake_ns.min(next_pop_ns).max(now_ns)
            } else {
                next_wake_ns.min(next_poll_ns).max(now_ns)
            };
            now_ns = t;

            // Session thread: wait until the local queue reaches the prefill target.
            if !streaming_started && now_ns >= next_poll_ns {
                next_poll_ns = now_ns + 2_000_000;
                if s.frames.len() >= s.desired_queue_total_frames(s.user_target_ms())
                    && s.metrics.capture_frames > 0
                {
                    let keep = s.desired_queue_total_frames(s.user_target_ms());
                    while s.frames.len() > keep {
                        s.frames.pop_front();
                    }
                    s.reset_queue_smoothing(now_ns);
                    s.prefill_completed = true;
                    streaming_started = true;
                    next_pop_ns = now_ns;
                    if verbose {
                        println!(
                            "[sim] STREAM_START setup={}ms q_after_trim={:.2}ms desired_q={:.2}ms",
                            cfg.setup_ms,
                            s.frames.len() as f64 * 1000.0 / stream_rate as f64,
                            keep as f64 * 1000.0 / stream_rate as f64
                        );
                    }
                }
            }

            if now_ns >= next_wake_ns {
                let period_ns = cfg.wake_frames as u64 * 1_000_000_000 / input_rate as u64;
                for i in 0..cfg.wake_frames {
                    let idx = (input_frames_total + i as u64) as f64;
                    let v = ((2.0 * std::f64::consts::PI * 440.0 * idx / input_rate as f64).sin()
                        * 0.3) as f32;
                    in_l.push_back(v);
                    in_r.push_back(v * 0.5);
                    in_t.push_back(device_ns + i as u64 * 1_000_000_000 / input_rate as u64);
                }
                device_ns += period_ns;
                input_frames_total += cfg.wake_frames as u64;
                next_wake_ns = now_ns + period_ns;
                s.metrics.capture_frames += cfg.wake_frames as u64;
                s.last_capture_qpc_ns = now_ns;

                while let Some(&(change_ms, extra_ms)) = cfg.changes.get(next_change) {
                    if now_ns < change_ms * 1_000_000 {
                        break;
                    }
                    next_change += 1;
                    mb.generation += 1;
                    mb.extra_ms = extra_ms;
                }
                while in_l.len() >= chunk {
                    let start = in_t[0];
                    for (c, q) in [&mut in_l, &mut in_r].iter_mut().enumerate() {
                        for i in 0..chunk {
                            input_buf[c][i] = q.pop_front().unwrap();
                        }
                    }
                    in_t.drain(..chunk);
                    let now_secs = now_ns as f64 / 1e9;
                    let atomic_ms = extra_atomic.load(Ordering::Relaxed);
                    let plan = driver.plan_chunk(&mut s, &mb, atomic_ms, now_secs, now_ns);
                    let sinc_rel = driver.sinc_relative_ratio(&plan, now_secs);
                    resampler
                        .set_resample_ratio_relative(sinc_rel, true)
                        .unwrap();
                    let (_, written) = resampler
                        .process_into_buffer(&input_buf, &mut output_buf, None)
                        .unwrap();
                    produced.clear();
                    let delay_ns = resampler.output_delay() as u64 * 1_000_000_000
                        / stream_rate as u64;
                    for i in 0..written {
                        let qpc = start.saturating_sub(delay_ns)
                            + i as u64 * chunk as u64 * 1_000_000_000
                                / (input_rate as u64 * written.max(1) as u64);
                        driver.controller.push_input(StereoSample {
                            left: output_buf[0][i],
                            right: output_buf[1][i],
                            qpc_ns: qpc,
                        });
                    }
                    driver.process(now_secs, &plan, &mut produced);
                    if verbose && !produced.is_empty() {
                        let fixed = now_ns.saturating_sub(produced.last().unwrap().qpc_ns) as f64 / 1e6;
                        println!(
                            "[sim] chunk t={:.3}s produced={} q={:.1}ms sm={:.2}ms sinc={:.5} phase={} r={:.4} tgt_extra={:.1} fixed={:.2}ms alg={:.1} err={:.2}",
                            now_secs,
                            produced.len(),
                            s.frames.len() as f64 * 1000.0 / stream_rate as f64,
                            plan.smoothed_queue_frames * 1000.0 / stream_rate as f64,
                            sinc_rel,
                            driver.controller.phase().as_str(),
                            driver.controller.ratio(),
                            driver.controller.target_extra_ms(),
                            fixed,
                            s.algorithm_latency_ms,
                            driver.controller.error_ms(plan.control_queue_frames, plan.base_target_frames)
                        );
                    }
                    driver.finish_chunk(&mut s, now_ns, &plan, &produced);
                }
            }

            if streaming_started && now_ns >= next_pop_ns {
                let mut valid = 0usize;
                let mut front_age = None;
                for k in 0..FRAMES {
                    if let Some(f) = s.frames.pop_front() {
                        if k == 0 {
                            front_age = Some(now_ns.saturating_sub(f.qpc) as f64 / 1e6);
                        }
                        valid += 1;
                    }
                }
                report.total_packets += 1;
                if valid < FRAMES {
                    report.underrun_packets += 1;
                    win_underruns += 1;
                    let capture_active = s.last_capture_qpc_ns > 0
                        && now_ns.saturating_sub(s.last_capture_qpc_ns) <= 50_000_000;
                    if capture_active {
                        let step_1ms = (s.rate as usize / 1000).max(1);
                        let step_2ms = (s.rate as usize / 500).max(1);
                        s.learned_floor = (s.target + step_1ms).min(s.target_max).max(s.learned_floor);
                        s.target = (s.target + step_2ms).min(s.target_max);
                    }
                } else if let Some(age) = front_age {
                    win_ages.push(age);
                }
                s.sample_queue_frames_at(s.frames.len(), now_ns);
                next_pop_ns += FRAMES as u64 * 1_000_000_000 / stream_rate as u64;
            }

            if now_ns >= (last_sec + 1) * 1_000_000_000 {
                last_sec += 1;
                let q_ms = s.frames.len() as f64 * 1000.0 / stream_rate as f64;
                let sm_ms = s.smoothed_queue_frames * 1000.0 / stream_rate as f64;
                let est = s.receiver_latency_ms + sm_ms + s.algorithm_latency_ms;
                win_ages.sort_by(|a, b| a.partial_cmp(b).unwrap());
                let p95 = if win_ages.is_empty() {
                    0.0
                } else {
                    win_ages[(win_ages.len() * 95 / 100).min(win_ages.len() - 1)]
                };
                report.max_p95_ms = report.max_p95_ms.max(p95);
                let phase = driver.controller.phase().as_str().to_owned();
                if streaming_started {
                    if phase == "Stable" {
                        if settle_start.is_none() {
                            settle_start = Some(now_ns);
                        }
                    } else if settle_start.is_none() {
                        // still waiting
                    }
                    report.timeline.push((last_sec, est, phase.clone()));
                    if now_ns > (cfg.seconds - 4) * 1_000_000_000 && cfg.changes.is_empty() {
                        report.tail_est_ms.push(est);
                        report.tail_phase.push(phase.clone());
                    }
                }
                if cfg.seconds <= 30 || verbose {
                    println!(
                        "[sim {}->{} wake={} setup={}] t={:2}s phase={} q={:.1}ms sm={:.1}ms est={:.1}ms underrun={} p95front={:.1}ms r={:.3}",
                        input_rate, stream_rate, cfg.wake_frames, cfg.setup_ms, last_sec, phase, q_ms, sm_ms, est, win_underruns, p95, driver.controller.ratio()
                    );
                }
                win_underruns = 0;
                win_ages.clear();
            }
        }
        if let Some(t) = settle_start {
            report.settled_after_s = Some(t as f64 / 1e9);
        }
        report
    }

    #[test]
    fn driver_internal_retarget_hysteresis_keeps_explicit_commands_immediate() {
        let extra_atomic = Arc::new(AtomicU32::new(80));
        let mut s = State {
            frames: VecDeque::new(),
            extra_delay_ms: extra_atomic.clone(),
            recovery_depth: None,
            capacity: 48_000,
            target: 480,
            target_min: 480,
            learned_floor: 480,
            target_max: 9_600,
            rate: 48_000,
            last_capture_qpc_ns: 0,
            stable_packets: 0,
            audio_polish: false,
            dither: TpdfDither::new(1),
            last_sample: (0.0, 0.0),
            in_underrun: false,
            fade_in_remaining: 0,
            fade_out_remaining: 0,
            session_base_ms: 120.0,
            commanded_extra_ms: 80,
            prefill_completed: true,
            extra_target_ms: 80.0,
            applied_generation: 0,
            smoothed_queue_frames: 0.0,
            queue_sample_ns: 0,
            queue_last_raw_frames: 0,
            receiver_latency_ms: 120.0,
            algorithm_latency_ms: 40.0,
            recovery_pending: None,
            latency_ctrl: None,
            error: None,
            metrics: Metrics::default(),
            histogram: AgeHistogram::default(),
        };
        for i in 0..4_800u64 {
            s.push_frame(Frame { left: 0.0, right: 0.0, qpc: i * 20_000 });
        }
        let controller = TransitionController::new(
            48_000,
            0,
            LatencyProfile::Balanced,
            Some("init".into()),
        );
        let mut driver = CaptureLatencyDriver::new(controller, extra_atomic.clone(), 80, 40.0);
        let mut mb = crate::audio_source::LatencyCommandSnapshot {
            generation: 1,
            extra_ms: 80,
            profile: "balanced".into(),
            request_id: "cmd-0".into(),
        };
        let mut now_secs = 1.0f64;
        let mut now_ns = 1_000_000_000u64;
        let desired_now = |s: &State| s.desired_controller_extra_ms(s.user_target_ms());
        let initial_desired = desired_now(&s);
        driver.plan_chunk(&mut s, &mb, 80, now_secs, now_ns);
        assert_eq!(driver.controller.target_extra_ms(), f64::from(initial_desired));
        let retarget_t0 = driver.last_internal_retarget_secs;

        // 1..3 ms fixed-pipeline jitter must not rebuild trajectory or reset hold.
        let anchor_before_jitter = driver.controller.traj_anchor_for_test();
        for step in 0..20u32 {
            now_secs += 0.02;
            now_ns += 20_000_000;
            let jitter = match step % 6 {
                0 => 2.0,
                1 => -1.0,
                2 => 3.0,
                _ => 0.0,
            };
            s.algorithm_latency_ms = 40.0 + jitter;
            driver.plan_chunk(&mut s, &mb, 80, now_secs, now_ns);
        }
        assert_eq!(driver.last_internal_retarget_secs, retarget_t0);
        assert_eq!(driver.controller.traj_anchor_for_test(), anchor_before_jitter);

        // Cooldown gates full trajectory re-plans for >=5 ms internal drift,
        // and allows a full re-plan once cooldown has elapsed.
        driver.last_internal_retarget_secs = now_secs;
        s.algorithm_latency_ms = 30.0;
        now_secs += 0.05;
        now_ns += 50_000_000;
        let drifted_desired = s.desired_controller_extra_ms(s.user_target_ms());
        assert!(drifted_desired.abs_diff(initial_desired) >= INTERNAL_RETARGET_DEADBAND_MS);
        let anchor_before_cooldown = driver.controller.traj_anchor_for_test();
        driver.plan_chunk(&mut s, &mb, 80, now_secs, now_ns);
        assert!((driver.last_internal_retarget_secs - (now_secs - 0.05)).abs() < 1e-6);
        assert_eq!(driver.controller.traj_anchor_for_test(), anchor_before_cooldown);
        assert_eq!(driver.controller.target_extra_ms(), f64::from(drifted_desired));

        now_secs += INTERNAL_RETARGET_COOLDOWN_SECS + 0.05;
        now_ns += 1_850_000_000;
        driver.plan_chunk(&mut s, &mb, 80, now_secs, now_ns);
        assert!((driver.last_internal_retarget_secs - now_secs).abs() < 1e-6);
        assert_eq!(driver.controller.target_extra_ms(), f64::from(drifted_desired));

        // Explicit mailbox user command 50 ms later bypasses cooldown immediately.
        now_secs += 0.05;
        now_ns += 50_000_000;
        mb.generation += 1;
        mb.extra_ms = 160;
        mb.request_id = "cmd-user".into();
        driver.plan_chunk(&mut s, &mb, 160, now_secs, now_ns);
        let expected_user = s.desired_controller_extra_ms(s.session_base_ms + 160.0);
        assert_eq!(driver.controller.target_extra_ms(), f64::from(expected_user));
        assert_eq!(driver.controller.request_id(), Some("cmd-user"));
        assert_eq!(driver.current_applied_generation, mb.generation);
        assert!((driver.last_internal_retarget_secs - now_secs).abs() < 1e-6);

        // Atomic-only user change also bypasses cooldown immediately.
        now_secs += 0.05;
        now_ns += 50_000_000;
        driver.plan_chunk(&mut s, &mb, 200, now_secs, now_ns);
        let expected_atomic = s.desired_controller_extra_ms(s.session_base_ms + 200.0);
        assert_eq!(driver.controller.target_extra_ms(), f64::from(expected_atomic));
        assert_eq!(driver.commanded_extra_ms, 200);
        assert!((driver.last_internal_retarget_secs - now_secs).abs() < 1e-6);
    }

    #[test]
    fn sim_live_pipeline_startup() {
        let scenarios = [
            SimConfig { input_rate: 48000, stream_rate: 44100, wake_frames: 480, setup_ms: 600, seconds: 14, changes: &[] },
            SimConfig { input_rate: 48000, stream_rate: 44100, wake_frames: 480, setup_ms: 2500, seconds: 14, changes: &[] },
            SimConfig { input_rate: 48000, stream_rate: 44100, wake_frames: 192, setup_ms: 800, seconds: 14, changes: &[] },
            SimConfig { input_rate: 48000, stream_rate: 44100, wake_frames: 1200, setup_ms: 1200, seconds: 14, changes: &[] },
            SimConfig { input_rate: 48000, stream_rate: 48000, wake_frames: 480, setup_ms: 1500, seconds: 14, changes: &[] },
        ];
        let mut failures = Vec::new();
        for cfg in scenarios {
            let r = run_sim(cfg);
            let label = format!(
                "{}->{} wake={} setup={}ms",
                cfg.input_rate, cfg.stream_rate, cfg.wake_frames, cfg.setup_ms
            );
            println!(
                "[summary] {label}: underruns={}/{} max_p95={:.1}ms tail_phase={:?} tail_est={:.2?} settled_after={:?}",
                r.underrun_packets, r.total_packets, r.max_p95_ms, r.tail_phase, r.tail_est_ms, r.settled_after_s
            );
            if r.underrun_packets > 0 {
                failures.push(format!("{label}: underruns={}", r.underrun_packets));
            }
            if r.tail_phase.iter().any(|p| p != "Stable") {
                failures.push(format!("{label}: tail_phase={:?}", r.tail_phase));
            }
            if r.settled_after_s.is_none_or(|t| t > 8.0) {
                failures.push(format!("{label}: settled_after={:?}", r.settled_after_s));
            }
            if r.tail_est_ms.iter().any(|est| (est - 240.0).abs() > 1.0) {
                failures.push(format!("{label}: tail_est={:?}", r.tail_est_ms));
            }
            // Receiver base 120 ms + local residence target 120 ms; a packet spans ~8 ms.
            if r.max_p95_ms > 160.0 {
                failures.push(format!("{label}: max_p95_front_age={:.1}ms", r.max_p95_ms));
            }
        }
        assert!(failures.is_empty(), "pipeline simulation regressions: {failures:#?}");
    }

    #[test]
    fn sim_live_pipeline_target_changes() {
        let cfg = SimConfig {
            input_rate: 48000,
            stream_rate: 44100,
            wake_frames: 480,
            setup_ms: 600,
            seconds: 22,
            changes: &[(5000, 180), (11000, 60), (16000, 40)],
        };
        let r = run_sim(cfg);
        println!(
            "[summary] target changes: underruns={}/{} max_p95={:.1}ms timeline={:?}",
            r.underrun_packets, r.total_packets, r.max_p95_ms, r.timeline
        );
        assert_eq!(r.underrun_packets, 0, "target changes must stay seamless");
        let at = |sec: u64| {
            let (_, est, phase) = r
                .timeline
                .iter()
                .find(|(t, _, _)| *t == sec)
                .unwrap_or_else(|| panic!("missing second {sec}"));
            (*est, phase.as_str())
        };
        // Startup 240 ms target has settled before the first change.
        let (est, phase) = at(4);
        assert_eq!(phase, "Stable");
        assert!((est - 240.0).abs() <= 1.0, "startup est={est}");
        // 240 -> 300 ms raised smoothly.
        let (est, phase) = at(10);
        assert_eq!(phase, "Stable");
        assert!((est - 300.0).abs() <= 1.0, "raised est={est}");
        // 300 -> 180 ms downward reaches target now that fixed pipeline overhead is lower.
        let (est, phase) = at(15);
        assert_eq!(phase, "Stable");
        assert!((est - 180.0).abs() <= 1.5, "lowered est={est}");
        // 180 -> 160 ms still stays above the floor and converges.
        let (est, phase) = at(21);
        assert_eq!(phase, "Stable");
        assert!((est - 160.0).abs() <= 1.5, "deeply lowered est={est}");
    }
}
