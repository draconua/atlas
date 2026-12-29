using System.IO;
using System.Text;
using System.Text.Json;

namespace Atlas.Core.Storage;

public sealed record JournalEntry(
    string Id,
    DateTimeOffset Timestamp,
    string Category,
    string Action,
    string Summary,
    long BytesFreed,
    bool Success,
    string? Details = null
);

public sealed class JournalService
{
    private readonly PortablePaths _paths;
    private readonly object _writeLock = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public JournalService(PortablePaths paths)
    {
        _paths = paths;
    }

    public void Append(string category, string action, string summary, long bytesFreed = 0, bool success = true, string? details = null)
    {
        var entry = new JournalEntry(
            Id: Guid.NewGuid().ToString("N")[..12],
            Timestamp: DateTimeOffset.Now,
            Category: category,
            Action: action,
            Summary: summary,
            BytesFreed: Math.Max(0, bytesFreed),
            Success: success,
            Details: details
        );

        var line = JsonSerializer.Serialize(entry, JsonOpts) + Environment.NewLine;
        var bytes = Utf8NoBom.GetBytes(line);
        lock (_writeLock)
        {
            _paths.EnsureDirectories();
            using var fs = new FileStream(_paths.JournalFile, FileMode.Append, FileAccess.Write, FileShare.Read, 4096);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(true);
        }
    }

    public IReadOnlyList<JournalEntry> GetEntries(string? categoryFilter = null, int limit = 500)
    {
        if (!File.Exists(_paths.JournalFile))
            return [];

        var results = new List<JournalEntry>();
        try
        {
            string[] lines;
            lock (_writeLock)
            {
                lines = File.ReadAllLines(_paths.JournalFile, Encoding.UTF8);
            }

            for (int i = lines.Length - 1; i >= 0 && results.Count < limit; i--)
            {
                var line = lines[i].Trim();
                if (line.Length == 0) continue;
                try
                {
                    var item = JsonSerializer.Deserialize<JournalEntry>(line, JsonOpts);
                    if (item is null) continue;
                    if (!string.IsNullOrWhiteSpace(categoryFilter) &&
                        !string.Equals(categoryFilter, "Все", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(item.Category, categoryFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    results.Add(item);
                }
                catch
                {
                    // Skip malformed line gracefully
                }
            }
        }
        catch
        {
            return [];
        }

        return results;
    }

    public long GetTotalBytesFreed()
    {
        return GetEntries(limit: 5000)
            .Where(e => e.Success)
            .Sum(e => e.BytesFreed);
    }
}
