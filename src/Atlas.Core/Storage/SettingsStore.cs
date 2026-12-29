using System.IO;
using System.Text.Json;

namespace Atlas.Core.Storage;

public sealed record AppSettings(
    double WindowWidth = 1240,
    double WindowHeight = 780,
    double? WindowLeft = null,
    double? WindowTop = null,
    bool IsMaximized = false,
    string Language = "ru",
    long LargeFileMinBytes = 262144000,
    bool ShowSpaceMapTopList = false,
    int PresetCatalogVersion = 0
);

/// <summary>
/// Persists portable UI preferences and window geometry inside data/settings.json.
/// Separates fast in-memory state lock from serialized disk I/O lock so UI threads never wait on slow drives.
/// </summary>
public sealed class SettingsStore
{
    private readonly string _filePath;
    private readonly object _stateLock = new();
    private readonly object _ioLock = new();
    private AppSettings _current;
    private long _stateVersion;
    private long _savedVersion;
    private Task? _activeSaveTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public AppSettings Current
    {
        get { lock (_stateLock) return _current; }
    }

    public SettingsStore(PortablePaths paths)
    {
        _filePath = Path.Combine(paths.DataDir, "settings.json");
        _current = LoadSafe();
    }

    public void Update(Func<AppSettings, AppSettings> mutator, bool saveImmediately = true)
    {
        AppSettings snapshot;
        long version;
        lock (_stateLock)
        {
            _current = mutator(_current);
            version = ++_stateVersion;
            snapshot = _current;
        }

        if (saveImmediately)
            WriteSnapshotIfNewest(snapshot, version, flushToDisk: true);
    }

    public void UpdateBackground(Func<AppSettings, AppSettings> mutator)
    {
        AppSettings snapshot;
        long version;
        lock (_stateLock)
        {
            _current = mutator(_current);
            version = ++_stateVersion;
            snapshot = _current;
        }

        var task = Task.Run(() => WriteSnapshotIfNewest(snapshot, version, flushToDisk: false));
        lock (_stateLock)
        {
            _activeSaveTask = task;
        }
    }

    public void Save()
    {
        Task? pending;
        lock (_stateLock)
        {
            pending = _activeSaveTask;
        }
        try { pending?.Wait(2000); } catch { }

        AppSettings snapshot;
        long version;
        lock (_stateLock)
        {
            snapshot = _current;
            version = _stateVersion;
        }

        WriteSnapshotIfNewest(snapshot, version, flushToDisk: true, forceWrite: version == 0);
    }

    private void WriteSnapshotIfNewest(AppSettings snapshot, long version, bool flushToDisk, bool forceWrite = false)
    {
        lock (_ioLock)
        {
            if (!forceWrite && version < _savedVersion)
                return;

            // Always pick the latest in-memory state while holding _ioLock so coalesced tasks write once
            AppSettings latest;
            long latestVer;
            lock (_stateLock)
            {
                latest = _current;
                latestVer = _stateVersion;
            }

            if (!forceWrite && _savedVersion >= latestVer && latestVer > 0)
                return;

            try
            {
                var json = JsonSerializer.Serialize(latest, JsonOpts);
                PortablePaths.AtomicWriteAllText(_filePath, json, flushToDisk: flushToDisk);
                _savedVersion = latestVer;
            }
            catch { }
        }
    }

    private AppSettings LoadSafe()
    {
        if (!File.Exists(_filePath))
            return new AppSettings();

        try
        {
            var json = File.ReadAllText(_filePath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
            if (loaded is null) return new AppSettings();

            var lang = string.Equals(loaded.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "ru";
            var w = double.IsFinite(loaded.WindowWidth) && loaded.WindowWidth >= 900 ? loaded.WindowWidth : 1240;
            var h = double.IsFinite(loaded.WindowHeight) && loaded.WindowHeight >= 580 ? loaded.WindowHeight : 780;
            var minLarge = loaded.LargeFileMinBytes >= 10 * 1024 * 1024 ? loaded.LargeFileMinBytes : 262144000;

            return loaded with
            {
                WindowWidth = w,
                WindowHeight = h,
                Language = lang,
                LargeFileMinBytes = minLarge
            };
        }
        catch
        {
            return new AppSettings();
        }
    }
}
