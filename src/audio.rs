use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{SampleFormat, Stream, StreamConfig};
use reqwest::Client;
use std::io::Cursor;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::DecoderOptions;
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::FormatOptions;
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;

struct PcmBuffer {
    /// Interleaved stereo f32 samples resampled to the WASAPI device sample rate.
    samples: Vec<f32>,
    /// Current sample index (always even, stereo interleaved).
    cursor: usize,
    decode_finished: bool,
}

pub struct AudioEngine {
    pcm: Arc<Mutex<PcmBuffer>>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    generation: Arc<AtomicU64>,
    duration_ms: Arc<AtomicU64>,
    output_sample_rate: u32,
    _stream: Option<Stream>,
    init_error: Option<String>,
}

impl AudioEngine {
    pub fn new() -> Self {
        let pcm = Arc::new(Mutex::new(PcmBuffer {
            samples: Vec::new(),
            cursor: 0,
            decode_finished: false,
        }));
        let is_playing = Arc::new(AtomicBool::new(false));
        let track_ended = Arc::new(AtomicBool::new(false));
        let volume_bits = Arc::new(AtomicU32::new(0.85_f32.to_bits()));
        let generation = Arc::new(AtomicU64::new(0));
        let duration_ms = Arc::new(AtomicU64::new(0));

        match init_cpal_stream(
            pcm.clone(),
            is_playing.clone(),
            track_ended.clone(),
            volume_bits.clone(),
        ) {
            Ok((stream, sample_rate)) => Self {
                pcm,
                is_playing,
                track_ended,
                volume_bits,
                generation,
                duration_ms,
                output_sample_rate: sample_rate,
                _stream: Some(stream),
                init_error: None,
            },
            Err(err) => Self {
                pcm,
                is_playing,
                track_ended,
                volume_bits,
                generation,
                duration_ms,
                output_sample_rate: 48_000,
                _stream: None,
                init_error: Some(err),
            },
        }
    }

    pub fn init_error(&self) -> Option<&str> {
        self.init_error.as_deref()
    }

    pub fn start_loading(&self, duration_hint_secs: f64) -> u64 {
        let gen = self.generation.fetch_add(1, Ordering::SeqCst) + 1;
        self.is_playing.store(false, Ordering::SeqCst);
        self.track_ended.store(false, Ordering::SeqCst);
        self.duration_ms
            .store((duration_hint_secs.max(0.0) * 1000.0) as u64, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.samples.clear();
            buf.cursor = 0;
            buf.decode_finished = false;
        }
        gen
    }

    /// Downloads and decodes an M4A/AAC stream into the live playback buffer.
    pub fn spawn_stream_load(
        &self,
        client: Client,
        url: String,
        user_agent: String,
        gen: u64,
    ) -> tokio::task::JoinHandle<Result<f64, String>> {
        let pcm = self.pcm.clone();
        let is_playing = self.is_playing.clone();
        let generation = self.generation.clone();
        let duration_ms = self.duration_ms.clone();
        let target_rate = self.output_sample_rate;

        tokio::spawn(async move {
            let resp = client
                .get(&url)
                .header("User-Agent", &user_agent)
                .send()
                .await
                .map_err(|e| format!("Error descargando audio: {e}"))?;

            if !resp.status().is_success() {
                return Err(format!("El stream de audio devolvió HTTP {}", resp.status()));
            }

            let bytes = resp
                .bytes()
                .await
                .map_err(|e| format!("Error recibiendo stream de audio: {e}"))?;

            if generation.load(Ordering::SeqCst) != gen {
                return Ok(0.0);
            }

            // Decode on a blocking thread so the UI & async runtime stay 100% smooth
            let decode_res = tokio::task::spawn_blocking(move || {
                decode_m4a_progressive(
                    bytes.to_vec(),
                    target_rate,
                    gen,
                    generation,
                    pcm,
                    is_playing,
                    duration_ms,
                )
            })
            .await
            .map_err(|e| format!("Error en hilo de decodificación: {e}"))??;

            Ok(decode_res)
        })
    }

    pub fn play(&self) {
        self.is_playing.store(true, Ordering::SeqCst);
    }

    pub fn pause(&self) {
        self.is_playing.store(false, Ordering::SeqCst);
    }

    pub fn stop(&self) {
        self.generation.fetch_add(1, Ordering::SeqCst);
        self.is_playing.store(false, Ordering::SeqCst);
        self.track_ended.store(false, Ordering::SeqCst);
        if let Ok(mut buf) = self.pcm.lock() {
            buf.samples.clear();
            buf.cursor = 0;
            buf.decode_finished = false;
        }
    }

    pub fn set_volume(&self, volume: f32) {
        self.volume_bits
            .store(volume.clamp(0.0, 1.0).to_bits(), Ordering::Relaxed);
    }

    pub fn seek(&self, seconds: f64) {
        let target_frame = (seconds.max(0.0) * self.output_sample_rate as f64) as usize;
        let target_sample = target_frame * 2;
        if let Ok(mut buf) = self.pcm.lock() {
            let max_even = (buf.samples.len() / 2) * 2;
            buf.cursor = target_sample.min(max_even);
        }
        self.track_ended.store(false, Ordering::SeqCst);
    }

    pub fn position_secs(&self) -> f64 {
        let cursor = self.pcm.lock().map(|b| b.cursor).unwrap_or(0);
        (cursor / 2) as f64 / self.output_sample_rate as f64
    }

    pub fn duration_secs(&self) -> f64 {
        let from_buf = self
            .pcm
            .lock()
            .map(|b| {
                if b.decode_finished && !b.samples.is_empty() {
                    (b.samples.len() / 2) as f64 / self.output_sample_rate as f64
                } else {
                    0.0
                }
            })
            .unwrap_or(0.0);
        if from_buf > 0.0 {
            from_buf
        } else {
            self.duration_ms.load(Ordering::Relaxed) as f64 / 1000.0
        }
    }

    pub fn take_track_ended(&self) -> bool {
        self.track_ended.swap(false, Ordering::SeqCst)
    }
}

fn decode_m4a_progressive(
    data: Vec<u8>,
    target_rate: u32,
    gen: u64,
    generation: Arc<AtomicU64>,
    pcm: Arc<Mutex<PcmBuffer>>,
    is_playing: Arc<AtomicBool>,
    duration_ms: Arc<AtomicU64>,
) -> Result<f64, String> {
    let cursor = Cursor::new(data);
    let mss = MediaSourceStream::new(Box::new(cursor), Default::default());
    let mut hint = Hint::new();
    hint.with_extension("m4a");

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| format!("No se pudo leer el contenedor de audio: {e}"))?;

    let mut format = probed.format;
    let track = format
        .default_track()
        .ok_or("El stream no contiene una pista de audio")?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    if let (Some(n_frames), Some(sr)) = (codec_params.n_frames, codec_params.sample_rate) {
        if sr > 0 {
            let secs = n_frames as f64 / sr as f64;
            duration_ms.store((secs * 1000.0) as u64, Ordering::Relaxed);
        }
    }

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| format!("Error creando decodificador AAC: {e}"))?;

    let mut started_playback = false;
    let mut sample_buf: Option<SampleBuffer<f32>> = None;
    let mut pending_batch: Vec<f32> = Vec::with_capacity(target_rate as usize);
    let mut total_stereo_frames: usize = 0;

    loop {
        if generation.load(Ordering::SeqCst) != gen {
            return Ok(0.0);
        }

        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref e))
                if e.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(SymphoniaError::ResetRequired) => break,
            Err(_) => break,
        };

        if packet.track_id() != track_id {
            continue;
        }

        let decoded = match decoder.decode(&packet) {
            Ok(d) => d,
            Err(SymphoniaError::DecodeError(_)) => continue,
            Err(_) => break,
        };

        let spec = *decoded.spec();
        let src_rate = spec.rate;
        let channels = spec.channels.count().max(1);

        let sb = sample_buf.get_or_insert_with(|| {
            SampleBuffer::<f32>::new(decoded.capacity() as u64, spec)
        });
        sb.copy_interleaved_ref(decoded);
        let raw = sb.samples();

        // Convert to stereo interleaved
        let stereo = to_stereo(raw, channels);
        // Resample to WASAPI output sample rate if needed
        let resampled = resample_stereo(&stereo, src_rate, target_rate);
        total_stereo_frames += resampled.len() / 2;
        pending_batch.extend_from_slice(&resampled);

        // Flush chunks progressively (~0.25s per flush) so playback begins instantly
        if pending_batch.len() >= (target_rate as usize / 2) {
            if generation.load(Ordering::SeqCst) != gen {
                return Ok(0.0);
            }
            if let Ok(mut buf) = pcm.lock() {
                buf.samples.extend_from_slice(&pending_batch);
            }
            pending_batch.clear();

            if !started_playback {
                started_playback = true;
                is_playing.store(true, Ordering::SeqCst);
            }
        }
    }

    if generation.load(Ordering::SeqCst) != gen {
        return Ok(0.0);
    }

    if let Ok(mut buf) = pcm.lock() {
        if !pending_batch.is_empty() {
            buf.samples.extend_from_slice(&pending_batch);
        }
        buf.decode_finished = true;
    }

    if !started_playback && total_stereo_frames > 0 {
        is_playing.store(true, Ordering::SeqCst);
    }

    let final_secs = total_stereo_frames as f64 / target_rate as f64;
    if final_secs > 0.0 {
        duration_ms.store((final_secs * 1000.0) as u64, Ordering::Relaxed);
    }
    Ok(final_secs)
}

fn to_stereo(raw: &[f32], channels: usize) -> Vec<f32> {
    if channels == 2 {
        return raw.to_vec();
    }
    let frames = raw.len() / channels;
    let mut out = Vec::with_capacity(frames * 2);
    for f in 0..frames {
        let base = f * channels;
        let l = raw[base];
        let r = if channels >= 2 { raw[base + 1] } else { l };
        out.push(l);
        out.push(r);
    }
    out
}

fn resample_stereo(input: &[f32], src_rate: u32, dst_rate: u32) -> Vec<f32> {
    if src_rate == dst_rate || input.len() < 4 {
        return input.to_vec();
    }
    let src_frames = input.len() / 2;
    let ratio = src_rate as f64 / dst_rate as f64;
    let dst_frames = ((src_frames as f64) / ratio).round() as usize;
    let mut out = Vec::with_capacity(dst_frames * 2);

    for i in 0..dst_frames {
        let pos = i as f64 * ratio;
        let idx = (pos as usize).min(src_frames.saturating_sub(1));
        let next = (idx + 1).min(src_frames.saturating_sub(1));
        let frac = (pos - idx as f64) as f32;

        let l0 = input[idx * 2];
        let r0 = input[idx * 2 + 1];
        let l1 = input[next * 2];
        let r1 = input[next * 2 + 1];

        out.push(l0 + (l1 - l0) * frac);
        out.push(r0 + (r1 - r0) * frac);
    }
    out
}

fn init_cpal_stream(
    pcm: Arc<Mutex<PcmBuffer>>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
) -> Result<(Stream, u32), String> {
    let host = cpal::default_host();
    let device = host
        .default_output_device()
        .ok_or("No se encontró un dispositivo de salida de audio")?;
    let default_cfg = device
        .default_output_config()
        .map_err(|e| format!("Error obteniendo configuración de audio: {e}"))?;

    let sample_rate = default_cfg.sample_rate().0;
    let out_channels = default_cfg.channels() as usize;
    let sample_format = default_cfg.sample_format();
    let config: StreamConfig = default_cfg.into();

    let err_fn = |err| {
        eprintln!("Error en stream de audio WASAPI: {err}");
    };

    let stream = match sample_format {
        SampleFormat::F32 => device
            .build_output_stream(
                &config,
                move |data: &mut [f32], _| {
                    fill_output_f32(data, out_channels, &pcm, &is_playing, &track_ended, &volume_bits);
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("Error abriendo stream F32: {e}"))?,
        SampleFormat::I16 => device
            .build_output_stream(
                &config,
                move |data: &mut [i16], _| {
                    let mut tmp = vec![0.0f32; data.len()];
                    fill_output_f32(&mut tmp, out_channels, &pcm, &is_playing, &track_ended, &volume_bits);
                    for (dst, &s) in data.iter_mut().zip(tmp.iter()) {
                        *dst = (s.clamp(-1.0, 1.0) * i16::MAX as f32) as i16;
                    }
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("Error abriendo stream I16: {e}"))?,
        SampleFormat::U16 => device
            .build_output_stream(
                &config,
                move |data: &mut [u16], _| {
                    let mut tmp = vec![0.0f32; data.len()];
                    fill_output_f32(&mut tmp, out_channels, &pcm, &is_playing, &track_ended, &volume_bits);
                    for (dst, &s) in data.iter_mut().zip(tmp.iter()) {
                        *dst = (((s.clamp(-1.0, 1.0) + 1.0) * 0.5) * u16::MAX as f32) as u16;
                    }
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("Error abriendo stream U16: {e}"))?,
        other => return Err(format!("Formato de audio no soportado: {other:?}")),
    };

    stream
        .play()
        .map_err(|e| format!("Error iniciando salida de audio: {e}"))?;

    Ok((stream, sample_rate))
}

fn fill_output_f32(
    data: &mut [f32],
    out_channels: usize,
    pcm: &Arc<Mutex<PcmBuffer>>,
    is_playing: &Arc<AtomicBool>,
    track_ended: &Arc<AtomicBool>,
    volume_bits: &Arc<AtomicU32>,
) {
    if !is_playing.load(Ordering::Relaxed) {
        data.fill(0.0);
        return;
    }

    let raw_vol = f32::from_bits(volume_bits.load(Ordering::Relaxed));
    // Smooth perceptual gain curve
    let gain = raw_vol * raw_vol;

    let Ok(mut buf) = pcm.try_lock() else {
        data.fill(0.0);
        return;
    };

    let out_frames = data.len() / out_channels.max(1);
    for frame in 0..out_frames {
        let base = frame * out_channels;
        if buf.cursor + 1 < buf.samples.len() {
            let l = buf.samples[buf.cursor] * gain;
            let r = buf.samples[buf.cursor + 1] * gain;
            buf.cursor += 2;

            if out_channels == 1 {
                data[base] = (l + r) * 0.5;
            } else {
                data[base] = l;
                data[base + 1] = r;
                for ch in 2..out_channels {
                    data[base + ch] = 0.0;
                }
            }
        } else {
            for ch in 0..out_channels {
                data[base + ch] = 0.0;
            }
            if buf.decode_finished && !buf.samples.is_empty() {
                is_playing.store(false, Ordering::SeqCst);
                track_ended.store(true, Ordering::SeqCst);
            }
        }
    }
}
