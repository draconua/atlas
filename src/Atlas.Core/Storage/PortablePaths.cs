using System.IO;
using System.Text;

namespace Atlas.Core.Storage;

/// <summary>
/// Resolves all portable storage paths strictly relative to the executable directory
/// (using Environment.ProcessPath so PublishSingleFile=true never redirects into a temp folder).
/// </summary>
public sealed class PortablePaths
{
    public string AppRoot { get; }
    public string DataDir { get; }
    public string QuarantineDir { get; }
    public string BackupsDir { get; }
    public string JournalFile { get; }
    public string LockFile { get; }

    public PortablePaths(string? overrideRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            AppRoot = Path.GetFullPath(overrideRoot);
        }
        else
        {
            var processPath = Environment.ProcessPath;
            var exeName = !string.IsNullOrWhiteSpace(processPath)
                ? Path.GetFileName(processPath)
                : "";
            var isDotnetHost = string.Equals(exeName, "dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(exeName, "dotnet", StringComparison.OrdinalIgnoreCase);

            var dir = (!isDotnetHost && !string.IsNullOrWhiteSpace(processPath))
                ? Path.GetDirectoryName(processPath)
                : AppContext.BaseDirectory;
            AppRoot = Path.GetFullPath(dir ?? AppContext.BaseDirectory);
        }

        DataDir = Path.Combine(AppRoot, "data");
        QuarantineDir = Path.Combine(DataDir, "quarantine");
        BackupsDir = Path.Combine(DataDir, "backups");
        JournalFile = Path.Combine(DataDir, "journal.jsonl");
        LockFile = Path.Combine(DataDir, "atlas.lock");

        EnsureDirectories();
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(QuarantineDir);
        Directory.CreateDirectory(BackupsDir);
    }

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void AtomicWriteAllText(string targetPath, string content, bool flushToDisk = true)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            var bytes = Utf8NoBom.GetBytes(content);
            var options = flushToDisk ? FileOptions.WriteThrough : FileOptions.None;
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, options))
            {
                fs.Write(bytes, 0, bytes.Length);
                if (flushToDisk)
                    fs.Flush(true);
            }
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.#} {units[unit]}";
    }
}

/// <summary>
/// Holds an exclusive lock file inside data/ so two Atlas instances do not corrupt data concurrently.
/// Supports explicit release right before relaunching with administrator rights.
/// </summary>
public sealed class InstanceLock : IDisposable
{
    private readonly string _lockPath;
    private FileStream? _stream;

    public bool IsAcquired => _stream is not null;

    public InstanceLock(string lockPath)
    {
        _lockPath = lockPath;
        TryAcquire();
    }

    public bool TryAcquire()
    {
        if (_stream is not null) return true;
        try
        {
            var dir = Path.GetDirectoryName(_lockPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            {
                _stream = null;
                return false;
            }
            if (File.Exists(_lockPath) && (File.GetAttributes(_lockPath) & FileAttributes.ReparsePoint) != 0)
            {
                _stream = null;
                return false;
            }

            _stream = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            _stream = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            _stream = null;
            return false;
        }
    }

    public void ReleaseForHandoff()
    {
        Dispose();
    }

    public void Dispose()
    {
        var s = Interlocked.Exchange(ref _stream, null);
        if (s is null) return;
        try { s.Dispose(); } catch { }
    }
}
