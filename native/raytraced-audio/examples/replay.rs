//! Replays a game session recorded with `RAYTRACED_AUDIO_RECORD` (SE-2897)
//! in real time, through the C ABI, without the game: the same geometry,
//! door objects, sources, voices and listener path at the same times. Clips
//! are noise of the recorded length. No output device; the mix is captured.
//!
//! It reports, for the time the listener moves and the time it stands
//! still: the ticks a second, the tick's wall-clock and its parts, the GPU
//! walk, how often a tick took longer than its period, the CPU time of the
//! process, the output's render load, and how far the mix's level in 10 ms
//! windows strays from the 200 ms around it (the stutter). With
//! `REPLAY_LOOPS_ONLY=1`, the default, only looping voices play, so the
//! clips' own level is steady and what moves it is the engine.
//!
//! `cargo run --release --features gpu --example replay -- <recording>`
//! replays (and records the replay, its ticks included, next to its
//! capture); `-- --analyze <recording> [capture]` only reports on a
//! recording, such as one made in game, whose ticks it carries.
//!
//! Environment: `COMPUTE` cpu (default) or gpu, `QUALITY` (0 … 3) and
//! `TICK_HZ` instead of the recorded ones, `REPLAY_OUT` the folder of the
//! capture and the JSON summary (default: the temp folder), `REPLAY_NAME`
//! their name, `REPLAY_FROM`/`REPLAY_TO` the part of the recording (s).

use raytraced_audio::*;
use std::collections::HashMap;
use std::time::{Duration, Instant};

/// Seconds at the start left out of the numbers (the first trace).
const SETTLE: f64 = 3.0;

fn env<T: std::str::FromStr>(name: &str, default: T) -> T {
    std::env::var(name)
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(default)
}

struct Line {
    t: f64,
    op: String,
    args: Vec<String>,
}

fn parse(path: &str) -> Vec<Line> {
    std::fs::read_to_string(path)
        .expect("read the recording")
        .lines()
        .filter_map(|l| {
            let mut it = l.split_whitespace();
            let t = it.next()?.parse().ok()?;
            let op = it.next()?.to_string();
            Some(Line {
                t,
                op,
                args: it.map(str::to_string).collect(),
            })
        })
        .collect()
}

fn f(a: &[String], i: usize) -> f32 {
    a.get(i).and_then(|v| v.parse().ok()).unwrap_or(0.0)
}
fn u(a: &[String], i: usize) -> u32 {
    a.get(i).and_then(|v| v.parse().ok()).unwrap_or(0)
}
fn v3(a: &[String], i: usize) -> [f32; 3] {
    [f(a, i), f(a, i + 1), f(a, i + 2)]
}

/// Low-passed white noise: game sounds have most of their energy below 4 kHz.
fn noise(len: usize, seed: u32) -> Vec<f32> {
    let mut x = seed.wrapping_mul(2654435761).max(1);
    let mut lp = 0.0f32;
    (0..len)
        .map(|_| {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            let w = (x as f32 / u32::MAX as f32) * 2.0 - 1.0;
            lp += 0.3 * (w - lp);
            0.5 * lp
        })
        .collect()
}

fn pct(v: &[f32], p: f32) -> f32 {
    if v.is_empty() {
        return f32::NAN;
    }
    let mut v = v.to_vec();
    v.sort_by(f32::total_cmp);
    v[((v.len() - 1) as f32 * p).round() as usize]
}

struct Tick {
    at: f64,
    /// `ra_trace_stats` (17 values), then the output load
    stats: [f32; 18],
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.first().is_some_and(|a| a == "--analyze") {
        let rec = args
            .get(1)
            .expect("usage: replay --analyze <recording> [capture]");
        analyze(rec, args.get(2).map(String::as_str), 0.0);
        return;
    }
    let path = args.first().expect("usage: replay <recording>");
    let lines = parse(path);
    let gpu = std::env::var("COMPUTE").is_ok_and(|v| v == "gpu");
    let loops_only = env("REPLAY_LOOPS_ONLY", 1u32) == 1;
    let from = env("REPLAY_FROM", 0.0f64);
    let to = env("REPLAY_TO", f64::MAX);
    let dir =
        std::env::var("REPLAY_OUT").unwrap_or_else(|_| std::env::temp_dir().display().to_string());
    let name =
        std::env::var("REPLAY_NAME")
            .unwrap_or_else(|_| if gpu { "gpu".into() } else { "cpu".into() });
    let wav = format!("{dir}/replay-{name}.wav");
    let own = format!("{dir}/replay-{name}.rec");
    let _ = std::fs::remove_file(&wav);
    std::env::set_var("RAYTRACED_AUDIO_RECORD", &own);

    let create = lines
        .iter()
        .find(|l| l.op == "create")
        .expect("no create in the recording");
    let quality = env("QUALITY", u(&create.args, 0));
    let tick_hz = env("TICK_HZ", f(&create.args, 1));
    let flags = 1 | 2 | if gpu { 4 } else { 0 };
    let cpath = format!("{wav}\0");

    unsafe {
        let ctx = ra_create(quality, tick_hz, flags, cpath.as_ptr());
        assert!(!ctx.is_null(), "ra_create failed");
        let start = Instant::now();
        let mut clips: HashMap<u32, u32> = HashMap::new();
        let mut srcs: HashMap<u32, u32> = HashMap::new();
        let mut voices: HashMap<u32, u32> = HashMap::new();
        let mut objs: HashMap<u32, u32> = HashMap::new();
        let t_end = lines.last().map_or(0.0, |l| l.t).min(to);
        // what comes before `from` (geometry, clips, sources) is applied at once
        for l in &lines {
            if l.t > t_end {
                break;
            }
            if l.t >= from {
                if let Some(wait) = Duration::from_secs_f64(l.t - from).checked_sub(start.elapsed())
                {
                    std::thread::sleep(wait);
                }
            }
            let a = &l.args;
            match l.op.as_str() {
                "quality" => {
                    ra_set_quality(ctx, env("QUALITY", u(a, 0)));
                }
                "clip" => {
                    let n = noise(u(a, 1) as usize, u(a, 0));
                    clips.insert(
                        u(a, 0),
                        ra_clip_create(ctx, n.as_ptr(), n.len() as u32, 48_000.0),
                    );
                }
                "release" => {
                    if let Some(c) = clips.remove(&u(a, 0)) {
                        ra_clip_release(ctx, c);
                    }
                }
                "src" => {
                    let p = v3(a, 1);
                    srcs.insert(u(a, 0), ra_source_add(ctx, p.as_ptr(), f(a, 4)));
                }
                "srcset" => {
                    if let Some(&s) = srcs.get(&u(a, 0)) {
                        let p = v3(a, 1);
                        ra_source_set(ctx, s, p.as_ptr(), u(a, 4));
                    }
                }
                "srcloud" => {
                    if let Some(&s) = srcs.get(&u(a, 0)) {
                        ra_source_loudness(ctx, s, f(a, 1));
                    }
                }
                "srcgain" => {
                    if let Some(&s) = srcs.get(&u(a, 0)) {
                        ra_source_gain(ctx, s, f(a, 1));
                    }
                }
                "srcrm" => {
                    if let Some(s) = srcs.remove(&u(a, 0)) {
                        ra_source_remove(ctx, s);
                    }
                }
                "play" => {
                    let looped = clips.get(&u(a, 3)).copied().unwrap_or(0);
                    let first = if loops_only {
                        0
                    } else {
                        clips.get(&u(a, 2)).copied().unwrap_or(0)
                    };
                    if looped == 0 && first == 0 {
                        continue;
                    }
                    if let Some(&s) = srcs.get(&u(a, 1)) {
                        voices.insert(u(a, 0), ra_play(ctx, s, first, looped, f(a, 4), f(a, 5)));
                    }
                }
                "stop" => {
                    if let Some(h) = voices.remove(&u(a, 0)) {
                        ra_stop(ctx, h);
                    }
                }
                "lis" => {
                    let p = v3(a, 0);
                    ra_listener(ctx, p.as_ptr(), f(a, 3), f(a, 4), f(a, 5));
                }
                "doppler" => ra_doppler(ctx, f(a, 0)),
                "refl" => ra_material_reflection(ctx, u(a, 0), f(a, 1)),
                "master" => ra_master(ctx, f(a, 0)),
                "ear" => ra_ear(ctx, u(a, 0), f(a, 1), f(a, 2)),
                "gbegin" => ra_geometry_begin(ctx),
                "gbox" => {
                    let (lo, hi) = (v3(a, 1), v3(a, 4));
                    ra_geometry_add_box(ctx, lo.as_ptr(), hi.as_ptr(), u(a, 0));
                }
                "gmesh" => {
                    let (nv, ni) = (u(a, 1) as usize, u(a, 2) as usize);
                    let v: Vec<f32> = (0..nv * 3).map(|k| f(a, 3 + k)).collect();
                    let i: Vec<u32> = (0..ni).map(|k| u(a, 3 + nv * 3 + k)).collect();
                    ra_geometry_add_mesh(
                        ctx,
                        v.as_ptr(),
                        nv as u32,
                        i.as_ptr(),
                        ni as u32,
                        u(a, 0),
                    );
                }
                "gcommit" => ra_geometry_commit(ctx),
                "oadd" => {
                    let (lo, hi) = (v3(a, 2), v3(a, 5));
                    objs.insert(
                        u(a, 0),
                        ra_object_add(ctx, lo.as_ptr(), hi.as_ptr(), u(a, 1)),
                    );
                }
                "oset" | "oap" => {
                    if let Some(&o) = objs.get(&u(a, 0)) {
                        let (lo, hi) = (v3(a, 1), v3(a, 4));
                        if l.op == "oset" {
                            ra_object_set(ctx, o, lo.as_ptr(), hi.as_ptr());
                        } else {
                            ra_object_aperture(ctx, o, lo.as_ptr(), hi.as_ptr());
                        }
                    }
                }
                "oen" => {
                    if let Some(&o) = objs.get(&u(a, 0)) {
                        ra_object_enabled(ctx, o, u(a, 1));
                    }
                }
                "orm" => {
                    if let Some(o) = objs.remove(&u(a, 0)) {
                        ra_object_remove(ctx, o);
                    }
                }
                _ => {}
            }
        }
        ra_destroy(ctx);
    }
    println!(
        "compute {}, quality {quality}, {tick_hz} Hz",
        if gpu { "gpu" } else { "cpu" }
    );
    let json = analyze(&own, Some(&wav), from);
    std::fs::write(format!("{dir}/replay-{name}.json"), json).expect("write the summary");
}

/// Prints the numbers of a recording, moving and standing, and returns them as JSON.
/// `from`: where in the listener's path of the recording its ticks start
/// (a replay of a part of a recording records its own path from 0).
fn analyze(path: &str, capture: Option<&str>, _from: f64) -> String {
    let lines = parse(path);
    let tick_hz = lines
        .iter()
        .find(|l| l.op == "create")
        .map_or(20.0, |l| f(&l.args, 1));
    let poses: Vec<(f64, [f32; 3])> = lines
        .iter()
        .filter(|l| l.op == "lis")
        .map(|l| (l.t, v3(&l.args, 0)))
        .collect();
    // every published frame: a tick line for each tick and each exact frame
    let frames: Vec<Tick> = lines
        .iter()
        .filter(|l| l.op == "tick")
        .map(|l| {
            // the stats as many as the recording has (older ones fewer),
            // then the load
            let n = l.args.len().saturating_sub(1);
            let stats = core::array::from_fn(|i| match i {
                17 => f(&l.args, n),
                _ if i < n => f(&l.args, i),
                _ => 0.0,
            });
            Tick { at: l.t, stats }
        })
        .collect();
    let ticks: Vec<&Tick> = frames
        .iter()
        .enumerate()
        .filter(|&(i, k)| i == 0 || k.stats[1] != frames[i - 1].stats[1])
        .map(|(_, k)| k)
        .collect();
    let cpu: Vec<(f64, f64)> = lines
        .iter()
        .filter(|l| l.op == "cpu")
        .map(|l| (l.t, f(&l.args, 0) as f64))
        .collect();
    let wall = lines.last().map_or(0.0, |l| l.t);
    let speed_at = |t: f64| -> f32 {
        let i = poses.partition_point(|p| p.0 < t);
        let j = poses.partition_point(|p| p.0 < t - 0.25);
        if i == 0 || i <= j + 1 {
            return 0.0;
        }
        let (a, b) = (poses[j], poses[i - 1]);
        let d = ((a.1[0] - b.1[0]).powi(2) + (a.1[1] - b.1[1]).powi(2) + (a.1[2] - b.1[2]).powi(2))
            .sqrt();
        d / (b.0 - a.0).max(0.05) as f32
    };
    let moving = |t: f64| speed_at(t) > 0.5;
    let period = 1000.0 / tick_hz;
    let env10 = capture
        .map(|c| envelope_db(&read_wav(c), 480))
        .unwrap_or_default();
    let gpu_found = ticks.iter().any(|k| k.stats[3] > 0.0);
    let settle = poses.first().map_or(0.0, |p| p.0) + SETTLE;
    let mut json = String::from("{");
    for (label, want) in [("moving", true), ("still", false)] {
        let span = {
            let n = ((wall - settle) / 0.01).max(0.0) as usize;
            (0..n)
                .filter(|&k| moving(settle + k as f64 * 0.01) == want)
                .count() as f64
                * 0.01
        };
        let sel: Vec<&Tick> = ticks
            .iter()
            .copied()
            .filter(|k| k.at > settle && moving(k.at) == want)
            .collect();
        if sel.is_empty() || span < 1.0 {
            continue;
        }
        let col = |i: usize| sel.iter().map(|k| k.stats[i]).collect::<Vec<f32>>();
        let tick = col(0);
        let over = tick.iter().filter(|&&t| t > period).count();
        let walk = col(2);
        let gaps: Vec<f32> = ticks
            .windows(2)
            .filter(|w| w[1].at > settle && moving(w[1].at) == want)
            .map(|w| ((w[1].at - w[0].at) * 1000.0) as f32)
            .collect();
        let parts: Vec<f32> = (5..13).map(|i| pct(&col(i), 0.5)).collect();
        let load = col(17);
        let exact = col(13);
        // exact frames a second: their count's growth over the phase's ticks
        // the longest time the sound's paths stood still: between published frames
        let frame_gaps: Vec<f32> = frames
            .windows(2)
            .filter(|w| w[1].at > settle && moving(w[1].at) == want)
            .map(|w| ((w[1].at - w[0].at) * 1000.0) as f32)
            .collect();
        let exacts = frames
            .windows(2)
            .filter(|w| w[1].at > settle && moving(w[1].at) == want)
            .map(|w| (w[1].stats[14] - w[0].stats[14]).max(0.0))
            .sum::<f32>()
            / span as f32;
        let (mut cs, mut ws) = (0.0, 0.0);
        for w in cpu.windows(2) {
            if w[0].0 > settle && moving(0.5 * (w[0].0 + w[1].0)) == want {
                cs += w[1].1 - w[0].1;
                ws += w[1].0 - w[0].0;
            }
        }
        // the stutter: 10 ms windows off the median of the 200 ms around them
        let (mut dev, mut jumps) = (Vec::new(), 0usize);
        for k in 10..env10.len().saturating_sub(10) {
            let t = k as f64 * 0.01;
            if t < settle || moving(t) != want || env10[k] < -70.0 {
                continue;
            }
            let med = pct(&env10[k - 10..k + 10], 0.5);
            dev.push((env10[k] - med).abs());
            if (env10[k] - env10[k - 1]).abs() > 3.0 {
                jumps += 1;
            }
        }
        let secs = (dev.len() as f32 * 0.01).max(1e-3);
        println!(
            "{label}: {span:.1} s, {:.1} ticks/s, tick p50 {:.1} p95 {:.1} max {:.1} ms (period {period:.0}), over the period {over} ({:.0}%), between ticks p95 {:.0} max {:.0} ms, GPU walk p50 {:.1} p95 {:.1} ms, GPU memory {:.0} MiB allocated, {:.0} reserved\n  {:.0} exact frames/s, p50 {:.1} p95 {:.1} ms, between frames p50 {:.1} p95 {:.1} max {:.1} ms\n  parts p50: direct {:.2} edge {:.2} edge2 {:.2} early {:.2} late {:.2} chains {:.2} fold {:.2} portals {:.2} ms\n  CPU {:.0}% of a core, output load p95 {:.0}% max {:.0}%, level off the 200 ms median p50 {:.2} p95 {:.2} dB, 10 ms steps over 3 dB {:.2}/s",
            sel.len() as f64 / span,
            pct(&tick, 0.5),
            pct(&tick, 0.95),
            pct(&tick, 1.0),
            100.0 * over as f32 / sel.len() as f32,
            pct(&gaps, 0.95),
            pct(&gaps, 1.0),
            pct(&walk, 0.5),
            pct(&walk, 0.95),
            pct(&col(15), 1.0),
            pct(&col(16), 1.0),
            exacts,
            pct(&exact, 0.5),
            pct(&exact, 0.95),
            pct(&frame_gaps, 0.5),
            pct(&frame_gaps, 0.95),
            pct(&frame_gaps, 1.0),
            parts[0], parts[1], parts[2], parts[3], parts[4], parts[5], parts[6], parts[7],
            100.0 * cs / ws.max(1e-9),
            100.0 * pct(&load, 0.95),
            100.0 * pct(&load, 1.0),
            pct(&dev, 0.5),
            pct(&dev, 0.95),
            jumps as f32 / secs,
        );
        json += &format!(
            "\"{label}\":{{\"seconds\":{span:.1},\"ticks_per_s\":{:.2},\"tick_p50\":{:.2},\"tick_p95\":{:.2},\"tick_max\":{:.2},\"over_period\":{over},\"gap_p95\":{:.1},\"gap_max\":{:.1},\"walk_p50\":{:.2},\"walk_p95\":{:.2},\"gpu_mib\":{:.1},\"gpu_reserved_mib\":{:.1},\"exacts_per_s\":{:.1},\"exact_p50\":{:.2},\"exact_p95\":{:.2},\"frame_gap_p50\":{:.1},\"frame_gap_p95\":{:.1},\"frame_gap_max\":{:.1},\"parts_p50\":{:?},\"cpu_pct\":{:.1},\"load_p95\":{:.3},\"load_max\":{:.3},\"dev_p50\":{:.3},\"dev_p95\":{:.3},\"jumps_per_s\":{:.3}}},",
            sel.len() as f64 / span,
            pct(&tick, 0.5),
            pct(&tick, 0.95),
            pct(&tick, 1.0),
            pct(&gaps, 0.95),
            pct(&gaps, 1.0),
            pct(&walk, 0.5),
            pct(&walk, 0.95),
            pct(&col(15), 1.0),
            pct(&col(16), 1.0),
            exacts,
            pct(&exact, 0.5),
            pct(&exact, 0.95),
            pct(&frame_gaps, 0.5),
            pct(&frame_gaps, 0.95),
            pct(&frame_gaps, 1.0),
            parts,
            100.0 * cs / ws.max(1e-9),
            pct(&load, 0.95),
            pct(&load, 1.0),
            pct(&dev, 0.5),
            pct(&dev, 0.95),
            jumps as f32 / secs,
        );
    }
    println!("GPU found: {gpu_found}, {tick_hz} Hz, {wall:.0} s");
    json + &format!("\"gpu_found\":{gpu_found},\"tick_hz\":{tick_hz}}}")
}

fn read_wav(path: &str) -> Vec<f32> {
    let b = std::fs::read(path).unwrap_or_default();
    if b.len() < 44 {
        return Vec::new();
    }
    b[44..]
        .chunks_exact(8)
        .map(|c| {
            let l = f32::from_le_bytes(c[..4].try_into().unwrap());
            let r = f32::from_le_bytes(c[4..].try_into().unwrap());
            0.5 * (l + r)
        })
        .collect()
}

/// RMS of each `n` samples, in dB.
fn envelope_db(x: &[f32], n: usize) -> Vec<f32> {
    x.chunks_exact(n)
        .map(|c| {
            10.0 * (c.iter().map(|v| v * v).sum::<f32>() / n as f32)
                .max(1e-12)
                .log10()
        })
        .collect()
}
