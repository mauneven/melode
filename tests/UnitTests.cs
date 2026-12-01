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
        "new_playlist", "edit_playlist", "delete_playlist", "removed_from_playlist"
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
}
