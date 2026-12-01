use iced::widget::{button, container, scrollable, slider, text_input};
use iced::{Background, Border, Color, Shadow, Theme, Vector};

pub const ACCENT: Color = Color::from_rgb(1.0, 0.23, 0.36); // Vibrant Music Rose-Red (#FF3B5C)
pub const ACCENT_HOVER: Color = Color::from_rgb(1.0, 0.34, 0.45);
pub const ACCENT_SOFT: Color = Color::from_rgba(1.0, 0.23, 0.36, 0.16);

pub const SURFACE_BASE: Color = Color::from_rgba(0.09, 0.095, 0.115, 0.62);
pub const SURFACE_CARD: Color = Color::from_rgba(1.0, 1.0, 1.0, 0.055);
pub const SURFACE_CARD_HOVER: Color = Color::from_rgba(1.0, 1.0, 1.0, 0.095);
pub const SURFACE_ELEVATED: Color = Color::from_rgba(0.11, 0.115, 0.14, 0.88);
pub const BORDER_SUBTLE: Color = Color::from_rgba(1.0, 1.0, 1.0, 0.09);
pub const BORDER_ACTIVE: Color = Color::from_rgba(1.0, 0.23, 0.36, 0.45);

pub const TEXT_PRIMARY: Color = Color::from_rgba(1.0, 1.0, 1.0, 0.95);
pub const TEXT_SECONDARY: Color = Color::from_rgba(1.0, 1.0, 1.0, 0.64);
pub const TEXT_MUTED: Color = Color::from_rgba(1.0, 1.0, 1.0, 0.40);

pub const PREMIUM_GOLD: Color = Color::from_rgb(1.0, 0.78, 0.28);

pub fn app_backdrop_container(_theme: &Theme) -> container::Style {
    container::Style {
        // Semi-transparent tint so real Windows 11 Mica shines softly through
        background: Some(Background::Color(Color::from_rgba(0.06, 0.065, 0.085, 0.58))),
        text_color: Some(TEXT_PRIMARY),
        ..Default::default()
    }
}

pub fn player_sidebar_style(_theme: &Theme) -> container::Style {
    container::Style {
        background: Some(Background::Color(SURFACE_BASE)),
        border: Border {
            color: BORDER_SUBTLE,
            width: 1.0,
            radius: 16.0.into(),
        },
        shadow: Shadow {
            color: Color::from_rgba(0.0, 0.0, 0.0, 0.25),
            offset: Vector::new(0.0, 6.0),
            blur_radius: 18.0,
        },
        text_color: Some(TEXT_PRIMARY),
    }
}

pub fn content_panel_style(_theme: &Theme) -> container::Style {
    container::Style {
        background: Some(Background::Color(Color::from_rgba(0.08, 0.085, 0.105, 0.46))),
        border: Border {
            color: BORDER_SUBTLE,
            width: 1.0,
            radius: 16.0.into(),
        },
        text_color: Some(TEXT_PRIMARY),
        ..Default::default()
    }
}

pub fn card_style(_theme: &Theme) -> container::Style {
    container::Style {
        background: Some(Background::Color(SURFACE_CARD)),
        border: Border {
            color: BORDER_SUBTLE,
            width: 1.0,
            radius: 12.0.into(),
        },
        text_color: Some(TEXT_PRIMARY),
        ..Default::default()
    }
}

pub fn cover_frame_style(_theme: &Theme) -> container::Style {
    container::Style {
        background: Some(Background::Color(Color::from_rgba(1.0, 1.0, 1.0, 0.04))),
        border: Border {
            color: Color::from_rgba(1.0, 1.0, 1.0, 0.12),
            width: 1.0,
            radius: 14.0.into(),
        },
        shadow: Shadow {
            color: Color::from_rgba(0.0, 0.0, 0.0, 0.45),
            offset: Vector::new(0.0, 10.0),
            blur_radius: 26.0,
        },
        text_color: Some(TEXT_PRIMARY),
    }
}

pub fn pill_badge_style(accent: Color) -> impl Fn(&Theme) -> container::Style {
    move |_theme| container::Style {
        background: Some(Background::Color(Color { a: 0.18, ..accent })),
        border: Border {
            color: Color { a: 0.35, ..accent },
            width: 1.0,
            radius: 99.0.into(),
        },
        text_color: Some(accent),
        ..Default::default()
    }
}

pub fn modal_backdrop_style(_theme: &Theme) -> container::Style {
    container::Style {
        background: Some(Background::Color(Color::from_rgba(0.02, 0.02, 0.04, 0.72))),
        ..Default::default()
    }
}

pub fn modal_card_style(_theme: &Theme) -> container::Style {
    container::Style {
        background: Some(Background::Color(SURFACE_ELEVATED)),
        border: Border {
            color: Color::from_rgba(1.0, 1.0, 1.0, 0.14),
            width: 1.0,
            radius: 16.0.into(),
        },
        shadow: Shadow {
            color: Color::from_rgba(0.0, 0.0, 0.0, 0.55),
            offset: Vector::new(0.0, 14.0),
            blur_radius: 36.0,
        },
        text_color: Some(TEXT_PRIMARY),
    }
}

pub fn primary_button(_theme: &Theme, status: button::Status) -> button::Style {
    let bg = match status {
        button::Status::Hovered => ACCENT_HOVER,
        button::Status::Pressed => Color::from_rgb(0.88, 0.18, 0.30),
        button::Status::Disabled => Color::from_rgba(1.0, 1.0, 1.0, 0.12),
        _ => ACCENT,
    };
    button::Style {
        background: Some(Background::Color(bg)),
        text_color: Color::WHITE,
        border: Border {
            radius: 99.0.into(),
            ..Default::default()
        },
        shadow: Shadow {
            color: Color::from_rgba(1.0, 0.23, 0.36, 0.28),
            offset: Vector::new(0.0, 4.0),
            blur_radius: 14.0,
        },
    }
}

pub fn icon_button(active: bool) -> impl Fn(&Theme, button::Status) -> button::Style {
    move |_theme, status| {
        let bg = match status {
            button::Status::Hovered => SURFACE_CARD_HOVER,
            button::Status::Pressed => Color::from_rgba(1.0, 1.0, 1.0, 0.14),
            _ if active => ACCENT_SOFT,
            _ => Color::TRANSPARENT,
        };
        let border_color = if active {
            BORDER_ACTIVE
        } else {
            Color::TRANSPARENT
        };
        button::Style {
            background: Some(Background::Color(bg)),
            text_color: if active { ACCENT } else { TEXT_PRIMARY },
            border: Border {
                color: border_color,
                width: 1.0,
                radius: 10.0.into(),
            },
            ..Default::default()
        }
    }
}

pub fn nav_tab_button(active: bool) -> impl Fn(&Theme, button::Status) -> button::Style {
    move |_theme, status| {
        let bg = match status {
            _ if active => Color::from_rgba(1.0, 1.0, 1.0, 0.12),
            button::Status::Hovered => Color::from_rgba(1.0, 1.0, 1.0, 0.06),
            _ => Color::TRANSPARENT,
        };
        button::Style {
            background: Some(Background::Color(bg)),
            text_color: if active { TEXT_PRIMARY } else { TEXT_SECONDARY },
            border: Border {
                color: if active {
                    Color::from_rgba(1.0, 1.0, 1.0, 0.16)
                } else {
                    Color::TRANSPARENT
                },
                width: 1.0,
                radius: 10.0.into(),
            },
            ..Default::default()
        }
    }
}

pub fn chip_button(active: bool) -> impl Fn(&Theme, button::Status) -> button::Style {
    move |_theme, status| {
        let bg = match status {
            _ if active => ACCENT,
            button::Status::Hovered => SURFACE_CARD_HOVER,
            _ => SURFACE_CARD,
        };
        button::Style {
            background: Some(Background::Color(bg)),
            text_color: if active { Color::WHITE } else { TEXT_SECONDARY },
            border: Border {
                color: if active { ACCENT } else { BORDER_SUBTLE },
                width: 1.0,
                radius: 99.0.into(),
            },
            ..Default::default()
        }
    }
}

pub fn track_row_button(is_current: bool) -> impl Fn(&Theme, button::Status) -> button::Style {
    move |_theme, status| {
        let bg = match status {
            button::Status::Hovered => SURFACE_CARD_HOVER,
            button::Status::Pressed => Color::from_rgba(1.0, 1.0, 1.0, 0.12),
            _ if is_current => ACCENT_SOFT,
            _ => Color::from_rgba(1.0, 1.0, 1.0, 0.025),
        };
        button::Style {
            background: Some(Background::Color(bg)),
            text_color: TEXT_PRIMARY,
            border: Border {
                color: if is_current {
                    BORDER_ACTIVE
                } else {
                    Color::from_rgba(1.0, 1.0, 1.0, 0.05)
                },
                width: 1.0,
                radius: 12.0.into(),
            },
            ..Default::default()
        }
    }
}

pub fn lyric_line_button(is_active: bool, is_past: bool) -> impl Fn(&Theme, button::Status) -> button::Style {
    move |_theme, status| {
        let bg = if is_active {
            Color::from_rgba(1.0, 0.23, 0.36, 0.14)
        } else if matches!(status, button::Status::Hovered) {
            Color::from_rgba(1.0, 1.0, 1.0, 0.06)
        } else {
            Color::TRANSPARENT
        };
        let text_color = if is_active {
            Color::WHITE
        } else if is_past {
            Color::from_rgba(1.0, 1.0, 1.0, 0.34)
        } else {
            Color::from_rgba(1.0, 1.0, 1.0, 0.62)
        };
        button::Style {
            background: Some(Background::Color(bg)),
            text_color,
            border: Border {
                color: if is_active {
                    Color::from_rgba(1.0, 0.23, 0.36, 0.35)
                } else {
                    Color::TRANSPARENT
                },
                width: if is_active { 1.0 } else { 0.0 },
                radius: 10.0.into(),
            },
            ..Default::default()
        }
    }
}

pub fn search_input_style(_theme: &Theme, status: text_input::Status) -> text_input::Style {
    let border_color = match status {
        text_input::Status::Focused => ACCENT,
        text_input::Status::Hovered => Color::from_rgba(1.0, 1.0, 1.0, 0.22),
        _ => BORDER_SUBTLE,
    };
    text_input::Style {
        background: Background::Color(Color::from_rgba(1.0, 1.0, 1.0, 0.06)),
        border: Border {
            color: border_color,
            width: 1.0,
            radius: 10.0.into(),
        },
        icon: TEXT_SECONDARY,
        placeholder: TEXT_MUTED,
        value: TEXT_PRIMARY,
        selection: Color::from_rgba(1.0, 0.23, 0.36, 0.35),
    }
}

pub fn fluent_slider_style(_theme: &Theme, status: slider::Status) -> slider::Style {
    let handle_radius = match status {
        slider::Status::Hovered | slider::Status::Dragged => 7.0,
        _ => 5.0,
    };
    slider::Style {
        rail: slider::Rail {
            backgrounds: (
                Background::Color(ACCENT),
                Background::Color(Color::from_rgba(1.0, 1.0, 1.0, 0.16)),
            ),
            width: 4.0,
            border: Border {
                radius: 99.0.into(),
                ..Default::default()
            },
        },
        handle: slider::Handle {
            shape: slider::HandleShape::Circle {
                radius: handle_radius,
            },
            background: Background::Color(Color::WHITE),
            border_width: 2.0,
            border_color: ACCENT,
        },
    }
}

pub fn fluent_scrollable_style(theme: &Theme, status: scrollable::Status) -> scrollable::Style {
    let mut style = scrollable::default(theme, status);
    let scroller_alpha = match status {
        scrollable::Status::Hovered { .. } | scrollable::Status::Dragged { .. } => 0.35,
        _ => 0.14,
    };
    style.vertical_rail.background = None;
    style.vertical_rail.border = Border::default();
    style.vertical_rail.scroller.color = Color::from_rgba(1.0, 1.0, 1.0, scroller_alpha);
    style.vertical_rail.scroller.border = Border {
        radius: 99.0.into(),
        ..Default::default()
    };
    style
}
