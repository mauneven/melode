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
using System.Diagnostics;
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

    // Sidebar drag resize + responsive breakpoint state
    private bool _isResizingSidebar;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private bool _isCompactMode;
    private bool _compactShowPlayer;
    private double _windowWidth = 1340.0;

    // Dedicated off-screen Premium 256 kbps audio window (push model — zero UI-thread IPC polling!)
    private PremiumAudioWindow? _premiumWindow;
    private SignInWindow? _signInWindow;
    private bool _usePremiumWebAudio;
    private bool _premiumEverPlayed;
    private bool _premiumEndedHandled;
    private string? _premiumActiveVideoId;
    private string _lastLoggedAfmt = string.Empty;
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

    // Instant live search debounce
    private CancellationTokenSource? _suggestCts;

    // Cached feeds & settings
    private AppSettingsDto _settings = new("es", "max", 392.0, true);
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

    private readonly FluentTabItem FilterSongs;
    private readonly FluentTabItem FilterAll;
    private readonly FluentTabItem FilterAlbums;
    private readonly FluentTabItem FilterPlaylists;

    private readonly FluentTabItem LibPlaylistsItem;
    private readonly FluentTabItem LibAlbumsItem;
    private readonly FluentTabItem LibLikedItem;
    private string? _lastPlayedVideoId;
    private DateTime _lastPlayedAt = DateTime.MinValue;
    private string? _activeCollectionBrowseId;
    private CollectionDetailDto? _activeCollection;
    private bool _queueRenderPending;
    private bool _suppressQueueSync;
    private readonly List<QueueRowVisual> _queueRows = new();
    private int _dragIndex = -1;
    private int _dragCurrentSlot = -1;
    private bool _dragMoved;
    private double _dragStartY;
    private double _dragRowStride = 58.0;
    private Border? _dragElement;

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
        ModeCoverItem = PlayerModeBar.AddTab("Reproductor", "\uE93C", isSelected: true);
        ModeLyricsItem = PlayerModeBar.AddTab("Letras", "\uE8D2");
        ModeQueueItem = PlayerModeBar.AddTab("Cola", "\uE90B");
        PlayerModeBar.SelectionChanged += PlayerModeBar_SelectionChanged;

        NavHomeItem = MainNavBar.AddTab("Inicio", "\uE80F", isSelected: true);
        NavExploreItem = MainNavBar.AddTab("Explorar", "\uE774");
        NavLibraryItem = MainNavBar.AddTab("Biblioteca", "\uE8F1");
        MainNavBar.SelectionChanged += MainNavBar_SelectionChanged;

        FilterSongs = SearchFilterBar.AddTab("Canciones", tag: "songs", isSelected: true);
        FilterAll = SearchFilterBar.AddTab("Todo", tag: "all");
        FilterAlbums = SearchFilterBar.AddTab("Álbumes", tag: "albums");
        FilterPlaylists = SearchFilterBar.AddTab("Playlists", tag: "playlists");
        SearchFilterBar.SelectionChanged += SearchFilterBar_SelectionChanged;

        LibPlaylistsItem = LibrarySubBar.AddTab("Playlists", isSelected: true);
        LibAlbumsItem = LibrarySubBar.AddTab("Álbumes");
        LibLikedItem = LibrarySubBar.AddTab("Me gusta");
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
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Melos.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
            ApplyNativeWindowIcon(mainHwnd, iconPath);
        }

        // 2. Initialize Rust Core Engine + Settings
        CoreBridge.Init();
        _settings = CoreBridge.GetSettings();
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
            rootFe.Loaded += (_, _) => _wheelRouter?.AttachToWindowTree();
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
        InitializeSmtc();

        _account = CoreBridge.GetAccount();
        UpdateAccountUi();
        _ = LoadHomeAsync();

        // Native Windows 11 system tray icon (stays in notification area & supports close-to-tray)
        _trayIcon = new SystemTrayIcon(
            mainHwnd,
            iconPath,
            getMenuState: () => new TrayMenuState(_currentTrack is not null, _playbackStatus == "playing"),
            onOpen: () => DispatcherQueue.TryEnqueue(RestoreFromTray),
            onPlayPause: () => DispatcherQueue.TryEnqueue(TogglePlayPauseFromTray),
            onPrev: () => DispatcherQueue.TryEnqueue(PlayPrevTrack),
            onNext: () => DispatcherQueue.TryEnqueue(PlayNextTrack),
            onExit: () => DispatcherQueue.TryEnqueue(ExitApplication));

        // Lightweight 10 Hz timer (local Stopwatch interpolation for Premium push audio; Rust poll only when active)
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();

        AppWindow.Closing += MainWindow_Closing;
        Closed += (_, _) => ShutdownApplication();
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
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false);
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        ShutdownApplication();
    }

    private void ShutdownApplication()
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _isExplicitExit = true;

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
                // Put PlayerModeBar on Row 1 cleanly below the Windows titlebar caption controls & keep window draggable!
                Grid.SetRow(PlayerModeBar, 1);
                PlayerModeBar.Margin = new Thickness(0, 0, 0, 6);
                SetTitleBar(SidebarTitleBarDragRegion);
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
                Grid.SetRow(PlayerModeBar, 0);
                PlayerModeBar.Margin = new Thickness(0);
                SetTitleBar(TitleBarDragRegion);
            }

            MainContentBorder.CornerRadius = new CornerRadius(0);
            MainContentBorder.BorderThickness = new Thickness(0, 1, 0, 0);
            MainContentBorder.Padding = new Thickness(14, 10, 10, 10);
            TopTitleBarGrid.Padding = new Thickness(10, 0, 144, 0);
            AccountLabel.Visibility = Visibility.Collapsed;
            AccountButton.Padding = new Thickness(4);
            SearchBox.Width = Math.Clamp(width - 210, 130, 320);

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
            LeftSidebarGrid.Padding = new Thickness(12, 0, 6, 12);
            Grid.SetRow(PlayerModeBar, 0);
            PlayerModeBar.Margin = new Thickness(0);
            SetTitleBar(TitleBarDragRegion);

            // Minimum 328px guarantees "Reproductor | Letras | Cola" NEVER clips!
            double sideW = Math.Clamp(width * 0.36, 328.0, 356.0);
            SidebarColumn.Width = new GridLength(sideW);
            SplitterColumn.Width = new GridLength(6);
            MainColumn.Width = new GridLength(1, GridUnitType.Star);
            SidebarSplitter.Visibility = Visibility.Visible;
            UpdateResponsiveCoverSize(sideW);

            MainContentBorder.CornerRadius = new CornerRadius(8, 0, 0, 0);
            MainContentBorder.BorderThickness = new Thickness(1, 1, 0, 0);
            MainContentBorder.Padding = new Thickness(18, 12, 12, 12);
            TopTitleBarGrid.Padding = new Thickness(8, 0, 144, 0);
            AccountLabel.Visibility = Visibility.Collapsed;
            AccountButton.Padding = new Thickness(4);
            double rightW = width - sideW - 6;
            SearchBox.Width = Math.Clamp(rightW - 210, 150, 280);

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
            LeftSidebarGrid.Padding = new Thickness(14, 0, 8, 12);
            Grid.SetRow(PlayerModeBar, 0);
            PlayerModeBar.Margin = new Thickness(0);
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
            TopTitleBarGrid.Padding = new Thickness(8, 0, 148, 0);
            AccountLabel.Visibility = Visibility.Visible;
            AccountButton.Padding = new Thickness(6, 4, 12, 4);
            double rightW = width - SidebarColumn.Width.Value - 8;
            SearchBox.Width = Math.Clamp(rightW - 310, 200, 340);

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
        double size = Math.Clamp(sidebarWidth - 96.0, 168.0, 340.0);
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
            TrackArtistText.Text = L10n.Get("select_song");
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
        _trayIcon?.UpdateTooltip(track.Title, track.Artist);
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

    // ==================== ZERO-FREEZE PUSH UPDATES + 10 HZ LOCAL INTERPOLATION ====================
    private void OnPremiumStateReceived(PremiumAudioStateDto st)
    {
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
        else if (!string.IsNullOrEmpty(qualityLabel) && QualityPillText.Text != qualityLabel)
        {
            QualityPillText.Text = qualityLabel;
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

        _premiumLastPos = st.Pos;
        _premiumLastTick = Stopwatch.GetTimestamp();

        if (!_isDraggingSeek && (mappedStatus == "playing" || mappedStatus == "paused"))
        {
            var clamped = Math.Clamp(st.Pos, 0, Math.Max(1, _durationSecs));
            SeekSlider.Value = clamped;
            CurrentTimeText.Text = FormatTime(st.Pos);
            CompactProgressBar.Value = _durationSecs > 0 ? (clamped / _durationSecs) * 100.0 : 0;
        }

        if (_syncedLines.Count > 0 && !_isDraggingSeek)
            UpdateActiveLyricLine(st.Pos);

        if (st.Ended && !_premiumEndedHandled)
        {
            _premiumEndedHandled = true;
            HandleTrackEnded();
        }
    }

    private void PollTimer_Tick(object? sender, object e)
    {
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
                try
                {
                    await StopPremiumWebAudioAsync();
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
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"SearchBox_TextChanged error: {ex.Message}");
        }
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
        MainContentStack.Children.Clear();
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
        MainContentStack.Children.Clear();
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
        MainContentStack.Children.Clear();
        ResetMainScroll();

        if (!_account.SignedIn)
        {
            SetLoadingState(false);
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

    private void RenderLibraryTab(LibraryDataDto lib, PageTransitionKind transition = PageTransitionKind.DrillIn)
    {
        MainContentStack.Children.Clear();
        ResetMainScroll();

        if (LibrarySubBar.SelectedItem == LibLikedItem)
        {
            if (lib.LikedTracks.Count == 0)
            {
                RenderEmptyMessage(L10n.Get("library_empty"));
                PlayPageContentEntrance(transition);
                return;
            }
            MainContentStack.Children.Add(BuildPlayShuffleToolbar(lib.LikedTracks));
            RenderTrackListSection(null, lib.LikedTracks, queueContext: lib.LikedTracks);
            PlayPageContentEntrance(transition);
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
            PlayPageContentEntrance(transition);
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
        PlayPageContentEntrance(transition);
    }

    private async Task OpenCollectionAsync(string browseId, string fallbackTitle)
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
        BackButton.Visibility = Visibility.Visible;
        SetPageHeaderTitle(fallbackTitle, PageTransitionKind.DrillIn);
        MainContentStack.Children.Clear();
        ResetMainScroll();

        SetLoadingState(true);
        var (detail, err) = await CoreBridge.GetCollectionAsync(browseId);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (detail is null) return;
        _activeCollection = detail;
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
            cover.Child = new Image { Source = new BitmapImage(uri), Stretch = Stretch.UniformToFill };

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
            RenderTrackListSection(null, detail.Tracks, queueContext: detail.Tracks, editablePlaylistId: detail.IsEditable ? detail.PlaylistId : null);
        else
            RenderEmptyMessage(L10n.Get("library_empty"));

        PlayPageContentEntrance(PageTransitionKind.DrillIn);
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
        long navGen = ++_pageNavigationGen;
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "search";
        MainNavBar.SelectedItem = null;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        ShowSubBarAnimated(SearchFilterBar, SearchFilterTransform);
        SetPageHeaderTitle($"{L10n.Get("results_for")} \"{query}\"", transition);
        MainContentStack.Children.Clear();
        ResetMainScroll();

        SetLoadingState(true);
        var (tracks, err) = await CoreBridge.SearchAsync(query, filter);
        if (navGen != _pageNavigationGen) return;
        SetLoadingState(false, err);

        if (tracks is not null)
        {
            if (tracks.Count == 0) RenderEmptyMessage(L10n.Get("no_results"));
            else RenderTrackListSection(null, tracks);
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
        BackButton.Visibility = Visibility.Visible;
        SetPageHeaderTitle(mood.Title, PageTransitionKind.DrillIn);
        MainContentStack.Children.Clear();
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
        BackButton.Visibility = Visibility.Visible;
        SetPageHeaderTitle(L10n.Get("settings"), transition);
        MainContentStack.Children.Clear();
        SetLoadingState(false);
        ResetMainScroll();

        bool compactSettings = _isCompactMode || _windowWidth < 760;

        // 1. Language Card
        var langCombo = new ComboBox
        {
            MinWidth = 180,
            MaxWidth = 280,
            HorizontalAlignment = compactSettings ? HorizontalAlignment.Stretch : HorizontalAlignment.Right
        };
        if (!compactSettings) langCombo.Width = 220;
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
                    await StopPremiumWebAudioAsync();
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

        PlayPageContentEntrance(transition);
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
            btn.RightTapped += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(item.ToTrack(), null);
                flyout.ShowAt(btn, args.GetPosition(btn));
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
                if (!string.IsNullOrEmpty(track.BrowseId))
                    _ = OpenCollectionAsync(track.BrowseId, track.Title);
                else if (queueContext is not null)
                    PlayListAsQueue(queueContext, idx);
                else
                    _ = PlayTrackAsync(track, resetQueue: true);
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

        FrameworkElement rightElement = !string.IsNullOrEmpty(track.BrowseId)
            ? new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 12,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            }
            : new TextBlock
            {
                Text = track.DurationText,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                VerticalAlignment = VerticalAlignment.Center
            };

        Grid.SetColumn(thumb, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(rightElement, 2);
        grid.Children.Add(thumb);
        grid.Children.Add(textStack);
        grid.Children.Add(rightElement);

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
            BorderThickness = new Thickness(1)
        };
        if (string.IsNullOrEmpty(track.BrowseId))
        {
            rowBtn.ContextRequested += (s, args) =>
            {
                var flyout = BuildTrackContextFlyout(track, editablePlaylistId);
                if (args.TryGetPosition(rowBtn, out var pt))
                    flyout.ShowAt(rowBtn, pt);
                else
                    flyout.ShowAt(rowBtn);
                args.Handled = true;
            };
        }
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
            try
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

                addPlaylistSub.Items.Clear();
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
                        if (string.IsNullOrEmpty(pl.BrowseId)
                            || pl.BrowseId == "VLLM"
                            || pl.BrowseId.StartsWith("VLRDCLAK", StringComparison.OrdinalIgnoreCase)
                            || pl.BrowseId.StartsWith("RDCLAK", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var targetPl = pl;
                        var item = new MenuFlyoutItem { Text = pl.Title ?? "" };
                        item.Click += async (_, _) =>
                        {
                            try
                            {
                                var (ok, err) = await CoreBridge.AddToPlaylistAsync(targetPl.BrowseId, track.VideoId);
                                if (ok) ShowToast($"{L10n.Get("added_to_playlist")}: {targetPl.Title}");
                                else if (!string.IsNullOrEmpty(err)) ShowErrorToast(err);
                            }
                            catch (Exception ex)
                            {
                                AudioQualityHelper.LogDiagnostic($"AddToPlaylist error: {ex.Message}");
                                ShowErrorToast(ex.Message);
                            }
                        };
                        addPlaylistSub.Items.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                AudioQualityHelper.LogDiagnostic($"ContextFlyout opening error: {ex.Message}");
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
                try
                {
                    var (ok, err) = await CoreBridge.RemoveFromPlaylistAsync(editablePlaylistId, track.VideoId, track.SetVideoId);
                    if (ok && !string.IsNullOrEmpty(_activeCollectionBrowseId))
                    {
                        _libraryCache = null;
                        ShowToast(L10n.Get("removed_from_playlist"));
                        _ = OpenCollectionAsync(_activeCollectionBrowseId, _activeCollection?.Title ?? "");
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
                    Source = new BitmapImage(uri) { DecodePixelWidth = 84 },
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
                flyout.ShowAt(cardBorder, args.GetPosition(cardBorder));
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

    private async void ShowToast(string message)
    {
        try
        {
            long gen = ++_toastGen;
            ToastInfoBar.Severity = InfoBarSeverity.Success;
            ToastInfoBar.Title = "";
            ToastInfoBar.Message = message ?? "";
            ToastInfoBar.IsOpen = true;
            await Task.Delay(2600);
            if (gen == _toastGen) ToastInfoBar.IsOpen = false;
        }
        catch { }
    }

    private void ShowErrorToast(string message)
    {
        ToastInfoBar.Severity = InfoBarSeverity.Error;
        ToastInfoBar.Title = L10n.Get("connection_error");
        ToastInfoBar.Message = message ?? "";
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

    private async Task PlayTrackAsync(TrackDto track, bool resetQueue)
    {
        try
        {
            await PlayTrackCoreAsync(track, resetQueue);
        }
        catch (Exception ex)
        {
            AudioQualityHelper.LogDiagnostic($"PlayTrackAsync EXCEPTION for {track?.VideoId}: {ex}");
            PlaybackErrorBar.Message = ex.Message;
            PlaybackErrorBar.IsOpen = true;
        }
    }

    private async Task PlayTrackCoreAsync(TrackDto track, bool resetQueue)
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
        AudioQualityHelper.LogDiagnostic($"PlayTrack [{track.VideoId}] '{title}' (signedIn={_account.SignedIn}, quality={_settings.AudioQuality}, premium={ShouldUsePremiumMaxAudio()})");

        _currentTrack = track;
        _durationSecs = track.DurationSecs > 0 ? track.DurationSecs : 1;
        SeekSlider.Maximum = _durationSecs;
        SeekSlider.Value = 0;
        CurrentTimeText.Text = "0:00";
        TotalTimeText.Text = !string.IsNullOrEmpty(track.DurationText) ? track.DurationText : FormatTime(_durationSecs);

        _recentTracks.RemoveAll(t => t.VideoId == track.VideoId);
        _recentTracks.Insert(0, track);
        if (_recentTracks.Count > 20) _recentTracks.RemoveAt(20);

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
        TrackArtistText.Text = artist;
        CompactTitleText.Text = title;
        CompactArtistText.Text = artist;
        CompactProgressBar.Value = 0;
        LyricsMiniTitle.Text = title;
        LyricsMiniArtist.Text = artist;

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

            var bmp = new BitmapImage();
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

        PlaybackErrorBar.IsOpen = false;
        UpdateSmtcMetadata(track);

        var lyricsTask = LoadLyricsForTrackAsync(track, playGen, preloadedLyrics);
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
            _premiumLastPos = 0;
            _premiumLastTick = 0;
            _lastLoggedAfmt = string.Empty;
            _playbackStatus = "loading";
            UpdateTransportUi("loading", "256 kbps", null);

            var host = GetOrCreatePremiumWindow();
            bool ready = await host.EnsureReadyAsync();
            if (playGen != _playGeneration) return;

            if (ready)
            {
                await host.PlayVideoAsync(track.VideoId, _volume, _isMuted);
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
            if (!string.IsNullOrEmpty(playErr) && playGen == _playGeneration)
            {
                PlaybackErrorBar.Message = playErr;
                PlaybackErrorBar.IsOpen = true;
            }
        }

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
    }

    /// Automatically preloads ONLY the single next queued track into volatile RAM (audio bytes in Rust + lyrics + cover).
    /// Zero files written to disk; automatically evicted when skipped, reordered, or closed.
    private void ScheduleNextTrackPreload(int delayMs = 2200)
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
        bool preloadRustAudio = !ShouldUsePremiumMaxAudio();

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);
                if (preloadGen != _preloadGeneration) return;

                // 1. Preload next audio stream into Rust volatile RAM (only when using Rust WASAPI engine)
                if (preloadRustAudio)
                    CoreBridge.PreloadAudio(nextVid);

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
                        ? new BitmapImage(uri)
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
                _wheelRouter?.ResetTarget(LyricsScrollView);
                LyricsScrollView.ScrollTo(0, 0, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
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
    }

    private void ResumeCurrent()
    {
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
        if (_usePremiumWebAudio && _premiumWindow is not null)
        {
            _premiumLastPos = secs;
            _premiumLastTick = Stopwatch.GetTimestamp();
            _ = _premiumWindow.SeekAsync(secs);
        }
        else CoreBridge.Seek(secs);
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
        else if (_currentTrack is not null) _ = PlayTrackAsync(_currentTrack, resetQueue: false);
    }

    private void NextButton_Click(object sender, RoutedEventArgs e) => PlayNextTrack();
    private void PrevButton_Click(object sender, RoutedEventArgs e) => PlayPrevTrack();

    private void PlayNextTrack()
    {
        int next = QueueHelper.ComputeNextIndex(_queue.Count, _queueIndex, _shuffle, _repeatMode, n => Random.Shared.Next(n));
        if (next < 0 || next >= _queue.Count)
        {
            PauseCurrent();
            return;
        }
        var target = _queue[next];
        _currentTrack = target;
        _queueIndex = next;
        UpdateQueueActiveHighlight();
        _ = PlayTrackAsync(target, resetQueue: false);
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
