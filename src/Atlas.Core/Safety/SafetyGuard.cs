using Atlas.Core.Storage;
using System.IO;

namespace Atlas.Core.Safety;

public sealed record SafetyResult(bool IsAllowed, string? Reason = null)
{
    public static SafetyResult Allow() => new(true);
    public static SafetyResult Deny(string reason) => new(false, reason);
}

/// <summary>
/// Central fail-closed guard that prevents Atlas from deleting or quarantining
/// critical Windows directories, user profile roots, its own folder, or reparse points.
/// </summary>
public sealed class SafetyGuard
{
    private readonly PortablePaths _paths;
    private readonly HashSet<string> _protectedExactPaths;
    private readonly string[] _protectedSubtrees;

    public SafetyGuard(PortablePaths paths)
    {
        _paths = paths;
        _protectedExactPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddExact(string? p)
        {
            var norm = NormalizeOrNull(p);
            if (norm is not null) _protectedExactPaths.Add(norm);
        }

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var downloads = Path.Combine(userProfile, "Downloads");

        AddExact(pf64);
        AddExact(pf86);
        AddExact(programData);
        AddExact(userProfile);
        AddExact(desktop);
        AddExact(documents);
        AddExact(downloads);
        AddExact(appData);
        AddExact(localAppData);
        AddExact(Path.Combine(userProfile, "AppData"));
        AddExact(Path.Combine(userProfile, "AppData", "LocalLow"));

        // Users root directory (e.g. C:\Users)
        if (!string.IsNullOrWhiteSpace(userProfile))
            AddExact(Path.GetDirectoryName(userProfile.TrimEnd('\\')));

        // System-protected exact folders on all fixed drives
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            var root = drive.Name;
            AddExact(root);
            AddExact(Path.Combine(root, "Users"));
            AddExact(Path.Combine(root, "Program Files"));
            AddExact(Path.Combine(root, "Program Files (x86)"));
            AddExact(Path.Combine(root, "ProgramData"));
            AddExact(Path.Combine(root, "Windows"));
            AddExact(Path.Combine(root, "PerfLogs"));
            AddExact(Path.Combine(root, "Recovery"));
            AddExact(Path.Combine(root, "System Volume Information"));
            AddExact(Path.Combine(root, "$Recycle.Bin"));
        }

        // Subtrees that must never be touched at all
        var subtrees = new List<string>();
        void AddSubtree(string? p)
        {
            var norm = NormalizeOrNull(p);
            if (norm is not null) subtrees.Add(norm);
        }

        AddSubtree(winDir);
        AddSubtree(sysDir);
        AddSubtree(_paths.AppRoot);
        AddSubtree(_paths.DataDir);
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            var root = drive.Name;
            AddSubtree(Path.Combine(root, "System Volume Information"));
            AddSubtree(Path.Combine(root, "$Recycle.Bin"));
            AddSubtree(Path.Combine(root, "Recovery"));
        }
        _protectedSubtrees = subtrees.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public SafetyResult ValidateTarget(string? rawPath, bool allowInsideWindowsTemp = true, bool allowInsideAtlasDataForQuarantineOps = false)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return SafetyResult.Deny("Пустой путь.");

        var trimmed = rawPath.Trim();

        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return SafetyResult.Deny("Сетевые и служебные пути заблокированы ради безопасности.");
        }

        if (!Path.IsPathFullyQualified(trimmed))
            return SafetyResult.Deny("Путь должен быть полным (например, C:\\Папка\\Файл).");

        string full;
        try
        {
            full = NormalizePath(Path.GetFullPath(trimmed));
        }
        catch
        {
            return SafetyResult.Deny("Некорректный путь.");
        }

        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(full, NormalizePath(root), StringComparison.OrdinalIgnoreCase))
            return SafetyResult.Deny("Нельзя удалять корневую папку диска.");

        // Explicitly allow strictly scoped safe Windows cleanup targets (never the parent dirs themselves!)
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var winTemp = NormalizeOrNull(Path.Combine(winDir, "Temp"));
        var wuDownload = NormalizeOrNull(Path.Combine(winDir, "SoftwareDistribution", "Download"));
        var minidumpDir = NormalizeOrNull(Path.Combine(winDir, "Minidump"));
        var memoryDmp = NormalizeOrNull(Path.Combine(winDir, "MEMORY.DMP"));
        var deliveryOptCache = NormalizeOrNull(Path.Combine(winDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"));
        var cbsLogs = NormalizeOrNull(Path.Combine(winDir, "Logs", "CBS"));

        bool isInsideSafeWindowsCleanup =
            (allowInsideWindowsTemp && winTemp is not null && IsStrictlyUnder(full, winTemp)) ||
            (wuDownload is not null && IsStrictlyUnder(full, wuDownload)) ||
            (minidumpDir is not null && IsStrictlyUnder(full, minidumpDir)) ||
            (memoryDmp is not null && string.Equals(full, memoryDmp, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full)) ||
            (deliveryOptCache is not null && IsStrictlyUnder(full, deliveryOptCache)) ||
            (cbsLogs is not null && IsStrictlyUnder(full, cbsLogs) && full.EndsWith(".cab", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full));

        // Explicitly allow Atlas internal quarantine/backup slots only when explicitly requested
        bool isInsideAtlasData = allowInsideAtlasDataForQuarantineOps && IsStrictlyUnder(full, NormalizePath(_paths.DataDir));

        if (_protectedExactPaths.Contains(full) ||
            (winTemp is not null && string.Equals(full, winTemp, StringComparison.OrdinalIgnoreCase)) ||
            (wuDownload is not null && string.Equals(full, wuDownload, StringComparison.OrdinalIgnoreCase)) ||
            (minidumpDir is not null && string.Equals(full, minidumpDir, StringComparison.OrdinalIgnoreCase)) ||
            (deliveryOptCache is not null && string.Equals(full, deliveryOptCache, StringComparison.OrdinalIgnoreCase)) ||
            (cbsLogs is not null && string.Equals(full, cbsLogs, StringComparison.OrdinalIgnoreCase)))
        {
            return SafetyResult.Deny("Это защищённая системная или основная пользовательская папка.");
        }

        if (!isInsideSafeWindowsCleanup && !isInsideAtlasData)
        {
            var appRootNorm = NormalizePath(_paths.AppRoot);
            var dataDirNorm = NormalizePath(_paths.DataDir);
            if (IsSameOrUnder(appRootNorm, full) || IsSameOrUnder(dataDirNorm, full))
            {
                return SafetyResult.Deny("Нельзя удалять папку, в которой находится сам Atlas или его данные.");
            }

            foreach (var subtree in _protectedSubtrees)
            {
                if (IsSameOrUnder(full, subtree))
                {
                    if (string.Equals(subtree, appRootNorm, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(subtree, dataDirNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        return SafetyResult.Deny("Нельзя удалять папку самого приложения Atlas и его данные.");
                    }
                    return SafetyResult.Deny("Эта папка относится к системным файлам Windows и защищена от удаления.");
                }
            }
        }

        // Check reparse point / symlink / junction on target and every existing ancestor (fail-closed)
        try
        {
            if (IsReparsePointOrUnknown(full))
                return SafetyResult.Deny("Обнаружена символьная ссылка или точка соединения — действие заблокировано ради безопасности.");

            var cursor = Path.GetDirectoryName(full);
            while (!string.IsNullOrEmpty(cursor))
            {
                var normCursor = NormalizePath(cursor);
                if (string.Equals(normCursor, NormalizePath(root), StringComparison.OrdinalIgnoreCase))
                    break;

                if (Directory.Exists(normCursor) || File.Exists(normCursor))
                {
                    if (IsReparsePointOrUnknown(normCursor))
                        return SafetyResult.Deny("Один из родительских каталогов является ссылкой — действие заблокировано ради безопасности.");
                }
                cursor = Path.GetDirectoryName(normCursor);
            }
        }
        catch
        {
            return SafetyResult.Deny("Не удалось безопасно проверить свойства объекта.");
        }

        return SafetyResult.Allow();
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReparsePointOrUnknown(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return false;
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    public static bool IsSameOrUnder(string path, string basePath)
    {
        if (string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase))
            return true;
        return IsStrictlyUnder(path, basePath);
    }

    public static bool IsStrictlyUnder(string path, string basePath)
    {
        var prefix = basePath.EndsWith('\\') ? basePath : basePath + '\\';
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeOrNull(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return NormalizePath(Path.GetFullPath(path)); }
        catch { return null; }
    }

    private static string NormalizePath(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path.TrimEnd('\\') + '\\', root, StringComparison.OrdinalIgnoreCase))
            return root;
        return path.TrimEnd('\\', '/');
    }
}
