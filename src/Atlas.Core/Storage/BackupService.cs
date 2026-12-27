using Atlas.Core.Safety;
using System.IO;
using System.Text.Json;

namespace Atlas.Core.Storage;

public sealed record BackupItemEntry(string OriginalPath, string RelativeBackupPath, bool IsDirectory, long SizeBytes);

public sealed record BackupRecord(
    string Id,
    string ProgramName,
    DateTimeOffset CreatedAt,
    long TotalSizeBytes,
    string FolderPath,
    IReadOnlyList<BackupItemEntry> Entries
);

public sealed class BackupService
{
    private readonly PortablePaths _paths;
    private readonly SafetyGuard _safety;
    private readonly JournalService _journal;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public BackupService(PortablePaths paths, SafetyGuard safety, JournalService journal)
    {
        _paths = paths;
        _safety = safety;
        _journal = journal;
    }

    public IReadOnlyList<BackupRecord> ListBackups()
    {
        _paths.EnsureDirectories();
        var list = new List<BackupRecord>();

        foreach (var dir in Directory.EnumerateDirectories(_paths.BackupsDir))
        {
            var metaFile = Path.Combine(dir, "meta.json");
            if (!File.Exists(metaFile)) continue;
            try
            {
                var meta = JsonSerializer.Deserialize<BackupMeta>(File.ReadAllText(metaFile), JsonOpts);
                if (meta is null || string.IsNullOrWhiteSpace(meta.Id)) continue;
                if (!string.Equals(meta.Id, Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase)) continue;
                if (SafetyGuard.IsReparsePoint(dir)) continue;
                list.Add(new BackupRecord(meta.Id, meta.ProgramName, meta.CreatedAt, meta.TotalSizeBytes, dir, meta.Entries));
            }
            catch { }
        }

        return list.OrderByDescending(b => b.CreatedAt).ToList();
    }

    public async Task<OperationResult> CreateBackupAsync(string programName, IEnumerable<string> sourcePaths, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var validPaths = sourcePaths
                .Where(p => !string.IsNullOrWhiteSpace(p) && (Directory.Exists(p) || File.Exists(p)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (validPaths.Count == 0)
                return new OperationResult(false, "Не найдено папок с настройками или сохранениями для копирования.");

            var safeName = SanitizeName(programName);
            var id = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{safeName}_{Guid.NewGuid():N}"[..Math.Min(48, 22 + safeName.Length)];
            var backupDir = Path.Combine(_paths.BackupsDir, id);

            try
            {
                Directory.CreateDirectory(backupDir);
                var entries = new List<BackupItemEntry>();
                long totalSize = 0;

                for (int i = 0; i < validPaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var src = Path.GetFullPath(validPaths[i]);
                    if (SafetyGuard.IsReparsePoint(src)) continue;

                    var relDir = $"item_{i:D2}";
                    var dstRoot = Path.Combine(backupDir, relDir);

                    if (Directory.Exists(src))
                    {
                        long copied = CopyDirectorySafe(src, dstRoot, ct);
                        totalSize += copied;
                        entries.Add(new BackupItemEntry(src, relDir, true, copied));
                    }
                    else if (File.Exists(src))
                    {
                        Directory.CreateDirectory(dstRoot);
                        var dstFile = Path.Combine(dstRoot, Path.GetFileName(src));
                        File.Copy(src, dstFile, overwrite: false);
                        var size = new FileInfo(dstFile).Length;
                        totalSize += size;
                        entries.Add(new BackupItemEntry(src, Path.Combine(relDir, Path.GetFileName(src)), false, size));
                    }
                }

                if (entries.Count == 0)
                {
                    try { Directory.Delete(backupDir, true); } catch { }
                    return new OperationResult(false, "Не удалось скопировать ни одного объекта.");
                }

                var meta = new BackupMeta(id, programName, DateTimeOffset.Now, totalSize, entries);
                PortablePaths.AtomicWriteAllText(Path.Combine(backupDir, "meta.json"), JsonSerializer.Serialize(meta, JsonOpts));
                _journal.Append("Копии настроек", "Создана копия", $"{programName} ({PortablePaths.FormatBytes(totalSize)})", 0, true, backupDir);
                return new OperationResult(true, $"Сохранена копия настроек ({PortablePaths.FormatBytes(totalSize)}).", totalSize, id);
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(backupDir)) QuarantineService.DeleteDirectoryNoFollow(backupDir); } catch { }
                return new OperationResult(false, $"Ошибка создания копии: {ex.Message}");
            }
        }, ct);
    }

    public async Task<OperationResult> RestoreBackupAsync(string id, bool overwriteExisting = false, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var record = ListBackups().FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
            if (record is null)
                return new OperationResult(false, "Копия настроек не найдена.");

            int restored = 0;
            int skipped = 0;
            try
            {
                foreach (var entry in record.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(entry.RelativeBackupPath) || Path.IsPathRooted(entry.RelativeBackupPath))
                    {
                        skipped++;
                        continue;
                    }
                    var src = Path.GetFullPath(Path.Combine(record.FolderPath, entry.RelativeBackupPath));
                    if (!SafetyGuard.IsStrictlyUnder(src, Path.GetFullPath(record.FolderPath)))
                    {
                        skipped++;
                        continue;
                    }
                    if ((!File.Exists(src) && !Directory.Exists(src)) || SafetyGuard.IsReparsePoint(src)) { skipped++; continue; }

                    var check = _safety.ValidateTarget(entry.OriginalPath);
                    if (!check.IsAllowed) { skipped++; continue; }

                    if ((File.Exists(entry.OriginalPath) || Directory.Exists(entry.OriginalPath)) && !overwriteExisting)
                    {
                        skipped++;
                        continue;
                    }

                    if (entry.IsDirectory)
                    {
                        CopyDirectorySafe(src, entry.OriginalPath, ct, overwriteExisting);
                    }
                    else
                    {
                        var parent = Path.GetDirectoryName(entry.OriginalPath);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        File.Copy(src, entry.OriginalPath, overwrite: overwriteExisting);
                    }
                    restored++;
                }

                _journal.Append("Копии настроек", "Восстановление", $"{record.ProgramName}: восстановлено {restored}, пропущено {skipped}", 0, restored > 0);
                return restored > 0
                    ? new OperationResult(true, $"Восстановлено элементов: {restored}" + (skipped > 0 ? $", пропущено: {skipped}" : "."))
                    : new OperationResult(false, "Ничего не восстановлено: возможно, папки уже существуют на месте.");
            }
            catch (Exception ex)
            {
                return new OperationResult(false, $"Ошибка восстановления: {ex.Message}");
            }
        }, ct);
    }

    public async Task<OperationResult> DeleteBackupAsync(string id, CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            var record = ListBackups().FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
            if (record is null)
                return new OperationResult(false, "Копия настроек не найдена.");

            var check = _safety.ValidateTarget(record.FolderPath, allowInsideWindowsTemp: false, allowInsideAtlasDataForQuarantineOps: true);
            if (!check.IsAllowed)
                return new OperationResult(false, check.Reason ?? "Недопустимый путь копии.");

            try
            {
                QuarantineService.DeleteDirectoryNoFollow(record.FolderPath);
                _journal.Append("Копии настроек", "Удалена копия", record.ProgramName, record.TotalSizeBytes, true);
                return new OperationResult(true, "Копия настроек удалена.", record.TotalSizeBytes, id);
            }
            catch (Exception ex)
            {
                return new OperationResult(false, $"Не удалось удалить копию: {ex.Message}");
            }
        }, ct);
    }

    private static long CopyDirectorySafe(string source, string destination, CancellationToken ct, bool overwrite = false)
    {
        Directory.CreateDirectory(destination);
        long bytes = 0;

        foreach (var file in Directory.EnumerateFiles(source))
        {
            ct.ThrowIfCancellationRequested();
            if (SafetyGuard.IsReparsePoint(file)) continue;
            try
            {
                var dst = Path.Combine(destination, Path.GetFileName(file));
                if (!File.Exists(dst) || overwrite)
                {
                    var tmp = dst + $".{Guid.NewGuid():N}.tmp";
                    try
                    {
                        File.Copy(file, tmp, overwrite: false);
                        File.Move(tmp, dst, overwrite);
                        bytes += new FileInfo(dst).Length;
                    }
                    finally
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                }
            }
            catch { }
        }

        foreach (var sub in Directory.EnumerateDirectories(source))
        {
            ct.ThrowIfCancellationRequested();
            if (SafetyGuard.IsReparsePoint(sub)) continue;
            bytes += CopyDirectorySafe(sub, Path.Combine(destination, Path.GetFileName(sub)), ct, overwrite);
        }

        return bytes;
    }

    private static string SanitizeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        cleaned = cleaned.Trim('_', '.');
        if (cleaned.Length > 20) cleaned = cleaned[..20];
        return string.IsNullOrWhiteSpace(cleaned) ? "app" : cleaned;
    }

    private sealed record BackupMeta(
        string Id,
        string ProgramName,
        DateTimeOffset CreatedAt,
        long TotalSizeBytes,
        IReadOnlyList<BackupItemEntry> Entries
    );
}
