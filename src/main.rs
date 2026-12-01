#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod audio;
mod auth;
mod innertube;
mod lyrics;
mod models;
mod ui;
mod win11;

use crate::audio::AudioEngine;
use crate::lyrics::active_lyric_index;
use crate::models::{
    AccountSession, AudioStreamInfo, LyricsState, MediaKeyEvent, NavTab, PlaybackStatus,
    RepeatMode, SearchFilter, Track,
};
use crate::ui::content_panel::{self, ContentViewProps};
use crate::ui::player_panel::{self, PlayerSubView, PlayerViewProps};
use crate::ui::theme;
use crate::win11::SmtcController;

use iced::widget::{container, image, row, scrollable, stack};
use iced::{Color, Element, Length, Size, Subscription, Task, Theme, window};
use raw_window_handle::RawWindowHandle;
use reqwest::Client;
use std::collections::{HashMap, HashSet};
use std::time::Duration;
use tokio::sync::mpsc::{UnboundedReceiver, UnboundedSender, unbounded_channel};

fn main() -> iced::Result {
    iced::application("Melos — YouTube Music", MelosApp::update, MelosApp::view)
        .theme(MelosApp::theme)
        .style(MelosApp::style)
        .subscription(MelosApp::subscription)
        .window(window::Settings {
            size: Size::new(1260.0, 800.0),
            min_size: Some(Size::new(920.0, 620.0)),
            transparent: true,
            ..Default::default()
        })
        .run_with(MelosApp::new)
}

#[derive(Debug, Clone)]
pub enum Message {
    WindowReady(Option<isize>),
    Tick,

    // Navigation & Search
    SelectTab(NavTab),
    SearchQueryChanged(String),
    SubmitSearch,
    QuickSearch(String),
    ChangeSearchFilter(SearchFilter),
    SearchCompleted(Result<Vec<Track>, String>),

    // Playback
    PlayTrack(Track),
    PlayFromQueue(usize),
    StreamResolved(u64, Track, Result<AudioStreamInfo, String>),
    AudioLoaded(u64, Result<f64, String>),
    UpNextLoaded(String, Vec<Track>),
    TogglePlayPause,
    NextTrack,
    PrevTrack,
    SeekChanged(f64),
    SeekReleased,
    SeekDirect(f64),
    VolumeChanged(f32),
    ToggleMute,
    ToggleShuffle,
    CycleRepeat,
    TogglePlayerSubView(PlayerSubView),

    // Lyrics & Thumbnails
    LyricsLoaded(String, LyricsState),
    ImageLoaded(String, Option<Vec<u8>>),

    // Account Sign In / Sign Out
    OpenSignInModal,
    CloseSignInModal,
    OpenYouTubeMusicBrowser,
    SignInInputChanged(String),
    SubmitSignIn,
    SignInCompleted(Result<AccountSession, String>),
    SignOut,
}

struct MelosApp {
    client: Client,
    audio: AudioEngine,
    smtc: Option<SmtcController>,
    media_key_tx: UnboundedSender<MediaKeyEvent>,
    media_key_rx: UnboundedReceiver<MediaKeyEvent>,

    // Navigation & Search
    active_tab: NavTab,
    search_query: String,
    search_filter: SearchFilter,
    is_searching: bool,
    search_error: Option<String>,
    search_results: Vec<Track>,

    // Playback state
    current_track: Option<Track>,
    queue: Vec<Track>,
    queue_index: Option<usize>,
    recent_tracks: Vec<Track>,
    status: PlaybackStatus,
    active_gen: u64,
    position_secs: f64,
    duration_secs: f64,
    seeking_value: Option<f64>,
    volume: f32,
    muted: bool,
    shuffle: bool,
    repeat: RepeatMode,
    bitrate_kbps: Option<u32>,
    has_ads: bool,

    // Player UI & Synced Lyrics animation
    player_sub_view: PlayerSubView,
    lyrics: LyricsState,
    lyrics_scroll_id: scrollable::Id,
    lyrics_scroll_current_y: f32,
    lyrics_last_active_idx: Option<usize>,
    pulse_phase: f32,

    // Image cache
    images: HashMap<String, image::Handle>,
    in_flight_images: HashSet<String>,

    // Account session
    session: Option<AccountSession>,
    show_sign_in_modal: bool,
    sign_in_input: String,
    signing_in: bool,
    sign_in_error: Option<String>,
}

impl MelosApp {
    fn new() -> (Self, Task<Message>) {
        let client = Client::builder()
            .timeout(Duration::from_secs(20))
            .build()
            .unwrap_or_else(|_| Client::new());

        let audio = AudioEngine::new();
        let init_status = if let Some(err) = audio.init_error() {
            PlaybackStatus::Error(err.to_string())
        } else {
            PlaybackStatus::Stopped
        };

        let (media_key_tx, media_key_rx) = unbounded_channel();
        let saved_session = auth::load_saved_session();

        let app = Self {
            client,
            audio,
            smtc: None,
            media_key_tx,
            media_key_rx,

            active_tab: NavTab::Home,
            search_query: String::new(),
            search_filter: SearchFilter::Songs,
            is_searching: false,
            search_error: None,
            search_results: Vec::new(),

            current_track: None,
            queue: Vec::new(),
            queue_index: None,
            recent_tracks: Vec::new(),
            status: init_status,
            active_gen: 0,
            position_secs: 0.0,
            duration_secs: 0.0,
            seeking_value: None,
            volume: 0.85,
            muted: false,
            shuffle: false,
            repeat: RepeatMode::Off,
            bitrate_kbps: None,
            has_ads: false,

            player_sub_view: PlayerSubView::Cover,
            lyrics: LyricsState::Idle,
            lyrics_scroll_id: scrollable::Id::unique(),
            lyrics_scroll_current_y: 0.0,
            lyrics_last_active_idx: None,
            pulse_phase: 0.0,

            images: HashMap::new(),
            in_flight_images: HashSet::new(),

            session: saved_session,
            show_sign_in_modal: false,
            sign_in_input: String::new(),
            signing_in: false,
            sign_in_error: None,
        };

        // Grab native HWND to apply Windows 11 Mica backdrop + SMTC media keys
        let init_window_task = window::get_latest().and_then(|id| {
            window::run_with_handle(id, |handle| {
                let raw = match handle.as_raw() {
                    RawWindowHandle::Win32(h) => Some(h.hwnd.get()),
                    _ => None,
                };
                Message::WindowReady(raw)
            })
        });

        (app, init_window_task)
    }

    fn theme(&self) -> Theme {
        Theme::Dark
    }

    fn style(&self, _theme: &Theme) -> iced::daemon::Appearance {
        iced::daemon::Appearance {
            background_color: Color::TRANSPARENT,
            text_color: theme::TEXT_PRIMARY,
        }
    }

    fn subscription(&self) -> Subscription<Message> {
        // ~30 FPS lightweight tick for smooth progress, animated synced lyrics, and SMTC keys
        iced::time::every(Duration::from_millis(33)).map(|_| Message::Tick)
    }

    fn update(&mut self, message: Message) -> Task<Message> {
        match message {
            Message::WindowReady(Some(hwnd)) => {
                win11::apply_windows11_mica(hwnd);
                self.smtc = Some(SmtcController::new(hwnd, self.media_key_tx.clone()));
                Task::none()
            }
            Message::WindowReady(None) => Task::none(),

            Message::Tick => {
                self.pulse_phase = (self.pulse_phase + 0.08) % std::f32::consts::TAU;

                // Drain hardware Windows 11 SMTC media keys
                let mut tasks = Vec::new();
                while let Ok(ev) = self.media_key_rx.try_recv() {
                    let msg = match ev {
                        MediaKeyEvent::Play => Some(Message::TogglePlayPause),
                        MediaKeyEvent::Pause => Some(Message::TogglePlayPause),
                        MediaKeyEvent::Toggle => Some(Message::TogglePlayPause),
                        MediaKeyEvent::Next => Some(Message::NextTrack),
                        MediaKeyEvent::Previous => Some(Message::PrevTrack),
                        MediaKeyEvent::Stop => {
                            self.audio.stop();
                            self.status = PlaybackStatus::Stopped;
                            None
                        }
                    };
                    if let Some(m) = msg {
                        tasks.push(self.update(m));
                    }
                }

                // Update live playback position
                if matches!(self.status, PlaybackStatus::Playing | PlaybackStatus::Paused) {
                    if self.seeking_value.is_none() {
                        self.position_secs = self.audio.position_secs();
                    }
                    let d = self.audio.duration_secs();
                    if d > 0.0 {
                        self.duration_secs = d;
                    }
                }

                // Handle track completion
                if self.audio.take_track_ended() {
                    match self.repeat {
                        RepeatMode::One => {
                            self.audio.seek(0.0);
                            self.audio.play();
                            self.position_secs = 0.0;
                            self.status = PlaybackStatus::Playing;
                        }
                        _ => {
                            tasks.push(self.update(Message::NextTrack));
                        }
                    }
                }

                // Smooth animated auto-scroll for synced lyrics
                if self.player_sub_view == PlayerSubView::Lyrics {
                    if let LyricsState::Synced(ref lines) = self.lyrics {
                        if let Some(idx) = active_lyric_index(lines, self.position_secs) {
                            let target_y = ((idx as f32) * 52.0 - 110.0).max(0.0);
                            let delta = target_y - self.lyrics_scroll_current_y;
                            if delta.abs() > 0.8 || self.lyrics_last_active_idx != Some(idx) {
                                self.lyrics_last_active_idx = Some(idx);
                                self.lyrics_scroll_current_y += delta * 0.16;
                                tasks.push(scrollable::scroll_to(
                                    self.lyrics_scroll_id.clone(),
                                    scrollable::AbsoluteOffset {
                                        x: 0.0,
                                        y: self.lyrics_scroll_current_y,
                                    },
                                ));
                            }
                        }
                    }
                }

                Task::batch(tasks)
            }

            Message::SelectTab(tab) => {
                self.active_tab = tab;
                Task::none()
            }

            Message::SearchQueryChanged(q) => {
                self.search_query = q;
                Task::none()
            }

            Message::QuickSearch(q) => {
                self.search_query = q;
                self.search_filter = SearchFilter::Songs;
                self.trigger_search()
            }

            Message::SubmitSearch => self.trigger_search(),

            Message::ChangeSearchFilter(f) => {
                self.search_filter = f;
                if !self.search_query.trim().is_empty() {
                    self.trigger_search()
                } else {
                    Task::none()
                }
            }

            Message::SearchCompleted(res) => {
                self.is_searching = false;
                match res {
                    Ok(tracks) => {
                        self.search_error = None;
                        let urls: Vec<String> = tracks
                            .iter()
                            .map(|t| t.thumbnail_url.clone())
                            .filter(|u| !u.is_empty())
                            .collect();
                        self.search_results = tracks;
                        self.fetch_images(urls)
                    }
                    Err(e) => {
                        self.search_error = Some(e);
                        Task::none()
                    }
                }
            }

            Message::PlayTrack(track) => {
                // Start a fresh queue rooted at this track and fetch YouTube Music Up Next radio
                self.queue = vec![track.clone()];
                self.queue_index = Some(0);
                let play_task = self.start_playing_track(track.clone());

                let client = self.client.clone();
                let vid = track.video_id.clone();
                let session = self.session.clone();
                let up_next_task = Task::perform(
                    async move {
                        let list = innertube::get_up_next(&client, &vid, session.as_ref())
                            .await
                            .unwrap_or_default();
                        (vid, list)
                    },
                    |(vid, list)| Message::UpNextLoaded(vid, list),
                );

                Task::batch([play_task, up_next_task])
            }

            Message::PlayFromQueue(idx) => {
                if let Some(track) = self.queue.get(idx).cloned() {
                    self.queue_index = Some(idx);
                    self.start_playing_track(track)
                } else {
                    Task::none()
                }
            }

            Message::UpNextLoaded(root_vid, tracks) => {
                if self
                    .current_track
                    .as_ref()
                    .map(|t| t.video_id == root_vid)
                    .unwrap_or(false)
                {
                    let mut urls = Vec::new();
                    for t in tracks {
                        if !self.queue.iter().any(|q| q.video_id == t.video_id) {
                            if !t.thumbnail_url.is_empty() {
                                urls.push(t.thumbnail_url.clone());
                            }
                            self.queue.push(t);
                        }
                    }
                    return self.fetch_images(urls);
                }
                Task::none()
            }

            Message::StreamResolved(gen, track, res) => {
                if gen != self.active_gen {
                    return Task::none();
                }
                match res {
                    Ok(stream) => {
                        self.bitrate_kbps = Some(stream.bitrate_kbps);
                        self.has_ads = stream.has_ads;
                        if stream.duration_secs > 0.0 {
                            self.duration_secs = stream.duration_secs;
                        }
                        self.status = PlaybackStatus::Playing;
                        if let Some(smtc) = self.smtc.as_mut() {
                            smtc.update_metadata(&track);
                            smtc.update_playback(&self.status, 0.0);
                        }

                        let handle = self.audio.spawn_stream_load(
                            self.client.clone(),
                            stream.url,
                            stream.user_agent,
                            gen,
                        );
                        Task::perform(
                            async move {
                                match handle.await {
                                    Ok(r) => r,
                                    Err(e) => Err(format!("Error interno de audio: {e}")),
                                }
                            },
                            move |r| Message::AudioLoaded(gen, r),
                        )
                    }
                    Err(err) => {
                        self.status = PlaybackStatus::Error(err);
                        Task::none()
                    }
                }
            }

            Message::AudioLoaded(gen, res) => {
                if gen != self.active_gen {
                    return Task::none();
                }
                match res {
                    Ok(secs) => {
                        if secs > 0.0 {
                            self.duration_secs = secs;
                        }
                    }
                    Err(err) => {
                        self.status = PlaybackStatus::Error(err);
                    }
                }
                Task::none()
            }

            Message::TogglePlayPause => {
                match self.status {
                    PlaybackStatus::Playing => {
                        self.audio.pause();
                        self.status = PlaybackStatus::Paused;
                    }
                    PlaybackStatus::Paused => {
                        self.audio.play();
                        self.status = PlaybackStatus::Playing;
                    }
                    PlaybackStatus::Stopped => {
                        if let Some(t) = self.current_track.clone() {
                            return self.start_playing_track(t);
                        }
                    }
                    _ => {}
                }
                if let Some(smtc) = self.smtc.as_mut() {
                    smtc.update_playback(&self.status, self.position_secs);
                }
                Task::none()
            }

            Message::NextTrack => {
                if self.queue.is_empty() {
                    return Task::none();
                }
                let next_idx = if self.shuffle && self.queue.len() > 1 {
                    let cur = self.queue_index.unwrap_or(0);
                    let seed = std::time::SystemTime::now()
                        .duration_since(std::time::UNIX_EPOCH)
                        .unwrap_or_default()
                        .subsec_nanos() as usize;
                    let candidate = seed % self.queue.len();
                    if candidate == cur {
                        (cur + 1) % self.queue.len()
                    } else {
                        candidate
                    }
                } else if let Some(cur) = self.queue_index {
                    if cur + 1 < self.queue.len() {
                        cur + 1
                    } else if self.repeat == RepeatMode::All {
                        0
                    } else {
                        self.audio.pause();
                        self.status = PlaybackStatus::Paused;
                        return Task::none();
                    }
                } else {
                    0
                };

                self.queue_index = Some(next_idx);
                let track = self.queue[next_idx].clone();
                self.start_playing_track(track)
            }

            Message::PrevTrack => {
                if self.position_secs > 3.0 {
                    self.audio.seek(0.0);
                    self.position_secs = 0.0;
                    return Task::none();
                }
                if let Some(cur) = self.queue_index {
                    let prev_idx = if cur > 0 {
                        cur - 1
                    } else if self.repeat == RepeatMode::All && !self.queue.is_empty() {
                        self.queue.len() - 1
                    } else {
                        0
                    };
                    if let Some(track) = self.queue.get(prev_idx).cloned() {
                        self.queue_index = Some(prev_idx);
                        return self.start_playing_track(track);
                    }
                }
                Task::none()
            }

            Message::SeekChanged(val) => {
                self.seeking_value = Some(val);
                Task::none()
            }

            Message::SeekReleased => {
                if let Some(val) = self.seeking_value.take() {
                    self.audio.seek(val);
                    self.position_secs = val;
                    if let Some(smtc) = self.smtc.as_mut() {
                        smtc.update_playback(&self.status, val);
                    }
                }
                Task::none()
            }

            Message::SeekDirect(secs) => {
                self.audio.seek(secs);
                self.position_secs = secs;
                if matches!(self.status, PlaybackStatus::Paused) {
                    self.audio.play();
                    self.status = PlaybackStatus::Playing;
                }
                if let Some(smtc) = self.smtc.as_mut() {
                    smtc.update_playback(&self.status, secs);
                }
                Task::none()
            }

            Message::VolumeChanged(v) => {
                self.volume = v.clamp(0.0, 1.0);
                self.muted = self.volume <= 0.001;
                self.audio.set_volume(if self.muted { 0.0 } else { self.volume });
                Task::none()
            }

            Message::ToggleMute => {
                self.muted = !self.muted;
                self.audio
                    .set_volume(if self.muted { 0.0 } else { self.volume });
                Task::none()
            }

            Message::ToggleShuffle => {
                self.shuffle = !self.shuffle;
                Task::none()
            }

            Message::CycleRepeat => {
                self.repeat = self.repeat.next();
                Task::none()
            }

            Message::TogglePlayerSubView(target) => {
                if self.player_sub_view == target {
                    self.player_sub_view = PlayerSubView::Cover;
                } else {
                    self.player_sub_view = target;
                    self.lyrics_last_active_idx = None;
                }
                Task::none()
            }

            Message::LyricsLoaded(vid, state) => {
                if self
                    .current_track
                    .as_ref()
                    .map(|t| t.video_id == vid)
                    .unwrap_or(false)
                {
                    self.lyrics = state;
                    self.lyrics_scroll_current_y = 0.0;
                    self.lyrics_last_active_idx = None;
                }
                Task::none()
            }

            Message::ImageLoaded(url, bytes_opt) => {
                self.in_flight_images.remove(&url);
                if let Some(bytes) = bytes_opt {
                    self.images.insert(url, image::Handle::from_bytes(bytes));
                }
                Task::none()
            }

            Message::OpenSignInModal => {
                self.show_sign_in_modal = true;
                self.sign_in_error = None;
                Task::none()
            }

            Message::CloseSignInModal => {
                self.show_sign_in_modal = false;
                self.sign_in_input.clear();
                self.sign_in_error = None;
                Task::none()
            }

            Message::OpenYouTubeMusicBrowser => {
                let _ = open::that("https://music.youtube.com");
                Task::none()
            }

            Message::SignInInputChanged(val) => {
                self.sign_in_input = val;
                Task::none()
            }

            Message::SubmitSignIn => {
                match auth::parse_cookie_input(&self.sign_in_input) {
                    Ok((cookie, sapisid)) => {
                        self.signing_in = true;
                        self.sign_in_error = None;
                        let client = self.client.clone();
                        Task::perform(
                            async move { innertube::verify_account(&client, cookie, sapisid).await },
                            Message::SignInCompleted,
                        )
                    }
                    Err(e) => {
                        self.sign_in_error = Some(e);
                        Task::none()
                    }
                }
            }

            Message::SignInCompleted(res) => {
                self.signing_in = false;
                match res {
                    Ok(session) => {
                        if let Err(e) = auth::save_session(&session) {
                            self.sign_in_error = Some(e);
                            return Task::none();
                        }
                        self.session = Some(session);
                        self.show_sign_in_modal = false;
                        self.sign_in_input.clear();
                        self.sign_in_error = None;
                        Task::none()
                    }
                    Err(e) => {
                        self.sign_in_error = Some(e);
                        Task::none()
                    }
                }
            }

            Message::SignOut => {
                auth::clear_saved_session();
                self.session = None;
                Task::none()
            }
        }
    }

    fn view(&self) -> Element<'_, Message> {
        let left = player_panel::view(PlayerViewProps {
            current_track: self.current_track.as_ref(),
            status: &self.status,
            position_secs: self.position_secs,
            duration_secs: self.duration_secs,
            seeking_value: self.seeking_value,
            volume: self.volume,
            muted: self.muted,
            shuffle: self.shuffle,
            repeat: self.repeat,
            sub_view: self.player_sub_view,
            lyrics: &self.lyrics,
            lyrics_scroll_id: self.lyrics_scroll_id.clone(),
            queue: &self.queue,
            queue_index: self.queue_index,
            bitrate_kbps: self.bitrate_kbps,
            is_premium: self.session.as_ref().map(|s| s.is_premium).unwrap_or(false),
            has_ads: self.has_ads,
            images: &self.images,
            pulse_phase: self.pulse_phase,
        });

        let right = content_panel::view(ContentViewProps {
            active_tab: &self.active_tab,
            search_query: &self.search_query,
            search_filter: self.search_filter,
            is_searching: self.is_searching,
            search_error: self.search_error.as_deref(),
            search_results: &self.search_results,
            recent_tracks: &self.recent_tracks,
            current_video_id: self.current_track.as_ref().map(|t| t.video_id.as_str()),
            session: self.session.as_ref(),
            images: &self.images,
        });

        let main_layout = container(row![left, right].spacing(14).height(Length::Fill))
            .width(Length::Fill)
            .height(Length::Fill)
            .padding(14)
            .style(theme::app_backdrop_container);

        if self.show_sign_in_modal {
            stack![
                main_layout,
                content_panel::view_sign_in_modal(
                    &self.sign_in_input,
                    self.signing_in,
                    self.sign_in_error.as_deref(),
                )
            ]
            .into()
        } else {
            main_layout.into()
        }
    }

    fn trigger_search(&mut self) -> Task<Message> {
        let query = self.search_query.trim().to_string();
        if query.is_empty() {
            return Task::none();
        }
        self.active_tab = NavTab::Search;
        self.is_searching = true;
        self.search_error = None;

        let client = self.client.clone();
        let filter = self.search_filter;
        let session = self.session.clone();

        Task::perform(
            async move { innertube::search(&client, &query, filter, session.as_ref()).await },
            Message::SearchCompleted,
        )
    }

    fn start_playing_track(&mut self, track: Track) -> Task<Message> {
        let gen = self.audio.start_loading(track.duration_secs);
        self.active_gen = gen;
        self.current_track = Some(track.clone());
        self.status = PlaybackStatus::Loading;
        self.position_secs = 0.0;
        self.duration_secs = track.duration_secs;
        self.seeking_value = None;
        self.bitrate_kbps = None;
        self.lyrics = LyricsState::Loading;
        self.lyrics_scroll_current_y = 0.0;
        self.lyrics_last_active_idx = None;

        // Track recently played (keep last 15 unique)
        self.recent_tracks.retain(|t| t.video_id != track.video_id);
        self.recent_tracks.insert(0, track.clone());
        self.recent_tracks.truncate(15);

        if let Some(smtc) = self.smtc.as_mut() {
            smtc.update_metadata(&track);
            smtc.update_playback(&self.status, 0.0);
        }

        // 1. Resolve audio stream
        let client_stream = self.client.clone();
        let vid_stream = track.video_id.clone();
        let session_stream = self.session.clone();
        let track_clone = track.clone();
        let stream_task = Task::perform(
            async move {
                let res =
                    innertube::get_audio_stream(&client_stream, &vid_stream, session_stream.as_ref())
                        .await;
                (track_clone, res)
            },
            move |(t, res)| Message::StreamResolved(gen, t, res),
        );

        // 2. Fetch synced lyrics (LRCLIB -> YTM fallback)
        let client_lyrics = self.client.clone();
        let vid_lyrics = track.video_id.clone();
        let title = track.title.clone();
        let artist = track.artist.clone();
        let dur = track.duration_secs;
        let session_lyrics = self.session.clone();
        let lyrics_task = Task::perform(
            async move {
                let lrc = lyrics::fetch_synced_lyrics(&client_lyrics, &title, &artist, dur).await;
                let final_lrc = if matches!(lrc, LyricsState::NotFound) {
                    innertube::get_ytm_lyrics_fallback(
                        &client_lyrics,
                        &vid_lyrics,
                        session_lyrics.as_ref(),
                    )
                    .await
                } else {
                    lrc
                };
                (vid_lyrics, final_lrc)
            },
            |(vid, lrc)| Message::LyricsLoaded(vid, lrc),
        );

        // 3. Fetch high-res cover art
        let mut urls = Vec::new();
        if !track.high_res_thumbnail_url.is_empty() {
            urls.push(track.high_res_thumbnail_url.clone());
        }
        if !track.thumbnail_url.is_empty() {
            urls.push(track.thumbnail_url.clone());
        }
        let img_task = self.fetch_images(urls);

        Task::batch([stream_task, lyrics_task, img_task])
    }

    fn fetch_images(&mut self, urls: Vec<String>) -> Task<Message> {
        let mut tasks = Vec::new();
        for url in urls {
            if url.is_empty()
                || self.images.contains_key(&url)
                || self.in_flight_images.contains(&url)
            {
                continue;
            }
            self.in_flight_images.insert(url.clone());
            let client = self.client.clone();
            let u = url.clone();
            tasks.push(Task::perform(
                async move {
                    let bytes = match client.get(&u).send().await {
                        Ok(r) if r.status().is_success() => r.bytes().await.ok().map(|b| b.to_vec()),
                        _ => None,
                    };
                    (u, bytes)
                },
                |(u, b)| Message::ImageLoaded(u, b),
            ));
        }
        Task::batch(tasks)
    }
}
