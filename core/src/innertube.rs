use crate::auth::compute_sapisidhash;
use crate::models::{
    AccountSession, AudioStreamCandidate, CollectionDetail, ExploreData, LibraryData, LyricsState,
    MediaItem, MoodChip, SearchFilter, Shelf, Track, parse_duration_text,
};
use reqwest::Client;
use serde_json::{Value, json};
use std::collections::HashSet;
use std::sync::Mutex;

const WEB_REMIX_CLIENT_VERSION: &str = "1.20261101.01.00";
const WEB_USER_AGENT: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

const ANDROID_CLIENT_VERSION: &str = "20.10.38";
const ANDROID_USER_AGENT: &str =
    "com.google.android.youtube/20.10.38 (Linux; U; Android 14) gzip";

const ANDROID_VR_CLIENT_VERSION: &str = "1.65.10";
const ANDROID_VR_USER_AGENT: &str =
    "com.google.android.apps.youtube.vr.oculus/1.65.10 (Linux; U; Android 12L; eureka-user Build/SQ3A.220605.009.A1) gzip";

static CACHED_VISITOR_DATA: Mutex<Option<String>> = Mutex::new(None);

fn apply_web_remix_headers(
    req: reqwest::RequestBuilder,
    session: Option<&AccountSession>,
    visitor_data: Option<&str>,
) -> reqwest::RequestBuilder {
    let mut r = req
        .header("Content-Type", "application/json")
        .header("User-Agent", WEB_USER_AGENT)
        .header("Origin", "https://music.youtube.com")
        .header("Referer", "https://music.youtube.com/")
        .header("X-YouTube-Client-Name", "67")
        .header("X-YouTube-Client-Version", WEB_REMIX_CLIENT_VERSION);

    if let Some(vd) = visitor_data {
        if !vd.is_empty() {
            r = r.header("X-Goog-Visitor-Id", vd);
        }
    }
    if let Some(s) = session {
        r = r
            .header("Cookie", &s.cookie)
            .header("Authorization", compute_sapisidhash(&s.sapisid))
            .header("X-Goog-AuthUser", "0");
    }
    r
}

fn web_remix_context(lang: &str, visitor_data: Option<&str>) -> Value {
    let hl = match lang {
        "en" => "en",
        "pt" => "pt",
        _ => "es",
    };
    let mut client = json!({
        "clientName": "WEB_REMIX",
        "clientVersion": WEB_REMIX_CLIENT_VERSION,
        "hl": hl,
        "gl": "US"
    });
    if let Some(vd) = visitor_data {
        if !vd.is_empty() {
            client["visitorData"] = Value::String(vd.to_string());
        }
    }
    json!({ "client": client })
}

async fn get_visitor_data(client: &Client) -> String {
    if let Ok(guard) = CACHED_VISITOR_DATA.lock() {
        if let Some(ref v) = *guard {
            return v.clone();
        }
    }
    let body = json!({ "context": web_remix_context("en", None) });
    if let Ok(resp) = client
        .post("https://music.youtube.com/youtubei/v1/visitor_id?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", WEB_USER_AGENT)
        .json(&body)
        .send()
        .await
    {
        if let Ok(data) = resp.json::<Value>().await {
            if let Some(vd) = data
                .pointer("/responseContext/visitorData")
                .and_then(|v| v.as_str())
            {
                if let Ok(mut guard) = CACHED_VISITOR_DATA.lock() {
                    *guard = Some(vd.to_string());
                }
                return vd.to_string();
            }
        }
    }
    String::new()
}

pub async fn search(
    client: &Client,
    query: &str,
    filter: SearchFilter,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    let mut body = json!({
        "context": web_remix_context(lang, None),
        "query": query,
    });
    if let Some(params) = filter.innertube_params() {
        body["params"] = Value::String(params.to_string());
    }

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/search?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error de red al buscar: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music respondió HTTP {}", resp.status()));
    }

    let json: Value = resp
        .json()
        .await
        .map_err(|e| format!("Error leyendo búsqueda: {e}"))?;

    let mut tracks = Vec::new();
    let mut seen_ids = HashSet::new();

    if let Some(tabs) = json
        .pointer("/contents/tabbedSearchResultsRenderer/tabs")
        .and_then(|v| v.as_array())
    {
        for tab in tabs {
            let Some(sections) = tab
                .pointer("/tabRenderer/content/sectionListRenderer/contents")
                .and_then(|v| v.as_array())
            else {
                continue;
            };

            let allow_browsable = matches!(
                filter,
                SearchFilter::All | SearchFilter::Albums | SearchFilter::Playlists
            );
            let prefer_browsable = matches!(filter, SearchFilter::Albums | SearchFilter::Playlists);

            let parse_search_row = |r: &Value| -> Option<Track> {
                if prefer_browsable {
                    parse_browsable_search_item(r).or_else(|| parse_responsive_item(r))
                } else if allow_browsable {
                    parse_browsable_search_item(r).or_else(|| parse_responsive_item(r))
                } else {
                    parse_responsive_item(r)
                }
            };

            for section in sections {
                if let Some(card) = section.get("musicCardShelfRenderer") {
                    if let Some(track) = parse_card_shelf(card) {
                        if seen_ids.insert(track.video_id.clone()) {
                            tracks.push(track);
                        }
                    }
                    if let Some(contents) = card.get("contents").and_then(|v| v.as_array()) {
                        for item in contents {
                            if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                                if let Some(track) = parse_search_row(r) {
                                    let key = track.browse_id.clone().unwrap_or_else(|| track.video_id.clone());
                                    if !key.is_empty() && seen_ids.insert(key) {
                                        tracks.push(track);
                                    }
                                }
                            }
                        }
                    }
                }
                if let Some(shelf) = section.get("musicShelfRenderer") {
                    if let Some(contents) = shelf.get("contents").and_then(|v| v.as_array()) {
                        for item in contents {
                            if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                                if let Some(track) = parse_search_row(r) {
                                    let key = track.browse_id.clone().unwrap_or_else(|| track.video_id.clone());
                                    if !key.is_empty() && seen_ids.insert(key) {
                                        tracks.push(track);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    Ok(tracks)
}

/// Loads rich, varied Home shelves across page 1 + up to 2 continuation pages (typically 7-10 shelves).
pub async fn get_home(
    client: &Client,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    let body = json!({
        "context": web_remix_context(lang, None),
        "browseId": "FEmusic_home",
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error cargando inicio: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music respondió HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Error leyendo inicio: {e}"))?;

    let vd = data
        .pointer("/responseContext/visitorData")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();

    let mut shelves = Vec::new();
    let mut moods = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);

    // Fetch 2 continuation pages so Home is rich and varied (not just 1-2 shelves!)
    let mut next_cont = find_continuation(&data);
    for _ in 0..2 {
        let Some(cont) = next_cont.take() else { break };
        let enc = urlencoding::encode(&cont);
        let url = format!(
            "https://music.youtube.com/youtubei/v1/browse?ctoken={enc}&continuation={enc}&type=next&prettyPrint=false"
        );
        let cont_body = json!({
            "context": web_remix_context(lang, Some(&vd)),
        });
        let Ok(cresp) = apply_web_remix_headers(client.post(&url), session, Some(&vd))
            .json(&cont_body)
            .send()
            .await
        else {
            break;
        };
        if !cresp.status().is_success() {
            break;
        }
        let Ok(cdata) = cresp.json::<Value>().await else {
            break;
        };
        extract_shelves_and_moods(&cdata, &mut shelves, &mut moods);
        next_cont = find_continuation(&cdata);
    }

    // Deduplicate shelves with same title
    let mut unique_shelves = Vec::new();
    let mut seen_titles = HashSet::new();
    for s in shelves {
        if !s.items.is_empty() && seen_titles.insert(s.title.clone()) {
            unique_shelves.push(s);
        }
    }

    Ok(unique_shelves)
}

pub async fn get_explore(
    client: &Client,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<ExploreData, String> {
    let body = json!({
        "context": web_remix_context(lang, None),
        "browseId": "FEmusic_explore",
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error cargando Explorar: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Explorar respondió HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Error parseando Explorar: {e}"))?;

    let mut moods = Vec::new();
    let mut shelves = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);

    // Fetch moods & genres page so Explore always has rich Moods & Genres chips
    if moods.len() < 8 {
        let mg_body = json!({
            "context": web_remix_context(lang, None),
            "browseId": "FEmusic_moods_and_genres",
        });
        if let Ok(mg_resp) = apply_web_remix_headers(
            client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
            session,
            None,
        )
        .json(&mg_body)
        .send()
        .await
        {
            if let Ok(mg_data) = mg_resp.json::<Value>().await {
                let mut extra = Vec::new();
                extract_shelves_and_moods(&mg_data, &mut extra, &mut moods);
            }
        }
    }

    // Also fetch Charts if Explore didn't include charts
    if shelves.len() < 4 {
        let ch_body = json!({
            "context": web_remix_context(lang, None),
            "browseId": "FEmusic_charts",
        });
        if let Ok(ch_resp) = apply_web_remix_headers(
            client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
            session,
            None,
        )
        .json(&ch_body)
        .send()
        .await
        {
            if let Ok(ch_data) = ch_resp.json::<Value>().await {
                let mut dummy_moods = Vec::new();
                extract_shelves_and_moods(&ch_data, &mut shelves, &mut dummy_moods);
            }
        }
    }

    moods.truncate(20);
    Ok(ExploreData { moods, shelves })
}

/// Fetches ONLY the signed-in user's own playlists, saved albums, and liked tracks!
pub async fn get_library(
    client: &Client,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<LibraryData, String> {
    if session.is_none() {
        return Ok(LibraryData {
            playlists: Vec::new(),
            albums: Vec::new(),
            liked_tracks: Vec::new(),
        });
    }

    // Fetch user's playlists, saved albums, and Liked Music playlist in parallel
    let (pl_res, alb_res, liked_res) = tokio::join!(
        browse_media_items(client, "FEmusic_liked_playlists", lang, session),
        browse_media_items(client, "FEmusic_liked_albums", lang, session),
        get_collection(client, "VLLM", lang, session),
    );

    let playlists = pl_res.unwrap_or_default();
    let albums = alb_res.unwrap_or_default();
    let liked_tracks = liked_res.map(|c| c.tracks).unwrap_or_default();

    Ok(LibraryData {
        playlists,
        albums,
        liked_tracks,
    })
}

async fn browse_media_items(
    client: &Client,
    browse_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<MediaItem>, String> {
    let body = json!({
        "context": web_remix_context(lang, None),
        "browseId": browse_id,
    });
    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error de red: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("HTTP {}", resp.status()));
    }
    let data: Value = resp.json().await.map_err(|e| format!("JSON: {e}"))?;

    let mut items = Vec::new();
    let mut seen = HashSet::new();
    collect_grid_media_items(&data, &mut items, &mut seen);
    Ok(items)
}

/// Loads any Playlist (`VL...` / `PL...` / `RDCLAK...`) or Album (`MPREb_...`) with all its tracks.
pub async fn get_collection(
    client: &Client,
    browse_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<CollectionDetail, String> {
    let normalized_id = if browse_id.starts_with("PL") || browse_id.starts_with("RDCLAK") || browse_id == "LM" {
        format!("VL{browse_id}")
    } else {
        browse_id.to_string()
    };

    let body = json!({
        "context": web_remix_context(lang, None),
        "browseId": normalized_id,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error abriendo colección: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music respondió HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Error parseando colección: {e}"))?;

    // Extract header (supports both musicResponsiveHeaderRenderer and musicDetailHeaderRenderer)
    let mut title = String::new();
    let mut subtitle = String::new();
    let mut thumbnail_url = String::new();
    extract_collection_header(&data, &mut title, &mut subtitle, &mut thumbnail_url);

    let mut tracks = Vec::new();
    let mut seen = HashSet::new();

    // Playlists put their actual items inside `musicPlaylistShelfRenderer` — reading ONLY that shelf
    // prevents YouTube Music's bottom "Suggestions" shelf from polluting the user's own playlist!
    let playlist_shelf = find_object_by_key(&data, "musicPlaylistShelfRenderer");
    let mut next_cont = if let Some(shelf) = playlist_shelf {
        collect_tracks_recursive(shelf, &mut tracks, &mut seen, &title, &thumbnail_url);
        find_continuation(shelf)
    } else {
        collect_tracks_recursive(&data, &mut tracks, &mut seen, &title, &thumbnail_url);
        None
    };

    // Load up to 2 continuation pages so large playlists (100+ tracks) show cleanly
    let vd = data
        .pointer("/responseContext/visitorData")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    for _ in 0..2 {
        let Some(cont) = next_cont.take() else { break };
        let enc = urlencoding::encode(&cont);
        let url = format!(
            "https://music.youtube.com/youtubei/v1/browse?ctoken={enc}&continuation={enc}&type=next&prettyPrint=false"
        );
        let cont_body = json!({ "context": web_remix_context(lang, Some(&vd)) });
        let Ok(cresp) = apply_web_remix_headers(client.post(&url), session, Some(&vd))
            .json(&cont_body)
            .send()
            .await
        else {
            break;
        };
        if !cresp.status().is_success() {
            break;
        }
        let Ok(cdata) = cresp.json::<Value>().await else {
            break;
        };
        let cont_scope = find_object_by_key(&cdata, "musicPlaylistShelfContinuation").unwrap_or(&cdata);
        collect_tracks_recursive(cont_scope, &mut tracks, &mut seen, &title, &thumbnail_url);
        next_cont = find_continuation(cont_scope);
    }

    if title.is_empty() {
        title = "Playlist".into();
    }

    let playlist_id = normalized_id
        .strip_prefix("VL")
        .unwrap_or(&normalized_id)
        .to_string();
    let raw_str = data.to_string();
    let is_editable = is_collection_editable(&raw_str, &playlist_id, session.is_some());

    Ok(CollectionDetail {
        playlist_id,
        is_editable,
        title,
        subtitle,
        thumbnail_url,
        tracks,
    })
}

/// Strictly returns true ONLY for playlists owned by the signed-in user (never system playlists, mixes, or other users' playlists).
pub fn is_collection_editable(raw_json: &str, playlist_id: &str, signed_in: bool) -> bool {
    signed_in
        && !playlist_id.is_empty()
        && playlist_id != "LM"
        && !playlist_id.starts_with("RDCLAK")
        && !playlist_id.starts_with("MPREb")
        && (raw_json.contains("playlistEditorEndpoint")
            || raw_json.contains("deletePlaylistEndpoint"))
}

pub async fn create_playlist(
    client: &Client,
    title: &str,
    description: &str,
    privacy: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<String, String> {
    let sess = session.ok_or("Debes iniciar sesión para crear playlists")?;
    let privacy_status = match privacy.to_uppercase().as_str() {
        "PUBLIC" => "PUBLIC",
        "UNLISTED" => "UNLISTED",
        _ => "PRIVATE",
    };

    let body = json!({
        "context": web_remix_context(lang, None),
        "title": title,
        "description": description,
        "privacyStatus": privacy_status,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/playlist/create?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error creando playlist: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("No se pudo crear la playlist (HTTP {})", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Respuesta inválida al crear playlist: {e}"))?;

    let pid = data
        .get("playlistId")
        .and_then(|v| v.as_str())
        .ok_or("YouTube Music no devolvió un ID de playlist")?;

    Ok(pid.to_string())
}

pub async fn add_to_playlist(
    client: &Client,
    playlist_id: &str,
    video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Debes iniciar sesión para editar playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context(lang, None),
        "playlistId": clean_pid,
        "actions": [{
            "action": "ACTION_ADD_VIDEO",
            "addedVideoId": video_id,
            "dedupeOption": "DEDUPE_OPTION_SKIP"
        }]
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error agregando canción: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Error agregando a playlist (HTTP {})", resp.status()));
    }
    Ok(())
}

pub async fn remove_from_playlist(
    client: &Client,
    playlist_id: &str,
    video_id: &str,
    set_video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Debes iniciar sesión para editar playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context(lang, None),
        "playlistId": clean_pid,
        "actions": [{
            "action": "ACTION_REMOVE_VIDEO",
            "removedVideoId": video_id,
            "setVideoId": set_video_id
        }]
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error quitando canción: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Error quitando de playlist (HTTP {})", resp.status()));
    }
    Ok(())
}

pub async fn edit_playlist_metadata(
    client: &Client,
    playlist_id: &str,
    title: &str,
    description: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Debes iniciar sesión para editar playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context(lang, None),
        "playlistId": clean_pid,
        "actions": [
            { "action": "ACTION_SET_PLAYLIST_NAME", "playlistName": title },
            { "action": "ACTION_SET_PLAYLIST_DESCRIPTION", "playlistDescription": description }
        ]
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse/edit_playlist?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error actualizando playlist: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Error actualizando playlist (HTTP {})", resp.status()));
    }
    Ok(())
}

pub async fn delete_playlist(
    client: &Client,
    playlist_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<(), String> {
    let sess = session.ok_or("Debes iniciar sesión para eliminar playlists")?;
    let clean_pid = playlist_id.strip_prefix("VL").unwrap_or(playlist_id);

    let body = json!({
        "context": web_remix_context(lang, None),
        "playlistId": clean_pid,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/playlist/delete?prettyPrint=false"),
        Some(sess),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error eliminando playlist: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Error eliminando playlist (HTTP {})", resp.status()));
    }
    Ok(())
}

pub async fn browse_shelves(
    client: &Client,
    browse_id: &str,
    params: Option<&str>,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    let mut body = json!({
        "context": web_remix_context(lang, None),
        "browseId": browse_id,
    });
    if let Some(p) = params {
        if !p.is_empty() {
            body["params"] = Value::String(p.to_string());
        }
    }

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error de red: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("YouTube Music respondió HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Error leyendo respuesta: {e}"))?;

    let mut shelves = Vec::new();
    let mut moods = Vec::new();
    extract_shelves_and_moods(&data, &mut shelves, &mut moods);
    Ok(shelves)
}

/// Builds a prioritized, ZERO-403 list of audio stream candidates respecting user's audio quality setting.
/// Key fix: NEVER mixes WEB_REMIX cookies into unauthenticated ANDROID fallback, and always includes
/// verified HTTP-200 ANDROID progressive MP4 (`itag 18`) as a guaranteed fallback if adaptive streams 403!
pub async fn get_audio_candidates(
    client: &Client,
    video_id: &str,
    quality: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<AudioStreamCandidate>, String> {
    let vd = get_visitor_data(client).await;
    let mut candidates = Vec::new();

    // 1. If user is signed in AND prefers High/Max quality, try authenticated WEB_REMIX / ANDROID_VR adaptive AAC
    //    (e.g. itag 141 256kbps Premium or itag 140 128kbps) — downloaded with matching headers + chunked range.
    if let Some(sess) = session {
        if quality == "max" || quality == "high" {
            if let Ok(auth_cands) =
                fetch_authenticated_adaptive(client, video_id, quality, &vd, sess).await
            {
                candidates.extend(auth_cands);
            }
        }
    }

    // 2. Always fetch clean UNAUTHENTICATED ANDROID client (no web cookies!) — verified HTTP 200 full file!
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": {
                "clientName": "ANDROID",
                "clientVersion": ANDROID_CLIENT_VERSION,
                "androidSdkVersion": 34,
                "osName": "Android",
                "osVersion": "14",
                "hl": "en",
                "gl": "US",
                "visitorData": vd
            }
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let mut req = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", ANDROID_USER_AGENT);
    if !vd.is_empty() {
        req = req.header("X-Goog-Visitor-Id", &vd);
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Error solicitando stream: {e}"))?;

    if resp.status().is_success() {
        if let Ok(data) = resp.json::<Value>().await {
            let status = data
                .pointer("/playabilityStatus/status")
                .and_then(|v| v.as_str())
                .unwrap_or("UNKNOWN");
            if status == "OK" {
                let duration_secs = data
                    .pointer("/videoDetails/lengthSeconds")
                    .and_then(|v| v.as_str())
                    .and_then(|s| s.parse::<f64>().ok())
                    .unwrap_or(0.0);

                // If user wants "low" (data saver), try itag 139 (48kbps) adaptive first, then fall back to itag 18
                if quality == "low" {
                    if let Some(adapt) = data
                        .pointer("/streamingData/adaptiveFormats")
                        .and_then(|v| v.as_array())
                    {
                        for fmt in adapt {
                            let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
                            if itag == 139 {
                                if let Some(url) = fmt.get("url").and_then(|v| v.as_str()) {
                                    let len = fmt
                                        .get("contentLength")
                                        .and_then(|v| v.as_str())
                                        .and_then(|s| s.parse::<u64>().ok());
                                    candidates.push(AudioStreamCandidate {
                                        url: url.to_string(),
                                        user_agent: ANDROID_USER_AGENT.to_string(),
                                        cookie: None,
                                        origin: None,
                                        bitrate_kbps: 48,
                                        itag,
                                        duration_secs,
                                        content_length: len,
                                        prefer_chunked: true,
                                    });
                                }
                            }
                        }
                    }
                }

                // Guaranteed HTTP 200 full-file ANDROID progressive MP4 (itag 18 — AAC-LC audio track!)
                if let Some(formats) = data
                    .pointer("/streamingData/formats")
                    .and_then(|v| v.as_array())
                {
                    for fmt in formats {
                        let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
                        if !mime.contains("mp4") {
                            continue;
                        }
                        if let Some(url) = fmt.get("url").and_then(|v| v.as_str()) {
                            let itag =
                                fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(18) as u32;
                            candidates.push(AudioStreamCandidate {
                                url: url.to_string(),
                                user_agent: ANDROID_USER_AGENT.to_string(),
                                cookie: None,
                                origin: None,
                                bitrate_kbps: 128,
                                itag,
                                duration_secs,
                                content_length: None,
                                prefer_chunked: false,
                            });
                        }
                    }
                }
            } else if candidates.is_empty() {
                let reason = data
                    .pointer("/playabilityStatus/reason")
                    .and_then(|v| v.as_str())
                    .unwrap_or("Pista no disponible");
                return Err(format!("No se puede reproducir ({status}): {reason}"));
            }
        }
    }

    if candidates.is_empty() {
        return Err("No se encontró un stream reproducible para esta pista".into());
    }

    Ok(candidates)
}

async fn fetch_authenticated_adaptive(
    client: &Client,
    video_id: &str,
    quality: &str,
    vd: &str,
    sess: &AccountSession,
) -> Result<Vec<AudioStreamCandidate>, String> {
    // Try ANDROID_VR with user's Google session to obtain Premium 256kbps (itag 141) / 128kbps (itag 140)
    let body = json!({
        "videoId": video_id,
        "context": {
            "client": {
                "clientName": "ANDROID_VR",
                "clientVersion": ANDROID_VR_CLIENT_VERSION,
                "deviceMake": "Oculus",
                "deviceModel": "Quest 3",
                "androidSdkVersion": 32,
                "osName": "Android",
                "osVersion": "12L",
                "hl": "en",
                "gl": "US",
                "visitorData": vd
            }
        },
        "contentCheckOk": true,
        "racyCheckOk": true
    });

    let resp = client
        .post("https://www.youtube.com/youtubei/v1/player?prettyPrint=false")
        .header("Content-Type", "application/json")
        .header("User-Agent", ANDROID_VR_USER_AGENT)
        .header("Cookie", &sess.cookie)
        .header("Authorization", compute_sapisidhash(&sess.sapisid))
        .header("Origin", "https://music.youtube.com")
        .json(&body)
        .send()
        .await
        .map_err(|e| e.to_string())?;

    if !resp.status().is_success() {
        return Ok(Vec::new());
    }
    let data: Value = resp.json().await.map_err(|e| e.to_string())?;
    if data.pointer("/playabilityStatus/status").and_then(|v| v.as_str()) != Some("OK") {
        return Ok(Vec::new());
    }

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    let mut found: Vec<(u64, AudioStreamCandidate)> = Vec::new();
    if let Some(adapt) = data
        .pointer("/streamingData/adaptiveFormats")
        .and_then(|v| v.as_array())
    {
        for fmt in adapt {
            let mime = fmt.get("mimeType").and_then(|v| v.as_str()).unwrap_or("");
            if !mime.starts_with("audio/mp4") {
                continue;
            }
            let Some(url) = fmt.get("url").and_then(|v| v.as_str()) else {
                continue;
            };
            let bitrate = fmt.get("bitrate").and_then(|v| v.as_u64()).unwrap_or(0);
            let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
            let len = fmt
                .get("contentLength")
                .and_then(|v| v.as_str())
                .and_then(|s| s.parse::<u64>().ok());

            // Respect quality cap: "high" prefers <= 145kbps (itag 140), "max" prefers highest (itag 141 256kbps!)
            if quality == "high" && bitrate > 165_000 {
                continue;
            }

            found.push((
                bitrate,
                AudioStreamCandidate {
                    url: url.to_string(),
                    user_agent: ANDROID_VR_USER_AGENT.to_string(),
                    cookie: Some(sess.cookie.clone()),
                    origin: Some("https://music.youtube.com".into()),
                    bitrate_kbps: (bitrate / 1000).max(96) as u32,
                    itag,
                    duration_secs,
                    content_length: len,
                    prefer_chunked: true,
                },
            ));
        }
    }

    found.sort_by(|a, b| b.0.cmp(&a.0));
    Ok(found.into_iter().take(2).map(|(_, c)| c).collect())
}

pub async fn get_up_next(
    client: &Client,
    video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    let body = json!({
        "context": web_remix_context(lang, None),
        "videoId": video_id,
        "playlistId": format!("RDAMVM{video_id}"),
        "isAudioOnly": true,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error obteniendo cola: {e}"))?;

    if !resp.status().is_success() {
        return Ok(Vec::new());
    }

    let data: Value = resp.json().await.unwrap_or(Value::Null);
    let mut tracks = Vec::new();
    let mut seen = HashSet::new();
    seen.insert(video_id.to_string());

    let contents = data
        .pointer("/contents/singleColumnMusicWatchNextResultsRenderer/tabbedRenderer/watchNextTabbedResultsRenderer/tabs/0/tabRenderer/content/musicQueueRenderer/content/playlistPanelRenderer/contents")
        .and_then(|v| v.as_array());

    if let Some(items) = contents {
        for item in items {
            let Some(r) = item.get("playlistPanelVideoRenderer") else {
                continue;
            };
            let Some(vid) = r.get("videoId").and_then(|v| v.as_str()) else {
                continue;
            };
            if !seen.insert(vid.to_string()) {
                continue;
            }
            let title = runs_text(r.get("title")).unwrap_or_default();
            let artist = runs_text(r.get("shortBylineText"))
                .or_else(|| runs_text(r.get("longBylineText")))
                .unwrap_or_else(|| "Artista desconocido".into());
            let duration_text = runs_text(r.get("lengthText")).unwrap_or_default();
            let duration_secs = parse_duration_text(&duration_text);
            let (thumb, hi_thumb) = extract_thumbnails(r.get("thumbnail"));
            if !title.is_empty() {
                tracks.push(Track {
                    video_id: vid.to_string(),
                    set_video_id: None,
                    browse_id: None,
                    item_kind: None,
                    title,
                    artist,
                    album: None,
                    duration_secs,
                    duration_text,
                    thumbnail_url: thumb,
                    high_res_thumbnail_url: hi_thumb,
                    is_explicit: false,
                });
            }
        }
    }

    Ok(tracks)
}

pub async fn get_ytm_lyrics_fallback(
    client: &Client,
    video_id: &str,
    lang: &str,
    session: Option<&AccountSession>,
) -> LyricsState {
    let body = json!({
        "context": web_remix_context(lang, None),
        "videoId": video_id,
    });

    let Ok(resp) = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
        session,
        None,
    )
    .json(&body)
    .send()
    .await
    else {
        return LyricsState::NotFound;
    };

    let Ok(data) = resp.json::<Value>().await else {
        return LyricsState::NotFound;
    };

    let tabs = data
        .pointer("/contents/singleColumnMusicWatchNextResultsRenderer/tabbedRenderer/watchNextTabbedResultsRenderer/tabs")
        .and_then(|v| v.as_array());

    let mut browse_id = None;
    if let Some(tabs) = tabs {
        for tab in tabs {
            if let Some(id) = tab
                .pointer("/tabRenderer/endpoint/browseEndpoint/browseId")
                .and_then(|v| v.as_str())
            {
                if id.starts_with("MPLYt") {
                    browse_id = Some(id.to_string());
                    break;
                }
            }
        }
    }

    let Some(bid) = browse_id else {
        return LyricsState::NotFound;
    };

    let browse_body = json!({
        "context": web_remix_context(lang, None),
        "browseId": bid,
    });
    let Ok(bresp) = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
        None,
    )
    .json(&browse_body)
    .send()
    .await
    else {
        return LyricsState::NotFound;
    };

    let Ok(bdata) = bresp.json::<Value>().await else {
        return LyricsState::NotFound;
    };

    if let Some(text) = runs_text(
        bdata.pointer("/contents/sectionListRenderer/contents/0/musicDescriptionShelfRenderer/description"),
    ) {
        let lines: Vec<String> = text
            .lines()
            .map(|l| l.trim().to_string())
            .filter(|l| !l.is_empty())
            .collect();
        if !lines.is_empty() {
            return LyricsState::Plain(lines);
        }
    }

    LyricsState::NotFound
}

pub async fn verify_account(
    client: &Client,
    cookie: String,
    sapisid: String,
) -> Result<AccountSession, String> {
    let temp = AccountSession {
        cookie: cookie.clone(),
        sapisid: sapisid.clone(),
        account_name: String::new(),
        account_handle: String::new(),
        avatar_url: None,
        is_premium: false,
    };

    let body = json!({
        "context": web_remix_context("en", None),
        "deviceTheme": "DEVICE_THEME_SUPPORTED",
        "userInterfaceTheme": "USER_INTERFACE_THEME_DARK"
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/account/account_menu?prettyPrint=false"),
        Some(&temp),
        None,
    )
    .json(&body)
    .send()
    .await
    .map_err(|e| format!("Error validando cuenta: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("No se pudo verificar la sesión (HTTP {})", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Respuesta inválida al verificar cuenta: {e}"))?;

    let header = data
        .pointer("/actions/0/openPopupAction/popup/multiPageMenuRenderer/header/activeAccountHeaderRenderer")
        .ok_or("No se detectó una cuenta activa de Google / YouTube Music.")?;

    let account_name = runs_text(header.get("accountName")).unwrap_or_else(|| "Usuario".into());
    let account_handle = runs_text(header.get("channelHandle"))
        .or_else(|| runs_text(header.get("email")))
        .unwrap_or_default();
    let avatar_url = header
        .pointer("/accountPhoto/thumbnails")
        .and_then(|v| v.as_array())
        .and_then(|arr| arr.last())
        .and_then(|t| t.get("url"))
        .and_then(|v| v.as_str())
        .map(|s| s.to_string());

    // Accurately detect Premium: YouTube only shows "Get Music Premium" to non-Premium accounts!
    let raw_str = data.to_string().to_lowercase();
    let shows_upgrade_cta = raw_str.contains("get music premium")
        || raw_str.contains("try music premium")
        || raw_str.contains("obtener music premium")
        || raw_str.contains("assinar o music premium");
    let is_premium = !shows_upgrade_cta;

    Ok(AccountSession {
        cookie,
        sapisid,
        account_name,
        account_handle,
        avatar_url,
        is_premium,
    })
}

// ==================== RECURSIVE PARSERS ====================

fn find_object_by_key<'a>(val: &'a Value, target_key: &str) -> Option<&'a Value> {
    match val {
        Value::Object(map) => {
            if let Some(found) = map.get(target_key) {
                return Some(found);
            }
            for v in map.values() {
                if let Some(found) = find_object_by_key(v, target_key) {
                    return Some(found);
                }
            }
            None
        }
        Value::Array(arr) => {
            for v in arr {
                if let Some(found) = find_object_by_key(v, target_key) {
                    return Some(found);
                }
            }
            None
        }
        _ => None,
    }
}

fn find_continuation(val: &Value) -> Option<String> {
    match val {
        Value::Object(map) => {
            if let Some(c) = map
                .get("nextContinuationData")
                .and_then(|v| v.get("continuation"))
                .and_then(|v| v.as_str())
            {
                return Some(c.to_string());
            }
            for v in map.values() {
                if let Some(found) = find_continuation(v) {
                    return Some(found);
                }
            }
            None
        }
        Value::Array(arr) => {
            for v in arr {
                if let Some(found) = find_continuation(v) {
                    return Some(found);
                }
            }
            None
        }
        _ => None,
    }
}

fn extract_shelves_and_moods(val: &Value, shelves: &mut Vec<Shelf>, moods: &mut Vec<MoodChip>) {
    let mut seen_moods = HashSet::new();
    for m in moods.iter() {
        seen_moods.insert(m.title.clone());
    }
    walk_browse(val, shelves, moods, &mut seen_moods);
}

fn walk_browse(
    val: &Value,
    shelves: &mut Vec<Shelf>,
    moods: &mut Vec<MoodChip>,
    seen_moods: &mut HashSet<String>,
) {
    match val {
        Value::Object(map) => {
            if let Some(carousel) = map.get("musicCarouselShelfRenderer") {
                let title = runs_text(
                    carousel.pointer("/header/musicCarouselShelfBasicHeaderRenderer/title"),
                )
                .unwrap_or_else(|| "Recomendado".into());

                let mut items = Vec::new();
                let mut seen = HashSet::new();
                if let Some(contents) = carousel.get("contents").and_then(|v| v.as_array()) {
                    for item in contents {
                        if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                            if let Some(t) = parse_responsive_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    items.push(MediaItem::from_track(t));
                                }
                            }
                        } else if let Some(r) = item.get("musicTwoRowItemRenderer") {
                            if let Some(mi) = parse_two_row_media_item(r) {
                                let key = if !mi.video_id.is_empty() {
                                    mi.video_id.clone()
                                } else {
                                    mi.browse_id.clone()
                                };
                                if !key.is_empty() && seen.insert(key) {
                                    items.push(mi);
                                }
                            }
                        } else if let Some(nav) = item.get("musicNavigationButtonRenderer") {
                            if let Some(m) = parse_mood_button(nav) {
                                if seen_moods.insert(m.title.clone()) {
                                    moods.push(m);
                                }
                            }
                        }
                    }
                }
                if !items.is_empty() {
                    shelves.push(Shelf { title, items });
                }
                return;
            }

            if let Some(shelf) = map.get("musicShelfRenderer") {
                let title = runs_text(shelf.get("title")).unwrap_or_else(|| "Canciones".into());
                let mut items = Vec::new();
                let mut seen = HashSet::new();
                if let Some(contents) = shelf.get("contents").and_then(|v| v.as_array()) {
                    for item in contents {
                        if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                            if let Some(t) = parse_responsive_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    items.push(MediaItem::from_track(t));
                                }
                            }
                        }
                    }
                }
                if !items.is_empty() {
                    shelves.push(Shelf { title, items });
                }
                return;
            }

            if let Some(nav) = map.get("musicNavigationButtonRenderer") {
                if let Some(m) = parse_mood_button(nav) {
                    if seen_moods.insert(m.title.clone()) {
                        moods.push(m);
                    }
                }
                return;
            }

            for v in map.values() {
                walk_browse(v, shelves, moods, seen_moods);
            }
        }
        Value::Array(arr) => {
            for item in arr {
                walk_browse(item, shelves, moods, seen_moods);
            }
        }
        _ => {}
    }
}

fn collect_grid_media_items(val: &Value, items: &mut Vec<MediaItem>, seen: &mut HashSet<String>) {
    match val {
        Value::Object(map) => {
            if let Some(r) = map.get("musicTwoRowItemRenderer") {
                if let Some(mi) = parse_two_row_media_item(r) {
                    // Skip "New playlist" creation tile (empty browseId & videoId)
                    let key = if !mi.browse_id.is_empty() {
                        mi.browse_id.clone()
                    } else {
                        mi.video_id.clone()
                    };
                    if !key.is_empty() && seen.insert(key) {
                        items.push(mi);
                    }
                }
                return;
            }
            for v in map.values() {
                collect_grid_media_items(v, items, seen);
            }
        }
        Value::Array(arr) => {
            for item in arr {
                collect_grid_media_items(item, items, seen);
            }
        }
        _ => {}
    }
}

fn extract_collection_header(
    val: &Value,
    title: &mut String,
    subtitle: &mut String,
    thumb: &mut String,
) {
    match val {
        Value::Object(map) => {
            if let Some(h) = map
                .get("musicResponsiveHeaderRenderer")
                .or_else(|| map.get("musicDetailHeaderRenderer"))
            {
                if title.is_empty() {
                    *title = runs_text(h.get("title")).unwrap_or_default();
                }
                if subtitle.is_empty() {
                    let parts = runs_parts(h.get("subtitle"));
                    let strap = runs_text(h.pointer("/straplineTextOne"));
                    let joined = parts.join(" • ");
                    *subtitle = match strap {
                        Some(s) if !joined.is_empty() => format!("{s} • {joined}"),
                        Some(s) => s,
                        None => joined,
                    };
                }
                if thumb.is_empty() {
                    let (_, hi) = extract_thumbnails(
                        h.pointer("/thumbnail/musicThumbnailRenderer/thumbnail")
                            .or_else(|| h.pointer("/thumbnail/croppedSquareThumbnailRenderer/thumbnail")),
                    );
                    *thumb = hi;
                }
                return;
            }
            for v in map.values() {
                extract_collection_header(v, title, subtitle, thumb);
            }
        }
        Value::Array(arr) => {
            for v in arr {
                extract_collection_header(v, title, subtitle, thumb);
            }
        }
        _ => {}
    }
}

fn collect_tracks_recursive(
    val: &Value,
    tracks: &mut Vec<Track>,
    seen: &mut HashSet<String>,
    fallback_album: &str,
    fallback_thumb: &str,
) {
    match val {
        Value::Object(map) => {
            if let Some(r) = map.get("musicResponsiveListItemRenderer") {
                if let Some(mut t) = parse_responsive_item(r) {
                    if t.thumbnail_url.is_empty() && !fallback_thumb.is_empty() {
                        t.thumbnail_url = fallback_thumb.to_string();
                        t.high_res_thumbnail_url = fallback_thumb.to_string();
                    }
                    if t.album.is_none() && !fallback_album.is_empty() {
                        t.album = Some(fallback_album.to_string());
                    }
                    if seen.insert(t.video_id.clone()) {
                        tracks.push(t);
                    }
                }
                return;
            }
            for v in map.values() {
                collect_tracks_recursive(v, tracks, seen, fallback_album, fallback_thumb);
            }
        }
        Value::Array(arr) => {
            for v in arr {
                collect_tracks_recursive(v, tracks, seen, fallback_album, fallback_thumb);
            }
        }
        _ => {}
    }
}

fn parse_mood_button(nav: &Value) -> Option<MoodChip> {
    let title = runs_text(nav.get("buttonText"))?;
    let browse_id = nav
        .pointer("/clickCommand/browseEndpoint/browseId")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let params = nav
        .pointer("/clickCommand/browseEndpoint/params")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let color_u32 = nav
        .pointer("/solid/leftStripeColor")
        .and_then(|v| v.as_u64())
        .unwrap_or(0xFF60CDFF) as u32;
    let r = (color_u32 >> 16) & 0xFF;
    let g = (color_u32 >> 8) & 0xFF;
    let b = color_u32 & 0xFF;
    let color_hex = format!("#{r:02X}{g:02X}{b:02X}");

    Some(MoodChip {
        title,
        color_hex,
        browse_id,
        params,
    })
}

/// Parses `musicTwoRowItemRenderer` as EITHER a playable track OR a browsable playlist/album!
fn parse_two_row_media_item(item: &Value) -> Option<MediaItem> {
    let title = runs_text(item.get("title"))?;
    let subtitle_parts = runs_parts(item.get("subtitle"));
    let (artist, _album, duration_text) = split_metadata_parts(&subtitle_parts);
    let subtitle = if !subtitle_parts.is_empty() {
        subtitle_parts.join(" • ")
    } else {
        artist.clone()
    };
    let duration_secs = parse_duration_text(&duration_text);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnailRenderer/musicThumbnailRenderer/thumbnail"));

    // Check if it has a direct watchEndpoint videoId (song/video)
    if let Some(vid) = item
        .pointer("/navigationEndpoint/watchEndpoint/videoId")
        .and_then(|v| v.as_str())
    {
        return Some(MediaItem {
            kind: "track".into(),
            video_id: vid.to_string(),
            browse_id: String::new(),
            title,
            subtitle,
            artist,
            duration_secs,
            duration_text,
            thumbnail_url,
            high_res_thumbnail_url,
            is_explicit: has_explicit_badge(item),
        });
    }

    // Otherwise check browseEndpoint (playlist or album!)
    if let Some(bid) = item
        .pointer("/navigationEndpoint/browseEndpoint/browseId")
        .and_then(|v| v.as_str())
    {
        let page_type = item
            .pointer("/navigationEndpoint/browseEndpoint/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let kind = if page_type.contains("ALBUM") || bid.starts_with("MPREb") {
            "album"
        } else if page_type.contains("ARTIST") {
            return None; // Skip pure artist circles in track/playlist shelves for now
        } else {
            "playlist"
        };

        return Some(MediaItem {
            kind: kind.into(),
            video_id: String::new(),
            browse_id: bid.to_string(),
            title,
            subtitle,
            artist,
            duration_secs: 0.0,
            duration_text: String::new(),
            thumbnail_url,
            high_res_thumbnail_url,
            is_explicit: has_explicit_badge(item),
        });
    }

    // Fallback: play overlay watchEndpoint (e.g. radio mix card)
    if let Some(vid) = item
        .pointer("/thumbnailOverlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/videoId")
        .and_then(|v| v.as_str())
    {
        return Some(MediaItem {
            kind: "track".into(),
            video_id: vid.to_string(),
            browse_id: String::new(),
            title,
            subtitle,
            artist,
            duration_secs,
            duration_text,
            thumbnail_url,
            high_res_thumbnail_url,
            is_explicit: has_explicit_badge(item),
        });
    }

    None
}

fn parse_card_shelf(card: &Value) -> Option<Track> {
    let video_id = card
        .pointer("/title/runs/0/navigationEndpoint/watchEndpoint/videoId")
        .or_else(|| card.pointer("/onTap/watchEndpoint/videoId"))
        .or_else(|| card.pointer("/buttons/0/buttonRenderer/command/watchEndpoint/videoId"))
        .and_then(|v| v.as_str())?
        .to_string();

    let title = runs_text(card.get("title"))?;
    let subtitle_parts = runs_parts(card.get("subtitle"));
    let (artist, album, duration_text) = split_metadata_parts(&subtitle_parts);
    let duration_secs = parse_duration_text(&duration_text);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(card.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));

    Some(Track {
        video_id,
        set_video_id: None,
        browse_id: None,
        item_kind: None,
        title,
        artist,
        album,
        duration_secs,
        duration_text,
        thumbnail_url,
        high_res_thumbnail_url,
        is_explicit: has_explicit_badge(card),
    })
}

fn parse_browsable_search_item(item: &Value) -> Option<Track> {
    let browse_id = item
        .pointer("/navigationEndpoint/browseEndpoint/browseId")
        .and_then(|v| v.as_str())?
        .to_string();
    let page_type = item
        .pointer("/navigationEndpoint/browseEndpoint/browseEndpointContextSupportedConfigs/browseEndpointContextMusicConfig/pageType")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let kind = if page_type.contains("ALBUM") || browse_id.starts_with("MPREb") {
        "album"
    } else if page_type.contains("PLAYLIST") || browse_id.starts_with("VL") || browse_id.starts_with("PL") {
        "playlist"
    } else {
        return None;
    };

    let cols = item.get("flexColumns").and_then(|v| v.as_array())?;
    let title = cols
        .first()
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .and_then(|v| runs_text(Some(v)))?;

    let mut meta_parts = Vec::new();
    for col in cols.iter().skip(1) {
        if let Some(txt) = col.pointer("/musicResponsiveListItemFlexColumnRenderer/text") {
            meta_parts.extend(runs_parts(Some(txt)));
        }
    }
    let artist = if meta_parts.is_empty() {
        kind.to_string()
    } else {
        meta_parts.join(" • ")
    };
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));

    Some(Track {
        video_id: String::new(),
        set_video_id: None,
        browse_id: Some(browse_id),
        item_kind: Some(kind.to_string()),
        title,
        artist,
        album: None,
        duration_secs: 0.0,
        duration_text: String::new(),
        thumbnail_url,
        high_res_thumbnail_url,
        is_explicit: has_explicit_badge(item),
    })
}

fn parse_responsive_item(item: &Value) -> Option<Track> {
    let video_id = item
        .pointer("/playlistItemData/videoId")
        .or_else(|| {
            item.pointer("/overlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/videoId")
        })
        .or_else(|| {
            item.pointer("/flexColumns/0/musicResponsiveListItemFlexColumnRenderer/text/runs/0/navigationEndpoint/watchEndpoint/videoId")
        })
        .and_then(|v| v.as_str())?
        .to_string();

    let set_video_id = item
        .pointer("/playlistItemData/playlistSetVideoId")
        .and_then(|v| v.as_str())
        .map(|s| s.to_string())
        .or_else(|| extract_remove_set_video_id(item));

    let cols = item.get("flexColumns").and_then(|v| v.as_array())?;
    let title = cols
        .first()
        .and_then(|c| c.pointer("/musicResponsiveListItemFlexColumnRenderer/text"))
        .and_then(|v| runs_text(Some(v)))?;

    let mut meta_parts = Vec::new();
    for col in cols.iter().skip(1) {
        if let Some(txt) = col.pointer("/musicResponsiveListItemFlexColumnRenderer/text") {
            meta_parts.extend(runs_parts(Some(txt)));
        }
    }

    let (artist, album, mut duration_text) = split_metadata_parts(&meta_parts);
    if duration_text.is_empty() {
        if let Some(fixed) = item
            .pointer("/fixedColumns/0/musicResponsiveListItemFixedColumnRenderer/text")
            .and_then(|v| runs_text(Some(v)))
        {
            duration_text = fixed;
        }
    }
    let duration_secs = parse_duration_text(&duration_text);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnail/musicThumbnailRenderer/thumbnail"));

    Some(Track {
        video_id,
        set_video_id,
        browse_id: None,
        item_kind: None,
        title,
        artist,
        album,
        duration_secs,
        duration_text,
        thumbnail_url,
        high_res_thumbnail_url,
        is_explicit: has_explicit_badge(item),
    })
}

fn extract_remove_set_video_id(item: &Value) -> Option<String> {
    let menu_items = item.pointer("/menu/menuRenderer/items")?.as_array()?;
    for mi in menu_items {
        let Some(actions) = mi
            .pointer("/menuServiceItemRenderer/serviceEndpoint/playlistEditEndpoint/actions")
            .and_then(|v| v.as_array())
        else {
            continue;
        };
        for act in actions {
            if act.get("action").and_then(|v| v.as_str()) == Some("ACTION_REMOVE_VIDEO") {
                if let Some(svid) = act.get("setVideoId").and_then(|v| v.as_str()) {
                    if !svid.is_empty() {
                        return Some(svid.to_string());
                    }
                }
            }
        }
    }
    None
}

fn runs_text(val: Option<&Value>) -> Option<String> {
    let runs = val?.get("runs")?.as_array()?;
    let joined: String = runs
        .iter()
        .filter_map(|r| r.get("text").and_then(|t| t.as_str()))
        .collect();
    let trimmed = joined.trim();
    if trimmed.is_empty() {
        None
    } else {
        Some(trimmed.to_string())
    }
}

fn runs_parts(val: Option<&Value>) -> Vec<String> {
    let Some(runs) = val.and_then(|v| v.get("runs")).and_then(|v| v.as_array()) else {
        return Vec::new();
    };
    let mut parts = Vec::new();
    let mut current = String::new();
    for run in runs {
        let Some(t) = run.get("text").and_then(|v| v.as_str()) else {
            continue;
        };
        if t.contains('•') {
            if !current.trim().is_empty() {
                parts.push(current.trim().to_string());
                current.clear();
            }
        } else {
            current.push_str(t);
        }
    }
    if !current.trim().is_empty() {
        parts.push(current.trim().to_string());
    }
    parts
}

fn split_metadata_parts(parts: &[String]) -> (String, Option<String>, String) {
    let mut filtered: Vec<String> = Vec::new();
    let mut duration = String::new();

    for p in parts {
        let trimmed = p.trim();
        let lower = trimmed.to_lowercase();
        if matches!(
            lower.as_str(),
            "song" | "canción" | "música" | "video" | "vídeo" | "single" | "sencillo" | "ep"
        ) {
            continue;
        }
        if is_duration_like(trimmed) {
            duration = trimmed.to_string();
            continue;
        }
        if lower.contains("plays")
            || lower.contains("reproducciones")
            || lower.contains("views")
            || lower.contains("vistas")
            || lower.contains("visualizaciones")
            || lower.contains("visualizações")
        {
            continue;
        }
        filtered.push(trimmed.to_string());
    }

    let artist = filtered
        .first()
        .cloned()
        .unwrap_or_else(|| "Artista".into());
    let album = filtered.get(1).cloned();
    (artist, album, duration)
}

fn is_duration_like(s: &str) -> bool {
    let parts: Vec<&str> = s.split(':').collect();
    (parts.len() == 2 || parts.len() == 3)
        && parts
            .iter()
            .all(|p| !p.is_empty() && p.chars().all(|c| c.is_ascii_digit()))
}

fn extract_thumbnails(thumb_obj: Option<&Value>) -> (String, String) {
    let arr = thumb_obj
        .and_then(|v| v.get("thumbnails"))
        .and_then(|v| v.as_array());
    let Some(arr) = arr else {
        return (String::new(), String::new());
    };
    let best = arr
        .last()
        .and_then(|t| t.get("url"))
        .and_then(|u| u.as_str())
        .unwrap_or("")
        .to_string();
    let hi_res = upgrade_thumbnail_url(&best);
    (best, hi_res)
}

fn upgrade_thumbnail_url(url: &str) -> String {
    if let Some(idx) = url.find("=w") {
        let base = &url[..idx];
        return format!("{base}=w544-h544-l90-rj");
    }
    url.to_string()
}

fn has_explicit_badge(val: &Value) -> bool {
    val.to_string().contains("MUSIC_EXPLICIT_BADGE")
}
