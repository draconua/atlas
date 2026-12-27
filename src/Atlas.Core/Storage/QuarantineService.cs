using Atlas.Core.Safety;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Atlas.Core.Storage;

public sealed record QuarantineItem(
    string Id,
    string OriginalPath,
    string DisplayName,
    string Reason,
    bool IsDirectory,
    long SizeBytes,
    DateTimeOffset QuarantinedAt,
    string SlotPath
);

public sealed record OperationResult(bool Success, string Message, long BytesAffected = 0, string? ItemId = null);

/// <summary>
/// Manages Atlas's portable quarantine folder with atomic metadata, reparse-point safety,
/// and SHA-256 verification before removing the source during cross-volume moves.
/// </summary>
public sealed class QuarantineService
{
    private readonly PortablePaths _paths;
    private readonly SafetyGuard _safety;
    private readonly JournalService _journal;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public QuarantineService(PortablePaths paths, SafetyGuard safety, JournalService journal)
    {
        _paths = paths;
        _safety = safety;
        _journal = journal;
    }

    public IReadOnlyList<QuarantineItem> ListItems()
    {
        _paths.EnsureDirectories();
        var items = new List<QuarantineItem>();

        foreach (var dir in Directory.EnumerateDirectories(_paths.QuarantineDir))
        {
            var metaFile = Path.Combine(dir, "meta.json");
            if (!File.Exists(metaFile)) continue;
            try
            {
                var json = File.ReadAllText(metaFile);
                var parsed = JsonSerializer.Deserialize<QuarantineMeta>(json, JsonOpts);
                if (parsed is null || string.IsNullOrWhiteSpace(parsed.Id)) continue;

                var dirName = Path.GetFileName(dir);
                if (!string.Equals(parsed.Id, dirName, StringComparison.OrdinalIgnoreCase)) continue;
                if (SafetyGuard.IsReparsePoint(dir)) continue;

                items.Add(new QuarantineItem(
                    parsed.Id,
                    parsed.OriginalPath,
                    parsed.DisplayName,
                    parsed.Reason,
                    parsed.IsDirectory,
                    parsed.SizeBytes,
                    parsed.QuarantinedAt,
                    dir
                ));
            }
            catch
            {
                // Ignore corrupted slot metadata
            }
        }

        return items.OrderByDescending(i => i.QuarantinedAt).ToList();
    }

    public async Task<OperationResult> MoveToQuarantineAsync(
        string targetPath,
        string reason,
        string? displayName = null,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() => MoveToQuarantineInternal(targetPath, reason, displayName, ct), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private OperationResult MoveToQuarantineInternal(string targetPath, string reason, string? displayName, CancellationToken ct)
    {
        var check = _safety.ValidateTarget(targetPath);
        if (!check.IsAllowed)
            return new OperationResult(false, check.Reason ?? "Действие заблокировано системой безопасности.");

        var fullSource = Path.GetFullPath(targetPath);
        bool isDir = Directory.Exists(fullSource);
        bool isFile = File.Exists(fullSource);
        if (!isDir && !isFile)
            return new OperationResult(false, "Файл или папка больше не существуют.");

        var id = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}"[..24];
        var slotDir = Path.Combine(_paths.QuarantineDir, id);
        var payloadPath = Path.Combine(slotDir, "payload");
        var metaPath = Path.Combine(slotDir, "meta.json");

        bool sourceTouched = false;
        try
        {
            _paths.EnsureDirectories();
            if (SafetyGuard.IsReparsePoint(_paths.QuarantineDir))
                return new OperationResult(false, "Папка карантина является ссылкой — операция остановлена ради безопасности.");

            Directory.CreateDirectory(slotDir);

            long sizeBytes = isDir ? CalculateDirectorySizeSafe(fullSource, ct) : new FileInfo(fullSource).Length;
            var name = !string.IsNullOrWhiteSpace(displayName)
                ? displayName
                : Path.GetFileName(fullSource.TrimEnd('\\'));

            var sameVolume = string.Equals(
                Path.GetPathRoot(fullSource),
                Path.GetPathRoot(slotDir),
                StringComparison.OrdinalIgnoreCase);

            // Persist recoverable metadata BEFORE touching the source so a late error never loses data
            var meta = new QuarantineMeta(
                id,
                fullSource,
                name,
                string.IsNullOrWhiteSpace(reason) ? "Перемещено пользователем" : reason,
                isDir,
                sizeBytes,
                DateTimeOffset.Now
            );
            PortablePaths.AtomicWriteAllText(metaPath, JsonSerializer.Serialize(meta, JsonOpts));

            var destination = isDir ? payloadPath : Path.Combine(payloadPath, Path.GetFileName(fullSource));
            if (!isDir) Directory.CreateDirectory(payloadPath);

            if (sameVolume)
            {
                if (isDir)
                {
                    if (ContainsReparsePoint(fullSource, ct))
                        throw new InvalidOperationException("Внутри папки обнаружена символьная ссылка — перенос отменён.");
                    sourceTouched = true;
                    Directory.Move(fullSource, destination);
                }
                else
                {
                    sourceTouched = true;
                    File.Move(fullSource, destination);
                }
            }
            else
            {
                if (isDir)
                {
                    CopyAndVerifyDirectory(fullSource, destination, ct);
                    sourceTouched = true;
                    DeleteDirectoryNoFollow(fullSource);
                }
                else
                {
                    CopyAndVerifyFile(fullSource, destination, ct);
                    sourceTouched = true;
                    File.Delete(fullSource);
                }
            }

            try
            {
                _journal.Append("Карантин", "Помещено в карантин", $"{name} ({PortablePaths.FormatBytes(sizeBytes)})", sameVolume ? 0 : sizeBytes, true, fullSource);
            }
            catch { }

            var msg = sameVolume
                ? "Объект перемещён в карантин (место освободится после очистки карантина)."
                : "Объект перенесён в карантин на другой диск.";
            return new OperationResult(true, msg, sameVolume ? 0 : sizeBytes, id);
        }
        catch (OperationCanceledException)
        {
            if (!sourceTouched) CleanupPartialSlot(slotDir);
            throw;
        }
        catch (Exception ex)
        {
            if (!sourceTouched) CleanupPartialSlot(slotDir);
            try { _journal.Append("Карантин", "Ошибка переноса", ex.Message, 0, false, fullSource); } catch { }
            return new OperationResult(false, $"Не удалось переместить в карантин: {ex.Message}");
        }
    }

    public async Task<OperationResult> RestoreAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() => RestoreInternal(id, ct), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private OperationResult RestoreInternal(string id, CancellationToken ct)
    {
        var item = ListItems().FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null)
            return new OperationResult(false, "Объект в карантине не найден.");

        if (File.Exists(item.OriginalPath) || Directory.Exists(item.OriginalPath))
            return new OperationResult(false, "На исходном месте уже существует файл или папка с таким именем. Восстановление отменено, чтобы не перезаписать данные.");

        var safetyCheck = _safety.ValidateTarget(item.OriginalPath);
        if (!safetyCheck.IsAllowed)
            return new OperationResult(false, $"Нельзя восстановить по исходному пути: {safetyCheck.Reason}");

        var payloadDir = Path.Combine(item.SlotPath, "payload");
        var source = item.IsDirectory
            ? payloadDir
            : Path.Combine(payloadDir, Path.GetFileName(item.OriginalPath));

        if (!Directory.Exists(source) && !File.Exists(source))
            return new OperationResult(false, "Сохранённые данные в карантине повреждены или отсутствуют.");

        var slotCheck = _safety.ValidateTarget(item.SlotPath, allowInsideWindowsTemp: false, allowInsideAtlasDataForQuarantineOps: true);
        if (!slotCheck.IsAllowed || SafetyGuard.IsReparsePoint(source))
            return new OperationResult(false, "Путь внутри карантина не прошёл проверку безопасности.");

        try
        {
            var parentDir = Path.GetDirectoryName(item.OriginalPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            var sameVolume = string.Equals(
                Path.GetPathRoot(source),
                Path.GetPathRoot(item.OriginalPath),
                StringComparison.OrdinalIgnoreCase);

            if (sameVolume)
            {
                if (item.IsDirectory) Directory.Move(source, item.OriginalPath);
                else File.Move(source, item.OriginalPath);
            }
            else
            {
                // Copy to a sibling staging path first, then atomically publish
                var staging = item.OriginalPath + $".atlas_restore_{Guid.NewGuid():N}";
                try
                {
                    if (item.IsDirectory)
                    {
                        CopyAndVerifyDirectory(source, staging, ct);
                        Directory.Move(staging, item.OriginalPath);
                        DeleteDirectoryNoFollow(source);
                    }
                    else
                    {
                        CopyAndVerifyFile(source, staging, ct);
                        File.Move(staging, item.OriginalPath, overwrite: false);
                        File.Delete(source);
                    }
                }
                catch
                {
                    try
                    {
                        if (Directory.Exists(staging)) DeleteDirectoryNoFollow(staging);
                        else if (File.Exists(staging)) File.Delete(staging);
                    }
                    catch { }
                    throw;
                }
            }

            try { Directory.Delete(item.SlotPath, true); } catch { }
            try { _journal.Append("Карантин", "Восстановлено", item.DisplayName, 0, true, item.OriginalPath); } catch { }
            return new OperationResult(true, "Объект успешно восстановлен.", item.SizeBytes, id);
        }
        catch (Exception ex)
        {
            _journal.Append("Карантин", "Ошибка восстановления", ex.Message, 0, false, item.OriginalPath);
            return new OperationResult(false, $"Не удалось восстановить: {ex.Message}");
        }
    }

    public async Task<OperationResult> DeletePermanentlyAsync(string id, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                var item = ListItems().FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
                if (item is null)
                    return new OperationResult(false, "Объект в карантине не найден.");

                var check = _safety.ValidateTarget(item.SlotPath, allowInsideWindowsTemp: false, allowInsideAtlasDataForQuarantineOps: true);
                if (!check.IsAllowed)
                    return new OperationResult(false, check.Reason ?? "Недопустимый путь карантина.");

                try
                {
                    DeleteDirectoryNoFollow(item.SlotPath);
                    _journal.Append("Карантин", "Удалено навсегда", $"{item.DisplayName} ({PortablePaths.FormatBytes(item.SizeBytes)})", item.SizeBytes, true, item.OriginalPath);
                    return new OperationResult(true, "Объект удалён из карантина навсегда.", item.SizeBytes, id);
                }
                catch (Exception ex)
                {
                    return new OperationResult(false, $"Не удалось удалить: {ex.Message}");
                }
            }, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationResult> PurgeAllAsync(CancellationToken ct = default)
    {
        var items = ListItems();
        long total = 0;
        int errors = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var res = await DeletePermanentlyAsync(item.Id, ct);
            if (res.Success) total += res.BytesAffected;
            else errors++;
        }
        return errors == 0
            ? new OperationResult(true, $"Карантин очищен. Освобождено {PortablePaths.FormatBytes(total)}.", total)
            : new OperationResult(false, $"Очищено частично. Освобождено {PortablePaths.FormatBytes(total)}, ошибок: {errors}.", total);
    }

    public static long CalculateDirectorySizeSafe(string dirPath, CancellationToken ct)
    {
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(dirPath);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();
            if (SafetyGuard.IsReparsePoint(current)) continue;

            try
            {
                foreach (var file in Directory.EnumerateFiles(current))
                {
                    ct.ThrowIfCancellationRequested();
                    if (SafetyGuard.IsReparsePoint(file)) continue;
                    try { total += new FileInfo(file).Length; } catch { }
                }
                foreach (var sub in Directory.EnumerateDirectories(current))
                {
                    if (!SafetyGuard.IsReparsePoint(sub))
                        stack.Push(sub);
                }
            }
            catch { }
        }
        return total;
    }

    private static bool ContainsReparsePoint(string dirPath, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(dirPath);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();
            if (SafetyGuard.IsReparsePoint(current)) return true;
            foreach (var f in Directory.EnumerateFiles(current))
                if (SafetyGuard.IsReparsePoint(f)) return true;
            foreach (var d in Directory.EnumerateDirectories(current))
            {
                if (SafetyGuard.IsReparsePoint(d)) return true;
                stack.Push(d);
            }
        }
        return false;
    }

    private static void CopyAndVerifyDirectory(string sourceDir, string destDir, CancellationToken ct)
    {
        if (ContainsReparsePoint(sourceDir, ct))
            throw new InvalidOperationException("Внутри папки обнаружена символьная ссылка — копирование остановлено.");

        Directory.CreateDirectory(destDir);
        var entries = new List<(string Src, string Dst)>();

        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(sourceDir, srcFile);
            var dstFile = Path.Combine(destDir, rel);
            entries.Add((srcFile, dstFile));
        }

        foreach (var (src, dst) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            CopyAndVerifyFile(src, dst, ct);
        }

        foreach (var srcSub in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, srcSub);
            Directory.CreateDirectory(Path.Combine(destDir, rel));
        }
    }

    private static void CopyAndVerifyFile(string source, string destination, CancellationToken ct)
    {
        var srcInfo = new FileInfo(source);
        var srcModified = srcInfo.LastWriteTimeUtc;
        byte[] srcHash;

        using (var srcStream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var dstStream = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                dstStream.Write(buffer, 0, read);
                sha.AppendData(buffer, 0, read);
            }
            dstStream.Flush(true);
            srcHash = sha.GetHashAndReset();
        }

        // Re-verify destination hash and confirm source wasn't mutated while copying
        var dstHash = ComputeSha256(destination, ct);
        if (!srcHash.AsSpan().SequenceEqual(dstHash))
            throw new IOException("Контрольная сумма скопированного файла не совпала — исходник не тронут.");

        var srcInfoAfter = new FileInfo(source);
        if (srcInfoAfter.Length != srcInfo.Length || srcInfoAfter.LastWriteTimeUtc != srcModified)
            throw new IOException("Исходный файл изменился во время копирования — перенос отменён.");
    }

    public static byte[] ComputeSha256(string path, CancellationToken ct = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, read);
        }
        return sha.GetHashAndReset();
    }

    public static void DeleteDirectoryNoFollow(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return;
        var rootAttrs = File.GetAttributes(dirPath);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dirPath, false);
            return;
        }
        foreach (var entry in Directory.EnumerateFileSystemEntries(dirPath))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if ((attrs & FileAttributes.Directory) != 0)
                    Directory.Delete(entry, false);
                else
                    File.Delete(entry);
            }
            else if ((attrs & FileAttributes.Directory) != 0)
            {
                DeleteDirectoryNoFollow(entry);
            }
            else
            {
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        var dirAttrs = File.GetAttributes(dirPath);
        if ((dirAttrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(dirPath, dirAttrs & ~FileAttributes.ReadOnly);
        Directory.Delete(dirPath, false);
    }

    private static void CleanupPartialSlot(string slotDir)
    {
        try
        {
            if (Directory.Exists(slotDir))
                DeleteDirectoryNoFollow(slotDir);
        }
        catch { }
    }

    private sealed record QuarantineMeta(
        string Id,
        string OriginalPath,
        string DisplayName,
        string Reason,
        bool IsDirectory,
        long SizeBytes,
        DateTimeOffset QuarantinedAt
    );
}
