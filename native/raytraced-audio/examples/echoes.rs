//! A steady 1 kHz tone in a metal room while the listener walks away from
//! it and stands still (SE-2876): the jukebox in a station lounge.
//!
//! Drives the C ABI in real time, as the plugin does: no output device, the
//! mix captured to a WAV. The room is 16 × 10 × 4 m, the source 1.5 m off
//! one end. The listener stands 1.5 m from it, walks 9 m away at
//! `WALK_SPEED` m/s (default 3), stands, and walks back. Each phase's
//! capture is cut into 0.5 s windows; for each the power 15–60 Hz off
//! 1 kHz (what a delay moving in steps at the 20 Hz tick adds) is given in
//! dB under the power within 12 Hz of it (the tone and its Doppler
//! spread), and the RMS of the pitch around its 250 ms average (cents).
//!
//! `cargo run --release --example echoes`, with the Doppler strength
//! (0 … 1) in `DOPPLER_STRENGTH` (default 0.35), the quality (0 … 3) in
//! `QUALITY` (default 3, ultra).

use raytraced_audio::*;
use std::time::{Duration, Instant};

const RATE: f32 = 48_000.0;
const F0: f32 = 1000.0;
const STEP: f64 = 1.0 / 60.0;

fn env<T: std::str::FromStr>(name: &str, default: T) -> T {
    std::env::var(name)
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(default)
}

fn read_wav(path: &str) -> Vec<f32> {
    let b = std::fs::read(path).expect("read the capture");
    b[44..]
        .chunks_exact(8)
        .map(|c| {
            let l = f32::from_le_bytes(c[..4].try_into().unwrap());
            let r = f32::from_le_bytes(c[4..].try_into().unwrap());
            0.5 * (l + r)
        })
        .collect()
}

/// Power 15–60 Hz off F0 under the power within 12 Hz of it (dB), Hann
/// windowed.
fn sidebands_db(x: &[f32]) -> f32 {
    let n = x.len();
    let w: Vec<f64> = x
        .iter()
        .enumerate()
        .map(|(i, &v)| v as f64 * (0.5 - 0.5 * (std::f64::consts::TAU * i as f64 / n as f64).cos()))
        .collect();
    let bin = RATE as f64 / n as f64;
    let band = |lo: f64, hi: f64| {
        let mut p = 0.0;
        let mut k = (lo / bin).ceil() as usize;
        while (k as f64) * bin < hi {
            let dw = std::f64::consts::TAU * k as f64 / n as f64;
            let (mut re, mut im) = (0.0, 0.0);
            for (i, v) in w.iter().enumerate() {
                re += v * (dw * i as f64).cos();
                im -= v * (dw * i as f64).sin();
            }
            p += re * re + im * im;
            k += 1;
        }
        p
    };
    let f0 = F0 as f64;
    let inside = band(f0 - 12.0, f0 + 12.0);
    let outside = band(f0 - 60.0, f0 - 15.0) + band(f0 + 15.0, f0 + 60.0);
    10.0 * (outside / inside.max(1e-30)).log10() as f32
}

/// Pitch (Hz) of each 20 ms window, 10 ms apart, from zero crossings.
fn pitch_track(x: &[f32]) -> Vec<f32> {
    x.windows(960)
        .step_by(480)
        .map(|w| {
            let c: Vec<f32> = (1..w.len())
                .filter(|&i| w[i - 1] < 0.0 && w[i] >= 0.0)
                .map(|i| i as f32 - 1.0 + w[i - 1] / (w[i - 1] - w[i]))
                .collect();
            if c.len() < 3 {
                f32::NAN
            } else {
                (c.len() - 1) as f32 * RATE / (c[c.len() - 1] - c[0])
            }
        })
        .collect()
}

fn flutter_cents(x: &[f32]) -> f32 {
    let cents: Vec<f32> = pitch_track(x)
        .iter()
        .map(|f| 1200.0 * (f / F0).log2())
        .collect();
    let half = 12;
    let mut dev = Vec::new();
    for i in half..cents.len().saturating_sub(half) {
        let w = &cents[i - half..=i + half];
        if w.iter().all(|c| c.is_finite()) {
            dev.push(cents[i] - w.iter().sum::<f32>() / w.len() as f32);
        }
    }
    (dev.iter().map(|d| d * d).sum::<f32>() / dev.len().max(1) as f32).sqrt()
}

fn main() {
    let strength = env("DOPPLER_STRENGTH", 0.35f32);
    let quality = env("QUALITY", 3u32);
    let speed = env("WALK_SPEED", 3.0f32);
    let dir =
        std::env::var("ECHOES_OUT").unwrap_or_else(|_| std::env::temp_dir().display().to_string());
    let wav = format!("{dir}/echoes-{strength}-{quality}.wav");

    let source = [1.5f32, 5.0, 1.2];
    let near = [3.0f32, 5.0, 1.7];
    let walk = 9.0f32;
    // (name, seconds, where the listener is at the phase's end)
    let phases: [(&str, f64, f32); 4] = [
        ("stand near", 3.0, 0.0),
        ("walk away", (walk / speed) as f64, walk),
        ("stand far", 3.0, walk),
        ("walk back", (walk / speed) as f64, 0.0),
    ];

    let path = format!("{wav}\0");
    let lead_in = 1.5;
    unsafe {
        let ctx = ra_create(quality, 20.0, 1, path.as_ptr());
        assert!(!ctx.is_null(), "ra_create failed");
        ra_doppler(ctx, strength);
        ra_geometry_begin(ctx);
        let t = 0.3f32;
        let (x0, x1, y0, y1, z0, z1) = (0.0f32, 16.0, 0.0, 10.0, 0.0, 4.0);
        for (lo, hi) in [
            ([x0 - t, y0 - t, z0 - t], [x1 + t, y1 + t, z0]),
            ([x0 - t, y0 - t, z1], [x1 + t, y1 + t, z1 + t]),
            ([x0 - t, y0 - t, z0], [x0, y1 + t, z1]),
            ([x1, y0 - t, z0], [x1 + t, y1 + t, z1]),
            ([x0, y0 - t, z0], [x1, y0, z1]),
            ([x0, y1, z0], [x1, y1 + t, z1]),
        ] {
            ra_geometry_add_box(ctx, lo.as_ptr(), hi.as_ptr(), 0);
        }
        ra_geometry_commit(ctx);
        let sine: Vec<f32> = (0..RATE as usize)
            .map(|k| (std::f32::consts::TAU * F0 * k as f32 / RATE).sin())
            .collect();
        let clip = ra_clip_create(ctx, sine.as_ptr(), sine.len() as u32, RATE);
        ra_listener(ctx, near.as_ptr(), std::f32::consts::PI, 0.0, 0.0);
        let src = ra_source_add(ctx, source.as_ptr(), 1.0);
        ra_play(ctx, src, 0, clip, 0.5, 1.0);
        ra_master(ctx, 1.0);
        std::thread::sleep(Duration::from_secs_f64(lead_in));
        let start = Instant::now();
        let mut game = 0.0;
        let mut at = 0.0f32;
        for &(_, secs, to) in &phases {
            let from = at;
            let n = (secs / STEP).round() as usize;
            for k in 1..=n {
                game += STEP;
                if let Some(wait) = Duration::from_secs_f64(game).checked_sub(start.elapsed()) {
                    std::thread::sleep(wait);
                }
                at = from + (to - from) * k as f32 / n as f32;
                let p = [near[0] + at, near[1], near[2]];
                ra_listener(ctx, p.as_ptr(), std::f32::consts::PI, 0.0, 0.0);
                ra_source_set(ctx, src, source.as_ptr(), 1);
            }
        }
        std::thread::sleep(Duration::from_millis(300));
        ra_destroy(ctx);
    }

    let x = read_wav(&wav);
    let peak = x.iter().fold(0f32, |m, v| m.max(v.abs()));
    println!(
        "strength {strength} quality {quality} speed {speed} m/s, peak {peak:.3}, capture {wav}"
    );
    println!("phase\tsidebands dB (median / worst of 0.5 s windows)\tflutter cents rms");
    let mut t0 = lead_in;
    for &(name, secs, _) in &phases {
        // skip the first 0.25 s of each phase (the step in speed)
        let a = ((t0 + 0.25) * RATE as f64) as usize;
        let b = (((t0 + secs) * RATE as f64) as usize).min(x.len());
        t0 += secs;
        let seg = &x[a.min(b)..b];
        let mut sb: Vec<f32> = seg
            .chunks_exact(RATE as usize / 2)
            .map(sidebands_db)
            .collect();
        sb.sort_by(f32::total_cmp);
        if sb.is_empty() {
            continue;
        }
        println!(
            "{name}\t{:.1} / {:.1}\t{:.2}",
            sb[sb.len() / 2],
            sb[sb.len() - 1],
            flutter_cents(seg)
        );
    }
}
