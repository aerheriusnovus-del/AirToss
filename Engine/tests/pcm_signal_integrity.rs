use airtoss_engine::audio_source::{AudioSource, ExternalPcmSource};

fn measure_sine_through_engine(target_ms: f64) -> (f32, f32, usize, usize) {
    let (source, handle) = ExternalPcmSource::new(48_000, "sine-test");
    if target_ms > 0.0 {
        source.set_target_queue_ms(target_ms);
    }
    let sr = 48_000f64;
    let amp = 0.25f64;
    let mut total_frames = 0usize;
    for chunk in 0..30 {
        let start = chunk * 480;
        let mut samples = Vec::with_capacity(960);
        for i in 0..480usize {
            let t = (start + i) as f64 / sr;
            let s = (amp * (2.0 * std::f64::consts::PI * 440.0 * t).sin() * 32767.0).round() as i16;
            samples.push(s);
            samples.push(s);
        }
        handle.push_i16(&samples, 48_000, 2).unwrap();
        total_frames += 480;
    }
    let mut out = vec![0u8; 352 * 4];
    let mut peaks = Vec::new();
    let mut nonzero_packets = 0usize;
    let mut total_packets = 0usize;
    // Prime source readiness by pushing once before packets (we pushed 14.4k frames already)
    for _ in 0..40 {
        source.packet_into(1.0, &mut out).unwrap();
        total_packets += 1;
        let mut peak: i32 = 0;
        for chunk in out.chunks_exact(4) {
            let l = i16::from_be_bytes([chunk[0], chunk[1]]) as i32;
            let r = i16::from_be_bytes([chunk[2], chunk[3]]) as i32;
            assert!((l - r).abs() < 8, "stereo channels diverged: l={l} r={r}");
            peak = peak.max(l.abs()).max(r.abs());
        }
        if peak > 100 { nonzero_packets += 1; }
        peaks.push(peak);
    }
    let max_peak = *peaks.iter().max().unwrap();
    let median_peak = {
        peaks.sort_unstable();
        peaks[peaks.len() / 2] as f32 / 32768.0
    };
    (max_peak as f32 / 32768.0, median_peak, nonzero_packets, total_packets)
}

#[test]
fn external_source_outputs_real_sine_not_silence_default_target() {
    let (max_p, med_p, nz, total) = measure_sine_through_engine(0.0);
    eprintln!("default target: max_peak={max_p:.4} median_peak={med_p:.4} nonzero_packets={nz}/{total}");
    assert!(med_p > 0.12 && med_p < 0.35, "expected sine around 0.25 amplitude, got median {med_p} max {max_p}");
}

#[test]
fn external_source_outputs_real_sine_not_silence_jni_target() {
    let (max_p, med_p, nz, total) = measure_sine_through_engine(20.0);
    eprintln!("jni 20ms target: max_peak={max_p:.4} median_peak={med_p:.4} nonzero_packets={nz}/{total}");
    assert!(med_p > 0.12 && med_p < 0.35, "expected sine around 0.25 amplitude, got median {med_p} max {max_p}");
}
