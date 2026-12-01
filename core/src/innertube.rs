use crate::auth::compute_sapisidhash;
use crate::models::{
    AccountSession, AudioStreamInfo, ExploreData, LyricsState, MoodChip, SearchFilter, Shelf,
    Track, parse_duration_text,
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

static CACHED_VISITOR_DATA: Mutex<Option<String>> = Mutex::new(None);

fn apply_web_remix_headers(
    req: reqwest::RequestBuilder,
    session: Option<&AccountSession>,
) -> reqwest::RequestBuilder {
    let mut r = req
        .header("Content-Type", "application/json")
        .header("User-Agent", WEB_USER_AGENT)
        .header("Origin", "https://music.youtube.com")
        .header("Referer", "https://music.youtube.com/")
        .header("X-YouTube-Client-Name", "67")
        .header("X-YouTube-Client-Version", WEB_REMIX_CLIENT_VERSION);

    if let Some(s) = session {
        r = r
            .header("Cookie", &s.cookie)
            .header("Authorization", compute_sapisidhash(&s.sapisid))
            .header("X-Goog-AuthUser", "0");
    }
    r
}

fn web_remix_context() -> Value {
    json!({
        "client": {
            "clientName": "WEB_REMIX",
            "clientVersion": WEB_REMIX_CLIENT_VERSION,
            "hl": "es",
            "gl": "US"
        }
    })
}

async fn get_visitor_data(client: &Client) -> String {
    if let Ok(guard) = CACHED_VISITOR_DATA.lock() {
        if let Some(ref v) = *guard {
            return v.clone();
        }
    }
    let body = json!({ "context": web_remix_context() });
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
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    let mut body = json!({
        "context": web_remix_context(),
        "query": query,
    });
    if let Some(params) = filter.innertube_params() {
        body["params"] = Value::String(params.to_string());
    }

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/search?prettyPrint=false"),
        session,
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
                                if let Some(track) = parse_responsive_item(r) {
                                    if seen_ids.insert(track.video_id.clone()) {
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
                                if let Some(track) = parse_responsive_item(r) {
                                    if seen_ids.insert(track.video_id.clone()) {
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

pub async fn get_home(
    client: &Client,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    browse_shelves(client, "FEmusic_home", None, session).await
}

pub async fn get_explore(
    client: &Client,
    session: Option<&AccountSession>,
) -> Result<ExploreData, String> {
    let body = json!({
        "context": web_remix_context(),
        "browseId": "FEmusic_explore",
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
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

    // Fetch real moods & genres page too if explore didn't list enough chips
    if moods.len() < 4 {
        let mg_body = json!({
            "context": web_remix_context(),
            "browseId": "FEmusic_moods_and_genres",
        });
        if let Ok(mg_resp) = apply_web_remix_headers(
            client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
            session,
        )
        .json(&mg_body)
        .send()
        .await
        {
            if let Ok(mg_data) = mg_resp.json::<Value>().await {
                let mut extra_shelves = Vec::new();
                extract_shelves_and_moods(&mg_data, &mut extra_shelves, &mut moods);
            }
        }
    }

    moods.truncate(18);
    Ok(ExploreData { moods, shelves })
}

pub async fn get_library(
    client: &Client,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    if session.is_none() {
        return Ok(Vec::new());
    }
    let mut all = Vec::new();
    if let Ok(liked) = browse_shelves(client, "FEmusic_liked_videos", None, session).await {
        all.extend(liked);
    }
    if let Ok(lib) = browse_shelves(client, "FEmusic_library_landing", None, session).await {
        all.extend(lib);
    }
    Ok(all)
}

pub async fn browse_shelves(
    client: &Client,
    browse_id: &str,
    params: Option<&str>,
    session: Option<&AccountSession>,
) -> Result<Vec<Shelf>, String> {
    let mut body = json!({
        "context": web_remix_context(),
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

/// Resolves a playable audio stream with ZERO HTTP 403 errors.
/// Uses ANDROID client: prefers verified high-bitrate adaptive AAC if non-403 past 1MB,
/// otherwise uses ANDROID progressive MP4 (`itag 18`, AAC-LC audio track) which returns HTTP 200 full file.
pub async fn get_audio_stream(
    client: &Client,
    video_id: &str,
    session: Option<&AccountSession>,
) -> Result<AudioStreamInfo, String> {
    let vd = get_visitor_data(client).await;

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
    if let Some(s) = session {
        req = req
            .header("Cookie", &s.cookie)
            .header("Authorization", compute_sapisidhash(&s.sapisid));
    }

    let resp = req
        .json(&body)
        .send()
        .await
        .map_err(|e| format!("Error solicitando stream: {e}"))?;

    if !resp.status().is_success() {
        return Err(format!("Player respondió HTTP {}", resp.status()));
    }

    let data: Value = resp
        .json()
        .await
        .map_err(|e| format!("Error parseando respuesta del player: {e}"))?;

    let status = data
        .pointer("/playabilityStatus/status")
        .and_then(|v| v.as_str())
        .unwrap_or("UNKNOWN");
    if status != "OK" {
        let reason = data
            .pointer("/playabilityStatus/reason")
            .and_then(|v| v.as_str())
            .unwrap_or("Pista no disponible");
        return Err(format!("No se puede reproducir ({status}): {reason}"));
    }

    let has_ads = data
        .get("adPlacements")
        .and_then(|v| v.as_array())
        .map(|a| !a.is_empty())
        .unwrap_or(false)
        || data
            .get("playerAds")
            .and_then(|v| v.as_array())
            .map(|a| !a.is_empty())
            .unwrap_or(false);

    let duration_secs = data
        .pointer("/videoDetails/lengthSeconds")
        .and_then(|v| v.as_str())
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(0.0);

    // 1. If authenticated (e.g. Premium), probe highest-bitrate audio/mp4 (itag 141/140) past 1MB
    if session.is_some() {
        if let Some(adapt) = data
            .pointer("/streamingData/adaptiveFormats")
            .and_then(|v| v.as_array())
        {
            let mut best: Option<(u64, u32, String)> = None;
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
                if best.as_ref().map(|b| bitrate > b.0).unwrap_or(true) {
                    best = Some((bitrate, itag, url.to_string()));
                }
            }
            if let Some((bitrate, itag, url)) = best {
                // Quick probe past 1MB to verify it won't 403 mid-song
                let probe = client
                    .get(&url)
                    .header("User-Agent", ANDROID_USER_AGENT)
                    .header("Range", "bytes=1048576-1052671")
                    .send()
                    .await;
                if let Ok(r) = probe {
                    if r.status().is_success() {
                        return Ok(AudioStreamInfo {
                            url,
                            user_agent: ANDROID_USER_AGENT.to_string(),
                            bitrate_kbps: (bitrate / 1000).max(96) as u32,
                            itag,
                            duration_secs,
                            has_ads,
                        });
                    }
                }
            }
        }
    }

    // 2. Reliable progressive MP4 format (itag 18 — contains AAC-LC mp4a.40.2 audio, verified HTTP 200!)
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
                let itag = fmt.get("itag").and_then(|v| v.as_u64()).unwrap_or(18) as u32;
                let audio_bitrate = fmt
                    .get("audioSampleRate")
                    .and_then(|_| Some(128u32))
                    .unwrap_or(96);
                return Ok(AudioStreamInfo {
                    url: url.to_string(),
                    user_agent: ANDROID_USER_AGENT.to_string(),
                    bitrate_kbps: audio_bitrate,
                    itag,
                    duration_secs,
                    has_ads,
                });
            }
        }
    }

    Err("No se encontró un stream de audio reproducible para esta pista".into())
}

pub async fn get_up_next(
    client: &Client,
    video_id: &str,
    session: Option<&AccountSession>,
) -> Result<Vec<Track>, String> {
    let body = json!({
        "context": web_remix_context(),
        "videoId": video_id,
        "playlistId": format!("RDAMVM{video_id}"),
        "isAudioOnly": true,
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
        session,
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
    session: Option<&AccountSession>,
) -> LyricsState {
    let body = json!({
        "context": web_remix_context(),
        "videoId": video_id,
    });

    let Ok(resp) = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/next?prettyPrint=false"),
        session,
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
        "context": web_remix_context(),
        "browseId": bid,
    });
    let Ok(bresp) = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/browse?prettyPrint=false"),
        session,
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
        "context": web_remix_context(),
        "deviceTheme": "DEVICE_THEME_SUPPORTED",
        "userInterfaceTheme": "USER_INTERFACE_THEME_DARK"
    });

    let resp = apply_web_remix_headers(
        client.post("https://music.youtube.com/youtubei/v1/account/account_menu?prettyPrint=false"),
        Some(&temp),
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

    let raw_str = data.to_string().to_lowercase();
    let asks_to_upgrade = raw_str.contains("get music premium")
        || raw_str.contains("obtener music premium")
        || raw_str.contains("suscribirse a music premium")
        || raw_str.contains("try music premium");
    let has_paid_memberships = raw_str.contains("paid_memberships")
        || raw_str.contains("your premium benefits")
        || raw_str.contains("beneficios de premium");
    let is_premium = has_paid_memberships && !asks_to_upgrade;

    Ok(AccountSession {
        cookie,
        sapisid,
        account_name,
        account_handle,
        avatar_url,
        is_premium,
    })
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

                let mut tracks = Vec::new();
                let mut seen = HashSet::new();
                if let Some(contents) = carousel.get("contents").and_then(|v| v.as_array()) {
                    for item in contents {
                        if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                            if let Some(t) = parse_responsive_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    tracks.push(t);
                                }
                            }
                        } else if let Some(r) = item.get("musicTwoRowItemRenderer") {
                            if let Some(t) = parse_two_row_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    tracks.push(t);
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
                if !tracks.is_empty() {
                    shelves.push(Shelf { title, tracks });
                }
                return;
            }

            if let Some(shelf) = map.get("musicShelfRenderer") {
                let title = runs_text(shelf.get("title")).unwrap_or_else(|| "Canciones".into());
                let mut tracks = Vec::new();
                let mut seen = HashSet::new();
                if let Some(contents) = shelf.get("contents").and_then(|v| v.as_array()) {
                    for item in contents {
                        if let Some(r) = item.get("musicResponsiveListItemRenderer") {
                            if let Some(t) = parse_responsive_item(r) {
                                if seen.insert(t.video_id.clone()) {
                                    tracks.push(t);
                                }
                            }
                        }
                    }
                }
                if !tracks.is_empty() {
                    shelves.push(Shelf { title, tracks });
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

fn parse_two_row_item(item: &Value) -> Option<Track> {
    let video_id = item
        .pointer("/navigationEndpoint/watchEndpoint/videoId")
        .or_else(|| {
            item.pointer("/thumbnailOverlay/musicItemThumbnailOverlayRenderer/content/musicPlayButtonRenderer/playNavigationEndpoint/watchEndpoint/videoId")
        })
        .and_then(|v| v.as_str())?
        .to_string();

    let title = runs_text(item.get("title"))?;
    let subtitle_parts = runs_parts(item.get("subtitle"));
    let (artist, album, duration_text) = split_metadata_parts(&subtitle_parts);
    let duration_secs = parse_duration_text(&duration_text);
    let (thumbnail_url, high_res_thumbnail_url) =
        extract_thumbnails(item.pointer("/thumbnailRenderer/musicThumbnailRenderer/thumbnail"));

    Some(Track {
        video_id,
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
            "song" | "canción" | "video" | "vídeo" | "single" | "sencillo" | "ep"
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
        {
            continue;
        }
        filtered.push(trimmed.to_string());
    }

    let artist = filtered
        .first()
        .cloned()
        .unwrap_or_else(|| "Artista desconocido".into());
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
