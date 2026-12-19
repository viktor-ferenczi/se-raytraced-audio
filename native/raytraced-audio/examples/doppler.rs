//! Pitch of a steady 1 kHz source while the listener walks past it (SE-2863).
//!
//! Drives the C ABI in real time, as the plugin does: no output device, the
//! mix captured to a WAV. The listener passes the source 3 m away along a
//! straight line; its pose is sent at 60 updates a second, each update one
//! game step (1/60 s) further along. The cases differ in when the updates
//! arrive (`Timing`). The capture's pitch is measured every 10 ms in cents
//! against 1 kHz and split into the slow part (the Doppler curve, a 250 ms
//! moving average) and the rest (flutter).
//!
//! `cargo run --release --example doppler [trace.tsv]`, with the plugin's
//! Doppler strength (0 … 1) in `DOPPLER_STRENGTH` (default 1, physical).
//! A trace file (`RAYTRACED_AUDIO_POSE_TRACE`) has one line per game
//! update: the wall-clock time (s) the plugin sent the pose, then the
//! listener's x y z in engine coordinates. It is replayed as it was
//! recorded, the source put 3 m off the middle of the recorded path.

use raytraced_audio::*;
use std::time::{Duration, Instant};

const RATE: f32 = 48_000.0;
const F0: f32 = 1000.0;
const C: f32 = 343.0;
const STEP: f64 = 1.0 / 60.0;
const PASS_S: f64 = 6.0;
const SIDE: f32 = 3.0;

#[derive(Clone, Copy, Debug)]
enum Timing {
    /// Every update exactly 1/60 s after the previous one.
    Steady,
    /// Each update late by 0 to `ms` (uniform), as the game thread's work
    /// before the plugin's Update varies from frame to frame.
    Jitter(f64),
    /// Every `every` updates one is late by most of a frame and the next
    /// on time (the game catching up after a slow frame).
    Hitch(usize),
}

struct Rng(u32);
impl Rng {
    fn next(&mut self) -> f64 {
        self.0 = self.0.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
        (self.0 >> 8) as f64 / (1u32 << 24) as f64
    }
}

/// (wall time the update is sent, listener position) for each update.
fn synthetic(speed: f32, timing: Timing) -> Vec<(f64, [f32; 3])> {
    let n = (PASS_S / STEP) as usize;
    let mut rng = Rng(12345);
    (0..n)
        .map(|k| {
            let game = k as f64 * STEP;
            let late = match timing {
                Timing::Steady => 0.0,
                Timing::Jitter(ms) => rng.next() * ms / 1000.0,
                Timing::Hitch(every) => {
                    if k % every == 0 {
                        STEP * 0.9
                    } else {
                        0.0
                    }
                }
            };
            let x = speed * (game - PASS_S / 2.0) as f32;
            (game + late, [x, 0.0, 1.7])
        })
        .collect()
}

fn strength() -> f32 {
    std::env::var("DOPPLER_STRENGTH")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(1.0)
}

fn trace(path: &str) -> Vec<(f64, [f32; 3])> {
    let text = std::fs::read_to_string(path).expect("read the trace");
    let rows: Vec<(f64, [f32; 3])> = text
        .lines()
        .filter(|l| !l.starts_with('#') && !l.trim().is_empty())
        .map(|l| {
            let v: Vec<f64> = l.split_whitespace().map(|x| x.parse().unwrap()).collect();
            (v[0], [v[1] as f32, v[2] as f32, v[3] as f32])
        })
        .collect();
    let t0 = rows[0].0;
    rows.into_iter().map(|(t, p)| (t - t0, p)).collect()
}

/// The capture's samples, left and right averaged.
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

/// Frequency of each 20 ms window, 10 ms apart, from interpolated
/// upward zero crossings. NaN where the window is too quiet.
fn pitch_track(x: &[f32]) -> Vec<f32> {
    let (win, hop) = (960, 480);
    let mut out = Vec::new();
    let mut at = 0;
    while at + win <= x.len() {
        let w = &x[at..at + win];
        let peak = w.iter().fold(0f32, |m, v| m.max(v.abs()));
        let mut crossings = Vec::new();
        for i in 1..w.len() {
            if w[i - 1] < 0.0 && w[i] >= 0.0 {
                crossings.push(i as f32 - 1.0 + w[i - 1] / (w[i - 1] - w[i]));
            }
        }
        out.push(if peak < 1e-5 || crossings.len() < 3 {
            f32::NAN
        } else {
            let n = crossings.len() - 1;
            n as f32 * RATE / (crossings[n] - crossings[0])
        });
        at += hop;
    }
    out
}

struct Measured {
    /// Largest slow shift either way (cents).
    doppler: f32,
    /// RMS of the shift around its slow curve (cents).
    flutter_rms: f32,
    /// 99th percentile of the flutter's size (cents).
    flutter_p99: f32,
}

fn measure(track: &[f32]) -> Measured {
    let cents: Vec<f32> = track.iter().map(|f| 1200.0 * (f / F0).log2()).collect();
    // the steady pass: the motion starts 0.5 s into the capture, and a
    // step from standing to full speed overshoots for about a second; the
    // last 0.5 s is the stop
    let valid: Vec<usize> = (0..cents.len()).filter(|&i| cents[i].is_finite()).collect();
    let (lo, hi) = (valid[0].max(200), valid[valid.len() - 1].saturating_sub(50));
    let half = 12; // 250 ms moving average
    let mut slow_max = 0f32;
    let mut dev = Vec::new();
    for i in lo + half..hi - half {
        let w: Vec<f32> = cents[i - half..=i + half]
            .iter()
            .copied()
            .filter(|c| c.is_finite())
            .collect();
        if w.len() < 2 * half || !cents[i].is_finite() {
            continue;
        }
        let slow = w.iter().sum::<f32>() / w.len() as f32;
        slow_max = slow_max.max(slow.abs());
        dev.push(cents[i] - slow);
    }
    let rms = (dev.iter().map(|d| d * d).sum::<f32>() / dev.len() as f32).sqrt();
    let mut abs: Vec<f32> = dev.iter().map(|d| d.abs()).collect();
    abs.sort_by(f32::total_cmp);
    Measured {
        doppler: slow_max,
        flutter_rms: rms,
        flutter_p99: abs[abs.len() * 99 / 100],
    }
}

fn run(label: &str, poses: &[(f64, [f32; 3])], source: [f32; 3], dir: &str) -> Measured {
    let wav = format!("{dir}/{}.wav", label.replace([' ', '/', '(', ')'], "_"));
    let path = format!("{wav}\0");
    unsafe {
        let ctx = ra_create(1, 20.0, 1, path.as_ptr());
        assert!(!ctx.is_null(), "ra_create failed");
        ra_doppler(ctx, strength());
        let sine: Vec<f32> = (0..RATE as usize)
            .map(|k| (std::f32::consts::TAU * F0 * k as f32 / RATE).sin())
            .collect();
        let clip = ra_clip_create(ctx, sine.as_ptr(), sine.len() as u32, RATE);
        ra_listener(ctx, poses[0].1.as_ptr(), 0.0, 0.0, 0.0);
        let src = ra_source_add(ctx, source.as_ptr(), 1.0);
        ra_play(ctx, src, 0, clip, 0.5, 1.0);
        ra_master(ctx, 1.0);
        std::thread::sleep(Duration::from_millis(500));
        let start = Instant::now();
        for (t, p) in poses {
            let due = Duration::from_secs_f64(*t);
            if let Some(wait) = due.checked_sub(start.elapsed()) {
                std::thread::sleep(wait);
            }
            ra_listener(ctx, p.as_ptr(), 0.0, 0.0, 0.0);
            ra_source_set(ctx, src, source.as_ptr(), 1);
        }
        std::thread::sleep(Duration::from_millis(300));
        ra_destroy(ctx);
    }
    measure(&pitch_track(&read_wav(&wav)))
}

fn main() {
    let dir =
        std::env::var("DOPPLER_OUT").unwrap_or_else(|_| std::env::temp_dir().display().to_string());
    println!("case\tspeed m/s\texpected cents\tdoppler cents\tflutter rms\tflutter p99");
    if let Some(file) = std::env::args().nth(1) {
        let poses = trace(&file);
        let mid = poses[poses.len() / 2].1;
        let source = [mid[0], mid[1] + SIDE, mid[2]];
        let span = poses.last().unwrap().0 - poses[0].0;
        let d = |a: [f32; 3], b: [f32; 3]| {
            ((a[0] - b[0]).powi(2) + (a[1] - b[1]).powi(2) + (a[2] - b[2]).powi(2)).sqrt()
        };
        let len: f32 = poses.windows(2).map(|w| d(w[0].1, w[1].1)).sum();
        let speed = len / span as f32;
        let m = run("trace", &poses, source, &dir);
        println!(
            "trace\t{speed:.1}\t-\t{:.1}\t{:.1}\t{:.1}",
            m.doppler, m.flutter_rms, m.flutter_p99
        );
        return;
    }
    let source = [0.0, SIDE, 1.7];
    for speed in [3.0f32, 6.0, 10.0] {
        // the shift 2.5 s after the closest point: v·cos(θ)/c
        let x = speed * 2.5;
        let expected =
            1200.0 * (1.0 + strength() * speed * x / (x * x + SIDE * SIDE).sqrt() / C).log2();
        for timing in [Timing::Steady, Timing::Jitter(6.0), Timing::Hitch(10)] {
            let label = format!("{timing:?} {speed}");
            let m = run(&label, &synthetic(speed, timing), source, &dir);
            println!(
                "{timing:?}\t{speed}\t{expected:.1}\t{:.1}\t{:.1}\t{:.1}",
                m.doppler, m.flutter_rms, m.flutter_p99
            );
        }
    }
}
