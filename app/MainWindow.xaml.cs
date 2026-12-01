using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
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
    private bool _inSearchView;

    // Cached feeds for instant tab switching
    private List<ShelfDto>? _homeCache;
    private ExploreDataDto? _exploreCache;
    private List<ShelfDto>? _libraryCache;
    private AccountInfoDto _account = new(false, "", "", null, false);

    // Synced lyrics state
    private List<LyricLineDto> _syncedLines = new();
    private readonly List<(Button Button, Border AccentBar, TextBlock Text)> _lyricControls = new();
    private int _activeLyricIndex = -1;

    // Windows 11 native SMTC
    private SystemMediaTransportControls? _smtc;

    public MainWindow()
    {
        this.InitializeComponent();

        // 1. Authentic Windows 11 Mica Alt + Integrated Tall TitleBar
        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.Resize(new SizeInt32(1280, 820));

        // 2. Initialize Rust Core Engine
        CoreBridge.Init();
        QueueListView.ItemsSource = _queue;

        // Wire handledEventsToo for Slider so clicking or dragging anywhere on the seek bar works cleanly
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        _initialized = true;

        // 3. Hook native Windows 11 System Media Transport Controls (SMTC)
        InitializeSmtc();

        // 4. Load saved DPAPI session & immediately load real Home feed (zero filler!)
        _account = CoreBridge.GetAccount();
        UpdateAccountUi();
        _ = LoadHomeAsync();

        // 5. 30 FPS lightweight playback & animated synced lyrics poll timer
        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _pollTimer.Tick += PollTimer_Tick;
        _pollTimer.Start();

        Closed += (_, _) =>
        {
            _pollTimer.Stop();
            CoreBridge.Stop();
        };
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
        catch
        {
            // Non-fatal if SMTC unavailable in current host session
        }
    }

    private void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play:
                    CoreBridge.Resume();
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    CoreBridge.Pause();
                    break;
                case SystemMediaTransportControlsButton.Next:
                    PlayNextTrack();
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    PlayPrevTrack();
                    break;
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
            if (_repeatMode == 2) // Repeat One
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

        if (_account.SignedIn && _account.IsPremium)
        {
            AdStatusPillText.Text = "Premium";
            AdStatusPill.Visibility = Visibility.Visible;
        }
        else if (snap.HasAds)
        {
            AdStatusPillText.Text = "Cuenta gratuita";
            AdStatusPill.Visibility = Visibility.Visible;
        }
        else
        {
            AdStatusPill.Visibility = Visibility.Collapsed;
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

    // ==================== AUTOMATIC GOOGLE SIGN-IN / SIGN-OUT ====================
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

            PremiumBadge.Visibility = Visibility.Visible;
            PremiumBadgeText.Text = _account.IsPremium ? "Premium" : "Gratis";

            // Attach native Windows 11 MenuFlyout for signed-in user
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
                Text = "Actualizar contenido",
                Icon = new FontIcon { Glyph = "\uE72C" }
            };
            refreshItem.Click += (_, _) =>
            {
                _homeCache = null;
                _exploreCache = null;
                _libraryCache = null;
                ReloadActiveTab();
            };
            var signOutItem = new MenuFlyoutItem
            {
                Text = "Cerrar sesión",
                Icon = new FontIcon { Glyph = "\uF3B1" }
            };
            signOutItem.Click += (_, _) =>
            {
                CoreBridge.SignOut();
                _account = new AccountInfoDto(false, "", "", null, false);
                _homeCache = null;
                _libraryCache = null;
                UpdateAccountUi();
                ReloadActiveTab();
            };

            flyout.Items.Add(infoItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(refreshItem);
            flyout.Items.Add(signOutItem);
            AccountButton.Flyout = flyout;
        }
        else
        {
            AccountLabel.Text = "Iniciar sesión";
            AccountAvatar.ProfilePicture = null;
            AccountAvatar.DisplayName = "";
            AccountAvatar.Initials = "";
            PremiumBadge.Visibility = Visibility.Collapsed;
            AccountButton.Flyout = null;
        }
    }

    private void AccountButton_Click(object sender, RoutedEventArgs e)
    {
        if (_account.SignedIn) return; // MenuFlyout opens automatically
        OpenAutomaticSignIn();
    }

    private void OpenAutomaticSignIn()
    {
        var signInWin = new SignInWindow();
        signInWin.CookiesCaptured += async cookieHeader =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                AccountLabel.Text = "Verificando...";
            });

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
                    ReloadActiveTab();
                }
                else
                {
                    UpdateAccountUi();
                    ContentErrorBar.Title = "No se pudo iniciar sesión";
                    ContentErrorBar.Message = err ?? "Intenta iniciar sesión de nuevo.";
                    ContentErrorBar.IsOpen = true;
                }
            });
        };
        signInWin.Activate();
    }

    // ==================== NAVIGATION & SEARCH ====================
    private void MainNavBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_initialized || sender.SelectedItem is null) return;
        _inSearchView = false;
        SearchFilterBar.Visibility = Visibility.Collapsed;

        if (sender.SelectedItem == NavHomeItem)
            _ = LoadHomeAsync();
        else if (sender.SelectedItem == NavExploreItem)
            _ = LoadExploreAsync();
        else if (sender.SelectedItem == NavLibraryItem)
            _ = LoadLibraryAsync();
    }

    private void ReloadActiveTab()
    {
        if (_inSearchView && !string.IsNullOrWhiteSpace(_currentSearchQuery))
        {
            _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter);
            return;
        }
        if (MainNavBar.SelectedItem == NavExploreItem)
            _ = LoadExploreAsync();
        else if (MainNavBar.SelectedItem == NavLibraryItem)
            _ = LoadLibraryAsync();
        else
            _ = LoadHomeAsync();
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var q = args.QueryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(q)) return;
        _currentSearchQuery = q;
        _ = ExecuteSearchAsync(q, _currentSearchFilter);
    }

    private void SearchFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem item && item.Tag is string tag)
        {
            _currentSearchFilter = tag;
            if (_inSearchView && !string.IsNullOrWhiteSpace(_currentSearchQuery))
            {
                _ = ExecuteSearchAsync(_currentSearchQuery, _currentSearchFilter);
            }
        }
    }

    private void SetLoadingState(bool loading, string? error = null)
    {
        ContentLoadingRing.IsActive = loading;
        ContentLoadingRing.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        if (!string.IsNullOrEmpty(error))
        {
            ContentErrorBar.Title = "Error de conexión";
            ContentErrorBar.Message = error;
            ContentErrorBar.IsOpen = true;
        }
        else
        {
            ContentErrorBar.IsOpen = false;
        }
    }

    private async Task LoadHomeAsync()
    {
        PageHeaderTitle.Text = "Home";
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
            if (!_inSearchView && MainNavBar.SelectedItem == NavHomeItem)
                RenderShelves(shelves);
        }
    }

    private async Task LoadExploreAsync()
    {
        PageHeaderTitle.Text = "Explorar";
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
            if (!_inSearchView && MainNavBar.SelectedItem == NavExploreItem)
                RenderExplore(data);
        }
    }

    private async Task LoadLibraryAsync()
    {
        PageHeaderTitle.Text = "Librería";
        MainContentStack.Children.Clear();

        if (!_account.SignedIn)
        {
            var signInCard = new Border
            {
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(20)
            };
            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(new TextBlock
            {
                Text = "Conecta tu cuenta de YouTube Music",
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });
            stack.Children.Add(new TextBlock
            {
                Text = "Inicia sesión para ver tus playlists, álbumes guardados y canciones que te gustan.",
                Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
            });
            var btn = new Button
            {
                Content = "Iniciar sesión con Google",
                Style = (Style)Application.Current.Resources["AccentButtonStyle"],
                Margin = new Thickness(0, 4, 0, 0)
            };
            btn.Click += (_, _) => OpenAutomaticSignIn();
            stack.Children.Add(btn);
            signInCard.Child = stack;
            MainContentStack.Children.Add(signInCard);

            if (_recentTracks.Count > 0)
            {
                RenderTrackListSection("Escuchado en esta sesión", _recentTracks);
            }
            return;
        }

        if (_libraryCache is not null)
        {
            RenderShelves(_libraryCache);
            if (_recentTracks.Count > 0)
                RenderTrackListSection("Escuchado recientemente", _recentTracks);
            return;
        }

        SetLoadingState(true);
        var (shelves, err) = await CoreBridge.GetLibraryAsync();
        SetLoadingState(false, err);
        if (shelves is not null)
        {
            _libraryCache = shelves;
            if (!_inSearchView && MainNavBar.SelectedItem == NavLibraryItem)
            {
                if (shelves.Count > 0)
                    RenderShelves(shelves);
                if (_recentTracks.Count > 0)
                    RenderTrackListSection("Escuchado recientemente", _recentTracks);
            }
        }
    }

    private async Task ExecuteSearchAsync(string query, string filter)
    {
        _inSearchView = true;
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Visible;
        PageHeaderTitle.Text = $"Resultados para \"{query}\"";
        MainContentStack.Children.Clear();

        SetLoadingState(true);
        var (tracks, err) = await CoreBridge.SearchAsync(query, filter);
        SetLoadingState(false, err);

        if (tracks is not null)
        {
            if (tracks.Count == 0)
            {
                MainContentStack.Children.Add(new TextBlock
                {
                    Text = "No se encontraron resultados.",
                    Style = (Style)Application.Current.Resources["BodyTextBlockStyle"],
                    Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"]
                });
            }
            else
            {
                RenderTrackListSection(null, tracks);
            }
        }
    }

    private async Task OpenMoodAsync(MoodChipDto mood)
    {
        _inSearchView = true;
        MainNavBar.SelectedItem = null;
        SearchFilterBar.Visibility = Visibility.Collapsed;
        PageHeaderTitle.Text = mood.Title;
        MainContentStack.Children.Clear();

        SetLoadingState(true);
        var (shelves, err) = !string.IsNullOrEmpty(mood.BrowseId)
            ? await CoreBridge.BrowseAsync(mood.BrowseId, mood.Params)
            : (null, null);

        if (shelves is not null && shelves.Count > 0)
        {
            SetLoadingState(false);
            RenderShelves(shelves);
            return;
        }

        // Fallback to searching mood title if browse returned playlists-only
        var (tracks, searchErr) = await CoreBridge.SearchAsync($"{mood.Title} music", "songs");
        SetLoadingState(false, searchErr ?? err);
        if (tracks is not null)
            RenderTrackListSection(mood.Title, tracks);
    }

    // ==================== NATIVE FLUENT UI RENDERING ====================
    private void RenderExplore(ExploreDataDto data)
    {
        if (data.Moods.Count > 0)
        {
            MainContentStack.Children.Add(new TextBlock
            {
                Text = "Estados de ánimo y géneros",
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
                    Width = 176,
                    Height = 48,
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
            if (shelf.Tracks.Count == 0) continue;

            var section = new StackPanel { Spacing = 10 };
            section.Children.Add(new TextBlock
            {
                Text = shelf.Title,
                Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"]
            });

            var hScroll = new ScrollViewer
            {
                HorizontalScrollMode = ScrollMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            var rowPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
                Padding = new Thickness(0, 0, 0, 8)
            };

            foreach (var track in shelf.Tracks.Take(16))
            {
                rowPanel.Children.Add(BuildTrackCard(track));
            }

            hScroll.Content = rowPanel;
            section.Children.Add(hScroll);
            MainContentStack.Children.Add(section);
        }
    }

    private Button BuildTrackCard(TrackDto track)
    {
        var imgUrl = !string.IsNullOrEmpty(track.HighResThumbnailUrl)
            ? track.HighResThumbnailUrl
            : track.ThumbnailUrl;

        var coverBorder = new Border
        {
            Width = 148,
            Height = 148,
            CornerRadius = new CornerRadius(6),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorSecondaryBrush"]
        };
        if (Uri.TryCreate(imgUrl, UriKind.Absolute, out var uri))
        {
            coverBorder.Child = new Image
            {
                Source = new BitmapImage(uri) { DecodePixelWidth = 200 },
                Stretch = Stretch.UniformToFill
            };
        }

        var content = new StackPanel { Width = 148, Spacing = 6 };
        content.Children.Add(coverBorder);
        content.Children.Add(new TextBlock
        {
            Text = track.Title,
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        content.Children.Add(new TextBlock
        {
            Text = track.Artist,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var btn = new Button
        {
            Content = content,
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1)
        };
        btn.Click += (_, _) => _ = PlayTrackAsync(track, resetQueue: true);
        return btn;
    }

    private void RenderTrackListSection(string? heading, List<TrackDto> tracks)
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
        foreach (var track in tracks)
        {
            listPanel.Children.Add(BuildTrackRow(track));
        }
        MainContentStack.Children.Add(listPanel);
    }

    private Button BuildTrackRow(TrackDto track)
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
        rowBtn.Click += (_, _) => _ = PlayTrackAsync(track, resetQueue: true);
        return rowBtn;
    }

    // ==================== PLAYBACK & ANIMATED SYNCED LYRICS ====================
    private async Task PlayTrackAsync(TrackDto track, bool resetQueue)
    {
        _currentTrack = track;
        _durationSecs = track.DurationSecs > 0 ? track.DurationSecs : 1;
        SeekSlider.Maximum = _durationSecs;
        SeekSlider.Value = 0;
        CurrentTimeText.Text = "0:00";
        TotalTimeText.Text = track.DurationText.Length > 0 ? track.DurationText : FormatTime(_durationSecs);

        // Track recent history
        _recentTracks.RemoveAll(t => t.VideoId == track.VideoId);
        _recentTracks.Insert(0, track);
        if (_recentTracks.Count > 20) _recentTracks.RemoveAt(20);

        if (resetQueue)
        {
            _queue.Clear();
            _queue.Add(track);
            _queueIndex = 0;
            QueueListView.SelectedIndex = 0;
            QueueHeaderText.Text = "A continuación (1)";
        }

        // Update left player visuals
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

        PlaybackErrorBar.IsOpen = false;
        UpdateSmtcMetadata(track);

        // Kick off playback, synced lyrics, and Up Next radio in parallel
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
                QueueHeaderText.Text = $"A continuación ({_queue.Count})";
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
            LyricsEmptyText.Text = "Pista instrumental";
            LyricsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        LyricsEmptyText.Text = "No hay letras disponibles para esta pista.";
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

        // Smooth native DirectComposition scroll to center the active lyric line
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
        if (_playbackStatus == "playing")
            CoreBridge.Pause();
        else if (_playbackStatus == "paused")
            CoreBridge.Resume();
        else if (_currentTrack is not null)
            _ = PlayTrackAsync(_currentTrack, resetQueue: false);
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

    private void ShuffleButton_Click(object sender, RoutedEventArgs e)
    {
        _shuffle = ShuffleButton.IsChecked == true;
    }

    private void RepeatButton_Click(object sender, RoutedEventArgs e)
    {
        _repeatMode = (_repeatMode + 1) % 3;
        RepeatButton.IsChecked = _repeatMode != 0;
        RepeatIcon.Glyph = _repeatMode == 2 ? "\uE8ED" : "\uE8EE";
        ToolTipService.SetToolTip(RepeatButton, _repeatMode switch
        {
            1 => "Repetir todo",
            2 => "Repetir una",
            _ => "Repetir desactivado"
        });
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingSeek = true;
    }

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
        if (_isDraggingSeek)
        {
            CurrentTimeText.Text = FormatTime(e.NewValue);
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
