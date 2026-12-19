//! Decoders for the compressed waves the game hands XAudio2 on Windows: MS ADPCM
//! and xWMA. On Linux linux-compat decodes every wave to PCM at load, so the
//! plugin only meets these on Windows. Both return interleaved samples.

pub const FORMAT_ADPCM: u32 = 2;
pub const FORMAT_XWMA: u32 = 0x161;

const ADAPTATION: [i32; 16] = [
    230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230,
];
const COEFFICIENTS: [(i32, i32); 7] = [
    (256, 0),
    (512, -256),
    (0, 0),
    (192, 64),
    (240, 0),
    (460, -208),
    (392, -232),
];

/// MS ADPCM with the standard coefficient table, the only one XAudio2 plays.
/// A short last block is decoded as far as it goes.
pub fn adpcm(data: &[u8], channels: usize, block_align: usize) -> Result<Vec<f32>, String> {
    let header = 7 * channels;
    if channels == 0 || channels > 2 || block_align <= header {
        return Err(format!(
            "ADPCM: {channels} channels, block align {block_align}"
        ));
    }
    let mut out = Vec::with_capacity(data.len() * 2);
    for block in data.chunks(block_align) {
        if block.len() < header {
            break;
        }
        let mut coef = [(0, 0); 2];
        let mut delta = [0i32; 2];
        let mut s1 = [0i32; 2];
        let mut s2 = [0i32; 2];
        let word = |i: usize| i16::from_le_bytes([block[i], block[i + 1]]) as i32;
        for c in 0..channels {
            coef[c] = *COEFFICIENTS
                .get(block[c] as usize)
                .ok_or_else(|| format!("ADPCM: predictor {}", block[c]))?;
            delta[c] = word(channels + 2 * c);
            s1[c] = word(3 * channels + 2 * c);
            s2[c] = word(5 * channels + 2 * c);
        }
        // the header holds the first two samples, the older one first
        for c in 0..channels {
            out.push(s2[c] as f32 / 32768.0);
        }
        for c in 0..channels {
            out.push(s1[c] as f32 / 32768.0);
        }
        // then nibbles, high one first, the channels taking turns
        let mut c = 0;
        for &byte in &block[header..] {
            for nibble in [byte >> 4, byte & 15] {
                let n = nibble as i32;
                let signed = if n >= 8 { n - 16 } else { n };
                // a division, rounding toward zero like the format's reference decoder
                let predicted = (s1[c] * coef[c].0 + s2[c] * coef[c].1) / 256;
                let sample = (predicted + signed * delta[c]).clamp(-32768, 32767);
                s2[c] = s1[c];
                s1[c] = sample;
                delta[c] = ((ADAPTATION[n as usize] * delta[c]) >> 8).max(16);
                out.push(sample as f32 / 32768.0);
                c = (c + 1) % channels;
            }
        }
    }
    Ok(out)
}

/// xWMA (WMA version 2 packets of `block_align` bytes) through the system's
/// WMA decoder. `decoded_bytes`, the last entry of the file's packet table, is
/// the length XAudio2 plays (as 16 bit samples; 0: unknown). WMA starts with
/// two frames of priming, which FFmpeg drops; output beyond the table is taken
/// as priming left in and dropped from the start. Wine's decoder (GStreamer's
/// libav) keeps both priming frames and holds back the last frame, so under
/// Wine two frames are dropped, whatever the table says.
#[cfg(windows)]
pub fn xwma(
    data: &[u8],
    channels: u32,
    rate: u32,
    avg_bytes_per_sec: u32,
    block_align: u32,
    decoded_bytes: u32,
) -> Result<Vec<f32>, String> {
    let mut out = wmf::decode(data, channels, rate, avg_bytes_per_sec, block_align)
        .map_err(|e| format!("xWMA: {e}"))?;
    let samples = decoded_bytes as usize / 2;
    let lead = if wmf::wine() {
        // WMA's frame: 2048 samples a channel above 22050 Hz, 1024 down to 16000, else 512
        let frame = match rate {
            r if r > 22050 => 2048,
            r if r > 16000 => 1024,
            _ => 512,
        };
        2 * frame * channels as usize
    } else if samples > 0 {
        out.len().saturating_sub(samples)
    } else {
        0
    };
    out.drain(..lead.min(out.len()));
    if samples > 0 {
        out.truncate(samples);
    }
    Ok(out)
}

#[cfg(not(windows))]
pub fn xwma(_: &[u8], _: u32, _: u32, _: u32, _: u32, _: u32) -> Result<Vec<f32>, String> {
    Err("xWMA is decoded on Windows only".into())
}

#[cfg(windows)]
mod wmf {
    use std::mem::ManuallyDrop;
    use windows::core::Result;
    use windows::Win32::Media::MediaFoundation::*;
    use windows::Win32::System::Com::{CoInitializeEx, CoTaskMemFree, COINIT_MULTITHREADED};

    /// The decoder's private data, which xWMA files leave out: WMAUDIO2WAVEFORMAT's
    /// samples per block, encode options and super block align. 31 as the
    /// options is what FFmpeg's xWMA reader makes up, and it decodes every
    /// xWMA wave of the game.
    const USER_DATA: [u8; 10] = [0, 0, 0, 0, 31, 0, 0, 0, 0, 0];

    /// Running under Wine (Proton)?
    pub fn wine() -> bool {
        use windows::core::s;
        use windows::Win32::System::LibraryLoader::{GetModuleHandleA, GetProcAddress};
        unsafe {
            GetModuleHandleA(s!("ntdll.dll"))
                .is_ok_and(|ntdll| GetProcAddress(ntdll, s!("wine_get_version")).is_some())
        }
    }

    pub fn decode(data: &[u8], channels: u32, rate: u32, avg: u32, align: u32) -> Result<Vec<f32>> {
        unsafe {
            // S_FALSE or RPC_E_CHANGED_MODE: COM is up on this thread already
            let _ = CoInitializeEx(None, COINIT_MULTITHREADED);
            MFStartup(MF_VERSION, MFSTARTUP_NOSOCKET)?;
            let result = run(data, channels, rate, avg, align);
            let _ = MFShutdown();
            result
        }
    }

    unsafe fn run(data: &[u8], channels: u32, rate: u32, avg: u32, align: u32) -> Result<Vec<f32>> {
        let input = MFCreateMediaType()?;
        input.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)?;
        input.SetGUID(&MF_MT_SUBTYPE, &MFAudioFormat_WMAudioV8)?;
        input.SetUINT32(&MF_MT_AUDIO_NUM_CHANNELS, channels)?;
        input.SetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND, rate)?;
        input.SetUINT32(&MF_MT_AUDIO_AVG_BYTES_PER_SECOND, avg)?;
        input.SetUINT32(&MF_MT_AUDIO_BLOCK_ALIGNMENT, align)?;
        input.SetUINT32(&MF_MT_AUDIO_BITS_PER_SAMPLE, 16)?;
        input.SetBlob(&MF_MT_USER_DATA, &USER_DATA)?;

        let output = MFCreateMediaType()?;
        output.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Audio)?;
        output.SetGUID(&MF_MT_SUBTYPE, &MFAudioFormat_Float)?;
        output.SetUINT32(&MF_MT_AUDIO_NUM_CHANNELS, channels)?;
        output.SetUINT32(&MF_MT_AUDIO_SAMPLES_PER_SECOND, rate)?;
        output.SetUINT32(&MF_MT_AUDIO_BITS_PER_SAMPLE, 32)?;
        output.SetUINT32(&MF_MT_AUDIO_BLOCK_ALIGNMENT, 4 * channels)?;
        output.SetUINT32(&MF_MT_AUDIO_AVG_BYTES_PER_SECOND, 4 * channels * rate)?;

        let decoder = decoder()?;
        decoder.SetInputType(0, &input, 0)?;
        decoder.SetOutputType(0, &output, 0)?;
        decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0)?;

        let mut out = Vec::new();
        for packet in data.chunks(align.max(1) as usize) {
            let sample = sample(packet)?;
            loop {
                match decoder.ProcessInput(0, &sample, 0) {
                    Err(e) if e.code() == MF_E_NOTACCEPTING => drain(&decoder, &mut out)?,
                    r => break r?,
                }
            }
            drain(&decoder, &mut out)?;
        }
        decoder.ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0)?;
        decoder.ProcessMessage(MFT_MESSAGE_COMMAND_DRAIN, 0)?;
        drain(&decoder, &mut out)?;
        Ok(out)
    }

    /// The first audio decoder that takes WMA 2.
    unsafe fn decoder() -> Result<IMFTransform> {
        let wanted = MFT_REGISTER_TYPE_INFO {
            guidMajorType: MFMediaType_Audio,
            guidSubtype: MFAudioFormat_WMAudioV8,
        };
        let mut found: *mut Option<IMFActivate> = std::ptr::null_mut();
        let mut count = 0u32;
        MFTEnumEx(
            MFT_CATEGORY_AUDIO_DECODER,
            MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG_SORTANDFILTER,
            Some(&wanted),
            None,
            &mut found,
            &mut count,
        )?;
        let first = if found.is_null() {
            None
        } else {
            let list = std::slice::from_raw_parts_mut(found, count as usize);
            let first = list.iter().flatten().next().cloned();
            for activate in list.iter_mut() {
                drop(activate.take());
            }
            CoTaskMemFree(Some(found as *const _));
            first
        };
        first
            .ok_or_else(|| windows::core::Error::new(MF_E_TOPO_CODEC_NOT_FOUND, "no WMA decoder"))?
            .ActivateObject()
    }

    unsafe fn sample(bytes: &[u8]) -> Result<IMFSample> {
        let buffer = MFCreateMemoryBuffer(bytes.len() as u32)?;
        let mut ptr = std::ptr::null_mut();
        buffer.Lock(&mut ptr, None, None)?;
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr, bytes.len());
        buffer.Unlock()?;
        buffer.SetCurrentLength(bytes.len() as u32)?;
        let sample = MFCreateSample()?;
        sample.AddBuffer(&buffer)?;
        Ok(sample)
    }

    /// Takes every output the decoder has ready.
    unsafe fn drain(decoder: &IMFTransform, out: &mut Vec<f32>) -> Result<()> {
        let info = decoder.GetOutputStreamInfo(0)?;
        let provides = info.dwFlags
            & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES.0 | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES.0)
                as u32
            != 0;
        loop {
            let ours = if provides {
                None
            } else {
                let sample = MFCreateSample()?;
                sample.AddBuffer(&MFCreateMemoryBuffer(info.cbSize.max(1 << 16))?)?;
                Some(sample)
            };
            let mut buffers = [MFT_OUTPUT_DATA_BUFFER {
                dwStreamID: 0,
                pSample: ManuallyDrop::new(ours),
                dwStatus: 0,
                pEvents: ManuallyDrop::new(None),
            }];
            let mut status = 0;
            let result = decoder.ProcessOutput(0, &mut buffers, &mut status);
            let sample = ManuallyDrop::take(&mut buffers[0].pSample);
            drop(ManuallyDrop::take(&mut buffers[0].pEvents));
            match result {
                Err(e) if e.code() == MF_E_TRANSFORM_NEED_MORE_INPUT => return Ok(()),
                Err(e) => return Err(e),
                Ok(()) => {}
            }
            let Some(sample) = sample else { continue };
            let buffer = sample.ConvertToContiguousBuffer()?;
            let mut ptr = std::ptr::null_mut();
            let mut len = 0u32;
            buffer.Lock(&mut ptr, None, Some(&mut len))?;
            out.extend_from_slice(std::slice::from_raw_parts(
                ptr as *const f32,
                len as usize / 4,
            ));
            buffer.Unlock()?;
        }
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// tests/fixtures/sine-adpcm.wav: a 440 Hz sine at half scale, 22050 Hz mono,
    /// 0.25 s, encoded by FFmpeg:
    /// `ffmpeg -f lavfi -i "aevalsrc=0.5*sin(2*PI*440*t):s=22050:d=0.25" -c:a adpcm_ms sine-adpcm.wav`
    #[test]
    fn adpcm_decodes_a_sine() {
        let wav = std::fs::read(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests/fixtures/sine-adpcm.wav"
        ))
        .unwrap();
        let (fmt, data) = chunks(&wav);
        assert_eq!(u16::from_le_bytes([fmt[0], fmt[1]]) as u32, FORMAT_ADPCM);
        let channels = u16::from_le_bytes([fmt[2], fmt[3]]) as usize;
        let align = u16::from_le_bytes([fmt[12], fmt[13]]) as usize;
        let pcm = adpcm(data, channels, align).unwrap();
        // whole blocks of 1012 samples, as FFmpeg decodes it too
        assert_eq!(pcm.len(), 6108);
        // the encoder's step size settles in the first few hundred samples
        let mut err = 0f64;
        for (i, &s) in pcm.iter().enumerate().take(5512).skip(256) {
            let want = 0.5 * (2.0 * std::f64::consts::PI * 440.0 * i as f64 / 22050.0).sin();
            err += (s as f64 - want).powi(2);
        }
        let rms = (err / (5512.0 - 256.0)).sqrt();
        assert!(rms < 0.01, "rms error {rms}");
    }

    #[test]
    fn adpcm_rejects_a_bad_header() {
        assert!(adpcm(&[0; 64], 0, 64).is_err());
        assert!(
            adpcm(&[9; 64], 1, 64).is_err(),
            "predictor 9 is out of the table"
        );
    }

    /// The fmt and data chunks of a RIFF wave.
    pub fn chunks(wav: &[u8]) -> (&[u8], &[u8]) {
        let (mut fmt, mut data) = (&[][..], &[][..]);
        let mut i = 12;
        while i + 8 <= wav.len() {
            let len = u32::from_le_bytes(wav[i + 4..i + 8].try_into().unwrap()) as usize;
            let body = &wav[i + 8..(i + 8 + len).min(wav.len())];
            match &wav[i..i + 4] {
                b"fmt " => fmt = body,
                b"data" => data = body,
                _ => {}
            }
            i += 8 + len + (len & 1);
        }
        (fmt, data)
    }

    /// The last entry of an xWMA file's dpds chunk: its decoded length in bytes.
    pub fn packet_table(wav: &[u8]) -> u32 {
        let mut i = 12;
        while i + 8 <= wav.len() {
            let len = u32::from_le_bytes(wav[i + 4..i + 8].try_into().unwrap()) as usize;
            if &wav[i..i + 4] == b"dpds" && len >= 4 {
                let last = i + 8 + len - 4;
                return u32::from_le_bytes(wav[last..last + 4].try_into().unwrap());
            }
            i += 8 + len + (len & 1);
        }
        0
    }

    /// Every ADPCM and xWMA wave of the game (`RA_GAME_AUDIO`: its Content/Audio
    /// folder) decodes, and matches FFmpeg's decode of it where `RA_FFMPEG_DECODED`
    /// names a folder of those (`tests/decode-reference.sh` makes it). Waves
    /// without a reference there are only decoded.
    /// xWMA needs Windows (or wine).
    #[test]
    #[ignore]
    fn game_waves_match_ffmpeg() {
        let root = std::path::PathBuf::from(std::env::var("RA_GAME_AUDIO").expect("RA_GAME_AUDIO"));
        let reference = std::env::var("RA_FFMPEG_DECODED")
            .ok()
            .map(std::path::PathBuf::from);
        let mut files = Vec::new();
        let mut dirs = vec![root.clone()];
        while let Some(d) = dirs.pop() {
            for e in std::fs::read_dir(d).unwrap().flatten() {
                let p = e.path();
                if p.is_dir() {
                    dirs.push(p);
                } else if p.extension().is_some_and(|x| x.eq_ignore_ascii_case("xwm")) {
                    files.push(p);
                }
            }
        }
        files.sort();
        let (mut decoded, mut compared, mut worst) = ([0usize; 2], 0usize, f64::INFINITY);
        let mut silent = 0usize;
        let mut failures = Vec::new();
        for p in &files {
            let file = std::fs::read(p).unwrap();
            let (fmt, data) = chunks(&file);
            let word = |i: usize| u16::from_le_bytes([fmt[i], fmt[i + 1]]) as u32;
            let dword = |i: usize| u32::from_le_bytes(fmt[i..i + 4].try_into().unwrap());
            let (tag, channels, rate, avg, align) =
                (word(0), word(2), dword(4), dword(8), word(12));
            let pcm = match tag {
                FORMAT_ADPCM => adpcm(data, channels as usize, align as usize),
                FORMAT_XWMA => xwma(data, channels, rate, avg, align, packet_table(&file)),
                _ => continue,
            };
            let pcm = match pcm {
                Ok(pcm) if !pcm.is_empty() => pcm,
                other => {
                    failures.push(format!("{}: {:?}", p.display(), other.map(|v| v.len())));
                    continue;
                }
            };
            decoded[(tag == FORMAT_XWMA) as usize] += 1;
            if pcm.iter().all(|s| s.abs() < 1e-6) {
                silent += 1;
            }
            let Some(dir) = &reference else { continue };
            let name = p
                .strip_prefix(&root)
                .unwrap()
                .to_string_lossy()
                .replace(['/', '\\'], "_");
            // A folder with references for some of the files compares those
            let Ok(raw) = std::fs::read(dir.join(format!("{name}.f32"))) else {
                continue;
            };
            let want: Vec<f32> = raw
                .chunks_exact(4)
                .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
                .collect();
            let n = want.len().min(pcm.len());
            let power: f64 = want[..n].iter().map(|&s| (s as f64).powi(2)).sum();
            let diff: f64 = want[..n]
                .iter()
                .zip(&pcm[..n])
                .map(|(&a, &b)| (a as f64 - b as f64).powi(2))
                .sum();
            let snr = 10.0 * (power.max(1e-12) / diff.max(1e-20)).log10();
            let off = want.len().abs_diff(pcm.len());
            if snr < 40.0 || off > 4096 * channels as usize {
                failures.push(format!(
                    "{name}: SNR {snr:.1} dB, {} vs {} samples",
                    pcm.len(),
                    want.len()
                ));
            }
            worst = worst.min(snr);
            compared += 1;
        }
        println!(
            "ADPCM {} xWMA {} decoded ({silent} silent), {compared} compared with FFmpeg, worst SNR {worst:.1} dB, {} failures",
            decoded[0],
            decoded[1],
            failures.len()
        );
        assert!(failures.is_empty(), "{failures:#?}");
        assert!(decoded[0] > 0);
        assert!(reference.is_none() || compared > 0, "no reference found");
    }
}
