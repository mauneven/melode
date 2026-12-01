use crate::lyrics::active_lyric_index;
use crate::models::{LyricsState, PlaybackStatus, RepeatMode, Track, format_time};
use crate::ui::{icons, theme};
use crate::Message;
use iced::widget::{
    Column, Space, button, column, container, image, row, scrollable, slider, text,
};
use iced::{Alignment, Color, Element, Font, Length, Padding};
use std::collections::HashMap;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PlayerSubView {
    Cover,
    Lyrics,
    Queue,
}

pub struct PlayerViewProps<'a> {
    pub current_track: Option<&'a Track>,
    pub status: &'a PlaybackStatus,
    pub position_secs: f64,
    pub duration_secs: f64,
    pub seeking_value: Option<f64>,
    pub volume: f32,
    pub muted: bool,
    pub shuffle: bool,
    pub repeat: RepeatMode,
    pub sub_view: PlayerSubView,
    pub lyrics: &'a LyricsState,
    pub lyrics_scroll_id: scrollable::Id,
    pub queue: &'a [Track],
    pub queue_index: Option<usize>,
    pub bitrate_kbps: Option<u32>,
    pub is_premium: bool,
    pub has_ads: bool,
    pub images: &'a HashMap<String, image::Handle>,
    pub pulse_phase: f32,
}

pub fn view<'a>(props: PlayerViewProps<'a>) -> Element<'a, Message> {
    // Top bar inside left player panel: Brand + Lyrics & Queue toggles
    let brand = row![
        container(icons::music_note(16.0, theme::ACCENT))
            .padding(6)
            .style(theme::pill_badge_style(theme::ACCENT)),
        text("Melos").size(18).font(Font {
            weight: iced::font::Weight::Semibold,
            ..Font::DEFAULT
        }),
    ]
    .spacing(10)
    .align_y(Alignment::Center);

    let lyrics_active = props.sub_view == PlayerSubView::Lyrics;
    let queue_active = props.sub_view == PlayerSubView::Queue;

    let lyrics_btn = button(
        row![
            icons::lyrics(
                15.0,
                if lyrics_active {
                    theme::ACCENT
                } else {
                    theme::TEXT_SECONDARY
                }
            ),
            text("Letras").size(13),
        ]
        .spacing(6)
        .align_y(Alignment::Center),
    )
    .padding([6, 12])
    .style(theme::icon_button(lyrics_active))
    .on_press(Message::TogglePlayerSubView(PlayerSubView::Lyrics));

    let queue_btn = button(icons::queue(
        15.0,
        if queue_active {
            theme::ACCENT
        } else {
            theme::TEXT_SECONDARY
        },
    ))
    .padding([6, 10])
    .style(theme::icon_button(queue_active))
    .on_press(Message::TogglePlayerSubView(PlayerSubView::Queue));

    let header = row![brand, Space::with_width(Length::Fill), lyrics_btn, queue_btn]
        .spacing(6)
        .align_y(Alignment::Center);

    // Center stage: Cover Art OR Animated Synced Lyrics OR Queue
    let stage: Element<'a, Message> = match props.sub_view {
        PlayerSubView::Cover => view_cover_stage(&props),
        PlayerSubView::Lyrics => view_lyrics_stage(&props),
        PlayerSubView::Queue => view_queue_stage(&props),
    };

    // Seek bar
    let effective_duration = props.duration_secs.max(1.0);
    let shown_pos = props
        .seeking_value
        .unwrap_or(props.position_secs)
        .clamp(0.0, effective_duration);

    let seek_slider = slider(0.0..=effective_duration, shown_pos, Message::SeekChanged)
        .step(0.25)
        .on_release(Message::SeekReleased)
        .width(Length::Fill)
        .style(theme::fluent_slider_style);

    let time_row = row![
        text(format_time(shown_pos))
            .size(11)
            .color(theme::TEXT_SECONDARY),
        Space::with_width(Length::Fill),
        text(format_time(props.duration_secs))
            .size(11)
            .color(theme::TEXT_SECONDARY),
    ];

    // Transport controls
    let is_playing = matches!(props.status, PlaybackStatus::Playing);
    let is_loading = matches!(props.status, PlaybackStatus::Loading);

    let shuffle_btn = button(icons::shuffle(
        16.0,
        if props.shuffle {
            theme::ACCENT
        } else {
            theme::TEXT_SECONDARY
        },
    ))
    .padding(8)
    .style(theme::icon_button(props.shuffle))
    .on_press(Message::ToggleShuffle);

    let prev_btn = button(icons::prev(18.0, theme::TEXT_PRIMARY))
        .padding(10)
        .style(theme::icon_button(false))
        .on_press(Message::PrevTrack);

    let play_icon: Element<'a, Message> = if is_loading {
        text("...").size(16).color(Color::WHITE).into()
    } else if is_playing {
        icons::pause(22.0, Color::WHITE).into()
    } else {
        icons::play(22.0, Color::WHITE).into()
    };

    let play_pause_btn = button(
        container(play_icon)
            .width(Length::Fixed(52.0))
            .height(Length::Fixed(52.0))
            .center_x(Length::Fill)
            .center_y(Length::Fill),
    )
    .padding(0)
    .style(theme::primary_button)
    .on_press(Message::TogglePlayPause);

    let next_btn = button(icons::next(18.0, theme::TEXT_PRIMARY))
        .padding(10)
        .style(theme::icon_button(false))
        .on_press(Message::NextTrack);

    let repeat_active = props.repeat != RepeatMode::Off;
    let repeat_content: Element<'a, Message> = if props.repeat == RepeatMode::One {
        row![
            icons::repeat(16.0, theme::ACCENT),
            text("1").size(10).color(theme::ACCENT),
        ]
        .spacing(2)
        .align_y(Alignment::Center)
        .into()
    } else {
        icons::repeat(
            16.0,
            if repeat_active {
                theme::ACCENT
            } else {
                theme::TEXT_SECONDARY
            },
        )
        .into()
    };

    let repeat_btn = button(repeat_content)
        .padding(8)
        .style(theme::icon_button(repeat_active))
        .on_press(Message::CycleRepeat);

    let controls_row = row![
        shuffle_btn,
        Space::with_width(Length::Fill),
        prev_btn,
        play_pause_btn,
        next_btn,
        Space::with_width(Length::Fill),
        repeat_btn,
    ]
    .spacing(6)
    .align_y(Alignment::Center);

    // Volume bar
    let effective_vol = if props.muted { 0.0 } else { props.volume };
    let vol_icon = if props.muted || props.volume <= 0.01 {
        icons::volume_muted(16.0, theme::TEXT_SECONDARY)
    } else {
        icons::volume(16.0, theme::TEXT_SECONDARY)
    };

    let volume_row = row![
        button(vol_icon)
            .padding(6)
            .style(theme::icon_button(false))
            .on_press(Message::ToggleMute),
        slider(0.0..=1.0, effective_vol, Message::VolumeChanged)
            .step(0.01_f32)
            .width(Length::Fill)
            .style(theme::fluent_slider_style),
        text(format!("{}%", (effective_vol * 100.0).round() as u32))
            .size(11)
            .color(theme::TEXT_MUTED)
            .width(Length::Fixed(34.0)),
    ]
    .spacing(8)
    .align_y(Alignment::Center);

    let status_banner: Element<'a, Message> = match props.status {
        PlaybackStatus::Error(err) => container(
            text(err)
                .size(12)
                .color(Color::from_rgb(1.0, 0.55, 0.55)),
        )
        .padding([6, 10])
        .width(Length::Fill)
        .style(theme::card_style)
        .into(),
        _ => Space::with_height(0).into(),
    };

    let content = column![
        header,
        stage,
        status_banner,
        column![seek_slider, time_row].spacing(4),
        controls_row,
        volume_row,
    ]
    .spacing(14)
    .height(Length::Fill);

    container(content)
        .width(Length::Fixed(360.0))
        .height(Length::Fill)
        .padding(18)
        .style(theme::player_sidebar_style)
        .into()
}

fn view_cover_stage<'a>(props: &PlayerViewProps<'a>) -> Element<'a, Message> {
    if let Some(track) = props.current_track {
        let cover_widget: Element<'a, Message> = props
            .images
            .get(&track.high_res_thumbnail_url)
            .or_else(|| props.images.get(&track.thumbnail_url))
            .map(|handle| {
                image::Image::new(handle.clone())
                    .width(Length::Fixed(272.0))
                    .height(Length::Fixed(272.0))
                    .content_fit(iced::ContentFit::Cover)
                    .into()
            })
            .unwrap_or_else(|| {
                container(icons::music_note(56.0, theme::TEXT_MUTED))
                    .width(Length::Fixed(272.0))
                    .height(Length::Fixed(272.0))
                    .center_x(Length::Fill)
                    .center_y(Length::Fill)
                    .into()
            });

        let cover_box = container(cover_widget)
            .padding(6)
            .style(theme::cover_frame_style);

        let mut badges = row![].spacing(6).align_y(Alignment::Center);
        if let Some(kbps) = props.bitrate_kbps {
            badges = badges.push(
                container(text(format!("AAC {kbps} kbps")).size(11))
                    .padding([3, 9])
                    .style(theme::pill_badge_style(Color::from_rgb(0.45, 0.78, 1.0))),
            );
        }
        if props.is_premium {
            badges = badges.push(
                container(text("Premium").size(11))
                    .padding([3, 9])
                    .style(theme::pill_badge_style(theme::PREMIUM_GOLD)),
            );
        } else if props.has_ads {
            badges = badges.push(
                container(text("Cuenta gratis").size(11))
                    .padding([3, 9])
                    .style(theme::pill_badge_style(theme::TEXT_SECONDARY)),
            );
        }

        let info = column![
            text(&track.title)
                .size(19)
                .font(Font {
                    weight: iced::font::Weight::Semibold,
                    ..Font::DEFAULT
                })
                .color(theme::TEXT_PRIMARY),
            text(&track.artist).size(14).color(theme::TEXT_SECONDARY),
            badges,
        ]
        .spacing(6)
        .width(Length::Fill);

        column![
            Space::with_height(Length::FillPortion(1)),
            container(cover_box).width(Length::Fill).center_x(Length::Fill),
            Space::with_height(14),
            info,
            Space::with_height(Length::FillPortion(1)),
        ]
        .height(Length::Fill)
        .into()
    } else {
        let placeholder = column![
            container(icons::music_note(48.0, theme::ACCENT))
                .padding(24)
                .style(theme::pill_badge_style(theme::ACCENT)),
            Space::with_height(14),
            text("Listo para escuchar")
                .size(18)
                .font(Font {
                    weight: iced::font::Weight::Semibold,
                    ..Font::DEFAULT
                })
                .color(theme::TEXT_PRIMARY),
            text("Busca cualquier canción a la derecha o explora un género para empezar.")
                .size(13)
                .color(theme::TEXT_SECONDARY)
                .align_x(iced::alignment::Horizontal::Center),
        ]
        .spacing(6)
        .align_x(Alignment::Center)
        .padding(16);

        container(placeholder)
            .width(Length::Fill)
            .height(Length::Fill)
            .center_x(Length::Fill)
            .center_y(Length::Fill)
            .into()
    }
}

fn view_lyrics_stage<'a>(props: &PlayerViewProps<'a>) -> Element<'a, Message> {
    let mini_header: Element<'a, Message> = if let Some(track) = props.current_track {
        let thumb: Element<'a, Message> = props
            .images
            .get(&track.thumbnail_url)
            .or_else(|| props.images.get(&track.high_res_thumbnail_url))
            .map(|h| {
                image::Image::new(h.clone())
                    .width(Length::Fixed(42.0))
                    .height(Length::Fixed(42.0))
                    .content_fit(iced::ContentFit::Cover)
                    .into()
            })
            .unwrap_or_else(|| {
                container(icons::music_note(18.0, theme::TEXT_MUTED))
                    .width(Length::Fixed(42.0))
                    .height(Length::Fixed(42.0))
                    .center_x(Length::Fill)
                    .center_y(Length::Fill)
                    .style(theme::card_style)
                    .into()
            });

        container(
            row![
                thumb,
                column![
                    text(&track.title)
                        .size(14)
                        .font(Font {
                            weight: iced::font::Weight::Semibold,
                            ..Font::DEFAULT
                        })
                        .color(theme::TEXT_PRIMARY),
                    text(&track.artist).size(12).color(theme::TEXT_SECONDARY),
                ]
                .spacing(2)
                .width(Length::Fill),
            ]
            .spacing(10)
            .align_y(Alignment::Center),
        )
        .padding(10)
        .width(Length::Fill)
        .style(theme::card_style)
        .into()
    } else {
        Space::with_height(0).into()
    };

    let body: Element<'a, Message> = match props.lyrics {
        LyricsState::Idle => container(
            text("Reproduce una canción para ver letras sincronizadas.")
                .size(14)
                .color(theme::TEXT_MUTED),
        )
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .into(),
        LyricsState::Loading => container(
            text("Buscando letras sincronizadas...")
                .size(14)
                .color(theme::TEXT_SECONDARY),
        )
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .into(),
        LyricsState::Instrumental => container(
            column![
                icons::music_note(34.0, theme::ACCENT),
                text("Pista instrumental")
                    .size(16)
                    .color(theme::TEXT_PRIMARY),
            ]
            .spacing(10)
            .align_x(Alignment::Center),
        )
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .into(),
        LyricsState::NotFound => container(
            column![
                text("Letras no disponibles")
                    .size(15)
                    .color(theme::TEXT_PRIMARY),
                text("No encontramos letras para esta pista.")
                    .size(12)
                    .color(theme::TEXT_MUTED),
            ]
            .spacing(6)
            .align_x(Alignment::Center),
        )
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .into(),
        LyricsState::Plain(lines) => {
            let mut col = Column::new().spacing(10).padding(Padding::from([8, 4]));
            col = col.push(
                text("Letra (sin sincronización de tiempo)")
                    .size(11)
                    .color(theme::TEXT_MUTED),
            );
            for line in lines {
                col = col.push(text(line).size(15).color(theme::TEXT_SECONDARY));
            }
            scrollable(col)
                .id(props.lyrics_scroll_id.clone())
                .height(Length::Fill)
                .style(theme::fluent_scrollable_style)
                .into()
        }
        LyricsState::Synced(lines) => {
            let active_idx = active_lyric_index(lines, props.position_secs);
            let mut col = Column::new().spacing(8).padding(Padding::from([12, 4]));

            // Subtle live pulse indicator at top
            let glow_alpha = 0.55 + 0.45 * props.pulse_phase.sin().abs();
            col = col.push(
                row![
                    container(Space::new(7, 7)).style(move |_t| container::Style {
                        background: Some(iced::Background::Color(Color {
                            a: glow_alpha,
                            ..theme::ACCENT
                        })),
                        border: iced::Border {
                            radius: 99.0.into(),
                            ..Default::default()
                        },
                        ..Default::default()
                    }),
                    text("Letras sincronizadas • clic para saltar")
                        .size(11)
                        .color(theme::TEXT_MUTED),
                ]
                .spacing(6)
                .align_y(Alignment::Center),
            );

            for (idx, line) in lines.iter().enumerate() {
                let is_active = active_idx == Some(idx);
                let is_past = active_idx.map(|a| idx < a).unwrap_or(false);

                // Smoothly emphasize active line with larger bold typography + accent indicator bar
                let size = if is_active { 19 } else { 15 };
                let weight = if is_active {
                    iced::font::Weight::Bold
                } else {
                    iced::font::Weight::Medium
                };

                let bar: Element<'a, Message> = if is_active {
                    container(Space::new(3, 22))
                        .style(|_t| container::Style {
                            background: Some(iced::Background::Color(theme::ACCENT)),
                            border: iced::Border {
                                radius: 99.0.into(),
                                ..Default::default()
                            },
                            ..Default::default()
                        })
                        .into()
                } else {
                    Space::with_width(3).into()
                };

                let line_btn = button(
                    row![
                        bar,
                        text(&line.text)
                            .size(size)
                            .font(Font {
                                weight,
                                ..Font::DEFAULT
                            })
                            .width(Length::Fill),
                    ]
                    .spacing(10)
                    .align_y(Alignment::Center),
                )
                .width(Length::Fill)
                .padding(if is_active { [10, 10] } else { [6, 10] })
                .style(theme::lyric_line_button(is_active, is_past))
                .on_press(Message::SeekDirect(line.time_secs));

                col = col.push(line_btn);
            }

            col = col.push(Space::with_height(120));

            scrollable(col)
                .id(props.lyrics_scroll_id.clone())
                .height(Length::Fill)
                .style(theme::fluent_scrollable_style)
                .into()
        }
    };

    column![mini_header, body]
        .spacing(10)
        .height(Length::Fill)
        .into()
}

fn view_queue_stage<'a>(props: &PlayerViewProps<'a>) -> Element<'a, Message> {
    let title = row![
        text("A continuación")
            .size(15)
            .font(Font {
                weight: iced::font::Weight::Semibold,
                ..Font::DEFAULT
            }),
        Space::with_width(Length::Fill),
        text(format!("{} pistas", props.queue.len()))
            .size(12)
            .color(theme::TEXT_MUTED),
    ]
    .align_y(Alignment::Center);

    if props.queue.is_empty() {
        return column![
            title,
            container(
                text("La cola se llenará automáticamente al reproducir una canción.")
                    .size(13)
                    .color(theme::TEXT_MUTED)
            )
            .width(Length::Fill)
            .height(Length::Fill)
            .center_x(Length::Fill)
            .center_y(Length::Fill)
        ]
        .spacing(10)
        .height(Length::Fill)
        .into();
    }

    let mut list = Column::new().spacing(6);
    for (i, t) in props.queue.iter().enumerate() {
        let is_current = props.queue_index == Some(i);
        let item = button(
            row![
                column![
                    text(&t.title)
                        .size(13)
                        .font(Font {
                            weight: if is_current {
                                iced::font::Weight::Semibold
                            } else {
                                iced::font::Weight::Normal
                            },
                            ..Font::DEFAULT
                        })
                        .color(if is_current {
                            theme::ACCENT
                        } else {
                            theme::TEXT_PRIMARY
                        }),
                    text(&t.artist).size(11).color(theme::TEXT_SECONDARY),
                ]
                .spacing(2)
                .width(Length::Fill),
                text(&t.duration_text).size(11).color(theme::TEXT_MUTED),
            ]
            .spacing(8)
            .align_y(Alignment::Center),
        )
        .width(Length::Fill)
        .padding([8, 10])
        .style(theme::track_row_button(is_current))
        .on_press(Message::PlayFromQueue(i));

        list = list.push(item);
    }

    column![
        title,
        scrollable(list)
            .height(Length::Fill)
            .style(theme::fluent_scrollable_style)
    ]
    .spacing(10)
    .height(Length::Fill)
    .into()
}
