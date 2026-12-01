using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime;
using System.Runtime.InteropServices;

namespace Melos;

/// Deterministic memory hygiene helpers for WinUI 3 + .NET 8:
/// bounds decoded bitmap dimensions, detaches native Direct2D/WIC textures before page clears,
/// and trims inactive working-set pages when navigating or hiding to the system tray.
public static class MemoryHelper
{
    private static DateTime _lastSoftTrimUtc = DateTime.MinValue;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize,
        IntPtr dwMaximumWorkingSetSize,
        uint flags);

    /// Creates a BitmapImage bounded to exact logical display dimensions so 1200x1200 artwork
    /// never wastes ~6-12 MB per tile in Direct2D/WIC memory.
    public static BitmapImage CreateBoundedBitmap(Uri uri, int logicalDecodeWidth)
    {
        return new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelWidth = Math.Max(16, logicalDecodeWidth),
            UriSource = uri
        };
    }

    /// Walks a departing XAML subtree and detaches Image / ImageBrush sources so native
    /// Direct2D/WIC bitmap surfaces can be reclaimed immediately instead of waiting for Gen2 GC.
    public static void DetachImagesRecursive(DependencyObject? root)
    {
        if (root is null) return;
        try
        {
            if (root is Image img)
            {
                img.Source = null;
                return;
            }
            if (root is Shape shape && shape.Fill is ImageBrush sb)
            {
                sb.ImageSource = null;
            }
            else if (root is Border border)
            {
                if (border.Background is ImageBrush bb) bb.ImageSource = null;
                if (border.Child is not null) DetachImagesRecursive(border.Child);
                return;
            }
            else if (root is Panel panel)
            {
                if (panel.Background is ImageBrush pb) pb.ImageSource = null;
                for (int i = 0; i < panel.Children.Count; i++)
                    DetachImagesRecursive(panel.Children[i]);
                return;
            }
            else if (root is ContentControl cc)
            {
                if (cc.Content is DependencyObject contentDep)
                    DetachImagesRecursive(contentDep);
                return;
            }
            else if (root is ItemsRepeater repeater)
            {
                if (repeater.ItemsSource is System.Collections.IEnumerable seq)
                {
                    foreach (var item in seq)
                    {
                        if (item is DependencyObject dep)
                            DetachImagesRecursive(dep);
                    }
                }
                repeater.ItemsSource = null;
                return;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
                DetachImagesRecursive(VisualTreeHelper.GetChild(root, i));
        }
        catch { }
    }

    /// Detaches native image surfaces from a Panel and clears all children cleanly.
    public static void ClearPanelAndReleaseImages(Panel panel)
    {
        for (int i = 0; i < panel.Children.Count; i++)
            DetachImagesRecursive(panel.Children[i]);
        panel.Children.Clear();
    }

    /// Reclaims managed Gen2/LOH memory and asks Windows to trim inactive working-set pages.
    /// Soft trims are throttled so page transitions stay 100% smooth and jank-free.
    public static void TrimMemory(bool aggressive)
    {
        var now = DateTime.UtcNow;
        if (!aggressive && (now - _lastSoftTrimUtc).TotalSeconds < 20.0)
            return;
        _lastSoftTrimUtc = now;

        _ = Task.Run(() =>
        {
            try
            {
                if (aggressive)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }
                else
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                }

                SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
            }
            catch { }
        });
    }
}
