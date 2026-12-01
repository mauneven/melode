use crate::models::{AccountSession, NavTab, SearchFilter, Track};
use crate::ui::{icons, theme};
use crate::Message;
use iced::widget::{
    Column, Row, Space, button, column, container, image, row, scrollable, text, text_input,
};
use iced::{Alignment, Color, Element, Font, Length, Padding};
use std::collections::HashMap;

pub struct ContentViewProps<'a> {
    pub active_tab: &'a NavTab,
    pub search_query: &'a str,
    pub search_filter: SearchFilter,
    pub is_searching: bool,
    pub search_error: Option<&'a str>,
    pub search_results: &'a [Track],
    pub recent_tracks: &'a [Track],
    pub current_video_id: Option<&'a str>,
    pub session: Option<&'a AccountSession>,
    pub images: &'a HashMap<String, image::Handle>,
}

pub fn view<'a>(props: ContentViewProps<'a>) -> Element<'a, Message> {
    // 1. TOP-RIGHT: Search bar + Sign In / Sign Out button
    let search_input = text_input("Buscar canciones, artistas, álbumes...", props.search_query)
        .on_input(Message::SearchQueryChanged)
        .on_submit(Message::SubmitSearch)
        .padding([10, 14])
        .size(14)
        .width(Length::Fixed(340.0))
        .style(theme::search_input_style);

    let search_btn = button(icons::search(16.0, Color::WHITE))
        .padding([10, 14])
        .style(theme::primary_button)
        .on_press(Message::SubmitSearch);

    let account_area: Element<'a, Message> = if let Some(session) = props.session {
        let badge_color = if session.is_premium {
            theme::PREMIUM_GOLD
        } else {
            theme::TEXT_SECONDARY
        };
        let badge_label = if session.is_premium {
            "Premium"
        } else {
            "Gratis"
        };

        row![
            container(
                row![
                    icons::user(14.0, theme::TEXT_PRIMARY),
                    text(&session.account_name).size(13).font(Font {
                        weight: iced::font::Weight::Medium,
                        ..Font::DEFAULT
                    }),
                    container(text(badge_label).size(10))
                        .padding([2, 7])
                        .style(theme::pill_badge_style(badge_color)),
                ]
                .spacing(8)
                .align_y(Alignment::Center),
            )
            .padding([6, 12])
            .style(theme::card_style),
            button(
                row![
                    icons::logout(14.0, theme::TEXT_SECONDARY),
                    text("Salir").size(12).color(theme::TEXT_SECONDARY),
                ]
                .spacing(6)
                .align_y(Alignment::Center),
            )
            .padding([8, 12])
            .style(theme::icon_button(false))
            .on_press(Message::SignOut),
        ]
        .spacing(8)
        .align_y(Alignment::Center)
        .into()
    } else {
        button(
            row![
                icons::user(14.0, theme::TEXT_PRIMARY),
                text("Iniciar sesión").size(13),
            ]
            .spacing(8)
            .align_y(Alignment::Center),
        )
        .padding([9, 14])
        .style(theme::icon_button(false))
        .on_press(Message::OpenSignInModal)
        .into()
    };

    let top_row = row![
        Space::with_width(Length::Fill),
        search_input,
        search_btn,
        Space::with_width(8),
        account_area,
    ]
    .spacing(8)
    .align_y(Alignment::Center);

    // 2. DIRECTLY UNDER SEARCH BAR: Sub-options Home | Explorar | Librería
    let tab_home = nav_tab(
        "Home",
        icons::home(
            15.0,
            if *props.active_tab == NavTab::Home {
                theme::ACCENT
            } else {
                theme::TEXT_SECONDARY
            },
        ),
        *props.active_tab == NavTab::Home,
        Message::SelectTab(NavTab::Home),
    );
    let tab_explore = nav_tab(
        "Explorar",
        icons::explore(
            15.0,
            if *props.active_tab == NavTab::Explore {
                theme::ACCENT
            } else {
                theme::TEXT_SECONDARY
            },
        ),
        *props.active_tab == NavTab::Explore,
        Message::SelectTab(NavTab::Explore),
    );
    let tab_library = nav_tab(
        "Librería",
        icons::library(
            15.0,
            if *props.active_tab == NavTab::Library {
                theme::ACCENT
            } else {
                theme::TEXT_SECONDARY
            },
        ),
        *props.active_tab == NavTab::Library,
        Message::SelectTab(NavTab::Library),
    );

    let sub_nav_row = row![
        Space::with_width(Length::Fill),
        container(row![tab_home, tab_explore, tab_library].spacing(6))
            .padding(4)
            .style(theme::card_style),
    ]
    .align_y(Alignment::Center);

    let header = column![top_row, sub_nav_row].spacing(10);

    // 3. Main body
    let body: Element<'a, Message> = match props.active_tab {
        NavTab::Search => view_search(&props),
        NavTab::Home => view_home(&props),
        NavTab::Explore => view_explore(&props),
        NavTab::Library => view_library(&props),
    };

    container(column![header, body].spacing(16).height(Length::Fill))
        .width(Length::Fill)
        .height(Length::Fill)
        .padding(20)
        .style(theme::content_panel_style)
        .into()
}

fn nav_tab<'a>(
    label: &'a str,
    icon: iced::widget::svg::Svg<'a>,
    active: bool,
    msg: Message,
) -> Element<'a, Message> {
    button(
        row![
            icon,
            text(label).size(13).font(Font {
                weight: if active {
                    iced::font::Weight::Semibold
                } else {
                    iced::font::Weight::Normal
                },
                ..Font::DEFAULT
            }),
        ]
        .spacing(7)
        .align_y(Alignment::Center),
    )
    .padding([7, 16])
    .style(theme::nav_tab_button(active))
    .on_press(msg)
    .into()
}

fn view_search<'a>(props: &ContentViewProps<'a>) -> Element<'a, Message> {
    let filters = [
        SearchFilter::Songs,
        SearchFilter::All,
        SearchFilter::Albums,
        SearchFilter::Playlists,
    ];
    let mut filter_row = Row::new().spacing(8).align_y(Alignment::Center);
    for f in filters {
        let active = props.search_filter == f;
        filter_row = filter_row.push(
            button(text(f.label()).size(12))
                .padding([6, 14])
                .style(theme::chip_button(active))
                .on_press(Message::ChangeSearchFilter(f)),
        );
    }

    let heading = row![
        text(if props.search_query.trim().is_empty() {
            "Resultados".to_string()
        } else {
            format!("Resultados para \"{}\"", props.search_query.trim())
        })
        .size(20)
        .font(Font {
            weight: iced::font::Weight::Semibold,
            ..Font::DEFAULT
        }),
        Space::with_width(Length::Fill),
        filter_row,
    ]
    .align_y(Alignment::Center);

    let results_area: Element<'a, Message> = if props.is_searching {
        container(
            text("Buscando en YouTube Music...")
                .size(14)
                .color(theme::TEXT_SECONDARY),
        )
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .into()
    } else if let Some(err) = props.search_error {
        container(
            text(err)
                .size(14)
                .color(Color::from_rgb(1.0, 0.55, 0.55)),
        )
        .padding(16)
        .width(Length::Fill)
        .style(theme::card_style)
        .into()
    } else if props.search_results.is_empty() {
        container(
            text("Escribe arriba para buscar canciones, artistas o álbumes en YouTube Music.")
                .size(14)
                .color(theme::TEXT_MUTED),
        )
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .into()
    } else {
        let mut list = Column::new().spacing(8).padding(Padding::from([0, 6]));
        for track in props.search_results {
            list = list.push(track_row(track, props.current_video_id, props.images));
        }
        scrollable(list)
            .height(Length::Fill)
            .style(theme::fluent_scrollable_style)
            .into()
    };

    column![heading, results_area]
        .spacing(14)
        .height(Length::Fill)
        .into()
}

fn view_home<'a>(props: &ContentViewProps<'a>) -> Element<'a, Message> {
    let greeting = if let Some(s) = props.session {
        format!("Hola, {}", s.account_name)
    } else {
        "Bienvenido a Melos".to_string()
    };

    let banner = container(
        column![
            row![
                text(greeting).size(24).font(Font {
                    weight: iced::font::Weight::Bold,
                    ..Font::DEFAULT
                }),
                Space::with_width(Length::Fill),
                container(text("Etapa 1 • MVP").size(11))
                    .padding([4, 10])
                    .style(theme::pill_badge_style(theme::ACCENT)),
            ]
            .align_y(Alignment::Center),
            text("Busca cualquier canción arriba a la derecha, prueba las letras sincronizadas a la izquierda o elige una sugerencia rápida abajo. El feed personalizado completo de Home llegará en la Etapa 2.")
                .size(13)
                .color(theme::TEXT_SECONDARY),
        ]
        .spacing(8),
    )
    .padding(18)
    .width(Length::Fill)
    .style(theme::card_style);

    // Quick picks chips for immediate 1-click testing
    let quick_queries = [
        "Daft Punk Instant Crush",
        "The Weeknd Blinding Lights",
        "Bad Bunny DTMF",
        "Tame Impala The Less I Know The Better",
        "Lo-fi chill beats",
        "Linkin Park Numb",
    ];
    let mut chips_row_1 = Row::new().spacing(8);
    let mut chips_row_2 = Row::new().spacing(8);
    for (i, q) in quick_queries.iter().enumerate() {
        let chip = button(text(*q).size(13))
            .padding([8, 14])
            .style(theme::chip_button(false))
            .on_press(Message::QuickSearch((*q).to_string()));
        if i < 3 {
            chips_row_1 = chips_row_1.push(chip);
        } else {
            chips_row_2 = chips_row_2.push(chip);
        }
    }

    let mut content = column![
        banner,
        text("Búsquedas rápidas para probar")
            .size(15)
            .font(Font {
                weight: iced::font::Weight::Semibold,
                ..Font::DEFAULT
            }),
        chips_row_1,
        chips_row_2,
    ]
    .spacing(12);

    if !props.recent_tracks.is_empty() {
        content = content.push(Space::with_height(8));
        content = content.push(
            text("Escuchado recientemente")
                .size(15)
                .font(Font {
                    weight: iced::font::Weight::Semibold,
                    ..Font::DEFAULT
                }),
        );
        for t in props.recent_tracks {
            content = content.push(track_row(t, props.current_video_id, props.images));
        }
    }

    scrollable(content.padding(Padding::from([0, 6])))
        .height(Length::Fill)
        .style(theme::fluent_scrollable_style)
        .into()
}

fn view_explore<'a>(_props: &ContentViewProps<'a>) -> Element<'a, Message> {
    let moods = [
        ("Chill", "chill music playlist", Color::from_rgb(0.35, 0.72, 0.98)),
        ("Energía", "workout hype music", Color::from_rgb(1.0, 0.36, 0.36)),
        ("Concentración", "focus instrumental music", Color::from_rgb(0.55, 0.45, 1.0)),
        ("Fiesta", "party hits music", Color::from_rgb(1.0, 0.58, 0.24)),
        ("Latina", "latin hits music", Color::from_rgb(0.98, 0.32, 0.62)),
        ("Electrónica", "electronic dance music", Color::from_rgb(0.24, 0.85, 0.75)),
        ("Rock", "rock classics hits", Color::from_rgb(0.95, 0.74, 0.25)),
        ("Pop", "top pop hits 2026", Color::from_rgb(0.95, 0.42, 0.85)),
        ("Hip-Hop", "hip hop rap hits", Color::from_rgb(0.45, 0.82, 0.48)),
        ("Indie", "indie alternative hits", Color::from_rgb(0.48, 0.65, 1.0)),
        ("Lo-Fi", "lofi hip hop study", Color::from_rgb(0.75, 0.52, 0.98)),
        ("Romántica", "romantic love songs", Color::from_rgb(1.0, 0.38, 0.52)),
    ];

    let mut grid = Column::new().spacing(10);
    for chunk in moods.chunks(3) {
        let mut r = Row::new().spacing(10);
        for (label, query, color) in chunk {
            let accent = *color;
            let card = button(
                row![
                    container(Space::new(5, 34)).style(move |_t| container::Style {
                        background: Some(iced::Background::Color(accent)),
                        border: iced::Border {
                            radius: 99.0.into(),
                            ..Default::default()
                        },
                        ..Default::default()
                    }),
                    column![
                        text(*label).size(15).font(Font {
                            weight: iced::font::Weight::Semibold,
                            ..Font::DEFAULT
                        }),
                        text("Explorar pistas")
                            .size(11)
                            .color(theme::TEXT_MUTED),
                    ]
                    .spacing(2),
                ]
                .spacing(12)
                .align_y(Alignment::Center),
            )
            .width(Length::Fill)
            .padding([14, 16])
            .style(theme::track_row_button(false))
            .on_press(Message::QuickSearch((*query).to_string()));
            r = r.push(card);
        }
        grid = grid.push(r);
    }

    let content = column![
        text("Explorar estados de ánimo y géneros")
            .size(22)
            .font(Font {
                weight: iced::font::Weight::Bold,
                ..Font::DEFAULT
            }),
        text("Haz clic en cualquier mood o género para buscar y reproducir al instante. Los charts y novedades en vivo de YouTube Music se conectarán en la Etapa 2.")
            .size(13)
            .color(theme::TEXT_SECONDARY),
        Space::with_height(4),
        grid,
    ]
    .spacing(10)
    .padding(Padding::from([0, 6]));

    scrollable(content)
        .height(Length::Fill)
        .style(theme::fluent_scrollable_style)
        .into()
}

fn view_library<'a>(props: &ContentViewProps<'a>) -> Element<'a, Message> {
    let account_card: Element<'a, Message> = if let Some(s) = props.session {
        container(
            column![
                text(format!("Conectado como {}", s.account_name))
                    .size(18)
                    .font(Font {
                        weight: iced::font::Weight::Semibold,
                        ..Font::DEFAULT
                    }),
                text(if s.is_premium {
                    "Suscripción YouTube Music Premium detectada • sin anuncios y audio de alta calidad."
                } else {
                    "Cuenta gratuita conectada • en la Etapa 3 sincronizaremos tus playlists, álbumes y Me gusta con edición completa."
                })
                .size(13)
                .color(theme::TEXT_SECONDARY),
            ]
            .spacing(6),
        )
        .padding(18)
        .width(Length::Fill)
        .style(theme::card_style)
        .into()
    } else {
        container(
            column![
                text("Tu Librería")
                    .size(20)
                    .font(Font {
                        weight: iced::font::Weight::Semibold,
                        ..Font::DEFAULT
                    }),
                text("Inicia sesión con tu cuenta de YouTube Music para acceder a tus playlists, álbumes guardados y canciones que te gustan (Etapa 3). También puedes usar Melos sin iniciar sesión.")
                    .size(13)
                    .color(theme::TEXT_SECONDARY),
                Space::with_height(6),
                button(text("Iniciar sesión ahora").size(13))
                    .padding([9, 18])
                    .style(theme::primary_button)
                    .on_press(Message::OpenSignInModal),
            ]
            .spacing(8),
        )
        .padding(20)
        .width(Length::Fill)
        .style(theme::card_style)
        .into()
    };

    let mut content = column![account_card].spacing(14);
    if !props.recent_tracks.is_empty() {
        content = content.push(
            text("Historial de esta sesión")
                .size(15)
                .font(Font {
                    weight: iced::font::Weight::Semibold,
                    ..Font::DEFAULT
                }),
        );
        for t in props.recent_tracks {
            content = content.push(track_row(t, props.current_video_id, props.images));
        }
    }

    scrollable(content.padding(Padding::from([0, 6])))
        .height(Length::Fill)
        .style(theme::fluent_scrollable_style)
        .into()
}

fn track_row<'a>(
    track: &'a Track,
    current_video_id: Option<&'a str>,
    images: &'a HashMap<String, image::Handle>,
) -> Element<'a, Message> {
    let is_current = current_video_id == Some(track.video_id.as_str());

    let thumb: Element<'a, Message> = images
        .get(&track.thumbnail_url)
        .or_else(|| images.get(&track.high_res_thumbnail_url))
        .map(|h| {
            image::Image::new(h.clone())
                .width(Length::Fixed(48.0))
                .height(Length::Fixed(48.0))
                .content_fit(iced::ContentFit::Cover)
                .into()
        })
        .unwrap_or_else(|| {
            container(icons::music_note(20.0, theme::TEXT_MUTED))
                .width(Length::Fixed(48.0))
                .height(Length::Fixed(48.0))
                .center_x(Length::Fill)
                .center_y(Length::Fill)
                .style(theme::card_style)
                .into()
        });

    let mut subtitle = track.artist.clone();
    if let Some(ref album) = track.album {
        if !album.is_empty() {
            subtitle.push_str(" • ");
            subtitle.push_str(album);
        }
    }

    let mut title_row = row![
        text(&track.title)
            .size(14)
            .font(Font {
                weight: iced::font::Weight::Semibold,
                ..Font::DEFAULT
            })
            .color(if is_current {
                theme::ACCENT
            } else {
                theme::TEXT_PRIMARY
            }),
    ]
    .spacing(6)
    .align_y(Alignment::Center);

    if track.is_explicit {
        title_row = title_row.push(
            container(text("E").size(10).color(theme::TEXT_SECONDARY))
                .padding([1, 5])
                .style(theme::card_style),
        );
    }

    let row_content = row![
        thumb,
        column![
            title_row,
            text(subtitle).size(12).color(theme::TEXT_SECONDARY),
        ]
        .spacing(3)
        .width(Length::Fill),
        text(if is_current {
            "Sonando"
        } else {
            track.duration_text.as_str()
        })
        .size(12)
        .color(if is_current {
            theme::ACCENT
        } else {
            theme::TEXT_MUTED
        }),
    ]
    .spacing(12)
    .align_y(Alignment::Center);

    button(row_content)
        .width(Length::Fill)
        .padding([8, 12])
        .style(theme::track_row_button(is_current))
        .on_press(Message::PlayTrack(track.clone()))
        .into()
}

pub fn view_sign_in_modal<'a>(
    cookie_input: &'a str,
    signing_in: bool,
    error: Option<&'a str>,
) -> Element<'a, Message> {
    let steps = column![
        text("Conectar tu cuenta de YouTube Music")
            .size(20)
            .font(Font {
                weight: iced::font::Weight::Bold,
                ..Font::DEFAULT
            }),
        text("Tu sesión se guarda cifrada localmente con Windows DPAPI y nunca sale de tu PC.")
            .size(12)
            .color(theme::TEXT_SECONDARY),
        Space::with_height(6),
        text("1. Abre music.youtube.com e inicia sesión en tu navegador.")
            .size(13)
            .color(theme::TEXT_PRIMARY),
        button(text("Abrir music.youtube.com en el navegador").size(13))
            .padding([8, 14])
            .style(theme::icon_button(true))
            .on_press(Message::OpenYouTubeMusicBrowser),
        text("2. Presiona F12 → Red (Network) → haz clic en cualquier petición a music.youtube.com → copia el valor de 'Cookie' (o clic derecho → Copiar como cURL) y pégalo aquí:")
            .size(13)
            .color(theme::TEXT_PRIMARY),
        text_input("Pega aquí tu Cookie o comando cURL...", cookie_input)
            .on_input(Message::SignInInputChanged)
            .on_submit(Message::SubmitSignIn)
            .padding([10, 12])
            .size(13)
            .secure(true)
            .style(theme::search_input_style),
    ]
    .spacing(10);

    let err_box: Element<'a, Message> = if let Some(e) = error {
        text(e)
            .size(12)
            .color(Color::from_rgb(1.0, 0.52, 0.52))
            .into()
    } else {
        Space::with_height(0).into()
    };

    let actions = row![
        Space::with_width(Length::Fill),
        button(text("Cancelar").size(13))
            .padding([9, 16])
            .style(theme::icon_button(false))
            .on_press(Message::CloseSignInModal),
        button(
            text(if signing_in {
                "Verificando..."
            } else {
                "Conectar cuenta"
            })
            .size(13)
        )
        .padding([9, 18])
        .style(theme::primary_button)
        .on_press_maybe(if signing_in {
            None
        } else {
            Some(Message::SubmitSignIn)
        }),
    ]
    .spacing(10);

    let card = container(column![steps, err_box, Space::with_height(6), actions].spacing(10))
        .width(Length::Fixed(520.0))
        .padding(24)
        .style(theme::modal_card_style);

    container(card)
        .width(Length::Fill)
        .height(Length::Fill)
        .center_x(Length::Fill)
        .center_y(Length::Fill)
        .style(theme::modal_backdrop_style)
        .into()
}
