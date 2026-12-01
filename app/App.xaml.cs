using Microsoft.UI.Xaml;

namespace Melos;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        this.InitializeComponent();

        // Global crash-logging safety net so Melos never dies silently without diagnostic trace
        this.UnhandledException += (_, e) =>
        {
            AudioQualityHelper.LogDiagnostic($"UI UNHANDLED EXCEPTION: {e.Exception}");
            // Keep app alive for recoverable WinUI/C# UI exceptions instead of hard-crashing
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            AudioQualityHelper.LogDiagnostic($"APPDOMAIN UNHANDLED EXCEPTION (terminating={e.IsTerminating}): {e.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AudioQualityHelper.LogDiagnostic($"UNOBSERVED TASK EXCEPTION: {e.Exception}");
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
