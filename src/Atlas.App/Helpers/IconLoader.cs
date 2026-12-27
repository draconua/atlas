using Atlas.Core.Native;
using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Atlas.App.Helpers;

public static class IconLoader
{
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource? GetIcon(string? path, int iconIndex = 0, bool large = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var key = $"{path}|{iconIndex}|{large}";
        if (Cache.TryGetValue(key, out var cached))
            return cached;

        ImageSource? result = null;
        try
        {
            if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(path, UriKind.Absolute);
                bi.DecodePixelWidth = large ? 48 : 24;
                bi.EndInit();
                bi.Freeze();
                result = bi;
            }
            else
            {
                IntPtr hIcon = Win32Interop.GetShellIconHandle(path, iconIndex, large);
                if (hIcon != IntPtr.Zero)
                {
                    try
                    {
                        var bs = Imaging.CreateBitmapSourceFromHIcon(
                            hIcon,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromWidthAndHeight(large ? 36 : 20, large ? 36 : 20));
                        bs.Freeze();
                        result = bs;
                    }
                    finally
                    {
                        Win32Interop.DestroyIcon(hIcon);
                    }
                }
            }
        }
        catch
        {
            result = null;
        }

        Cache[key] = result;
        return result;
    }
}
