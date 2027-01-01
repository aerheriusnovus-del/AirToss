pub(crate) struct DriftEstimator {
    ppm: f64,
}

impl DriftEstimator {
    pub(crate) fn new() -> Self {
        Self { ppm: 0.0 }
    }

    pub(crate) fn ppm(&self) -> f64 {
        self.ppm
    }

    pub(crate) fn relative_ratio(&self) -> f64 {
        1.0 + (self.ppm * 1e-6).clamp(-0.002, 0.002)
    }

    pub(crate) fn update(&mut self, dt_secs: f64, err_ms: f64, frozen: bool) {
        if frozen || !dt_secs.is_finite() || dt_secs <= 0.0 || !err_ms.is_finite() {
            return;
        }
        if err_ms.abs() < 0.3 {
            return;
        }
        let target = (err_ms * 60.0).clamp(-2000.0, 2000.0);
        let alpha = (dt_secs / (8.0 + dt_secs)).clamp(0.0, 1.0);
        let next = self.ppm + alpha * (target - self.ppm);
        self.ppm = next.clamp(-2000.0, 2000.0);
    }
}
