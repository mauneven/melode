use crate::models::{LyricLine, LyricsState};
use reqwest::Client;
use serde::Deserialize;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct LrcLibResponse {
    instrumental: Option<bool>,
    synced_lyrics: Option<String>,
    plain_lyrics: Option<String>,
}

/// Fetches synced lyrics from LRCLIB (exact match first, then fuzzy search with cleaned title).
pub async fn fetch_synced_lyrics(
    client: &Client,
    title: &str,
    artist: &str,
    duration_secs: f64,
) -> LyricsState {
    let clean_title = clean_track_title(title);
    let clean_artist = clean_artist_name(artist);

    // 1. Exact lookup via /api/get
    let mut url = format!(
        "https://lrclib.net/api/get?track_name={}&artist_name={}",
        urlencoding::encode(&clean_title),
        urlencoding::encode(&clean_artist)
    );
    if duration_secs > 10.0 {
        url.push_str(&format!("&duration={}", duration_secs.round() as u64));
    }

    if let Ok(resp) = client
        .get(&url)
        .header("User-Agent", "Melos/0.1.0 (https://github.com/mauneven/melos)")
        .send()
        .await
    {
        if resp.status().is_success() {
            if let Ok(data) = resp.json::<LrcLibResponse>().await {
                if let Some(state) = interpret_lrclib(data) {
                    return state;
                }
            }
        }
    }

    // 2. Fuzzy search fallback via /api/search
    let q = format!("{clean_artist} {clean_title}");
    let search_url = format!(
        "https://lrclib.net/api/search?q={}",
        urlencoding::encode(&q)
    );
    if let Ok(resp) = client
        .get(&search_url)
        .header("User-Agent", "Melos/0.1.0 (https://github.com/mauneven/melos)")
        .send()
        .await
    {
        if resp.status().is_success() {
            if let Ok(list) = resp.json::<Vec<LrcLibResponse>>().await {
                // Prefer synced lyrics first
                for item in &list {
                    if let Some(ref synced) = item.synced_lyrics {
                        let parsed = parse_lrc(synced);
                        if !parsed.is_empty() {
                            return LyricsState::Synced(parsed);
                        }
                    }
                }
                for item in list {
                    if let Some(state) = interpret_lrclib(item) {
                        return state;
                    }
                }
            }
        }
    }

    LyricsState::NotFound
}

fn interpret_lrclib(data: LrcLibResponse) -> Option<LyricsState> {
    if data.instrumental == Some(true) {
        return Some(LyricsState::Instrumental);
    }
    if let Some(synced) = data.synced_lyrics {
        let lines = parse_lrc(&synced);
        if !lines.is_empty() {
            return Some(LyricsState::Synced(lines));
        }
    }
    if let Some(plain) = data.plain_lyrics {
        let lines: Vec<String> = plain
            .lines()
            .map(|l| l.trim().to_string())
            .filter(|l| !l.is_empty())
            .collect();
        if !lines.is_empty() {
            return Some(LyricsState::Plain(lines));
        }
    }
    None
}

/// Parses standard LRC format `[mm:ss.xx] Lyric text` (supports multiple tags per line).
pub fn parse_lrc(lrc: &str) -> Vec<LyricLine> {
    let mut lines = Vec::new();
    for raw_line in lrc.lines() {
        let mut rest = raw_line.trim();
        let mut timestamps = Vec::new();

        while rest.starts_with('[') {
            if let Some(end) = rest.find(']') {
                let tag = &rest[1..end];
                if let Some(ts) = parse_lrc_timestamp(tag) {
                    timestamps.push(ts);
                }
                rest = rest[end + 1..].trim_start();
            } else {
                break;
            }
        }

        let text = rest.trim().to_string();
        if !timestamps.is_empty() && !text.is_empty() {
            for ts in timestamps {
                lines.push(LyricLine {
                    time_secs: ts,
                    text: text.clone(),
                });
            }
        }
    }

    lines.sort_by(|a, b| {
        a.time_secs
            .partial_cmp(&b.time_secs)
            .unwrap_or(std::cmp::Ordering::Equal)
    });
    lines
}

fn parse_lrc_timestamp(tag: &str) -> Option<f64> {
    let (m_str, s_str) = tag.split_once(':')?;
    let minutes: f64 = m_str.trim().parse().ok()?;
    let seconds: f64 = s_str.trim().parse().ok()?;
    Some(minutes * 60.0 + seconds)
}

fn clean_track_title(title: &str) -> String {
    let mut s = title.to_string();
    for marker in [
        "(Official Video)",
        "(Official Audio)",
        "(Official Music Video)",
        "(Lyrics)",
        "(Lyric Video)",
        "(Audio)",
        "[Official Video]",
        "[Official Audio]",
        "[Lyrics]",
        "(feat.",
        "(ft.",
        "(with ",
    ] {
        if let Some(idx) = s.to_lowercase().find(&marker.to_lowercase()) {
            s.truncate(idx);
        }
    }
    s.trim().to_string()
}

fn clean_artist_name(artist: &str) -> String {
    artist
        .split([',', '&', '•'])
        .next()
        .unwrap_or(artist)
        .replace(" - Topic", "")
        .trim()
        .to_string()
}

/// Returns the active lyric index for the current playback position.
pub fn active_lyric_index(lines: &[LyricLine], position_secs: f64) -> Option<usize> {
    if lines.is_empty() {
        return None;
    }
    // Slight lookahead (0.15s) makes lyric transitions feel snappy and musical
    let pos = position_secs + 0.15;
    let mut active = None;
    for (i, line) in lines.iter().enumerate() {
        if line.time_secs <= pos {
            active = Some(i);
        } else {
            break;
        }
    }
    active
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_synced_lrc_and_tracks_active_line() {
        let raw = "[00:10.50] First line\n[00:25.00][01:02.25] Chorus line\n[00:40.00] Second verse";
        let lines = parse_lrc(raw);
        assert_eq!(lines.len(), 4);
        assert_eq!(lines[0].text, "First line");
        assert_eq!(lines[1].text, "Chorus line");
        assert_eq!(lines[2].text, "Second verse");
        assert_eq!(lines[3].text, "Chorus line");
        assert_eq!(active_lyric_index(&lines, 5.0), None);
        assert_eq!(active_lyric_index(&lines, 10.5), Some(0));
        assert_eq!(active_lyric_index(&lines, 30.0), Some(1));
        assert_eq!(active_lyric_index(&lines, 65.0), Some(3));
    }
}
