mod controller;
mod drift;
mod trajectory;
mod wsola;

#[cfg(test)]
mod tests;

pub use controller::TransitionController;

pub const MAX_EXTRA_MS: u32 = 2000;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LatencyProfile {
    Quality,
    Balanced,
    Fast,
    Gentle,
    Resample,
}

impl LatencyProfile {
    pub fn parse(s: &str) -> Option<Self> {
        if s.eq_ignore_ascii_case("quality") {
            Some(Self::Quality)
        } else if s.eq_ignore_ascii_case("balanced") {
            Some(Self::Balanced)
        } else if s.eq_ignore_ascii_case("fast") {
            Some(Self::Fast)
        } else if s.eq_ignore_ascii_case("gentle") {
            Some(Self::Gentle)
        } else if s.eq_ignore_ascii_case("resample") {
            Some(Self::Resample)
        } else {
            None
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Quality => "quality",
            Self::Balanced => "balanced",
            Self::Fast => "fast",
            Self::Gentle => "gentle",
            Self::Resample => "resample",
        }
    }

    pub fn max_ratio_delta(self) -> f64 {
        match self {
            Self::Quality => 0.025,
            Self::Balanced => 0.05,
            Self::Fast => 0.10,
            Self::Gentle => 0.012,
            Self::Resample => 0.05,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WarpBackend {
    TimeStretch,
    Resample,
    Silence,
}

impl WarpBackend {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::TimeStretch => "time_stretch",
            Self::Resample => "resample",
            Self::Silence => "silence",
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LatencyPhase {
    Idle,
    Prefilling,
    Stable,
    Transitioning,
    Reconfiguring,
    Recovering,
    Failed,
}

impl LatencyPhase {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Idle => "Idle",
            Self::Prefilling => "Prefilling",
            Self::Stable => "Stable",
            Self::Transitioning => "Transitioning",
            Self::Reconfiguring => "Reconfiguring",
            Self::Recovering => "Recovering",
            Self::Failed => "Failed",
        }
    }
}

#[derive(Clone, Copy, Debug, Default)]
pub struct StereoSample {
    pub left: f32,
    pub right: f32,
    pub qpc_ns: u64,
}
