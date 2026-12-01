use crate::models::PlaybackSnapshot;
use cpal::traits::{DeviceTrait, HostTrait, StreamTrait};
use cpal::{SampleFormat, Stream, StreamConfig};
use reqwest::Client;
use std::io::Cursor;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use symphonia::core::audio::SampleBuffer;
use symphonia::core::codecs::{CODEC_TYPE_AAC, CODEC_TYPE_NULL, DecoderOptions};
use symphonia::core::errors::Error as SymphoniaError;
use symphonia::core::formats::FormatOptions;
use symphonia::core::io::MediaSourceStream;
use symphonia::core::meta::MetadataOptions;
use symphonia::core::probe::Hint;

struct PcmBuffer {
    samples: Vec<f32>,
    cursor: usize,
    decode_finished: bool,
}

#[derive(Clone, Debug)]
struct MetaStatus {
    status: String,
    bitrate_kbps: u32,
    has_ads: bool,
    error: Option<String>,
}

pub struct AudioEngine {
    pcm: Arc<Mutex<PcmBuffer>>,
    meta: Arc<Mutex<MetaStatus>>,
    is_playing: Arc<AtomicBool>,
    track_ended: Arc<AtomicBool>,
    volume_bits: Arc<AtomicU32>,
    generation: Arc<AtomicU64>,
    duration_ms: Arc<AtomicU64>,
    output_sample_rate: u32,
    _stream: Option<Stream>,
}

// Safe because Stream is held for lifetime of static engine and never accessed concurrently across threads
unsafe impl Send for AudioEngine {}
unsafe impl Sync for AudioEngine {}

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
                meta: Arc::new(Mutex::new(MetaStatus {
                    status: "stopped".into(),
                    bitrate_kbps: 0,
                    has_ads: false,
                    error: None,
                })),
                is_playing,
                track_ended,
                volume_bits,
                generation,
                duration_ms,
                output_sample_rate: sample_rate,
                _stream: Some(stream),
            },
            Err(err) => Self {
                pcm,
                meta: Arc::new(Mutex::new(MetaStatus {
                    status: "error".into(),
                    bitrate_kbps: 0,
                    has_ads: false,
                    error: Some(err),
                })),
                is_playing,
                track_ended,
                volume_bits,
                generation,
                duration_ms,
                output_sample_rate: 48_000,
                _stream: None,
            },
        }
    }

    pub fn begin_loading(&self, duration_hint_secs: f64) -> u64 {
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
        if let Ok(mut m) = self.meta.lock() {
            m.status = "loading".into();
            m.error = None;
            m.bitrate_kbps = 0;
        }
        gen
    }

    pub fn set_error(&self, gen: u64, err: String) {
        if self.generation.load(Ordering::SeqCst) != gen {
            return;
        }
        self.is_playing.store(false, Ordering::SeqCst);
        if let Ok(mut m) = self.meta.lock() {
            m.status = "error".into();
            m.error = Some(err);
        }
    }

    pub fn load_stream_async(
        &self,
        rt: &tokio::runtime::Runtime,
        client: Client,
        url: String,
        user_agent: String,
        bitrate_kbps: u32,
        has_ads: bool,
        duration_hint: f64,
        gen: u64,
    ) {
        if self.generation.load(Ordering::SeqCst) != gen {
            return;
        }
        if duration_hint > 0.0 {
            self.duration_ms
                .store((duration_hint * 1000.0) as u64, Ordering::SeqCst);
        }
        if let Ok(mut m) = self.meta.lock() {
            m.bitrate_kbps = bitrate_kbps;
            m.has_ads = has_ads;
            m.error = None;
        }

        let pcm = self.pcm.clone();
        let meta = self.meta.clone();
        let is_playing = self.is_playing.clone();
        let generation = self.generation.clone();
        let duration_ms = self.duration_ms.clone();
        let target_rate = self.output_sample_rate;

        rt.spawn(async move {
            let res: Result<(), String> = async {
                let resp = client
                    .get(&url)
                    .header("User-Agent", &user_agent)
                    .send()
                    .await
                    .map_err(|e| format!("Error descargando audio: {e}"))?;

                if !resp.status().is_success() {
                    return Err(format!("El stream devolvió HTTP {}", resp.status()));
                }

                let bytes = resp
                    .bytes()
                    .await
                    .map_err(|e| format!("Error leyendo audio: {e}"))?;

                if generation.load(Ordering::SeqCst) != gen {
                    return Ok(());
                }

                let pcm_c = pcm.clone();
                let meta_c = meta.clone();
                let is_playing_c = is_playing.clone();
                let gen_c = generation.clone();
                let dur_c = duration_ms.clone();

                tokio::task::spawn_blocking(move || {
                    decode_mp4_audio_track(
                        bytes.to_vec(),
                        target_rate,
                        gen,
                        gen_c,
                        pcm_c,
                        meta_c,
                        is_playing_c,
                        dur_c,
                    )
                })
                .await
                .map_err(|e| format!("Error en hilo de decodificación: {e}"))??;

                Ok(())
            }
            .await;

            if let Err(err) = res {
                if generation.load(Ordering::SeqCst) == gen {
                    is_playing.store(false, Ordering::SeqCst);
                    if let Ok(mut m) = meta.lock() {
                        m.status = "error".into();
                        m.error = Some(err);
                    }
                }
            }
        });
    }

    pub fn play(&self) {
        self.is_playing.store(true, Ordering::SeqCst);
        if let Ok(mut m) = self.meta.lock() {
            if m.status == "paused" || m.status == "stopped" {
                m.status = "playing".into();
            }
        }
    }

    pub fn pause(&self) {
        self.is_playing.store(false, Ordering::SeqCst);
        if let Ok(mut m) = self.meta.lock() {
            if m.status == "playing" {
                m.status = "paused".into();
            }
        }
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
        if let Ok(mut m) = self.meta.lock() {
            m.status = "stopped".into();
            m.error = None;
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

    pub fn snapshot(&self) -> PlaybackSnapshot {
        let (pos, buf_dur) = self
            .pcm
            .lock()
            .map(|b| {
                let p = (b.cursor / 2) as f64 / self.output_sample_rate as f64;
                let d = if b.decode_finished && !b.samples.is_empty() {
                    (b.samples.len() / 2) as f64 / self.output_sample_rate as f64
                } else {
                    0.0
                };
                (p, d)
            })
            .unwrap_or((0.0, 0.0));

        let duration_secs = if buf_dur > 0.0 {
            buf_dur
        } else {
            self.duration_ms.load(Ordering::Relaxed) as f64 / 1000.0
        };

        let track_ended = self.track_ended.swap(false, Ordering::SeqCst);
        let m = self
            .meta
            .lock()
            .map(|g| g.clone())
            .unwrap_or(MetaStatus {
                status: "stopped".into(),
                bitrate_kbps: 0,
                has_ads: false,
                error: None,
            });

        PlaybackSnapshot {
            status: m.status,
            position_secs: pos,
            duration_secs,
            track_ended,
            bitrate_kbps: m.bitrate_kbps,
            has_ads: m.has_ads,
            error: m.error,
        }
    }
}

pub fn decode_mp4_to_pcm_test(data: Vec<u8>) -> Result<usize, String> {
    let cursor = Cursor::new(data);
    let mss = MediaSourceStream::new(Box::new(cursor), Default::default());
    let mut hint = Hint::new();
    hint.with_extension("mp4");

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| format!("probe err: {e}"))?;

    let mut format = probed.format;
    let track = find_audio_track(format.tracks())
        .ok_or("No audio track found in MP4")?;
    let track_id = track.id;
    let codec_params = track.codec_params.clone();

    let mut decoder = symphonia::default::get_codecs()
        .make(&codec_params, &DecoderOptions::default())
        .map_err(|e| format!("decoder err: {e}"))?;

    let mut decoded_samples = 0usize;
    let mut sb: Option<SampleBuffer<f32>> = None;
    for _ in 0..400 {
        let Ok(packet) = format.next_packet() else { break };
        if packet.track_id() != track_id {
            continue;
        }
        if let Ok(decoded) = decoder.decode(&packet) {
            let spec = *decoded.spec();
            let buf = sb.get_or_insert_with(|| SampleBuffer::<f32>::new(decoded.capacity() as u64, spec));
            buf.copy_interleaved_ref(decoded);
            decoded_samples += buf.samples().len();
        }
    }
    Ok(decoded_samples)
}

fn find_audio_track(
    tracks: &[symphonia::core::formats::Track],
) -> Option<&symphonia::core::formats::Track> {
    // Explicitly pick AAC audio track first (critical for MP4 containers that also contain an H.264 video track!)
    tracks
        .iter()
        .find(|t| t.codec_params.codec == CODEC_TYPE_AAC)
        .or_else(|| {
            tracks.iter().find(|t| {
                t.codec_params.codec != CODEC_TYPE_NULL && t.codec_params.channels.is_some()
            })
        })
        .or_else(|| tracks.iter().find(|t| t.codec_params.codec != CODEC_TYPE_NULL))
}

#[allow(clippy::too_many_arguments)]
fn decode_mp4_audio_track(
    data: Vec<u8>,
    target_rate: u32,
    gen: u64,
    generation: Arc<AtomicU64>,
    pcm: Arc<Mutex<PcmBuffer>>,
    meta: Arc<Mutex<MetaStatus>>,
    is_playing: Arc<AtomicBool>,
    duration_ms: Arc<AtomicU64>,
) -> Result<(), String> {
    let cursor = Cursor::new(data);
    let mss = MediaSourceStream::new(Box::new(cursor), Default::default());
    let mut hint = Hint::new();
    hint.with_extension("mp4");

    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            mss,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|e| format!("No se pudo leer el audio: {e}"))?;

    let mut format = probed.format;
    let track = find_audio_track(format.tracks())
        .ok_or("No se encontró pista de audio AAC en el stream")?;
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
            return Ok(());
        }

        let packet = match format.next_packet() {
            Ok(p) => p,
            Err(SymphoniaError::IoError(ref e))
                if e.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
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

        let sb = sample_buf
            .get_or_insert_with(|| SampleBuffer::<f32>::new(decoded.capacity() as u64, spec));
        sb.copy_interleaved_ref(decoded);
        let raw = sb.samples();

        let stereo = to_stereo(raw, channels);
        let resampled = resample_stereo(&stereo, src_rate, target_rate);
        total_stereo_frames += resampled.len() / 2;
        pending_batch.extend_from_slice(&resampled);

        if pending_batch.len() >= (target_rate as usize / 2) {
            if generation.load(Ordering::SeqCst) != gen {
                return Ok(());
            }
            if let Ok(mut buf) = pcm.lock() {
                buf.samples.extend_from_slice(&pending_batch);
            }
            pending_batch.clear();

            if !started_playback {
                started_playback = true;
                is_playing.store(true, Ordering::SeqCst);
                if let Ok(mut m) = meta.lock() {
                    m.status = "playing".into();
                }
            }
        }
    }

    if generation.load(Ordering::SeqCst) != gen {
        return Ok(());
    }

    if let Ok(mut buf) = pcm.lock() {
        if !pending_batch.is_empty() {
            buf.samples.extend_from_slice(&pending_batch);
        }
        buf.decode_finished = true;
    }

    if !started_playback && total_stereo_frames > 0 {
        is_playing.store(true, Ordering::SeqCst);
        if let Ok(mut m) = meta.lock() {
            m.status = "playing".into();
        }
    }

    let final_secs = total_stereo_frames as f64 / target_rate as f64;
    if final_secs > 0.0 {
        duration_ms.store((final_secs * 1000.0) as u64, Ordering::Relaxed);
    }
    Ok(())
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
        eprintln!("WASAPI error: {err}");
    };

    let stream = match sample_format {
        SampleFormat::F32 => device
            .build_output_stream(
                &config,
                move |data: &mut [f32], _| {
                    fill_output_f32(
                        data,
                        out_channels,
                        &pcm,
                        &is_playing,
                        &track_ended,
                        &volume_bits,
                    );
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("Error stream F32: {e}"))?,
        SampleFormat::I16 => device
            .build_output_stream(
                &config,
                move |data: &mut [i16], _| {
                    let mut tmp = vec![0.0f32; data.len()];
                    fill_output_f32(
                        &mut tmp,
                        out_channels,
                        &pcm,
                        &is_playing,
                        &track_ended,
                        &volume_bits,
                    );
                    for (dst, &s) in data.iter_mut().zip(tmp.iter()) {
                        *dst = (s.clamp(-1.0, 1.0) * i16::MAX as f32) as i16;
                    }
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("Error stream I16: {e}"))?,
        SampleFormat::U16 => device
            .build_output_stream(
                &config,
                move |data: &mut [u16], _| {
                    let mut tmp = vec![0.0f32; data.len()];
                    fill_output_f32(
                        &mut tmp,
                        out_channels,
                        &pcm,
                        &is_playing,
                        &track_ended,
                        &volume_bits,
                    );
                    for (dst, &s) in data.iter_mut().zip(tmp.iter()) {
                        *dst = (((s.clamp(-1.0, 1.0) + 1.0) * 0.5) * u16::MAX as f32) as u16;
                    }
                },
                err_fn,
                None,
            )
            .map_err(|e| format!("Error stream U16: {e}"))?,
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
