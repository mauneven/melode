using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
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
    private string _activePage = "home"; // "home" | "explore" | "library" | "search" | "collection" | "settings"
    private string _previousPage = "home";

    // Instant live search debounce
    private CancellationTokenSource? _suggestCts;

    // Cached feeds & settings
    private AppSettingsDto _settings = new("es", "max");
    private List<ShelfDto>? _homeCache;
    private ExploreDataDto? _exploreCache;
    private LibraryDataDto? _libraryCache;
    private AccountInfoDto _account = new(false, "", "", null, false);

    // Synced lyrics state
    private List<LyricLineDto> _syncedLines = new();
    private readonly List<(Button Button, Border AccentBar, TextBlock Text)> _lyricControls = new();
    private int _activeLyricIndex = -1;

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
        AppWindow.Resize(new SizeInt32(1300, 830));

        // 2. Initialize Rust Core Engine + Settings
        CoreBridge.Init();
        _settings = CoreBridge.GetSettings();
        L10n.Lang = _settings.Language;

        QueueListView.ItemsSource = _queue;

        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        _initialized = true;

        ApplyLocalization();
        InitializeSmtc();

        _account = CoreBridge.GetAccount();
        UpdateAccountUi();
        _ = LoadHomeAsync();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();

        Closed += (_, _) =>
        {
            _pollTimer.Stop();
            CoreBridge.Stop();
        };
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
            CoverAnimatedHost.Opacity = 0;
            CoverTransform.ScaleX = 0.93;
            CoverTransform.ScaleY = 0.93;
            CoverTransform.TranslateY = 12;

            TrackMetaAnimatedHost.Opacity = 0;
            TrackMetaTransform.TranslateY = 10;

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

            AddAnim(CoverAnimatedHost, "Opacity", 0, 1, 300);
            AddAnim(CoverTransform, "ScaleX", 0.93, 1.0, 360);
            AddAnim(CoverTransform, "ScaleY", 0.93, 1.0, 360);
            AddAnim(CoverTransform, "TranslateY", 12, 0, 340);

            AddAnim(TrackMetaAnimatedHost, "Opacity", 0, 1, 280, 60);
            AddAnim(TrackMetaTransform, "TranslateY", 10, 0, 320, 60);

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
                case SystemMediaTransportControlsButton.Play: CoreBridge.Resume(); break;
                case SystemMediaTransportControlsButton.Pause: CoreBridge.Pause(); break;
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

    // ==================== 30 FPS POLL & SYNCED LYRICS ====================
    private void PollTimer_Tick(object? sender, object e)
    {
        var snap = CoreBridge.GetPlaybackState();

        if (snap.Status != _playbackStatus)
        {
            _playbackStatus = snap.Status;
            UpdateTransportUi(snap);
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

        if (_playbackStatus == "playing" && _syncedLines.Count > 0)
        {
            UpdateActiveLyricLine(snap.PositionSecs);
        }

        if (snap.TrackEnded)
        {
            if (_repeatMode == 2)
            {
                CoreBridge.Seek(0);
                CoreBridge.Resume();
            }
            else
            {
                PlayNextTrack();
            }
        }
    }

    private void UpdateTransportUi(PlaybackSnapshotDto snap)
    {
        bool loading = snap.Status == "loading";
        bool playing = snap.Status == "playing";

        PlayLoadingRing.IsActive = loading;
        PlayLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        PlayPauseIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";

        if (snap.BitrateKbps > 0)
        {
            QualityPillText.Text = $"AAC {snap.BitrateKbps} kbps";
            QualityPill.Visibility = Visibility.Visible;
        }

        if (snap.Status == "error" && !string.IsNullOrEmpty(snap.Error))
        {
            PlaybackErrorBar.Message = snap.Error;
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
            signOutItem.Click += (_, _) =>
            {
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

    // ==================== INSTANT LIVE SEARCH (Click suggestion -> plays immediately!) ====================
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
            await Task.Delay(260, token);
            if (token.IsCancellationRequested) return;

            var (tracks, _) = await CoreBridge.SearchAsync(q, "songs");
            if (token.IsCancellationRequested) return;

            if (tracks is not null && tracks.Count > 0)
            {
                sender.ItemsSource = tracks.Take(7).ToList();
            }
            else
            {
                sender.ItemsSource = null;
            }
        }
        catch (TaskCanceledException) { }
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is TrackDto track)
        {
            // Click a song in the live dropdown -> immediately play it without leaving the current page!
            sender.Text = track.Title;
            sender.ItemsSource = null;
            _ = PlayTrackAsync(track, resetQueue: true);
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
    private void MainNavBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized || sender.SelectedItem is null) return;
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;

        if (sender.SelectedItem == NavHomeItem)
            _ = LoadHomeAsync();
        else if (sender.SelectedItem == NavExploreItem)
            _ = LoadExploreAsync();
        else if (sender.SelectedItem == NavLibraryItem)
            _ = LoadLibraryAsync();
    }

    private void SettingsNavButton_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsPage();
    }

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

    // ==================== PAGES: HOME, EXPLORE, LIBRARY, COLLECTION, SEARCH, SETTINGS ====================
    private async Task LoadHomeAsync()
    {
        _activePage = "home";
        PageHeaderTitle.Text = L10n.Get("home");
        BackButton.Visibility = Visibility.Collapsed;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        MainContentStack.Children.Clear();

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

        if (LibrarySubBar.SelectedItem == LibLikedItem)
        {
            if (lib.LikedTracks.Count == 0)
            {
                RenderEmptyMessage(L10n.Get("library_empty"));
                return;
            }
            MainContentStack.Children.Add(BuildPlayShuffleToolbar(lib.LikedTracks));
            RenderTrackListSection(null, lib.LikedTracks);
            return;
        }

        var items = LibrarySubBar.SelectedItem == LibAlbumsItem ? lib.Albums : lib.Playlists;
        if (items.Count == 0)
        {
            RenderEmptyMessage(L10n.Get("library_empty"));
            return;
        }

        // Responsive native Windows 11 Media Player GridView of user's own playlists / albums!
        var grid = new GridView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false
        };
        foreach (var item in items)
        {
            grid.Items.Add(BuildMediaCard(item, cardWidth: 164));
        }
        MainContentStack.Children.Add(grid);
    }

    private async Task OpenCollectionAsync(string browseId, string fallbackTitle)
    {
        if (_activePage is "home" or "explore" or "library")
            _previousPage = _activePage;

        _activePage = "collection";
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        LibrarySubBar.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Visible;
        PageHeaderTitle.Text = fallbackTitle;
        MainContentStack.Children.Clear();

        SetLoadingState(true);
        var (detail, err) = await CoreBridge.GetCollectionAsync(browseId);
        SetLoadingState(false, err);

        if (detail is null || _activePage != "collection") return;
        PageHeaderTitle.Text = detail.Title;

        // Collection Hero Header (Cover + Title + Subtitle + Play All / Shuffle & Play)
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

        if (detail.Tracks.Count > 0)
            infoStack.Children.Add(BuildPlayShuffleToolbar(detail.Tracks));

        Grid.SetColumn(cover, 0);
        Grid.SetColumn(infoStack, 1);
        heroGrid.Children.Add(cover);
        heroGrid.Children.Add(infoStack);

        MainContentStack.Children.Add(heroGrid);

        if (detail.Tracks.Count > 0)
            RenderTrackListSection(null, detail.Tracks, queueContext: detail.Tracks);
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

        // 1. Language Settings Card
        var langCombo = new ComboBox { Width = 220 };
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

        // 2. Audio Quality Settings Card
        var qualityCombo = new ComboBox { Width = 250 };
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

        // 3. Account Settings Card
        FrameworkElement accountControl;
        string accountDesc;
        if (_account.SignedIn)
        {
            accountDesc = string.IsNullOrEmpty(_account.AccountHandle)
                ? _account.AccountName
                : $"{_account.AccountName} ({_account.AccountHandle})";
            var signOutBtn = new Button { Content = L10n.Get("sign_out") };
            signOutBtn.Click += (_, _) =>
            {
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

        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 20,
            VerticalAlignment = VerticalAlignment.Center
        };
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

    // ==================== CAROUSELS WITH < > BUTTONS (ZERO HORIZONTAL SCROLLBAR!) ====================
    private void RenderExplore(ExploreDataDto data)
    {
        if (data.Moods.Count > 0)
        {
            MainContentStack.Children.Add(new TextBlock
            {
                Text = L10n.Get("moods_genres"),
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });

            var moodsGrid = new GridView
            {
                SelectionMode = ListViewSelectionMode.None,
                IsItemClickEnabled = true
            };
            foreach (var mood in data.Moods)
            {
                var card = new Grid
                {
                    Width = 178,
                    Height = 46,
                    Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6)
                };
                card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
                card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var stripe = new Border
                {
                    Background = new SolidColorBrush(ParseHexColor(mood.ColorHex)),
                    CornerRadius = new CornerRadius(6, 0, 0, 6)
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
                card.Children.Add(stripe);
                card.Children.Add(label);
                card.Tag = mood;
                moodsGrid.Items.Add(card);
            }
            moodsGrid.ItemClick += (_, args) =>
            {
                if (args.ClickedItem is FrameworkElement fe && fe.Tag is MoodChipDto m)
                    _ = OpenMoodAsync(m);
            };
            MainContentStack.Children.Add(moodsGrid);
        }

        RenderShelves(data.Shelves);
    }

    private void RenderShelves(List<ShelfDto> shelves)
    {
        foreach (var shelf in shelves)
        {
            if (shelf.Items.Count == 0) continue;

            var section = new StackPanel { Spacing = 10 };

            // Hidden horizontal scrollbar — navigated cleanly via sleek < and > buttons!
            var hScroll = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Padding = new Thickness(0, 2, 0, 4)
            };
            foreach (var item in shelf.Items.Take(20))
            {
                rowPanel.Children.Add(BuildMediaCard(item, cardWidth: 156));
            }
            hScroll.Content = rowPanel;

            // Shelf Header with Left < and Right > Carousel Navigation Buttons
            var headerGrid = new Grid();
            headerGrid.Children.Add(new TextBlock
            {
                Text = shelf.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"],
                VerticalAlignment = VerticalAlignment.Center
            });

            var navBtns = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var leftBtn = new Button
            {
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(16),
                Content = new FontIcon { Glyph = "\uE76B", FontSize = 12 }
            };
            leftBtn.Click += (_, _) =>
            {
                double target = Math.Max(0, hScroll.HorizontalOffset - 540);
                hScroll.ChangeView(target, null, null, disableAnimation: false);
            };
            var rightBtn = new Button
            {
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(16),
                Content = new FontIcon { Glyph = "\uE76C", FontSize = 12 }
            };
            rightBtn.Click += (_, _) =>
            {
                double target = Math.Min(hScroll.ScrollableWidth, hScroll.HorizontalOffset + 540);
                hScroll.ChangeView(target, null, null, disableAnimation: false);
            };
            navBtns.Children.Add(leftBtn);
            navBtns.Children.Add(rightBtn);
            headerGrid.Children.Add(navBtns);

            section.Children.Add(headerGrid);
            section.Children.Add(hScroll);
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
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        btn.Click += (_, _) =>
        {
            if (item.Kind == "track" && !string.IsNullOrEmpty(item.VideoId))
                _ = PlayTrackAsync(item.ToTrack(), resetQueue: true);
            else if (!string.IsNullOrEmpty(item.BrowseId))
                _ = OpenCollectionAsync(item.BrowseId, item.Title);
        };
        return btn;
    }

    private void RenderTrackListSection(string? heading, List<TrackDto> tracks, List<TrackDto>? queueContext = null)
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
                if (queueContext is not null)
                    PlayListAsQueue(queueContext, idx);
                else
                    _ = PlayTrackAsync(track, resetQueue: true);
            }));
        }
        MainContentStack.Children.Add(listPanel);
    }

    private Button BuildTrackRow(TrackDto track, Action onClick)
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
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        rowBtn.Click += (_, _) => onClick();
        return rowBtn;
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

    // ==================== PLAYBACK & ANIMATED SYNCED LYRICS ====================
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

        // Smooth, clean, elegant track-change animation!
        PlayTrackChangeAnimation();

        PlaybackErrorBar.IsOpen = false;
        UpdateSmtcMetadata(track);

        var playTask = CoreBridge.PlayAsync(track.VideoId, track.DurationSecs);
        var lyricsTask = LoadLyricsForTrackAsync(track);
        Task<List<TrackDto>>? upNextTask = resetQueue ? CoreBridge.GetUpNextAsync(track.VideoId) : null;

        var (_, playErr) = await playTask;
        if (!string.IsNullOrEmpty(playErr) && _currentTrack?.VideoId == track.VideoId)
        {
            PlaybackErrorBar.Message = playErr;
            PlaybackErrorBar.IsOpen = true;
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
                        FontSize = 15,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                        Margin = new Thickness(6, 2, 6, 2)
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
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var accentBar = new Border
            {
                Width = 3,
                CornerRadius = new CornerRadius(2),
                Background = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                Opacity = 0.0
            };
            var txt = new TextBlock
            {
                Text = line.Text,
                FontSize = 15,
                FontWeight = FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.65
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
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 7, 8, 7)
            };
            btn.Click += (_, _) =>
            {
                CoreBridge.Seek(timeTarget);
                if (_playbackStatus == "paused") CoreBridge.Resume();
            };

            LyricsLinesPanel.Children.Add(btn);
            _lyricControls.Add((btn, accentBar, txt));
        }
    }

    private void UpdateActiveLyricLine(double positionSecs)
    {
        double pos = positionSecs + 0.18;
        int active = -1;
        for (int i = 0; i < _syncedLines.Count; i++)
        {
            if (_syncedLines[i].TimeSecs <= pos) active = i;
            else break;
        }

        if (active == _activeLyricIndex) return;
        _activeLyricIndex = active;

        for (int i = 0; i < _lyricControls.Count; i++)
        {
            var (btn, bar, txt) = _lyricControls[i];
            if (i == active)
            {
                txt.FontSize = 19;
                txt.FontWeight = FontWeights.Bold;
                txt.Opacity = 1.0;
                bar.Opacity = 1.0;
                btn.Background = (Brush)Application.Current.Resources["SubtleFillColorSecondaryBrush"];
            }
            else if (i < active)
            {
                txt.FontSize = 15;
                txt.FontWeight = FontWeights.Normal;
                txt.Opacity = 0.34;
                bar.Opacity = 0.0;
                btn.Background = new SolidColorBrush(Colors.Transparent);
            }
            else
            {
                txt.FontSize = 15;
                txt.FontWeight = FontWeights.Medium;
                txt.Opacity = 0.66;
                bar.Opacity = 0.0;
                btn.Background = new SolidColorBrush(Colors.Transparent);
            }
        }

        if (active >= 0 && active < _lyricControls.Count && LyricsStage.Visibility == Visibility.Visible)
        {
            var activeBtn = _lyricControls[active].Button;
            try
            {
                var transform = activeBtn.TransformToVisual(LyricsLinesPanel);
                var pt = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                double targetY = Math.Max(0, pt.Y - (LyricsScrollViewer.ViewportHeight * 0.36));
                LyricsScrollViewer.ChangeView(null, targetY, null, disableAnimation: false);
            }
            catch { }
        }
    }

    // ==================== PLAYER CONTROLS ====================
    private void PlayerModeBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized) return;
        CoverStage.Visibility = sender.SelectedItem == ModeCoverItem ? Visibility.Visible : Visibility.Collapsed;
        LyricsStage.Visibility = sender.SelectedItem == ModeLyricsItem ? Visibility.Visible : Visibility.Collapsed;
        QueueStage.Visibility = sender.SelectedItem == ModeQueueItem ? Visibility.Visible : Visibility.Collapsed;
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
        if (_playbackStatus == "playing") CoreBridge.Pause();
        else if (_playbackStatus == "paused") CoreBridge.Resume();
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
            CoreBridge.Pause();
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
            CoreBridge.Seek(0);
            SeekSlider.Value = 0;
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
            CoreBridge.Seek(SeekSlider.Value);
            CurrentTimeText.Text = FormatTime(SeekSlider.Value);
        }
    }

    private void SeekSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return;
        if (_isDraggingSeek) CurrentTimeText.Text = FormatTime(e.NewValue);
    }

    private void VolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized || VolumePercentText is null) return;
        _volume = e.NewValue;
        _isMuted = _volume <= 0.5;
        VolumePercentText.Text = $"{(int)Math.Round(_volume)}%";
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        CoreBridge.SetVolume((float)(_volume / 100.0));
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _isMuted = !_isMuted;
        VolumeIcon.Glyph = _isMuted ? "\uE74F" : "\uE767";
        CoreBridge.SetVolume(_isMuted ? 0f : (float)(_volume / 100.0));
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
