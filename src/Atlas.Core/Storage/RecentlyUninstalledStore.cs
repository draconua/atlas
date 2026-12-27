using Atlas.Core.Services;
using System.IO;
using System.Text.Json;

namespace Atlas.Core.Storage;

public sealed record UninstalledProgramRecord(
    string Id,
    string Name,
    string Publisher,
    string InstallLocation,
    DateTimeOffset UninstalledAt
);

/// <summary>
/// Persists recently uninstalled programs inside data/recently_uninstalled.json
/// so their leftover files and registry keys stay accessible even after the program
/// disappears from Windows' installed programs list.
/// </summary>
public sealed class RecentlyUninstalledStore
{
    private readonly string _filePath;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public RecentlyUninstalledStore(PortablePaths paths)
    {
        _filePath = Path.Combine(paths.DataDir, "recently_uninstalled.json");
    }

    public IReadOnlyList<UninstalledProgramRecord> List()
    {
        lock (_lock)
        {
            return LoadUnsafe()
                .OrderByDescending(r => r.UninstalledAt)
                .ToList();
        }
    }

    public void AddOrUpdate(InstalledProgram program)
    {
        if (string.IsNullOrWhiteSpace(program.Name)) return;

        var record = new UninstalledProgramRecord(
            Id: string.IsNullOrWhiteSpace(program.Id) ? $"uninst:{Guid.NewGuid():N}" : program.Id,
            Name: program.Name.Trim(),
            Publisher: program.Publisher?.Trim() ?? "",
            InstallLocation: program.InstallLocation?.Trim() ?? "",
            UninstalledAt: DateTimeOffset.Now
        );

        lock (_lock)
        {
            var items = LoadUnsafe();
            items.RemoveAll(r =>
                string.Equals(r.Id, record.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r.Name, record.Name, StringComparison.OrdinalIgnoreCase));
            items.Insert(0, record);
            if (items.Count > 50)
                items = items.Take(50).ToList();
            SaveUnsafe(items);
        }
    }

    public void Remove(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        lock (_lock)
        {
            var items = LoadUnsafe();
            if (items.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
                SaveUnsafe(items);
        }
    }

    private List<UninstalledProgramRecord> LoadUnsafe()
    {
        if (!File.Exists(_filePath)) return [];
        try
        {
            var json = File.ReadAllText(_filePath);
            return JsonSerializer.Deserialize<List<UninstalledProgramRecord>>(json, JsonOpts) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private void SaveUnsafe(List<UninstalledProgramRecord> items)
    {
        try
        {
            var json = JsonSerializer.Serialize(items, JsonOpts);
            PortablePaths.AtomicWriteAllText(_filePath, json);
        }
        catch { }
    }
}
