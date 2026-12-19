//! A recording of the calls the plugin makes, for replaying a game session
//! without the game (`examples/replay.rs`): `RAYTRACED_AUDIO_RECORD=<file>`.
//! One line a call, the seconds since `ra_create` first. Clips are
//! recorded by their length only; the replay plays noise of that length.

use std::fmt::Arguments;
use std::fs::File;
use std::io::{BufWriter, Write};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;
use std::time::Instant;

static ON: AtomicBool = AtomicBool::new(false);
static REC: Mutex<Option<(BufWriter<File>, Instant, Instant)>> = Mutex::new(None);

pub fn start() {
    let Ok(path) = std::env::var("RAYTRACED_AUDIO_RECORD") else {
        return;
    };
    if let Ok(f) = File::create(&path) {
        let now = Instant::now();
        *REC.lock().unwrap() = Some((BufWriter::new(f), now, now));
        ON.store(true, Ordering::Relaxed);
    }
}

pub fn stop() {
    if ON.swap(false, Ordering::Relaxed) {
        if let Some((mut w, _, _)) = REC.lock().unwrap().take() {
            let _ = w.flush();
        }
    }
}

#[inline]
pub fn on() -> bool {
    ON.load(Ordering::Relaxed)
}

pub fn line(args: Arguments) {
    if let Some((w, t0, flushed)) = REC.lock().unwrap().as_mut() {
        let _ = writeln!(w, "{:.4} {}", t0.elapsed().as_secs_f64(), args);
        if flushed.elapsed().as_secs_f32() > 0.5 {
            let _ = w.flush();
            *flushed = Instant::now();
        }
    }
}

/// Records a call when recording: `rec!("op {} {}", a, b)`.
macro_rules! rec {
    ($($t:tt)*) => {
        if crate::record::on() {
            crate::record::line(format_args!($($t)*));
        }
    };
}
pub(crate) use rec;

/// Until `stop`: every tick's statistics (`ra_trace_stats`, then the output
/// load of `ra_stats`) as `tick` lines, and the process's CPU time (s) every
/// half second as `cpu` lines (Linux only).
pub fn ticks(ctx: *mut crate::Ctx, stop: std::sync::Arc<AtomicBool>) {
    // a line for every frame the simulation publishes: a tick or an exact frame
    let mut last = (-1.0, -1.0);
    let mut s = [0f32; 15];
    let mut o = [0f32; 4];
    let mut cpu_at = Instant::now() - std::time::Duration::from_secs(1);
    while !stop.load(Ordering::Relaxed) {
        unsafe {
            crate::ra_trace_stats(ctx, s.as_mut_ptr(), 15);
            if (s[1], s[14]) != last {
                last = (s[1], s[14]);
                crate::ra_stats(ctx, o.as_mut_ptr());
                let mut l = String::from("tick");
                for v in s.iter().chain(&o[2..3]) {
                    l += &format!(" {v}");
                }
                line(format_args!("{l}"));
            }
        }
        if cpu_at.elapsed().as_secs_f32() >= 0.5 {
            cpu_at = Instant::now();
            if let Some(c) = cpu_seconds() {
                line(format_args!("cpu {c:.3}"));
            }
        }
        std::thread::sleep(std::time::Duration::from_micros(500));
    }
}

/// The process's user and system time (s), from /proc/self/stat.
pub fn cpu_seconds() -> Option<f64> {
    let s = std::fs::read_to_string("/proc/self/stat").ok()?;
    let f: Vec<&str> = s.rsplit(')').next()?.split_whitespace().collect();
    // utime and stime, fields 14 and 15 of stat, in clock ticks of 1/100 s
    Some((f.get(11)?.parse::<f64>().ok()? + f.get(12)?.parse::<f64>().ok()?) / 100.0)
}
