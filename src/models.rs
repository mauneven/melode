use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum NavTab {
    Home,
    Explore,
    Library,
    Search,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SearchFilter {
    Songs,
    All,
    Albums,
    Playlists,
}

impl SearchFilter {
    pub fn label(&self) -> &'static str {
        match self {
            SearchFilter::Songs => "Canciones",
            SearchFilter::All => "Todo",
            SearchFilter::Albums => "Álbumes",
            SearchFilter::Playlists => "Playlists",
        }
    }

    pub fn innertube_params(&self) -> Option<&'static str> {
        match self {
            SearchFilter::Songs => Some("EgWKAQIIAWoKEAkQBRAKEAMQBA%3D%3D"),
            SearchFilter::All => None,
            SearchFilter::Albums => Some("EgWKAQIYAWoKEAkQBRAKEAMQBA%3D%3D"),
            SearchFilter::Playlists => Some("EgeKAQQoAEABagoQCRADEAoQBRAE"),
        }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct Track {
    pub video_id: String,
    pub title: String,
    pub artist: String,
    pub album: Option<String>,
    pub duration_secs: f64,
    pub duration_text: String,
    pub thumbnail_url: String,
    pub high_res_thumbnail_url: String,
    pub is_explicit: bool,
}

#[derive(Debug, Clone)]
pub struct AudioStreamInfo {
    pub url: String,
    pub user_agent: String,
    pub bitrate_kbps: u32,
    pub itag: u32,
    pub duration_secs: f64,
    pub has_ads: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub struct LyricLine {
    pub time_secs: f64,
    pub text: String,
}

#[derive(Debug, Clone, PartialEq)]
pub enum LyricsState {
    Idle,
    Loading,
    Synced(Vec<LyricLine>),
    Plain(Vec<String>),
    Instrumental,
    NotFound,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct AccountSession {
    pub cookie: String,
    pub sapisid: String,
    pub account_name: String,
    pub account_handle: String,
    pub avatar_url: Option<String>,
    pub is_premium: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub enum PlaybackStatus {
    Stopped,
    Loading,
    Playing,
    Paused,
    Error(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RepeatMode {
    Off,
    All,
    One,
}

impl RepeatMode {
    pub fn next(self) -> Self {
        match self {
            RepeatMode::Off => RepeatMode::All,
            RepeatMode::All => RepeatMode::One,
            RepeatMode::One => RepeatMode::Off,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum MediaKeyEvent {
    Play,
    Pause,
    Toggle,
    Next,
    Previous,
    Stop,
}

pub fn format_time(secs: f64) -> String {
    let total = secs.max(0.0).floor() as u64;
    let h = total / 3600;
    let m = (total % 3600) / 60;
    let s = total % 60;
    if h > 0 {
        format!("{h}:{m:02}:{s:02}")
    } else {
        format!("{m}:{s:02}")
    }
}

pub fn parse_duration_text(text: &str) -> f64 {
    let parts: Vec<f64> = text
        .trim()
        .split(':')
        .filter_map(|p| p.parse::<f64>().ok())
        .collect();
    match parts.as_slice() {
        [m, s] => m * 60.0 + s,
        [h, m, s] => h * 3600.0 + m * 60.0 + s,
        _ => 0.0,
    }
}
