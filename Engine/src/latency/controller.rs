use super::drift::DriftEstimator;
use super::trajectory::Trajectory;
use super::wsola::Wsola;
use super::{LatencyPhase, LatencyProfile, StereoSample, WarpBackend, MAX_EXTRA_MS};
use std::collections::VecDeque;

pub struct TransitionController {
    rate: u32,
    profile: LatencyProfile,
    target_extra_ms: f64,
    request_id: Option<String>,
    phase: LatencyPhase,
    prefilled: bool,
    recovering: bool,
    failure_reason: Option<String>,
    wsola: Wsola,
    out_buf: VecDeque<StereoSample>,
    wsola_scratch: Vec<StereoSample>,
    dispense_credit: f64,
    cushion_target: usize,
    cushion_ready: bool,
    max_out_buf: usize,
    drift: DriftEstimator,
    traj: Option<Trajectory>,
    traj_start_secs: f64,
    traj_finished_secs: f64,
    now_secs: f64,
    last_process_secs: Option<f64>,
    stable_hold_secs: f64,
    current_ratio: f64,
    last_measured_extra: f64,
    max_out_qpc: u64,
}

impl TransitionController {
    pub fn new(
        rate: u32,
        initial_extra_ms: u32,
        profile: LatencyProfile,
        request_id: Option<String>,
    ) -> Self {
        let rate = rate.max(1);
        let initial_extra_ms = initial_extra_ms.min(MAX_EXTRA_MS);
        let wsola = Wsola::new(rate);
        let cushion_target = (wsola.hop_frames() * 3 / 2).max(rate as usize * 7 / 1000).max(320);
        Self {
            rate,
            profile,
            target_extra_ms: initial_extra_ms as f64,
            request_id,
            phase: LatencyPhase::Prefilling,
            prefilled: false,
            recovering: false,
            failure_reason: None,
            wsola,
            out_buf: VecDeque::new(),
            wsola_scratch: Vec::with_capacity(rate as usize / 20),
            dispense_credit: 0.0,
            cushion_target,
            cushion_ready: false,
            max_out_buf: (rate as usize * 120 / 1000).max(4096),
            drift: DriftEstimator::new(),
            traj: None,
            traj_start_secs: 0.0,
            traj_finished_secs: -10.0,
            now_secs: 0.0,
            last_process_secs: None,
            stable_hold_secs: 0.0,
            current_ratio: 1.0,
            last_measured_extra: initial_extra_ms as f64 * rate as f64 / 1000.0,
            max_out_qpc: 0,
        }
    }

    pub fn rate(&self) -> u32 {
        self.rate
    }

    pub fn profile(&self) -> LatencyProfile {
        self.profile
    }

    pub fn target_extra_ms(&self) -> f64 {
        self.target_extra_ms
    }

    pub fn request_id(&self) -> Option<&str> {
        self.request_id.as_deref()
    }

    pub fn phase(&self) -> LatencyPhase {
        self.phase
    }

    pub fn backend(&self) -> WarpBackend {
        if self.phase == LatencyPhase::Transitioning && self.profile == LatencyProfile::Resample {
            WarpBackend::Resample
        } else {
            WarpBackend::TimeStretch
        }
    }

    pub fn ratio(&self) -> f64 {
        self.current_ratio
    }

    pub fn drift_ppm(&self) -> f64 {
        self.drift.ppm()
    }

    pub fn failure_reason(&self) -> Option<&str> {
        self.failure_reason.as_deref()
    }

    pub fn algorithm_delay_ms(&self) -> f64 {
        self.wsola.algorithm_delay_ms()
    }

    pub fn cushion_delay_ms(&self) -> f64 {
        self.cushion_target as f64 * 1000.0 / self.rate as f64
    }

    pub fn preroll_frames(&self) -> usize {
        self.wsola.preroll_frames()
    }

    pub fn mark_prefilled(&mut self) {
        let measured = self.last_measured_extra;
        self.mark_prefilled_from(measured);
    }

    /// Marks prefill complete using a freshly measured extra queue depth (frames above the
    /// base target). The prefill reading recorded by `process` can be stale after the caller
    /// trims or discards pre-streaming backlog, which would otherwise plan a bogus trajectory.
    pub fn mark_prefilled_from(&mut self, current_extra_frames: f64) {
        self.prefilled = true;
        if current_extra_frames.is_finite() {
            self.last_measured_extra = current_extra_frames;
        }
        if !self.recovering {
            self.phase = LatencyPhase::Transitioning;
            let target_frames = self.target_extra_frames();
            let delta = target_frames - self.last_measured_extra;
            if delta.abs() >= 1.0 {
                self.traj = Some(Trajectory::new(delta, self.rate, self.profile.max_ratio_delta()));
                self.traj_start_secs = self.now_secs;
            } else {
                self.traj = None;
            }
        }
    }

    pub fn set_target(
        &mut self,
        extra_ms: u32,
        profile: LatencyProfile,
        request_id: Option<String>,
        current_extra_frames: f64,
        now_secs: f64,
    ) {
        let extra_ms = extra_ms.min(MAX_EXTRA_MS);
        let now_secs = if now_secs.is_finite() { now_secs } else { self.now_secs };
        let current_extra_frames = if current_extra_frames.is_finite() {
            current_extra_frames
        } else {
            0.0
        };
        self.profile = profile;
        self.target_extra_ms = extra_ms as f64;
        self.request_id = request_id;
        self.now_secs = now_secs;
        self.stable_hold_secs = 0.0;
        self.traj_finished_secs = now_secs;
        let delta = self.target_extra_frames() - current_extra_frames;
        self.traj = Some(Trajectory::new(delta, self.rate, profile.max_ratio_delta()));
        self.traj_start_secs = now_secs;

        if !self.recovering {
            self.phase = if self.prefilled {
                LatencyPhase::Transitioning
            } else {
                LatencyPhase::Prefilling
            };
        }
    }

    /// Updates the latency target for fine internal drift without rebuilding the
    /// trajectory or resetting the stability hold timer.
    pub fn update_target_ms(&mut self, extra_ms: u32) {
        self.target_extra_ms = extra_ms.min(super::MAX_EXTRA_MS) as f64;
    }

    #[cfg(all(test, windows))]
    pub(crate) fn traj_anchor_for_test(&self) -> (Option<f64>, f64) {
        (self.traj.as_ref().map(|_| self.traj_start_secs), self.stable_hold_secs)
    }

    pub fn push_input(&mut self, sample: StereoSample) {
        self.wsola.push_input(sample);
    }

    pub fn sinc_relative_ratio(&self, current_extra_frames: f64, now_secs: f64) -> f64 {
        let (_, sinc_rel, _) = self.compute_ratios(current_extra_frames, now_secs);
        if sinc_rel.is_finite() {
            sinc_rel
        } else {
            1.0
        }
    }

    pub fn process(
        &mut self,
        now_secs: f64,
        current_queue_frames: usize,
        base_target_frames: usize,
        out: &mut Vec<StereoSample>,
    ) {
        let now_secs = if now_secs.is_finite() { now_secs } else { self.now_secs };
        let dt = match self.last_process_secs {
            Some(prev) if now_secs > prev => (now_secs - prev).min(0.25),
            _ => 0.0,
        };
        self.last_process_secs = Some(now_secs);
        self.now_secs = now_secs;

        let measured_extra = current_queue_frames as f64 - base_target_frames as f64;

        let (wsola_r, sinc_rel, main_r) = self.compute_ratios(measured_extra, now_secs);
        let mut main_ratio = main_r;
        if !main_ratio.is_finite() {
            main_ratio = 1.0;
        }

        self.wsola.set_ratio(wsola_r);
        self.wsola_scratch.clear();
        self.wsola.process(&mut self.wsola_scratch);
        self.out_buf.extend(self.wsola_scratch.iter().copied());

        let dispense_rate = (self.rate as f64 * sinc_rel * wsola_r).clamp(0.5 * self.rate as f64, 1.5 * self.rate as f64);
        let n_emit = if !self.cushion_ready {
            if self.out_buf.len() >= self.cushion_target {
                self.cushion_ready = true;
                self.dispense_credit = 0.0;
                0
            } else {
                self.dispense_credit = 0.0;
                0
            }
        } else {
            let credit = self.dispense_credit + dispense_rate * dt;
            let want = credit.floor() as usize;
            let n = want.min(self.out_buf.len());
            self.dispense_credit = if n < want { 0.0 } else { (credit - n as f64).max(0.0) };
            n
        };
        let n_emit = if self.out_buf.len() > self.max_out_buf {
            let extra = n_emit.max(self.out_buf.len() - self.cushion_target).min(self.out_buf.len());
            self.dispense_credit = 0.0;
            extra
        } else {
            n_emit
        };
        for _ in 0..n_emit {
            if let Some(mut s) = self.out_buf.pop_front() {
                if s.qpc_ns < self.max_out_qpc {
                    s.qpc_ns = self.max_out_qpc;
                } else {
                    self.max_out_qpc = s.qpc_ns;
                }
                out.push(s);
            }
        }

        self.current_ratio = main_ratio;
        self.last_measured_extra = measured_extra;

        let err_ms = self.error_ms(current_queue_frames, base_target_frames);
        if self.recovering {
            self.phase = LatencyPhase::Recovering;
            self.stable_hold_secs = 0.0;
        } else if !self.prefilled {
            self.phase = LatencyPhase::Prefilling;
            self.stable_hold_secs = 0.0;
        } else {
            if err_ms.abs() <= 1.0 {
                self.stable_hold_secs += dt;
                if self.stable_hold_secs >= 0.5 {
                    self.phase = LatencyPhase::Stable;
                } else if self.phase != LatencyPhase::Stable {
                    self.phase = LatencyPhase::Transitioning;
                }
            } else {
                self.stable_hold_secs = 0.0;
                self.phase = LatencyPhase::Transitioning;
            }

            let in_traj = match self.traj.as_ref() {
                Some(tr) => {
                    let elapsed = (now_secs - self.traj_start_secs).max(0.0);
                    !tr.is_done(elapsed)
                }
                None => false,
            };
            if !in_traj {
                if self.traj.take().is_some() {
                    self.traj_finished_secs = now_secs;
                } else if now_secs - self.traj_finished_secs > 0.4 && err_ms.abs() > 8.0 {
                    let delta = self.target_extra_frames() - measured_extra;
                    self.traj = Some(Trajectory::new(delta, self.rate, self.profile.max_ratio_delta()));
                    self.traj_start_secs = now_secs;
                    self.traj_finished_secs = now_secs;
                }
            }
        }

        let frozen = self.is_transitioning() || self.phase != LatencyPhase::Stable;
        self.drift.update(dt, err_ms, frozen || !self.prefilled || self.recovering);
    }

    /// 带符号误差（ms）= 目标 extra - 弹性队列实测 extra；正值表示缓冲低于目标（需增加），负值表示偏高（需减少）。
    pub fn error_ms(&self, current_queue_frames: usize, base_target_frames: usize) -> f64 {
        let actual_extra = current_queue_frames as f64 - base_target_frames as f64;
        let err_frames = self.target_extra_frames() - actual_extra;
        err_frames * 1000.0 / self.rate as f64
    }

    pub fn eta_ms(&self, current_queue_frames: usize, base_target_frames: usize) -> f64 {
        if self.phase == LatencyPhase::Stable {
            return 0.0;
        }
        let err_abs = self.error_ms(current_queue_frames, base_target_frames).abs();
        if self.prefilled && !self.recovering && err_abs <= 1.0 {
            return (0.5 - self.stable_hold_secs).max(0.0) * 1000.0 + 30.0;
        }
        let est = match self.traj.as_ref() {
            Some(tr) => {
                let elapsed = (self.now_secs - self.traj_start_secs).max(0.0);
                (tr.remaining_secs(elapsed) * 1000.0 + err_abs * 80.0 + 80.0).max(200.0)
            }
            None => (err_abs * 120.0 + 80.0).max(200.0),
        };
        if est.is_finite() && est >= 0.0 {
            est
        } else {
            1000.0
        }
    }

    pub fn mark_recovering(&mut self, reason: &str) {
        self.recovering = true;
        self.phase = LatencyPhase::Recovering;
        self.failure_reason = Some(reason.to_owned());
        self.traj = None;
        self.stable_hold_secs = 0.0;
    }

    pub fn clear_recovery(&mut self, current_extra_frames: f64, now_secs: f64) {
        self.recovering = false;
        self.failure_reason = None;
        self.phase = if self.prefilled {
            LatencyPhase::Transitioning
        } else {
            LatencyPhase::Prefilling
        };
        self.stable_hold_secs = 0.0;
        let now_secs = if now_secs.is_finite() { now_secs } else { self.now_secs };
        let current_local_frames = if current_extra_frames.is_finite() {
            current_extra_frames
        } else {
            0.0
        };
        let delta = self.target_extra_frames() - current_local_frames;
        self.traj = Some(Trajectory::new(delta, self.rate, self.profile.max_ratio_delta()));
        self.traj_start_secs = now_secs;
        self.now_secs = now_secs;
        if self.prefilled && (delta * 1000.0 / self.rate as f64).abs() <= 1.0 {
            self.stable_hold_secs = 0.5;
            self.phase = LatencyPhase::Stable;
        }
    }

    pub fn is_transitioning(&self) -> bool {
        self.phase == LatencyPhase::Transitioning
    }

    fn target_extra_frames(&self) -> f64 {
        self.target_extra_ms * self.rate as f64 / 1000.0
    }

    fn compute_ratios(&self, current_extra_frames: f64, now_secs: f64) -> (f64, f64, f64) {
        let rate = self.rate as f64;
        let err_frames = self.target_extra_frames() - current_extra_frames;
        let err_ms = err_frames * 1000.0 / rate;
        let drift_rel = self.drift.relative_ratio() - 1.0;
        let max_delta = self.profile.max_ratio_delta();

        if self.recovering || !self.prefilled {
            let sinc = (1.0 + drift_rel).clamp(0.998, 1.002);
            return (1.0, sinc, 1.0);
        }

        let elapsed = (now_secs - self.traj_start_secs).max(0.0);
        let traj_ratio = match self.traj.as_ref() {
            Some(tr) if !tr.is_done(elapsed) => Some(tr.ratio_at(elapsed)),
            _ => None,
        };

        if self.profile == LatencyProfile::Resample {
            if let Some(tr) = traj_ratio {
                let offset = (tr - 1.0).clamp(-max_delta, max_delta);
                let sinc_off = (offset + drift_rel).clamp(-max_delta, max_delta);
                return (1.0, 1.0 + sinc_off, 1.0 + offset);
            }
            let trim = if err_ms.abs() <= 2.0 {
                (err_ms * 0.0015).clamp(-0.002, 0.002)
            } else {
                (err_ms * 0.001).clamp(-0.01, max_delta)
            };
            let total = (trim + drift_rel).clamp(-max_delta, max_delta);
            return (1.0, 1.0 + total, 1.0 + total);
        }

        if let Some(tr) = traj_ratio {
            let sinc = (1.0 + drift_rel).clamp(0.998, 1.002);
            return (tr, sinc, tr);
        }

        let wsola_off = if err_ms.abs() > 1.8 {
            ((err_ms / 1000.0) / 0.45).clamp(-0.015, 0.015)
        } else {
            0.0
        };
        let trim = if err_ms.abs() <= 2.5 {
            (err_ms * 0.0012).clamp(-0.002, 0.002)
        } else {
            0.0
        };
        let wsola_r = 1.0 + wsola_off;
        let sinc_r = (1.0 + drift_rel + trim).clamp(0.998, 1.002);
        (wsola_r, sinc_r, wsola_r)
    }
}
