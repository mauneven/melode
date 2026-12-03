namespace Melode;

/// Pure, unit-testable helper for Windows system tray behavior and tooltip formatting.
public static class TrayHelper
{
    /// Maximum character count for Win32 NOTIFYICONDATAW.szTip (128 UTF-16 code units incl. NUL).
    public const int MaxTooltipLength = 127;

    /// Returns true when closing the main window should hide Melode to the system tray
    /// instead of terminating the application.
    public static bool ShouldHideToTray(bool closeToTrayEnabled, bool isExplicitExit) =>
        closeToTrayEnabled && !isExplicitExit;

    /// Formats the system tray hover tooltip for the current track, clamped to Win32 limits.
    public static string FormatTooltip(string? trackTitle, string? trackArtist)
    {
        var title = trackTitle?.Trim();
        var artist = trackArtist?.Trim();

        string raw;
        if (string.IsNullOrEmpty(title))
            raw = "Melode";
        else if (string.IsNullOrEmpty(artist))
            raw = $"Melode — {title}";
        else
            raw = $"Melode — {title} · {artist}";

        if (raw.Length <= MaxTooltipLength)
            return raw;

        return string.Concat(raw.AsSpan(0, MaxTooltipLength - 1), "…");
    }
}
