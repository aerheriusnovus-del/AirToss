use super::StereoSample;
use std::collections::VecDeque;

const XCORR_STRIDE: usize = 4;
const NCC_GATE: f64 = 0.35;
const NEAR_SILENCE_MEAN_SQ: f64 = 1e-6;

pub(crate) struct Wsola {
    rate: u32,
    win: usize,
    hop: usize,
    search: i64,
    window: Vec<f32>,
    input_latency: usize,
    fifo: VecDeque<StereoSample>,
    fifo_start_idx: i64,
    total_pushed: u64,
    primed: bool,
    base_start: f64,
    prev_start: f64,
    next_ideal_pos: f64,
    ola_l: Vec<f32>,
    ola_r: Vec<f32>,
    prev_win_l: Vec<f32>,
    prev_win_r: Vec<f32>,
    cur_win_l: Vec<f32>,
    cur_win_r: Vec<f32>,
    ratio: f64,
    last_out_qpc: u64,
    max_fifo: usize,
}

impl Wsola {
    pub(crate) fn new(rate: u32) -> Self {
        let rate_safe = rate.max(1);
        let mut win = ((rate_safe as usize * 24) / 1000 + 1) & !1;
        if win < 256 {
            win = 256;
        }
        let hop = win / 2;
        let search = ((rate_safe as usize * 7) / 1000).max(32) as i64;
        let mut window = Vec::with_capacity(win);
        for n in 0..win {
            let s = (std::f64::consts::PI * (n as f64 + 0.5) / win as f64).sin();
            window.push((s * s) as f32);
        }
        let input_latency = win;
        let base_start = input_latency as f64;
        Self {
            rate: rate_safe,
            win,
            hop,
            search,
            window,
            input_latency,
            fifo: VecDeque::with_capacity(input_latency * 4),
            fifo_start_idx: 0,
            total_pushed: 0,
            primed: false,
            base_start,
            prev_start: base_start - hop as f64,
            next_ideal_pos: base_start,
            ola_l: vec![0.0; win],
            ola_r: vec![0.0; win],
            prev_win_l: vec![0.0; win],
            prev_win_r: vec![0.0; win],
            cur_win_l: vec![0.0; win],
            cur_win_r: vec![0.0; win],
            ratio: 1.0,
            last_out_qpc: 0,
            max_fifo: (rate_safe as usize) * 2,
        }
    }

    pub(crate) fn input_latency_samples(&self) -> usize {
        self.input_latency
    }

    pub(crate) fn algorithm_delay_ms(&self) -> f64 {
        self.input_latency as f64 * 1000.0 / self.rate as f64
    }

    pub(crate) fn preroll_frames(&self) -> usize {
        self.input_latency_samples() + self.search as usize + self.win
    }

    pub(crate) fn set_ratio(&mut self, ratio: f64) {
        self.ratio = if ratio.is_finite() { ratio } else { 1.0 };
    }

    pub(crate) fn push_input(&mut self, sample: StereoSample) {
        self.fifo.push_back(sample);
        self.total_pushed = self.total_pushed.saturating_add(1);
        while self.fifo.len() > self.max_fifo {
            self.fifo.pop_front();
            self.fifo_start_idx += 1;
        }
        let front = self.fifo_start_idx as f64;
        if self.next_ideal_pos < front {
            let shift = front - self.next_ideal_pos;
            self.next_ideal_pos += shift;
            self.prev_start += shift;
            if !self.primed {
                self.base_start += shift;
            }
        }
        if self.prev_start < front - self.hop as f64 {
            self.prev_start = front - self.hop as f64;
        }
    }

    fn sample_at_abs(&self, abs_idx: i64) -> StereoSample {
        if self.fifo.is_empty() {
            return StereoSample::default();
        }
        let idx = abs_idx - self.fifo_start_idx;
        let max_idx = (self.fifo.len() - 1) as i64;
        let clamped = idx.clamp(0, max_idx);
        self.fifo[clamped as usize]
    }

    fn qpc_at(&mut self, pos: f64) -> u64 {
        let q = self.sample_at_abs(pos.round() as i64).qpc_ns;
        if q < self.last_out_qpc {
            self.last_out_qpc
        } else {
            self.last_out_qpc = q;
            q
        }
    }

    fn ncc_at(&self, cand_start: i64, ref_l: &[f32], ref_r: &[f32]) -> f64 {
        let taps = ref_l.len();
        if taps == 0 || self.fifo.is_empty() {
            return 0.0;
        }
        let rel = cand_start - self.fifo_start_idx;
        if rel < 0 {
            return 0.0;
        }
        let base = rel as usize;
        let last_needed = base + (taps - 1) * XCORR_STRIDE;
        if last_needed >= self.fifo.len() {
            return 0.0;
        }
        let mut dot = 0.0f64;
        let mut ce = 0.0f64;
        let mut re = 0.0f64;
        for j in 0..taps {
            let s = self.fifo[base + j * XCORR_STRIDE];
            let rl = ref_l[j] as f64;
            let rr = ref_r[j] as f64;
            let cl = s.left as f64;
            let cr = s.right as f64;
            dot += rl * cl + rr * cr;
            re += rl * rl + rr * rr;
            ce += cl * cl + cr * cr;
        }
        if re <= 1e-20 || ce <= 1e-20 {
            return 0.0;
        }
        dot / (re * ce).sqrt()
    }

    pub(crate) fn process(&mut self, out: &mut Vec<StereoSample>) {
        if !self.primed {
            if self.fifo.len() < self.preroll_frames() {
                return;
            }
            self.prime();
            self.primed = true;
        }

        let r_raw = if self.ratio.is_finite() { self.ratio } else { 1.0 };
        let r = r_raw.clamp(0.7, 1.3);
        let mut iterations = 0usize;
        let max_iterations = 8192usize;

        while iterations < max_iterations {
            iterations += 1;
            let target = self.next_ideal_pos;
            if !target.is_finite() || target < 0.0 {
                self.next_ideal_pos = self.prev_start + self.hop as f64;
                continue;
            }
            let need_total = ((target + self.search as f64).ceil() as i64) + self.win as i64 + 1;
            if need_total > 0 && self.total_pushed < need_total as u64 {
                break;
            }

            let keep_from = (target - self.search as f64 - 4.0).floor() as i64;
            while self.fifo_start_idx < keep_from && self.fifo.len() > 1 {
                self.fifo.pop_front();
                self.fifo_start_idx += 1;
            }

            let s_k = if (r - 1.0).abs() < 1e-9 {
                let ideal = target.round();
                ideal.max(self.prev_start + 0.5 * self.hop as f64)
            } else {
                self.search_position(target)
            };

            for n in 0..self.win {
                let s = self.sample_at_abs(s_k as i64 + n as i64);
                self.cur_win_l[n] = s.left;
                self.cur_win_r[n] = s.right;
            }

            for n in 0..self.win {
                let w = self.window[n];
                self.ola_l[n] += self.cur_win_l[n] * w;
                self.ola_r[n] += self.cur_win_r[n] * w;
            }

            let step_in_per_out = (s_k - self.prev_start) / self.hop as f64;
            for j in 0..self.hop {
                let src_pos = s_k + (j as f64) * step_in_per_out;
                let qpc = self.qpc_at(src_pos);
                out.push(StereoSample {
                    left: self.ola_l[j],
                    right: self.ola_r[j],
                    qpc_ns: qpc,
                });
            }

            self.ola_l.copy_within(self.hop..self.win, 0);
            self.ola_r.copy_within(self.hop..self.win, 0);
            for n in self.hop..self.win {
                self.ola_l[n] = 0.0;
                self.ola_r[n] = 0.0;
            }

            std::mem::swap(&mut self.prev_win_l, &mut self.cur_win_l);
            std::mem::swap(&mut self.prev_win_r, &mut self.cur_win_r);
            self.prev_start = s_k;
            self.next_ideal_pos = target + self.hop as f64 / r;
        }
    }

    fn prime(&mut self) {
        let start_prev = self.base_start - self.hop as f64;
        self.prev_start = start_prev;
        for n in 0..self.win {
            let s = self.sample_at_abs(start_prev as i64 + n as i64);
            self.prev_win_l[n] = s.left;
            self.prev_win_r[n] = s.right;
        }
        for j in 0..self.hop {
            let s = self.sample_at_abs(self.base_start as i64 + j as i64);
            let w = self.window[self.hop + j];
            self.ola_l[j] = s.left * w;
            self.ola_r[j] = s.right * w;
        }
    }

    fn search_position(&self, target: f64) -> f64 {
        let search = self.search;
        let min_step_start = self.prev_start + 0.5 * self.hop as f64;

        let taps = self.hop / XCORR_STRIDE;
        let mut ref_l = Vec::with_capacity(taps);
        let mut ref_r = Vec::with_capacity(taps);
        let mut ref_energy = 0.0f64;
        for t in 0..taps {
            let idx = self.hop + t * XCORR_STRIDE;
            let l = self.prev_win_l[idx];
            let r = self.prev_win_r[idx];
            ref_l.push(l);
            ref_r.push(r);
            ref_energy += (l as f64).powi(2) + (r as f64).powi(2);
        }

        if ref_energy / (ref_l.len().max(1) as f64) < NEAR_SILENCE_MEAN_SQ || ref_l.is_empty() {
            return target.round().max(min_step_start);
        }

        let small_search = search / 3;
        let mut best_off = 0i64;
        let mut best_ncc = f64::NEG_INFINITY;
        let mut best_small_off = 0i64;
        let mut best_small_ncc = f64::NEG_INFINITY;
        let mut found_any = false;

        let eval_off = |off: i64| -> Option<f64> {
            let cand = (target + off as f64).round() as i64;
            if (cand as f64) < min_step_start {
                return None;
            }
            if cand < self.fifo_start_idx {
                return None;
            }
            let last_idx = cand + (ref_l.len().saturating_sub(1) as i64) * (XCORR_STRIDE as i64);
            if last_idx >= (self.fifo_start_idx + self.fifo.len() as i64) {
                return None;
            }
            Some(self.ncc_at(cand, &ref_l, &ref_r))
        };

        let mut off = -search;
        while off <= search {
            if let Some(ncc) = eval_off(off) {
                found_any = true;
                if ncc > best_ncc {
                    best_ncc = ncc;
                    best_off = off;
                }
                if off.abs() <= small_search && ncc > best_small_ncc {
                    best_small_ncc = ncc;
                    best_small_off = off;
                }
            }
            off += 2;
        }

        if !found_any {
            return target.round().max(min_step_start);
        }

        let center = best_off;
        for d in [-1i64, 1] {
            let cand_off = center + d;
            if cand_off.abs() <= search {
                if let Some(ncc) = eval_off(cand_off) {
                    if ncc > best_ncc {
                        best_ncc = ncc;
                        best_off = cand_off;
                    }
                }
            }
        }

        let chosen = if best_ncc < NCC_GATE {
            best_small_off
        } else {
            best_off
        };
        (target + chosen as f64).round().max(min_step_start)
    }
}
