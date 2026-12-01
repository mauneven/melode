pub mod audio;
pub mod auth;
pub mod innertube;
pub mod lyrics;
pub mod models;
pub mod win11;

use crate::audio::AudioEngine;
use crate::models::{AccountSession, LyricsState, PublicAccountInfo, SearchFilter};
use reqwest::Client;
use serde::Serialize;
use std::ffi::{CStr, CString, c_char};
use std::sync::{Mutex, OnceLock};
use std::time::Duration;
use tokio::runtime::Runtime;

struct CoreContext {
    rt: Runtime,
    client: Client,
    audio: AudioEngine,
    session: Mutex<Option<AccountSession>>,
}

static CORE: OnceLock<CoreContext> = OnceLock::new();

fn ctx() -> &'static CoreContext {
    CORE.get_or_init(|| {
        let rt = Runtime::new().expect("Failed to create Tokio runtime");
        let client = Client::builder()
            .timeout(Duration::from_secs(25))
            .build()
            .unwrap_or_else(|_| Client::new());
        let audio = AudioEngine::new();
        let saved = auth::load_saved_session();
        CoreContext {
            rt,
            client,
            audio,
            session: Mutex::new(saved),
        }
    })
}

fn current_session() -> Option<AccountSession> {
    ctx().session.lock().ok().and_then(|g| g.clone())
}

#[derive(Serialize)]
struct FfiEnvelope<T: Serialize> {
    ok: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    data: Option<T>,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<String>,
}

fn to_c_json<T: Serialize>(res: Result<T, String>) -> *mut c_char {
    let env = match res {
        Ok(d) => FfiEnvelope {
            ok: true,
            data: Some(d),
            error: None,
        },
        Err(e) => FfiEnvelope {
            ok: false,
            data: None,
            error: Some(e),
        },
    };
    let s = serde_json::to_string(&env).unwrap_or_else(|_| r#"{"ok":false,"error":"serialize"}"#.into());
    CString::new(s)
        .unwrap_or_else(|_| CString::new(r#"{"ok":false,"error":"nul"}"#).unwrap())
        .into_raw()
}

unsafe fn from_c_str(ptr: *const c_char) -> String {
    if ptr.is_null() {
        return String::new();
    }
    CStr::from_ptr(ptr).to_string_lossy().into_owned()
}

#[no_mangle]
pub extern "C" fn melos_init() {
    let _ = ctx();
}

#[no_mangle]
pub unsafe extern "C" fn melos_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = CString::from_raw(ptr);
    }
}

#[no_mangle]
pub unsafe extern "C" fn melos_search(
    query: *const c_char,
    filter: *const c_char,
) -> *mut c_char {
    let q = from_c_str(query);
    let f = SearchFilter::from_str(&from_c_str(filter));
    let c = ctx();
    let sess = current_session();
    let res = c.rt.block_on(innertube::search(&c.client, &q, f, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub extern "C" fn melos_get_home() -> *mut c_char {
    let c = ctx();
    let sess = current_session();
    let res = c.rt.block_on(innertube::get_home(&c.client, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub extern "C" fn melos_get_explore() -> *mut c_char {
    let c = ctx();
    let sess = current_session();
    let res = c.rt.block_on(innertube::get_explore(&c.client, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub unsafe extern "C" fn melos_browse(
    browse_id: *const c_char,
    params: *const c_char,
) -> *mut c_char {
    let bid = from_c_str(browse_id);
    let p = from_c_str(params);
    let p_opt = if p.is_empty() { None } else { Some(p.as_str()) };
    let c = ctx();
    let sess = current_session();
    let res = c
        .rt
        .block_on(innertube::browse_shelves(&c.client, &bid, p_opt, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub extern "C" fn melos_get_library() -> *mut c_char {
    let c = ctx();
    let sess = current_session();
    let res = c.rt.block_on(innertube::get_library(&c.client, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub unsafe extern "C" fn melos_play(
    video_id: *const c_char,
    duration_hint: f64,
) -> *mut c_char {
    let vid = from_c_str(video_id);
    let c = ctx();
    let gen = c.audio.begin_loading(duration_hint);
    let sess = current_session();

    let stream_res = c
        .rt
        .block_on(innertube::get_audio_stream(&c.client, &vid, sess.as_ref()));

    match stream_res {
        Ok(stream) => {
            c.audio.load_stream_async(
                &c.rt,
                c.client.clone(),
                stream.url.clone(),
                stream.user_agent.clone(),
                stream.bitrate_kbps,
                stream.has_ads,
                if stream.duration_secs > 0.0 {
                    stream.duration_secs
                } else {
                    duration_hint
                },
                gen,
            );
            to_c_json(Ok(stream))
        }
        Err(e) => {
            c.audio.set_error(gen, e.clone());
            to_c_json::<models::AudioStreamInfo>(Err(e))
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn melos_get_up_next(video_id: *const c_char) -> *mut c_char {
    let vid = from_c_str(video_id);
    let c = ctx();
    let sess = current_session();
    let res = c
        .rt
        .block_on(innertube::get_up_next(&c.client, &vid, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub unsafe extern "C" fn melos_get_lyrics(
    video_id: *const c_char,
    title: *const c_char,
    artist: *const c_char,
    duration_secs: f64,
) -> *mut c_char {
    let vid = from_c_str(video_id);
    let t = from_c_str(title);
    let a = from_c_str(artist);
    let c = ctx();
    let sess = current_session();

    let lrc = c.rt.block_on(async {
        let res = lyrics::fetch_synced_lyrics(&c.client, &t, &a, duration_secs).await;
        if matches!(res, LyricsState::NotFound) {
            innertube::get_ytm_lyrics_fallback(&c.client, &vid, sess.as_ref()).await
        } else {
            res
        }
    });
    to_c_json(Ok(lrc))
}

#[no_mangle]
pub extern "C" fn melos_playback_state() -> *mut c_char {
    let snap = ctx().audio.snapshot();
    to_c_json(Ok(snap))
}

#[no_mangle]
pub extern "C" fn melos_pause() {
    ctx().audio.pause();
}

#[no_mangle]
pub extern "C" fn melos_resume() {
    ctx().audio.play();
}

#[no_mangle]
pub extern "C" fn melos_stop() {
    ctx().audio.stop();
}

#[no_mangle]
pub extern "C" fn melos_seek(seconds: f64) {
    ctx().audio.seek(seconds);
}

#[no_mangle]
pub extern "C" fn melos_set_volume(volume: f32) {
    ctx().audio.set_volume(volume);
}

#[no_mangle]
pub extern "C" fn melos_get_account() -> *mut c_char {
    let sess = current_session();
    let info = PublicAccountInfo::from(sess.as_ref());
    to_c_json(Ok(info))
}

#[no_mangle]
pub unsafe extern "C" fn melos_sign_in_cookies(cookie_header: *const c_char) -> *mut c_char {
    let raw = from_c_str(cookie_header);
    let parsed = auth::parse_cookie_header(&raw);
    let (cookie, sapisid) = match parsed {
        Ok(p) => p,
        Err(e) => return to_c_json::<PublicAccountInfo>(Err(e)),
    };

    let c = ctx();
    match c
        .rt
        .block_on(innertube::verify_account(&c.client, cookie, sapisid))
    {
        Ok(session) => {
            if let Err(e) = auth::save_session(&session) {
                return to_c_json::<PublicAccountInfo>(Err(e));
            }
            let info = PublicAccountInfo::from(Some(&session));
            if let Ok(mut guard) = c.session.lock() {
                *guard = Some(session);
            }
            to_c_json(Ok(info))
        }
        Err(e) => to_c_json::<PublicAccountInfo>(Err(e)),
    }
}

#[no_mangle]
pub extern "C" fn melos_sign_out() {
    auth::clear_saved_session();
    if let Ok(mut guard) = ctx().session.lock() {
        *guard = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn live_end_to_end_audio_decode_no_403() {
        let rt = Runtime::new().unwrap();
        let client = Client::builder().timeout(Duration::from_secs(20)).build().unwrap();
        rt.block_on(async {
            // 1. Resolve audio stream for Daft Punk - Instant Crush
            let stream = innertube::get_audio_stream(&client, "khnokW3Mw24", None)
                .await
                .expect("stream resolution failed");
            // 2. Download full MP4 stream (must NOT be 403!)
            let resp = client
                .get(&stream.url)
                .header("User-Agent", &stream.user_agent)
                .send()
                .await
                .expect("HTTP request failed");
            assert!(
                resp.status().is_success(),
                "Expected 200 OK, got {}",
                resp.status()
            );
            let bytes = resp.bytes().await.expect("bytes read failed");
            assert!(bytes.len() > 1_000_000, "Downloaded file too small: {}", bytes.len());
            // 3. Decode AAC audio track with Symphonia
            let pcm_samples = audio::decode_mp4_to_pcm_test(bytes.to_vec())
                .expect("Symphonia AAC decode failed");
            assert!(pcm_samples > 100_000, "Decoded too few PCM samples: {pcm_samples}");
            println!("LIVE E2E OK: downloaded {} bytes, decoded {} PCM samples!", bytes.len(), pcm_samples);
        });
    }

    #[test]
    fn live_home_and_explore_parse() {
        let rt = Runtime::new().unwrap();
        let client = Client::builder().timeout(Duration::from_secs(20)).build().unwrap();
        rt.block_on(async {
            let home = innertube::get_home(&client, None).await.expect("home failed");
            assert!(!home.is_empty(), "Home shelves empty");
            let explore = innertube::get_explore(&client, None).await.expect("explore failed");
            assert!(!explore.moods.is_empty() || !explore.shelves.is_empty(), "Explore empty");
            println!(
                "HOME shelves={} | EXPLORE moods={} shelves={}",
                home.len(),
                explore.moods.len(),
                explore.shelves.len()
            );
        });
    }
}
