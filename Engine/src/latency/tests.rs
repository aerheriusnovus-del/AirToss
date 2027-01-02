use super::{
    LatencyPhase, LatencyProfile, StereoSample, TransitionController, WarpBackend, MAX_EXTRA_MS,
};
use std::collections::VecDeque;
use std::f64::consts::PI;

#[derive(Clone, Copy, Debug)]
enum SourceKind {
    Silence,
    Tone440,
    Music,
    NoiseRms001,
}

fn hash_uniform(i: i64) -> f32 {
    let mut x = (i as u64).wrapping_add(0x9E37_79B9_7F4A_7C15);
    x = (x ^ (x >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    x = (x ^ (x >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    x ^= x >> 31;
    ((x >> 40) as f64 / (1u32 << 24) as f64 - 0.5) as f32
}

fn source_mono(kind: SourceKind, pos: f64, rate: u32) -> f32 {
    let t = pos / rate as f64;
    match kind {
        SourceKind::Silence => 0.0,
        SourceKind::Tone440 => (2.0 * PI * 440.0 * t).sin() as f32 * 0.3,
        SourceKind::Music => {
            let env = 0.65 + 0.35 * (2.0 * PI * 0.9 * t).sin();
            ((2.0 * PI * 196.0 * t).sin() * 0.22
                + (2.0 * PI * 293.66 * t + 0.4).sin() * 0.16
                + (2.0 * PI * 440.0 * t + 1.1).sin() * 0.12
                + (2.0 * PI * 659.25 * t + 2.2).sin() * 0.08)
                as f32 * env as f32
        }
        SourceKind::NoiseRms001 => {
            let i = pos.floor() as i64;
            let f = (pos - i as f64) as f32;
            let a = 0.01732f32;
            (hash_uniform(i) * (1.0 - f) + hash_uniform(i + 1) * f) * a
        }
    }
}

fn source_stereo(kind: SourceKind, pos: f64, rate: u32, stereo_shift: i64) -> (f32, f32) {
    let l = source_mono(kind, pos, rate);
    let r = source_mono(kind, pos - stereo_shift as f64, rate);
    (l, r)
}

struct Sim {
    rate: u32,
    queue: VecDeque<StereoSample>,
    base_frames: usize,
    clock_ppm: f64,
    src_frontier: f64,
    next_sinc_src_pos: f64,
    now: f64,
    cons_acc: f64,
    src_kind: SourceKind,
    stereo_shift: i64,
    packet_mode: bool,
    packet_acc: f64,
    record_input: bool,
    pushed_log: Vec<StereoSample>,
}

impl Sim {
    fn new(rate: u32, initial_extra_ms: u32, src_kind: SourceKind) -> Self {
        let base_frames = rate as usize * 60 / 1000;
        let init_extra = (initial_extra_ms as f64 * rate as f64 / 1000.0).round() as usize;
        let mut queue = VecDeque::with_capacity(base_frames + init_extra + rate as usize);
        for i in 0..(base_frames + init_extra) {
            queue.push_back(StereoSample {
                left: 0.0,
                right: 0.0,
                qpc_ns: (i as u64) * (1_000_000_000u64 / rate as u64),
            });
        }
        Self {
            rate,
            queue,
            base_frames,
            clock_ppm: 0.0,
            src_frontier: 0.0,
            next_sinc_src_pos: 0.0,
            now: 0.0,
            cons_acc: 0.0,
            src_kind,
            stereo_shift: 0,
            packet_mode: false,
            packet_acc: 0.0,
            record_input: false,
            pushed_log: Vec::new(),
        }
    }

    fn extra_frames(&self) -> f64 {
        self.queue.len() as f64 - self.base_frames as f64
    }

    fn err_ms(&self, ctrl: &TransitionController) -> f64 {
        ctrl.error_ms(self.queue.len(), self.base_frames)
    }

    fn step(&mut self, ctrl: &mut TransitionController, dt: f64, log: &mut Vec<StereoSample>) {
        let sinc_rel = ctrl.sinc_relative_ratio(self.extra_frames(), self.now);
        let s = if sinc_rel.is_finite() && sinc_rel > 0.2 {
            sinc_rel
        } else {
            1.0
        };
        let n_src = self.rate as f64 * (1.0 + self.clock_ppm * 1e-6) * dt;
        self.src_frontier += n_src;
        let step_src = 1.0 / s;
        let mut guard = 0usize;
        while self.next_sinc_src_pos <= self.src_frontier && guard < 100_000 {
            guard += 1;
            let (l, r) = source_stereo(self.src_kind, self.next_sinc_src_pos, self.rate, self.stereo_shift);
            let qpc = (self.next_sinc_src_pos.max(0.0) * 1e9 / self.rate as f64).round() as u64;
            let s = StereoSample { left: l, right: r, qpc_ns: qpc };
            ctrl.push_input(s);
            if self.record_input {
                self.pushed_log.push(s);
            }
            self.next_sinc_src_pos += step_src;
        }

        let mut produced = Vec::with_capacity(1024);
        ctrl.process(self.now, self.queue.len(), self.base_frames, &mut produced);
        for s in produced {
            self.queue.push_back(s);
            log.push(s);
        }

        if self.packet_mode {
            self.packet_acc += self.rate as f64 * dt;
            while self.packet_acc >= 352.0 {
                self.packet_acc -= 352.0;
                for _ in 0..352 {
                    if self.queue.pop_front().is_none() {
                        break;
                    }
                }
            }
        } else {
            self.cons_acc += self.rate as f64 * dt;
            let n = self.cons_acc.floor() as usize;
            self.cons_acc -= n as f64;
            for _ in 0..n {
                if self.queue.pop_front().is_none() {
                    break;
                }
            }
        }
        self.now += dt;
    }

    fn run_for(&mut self, ctrl: &mut TransitionController, dur: f64, dt: f64, log: &mut Vec<StereoSample>) {
        let end = self.now + dur;
        while self.now < end - 1e-9 {
            self.step(ctrl, dt, log);
        }
    }
}

fn stereo_lag(l_out: &[StereoSample]) -> i64 {
    if l_out.len() < 2000 {
        return 0;
    }
    let start = l_out.len() / 4;
    let end = l_out.len() - l_out.len() / 4;
    let mut best_lag = 0i64;
    let mut best_val = f64::NEG_INFINITY;
    for lag in -30i64..=30i64 {
        let mut acc = 0.0f64;
        let a0 = start.max(40);
        let a1 = end.saturating_sub(40);
        for i in a0..a1 {
            let j = i as i64 - lag;
            if j >= 0 && (j as usize) < l_out.len() {
                acc += l_out[i].left as f64 * l_out[j as usize].right as f64;
            }
        }
        if acc > best_val {
            best_val = acc;
            best_lag = lag;
        }
    }
    best_lag
}

struct ConvResult {
    to_1ms: f64,
    to_stable: f64,
    stable: bool,
}

fn converge(
    sim: &mut Sim,
    ctrl: &mut TransitionController,
    max_secs: f64,
    dt: f64,
    log: &mut Vec<StereoSample>,
) -> ConvResult {
    let t0 = sim.now;
    let mut to_1ms = None;
    let mut to_stable = None;
    while sim.now - t0 < max_secs {
        sim.step(ctrl, dt, log);
        let e = sim.err_ms(ctrl).abs();
        if to_1ms.is_none() && e <= 1.0 {
            to_1ms = Some(sim.now - t0);
        }
        if ctrl.phase() == LatencyPhase::Stable {
            to_stable = Some(sim.now - t0);
            break;
        }
    }
    ConvResult {
        to_1ms: to_1ms.unwrap_or(max_secs + 1.0),
        to_stable: to_stable.unwrap_or(max_secs + 1.0),
        stable: to_stable.is_some(),
    }
}

#[test]
fn api_strings_and_profiles() {
    assert_eq!(MAX_EXTRA_MS, 2000);
    assert_eq!(LatencyProfile::parse("Quality"), Some(LatencyProfile::Quality));
    assert_eq!(LatencyProfile::parse("BALANCED"), Some(LatencyProfile::Balanced));
    assert_eq!(LatencyProfile::parse("fast"), Some(LatencyProfile::Fast));
    assert_eq!(LatencyProfile::parse("Gentle"), Some(LatencyProfile::Gentle));
    assert_eq!(LatencyProfile::parse("Resample"), Some(LatencyProfile::Resample));
    assert_eq!(LatencyProfile::parse("nope"), None);
    for (p, s, md) in [
        (LatencyProfile::Quality, "quality", 0.025),
        (LatencyProfile::Balanced, "balanced", 0.05),
        (LatencyProfile::Fast, "fast", 0.10),
        (LatencyProfile::Gentle, "gentle", 0.012),
        (LatencyProfile::Resample, "resample", 0.05),
    ] {
        assert_eq!(p.as_str(), s);
        assert!((p.max_ratio_delta() - md).abs() < 1e-12);
    }
    assert_eq!(WarpBackend::TimeStretch.as_str(), "time_stretch");
    assert_eq!(WarpBackend::Resample.as_str(), "resample");
    assert_eq!(WarpBackend::Silence.as_str(), "silence");
    for (ph, s) in [
        (LatencyPhase::Idle, "Idle"),
        (LatencyPhase::Prefilling, "Prefilling"),
        (LatencyPhase::Stable, "Stable"),
        (LatencyPhase::Transitioning, "Transitioning"),
        (LatencyPhase::Reconfiguring, "Reconfiguring"),
        (LatencyPhase::Recovering, "Recovering"),
        (LatencyPhase::Failed, "Failed"),
    ] {
        assert_eq!(ph.as_str(), s);
    }
}

#[test]
fn test2_unity_transparency_and_constant_algorithm_delay() {
    let rate = 48_000u32;
    let mut sim = Sim::new(rate, 120, SourceKind::Music);
    let mut ctrl = TransitionController::new(rate, 120, LatencyProfile::Balanced, None);
    let d = ctrl.algorithm_delay_ms();
    let delay_samples = (d * rate as f64 / 1000.0).round() as usize;
    assert_eq!(ctrl.phase(), LatencyPhase::Prefilling);

    sim.record_input = true;
    let mut out_log: Vec<StereoSample> = Vec::new();
    let dt = 0.002;
    sim.run_for(&mut ctrl, 2.0, dt, &mut out_log);
    assert!(out_log.len() > 40_000);
    assert!(sim.pushed_log.len() > out_log.len() + delay_samples + 16);
    let mut max_err = 0.0f32;
    for i in 0..(out_log.len() - delay_samples - 16) {
        let src = sim.pushed_log[i + delay_samples];
        max_err = max_err.max((out_log[i].left - src.left).abs());
        max_err = max_err.max((out_log[i].right - src.right).abs());
    }
    sim.record_input = false;
    println!("1.0x max sample error = {max_err:.3e} (algorithm delay = {d:.3} ms, {delay_samples} frames)");
    assert!(max_err < 1e-3, "1.0x max error too large: {max_err}");

    ctrl.mark_prefilled();
    for (target, prof) in [
        (300, LatencyProfile::Quality),
        (80, LatencyProfile::Fast),
        (260, LatencyProfile::Resample),
        (120, LatencyProfile::Balanced),
    ] {
        let now = sim.now;
        let extra = sim.extra_frames();
        ctrl.set_target(target, prof, Some(format!("p-{target}")), extra, now);
        sim.run_for(&mut ctrl, 0.9, dt, &mut out_log);
        assert!((ctrl.algorithm_delay_ms() - d).abs() < 1e-12);
        assert!(ctrl.ratio().is_finite());
    }
    assert!((ctrl.algorithm_delay_ms() - d).abs() < 1e-12);
}

#[test]
fn test3_120_240_balanced_44k_48k() {
    let mut summary = Vec::new();
    for rate in [44_100u32, 48_000u32] {
        for (from, to) in [(120u32, 240u32), (240u32, 120u32)] {
            let mut sim = Sim::new(rate, from, SourceKind::Music);
            sim.stereo_shift = 5;
            let mut ctrl = TransitionController::new(rate, from, LatencyProfile::Balanced, Some("init".into()));
            let mut log = Vec::new();
            sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
            ctrl.mark_prefilled();
            sim.run_for(&mut ctrl, 0.5, 0.002, &mut log);
            let mut g = 0.0;
            while ctrl.phase() != LatencyPhase::Stable && g < 8.0 {
                sim.run_for(&mut ctrl, 0.1, 0.002, &mut log);
                g += 0.1;
            }
            assert_eq!(ctrl.phase(), LatencyPhase::Stable);
            log.clear();

            let now = sim.now;
            let extra = sim.extra_frames();
            ctrl.set_target(to, LatencyProfile::Balanced, Some(format!("{from}-{to}")), extra, now);
            assert_eq!(ctrl.request_id(), Some(format!("{from}-{to}").as_str()));
            assert!(ctrl.is_transitioning());

            let mut trans_log = Vec::new();
            let res = converge(&mut sim, &mut ctrl, 4.0, 0.002, &mut trans_log);
            let saw_during = res.to_stable > 0.5;
            assert!(saw_during);
            assert_eq!(ctrl.backend(), WarpBackend::TimeStretch);
            assert_eq!(ctrl.request_id(), Some(format!("{from}-{to}").as_str()));
            let lag = stereo_lag(&trans_log);
            let mut mid_log = Vec::new();
            sim.run_for(&mut ctrl, 0.2, 0.002, &mut mid_log);
            summary.push(format!("{rate}Hz {from}->{to}: to_1ms={:.3}s to_stable={:.3}s stable_ok={} lag={lag}",
                res.to_1ms, res.to_stable, res.stable));
            assert!(res.to_1ms <= 3.0, "{rate}Hz {from}->{to} to_1ms={}", res.to_1ms);
            assert!(res.stable && res.to_stable <= 3.6, "{rate}Hz {from}->{to} to_stable={}", res.to_stable);
            assert_eq!(lag.abs(), 5, "stereo relative offset changed: lag={lag}");
        }
    }
    for line in summary {
        println!("{line}");
    }
}

#[test]
fn test4_large_swings() {
    {
        let mut sim = Sim::new(48_000, 120, SourceKind::Music);
        let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("init".into()));
        let mut log = Vec::new();
        sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
        ctrl.mark_prefilled();
        let mut g = 0.0;
        while ctrl.phase() != LatencyPhase::Stable && g < 8.0 {
            sim.run_for(&mut ctrl, 0.1, 0.002, &mut log);
            g += 0.1;
        }
        log.clear();
        let now = sim.now;
        let extra = sim.extra_frames();
        ctrl.set_target(500, LatencyProfile::Balanced, Some("120-500".into()), extra, now);
        let res = converge(&mut sim, &mut ctrl, 10.0, 0.002, &mut log);
        println!("120->500 Balanced: to_1ms={:.3}s to_stable={:.3}s", res.to_1ms, res.to_stable);
        assert!(res.to_1ms <= 8.5);
        assert!(res.stable && res.to_stable <= 9.0);
        assert!(sim.err_ms(&ctrl).abs() <= 1.0);
    }
    {
        let mut sim = Sim::new(48_000, 500, SourceKind::Music);
        let mut ctrl = TransitionController::new(48_000, 500, LatencyProfile::Fast, Some("init".into()));
        let mut log = Vec::new();
        sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
        ctrl.mark_prefilled();
        let mut g = 0.0;
        while ctrl.phase() != LatencyPhase::Stable && g < 10.0 {
            sim.run_for(&mut ctrl, 0.1, 0.002, &mut log);
            g += 0.1;
        }
        log.clear();
        let now = sim.now;
        let extra = sim.extra_frames();
        ctrl.set_target(2000, LatencyProfile::Fast, Some("500-2000".into()), extra, now);
        let res = converge(&mut sim, &mut ctrl, 30.0, 0.004, &mut log);
        println!("500->2000 Fast: to_1ms={:.3}s to_stable={:.3}s", res.to_1ms, res.to_stable);
        assert!(res.stable);
        assert!(sim.err_ms(&ctrl).abs() <= 1.0);
        assert_eq!(ctrl.target_extra_ms(), 2000.0);
    }
}

#[test]
fn test5_mid_reverse_and_drift_freeze() {
    let mut sim = Sim::new(48_000, 120, SourceKind::Music);
    let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("init".into()));
    let mut log = Vec::new();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
    ctrl.mark_prefilled();
    let mut g = 0.0;
    while ctrl.phase() != LatencyPhase::Stable && g < 8.0 {
        sim.run_for(&mut ctrl, 0.1, 0.002, &mut log);
        g += 0.1;
    }
    log.clear();

    let now = sim.now;
    let extra = sim.extra_frames();
    ctrl.set_target(500, LatencyProfile::Balanced, Some("up".into()), extra, now);
    sim.run_for(&mut ctrl, 3.8, 0.002, &mut log);
    let drift_before = ctrl.drift_ppm();
    assert!(ctrl.is_transitioning());
    sim.run_for(&mut ctrl, 0.2, 0.002, &mut log);
    assert!(ctrl.is_transitioning());
    assert_eq!(drift_before, ctrl.drift_ppm());

    let extra_now = sim.extra_frames();
    ctrl.set_target(120, LatencyProfile::Balanced, Some("down-reverse".into()), extra_now, sim.now);
    assert_eq!(ctrl.request_id(), Some("down-reverse"));
    let t_rev = sim.now;
    let res = converge(&mut sim, &mut ctrl, 10.0, 0.002, &mut log);
    println!("mid reverse 500-half->120: to_1ms={:.3}s to_stable={:.3}s", res.to_1ms, res.to_stable);
    assert!(res.stable && res.to_stable <= 6.0);
    assert!(sim.err_ms(&ctrl).abs() <= 1.0);
    assert!(sim.extra_frames() < 150.0 * 48.0 && sim.extra_frames() > 90.0 * 48.0);
    let _ = t_rev;
}

#[test]
fn test6_newest_wins_drag() {
    let mut sim = Sim::new(48_000, 120, SourceKind::Music);
    let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("old-0".into()));
    let mut log = Vec::new();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
    ctrl.mark_prefilled();
    sim.run_for(&mut ctrl, 1.0, 0.002, &mut log);

    let targets = [200u32, 350, 80, 420, 150, 600, 90, 300, 450, 260];
    for (i, target) in targets.iter().enumerate() {
        let now = sim.now;
        let extra = sim.extra_frames();
        let id = format!("req-{i}");
        ctrl.set_target(*target, LatencyProfile::Balanced, Some(id.clone()), extra, now);
        assert_eq!(ctrl.request_id(), Some(id.as_str()));
        assert_eq!(ctrl.target_extra_ms(), *target as f64);
        sim.run_for(&mut ctrl, 0.1, 0.002, &mut log);
    }
    assert_eq!(ctrl.request_id(), Some("req-9"));
    let res = converge(&mut sim, &mut ctrl, 12.0, 0.002, &mut log);
    assert!(res.stable, "drag never stabilized");
    assert_eq!(ctrl.request_id(), Some("req-9"));
    assert_eq!(ctrl.target_extra_ms(), 260.0);
    assert!(sim.err_ms(&ctrl).abs() <= 1.0);
}

fn estimate_freq_zero_cross(samples: &[f32], rate: u32) -> f64 {
    let mut crossings = Vec::new();
    for i in 0..samples.len().saturating_sub(1) {
        let a = samples[i];
        let b = samples[i + 1];
        if a <= 0.0 && b > 0.0 {
            let frac = -a / (b - a).max(1e-20);
            crossings.push(i as f64 + frac as f64);
        }
    }
    if crossings.len() < 4 {
        return 0.0;
    }
    let span = crossings[crossings.len() - 1] - crossings[0];
    let cycles = (crossings.len() - 1) as f64;
    rate as f64 * cycles / span
}

#[test]
fn test7_pitch_440_preserved() {
    let rate = 48_000u32;
    let mut sim = Sim::new(rate, 120, SourceKind::Tone440);
    let mut ctrl = TransitionController::new(rate, 120, LatencyProfile::Balanced, Some("init".into()));
    let mut log = Vec::new();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
    ctrl.mark_prefilled();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);

    log.clear();
    let now = sim.now;
    let extra = sim.extra_frames();
    ctrl.set_target(500, LatencyProfile::Balanced, Some("pitch".into()), extra, now);
    // Collect middle of transition excluding first and last 100ms.
    let mut mid_samples: Vec<StereoSample> = Vec::new();
    while sim.now < now + 7.2 {
        let start_len = log.len();
        sim.step(&mut ctrl, 0.002, &mut log);
        if sim.now >= now + 0.5 {
            mid_samples.extend_from_slice(&log[start_len..]);
        }
    }
    let l: Vec<f32> = mid_samples.iter().map(|s| s.left).collect();
    let f = estimate_freq_zero_cross(&l, rate);
    let cents = 1200.0 * (f / 440.0).log2();
    println!("440Hz transition mid measured freq={f:.4}Hz cents={cents:.4}");
    assert!(cents.abs() < 5.0);
}

#[test]
fn test8_stereo_phase_preserved() {
    let rate = 48_000u32;
    let mut sim = Sim::new(rate, 120, SourceKind::Music);
    sim.stereo_shift = 5;
    let mut ctrl = TransitionController::new(rate, 120, LatencyProfile::Balanced, Some("init".into()));
    let mut log = Vec::new();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
    ctrl.mark_prefilled();
    sim.run_for(&mut ctrl, 1.0, 0.002, &mut log);

    log.clear();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
    let base_lag = stereo_lag(&log);
    assert_eq!(base_lag.abs(), 5);

    log.clear();
    let now = sim.now;
    let extra = sim.extra_frames();
    ctrl.set_target(300, LatencyProfile::Balanced, Some("sp".into()), extra, now);
    let mut trans_samples = Vec::new();
    while sim.now < now + 1.6 {
        sim.step(&mut ctrl, 0.002, &mut trans_samples);
    }
    let during_lag = stereo_lag(&trans_samples);
    let res = converge(&mut sim, &mut ctrl, 4.0, 0.002, &mut trans_samples);
    assert!(res.stable);
    log.clear();
    sim.run_for(&mut ctrl, 0.6, 0.002, &mut log);
    let after_lag = stereo_lag(&log);
    println!("stereo lags base={base_lag} during={during_lag} after={after_lag}");
    assert_eq!(during_lag, base_lag);
    assert_eq!(after_lag, base_lag);
}

fn wait_initial_stable(sim: &mut Sim, ctrl: &mut TransitionController, log: &mut Vec<StereoSample>) {
    sim.run_for(ctrl, 0.8, 0.002, log);
    ctrl.mark_prefilled();
    let mut g = 0.0;
    while ctrl.phase() != LatencyPhase::Stable && g < 10.0 {
        sim.run_for(ctrl, 0.1, 0.002, log);
        g += 0.1;
    }
    assert_eq!(ctrl.phase(), LatencyPhase::Stable, "initial stable not reached err={}", sim.err_ms(ctrl));
}

#[test]
fn test9_silence_and_noise_use_smooth_time_stretch() {
    // Silence-insert fast path is disabled: pure silence transitions use WSOLA/Sinc.
    {
        let mut sim = Sim::new(48_000, 120, SourceKind::Silence);
        let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("init".into()));
        let mut log = Vec::new();
        wait_initial_stable(&mut sim, &mut ctrl, &mut log);
        sim.run_for(&mut ctrl, 0.4, 0.002, &mut log);
        log.clear();

        let now = sim.now;
        let extra = sim.extra_frames();
        ctrl.set_target(240, LatencyProfile::Balanced, Some("sil-up".into()), extra, now);
        assert_eq!(ctrl.backend(), WarpBackend::TimeStretch);
        let res = converge(&mut sim, &mut ctrl, 5.0, 0.002, &mut log);
        assert!(res.stable, "silence input stretch failed to stabilize err={}", sim.err_ms(&ctrl));
        assert_eq!(ctrl.backend(), WarpBackend::TimeStretch);

        log.clear();
        let now = sim.now;
        let extra = sim.extra_frames();
        ctrl.set_target(120, LatencyProfile::Balanced, Some("sil-down".into()), extra, now);
        assert_eq!(ctrl.backend(), WarpBackend::TimeStretch);
        let res2 = converge(&mut sim, &mut ctrl, 5.0, 0.002, &mut log);
        assert!(res2.stable, "silence input shorten failed err={}", sim.err_ms(&ctrl));
        assert!(sim.err_ms(&ctrl).abs() <= 1.0);
    }

    // Noise floor RMS ~0.01 uses time stretch and converges without any silence channel.
    {
        let mut sim = Sim::new(48_000, 120, SourceKind::NoiseRms001);
        let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("init".into()));
        let mut log = Vec::new();
        sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
        ctrl.mark_prefilled();
        sim.run_for(&mut ctrl, 1.2, 0.002, &mut log);
        log.clear();
        let now = sim.now;
        let extra = sim.extra_frames();
        ctrl.set_target(240, LatencyProfile::Balanced, Some("noise-up".into()), extra, now);
        assert_eq!(ctrl.backend(), WarpBackend::TimeStretch);
        let res = converge(&mut sim, &mut ctrl, 4.0, 0.002, &mut log);
        assert!(res.stable, "noise transition failed to stabilize");
    }
}

#[test]
fn test10_boundaries_recovery_and_extremes() {
    let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("init".into()));
    let d0 = ctrl.algorithm_delay_ms();
    assert!(d0 > 0.0 && d0.is_finite());
    assert!(ctrl.preroll_frames() > 0);
    assert_eq!(ctrl.drift_ppm(), 0.0);

    // Empty input process must never panic or emit unbounded data.
    let mut out = Vec::new();
    for i in 0..200 {
        let now = i as f64 * 0.01;
        ctrl.process(now, 0, 2880, &mut out);
        assert!(out.is_empty());
        assert!(ctrl.sinc_relative_ratio(0.0, now).is_finite());
        assert!(ctrl.eta_ms(0, 2880).is_finite() && ctrl.eta_ms(0, 2880) >= 0.0);
    }

    ctrl.mark_recovering("queue-overflow");
    assert_eq!(ctrl.phase(), LatencyPhase::Recovering);
    assert_eq!(ctrl.failure_reason(), Some("queue-overflow"));
    ctrl.process(3.0, 500, 2880, &mut out);
    assert_eq!(ctrl.phase(), LatencyPhase::Recovering);
    ctrl.clear_recovery(100.0, 3.1);
    assert_ne!(ctrl.phase(), LatencyPhase::Recovering);
    assert_eq!(ctrl.failure_reason(), None);

    for (i, prof) in [
        LatencyProfile::Quality,
        LatencyProfile::Balanced,
        LatencyProfile::Fast,
        LatencyProfile::Gentle,
        LatencyProfile::Resample,
        LatencyProfile::Balanced,
    ].iter().enumerate() {
        let extra = (i as f64) * 100.0;
        ctrl.set_target(if i % 2 == 0 { 0 } else { 2000 }, *prof, None, extra, 4.0 + i as f64 * 0.1);
        assert!((ctrl.algorithm_delay_ms() - d0).abs() < 1e-12);
        assert_eq!(ctrl.rate(), 48_000);
        assert_eq!(ctrl.profile(), *prof);
    }

    ctrl.set_target(0, LatencyProfile::Quality, Some("z".into()), 0.0, 10.0);
    assert_eq!(ctrl.target_extra_ms(), 0.0);
    assert_eq!(ctrl.request_id(), Some("z"));
    ctrl.set_target(2000, LatencyProfile::Fast, Some("m".into()), 0.0, 10.5);
    assert_eq!(ctrl.target_extra_ms(), 2000.0);
    assert_eq!(ctrl.request_id(), Some("m"));
    ctrl.set_target(u32::MAX, LatencyProfile::Balanced, None, f64::NAN, f64::NAN);
    assert_eq!(ctrl.target_extra_ms(), MAX_EXTRA_MS as f64);
    assert_eq!(ctrl.request_id(), None);
}

#[test]
fn resample_profile_and_drift_freeze_behavior() {
    let mut sim = Sim::new(48_000, 120, SourceKind::Music);
    sim.clock_ppm = 100.0;
    let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Resample, Some("init".into()));
    let mut log = Vec::new();
    sim.run_for(&mut ctrl, 0.8, 0.002, &mut log);
    ctrl.mark_prefilled();
    let mut g = 0.0;
    while ctrl.phase() != LatencyPhase::Stable && g < 8.0 {
        sim.run_for(&mut ctrl, 0.1, 0.002, &mut log);
        g += 0.1;
    }
    assert_eq!(ctrl.phase(), LatencyPhase::Stable);
    assert_eq!(ctrl.backend(), WarpBackend::TimeStretch);

    log.clear();
    let now = sim.now;
    let extra = sim.extra_frames();
    ctrl.set_target(240, LatencyProfile::Resample, Some("res".into()), extra, now);
    let mut saw_resample = false;
    let mut max_ratio_dev = 0.0f64;
    for _ in 0..500 {
        let s = ctrl.sinc_relative_ratio(sim.extra_frames(), sim.now);
        assert!((s - 1.0).abs() <= 0.05 + 1e-9);
        sim.step(&mut ctrl, 0.002, &mut log);
        if ctrl.phase() == LatencyPhase::Transitioning {
            if ctrl.backend() == WarpBackend::Resample {
                saw_resample = true;
            }
            assert!(ctrl.is_transitioning());
            max_ratio_dev = max_ratio_dev.max((ctrl.ratio() - 1.0).abs());
        }
    }
    assert!(saw_resample);
    assert!(max_ratio_dev > 0.02);
    let res = converge(&mut sim, &mut ctrl, 4.0, 0.002, &mut log);
    assert!(res.stable, "resample profile failed err={}", sim.err_ms(&ctrl));
}

#[test]
fn packet_352_queue_converges_near_target() {
    let mut sim = Sim::new(48_000, 120, SourceKind::Music);
    sim.packet_mode = true;
    sim.clock_ppm = -100.0;
    let mut ctrl = TransitionController::new(48_000, 120, LatencyProfile::Balanced, Some("init".into()));
    let mut log = Vec::new();
    sim.run_for(&mut ctrl, 1.0, 0.001, &mut log);
    ctrl.mark_prefilled();
    sim.run_for(&mut ctrl, 1.0, 0.001, &mut log);
    log.clear();
    let now = sim.now;
    let extra = sim.extra_frames();
    ctrl.set_target(200, LatencyProfile::Balanced, Some("pkt".into()), extra, now);
    sim.run_for(&mut ctrl, 4.5, 0.001, &mut log);
    // Average measured extra over a window should be within a few ms of target.
    let mut abs_err_sum = 0.0f64;
    let mut n = 0usize;
    for _ in 0..2000 {
        sim.step(&mut ctrl, 0.001, &mut log);
        abs_err_sum += sim.err_ms(&ctrl).abs();
        n += 1;
    }
    let mean_abs = abs_err_sum / n as f64;
    println!("packet-352 mean abs error over 2s window: {mean_abs:.3}ms");
    assert!(mean_abs < 8.0);
}


fn tone_1khz_stereo(frame_idx: u64) -> StereoSample {
    let t = frame_idx as f64 / 48_000.0;
    let v = (2.0 * PI * 1000.0 * t).sin() as f32 * 0.5;
    StereoSample {
        left: v,
        right: v,
        qpc_ns: frame_idx * 1_000_000_000 / 48_000,
    }
}

struct DirectLoop {
    ctrl: TransitionController,
    queue: VecDeque<StereoSample>,
    base_frames: usize,
    src_frame: u64,
    now: f64,
}

impl DirectLoop {
    fn new(initial_extra_ms: u32, silence_input: bool) -> Self {
        let base_frames = 48_000 * 60 / 1000;
        let init_frames = initial_extra_ms as usize * 48;
        let mut queue = VecDeque::new();
        for i in 0..(base_frames + init_frames) {
            let mut s = tone_1khz_stereo(i as u64);
            if silence_input {
                s.left = 0.0;
                s.right = 0.0;
            }
            queue.push_back(s);
        }
        Self {
            ctrl: TransitionController::new(
                48_000,
                initial_extra_ms,
                LatencyProfile::Balanced,
                Some("init".into()),
            ),
            queue,
            base_frames,
            src_frame: (base_frames + init_frames) as u64,
            now: 0.0,
        }
    }

    fn extra_frames(&self) -> f64 {
        self.queue.len() as f64 - self.base_frames as f64
    }

    fn set_target(&mut self, target_ms: u32, id: &str) {
        let extra = self.extra_frames();
        self.ctrl.set_target(
            target_ms,
            LatencyProfile::Balanced,
            Some(id.to_owned()),
            extra,
            self.now,
        );
    }

    fn tick(&mut self, silence_input: bool) -> Vec<StereoSample> {
        for _ in 0..240 {
            let s = if silence_input {
                StereoSample {
                    left: 0.0,
                    right: 0.0,
                    qpc_ns: self.src_frame * 1_000_000_000 / 48_000,
                }
            } else {
                tone_1khz_stereo(self.src_frame)
            };
            self.src_frame += 1;
            self.ctrl.push_input(s);
        }
        let mut produced = Vec::with_capacity(512);
        self.ctrl
            .process(self.now, self.queue.len(), self.base_frames, &mut produced);
        for &s in &produced {
            self.queue.push_back(s);
        }
        for _ in 0..240 {
            self.queue.pop_front();
        }
        self.now += 0.005;
        produced
    }

    fn run_ticks(&mut self, count: usize, silence_input: bool) -> Vec<StereoSample> {
        let mut all = Vec::new();
        for _ in 0..count {
            let p = self.tick(silence_input);
            all.extend_from_slice(&p);
        }
        all
    }

    fn settle_initial(&mut self) {
        self.run_ticks(240, false);
        self.ctrl.mark_prefilled();
        let mut ticks = 0usize;
        while self.ctrl.phase() != LatencyPhase::Stable && ticks < 1600 {
            self.run_ticks(10, false);
            ticks += 10;
        }
        assert_eq!(self.ctrl.phase(), LatencyPhase::Stable, "failed to reach initial Stable");
    }
}

fn max_adjacent_step(samples: &[StereoSample]) -> f32 {
    samples
        .windows(2)
        .map(|w| (w[1].left - w[0].left).abs().max((w[1].right - w[0].right).abs()))
        .fold(0.0f32, f32::max)
}

fn min_block_rms(samples: &[StereoSample], block: usize) -> f32 {
    let mut min_rms = f32::INFINITY;
    for chunk in samples.chunks_exact(block) {
        let mean_sq = chunk
            .iter()
            .map(|s| f64::from(s.left) * f64::from(s.left))
            .sum::<f64>()
            / chunk.len() as f64;
        min_rms = min_rms.min(mean_sq.sqrt() as f32);
    }
    min_rms
}

#[test]
fn sine_1khz_delta_steps_and_noisy_jitter_have_no_gaps_or_reorders() {
    let mut loop_run = DirectLoop::new(120, false);
    loop_run.settle_initial();

    for (target, id) in [
        (140u32, "up-20ms"),
        (200, "up-60ms"),
        (140, "down-60ms"),
        (120, "down-20ms"),
    ] {
        loop_run.set_target(target, id);
        assert_eq!(loop_run.ctrl.target_extra_ms(), f64::from(target));
        assert_eq!(loop_run.ctrl.request_id(), Some(id));

        let mut emitted = Vec::new();
        let mut min_tick_frames = usize::MAX;
        let mut max_tick_frames = 0usize;
        let mut max_ratio_dev = 0.0f64;
        for _ in 0..500 {
            let p = loop_run.tick(false);
            min_tick_frames = min_tick_frames.min(p.len());
            max_tick_frames = max_tick_frames.max(p.len());
            max_ratio_dev = max_ratio_dev.max((loop_run.ctrl.ratio() - 1.0).abs());
            emitted.extend_from_slice(&p);
        }
        println!(
            "1kHz {id}: err={:.3}ms min_tick={} max_tick={} max_step={:.4} min_rms={:.4}",
            loop_run.ctrl.error_ms(loop_run.queue.len(), loop_run.base_frames),
            min_tick_frames,
            max_tick_frames,
            max_adjacent_step(&emitted),
            min_block_rms(&emitted, 240),
        );
        assert!(min_tick_frames > 0, "{id}: starved 5ms output window");
        assert!(max_tick_frames <= 480, "{id}: burst frame dump {max_tick_frames}");
        assert!(max_ratio_dev > 0.005, "{id}: target change did not adjust ratio promptly");
        assert!(max_adjacent_step(&emitted) < 0.25, "{id}: discontinuous phase jump");
        assert!(min_block_rms(&emitted, 240) > 0.15, "{id}: deep energy drop / silence hole");
        assert!(
            loop_run.ctrl.error_ms(loop_run.queue.len(), loop_run.base_frames).abs() <= 3.0,
            "{id}: failed to converge toward target within 2.5s"
        );
    }

    let perturbations = [-3i32, 2, -1, 3, -2, 1];
    let mut emitted = Vec::new();
    let mut min_tick_frames = usize::MAX;
    let mut max_tick_frames = 0usize;
    for _ in 0..40 {
        for &delta in &perturbations {
            let target = (120i32 + delta) as u32;
            loop_run.set_target(target, "jitter");
            for _ in 0..6 {
                let p = loop_run.tick(false);
                min_tick_frames = min_tick_frames.min(p.len());
                max_tick_frames = max_tick_frames.max(p.len());
                emitted.extend_from_slice(&p);
            }
        }
    }
    assert!(min_tick_frames > 0, "jitter caused zero-frame emission cycles");
    assert!(max_tick_frames <= 480, "jitter caused burst emission");
    assert!(max_adjacent_step(&emitted) < 0.25, "jitter caused phase discontinuity");
    assert!(min_block_rms(&emitted, 240) > 0.15, "jitter caused energy dropouts");
}

#[test]
fn silence_window_delta_changes_do_not_insert_bursts_or_starve_wsola() {
    let mut loop_run = DirectLoop::new(120, true);
    loop_run.run_ticks(200, true);
    loop_run.ctrl.mark_prefilled_from(loop_run.extra_frames());
    let mut guard = 0usize;
    while loop_run.ctrl.phase() != LatencyPhase::Stable && guard < 1600 {
        loop_run.run_ticks(10, true);
        guard += 10;
    }
    assert_eq!(loop_run.ctrl.phase(), LatencyPhase::Stable);
    loop_run.run_ticks(60, true);

    for (target, id) in [
        (140u32, "sil-up-20"),
        (200, "sil-up-60"),
        (140, "sil-down-60"),
        (120, "sil-down-20"),
    ] {
        loop_run.run_ticks(60, true);
        loop_run.set_target(target, id);
        let mut min_tick_frames = usize::MAX;
        let mut max_tick_frames = 0usize;
        for _ in 0..200 {
            let p = loop_run.tick(true);
            min_tick_frames = min_tick_frames.min(p.len());
            max_tick_frames = max_tick_frames.max(p.len());
        }
        println!("{id}: min_tick={min_tick_frames} max_tick={max_tick_frames}");
        assert!(min_tick_frames > 0, "{id}: WSOLA starvation produced empty 5ms ticks");
        assert!(max_tick_frames <= 480, "{id}: silence insert dumped {max_tick_frames} frames in 5ms");
    }
}

#[test]
fn fixed_wsola_and_cushion_budget_supports_low_latency_targets() {
    for rate in [44_100u32, 48_000u32] {
        let ctrl = TransitionController::new(rate, 60, LatencyProfile::Balanced, None);
        let fixed_ms = ctrl.algorithm_delay_ms() + ctrl.cushion_delay_ms();
        assert!(
            fixed_ms <= 21.5,
            "rate={rate}: wsola+cushion {fixed_ms:.2}ms leaves too little room for 180 ms (receiver 120 + capture ~13 + queue up to 24)"
        );
    }
}
