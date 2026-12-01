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
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Graphics;
using Windows.Media;
using Windows.Storage.Streams;
using Windows.UI.Text;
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
    private double _restoredPendingSeekSecs;
    private double _premiumResumeTargetSecs;
    private DateTime _premiumResumeStartedAtUtc = DateTime.MinValue;
    private DateTime _lastStateSaveAt = DateTime.MinValue;
    private string _currentSearchQuery = string.Empty;
    private string _currentSearchFilter = "all";
    private string _activePage = "home";
    private string _previousPage = "home";
    private string _librarySortMode = "recently_played";
    private readonly Dictionary<string, long> _recentlyPlayedMap = new(StringComparer.OrdinalIgnoreCase);

    // Sidebar drag resize + responsive breakpoint state
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool _isCompactMode;
    private bool _compactShowPlayer;
    private double _windowWidth = 1340.0;
    private double _windowHeight = 840.0;

    // Dedicated off-screen Premium 256 kbps audio window (push model — zero UI-thread IPC polling!)
    private PremiumAudioWindow? _premiumWindow;
    private SignInWindow? _signInWindow;
    private bool _usePremiumWebAudio;
    private bool _premiumEverPlayed;
    private bool _premiumEndedHandled;
    private string? _premiumActiveVideoId;
    private string _lastLoggedAfmt = string.Empty;
    private string _currentQualityLabel = string.Empty;
    private bool _suppressNextSuggestSubmit;
    private double _premiumLastPos;
    private long _premiumLastTick;
    private long _playGeneration;
    private long _pageNavigationGen;
    private long _toastGen;
    private long _preloadGeneration;
    private string? _preloadedVideoId;
    private LyricsPayloadDto? _preloadedLyrics;
    private BitmapImage? _preloadedCover;
    private string? _preloadedCoverUrl;
    private bool _dialogOpen;

    // Instant live search debounce + zero-duplicate cache
    private CancellationTokenSource? _suggestCts;
    private string _lastSuggestQuery = string.Empty;
    private List<TrackDto>? _lastSuggestTracks;
    private string _activeSearchKey = string.Empty;
    private DateTime _activeSearchAt = DateTime.MinValue;
    private string _cachedSearchKey = string.Empty;
    private List<TrackDto>? _cachedSearchTracks;
    private DateTime _cachedSearchAt = DateTime.MinValue;

    // Cached feeds & settings
    private AppSettingsDto _settings = new("en", "max", 392.0, true);
    private List<ShelfDto>? _homeCache;
    private ExploreDataDto? _exploreCache;
    private LibraryDataDto? _libraryCache;
    private AccountInfoDto _account = new(false, "", "", null, false);

    // Huge smooth GPU-animated synced lyrics state
    private List<LyricLineDto> _syncedLines = new();
    private readonly List<LyricRowVisual> _lyricControls = new();
    private int _activeLyricIndex = -1;

    // Single active track-change & navigation storyboards + duplicate-play guard + in-place queue drag state
    private Storyboard? _trackMetaStoryboard;
    private Storyboard? _coverRevealStoryboard;
    private Storyboard? _pageContentStoryboard;
    private Storyboard? _pageTitleStoryboard;
    private Storyboard? _sidebarStageStoryboard;
    private Storyboard? _subBarStoryboard;
    private Storyboard? _toastStoryboard;
    private PageTransitionKind? _overrideNextNavTransition;

    private enum PageTransitionKind
    {
        None,
        SlideFromRight,
        SlideFromLeft,
        DrillIn
    }

    private readonly FluentTabItem ModeCoverItem;
    private readonly FluentTabItem ModeLyricsItem;
    private readonly FluentTabItem ModeQueueItem;

    private readonly FluentTabItem NavHomeItem;
    private readonly FluentTabItem NavExploreItem;
    private readonly FluentTabItem NavLibraryItem;

    private readonly FluentTabItem FilterAll;
    private readonly FluentTabItem FilterSongs;
    private readonly FluentTabItem FilterArtists;
    private readonly FluentTabItem FilterAlbums;
    private readonly FluentTabItem FilterPlaylists;

    private readonly FluentTabItem LibPlaylistsItem;
    private readonly FluentTabItem LibAlbumsItem;
    private readonly FluentTabItem LibLikedItem;
    private string? _lastPlayedVideoId;
    private DateTime _lastPlayedAt = DateTime.MinValue;
    private string? _activeCollectionBrowseId;
    private CollectionDetailDto? _activeCollection;
    private readonly Dictionary<string, List<(string Key, DateTime ExpiresAt)>> _recentlyRemovedFromPlaylist = new();
    private bool _queueRenderPending;
    private bool _suppressQueueSync;
    private readonly List<QueueRowVisual> _queueRows = new();
    private readonly List<RenderedTrackRowVisual> _renderedTrackRows = new();
    private bool _autoRadioLoading;
    private DateTime _lastMetaLinkClickAt = DateTime.MinValue;
    private int _dragIndex = -1;
    private int _dragCurrentSlot = -1;
    private bool _dragMoved;
    private double _dragStartY;
    private double _dragRowStride = 58.0;
    private Border? _dragElement;

    private sealed record RenderedTrackRowVisual(
        string VideoId,
        TextBlock TitleText,
        Grid EqualizerHost,
        Storyboard EqualizerStoryboard);

    private sealed record QueueRowVisual(
        TrackDto Track,
        Border Card,
        Border ActiveBar,
        TextBlock TitleText,
        TranslateTransform Transform);

    private sealed class LyricRowVisual
    {
        public required Button Button { get; init; }
        public required Border AccentBar { get; init; }
        public required TextBlock Text { get; init; }
        public required ScaleTransform Scale { get; init; }
        public Storyboard? ActiveStoryboard { get; set; }
    }

    // Native Windows 11 SMTC + Deterministic Win32 Mouse-Wheel Router + System Tray Icon
    private SystemMediaTransportControls? _smtc;
    private WheelScrollRouter? _wheelRouter;
    private SystemTrayIcon? _trayIcon;
    private IntPtr _mainHwnd;
    private bool _isExplicitExit;
    private bool _shuttingDown;

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static void ApplyNativeWindowIcon(IntPtr hwnd, string iconPath)
    {
        const uint IMAGE_ICON = 1;
        const uint LR_LOADFROMFILE = 0x0010;
        const uint WM_SETICON = 0x0080;
        try
        {
            var hBig = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 256, 256, LR_LOADFROMFILE);
            var hSmall = LoadImage(IntPtr.Zero, iconPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
            if (hBig != IntPtr.Zero) SendMessage(hwnd, WM_SETICON, (IntPtr)1, hBig);
            if (hSmall != IntPtr.Zero) SendMessage(hwnd, WM_SETICON, IntPtr.Zero, hSmall);
        }
        catch { }
    }

    public MainWindow()
    {
        this.InitializeComponent();

        // 0. Build native full-width sliding FluentTabBars
        ModeCoverItem = PlayerModeBar.AddTab("Player", "\uE93C", isSelected: true);
        ModeLyricsItem = PlayerModeBar.AddTab("Lyrics", "\uE8D2");
        ModeLyricsItem.IsVisible = false;
        ModeQueueItem = PlayerModeBar.AddTab("Queue", "\uE90B");
        PlayerModeBar.SelectionChanged += PlayerModeBar_SelectionChanged;

        NavHomeItem = MainNavBar.AddTab("Home", "\uE80F", isSelected: true);
        NavExploreItem = MainNavBar.AddTab("Explore", "\uE774");
        NavLibraryItem = MainNavBar.AddTab("Library", "\uE8F1");
        MainNavBar.SelectionChanged += MainNavBar_SelectionChanged;

        FilterAll = SearchFilterBar.AddTab("All", tag: "all", isSelected: true);
        FilterSongs = SearchFilterBar.AddTab("Songs", tag: "songs");
        FilterArtists = SearchFilterBar.AddTab("Artists", tag: "artists");
        FilterAlbums = SearchFilterBar.AddTab("Albums", tag: "albums");
        FilterPlaylists = SearchFilterBar.AddTab("Playlists", tag: "playlists");
        SearchFilterBar.SelectionChanged += SearchFilterBar_SelectionChanged;

        LibPlaylistsItem = LibrarySubBar.AddTab("Playlists", isSelected: true);
        LibAlbumsItem = LibrarySubBar.AddTab("Albums");
        LibLikedItem = LibrarySubBar.AddTab("Liked songs");
        LibrarySubBar.SelectionChanged += LibrarySubBar_SelectionChanged;

        // 1. Authentic Windows 11 Mica Alt + Integrated Tall TitleBar + DPI-Aware Window Size + App Icon
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        var mainHwnd = WindowNative.GetWindowHandle(this);
        _mainHwnd = mainHwnd;
        uint winDpi = GetDpiForWindow(mainHwnd);
        double dpiScale = winDpi > 0 ? winDpi / 96.0 : 1.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int initWinW = Math.Min((int)Math.Round(1340 * dpiScale), (int)(workArea.Width * 0.92));
        int initWinH = Math.Min((int)Math.Round(840 * dpiScale), (int)(workArea.Height * 0.92));
        AppWindow.Resize(new SizeInt32(Math.Max(640, initWinW), Math.Max(520, initWinH)));
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = (int)Math.Round(420 * dpiScale);
                presenter.PreferredMinimumHeight = (int)Math.Round(580 * dpiScale);
            }
        }
        catch { }
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Melos.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
            ApplyNativeWindowIcon(mainHwnd, iconPath);
        }

        // 2. Initialize Rust Core Engine + Settings (auto-detect Windows language on first launch)
        CoreBridge.Init();
        var settingsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Melos",
            "settings.json");
        bool isFirstLaunch = !File.Exists(settingsFile);
        _settings = CoreBridge.GetSettings();
        if (isFirstLaunch)
        {
            var detected = L10n.DetectSystemLanguage();
            _settings = CoreBridge.SaveSettings(_settings with { Language = detected });
        }
        L10n.Lang = _settings.Language;

        // Apply saved sidebar width cleanly
        var initW = Math.Clamp(_settings.SidebarWidth > 100 ? _settings.SidebarWidth : 392.0, 320.0, 660.0);
        SidebarColumn.Width = new GridLength(initW);
        UpdateResponsiveCoverSize(initW);

        _queue.CollectionChanged += (_, _) =>
        {
            if (!_suppressQueueSync)
                SyncQueueIndexAndRender();
        };

        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);

        // Automatic, DPI-invariant Win32 + WinUI 3 mouse-wheel & touchpad scroll router
        _wheelRouter = new WheelScrollRouter(mainHwnd, () => Content);

        Activated += (_, _) => _wheelRouter?.AttachToWindowTree();
        if (Content is FrameworkElement rootFe)
        {
            rootFe.Loaded += (_, _) =>
            {
                _wheelRouter?.AttachToWindowTree();
                MainContentScroll.Focus(FocusState.Programmatic);
            };
        }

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
        AppIdentity.ApplyWindowIdentity(mainHwnd, iconPath);
        InitializeSmtc();

        _account = CoreBridge.GetAccount();
        UpdateAccountUi();
        _ = LoadHomeAsync();

        // Native Windows 11 system tray icon (stays in notification area, supports close-to-tray + min window size)
        _trayIcon = new SystemTrayIcon(
            mainHwnd,
            iconPath,
            getMenuState: () => new TrayMenuState(_currentTrack is not null, _playbackStatus == "playing"),
            onOpen: () => DispatcherQueue.TryEnqueue(RestoreFromTray),
            onPlayPause: () => DispatcherQueue.TryEnqueue(TogglePlayPauseFromTray),
            onPrev: () => DispatcherQueue.TryEnqueue(PlayPrevTrack),
            onNext: () => DispatcherQueue.TryEnqueue(PlayNextTrack),
            onExit: () => DispatcherQueue.TryEnqueue(ExitApplication),
            minWidthDip: 420,
            minHeightDip: 580);

        // Restore last saved queue, active track, exact playback second, volume, shuffle & repeat!
        RestoreSavedPlaybackState();

        // Lightweight 10 Hz timer (local Stopwatch interpolation for Premium push audio; Rust poll only when active)
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();

        AppWindow.Closing += MainWindow_Closing;
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPresenterChange
                && AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            {
                MemoryHelper.TrimMemory(aggressive: true);
            }
        };
        Closed += (_, _) => ShutdownApplication();

        // Schedule a one-shot non-blocking memory trim after initial Home load settles
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000);
            MemoryHelper.TrimMemory(aggressive: false);
        });
    }

    // ==================== WINDOWS 11 SYSTEM TRAY & CLOSE LIFECYCLE ====================
    private void MainWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // Always cancel WinUI's default close first so WinUI NEVER tears down the XAML
        // visual tree while the Win32 HWND is still visible (prevents the white-screen flash!).
        args.Cancel = true;

        if (TrayHelper.ShouldHideToTray(_settings.CloseToTray, _isExplicitExit))
        {
            HideToTray();
            return;
        }

        ShutdownApplication();
    }

    private void HideToTray()
    {
        try
        {
            if (_mainHwnd != IntPtr.Zero)
                ShowWindow(_mainHwnd, SW_HIDE);
            AppWindow.Hide();
            MemoryHelper.TrimMemory(aggressive: true);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"HideToTray error: {ex.Message}");
        }
    }

    private void RestoreFromTray()
    {
        try
        {
            AppWindow.Show();
            if (_mainHwnd != IntPtr.Zero)
            {
                ShowWindow(_mainHwnd, IsIconic(_mainHwnd) ? SW_RESTORE : SW_SHOW);
                SetForegroundWindow(_mainHwnd);
            }
            Activate();
            _wheelRouter?.AttachToWindowTree();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"RestoreFromTray error: {ex.Message}");
        }
    }

    private void TogglePlayPauseFromTray()
    {
        if (_playbackStatus == "playing") PauseCurrent();
        else if (_playbackStatus == "paused") ResumeCurrent();
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false, startSecs: _restoredPendingSeekSecs, isResume: true);
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        ShutdownApplication();
    }

    private void SavePlaybackSession()
    {
        try
        {
            double pos = _currentTrack is not null ? Math.Max(0, SeekSlider.Value) : 0;
            if (_playbackStatus == "stopped" && _restoredPendingSeekSecs > 0 && pos <= 0.1)
                pos = _restoredPendingSeekSecs;

            var snapshot = new SavedPlaybackStateDto(
                _queue.ToList(),
                _queueIndex,
                _currentTrack,
                pos,
                _durationSecs,
                _volume,
                _isMuted,
                _shuffle,
                _repeatMode,
                _recentlyPlayedMap.Count > 0 ? new Dictionary<string, long>(_recentlyPlayedMap) : null,
                _librarySortMode);
            PlaybackStateStore.Save(snapshot);
            _lastStateSaveAt = DateTime.UtcNow;
        }
        catch { }
    }

    private void RecordRecentlyPlayedKey(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _recentlyPlayedMap[id] = ts;
        if (id.StartsWith("VL", StringComparison.OrdinalIgnoreCase) && id.Length > 2)
            _recentlyPlayedMap[id[2..]] = ts;
    }

    private long GetRecentlyPlayedTimestamp(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return 0;
        if (_recentlyPlayedMap.TryGetValue(id, out long ts)) return ts;
        if (id.StartsWith("VL", StringComparison.OrdinalIgnoreCase) && id.Length > 2 && _recentlyPlayedMap.TryGetValue(id[2..], out long normTs))
            return normTs;
        return 0;
    }

    private void RestoreSavedPlaybackState()
    {
        try
        {
            var saved = PlaybackStateStore.Load();
            if (saved is null) return;

            if (saved.RecentlyPlayed is not null)
            {
                _recentlyPlayedMap.Clear();
                foreach (var kv in saved.RecentlyPlayed)
                    _recentlyPlayedMap[kv.Key] = kv.Value;
            }
            if (saved.LibrarySort is "recently_played" or "az" or "za" or "recently_saved")
            {
                _librarySortMode = saved.LibrarySort;
                RebuildLibrarySortUi();
            }

            // 1. Restore volume & mute
            _volume = Math.Clamp(saved.Volume, 0, 100);
            _isMuted = saved.IsMuted;
            VolumeSlider.Value = _volume;
            VolumePercentText.Text = _isMuted ? "0%" : $"{(int)Math.Round(_volume)}%";
            VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
            CoreBridge.SetVolume(_isMuted ? 0f : (float)(_volume / 100.0));

            // 2. Restore shuffle & repeat
            _shuffle = saved.Shuffle;
            ShuffleButton.IsChecked = _shuffle;
            _repeatMode = saved.RepeatMode is >= 0 and <= 2 ? saved.RepeatMode : 0;
            RepeatButton.IsChecked = _repeatMode > 0;
            RepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
            UpdateRepeatTooltip();

            // 3. Restore queue & active track in paused/ready state at the exact saved second
            if (saved.Queue.Count > 0)
            {
                _suppressQueueSync = true;
                try
                {
                    _queue.Clear();
                    foreach (var t in saved.Queue)
                        _queue.Add(t);
                }
                finally
                {
                    _suppressQueueSync = false;
                }
            }

            if (saved.CurrentTrack is not null)
            {
                var track = saved.CurrentTrack;
                _currentTrack = track;
                _queueIndex = saved.QueueIndex;
                _durationSecs = saved.DurationSecs > 0 ? saved.DurationSecs : (track.DurationSecs > 0 ? track.DurationSecs : 1);
                double pos = Math.Clamp(saved.PositionSecs, 0, Math.Max(0, _durationSecs - 1));
                _restoredPendingSeekSecs = pos;
                _playbackStatus = "stopped";

                TrackTitleText.Text = track.Title ?? "";
                PopulateTrackArtistsPanel(track);
                CompactTitleText.Text = track.Title ?? "";
                CompactArtistText.Text = track.Artist ?? "";
                LyricsMiniTitle.Text = track.Title ?? "";
                LyricsMiniArtist.Text = track.Artist ?? "";

                SeekSlider.Maximum = Math.Max(1, _durationSecs);
                SeekSlider.Value = pos;
                CurrentTimeText.Text = FormatTime(pos);
                TotalTimeText.Text = !string.IsNullOrEmpty(track.DurationText) ? track.DurationText : FormatTime(_durationSecs);
                CompactProgressBar.Value = _durationSecs > 0 ? (pos / _durationSecs) * 100.0 : 0;

                var coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                    ? track.HighResThumbnailUrl
                    : track.ThumbnailUrl;
                if (Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri))
                {
                    var bmp = MemoryHelper.CreateBoundedBitmap(coverUri, 320);
                    CoverImage.Source = bmp;
                    CoverPlaceholderIcon.Visibility = Visibility.Collapsed;
                    LyricsMiniCover.Source = bmp;
                    CompactCoverImage.Source = bmp;
                    CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
                }

                UpdateSmtcMetadata(track);
                UpdateSmtcStatus("paused");
                SyncQueueIndexAndRender();
                _ = LoadLyricsForTrackAsync(track, _playGeneration);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"RestoreSavedPlaybackState error: {ex.Message}");
        }
    }

    private void ShutdownApplication()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _isExplicitExit = true;

        // Persist queue, active song, exact second, and volume before hiding/exiting!
        SavePlaybackSession();

        // Hide the native HWND immediately BEFORE tearing down XAML/Mica or stopping audio
        // so the window vanishes cleanly in a single frame with ZERO white flash.
        try
        {
            if (_mainHwnd != IntPtr.Zero)
                ShowWindow(_mainHwnd, SW_HIDE);
            AppWindow.Hide();
        }
        catch { }

        _pollTimer.Stop();
        try { _trayIcon?.Dispose(); } catch { }
        _trayIcon = null;
        try { _wheelRouter?.Dispose(); } catch { }
        try { CoreBridge.Stop(); } catch { }
        try { _signInWindow?.Close(); } catch { }
        try { _premiumWindow?.Close(); } catch { }
        Environment.Exit(0);
    }

    // ==================== RESPONSIVE BREAKPOINTS (WIDE / MEDIUM / COMPACT) & SPLITTER ====================
    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized || e.NewSize.Width <= 0) return;
        _windowWidth = e.NewSize.Width;
        _windowHeight = e.NewSize.Height;
        _wheelRouter?.AttachToWindowTree();
        ApplyResponsiveLayout(_windowWidth);
    }

    private void ApplyResponsiveLayout(double width)
    {
        bool wasCompact = _isCompactMode;
        if (width < 760)
        {
            _isCompactMode = true;
            SplitterColumn.Width = new GridLength(0);
            SidebarSplitter.Visibility = Visibility.Collapsed;

            if (_compactShowPlayer)
            {
                SidebarColumn.Width = new GridLength(1, GridUnitType.Star);
                MainColumn.Width = new GridLength(0);
                LeftSidebarGrid.Visibility = Visibility.Visible;
                RightWorkspaceGrid.Visibility = Visibility.Collapsed;
                CompactClosePlayerButton.Visibility = Visibility.Visible;
                CompactPlayerBar.Visibility = Visibility.Collapsed;
                LeftSidebarGrid.Padding = new Thickness(14, 0, 14, 12);

                TopTitleBarRow0.Height = new GridLength(52);
                TopTitleBarGrid.Padding = new Thickness(12, 0, 12, 0);
                TopRightActionsPanel.Margin = new Thickness(0, 0, 136, 0);
                CompactTitleBarBrandText.Visibility = Visibility.Collapsed;
                SearchBox.Visibility = Visibility.Collapsed;
                TopRightActionsPanel.Visibility = Visibility.Collapsed;
                SetTitleBar(TitleBarDragRegion);
                UpdateResponsiveCoverSize(Math.Clamp(width, 320, 420));
            }
            else
            {
                SidebarColumn.Width = new GridLength(0);
                MainColumn.Width = new GridLength(1, GridUnitType.Star);
                LeftSidebarGrid.Visibility = Visibility.Collapsed;
                RightWorkspaceGrid.Visibility = Visibility.Visible;
                CompactClosePlayerButton.Visibility = Visibility.Collapsed;
                CompactPlayerBar.Visibility = Visibility.Visible;
                SearchBox.Visibility = Visibility.Visible;
                TopRightActionsPanel.Visibility = Visibility.Visible;
                SetTitleBar(TitleBarDragRegion);

                // Narrow compact view (< 720px): dedicate Row 0 to draggable titlebar + Account/Settings,
                // and place SearchBox full-width cleanly on Row 1 so typing & dragging are both effortless!
                if (width < 720)
                {
                    TopTitleBarRow0.Height = new GridLength(46);
                    TopTitleBarGrid.Padding = new Thickness(12, 0, 12, 0);
                    TopRightActionsPanel.Margin = new Thickness(0, 0, 132, 0);
                    CompactTitleBarBrandText.Visibility = Visibility.Visible;

                    Grid.SetRow(SearchBox, 1);
                    Grid.SetColumn(SearchBox, 0);
                    Grid.SetColumnSpan(SearchBox, 3);
                    SearchBox.Width = double.NaN;
                    SearchBox.HorizontalAlignment = HorizontalAlignment.Stretch;
                    SearchBox.Margin = new Thickness(0, 2, 0, 8);
                }
                else
                {
                    TopTitleBarRow0.Height = new GridLength(52);
                    TopTitleBarGrid.Padding = new Thickness(12, 0, 12, 0);
                    TopRightActionsPanel.Margin = new Thickness(0, 0, 132, 0);
                    CompactTitleBarBrandText.Visibility = Visibility.Collapsed;

                    Grid.SetRow(SearchBox, 0);
                    Grid.SetColumn(SearchBox, 1);
                    Grid.SetColumnSpan(SearchBox, 1);
                    SearchBox.HorizontalAlignment = HorizontalAlignment.Center;
                    SearchBox.Margin = new Thickness(0);
                    SearchBox.Width = Math.Clamp(width - 456, 220, 320);
                }
            }

            MainContentBorder.CornerRadius = new CornerRadius(0);
            MainContentBorder.BorderThickness = new Thickness(0, 1, 0, 0);
            MainContentBorder.Padding = new Thickness(14, 10, 10, 10);
            AccountLabel.Visibility = Visibility.Collapsed;
            AccountButton.Padding = new Thickness(4);

            Grid.SetRow(MainNavBar, 1);
            MainNavBar.HorizontalAlignment = HorizontalAlignment.Left;
            MainNavBar.Margin = new Thickness(0, 4, 0, 0);
        }
        else if (width < 1020)
        {
            _isCompactMode = false;
            _compactShowPlayer = false;
            CompactPlayerBar.Visibility = Visibility.Collapsed;
            CompactClosePlayerButton.Visibility = Visibility.Collapsed;
            LeftSidebarGrid.Visibility = Visibility.Visible;
            RightWorkspaceGrid.Visibility = Visibility.Visible;
            LeftSidebarGrid.Padding = new Thickness(12, 0, 6, 14);
            SearchBox.Visibility = Visibility.Visible;
            TopRightActionsPanel.Visibility = Visibility.Visible;
            SetTitleBar(TitleBarDragRegion);

            double sideW = Math.Clamp(width * 0.36, 328.0, 356.0);
            SidebarColumn.Width = new GridLength(sideW);
            SplitterColumn.Width = new GridLength(6);
            MainColumn.Width = new GridLength(1, GridUnitType.Star);
            SidebarSplitter.Visibility = Visibility.Visible;
            UpdateResponsiveCoverSize(sideW);

            MainContentBorder.CornerRadius = new CornerRadius(8, 0, 0, 0);
            MainContentBorder.BorderThickness = new Thickness(1, 1, 0, 0);
            MainContentBorder.Padding = new Thickness(18, 12, 12, 12);
            TopTitleBarRow0.Height = new GridLength(52);
            TopTitleBarGrid.Padding = new Thickness(12, 0, 12, 0);
            TopRightActionsPanel.Margin = new Thickness(0, 0, 132, 0);
            CompactTitleBarBrandText.Visibility = Visibility.Collapsed;
            AccountLabel.Visibility = Visibility.Collapsed;
            AccountButton.Padding = new Thickness(4);
            Grid.SetRow(SearchBox, 0);
            Grid.SetColumn(SearchBox, 1);
            Grid.SetColumnSpan(SearchBox, 1);
            SearchBox.HorizontalAlignment = HorizontalAlignment.Center;
            SearchBox.Margin = new Thickness(0);
            SearchBox.Width = Math.Clamp(width - 460, 240, 420);

            Grid.SetRow(MainNavBar, 1);
            MainNavBar.HorizontalAlignment = HorizontalAlignment.Left;
            MainNavBar.Margin = new Thickness(0, 4, 0, 0);
        }
        else
        {
            _isCompactMode = false;
            _compactShowPlayer = false;
            CompactPlayerBar.Visibility = Visibility.Collapsed;
            CompactClosePlayerButton.Visibility = Visibility.Collapsed;
            LeftSidebarGrid.Visibility = Visibility.Visible;
            RightWorkspaceGrid.Visibility = Visibility.Visible;
            LeftSidebarGrid.Padding = new Thickness(14, 0, 8, 14);
            SearchBox.Visibility = Visibility.Visible;
            TopRightActionsPanel.Visibility = Visibility.Visible;
            SetTitleBar(TitleBarDragRegion);

            double maxSide = Math.Min(580.0, width * 0.42);
            double savedW = Math.Clamp(_settings.SidebarWidth > 100 ? _settings.SidebarWidth : 392.0, 328.0, maxSide);
            if (!_isResizingSidebar)
            {
                SidebarColumn.Width = new GridLength(savedW);
                UpdateResponsiveCoverSize(savedW);
            }
            SplitterColumn.Width = new GridLength(8);
            MainColumn.Width = new GridLength(1, GridUnitType.Star);
            SidebarSplitter.Visibility = Visibility.Visible;

            MainContentBorder.CornerRadius = new CornerRadius(8, 0, 0, 0);
            MainContentBorder.BorderThickness = new Thickness(1, 1, 0, 0);
            MainContentBorder.Padding = new Thickness(28, 16, 20, 16);
            TopTitleBarRow0.Height = new GridLength(52);
            TopTitleBarGrid.Padding = new Thickness(12, 0, 12, 0);
            TopRightActionsPanel.Margin = new Thickness(0, 0, 136, 0);
            CompactTitleBarBrandText.Visibility = Visibility.Collapsed;
            AccountLabel.Visibility = Visibility.Visible;
            AccountButton.Padding = new Thickness(6, 4, 12, 4);
            Grid.SetRow(SearchBox, 0);
            Grid.SetColumn(SearchBox, 1);
            Grid.SetColumnSpan(SearchBox, 1);
            SearchBox.HorizontalAlignment = HorizontalAlignment.Center;
            SearchBox.Margin = new Thickness(0);
            SearchBox.Width = Math.Clamp(width - 660, 340, 460);

            Grid.SetRow(MainNavBar, 0);
            MainNavBar.HorizontalAlignment = HorizontalAlignment.Right;
            MainNavBar.Margin = new Thickness(0);
        }

        // Re-layout Settings cards cleanly when crossing Compact <-> Medium/Wide breakpoint
        if (wasCompact != _isCompactMode && _activePage == "settings")
        {
            OpenSettingsPage(PageTransitionKind.None);
        }
    }

    private void CompactPlayerInfo_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (!_isCompactMode) return;
        _compactShowPlayer = true;
        ApplyResponsiveLayout(_windowWidth);
        PlaySidebarStageTransition(GetActiveSidebarStage(), GetActiveSidebarStageTransform(), 0);
    }

    private void CompactExpandButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isCompactMode) return;
        _compactShowPlayer = true;
        ApplyResponsiveLayout(_windowWidth);
        PlaySidebarStageTransition(GetActiveSidebarStage(), GetActiveSidebarStageTransform(), 0);
    }

    private void CompactClosePlayerButton_Click(object sender, RoutedEventArgs e)
    {
        _compactShowPlayer = false;
        ApplyResponsiveLayout(_windowWidth);
        PlayPageContentEntrance(PageTransitionKind.SlideFromLeft);
    }

    private void UpdateResponsiveCoverSize(double sidebarWidth)
    {
        double maxByHeight = _windowHeight > 400 ? Math.Max(156.0, _windowHeight - 420.0) : 280.0;
        double size = Math.Clamp(Math.Min(sidebarWidth - 96.0, maxByHeight), 156.0, 320.0);
        CoverAnimatedHost.Width = size;
        CoverAnimatedHost.Height = size;
        CoverBorder.Width = size;
        CoverBorder.Height = size;
        SeekBarHost.Width = Math.Max(size, Math.Min(sidebarWidth - 72.0, 280.0));
        VolumeBarHost.Width = Math.Max(168.0, SeekBarHost.Width - 16.0);
        TrackMetaAnimatedHost.MaxWidth = Math.Max(size + 24.0, sidebarWidth - 48.0);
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

    // ==================== PREMIUM 256 KBPS AUDIO ENGINE (Dedicated Off-Screen Window) ====================
    private bool ShouldUsePremiumMaxAudio() =>
        AudioQualityHelper.ShouldUsePremiumMaxAudio(_account.SignedIn, _settings.AudioQuality);

    private PremiumAudioWindow GetOrCreatePremiumWindow()
    {
        if (_premiumWindow is null)
        {
            _premiumWindow = new PremiumAudioWindow();
            _premiumWindow.StateReceived += OnPremiumStateReceived;
        }
        return _premiumWindow;
    }

    private Task SyncPremiumAudioVolumeAsync() =>
        _premiumWindow is not null ? _premiumWindow.ApplyVolumeAsync(_volume, _isMuted) : Task.CompletedTask;

    private async Task StopPremiumWebAudioAsync()
    {
        _premiumActiveVideoId = null;
        if (_premiumWindow is not null)
        {
            await _premiumWindow.StopAsync();
        }
    }

    private async Task ClearPremiumWebAudioSessionAsync()
    {
        _premiumActiveVideoId = null;
        if (_premiumWindow is not null)
        {
            await _premiumWindow.ClearYouTubeSessionAsync();
        }
    }

    // ==================== LOCALIZATION (ES / EN / PT) ====================
    private void ApplyLocalization()
    {
        RootGrid.FlowDirection = L10n.IsRtl() ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        ModeCoverItem.Text = L10n.Get("player");
        ModeLyricsItem.Text = L10n.Get("lyrics");
        ModeQueueItem.Text = L10n.Get("queue");
        NavHomeItem.Text = L10n.Get("home");
        NavExploreItem.Text = L10n.Get("explore");
        NavLibraryItem.Text = L10n.Get("library");
        ToolTipService.SetToolTip(SettingsNavButton, L10n.Get("settings"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SettingsNavButton, L10n.Get("settings"));
        ToolTipService.SetToolTip(CoverBorder, L10n.Get("track_info_tooltip"));
        SearchBox.PlaceholderText = L10n.Get("search_placeholder");

        FilterAll.Text = L10n.Get("filter_all");
        FilterSongs.Text = L10n.Get("filter_songs");
        FilterArtists.Text = L10n.Get("filter_artists");
        FilterAlbums.Text = L10n.Get("filter_albums");
        FilterPlaylists.Text = L10n.Get("filter_playlists");

        LibPlaylistsItem.Text = L10n.Get("playlists");
        LibAlbumsItem.Text = L10n.Get("albums");
        LibLikedItem.Text = L10n.Get("liked_songs");
        LibraryNewPlaylistLabel.Text = L10n.Get("new_playlist");
        RebuildLibrarySortUi();

        ToolTipService.SetToolTip(ShuffleButton, L10n.Get("shuffle"));
        ToolTipService.SetToolTip(PrevButton, L10n.Get("prev"));
        ToolTipService.SetToolTip(PlayPauseButton, L10n.Get("play_pause"));
        ToolTipService.SetToolTip(NextButton, L10n.Get("next"));
        ToolTipService.SetToolTip(BackButton, L10n.Get("back"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShuffleButton, L10n.Get("shuffle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PrevButton, L10n.Get("prev"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PlayPauseButton, L10n.Get("play_pause"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(NextButton, L10n.Get("next"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackButton, L10n.Get("back"));
        UpdateRepeatTooltip();

        PlaybackErrorBar.Title = L10n.Get("playback_error");
        if (_currentTrack is null)
        {
            TrackTitleText.Text = L10n.Get("not_playing");
            PopulateTrackArtistsPanel(null);
            CompactTitleText.Text = L10n.Get("not_playing");
            CompactArtistText.Text = L10n.Get("select_song");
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
    private void PlayMetaTransitionAnimation()
    {
        try
        {
            _trackMetaStoryboard?.Stop();
            _trackMetaStoryboard = null;

            TrackMetaAnimatedHost.Opacity = 0;
            TrackMetaTransform.TranslateY = 10;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(300)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(op, TrackMetaAnimatedHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation
            {
                From = 10,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(340)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(ty, TrackMetaTransform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            _trackMetaStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void PlayCoverRevealAnimation()
    {
        try
        {
            _coverRevealStoryboard?.Stop();
            _coverRevealStoryboard = null;

            CoverAnimatedHost.Opacity = 0;
            CoverTransform.ScaleX = 0.94;
            CoverTransform.ScaleY = 0.94;
            CoverTransform.TranslateY = 8;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            void Add(DependencyObject target, string prop, double from, double to, int ms)
            {
                var anim = new DoubleAnimation
                {
                    From = from,
                    To = to,
                    Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(anim, target);
                Storyboard.SetTargetProperty(anim, prop);
                sb.Children.Add(anim);
            }

            Add(CoverAnimatedHost, "Opacity", 0, 1, 320);
            Add(CoverTransform, "ScaleX", 0.94, 1.0, 380);
            Add(CoverTransform, "ScaleY", 0.94, 1.0, 380);
            Add(CoverTransform, "TranslateY", 8, 0, 360);

            _coverRevealStoryboard = sb;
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

    private DateTime _lastSmtcTimelineAt = DateTime.MinValue;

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
                _smtc.IsStopEnabled = true;
                _smtc.IsNextEnabled = true;
                _smtc.IsPreviousEnabled = true;
                _smtc.IsEnabled = true;
                _smtc.ButtonPressed += Smtc_ButtonPressed;
                _smtc.PlaybackPositionChangeRequested += Smtc_PlaybackPositionChangeRequested;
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
                case SystemMediaTransportControlsButton.Stop: PauseCurrent(); break;
                case SystemMediaTransportControlsButton.Next: PlayNextTrack(); break;
                case SystemMediaTransportControlsButton.Previous: PlayPrevTrack(); break;
            }
        });
    }

    private void Smtc_PlaybackPositionChangeRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            double targetSecs = Math.Clamp(args.RequestedPlaybackPosition.TotalSeconds, 0, Math.Max(1, _durationSecs));
            SeekCurrent(targetSecs);
            SeekSlider.Value = targetSecs;
            CurrentTimeText.Text = FormatTime(targetSecs);
            CompactProgressBar.Value = _durationSecs > 0 ? (targetSecs / _durationSecs) * 100.0 : 0;
            UpdateSmtcTimeline(targetSecs, _durationSecs, force: true);
        });
    }

    private void UpdateSmtcMetadata(TrackDto track)
    {
        var artistLinks = GetArtistLinks(track);
        string artistDisplay = artistLinks.Count > 0
            ? string.Join(", ", artistLinks.Select(a => a.Name))
            : (track.Artist ?? string.Empty);
        string primaryArtist = artistLinks.Count > 0 ? artistLinks[0].Name : artistDisplay;

        _trayIcon?.UpdateTooltip(track.Title, artistDisplay);
        if (_smtc is null) return;
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.ClearAll();
            updater.Type = MediaPlaybackType.Music;
            updater.AppMediaId = track.VideoId ?? string.Empty;
            updater.MusicProperties.Title = track.Title ?? string.Empty;
            updater.MusicProperties.Artist = artistDisplay;
            updater.MusicProperties.AlbumArtist = primaryArtist;
            updater.MusicProperties.AlbumTitle = track.Album ?? string.Empty;
            var thumbUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            if (Uri.TryCreate(thumbUrl, UriKind.Absolute, out var uri))
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
            updater.Update();

            if (track.DurationSecs > 0.5)
                UpdateSmtcTimeline(SeekSlider.Value, track.DurationSecs, force: true);
        }
        catch { }
    }

    private void UpdateSmtcTimeline(double positionSecs, double durationSecs, bool force = false)
    {
        if (_smtc is null || durationSecs <= 0.5) return;
        var now = DateTime.UtcNow;
        if (!force && (now - _lastSmtcTimelineAt).TotalSeconds < 2.0) return;
        _lastSmtcTimelineAt = now;
        try
        {
            double clampedPos = Math.Clamp(positionSecs, 0, durationSecs);
            var timeline = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = TimeSpan.FromSeconds(clampedPos),
                MaxSeekTime = TimeSpan.FromSeconds(durationSecs),
                EndTime = TimeSpan.FromSeconds(durationSecs)
            };
            _smtc.UpdateTimelineProperties(timeline);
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
            UpdateSmtcTimeline(SeekSlider.Value, _durationSecs, force: true);
        }
        catch { }
    }

    // ==================== ZERO-FREEZE PUSH UPDATES + 10 HZ LOCAL INTERPOLATION ====================
    private void OnPremiumStateReceived(PremiumAudioStateDto st)
    {
        if (st.Status == "__diag__")
        {
            AudioQualityHelper.LogDiagnostic($"PremiumAudioFormats [{st.VideoId}] {st.Afmt}");
            return;
        }

        if (!_usePremiumWebAudio || _currentTrack is null) return;
        // STRICT TRACK SYNC: Ignore any event that doesn't match the exact song currently on screen!
        if (string.IsNullOrEmpty(st.VideoId) || st.VideoId != _currentTrack.VideoId) return;

        var qualityLabel = AudioQualityHelper.ParseAudioFormatLabel(st.Afmt);
        if (!string.IsNullOrEmpty(st.Afmt) && st.Afmt != _lastLoggedAfmt)
        {
            _lastLoggedAfmt = st.Afmt;
            AudioQualityHelper.LogDiagnostic($"Active Premium stream [{st.VideoId}] afmt='{st.Afmt}' => '{qualityLabel}'");
        }

        var mappedStatus = st.Ended ? "paused" : st.Status;
        if (mappedStatus == "playing") _premiumEverPlayed = true;
        if (mappedStatus != _playbackStatus)
        {
            _playbackStatus = mappedStatus;
            AudioQualityHelper.LogDiagnostic($"Premium status [{st.VideoId}] => {mappedStatus} (pos={st.Pos:0.0}/{st.Dur:0.0}s, afmt='{st.Afmt}')");
            UpdateTransportUi(mappedStatus, qualityLabel, null);
            UpdateSmtcStatus(_playbackStatus);
        }
        else if (!string.IsNullOrEmpty(qualityLabel))
        {
            _currentQualityLabel = qualityLabel;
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

        double effectivePos = st.Pos;
        if (_premiumResumeTargetSecs > 0.5)
        {
            bool landed = Math.Abs(st.Pos - _premiumResumeTargetSecs) <= 3.0;
            bool timedOut = (DateTime.UtcNow - _premiumResumeStartedAtUtc).TotalSeconds > 6.0;
            if (landed || timedOut)
            {
                _premiumResumeTargetSecs = 0;
            }
            else
            {
                // Hold the restored position until the player's seek actually lands (prevents a 0:00 flash!)
                effectivePos = _premiumResumeTargetSecs;
            }
        }

        _premiumLastPos = effectivePos;
        _premiumLastTick = Stopwatch.GetTimestamp();

        if (!_isDraggingSeek && (mappedStatus == "playing" || mappedStatus == "paused"))
        {
            var clamped = Math.Clamp(effectivePos, 0, Math.Max(1, _durationSecs));
            SeekSlider.Value = clamped;
            CurrentTimeText.Text = FormatTime(effectivePos);
            CompactProgressBar.Value = _durationSecs > 0 ? (clamped / _durationSecs) * 100.0 : 0;
            UpdateSmtcTimeline(clamped, _durationSecs);
        }

        if (_syncedLines.Count > 0 && !_isDraggingSeek)
            UpdateActiveLyricLine(effectivePos);

        if (st.Ended && !_premiumEndedHandled)
        {
            _premiumEndedHandled = true;
            HandleTrackEnded();
        }
    }

    private void PollTimer_Tick(object? sender, object e)
    {
        // Periodically persist playback position every 5 seconds while playing so even sudden crashes/restarts resume accurately!
        if (_currentTrack is not null && _playbackStatus == "playing" && (DateTime.UtcNow - _lastStateSaveAt).TotalSeconds >= 5.0)
        {
            SavePlaybackSession();
        }

        // 1. Premium push mode: ZERO WebView2 IPC calls! Just interpolate smoothly between 4 Hz push updates.
        if (_usePremiumWebAudio)
        {
            if (_playbackStatus == "playing" && !_isDraggingSeek && _premiumLastTick > 0)
            {
                double elapsed = (Stopwatch.GetTimestamp() - _premiumLastTick) / (double)Stopwatch.Frequency;
                double interpPos = Math.Clamp(_premiumLastPos + Math.Clamp(elapsed, 0, 1.0), 0, Math.Max(1, _durationSecs));
                SeekSlider.Value = interpPos;
                CurrentTimeText.Text = FormatTime(interpPos);
                CompactProgressBar.Value = _durationSecs > 0 ? (interpPos / _durationSecs) * 100.0 : 0;
                if (_syncedLines.Count > 0)
                    UpdateActiveLyricLine(interpPos);
            }
            return;
        }

        // 2. Native Rust WASAPI mode: do NOTHING when stopped/idle (0 FFI overhead!)
        if (_currentTrack is null && _playbackStatus == "stopped") return;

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
            var clamped = Math.Clamp(snap.PositionSecs, 0, Math.Max(1, _durationSecs));
            SeekSlider.Value = clamped;
            CurrentTimeText.Text = FormatTime(snap.PositionSecs);
            CompactProgressBar.Value = _durationSecs > 0 ? (clamped / _durationSecs) * 100.0 : 0;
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

        CompactLoadingRing.IsActive = loading;
        CompactLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        CompactPlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        CompactPlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";

        if (!string.IsNullOrEmpty(qualityLabel))
        {
            _currentQualityLabel = qualityLabel;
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

        UpdateRenderedTrackRowsNowPlaying();
    }

    // ==================== CLEAN ACCOUNT UI & AUTOMATIC GOOGLE SIGN-IN ====================
    private void UpdateAccountUi()
    {
        if (_account.SignedIn)
        {
            AccountLabel.Text = _account.AccountName;
            AccountAvatar.DisplayName = _account.AccountName;
            if (!string.IsNullOrEmpty(_account.AvatarUrl) && Uri.TryCreate(_account.AvatarUrl, UriKind.Absolute, out var uri))
                AccountAvatar.ProfilePicture = MemoryHelper.CreateBoundedBitmap(uri, 32);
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
            var signOutItem = new MenuFlyoutItem
            {
                Text = L10n.Get("sign_out"),
                Icon = new FontIcon { Glyph = "\uF3B1" }
            };
            signOutItem.Click += async (_, _) =>
            {
                try
                {
                    await ClearPremiumWebAudioSessionAsync();
                    ClearVolatilePreload();
                    CoreBridge.SignOut();
                    _account = new AccountInfoDto(false, "", "", null, false);
                    _homeCache = null;
                    _libraryCache = null;
                    UpdateAccountUi();
                    ReloadActivePage();
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"SignOut error: {ex.Message}");
                }
            };

            flyout.Items.Add(infoItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(refreshItem);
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
        if (_signInWindow is not null)
        {
            try { _signInWindow.Activate(); return; }
            catch { _signInWindow = null; }
        }

        var signInWin = new SignInWindow();
        _signInWindow = signInWin;
        signInWin.Closed += (_, _) =>
        {
            if (_signInWindow == signInWin) _signInWindow = null;
        };
        signInWin.CookiesCaptured += async cookieHeader =>
        {
            try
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
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"CookiesCaptured error: {ex.Message}");
            }
        };
        signInWin.Activate();
    }

    // ==================== INSTANT LIVE SEARCH ====================
    private sealed class SearchSuggestItem
    {
        public TrackDto Track { get; }
        public string Title => Track.Title;
        public string KindSubtitle => Track.SuggestSubtitle;
        public string DurationText => Track.IsSong ? Track.DurationText : string.Empty;
        public string ThumbnailUrl => Track.ThumbnailUrl;
        public CornerRadius ThumbnailCornerRadius => Track.IsArtist ? new CornerRadius(24) : new CornerRadius(6);
        public Visibility PlayOverlayVisibility => Track.IsSong ? Visibility.Visible : Visibility.Collapsed;

        public SearchSuggestItem(TrackDto track) => Track = track;
        public override string ToString() => Track.Title;
    }

    private bool _searchBoxStyled;
    private bool _suggestContextMenuOpen;
    private bool _popupLightDismissSaved;
    private bool _savedPopupLightDismissValue = true;
    private long _contextMenuGen;
    private MenuFlyout? _activeContextFlyout;
    private FrameworkElement? _activeContextHighlightTarget;
    private Brush? _activeContextSavedBrush;
    private Microsoft.UI.Xaml.Controls.Primitives.Popup? _searchSuggestionsPopup;
    private ListView? _searchSuggestionsList;

    private static T? FindVisualDescendant<T>(DependencyObject root, string? name = null) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (name is null || (child is FrameworkElement fe && fe.Name == name)))
                return match;
            var nested = FindVisualDescendant<T>(child, name);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var cur = start;
        while (cur is not null)
        {
            if (cur is T match) return match;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static Brush? GetElementBackground(FrameworkElement el) => el switch
    {
        Panel p => p.Background,
        Border b => b.Background,
        Control c => c.Background,
        _ => null
    };

    private static void SetElementBackground(FrameworkElement el, Brush? brush)
    {
        switch (el)
        {
            case Panel p: p.Background = brush; break;
            case Border b: b.Background = brush; break;
            case Control c: c.Background = brush; break;
        }
    }

    private void ClearContextHighlight()
    {
        if (_activeContextHighlightTarget is not null)
        {
            try { SetElementBackground(_activeContextHighlightTarget, _activeContextSavedBrush); } catch { }
            _activeContextHighlightTarget = null;
            _activeContextSavedBrush = null;
        }
    }

    private void ApplyContextHighlight(FrameworkElement? target)
    {
        ClearContextHighlight();
        if (target is null) return;
        try
        {
            _activeContextHighlightTarget = target;
            _activeContextSavedBrush = GetElementBackground(target);
            if (Application.Current.Resources.TryGetValue("SubtleFillColorSecondaryBrush", out var hoverObj)
                && hoverObj is Brush hoverBrush)
            {
                SetElementBackground(target, hoverBrush);
            }
        }
        catch { }
    }

    private void RestoreSearchPopupLightDismiss()
    {
        if (_searchSuggestionsPopup is not null && _popupLightDismissSaved)
        {
            try { _searchSuggestionsPopup.IsLightDismissEnabled = _savedPopupLightDismissValue; } catch { }
            _popupLightDismissSaved = false;
        }
    }

    private void StyleSearchSuggestionsPopup()
    {
        try
        {
            bool isLight = RootGrid.ActualTheme == ElementTheme.Light;
            var acrylic = new AcrylicBrush
            {
                TintColor = isLight
                    ? ColorHelper.FromArgb(255, 248, 248, 252)
                    : ColorHelper.FromArgb(255, 22, 22, 28),
                TintOpacity = isLight ? 0.42 : 0.28,
                TintLuminosityOpacity = isLight ? 0.66 : 0.48,
                FallbackColor = isLight
                    ? ColorHelper.FromArgb(236, 248, 248, 252)
                    : ColorHelper.FromArgb(228, 22, 22, 28)
            };

            if (_searchSuggestionsPopup is not null)
            {
                // Constrain popup inside the root visual tree so WinUI 3 AcrylicBrush performs real
                // live in-app Gaussian blur over the window content (just like Microsoft Store!).
                _searchSuggestionsPopup.ShouldConstrainToRootBounds = true;
            }

            Border? container = null;
            if (_searchSuggestionsPopup?.Child is DependencyObject popupRoot)
            {
                container = FindVisualDescendant<Border>(popupRoot, "SuggestionsContainer")
                    ?? (popupRoot as Border);
            }
            container ??= FindVisualDescendant<Border>(SearchBox, "SuggestionsContainer");
            if (container is null && Content?.XamlRoot is not null)
            {
                foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot))
                {
                    if (popup.Child is DependencyObject pChild)
                    {
                        var found = FindVisualDescendant<Border>(pChild, "SuggestionsContainer");
                        if (found is not null)
                        {
                            container = found;
                            break;
                        }
                    }
                }
            }

            if (container is not null)
            {
                container.Background = acrylic;
                container.CornerRadius = new CornerRadius(12);
                container.BorderBrush = new SolidColorBrush(isLight
                    ? ColorHelper.FromArgb(36, 0, 0, 0)
                    : ColorHelper.FromArgb(52, 255, 255, 255));
                container.BorderThickness = new Thickness(1);
                container.Padding = new Thickness(6);
                container.Translation = new System.Numerics.Vector3(0, 0, 32);
                container.Shadow ??= new ThemeShadow();
            }

            if (_searchSuggestionsList is not null)
            {
                _searchSuggestionsList.Background = new SolidColorBrush(Colors.Transparent);
            }
        }
        catch { }
    }

    private void SearchBox_Loaded(object sender, RoutedEventArgs e)
    {
        if (_searchBoxStyled) return;
        _searchBoxStyled = true;

        try
        {
            // Match the app's rounded-square Fluent style on the inner SearchBox TextBox
            var textBox = FindVisualDescendant<TextBox>(SearchBox);
            if (textBox is not null)
            {
                textBox.CornerRadius = new CornerRadius(8);
                textBox.Padding = new Thickness(12, 6, 8, 6);
                textBox.VerticalContentAlignment = VerticalAlignment.Center;
            }

            var popup = FindVisualDescendant<Microsoft.UI.Xaml.Controls.Primitives.Popup>(SearchBox, "SuggestionsPopup");
            _searchSuggestionsPopup = popup;
            if (popup is not null)
            {
                popup.ShouldConstrainToRootBounds = true;

                popup.Closed += (_, _) =>
                {
                    // Clean up any lingering context highlight when the search dropdown closes
                    if (!_suggestContextMenuOpen)
                        ClearContextHighlight();
                };

                popup.Opened += (_, _) =>
                {
                    try
                    {
                        if (popup.Child is DependencyObject pChild)
                        {
                            var list = FindVisualDescendant<ListView>(pChild, "SuggestionsList")
                                ?? FindVisualDescendant<ListView>(pChild);
                            _searchSuggestionsList = list;
                            if (list is not null && list.Tag is not string)
                            {
                                list.Tag = "right_click_guarded";
                                list.AllowFocusOnInteraction = false;
                                list.Background = new SolidColorBrush(Colors.Transparent);
                                list.ContainerContentChanging += (_, cArgs) =>
                                {
                                    if (cArgs.ItemContainer is ListViewItem lvi)
                                    {
                                        lvi.AllowFocusOnInteraction = false;
                                        lvi.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                                        lvi.CornerRadius = new CornerRadius(8);
                                        lvi.Margin = new Thickness(0, 1, 0, 1);
                                        lvi.Padding = new Thickness(2, 0, 2, 0);
                                        lvi.MinHeight = 64;
                                    }
                                };
                                // Catch right-clicks on ListViewItem padding outside the inner DataTemplate Grid
                                list.RightTapped += (_, rt) =>
                                {
                                    if (rt.Handled) return;
                                    var lvi = FindVisualAncestor<ListViewItem>(rt.OriginalSource as DependencyObject);
                                    TrackDto? foundTrack = (lvi?.Content as SearchSuggestItem)?.Track
                                        ?? lvi?.Content as TrackDto;
                                    if (foundTrack is not null)
                                    {
                                        rt.Handled = true;
                                        var anchor = Content as UIElement ?? (UIElement)SearchBox;
                                        var rowGrid = lvi is not null ? FindVisualDescendant<Grid>(lvi) : null;
                                        ShowSuggestTrackContextMenu(foundTrack, rt.GetPosition(anchor), (FrameworkElement?)rowGrid ?? lvi);
                                    }
                                };
                            }
                        }
                    }
                    catch { }

                    StyleSearchSuggestionsPopup();
                };
            }

            RootGrid.ActualThemeChanged += (_, _) => StyleSearchSuggestionsPopup();
            StyleSearchSuggestionsPopup();
        }
        catch { }
    }

    private MenuFlyout BuildSuggestContextFlyout(TrackDto track)
    {
        if (track.IsArtist)
        {
            var flyout = new MenuFlyout();
            var openArtist = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_go_to_artist"),
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            openArtist.Click += (_, _) =>
            {
                SearchBox.IsSuggestionListOpen = false;
                _ = OpenArtistAsync(track.BrowseId, track.Title);
            };
            flyout.Items.Add(openArtist);
            return flyout;
        }

        if (!track.IsSong && !string.IsNullOrEmpty(track.BrowseId))
        {
            var flyout = new MenuFlyout();
            var openCol = new MenuFlyoutItem
            {
                Text = track.IsAlbum ? L10n.Get("ctx_go_to_album") : L10n.Get("ctx_open_playlist"),
                Icon = new FontIcon { Glyph = track.IsAlbum ? "\uE93C" : "\uE8F1" }
            };
            openCol.Click += (_, _) =>
            {
                SearchBox.IsSuggestionListOpen = false;
                _ = OpenCollectionAsync(track.BrowseId, track.Title);
            };
            flyout.Items.Add(openCol);
            return flyout;
        }

        return BuildTrackContextFlyout(track, editablePlaylistId: null, isFromSuggestPopup: true);
    }

    private void ShowSuggestTrackContextMenu(TrackDto track, Windows.Foundation.Point posOnAnchor, FrameworkElement? rowElement)
    {
        long gen = ++_contextMenuGen;

        // If a context menu is already open, close it cleanly first and open the new one on the next UI tick.
        // This eliminates WinUI 3 light-dismiss deadlocks/freezes when right-clicking rapidly!
        if (_activeContextFlyout is not null)
        {
            try { _activeContextFlyout.Hide(); } catch { }
            _activeContextFlyout = null;
            ClearContextHighlight();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (gen != _contextMenuGen) return;
                OpenSuggestContextMenuCore(track, posOnAnchor, rowElement, gen);
            });
            return;
        }

        OpenSuggestContextMenuCore(track, posOnAnchor, rowElement, gen);
    }

    private void OpenSuggestContextMenuCore(TrackDto track, Windows.Foundation.Point posOnAnchor, FrameworkElement? rowElement, long gen)
    {
        try
        {
            if (gen != _contextMenuGen) return;
            _suggestContextMenuOpen = true;

            if (_searchSuggestionsPopup is not null && !_popupLightDismissSaved)
            {
                _savedPopupLightDismissValue = _searchSuggestionsPopup.IsLightDismissEnabled;
                _popupLightDismissSaved = true;
                _searchSuggestionsPopup.IsLightDismissEnabled = false;
            }

            // Keep the right-clicked row visually highlighted while the context menu is open!
            ApplyContextHighlight(rowElement);

            var flyout = BuildSuggestContextFlyout(track);
            if (_searchSuggestionsList is not null)
                flyout.OverlayInputPassThroughElement = _searchSuggestionsList;

            _activeContextFlyout = flyout;
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeContextFlyout, flyout))
                    _activeContextFlyout = null;

                // Only clear highlight and restore popup light-dismiss if no newer context menu replaced this one
                if (gen == _contextMenuGen)
                {
                    _suggestContextMenuOpen = false;
                    ClearContextHighlight();
                    RestoreSearchPopupLightDismiss();
                }
            };

            // Transient ShowMode keeps keyboard focus on SearchBox so AutoSuggestBox never collapses
            // its acrylic suggestions popup while the right-click menu is open!
            var anchor = Content as FrameworkElement ?? (FrameworkElement)SearchBox;
            flyout.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Position = posOnAnchor,
                ShowMode = Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowMode.Transient
            });
        }
        catch
        {
            if (gen == _contextMenuGen)
            {
                _suggestContextMenuOpen = false;
                _activeContextFlyout = null;
                ClearContextHighlight();
                RestoreSearchPopupLightDismiss();
            }
        }
    }

    private void ShowManagedContextMenu(MenuFlyout flyout, FrameworkElement host, Windows.Foundation.Point? position = null)
    {
        long gen = ++_contextMenuGen;

        if (_activeContextFlyout is not null)
        {
            try { _activeContextFlyout.Hide(); } catch { }
            _activeContextFlyout = null;
            ClearContextHighlight();

            DispatcherQueue.TryEnqueue(() =>
            {
                if (gen != _contextMenuGen) return;
                OpenManagedContextMenuCore(flyout, host, position, gen);
            });
            return;
        }

        OpenManagedContextMenuCore(flyout, host, position, gen);
    }

    private void OpenManagedContextMenuCore(MenuFlyout flyout, FrameworkElement host, Windows.Foundation.Point? position, long gen)
    {
        try
        {
            if (gen != _contextMenuGen) return;
            ApplyContextHighlight(host);
            _activeContextFlyout = flyout;
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeContextFlyout, flyout))
                    _activeContextFlyout = null;
                if (gen == _contextMenuGen)
                    ClearContextHighlight();
            };

            if (position.HasValue)
                flyout.ShowAt(host, position.Value);
            else
                flyout.ShowAt(host);
        }
        catch
        {
            if (gen == _contextMenuGen)
            {
                _activeContextFlyout = null;
                ClearContextHighlight();
            }
        }
    }

    private void SuggestItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe) return;
        var track = (fe.Tag as SearchSuggestItem)?.Track ?? fe.Tag as TrackDto;
        if (track is null) return;
        var anchor = Content as UIElement ?? (UIElement)SearchBox;
        ShowSuggestTrackContextMenu(track, e.GetPosition(anchor), fe);
    }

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

        // Reuse already-fetched mixed suggestions if query matches (zero duplicate requests!)
        if (string.Equals(q, _lastSuggestQuery, StringComparison.OrdinalIgnoreCase) && _lastSuggestTracks is not null)
        {
            sender.ItemsSource = _lastSuggestTracks.Count > 0
                ? _lastSuggestTracks.Take(7).Select(t => new SearchSuggestItem(t)).ToList()
                : null;
            return;
        }

        _suggestCts = new CancellationTokenSource();
        var token = _suggestCts.Token;

        try
        {
            await Task.Delay(260, token);
            if (token.IsCancellationRequested) return;

            // Search "all" so Artists, Songs, Albums, and Playlists all appear in live suggestions!
            var (tracks, _) = await CoreBridge.SearchAsync(q, "all");
            if (token.IsCancellationRequested) return;

            _lastSuggestQuery = q;
            _lastSuggestTracks = tracks;
            sender.ItemsSource = (tracks is not null && tracks.Count > 0)
                ? tracks.Take(7).Select(t => new SearchSuggestItem(t)).ToList()
                : null;
        }
        catch (TaskCanceledException) { }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"SearchBox_TextChanged error: {ex.Message}");
        }
    }

    private void SuggestCover_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid g && g.FindName("SuggestPlayOverlay") is UIElement overlay && overlay.Visibility == Visibility.Visible)
        {
            AnimateOpacity(overlay, 1.0, 120);
        }
    }

    private void SuggestCover_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid g && g.FindName("SuggestPlayOverlay") is UIElement overlay && overlay.Visibility == Visibility.Visible)
        {
            AnimateOpacity(overlay, 0.0, 120);
        }
    }

    private void SuggestCover_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var track = (fe.Tag as SearchSuggestItem)?.Track ?? fe.Tag as TrackDto;
        if (track is null || !track.IsSong) return;

        e.Handled = true;
        _suggestCts?.Cancel();
        _suppressNextSuggestSubmit = true;
        SearchBox.IsSuggestionListOpen = false;
        SearchBox.ItemsSource = null;
        _ = PlayTrackAsync(track, resetQueue: true);
    }

    private static void AnimateOpacity(UIElement target, double toOpacity, int durationMs)
    {
        try
        {
            var anim = new DoubleAnimation
            {
                To = toOpacity,
                Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var sb = new Storyboard();
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, "Opacity");
            sb.Children.Add(anim);
            sb.Begin();
        }
        catch
        {
            target.Opacity = toOpacity;
        }
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (_suggestContextMenuOpen) return;
        // WinUI 3 fires SuggestionChosen AND THEN QuerySubmitted on click.
        // Only update the box text here; actual navigation/playback triggers once in QuerySubmitted!
        var track = (args.SelectedItem as SearchSuggestItem)?.Track ?? args.SelectedItem as TrackDto;
        if (track is not null)
        {
            sender.Text = track.Title;
        }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (_suggestContextMenuOpen) return;
        // Cancel any pending live-suggest debounce immediately so submitting never triggers 2 requests!
        _suggestCts?.Cancel();

        if (_suppressNextSuggestSubmit)
        {
            _suppressNextSuggestSubmit = false;
            return;
        }

        var chosen = (args.ChosenSuggestion as SearchSuggestItem)?.Track ?? args.ChosenSuggestion as TrackDto;
        if (chosen is not null)
        {
            sender.ItemsSource = null;
            if (chosen.IsArtist)
                _ = OpenArtistAsync(chosen.BrowseId, chosen.Title);
            else if (!string.IsNullOrEmpty(chosen.BrowseId))
                _ = OpenCollectionAsync(chosen.BrowseId, chosen.Title);
            else
                _ = GoToAlbumAsync(chosen, highlightVideoId: chosen.VideoId);
            return;
        }

        var q = args.QueryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q)) return;
        sender.ItemsSource = null;
        _currentSearchQuery = q;
        _ = ExecuteSearchAsync(q, _currentSearchFilter);
    }

    // ==================== NAVIGATION ====================
    private void ClearMainContent()
    {
        MemoryHelper.ClearPanelAndReleaseImages(MainContentStack);
        MemoryHelper.TrimMemory(aggressive: false);
    }

    private void ResetMainScroll()
    {
        foreach (var row in _renderedTrackRows)
        {
            try { row.EqualizerStoryboard.Stop(); } catch { }
        }
        _renderedTrackRows.Clear();
        _wheelRouter?.ResetTarget(MainContentScroll);
        MainContentScroll.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
    }

    // ==================== NATIVE FLUENT NAVIGATION TRANSITIONS ====================
    private static PageTransitionKind ResolveTabTransition(int oldIndex, int newIndex)
    {
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
            return PageTransitionKind.DrillIn;
        return newIndex > oldIndex ? PageTransitionKind.SlideFromRight : PageTransitionKind.SlideFromLeft;
    }

    private void SetPageHeaderTitle(string title, PageTransitionKind transition)
    {
        bool changed = !string.Equals(PageHeaderTitle.Text, title, StringComparison.Ordinal);
        PageHeaderTitle.Text = title;
        if (!changed || transition == PageTransitionKind.None) return;

        try
        {
            _pageTitleStoryboard?.Stop();
            _pageTitleStoryboard = null;

            double startX = transition switch
            {
                PageTransitionKind.SlideFromRight => 16.0,
                PageTransitionKind.SlideFromLeft => -16.0,
                _ => 0.0
            };
            double startY = transition == PageTransitionKind.DrillIn ? 10.0 : 0.0;

            PageHeaderTitle.Opacity = 0;
            PageTitleTransform.TranslateX = startX;
            PageTitleTransform.TranslateY = startY;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(op, PageHeaderTitle);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            if (Math.Abs(startX) > 0.1)
            {
                var tx = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(tx, PageTitleTransform);
                Storyboard.SetTargetProperty(tx, "TranslateX");
                sb.Children.Add(tx);
            }

            if (Math.Abs(startY) > 0.1)
            {
                var ty = new DoubleAnimation
                {
                    From = startY,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(240)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(ty, PageTitleTransform);
                Storyboard.SetTargetProperty(ty, "TranslateY");
                sb.Children.Add(ty);
            }

            _pageTitleStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void PlayPageContentEntrance(PageTransitionKind transition)
    {
        if (transition == PageTransitionKind.None)
        {
            _pageContentStoryboard?.Stop();
            _pageContentStoryboard = null;
            MainContentAnimatedHost.Opacity = 1;
            MainContentTransform.TranslateX = 0;
            MainContentTransform.TranslateY = 0;
            MainContentTransform.ScaleX = 1;
            MainContentTransform.ScaleY = 1;
            return;
        }

        try
        {
            _pageContentStoryboard?.Stop();
            _pageContentStoryboard = null;

            double startX = transition switch
            {
                PageTransitionKind.SlideFromRight => 34.0,
                PageTransitionKind.SlideFromLeft => -34.0,
                _ => 0.0
            };
            double startY = transition == PageTransitionKind.DrillIn ? 18.0 : 0.0;
            double startScale = transition == PageTransitionKind.DrillIn ? 0.985 : 1.0;

            MainContentAnimatedHost.Opacity = 0;
            MainContentTransform.TranslateX = startX;
            MainContentTransform.TranslateY = startY;
            MainContentTransform.ScaleX = startScale;
            MainContentTransform.ScaleY = startScale;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(op, MainContentAnimatedHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            if (Math.Abs(startX) > 0.1)
            {
                var tx = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(tx, MainContentTransform);
                Storyboard.SetTargetProperty(tx, "TranslateX");
                sb.Children.Add(tx);
            }

            if (Math.Abs(startY) > 0.1)
            {
                var ty = new DoubleAnimation
                {
                    From = startY,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(ty, MainContentTransform);
                Storyboard.SetTargetProperty(ty, "TranslateY");
                sb.Children.Add(ty);
            }

            if (startScale < 0.999)
            {
                var sx = new DoubleAnimation
                {
                    From = startScale,
                    To = 1.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(sx, MainContentTransform);
                Storyboard.SetTargetProperty(sx, "ScaleX");
                sb.Children.Add(sx);

                var sy = new DoubleAnimation
                {
                    From = startScale,
                    To = 1.0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(270)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(sy, MainContentTransform);
                Storyboard.SetTargetProperty(sy, "ScaleY");
                sb.Children.Add(sy);
            }

            _pageContentStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void ShowSubBarAnimated(FluentTabBar bar, CompositeTransform transform)
    {
        bool wasCollapsed = bar.Visibility != Visibility.Visible;
        bar.Visibility = Visibility.Visible;
        bar.RequestIndicatorSnap();
        if (!wasCollapsed) return;

        try
        {
            _subBarStoryboard?.Stop();
            _subBarStoryboard = null;

            bar.Opacity = 0;
            transform.TranslateY = -6;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(op, bar);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation
            {
                From = -6,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = ease
            };
            Storyboard.SetTarget(ty, transform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            _subBarStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private FrameworkElement GetActiveSidebarStage() =>
        PlayerModeBar.SelectedItem == ModeLyricsItem ? LyricsStage
        : PlayerModeBar.SelectedItem == ModeQueueItem ? QueueStage
        : CoverStage;

    private CompositeTransform GetActiveSidebarStageTransform() =>
        PlayerModeBar.SelectedItem == ModeLyricsItem ? LyricsStageTransform
        : PlayerModeBar.SelectedItem == ModeQueueItem ? QueueStageTransform
        : CoverStageTransform;

    private void PlaySidebarStageTransition(FrameworkElement stage, CompositeTransform transform, int direction)
    {
        try
        {
            _sidebarStageStoryboard?.Stop();
            _sidebarStageStoryboard = null;

            double startX = direction == 0 ? 0.0 : (direction > 0 ? 26.0 : -26.0);
            double startY = direction == 0 ? 18.0 : 0.0;

            stage.Opacity = 0;
            transform.TranslateX = startX;
            transform.TranslateY = startY;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(op, stage);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            if (Math.Abs(startX) > 0.1)
            {
                var tx = new DoubleAnimation
                {
                    From = startX,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(tx, transform);
                Storyboard.SetTargetProperty(tx, "TranslateX");
                sb.Children.Add(tx);
            }

            if (Math.Abs(startY) > 0.1)
            {
                var ty = new DoubleAnimation
                {
                    From = startY,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                    EasingFunction = ease
                };
                Storyboard.SetTarget(ty, transform);
                Storyboard.SetTargetProperty(ty, "TranslateY");
                sb.Children.Add(ty);
            }

            _sidebarStageStoryboard = sb;
            sb.Begin();
        }
        catch { }
    }

    private void MainNavBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || args.SelectedItem is null) return;
        var transition = _overrideNextNavTransition ?? ResolveTabTransition(args.OldIndex, args.NewIndex);
        _overrideNextNavTransition = null;
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;

        if (args.SelectedItem == NavHomeItem) _ = LoadHomeAsync(transition);
        else if (args.SelectedItem == NavExploreItem) _ = LoadExploreAsync(transition);
        else if (args.SelectedItem == NavLibraryItem) _ = LoadLibraryAsync(transition);
    }

    private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isCompactMode && _compactShowPlayer)
        {
            _compactShowPlayer = false;
            ApplyResponsiveLayout(_windowWidth);
        }
        OpenSettingsPage(PageTransitionKind.DrillIn);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        BackButton.Visibility = Visibility.Collapsed;
        switch (_previousPage)
        {
            case "explore":
                if (MainNavBar.SelectedItem == NavExploreItem) _ = LoadExploreAsync(PageTransitionKind.SlideFromLeft);
                else { _overrideNextNavTransition = PageTransitionKind.SlideFromLeft; MainNavBar.SelectItem(NavExploreItem, animate: true); }
                break;
            case "library":
                if (MainNavBar.SelectedItem == NavLibraryItem) _ = LoadLibraryAsync(PageTransitionKind.SlideFromLeft);
                else { _overrideNextNavTransition = PageTransitionKind.SlideFromLeft; MainNavBar.SelectItem(NavLibraryItem, animate: true); }
                break;
            case "search" when !string.IsNullOrWhiteSpace(_currentSearchQuery):
                _previousPage = "home";
                _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter, PageTransitionKind.SlideFromLeft);
                break;
            default:
                if (MainNavBar.SelectedItem == NavHomeItem) _ = LoadHomeAsync(PageTransitionKind.SlideFromLeft);
                else { _overrideNextNavTransition = PageTransitionKind.SlideFromLeft; MainNavBar.SelectItem(NavHomeItem, animate: true); }
                break;
        }
    }

    private void SearchFilterBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized) return;
        if (args.SelectedItem?.Tag is string tag)
        {
            _currentSearchFilter = tag;
            if (_activePage == "search" && !string.IsNullOrWhiteSpace(_currentSearchQuery))
                _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter, ResolveTabTransition(args.OldIndex, args.NewIndex));
        }
    }

    private void LibrarySubBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || _activePage != "library" || _libraryCache is null) return;
        RenderLibraryTab(_libraryCache, ResolveTabTransition(args.OldIndex, args.NewIndex));
    }

    private void ReloadActivePage()
    {
        switch (_activePage)
        {
            case "explore": _ = LoadExploreAsync(PageTransitionKind.DrillIn); break;
            case "library": _ = LoadLibraryAsync(PageTransitionKind.DrillIn); break;
            case "search": _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter, PageTransitionKind.DrillIn); break;
            case "settings": OpenSettingsPage(PageTransitionKind.None); break;
            default: _ = LoadHomeAsync(PageTransitionKind.DrillIn); break;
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
    private async Task LoadHomeAsync(PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        long navGen = ++_pageNavigationGen;
        _activePage = "home";
        SetPageHeaderTitle(L10n.Get("home"), transition);
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        ClearMainContent();
        ResetMainScroll();

        if (_homeCache is not null)
        {
            SetLoadingState(false);
            RenderShelves(_homeCache);
            PlayPageContentEntrance(transition);
            return;
        }

        SetLoadingState(true);
        var (shelves, err) = await CoreBridge.GetHomeAsync();
        if (shelves is not null) _homeCache = shelves;
        if (navGen != _pageNavigationGen) return;

        SetLoadingState(false, err);
        if (shelves is not null)
        {
            RenderShelves(shelves);
            PlayPageContentEntrance(transition);
        }
    }

    private async Task LoadExploreAsync(PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        long navGen = ++_pageNavigationGen;
        _activePage = "explore";
        SetPageHeaderTitle(L10n.Get("explore"), transition);
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        ClearMainContent();
        ResetMainScroll();

        if (_exploreCache is not null)
        {
            SetLoadingState(false);
            RenderExplore(_exploreCache);
            PlayPageContentEntrance(transition);
            return;
        }

        SetLoadingState(true);
        var (data, err) = await CoreBridge.GetExploreAsync();
        if (data is not null) _exploreCache = data;
        if (navGen != _pageNavigationGen) return;

        SetLoadingState(false, err);
        if (data is not null)
        {
            RenderExplore(data);
            PlayPageContentEntrance(transition);
        }
    }

    private async Task LoadLibraryAsync(PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        long navGen = ++_pageNavigationGen;
        _activePage = "library";
        SetPageHeaderTitle(L10n.Get("library"), transition);
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        ClearMainContent();
        ResetMainScroll();

        if (!_account.SignedIn)
        {
            SetLoadingState(false);
            LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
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
            PlayPageContentEntrance(transition);
            return;
        }

        ShowSubBarAnimated(LibrarySubBar, LibrarySubBarTransform);

        if (_libraryCache is not null)
        {
            SetLoadingState(false);
            RenderLibraryTab(_libraryCache, transition);
            return;
        }

        SetLoadingState(true);
        var (lib, err) = await CoreBridge.GetLibraryAsync();
        if (lib is not null) _libraryCache = lib;
        if (navGen != _pageNavigationGen) return;

        SetLoadingState(false, err);
        if (lib is not null) RenderLibraryTab(lib, transition);
    }

    private void RebuildLibrarySortUi()
    {
        string GetSortLabel(string mode) => mode switch
        {
            "az" => L10n.Get("sort_az"),
            "za" => L10n.Get("sort_za"),
            "recently_saved" => L10n.Get("sort_recently_saved"),
            _ => L10n.Get("sort_recently_played")
        };

        LibrarySortLabel.Text = GetSortLabel(_librarySortMode);

        var flyout = new MenuFlyout();
        var options = new[]
        {
            ("recently_played", L10n.Get("sort_recently_played")),
            ("az", L10n.Get("sort_az")),
            ("za", L10n.Get("sort_za")),
            ("recently_saved", L10n.Get("sort_recently_saved")),
        };

        foreach (var (key, label) in options)
        {
            var modeKey = key;
            var item = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = "LibrarySortGroup",
                IsChecked = _librarySortMode == modeKey
            };
            item.Click += (_, _) =>
            {
                if (_librarySortMode == modeKey) return;
                _librarySortMode = modeKey;
                LibrarySortLabel.Text = GetSortLabel(_librarySortMode);
                SavePlaybackSession();
                if (_activePage == "library" && _libraryCache is not null)
                    RenderLibraryTab(_libraryCache, PageTransitionKind.None);
            };
            flyout.Items.Add(item);
        }

        LibrarySortButton.Flyout = flyout;
    }

    private static bool IsLikedMusicItem(MediaItemDto item)
    {
        var bid = item.BrowseId?.Trim() ?? string.Empty;
        if (bid.Equals("VLLM", StringComparison.OrdinalIgnoreCase)
            || bid.Equals("LM", StringComparison.OrdinalIgnoreCase)
            || bid.Equals("FEmusic_liked_videos", StringComparison.OrdinalIgnoreCase))
            return true;

        var title = item.Title?.Trim() ?? string.Empty;
        return title.Equals("Liked Music", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Tus me gusta", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Música que me gusta", StringComparison.OrdinalIgnoreCase)
            || title.Equals("Músicas marcadas com Gostei", StringComparison.OrdinalIgnoreCase);
    }

    private List<MediaItemDto> SortLibraryMediaItems(List<MediaItemDto> source, bool moveLikedLast)
    {
        var likedItems = moveLikedLast ? source.Where(IsLikedMusicItem).ToList() : new List<MediaItemDto>();
        var indexed = (moveLikedLast ? source.Where(i => !IsLikedMusicItem(i)) : source)
            .Select((item, idx) => (Item: item, Index: idx))
            .ToList();

        IEnumerable<MediaItemDto> sorted = _librarySortMode switch
        {
            "az" => indexed
                .OrderBy(x => x.Item.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Item),
            "za" => indexed
                .OrderByDescending(x => x.Item.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Item),
            "recently_saved" => indexed.Select(x => x.Item),
            _ => indexed
                .OrderByDescending(x => GetRecentlyPlayedTimestamp(x.Item.BrowseId))
                .ThenBy(x => x.Index)
                .Select(x => x.Item)
        };

        var result = sorted.ToList();
        if (likedItems.Count > 0)
            result.AddRange(likedItems);
        return result;
    }

    private List<TrackDto> SortLibraryTracks(List<TrackDto> source)
    {
        var indexed = source.Select((track, idx) => (Track: track, Index: idx)).ToList();
        return _librarySortMode switch
        {
            "az" => indexed
                .OrderBy(x => x.Track.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Track)
                .ToList(),
            "za" => indexed
                .OrderByDescending(x => x.Track.Title ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(x => x.Index)
                .Select(x => x.Track)
                .ToList(),
            "recently_saved" => indexed.Select(x => x.Track).ToList(),
            _ => indexed
                .OrderByDescending(x => GetRecentlyPlayedTimestamp(x.Track.VideoId))
                .ThenBy(x => x.Index)
                .Select(x => x.Track)
                .ToList()
        };
    }

    private void LibraryNewPlaylistButton_Click(object sender, RoutedEventArgs e) =>
        _ = ShowCreatePlaylistDialogAsync(null);

    private void RenderLibraryTab(LibraryDataDto lib, PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        ClearMainContent();
        ResetMainScroll();

        bool inLibrary = _activePage == "library" && _account.SignedIn;
        bool showNewPlaylistBtn = inLibrary && LibrarySubBar.SelectedItem == LibPlaylistsItem;
        LibraryActionsPanel.Visibility = inLibrary ? Visibility.Visible : Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = showNewPlaylistBtn ? Visibility.Visible : Visibility.Collapsed;

        if (LibrarySubBar.SelectedItem == LibLikedItem)
        {
            if (lib.LikedTracks.Count == 0)
            {
                RenderEmptyMessage(L10n.Get("library_empty"));
                PlayPageContentEntrance(transition);
                return;
            }
            var sortedLiked = SortLibraryTracks(lib.LikedTracks);
            MainContentStack.Children.Add(BuildPlayShuffleToolbar(sortedLiked));
            RenderTrackListSection(null, sortedLiked, queueContext: sortedLiked);
            PlayPageContentEntrance(transition);
            return;
        }

        bool isAlbumsTab = LibrarySubBar.SelectedItem == LibAlbumsItem;
        var rawItems = isAlbumsTab ? lib.Albums : lib.Playlists;

        if (rawItems.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
            PlayPageContentEntrance(transition);
            return;
        }

        var items = SortLibraryMediaItems(rawItems, moveLikedLast: !isAlbumsTab);

        // Crisp, evenly aligned card grid matching BuildMediaCard geometry
        var cards = items.Select(i => (UIElement)BuildMediaCard(i, cardWidth: 168)).ToList();
        var repeater = new ItemsRepeater
        {
            ItemsSource = cards,
            Margin = new Thickness(0, 4, 0, 0),
            Layout = new UniformGridLayout
            {
                MinItemWidth = 168,
                MinItemHeight = 236,
                MinRowSpacing = 16,
                MinColumnSpacing = 16,
                ItemsStretch = UniformGridLayoutItemsStretch.None
            }
        };
        MainContentStack.Children.Add(repeater);
        PlayPageContentEntrance(transition);
    }

    private static string NormalizePlaylistKey(string playlistId) =>
        playlistId.StartsWith("VL", StringComparison.OrdinalIgnoreCase) ? playlistId[2..] : playlistId;

    private void RecordRemovedPlaylistTrack(string playlistId, TrackDto track)
    {
        string pid = NormalizePlaylistKey(playlistId);
        if (!_recentlyRemovedFromPlaylist.TryGetValue(pid, out var list))
        {
            list = new List<(string, DateTime)>();
            _recentlyRemovedFromPlaylist[pid] = list;
        }
        var exp = DateTime.UtcNow.AddSeconds(30);
        if (!string.IsNullOrEmpty(track.SetVideoId))
            list.Add(($"svid:{track.SetVideoId}", exp));
        else if (!string.IsNullOrEmpty(track.VideoId))
            list.Add(($"vid:{track.VideoId}", exp));
    }

    private void ClearRemovedPlaylistTrack(string playlistId, string videoId)
    {
        string pid = NormalizePlaylistKey(playlistId);
        if (_recentlyRemovedFromPlaylist.TryGetValue(pid, out var list))
        {
            list.RemoveAll(e => e.Key == $"vid:{videoId}");
        }
    }

    private CollectionDetailDto FilterRecentlyRemoved(CollectionDetailDto detail)
    {
        string pid = NormalizePlaylistKey(detail.PlaylistId);
        if (!_recentlyRemovedFromPlaylist.TryGetValue(pid, out var list) || list.Count == 0)
            return detail;

        var now = DateTime.UtcNow;
        list.RemoveAll(e => e.ExpiresAt <= now);
        if (list.Count == 0)
            return detail;

        var removedSetIds = new HashSet<string>(StringComparer.Ordinal);
        var removedVideoIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _) in list)
        {
            if (key.StartsWith("svid:", StringComparison.Ordinal))
                removedSetIds.Add(key[5..]);
            else if (key.StartsWith("vid:", StringComparison.Ordinal))
                removedVideoIds.Add(key[4..]);
        }

        var filteredTracks = detail.Tracks
            .Where(t =>
                (string.IsNullOrEmpty(t.SetVideoId) || !removedSetIds.Contains(t.SetVideoId))
                && !removedVideoIds.Contains(t.VideoId))
            .ToList();

        return filteredTracks.Count == detail.Tracks.Count
            ? detail
            : detail with { Tracks = filteredTracks };
    }

    private async Task OpenCollectionAsync(string browseId, string fallbackTitle, string? highlightVideoId = null)
    {
        long navGen = ++_pageNavigationGen;
        if (_activePage is "home" or "explore" or "library" or "search")
            _previousPage = _activePage;

        _activePage = "collection";
        _activeCollectionBrowseId = browseId;
        _activeCollection = null;
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        SetPageHeaderTitle(fallbackTitle, PageTransitionKind.DrillIn);
        ClearMainContent();
        ResetMainScroll();

        SetLoadingState(true);
        var (detail, err) = await CoreBridge.GetCollectionAsync(browseId);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (detail is null) return;
        var filtered = FilterRecentlyRemoved(detail);
        _activeCollection = filtered;
        RenderCollectionDetail(filtered, PageTransitionKind.DrillIn, highlightVideoId);
    }

    private void RenderCollectionDetail(CollectionDetailDto detail, PageTransitionKind transition, string? highlightVideoId = null)
    {
        ClearMainContent();
        PageHeaderTitle.Text = detail.Title;

        bool compactHero = _windowWidth < 1060;
        double coverDim = compactHero ? 104.0 : 160.0;
        var heroGrid = new Grid { ColumnSpacing = compactHero ? 14 : 20 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(coverDim) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var cover = new Border
        {
            Width = coverDim,
            Height = coverDim,
            CornerRadius = new CornerRadius(10),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        if (Uri.TryCreate(detail.ThumbnailUrl, UriKind.Absolute, out var uri))
            cover.Child = new Image { Source = MemoryHelper.CreateBoundedBitmap(uri, 180), Stretch = Stretch.UniformToFill };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
        infoStack.Children.Add(new TextBlock
        {
            Text = detail.Title,
            Style = (Style)Application.Current.Resources[compactHero ? "SubtitleTextBlockStyle" : "TitleTextBlockStyle"],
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
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            TextWrapping = TextWrapping.Wrap
        });

        var actionsBar = BuildPlayShuffleToolbar(detail.Tracks, compact: compactHero);
        infoStack.Children.Add(actionsBar);
        if (detail.IsEditable)
        {
            var editBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var editBtn = new Button
            {
                Padding = new Thickness(12, 7, 12, 7),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE70F", FontSize = 13 },
                        new TextBlock { Text = L10n.Get("edit_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            editBtn.Click += (_, _) => _ = ShowEditPlaylistDialogAsync(detail);

            var delBtn = new Button
            {
                Padding = new Thickness(12, 7, 12, 7),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE74D", FontSize = 13 },
                        new TextBlock { Text = L10n.Get("delete_playlist"), VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            delBtn.Click += (_, _) => _ = ShowDeletePlaylistDialogAsync(detail);

            editBar.Children.Add(editBtn);
            editBar.Children.Add(delBtn);
            infoStack.Children.Add(editBar);
        }

        Grid.SetColumn(cover, 0);
        Grid.SetColumn(infoStack, 1);
        heroGrid.Children.Add(cover);
        heroGrid.Children.Add(infoStack);

        MainContentStack.Children.Add(heroGrid);

        if (detail.Tracks.Count > 0)
            RenderTrackListSection(
                null,
                detail.Tracks,
                queueContext: detail.Tracks,
                editablePlaylistId: detail.IsEditable ? detail.PlaylistId : null,
                highlightVideoId: highlightVideoId);
        else
            RenderEmptyMessage(L10n.Get("library_empty"));

        PlayPageContentEntrance(transition);
    }

    private async Task OpenArtistAsync(string? artistBrowseId, string artistName)
    {
        long navGen = ++_pageNavigationGen;
        if (_activePage is "home" or "explore" or "library" or "search")
            _previousPage = _activePage;

        _activePage = "artist";
        _activeCollectionBrowseId = null;
        _activeCollection = null;
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        string displayName = string.IsNullOrWhiteSpace(artistName) ? L10n.Get("ctx_go_to_artist") : artistName;
        SetPageHeaderTitle(displayName, PageTransitionKind.DrillIn);
        ClearMainContent();
        ResetMainScroll();

        SetLoadingState(true);
        var (artist, err) = await CoreBridge.GetArtistAsync(artistBrowseId, artistName);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (artist is null)
        {
            RenderEmptyMessage(err ?? L10n.Get("artist_not_found"));
            PlayPageContentEntrance(PageTransitionKind.DrillIn);
            return;
        }

        PageHeaderTitle.Text = artist.Name;

        bool compactHero = _windowWidth < 1060;
        double avatarDim = compactHero ? 96.0 : 148.0;
        var heroGrid = new Grid { ColumnSpacing = compactHero ? 14 : 20 };
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(avatarDim) });
        heroGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // True circular Ellipse + ImageBrush (UniformToFill) guarantees a mathematically perfect circle with ZERO side clipping!
        var avatar = new Grid
        {
            Width = avatarDim,
            Height = avatarDim,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var baseCircle = new Ellipse
        {
            Width = avatarDim,
            Height = avatarDim,
            Fill = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
            Stroke = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            StrokeThickness = 1
        };
        avatar.Children.Add(baseCircle);

        if (Uri.TryCreate(artist.ThumbnailUrl, UriKind.Absolute, out var uri))
        {
            var photoCircle = new Ellipse
            {
                Width = avatarDim,
                Height = avatarDim,
                Stroke = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                StrokeThickness = 1,
                Fill = new ImageBrush
                {
                    ImageSource = MemoryHelper.CreateBoundedBitmap(uri, 180),
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center
                }
            };
            avatar.Children.Add(photoCircle);
        }
        else
        {
            avatar.Children.Add(new FontIcon
            {
                Glyph = "\uE77B",
                FontSize = 44,
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 6 };
        infoStack.Children.Add(new TextBlock
        {
            Text = artist.Name,
            Style = (Style)Application.Current.Resources[compactHero ? "SubtitleTextBlockStyle" : "TitleTextBlockStyle"],
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        if (!string.IsNullOrWhiteSpace(artist.Subscribers))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = artist.Subscribers,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
        }
        if (!string.IsNullOrWhiteSpace(artist.Description))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = artist.Description,
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                MaxLines = 3,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }
        if (artist.TopSongs.Count > 0)
        {
            infoStack.Children.Add(BuildPlayShuffleToolbar(artist.TopSongs, compact: compactHero));
        }

        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(infoStack, 1);
        heroGrid.Children.Add(avatar);
        heroGrid.Children.Add(infoStack);
        MainContentStack.Children.Add(heroGrid);

        if (artist.TopSongs.Count > 0)
        {
            RenderTrackListSection(L10n.Get("artist_top_songs"), artist.TopSongs, queueContext: artist.TopSongs);
        }

        if (artist.Shelves.Count > 0)
        {
            RenderShelves(artist.Shelves);
        }
        else if (artist.TopSongs.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
        }

        PlayPageContentEntrance(PageTransitionKind.DrillIn);
    }

    private async Task GoToAlbumAsync(TrackDto track, string? highlightVideoId = null)
    {
        try
        {
            if (!string.IsNullOrEmpty(track.AlbumBrowseId))
            {
                await OpenCollectionAsync(
                    track.AlbumBrowseId,
                    string.IsNullOrWhiteSpace(track.Album) ? track.Title : track.Album,
                    highlightVideoId);
                return;
            }

            SetLoadingState(true);
            var (albumId, err) = await CoreBridge.ResolveAlbumBrowseIdAsync(
                track.VideoId, track.Title, track.Artist, track.Album);
            SetLoadingState(false);

            if (!string.IsNullOrEmpty(albumId))
            {
                await OpenCollectionAsync(
                    albumId,
                    string.IsNullOrWhiteSpace(track.Album) ? track.Title : track.Album,
                    highlightVideoId);
            }
            else
            {
                ShowErrorToast(err ?? L10n.Get("album_not_found"));
            }
        }
        catch (Exception ex)
        {
            SetLoadingState(false);
            AudioQualityHelper.LogDiagnostic($"GoToAlbum error: {ex.Message}");
            ShowErrorToast(L10n.Get("album_not_found"));
        }
    }

    private async Task StartSongRadioAsync(TrackDto track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.VideoId)) return;
        // Clear duplicate-play guard so starting radio on the currently playing track replaces the queue immediately
        _lastPlayedVideoId = null;
        ShowToast($"{L10n.Get("radio_started")}: {track.Title}");
        await PlayTrackAsync(track, resetQueue: true);
    }

    private StackPanel BuildPlayShuffleToolbar(List<TrackDto> tracks, bool compact = false)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = compact ? 6 : 10, Margin = new Thickness(0, 4, 0, 0) };
        var pad = compact ? new Thickness(10, 6, 10, 6) : new Thickness(16, 8, 16, 8);

        var shuffleBtn = new Button
        {
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
            Padding = pad,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = compact ? 6 : 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE8B1", FontSize = 13 },
                    new TextBlock { Text = compact ? L10n.Get("shuffle") : L10n.Get("shuffle_play"), VerticalAlignment = VerticalAlignment.Center }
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
            Padding = pad,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = compact ? 6 : 8,
                Children =
                {
                    new FontIcon { Glyph = "\uE768", FontSize = 13 },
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

    private async Task ExecuteSearchAsync(string query, string filter, PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        string searchKey = $"{filter}::{query.Trim().ToLowerInvariant()}";
        var now = DateTime.UtcNow;
        // Guard against duplicate WinUI QuerySubmitted / filter triggers within 800ms
        if (_activePage == "search" && searchKey == _activeSearchKey && (now - _activeSearchAt).TotalMilliseconds < 800)
            return;
        _activeSearchKey = searchKey;
        _activeSearchAt = now;

        long navGen = ++_pageNavigationGen;
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "search";
        MainNavBar.SelectedItem = null;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        ShowSubBarAnimated(SearchFilterBar, SearchFilterTransform);
        SetPageHeaderTitle($"{L10n.Get("results_for")} \"{query}\"", transition);
        ClearMainContent();
        ResetMainScroll();

        // Zero-duplicate optimization: reuse live-suggest results or recent identical search cache!
        if (filter == "all"
            && string.Equals(query.Trim(), _lastSuggestQuery, StringComparison.OrdinalIgnoreCase)
            && _lastSuggestTracks is not null)
        {
            SetLoadingState(false);
            if (_lastSuggestTracks.Count == 0) RenderEmptyMessage(L10n.Get("no_results"));
            else RenderTrackListSection(null, _lastSuggestTracks, isSearchResults: true);
            PlayPageContentEntrance(transition);
            return;
        }
        if (searchKey == _cachedSearchKey && _cachedSearchTracks is not null && (now - _cachedSearchAt).TotalSeconds < 60)
        {
            SetLoadingState(false);
            if (_cachedSearchTracks.Count == 0) RenderEmptyMessage(L10n.Get("no_results"));
            else RenderTrackListSection(null, _cachedSearchTracks, isSearchResults: true);
            PlayPageContentEntrance(transition);
            return;
        }

        SetLoadingState(true);
        var (tracks, err) = await CoreBridge.SearchAsync(query, filter);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (tracks is not null)
        {
            _cachedSearchKey = searchKey;
            _cachedSearchTracks = tracks;
            _cachedSearchAt = DateTime.UtcNow;
            if (tracks.Count == 0) RenderEmptyMessage(L10n.Get("no_results"));
            else RenderTrackListSection(null, tracks, isSearchResults: true);
            PlayPageContentEntrance(transition);
        }
    }

    private async Task OpenMoodAsync(MoodChipDto mood)
    {
        long navGen = ++_pageNavigationGen;
        _previousPage = "explore";
        _activePage = "collection";
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        SetPageHeaderTitle(mood.Title, PageTransitionKind.DrillIn);
        ClearMainContent();
        ResetMainScroll();

        SetLoadingState(true);
        var (shelves, err) = !string.IsNullOrEmpty(mood.BrowseId)
            ? await CoreBridge.BrowseAsync(mood.BrowseId, mood.Params)
            : (null, null);
        if (navGen != _pageNavigationGen) return;

        if (shelves is not null && shelves.Count > 0)
        {
            SetLoadingState(false);
            RenderShelves(shelves);
            PlayPageContentEntrance(PageTransitionKind.DrillIn);
            return;
        }

        var (tracks, searchErr) = await CoreBridge.SearchAsync($"{mood.Title} music", "songs");
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, searchErr ?? err);
        if (tracks is not null)
        {
            RenderTrackListSection(mood.Title, tracks);
            PlayPageContentEntrance(PageTransitionKind.DrillIn);
        }
    }

    // ==================== NATIVE WINDOWS 11 SETTINGS PAGE ====================
    private void OpenSettingsPage(PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        _pageNavigationGen++;
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "settings";
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        LibraryActionsPanel.Visibility = Visibility.Collapsed;
        LibraryNewPlaylistButton.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        SetPageHeaderTitle(L10n.Get("settings"), transition);
        ClearMainContent();
        SetLoadingState(false);
        ResetMainScroll();

        bool compactSettings = _isCompactMode || _windowWidth < 760;

        // 1. Language Card (all 20 top Microsoft Store / YouTube Music languages)
        var langCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 280,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) langCombo.Width = 220;
        var currentLang = L10n.NormalizeLanguage(_settings.Language);
        int selectedLangIdx = 0;
        for (int i = 0; i < L10n.SupportedLanguages.Count; i++)
        {
            var opt = L10n.SupportedLanguages[i];
            langCombo.Items.Add(new ComboBoxItem { Content = opt.NativeName, Tag = opt.Code });
            if (opt.Code == currentLang) selectedLangIdx = i;
        }
        langCombo.SelectedIndex = selectedLangIdx;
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
                DispatcherQueue.TryEnqueue(() => OpenSettingsPage(PageTransitionKind.None));
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE774",
            L10n.Get("settings_language"),
            L10n.Get("settings_language_desc"),
            langCombo,
            compactSettings));

        // 2. Audio Quality Card
        var qualityCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 320,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) qualityCombo.Width = 260;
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
            qualityCombo,
            compactSettings));

        // 3. Close to Windows System Tray Card
        var trayToggle = new ToggleSwitch
        {
            IsOn = _settings.CloseToTray,
            OnContent = L10n.Get("toggle_on"),
            OffContent = L10n.Get("toggle_off"),
            MinWidth = 0,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        trayToggle.Toggled += (_, _) =>
        {
            if (trayToggle.IsOn != _settings.CloseToTray)
            {
                _settings = CoreBridge.SaveSettings(_settings with { CloseToTray = trayToggle.IsOn });
            }
        };
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE91C",
            L10n.Get("settings_close_to_tray"),
            L10n.Get("settings_close_to_tray_desc"),
            trayToggle,
            compactSettings));

        // 4. Account Card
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
                try
                {
                    await ClearPremiumWebAudioSessionAsync();
                    ClearVolatilePreload();
                    CoreBridge.SignOut();
                    _account = new AccountInfoDto(false, "", "", null, false);
                    _homeCache = null;
                    _libraryCache = null;
                    UpdateAccountUi();
                    OpenSettingsPage(PageTransitionKind.None);
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"Settings SignOut error: {ex.Message}");
                }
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
            accountControl,
            compactSettings));

        // ==================== ABOUT, LEGAL & OPEN SOURCE (MICROSOFT STORE READY) ====================
        MainContentStack.Children.Add(new TextBlock
        {
            Text = L10n.Get("about_section"),
            Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
            Margin = new Thickness(0, 12, 0, 0)
        });

        // 5. About Melos + GitHub & Support Card
        var appVersion = typeof(MainWindow).Assembly.GetName().Version;
        var versionText = appVersion is not null ? $"v{appVersion.Major}.{appVersion.Minor}.{appVersion.Build}" : "v0.2.0";

        var githubActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Left : HorizontalAlignment.Right
        };
        var githubBtn = new Button
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    new FontIcon { Glyph = "\uE8A7", FontSize = 13 },
                    new TextBlock { Text = L10n.Get("open_github"), VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        githubBtn.Click += (_, _) => OpenExternalUrl("https://github.com/mauneven/melos");

        var supportBtn = new Button
        {
            Content = L10n.Get("report_issue")
        };
        supportBtn.Click += (_, _) => OpenExternalUrl("https://github.com/mauneven/melos/issues");

        githubActions.Children.Add(githubBtn);
        githubActions.Children.Add(supportBtn);

        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE946",
            $"Melos {versionText}",
            $"{L10n.Get("about_tagline")}\n{L10n.Get("about_disclaimer")}",
            githubActions,
            stacked: compactSettings || _windowWidth < 980));

        // 6. Terms of Service Card
        var termsBtn = new Button { Content = L10n.Get("view_on_github") };
        termsBtn.Click += (_, _) => _ = ShowLegalDialogAsync(
            L10n.Get("terms_of_service"),
            $"{L10n.Get("about_tagline")}\n\n{L10n.Get("about_disclaimer")}\n\n{L10n.Get("terms_desc")}",
            "https://github.com/mauneven/melos/blob/main/TERMS.md");
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE8A5",
            L10n.Get("terms_of_service"),
            L10n.Get("terms_desc"),
            termsBtn,
            compactSettings));

        // 7. Privacy Policy Card
        var privacyBtn = new Button { Content = L10n.Get("view_on_github") };
        privacyBtn.Click += (_, _) => _ = ShowLegalDialogAsync(
            L10n.Get("privacy_policy"),
            $"{L10n.Get("privacy_desc")}\n\n{L10n.Get("about_disclaimer")}",
            "https://github.com/mauneven/melos/blob/main/PRIVACY.md");
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE72E",
            L10n.Get("privacy_policy"),
            L10n.Get("privacy_desc"),
            privacyBtn,
            compactSettings));

        // 8. Open-Source Licenses & Third-Party Notices Card
        var noticesBtn = new Button { Content = L10n.Get("view_on_github") };
        noticesBtn.Click += (_, _) => _ = ShowLegalDialogAsync(
            L10n.Get("open_source_notices"),
            $"{L10n.Get("open_source_desc")}\n\n• Microsoft Windows App SDK / WinUI 3 (MIT)\n• Microsoft WebView2 Runtime\n• Rust Core: Symphonia (MPL-2.0), CPAL (Apache-2.0), Tokio, Reqwest, Serde (MIT/Apache-2.0)\n• LRCLIB (Synced Lyrics)",
            "https://github.com/mauneven/melos/blob/main/THIRD_PARTY_NOTICES.md");
        MainContentStack.Children.Add(BuildSettingsCard(
            "\uE943",
            L10n.Get("open_source_notices"),
            L10n.Get("open_source_desc"),
            noticesBtn,
            compactSettings));

        PlayPageContentEntrance(transition);
    }

    private static void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"OpenExternalUrl error ({url}): {ex.Message}");
        }
    }

    private async Task ShowLegalDialogAsync(string title, string body, string githubUrl)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var stack = new StackPanel { Spacing = 10, MaxWidth = 420 };
            stack.Children.Add(new TextBlock
            {
                Text = body,
                TextWrapping = TextWrapping.Wrap,
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"]
            });
            stack.Children.Add(new TextBlock
            {
                Text = githubUrl,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });

            var dialog = new ContentDialog
            {
                Title = title,
                Content = new ScrollViewer
                {
                    Content = stack,
                    MaxHeight = 320,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                },
                PrimaryButtonText = L10n.Get("view_on_github"),
                CloseButtonText = L10n.Get("close"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };

            var res = await dialog.ShowAsync();
            if (res == ContentDialogResult.Primary)
                OpenExternalUrl(githubUrl);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowLegalDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private Border BuildSettingsCard(string glyph, string title, string description, FrameworkElement control, bool stacked = false)
    {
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

        UIElement body;
        if (stacked)
        {
            var headerGrid = new Grid { ColumnSpacing = 12 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(texts, 1);
            headerGrid.Children.Add(icon);
            headerGrid.Children.Add(texts);

            control.HorizontalAlignment = HorizontalAlignment.Left;
            var outer = new StackPanel { Spacing = 10 };
            outer.Children.Add(headerGrid);
            outer.Children.Add(control);
            body = outer;
        }
        else
        {
            var grid = new Grid { ColumnSpacing = 16 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            control.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(texts, 1);
            Grid.SetColumn(control, 2);
            grid.Children.Add(icon);
            grid.Children.Add(texts);
            grid.Children.Add(control);
            body = grid;
        }

        return new Border
        {
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14),
            Child = body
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
            var cardButtons = new List<Button>(itemsList.Count);
            foreach (var item in itemsList)
            {
                var card = BuildMediaCard(item, cardWidth: cardW);
                cardButtons.Add(card);
                rowPanel.Children.Add(card);
            }

            // Clipped carousel with LEFT arrow on the left edge & RIGHT arrow on the right edge!
            var clipViewport = new Grid { Clip = new RectangleGeometry() };
            clipViewport.Children.Add(rowPanel);

            var leftBtn = BuildCarouselNavButton("\uE76B", HorizontalAlignment.Left, new Thickness(4, 0, 0, 0));
            var rightBtn = BuildCarouselNavButton("\uE76C", HorizontalAlignment.Right, new Thickness(0, 0, 4, 0));

            double currentOffset = 0;

            void SyncCardHitTesting(double vw)
            {
                for (int i = 0; i < cardButtons.Count; i++)
                {
                    double left = i * (cardW + gap) - currentOffset;
                    double right = left + cardW;
                    // Disable hit-testing on cards shifted outside the visible viewport so they NEVER overlap the left sidebar!
                    cardButtons[i].IsHitTestVisible = right > 4 && left < vw - 4;
                }
            }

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
                SyncCardHitTesting(vw);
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

                SyncCardHitTesting(vw);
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
                Source = MemoryHelper.CreateBoundedBitmap(uri, 172),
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
            btn.RightTapped += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(item.ToTrack(), null);
                ShowManagedContextMenu(flyout, btn, args.GetPosition(btn));
                args.Handled = true;
            };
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

    private static Button BuildCarouselNavButton(string glyph, HorizontalAlignment align, Thickness margin)
    {
        var darkRest = new AcrylicBrush
        {
            TintColor = ColorHelper.FromArgb(255, 28, 28, 30),
            TintOpacity = 0.84,
            TintLuminosityOpacity = 0.86,
            FallbackColor = ColorHelper.FromArgb(232, 28, 28, 30)
        };
        var darkHover = new AcrylicBrush
        {
            TintColor = ColorHelper.FromArgb(255, 42, 42, 46),
            TintOpacity = 0.90,
            TintLuminosityOpacity = 0.90,
            FallbackColor = ColorHelper.FromArgb(242, 42, 42, 46)
        };
        var darkPressed = new AcrylicBrush
        {
            TintColor = ColorHelper.FromArgb(255, 20, 20, 22),
            TintOpacity = 0.94,
            TintLuminosityOpacity = 0.92,
            FallbackColor = ColorHelper.FromArgb(246, 20, 20, 22)
        };
        var whiteFg = new SolidColorBrush(Colors.White);
        var borderRest = new SolidColorBrush(ColorHelper.FromArgb(56, 255, 255, 255));
        var borderHover = new SolidColorBrush(ColorHelper.FromArgb(92, 255, 255, 255));

        var btn = new Button
        {
            Width = 38,
            Height = 38,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(19),
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin,
            Background = darkRest,
            Foreground = whiteFg,
            BorderBrush = borderRest,
            BorderThickness = new Thickness(1),
            IsTabStop = false,
            Visibility = Visibility.Collapsed,
            Content = new FontIcon { Glyph = glyph, FontSize = 14, Foreground = whiteFg }
        };

        // Keep dark acrylic solid across Rest / PointerOver / Pressed (never turns transparent on hover!)
        btn.Resources["ButtonBackground"] = darkRest;
        btn.Resources["ButtonBackgroundPointerOver"] = darkHover;
        btn.Resources["ButtonBackgroundPressed"] = darkPressed;
        btn.Resources["ButtonForeground"] = whiteFg;
        btn.Resources["ButtonForegroundPointerOver"] = whiteFg;
        btn.Resources["ButtonForegroundPressed"] = whiteFg;
        btn.Resources["ButtonBorderBrush"] = borderRest;
        btn.Resources["ButtonBorderBrushPointerOver"] = borderHover;
        btn.Resources["ButtonBorderBrushPressed"] = borderRest;

        return btn;
    }

    private void RenderTrackListSection(
        string? heading,
        List<TrackDto> tracks,
        List<TrackDto>? queueContext = null,
        string? editablePlaylistId = null,
        bool isSearchResults = false,
        string? highlightVideoId = null)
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
        FrameworkElement? highlightedElement = null;

        for (int i = 0; i < tracks.Count; i++)
        {
            var idx = i;
            var track = tracks[i];
            bool isPlayableSong = string.IsNullOrEmpty(track.BrowseId);
            bool isHighlighted = !string.IsNullOrEmpty(highlightVideoId) && track.VideoId == highlightVideoId;

            Action? coverPlayAction = (isSearchResults && isPlayableSong)
                ? () => _ = PlayTrackAsync(track, resetQueue: true)
                : null;

            Action rowAction = () =>
            {
                if (track.IsArtist && !string.IsNullOrEmpty(track.BrowseId))
                    _ = OpenArtistAsync(track.BrowseId, track.Title);
                else if (!string.IsNullOrEmpty(track.BrowseId))
                    _ = OpenCollectionAsync(track.BrowseId, track.Title);
                else if (isSearchResults)
                    _ = GoToAlbumAsync(track, highlightVideoId: track.VideoId);
                else if (queueContext is not null)
                    PlayListAsQueue(queueContext, idx);
                else
                    _ = PlayTrackAsync(track, resetQueue: true);
            };

            var row = BuildTrackRow(track, rowAction, editablePlaylistId, coverPlayAction, isHighlighted, showKindLabel: isSearchResults);
            if (isHighlighted && highlightedElement is null)
                highlightedElement = row;
            listPanel.Children.Add(row);
        }
        MainContentStack.Children.Add(listPanel);

        if (highlightedElement is not null)
        {
            var target = highlightedElement;
            DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    target.StartBringIntoView(new BringIntoViewOptions
                    {
                        AnimationDesired = true,
                        VerticalAlignmentRatio = 0.35
                    });
                    await Task.Delay(180);
                    if (target.Tag is Action playGlint)
                        playGlint();
                }
                catch { }
            });
        }
    }

    private static void SetHandCursor(UIElement element)
    {
        try
        {
            var prop = typeof(UIElement).GetProperty("ProtectedCursor",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            prop?.SetValue(element, InputSystemCursor.Create(InputSystemCursorShape.Hand));
        }
        catch { }
    }

    /// Reusable interactive Artist/Album link: secondary at rest -> primary + underline on hover -> navigates on click!
    private TextBlock BuildInteractiveMetaLink(string text, Action onClick, Style? style = null)
    {
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var primaryBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

        var tb = new TextBlock
        {
            Text = text,
            Style = style ?? (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = secondaryBrush,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        SetHandCursor(tb);

        tb.PointerEntered += (_, _) =>
        {
            tb.Foreground = primaryBrush;
            tb.TextDecorations = TextDecorations.Underline;
        };
        tb.PointerExited += (_, _) =>
        {
            tb.Foreground = secondaryBrush;
            tb.TextDecorations = TextDecorations.None;
        };
        tb.PointerPressed += (_, e) =>
        {
            _lastMetaLinkClickAt = DateTime.UtcNow;
            e.Handled = true;
        };
        tb.PointerReleased += (_, e) =>
        {
            _lastMetaLinkClickAt = DateTime.UtcNow;
            e.Handled = true;
        };
        tb.Tapped += (_, e) =>
        {
            _lastMetaLinkClickAt = DateTime.UtcNow;
            e.Handled = true;
            onClick();
        };
        return tb;
    }

    private static (Grid Host, Storyboard Storyboard) BuildNowPlayingEqualizer()
    {
        var accent = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        var host = new Grid
        {
            Width = 15,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        (double From, double To, int Ms, int DelayMs)[] specs =
        [
            (0.25, 1.00, 420, 0),
            (0.35, 0.95, 500, 140),
            (0.20, 0.88, 380, 70)
        ];

        foreach (var (from, to, ms, delayMs) in specs)
        {
            var scale = new ScaleTransform { ScaleY = 0.45 };
            var bar = new Border
            {
                Width = 3,
                Height = 13,
                CornerRadius = new CornerRadius(1.5),
                Background = accent,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 1.0),
                RenderTransform = scale
            };
            panel.Children.Add(bar);

            var anim = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                BeginTime = TimeSpan.FromMilliseconds(delayMs),
                AutoReverse = true,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Storyboard.SetTarget(anim, scale);
            Storyboard.SetTargetProperty(anim, "ScaleY");
            sb.Children.Add(anim);
        }

        host.Children.Add(panel);
        return (host, sb);
    }

    private void UpdateRenderedTrackRowsNowPlaying()
    {
        if (_renderedTrackRows.Count == 0) return;

        string? activeVid = _currentTrack?.VideoId;
        bool isPlaying = _playbackStatus == "playing";
        var primaryBrush = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];
        var accentTextBrush = (Brush)Application.Current.Resources["AccentTextFillColorPrimaryBrush"];

        foreach (var row in _renderedTrackRows)
        {
            bool isCurrent = !string.IsNullOrEmpty(activeVid) && row.VideoId == activeVid;
            row.TitleText.Foreground = isCurrent ? accentTextBrush : primaryBrush;
            row.EqualizerHost.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
            try
            {
                if (isCurrent && isPlaying)
                    row.EqualizerStoryboard.Begin();
                else
                    row.EqualizerStoryboard.Stop();
            }
            catch { }
        }
    }

    private void PlayTrackGlintAnimation(Border glintOverlay, Border glintBar, TranslateTransform sweepTransform)
    {
        try
        {
            void StartSweep()
            {
                double cardWidth = glintOverlay.ActualWidth;
                double cardHeight = glintOverlay.ActualHeight;
                if (cardWidth < 40)
                    cardWidth = Math.Max(MainContentBorder.ActualWidth - 56, 860);
                if (cardHeight < 20)
                    cardHeight = 72;

                double barWidth = glintBar.Width > 0 ? glintBar.Width : 240;
                glintOverlay.Clip = new RectangleGeometry
                {
                    Rect = new Windows.Foundation.Rect(0, 0, cardWidth, cardHeight)
                };

                double startX = -barWidth;
                double endX = cardWidth + 48;

                glintOverlay.Visibility = Visibility.Visible;
                glintOverlay.Opacity = 0;
                sweepTransform.X = startX;

                var sb = new Storyboard();

                var op = new DoubleAnimationUsingKeyFrames();
                op.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(0), Value = 0.0 });
                op.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromMilliseconds(180),
                    Value = 1.0,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
                op.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(820), Value = 0.92 });
                op.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromMilliseconds(1180),
                    Value = 0.0,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                });
                Storyboard.SetTarget(op, glintOverlay);
                Storyboard.SetTargetProperty(op, "Opacity");
                sb.Children.Add(op);

                var sweep = new DoubleAnimation
                {
                    From = startX,
                    To = endX,
                    Duration = new Duration(TimeSpan.FromMilliseconds(1150)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                };
                Storyboard.SetTarget(sweep, sweepTransform);
                Storyboard.SetTargetProperty(sweep, "X");
                sb.Children.Add(sweep);

                sb.Completed += (_, _) =>
                {
                    glintOverlay.Opacity = 0;
                    glintOverlay.Visibility = Visibility.Collapsed;
                };
                sb.Begin();
            }

            // Ensure layout has measured the card's actual full width before starting the sweep
            if (glintOverlay.ActualWidth < 40)
            {
                glintOverlay.Visibility = Visibility.Visible;
                glintOverlay.Opacity = 0;
                glintOverlay.UpdateLayout();
                DispatcherQueue.TryEnqueue(StartSweep);
            }
            else
            {
                StartSweep();
            }
        }
        catch { }
    }

    private FrameworkElement BuildTrackRow(
        TrackDto track,
        Action onClick,
        string? editablePlaylistId = null,
        Action? onCoverPlayClick = null,
        bool isHighlighted = false,
        bool showKindLabel = false)
    {
        var grid = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var thumbContainer = new Grid
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(track.IsArtist ? 23 : 6),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };
        if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
        {
            thumbContainer.Children.Add(new Image
            {
                Source = MemoryHelper.CreateBoundedBitmap(uri, 56),
                Stretch = Stretch.UniformToFill
            });
        }

        if (onCoverPlayClick is not null)
        {
            // Clean floating Play icon pill on hover (whisper-light backdrop so cover art stays vivid & unobstructed!)
            var hoverOverlay = new Grid
            {
                Opacity = 0,
                Background = new SolidColorBrush(ColorHelper.FromArgb(26, 0, 0, 0)),
                Children =
                {
                    new Border
                    {
                        Width = 28,
                        Height = 28,
                        CornerRadius = new CornerRadius(14),
                        Background = new SolidColorBrush(ColorHelper.FromArgb(148, 0, 0, 0)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new FontIcon
                        {
                            Glyph = "\uE768",
                            FontSize = 12,
                            Margin = new Thickness(1, 0, 0, 0),
                            Foreground = new SolidColorBrush(Colors.White),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            thumbContainer.Children.Add(hoverOverlay);
            SetHandCursor(thumbContainer);
            ToolTipService.SetToolTip(thumbContainer, L10n.Get("ctx_play_now"));

            thumbContainer.PointerEntered += (_, _) => AnimateOpacity(hoverOverlay, 1.0, 120);
            thumbContainer.PointerExited += (_, _) => AnimateOpacity(hoverOverlay, 0.0, 120);
            thumbContainer.PointerPressed += (_, e) => e.Handled = true;
            thumbContainer.Tapped += (_, e) =>
            {
                e.Handled = true;
                onCoverPlayClick();
            };
        }

        bool isPlayableSong = string.IsNullOrEmpty(track.BrowseId);
        bool isCurrent = isPlayableSong && _currentTrack is not null && track.VideoId == _currentTrack.VideoId;

        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var titleBlock = new TextBlock
        {
            Text = track.Title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources[isCurrent
                ? "AccentTextFillColorPrimaryBrush"
                : "TextFillColorPrimaryBrush"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleRow.Children.Add(titleBlock);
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

        // Interactive multi-artist • album metadata row (every individual artist & album is clickable!)
        var metaPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        var artistLinks = GetArtistLinks(track);
        bool hasArtists = artistLinks.Count > 0;
        bool hasAlbum = !string.IsNullOrWhiteSpace(track.Album);

        if (showKindLabel)
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = track.KindLabel,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (hasArtists || (hasAlbum && isPlayableSong))
            {
                metaPanel.Children.Add(new TextBlock
                {
                    Text = " · ",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }

        for (int a = 0; a < artistLinks.Count; a++)
        {
            if (a > 0)
            {
                metaPanel.Children.Add(new TextBlock
                {
                    Text = ", ",
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            var (aName, aBid) = artistLinks[a];
            if (isPlayableSong)
            {
                metaPanel.Children.Add(BuildInteractiveMetaLink(
                    aName,
                    () => _ = OpenArtistAsync(aBid, aName)));
            }
            else
            {
                metaPanel.Children.Add(new TextBlock
                {
                    Text = aName,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    MaxLines = 1,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
        }
        if (hasArtists && hasAlbum && isPlayableSong)
        {
            metaPanel.Children.Add(new TextBlock
            {
                Text = " • ",
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (hasAlbum && isPlayableSong)
        {
            metaPanel.Children.Add(BuildInteractiveMetaLink(
                track.Album!,
                () => _ = GoToAlbumAsync(track)));
        }
        textStack.Children.Add(metaPanel);

        FrameworkElement rightElement;
        if (!isPlayableSong)
        {
            rightElement = new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        else
        {
            var (eqHost, eqSb) = BuildNowPlayingEqualizer();
            eqHost.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
            if (isCurrent && _playbackStatus == "playing")
            {
                try { eqSb.Begin(); } catch { }
            }
            _renderedTrackRows.Add(new RenderedTrackRowVisual(track.VideoId, titleBlock, eqHost, eqSb));

            var rightStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 10,
                VerticalAlignment = VerticalAlignment.Center
            };
            rightStack.Children.Add(eqHost);
            rightStack.Children.Add(new TextBlock
            {
                Text = track.DurationText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            });
            rightElement = rightStack;
        }

        Grid.SetColumn(thumbContainer, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(rightElement, 2);
        grid.Children.Add(thumbContainer);
        grid.Children.Add(textStack);
        grid.Children.Add(rightElement);

        // Wrap content + optional 1-second smooth glint sheen overlay (ZERO permanent border!)
        var outerGrid = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch };
        outerGrid.Children.Add(grid);

        Action? triggerGlint = null;
        if (isHighlighted)
        {
            var sweepTransform = new TranslateTransform { X = -220 };
            var sheenBrush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0.2),
                EndPoint = new Windows.Foundation.Point(1, 0.8),
                GradientStops =
                {
                    new GradientStop { Color = ColorHelper.FromArgb(0, 255, 255, 255), Offset = 0.0 },
                    new GradientStop { Color = ColorHelper.FromArgb(62, 232, 162, 240), Offset = 0.45 },
                    new GradientStop { Color = ColorHelper.FromArgb(95, 255, 255, 255), Offset = 0.52 },
                    new GradientStop { Color = ColorHelper.FromArgb(52, 232, 162, 240), Offset = 0.60 },
                    new GradientStop { Color = ColorHelper.FromArgb(0, 255, 255, 255), Offset = 1.0 }
                }
            };
            var glintBar = new Border
            {
                Width = 240,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                Background = sheenBrush,
                RenderTransform = sweepTransform,
                IsHitTestVisible = false
            };
            var glintOverlay = new Border
            {
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(-10, -8, -14, -8),
                Background = new SolidColorBrush(ColorHelper.FromArgb(26, 232, 162, 240)),
                Opacity = 0,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = glintBar
            };
            outerGrid.Children.Add(glintOverlay);
            triggerGlint = () => PlayTrackGlintAnimation(glintOverlay, glintBar, sweepTransform);
        }

        // Two-action search song row: Border wrapper so cover-art tap plays song while row tap opens album
        if (onCoverPlayClick is not null)
        {
            var restBg = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
            var hoverBg = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
            var pressBg = (Brush)Application.Current.Resources["SubtleFillColorTertiaryBrush"];

            var rowCard = new Border
            {
                Child = outerGrid,
                Tag = triggerGlint,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 14, 8),
                CornerRadius = new CornerRadius(6),
                Background = restBg,
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1)
            };

            rowCard.PointerEntered += (_, _) => rowCard.Background = hoverBg;
            rowCard.PointerExited += (_, _) => rowCard.Background = restBg;
            rowCard.PointerPressed += (_, _) => rowCard.Background = pressBg;
            rowCard.PointerReleased += (_, _) => rowCard.Background = hoverBg;
            rowCard.Tapped += (_, e) =>
            {
                if (!e.Handled) onClick();
            };

            if (isPlayableSong)
            {
                rowCard.ContextRequested += (s, args) =>
                {
                    var flyout = BuildTrackContextFlyout(track, editablePlaylistId);
                    Windows.Foundation.Point? pt = args.TryGetPosition(rowCard, out var p) ? p : null;
                    ShowManagedContextMenu(flyout, rowCard, pt);
                    args.Handled = true;
                };
            }
            return rowCard;
        }

        var rowBtn = new Button
        {
            Content = outerGrid,
            Tag = triggerGlint,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10, 8, 14, 8),
            CornerRadius = new CornerRadius(6),
            IsTabStop = false,
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        if (isPlayableSong)
        {
            rowBtn.ContextRequested += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(track, editablePlaylistId);
                Windows.Foundation.Point? pt = args.TryGetPosition(rowBtn, out var p) ? p : null;
                ShowManagedContextMenu(flyout, rowBtn, pt);
                args.Handled = true;
            };
        }
        rowBtn.Click += (_, _) =>
        {
            if ((DateTime.UtcNow - _lastMetaLinkClickAt).TotalMilliseconds < 250) return;
            onClick();
        };
        return rowBtn;
    }

    /// Returns all individual collaborating artists for a track (with exact browse IDs when available).
    private static List<(string Name, string? BrowseId)> GetArtistLinks(TrackDto track)
    {
        var result = new List<(string Name, string? BrowseId)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (track.Artists is not null && track.Artists.Count > 0)
        {
            foreach (var a in track.Artists)
            {
                var name = a.Name?.Trim();
                if (string.IsNullOrWhiteSpace(name)
                    || name.Equals("Artist", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Artista", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (seen.Add(name))
                    result.Add((name, a.BrowseId));
            }
            if (result.Count > 0)
                return result;
        }

        var raw = track.Artist?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw)
            || raw.Equals("Artist", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("Artista", StringComparison.OrdinalIgnoreCase))
            return result;

        // Smart fallback split for multi-artist strings (e.g. "Artist A, Artist B & Artist C")
        var parts = System.Text.RegularExpressions.Regex.Split(
            raw,
            @"\s*(?:,|&|\bfeat\.?\b|\bft\.?\b|\bcon\b)\s*",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i].Trim();
            if (string.IsNullOrWhiteSpace(part)) continue;
            if (seen.Add(part))
                result.Add((part, i == 0 ? track.ArtistBrowseId : null));
        }
        return result;
    }

    /// Populates the left player sidebar artist row with individual clickable artist links.
    private void PopulateTrackArtistsPanel(TrackDto? track)
    {
        TrackArtistsPanel.Children.Clear();
        if (track is null)
        {
            TrackArtistsPanel.Children.Add(new TextBlock
            {
                Text = L10n.Get("select_song"),
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            return;
        }

        var artists = GetArtistLinks(track);
        if (artists.Count == 0)
        {
            TrackArtistsPanel.Children.Add(new TextBlock
            {
                Text = track.Artist ?? "",
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            return;
        }

        var bodyStyle = (Style)Application.Current.Resources["BodyTextBlockStyle"];
        var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

        for (int i = 0; i < artists.Count; i++)
        {
            if (i > 0)
            {
                TrackArtistsPanel.Children.Add(new TextBlock
                {
                    Text = ", ",
                    Style = bodyStyle,
                    Foreground = secondaryBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            var (name, bid) = artists[i];
            TrackArtistsPanel.Children.Add(BuildInteractiveMetaLink(
                name,
                () =>
                {
                    if (_isCompactMode && _compactShowPlayer)
                    {
                        _compactShowPlayer = false;
                        ApplyResponsiveLayout(_windowWidth);
                    }
                    _ = OpenArtistAsync(bid, name);
                },
                style: bodyStyle));
        }
    }

    // ==================== PLAYER COVER CLICK -> 2-COLUMN SONG DETAILS MODAL ====================
    private void CoverBorder_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        AnimateCoverHoverScale(1.02);
    }

    private void CoverBorder_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        AnimateCoverHoverScale(1.0);
    }

    private void AnimateCoverHoverScale(double toScale)
    {
        try
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = new Duration(TimeSpan.FromMilliseconds(160));
            var sb = new Storyboard();

            var sx = new DoubleAnimation { To = toScale, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sx, CoverTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            sb.Children.Add(sx);

            var sy = new DoubleAnimation { To = toScale, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sy, CoverTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sy);

            sb.Begin();
        }
        catch { }
    }

    private void CoverBorder_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (_currentTrack is null) return;
        _ = ShowTrackInfoDialogAsync(_currentTrack);
    }

    private async Task ShowTrackInfoDialogAsync(TrackDto track)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = L10n.Get("track_info_title"),
                CloseButtonText = L10n.Get("close"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };
            dialog.Resources["ContentDialogMaxWidth"] = 660.0;

            bool compactDialog = _windowWidth < 700;
            double artSize = compactDialog ? 168.0 : 220.0;

            var artBorder = new Border
            {
                Width = artSize,
                Height = artSize,
                CornerRadius = new CornerRadius(12),
                VerticalAlignment = VerticalAlignment.Top,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1)
            };
            var artUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            if (Uri.TryCreate(artUrl, UriKind.Absolute, out var artUri))
            {
                artBorder.Child = new Image { Source = MemoryHelper.CreateBoundedBitmap(artUri, 240), Stretch = Stretch.UniformToFill };
            }
            else
            {
                artBorder.Child = new FontIcon
                {
                    Glyph = "\uEC4F",
                    FontSize = 56,
                    Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            var detailsStack = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center };

            // Title + Explicit pill
            var titleStack = new StackPanel { Spacing = 4 };
            titleStack.Children.Add(new TextBlock
            {
                Text = track.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3
            });
            if (track.IsExplicit)
            {
                titleStack.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"],
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2),
                    Child = new TextBlock
                    {
                        Text = L10n.Get("explicit_label"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                    }
                });
            }
            detailsStack.Children.Add(titleStack);

            Grid BuildInfoRowWithContent(string glyph, string label, UIElement valueElement)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0),
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                };
                var textCol = new StackPanel { Spacing = 2 };
                textCol.Children.Add(new TextBlock
                {
                    Text = label,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"]
                });
                textCol.Children.Add(valueElement);

                Grid.SetColumn(icon, 0);
                Grid.SetColumn(textCol, 1);
                row.Children.Add(icon);
                row.Children.Add(textCol);
                return row;
            }

            var bodyStyle = (Style)Application.Current.Resources["BodyTextBlockStyle"];
            var secondaryBrush = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];

            // Individual clickable Artist links (supports 1, 2, 3+ collaborating artists with clean line wrapping)
            var modalArtists = GetArtistLinks(track);
            if (modalArtists.Count > 0)
            {
                var artistsWrap = new FlowWrapPanel { CenterLines = false, LineSpacing = 3 };
                for (int i = 0; i < modalArtists.Count; i++)
                {
                    if (i > 0)
                    {
                        artistsWrap.Children.Add(new TextBlock
                        {
                            Text = ", ",
                            Style = bodyStyle,
                            Foreground = secondaryBrush,
                            VerticalAlignment = VerticalAlignment.Center
                        });
                    }
                    var (aName, aBid) = modalArtists[i];
                    artistsWrap.Children.Add(BuildInteractiveMetaLink(
                        aName,
                        () =>
                        {
                            dialog.Hide();
                            _ = OpenArtistAsync(aBid, aName);
                        },
                        style: bodyStyle));
                }
                detailsStack.Children.Add(BuildInfoRowWithContent("\uE77B", L10n.Get("info_artist"), artistsWrap));
            }

            // Clickable Album row (resolves album title & ID automatically if not attached to the track yet!)
            var albumValueHost = new Grid();
            if (!string.IsNullOrWhiteSpace(track.Album))
            {
                var albumLink = BuildInteractiveMetaLink(
                    track.Album,
                    () =>
                    {
                        dialog.Hide();
                        _ = GoToAlbumAsync(track);
                    },
                    style: bodyStyle);
                albumLink.TextWrapping = TextWrapping.Wrap;
                albumLink.MaxLines = 2;
                albumValueHost.Children.Add(albumLink);
            }
            else
            {
                var loadingAlbumText = new TextBlock
                {
                    Text = "…",
                    Style = bodyStyle,
                    Foreground = secondaryBrush
                };
                albumValueHost.Children.Add(loadingAlbumText);

                // Resolve album metadata asynchronously while the modal is open
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string? albId = track.AlbumBrowseId;
                        if (string.IsNullOrEmpty(albId))
                        {
                            var (resolvedId, _) = await CoreBridge.ResolveAlbumBrowseIdAsync(
                                track.VideoId, track.Title, track.Artist, track.Album);
                            albId = resolvedId;
                        }
                        if (string.IsNullOrEmpty(albId))
                        {
                            DispatcherQueue.TryEnqueue(() => loadingAlbumText.Text = "—");
                            return;
                        }

                        var (col, _) = await CoreBridge.GetCollectionAsync(albId);
                        string albTitle = !string.IsNullOrWhiteSpace(col?.Title) ? col!.Title : L10n.Get("album_label");
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            albumValueHost.Children.Clear();
                            var link = BuildInteractiveMetaLink(
                                albTitle,
                                () =>
                                {
                                    dialog.Hide();
                                    _ = OpenCollectionAsync(albId, albTitle);
                                },
                                style: bodyStyle);
                            link.TextWrapping = TextWrapping.Wrap;
                            link.MaxLines = 2;
                            albumValueHost.Children.Add(link);
                        });
                    }
                    catch
                    {
                        DispatcherQueue.TryEnqueue(() => loadingAlbumText.Text = "—");
                    }
                });
            }
            detailsStack.Children.Add(BuildInfoRowWithContent("\uE93C", L10n.Get("info_album"), albumValueHost));

            string durText = !string.IsNullOrWhiteSpace(track.DurationText)
                ? track.DurationText
                : (_durationSecs > 1 ? FormatTime(_durationSecs) : "—");
            detailsStack.Children.Add(BuildInfoRowWithContent(
                "\uE823",
                L10n.Get("info_duration"),
                new TextBlock { Text = durText, Style = bodyStyle }));

            if (!string.IsNullOrWhiteSpace(_currentQualityLabel))
            {
                detailsStack.Children.Add(BuildInfoRowWithContent(
                    "\uE7F6",
                    L10n.Get("info_quality"),
                    new TextBlock { Text = _currentQualityLabel, Style = bodyStyle }));
            }

            if (compactDialog)
            {
                var vStack = new StackPanel { Spacing = 16 };
                vStack.Children.Add(artBorder);
                vStack.Children.Add(detailsStack);
                dialog.Content = vStack;
            }
            else
            {
                var hGrid = new Grid { ColumnSpacing = 22, MinWidth = 480 };
                hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(artSize) });
                hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(artBorder, 0);
                Grid.SetColumn(detailsStack, 1);
                hGrid.Children.Add(artBorder);
                hGrid.Children.Add(detailsStack);
                dialog.Content = hGrid;
            }

            // Enable light-dismiss when clicking anywhere outside the dialog card (backdrop smoke layer)
            var attachedPopups = new List<UIElement>();
            FrameworkElement? FindVisualChildByName(DependencyObject root, string targetName)
            {
                int count = VisualTreeHelper.GetChildrenCount(root);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is FrameworkElement fe && fe.Name == targetName)
                        return fe;
                    var nested = FindVisualChildByName(child, targetName);
                    if (nested is not null)
                        return nested;
                }
                return null;
            }

            PointerEventHandler outsideClickHandler = (_, pe) =>
            {
                try
                {
                    var card = FindVisualChildByName(dialog, "BackgroundElement")
                        ?? (dialog.Content as FrameworkElement);
                    if (card is null || card.ActualWidth <= 0 || card.ActualHeight <= 0) return;

                    var pt = pe.GetCurrentPoint(card).Position;
                    bool outside = pt.X < 0 || pt.Y < 0 || pt.X > card.ActualWidth || pt.Y > card.ActualHeight;
                    if (outside)
                    {
                        pe.Handled = true;
                        dialog.Hide();
                    }
                }
                catch { }
            };

            dialog.AddHandler(UIElement.PointerPressedEvent, outsideClickHandler, handledEventsToo: true);
            dialog.Opened += (_, _) =>
            {
                try
                {
                    foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot))
                    {
                        if (popup.Child is UIElement child && !ReferenceEquals(child, dialog) && !attachedPopups.Contains(child))
                        {
                            attachedPopups.Add(child);
                            child.AddHandler(UIElement.PointerPressedEvent, outsideClickHandler, handledEventsToo: true);
                        }
                    }
                }
                catch { }
            };
            dialog.Closed += (_, _) =>
            {
                try
                {
                    dialog.RemoveHandler(UIElement.PointerPressedEvent, outsideClickHandler);
                    foreach (var el in attachedPopups)
                        el.RemoveHandler(UIElement.PointerPressedEvent, outsideClickHandler);
                    attachedPopups.Clear();
                }
                catch { }
            };

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowTrackInfoDialog error: {ex.Message}");
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    // ==================== RIGHT-CLICK CONTEXT MENUS & PLAYLIST CREATOR / EDITOR ====================
    private MenuFlyout BuildTrackContextFlyout(TrackDto track, string? editablePlaylistId, bool isFromSuggestPopup = false)
    {
        var flyout = new MenuFlyout();

        var playNow = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_play_now"),
            Icon = new FontIcon { Glyph = "\uE768" }
        };
        playNow.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            _ = PlayTrackAsync(track, resetQueue: true);
        };

        var startRadio = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_start_radio"),
            Icon = new FontIcon { Glyph = "\uE93E" }
        };
        startRadio.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            _ = StartSongRadioAsync(track);
        };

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

        var goToAlbum = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_go_to_album"),
            Icon = new FontIcon { Glyph = "\uE93C" }
        };
        goToAlbum.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            _ = GoToAlbumAsync(track);
        };

        var ctxArtists = GetArtistLinks(track);
        MenuFlyoutItemBase goToArtistEntry;
        if (ctxArtists.Count > 1 && !isFromSuggestPopup)
        {
            var artistSub = new MenuFlyoutSubItem
            {
                Text = L10n.Get("ctx_go_to_artist"),
                Icon = new FontIcon { Glyph = "\uE77B" }
            };
            foreach (var (aName, aBid) in ctxArtists)
            {
                var item = new MenuFlyoutItem
                {
                    Text = aName,
                    Icon = new FontIcon { Glyph = "\uE77B" }
                };
                item.Click += (_, _) => _ = OpenArtistAsync(aBid, aName);
                artistSub.Items.Add(item);
            }
            goToArtistEntry = artistSub;
        }
        else
        {
            var single = ctxArtists.Count >= 1 ? ctxArtists[0] : (Name: track.Artist ?? "", BrowseId: track.ArtistBrowseId);
            var goToArtistItem = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_go_to_artist"),
                Icon = new FontIcon { Glyph = "\uE77B" },
                IsEnabled = !string.IsNullOrWhiteSpace(single.BrowseId) || !string.IsNullOrWhiteSpace(single.Name)
            };
            goToArtistItem.Click += (_, _) =>
            {
                if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
                _ = OpenArtistAsync(single.BrowseId, single.Name);
            };
            goToArtistEntry = goToArtistItem;
        }

        // Direct native playlist-picker dialog instead of a fragile async cascading submenu
        var addPlaylistItem = new MenuFlyoutItem
        {
            Text = L10n.Get("ctx_add_playlist"),
            Icon = new FontIcon { Glyph = "\uE8F1" }
        };
        addPlaylistItem.Click += (_, _) =>
        {
            if (isFromSuggestPopup) SearchBox.IsSuggestionListOpen = false;
            _ = ShowAddToPlaylistDialogAsync(track);
        };

        flyout.Items.Add(playNow);
        flyout.Items.Add(startRadio);
        flyout.Items.Add(playNext);
        flyout.Items.Add(addQueue);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(goToAlbum);
        flyout.Items.Add(goToArtistEntry);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(addPlaylistItem);

        if (!string.IsNullOrEmpty(editablePlaylistId))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var removeItem = new MenuFlyoutItem
            {
                Text = L10n.Get("ctx_remove_playlist"),
                Icon = new FontIcon { Glyph = "\uE74D" }
            };
            removeItem.Click += async (_, _) =>
            {
                try
                {
                    var (ok, err) = await CoreBridge.RemoveFromPlaylistAsync(
                        editablePlaylistId, track.VideoId, track.SetVideoId ?? string.Empty);
                    if (ok)
                    {
                        _libraryCache = null;
                        RecordRemovedPlaylistTrack(editablePlaylistId, track);
                        ShowToast(L10n.Get("removed_from_playlist"));

                        if (_activePage == "collection" && _activeCollection is not null
                            && NormalizePlaylistKey(_activeCollection.PlaylistId) == NormalizePlaylistKey(editablePlaylistId))
                        {
                            var updatedTracks = _activeCollection.Tracks
                                .Where(t => !string.IsNullOrEmpty(track.SetVideoId)
                                    ? t.SetVideoId != track.SetVideoId
                                    : t.VideoId != track.VideoId)
                                .ToList();
                            _activeCollection = _activeCollection with { Tracks = updatedTracks };
                            RenderCollectionDetail(_activeCollection, PageTransitionKind.None);
                        }
                    }
                    else if (!string.IsNullOrEmpty(err))
                    {
                        ShowErrorToast(err);
                    }
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"RemoveFromPlaylist error: {ex.Message}");
                    ShowErrorToast(ex.Message);
                }
            };
            flyout.Items.Add(removeItem);
        }

        return flyout;
    }

    private async Task ShowAddToPlaylistDialogAsync(TrackDto track)
    {
        if (!_account.SignedIn)
        {
            ShowToast(L10n.Get("sign_in_for_playlists"));
            return;
        }
        if (_dialogOpen) return;
        _dialogOpen = true;

        bool openCreateAfterClose = false;
        try
        {
            var root = new StackPanel { Spacing = 12, MinWidth = 360 };

            // Track preview strip
            var trackHeader = new Grid { ColumnSpacing = 12 };
            trackHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            trackHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var thumbBorder = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(6),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
            };
            if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var tUri))
            {
                thumbBorder.Child = new Image
                {
                    Source = MemoryHelper.CreateBoundedBitmap(tUri, 56),
                    Stretch = Stretch.UniformToFill
                };
            }
            var trackMeta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
            trackMeta.Children.Add(new TextBlock
            {
                Text = track.Title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            trackMeta.Children.Add(new TextBlock
            {
                Text = track.Artist,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(thumbBorder, 0);
            Grid.SetColumn(trackMeta, 1);
            trackHeader.Children.Add(thumbBorder);
            trackHeader.Children.Add(trackMeta);
            root.Children.Add(trackHeader);

            var dialog = new ContentDialog
            {
                Title = L10n.Get("ctx_add_playlist"),
                CloseButtonText = L10n.Get("cancel"),
                XamlRoot = Content.XamlRoot,
                Content = root
            };

            var newPlaylistBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 10,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE710", FontSize = 14 },
                        new TextBlock
                        {
                            Text = L10n.Get("new_playlist"),
                            FontWeight = FontWeights.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            newPlaylistBtn.Click += (_, _) =>
            {
                openCreateAfterClose = true;
                dialog.Hide();
            };
            root.Children.Add(newPlaylistBtn);

            var listPanel = new StackPanel { Spacing = 4 };
            var scroll = new ScrollViewer
            {
                MaxHeight = 300,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = listPanel
            };
            root.Children.Add(scroll);

            void PopulatePlaylists(LibraryDataDto? lib)
            {
                listPanel.Children.Clear();
                var editable = (lib?.Playlists ?? new List<MediaItemDto>())
                    .Where(pl => !string.IsNullOrEmpty(pl.BrowseId)
                        && pl.BrowseId != "VLLM"
                        && !pl.BrowseId.StartsWith("VLRDCLAK", StringComparison.OrdinalIgnoreCase)
                        && !pl.BrowseId.StartsWith("RDCLAK", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (editable.Count == 0)
                {
                    listPanel.Children.Add(new TextBlock
                    {
                        Text = L10n.Get("library_empty"),
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        Margin = new Thickness(4, 8, 4, 4)
                    });
                    return;
                }

                foreach (var pl in editable)
                {
                    var targetPl = pl;
                    var plGrid = new Grid { ColumnSpacing = 12 };
                    plGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                    plGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var plThumb = new Border
                    {
                        Width = 36,
                        Height = 36,
                        CornerRadius = new CornerRadius(6),
                        Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
                    };
                    if (Uri.TryCreate(pl.ThumbnailUrl, UriKind.Absolute, out var pUri))
                    {
                        plThumb.Child = new Image
                        {
                            Source = MemoryHelper.CreateBoundedBitmap(pUri, 48),
                            Stretch = Stretch.UniformToFill
                        };
                    }
                    else
                    {
                        plThumb.Child = new FontIcon
                        {
                            Glyph = "\uE8F1",
                            FontSize = 15,
                            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                    }

                    var plTitle = new TextBlock
                    {
                        Text = pl.Title ?? "",
                        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                        VerticalAlignment = VerticalAlignment.Center,
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    };
                    Grid.SetColumn(plThumb, 0);
                    Grid.SetColumn(plTitle, 1);
                    plGrid.Children.Add(plThumb);
                    plGrid.Children.Add(plTitle);

                    var plBtn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(8, 6, 10, 6),
                        CornerRadius = new CornerRadius(6),
                        Background = new SolidColorBrush(Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Content = plGrid
                    };
                    plBtn.Click += async (_, _) =>
                    {
                        dialog.Hide();
                        try
                        {
                            var (ok, err) = await CoreBridge.AddToPlaylistAsync(targetPl.BrowseId, track.VideoId);
                            if (ok)
                            {
                                ClearRemovedPlaylistTrack(targetPl.BrowseId, track.VideoId);
                                ShowToast($"{L10n.Get("added_to_playlist")}: {targetPl.Title}");
                            }
                            else if (!string.IsNullOrEmpty(err))
                            {
                                ShowErrorToast(err);
                            }
                        }
                        catch (Exception ex)
                        {
                            AudioQualityHelper.LogDiagnostic($"AddToPlaylist error: {ex.Message}");
                            ShowErrorToast(ex.Message);
                        }
                    };
                    listPanel.Children.Add(plBtn);
                }
            }

            if (_libraryCache is not null)
            {
                PopulatePlaylists(_libraryCache);
            }
            else
            {
                var ring = new ProgressRing
                {
                    IsActive = true,
                    Width = 24,
                    Height = 24,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 16, 0, 16)
                };
                listPanel.Children.Add(ring);
                _ = Task.Run(async () =>
                {
                    var (lib, _) = await CoreBridge.GetLibraryAsync();
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (lib is not null) _libraryCache = lib;
                        PopulatePlaylists(_libraryCache);
                    });
                });
            }

            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowAddToPlaylistDialog error: {ex.Message}");
        }
        finally
        {
            _dialogOpen = false;
        }

        if (openCreateAfterClose)
        {
            await ShowCreatePlaylistDialogAsync(track);
        }
    }

    // ==================== IN-PLACE ZERO-OVERLAP QUEUE PANEL & SMOOTH POINTER REORDER ====================
    private void SyncQueueIndexAndRender()
    {
        if (_currentTrack is not null)
        {
            var idx = -1;
            for (int i = 0; i < _queue.Count; i++)
            {
                if (_queue[i].VideoId == _currentTrack.VideoId)
                {
                    idx = i;
                    break;
                }
            }
            _queueIndex = idx;
        }
        else
        {
            _queueIndex = -1;
        }

        QueueHeaderText.Text = _queue.Count > 0
            ? $"{L10n.Get("up_next")} ({_queue.Count})"
            : L10n.Get("up_next");

        if (_queueRenderPending) return;
        _queueRenderPending = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _queueRenderPending = false;
            RenderQueuePanel();
            if (_currentTrack is not null)
                ScheduleNextTrackPreload(delayMs: 1200);
        });
    }

    private static Brush GetTransparentBrush() => new SolidColorBrush(Colors.Transparent);

    private static Brush GetQueueHoverBrush() =>
        (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];

    private static Brush GetQueueDragBrush()
    {
        if (Application.Current.Resources.TryGetValue("AcrylicInAppFillColorDefaultBrush", out var acrylic) && acrylic is Brush ab)
            return ab;
        return (Brush)Application.Current.Resources["SubtleFillColorTertiaryBrush"];
    }

    private void UpdateQueueActiveHighlight()
    {
        if (_queueRows.Count != _queue.Count)
        {
            SyncQueueIndexAndRender();
            return;
        }
        for (int i = 0; i < _queueRows.Count; i++)
        {
            var row = _queueRows[i];
            bool isCurrent = i == _queueIndex;
            row.ActiveBar.Opacity = isCurrent ? 1.0 : 0.0;
            row.Card.Background = isCurrent ? GetQueueHoverBrush() : GetTransparentBrush();
            row.Card.BorderThickness = new Thickness(0);
            row.Card.BorderBrush = null;
            row.TitleText.Foreground = (Brush)Application.Current.Resources[
                isCurrent ? "AccentTextFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"];
        }
    }

    private static void AnimateTranslateY(TranslateTransform tr, double toY, int ms = 140)
    {
        var anim = new DoubleAnimation
        {
            To = toY,
            Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(anim, tr);
        Storyboard.SetTargetProperty(anim, "Y");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private void RenderQueuePanel()
    {
        if (QueueItemsPanel is null) return;
        QueueItemsPanel.Children.Clear();
        _queueRows.Clear();
        _dragIndex = -1;
        _dragCurrentSlot = -1;
        _dragMoved = false;
        _dragElement = null;

        for (int i = 0; i < _queue.Count; i++)
        {
            int idx = i;
            var track = _queue[i];
            bool isCurrent = idx == _queueIndex;

            var rowGrid = new Grid { ColumnSpacing = 10, HorizontalAlignment = HorizontalAlignment.Stretch };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var activeBar = new Border
            {
                Width = 3,
                Height = 24,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                Opacity = isCurrent ? 1.0 : 0.0
            };

            var thumb = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(6),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
            };
            if (Uri.TryCreate(track.ThumbnailUrl, UriKind.Absolute, out var uri))
            {
                thumb.Child = new Image
                {
                    Source = MemoryHelper.CreateBoundedBitmap(uri, 48),
                    Stretch = Stretch.UniformToFill
                };
            }

            var titleText = new TextBlock
            {
                Text = track.Title,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources[
                    isCurrent ? "AccentTextFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 1 };
            textStack.Children.Add(titleText);
            textStack.Children.Add(new TextBlock
            {
                Text = track.Artist,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var durText = new TextBlock
            {
                Text = track.DurationText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorTertiaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };

            var gripIcon = new FontIcon
            {
                Glyph = "\uE700",
                FontSize = 11,
                Opacity = 0.45,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0)
            };

            Grid.SetColumn(activeBar, 0);
            Grid.SetColumn(thumb, 1);
            Grid.SetColumn(textStack, 2);
            Grid.SetColumn(durText, 3);
            Grid.SetColumn(gripIcon, 4);
            rowGrid.Children.Add(activeBar);
            rowGrid.Children.Add(thumb);
            rowGrid.Children.Add(textStack);
            rowGrid.Children.Add(durText);
            rowGrid.Children.Add(gripIcon);

            var translate = new TranslateTransform();
            var cardBorder = new Border
            {
                Background = isCurrent ? GetQueueHoverBrush() : GetTransparentBrush(),
                BorderBrush = null,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(6, 7, 10, 7),
                RenderTransform = translate,
                Child = rowGrid
            };

            // Lazy right-click menu (0 ms cost during render!)
            cardBorder.RightTapped += (s, args) =>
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
                    int removeAt = _queue.IndexOf(track);
                    if (removeAt >= 0) _queue.RemoveAt(removeAt);
                };
                flyout.Items.Add(rem);
                ShowManagedContextMenu(flyout, cardBorder, args.GetPosition(cardBorder));
                args.Handled = true;
            };

            cardBorder.PointerEntered += (_, _) =>
            {
                if (_dragElement is null && idx != _queueIndex)
                    cardBorder.Background = GetQueueHoverBrush();
            };
            cardBorder.PointerExited += (_, _) =>
            {
                if (_dragElement is null && idx != _queueIndex)
                    cardBorder.Background = GetTransparentBrush();
            };

            // Pure in-place vertical drag-reorder (NO OS floating ghost, NO overlap, strictly inside queue column!)
            cardBorder.PointerPressed += (s, args) =>
            {
                var pt = args.GetCurrentPoint(QueueItemsPanel);
                if (!pt.Properties.IsLeftButtonPressed) return;

                _dragIndex = idx;
                _dragCurrentSlot = idx;
                _dragMoved = false;
                _dragStartY = pt.Position.Y;
                _dragRowStride = Math.Max(48.0, cardBorder.ActualHeight + QueueItemsPanel.Spacing);
                _dragElement = cardBorder;
                cardBorder.CapturePointer(args.Pointer);
            };

            cardBorder.PointerMoved += (s, args) =>
            {
                if (_dragElement != cardBorder || _dragIndex < 0) return;

                double curY = args.GetCurrentPoint(QueueItemsPanel).Position.Y;
                double rawDelta = curY - _dragStartY;

                if (!_dragMoved && Math.Abs(rawDelta) < 6.0) return;
                if (!_dragMoved)
                {
                    _dragMoved = true;
                    Canvas.SetZIndex(cardBorder, 100);
                    cardBorder.Background = GetQueueDragBrush();
                }

                double minDelta = -_dragIndex * _dragRowStride;
                double maxDelta = (_queueRows.Count - 1 - _dragIndex) * _dragRowStride;
                double clampedDelta = Math.Clamp(rawDelta, minDelta, maxDelta);
                translate.Y = clampedDelta;

                int newSlot = Math.Clamp(
                    _dragIndex + (int)Math.Round(clampedDelta / _dragRowStride),
                    0,
                    _queueRows.Count - 1);

                if (newSlot != _dragCurrentSlot)
                {
                    _dragCurrentSlot = newSlot;
                    for (int k = 0; k < _queueRows.Count; k++)
                    {
                        if (k == _dragIndex) continue;
                        double targetY = 0;
                        if (newSlot > _dragIndex && k > _dragIndex && k <= newSlot)
                            targetY = -_dragRowStride;
                        else if (newSlot < _dragIndex && k >= newSlot && k < _dragIndex)
                            targetY = _dragRowStride;
                        AnimateTranslateY(_queueRows[k].Transform, targetY, 130);
                    }
                }
            };

            void FinishPointerInteraction(bool isCancel)
            {
                if (_dragElement != cardBorder) return;
                int from = _dragIndex;
                int to = _dragCurrentSlot;
                bool moved = _dragMoved;

                _dragElement = null;
                _dragIndex = -1;
                _dragCurrentSlot = -1;
                _dragMoved = false;
                cardBorder.ReleasePointerCaptures();
                Canvas.SetZIndex(cardBorder, 0);

                if (!moved && !isCancel)
                {
                    // Clean click -> play track without rebuilding the entire queue DOM!
                    var playIdx = _queue.IndexOf(track);
                    if (playIdx >= 0)
                    {
                        _currentTrack = track;
        _currentQualityLabel = string.Empty;
        UpdateRenderedTrackRowsNowPlaying();
                        _queueIndex = playIdx;
                        UpdateQueueActiveHighlight();
                        _ = PlayTrackAsync(track, resetQueue: false);
                    }
                    return;
                }

                if (moved && !isCancel && from >= 0 && to >= 0 && from < _queue.Count && to < _queue.Count && from != to)
                {
                    _queue.Move(from, to);
                }
                else
                {
                    // Smooth snap back into original slot
                    foreach (var r in _queueRows)
                        AnimateTranslateY(r.Transform, 0, 120);
                    UpdateQueueActiveHighlight();
                }
            }

            cardBorder.PointerReleased += (_, _) => FinishPointerInteraction(isCancel: false);
            cardBorder.PointerCaptureLost += (_, _) => FinishPointerInteraction(isCancel: true);

            QueueItemsPanel.Children.Add(cardBorder);
            _queueRows.Add(new QueueRowVisual(track, cardBorder, activeBar, titleText, translate));
        }
    }

    private async Task ShowCreatePlaylistDialogAsync(TrackDto? initialTrack)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var nameBox = new TextBox { PlaceholderText = L10n.Get("playlist_name") };
            var descBox = new TextBox { PlaceholderText = L10n.Get("playlist_desc"), AcceptsReturn = true, Height = 72 };
            var privacyCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_private"), Tag = "PRIVATE" });
            privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_unlisted"), Tag = "UNLISTED" });
            privacyCombo.Items.Add(new ComboBoxItem { Content = L10n.Get("privacy_public"), Tag = "PUBLIC" });
            privacyCombo.SelectedIndex = 0;

            var panel = new StackPanel { Spacing = 12, MinWidth = 260, MaxWidth = 380 };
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
                IsPrimaryButtonEnabled = false,
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            nameBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return;

            var title = nameBox.Text.Trim();
            if (string.IsNullOrEmpty(title)) return;
            var privacy = (privacyCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "PRIVATE";

            var (pid, err) = await CoreBridge.CreatePlaylistAsync(title, descBox.Text.Trim(), privacy);
            if (!string.IsNullOrEmpty(pid))
            {
                if (initialTrack is not null && !string.IsNullOrEmpty(initialTrack.VideoId))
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
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowCreatePlaylistDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private async Task ShowEditPlaylistDialogAsync(CollectionDetailDto detail)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var initialTitle = detail.Title ?? "";
            var nameBox = new TextBox { Text = initialTitle, PlaceholderText = L10n.Get("playlist_name") };
            var descBox = new TextBox { PlaceholderText = L10n.Get("playlist_desc"), AcceptsReturn = true, Height = 72 };

            var panel = new StackPanel { Spacing = 12, MinWidth = 260, MaxWidth = 380 };
            panel.Children.Add(nameBox);
            panel.Children.Add(descBox);

            var dialog = new ContentDialog
            {
                Title = L10n.Get("edit_playlist"),
                Content = panel,
                PrimaryButtonText = L10n.Get("save"),
                CloseButtonText = L10n.Get("cancel"),
                IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(initialTitle),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            nameBox.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(nameBox.Text);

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
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowEditPlaylistDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private async Task ShowDeletePlaylistDialogAsync(CollectionDetailDto detail)
    {
        if (_dialogOpen || Content?.XamlRoot is null) return;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                Title = $"{L10n.Get("delete_playlist")}: {detail.Title ?? ""}",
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
                if (MainNavBar.SelectedItem == NavLibraryItem) _ = LoadLibraryAsync();
                else MainNavBar.SelectedItem = NavLibraryItem;
            }
            else if (!string.IsNullOrEmpty(err))
            {
                ShowErrorToast(err);
            }
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"ShowDeletePlaylistDialog error: {ex.Message}");
        }
        finally { _dialogOpen = false; }
    }

    private void ToastCloseButton_Click(object sender, RoutedEventArgs e)
    {
        _toastGen++;
        HideToastAnimated();
    }

    private void ShowToast(string message) =>
        _ = ShowAnimatedToastAsync(null, message ?? string.Empty, isError: false);

    private void ShowErrorToast(string message) =>
        _ = ShowAnimatedToastAsync(L10n.Get("connection_error"), message ?? string.Empty, isError: true);

    private async Task ShowAnimatedToastAsync(string? title, string message, bool isError)
    {
        try
        {
            long gen = ++_toastGen;

            if (isError)
            {
                ToastIconBadge.Background = new SolidColorBrush(ColorHelper.FromArgb(48, 248, 113, 113));
                ToastIcon.Glyph = "\uEA39";
                ToastIcon.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 252, 165, 165));
                ToastHost.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(90, 248, 113, 113));
            }
            else
            {
                ToastIconBadge.Background = new SolidColorBrush(ColorHelper.FromArgb(44, 52, 211, 153));
                ToastIcon.Glyph = "\uE73E";
                ToastIcon.Foreground = new SolidColorBrush(ColorHelper.FromArgb(255, 110, 231, 183));
                ToastHost.BorderBrush = new SolidColorBrush(ColorHelper.FromArgb(54, 255, 255, 255));
            }

            if (!string.IsNullOrWhiteSpace(title))
            {
                ToastTitleText.Text = title;
                ToastTitleText.Visibility = Visibility.Visible;
            }
            else
            {
                ToastTitleText.Visibility = Visibility.Collapsed;
            }
            ToastMessageText.Text = message;

            _toastStoryboard?.Stop();
            _toastStoryboard = null;

            ToastHost.Visibility = Visibility.Visible;
            ToastHost.Opacity = 0;
            ToastTransform.TranslateY = 24;
            ToastTransform.ScaleX = 0.94;
            ToastTransform.ScaleY = 0.94;

            var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 5 };
            var sb = new Storyboard();

            var op = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(200)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(op, ToastHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation { From = 24, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease };
            Storyboard.SetTarget(ty, ToastTransform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            var sx = new DoubleAnimation { From = 0.94, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease };
            Storyboard.SetTarget(sx, ToastTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            sb.Children.Add(sx);

            var sy = new DoubleAnimation { From = 0.94, To = 1.0, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease };
            Storyboard.SetTarget(sy, ToastTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sy);

            _toastStoryboard = sb;
            sb.Begin();

            await Task.Delay(isError ? 4500 : 2800);
            if (gen == _toastGen)
            {
                HideToastAnimated();
            }
        }
        catch { }
    }

    private void HideToastAnimated()
    {
        try
        {
            if (ToastHost.Visibility != Visibility.Visible) return;

            _toastStoryboard?.Stop();
            _toastStoryboard = null;

            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var dur = new Duration(TimeSpan.FromMilliseconds(190));
            var sb = new Storyboard();

            var op = new DoubleAnimation { From = ToastHost.Opacity, To = 0, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(op, ToastHost);
            Storyboard.SetTargetProperty(op, "Opacity");
            sb.Children.Add(op);

            var ty = new DoubleAnimation { From = ToastTransform.TranslateY, To = 16, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(ty, ToastTransform);
            Storyboard.SetTargetProperty(ty, "TranslateY");
            sb.Children.Add(ty);

            var sx = new DoubleAnimation { From = ToastTransform.ScaleX, To = 0.96, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sx, ToastTransform);
            Storyboard.SetTargetProperty(sx, "ScaleX");
            sb.Children.Add(sx);

            var sy = new DoubleAnimation { From = ToastTransform.ScaleY, To = 0.96, Duration = dur, EasingFunction = ease };
            Storyboard.SetTarget(sy, ToastTransform);
            Storyboard.SetTargetProperty(sy, "ScaleY");
            sb.Children.Add(sy);

            long hideGen = _toastGen;
            sb.Completed += (_, _) =>
            {
                if (hideGen == _toastGen)
                    ToastHost.Visibility = Visibility.Collapsed;
            };

            _toastStoryboard = sb;
            sb.Begin();
        }
        catch
        {
            ToastHost.Visibility = Visibility.Collapsed;
        }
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
        if (tracks is null || tracks.Count == 0) return;

        var (playable, mappedStart) = QueueHelper.BuildPlayableQueue(tracks, startIndex, t => t.VideoId);
        if (playable.Count == 0 || mappedStart < 0) return;

        var targetTrack = playable[mappedStart];

        // Suppress N+1 redundant CollectionChanged renders when loading large playlists!
        _suppressQueueSync = true;
        try
        {
            _queue.Clear();
            foreach (var t in playable) _queue.Add(t);
        }
        finally
        {
            _suppressQueueSync = false;
        }

        // CRITICAL: Set _currentTrack BEFORE SyncQueueIndexAndRender() so it resolves the NEW track's index
        // instead of searching for the previous song and setting _queueIndex = -1!
        _currentTrack = targetTrack;
        _queueIndex = mappedStart;
        SyncQueueIndexAndRender();
        _ = PlayTrackAsync(targetTrack, resetQueue: false);
    }

    private async Task PlayTrackAsync(TrackDto track, bool resetQueue, double startSecs = 0, bool isResume = false)
    {
        try
        {
            await PlayTrackCoreAsync(track, resetQueue, startSecs, isResume);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PlayTrackAsync EXCEPTION for {track?.VideoId}: {ex}");
            PlaybackErrorBar.Message = ex.Message;
            PlaybackErrorBar.IsOpen = true;
        }
    }

    private async Task PlayTrackCoreAsync(TrackDto track, bool resetQueue, double startSecs = 0, bool isResume = false)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.VideoId)) return;

        // Guard against rapid duplicate triggers (e.g. double-click or suggestion events)
        var now = DateTime.UtcNow;
        if (_lastPlayedVideoId == track.VideoId && (now - _lastPlayedAt).TotalMilliseconds < 300)
            return;
        _lastPlayedVideoId = track.VideoId;
        _lastPlayedAt = now;
        long playGen = ++_playGeneration;
        var title = track.Title ?? "";
        var artist = track.Artist ?? "";
        double clampedStart = Math.Max(0, startSecs);
        _restoredPendingSeekSecs = 0;
        AudioQualityHelper.LogDiagnostic($"PlayTrack [{track.VideoId}] '{title}' (signedIn={_account.SignedIn}, quality={_settings.AudioQuality}, premium={ShouldUsePremiumMaxAudio()}, start={clampedStart:0.0}s, resume={isResume})");

        _currentTrack = track;
        _currentQualityLabel = string.Empty;
        UpdateRenderedTrackRowsNowPlaying();
        _durationSecs = track.DurationSecs > 0 ? track.DurationSecs : (_durationSecs > 1 ? _durationSecs : 1);
        double clampedPos = Math.Clamp(clampedStart, 0, Math.Max(1, _durationSecs));
        SeekSlider.Maximum = Math.Max(1, _durationSecs);
        SeekSlider.Value = clampedPos;
        CurrentTimeText.Text = FormatTime(clampedPos);
        TotalTimeText.Text = !string.IsNullOrEmpty(track.DurationText) ? track.DurationText : FormatTime(_durationSecs);

        _recentTracks.RemoveAll(t => t.VideoId == track.VideoId);
        _recentTracks.Insert(0, track);
        if (_recentTracks.Count > 20) _recentTracks.RemoveAt(20);

        RecordRecentlyPlayedKey(track.VideoId);
        RecordRecentlyPlayedKey(track.AlbumBrowseId);
        if (_activePage == "collection")
            RecordRecentlyPlayedKey(_activeCollectionBrowseId);

        if (resetQueue)
        {
            _suppressQueueSync = true;
            try
            {
                _queue.Clear();
                _queue.Add(track);
            }
            finally
            {
                _suppressQueueSync = false;
            }
            _queueIndex = 0;
            SyncQueueIndexAndRender();
        }
        else
        {
            UpdateQueueActiveHighlight();
        }

        TrackTitleText.Text = title;
        PopulateTrackArtistsPanel(track);
        CompactTitleText.Text = title;
        CompactArtistText.Text = artist;
        CompactProgressBar.Value = _durationSecs > 0 ? (clampedPos / _durationSecs) * 100.0 : 0;
        LyricsMiniTitle.Text = title;
        LyricsMiniArtist.Text = artist;

        Task lyricsTask = Task.CompletedTask;
        if (!isResume)
        {
            // Animate text immediately and smoothly reveal album cover AFTER pixels decode (zero harsh pop!)
            PlayMetaTransitionAnimation();

            // Instant RAM preload hit for high-res album cover (0 ms decode pop!)
            var coverUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
                ? track.HighResThumbnailUrl
                : track.ThumbnailUrl;
            BitmapImage? preloadedBmp = (_preloadedVideoId == track.VideoId && _preloadedCoverUrl == coverUrl)
                ? _preloadedCover
                : null;
            LyricsPayloadDto? preloadedLyrics = (_preloadedVideoId == track.VideoId)
                ? _preloadedLyrics
                : null;
            if (_preloadedVideoId == track.VideoId)
            {
                _preloadedVideoId = null;
                _preloadedCover = null;
                _preloadedCoverUrl = null;
                _preloadedLyrics = null;
            }

            if (preloadedBmp is not null)
            {
                _coverRevealStoryboard?.Stop();
                CoverImage.Source = preloadedBmp;
                CompactCoverImage.Source = preloadedBmp;
                CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
                LyricsMiniCover.Source = preloadedBmp;
                CoverPlaceholderIcon.Visibility = Visibility.Collapsed;
                PlayCoverRevealAnimation();
            }
            else if (Uri.TryCreate(coverUrl, UriKind.Absolute, out var coverUri))
            {
                var animTrackId = track.VideoId;
                bool revealed = false;
                void TriggerRevealOnce()
                {
                    if (revealed || _currentTrack?.VideoId != animTrackId) return;
                    revealed = true;
                    PlayCoverRevealAnimation();
                }

                _coverRevealStoryboard?.Stop();
                CoverAnimatedHost.Opacity = 0;

                var bmp = new BitmapImage
                {
                    DecodePixelType = DecodePixelType.Logical,
                    DecodePixelWidth = 320
                };
                bmp.ImageOpened += (_, _) => TriggerRevealOnce();
                bmp.ImageFailed += (_, _) => TriggerRevealOnce();
                bmp.UriSource = coverUri;

                CoverImage.Source = bmp;
                CompactCoverImage.Source = bmp;
                CompactCoverPlaceholder.Visibility = Visibility.Collapsed;
                LyricsMiniCover.Source = bmp;
                CoverPlaceholderIcon.Visibility = Visibility.Collapsed;

                // Safety fallback in case a cached image skips ImageOpened
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350);
                    DispatcherQueue.TryEnqueue(TriggerRevealOnce);
                });
            }
            else
            {
                CoverImage.Source = null;
                CompactCoverImage.Source = null;
                CompactCoverPlaceholder.Visibility = Visibility.Visible;
                LyricsMiniCover.Source = null;
                CoverPlaceholderIcon.Visibility = Visibility.Visible;
                PlayCoverRevealAnimation();
            }

            lyricsTask = LoadLyricsForTrackAsync(track, playGen, preloadedLyrics);
        }
        else if (_syncedLines.Count == 0 && LyricsLinesPanel.Children.Count == 0)
        {
            lyricsTask = LoadLyricsForTrackAsync(track, playGen);
        }

        PlaybackErrorBar.IsOpen = false;
        UpdateSmtcMetadata(track);

        Task<List<TrackDto>>? upNextTask = resetQueue ? CoreBridge.GetUpNextAsync(track.VideoId) : null;

        // Route playback: Signed-in + Maximum quality -> Dedicated off-screen 480x360 PremiumAudioWindow (movie_player 256 kbps)!
        // Otherwise -> 100% Native Pure Rust WASAPI engine!
        if (ShouldUsePremiumMaxAudio())
        {
            CoreBridge.Stop();
            _usePremiumWebAudio = true;
            _premiumEverPlayed = false;
            _premiumEndedHandled = false;
            _premiumActiveVideoId = track.VideoId;
            _premiumLastPos = clampedPos;
            _premiumLastTick = 0;
            _premiumResumeTargetSecs = clampedPos > 0.5 ? clampedPos : 0;
            _premiumResumeStartedAtUtc = DateTime.UtcNow;
            _lastLoggedAfmt = string.Empty;
            _playbackStatus = "loading";
            UpdateTransportUi("loading", "256 kbps", null);

            var host = GetOrCreatePremiumWindow();
            bool ready = await host.EnsureReadyAsync();
            if (playGen != _playGeneration) return;

            if (ready)
            {
                await host.PlayVideoAsync(track.VideoId, _volume, _isMuted, clampedStart);
                if (playGen != _playGeneration) return;

                // Watchdog ONLY triggers if track NEVER started playing (status still "loading") — NEVER interrupts user pause!
                var watchVid = track.VideoId;
                var watchDur = track.DurationSecs;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(10000);
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        try
                        {
                            if (playGen == _playGeneration
                                && _usePremiumWebAudio
                                && !_premiumEverPlayed
                                && _playbackStatus == "loading"
                                && _currentTrack?.VideoId == watchVid)
                            {
                                AudioQualityHelper.LogDiagnostic($"Watchdog triggered after 10s for {watchVid} (stuck loading) -> falling back to Rust WASAPI");
                                _usePremiumWebAudio = false;
                                await StopPremiumWebAudioAsync();
                                if (playGen != _playGeneration) return;
                                var (_, fbErr) = await CoreBridge.PlayAsync(watchVid, watchDur);
                                if (!string.IsNullOrEmpty(fbErr) && playGen == _playGeneration)
                                {
                                    PlaybackErrorBar.Message = fbErr;
                                    PlaybackErrorBar.IsOpen = true;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            AudioQualityHelper.LogDiagnostic($"Watchdog fallback error: {ex.Message}");
                        }
                    });
                });
            }
            else
            {
                AudioQualityHelper.LogDiagnostic($"PremiumAudioWindow not ready for {track.VideoId} -> Rust WASAPI");
                _usePremiumWebAudio = false;
                var (_, playErr) = await CoreBridge.PlayAsync(track.VideoId, track.DurationSecs);
                if (playGen == _playGeneration && string.IsNullOrEmpty(playErr) && clampedStart > 1.0)
                    CoreBridge.Seek(clampedStart);
                if (!string.IsNullOrEmpty(playErr) && playGen == _playGeneration)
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
            if (playGen != _playGeneration) return;
            var (_, playErr) = await CoreBridge.PlayAsync(track.VideoId, track.DurationSecs);
            if (playGen == _playGeneration && string.IsNullOrEmpty(playErr) && clampedStart > 1.0)
                CoreBridge.Seek(clampedStart);
            if (!string.IsNullOrEmpty(playErr) && playGen == _playGeneration)
            {
                PlaybackErrorBar.Message = playErr;
                PlaybackErrorBar.IsOpen = true;
            }
        }

        SavePlaybackSession();

        await lyricsTask;

        if (upNextTask is not null)
        {
            var upNext = await upNextTask;
            if (playGen == _playGeneration && _currentTrack?.VideoId == track.VideoId && upNext.Count > 0)
            {
                _suppressQueueSync = true;
                try
                {
                    foreach (var item in upNext)
                    {
                        if (!string.IsNullOrWhiteSpace(item.VideoId) && !_queue.Any(q => q.VideoId == item.VideoId))
                            _queue.Add(item);
                    }
                }
                finally
                {
                    _suppressQueueSync = false;
                }
                SyncQueueIndexAndRender();
                SavePlaybackSession();
            }
        }

        // Automatically preload the next queued track (RAM only, 0 disk writes!)
        if (playGen == _playGeneration && _currentTrack?.VideoId == track.VideoId)
        {
            ScheduleNextTrackPreload();
        }
    }

    private void ClearVolatilePreload()
    {
        _preloadGeneration++;
        _preloadedVideoId = null;
        _preloadedLyrics = null;
        _preloadedCover = null;
        _preloadedCoverUrl = null;
        if (_premiumWindow is not null)
            _ = _premiumWindow.ClearPreloadAsync();
    }

    /// Automatically preloads ONLY the single next queued track into volatile RAM:
    /// - Premium mode: preloads /youtubei/v1/player 256kbps metadata + warms first 256KB stream chunk in WebView2 RAM!
    /// - Rust mode: preloads decoded audio bytes in Rust volatile RAM!
    /// - Both modes: preloads lyrics + high-res cover art in RAM. Zero disk writes!
    private void ScheduleNextTrackPreload(int delayMs = 1200)
    {
        int nextIdx = QueueHelper.PeekNextTrackIndex(_queue.Count, _queueIndex, _shuffle, _repeatMode);
        if (nextIdx < 0 || nextIdx >= _queue.Count) return;

        var nextTrack = _queue[nextIdx];
        if (string.IsNullOrWhiteSpace(nextTrack.VideoId)) return;
        if (_preloadedVideoId == nextTrack.VideoId && _preloadedLyrics is not null) return;

        long preloadGen = ++_preloadGeneration;
        var nextVid = nextTrack.VideoId;
        var nextTitle = nextTrack.Title ?? "";
        var nextArtist = nextTrack.Artist ?? "";
        var nextDur = nextTrack.DurationSecs;
        var nextCoverUrl = !string.IsNullOrEmpty(nextTrack.HighResThumbnailUrl)
            ? nextTrack.HighResThumbnailUrl
            : nextTrack.ThumbnailUrl;
        bool usePremiumPreload = ShouldUsePremiumMaxAudio();

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                if (preloadGen != _preloadGeneration) return;

                // 1. Preload next audio stream into volatile RAM (Premium WebView2 OR Rust WASAPI!)
                if (usePremiumPreload)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (preloadGen == _preloadGeneration && _premiumWindow is not null)
                            _ = _premiumWindow.PreloadVideoAsync(nextVid);
                    });
                }
                else
                {
                    CoreBridge.PreloadAudio(nextVid);
                }

                // 2. Preload synced/plain lyrics into RAM
                var lyrics = await CoreBridge.GetLyricsAsync(nextVid, nextTitle, nextArtist, nextDur);
                if (preloadGen != _preloadGeneration) return;

                // 3. Pre-decode high-res cover art on UI thread & store single volatile RAM slot
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (preloadGen != _preloadGeneration) return;
                    _preloadedVideoId = nextVid;
                    _preloadedLyrics = lyrics;
                    _preloadedCoverUrl = nextCoverUrl;
                    _preloadedCover = Uri.TryCreate(nextCoverUrl, UriKind.Absolute, out var uri)
                        ? MemoryHelper.CreateBoundedBitmap(uri, 320)
                        : null;
                });
            }
            catch { }
        });
    }

    private async Task LoadLyricsForTrackAsync(TrackDto track, long playGen, LyricsPayloadDto? preloaded = null)
    {
        _syncedLines.Clear();
        _lyricControls.Clear();
        _activeLyricIndex = -1;
        LyricsLinesPanel.Children.Clear();
        LyricsScrollView.Visibility = Visibility.Collapsed;
        LyricsEmptyText.Visibility = Visibility.Collapsed;

        // If user is not currently on the Lyrics tab and lyrics aren't preloaded yet,
        // keep the Lyrics tab hidden until we confirm this track actually has lyrics.
        if (preloaded is null && PlayerModeBar.SelectedItem != ModeLyricsItem)
        {
            ModeLyricsItem.IsVisible = false;
        }

        LyricsPayloadDto payload;
        if (preloaded is not null)
        {
            LyricsProgressRing.IsActive = false;
            LyricsProgressRing.Visibility = Visibility.Collapsed;
            payload = preloaded;
        }
        else
        {
            LyricsProgressRing.IsActive = true;
            LyricsProgressRing.Visibility = Visibility.Visible;
            payload = await CoreBridge.GetLyricsAsync(track.VideoId, track.Title, track.Artist, track.DurationSecs);
            if (playGen != _playGeneration || _currentTrack?.VideoId != track.VideoId) return;
            LyricsProgressRing.IsActive = false;
            LyricsProgressRing.Visibility = Visibility.Collapsed;
        }

        if (payload.Kind == "Synced" && payload.Data is JsonElement elem)
        {
            List<LyricLineDto>? lines = null;
            try { lines = JsonSerializer.Deserialize<List<LyricLineDto>>(elem.GetRawText()); } catch { }
            if (lines is not null && lines.Count > 0)
            {
                _syncedLines = lines;
                BuildSyncedLyricsUi(lines);
                LyricsScrollView.Visibility = Visibility.Visible;
                ModeLyricsItem.IsVisible = true;
                _wheelRouter?.ResetTarget(LyricsScrollView);
                LyricsScrollView.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                return;
            }
        }
        else if (payload.Kind == "Plain" && payload.Data is JsonElement plainElem)
        {
            List<string>? lines = null;
            try { lines = JsonSerializer.Deserialize<List<string>>(plainElem.GetRawText()); } catch { }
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
                LyricsScrollView.Visibility = Visibility.Visible;
                ModeLyricsItem.IsVisible = true;
                _wheelRouter?.ResetTarget(LyricsScrollView);
                LyricsScrollView.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
                return;
            }
        }
        else if (payload.Kind == "Instrumental")
        {
            LyricsEmptyText.Text = L10n.Get("lyrics_instrumental");
            LyricsEmptyText.Visibility = Visibility.Visible;
            ModeLyricsItem.IsVisible = false;
            if (PlayerModeBar.SelectedItem == ModeLyricsItem)
                PlayerModeBar.SelectedItem = ModeCoverItem;
            return;
        }

        LyricsEmptyText.Text = L10n.Get("lyrics_not_found");
        LyricsEmptyText.Visibility = Visibility.Visible;
        ModeLyricsItem.IsVisible = false;
        if (PlayerModeBar.SelectedItem == ModeLyricsItem)
            PlayerModeBar.SelectedItem = ModeCoverItem;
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
            _lyricControls.Add(new LyricRowVisual { Button = btn, AccentBar = accentBar, Text = txt, Scale = scale });
        }
    }

    private static void AnimateLyricRow(LyricRowVisual row, double targetOpacity, double targetScale, double targetBarOpacity)
    {
        row.ActiveStoryboard?.Stop();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var sb = new Storyboard();

        void Add(DependencyObject target, string prop, double to)
        {
            var anim = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(320)),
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
        row.ActiveStoryboard = sb;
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

        // Smooth native Composition ScrollView scroll (works cleanly forward AND backward!)
        if (active >= 0 && active < _lyricControls.Count && LyricsStage.Visibility == Visibility.Visible)
        {
            var activeBtn = _lyricControls[active].Button;
            try
            {
                var transform = activeBtn.TransformToVisual(LyricsLinesPanel);
                var pt = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                double targetY = Math.Max(0, pt.Y - (LyricsScrollView.ViewportHeight * 0.34));
                LyricsScrollView.ScrollTo(0, targetY, new ScrollingScrollOptions(ScrollingAnimationMode.Enabled));
            }
            catch { }
        }
    }

    // ==================== UNIFIED TRANSPORT CONTROLS ====================
    private void PauseCurrent()
    {
        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            if (_playbackStatus == "playing" && _premiumLastTick > 0)
            {
                double elapsed = (Stopwatch.GetTimestamp() - _premiumLastTick) / (double)Stopwatch.Frequency;
                _premiumLastPos = Math.Clamp(_premiumLastPos + Math.Clamp(elapsed, 0, 1.0), 0, Math.Max(1, _durationSecs));
            }
            _playbackStatus = "paused";
            UpdateTransportUi("paused", "", null);
            UpdateSmtcStatus("paused");
            _ = _premiumWindow.PauseAsync();
        }
        else CoreBridge.Pause();
        SavePlaybackSession();
    }

    private void ResumeCurrent()
    {
        if (_playbackStatus == "stopped" && _currentTrack is not null)
        {
            _ = PlayTrackAsync(_currentTrack, resetQueue: false, startSecs: _restoredPendingSeekSecs, isResume: true);
            return;
        }
        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            _premiumLastTick = Stopwatch.GetTimestamp();
            _playbackStatus = "playing";
            UpdateTransportUi("playing", "", null);
            UpdateSmtcStatus("playing");
            _ = _premiumWindow.ResumeAsync();
        }
        else CoreBridge.Resume();
    }

    private void SeekCurrent(double secs)
    {
        _premiumResumeTargetSecs = 0;
        if (_playbackStatus == "stopped" && _currentTrack is not null)
        {
            _restoredPendingSeekSecs = Math.Max(0, secs);
            SavePlaybackSession();
            return;
        }
        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            _premiumLastPos = secs;
            _premiumLastTick = Stopwatch.GetTimestamp();
            _ = _premiumWindow.SeekAsync(secs);
        }
        else CoreBridge.Seek(secs);
        UpdateSmtcTimeline(secs, _durationSecs, force: true);
        SavePlaybackSession();
    }

    private void PlayerModeBar_SelectionChanged(FluentTabBar sender, FluentTabSelectionChangedEventArgs args)
    {
        if (!_initialized || args.SelectedItem is null) return;
        CoverStage.Visibility = args.SelectedItem == ModeCoverItem ? Visibility.Visible : Visibility.Collapsed;
        LyricsStage.Visibility = args.SelectedItem == ModeLyricsItem ? Visibility.Visible : Visibility.Collapsed;
        QueueStage.Visibility = args.SelectedItem == ModeQueueItem ? Visibility.Visible : Visibility.Collapsed;

        int direction = args.OldIndex >= 0 && args.NewIndex != args.OldIndex
            ? (args.NewIndex > args.OldIndex ? 1 : -1)
            : 0;
        PlaySidebarStageTransition(GetActiveSidebarStage(), GetActiveSidebarStageTransform(), direction);

        if (LyricsStage.Visibility == Visibility.Visible && _syncedLines.Count > 0)
        {
            UpdateActiveLyricLine(SeekSlider.Value, forceScroll: true);
        }
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_playbackStatus == "playing") PauseCurrent();
        else if (_playbackStatus == "paused") ResumeCurrent();
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false, startSecs: _restoredPendingSeekSecs, isResume: true);
    }

    private void NextButton_Click(object sender, RoutedEventArgs e) => PlayNextTrack();
    private void PrevButton_Click(object sender, RoutedEventArgs e) => PlayPrevTrack();

    private void PlayNextTrack()
    {
        int next = QueueHelper.ComputeNextIndex(_queue.Count, _queueIndex, _shuffle, _repeatMode, n => Random.Shared.Next(n));
        if (next < 0 || next >= _queue.Count)
        {
            // End of queue: automatically start a radio seeded from previously played songs!
            var seed = _currentTrack
                ?? (_queue.Count > 0 ? _queue[^1] : null)
                ?? _recentTracks.FirstOrDefault();
            if (seed is not null && !string.IsNullOrWhiteSpace(seed.VideoId) && !_autoRadioLoading)
            {
                _ = StartAutoRadioFromHistoryAsync(seed);
                return;
            }
            PauseCurrent();
            return;
        }
        var target = _queue[next];
        _currentTrack = target;
        _queueIndex = next;
        UpdateQueueActiveHighlight();
        _ = PlayTrackAsync(target, resetQueue: false);
    }

    private async Task StartAutoRadioFromHistoryAsync(TrackDto seed)
    {
        if (_autoRadioLoading) return;
        _autoRadioLoading = true;
        try
        {
            var radioTracks = await CoreBridge.GetUpNextAsync(seed.VideoId);
            if (radioTracks.Count == 0)
            {
                PauseCurrent();
                return;
            }

            // Prefer fresh tracks not already played in the current queue / recent history
            var playedIds = new HashSet<string>(
                _queue.Select(t => t.VideoId).Concat(_recentTracks.Select(t => t.VideoId)),
                StringComparer.Ordinal);
            var fresh = radioTracks
                .Where(t => !string.IsNullOrWhiteSpace(t.VideoId) && !playedIds.Contains(t.VideoId))
                .ToList();
            if (fresh.Count == 0)
                fresh = radioTracks.Where(t => !string.IsNullOrWhiteSpace(t.VideoId) && t.VideoId != seed.VideoId).ToList();
            if (fresh.Count == 0)
            {
                PauseCurrent();
                return;
            }

            int firstNewIndex = _queue.Count;
            _suppressQueueSync = true;
            try
            {
                foreach (var rt in fresh)
                    _queue.Add(rt);
            }
            finally
            {
                _suppressQueueSync = false;
            }

            _queueIndex = firstNewIndex;
            var nextTrack = _queue[firstNewIndex];
            _currentTrack = nextTrack;
            SyncQueueIndexAndRender();
            ShowToast(L10n.Get("auto_radio_started"));
            await PlayTrackAsync(nextTrack, resetQueue: false);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"StartAutoRadioFromHistory error: {ex.Message}");
            PauseCurrent();
        }
        finally
        {
            _autoRadioLoading = false;
        }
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
        int prev = QueueHelper.ComputePrevIndex(_queue.Count, _queueIndex, _repeatMode);
        if (prev < 0 || prev >= _queue.Count) return;
        var target = _queue[prev];
        _currentTrack = target;
        _queueIndex = prev;
        UpdateQueueActiveHighlight();
        _ = PlayTrackAsync(target, resetQueue: false);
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
        if (!_isMuted && _volume <= 0.5)
        {
            _volume = 50;
            VolumeSlider.Value = 50;
        }
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        VolumePercentText.Text = _isMuted ? "0%" : $"{(int)Math.Round(_volume)}%";
        CoreBridge.SetVolume(_isMuted ? 0f : (float)(_volume / 100.0));
        _ = SyncPremiumAudioVolumeAsync();
        SavePlaybackSession();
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
