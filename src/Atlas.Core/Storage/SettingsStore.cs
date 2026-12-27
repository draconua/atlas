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
    bool ShowSpaceMapTopList = false
);

/// <summary>
/// Persists portable UI preferences and window geometry inside data/settings.json.
/// Never overwrites a corrupt settings file until the user explicitly changes a value or exits normally.
/// </summary>
public sealed class SettingsStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private AppSettings _current;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public AppSettings Current
    {
        get { lock (_lock) return _current; }
    }

    public SettingsStore(PortablePaths paths)
    {
        _filePath = Path.Combine(paths.DataDir, "settings.json");
        _current = LoadSafe();
    }

    public void Update(Func<AppSettings, AppSettings> mutator, bool saveImmediately = true)
    {
        lock (_lock)
        {
            _current = mutator(_current);
            if (saveImmediately)
                SaveUnsafe(_current);
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            SaveUnsafe(_current);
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

    private void SaveUnsafe(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, JsonOpts);
            PortablePaths.AtomicWriteAllText(_filePath, json);
        }
        catch { }
    }
}
