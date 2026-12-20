//! C ABI over omg-audio for the Raytraced Audio plugin.
//!
//! The plugin (C#) owns the game side: it builds the acoustic geometry,
//! moves sources and the listener, and starts and stops voices. This
//! library owns the simulation thread (omg-audio's `threaded::Engine`) and
//! an output stream of its own (cpal: ALSA/PipeWire on Linux, WASAPI on
//! Windows), so the rendered binaural mix never passes through the game's
//! XAudio2 voice graph.
//!
//! Coordinates are omg-audio's: meters, right-handed, +z up. Every
//! function is safe to call from any thread; calls are serialized by a
//! mutex. Functions return 0 (or a handle) on failure and record the
//! reason for `ra_last_error`.

// Every export takes pointers from the C# side; their contracts are in the doc comments
// and mirrored in ClientPlugin/Audio/Native.cs.
#![allow(clippy::missing_safety_doc)]

mod decode;
mod ear;
mod record;

use record::rec;

use std::collections::HashMap;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::mpsc::{channel, Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use omg_audio::mixer::ClipPower;
use omg_audio::threaded::{AudioOut, Engine, EngineConfig};
use omg_audio::{
    Clip, Compute, Config, Geometry, Hrir, Material, MaterialId, ObjectId, Play, Quality,
    SourceDesc, SourceId, VoiceId,
};

/// Bumped on every change of the exported functions or their meaning.
pub const ABI_VERSION: u32 = 7;

/// Frames rendered per mixer call: the granularity of loop starts.
const BLOCK: usize = 256;

/// Voice handles live in a fixed table on the audio thread.
const VOICE_SLOTS: usize = 4096;

static LAST_ERROR: Mutex<String> = Mutex::new(String::new());

fn set_error(msg: impl Into<String>) {
    *LAST_ERROR.lock().unwrap() = msg.into();
}

/// Runs `f`, turning a panic into `fallback` and a recorded error.
fn guard<T>(fallback: T, f: impl FnOnce() -> Result<T, String>) -> T {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(Ok(v)) => v,
        Ok(Err(e)) => {
            set_error(e);
            fallback
        }
        Err(p) => {
            let msg = p
                .downcast_ref::<&str>()
                .map(|s| s.to_string())
                .or_else(|| p.downcast_ref::<String>().cloned())
                .unwrap_or_else(|| "panic".into());
            set_error(format!("panic: {msg}"));
            fallback
        }
    }
}

// ---- material presets (the plugin passes the index) ----------------------

fn preset(index: u32) -> Material {
    match index {
        0 => Material::METAL,
        1 => Material::GLASS,
        2 => Material::HEAVY_GLASS,
        3 => Material::DOOR,
        4 => Material::HEAVY_DOOR,
        5 => Material::ROCK,
        6 => Material::EARTH,
        7 => Material::CONCRETE,
        8 => Material::CARPET,
        9 => Material::STONE,
        _ => Material::WOOD,
    }
}

/// The material presets, as many as `preset` tells apart.
const PRESETS: usize = 11;

/// A material that reflects `reflection` (0 … 1) of the energy it reflects
/// as measured: what it no longer reflects it absorbs, its transmission
/// stays.
fn reflecting(mut m: Material, reflection: f32) -> Material {
    for b in 0..m.absorption.len() {
        let passed = m.transmission[b] * m.transmission[b];
        let reflected = (1.0 - m.absorption[b] - passed).max(0.0);
        m.absorption[b] = (1.0 - passed - reflection * reflected).max(0.0);
    }
    m
}

// ---- the audio thread ----------------------------------------------------

enum Cmd {
    Power(Clip, Box<ClipPower>),
    Play {
        handle: u32,
        source: SourceId,
        start: Option<Clip>,
        looped: Option<Clip>,
        gain: f32,
        rate: f32,
    },
    Stop(u32),
    Gain(SourceId, f32),
    Master(f32),
    /// The ear's adaptation: on, its largest cut and boost (dB).
    Ear(bool, f32, f32),
    Doppler(f32),
}

#[derive(Default)]
struct VoiceSlot {
    handle: u32,
    source: u32,
    once: u32,
    looped: u32,
    /// The loop part waiting for the start part to end: clip, due (mixer clock, samples), gain, rate.
    pending: Option<(Clip, f64, f32, f32)>,
}

struct Renderer {
    out: AudioOut,
    ear: ear::Ear,
    rx: Receiver<Cmd>,
    voices: Vec<VoiceSlot>,
    pending: Vec<usize>,
    sample_rate: f32,
    l: Vec<f32>,
    r: Vec<f32>,
    capture: Option<Arc<Mutex<Vec<f32>>>>,
    /// Render time / real time of the last callback, in 1/1000.
    load: Arc<AtomicU32>,
    /// Sources the mixer rendered in the last callback.
    rendering: Arc<AtomicU32>,
    /// Per-voice output levels, for tests (`ra_voice_peak`).
    meters: Option<Arc<VoiceMeters>>,
    /// Voices being metered: slot, handle, source, mixer clock when
    /// played, mixer clock when stopped.
    metered: Vec<(usize, u32, u32, f64, Option<f64>)>,
}

/// The loudest output each voice's source reached, by voice slot (f32
/// bits), with the handle the slot was metered for. Filled only when the
/// context was created with the meter flag.
struct VoiceMeters {
    handles: Vec<AtomicU32>,
    peaks: Vec<AtomicU32>,
    /// Samples from the play to the first output (u32::MAX: none yet).
    onsets: Vec<AtomicU32>,
}

/// How long a stopped voice stays metered (its paths still carry it).
const METER_TAIL_S: f64 = 1.0;

/// How long a voice that was not stopped stays metered (a one-shot left
/// to play out is never stopped).
const METER_PLAYING_S: f64 = 10.0;

impl Renderer {
    fn apply(&mut self, c: Cmd) {
        let mixer = self.out.mixer();
        match c {
            Cmd::Power(clip, power) => mixer.add_clip_power(&clip, *power),
            Cmd::Play {
                handle,
                source,
                start,
                looped,
                gain,
                rate,
            } => {
                let i = handle as usize % VOICE_SLOTS;
                let old = std::mem::take(&mut self.voices[i]);
                mixer.stop(VoiceId(old.once));
                mixer.stop(VoiceId(old.looped));
                let mut slot = VoiceSlot {
                    handle,
                    source: source.0,
                    ..Default::default()
                };
                let play = Play {
                    looped: false,
                    gain,
                    rate,
                };
                match (start, looped) {
                    (Some(s), Some(l)) => {
                        slot.once = mixer.play(source, &s, play).0;
                        let due = mixer.clock() + s.len() as f64 / rate.max(0.25) as f64;
                        slot.pending = Some((l, due, gain, rate));
                        self.pending.push(i);
                    }
                    (Some(s), None) => slot.once = mixer.play(source, &s, play).0,
                    (None, Some(l)) => {
                        slot.looped = mixer
                            .play(
                                source,
                                &l,
                                Play {
                                    looped: true,
                                    ..play
                                },
                            )
                            .0
                    }
                    (None, None) => {}
                }
                if let Some(m) = &self.meters {
                    m.handles[i].store(handle, Ordering::Relaxed);
                    m.peaks[i].store(0f32.to_bits(), Ordering::Relaxed);
                    m.onsets[i].store(u32::MAX, Ordering::Relaxed);
                    self.metered.retain(|e| e.0 != i);
                    self.metered
                        .push((i, handle, slot.source, mixer.clock(), None));
                }
                self.voices[i] = slot;
            }
            Cmd::Stop(handle) => {
                let i = handle as usize % VOICE_SLOTS;
                if self.voices[i].handle == handle {
                    let slot = std::mem::take(&mut self.voices[i]);
                    mixer.stop(VoiceId(slot.once));
                    mixer.stop(VoiceId(slot.looped));
                    let clock = mixer.clock();
                    for e in self.metered.iter_mut().filter(|e| e.1 == handle) {
                        e.4 = Some(clock);
                    }
                }
            }
            Cmd::Gain(source, gain) => mixer.set_source_gain(source, gain),
            Cmd::Master(gain) => mixer.set_master(gain),
            Cmd::Ear(on, cut, boost) => self.ear.set(on, cut, boost),
            Cmd::Doppler(strength) => mixer.set_doppler(strength),
        }
    }

    /// Fills an interleaved buffer of `channels` channels.
    fn render(&mut self, data: &mut [f32], channels: usize) {
        let started = Instant::now();
        let frames = data.len() / channels.max(1);
        let mut done = 0;
        while done < frames {
            while let Ok(c) = self.rx.try_recv() {
                self.apply(c);
            }
            self.start_due_loops();
            let n = (frames - done).min(BLOCK);
            self.out.render(&mut self.l[..n], &mut self.r[..n]);
            let level = self.out.mixer().ear().0;
            self.ear.process(level, &mut self.l[..n], &mut self.r[..n]);
            self.meter_voices();
            for k in 0..n {
                let frame = &mut data[(done + k) * channels..(done + k + 1) * channels];
                match frame.len() {
                    1 => frame[0] = 0.5 * (self.l[k] + self.r[k]),
                    _ => {
                        frame[0] = self.l[k];
                        frame[1] = self.r[k];
                        frame[2..].fill(0.0);
                    }
                }
            }
            if let Some(cap) = &self.capture {
                if let Ok(mut buf) = cap.try_lock() {
                    for k in 0..n {
                        buf.push(self.l[k]);
                        buf.push(self.r[k]);
                    }
                }
            }
            done += n;
        }
        let real = frames as f32 / self.sample_rate;
        if real > 0.0 {
            self.load.store(
                (started.elapsed().as_secs_f32() / real * 1000.0) as u32,
                Ordering::Relaxed,
            );
        }
    }

    fn meter_voices(&mut self) {
        let Some(m) = &self.meters else {
            return;
        };
        let mixer = self.out.mixer();
        self.rendering
            .store(mixer.rendering() as u32, Ordering::Relaxed);
        let (clock, tail) = (mixer.clock(), METER_TAIL_S * self.sample_rate as f64);
        self.metered
            .retain(|&(i, handle, source, played, stopped)| {
                if m.handles[i].load(Ordering::Relaxed) != handle {
                    return false;
                }
                let peak = mixer.take_meter(SourceId(source)).peak;
                let old = f32::from_bits(m.peaks[i].load(Ordering::Relaxed));
                if peak > old {
                    m.peaks[i].store(peak.to_bits(), Ordering::Relaxed);
                }
                if peak > 0.0 && m.onsets[i].load(Ordering::Relaxed) == u32::MAX {
                    m.onsets[i].store((clock - played) as u32, Ordering::Relaxed);
                }
                match stopped {
                    Some(t) => clock - t < tail,
                    None => clock - played < METER_PLAYING_S * self.sample_rate as f64,
                }
            });
    }

    fn start_due_loops(&mut self) {
        let mut k = 0;
        while k < self.pending.len() {
            let i = self.pending[k];
            let mixer = self.out.mixer();
            let due = match &self.voices[i].pending {
                Some((_, due, _, _)) => *due,
                None => {
                    self.pending.swap_remove(k);
                    continue;
                }
            };
            if mixer.clock() + BLOCK as f64 >= due {
                let slot = &mut self.voices[i];
                let (clip, _, gain, rate) = slot.pending.take().unwrap();
                slot.looped = mixer
                    .play(
                        SourceId(slot.source),
                        &clip,
                        Play {
                            looped: true,
                            gain,
                            rate,
                        },
                    )
                    .0;
                self.pending.swap_remove(k);
            } else {
                k += 1;
            }
        }
    }
}

/// Opens the output and runs it until `stop` is set. Sends the sample
/// rate back, then waits for the renderer.
fn output_thread(
    rate_tx: Sender<Result<f32, String>>,
    renderer_rx: Receiver<Renderer>,
    stop: Arc<AtomicBool>,
    null_output: bool,
) {
    if !null_output {
        let opened = (|| -> Result<(cpal::Device, cpal::SupportedStreamConfig), String> {
            let host = cpal::default_host();
            let device = host
                .default_output_device()
                .ok_or("no default output device")?;
            let config = device.default_output_config().map_err(|e| e.to_string())?;
            Ok((device, config))
        })();
        match opened {
            Ok((device, config)) => {
                let channels = config.channels() as usize;
                let _ = rate_tx.send(Ok(config.sample_rate() as f32));
                let Ok(mut renderer) = renderer_rx.recv() else {
                    return;
                };
                let stream_config: cpal::StreamConfig = config.config();
                let stream = match config.sample_format() {
                    cpal::SampleFormat::F32 => device.build_output_stream(
                        stream_config,
                        move |data: &mut [f32], _| renderer.render(data, channels),
                        |e| set_error(format!("output stream: {e}")),
                        None,
                    ),
                    _ => {
                        let mut scratch = vec![0f32; 1 << 16];
                        device.build_output_stream(
                            stream_config,
                            move |data: &mut [i16], _| {
                                if scratch.len() < data.len() {
                                    scratch.resize(data.len(), 0.0);
                                }
                                let buf = &mut scratch[..data.len()];
                                renderer.render(buf, channels);
                                for (d, s) in data.iter_mut().zip(buf.iter()) {
                                    *d = (s.clamp(-1.0, 1.0) * 32767.0) as i16;
                                }
                            },
                            |e| set_error(format!("output stream: {e}")),
                            None,
                        )
                    }
                };
                match stream {
                    Ok(s) => {
                        if let Err(e) = s.play() {
                            set_error(format!("output play: {e}"));
                        }
                        while !stop.load(Ordering::Relaxed) {
                            std::thread::sleep(Duration::from_millis(50));
                        }
                        drop(s);
                    }
                    Err(e) => set_error(format!("output stream: {e}")),
                }
                return;
            }
            Err(e) => {
                let _ = rate_tx.send(Err(e));
                return;
            }
        }
    }

    // No device: render in real time into the void (tests, capture)
    let sample_rate = 48_000.0;
    let _ = rate_tx.send(Ok(sample_rate));
    let Ok(mut renderer) = renderer_rx.recv() else {
        return;
    };
    let mut buf = vec![0f32; 2 * 480];
    let start = Instant::now();
    let mut rendered = 0u64;
    while !stop.load(Ordering::Relaxed) {
        renderer.render(&mut buf, 2);
        rendered += 480;
        let due = Duration::from_secs_f64(rendered as f64 / sample_rate as f64);
        if let Some(wait) = due.checked_sub(start.elapsed()) {
            std::thread::sleep(wait);
        }
    }
}

// ---- the game side -------------------------------------------------------

struct Game {
    engine: Engine,
    tx: Sender<Cmd>,
    clips: HashMap<u32, Clip>,
    next_clip: u32,
    next_voice: u32,
    sample_rate: f32,
    geometry: Geometry,
    materials: HashMap<u32, MaterialId>,
    /// Per preset, the share of its reflection kept (`ra_material_reflection`).
    reflection: [f32; PRESETS],
    sim: Config,
    /// The listener's last yaw and roll, unwrapped (`unwrap_angle`).
    head: (f32, f32),
}

pub struct Ctx {
    game: Mutex<Game>,
    stop: Arc<AtomicBool>,
    output: Option<JoinHandle<()>>,
    capture: Option<JoinHandle<()>>,
    load: Arc<AtomicU32>,
    rendering: Arc<AtomicU32>,
    meters: Option<Arc<VoiceMeters>>,
    /// Writes every tick's statistics into the recording (`record`).
    recorder: Option<JoinHandle<()>>,
}

impl Drop for Ctx {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        for t in [
            self.recorder.take(),
            self.output.take(),
            self.capture.take(),
        ]
        .into_iter()
        .flatten()
        {
            let _ = t.join();
        }
    }
}

/// 32-bit float stereo WAV header for `data_len` bytes of samples.
fn wav_header(rate: u32, data_len: u32) -> [u8; 44] {
    let mut b = [0u8; 44];
    let mut put = |at: usize, bytes: &[u8]| b[at..at + bytes.len()].copy_from_slice(bytes);
    put(0, b"RIFF");
    put(4, &(36 + data_len).to_le_bytes());
    put(8, b"WAVEfmt ");
    put(16, &16u32.to_le_bytes());
    put(20, &3u16.to_le_bytes()); // IEEE float
    put(22, &2u16.to_le_bytes());
    put(24, &rate.to_le_bytes());
    put(28, &(rate * 8).to_le_bytes());
    put(32, &8u16.to_le_bytes());
    put(34, &32u16.to_le_bytes());
    put(36, b"data");
    put(40, &data_len.to_le_bytes());
    b
}

/// Appends the captured output to a WAV file twice a second, so a client
/// that is killed still leaves a readable file (its header is fixed at the end).
fn capture_thread(path: String, rate: u32, buf: Arc<Mutex<Vec<f32>>>, stop: Arc<AtomicBool>) {
    use std::io::{Seek, SeekFrom, Write};
    let Ok(mut file) = std::fs::File::create(&path) else {
        set_error(format!("cannot create {path}"));
        return;
    };
    let _ = file.write_all(&wav_header(rate, 0));
    let mut written = 0u32;
    let mut chunk = Vec::new();
    loop {
        let stopping = stop.load(Ordering::Relaxed);
        std::mem::swap(&mut chunk, &mut *buf.lock().unwrap());
        let bytes: Vec<u8> = chunk.iter().flat_map(|s| s.to_le_bytes()).collect();
        chunk.clear();
        if file.write_all(&bytes).is_ok() {
            written = written.saturating_add(bytes.len() as u32);
            let _ = file
                .seek(SeekFrom::Start(0))
                .and_then(|_| file.write_all(&wav_header(rate, written)));
            let _ = file.seek(SeekFrom::End(0));
        }
        if stopping {
            return;
        }
        std::thread::sleep(Duration::from_millis(500));
    }
}

/// The simulation settings: engine v6.3 (v3's estimate and parametric
/// reverb with v6's refinements) instead of the library's default v4/v5
/// (convolved responses, late paths averaged over ticks). Stepping from
/// one room into another, v6.3 settles in a tick where v4/v5 takes about
/// half a second, and its ticks cost less (see `steps_into_a_room`).
/// v6.4 limits how fast a level rises, v6.6 traces 8x the late rays.
fn sim_config(quality: Quality) -> Config {
    Config {
        quality,
        v6: true,
        v61: true,
        v62: true,
        v63: true,
        // a cold shader cache takes seconds: the CPU traces meanwhile
        walker_thread: true,
        ..Config::default()
    }
    .engine()
}

/// `angle` plus the whole turns that put it within half a turn of
/// `previous`: the engine glides the head's angles, so a yaw wrapping from
/// +pi to -pi would swing the head the long way round.
fn unwrap_angle(angle: f32, previous: f32) -> f32 {
    use std::f32::consts::TAU;
    angle + ((previous - angle) / TAU).round() * TAU
}

fn quality(q: u32) -> Quality {
    match q {
        0 => Quality::Low,
        1 => Quality::Medium,
        3 => Quality::Ultra,
        _ => Quality::High,
    }
}

/// Catmull-Rom resampling of a mono clip to `to` Hz.
fn resample(samples: &[f32], from: f32, to: f32) -> Vec<f32> {
    if samples.is_empty() || (from - to).abs() < 0.5 {
        return samples.to_vec();
    }
    let step = from as f64 / to as f64;
    let n = ((samples.len() as f64) / step).floor() as usize;
    let at = |i: isize| samples[i.clamp(0, samples.len() as isize - 1) as usize];
    (0..n)
        .map(|k| {
            let x = k as f64 * step;
            let i = x.floor() as isize;
            let t = (x - i as f64) as f32;
            let (p0, p1, p2, p3) = (at(i - 1), at(i), at(i + 1), at(i + 2));
            p1 + 0.5
                * t
                * (p2 - p0
                    + t * (2.0 * p0 - 5.0 * p1 + 4.0 * p2 - p3 + t * (3.0 * (p1 - p2) + p3 - p0)))
        })
        .collect()
}

fn with_game<T>(ctx: *mut Ctx, fallback: T, f: impl FnOnce(&mut Game) -> Result<T, String>) -> T {
    guard(fallback, || {
        let ctx = unsafe { ctx.as_ref() }.ok_or("null context")?;
        let mut game = ctx.game.lock().map_err(|_| "poisoned")?;
        f(&mut game)
    })
}

unsafe fn vec3(p: *const f32) -> [f32; 3] {
    [*p, *p.add(1), *p.add(2)]
}

// ---- exports -------------------------------------------------------------

#[no_mangle]
pub extern "C" fn ra_abi_version() -> u32 {
    ABI_VERSION
}

/// Copies the last error (UTF-8, NUL terminated) into `buf`; returns its full length.
#[no_mangle]
pub unsafe extern "C" fn ra_last_error(buf: *mut u8, len: u32) -> u32 {
    let msg = LAST_ERROR.lock().map(|m| m.clone()).unwrap_or_default();
    if !buf.is_null() && len > 0 {
        let n = msg.len().min(len as usize - 1);
        std::ptr::copy_nonoverlapping(msg.as_ptr(), buf, n);
        *buf.add(n) = 0;
    }
    msg.len() as u32
}

/// Starts the engine and the output. `quality`: 0 low, 1 medium, 2 high,
/// 3 ultra. `flags` bit 0: render into the void instead of a device;
/// bit 1: meter every voice and the mixer (`ra_voice_peak`, `ra_stats`);
/// bit 2: walk the early rays on the GPU (`ra_trace_stats` says whether
/// one was found; without one the CPU walks them).
/// `capture_wav`: optional path (NUL terminated UTF-8) the whole output is
/// written to when the context is destroyed. Returns null on failure.
#[no_mangle]
pub unsafe extern "C" fn ra_create(
    quality_level: u32,
    tick_hz: f32,
    flags: u32,
    capture_wav: *const u8,
) -> *mut Ctx {
    let capture_path = if capture_wav.is_null() {
        None
    } else {
        std::ffi::CStr::from_ptr(capture_wav as *const std::ffi::c_char)
            .to_str()
            .ok()
            .map(str::to_owned)
    };
    record::start();
    rec!("create {quality_level} {tick_hz} {flags}");
    guard(std::ptr::null_mut(), || {
        let stop = Arc::new(AtomicBool::new(false));
        let (rate_tx, rate_rx) = channel();
        let (renderer_tx, renderer_rx) = channel();
        let null_output = flags & 1 != 0;
        let output = {
            let stop = stop.clone();
            std::thread::Builder::new()
                .name("raytraced-audio-out".into())
                .spawn(move || output_thread(rate_tx, renderer_rx, stop, null_output))
                .map_err(|e| e.to_string())?
        };
        let sample_rate = match rate_rx.recv() {
            Ok(Ok(r)) => r,
            Ok(Err(e)) => {
                let _ = output.join();
                return Err(format!("audio output: {e}"));
            }
            Err(_) => return Err("audio output thread failed".into()),
        };

        let sim = Config {
            compute: if flags & 4 != 0 {
                Compute::Gpu
            } else {
                Compute::Cpu
            },
            ..sim_config(quality(quality_level))
        };
        let cfg = EngineConfig {
            sim,
            tick_hz: tick_hz.clamp(5.0, 60.0),
            hrir: Hrir::builtin(),
            mixer_capacity: 128,
            ..EngineConfig::default()
        };
        let (engine, mut out) = Engine::new(sample_rate, cfg);
        // the ear is `ear::Ear`, with the range the player sets
        out.mixer().set_ear(false);
        let (tx, rx) = channel();
        let load = Arc::new(AtomicU32::new(0));
        let rendering = Arc::new(AtomicU32::new(0));
        let meters = (flags & 2 != 0).then(|| {
            Arc::new(VoiceMeters {
                handles: (0..VOICE_SLOTS).map(|_| AtomicU32::new(0)).collect(),
                peaks: (0..VOICE_SLOTS).map(|_| AtomicU32::new(0)).collect(),
                onsets: (0..VOICE_SLOTS).map(|_| AtomicU32::new(0)).collect(),
            })
        });
        let capture_buf = capture_path
            .as_ref()
            .map(|_| Arc::new(Mutex::new(Vec::new())));
        let renderer = Renderer {
            out,
            ear: ear::Ear::new(sample_rate),
            rx,
            voices: (0..VOICE_SLOTS).map(|_| VoiceSlot::default()).collect(),
            pending: Vec::with_capacity(VOICE_SLOTS),
            sample_rate,
            l: vec![0.0; BLOCK],
            r: vec![0.0; BLOCK],
            capture: capture_buf.clone(),
            load: load.clone(),
            rendering: rendering.clone(),
            meters: meters.clone(),
            metered: Vec::with_capacity(VOICE_SLOTS),
        };
        renderer_tx
            .send(renderer)
            .map_err(|_| "audio output thread exited")?;

        let game = Game {
            engine,
            tx,
            clips: HashMap::new(),
            next_clip: 1,
            next_voice: 1,
            sample_rate,
            geometry: Geometry::new(),
            materials: HashMap::new(),
            reflection: [1.0; PRESETS],
            sim,
            head: (0.0, 0.0),
        };
        let capture = match (capture_path, capture_buf) {
            (Some(path), Some(buf)) => {
                let stop = stop.clone();
                let rate = sample_rate as u32;
                Some(
                    std::thread::Builder::new()
                        .name("raytraced-audio-capture".into())
                        .spawn(move || capture_thread(path, rate, buf, stop))
                        .map_err(|e| e.to_string())?,
                )
            }
            _ => None,
        };
        let ctx = Box::into_raw(Box::new(Ctx {
            game: Mutex::new(game),
            stop: stop.clone(),
            output: Some(output),
            capture,
            load,
            rendering,
            meters,
            recorder: None,
        }));
        if record::on() {
            let addr = ctx as usize;
            (*ctx).recorder = std::thread::Builder::new()
                .name("raytraced-audio-record".into())
                .spawn(move || record::ticks(addr as *mut Ctx, stop))
                .ok();
        }
        Ok(ctx)
    })
}

#[no_mangle]
pub unsafe extern "C" fn ra_destroy(ctx: *mut Ctx) {
    if !ctx.is_null() {
        guard((), || {
            drop(Box::from_raw(ctx));
            Ok(())
        });
        record::stop();
    }
}

/// Output sample rate (Hz).
#[no_mangle]
pub extern "C" fn ra_sample_rate(ctx: *mut Ctx) -> f32 {
    with_game(ctx, 0.0, |g| Ok(g.sample_rate))
}

#[no_mangle]
pub extern "C" fn ra_set_quality(ctx: *mut Ctx, quality_level: u32) -> u32 {
    rec!("quality {quality_level}");
    with_game(ctx, 0, |g| {
        g.sim = Config {
            quality: quality(quality_level),
            ..g.sim
        };
        g.engine.set_config(g.sim);
        Ok(1)
    })
}

/// Registers a mono clip (`len` samples at `rate` Hz). Returns its handle.
#[no_mangle]
pub unsafe extern "C" fn ra_clip_create(
    ctx: *mut Ctx,
    samples: *const f32,
    len: u32,
    rate: f32,
) -> u32 {
    let input = if samples.is_null() {
        &[][..]
    } else {
        std::slice::from_raw_parts(samples, len as usize)
    };
    with_game(ctx, 0, |g| add_clip(g, input, rate))
}

fn add_clip(g: &mut Game, input: &[f32], rate: f32) -> Result<u32, String> {
    let data = resample(input, rate, g.sample_rate);
    let clip = omg_audio::clip(&data);
    let power = ClipPower::of(&clip, g.sample_rate);
    g.tx.send(Cmd::Power(clip.clone(), Box::new(power)))
        .map_err(|_| "audio thread gone")?;
    let h = g.next_clip;
    g.next_clip = g.next_clip.wrapping_add(1).max(1);
    rec!("clip {h} {}", data.len());
    g.clips.insert(h, clip);
    Ok(h)
}

/// A clip from a compressed wave of the game, mixed to mono: MS ADPCM (format
/// 2) anywhere, xWMA (0x161) on Windows only. `decoded_bytes` is an xWMA
/// wave's decoded length, the last entry of its packet table (0: unknown).
/// Returns 0 if the wave can't be decoded (see `ra_last_error`).
#[no_mangle]
#[allow(clippy::too_many_arguments)]
pub unsafe extern "C" fn ra_clip_decode(
    ctx: *mut Ctx,
    format: u32,
    channels: u32,
    rate: u32,
    avg_bytes_per_sec: u32,
    block_align: u32,
    decoded_bytes: u32,
    data: *const u8,
    len: u32,
) -> u32 {
    let data = if data.is_null() {
        &[][..]
    } else {
        std::slice::from_raw_parts(data, len as usize)
    };
    let decoded = match format {
        decode::FORMAT_ADPCM => decode::adpcm(data, channels as usize, block_align as usize),
        decode::FORMAT_XWMA => decode::xwma(
            data,
            channels,
            rate,
            avg_bytes_per_sec,
            block_align,
            decoded_bytes,
        ),
        _ => Err(format!("wave format {format:#x} is not decoded")),
    };
    let samples = match decoded {
        Ok(s) if !s.is_empty() && channels > 0 && rate > 0 => s,
        Ok(_) => {
            set_error(format!("wave format {format:#x}: nothing decoded"));
            return 0;
        }
        Err(e) => {
            set_error(e);
            return 0;
        }
    };
    let ch = channels as usize;
    let mono: Vec<f32> = samples
        .chunks_exact(ch)
        .map(|f| f.iter().sum::<f32>() / ch as f32)
        .collect();
    with_game(ctx, 0, |g| add_clip(g, &mono, rate as f32))
}

#[no_mangle]
pub extern "C" fn ra_clip_release(ctx: *mut Ctx, clip: u32) {
    rec!("release {clip}");
    with_game(ctx, (), |g| {
        g.clips.remove(&clip);
        Ok(())
    })
}

/// Adds a source. `loudness`: acoustic amplitude, 1 = the clip's level at 1 m.
#[no_mangle]
pub unsafe extern "C" fn ra_source_add(ctx: *mut Ctx, position: *const f32, loudness: f32) -> u32 {
    let p = vec3(position);
    with_game(ctx, u32::MAX, |g| {
        let id = g.engine.add_source(SourceDesc {
            position: p,
            gain: loudness.max(0.0),
            active: true,
        });
        rec!("src {} {} {} {} {loudness}", id.0, p[0], p[1], p[2]);
        Ok(id.0)
    })
}

#[no_mangle]
pub unsafe extern "C" fn ra_source_set(
    ctx: *mut Ctx,
    source: u32,
    position: *const f32,
    active: u32,
) {
    let p = vec3(position);
    rec!("srcset {source} {} {} {} {active}", p[0], p[1], p[2]);
    with_game(ctx, (), |g| {
        g.engine.set_source(SourceId(source), p, active != 0);
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn ra_source_loudness(ctx: *mut Ctx, source: u32, loudness: f32) {
    rec!("srcloud {source} {loudness}");
    with_game(ctx, (), |g| {
        g.engine
            .set_source_loudness(SourceId(source), loudness.max(0.0));
        Ok(())
    })
}

/// Mixer volume of a source (the game's per-voice volume).
#[no_mangle]
pub extern "C" fn ra_source_gain(ctx: *mut Ctx, source: u32, gain: f32) {
    rec!("srcgain {source} {gain}");
    with_game(ctx, (), |g| {
        g.tx.send(Cmd::Gain(SourceId(source), gain.max(0.0)))
            .map_err(|_| "audio thread gone")?;
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn ra_source_remove(ctx: *mut Ctx, source: u32) {
    rec!("srcrm {source}");
    with_game(ctx, (), |g| {
        g.engine.remove_source(SourceId(source));
        Ok(())
    })
}

/// Plays `start` once, then loops `looped` (either may be 0). Returns a
/// voice handle for `ra_stop`.
#[no_mangle]
pub extern "C" fn ra_play(
    ctx: *mut Ctx,
    source: u32,
    start: u32,
    looped: u32,
    gain: f32,
    rate: f32,
) -> u32 {
    let (start_id, looped_id) = (start, looped);
    with_game(ctx, 0, |g| {
        let start = g.clips.get(&start).cloned();
        let looped = g.clips.get(&looped).cloned();
        if start.is_none() && looped.is_none() {
            return Err("ra_play: no such clip".into());
        }
        let handle = g.next_voice;
        g.next_voice = g.next_voice.wrapping_add(1).max(1);
        rec!(
            "play {handle} {source} {} {} {gain} {rate}",
            if start.is_some() { start_id } else { 0 },
            if looped.is_some() { looped_id } else { 0 }
        );
        let cmd = Cmd::Play {
            handle,
            source: SourceId(source),
            start,
            looped,
            gain,
            rate: rate.clamp(0.25, 4.0),
        };
        g.tx.send(cmd).map_err(|_| "audio thread gone")?;
        Ok(handle)
    })
}

/// Stops a voice; what it already emitted still travels its paths.
#[no_mangle]
pub extern "C" fn ra_stop(ctx: *mut Ctx, voice: u32) {
    rec!("stop {voice}");
    with_game(ctx, (), |g| {
        g.tx.send(Cmd::Stop(voice))
            .map_err(|_| "audio thread gone")?;
        Ok(())
    })
}

/// Listener pose: position, then yaw (turns left from +x), pitch (up) and roll, in radians.
#[no_mangle]
pub unsafe extern "C" fn ra_listener(
    ctx: *mut Ctx,
    position: *const f32,
    yaw: f32,
    pitch: f32,
    roll: f32,
) {
    let p = vec3(position);
    rec!("lis {} {} {} {yaw} {pitch} {roll}", p[0], p[1], p[2]);
    with_game(ctx, (), |g| {
        let yaw = unwrap_angle(yaw, g.head.0);
        let roll = unwrap_angle(roll, g.head.1);
        g.head = (yaw, roll);
        g.engine.set_listener(p, yaw, pitch, roll);
        Ok(())
    })
}

/// How much motion shifts the pitch, 0 … 1 (1: physical). Below 1 every
/// source's sound plays earlier than its travel time, its echoes keeping
/// their gaps after it (omg-audio `Mixer::set_doppler`).
#[no_mangle]
pub extern "C" fn ra_doppler(ctx: *mut Ctx, strength: f32) {
    rec!("doppler {strength}");
    with_game(ctx, (), |g| {
        g.tx.send(Cmd::Doppler(strength.clamp(0.0, 1.0)))
            .map_err(|_| "audio thread gone")?;
        Ok(())
    })
}

/// How much of what a material preset reflects as measured it reflects,
/// 0 … 1 (1: as measured); the rest it absorbs. Takes effect with the next
/// `ra_geometry_begin` and for the objects added after it.
#[no_mangle]
pub extern "C" fn ra_material_reflection(ctx: *mut Ctx, material_preset: u32, reflection: f32) {
    rec!("refl {material_preset} {reflection}");
    with_game(ctx, (), |g| {
        g.reflection[(material_preset as usize).min(PRESETS - 1)] = reflection.clamp(0.0, 1.0);
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn ra_master(ctx: *mut Ctx, gain: f32) {
    rec!("master {gain}");
    with_game(ctx, (), |g| {
        g.tx.send(Cmd::Master(gain.max(0.0)))
            .map_err(|_| "audio thread gone")?;
        Ok(())
    })
}

/// The ear's adaptation: `on` (0 or 1) and its range, the largest cut of a
/// loud scene and the largest boost of a quiet one (dB, 0 or more). Off,
/// the mix plays at its own level.
#[no_mangle]
pub extern "C" fn ra_ear(ctx: *mut Ctx, on: u32, max_cut_db: f32, max_boost_db: f32) {
    rec!("ear {on} {max_cut_db} {max_boost_db}");
    with_game(ctx, (), |g| {
        g.tx.send(Cmd::Ear(on != 0, max_cut_db, max_boost_db))
            .map_err(|_| "audio thread gone".into())
    })
}

/// Starts a new geometry; `ra_geometry_commit` hands it to the simulation.
#[no_mangle]
pub extern "C" fn ra_geometry_begin(ctx: *mut Ctx) {
    rec!("gbegin");
    with_game(ctx, (), |g| {
        g.geometry = Geometry::new();
        g.materials.clear();
        Ok(())
    })
}

fn material(g: &mut Game, index: u32) -> MaterialId {
    if let Some(&m) = g.materials.get(&index) {
        return m;
    }
    let reflection = g.reflection[(index as usize).min(PRESETS - 1)];
    let m = g.geometry.material(reflecting(preset(index), reflection));
    g.materials.insert(index, m);
    m
}

/// Triangles: `vertices` holds `vertex_count` xyz triples, `indices` `index_count` vertex indices.
#[no_mangle]
pub unsafe extern "C" fn ra_geometry_add_mesh(
    ctx: *mut Ctx,
    vertices: *const f32,
    vertex_count: u32,
    indices: *const u32,
    index_count: u32,
    material_preset: u32,
) {
    let v = std::slice::from_raw_parts(vertices as *const [f32; 3], vertex_count as usize);
    let i = std::slice::from_raw_parts(indices, index_count as usize);
    if record::on() {
        let mut l = format!("gmesh {material_preset} {} {}", v.len(), i.len());
        for x in v.iter().flatten() {
            l += &format!(" {x}");
        }
        for x in i {
            l += &format!(" {x}");
        }
        record::line(format_args!("{l}"));
    }
    with_game(ctx, (), |g| {
        let m = material(g, material_preset);
        g.geometry.add_mesh(v, i, m);
        Ok(())
    })
}

#[no_mangle]
pub unsafe extern "C" fn ra_geometry_add_box(
    ctx: *mut Ctx,
    min: *const f32,
    max: *const f32,
    material_preset: u32,
) {
    let (lo, hi) = (vec3(min), vec3(max));
    rec!(
        "gbox {material_preset} {} {} {} {} {} {}",
        lo[0],
        lo[1],
        lo[2],
        hi[0],
        hi[1],
        hi[2]
    );
    with_game(ctx, (), |g| {
        let m = material(g, material_preset);
        g.geometry.add_box(lo, hi, m);
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn ra_geometry_commit(ctx: *mut Ctx) {
    rec!("gcommit");
    with_game(ctx, (), |g| {
        let geometry = std::mem::replace(&mut g.geometry, Geometry::new());
        g.materials.clear();
        g.engine.set_geometry(geometry);
        Ok(())
    })
}

// ---- objects: boxes that move or change without a geometry rebuild -----
//
// A door leaf is an object with an aperture, its doorway: the engine
// prices the paths through the doorway by how much of it the leaf covers,
// every tick (engine v6.2). Objects keep through `ra_geometry_commit`.
// Boxes are axis-aligned, min and max corners as xyz triples.

/// Adds a box of a material preset. Returns its handle, u32::MAX on failure.
#[no_mangle]
pub unsafe extern "C" fn ra_object_add(
    ctx: *mut Ctx,
    min: *const f32,
    max: *const f32,
    material_preset: u32,
) -> u32 {
    let (lo, hi) = (vec3(min), vec3(max));
    with_game(ctx, u32::MAX, |g| {
        let reflection = g.reflection[(material_preset as usize).min(PRESETS - 1)];
        let material = reflecting(preset(material_preset), reflection);
        let id = g.engine.add_object(lo, hi, material).0;
        rec!(
            "oadd {id} {material_preset} {} {} {} {} {} {}",
            lo[0],
            lo[1],
            lo[2],
            hi[0],
            hi[1],
            hi[2]
        );
        Ok(id)
    })
}

/// Moves or resizes an object (a door leaf as it slides).
#[no_mangle]
pub unsafe extern "C" fn ra_object_set(
    ctx: *mut Ctx,
    object: u32,
    min: *const f32,
    max: *const f32,
) {
    let (lo, hi) = (vec3(min), vec3(max));
    rec!(
        "oset {object} {} {} {} {} {} {}",
        lo[0],
        lo[1],
        lo[2],
        hi[0],
        hi[1],
        hi[2]
    );
    with_game(ctx, (), |g| {
        g.engine.set_object(ObjectId(object), lo, hi);
        Ok(())
    })
}

/// The opening the object fills: a box, thinnest across the opening.
#[no_mangle]
pub unsafe extern "C" fn ra_object_aperture(
    ctx: *mut Ctx,
    object: u32,
    min: *const f32,
    max: *const f32,
) {
    let (lo, hi) = (vec3(min), vec3(max));
    rec!(
        "oap {object} {} {} {} {} {} {}",
        lo[0],
        lo[1],
        lo[2],
        hi[0],
        hi[1],
        hi[2]
    );
    with_game(ctx, (), |g| {
        g.engine.set_object_aperture(ObjectId(object), lo, hi);
        Ok(())
    })
}

/// A disabled object is acoustically absent (a door fully open); its
/// aperture stays, bare.
#[no_mangle]
pub extern "C" fn ra_object_enabled(ctx: *mut Ctx, object: u32, enabled: u32) {
    rec!("oen {object} {enabled}");
    with_game(ctx, (), |g| {
        g.engine.set_object_enabled(ObjectId(object), enabled != 0);
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn ra_object_remove(ctx: *mut Ctx, object: u32) {
    rec!("orm {object}");
    with_game(ctx, (), |g| {
        g.engine.remove_object(ObjectId(object));
        Ok(())
    })
}

/// out[0] sim tick (ms), out[1] ticks so far, out[2] output render load
/// (render time / real time), out[3] sources the mixer rendered (with the
/// meter flag, else 0).
#[no_mangle]
pub unsafe extern "C" fn ra_stats(ctx: *mut Ctx, out: *mut f32) {
    let load = ctx.as_ref().map_or(0, |c| c.load.load(Ordering::Relaxed));
    let rendering = ctx
        .as_ref()
        .map_or(0, |c| c.rendering.load(Ordering::Relaxed));
    with_game(ctx, (), |g| {
        let (tick_ms, ticks) = g.engine.sim_stats();
        *out = tick_ms;
        *out.add(1) = ticks as f32;
        *out.add(2) = load as f32 / 1000.0;
        *out.add(3) = rendering as f32;
        Ok(())
    })
}

/// The trace's last tick, `len` floats of: [0] wall-clock (ms), [1] ticks
/// so far, [2] the GPU walk's submit to read-back (ms, 0 on the CPU),
/// [3] 1 if the early rays walk on the GPU, [4] 1 if the tick traced a
/// world change's extra rays, [5..13] the tick by part (ms): direct,
/// one-edge, two-edge, early, late, chains, fold, portals, [13] the last
/// exact frame between the ticks (ms), [14] exact frames so far, [15]
/// and [16] the GPU walker's memory, allocated and reserved (MiB).
#[no_mangle]
pub unsafe extern "C" fn ra_trace_stats(ctx: *mut Ctx, out: *mut f32, len: u32) {
    with_game(ctx, (), |g| {
        let e = &g.engine;
        let (tick_ms, ticks) = e.sim_stats();
        let mut v = vec![
            tick_ms,
            ticks as f32,
            e.gpu_walk_ms(),
            e.gpu_found() as u32 as f32,
            e.tick_burst() as u32 as f32,
        ];
        v.extend(e.tick_parts());
        let (exact_ms, exacts) = e.exact_stats();
        v.extend([exact_ms, exacts as f32]);
        #[cfg(feature = "gpu")]
        let (allocated, reserved) = omg_gpu::gpu_memory().unwrap_or_default();
        #[cfg(not(feature = "gpu"))]
        let (allocated, reserved) = (0u64, 0u64);
        v.extend([allocated as f32 / 1048576.0, reserved as f32 / 1048576.0]);
        for (k, x) in v.iter().take(len as usize).enumerate() {
            *out.add(k) = *x;
        }
        Ok(())
    })
}

/// A voice's meter, metered until a second after it stopped: out[0] its
/// loudest output so far (its source, after the mixer's voice budget),
/// out[1] seconds from the play to its first output (-1: none yet).
/// Returns 0 when the voice is not metered (no meter flag, or its slot
/// was reused).
#[no_mangle]
pub unsafe extern "C" fn ra_voice_meter(ctx: *mut Ctx, voice: u32, out: *mut f32) -> u32 {
    let Some(c) = ctx.as_ref() else {
        return 0;
    };
    let Some(m) = c.meters.as_ref() else {
        return 0;
    };
    let i = voice as usize % VOICE_SLOTS;
    if m.handles[i].load(Ordering::Relaxed) != voice {
        return 0;
    }
    let rate = c.game.lock().map_or(48_000.0, |g| g.sample_rate);
    let onset = m.onsets[i].load(Ordering::Relaxed);
    *out = f32::from_bits(m.peaks[i].load(Ordering::Relaxed));
    *out.add(1) = if onset == u32::MAX {
        -1.0
    } else {
        onset as f32 / rate
    };
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resample_keeps_duration() {
        let x: Vec<f32> = (0..44_100).map(|i| (i as f32 * 0.01).sin()).collect();
        let y = resample(&x, 44_100.0, 48_000.0);
        assert!((y.len() as i64 - 48_000).abs() <= 1);
    }

    /// A source in a box room renders a non-silent binaural signal into the void.
    #[test]
    fn renders_a_source_in_a_room() {
        unsafe {
            let path = std::env::temp_dir().join("raytraced_audio_test.wav");
            let cpath = std::ffi::CString::new(path.to_str().unwrap()).unwrap();
            let ctx = ra_create(1, 20.0, 1, cpath.as_ptr() as *const u8);
            assert!(!ctx.is_null());
            ra_geometry_begin(ctx);
            for (lo, hi) in [
                ([-5.0, -5.0, -0.2], [5.0, 5.0, 0.0]),
                ([-5.0, -5.0, 3.0], [5.0, 5.0, 3.2]),
                ([-5.2, -5.0, 0.0], [-5.0, 5.0, 3.0]),
                ([5.0, -5.0, 0.0], [5.2, 5.0, 3.0]),
                ([-5.0, -5.2, 0.0], [5.0, -5.0, 3.0]),
                ([-5.0, 5.0, 0.0], [5.0, 5.2, 3.0]),
            ] {
                ra_geometry_add_box(ctx, lo.as_ptr(), hi.as_ptr(), 0);
            }
            ra_geometry_commit(ctx);
            ra_listener(ctx, [0.0f32, 0.0, 1.7].as_ptr(), 0.0, 0.0, 0.0);
            // noise: a pure tone's level at each ear depends on the room's standing waves
            let mut seed = 5u32;
            let noise: Vec<f32> = (0..48_000)
                .map(|_| {
                    seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                    ((seed >> 8) as f32 / (1 << 24) as f32 - 0.5) * 0.6
                })
                .collect();
            let clip = ra_clip_create(ctx, noise.as_ptr(), noise.len() as u32, 48_000.0);
            assert_ne!(clip, 0);
            let src = ra_source_add(ctx, [3.0f32, 2.0, 1.5].as_ptr(), 1.0);
            std::thread::sleep(Duration::from_millis(200));
            assert_ne!(ra_play(ctx, src, 0, clip, 1.0, 1.0), 0);
            std::thread::sleep(Duration::from_millis(1500));
            let mut stats = [0f32; 4];
            ra_stats(ctx, stats.as_mut_ptr());
            assert!(stats[1] > 0.0, "the simulation ticked");
            ra_destroy(ctx);
            let wav = std::fs::read(&path).unwrap();
            let samples: Vec<f32> = wav[44..]
                .chunks_exact(4)
                .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
                .collect();
            let peak = samples.iter().fold(0f32, |m, s| m.max(s.abs()));
            assert!(peak > 1e-3, "peak {peak}");
            // facing +x, +y is to the left: the left ear gets more
            let (l, r) = samples
                .chunks_exact(2)
                .fold((0f32, 0f32), |(l, r), c| (l + c[0] * c[0], r + c[1] * c[1]));
            assert!(l > 1.3 * r, "left {l} right {r}");
        }
    }
    /// A material at a share of its reflection reflects that share of the
    /// energy, absorbs the rest and transmits as before.
    #[test]
    fn scales_a_material_s_reflection() {
        for i in 0..PRESETS as u32 {
            let m = preset(i);
            let reflected = |m: &Material, b: usize| {
                1.0 - m.absorption[b] - m.transmission[b] * m.transmission[b]
            };
            for share in [0.0, 0.5, 1.0] {
                let s = reflecting(m, share);
                for b in 0..m.absorption.len() {
                    assert!(
                        (reflected(&s, b) - share * reflected(&m, b)).abs() < 1e-6,
                        "preset {i} band {b} share {share}"
                    );
                    assert_eq!(s.transmission[b], m.transmission[b]);
                }
            }
        }
    }

    #[test]
    fn unwraps_the_head() {
        use std::f32::consts::PI;
        assert!((unwrap_angle(-PI + 0.1, PI - 0.1) - (PI + 0.1)).abs() < 1e-5);
        assert!((unwrap_angle(PI - 0.1, -PI + 0.1) - (-PI - 0.1)).abs() < 1e-5);
        assert!((unwrap_angle(0.5, 2.0 * PI + 0.4) - (2.0 * PI + 0.5)).abs() < 1e-5);
        assert_eq!(unwrap_angle(0.3, 0.2), 0.3);
    }

    /// A steady sound heard from a room, then the listener steps through
    /// the doorway into the next one (and back, with the geometry rebuilt
    /// as the plugin does when the listener moves): the level settles
    /// within 0.15 s. The library's default engine (v4/v5) took 0.48 s
    /// stepping out and 0.35 s stepping back in.
    #[test]
    fn steps_into_a_room() {
        use omg_audio::{Mixer, Simulation};
        fn rooms() -> Geometry {
            let mut g = Geometry::new();
            let m = g.material(Material::METAL);
            for (lo, hi) in [
                ([-5.0, -5.0, -0.2], [15.0, 5.0, 0.0]),
                ([-5.0, -5.0, 3.0], [15.0, 5.0, 3.2]),
                ([-5.2, -5.0, 0.0], [-5.0, 5.0, 3.0]),
                ([15.0, -5.0, 0.0], [15.2, 5.0, 3.0]),
                ([-5.0, -5.2, 0.0], [15.0, -5.0, 3.0]),
                ([-5.0, 5.0, 0.0], [15.0, 5.2, 3.0]),
                // the wall between, with a doorway
                ([5.0, -5.0, 0.0], [5.2, -0.6, 3.0]),
                ([5.0, 0.6, 0.0], [5.2, 5.0, 3.0]),
                ([5.0, -0.6, 2.1], [5.2, 0.6, 3.0]),
            ] {
                g.add_box(lo, hi, m);
            }
            g
        }
        for (from, to) in [
            ([0.0, -2.0, 1.7], [10.0, 0.0, 1.7]),
            ([10.0, 0.0, 1.7], [0.0, -2.0, 1.7]),
        ] {
            let (rate, tick) = (48_000.0, 0.05);
            let mut sim = Simulation::new(Config {
                sample_rate: rate,
                tick_s: tick,
                kernel_thread: false,
                ..sim_config(Quality::Medium)
            });
            sim.set_geometry(rooms());
            let mut mixer = omg_audio::Mixer::with_capacity(rate, Hrir::builtin(), 4);
            mixer.set_ear(false);
            let mut seed = 7u32;
            let noise: Vec<f32> = (0..96_000)
                .map(|_| {
                    seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                    (seed >> 8) as f32 / (1 << 24) as f32 - 0.5
                })
                .collect();
            let src = sim.add_source(SourceDesc {
                position: [-2.0, 2.0, 1.5],
                gain: 1.0,
                active: true,
            });
            mixer.play(
                src,
                &omg_audio::clip(&noise),
                Play {
                    looped: true,
                    gain: 0.3,
                    rate: 1.0,
                },
            );
            // 10 ms levels (dB), the step at tick 40
            let (mut l, mut r) = (vec![0f32; 480], vec![0f32; 480]);
            let mut levels = Vec::new();
            for k in 0..100 {
                if k == 40 {
                    sim.set_geometry(rooms());
                }
                sim.set_listener(if k < 40 { from } else { to }, 0.0, 0.0, 0.0);
                let frame = sim.tick();
                mixer.apply(&frame);
                for _ in 0..5 {
                    mixer.render(&mut l, &mut r);
                    let e = l.iter().chain(&r).map(|x| x * x).sum::<f32>() / 960.0;
                    levels.push(10.0 * e.max(1e-20).log10());
                }
            }
            let smooth: Vec<f32> = levels
                .windows(5)
                .map(|w| w.iter().sum::<f32>() / 5.0)
                .collect();
            let tail = &smooth[smooth.len() - 50..];
            let settled = tail.iter().sum::<f32>() / tail.len() as f32;
            let last_off = (200..smooth.len())
                .filter(|&i| (smooth[i] - settled).abs() > 2.0)
                .max()
                .unwrap_or(199);
            let seconds = (last_off + 1 - 200) as f32 * 0.01;
            assert!(
                seconds <= 0.15,
                "from {from:?} to {to:?}: settled in {seconds} s"
            );
            let _: &Mixer = &mixer;
        }
    }

    /// A steady sound in one room, heard from the next through a doorway
    /// whose door closes in steps (SE-2875): the door is an object with the
    /// doorway as its aperture, its box the part of the doorway the leaf
    /// covers, and no geometry rebuild. The level falls at every step, and
    /// the shut door holds it well under the open doorway.
    #[test]
    fn door_closes_in_steps() {
        use omg_audio::Simulation;
        let mut g = Geometry::new();
        let m = g.material(Material::METAL);
        for (lo, hi) in [
            ([-5.0, -5.0, -0.2], [15.0, 5.0, 0.0]),
            ([-5.0, -5.0, 3.0], [15.0, 5.0, 3.2]),
            ([-5.2, -5.0, 0.0], [-5.0, 5.0, 3.0]),
            ([15.0, -5.0, 0.0], [15.2, 5.0, 3.0]),
            ([-5.0, -5.2, 0.0], [15.0, -5.0, 3.0]),
            ([-5.0, 5.0, 0.0], [15.0, 5.2, 3.0]),
            // the wall between, with a doorway 1.2 m wide, 2.1 m high
            ([5.0, -5.0, 0.0], [5.2, -0.6, 3.0]),
            ([5.0, 0.6, 0.0], [5.2, 5.0, 3.0]),
            ([5.0, -0.6, 2.1], [5.2, 0.6, 3.0]),
        ] {
            g.add_box(lo, hi, m);
        }
        let (rate, tick) = (48_000.0, 0.05);
        let mut sim = Simulation::new(Config {
            sample_rate: rate,
            tick_s: tick,
            kernel_thread: false,
            ..sim_config(Quality::Medium)
        });
        sim.set_geometry(g);
        sim.set_listener([10.0, -2.0, 1.7], 0.0, 0.0, 0.0);
        let (lo, hi) = ([5.05f32, -0.6, 0.0], [5.15f32, 0.6, 2.1]);
        // the leaf slides toward +y: open by `r`, it covers y from -0.6 + 1.2 r
        let leaf = |r: f32| ([lo[0], lo[1] + 1.2 * r, lo[2]], hi);
        let door = sim.add_object(leaf(1.0).0, leaf(1.0).1, Material::DOOR);
        sim.set_object_aperture(door, lo, hi);
        sim.set_object_enabled(door, false);
        let mut mixer = omg_audio::Mixer::with_capacity(rate, Hrir::builtin(), 4);
        mixer.set_ear(false);
        let mut seed = 3u32;
        let noise: Vec<f32> = (0..96_000)
            .map(|_| {
                seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                (seed >> 8) as f32 / (1 << 24) as f32 - 0.5
            })
            .collect();
        let src = sim.add_source(SourceDesc {
            position: [-2.0, 2.0, 1.5],
            gain: 1.0,
            active: true,
        });
        mixer.play(
            src,
            &omg_audio::clip(&noise),
            Play {
                looped: true,
                gain: 0.3,
                rate: 1.0,
            },
        );
        let (mut l, mut r) = (vec![0f32; 480], vec![0f32; 480]);
        let ratios = [1.0f32, 0.75, 0.5, 0.25, 0.0];
        let mut levels = Vec::new();
        for &open in &ratios {
            sim.set_object(door, leaf(open).0, leaf(open).1);
            sim.set_object_enabled(door, open < 1.0);
            // 3 s a step, the level of its last second
            let mut e = 0.0f64;
            for k in 0..60 {
                let frame = sim.tick();
                mixer.apply(&frame);
                for _ in 0..5 {
                    mixer.render(&mut l, &mut r);
                    if k >= 40 {
                        e += l.iter().chain(&r).map(|x| (x * x) as f64).sum::<f64>();
                    }
                }
            }
            levels.push(10.0 * (e / (20.0 * 5.0 * 960.0)).max(1e-20).log10() as f32);
        }
        let table: Vec<String> = ratios
            .iter()
            .zip(&levels)
            .map(|(r, l)| format!("open {r:.2}: {l:.1} dB"))
            .collect();
        println!("{}", table.join(", "));
        for i in 1..levels.len() {
            assert!(
                levels[i] < levels[i - 1] - 0.5,
                "the level falls as the door closes: {table:?}"
            );
        }
        assert!(
            levels[4] < levels[0] - 10.0,
            "a shut door muffles: {table:?}"
        );
    }

    /// Measures the ear's levels (SE-2862). Not an assertion: run with
    /// `cargo test --release ear_levels -- --ignored --nocapture` and read
    /// the table. A box room, the listener standing, a source at their feet.
    /// - steps: 15 s of silence, then a step every 0.5 s for 30 s: the first
    ///   step's peak and the median peak of the last 10 s.
    /// - loud: 60 s of silence, then a steady loud noise: its level in the
    ///   first 0.5 s, at 2, 5, 10 and 20 s.
    /// Levels are dBFS of the output; each mode against the ear off.
    #[test]
    #[ignore]
    fn ear_levels() {
        use omg_audio::Simulation;
        let rate = 48_000.0f32;
        let room = || {
            let mut g = Geometry::new();
            let m = g.material(Material::METAL);
            for (lo, hi) in [
                ([-5.0, -5.0, -0.2], [5.0, 5.0, 0.0]),
                ([-5.0, -5.0, 3.0], [5.0, 5.0, 3.2]),
                ([-5.2, -5.0, 0.0], [-5.0, 5.0, 3.0]),
                ([5.0, -5.0, 0.0], [5.2, 5.0, 3.0]),
                ([-5.0, -5.2, 0.0], [5.0, -5.0, 3.0]),
                ([-5.0, 5.0, 0.0], [5.0, 5.2, 3.0]),
            ] {
                g.add_box(lo, hi, m);
            }
            g
        };
        let mut seed = 11u32;
        let mut noise = |n: usize, decay_s: f32, amp: f32| -> Vec<f32> {
            (0..n)
                .map(|i| {
                    seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                    let x = (seed >> 8) as f32 / (1 << 24) as f32 - 0.5;
                    2.0 * amp * x * (-(i as f32) / (decay_s * rate)).exp()
                })
                .collect()
        };
        let step = omg_audio::clip(&noise(4_800, 0.02, 0.5));
        let hum = omg_audio::clip(&noise(96_000, 1e9, 0.3));
        // source amplitudes: steps peaking about 30 dB under full scale
        // with the ear off, a hum about 25 dB under it
        let (step_gain, hum_gain) = (0.3, 0.6);
        // engine: the omg-audio ear (0.2.0); Some: this stage
        #[derive(Clone, Copy)]
        enum Mode {
            Engine,
            Stage(bool, f32, f32),
        }
        let run = |mode: Mode, scene: &str| -> Vec<f32> {
            let tick = 0.05;
            let mut sim = Simulation::new(Config {
                sample_rate: rate,
                tick_s: tick,
                kernel_thread: false,
                ..sim_config(Quality::Medium)
            });
            sim.set_geometry(room());
            sim.set_listener([0.0, 0.0, 1.7], 0.0, 0.0, 0.0);
            let mut mixer = omg_audio::Mixer::with_capacity(rate, Hrir::builtin(), 4);
            let mut ear = ear::Ear::new(rate);
            match mode {
                Mode::Engine => mixer.set_ear(true),
                Mode::Stage(on, cut, boost) => {
                    mixer.set_ear(false);
                    ear.set(on, cut, boost);
                }
            }
            let src = sim.add_source(SourceDesc {
                position: [0.3, 0.0, 0.1],
                gain: if scene == "steps" {
                    step_gain
                } else {
                    hum_gain
                },
                active: true,
            });
            let (silence, total) = if scene == "steps" {
                (15.0, 45.0)
            } else {
                (60.0, 80.0)
            };
            let (mut l, mut r) = (vec![0f32; 240], vec![0f32; 240]);
            let mut out = Vec::new();
            for k in 0..(total / tick) as usize {
                let t = k as f32 * tick;
                if scene == "steps" && t >= silence && ((t - silence) / 0.5).fract() < 1e-3 {
                    mixer.play(
                        src,
                        &step,
                        Play {
                            looped: false,
                            gain: 1.0,
                            rate: 1.0,
                        },
                    );
                }
                if scene == "loud" && (t - silence).abs() < 1e-3 {
                    mixer.play(
                        src,
                        &hum,
                        Play {
                            looped: true,
                            gain: 1.0,
                            rate: 1.0,
                        },
                    );
                }
                let frame = sim.tick();
                mixer.apply(&frame);
                for _ in 0..10 {
                    mixer.render(&mut l, &mut r);
                    if let Mode::Stage(..) = mode {
                        let level = mixer.ear().0;
                        ear.process(level, &mut l, &mut r);
                    }
                    if t >= silence {
                        out.extend(l.iter().zip(&r).map(|(a, b)| 0.5 * (a + b)));
                    }
                }
            }
            out
        };
        let db = |x: f32| 20.0 * x.max(1e-9).log10();
        let peak = |v: &[f32]| v.iter().fold(0f32, |m, x| m.max(x.abs()));
        let rms = |v: &[f32]| (v.iter().map(|x| x * x).sum::<f32>() / v.len() as f32).sqrt();
        let half = (0.5 * rate) as usize;
        let steps = |v: &[f32]| -> (f32, f32) {
            let mut p: Vec<f32> = v.chunks(half).map(|c| db(peak(c))).collect();
            let first = p[0];
            let n = p.len();
            let last = &mut p[n - 20..];
            last.sort_by(f32::total_cmp);
            (first, last[10])
        };
        let loud = |v: &[f32]| -> Vec<f32> {
            [0.0, 2.0, 5.0, 10.0, 19.5]
                .iter()
                .map(|t| {
                    let i = (t * rate) as usize;
                    db(rms(&v[i..i + half]))
                })
                .collect()
        };
        let modes = [
            ("0.2.0: omg-audio ear", Mode::Engine),
            ("ear off", Mode::Stage(false, 0.0, 0.0)),
            ("on, cut 12 boost 0", Mode::Stage(true, 12.0, 0.0)),
            ("on, cut 12 boost 12", Mode::Stage(true, 12.0, 12.0)),
        ];
        let off_steps = steps(&run(modes[1].1, "steps"));
        let off_loud = loud(&run(modes[1].1, "loud"));
        println!("steps (dBFS peak): first, median of the last 10 s | loud after 60 s silence (dBFS RMS): 0, 2, 5, 10, 20 s");
        for (name, mode) in modes {
            let (first, median) = steps(&run(mode, "steps"));
            let l = loud(&run(mode, "loud"));
            println!(
                "{name:24} steps {first:6.1} ({:+5.1}) {median:6.1} ({:+5.1}) | loud {}",
                first - off_steps.0,
                median - off_steps.1,
                l.iter()
                    .zip(&off_loud)
                    .map(|(a, b)| format!("{a:6.1} ({:+5.1})", a - b))
                    .collect::<Vec<_>>()
                    .join(" ")
            );
        }
    }
}

#[cfg(test)]
mod walker_thread {
    use super::*;
    use omg_audio::{Geometry, Simulation, SourceDesc};

    /// A metal room, 10 x 3 x 8 m, walls 0.2 m thick.
    pub(super) fn room() -> Geometry {
        let mut g = Geometry::new();
        let m = g.material(Material::METAL);
        let (a, b) = ([-5.0, 0.0, -4.0], [5.0, 3.0, 4.0]);
        let t = 0.2;
        for k in 0..3 {
            let (mut lo, mut hi) = (
                [a[0] - t, a[1] - t, a[2] - t],
                [b[0] + t, b[1] + t, b[2] + t],
            );
            hi[k] = a[k];
            g.add_box(lo, hi, m);
            lo[k] = b[k];
            hi[k] = b[k] + t;
            g.add_box(lo, hi, m);
        }
        g
    }

    /// SE-2902: the GPU walker is built on a thread of its own, so the
    /// first ticks after a geometry change trace on the CPU instead of
    /// waiting for the device and its shaders.
    #[test]
    fn the_first_tick_does_not_wait_for_the_gpu_walker() {
        let mut sim = Simulation::new(Config {
            compute: Compute::Gpu,
            ..sim_config(Quality::Medium)
        });
        sim.set_geometry(room());
        assert!(sim.gpu_coming(), "the walker is built in the background");
        assert!(!sim.gpu_active());
        let id = sim.add_source(SourceDesc::at([3.0, 1.5, 2.0]));
        sim.set_listener([-2.0, 1.5, -1.0], 0.0, 0.0, 0.0);
        let frame = sim.tick();
        let block = frame
            .blocks
            .iter()
            .find(|(s, _)| *s == id)
            .map(|(_, b)| b)
            .expect("the source is in the frame");
        assert!(!block.taps.is_empty(), "the CPU traced the first tick");
        // the build ends either way: a walker on a machine with a GPU,
        // none without one
        let t = std::time::Instant::now();
        while sim.gpu_coming() && t.elapsed().as_secs() < 120 {
            std::thread::sleep(std::time::Duration::from_millis(20));
            sim.tick();
        }
        assert!(!sim.gpu_coming(), "the walker's build ended");
        println!("GPU walker: {}", sim.gpu_active());
    }
}

#[cfg(test)]
mod steady_frames {
    use super::*;
    use omg_audio::threaded::{Engine, EngineConfig};
    use omg_audio::SourceDesc;

    /// SE-2901: a full tick traces on a thread of its own, so the exact
    /// frames (the direct paths, bends and mirror chains) keep coming
    /// while it runs. Before, the trace held the simulation thread: with
    /// ticks longer than their period no exact frame ran at all, and
    /// moving paths stood still for a whole trace, then jumped.
    #[test]
    fn exact_frames_go_on_while_a_tick_traces() {
        let sim = Config {
            walk_threads: 1,
            ..sim_config(Quality::Ultra)
        };
        let (mut e, _out) = Engine::new(
            48000.0,
            EngineConfig {
                sim,
                tick_hz: 100.0,
                exact_hz: 400.0,
                ..Default::default()
            },
        );
        e.set_geometry(super::walker_thread::room());
        for k in 0..32 {
            e.add_source(SourceDesc::at([
                -4.5 + k as f32 * 0.28,
                0.5 + (k % 4) as f32 * 0.6,
                3.0,
            ]));
        }
        let t0 = Instant::now();
        let walk = |e: &mut Engine| {
            let t = t0.elapsed().as_secs_f32();
            e.set_listener(
                [-3.0 + 6.0 * (0.5 + 0.5 * (t * 0.7).sin()), 1.6, -2.0],
                0.0,
                0.0,
                0.0,
            );
            std::thread::sleep(Duration::from_millis(2));
        };
        while t0.elapsed() < Duration::from_secs(1) {
            walk(&mut e);
        }
        let ((_, ticks0), (_, exacts0), t1) = (e.sim_stats(), e.exact_stats(), Instant::now());
        let mut tick_ms = Vec::new();
        while t1.elapsed() < Duration::from_secs(3) {
            walk(&mut e);
            tick_ms.push(e.sim_stats().0);
        }
        let secs = t1.elapsed().as_secs_f32();
        let ((_, ticks1), (_, exacts1)) = (e.sim_stats(), e.exact_stats());
        tick_ms.sort_by(f32::total_cmp);
        let tick = tick_ms[tick_ms.len() / 2];
        let exacts = (exacts1 - exacts0) as f32 / secs;
        println!(
            "tick p50 {tick:.1} ms, {:.0} ticks/s, {exacts:.0} exact frames/s",
            (ticks1 - ticks0) as f32 / secs
        );
        assert!(
            tick > 10.0,
            "a tick traces longer than its 10 ms period ({tick:.1} ms)"
        );
        assert!(
            exacts > 50.0,
            "exact frames went on while the ticks traced ({exacts:.0}/s of 400)"
        );
    }

    fn direct_delay(f: &omg_audio::Frame, id: omg_audio::SourceId) -> Option<f32> {
        let b = &f.blocks.iter().find(|(s, _)| *s == id)?.1;
        b.taps
            .iter()
            .find(|t| omg_audio::tap_kind(t.key) == 0)
            .map(|t| t.delay_s)
    }

    /// With a tick out (`tick_begin`), exact frames follow the listener
    /// from the last tick's paths; the tick's own result comes back
    /// solved again for where the listener is by then, not where it was
    /// when the trace began. A source that jumps meanwhile waits, with its
    /// ghost, for the next tick.
    #[test]
    fn a_tick_out_leaves_exact_frames_and_jumps_in_order() {
        let mut sim = omg_audio::Simulation::new(sim_config(Quality::Low));
        sim.set_geometry(super::walker_thread::room());
        let (a, b) = (
            sim.add_source(SourceDesc::at([3.0, 1.5, 2.0])),
            sim.add_source(SourceDesc::at([-3.0, 1.5, 2.0])),
        );
        let mut t = 0.0;
        let mut at = |sim: &mut omg_audio::Simulation, x: f32| {
            t += 0.05;
            sim.set_listener_at([x, 1.5, -1.0], 0.0, 0.0, 0.0, t);
        };
        at(&mut sim, -2.0);
        sim.tick();
        at(&mut sim, -2.0);
        let before = sim.tick();
        let job_from = direct_delay(&before, a).expect("a direct path");
        let mut job = sim.tick_begin();
        // the listener walks 1 m towards the source while the tick is out
        at(&mut sim, -1.0);
        let exact = sim
            .tick_exact()
            .expect("an exact frame while the tick is out");
        let walked = direct_delay(&exact, a).expect("a direct path");
        assert!(
            walked < job_from - 0.5 / 343.0,
            "the exact frame followed the listener ({job_from} -> {walked} s)"
        );
        // b jumps 300 m in an instant: a teleport
        sim.set_source_at(b, [3.0, 1.5, 300.0], true, t);
        let exact = sim.tick_exact();
        // its ghost isn't in a frame till a tick hands it over
        assert!(exact.is_none_or(
            |f| f.blocks.iter().all(|(s, _)| *s == a || *s == b) && f.ghosts.is_empty()
        ));
        job.run();
        let done = sim.tick_done(job).expect("the same world");
        let after = direct_delay(&done, a).expect("a direct path");
        assert!(
            (after - walked).abs() < 1e-4,
            "the tick's result is solved again where the listener is now ({walked} vs {after} s)"
        );
        assert!(
            done.ghosts.is_empty(),
            "the jump came after the trace began"
        );
        assert!(
            done.blocks.iter().all(|(s, _)| *s == a || *s == b),
            "the ghost waits"
        );
        assert!(sim.wants_tick(), "the jump asks for the next tick");
        let next = sim.tick();
        assert_eq!(next.ghosts.len(), 1, "the next tick hands the jump over");
        assert_eq!(next.ghosts[0].1, b);
        assert!(!sim.wants_tick());
    }
}
