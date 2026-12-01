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
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("pos")] double Pos,
    [property: JsonPropertyName("dur")] double Dur,
    [property: JsonPropertyName("ended")] bool Ended,
    [property: JsonPropertyName("afmt")] string Afmt,
    [property: JsonPropertyName("hasPlayer")] bool HasPlayer
);

/// Dedicated off-screen 480x360 tool window (no taskbar, no Alt+Tab, zero focus/scroll interference)
/// hosting YouTube Music's official player for authentic 256 kbps Premium audio.
/// Uses a zero-polling push model (WebMessageReceived at 4 Hz) so MainWindow's UI thread NEVER freezes,
/// and enforces strict video_id verification so a wrong/radio song can NEVER play.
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
    private string? _targetVideoId;
    private double _volume = 85;
    private bool _muted;

    /// Fired at ~4 Hz from WebView2's push loop with verified state (zero ExecuteScriptAsync polling!).
    public event Action<PremiumAudioStateDto>? StateReceived;

    public PremiumAudioWindow()
    {
        this.InitializeComponent();

        // Hide from taskbar, Alt+Tab, and place completely off-screen at 480x360 so #movie_player mounts cleanly
        try { AppWindow.IsShownInSwitchers = false; } catch { }
        try { AppWindow.MoveAndResize(new RectInt32(-32000, -32000, 480, 360)); } catch { }
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMinimizable = false;
                presenter.IsMaximizable = false;
                presenter.IsResizable = false;
                presenter.SetBorderAndTitleBar(false, false);
            }
        }
        catch { }

        var hwnd = WindowNative.GetWindowHandle(this);
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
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

            // Drop heavy off-screen artwork/image downloads to keep CPU & RAM ultra-low and switches fast
            core.AddWebResourceRequestedFilter("*://lh3.googleusercontent.com/*", CoreWebView2WebResourceContext.Image);
            core.AddWebResourceRequestedFilter("*://i.ytimg.com/*", CoreWebView2WebResourceContext.Image);
            core.AddWebResourceRequestedFilter("*://yt3.ggpht.com/*", CoreWebView2WebResourceContext.Image);
            core.WebResourceRequested += (_, args) =>
            {
                try
                {
                    args.Response = env.CreateWebResourceResponse(null, 204, "No Content", "");
                }
                catch { }
            };

            // Receive lightweight 4 Hz JSON push updates from WebView2 (ZERO ExecuteScriptAsync polling!)
            core.WebMessageReceived += (_, args) =>
            {
                try
                {
                    var json = args.TryGetWebMessageAsString();
                    if (string.IsNullOrEmpty(json)) return;
                    var dto = JsonSerializer.Deserialize<PremiumAudioStateDto>(json);
                    if (dto is not null)
                    {
                        StateReceived?.Invoke(dto);
                    }
                }
                catch { }
            };

            // Seed cookies from DPAPI session if WebView2 jar doesn't have Google auth yet
            await SyncSessionCookiesIfNeededAsync(core);

            // Inject beforeunload blocker + strict videoId guard + 4 Hz push emitter
            await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
                try {
                    const origAdd = Window.prototype.addEventListener;
                    Window.prototype.addEventListener = function(type, listener, options) {
                        if (type === 'beforeunload') return;
                        return origAdd.call(this, type, listener, options);
                    };
                    Object.defineProperty(window, 'onbeforeunload', { set: function(){}, get: function(){ return null; }, configurable: true });
                } catch {}

                // Read the exact target videoId from the URL (?v=...) so it is 100% locked from frame 0!
                window.__melosTargetId = new URLSearchParams(location.search).get('v') || '';
                window.__melosVol = 85;
                window.__melosMuted = false;
                window.__melosEndedSent = false;
                window.__melosCachedAfmt = '';
                window.__melosLastAfmtCheck = 0;
                window.__melosQualityApplied = false;

                window.__melosSetTarget = function(videoId, vol, muted) {
                    if (videoId) window.__melosTargetId = videoId;
                    window.__melosVol = vol;
                    window.__melosMuted = !!muted;
                    window.__melosApplyVol(vol, muted);
                };

                window.__melosApplyVol = function(vol, muted) {
                    window.__melosVol = vol;
                    window.__melosMuted = !!muted;
                    const p = document.getElementById('movie_player');
                    if (p && typeof p.setVolume === 'function') {
                        try {
                            p.setVolume(Math.round(vol));
                            if (muted) p.mute(); else p.unMute();
                        } catch {}
                    }
                    const v = document.querySelector('video');
                    if (v) {
                        try { v.volume = Math.max(0, Math.min(1, vol / 100.0)); v.muted = !!muted; } catch {}
                    }
                };

                window.__melosStopAll = function() {
                    window.__melosTargetId = '';
                    try {
                        const p = document.getElementById('movie_player');
                        if (p) {
                            if (p.mute) p.mute();
                            if (p.pauseVideo) p.pauseVideo();
                            if (p.stopVideo) p.stopVideo();
                        }
                    } catch {}
                    try {
                        document.querySelectorAll('video, audio').forEach(el => {
                            el.muted = true;
                            el.pause();
                        });
                    } catch {}
                };

                // Lightweight 4 Hz push loop running in Edge's separate renderer process (0 ms on Melos UI thread!)
                setInterval(() => {
                    try {
                        const target = window.__melosTargetId;
                        if (!target || !window.chrome || !window.chrome.webview) return;

                        const p = document.getElementById('movie_player');
                        if (!p || typeof p.getPlayerState !== 'function') {
                            window.chrome.webview.postMessage(JSON.stringify({
                                videoId: target, status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: false
                            }));
                            return;
                        }

                        const vdata = p.getVideoData ? p.getVideoData() : null;
                        const curId = (vdata && vdata.video_id) ? String(vdata.video_id) : '';

                        // STRICT TRACK GUARD: If YouTube Music ever tries to play a DIFFERENT/radio song, mute & pause IMMEDIATELY!
                        if (curId && curId !== target) {
                            try { p.mute(); p.pauseVideo(); } catch {}
                            const v = document.querySelector('video');
                            if (v) { try { v.muted = true; v.pause(); } catch {} }
                            return;
                        }

                        // If player just mounted on our exact watch?v=target URL with empty curId, kick playback!
                        if (!curId) {
                            const urlVid = new URLSearchParams(location.search).get('v') || '';
                            if (urlVid === target) {
                                try {
                                    p.setVolume(Math.round(window.__melosVol));
                                    if (window.__melosMuted) p.mute(); else p.unMute();
                                    if (typeof p.playVideo === 'function') p.playVideo();
                                } catch {}
                                const v = document.querySelector('video');
                                if (v && v.paused && !v.ended) {
                                    try { v.play().catch(() => {}); } catch {}
                                }
                            }
                            window.chrome.webview.postMessage(JSON.stringify({
                                videoId: target, status: 'loading', pos: 0, dur: 0, ended: false, afmt: '', hasPlayer: true
                            }));
                            return;
                        }

                        // Exact target video is mounted (curId === target)!
                        if (curId === target) {
                            if (!window.__melosQualityApplied) {
                                window.__melosQualityApplied = true;
                                try {
                                    p.setVolume(Math.round(window.__melosVol));
                                    if (window.__melosMuted) p.mute(); else p.unMute();
                                    if (typeof p.setPlaybackQualityRange === 'function') {
                                        p.setPlaybackQualityRange('hd1080', 'hd1080');
                                    }
                                } catch {}
                            }

                            const ps = p.getPlayerState();
                            const dur = Number(p.getDuration ? p.getDuration() : 0) || 0;
                            const pos = Number(p.getCurrentTime ? p.getCurrentTime() : 0) || 0;

                            // Refresh audio format from getStatsForNerds every 4s (catches ABR step-ups 140 -> 251/774/141!)
                            const now = Date.now();
                            const intervalMs = window.__melosCachedAfmt ? 4000 : 1200;
                            if (now - window.__melosLastAfmtCheck > intervalMs) {
                                window.__melosLastAfmtCheck = now;
                                try {
                                    if (p.getStatsForNerds) {
                                        const stats = p.getStatsForNerds();
                                        if (stats) {
                                            const raw = String(stats.afmt || stats.audio_fmt || stats.fmt || '');
                                            if (raw) window.__melosCachedAfmt = raw;
                                        }
                                    }
                                    if (!window.__melosCachedAfmt && performance && performance.getEntriesByType) {
                                        const entries = performance.getEntriesByType('resource');
                                        const stopAt = Math.max(0, entries.length - 30);
                                        for (let i = entries.length - 1; i >= stopAt; i--) {
                                            const n = entries[i].name || '';
                                            if (n.includes('videoplayback')) {
                                                const m = n.match(/[?&]itag=(774|141|251|140|250|249|139)\b/);
                                                if (m) { window.__melosCachedAfmt = m[1]; break; }
                                            }
                                        }
                                    }
                                } catch {}
                            }

                            let status = 'loading';
                            let ended = false;
                            if (ps === 1) status = 'playing';
                            else if (ps === 2) status = 'paused';
                            else if (ps === 0) { status = 'paused'; ended = true; }
                            else if (ps === -1 || ps === 5) {
                                // Unstarted or cued -> kick playback once
                                try { p.playVideo(); } catch {}
                            }

                            // Stop YouTube Music from auto-advancing to its own radio song at track end
                            if (dur > 5 && pos >= dur - 0.45) {
                                ended = true;
                                status = 'paused';
                                try { p.mute(); p.pauseVideo(); } catch {}
                            }

                            if (ended && window.__melosEndedSent) return;
                            if (ended) window.__melosEndedSent = true;

                            window.chrome.webview.postMessage(JSON.stringify({
                                videoId: curId,
                                status,
                                pos,
                                dur,
                                ended,
                                afmt: window.__melosCachedAfmt,
                                hasPlayer: true
                            }));
                        }
                    } catch {}
                }, 250);
            ");

            core.NavigationCompleted += async (_, args) =>
            {
                try
                {
                    AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow NavigationCompleted ok={args.IsSuccess} url={core.Source}");
                    var target = _targetVideoId ?? "";
                    var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
                    var m = _muted ? "true" : "false";
                    await ExecJsAsync($"window.__melosSetTarget && window.__melosSetTarget('{target}', {v}, {m})");
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow NavigationCompleted error: {ex.Message}");
                }
            };

            _ready = true;
            AudioQualityHelper.LogDiagnostic("PremiumAudioWindow initialized (push model, strict track guard)");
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
        _targetVideoId = videoId;
        _volume = volume;
        _muted = muted;

        if (!await EnsureReadyAsync() || AudioWebView.CoreWebView2 is null) return;
        if (_targetVideoId != videoId) return;

        // 1. Immediately mute & stop any previous audio (< 10ms) so old track NEVER bleeds into new track
        await ExecJsAsync("window.__melosStopAll && window.__melosStopAll()");
        if (_targetVideoId != videoId) return;

        // 2. Always navigate cleanly to watch?v={videoId} so YouTube Music's SPA plays the EXACT track (never stale radio!)
        try
        {
            AudioQualityHelper.LogDiagnostic($"Navigating PremiumAudioWindow to watch?v={videoId}");
            AudioWebView.CoreWebView2.Navigate($"https://music.youtube.com/watch?v={videoId}");
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow Navigate error for {videoId}: {ex.Message}");
        }
    }

    public Task PauseAsync() =>
        ExecJsAsync("(() => { const p = document.getElementById('movie_player'); if (p && p.pauseVideo) p.pauseVideo(); const v = document.querySelector('video'); if (v) v.pause(); })()");

    public Task ResumeAsync()
    {
        var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = _muted ? "true" : "false";
        return ExecJsAsync($"(() => {{ window.__melosEndedSent = false; window.__melosApplyVol && window.__melosApplyVol({v}, {m}); const p = document.getElementById('movie_player'); if (p && p.playVideo) p.playVideo(); const v = document.querySelector('video'); if (v) v.play().catch(()=>{{}}); }})()");
    }

    public Task SeekAsync(double secs)
    {
        var s = secs.ToString("0.00", CultureInfo.InvariantCulture);
        var v = _volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = _muted ? "true" : "false";
        return ExecJsAsync($"(() => {{ window.__melosEndedSent = false; window.__melosApplyVol && window.__melosApplyVol({v}, {m}); const p = document.getElementById('movie_player'); if (p && p.seekTo) p.seekTo({s}, true); else {{ const v = document.querySelector('video'); if (v) v.currentTime = {s}; }} }})()");
    }

    public Task ApplyVolumeAsync(double volume, bool muted)
    {
        _volume = volume;
        _muted = muted;
        var v = volume.ToString("0.0", CultureInfo.InvariantCulture);
        var m = muted ? "true" : "false";
        return ExecJsAsync($"window.__melosApplyVol && window.__melosApplyVol({v}, {m})");
    }

    public Task StopAsync()
    {
        _targetVideoId = null;
        return ExecJsAsync("window.__melosStopAll && window.__melosStopAll()");
    }

    private async Task<string> ExecJsAsync(string script)
    {
        if (!_ready || AudioWebView.CoreWebView2 is null) return string.Empty;
        try { return await AudioWebView.CoreWebView2.ExecuteScriptAsync(script) ?? string.Empty; }
        catch { return string.Empty; }
    }
}
