using Xunit;

namespace Melos.Tests;

public class LocalizationTests
{
    private static readonly string[] RequiredKeys =
    [
        "home", "explore", "library", "settings", "player", "lyrics", "queue",
        "search_placeholder", "sign_in", "sign_out", "not_playing", "select_song",
        "lyrics_empty", "lyrics_not_found", "up_next", "shuffle", "prev", "play_pause",
        "next", "repeat_off", "repeat_all", "repeat_one", "filter_songs", "filter_all",
        "filter_albums", "filter_playlists", "moods_genres", "playlists", "albums",
        "liked_songs", "play_all", "shuffle_play", "settings_language", "settings_quality",
        "q_max", "q_high", "q_normal", "q_low", "ctx_play_now", "ctx_play_next",
        "ctx_add_queue", "ctx_add_playlist", "ctx_remove_playlist", "ctx_remove_queue",
        "new_playlist", "edit_playlist", "delete_playlist", "removed_from_playlist",
        "settings_close_to_tray", "settings_close_to_tray_desc", "toggle_on", "toggle_off",
        "tray_open", "tray_play", "tray_pause", "tray_exit"
    ];

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    [InlineData("pt")]
    public void AllKeysExistAndAreTranslated(string lang)
    {
        L10n.Lang = lang;
        foreach (var key in RequiredKeys)
        {
            var val = L10n.Get(key);
            Assert.False(string.IsNullOrWhiteSpace(val), $"Missing key '{key}' in '{lang}'");
            Assert.NotEqual(key, val);
        }
    }

    [Fact]
    public void NoSpanglishInNavigationTabs()
    {
        L10n.Lang = "es";
        Assert.Equal("Inicio", L10n.Get("home"));
        Assert.Equal("Explorar", L10n.Get("explore"));
        Assert.Equal("Biblioteca", L10n.Get("library"));
        Assert.Equal("Reproductor", L10n.Get("player"));

        L10n.Lang = "en";
        Assert.Equal("Home", L10n.Get("home"));
        Assert.Equal("Explore", L10n.Get("explore"));
        Assert.Equal("Library", L10n.Get("library"));
        Assert.Equal("Player", L10n.Get("player"));

        L10n.Lang = "pt";
        Assert.Equal("Início", L10n.Get("home"));
        Assert.Equal("Explorar", L10n.Get("explore"));
        Assert.Equal("Biblioteca", L10n.Get("library"));
        Assert.Equal("Reprodutor", L10n.Get("player"));
    }
}

public class AudioQualityHelperTests
{
    [Theory]
    [InlineData(true, "max", true)]
    [InlineData(true, "MAX", true)]
    [InlineData(false, "max", false)]
    [InlineData(true, "high", false)]
    [InlineData(true, "normal", false)]
    [InlineData(true, "low", false)]
    public void RoutesPremiumMaxAudioCorrectly(bool signedIn, string quality, bool expected)
    {
        Assert.Equal(expected, AudioQualityHelper.ShouldUsePremiumMaxAudio(signedIn, quality));
    }

    [Theory]
    [InlineData("774 (opus)", "Opus 256 kbps", 256)]
    [InlineData("141 (mp4a.40.2)", "AAC 256 kbps", 256)]
    [InlineData("251 (opus)", "Opus 160 kbps", 160)]
    [InlineData("140 (mp4a.40.2)", "AAC 128 kbps", 128)]
    [InlineData("250 (opus)", "Opus 70 kbps", 70)]
    [InlineData("139 (mp4a.40.5)", "AAC 48 kbps", 48)]
    [InlineData("18 (mp4)", "AAC 128 kbps", 128)]
    [InlineData("", "", 0)]
    public void ParsesStatsForNerdsAudioFormat(string afmt, string expectedLabel, int expectedKbps)
    {
        Assert.Equal(expectedLabel, AudioQualityHelper.ParseAudioFormatLabel(afmt));
        Assert.Equal(expectedKbps, AudioQualityHelper.ParseBitrateKbps(afmt));
    }
}

public class CoreBridgeIntegrationTests
{
    [Fact]
    public async Task RustBridge_SearchHomeExploreLyrics_EndToEnd()
    {
        CoreBridge.Init();

        var settings = CoreBridge.GetSettings();
        Assert.False(string.IsNullOrWhiteSpace(settings.Language));
        Assert.False(string.IsNullOrWhiteSpace(settings.AudioQuality));

        var (tracks, searchErr) = await CoreBridge.SearchAsync("Daft Punk Instant Crush", "songs");
        Assert.Null(searchErr);
        Assert.NotNull(tracks);
        Assert.NotEmpty(tracks!);

        var (albums, albumErr) = await CoreBridge.SearchAsync("Daft Punk Random Access Memories", "albums");
        Assert.Null(albumErr);
        Assert.NotNull(albums);
        Assert.Contains(albums!, a => !string.IsNullOrEmpty(a.BrowseId));

        var (playlists, plErr) = await CoreBridge.SearchAsync("chill lofi", "playlists");
        Assert.Null(plErr);
        Assert.NotNull(playlists);
        Assert.Contains(playlists!, p => !string.IsNullOrEmpty(p.BrowseId));

        var (home, homeErr) = await CoreBridge.GetHomeAsync();
        Assert.Null(homeErr);
        Assert.NotNull(home);
        Assert.True(home!.Count >= 4, $"Expected >= 4 Home shelves, got {home.Count}");

        var (explore, expErr) = await CoreBridge.GetExploreAsync();
        Assert.Null(expErr);
        Assert.NotNull(explore);
        Assert.NotEmpty(explore!.Moods);
        Assert.NotEmpty(explore.Shelves);

        var lyrics = await CoreBridge.GetLyricsAsync("khnokW3Mw24", "Instant Crush", "Daft Punk", 337.0);
        Assert.Equal("Synced", lyrics.Kind);
    }

    [Fact]
    public void QueueHelper_PlayDifferentPlaylist_FiltersUnplayableAndMapsStartIndex()
    {
        var salsaPlaylist = new List<TrackDto>
        {
            new("", null, "Unavailable Track", "Unknown", null, 0, "", "", "", false),
            new("salsa_1", null, "Llorarás", "Oscar D'León", null, 230, "3:50", "", "", false),
            new("   ", null, "Region Locked", "Unknown", null, 0, "", "", "", false),
            new("salsa_2", null, "Pedro Navaja", "Rubén Blades", null, 441, "7:21", "", "", false),
        };

        // Clicking Play All (index 0) skips unavailable track and starts at salsa_1
        var (playable0, start0) = QueueHelper.BuildPlayableQueue(salsaPlaylist, 0, t => t.VideoId);
        Assert.Equal(2, playable0.Count);
        Assert.Equal(0, start0);
        Assert.Equal("salsa_1", playable0[start0].VideoId);

        // Clicking track at original index 3 (salsa_2) maps cleanly to playable index 1
        var (playable3, start3) = QueueHelper.BuildPlayableQueue(salsaPlaylist, 3, t => t.VideoId);
        Assert.Equal(1, start3);
        Assert.Equal("salsa_2", playable3[start3].VideoId);

        // Previous playing track from another playlist returns -1 via FindTrackIndex,
        // while the new target track resolves cleanly to its exact index
        Assert.Equal(-1, QueueHelper.FindTrackIndex(playable0, "other_song_id", t => t.VideoId));
        Assert.Equal(0, QueueHelper.FindTrackIndex(playable0, playable0[start0].VideoId, t => t.VideoId));
    }

    [Fact]
    public void QueueHelper_EmptyOrAllUnplayable_ReturnsEmptyAndMinusOne()
    {
        var unplayable = new List<TrackDto>
        {
            new("", null, "Missing", "A", null, 0, "", "", "", false)
        };
        var (playable, start) = QueueHelper.BuildPlayableQueue(unplayable, 0, t => t.VideoId);
        Assert.Empty(playable);
        Assert.Equal(-1, start);
    }

    [Fact]
    public void QueueHelper_NextAndPrevBounds_NeverOutOfRange()
    {
        Assert.Equal(-1, QueueHelper.ComputeNextIndex(0, -1, false, 0, _ => 0));
        Assert.Equal(0, QueueHelper.ComputeNextIndex(5, -1, false, 0, _ => 0));
        Assert.Equal(2, QueueHelper.ComputeNextIndex(5, 1, false, 0, _ => 0));
        Assert.Equal(-1, QueueHelper.ComputeNextIndex(5, 4, false, 0, _ => 0));
        Assert.Equal(0, QueueHelper.ComputeNextIndex(5, 4, false, 1, _ => 0));
        // Shuffle avoids repeating currentIndex when count > 1
        Assert.Equal(2, QueueHelper.ComputeNextIndex(5, 1, true, 0, _ => 1));

        Assert.Equal(-1, QueueHelper.ComputePrevIndex(0, 0, 0));
        Assert.Equal(0, QueueHelper.ComputePrevIndex(5, -1, 0));
        Assert.Equal(4, QueueHelper.ComputePrevIndex(5, 0, 1));
        Assert.Equal(2, QueueHelper.ComputePrevIndex(5, 3, 0));

        // Deterministic next-track RAM preload peek
        Assert.Equal(1, QueueHelper.PeekNextTrackIndex(5, 0, shuffle: false, repeatMode: 0));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(5, 4, shuffle: false, repeatMode: 0));
        Assert.Equal(0, QueueHelper.PeekNextTrackIndex(5, 4, shuffle: false, repeatMode: 1));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(5, 1, shuffle: true, repeatMode: 0));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(5, 1, shuffle: false, repeatMode: 2));
        Assert.Equal(-1, QueueHelper.PeekNextTrackIndex(1, 0, shuffle: false, repeatMode: 1));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void WheelScrollMath_ClientToDip_IsExactAcrossAllDpiScales(double dpiScale)
    {
        double xamlW = 1340.0;
        double xamlH = 840.0;
        int clientW = (int)Math.Round(xamlW * dpiScale);
        int clientH = (int)Math.Round(xamlH * dpiScale);

        // Right-panel center (900, 420 DIPs) scaled by DPI must map back to exact (900, 420) DIPs
        var (rx, ry) = WheelScrollMath.ClientToDip(
            (int)Math.Round(900.0 * dpiScale),
            (int)Math.Round(420.0 * dpiScale),
            clientW, clientH, xamlW, xamlH);
        Assert.InRange(rx, 899.0, 901.0);
        Assert.InRange(ry, 419.0, 421.0);

        // Left-panel center (200, 420 DIPs) must map back to exact (200, 420) DIPs
        var (lx, ly) = WheelScrollMath.ClientToDip(
            (int)Math.Round(200.0 * dpiScale),
            (int)Math.Round(420.0 * dpiScale),
            clientW, clientH, xamlW, xamlH);
        Assert.InRange(lx, 199.0, 201.0);
        Assert.InRange(ly, 419.0, 421.0);
    }

    [Fact]
    public void WheelScrollMath_AccumulatesAndReversesCleanly()
    {
        // Fast scroll down accumulates smoothly
        double y1 = WheelScrollMath.ComputeNextOffset(0, 0, 500, -120, 1000, 100);
        Assert.Equal(100, y1);
        double y2 = WheelScrollMath.ComputeNextOffset(20, y1, 40, -120, 1000, 100);
        Assert.Equal(200, y2);

        // Immediate direction reversal starts from live offset instead of overshooting
        double yRev = WheelScrollMath.ComputeNextOffset(120, 200, 40, 120, 1000, 100);
        Assert.Equal(20, yRev);

        // Clamps cleanly at 0 and maxScroll
        Assert.Equal(0, WheelScrollMath.ComputeNextOffset(20, 20, 500, 240, 1000, 100));
        Assert.Equal(1000, WheelScrollMath.ComputeNextOffset(950, 950, 500, -240, 1000, 100));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public void TrayHelper_ShouldHideToTray_RespectsSettingAndExplicitExit(
        bool closeToTrayEnabled, bool isExplicitExit, bool expectedHide)
    {
        Assert.Equal(expectedHide, TrayHelper.ShouldHideToTray(closeToTrayEnabled, isExplicitExit));
    }

    [Fact]
    public void TrayHelper_FormatTooltip_FormatsAndClampsToWin32Limit()
    {
        Assert.Equal("Melos", TrayHelper.FormatTooltip(null, null));
        Assert.Equal("Melos", TrayHelper.FormatTooltip("   ", "Artist"));
        Assert.Equal("Melos — Instant Crush", TrayHelper.FormatTooltip("Instant Crush", ""));
        Assert.Equal("Melos — Instant Crush · Daft Punk", TrayHelper.FormatTooltip("Instant Crush", "Daft Punk"));

        string longTitle = new string('A', 200);
        string tooltip = TrayHelper.FormatTooltip(longTitle, "Artist");
        Assert.Equal(TrayHelper.MaxTooltipLength, tooltip.Length);
        Assert.EndsWith("…", tooltip);
    }

    [Fact]
    public void CoreBridge_CloseToTraySetting_PersistsAcrossSaveAndLoad()
    {
        CoreBridge.Init();
        var original = CoreBridge.GetSettings();
        try
        {
            var disabled = CoreBridge.SaveSettings(original with { CloseToTray = false });
            Assert.False(disabled.CloseToTray);
            Assert.False(CoreBridge.GetSettings().CloseToTray);

            var enabled = CoreBridge.SaveSettings(original with { CloseToTray = true });
            Assert.True(enabled.CloseToTray);
            Assert.True(CoreBridge.GetSettings().CloseToTray);
        }
        finally
        {
            CoreBridge.SaveSettings(original);
        }
    }
}
