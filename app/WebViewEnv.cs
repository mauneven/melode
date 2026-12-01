using Microsoft.Web.WebView2.Core;
using System.IO;

namespace Melos;

/// Shared WebView2 environment so SignInWindow and the Premium 256 kbps audio host
/// use the exact same Google session cookies and allow seamless audio autoplay.
public static class WebViewEnv
{
    private static Task<CoreWebView2Environment>? _sharedEnvTask;

    public static string UserDataFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Melos",
            "WebView2");

    public static Task<CoreWebView2Environment> GetSharedEnvironmentAsync()
    {
        if (_sharedEnvTask is not null) return _sharedEnvTask;

        Directory.CreateDirectory(UserDataFolder);
        var options = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments = "--autoplay-policy=no-user-gesture-required --disable-features=AudioServiceOutOfProcess"
        };
        _sharedEnvTask = CoreWebView2Environment.CreateWithOptionsAsync(null, UserDataFolder, options).AsTask();
        return _sharedEnvTask;
    }
}
