using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace Melos;

/// Deterministic Win32 WM_MOUSEWHEEL router for WinUI 3 ScrollViews.
/// Bypasses Windows App SDK's flaky InteractionTracker/DirectManipulation mouse-wheel routing
/// so hovering over Queue, Lyrics, or MainContent ALWAYS scrolls the exact panel under the cursor
/// (smoothly, bidirectionally, never stuck at top/bottom, never bleeding across columns).
public sealed class WheelScrollRouter : IDisposable
{
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_NCDESTROY = 0x0082;
    private const nint SubclassId = 0x4D454C53; // "MELS"

    private delegate IntPtr SubclassProc(
        IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam,
        nuint uIdSubclass, nuint dwRefData);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass, nuint dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, nuint uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    private sealed record ScrollTarget(ScrollView View, Func<bool> IsVisible);

    private sealed class ScrollAnimState
    {
        public double TargetY;
        public long LastTick;
    }

    private readonly IntPtr _mainHwnd;
    private readonly Func<UIElement?> _getRoot;
    private readonly List<ScrollTarget> _targets = new();
    private readonly Dictionary<ScrollView, ScrollAnimState> _animStates = new();
    private readonly HashSet<IntPtr> _hookedHwnds = new();
    private readonly SubclassProc _proc; // Pin delegate for lifetime of router!
    private bool _disposed;

    public WheelScrollRouter(IntPtr mainHwnd, Func<UIElement?> getRoot)
    {
        _mainHwnd = mainHwnd;
        _getRoot = getRoot;
        _proc = OnWndProc;
        AttachToWindowTree();
    }

    public void Register(ScrollView view, Func<bool> isVisible)
    {
        _targets.Add(new ScrollTarget(view, isVisible));
    }

    public void ResetTarget(ScrollView view)
    {
        _animStates.Remove(view);
    }

    /// Hooks MainWindow and all WinUI child input HWNDs (DesktopChildSiteBridge, InputSiteWindowClass, etc.).
    /// Safe to call again after activation once WinUI finishes creating child input windows.
    public void AttachToWindowTree()
    {
        if (_disposed || _mainHwnd == IntPtr.Zero) return;
        HookHwnd(_mainHwnd);
        EnumChildWindows(_mainHwnd, (child, _) =>
        {
            HookHwnd(child);
            return true;
        }, IntPtr.Zero);
    }

    private void HookHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || _hookedHwnds.Contains(hwnd)) return;
        if (SetWindowSubclass(hwnd, _proc, (nuint)SubclassId, 0))
        {
            _hookedHwnds.Add(hwnd);
        }
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, nuint uIdSubclass, nuint dwRefData)
    {
        if (uMsg == WM_NCDESTROY)
        {
            _hookedHwnds.Remove(hWnd);
            RemoveWindowSubclass(hWnd, _proc, uIdSubclass);
            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        if (uMsg == WM_MOUSEWHEEL && !_disposed)
        {
            try
            {
                if (TryHandleMouseWheel(wParam, lParam))
                {
                    return IntPtr.Zero;
                }
            }
            catch { }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private bool TryHandleMouseWheel(IntPtr wParam, IntPtr lParam)
    {
        var root = _getRoot();
        if (root?.XamlRoot is null) return false;

        long wp = wParam.ToInt64();
        // Let Ctrl+Wheel zoom or Shift+Wheel pass through untouched
        int keyState = (int)(wp & 0xFFFF);
        if ((keyState & 0x0008) != 0) return false; // MK_CONTROL

        short delta = (short)((wp >> 16) & 0xFFFF);
        if (delta == 0) return false;

        long lp = lParam.ToInt64();
        var pt = new POINT
        {
            X = (short)(lp & 0xFFFF),
            Y = (short)((lp >> 16) & 0xFFFF)
        };
        if (lp == 0)
        {
            GetCursorPos(out pt);
        }

        if (!ScreenToClient(_mainHwnd, ref pt)) return false;

        double scale = Math.Max(0.5, root.XamlRoot.RasterizationScale);
        double dipX = pt.X / scale;
        double dipY = pt.Y / scale;
        var dipPt = new Point(dipX, dipY);

        // If any Popup/ComboBox/AutoSuggestBox/ContentDialog/MenuFlyout is open and contains the cursor,
        // let WinUI handle wheel scrolling inside that popup natively!
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root.XamlRoot);
        foreach (var popup in popups)
        {
            if (popup.Child is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                try
                {
                    var bounds = fe.TransformToVisual(null).TransformBounds(new Rect(0, 0, fe.ActualWidth, fe.ActualHeight));
                    if (bounds.Contains(dipPt))
                        return false;
                }
                catch { }
            }
        }

        // Hit-test our registered ScrollViews deterministically by exact on-screen bounds
        foreach (var target in _targets)
        {
            if (!target.IsVisible()) continue;
            var sv = target.View;
            if (sv.Visibility != Visibility.Visible || sv.ActualWidth <= 0 || sv.ActualHeight <= 0) continue;

            Rect bounds;
            try
            {
                bounds = sv.TransformToVisual(null).TransformBounds(new Rect(0, 0, sv.ActualWidth, sv.ActualHeight));
            }
            catch
            {
                continue;
            }

            if (!bounds.Contains(dipPt)) continue;

            double maxScroll = sv.ScrollableHeight;
            if (maxScroll <= 0.5)
            {
                // Cursor is over a non-scrollable panel (e.g., short queue): consume cleanly so it NEVER bleeds!
                return true;
            }

            long now = Stopwatch.GetTimestamp();
            double step = -(delta / 120.0) * 120.0;

            if (!_animStates.TryGetValue(sv, out var state))
            {
                state = new ScrollAnimState { TargetY = sv.VerticalOffset, LastTick = 0 };
                _animStates[sv] = state;
            }

            double elapsedMs = state.LastTick > 0
                ? (now - state.LastTick) * 1000.0 / Stopwatch.Frequency
                : 9999.0;

            // Sync from actual VerticalOffset after pause; accumulate smoothly during fast wheel flicks!
            double baseY = (elapsedMs < 420.0)
                ? state.TargetY
                : sv.VerticalOffset;

            double nextY = Math.Clamp(baseY + step, 0.0, maxScroll);
            state.TargetY = nextY;
            state.LastTick = now;

            sv.ScrollTo(0, nextY, new ScrollingScrollOptions(
                ScrollingAnimationMode.Enabled,
                ScrollingSnapPointsMode.Ignore));
            return true;
        }

        // Cursor is over non-scrollable chrome (Cover art, transport controls, header):
        // consume cleanly so wheeling on the left NEVER scrolls the right panel!
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var hwnd in _hookedHwnds.ToList())
        {
            try { RemoveWindowSubclass(hwnd, _proc, (nuint)SubclassId); } catch { }
        }
        _hookedHwnds.Clear();
        _animStates.Clear();
    }
}
