use iced::widget::svg;
use iced::{Color, Length};

fn make_svg<'a>(data: &'static [u8], size: f32, color: Color) -> svg::Svg<'a> {
    svg::Svg::new(svg::Handle::from_memory(data))
        .width(Length::Fixed(size))
        .height(Length::Fixed(size))
        .style(move |_theme, _status| svg::Style { color: Some(color) })
}

pub fn play<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="currentColor"><path d="M8 5.14v13.72a1 1 0 0 0 1.52.85l11.02-6.86a1 1 0 0 0 0-1.7L9.52 4.29A1 1 0 0 0 8 5.14z"/></svg>"#,
        size,
        color,
    )
}

pub fn pause<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="currentColor"><rect x="6" y="4" width="4.5" height="16" rx="1.5"/><rect x="13.5" y="4" width="4.5" height="16" rx="1.5"/></svg>"#,
        size,
        color,
    )
}

pub fn next<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="currentColor"><path d="M5.5 5.6a1 1 0 0 1 1.53-.85l8.47 5.4a1 1 0 0 1 0 1.7l-8.47 5.4a1 1 0 0 1-1.53-.85V5.6z"/><rect x="17" y="5" width="2.2" height="14" rx="1.1"/></svg>"#,
        size,
        color,
    )
}

pub fn prev<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="currentColor"><path d="M18.5 5.6a1 1 0 0 0-1.53-.85l-8.47 5.4a1 1 0 0 0 0 1.7l8.47 5.4a1 1 0 0 0 1.53-.85V5.6z"/><rect x="4.8" y="5" width="2.2" height="14" rx="1.1"/></svg>"#,
        size,
        color,
    )
}

pub fn shuffle<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="16 3 21 3 21 8"/><line x1="4" y1="20" x2="21" y2="3"/><polyline points="21 16 21 21 16 21"/><line x1="15" y1="15" x2="21" y2="21"/><line x1="4" y1="4" x2="9" y2="9"/></svg>"#,
        size,
        color,
    )
}

pub fn repeat<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="17 1 21 5 17 9"/><path d="M3 11V9a4 4 0 0 1 4-4h14"/><polyline points="7 23 3 19 7 15"/><path d="M21 13v2a4 4 0 0 1-4 4H3"/></svg>"#,
        size,
        color,
    )
}

pub fn lyrics<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 1a3 3 0 0 0-3 3v8a3 3 0 0 0 6 0V4a3 3 0 0 0-3-3z"/><path d="M19 10v2a7 7 0 0 1-14 0v-2"/><line x1="12" y1="19" x2="12" y2="23"/><line x1="8" y1="23" x2="16" y2="23"/></svg>"#,
        size,
        color,
    )
}

pub fn volume<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><path d="M15.54 8.46a5 5 0 0 1 0 7.07"/><path d="M19.07 4.93a10 10 0 0 1 0 14.14"/></svg>"#,
        size,
        color,
    )
}

pub fn volume_muted<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><line x1="23" y1="9" x2="17" y2="15"/><line x1="17" y1="9" x2="23" y2="15"/></svg>"#,
        size,
        color,
    )
}

pub fn search<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/></svg>"#,
        size,
        color,
    )
}

pub fn home<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 9l9-7 9 7v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/><polyline points="9 22 9 12 15 12 15 22"/></svg>"#,
        size,
        color,
    )
}

pub fn explore<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><polygon points="16.24 7.76 14.12 14.12 7.76 16.24 9.88 9.88 16.24 7.76"/></svg>"#,
        size,
        color,
    )
}

pub fn library<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 18V5l12-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="18" cy="16" r="3"/></svg>"#,
        size,
        color,
    )
}

pub fn user<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2"/><circle cx="12" cy="7" r="4"/></svg>"#,
        size,
        color,
    )
}

pub fn logout<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4"/><polyline points="16 17 21 12 16 7"/><line x1="21" y1="12" x2="9" y2="12"/></svg>"#,
        size,
        color,
    )
}

pub fn music_note<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M9 18V5l12-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="18" cy="16" r="3"/></svg>"#,
        size,
        color,
    )
}

pub fn queue<'a>(size: f32, color: Color) -> svg::Svg<'a> {
    make_svg(
        br#"<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><line x1="8" y1="6" x2="21" y2="6"/><line x1="8" y1="12" x2="21" y2="12"/><line x1="8" y1="18" x2="21" y2="18"/><line x1="3" y1="6" x2="3.01" y2="6"/><line x1="3" y1="12" x2="3.01" y2="12"/><line x1="3" y1="18" x2="3.01" y2="18"/></svg>"#,
        size,
        color,
    )
}
