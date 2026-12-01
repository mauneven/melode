# Melos

A fast, lightweight, genuinely native **Windows 11** YouTube Music client built with **WinUI 3 (Windows App SDK)** + a **100% Rust core engine** (`melos_core.dll`).

## Architecture
- **`app/` — Official Microsoft WinUI 3 Native Windows 11 UI**:
  - Real `MicaBackdrop` (Mica Alt) and seamless integrated tall Windows 11 titlebar (`ExtendsContentIntoTitleBar`).
  - Authentic Windows 11 Fluent controls (`AutoSuggestBox`, `SelectorBar`, `PersonPicture`, `Slider`, `Segoe UI Variable`, `Segoe Fluent Icons`).
  - Automatic Google / YouTube Music Sign-In via embedded native `WebView2` dialog (captures session cookies automatically and closes — zero manual setup).
  - Native Windows 11 System Media Transport Controls (`SMTC`) for media keys, volume flyout, and lock screen.
- **`core/` — 100% Rust Engine (`melos_core.dll`)**:
  - Pure Rust AAC/MP4 decoding (`symphonia`) + direct WASAPI output (`cpal`).
  - Native YouTube Music InnerTube API client (Search, Home recommendations, Explore moods/genres/charts, Library, Up Next Radio).
  - Real-time synced animated lyrics (`LRCLIB` + YouTube Music fallback).
  - Local Windows DPAPI (`CryptProtectData`) encrypted session storage.

## Building from Source

```powershell
# 1. Build the Rust core engine
cd core
cargo build --release

# 2. Build the native WinUI 3 Windows 11 app
cd ..\app
dotnet build Melos.csproj -c Release -p:Platform=x64
```

## License

MIT License — see [LICENSE](LICENSE).
