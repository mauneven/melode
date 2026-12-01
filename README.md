# Melos

A fast, lightweight, 100% native Windows 11 YouTube Music client written in Rust.

## Highlights
- **100% Native Rust**: GPU-accelerated UI (`iced` / `wgpu`), zero Electron, zero WebView2.
- **Windows 11 Fluent Look**: Real Mica backdrop (`DwmSetWindowAttribute`), dark translucent surfaces, smooth animations, and native Windows Media Controls (SMTC).
- **Pure Rust Audio Engine**: Native AAC/M4A decoding (`symphonia`) with direct WASAPI output (`cpal`).
- **Synced Animated Lyrics**: Real-time time-synced lyrics with active-line focus and click-to-seek.
- **Privacy & Security**: Session credentials are encrypted locally using Windows DPAPI (`CryptProtectData`).

## Roadmap
- [x] **Stage 1 (MVP)**: Search, native audio playback, Windows 11 Mica UI (player on left, search & navigation top-right), synced animated lyrics, sign in / sign out.
- [ ] **Stage 2**: Home recommendations feed & Explore (moods, genres, charts).
- [ ] **Stage 3**: Library (playlists, albums, liked songs, playlist editing) & queue management.
- [ ] **Stage 4**: MSIX packaging & Microsoft Store release.

## Building from Source

```powershell
cargo build --release
```

## License

MIT License — see [LICENSE](LICENSE).
