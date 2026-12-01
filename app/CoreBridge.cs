using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Melos;

public record TrackDto(
    [property: JsonPropertyName("video_id")] string VideoId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("album")] string? Album,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("duration_text")] string DurationText,
    [property: JsonPropertyName("thumbnail_url")] string ThumbnailUrl,
    [property: JsonPropertyName("high_res_thumbnail_url")] string HighResThumbnailUrl,
    [property: JsonPropertyName("is_explicit")] bool IsExplicit
)
{
    public string Subtitle => string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist} • {Album}";
}

public record ShelfDto(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("tracks")] List<TrackDto> Tracks
);

public record MoodChipDto(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("color_hex")] string ColorHex,
    [property: JsonPropertyName("browse_id")] string BrowseId,
    [property: JsonPropertyName("params")] string Params
);

public record ExploreDataDto(
    [property: JsonPropertyName("moods")] List<MoodChipDto> Moods,
    [property: JsonPropertyName("shelves")] List<ShelfDto> Shelves
);

public record AudioStreamDto(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("bitrate_kbps")] uint BitrateKbps,
    [property: JsonPropertyName("itag")] uint Itag,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("has_ads")] bool HasAds
);

public record LyricLineDto(
    [property: JsonPropertyName("time_secs")] double TimeSecs,
    [property: JsonPropertyName("text")] string Text
);

public record LyricsPayloadDto(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("data")] JsonElement? Data
);

public record AccountInfoDto(
    [property: JsonPropertyName("signed_in")] bool SignedIn,
    [property: JsonPropertyName("account_name")] string AccountName,
    [property: JsonPropertyName("account_handle")] string AccountHandle,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    [property: JsonPropertyName("is_premium")] bool IsPremium
);

public record PlaybackSnapshotDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("position_secs")] double PositionSecs,
    [property: JsonPropertyName("duration_secs")] double DurationSecs,
    [property: JsonPropertyName("track_ended")] bool TrackEnded,
    [property: JsonPropertyName("bitrate_kbps")] uint BitrateKbps,
    [property: JsonPropertyName("has_ads")] bool HasAds,
    [property: JsonPropertyName("error")] string? Error
);

public record FfiEnvelope<T>(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("data")] T? Data,
    [property: JsonPropertyName("error")] string? Error
);

public static class CoreBridge
{
    private const string DllName = "melos_core.dll";

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_init();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_free_string(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_search([MarshalAs(UnmanagedType.LPUTF8Str)] string query, [MarshalAs(UnmanagedType.LPUTF8Str)] string filter);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_get_home();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_get_explore();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_browse([MarshalAs(UnmanagedType.LPUTF8Str)] string browseId, [MarshalAs(UnmanagedType.LPUTF8Str)] string @params);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_get_library();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_play([MarshalAs(UnmanagedType.LPUTF8Str)] string videoId, double durationHint);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_get_up_next([MarshalAs(UnmanagedType.LPUTF8Str)] string videoId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_get_lyrics(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string videoId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string title,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string artist,
        double durationSecs);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_playback_state();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_pause();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_resume();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_stop();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_seek(double seconds);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_set_volume(float volume);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_get_account();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr melos_sign_in_cookies([MarshalAs(UnmanagedType.LPUTF8Str)] string cookieHeader);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void melos_sign_out();

    private static string ConsumeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "{}";
        try
        {
            return Marshal.PtrToStringUTF8(ptr) ?? "{}";
        }
        finally
        {
            melos_free_string(ptr);
        }
    }

    private static (T? Data, string? Error) Unwrap<T>(IntPtr ptr)
    {
        var json = ConsumeString(ptr);
        var env = JsonSerializer.Deserialize<FfiEnvelope<T>>(json);
        if (env is null) return (default, "Error interno leyendo respuesta de Rust");
        return env.Ok ? (env.Data, null) : (default, env.Error ?? "Error desconocido");
    }

    public static void Init() => melos_init();
    public static void Pause() => melos_pause();
    public static void Resume() => melos_resume();
    public static void Stop() => melos_stop();
    public static void Seek(double seconds) => melos_seek(seconds);
    public static void SetVolume(float volume) => melos_set_volume(volume);
    public static void SignOut() => melos_sign_out();

    public static PlaybackSnapshotDto GetPlaybackState()
    {
        var (data, _) = Unwrap<PlaybackSnapshotDto>(melos_playback_state());
        return data ?? new PlaybackSnapshotDto("stopped", 0, 0, false, 0, false, null);
    }

    public static AccountInfoDto GetAccount()
    {
        var (data, _) = Unwrap<AccountInfoDto>(melos_get_account());
        return data ?? new AccountInfoDto(false, "", "", null, false);
    }

    public static Task<(List<TrackDto>? Data, string? Error)> SearchAsync(string query, string filter) =>
        Task.Run(() => Unwrap<List<TrackDto>>(melos_search(query, filter)));

    public static Task<(List<ShelfDto>? Data, string? Error)> GetHomeAsync() =>
        Task.Run(() => Unwrap<List<ShelfDto>>(melos_get_home()));

    public static Task<(ExploreDataDto? Data, string? Error)> GetExploreAsync() =>
        Task.Run(() => Unwrap<ExploreDataDto>(melos_get_explore()));

    public static Task<(List<ShelfDto>? Data, string? Error)> BrowseAsync(string browseId, string @params) =>
        Task.Run(() => Unwrap<List<ShelfDto>>(melos_browse(browseId, @params)));

    public static Task<(List<ShelfDto>? Data, string? Error)> GetLibraryAsync() =>
        Task.Run(() => Unwrap<List<ShelfDto>>(melos_get_library()));

    public static Task<(AudioStreamDto? Data, string? Error)> PlayAsync(string videoId, double durationHint) =>
        Task.Run(() => Unwrap<AudioStreamDto>(melos_play(videoId, durationHint)));

    public static Task<List<TrackDto>> GetUpNextAsync(string videoId) =>
        Task.Run(() => Unwrap<List<TrackDto>>(melos_get_up_next(videoId)).Data ?? new List<TrackDto>());

    public static Task<LyricsPayloadDto> GetLyricsAsync(string videoId, string title, string artist, double durationSecs) =>
        Task.Run(() => Unwrap<LyricsPayloadDto>(melos_get_lyrics(videoId, title, artist, durationSecs)).Data
            ?? new LyricsPayloadDto("NotFound", null));

    public static Task<(AccountInfoDto? Data, string? Error)> SignInWithCookiesAsync(string cookieHeader) =>
        Task.Run(() => Unwrap<AccountInfoDto>(melos_sign_in_cookies(cookieHeader)));
}
