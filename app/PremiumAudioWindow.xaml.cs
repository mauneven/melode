using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Graphics;
using WinRT.Interop;

namespace Melos;

public sealed record PremiumAudioStateDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("pos")] double Pos,
    [property: JsonPropertyName("dur")] double Dur,
    [property: JsonPropertyName("ended")] bool Ended,
    [property: JsonPropertyName("afmt")] string Afmt,
    [property: JsonPropertyName("hasPlayer")] bool HasPlayer
);

/// Dedicated off-screen 480x360 tool window (no taskbar, no Alt+Tab, zero focus/scroll interference with MainWindow)
/// that hosts YouTube Music's official movie_player for authentic 256 kbps Premium audio (Opus 774 / AAC 141).
public sealed partial class PremiumAudioWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int SW_SHOWNOACTIVATE = 4;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private bool _ready;
    private bool _pageLoaded;
    private string? _pendingVideoId;
    private double _volume = 85;
    private bool _muted;

    public PremiumAudioWindow()
    {
        this.InitializeComponent();

        // Hide from taskbar, Alt+Tab, and place completely off-screen at full 480x360 so #movie_player mounts properly!
        AppWindow.IsShownInSwitchers = false;
        AppWindow.MoveAndResize(new RectInt32(-32000, -32000, 480, 360));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }

        var hwnd = WindowNative.GetWindowHandle(this);
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        // Show without activating so MainWindow keeps focus 100%!
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    }

    public async Task<bool> EnsureReadyAsync()
    {
        if (_ready && AudioWebView.CoreWebView2 is not null) return true;

        try
        {
            var env = await WebViewEnv.GetSharedEnvironmentAsync();
            await AudioWebView.EnsureCoreWebView2Async(env);
            var core = AudioWebView.CoreWebView2;
            if (core is null) return false;

            // Block ALL script dialogs (never allow "Leave site?" popup!)
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.ScriptDialogOpening += (_, args) =>
            {
                try { args.Accept(); } catch { }
            };

            // Seed cookies from DPAPI session if WebView2 jar doesn't have Google auth yet
            await SyncSessionCookiesIfNeededAsync(core);

            // Inject beforeunload blocker + movie_player controller + high audio quality hook
            await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
                try {
                    const origAdd = Window.prototype.addEventListener;
                    Window.prototype.addEventListener = function(type, listener, options) {
                        if (type === 'beforeunload') return;
                        return origAdd.call(this, type, listener, options);
                    };
                    Object.defineProperty(window, 'onbeforeunload', { set: function(){}, get: function(){ return null; }, configurable: true });
                } catch {}

                window.__melosTargetId = null;

                window.__melosLoad = function(videoId, vol, muted) {
                    window.__melosTargetId = videoId;
                    const p = document.getElementById('movie_player');
                    if (p && typeof p.loadVideoById === 'function') {
                        try {
                            p.setVolume(Math.round(vol));
                            if (muted) p.mute(); else p.unMute();
                            p.loadVideoById({ videoId: videoId, startSeconds: 0 });
                            if (typeof p.setPlaybackQualityRange === 'function') {
                                p.setPlaybackQualityRange('hd1080', 'hd1080');
                            }
                            p.playVideo();
                            return 'loaded';
                        } catch (e) {}
                    }
                    return 'navigate';
                };

                window.__melosSetVol = function(vol, muted) {
                    const p = document.getElementById('movie_player');
                    if (p && typeof p.setVolume === 'function') {
                        p.setVolume(Math.round(vol));
                        if (muted) p.mute(); else p.unMute();
                    }
                    const v = document.querySelector('video');
                    if (v) { v.volume = vol / 100.0; v.muted = !!muted; }
                };

                window.__melosState = function() {
                    const p = document.getElementById('movie_player');
                    const v = document.querySelector('video');
                    let afmt = '';
                    let status = 'loading';
                    let pos = 0;
                    let dur = 0;
                    let ended = false;

                    if (p && typeof p.getPlayerState === 'function') {
                        try {
                            const ps = p.getPlayerState();
                            dur = Number(p.getDuration ? p.getDuration() : 0) || 0;
                            pos = Number(p.getCurrentTime ? p.getCurrentTime() : 0) || 0;
                            if (p.getStatsForNerds) {
                                const stats = p.getStatsForNerds();
                                if (stats) {
                                    afmt = String(stats.afmt || stats.audio_fmt || stats.fmt || '');
                                }
                            }
                            if (!afmt) {
                                const entries = performance.getEntriesByType('resource');
                                for (let i = entries.length - 1; i >= 0; i--) {
                                    const n = entries[i].name || '';
                                    if (n.includes('videoplayback')) {
                                        const m = n.match(/[?&]itag=(774|141|251|140|250|249|139)\b/);
                                        if (m) { afmt = m[1]; break; }
                                    }
                                }
                            }
                            if (ps === 1) status = 'playing';
                            else if (ps === 2) status = 'paused';
                            else if (ps === 0) { status = 'paused'; ended = true; }
                            else status = 'loading';

                            // Stop YouTube Music from auto-advancing on its own so Melos queue controls next track
                            if (dur > 5 && pos >= dur - 0.35) {
                                ended = true;
                                try { p.pauseVideo(); } catch {}
                            }
                            return JSON.stringify({ status, pos, dur, ended, afmt, hasPlayer: true });
                        } catch {}
                    }

                    if (v) {
                        dur = isFinite(v.duration) ? v.duration : 0;
                        pos = isFinite(v.currentTime) ? v.currentTime : 0;
                        ended = !!v.ended || (dur > 5 && pos >= dur - 0.35);
                        status = ended ? 'paused' : (v.paused ? (dur > 0 ? 'paused' : 'loading') : 'playing');
                        return JSON.stringify({ status, pos, dur, ended, afmt, hasPlayer: true });
                    }

                    return JSON.stringify({ status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: false });
                };
            ");

            core.NavigationCompleted += async (_, args) =>
            {
                _pageLoaded = args.IsSuccess;
                AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow NavigationCompleted ok={args.IsSuccess} url={core.Source}");
                await ApplyVolumeAsync(_volume, _muted);
                await ExecJsAsync(@"
                    const kick = () => {
                        const p = document.getElementById('movie_player');
                        if (p && typeof p.playVideo === 'function') {
                            try {
                                if (typeof p.setPlaybackQualityRange === 'function') p.setPlaybackQualityRange('hd1080', 'hd1080');
                                p.playVideo();
                            } catch {}
                        }
                        const v = document.querySelector('video');
                        if (v && v.paused && !v.ended) v.play().catch(()=>{});
                    };
                    kick();
                    setTimeout(kick, 400);
                    setTimeout(kick, 1000);
                ");
            };

            _ready = true;
            AudioQualityHelper.LogDiagnostic("PremiumAudioWindow initialized cleanly (480x360 off-screen)");
            return true;
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow init error: {ex.Message}");
            return false;
        }
    }

    private static async Task SyncSessionCookiesIfNeededAsync(CoreWebView2 core)
    {
        var saved = CoreBridge.GetSessionCookies();
        if (string.IsNullOrWhiteSpace(saved)) return;

        var existing = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
        bool hasAuth = existing.Any(c => c.Name == "__Secure-3PAPISID" || c.Name == "SAPISID");
        if (hasAuth)
        {
            AudioQualityHelper.LogDiagnostic("WebView2 already has active Google session cookies.");
            return;
        }

        int added = 0;
        foreach (var part in saved.Split(';'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var name = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val)) continue;

            try
            {
                string domain = name.StartsWith("__Host-", StringComparison.Ordinal)
                    ? "music.youtube.com"
                    : ".youtube.com";
                var ck = core.CookieManager.CreateCookie(name, val, domain, "/");
                ck.IsSecure = true;
                ck.Expires = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
                if (name.Contains("3P", StringComparison.Ordinal))
                    ck.SameSite = CoreWebView2CookieSameSiteKind.None;
                core.CookieManager.AddOrUpdateCookie(ck);
                added++;
            }
            catch { }
        }
        AudioQualityHelper.LogDiagnostic($"Seeded {added} session cookies into WebView2.");
    }

    public async Task PlayVideoAsync(string videoId, double volume, bool muted)
    {
        _pendingVideoId = videoId;
        _volume = volume;
        _muted = muted;

        if (!await EnsureReadyAsync() || AudioWebView.CoreWebView2 is null) return;
        if (_pendingVideoId != videoId) return;

        var volStr = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var mutedStr = muted ? "true" : "false";

        // Fast path: if music.youtube.com is already loaded with #movie_player, switch in <0.3s via loadVideoById (ZERO reload!)
        if (_pageLoaded && (AudioWebView.CoreWebView2.Source ?? "").StartsWith("https://music.youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            var res = await ExecJsAsync($"window.__melosLoad('{videoId}', {volStr}, {mutedStr})");
            if (res.Contains("loaded", StringComparison.OrdinalIgnoreCase))
            {
                AudioQualityHelper.LogDiagnostic($"Fast-switched to {videoId} via movie_player.loadVideoById");
                return;
            }
        }

        AudioQualityHelper.LogDiagnostic($"Navigating PremiumAudioWindow to watch?v={videoId}");
        AudioWebView.CoreWebView2.Navigate($"https://music.youtube.com/watch?v={videoId}");
    }

    public async Task<PremiumAudioStateDto?> PollStateAsync()
    {
        if (!_ready || AudioWebView.CoreWebView2 is null) return null;
        try
        {
            var raw = await AudioWebView.CoreWebView2.ExecuteScriptAsync("window.__melosState ? window.__melosState() : ''");
            var unescaped = JsonSerializer.Deserialize<string>(raw);
            if (string.IsNullOrEmpty(unescaped)) return null;
            return JsonSerializer.Deserialize<PremiumAudioStateDto>(unescaped);
        }
        catch
        {
            return null;
        }
    }

    public Task PauseAsync() =>
        ExecJsAsync("(() => { const p = document.getElementById('movie_player'); if (p && p.pauseVideo) p.pauseVideo(); const v = document.querySelector('video'); if (v) v.pause(); })()");

    public Task ResumeAsync() =>
        ExecJsAsync("(() => { const p = document.getElementById('movie_player'); if (p && p.playVideo) p.playVideo(); const v = document.querySelector('video'); if (v) v.play().catch(()=>{}); })()");

    public Task SeekAsync(double secs)
    {
        var s = secs.ToString("0.00", CultureInfo.InvariantCulture);
        return ExecJsAsync($"(() => {{ const p = document.getElementById('movie_player'); if (p && p.seekTo) p.seekTo({s}, true); else {{ const v = document.querySelector('video'); if (v) v.currentTime = {s}; }} }})()");
    }

    public Task ApplyVolumeAsync(double volume, bool muted)
    {
        _volume = volume;
        _muted = muted;
        var v = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = muted ? "true" : "false";
        return ExecJsAsync($"window.__melosSetVol && window.__melosSetVol({v}, {m})");
    }

    public Task StopAsync()
    {
        _pendingVideoId = null;
        return ExecJsAsync("(() => { const p = document.getElementById('movie_player'); if (p && p.stopVideo) p.stopVideo(); const v = document.querySelector('video'); if (v) { v.pause(); } })()");
    }

    private async Task<string> ExecJsAsync(string script)
    {
        if (!_ready || AudioWebView.CoreWebView2 is null) return string.Empty;
        try { return await AudioWebView.CoreWebView2.ExecuteScriptAsync(script) ?? string.Empty; }
        catch { return string.Empty; }
    }
}
