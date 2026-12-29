using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Atlas.Core.Storage;

namespace Atlas.Core.Native;

public static class Win32Interop
{
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    public static void ApplyDarkTitleBar(IntPtr hwnd, int captionColorBgr = 0x00201D1D, int borderColorBgr = 0x00322C2C, int textColorBgr = 0x00EFEAEA)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int useDark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColorBgr, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorBgr, sizeof(int));
            DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref textColorBgr, sizeof(int));
        }
        catch { }
    }

    public static void ApplyAtlasDarkTitleBar(IntPtr hwnd) =>
        ApplyDarkTitleBar(hwnd, 0x00191717, 0x00342D2D, 0x00F0EBEB);

    public static void ReleaseComObject(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    // ---- Shell Icon Extraction ----
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFOW
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfoW(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFOW psfi,
        uint cbSizeFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    public static IntPtr GetShellIconHandle(string path, int iconIndex = 0, bool large = false)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return IntPtr.Zero;

            if (iconIndex != 0 || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(path))
                {
                    var arr = new IntPtr[1];
                    uint extracted = large
                        ? ExtractIconExW(path, iconIndex, arr, null, 1)
                        : ExtractIconExW(path, iconIndex, null, arr, 1);
                    if (extracted > 0 && arr[0] != IntPtr.Zero)
                        return arr[0];
                }
            }

            var shfi = new SHFILEINFOW();
            uint flags = SHGFI_ICON | (large ? SHGFI_LARGEICON : SHGFI_SMALLICON);
            if (!File.Exists(path) && !Directory.Exists(path))
                flags |= SHGFI_USEFILEATTRIBUTES;

            var res = SHGetFileInfoW(path, FILE_ATTRIBUTE_NORMAL, ref shfi, (uint)Marshal.SizeOf<SHFILEINFOW>(), flags);
            return res != IntPtr.Zero ? shfi.hIcon : IntPtr.Zero;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    // ---- Recycle Bin ----
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    public static (long SizeBytes, long ItemCount) QueryRecycleBin()
    {
        try
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            int hr = SHQueryRecycleBinW(null, ref info);
            if (hr == 0)
                return (Math.Max(0, info.i64Size), Math.Max(0, info.i64NumItems));
        }
        catch { }
        return (0, 0);
    }

    public static bool EmptyRecycleBin()
    {
        try
        {
            int hr = SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
            return hr == 0 || hr == unchecked((int)0x8000FFFF); // S_OK or empty
        }
        catch
        {
            return false;
        }
    }

    // ---- .lnk resolution via COM WScript.Shell (zero subprocesses) ----
    public static string? ResolveShortcutTarget(string lnkPath)
    {
        if (string.IsNullOrWhiteSpace(lnkPath) || !File.Exists(lnkPath))
            return null;

        object? shellObj = null;
        object? shortcutObj = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null) return null;
            shellObj = Activator.CreateInstance(type);
            if (shellObj is null) return null;

            shortcutObj = type.InvokeMember(
                "CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                shellObj,
                [lnkPath]);
            if (shortcutObj is null) return null;

            var target = shortcutObj.GetType().InvokeMember(
                "TargetPath",
                System.Reflection.BindingFlags.GetProperty,
                null,
                shortcutObj,
                null) as string;

            if (string.IsNullOrWhiteSpace(target)) return null;
            return Environment.ExpandEnvironmentVariables(target.Trim());
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComObject(shortcutObj);
            ReleaseComObject(shellObj);
        }
    }

    // ---- Elevation ----
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRelaunchAsAdmin(InstanceLock instanceLock, out string? error)
    {
        error = null;
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            error = "Не удалось определить путь к исполняемому файлу Atlas.";
            return false;
        }

        instanceLock.ReleaseForHandoff();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory
            };
            var proc = Process.Start(psi);
            if (proc is null)
            {
                instanceLock.TryAcquire();
                error = "Не удалось запустить Atlas от имени администратора.";
                return false;
            }
            return true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // User canceled UAC prompt
            instanceLock.TryAcquire();
            error = "Запрос прав администратора отменён.";
            return false;
        }
        catch (Exception ex)
        {
            instanceLock.TryAcquire();
            error = $"Не удалось запросить права администратора: {ex.Message}";
            return false;
        }
    }

    // ---- Explorer ----
    public static void RevealInExplorer(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path);
            if (File.Exists(full))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{full}\"",
                    UseShellExecute = true
                });
            }
            else if (Directory.Exists(full))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{full}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                var parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{parent}\"",
                        UseShellExecute = true
                    });
                }
            }
        }
        catch { }
    }
}
