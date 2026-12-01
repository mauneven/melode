pub mod audio;
pub mod auth;
pub mod innertube;
pub mod lyrics;
pub mod models;
pub mod win11;

use crate::audio::AudioEngine;
use crate::models::{
    AccountSession, AppSettings, AudioStreamInfo, LyricsState, PublicAccountInfo, SearchFilter,
};
use directories::ProjectDirs;
use reqwest::Client;
use serde::Serialize;
use std::ffi::{CStr, CString, c_char};
use std::fs;
use std::path::PathBuf;
use std::sync::{Mutex, OnceLock};
use std::time::Duration;
use tokio::runtime::Runtime;

struct CoreContext {
    rt: Runtime,
    client: Client,
    audio: AudioEngine,
    session: Mutex<Option<AccountSession>>,
    settings: Mutex<AppSettings>,
}

static CORE: OnceLock<CoreContext> = OnceLock::new();

fn settings_file_path() -> Option<PathBuf> {
    ProjectDirs::from("com", "melos", "Melos")
        .map(|dirs| dirs.data_local_dir().join("settings.json"))
}

fn load_settings() -> AppSettings {
    settings_file_path()
        .and_then(|p| fs::read_to_string(p).ok())
        .and_then(|s| serde_json::from_str::<AppSettings>(&s).ok())
        .unwrap_or_default()
}

fn save_settings(settings: &AppSettings) {
    if let Some(path) = settings_file_path() {
        if let Some(parent) = path.parent() {
            let _ = fs::create_dir_all(parent);
        }
        if let Ok(json) = serde_json::to_string_pretty(settings) {
            let _ = fs::write(path, json);
        }
    }
}

fn ctx() -> &'static CoreContext {
    CORE.get_or_init(|| {
        let rt = Runtime::new().expect("Failed to create Tokio runtime");
        let client = Client::builder()
            .timeout(Duration::from_secs(25))
            .build()
            .unwrap_or_else(|_| Client::new());
        let audio = AudioEngine::new();
        let saved = auth::load_saved_session();
        let settings = load_settings();
        CoreContext {
            rt,
            client,
            audio,
            session: Mutex::new(saved),
            settings: Mutex::new(settings),
        }
    })
}

fn current_session() -> Option<AccountSession> {
    ctx().session.lock().ok().and_then(|g| g.clone())
}

fn current_settings() -> AppSettings {
    ctx()
        .settings
        .lock()
        .map(|g| g.clone())
        .unwrap_or_default()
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
    let s = serde_json::to_string(&env)
        .unwrap_or_else(|_| r#"{"ok":false,"error":"serialize"}"#.into());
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
pub extern "C" fn melos_get_settings() -> *mut c_char {
    to_c_json(Ok(current_settings()))
}

#[no_mangle]
pub unsafe extern "C" fn melos_set_settings(json_ptr: *const c_char) -> *mut c_char {
    let raw = from_c_str(json_ptr);
    match serde_json::from_str::<AppSettings>(&raw) {
        Ok(s) => {
            save_settings(&s);
            if let Ok(mut guard) = ctx().settings.lock() {
                *guard = s.clone();
            }
            to_c_json(Ok(s))
        }
        Err(e) => to_c_json::<AppSettings>(Err(format!("Configuración inválida: {e}"))),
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
    let settings = current_settings();
    let res = c.rt.block_on(innertube::search(
        &c.client,
        &q,
        f,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res)
}

#[no_mangle]
pub extern "C" fn melos_get_home() -> *mut c_char {
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c
        .rt
        .block_on(innertube::get_home(&c.client, &settings.language, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub extern "C" fn melos_get_explore() -> *mut c_char {
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c
        .rt
        .block_on(innertube::get_explore(&c.client, &settings.language, sess.as_ref()));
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
    let settings = current_settings();
    let res = c.rt.block_on(innertube::browse_shelves(
        &c.client,
        &bid,
        p_opt,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res)
}

#[no_mangle]
pub extern "C" fn melos_get_library() -> *mut c_char {
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c
        .rt
        .block_on(innertube::get_library(&c.client, &settings.language, sess.as_ref()));
    to_c_json(res)
}

#[no_mangle]
pub unsafe extern "C" fn melos_get_collection(browse_id: *const c_char) -> *mut c_char {
    let bid = from_c_str(browse_id);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::get_collection(
        &c.client,
        &bid,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res)
}

#[no_mangle]
pub unsafe extern "C" fn melos_create_playlist(
    title: *const c_char,
    description: *const c_char,
    privacy: *const c_char,
) -> *mut c_char {
    let t = from_c_str(title);
    let d = from_c_str(description);
    let p = from_c_str(privacy);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::create_playlist(
        &c.client,
        &t,
        &d,
        &p,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res)
}

#[no_mangle]
pub unsafe extern "C" fn melos_add_to_playlist(
    playlist_id: *const c_char,
    video_id: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let vid = from_c_str(video_id);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::add_to_playlist(
        &c.client,
        &pid,
        &vid,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res.map(|_| true))
}

#[no_mangle]
pub unsafe extern "C" fn melos_remove_from_playlist(
    playlist_id: *const c_char,
    video_id: *const c_char,
    set_video_id: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let vid = from_c_str(video_id);
    let svid = from_c_str(set_video_id);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::remove_from_playlist(
        &c.client,
        &pid,
        &vid,
        &svid,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res.map(|_| true))
}

#[no_mangle]
pub unsafe extern "C" fn melos_edit_playlist(
    playlist_id: *const c_char,
    title: *const c_char,
    description: *const c_char,
) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let t = from_c_str(title);
    let d = from_c_str(description);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::edit_playlist_metadata(
        &c.client,
        &pid,
        &t,
        &d,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res.map(|_| true))
}

#[no_mangle]
pub unsafe extern "C" fn melos_delete_playlist(playlist_id: *const c_char) -> *mut c_char {
    let pid = from_c_str(playlist_id);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::delete_playlist(
        &c.client,
        &pid,
        &settings.language,
        sess.as_ref(),
    ));
    to_c_json(res.map(|_| true))
}

#[no_mangle]
pub unsafe extern "C" fn melos_play(video_id: *const c_char, duration_hint: f64) -> *mut c_char {
    let vid = from_c_str(video_id);
    let c = ctx();
    let gen = c.audio.begin_loading(duration_hint);
    let sess = current_session();
    let settings = current_settings();

    let cands_res = c.rt.block_on(innertube::get_audio_candidates(
        &c.client,
        &vid,
        &settings.audio_quality,
        sess.as_ref(),
    ));

    match cands_res {
        Ok(cands) => {
            let first = &cands[0];
            let info = AudioStreamInfo {
                bitrate_kbps: first.bitrate_kbps,
                itag: first.itag,
                duration_secs: if first.duration_secs > 0.0 {
                    first.duration_secs
                } else {
                    duration_hint
                },
            };
            c.audio
                .load_candidates_async(&c.rt, c.client.clone(), cands, gen);
            to_c_json(Ok(info))
        }
        Err(e) => {
            c.audio.set_error(gen, e.clone());
            to_c_json::<AudioStreamInfo>(Err(e))
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn melos_get_up_next(video_id: *const c_char) -> *mut c_char {
    let vid = from_c_str(video_id);
    let c = ctx();
    let sess = current_session();
    let settings = current_settings();
    let res = c.rt.block_on(innertube::get_up_next(
        &c.client,
        &vid,
        &settings.language,
        sess.as_ref(),
    ));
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
    let settings = current_settings();

    let lrc = c.rt.block_on(async {
        let res = lyrics::fetch_synced_lyrics(&c.client, &t, &a, duration_secs).await;
        if matches!(res, LyricsState::NotFound) {
            innertube::get_ytm_lyrics_fallback(&c.client, &vid, &settings.language, sess.as_ref())
                .await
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

#[no_mangle]
pub extern "C" fn melos_get_session_cookies() -> *mut c_char {
    let cookie = current_session().map(|s| s.cookie).unwrap_or_default();
    to_c_json(Ok(cookie))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{AppSettings, LyricsState, SearchFilter, parse_duration_text};

    #[test]
    fn unit_duration_and_settings_defaults() {
        assert_eq!(parse_duration_text("3:45"), 225.0);
        assert_eq!(parse_duration_text("1:02:03"), 3723.0);
        assert_eq!(parse_duration_text("invalid"), 0.0);

        let def = AppSettings::default();
        assert_eq!(def.language, "es");
        assert_eq!(def.audio_quality, "max");
        assert_eq!(def.sidebar_width, 392.0);

        // Old settings.json without sidebar_width deserializes cleanly with default 392.0
        let legacy: AppSettings =
            serde_json::from_str(r#"{"language":"en","audio_quality":"high"}"#).unwrap();
        assert_eq!(legacy.language, "en");
        assert_eq!(legacy.audio_quality, "high");
        assert_eq!(legacy.sidebar_width, 392.0);
    }

    #[test]
    fn unit_auth_cookie_and_sapisidhash() {
        let (cookie, sapisid) = auth::parse_cookie_header(
            "SID=abc; __Secure-3PAPISID=tok123/xyz; PREF=f6=40000000",
        )
        .unwrap();
        assert!(cookie.contains("SID=abc"));
        assert_eq!(sapisid, "tok123/xyz");

        let hash = auth::compute_sapisidhash(&sapisid);
        assert!(hash.starts_with("SAPISIDHASH "));
        assert_eq!(hash.split('_').count(), 2);

        assert!(auth::parse_cookie_header("SID=only_no_sapisid").is_err());
    }

    #[test]
    fn unit_lrc_synced_lyrics_parsing() {
        let raw = "[00:10.50] First line\n[00:25.00][01:02.25] Chorus\n[00:40.00] Second verse";
        let lines = lyrics::parse_lrc(raw);
        assert_eq!(lines.len(), 4);
        assert_eq!(lines[0].text, "First line");
        assert_eq!(lines[1].text, "Chorus");
        assert_eq!(lines[2].text, "Second verse");
        assert_eq!(lines[3].text, "Chorus");
        assert!((lines[3].time_secs - 62.25).abs() < 0.01);

        // Unicode safety: Turkish İ expands byte length in to_lowercase() — must NEVER panic!
        assert_eq!(lyrics::clean_track_title("İstanbul (Official Video)"), "İstanbul");
        assert_eq!(lyrics::clean_track_title("Canción (feat. Invitado)"), "Canción");
    }

    #[test]
    fn unit_playlist_ownership_strict() {
        // Owned playlist with editor/delete endpoints -> editable ONLY when signed in
        assert!(innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "PL123", true));
        assert!(innertube::is_collection_editable(r#"{"deletePlaylistEndpoint":{}}"#, "PL123", true));
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "PL123", false));

        // Other users' public playlists (even with playlistSetVideoId) -> NOT editable!
        assert!(!innertube::is_collection_editable(r#"{"playlistSetVideoId":"abc"}"#, "PLother", true));

        // System playlists, mixes, and albums -> NEVER editable!
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "LM", true));
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "RDCLAK5uy_abc", true));
        assert!(!innertube::is_collection_editable(r#"{"playlistEditorEndpoint":{}}"#, "MPREb_album", true));
    }

    #[test]
    fn live_search_home_explore_lyrics_and_audio_decode() {
        let rt = Runtime::new().unwrap();
        let client = Client::builder()
            .timeout(Duration::from_secs(20))
            .build()
            .unwrap();
        rt.block_on(async {
            // 1. Live Search (Songs + Albums + Playlists!)
            let results = innertube::search(&client, "Daft Punk Instant Crush", SearchFilter::Songs, "es", None)
                .await
                .expect("search failed");
            assert!(!results.is_empty(), "Search returned 0 tracks");

            let albums = innertube::search(&client, "Daft Punk Random Access Memories", SearchFilter::Albums, "es", None)
                .await
                .expect("album search failed");
            assert!(
                albums.iter().any(|a| a.browse_id.is_some()),
                "Album search returned 0 browsable albums"
            );

            let playlists = innertube::search(&client, "chill lofi", SearchFilter::Playlists, "es", None)
                .await
                .expect("playlist search failed");
            assert!(
                playlists.iter().any(|p| p.browse_id.is_some()),
                "Playlist search returned 0 browsable playlists"
            );

            // 2. Live multi-page Home (>= 4 shelves)
            let home = innertube::get_home(&client, "es", None)
                .await
                .expect("home failed");
            assert!(
                home.len() >= 4,
                "Expected rich multi-page Home (>=4 shelves), got {}",
                home.len()
            );

            // 3. Live Explore (moods + shelves)
            let explore = innertube::get_explore(&client, "es", None)
                .await
                .expect("explore failed");
            assert!(!explore.moods.is_empty(), "Explore moods empty");
            assert!(!explore.shelves.is_empty(), "Explore shelves empty");

            // 4. Live Synced Lyrics (LRCLIB)
            let lrc = lyrics::fetch_synced_lyrics(&client, "Instant Crush", "Daft Punk", 337.0).await;
            match lrc {
                LyricsState::Synced(lines) => assert!(lines.len() > 20, "Too few synced lines"),
                other => panic!("Expected synced lyrics for Instant Crush, got {other:?}"),
            }

            // 5. Live Audio stream resolution & full Symphonia AAC decode (ZERO 403!)
            let cands = innertube::get_audio_candidates(&client, "khnokW3Mw24", "max", None)
                .await
                .expect("candidates failed");
            assert!(!cands.is_empty());
            let fallback = cands.last().unwrap();
            let resp = client
                .get(&fallback.url)
                .header("User-Agent", &fallback.user_agent)
                .send()
                .await
                .unwrap();
            assert!(resp.status().is_success(), "Fallback returned {}", resp.status());
            let bytes = resp.bytes().await.unwrap();
            let pcm = audio::decode_mp4_to_pcm_test(bytes.to_vec()).unwrap();
            assert!(pcm > 100_000);
            println!(
                "ALL LIVE RUST CHECKS OK: search={} home_shelves={} explore_moods={} explore_shelves={} pcm={}",
                results.len(),
                home.len(),
                explore.moods.len(),
                explore.shelves.len(),
                pcm
            );
        });
    }
}
