const TA_FRAC: f64 = 0.04;

#[derive(Clone, Debug)]
pub(crate) struct Trajectory {
    max_delta: f64,
    t_total: f64,
    ta: f64,
    sign: f64,
}

impl Trajectory {
    pub(crate) fn new(delta_frames: f64, rate: u32, max_ratio_delta: f64) -> Self {
        let rate = if rate == 0 { 1.0 } else { rate as f64 };
        let max_delta = max_ratio_delta.clamp(0.001, 0.5);
        if !delta_frames.is_finite() || delta_frames.abs() < 1.0 {
            return Self {
                max_delta,
                t_total: 0.0,
                ta: 0.0,
                sign: 0.0,
            };
        }
        let sign = if delta_frames > 0.0 { 1.0 } else { -1.0 };
        let plateau_secs = delta_frames.abs() / (rate * max_delta);
        let t_total = plateau_secs / (1.0 - TA_FRAC);
        let ta = t_total * TA_FRAC;
        Self {
            max_delta,
            t_total,
            ta,
            sign,
        }
    }

    pub(crate) fn is_done(&self, elapsed_secs: f64) -> bool {
        self.t_total <= 0.0 || elapsed_secs >= self.t_total
    }

    pub(crate) fn remaining_secs(&self, elapsed_secs: f64) -> f64 {
        (self.t_total - elapsed_secs).max(0.0)
    }

    pub(crate) fn ratio_at(&self, elapsed_secs: f64) -> f64 {
        if self.t_total <= 0.0 || elapsed_secs >= self.t_total {
            return 1.0;
        }
        let t = elapsed_secs.max(0.0);
        let mag = if t < self.ta {
            0.5 * (1.0 - (std::f64::consts::PI * t / self.ta).cos())
        } else if t < self.t_total - self.ta {
            1.0
        } else {
            let s = (t - (self.t_total - self.ta)) / self.ta;
            0.5 * (1.0 + (std::f64::consts::PI * s).cos())
        };
        1.0 + self.sign * self.max_delta * mag
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn trajectory_integral_and_bounds() {
        for (delta_ms, max_delta) in [(120.0, 0.05), (-120.0, 0.05), (380.0, 0.05), (-260.0, 0.025)] {
            let rate = 48_000u32;
            let delta_frames = delta_ms * rate as f64 / 1000.0;
            let tr = Trajectory::new(delta_frames, rate, max_delta);
            let dt = 0.00005;
            let mut integral = 0.0f64;
            let mut t = 0.0;
            while t < tr.t_total {
                let r0 = tr.ratio_at(t);
                let r1 = tr.ratio_at((t + dt).min(tr.t_total));
                integral += rate as f64 * ((r0 - 1.0) + (r1 - 1.0)) * 0.5 * dt;
                assert!(r1 >= 1.0 - max_delta - 1e-12 && r1 <= 1.0 + max_delta + 1e-12);
                if delta_frames > 0.0 {
                    assert!(r1 >= 1.0 - 1e-12);
                } else {
                    assert!(r1 <= 1.0 + 1e-12);
                }
                t += dt;
            }
            assert!(tr.ratio_at(tr.t_total + 1.0) == 1.0);
            assert!((integral - delta_frames).abs() < 2.0, "integral={integral} target={delta_frames}");
        }
        let tiny = Trajectory::new(0.5, 48_000, 0.05);
        assert!(tiny.is_done(0.0));
        assert_eq!(tiny.ratio_at(0.0), 1.0);
    }
}
