using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Graphics;
using Windows.Media;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace Melos;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _pollTimer;
    private readonly ObservableCollection<TrackDto> _queue = new();
    private readonly List<TrackDto> _recentTracks = new();

    private TrackDto? _currentTrack;
    private int _queueIndex = -1;
    private bool _shuffle;
    private int _repeatMode; // 0=Off, 1=All, 2=One
    private bool _isMuted;
    private double _volume = 85;
    private bool _isDraggingSeek;
    private bool _initialized;
    private string _playbackStatus = "stopped";
    private double _durationSecs;
    private string _currentSearchQuery = string.Empty;
    private string _currentSearchFilter = "songs";
    private string _activePage = "home";
    private string _previousPage = "home";

    // Sidebar drag resize state
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;

    // Premium 256 kbps WebView2 audio host state
    private bool _usePremiumWebAudio;
    private bool _premiumWebViewReady;
    private bool _premiumPollBusy;
    private bool _premiumEndedHandled;
    private string? _premiumActiveVideoId;

    // Instant live search debounce
    private CancellationTokenSource? _suggestCts;

    // Cached feeds & settings
    private AppSettingsDto _settings = new("es", "max", 392.0);
    private List<ShelfDto>? _homeCache;
    private ExploreDataDto? _exploreCache;
    private LibraryDataDto? _libraryCache;
    private AccountInfoDto _account = new(false, "", "", null, false);

    // Huge smooth GPU-animated synced lyrics state
    private List<LyricLineDto> _syncedLines = new();
    private readonly List<LyricRowVisual> _lyricControls = new();
    private int _activeLyricIndex = -1;

    // Single active track-change storyboard + duplicate-play guard
    private Storyboard? _trackAnimStoryboard;
    private string? _lastPlayedVideoId;
    private DateTime _lastPlayedAt = DateTime.MinValue;
    private string? _activeCollectionBrowseId;
    private CollectionDetailDto? _activeCollection;
    private readonly Dictionary<ScrollViewer, (double TargetY, long LastTickMs)> _wheelTargets = new();

    private sealed record LyricRowVisual(
        Button Button,
        Border AccentBar,
        TextBlock Text,
        ScaleTransform Scale);

    private sealed record WebAudioStateDto(
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("pos")] double Pos,
        [property: JsonPropertyName("dur")] double Dur,
        [property: JsonPropertyName("ended")] bool Ended,
        [property: JsonPropertyName("quality")] string Quality
    );

    // Native Windows 11 SMTC
    private SystemMediaTransportControls? _smtc;

    public MainWindow()
    {
        this.InitializeComponent();

        // 1. Authentic Windows 11 Mica Alt + Integrated Tall TitleBar
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.Resize(new SizeInt32(1340, 840));

        // 2. Initialize Rust Core Engine + Settings
        CoreBridge.Init();
        _settings = CoreBridge.GetSettings();
        L10n.Lang = _settings.Language;

        // Apply saved sidebar width cleanly
        var initW = Math.Clamp(_settings.SidebarWidth > 100 ? _settings.SidebarWidth : 392.0, 320.0, 660.0);
        SidebarColumn.Width = new GridLength(initW);
        UpdateResponsiveCoverSize(initW);

        QueueListView.ItemsSource = _queue;
        _queue.CollectionChanged += (_, _) =>
        {
            // Keep _queueIndex synced when user drags & reorders songs in the Queue!
            if (_currentTrack is not null)
            {
                int idx = -1;
                for (int i = 0; i < _queue.Count; i++)
                {
                    if (_queue[i].VideoId == _currentTrack.VideoId)
                    {
                        idx = i;
                        break;
                    }
                }
                _queueIndex = idx;
                if (idx >= 0 && QueueListView.SelectedIndex != idx)
                    QueueListView.SelectedIndex = idx;
            }
            QueueHeaderText.Text = $"{L10n.Get("up_next")} ({_queue.Count})";
        };

        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);

        // Deterministic, smooth mouse-wheel scrolling isolated per panel (never leaks from Queue/Lyrics to Right panel, never locks at bottom!)
        AttachIsolatedWheelScroll(MainContentStack, () => MainContentScroll);
        AttachIsolatedWheelScroll(MainContentScroll, () => MainContentScroll);
        AttachIsolatedWheelScroll(LyricsLinesPanel, () => LyricsScrollViewer);
        AttachIsolatedWheelScroll(LyricsStage, () => LyricsScrollViewer);
        AttachIsolatedWheelScroll(QueueStage, () => FindDescendant<ScrollViewer>(QueueListView));
        AttachIsolatedWheelScroll(QueueListView, () => FindDescendant<ScrollViewer>(QueueListView));

        // Set horizontal resize cursor on splitter
        try
        {
            var prop = typeof(UIElement).GetProperty("ProtectedCursor",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop?.SetValue(SidebarSplitter, InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
        }
        catch { }

        _initialized = true;

        ApplyLocalization();
        InitializeSmtc();

        _account = CoreBridge.GetAccount();
        UpdateAccountUi();
        _ = LoadHomeAsync();

        // Smooth 30 FPS poll timer for Rust WASAPI + Premium 256 kbps host + synced lyrics
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();

        Closed += (_, _) =>
        {
            _pollTimer.Stop();
            CoreBridge.Stop();
        };
    }

    // ==================== ISOLATED RELIABLE MOUSE-WHEEL SCROLLING ====================
    private void AttachIsolatedWheelScroll(UIElement element, Func<ScrollViewer?> getScroller)
    {
        element.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((s, e) =>
        {
            if (e.Handled) return;
            var sv = getScroller();
            if (sv is null)
            {
                e.Handled = true;
                return;
            }

            int delta = e.GetCurrentPoint(element).Properties.MouseWheelDelta;
            if (delta == 0) return;

            double maxScroll = sv.ScrollableHeight;
            if (maxScroll <= 0.5)
            {
                // Still mark handled so wheeling over an empty/short Queue NEVER scrolls the right panel!
                e.Handled = true;
                return;
            }

            long now = Environment.TickCount64;
            double baseOffset = sv.VerticalOffset;
            if (_wheelTargets.TryGetValue(sv, out var prev) && (now - prev.LastTickMs) < 260)
            {
                baseOffset = prev.TargetY;
            }

            double step = -delta * 0.95;
            double nextOffset = Math.Clamp(baseOffset + step, 0.0, maxScroll);
            _wheelTargets[sv] = (nextOffset, now);

            sv.ChangeView(null, nextOffset, null, disableAnimation: false);
            e.Handled = true;
        }), handledEventsToo: false);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    // ==================== RESIZABLE SIDEBAR SPLITTER ====================
    private void UpdateResponsiveCoverSize(double sidebarWidth)
    {
        double size = Math.Clamp(sidebarWidth - 96.0, 220.0, 340.0);
        CoverAnimatedHost.Width = size;
        CoverAnimatedHost.Height = size;
        CoverBorder.Width = size;
        CoverBorder.Height = size;
    }

    private void SidebarSplitter_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        SplitterLine.Opacity = 0.45;
    }

    private void SidebarSplitter_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar) SplitterLine.Opacity = 0;
    }

    private void SidebarSplitter_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isResizingSidebar = true;
        _resizeStartX = e.GetCurrentPoint(null).Position.X;
        _resizeStartWidth = SidebarColumn.ActualWidth;
        SidebarSplitter.CapturePointer(e.Pointer);
        SplitterLine.Opacity = 0.85;
    }

    private void SidebarSplitter_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar) return;
        double currentX = e.GetCurrentPoint(null).Position.X;
        double delta = currentX - _resizeStartX;
        double newWidth = Math.Clamp(_resizeStartWidth + delta, 320.0, 660.0);
        SidebarColumn.Width = new GridLength(newWidth);
        UpdateResponsiveCoverSize(newWidth);
    }

    private void SidebarSplitter_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isResizingSidebar) return;
        _isResizingSidebar = false;
        SidebarSplitter.ReleasePointerCaptures();
        SplitterLine.Opacity = 0;

        double finalW = Math.Round(SidebarColumn.ActualWidth);
        if (Math.Abs(finalW - _settings.SidebarWidth) >= 2)
        {
            _settings = CoreBridge.SaveSettings(_settings with { SidebarWidth = finalW });
        }
    }

    // ==================== PREMIUM 256 KBPS AUDIO ENGINE (Official YouTube Music Stream) ====================
    private bool ShouldUsePremiumMaxAudio() =>
        _account.SignedIn && _settings.AudioQuality == "max";

    private async Task<bool> EnsurePremiumWebAudioReadyAsync()
    {
        if (_premiumWebViewReady && PremiumAudioHost.CoreWebView2 is not null)
            return true;

        try
        {
            var env = await WebViewEnv.GetSharedEnvironmentAsync();
            await PremiumAudioHost.EnsureCoreWebView2Async(env);
            var core = PremiumAudioHost.CoreWebView2;
            if (core is null) return false;

            // 1. NEVER allow "Leave site?" or any script dialog to appear!
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.ScriptDialogOpening += (_, args) =>
            {
                try { args.Accept(); } catch { }
            };

            // Keep PremiumAudioHost Visible (at off-canvas Margin -200,-200) so WinUI 3 NEVER suspends audio playback!

            // Sync saved DPAPI session cookies into WebView2 so existing logins immediately get Premium 256 kbps
            var savedCookieHeader = CoreBridge.GetSessionCookies();
            if (!string.IsNullOrWhiteSpace(savedCookieHeader))
            {
                var existing = await core.CookieManager.GetCookiesAsync("https://music.youtube.com");
                bool hasAuth = existing.Any(c => c.Name == "__Secure-3PAPISID" || c.Name == "SAPISID");
                if (!hasAuth)
                {
                    foreach (var part in savedCookieHeader.Split(';'))
                    {
                        var eq = part.IndexOf('=');
                        if (eq <= 0) continue;
                        var name = part[..eq].Trim();
                        var val = part[(eq + 1)..].Trim();
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val)) continue;
                        try
                        {
                            var ck = core.CookieManager.CreateCookie(name, val, ".youtube.com", "/");
                            ck.IsSecure = true;
                            core.CookieManager.AddOrUpdateCookie(ck);
                        }
                        catch { }
                    }
                }
            }

            // Inject beforeunload blocker + high-quality preference + lightweight audio state bridge
            await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
                try {
                    const origAdd = Window.prototype.addEventListener;
                    Window.prototype.addEventListener = function(type, listener, options) {
                        if (type === 'beforeunload') return;
                        return origAdd.call(this, type, listener, options);
                    };
                    Object.defineProperty(window, 'onbeforeunload', { set: function(){}, get: function(){ return null; }, configurable: true });
                    localStorage.setItem('yt-player-quality', JSON.stringify({ data: 'hd1080', expiration: Date.now() + 31536000000, creation: Date.now() }));
                    localStorage.setItem('ytm-audio-quality', 'HIGH');
                } catch {}
                window.__melosState = function() {
                    const v = document.querySelector('video');
                    if (!v) return JSON.stringify({ status: 'loading', pos: 0, dur: 0, ended: false, quality: '' });
                    let q = '';
                    try {
                        const entries = performance.getEntriesByType('resource');
                        for (let i = entries.length - 1; i >= 0; i--) {
                            const n = entries[i].name || '';
                            if (n.includes('videoplayback') && n.includes('mime=audio')) {
                                const m = n.match(/[?&]itag=(\d+)/);
                                if (m) {
                                    const tag = m[1];
                                    if (tag === '774') q = 'Opus 256 kbps';
                                    else if (tag === '141') q = 'AAC 256 kbps';
                                    else if (tag === '251') q = 'Opus 160 kbps';
                                    else if (tag === '140') q = 'AAC 128 kbps';
                                    else if (tag === '250') q = 'Opus 70 kbps';
                                    else if (tag === '139') q = 'AAC 48 kbps';
                                    else q = 'Premium HQ';
                                    break;
                                }
                            }
                        }
                    } catch {}
                    const dur = isFinite(v.duration) ? v.duration : 0;
                    const pos = isFinite(v.currentTime) ? v.currentTime : 0;
                    const ended = !!v.ended || (dur > 5 && pos >= dur - 0.35);
                    if (ended && !v.paused) { try { v.pause(); } catch {} }
                    const status = ended ? 'ended' : (v.paused ? (dur > 0 ? 'paused' : 'loading') : 'playing');
                    return JSON.stringify({ status, pos, dur, ended, quality: q });
                };
            ");

            core.NavigationCompleted += async (_, _) =>
            {
                await SyncPremiumAudioVolumeAsync();
                // Ensure playback starts cleanly on the target watch page
                await ExecPremiumJsAsync(@"
                    const tryPlay = () => {
                        const v = document.querySelector('video');
                        if (v) {
                            v.muted = " + (_isMuted ? "true" : "false") + @";
                            v.volume = " + (_volume / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + @";
                            if (v.paused && !v.ended) v.play().catch(()=>{});
                        }
                    };
                    tryPlay();
                    setTimeout(tryPlay, 450);
                    setTimeout(tryPlay, 1200);
                ");
            };

            _premiumWebViewReady = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task ExecPremiumJsAsync(string script)
    {
        if (!_premiumWebViewReady || PremiumAudioHost.CoreWebView2 is null) return;
        try { await PremiumAudioHost.CoreWebView2.ExecuteScriptAsync(script); } catch { }
    }

    private Task SyncPremiumAudioVolumeAsync()
    {
        var vol = (_volume / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        var muted = _isMuted ? "true" : "false";
        return ExecPremiumJsAsync($"(() => {{ const v = document.querySelector('video'); if (v) {{ v.volume = {vol}; v.muted = {muted}; }} }})()");
    }

    private async Task StopPremiumWebAudioAsync()
    {
        _premiumActiveVideoId = null;
        if (_premiumWebViewReady && PremiumAudioHost.CoreWebView2 is not null)
        {
            await ExecPremiumJsAsync("(() => { const v = document.querySelector('video'); if (v) { v.pause(); v.src = ''; } })()");
        }
    }

    // ==================== LOCALIZATION (ES / EN / PT) ====================
    private void ApplyLocalization()
    {
        ModeCoverItem.Text = L10n.Get("player");
        ModeLyricsItem.Text = L10n.Get("lyrics");
        ModeQueueItem.Text = L10n.Get("queue");
        NavHomeItem.Text = L10n.Get("home");
        NavExploreItem.Text = L10n.Get("explore");
        NavLibraryItem.Text = L10n.Get("library");
        SettingsNavLabel.Text = L10n.Get("settings");
        SearchBox.PlaceholderText = L10n.Get("search_placeholder");

        FilterSongs.Text = L10n.Get("filter_songs");
        FilterAll.Text = L10n.Get("filter_all");
        FilterAlbums.Text = L10n.Get("filter_albums");
        FilterPlaylists.Text = L10n.Get("filter_playlists");

        LibPlaylistsItem.Text = L10n.Get("playlists");
        LibAlbumsItem.Text = L10n.Get("albums");
        LibLikedItem.Text = L10n.Get("liked_songs");

        ToolTipService.SetToolTip(ShuffleButton, L10n.Get("shuffle"));
        ToolTipService.SetToolTip(PrevButton, L10n.Get("prev"));
        ToolTipService.SetToolTip(PlayPauseButton, L10n.Get("play_pause"));
        ToolTipService.SetToolTip(NextButton, L10n.Get("next"));
        ToolTipService.SetToolTip(BackButton, L10n.Get("back"));
        UpdateRepeatTooltip();

        PlaybackErrorBar.Title = L10n.Get("playback_error");
        if (_currentTrack is null)
        {
            TrackTitleText.Text = L10n.Get("not_playing");
            TrackArtistText.Text = L10n.Get("select_song");
            LyricsMiniTitle.Text = L10n.Get("lyrics");
            LyricsEmptyText.Text = L10n.Get("lyrics_empty");
            QueueHeaderText.Text = L10n.Get("up_next");
        }
        else
        {
            QueueHeaderText.Text = $"{L10n.Get("up_next")} ({_queue.Count})";
        }

        UpdateAccountUi();
    }

    private void UpdateRepeatTooltip()
    {
        ToolTipService.SetToolTip(RepeatButton, _repeatMode switch
        {
            1 => L10n.Get("repeat_all"),
            2 => L10n.Get("repeat_one"),
            _ => L10n.Get("repeat_off")
        });
    }

    // ==================== SMOOTH TRACK-CHANGE ANIMATION ====================
    private void PlayTrackChangeAnimation()
    {
        try
        {
            _trackAnimStoryboard?.Stop();
            _trackAnimStoryboard = null;

            CoverAnimatedHost.Opacity = 0;
            CoverTransform.ScaleX = 0.94;
            CoverTransform.ScaleY = 0.94;
            CoverTransform.TranslateY = 10;

            TrackMetaAnimatedHost.Opacity = 0;
            TrackMetaTransform.TranslateY = 8;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            void AddAnim(DependencyObject target, string prop, double from, double to, int ms, int delayMs = 0)
            {
                var anim = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    BeginTime = TimeSpan.FromMilliseconds(delayMs),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }

            AddAnim(CoverAnimatedHost, "Opacity", 0, 1, 280);
            AddAnim(CoverTransform, "ScaleX", 0.94, 1.0, 340);
            AddAnim(CoverTransform, "ScaleY", 0.94, 1.0, 340);
            AddAnim(CoverTransform, "TranslateY", 10, 0, 320);

            AddAnim(TrackMetaAnimatedHost, "Opacity", 0, 1, 260, 50);
            AddAnim(TrackMetaTransform, "TranslateY", 8, 0, 300, 50);

            _trackAnimStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    // ==================== WINDOWS 11 SMTC ====================
    [ComImport]
    [Guid("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface ISystemMediaTransportControlsInterop
    {
        IntPtr GetForWindow(IntPtr appWindow, [In] ref Guid riid);
    }

    private void InitializeSmtc()
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            var interop = WinRT.ActivationFactory.Get("Windows.Media.SystemMediaTransportControls")
                .AsInterface<ISystemMediaTransportControlsInterop>();
            var iid = typeof(SystemMediaTransportControls).GUID;
            var ptr = interop.GetForWindow(hwnd, ref iid);
            if (ptr != IntPtr.Zero)
            {
                _smtc = WinRT.MarshalInspectable<SystemMediaTransportControls>.FromAbi(ptr);
                Marshal.Release(ptr);
                _smtc.IsPlayEnabled = true;
                _smtc.IsPauseEnabled = true;
                _smtc.IsNextEnabled = true;
                _smtc.IsPreviousEnabled = true;
                _smtc.IsEnabled = true;
                _smtc.ButtonPressed += Smtc_ButtonPressed;
            }
        }
        catch { }
    }

    private void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play: ResumeCurrent(); break;
                case SystemMediaTransportControlsButton.Pause: PauseCurrent(); break;
                case SystemMediaTransportControlsButton.Next: PlayNextTrack(); break;
                case SystemMediaTransportControlsButton.Previous: PlayPrevTrack(); break;
            }
        });
    }

    private void UpdateSmtcMetadata(TrackDto track)
    {
        if (_smtc is null) return;
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = track.Title;
            updater.MusicProperties.Artist = track.Artist;
            if (!string.IsNullOrEmpty(track.Album))
                updater.MusicProperties.AlbumTitle = track.Album;
            var thumbUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            if (Uri.TryCreate(thumbUrl, UriKind.Absolute, out var uri))
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
            updater.Update();
        }
        catch { }
    }

    private void UpdateSmtcStatus(string status)
    {
        if (_smtc is null) return;
        try
        {
            _smtc.PlaybackStatus = status switch
            {
                "playing" => MediaPlaybackStatus.Playing,
                "paused" => MediaPlaybackStatus.Paused,
                "loading" => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped
            };
        }
        catch { }
    }

    // ==================== 30 FPS POLL (RUST WASAPI OR PREMIUM 256 KBPS HOST) ====================
    private async void PollTimer_Tick(object? sender, object e)
    {
        if (_usePremiumWebAudio && _premiumActiveVideoId is not null)
        {
            if (_premiumPollBusy || !_premiumWebViewReady || PremiumAudioHost.CoreWebView2 is null)
                return;
            _premiumPollBusy = true;
            try
            {
                var raw = await PremiumAudioHost.CoreWebView2.ExecuteScriptAsync("window.__melosState ? window.__melosState() : ''");
                var unescaped = JsonSerializer.Deserialize<string>(raw);
                if (!string.IsNullOrEmpty(unescaped))
                {
                    var st = JsonSerializer.Deserialize<WebAudioStateDto>(unescaped);
                    if (st is not null)
                    {
                        var mappedStatus = st.Ended ? "paused" : st.Status;
                        if (mappedStatus != _playbackStatus)
                        {
                            _playbackStatus = mappedStatus;
                            UpdateTransportUi(mappedStatus, st.Quality, null);
                            UpdateSmtcStatus(_playbackStatus);
                        }
                        else if (!string.IsNullOrEmpty(st.Quality) && QualityPillText.Text != st.Quality)
                        {
                            QualityPillText.Text = st.Quality;
                            QualityPill.Visibility = Visibility.Visible;
                        }

                        if (st.Dur > 0.5)
                        {
                            _durationSecs = st.Dur;
                            if (!_isDraggingSeek)
                            {
                                SeekSlider.Maximum = _durationSecs;
                                TotalTimeText.Text = FormatTime(_durationSecs);
                            }
                        }

                        if (!_isDraggingSeek && (mappedStatus == "playing" || mappedStatus == "paused"))
                        {
                            SeekSlider.Value = Math.Clamp(st.Pos, 0, Math.Max(1, _durationSecs));
                            CurrentTimeText.Text = FormatTime(st.Pos);
                        }

                        if (_syncedLines.Count > 0 && !_isDraggingSeek)
                            UpdateActiveLyricLine(st.Pos);

                        if (st.Ended && !_premiumEndedHandled)
                        {
                            _premiumEndedHandled = true;
                            HandleTrackEnded();
                        }
                    }
                }
            }
            catch { }
            finally { _premiumPollBusy = false; }
            return;
        }

        // Native Rust WASAPI poll
        var snap = CoreBridge.GetPlaybackState();

        if (snap.Status != _playbackStatus)
        {
            _playbackStatus = snap.Status;
            var qLabel = snap.BitrateKbps > 0 ? $"AAC {snap.BitrateKbps} kbps" : "";
            UpdateTransportUi(_playbackStatus, qLabel, snap.Error);
            UpdateSmtcStatus(_playbackStatus);
        }

        if (snap.DurationSecs > 0.5)
        {
            _durationSecs = snap.DurationSecs;
            if (!_isDraggingSeek)
            {
                SeekSlider.Maximum = _durationSecs;
                TotalTimeText.Text = FormatTime(_durationSecs);
            }
        }

        if (!_isDraggingSeek && (_playbackStatus == "playing" || _playbackStatus == "paused"))
        {
            SeekSlider.Value = Math.Clamp(snap.PositionSecs, 0, Math.Max(1, _durationSecs));
            CurrentTimeText.Text = FormatTime(snap.PositionSecs);
        }

        if (_syncedLines.Count > 0 && !_isDraggingSeek)
        {
            UpdateActiveLyricLine(snap.PositionSecs);
        }

        if (snap.TrackEnded)
        {
            HandleTrackEnded();
        }
    }

    private void HandleTrackEnded()
    {
        if (_repeatMode == 2)
        {
            _premiumEndedHandled = false;
            SeekCurrent(0);
            ResumeCurrent();
        }
        else
        {
            PlayNextTrack();
        }
    }

    private void UpdateTransportUi(string status, string qualityLabel, string? error)
    {
        bool loading = status == "loading";
        bool playing = status == "playing";

        PlayLoadingRing.IsActive = loading;
        PlayLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";

        if (!string.IsNullOrEmpty(qualityLabel))
        {
            QualityPillText.Text = qualityLabel;
            QualityPill.Visibility = Visibility.Visible;
        }

        if (status == "error" && !string.IsNullOrEmpty(error))
        {
            PlaybackErrorBar.Message = error;
            PlaybackErrorBar.IsOpen = true;
        }
        else if (playing || loading)
        {
            PlaybackErrorBar.IsOpen = false;
        }
    }

    // ==================== CLEAN ACCOUNT UI & AUTOMATIC GOOGLE SIGN-IN ====================
    private void UpdateAccountUi()
    {
        if (_account.SignedIn)
        {
            AccountLabel.Text = _account.AccountName;
            AccountAvatar.DisplayName = _account.AccountName;
            if (!string.IsNullOrEmpty(_account.AvatarUrl) && Uri.TryCreate(_account.AvatarUrl, UriKind.Absolute, out var uri))
                AccountAvatar.ProfilePicture = new BitmapImage(uri);
            else
                AccountAvatar.ProfilePicture = null;

            var flyout = new MenuFlyout();
            var infoItem = new MenuFlyoutItem
            {
                Text = string.IsNullOrEmpty(_account.AccountHandle)
                    ? _account.AccountName
                    : $"{_account.AccountName} ({_account.AccountHandle})",
                IsEnabled = false
            };
            var refreshItem = new MenuFlyoutItem
            {
                Text = L10n.Get("refresh"),
                Icon = new FontIcon { Glyph = "\uE72C" }
            };
            refreshItem.Click += (_, _) =>
            {
                _homeCache = null;
                _exploreCache = null;
                _libraryCache = null;
                ReloadActivePage();
            };
            var settingsItem = new MenuFlyoutItem
            {
                Text = L10n.Get("settings"),
                Icon = new FontIcon { Glyph = "\uE713" }
            };
            settingsItem.Click += (_, _) => OpenSettingsPage();
            var signOutItem = new MenuFlyoutItem
            {
                Text = L10n.Get("sign_out"),
                Icon = new FontIcon { Glyph = "\uF3B1" }
            };
            signOutItem.Click += async (_, _) =>
            {
                await StopPremiumWebAudioAsync();
                CoreBridge.SignOut();
                _account = new AccountInfoDto(false, "", "", null, false);
                _homeCache = null;
                _libraryCache = null;
                UpdateAccountUi();
                ReloadActivePage();
            };

            flyout.Items.Add(infoItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(refreshItem);
            flyout.Items.Add(settingsItem);
            flyout.Items.Add(signOutItem);
            AccountButton.Flyout = flyout;
        }
        else
        {
            AccountLabel.Text = L10n.Get("sign_in");
            AccountAvatar.ProfilePicture = null;
            AccountAvatar.DisplayName = "";
            AccountAvatar.Initials = "";
            AccountButton.Flyout = null;
        }
    }

    private void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (_account.SignedIn) return;
        OpenAutomaticSignIn();
    }

    private void OpenAutomaticSignIn()
    {
        var signInWin = new SignInWindow();
        signInWin.CookiesCaptured += async cookieHeader =>
        {
            DispatcherQueue.TryEnqueue(() => AccountLabel.Text = L10n.Get("verifying"));
            var (acct, err) = await CoreBridge.SignInWithCookiesAsync(cookieHeader);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (acct is not null && acct.SignedIn)
                {
                    _account = acct;
                    _homeCache = null;
                    _exploreCache = null;
                    _libraryCache = null;
                    UpdateAccountUi();
                    ReloadActivePage();
                }
                else
                {
                    UpdateAccountUi();
                    ContentErrorBar.Title = L10n.Get("connection_error");
                    ContentErrorBar.Message = err ?? L10n.Get("sign_in");
                    ContentErrorBar.IsOpen = true;
                }
            });
        };
        signInWin.Activate();
    }

    // ==================== INSTANT LIVE SEARCH ====================
    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        var q = sender.Text?.Trim() ?? string.Empty;
        _suggestCts?.Cancel();
        if (q.Length < 2)
        {
            sender.ItemsSource = null;
            return;
        }

        _suggestCts = new CancellationTokenSource();
        var token = _suggestCts.Token;

        try
        {
            await Task.Delay(250, token);
            if (token.IsCancellationRequested) return;

            var (tracks, _) = await CoreBridge.SearchAsync(q, "songs");
            if (token.IsCancellationRequested) return;

            sender.ItemsSource = (tracks is not null && tracks.Count > 0)
                ? tracks.Take(7).ToList()
                : null;
        }
        catch (TaskCanceledException) { }
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        // WinUI 3 fires SuggestionChosen AND THEN QuerySubmitted on click.
        // Only update the box text here; actual playback triggers once in QuerySubmitted!
        if (args.SelectedItem is TrackDto track)
        {
            sender.Text = track.Title;
        }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is TrackDto chosen)
        {
            sender.ItemsSource = null;
            _ = PlayTrackAsync(chosen, resetQueue: true);
            return;
        }

        var q = args.QueryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q)) return;
        sender.ItemsSource = null;
        _currentSearchQuery = q;
        _ = ExecuteSearchAsync(q, _currentSearchFilter);
    }

    // ==================== NAVIGATION ====================
    private void ResetMainScroll()
    {
        _wheelTargets.Remove(MainContentScroll);
        MainContentScroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void MainNavBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized || sender.SelectedItem is null) return;
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;

        if (sender.SelectedItem == NavHomeItem) _ = LoadHomeAsync();
        else if (sender.SelectedItem == NavExploreItem) _ = LoadExploreAsync();
        else if (sender.SelectedItem == NavLibraryItem) _ = LoadLibraryAsync();
    }

    private void SettingsNavButton_Click(object sender, RoutedEventArgs e) => OpenSettingsPage();

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        BackButton.Visibility = Visibility.Collapsed;
        switch (_previousPage)
        {
            case "explore":
                MainNavBar.SelectedItem = NavExploreItem;
                _ = LoadExploreAsync();
                break;
            case "library":
                MainNavBar.SelectedItem = NavLibraryItem;
                _ = LoadLibraryAsync();
                break;
            default:
                MainNavBar.SelectedItem = NavHomeItem;
                _ = LoadHomeAsync();
                break;
        }
    }

    private void SearchFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized) return;
        if (sender.SelectedItem is SelectorBarItem item && item.Tag is string tag)
        {
            _currentSearchFilter = tag;
            if (_activePage == "search" && !string.IsNullOrWhiteSpace(_currentSearchQuery))
                _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter);
        }
    }

    private void LibrarySubBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized || _activePage != "library" || _libraryCache is null) return;
        RenderLibraryTab(_libraryCache);
    }

    private void ReloadActivePage()
    {
        switch (_activePage)
        {
            case "explore": _ = LoadExploreAsync(); break;
            case "library": _ = LoadLibraryAsync(); break;
            case "search": _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter); break;
            case "settings": OpenSettingsPage(); break;
            default: _ = LoadHomeAsync(); break;
        }
    }

    private void SetLoadingState(bool loading, string? error = null)
    {
        ContentLoadingRing.IsActive = loading;
        ContentLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrEmpty(error))
        {
            ContentErrorBar.Title = L10n.Get("connection_error");
            ContentErrorBar.Message = error;
            ContentErrorBar.IsOpen = true;
        }
        else
        {
            ContentErrorBar.IsOpen = false;
        }
    }

    // ==================== PAGES ====================
    private async Task LoadHomeAsync()
    {
        _activePage = "home";
        PageHeaderTitle.Text = L10n.Get("home");
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        MainContentStack.Children.Clear();
        ResetMainScroll();

        if (_homeCache is not null)
        {
            RenderShelves(_homeCache);
            return;
        }

        SetLoadingState(true);
        var (shelves, err) = await CoreBridge.GetHomeAsync();
        SetLoadingState(false, err);
        if (shelves is not null)
        {
            _homeCache = shelves;
            if (_activePage == "home") RenderShelves(shelves);
        }
    }

    private async Task LoadExploreAsync()
    {
        _activePage = "explore";
        PageHeaderTitle.Text = L10n.Get("explore");
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        MainContentStack.Children.Clear();
        ResetMainScroll();

        if (_exploreCache is not null)
        {
            RenderExplore(_exploreCache);
            return;
        }

        SetLoadingState(true);
        var (data, err) = await CoreBridge.GetExploreAsync();
        SetLoadingState(false, err);
        if (data is not null)
        {
            _exploreCache = data;
            if (_activePage == "explore") RenderExplore(data);
        }
    }

    private async Task LoadLibraryAsync()
    {
        _activePage = "library";
        PageHeaderTitle.Text = L10n.Get("library");
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        MainContentStack.Children.Clear();
        ResetMainScroll();

        if (!_account.SignedIn)
        {
            LibrarySubBar.Visibility = Visibility.Collapsed;
            var card = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(22)
            };
            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(new TextBlock
            {
                Text = L10n.Get("library_signin_title"),
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
            stack.Children.Add(new TextBlock
            {
                Text = L10n.Get("library_signin_desc"),
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var btn = new Button
            {
                Content = L10n.Get("sign_in_google"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Margin = new Thickness(0, 4, 0, 0)
            };
            btn.Click += (_, _) => OpenAutomaticSignIn();
            stack.Children.Add(btn);
            card.Child = stack;
            MainContentStack.Children.Add(card);

            if (_recentTracks.Count > 0)
                RenderTrackListSection(L10n.Get("recent_session"), _recentTracks);
            return;
        }

        LibrarySubBar.Visibility = Visibility.Visible;

        if (_libraryCache is not null)
        {
            RenderLibraryTab(_libraryCache);
            return;
        }

        SetLoadingState(true);
        var (lib, err) = await CoreBridge.GetLibraryAsync();
        SetLoadingState(false, err);
        if (lib is not null)
        {
            _libraryCache = lib;
            if (_activePage == "library") RenderLibraryTab(lib);
        }
    }

    private void RenderLibraryTab(LibraryDataDto lib)
    {
        MainContentStack.Children.Clear();
        ResetMainScroll();

        if (LibrarySubBar.SelectedItem == LibLikedItem)
        {
            if (lib.LikedTracks.Count == 0)
            {
                RenderEmptyMessage(L10n.Get("library_empty"));
                return;
            }
            MainContentStack.Children.Add(BuildPlayShuffleToolbar(lib.LikedTracks));
            RenderTrackListSection(null, lib.LikedTracks, queueContext: lib.LikedTracks);
            return;
        }

        var items = LibrarySubBar.SelectedItem == LibAlbumsItem ? lib.Albums : lib.Playlists;

        // "+ New Playlist" button in Library -> Playlists tab!
        if (LibrarySubBar.SelectedItem == LibPlaylistsItem)
        {
            var newBtn = new Button
            {
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Padding = new Thickness(14, 8, 16, 8),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE710", FontSize = 14 },
                        new TextBlock { Text = L10n.Get("new_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            newBtn.Click += (_, _) => _ = ShowCreatePlaylistDialogAsync(null);
            MainContentStack.Children.Add(newBtn);
        }

        if (items.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
            return;
        }

        // ItemsRepeater + UniformGridLayout has ZERO internal ScrollViewer -> rock-solid scrolling!
        var cards = items.Select(i => (UIElement)BuildMediaCard(i, cardWidth: 164)).ToList();
        var repeater = new ItemsRepeater
        {
            ItemsSource = cards,
            Layout = new UniformGridLayout
            {
                MinItemWidth = 164,
                MinItemHeight = 216,
                MinRowSpacing = 12,
                MinColumnSpacing = 12,
                ItemsStretch = UniformGridLayoutItemsStretch.None
            }
        };
        MainContentStack.Children.Add(repeater);
    }

    private async Task OpenCollectionAsync(string browseId, string fallbackTitle)
    {
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "collection";
        _activeCollectionBrowseId = browseId;
        _activeCollection = null;
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        PageHeaderTitle.Text = fallbackTitle;
        MainContentStack.Children.Clear();
        ResetMainScroll();

        SetLoadingState(true);
        var (detail, err) = await CoreBridge.GetCollectionAsync(browseId);
        SetLoadingState(false, err);

        if (detail is null || _activePage != "collection") return;
        _activeCollection = detail;
        PageHeaderTitle.Text = detail.Title;

        var heroGrid = new Grid { ColumnSpacing = 20 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = new Border
        {
            Width = 160,
            Height = 160,
            CornerRadius = new CornerRadius(10),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        if (Uri.TryCreate(detail.ThumbnailUrl, UriKind.Absolute, out var uri))
            cover.Child = new Image { Source = new BitmapImage(uri), Stretch = Stretch.UniformToFill };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 8 };
        infoStack.Children.Add(new TextBlock
        {
            Text = detail.Title,
            Style = (Style)Application.Current.Resources["TitleTextBlockStyle"],
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var sub = string.IsNullOrWhiteSpace(detail.Subtitle)
            ? $"{detail.Tracks.Count} {L10n.Get("songs_count")}"
            : $"{detail.Subtitle} • {detail.Tracks.Count} {L10n.Get("songs_count")}";
        infoStack.Children.Add(new TextBlock
        {
            Text = sub,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
        });

        var actionsBar = BuildPlayShuffleToolbar(detail.Tracks);
        if (detail.IsEditable)
        {
            var editBtn = new Button
            {
                Padding = new Thickness(14, 8, 14, 8),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE70F", FontSize = 14 },
                        new TextBlock { Text = L10n.Get("edit_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            editBtn.Click += (_, _) => _ = ShowEditPlaylistDialogAsync(detail);

            var delBtn = new Button
            {
                Padding = new Thickness(14, 8, 14, 8),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE74D", FontSize = 14 },
                        new TextBlock { Text = L10n.Get("delete_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            delBtn.Click += (_, _) => _ = ShowDeletePlaylistDialogAsync(detail);

            actionsBar.Children.Add(editBtn);
            actionsBar.Children.Add(delBtn);
        }
        infoStack.Children.Add(actionsBar);

        Grid.SetColumn(cover, 0);
        Grid.SetColumn(infoStack, 1);
        heroGrid.Children.Add(cover);
        heroGrid.Children.Add(infoStack);

        MainContentStack.Children.Add(heroGrid);

        if (detail.Tracks.Count > 0)
            RenderTrackListSection(null, detail.Tracks, queueContext: detail.Tracks, editablePlaylistId: detail.IsEditable ? detail.PlaylistId : null);
        else
            RenderEmptyMessage(L10n.Get("library_empty"));
    }

    private StackPanel BuildPlayShuffleToolbar(List<TrackDto> tracks)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 4, 0, 0) };

        var shuffleBtn = new Button
        {
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = new Thickness(16, 8, 16, 8),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE8B1", FontSize = 14 },
                    new TextBlock { Text = L10n.Get("shuffle_play"), VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        shuffleBtn.Click += (_, _) =>
        {
            if (tracks.Count == 0) return;
            var shuffled = tracks.OrderBy(_ => Random.Shared.Next()).ToList();
            PlayListAsQueue(shuffled, 0);
        };

        var playAllBtn = new Button
        {
            Padding = new Thickness(16, 8, 16, 8),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE768", FontSize = 14 },
                    new TextBlock { Text = L10n.Get("play_all"), VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        playAllBtn.Click += (_, _) =>
        {
            if (tracks.Count > 0) PlayListAsQueue(tracks, 0);
        };

        bar.Children.Add(shuffleBtn);
        bar.Children.Add(playAllBtn);
        return bar;
    }

    private async Task ExecuteSearchAsync(string query, string filter)
    {
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "search";
        MainNavBar.SelectedItem = null;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        SearchFilterBar.Visibility = Visibility.Visible;
        PageHeaderTitle.Text = $"{L10n.Get("results_for")} \"{query}\"";
        MainContentStack.Children.Clear();
        ResetMainScroll();

        SetLoadingState(true);
        var (tracks, err) = await CoreBridge.SearchAsync(query, filter);
        SetLoadingState(false, err);

        if (tracks is not null && _activePage == "search")
        {
            if (tracks.Count == 0) RenderEmptyMessage(L10n.Get("no_results"));
            else RenderTrackListSection(null, tracks);
        }
    }

    private async Task OpenMoodAsync(MoodChipDto mood)
    {
        _previousPage = "explore";
        _activePage = "collection";
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        PageHeaderTitle.Text = mood.Title;
        MainContentStack.Children.Clear();
        ResetMainScroll();

        SetLoadingState(true);
        var (shelves, err) = !string.IsNullOrEmpty(mood.BrowseId)
            ? await CoreBridge.BrowseAsync(mood.BrowseId, mood.Params)
            : (null, null);

        if (shelves is not null && shelves.Count > 0 && _activePage == "collection")
        {
            SetLoadingState(false);
            RenderShelves(shelves);
            return;
        }

        var (tracks, searchErr) = await CoreBridge.SearchAsync($"{mood.Title} music", "songs");
        SetLoadingState(false, searchErr ?? err);
        if (tracks is not null && _activePage == "collection")
            RenderTrackListSection(mood.Title, tracks);
    }

    // ==================== NATIVE WINDOWS 11 SETTINGS PAGE ====================
    private void OpenSettingsPage()
    {
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "settings";
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        PageHeaderTitle.Text = L10n.Get("settings");
        MainContentStack.Children.Clear();
        ContentErrorBar.IsOpen = false;
        ResetMainScroll();

        // 1. Language Card
        var langCombo = new ComboBox { Width = 230 };
        langCombo.Items.Add(new ComboBoxItem { Content = "Español", Tag = "es" });
        langCombo.Items.Add(new ComboBoxItem { Content = "English", Tag = "en" });
        langCombo.Items.Add(new ComboBoxItem { Content = "Português", Tag = "pt" });
        langCombo.SelectedIndex = _settings.Language switch { "en" => 1, "pt" => 2, _ => 0 };
        langCombo.SelectionChanged += (_, _) =>
        {
            if (langCombo.SelectedItem is ComboBoxItem item && item.Tag is string lang && lang != _settings.Language)
            {
                _settings = CoreBridge.SaveSettings(_settings with { Language = lang });
                L10n.Lang = lang;
                _homeCache = null;
                _exploreCache = null;
                _libraryCache = null;
                ApplyLocalization();
                OpenSettingsPage();
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE774",
            L10n.Get("settings_language"),
            L10n.Get("settings_language_desc"),
            langCombo));

        // 2. Audio Quality Card
        var qualityCombo = new ComboBox { Width = 290 };
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_max"), Tag = "max" });
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_high"), Tag = "high" });
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_normal"), Tag = "normal" });
        qualityCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("q_low"), Tag = "low" });
        qualityCombo.SelectedIndex = _settings.AudioQuality switch
        {
            "high" => 1,
            "normal" => 2,
            "low" => 3,
            _ => 0
        };
        qualityCombo.SelectionChanged += (_, _) =>
        {
            if (qualityCombo.SelectedItem is ComboBoxItem item && item.Tag is string q && q != _settings.AudioQuality)
            {
                _settings = CoreBridge.SaveSettings(_settings with { AudioQuality = q });
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE7F6",
            L10n.Get("settings_quality"),
            L10n.Get("settings_quality_desc"),
            qualityCombo));

        // 3. Account Card
        FrameworkElement accountControl;
        string accountDesc;
        if (_account.SignedIn)
        {
            accountDesc = string.IsNullOrEmpty(_account.AccountHandle)
                ? _account.AccountName
                : $"{_account.AccountName} ({_account.AccountHandle})";
            var signOutBtn = new Button { Content = L10n.Get("sign_out") };
            signOutBtn.Click += async (_, _) =>
            {
                await StopPremiumWebAudioAsync();
                CoreBridge.SignOut();
                _account = new AccountInfoDto(false, "", "", null, false);
                _homeCache = null;
                _libraryCache = null;
                UpdateAccountUi();
                OpenSettingsPage();
            };
            accountControl = signOutBtn;
        }
        else
        {
            accountDesc = L10n.Get("settings_account_guest");
            var signInBtn = new Button
            {
                Content = L10n.Get("sign_in"),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            signInBtn.Click += (_, _) => OpenAutomaticSignIn();
            accountControl = signInBtn;
        }
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE77B",
            L10n.Get("settings_account"),
            accountDesc,
            accountControl));
    }

    private Border BuildSettingsCard(string glyph, string title, string description, FrameworkElement control)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = glyph, FontSize = 20, VerticalAlignment = VerticalAlignment.Center };
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        });
        texts.Children.Add(new TextBlock
        {
            Text = description,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap
        });
        control.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(icon, 0);
        Grid.SetColumn(texts, 1);
        Grid.SetColumn(control, 2);
        grid.Children.Add(icon);
        grid.Children.Add(texts);
        grid.Children.Add(control);

        return new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18, 16, 18, 16),
            Child = grid
        };
    }

    // ==================== GPU-ANIMATED CAROUSELS (ZERO NESTED SCROLLVIEWERS, ZERO STUCK SCROLL!) ====================
    private void RenderExplore(ExploreDataDto data)
    {
        if (data.Moods.Count > 0)
        {
            MainContentStack.Children.Add(new TextBlock
            {
                Text = L10n.Get("moods_genres"),
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });

            // ItemsRepeater (no nested ScrollViewer -> never breaks page scroll!)
            var moodButtons = new List<UIElement>();
            foreach (var mood in data.Moods)
            {
                var captured = mood;
                var inner = new Grid { Height = 44 };
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
                inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var stripe = new Border
                {
                    Background = new SolidColorBrush(ParseHexColor(mood.ColorHex)),
                    CornerRadius = new CornerRadius(4, 0, 0, 4)
                };
                var label = new TextBlock
                {
                    Text = mood.Title,
                    Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(12, 0, 10, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1
                };
                Grid.SetColumn(stripe, 0);
                Grid.SetColumn(label, 1);
                inner.Children.Add(stripe);
                inner.Children.Add(label);

                var btn = new Button
                {
                    Content = inner,
                    Width = 178,
                    Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    CornerRadius = new CornerRadius(6),
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                    BorderThickness = new Thickness(1)
                };
                btn.Click += (_, _) => _ = OpenMoodAsync(captured);
                moodButtons.Add(btn);
            }

            var moodsRepeater = new ItemsRepeater
            {
                ItemsSource = moodButtons,
                Layout = new UniformGridLayout
                {
                    MinItemWidth = 178,
                    MinItemHeight = 46,
                    MinRowSpacing = 8,
                    MinColumnSpacing = 8,
                    ItemsStretch = UniformGridLayoutItemsStretch.None
                }
            };
            MainContentStack.Children.Add(moodsRepeater);
        }

        RenderShelves(data.Shelves);
    }

    private void RenderShelves(List<ShelfDto> shelves)
    {
        const double cardW = 156.0;
        const double gap = 12.0;

        foreach (var shelf in shelves)
        {
            if (shelf.Items.Count == 0) continue;

            var section = new StackPanel { Spacing = 10 };
            var itemsList = shelf.Items.Take(20).ToList();
            double totalContentWidth = itemsList.Count * (cardW + gap) - gap;

            var translate = new TranslateTransform { X = 0 };
            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = gap,
                Padding = new Thickness(0, 2, 0, 4),
                RenderTransform = translate
            };
            foreach (var item in itemsList)
            {
                rowPanel.Children.Add(BuildMediaCard(item, cardWidth: cardW));
            }

            // Clipped carousel with LEFT arrow on the left edge & RIGHT arrow on the right edge!
            var clipViewport = new Grid { Clip = new RectangleGeometry() };
            clipViewport.Children.Add(rowPanel);

            var leftBtn = new Button
            {
                Width = 38,
                Height = 38,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(19),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorTertiaryBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                IsTabStop = false,
                Visibility = Visibility.Collapsed,
                Content = new FontIcon { Glyph = "\uE76B", FontSize = 14 }
            };
            var rightBtn = new Button
            {
                Width = 38,
                Height = 38,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(19),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0),
                Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorTertiaryBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                IsTabStop = false,
                Visibility = Visibility.Collapsed,
                Content = new FontIcon { Glyph = "\uE76C", FontSize = 14 }
            };

            double currentOffset = 0;

            void UpdateCarouselNav()
            {
                double vw = clipViewport.ActualWidth;
                if (vw <= 0) return;
                clipViewport.Clip = new RectangleGeometry
                {
                    Rect = new Windows.Foundation.Rect(0, 0, vw, Math.Max(260, clipViewport.ActualHeight + 10))
                };
                double maxOffset = Math.Max(0, totalContentWidth - vw);
                if (currentOffset > maxOffset)
                {
                    currentOffset = maxOffset;
                    translate.X = -currentOffset;
                }
                leftBtn.Visibility = (maxOffset > 8 && currentOffset > 1) ? Visibility.Visible : Visibility.Collapsed;
                rightBtn.Visibility = (maxOffset > 8 && currentOffset < maxOffset - 1) ? Visibility.Visible : Visibility.Collapsed;
            }

            void AnimateCarouselTo(double targetOffset)
            {
                double vw = clipViewport.ActualWidth;
                double maxOffset = Math.Max(0, totalContentWidth - vw);
                currentOffset = Math.Clamp(targetOffset, 0, maxOffset);

                var anim = new DoubleAnimation
                {
                    To = -currentOffset,
                    Duration = new Duration(TimeSpan.FromMilliseconds(320)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                var sb = new Storyboard();
                Storyboard.SetTarget(anim, translate);
                Storyboard.SetTargetProperty(anim, "X");
                sb.Children.Add(anim);
                sb.Begin();

                leftBtn.Visibility = (maxOffset > 8 && currentOffset > 1) ? Visibility.Visible : Visibility.Collapsed;
                rightBtn.Visibility = (maxOffset > 8 && currentOffset < maxOffset - 1) ? Visibility.Visible : Visibility.Collapsed;
            }

            clipViewport.SizeChanged += (_, _) => UpdateCarouselNav();
            leftBtn.Click += (_, _) => AnimateCarouselTo(currentOffset - Math.Max(340, clipViewport.ActualWidth * 0.78));
            rightBtn.Click += (_, _) => AnimateCarouselTo(currentOffset + Math.Max(340, clipViewport.ActualWidth * 0.78));

            var carouselHost = new Grid();
            carouselHost.Children.Add(clipViewport);
            carouselHost.Children.Add(leftBtn);
            carouselHost.Children.Add(rightBtn);

            section.Children.Add(new TextBlock
            {
                Text = shelf.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
            section.Children.Add(carouselHost);
            MainContentStack.Children.Add(section);
        }
    }

    private Button BuildMediaCard(MediaItemDto item, double cardWidth)
    {
        var imgUrl = !string.IsNullOrEmpty(item.HighResThumbnailUrl)
            ? item.HighResThumbnailUrl
            : item.ThumbnailUrl;

        var imgSize = cardWidth - 18;
        var coverBorder = new Border
        {
            Width = imgSize,
            Height = imgSize,
            CornerRadius = new CornerRadius(6),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };
        if (Uri.TryCreate(imgUrl, UriKind.Absolute, out var uri))
        {
            coverBorder.Child = new Image
            {
                Source = new BitmapImage(uri) { DecodePixelWidth = 220 },
                Stretch = Stretch.UniformToFill
            };
        }

        var content = new StackPanel { Width = imgSize, Spacing = 6 };
        content.Children.Add(coverBorder);
        content.Children.Add(new TextBlock
        {
            Text = item.Title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var sub = !string.IsNullOrWhiteSpace(item.Subtitle)
            ? item.Subtitle
            : (item.Kind == "album" ? L10n.Get("album_label") : L10n.Get("playlist_label"));
        content.Children.Add(new TextBlock
        {
            Text = sub,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var btn = new Button
        {
            Content = content,
            Padding = new Thickness(9),
            CornerRadius = new CornerRadius(8),
            IsTabStop = false,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        if (item.Kind == "track" && !string.IsNullOrEmpty(item.VideoId))
        {
            btn.ContextFlyout = BuildTrackContextFlyout(item.ToTrack(), null);
        }
        btn.Click += (_, _) =>
        {
            if (item.Kind == "track" && !string.IsNullOrEmpty(item.VideoId))
                _ = PlayTrackAsync(item.ToTrack(), resetQueue: true);
            else if (!string.IsNullOrEmpty(item.BrowseId))
                _ = OpenCollectionAsync(item.BrowseId, item.Title);
        };
        return btn;
    }

    private void RenderTrackListSection(
        string? heading,
        List<TrackDto> tracks,
        List<TrackDto>? queueContext = null,
        string? editablePlaylistId = null)
    {
        if (!string.IsNullOrEmpty(heading))
        {
            MainContentStack.Children.Add(new TextBlock
            {
                Text = heading,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
        }

        var listPanel = new StackPanel { Spacing = 4 };
        for (int i = 0; i < tracks.Count; i++)
        {
            var idx = i;
            var track = tracks[i];
            listPanel.Children.Add(BuildTrackRow(track, () =>
            {
                if (queueContext is not null) PlayListAsQueue(queueContext, idx);
                else _ = PlayTrackAsync(track, resetQueue: true);
            }, editablePlaylistId));
        }
        MainContentStack.Children.Add(listPanel);
    }

    private Button BuildTrackRow(TrackDto track, Action onClick, string? editablePlaylistId = null)
    {
        var grid = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumb = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(6),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };
        if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
        {
            thumb.Child = new Image
            {
                Source = new BitmapImage(uri) { DecodePixelWidth = 96 },
                Stretch = Stretch.UniformToFill
            };
        }

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleRow.Children.Add(new TextBlock
        {
            Text = track.Title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (track.IsExplicit)
        {
            titleRow.Children.Add(new Border
            {
                Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 0, 4, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "E", FontSize = 10, FontWeight = FontWeights.SemiBold }
            });
        }
        textStack.Children.Add(titleRow);
        textStack.Children.Add(new TextBlock
        {
            Text = track.Subtitle,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var durText = new TextBlock
        {
            Text = track.DurationText,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(thumb, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(durText, 2);
        grid.Children.Add(thumb);
        grid.Children.Add(textStack);
        grid.Children.Add(durText);

        var rowBtn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 14, 8),
            CornerRadius = new CornerRadius(6),
            IsTabStop = false,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            ContextFlyout = BuildTrackContextFlyout(track, editablePlaylistId)
        };
        rowBtn.Click += (_, _) => onClick();
        return rowBtn;
    }

    // ==================== RIGHT-CLICK CONTEXT MENUS & PLAYLIST CREATOR / EDITOR ====================
    private MenuFlyout BuildTrackContextFlyout(TrackDto track, string? editablePlaylistId)
    {
        var flyout = new MenuFlyout();

        var playNow = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_play_now"),
            Icon = new FontIcon { Glyph = "\uE768" }
        };
        playNow.Click += (_, _) => _ = PlayTrackAsync(track, resetQueue: true);

        var playNext = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_play_next"),
            Icon = new FontIcon { Glyph = "\uE90B" }
        };
        playNext.Click += (_, _) =>
        {
            int insertAt = _queueIndex >= 0 && _queueIndex < _queue.Count ? _queueIndex + 1 : 0;
            _queue.Insert(insertAt, track);
            ShowToast(L10n.Get("added_to_queue"));
        };

        var addQueue = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_add_queue"),
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        addQueue.Click += (_, _) =>
        {
            _queue.Add(track);
            ShowToast(L10n.Get("added_to_queue"));
        };

        var addPlaylistSub = new MenuFlyoutSubItem
        {
            Text = L10n.Get("ctx_add_playlist"),
            Icon = new FontIcon { Glyph = "\uE8F1" }
        };

        flyout.Opening += async (_, _) =>
        {
            addPlaylistSub.Items.Clear();
            if (!_account.SignedIn)
            {
                addPlaylistSub.Items.Add(new MenuFlyoutItem
                {
                    Text = L10n.Get("sign_in_for_playlists"),
                    IsEnabled = false
                });
                return;
            }

            if (_libraryCache is null)
            {
                var (lib, _) = await CoreBridge.GetLibraryAsync();
                if (lib is not null) _libraryCache = lib;
            }

            var newPl = new MenuFlyoutItem
            {
                Text = $"+ {L10n.Get("new_playlist")}",
                Icon = new FontIcon { Glyph = "\uE710" }
            };
            newPl.Click += (_, _) => _ = ShowCreatePlaylistDialogAsync(track);
            addPlaylistSub.Items.Add(newPl);

            if (_libraryCache is not null && _libraryCache.Playlists.Count > 0)
            {
                addPlaylistSub.Items.Add(new MenuFlyoutSeparator());
                foreach (var pl in _libraryCache.Playlists)
                {
                    if (string.IsNullOrEmpty(pl.BrowseId) || pl.BrowseId == "VLLM") continue;
                    var targetPl = pl;
                    var item = new MenuFlyoutItem { Text = pl.Title };
                    item.Click += async (_, _) =>
                    {
                        var (ok, err) = await CoreBridge.AddToPlaylistAsync(targetPl.BrowseId, track.VideoId);
                        if (ok) ShowToast($"{L10n.Get("added_to_playlist")}: {targetPl.Title}");
                        else if (!string.IsNullOrEmpty(err)) ShowErrorToast(err);
                    };
                    addPlaylistSub.Items.Add(item);
                }
            }
        };

        flyout.Items.Add(playNow);
        flyout.Items.Add(playNext);
        flyout.Items.Add(addQueue);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(addPlaylistSub);

        if (!string.IsNullOrEmpty(editablePlaylistId) && !string.IsNullOrEmpty(track.SetVideoId))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var removeItem = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_remove_playlist"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            removeItem.Click += async (_, _) =>
            {
                var (ok, err) = await CoreBridge.RemoveFromPlaylistAsync(editablePlaylistId, track.VideoId, track.SetVideoId);
                if (ok && !string.IsNullOrEmpty(_activeCollectionBrowseId))
                {
                    _libraryCache = null;
                    _ = OpenCollectionAsync(_activeCollectionBrowseId, _activeCollection?.Title ?? "");
                }
                else if (!string.IsNullOrEmpty(err))
                {
                    ShowErrorToast(err);
                }
            };
            flyout.Items.Add(removeItem);
        }

        return flyout;
    }

    private void QueueListView_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement fe && fe.DataContext is TrackDto track)
        {
            var flyout = BuildTrackContextFlyout(track, null);
            flyout.Items.Add(new MenuFlyoutSeparator());
            var rem = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_remove_queue"),
                Icon = new FontIcon { Glyph = "\uE711" }
            };
            rem.Click += (_, _) =>
            {
                int idx = _queue.IndexOf(track);
                if (idx >= 0) _queue.RemoveAt(idx);
            };
            flyout.Items.Add(rem);
            flyout.ShowAt(fe, e.GetPosition(fe));
        }
    }

    private async Task ShowCreatePlaylistDialogAsync(TrackDto? initialTrack)
    {
        var nameBox = new TextBox { PlaceholderText = L10n.Get("playlist_name") };
        var descBox = new TextBox { PlaceholderText = L10n.Get("playlist_desc"), AcceptsReturn = true, Height = 72 };
        var privacyCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_private"), Tag = "PRIVATE" });
        privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_unlisted"), Tag = "UNLISTED" });
        privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_public"), Tag = "PUBLIC" });
        privacyCombo.SelectedIndex = 0;

        var panel = new StackPanel { Spacing = 12, Width = 380 };
        panel.Children.Add(nameBox);
        panel.Children.Add(descBox);
        panel.Children.Add(new TextBlock { Text = L10n.Get("playlist_privacy"), Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
        panel.Children.Add(privacyCombo);

        var dialog = new ContentDialog
        {
            Title = L10n.Get("new_playlist"),
            Content = panel,
            PrimaryButtonText = L10n.Get("create"),
            CloseButtonText = L10n.Get("cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        var title = nameBox.Text.Trim();
        if (string.IsNullOrEmpty(title)) return;
        var privacy = (privacyCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "PRIVATE";

        var (pid, err) = await CoreBridge.CreatePlaylistAsync(title, descBox.Text.Trim(), privacy);
        if (!string.IsNullOrEmpty(pid))
        {
            if (initialTrack is not null)
                await CoreBridge.AddToPlaylistAsync(pid, initialTrack.VideoId);
            _libraryCache = null;
            ShowToast($"{L10n.Get("playlist_created")}: {title}");
            if (_activePage == "library") _ = LoadLibraryAsync();
        }
        else if (!string.IsNullOrEmpty(err))
        {
            ShowErrorToast(err);
        }
    }

    private async Task ShowEditPlaylistDialogAsync(CollectionDetailDto detail)
    {
        var nameBox = new TextBox { Text = detail.Title, PlaceholderText = L10n.Get("playlist_name") };
        var descBox = new TextBox { PlaceholderText = L10n.Get("playlist_desc"), AcceptsReturn = true, Height = 72 };

        var panel = new StackPanel { Spacing = 12, Width = 380 };
        panel.Children.Add(nameBox);
        panel.Children.Add(descBox);

        var dialog = new ContentDialog
        {
            Title = L10n.Get("edit_playlist"),
            Content = panel,
            PrimaryButtonText = L10n.Get("save"),
            CloseButtonText = L10n.Get("cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        var newTitle = nameBox.Text.Trim();
        if (string.IsNullOrEmpty(newTitle)) return;

        var (ok, err) = await CoreBridge.EditPlaylistAsync(detail.PlaylistId, newTitle, descBox.Text.Trim());
        if (ok)
        {
            _libraryCache = null;
            ShowToast(L10n.Get("playlist_updated"));
            if (!string.IsNullOrEmpty(_activeCollectionBrowseId))
                _ = OpenCollectionAsync(_activeCollectionBrowseId, newTitle);
        }
        else if (!string.IsNullOrEmpty(err))
        {
            ShowErrorToast(err);
        }
    }

    private async Task ShowDeletePlaylistDialogAsync(CollectionDetailDto detail)
    {
        var dialog = new ContentDialog
        {
            Title = $"{L10n.Get("delete_playlist")}: {detail.Title}",
            Content = L10n.Get("confirm_delete_playlist"),
            PrimaryButtonText = L10n.Get("delete"),
            CloseButtonText = L10n.Get("cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary) return;

        var (ok, err) = await CoreBridge.DeletePlaylistAsync(detail.PlaylistId);
        if (ok)
        {
            _libraryCache = null;
            MainNavBar.SelectedItem = NavLibraryItem;
            _ = LoadLibraryAsync();
        }
        else if (!string.IsNullOrEmpty(err))
        {
            ShowErrorToast(err);
        }
    }

    private async void ShowToast(string message)
    {
        ToastInfoBar.Severity = InfoBarSeverity.Success;
        ToastInfoBar.Title = "";
        ToastInfoBar.Message = message;
        ToastInfoBar.IsOpen = true;
        await Task.Delay(2600);
        if (ToastInfoBar.Message == message) ToastInfoBar.IsOpen = false;
    }

    private void ShowErrorToast(string message)
    {
        ToastInfoBar.Severity = InfoBarSeverity.Error;
        ToastInfoBar.Title = L10n.Get("connection_error");
        ToastInfoBar.Message = message;
        ToastInfoBar.IsOpen = true;
    }

    private void RenderEmptyMessage(string msg)
    {
        MainContentStack.Children.Add(new TextBlock
        {
            Text = msg,
            Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            Margin = new Thickness(0, 12, 0, 0)
        });
    }

    // ==================== PLAYBACK & HUGE SMOOTH GPU-ANIMATED LYRICS ====================
    private void PlayListAsQueue(List<TrackDto> tracks, int startIndex)
    {
        if (tracks.Count == 0) return;
        _queue.Clear();
        foreach (var t in tracks) _queue.Add(t);
        _queueIndex = Math.Clamp(startIndex, 0, _queue.Count - 1);
        QueueListView.SelectedIndex = _queueIndex;
        QueueHeaderText.Text = $"{L10n.Get("up_next")} ({_queue.Count})";
        _ = PlayTrackAsync(_queue[_queueIndex], resetQueue: false);
    }

    private async Task PlayTrackAsync(TrackDto track, bool resetQueue)
    {
        // Guard against rapid duplicate triggers (e.g. double-click or suggestion events)
        var now = DateTime.UtcNow;
        if (_lastPlayedVideoId == track.VideoId && (now - _lastPlayedAt).TotalMilliseconds < 450)
            return;
        _lastPlayedVideoId = track.VideoId;
        _lastPlayedAt = now;

        _currentTrack = track;
        _durationSecs = track.DurationSecs > 0 ? track.DurationSecs : 1;
        SeekSlider.Maximum = _durationSecs;
        SeekSlider.Value = 0;
        CurrentTimeText.Text = "0:00";
        TotalTimeText.Text = track.DurationText.Length > 0 ? track.DurationText : FormatTime(_durationSecs);

        _recentTracks.RemoveAll(t => t.VideoId == track.VideoId);
        _recentTracks.Insert(0, track);
        if (_recentTracks.Count > 20) _recentTracks.RemoveAt(20);

        if (resetQueue)
        {
            _queue.Clear();
            _queue.Add(track);
            _queueIndex = 0;
            QueueListView.SelectedIndex = 0;
            QueueHeaderText.Text = $"{L10n.Get("up_next")} (1)";
        }

        TrackTitleText.Text = track.Title;
        TrackArtistText.Text = track.Artist;
        LyricsMiniTitle.Text = track.Title;
        LyricsMiniArtist.Text = track.Artist;

        var coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
            ? track.HighResThumbnailUrl
            : track.ThumbnailUrl;
        if (Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri))
        {
            var bmp = new BitmapImage(coverUri);
            CoverImage.Source = bmp;
            LyricsMiniCover.Source = bmp;
            CoverPlaceholderIcon.Visibility = Visibility.Collapsed;
        }

        PlayTrackChangeAnimation();
        PlaybackErrorBar.IsOpen = false;
        UpdateSmtcMetadata(track);

        var lyricsTask = LoadLyricsForTrackAsync(track);
        Task<List<TrackDto>>? upNextTask = resetQueue ? CoreBridge.GetUpNextAsync(track.VideoId) : null;

        // Route playback: Signed-in + Maximum quality -> Official 256 kbps Premium WebView2 host!
        // Otherwise -> 100% Native Pure Rust WASAPI engine!
        if (ShouldUsePremiumMaxAudio())
        {
            CoreBridge.Stop();
            _usePremiumWebAudio = true;
            _premiumEndedHandled = false;
            _premiumActiveVideoId = track.VideoId;
            _playbackStatus = "loading";
            UpdateTransportUi("loading", "256 kbps", null);

            bool ready = await EnsurePremiumWebAudioReadyAsync();
            if (ready && _currentTrack?.VideoId == track.VideoId && PremiumAudioHost.CoreWebView2 is not null)
            {
                PremiumAudioHost.CoreWebView2.Navigate($"https://music.youtube.com/watch?v={track.VideoId}");

                // Watchdog: if WebView2 doesn't start playing within 6s, seamlessly fall back to native Rust WASAPI
                var watchVid = track.VideoId;
                var watchDur = track.DurationSecs;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(6000);
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        if (_usePremiumWebAudio && _currentTrack?.VideoId == watchVid && _playbackStatus != "playing")
                        {
                            _usePremiumWebAudio = false;
                            await StopPremiumWebAudioAsync();
                            var (_, fbErr) = await CoreBridge.PlayAsync(watchVid, watchDur);
                            if (!string.IsNullOrEmpty(fbErr) && _currentTrack?.VideoId == watchVid)
                            {
                                PlaybackErrorBar.Message = fbErr;
                                PlaybackErrorBar.IsOpen = true;
                            }
                        }
                    });
                });
            }
            else if (_currentTrack?.VideoId == track.VideoId)
            {
                // Seamless fallback to native Rust WASAPI if WebView2 unavailable
                _usePremiumWebAudio = false;
                var (_, playErr) = await CoreBridge.PlayAsync(track.VideoId, track.DurationSecs);
                if (!string.IsNullOrEmpty(playErr) && _currentTrack?.VideoId == track.VideoId)
                {
                    PlaybackErrorBar.Message = playErr;
                    PlaybackErrorBar.IsOpen = true;
                }
            }
        }
        else
        {
            _usePremiumWebAudio = false;
            await StopPremiumWebAudioAsync();
            var (_, playErr) = await CoreBridge.PlayAsync(track.VideoId, track.DurationSecs);
            if (!string.IsNullOrEmpty(playErr) && _currentTrack?.VideoId == track.VideoId)
            {
                PlaybackErrorBar.Message = playErr;
                PlaybackErrorBar.IsOpen = true;
            }
        }

        await lyricsTask;

        if (upNextTask is not null)
        {
            var upNext = await upNextTask;
            if (_currentTrack?.VideoId == track.VideoId && upNext.Count > 0)
            {
                foreach (var item in upNext)
                {
                    if (!_queue.Any(q => q.VideoId == item.VideoId))
                        _queue.Add(item);
                }
                QueueHeaderText.Text = $"{L10n.Get("up_next")} ({_queue.Count})";
            }
        }
    }

    private async Task LoadLyricsForTrackAsync(TrackDto track)
    {
        _syncedLines.Clear();
        _lyricControls.Clear();
        _activeLyricIndex = -1;
        LyricsLinesPanel.Children.Clear();
        LyricsScrollViewer.Visibility = Visibility.Collapsed;
        LyricsEmptyText.Visibility = Visibility.Collapsed;
        LyricsProgressRing.IsActive = true;
        LyricsProgressRing.Visibility = Visibility.Visible;

        var payload = await CoreBridge.GetLyricsAsync(track.VideoId, track.Title, track.Artist, track.DurationSecs);
        if (_currentTrack?.VideoId != track.VideoId) return;

        LyricsProgressRing.IsActive = false;
        LyricsProgressRing.Visibility = Visibility.Collapsed;

        if (payload.Kind == "Synced" && payload.Data is JsonElement elem)
        {
            var lines = JsonSerializer.Deserialize<List<LyricLineDto>>(elem.GetRawText());
            if (lines is not null && lines.Count > 0)
            {
                _syncedLines = lines;
                BuildSyncedLyricsUi(lines);
                LyricsScrollViewer.Visibility = Visibility.Visible;
                LyricsScrollViewer.ChangeView(null, 0, null, true);
                return;
            }
        }
        else if (payload.Kind == "Plain" && payload.Data is JsonElement plainElem)
        {
            var lines = JsonSerializer.Deserialize<List<string>>(plainElem.GetRawText());
            if (lines is not null && lines.Count > 0)
            {
                foreach (var l in lines)
                {
                    LyricsLinesPanel.Children.Add(new TextBlock
                    {
                        Text = l,
                        FontSize = 22,
                        FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        Margin = new Thickness(6, 4, 6, 4)
                    });
                }
                LyricsScrollViewer.Visibility = Visibility.Visible;
                return;
            }
        }
        else if (payload.Kind == "Instrumental")
        {
            LyricsEmptyText.Text = L10n.Get("lyrics_instrumental");
            LyricsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        LyricsEmptyText.Text = L10n.Get("lyrics_not_found");
        LyricsEmptyText.Visibility = Visibility.Visible;
    }

    private void BuildSyncedLyricsUi(List<LyricLineDto> lines)
    {
        LyricsLinesPanel.Children.Clear();
        _lyricControls.Clear();

        foreach (var line in lines)
        {
            var timeTarget = line.TimeSecs;
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var accentBar = new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                Opacity = 0.0
            };

            // Fixed large FontSize=28 Bold + GPU ScaleTransform -> ZERO layout reflow jumps, 2.5x-3x bigger, 120 FPS smooth!
            var scale = new ScaleTransform { ScaleX = 0.88, ScaleY = 0.88 };
            var txt = new TextBlock
            {
                Text = line.Text,
                FontSize = 28,
                FontWeight = FontWeights.Bold,
                LineHeight = 35,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.48,
                RenderTransformOrigin = new Windows.Foundation.Point(0, 0.5),
                RenderTransform = scale
            };

            Grid.SetColumn(accentBar, 0);
            Grid.SetColumn(txt, 1);
            grid.Children.Add(accentBar);
            grid.Children.Add(txt);

            var btn = new Button
            {
                Content = grid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 8, 8, 8),
                IsTabStop = false
            };
            btn.Click += (_, _) =>
            {
                SeekCurrent(timeTarget);
                if (_playbackStatus == "paused") ResumeCurrent();
                UpdateActiveLyricLine(timeTarget, forceScroll: true);
            };

            LyricsLinesPanel.Children.Add(btn);
            _lyricControls.Add(new LyricRowVisual(btn, accentBar, txt, scale));
        }
    }

    private void AnimateLyricRow(LyricRowVisual row, double targetOpacity, double targetScale, double targetBarOpacity)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        void Add(DependencyObject target, string prop, double to)
        {
            var anim = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(340)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, prop);
            sb.Children.Add(anim);
        }

        Add(row.Text, "Opacity", targetOpacity);
        Add(row.Scale, "ScaleX", targetScale);
        Add(row.Scale, "ScaleY", targetScale);
        Add(row.AccentBar, "Opacity", targetBarOpacity);
        sb.Begin();
    }

    private void UpdateActiveLyricLine(double positionSecs, bool forceScroll = false)
    {
        double pos = positionSecs + 0.18;
        int active = -1;
        for (int i = 0; i < _syncedLines.Count; i++)
        {
            if (_syncedLines[i].TimeSecs <= pos) active = i;
            else break;
        }

        if (active == _activeLyricIndex && !forceScroll) return;
        _activeLyricIndex = active;

        for (int i = 0; i < _lyricControls.Count; i++)
        {
            var row = _lyricControls[i];
            if (i == active)
            {
                AnimateLyricRow(row, targetOpacity: 1.0, targetScale: 1.03, targetBarOpacity: 1.0);
                row.Button.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
            }
            else if (i < active)
            {
                AnimateLyricRow(row, targetOpacity: 0.26, targetScale: 0.85, targetBarOpacity: 0.0);
                row.Button.Background = new SolidColorBrush(Colors.Transparent);
            }
            else
            {
                AnimateLyricRow(row, targetOpacity: 0.50, targetScale: 0.88, targetBarOpacity: 0.0);
                row.Button.Background = new SolidColorBrush(Colors.Transparent);
            }
        }

        // Smooth native DirectComposition scroll (works cleanly forward AND backward!)
        if (active >= 0 && active < _lyricControls.Count && LyricsStage.Visibility == Visibility.Visible)
        {
            var activeBtn = _lyricControls[active].Button;
            try
            {
                var transform = activeBtn.TransformToVisual(LyricsLinesPanel);
                var pt = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                double targetY = Math.Max(0, pt.Y - (LyricsScrollViewer.ViewportHeight * 0.34));
                LyricsScrollViewer.ChangeView(null, targetY, null, disableAnimation: false);
            }
            catch { }
        }
    }

    // ==================== UNIFIED TRANSPORT CONTROLS ====================
    private void PauseCurrent()
    {
        if (_usePremiumWebAudio) _ = ExecPremiumJsAsync("(() => { const v = document.querySelector('video'); if (v) v.pause(); })()");
        else CoreBridge.Pause();
    }

    private void ResumeCurrent()
    {
        if (_usePremiumWebAudio) _ = ExecPremiumJsAsync("(() => { const v = document.querySelector('video'); if (v) v.play().catch(()=>{}); })()");
        else CoreBridge.Resume();
    }

    private void SeekCurrent(double secs)
    {
        if (_usePremiumWebAudio)
        {
            var s = secs.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            _ = ExecPremiumJsAsync($"(() => {{ const v = document.querySelector('video'); if (v) v.currentTime = {s}; }})()");
        }
        else
        {
            CoreBridge.Seek(secs);
        }
    }

    private void PlayerModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized) return;
        CoverStage.Visibility = sender.SelectedItem == ModeCoverItem ? Visibility.Visible : Visibility.Collapsed;
        LyricsStage.Visibility = sender.SelectedItem == ModeLyricsItem ? Visibility.Visible : Visibility.Collapsed;
        QueueStage.Visibility = sender.SelectedItem == ModeQueueItem ? Visibility.Visible : Visibility.Collapsed;

        if (LyricsStage.Visibility == Visibility.Visible && _syncedLines.Count > 0)
        {
            UpdateActiveLyricLine(SeekSlider.Value, forceScroll: true);
        }
    }

    private void QueueListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackDto track)
        {
            var idx = _queue.IndexOf(track);
            if (idx >= 0)
            {
                _queueIndex = idx;
                _ = PlayTrackAsync(track, resetQueue: false);
            }
        }
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_playbackStatus == "playing") PauseCurrent();
        else if (_playbackStatus == "paused") ResumeCurrent();
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false);
    }

    private void NextButton_Click(object sender, RoutedEventArgs e) => PlayNextTrack();
    private void PrevButton_Click(object sender, RoutedEventArgs e) => PlayPrevTrack();

    private void PlayNextTrack()
    {
        if (_queue.Count == 0) return;
        int next;
        if (_shuffle && _queue.Count > 1)
        {
            next = Random.Shared.Next(_queue.Count);
            if (next == _queueIndex) next = (_queueIndex + 1) % _queue.Count;
        }
        else if (_queueIndex + 1 < _queue.Count)
        {
            next = _queueIndex + 1;
        }
        else if (_repeatMode == 1)
        {
            next = 0;
        }
        else
        {
            PauseCurrent();
            return;
        }
        _queueIndex = next;
        QueueListView.SelectedIndex = next;
        _ = PlayTrackAsync(_queue[next], resetQueue: false);
    }

    private void PlayPrevTrack()
    {
        if (SeekSlider.Value > 3.0)
        {
            SeekCurrent(0);
            SeekSlider.Value = 0;
            UpdateActiveLyricLine(0, forceScroll: true);
            return;
        }
        if (_queue.Count == 0) return;
        int prev = _queueIndex > 0 ? _queueIndex - 1 : (_repeatMode == 1 ? _queue.Count - 1 : 0);
        _queueIndex = prev;
        QueueListView.SelectedIndex = prev;
        _ = PlayTrackAsync(_queue[prev], resetQueue: false);
    }

    private void ShuffleButton_Click(object sender, RoutedEventArgs e) => _shuffle = ShuffleButton.IsChecked == true;

    private void RepeatButton_Click(object sender, RoutedEventArgs e)
    {
        _repeatMode = (_repeatMode + 1) % 3;
        RepeatButton.IsChecked = _repeatMode != 0;
        RepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
        UpdateRepeatTooltip();
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e) => _isDraggingSeek = true;

    private void SeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingSeek)
        {
            _isDraggingSeek = false;
            SeekCurrent(SeekSlider.Value);
            CurrentTimeText.Text = FormatTime(SeekSlider.Value);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(SeekSlider.Value, forceScroll: true);
        }
    }

    private void SeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_isDraggingSeek)
        {
            CurrentTimeText.Text = FormatTime(e.NewValue);
            if (_syncedLines.Count > 0)
                UpdateActiveLyricLine(e.NewValue, forceScroll: true);
        }
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized || VolumePercentText is null) return;
        _volume = e.NewValue;
        _isMuted = _volume <= 0.5;
        VolumePercentText.Text = $"{(int)Math.Round(_volume)}%";
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        CoreBridge.SetVolume((float)(_volume / 100.0));
        _ = SyncPremiumAudioVolumeAsync();
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        CoreBridge.SetVolume(_isMuted ? 0f : (float)(_volume / 100.0));
        _ = SyncPremiumAudioVolumeAsync();
    }

    private static string FormatTime(double secs)
    {
        var total = (int)Math.Max(0, Math.Floor(secs));
        int h = total / 3600;
        int m = (total % 3600) / 60;
        int s = total % 60;
        return h > 0 ? $"{h}:{m:D2}:{s:D2}" : $"{m}:{s:D2}";
    }

    private static Windows.UI.Color ParseHexColor(string hex)
    {
        try
        {
            hex = hex.TrimStart('#');
            if (hex.Length == 6)
            {
                return Windows.UI.Color.FromArgb(
                    255,
                    Convert.ToByte(hex[0..2], 16),
                    Convert.ToByte(hex[2..4], 16),
                    Convert.ToByte(hex[4..6], 16));
            }
        }
        catch { }
        return Windows.UI.Color.FromArgb(255, 96, 205, 255);
    }
}
