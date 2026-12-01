using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace Melos;

public sealed partial class SignInWindow : Window
{
    public event Action<string>? CookiesCaptured;
    private bool _captured;

    public SignInWindow()
    {
        this.InitializeComponent();

        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        AppWindow.Resize(new SizeInt32(520, 720));
        var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Melos.ico");
        if (System.IO.File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        _ = InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var env = await WebViewEnv.GetSharedEnvironmentAsync();
            await AuthWebView.EnsureCoreWebView2Async(env);
            var core = AuthWebView.CoreWebView2;

            core.NavigationStarting += (_, _) =>
            {
                DispatcherQueue.TryEnqueue(() => LoadingBar.Visibility = Visibility.Visible);
            };

            core.NavigationCompleted += async (_, _) =>
            {
                try
                {
                    DispatcherQueue.TryEnqueue(() => LoadingBar.Visibility = Visibility.Collapsed);
                    await TryCaptureSessionCookiesAsync();
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"SignInWindow NavigationCompleted error: {ex.Message}");
                }
            };

            core.SourceChanged += async (_, _) =>
            {
                try
                {
                    await TryCaptureSessionCookiesAsync();
                }
                catch (Exception ex)
                {
                    AudioQualityHelper.LogDiagnostic($"SignInWindow SourceChanged error: {ex.Message}");
                }
            };

            // Direct official Google login redirecting to YouTube Music (localized to app language)
            var hl = L10n.Lang is "en" or "pt" ? L10n.Lang : "es";
            core.Navigate($"https://accounts.google.com/ServiceLogin?service=youtube&uilel=3&passive=true&continue=https%3A%2F%2Fmusic.youtube.com%2F&hl={hl}");
        }
        catch
        {
            LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task TryCaptureSessionCookiesAsync()
    {
        if (_captured || AuthWebView.CoreWebView2 is null) return;

        var currentUrl = AuthWebView.CoreWebView2.Source ?? string.Empty;
        if (!currentUrl.StartsWith("https://music.youtube.com", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var cookies = await AuthWebView.CoreWebView2.CookieManager.GetCookiesAsync("https://music.youtube.com");
            bool hasSapisid = cookies.Any(c =>
                c.Name == "__Secure-3PAPISID" ||
                c.Name == "SAPISID" ||
                c.Name == "__Secure-1PAPISID");

            if (!hasSapisid) return;

            _captured = true;
            var header = string.Join("; ", cookies.Select(c => $"{c.Name}={c.Value}"));
            CookiesCaptured?.Invoke(header);

            DispatcherQueue.TryEnqueue(() =>
            {
                try { Close(); } catch { }
            });
        }
        catch
        {
            // Retry on next navigation event
        }
    }
}
