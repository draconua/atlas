using Atlas.Core.Native;
using Atlas.Core.Safety;
using Atlas.Core.Storage;
using System.IO;
using System.Security.Cryptography;

namespace Atlas.Core.Services;

public enum CleanupCategory
{
    TempFiles,
    AppCaches,
    WindowsLeftovers,
    OldInstallers,
    Duplicates,
    LargeFiles,
    BrokenShortcuts
}

public enum CleanupMode
{
    Quarantine,
    DeletePermanent
}

public sealed class CleanupItem : ObservableObject
{
    private bool _isSelected;

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public CleanupCategory Category { get; init; }
    public string Path { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Reason { get; init; } = "";
    public string GroupKey { get; init; } = "";
    public string GroupLabel { get; init; } = "";
    public long SizeBytes { get; init; }
    public bool IsDirectory { get; init; }
    public DateTime LastModified { get; init; }
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
    public string SizeFormatted => PortablePaths.FormatBytes(SizeBytes);
    public string DateFormatted => LastModified.Year >= 1980 ? LastModified.ToString("dd.MM.yyyy") : "";
}

public sealed record SmartScanSummary(
    long TempBytes,
    int TempCount,
    long AppCacheBytes,
    int AppCacheCount,
    long OldInstallersBytes,
    int OldInstallersCount,
    int BrokenShortcutsCount,
    long RecycleBinBytes,
    long RecycleBinCount,
    int DriverIssuesCount,
    DateTimeOffset ScannedAt
)
{
    public long TotalCleanableBytes => TempBytes + AppCacheBytes + OldInstallersBytes + RecycleBinBytes;
}

public sealed record ScanProgress(string StatusText, int ItemsFound, long BytesFound);

public sealed record CleanupBatchResult(int Succeeded, int Failed, int SkippedLastCopy, long BytesFreed, string Message);

public sealed class CleanupService
{
    private readonly SafetyGuard _safety;
    private readonly QuarantineService _quarantine;
    private readonly JournalService _journal;
    private readonly SemaphoreSlim _executionLock = new(1, 1);

    private static readonly string[] InstallerExtensions = [".exe", ".msi", ".msix", ".msixbundle", ".appxbundle"];

    public CleanupService(SafetyGuard safety, QuarantineService quarantine, JournalService journal)
    {
        _safety = safety;
        _quarantine = quarantine;
        _journal = journal;
    }

    public Task<List<CleanupItem>> ScanTempFilesAsync(IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<CleanupItem>();
            long total = 0;
            var targets = new (string Dir, string Reason)[]
            {
                (Path.GetTempPath(), "Временные файлы текущего пользователя"),
                (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), "Системные временные файлы Windows"),
                (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "D3DSCache"), "Временный кэш графики DirectX")
            };

            foreach (var (dir, reason) in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) continue;

                try
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (SafetyGuard.IsReparsePoint(entry)) continue;
                        if (!_safety.ValidateTarget(entry).IsAllowed) continue;

                        try
                        {
                            bool isDir = Directory.Exists(entry);
                            long size = isDir
                                ? QuarantineService.CalculateDirectorySizeSafe(entry, ct)
                                : new FileInfo(entry).Length;
                            if (size == 0) continue;

                            var mtime = isDir ? Directory.GetLastWriteTime(entry) : File.GetLastWriteTime(entry);
                            items.Add(new CleanupItem
                            {
                                Category = CleanupCategory.TempFiles,
                                Path = entry,
                                DisplayName = Path.GetFileName(entry),
                                Reason = reason,
                                SizeBytes = size,
                                IsDirectory = isDir,
                                LastModified = mtime
                            });
                            total += size;
                            if (items.Count % 25 == 0)
                                progress?.Report(new ScanProgress("Проверка временных файлов...", items.Count, total));
                        }
                        catch { }
                    }
                }
                catch { }
            }

            // Thumbnail cache files in Explorer
            var explorerDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");
            if (Directory.Exists(explorerDir))
            {
                try
                {
                    foreach (var thumb in Directory.EnumerateFiles(explorerDir, "thumbcache_*.db"))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var fi = new FileInfo(thumb);
                            if (fi.Length == 0) continue;
                            items.Add(new CleanupItem
                            {
                                Category = CleanupCategory.TempFiles,
                                Path = thumb,
                                DisplayName = fi.Name,
                                Reason = "Кэш эскизов Проводника Windows — пересоздаётся автоматически",
                                SizeBytes = fi.Length,
                                IsDirectory = false,
                                LastModified = fi.LastWriteTime
                            });
                            total += fi.Length;
                        }
                        catch { }
                    }
                }
                catch { }
            }

            progress?.Report(new ScanProgress("Готово", items.Count, total));
            return items.OrderByDescending(i => i.SizeBytes).ToList();
        }, ct);
    }

    public Task<List<CleanupItem>> ScanWindowsLeftoversAsync(IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<CleanupItem>();
            long total = 0;
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            void ScanChildren(string dir, string reason)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || SafetyGuard.IsReparsePoint(dir))
                    return;
                try
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (SafetyGuard.IsReparsePoint(entry)) continue;
                        if (!_safety.ValidateTarget(entry).IsAllowed) continue;
                        try
                        {
                            bool isDir = Directory.Exists(entry);
                            long size = isDir
                                ? QuarantineService.CalculateDirectorySizeSafe(entry, ct)
                                : new FileInfo(entry).Length;
                            if (size == 0) continue;

                            items.Add(new CleanupItem
                            {
                                Category = CleanupCategory.WindowsLeftovers,
                                Path = entry,
                                DisplayName = Path.GetFileName(entry),
                                Reason = reason,
                                SizeBytes = size,
                                IsDirectory = isDir,
                                LastModified = isDir ? Directory.GetLastWriteTime(entry) : File.GetLastWriteTime(entry)
                            });
                            total += size;
                            if (items.Count % 20 == 0)
                                progress?.Report(new ScanProgress("Проверка хвостов Windows...", items.Count, total));
                        }
                        catch { }
                    }
                }
                catch { }
            }

            ScanChildren(Path.Combine(winDir, "SoftwareDistribution", "Download"), "Кэш загрузок обновлений Windows — при необходимости скачается снова");
            ScanChildren(Path.Combine(winDir, "Minidump"), "Небольшой дамп памяти после сбоя системы");
            ScanChildren(Path.Combine(winDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"), "Кэш доставки обновлений Windows");
            ScanChildren(Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportArchive"), "Архив отчётов об ошибках Windows");
            ScanChildren(Path.Combine(programData, "Microsoft", "Windows", "WER", "ReportQueue"), "Очередь отчётов об ошибках Windows");
            ScanChildren(Path.Combine(localAppData, "CrashDumps"), "Дампы падений приложений");

            // Check MEMORY.DMP exact file
            var memDump = Path.Combine(winDir, "MEMORY.DMP");
            if (File.Exists(memDump) && !SafetyGuard.IsReparsePoint(memDump) && _safety.ValidateTarget(memDump).IsAllowed)
            {
                try
                {
                    var fi = new FileInfo(memDump);
                    if (fi.Length > 0)
                    {
                        items.Add(new CleanupItem
                        {
                            Category = CleanupCategory.WindowsLeftovers,
                            Path = memDump,
                            DisplayName = fi.Name,
                            Reason = "Полный дамп памяти после синего экрана Windows",
                            SizeBytes = fi.Length,
                            IsDirectory = false,
                            LastModified = fi.LastWriteTime
                        });
                        total += fi.Length;
                    }
                }
                catch { }
            }

            // CBS archived .cab logs
            var cbsDir = Path.Combine(winDir, "Logs", "CBS");
            if (Directory.Exists(cbsDir) && !SafetyGuard.IsReparsePoint(cbsDir))
            {
                try
                {
                    foreach (var cab in Directory.EnumerateFiles(cbsDir, "*.cab"))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!_safety.ValidateTarget(cab).IsAllowed) continue;
                        var fi = new FileInfo(cab);
                        if (fi.Length == 0) continue;
                        items.Add(new CleanupItem
                        {
                            Category = CleanupCategory.WindowsLeftovers,
                            Path = cab,
                            DisplayName = fi.Name,
                            Reason = "Архив старого журнала обновлений компонентов Windows",
                            SizeBytes = fi.Length,
                            IsDirectory = false,
                            LastModified = fi.LastWriteTime
                        });
                        total += fi.Length;
                    }
                }
                catch { }
            }

            progress?.Report(new ScanProgress("Готово", items.Count, total));
            return items.OrderByDescending(i => i.SizeBytes).ToList();
        }, ct);
    }

    public Task<List<CleanupItem>> ScanAppCachesAsync(IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<CleanupItem>();
            long total = 0;
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            void AddFolderIfExists(string path, string appName, string detail)
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(path) || SafetyGuard.IsReparsePoint(path)) return;
                if (!_safety.ValidateTarget(path).IsAllowed) return;
                long size = QuarantineService.CalculateDirectorySizeSafe(path, ct);
                if (size < 1024 * 128) return; // skip tiny <128KB
                items.Add(new CleanupItem
                {
                    Category = CleanupCategory.AppCaches,
                    Path = path,
                    DisplayName = $"{appName} — {detail}",
                    Reason = $"Безопасный кэш {appName}. Переписки, пароли, логины и сохранения не затрагиваются.",
                    SizeBytes = size,
                    IsDirectory = true,
                    LastModified = Directory.GetLastWriteTime(path)
                });
                total += size;
                progress?.Report(new ScanProgress($"Проверка кэша {appName}...", items.Count, total));
            }

            // Telegram Desktop
            AddFolderIfExists(Path.Combine(roaming, "Telegram Desktop", "tdata", "user_data", "cache"), "Telegram", "кэш файлов");
            AddFolderIfExists(Path.Combine(roaming, "Telegram Desktop", "tdata", "user_data", "media_cache"), "Telegram", "кэш медиа");

            // Discord
            AddFolderIfExists(Path.Combine(roaming, "discord", "Cache"), "Discord", "кэш интерфейса");
            AddFolderIfExists(Path.Combine(roaming, "discord", "Code Cache"), "Discord", "кэш скриптов");
            AddFolderIfExists(Path.Combine(roaming, "discord", "GPUCache"), "Discord", "графический кэш");

            // Steam
            var steamRoots = new[] { Path.Combine(pf86, "Steam"), @"C:\Steam", @"D:\Steam" }
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var steam in steamRoots)
            {
                AddFolderIfExists(Path.Combine(steam, "appcache", "httpcache"), "Steam", "веб-кэш");
                AddFolderIfExists(Path.Combine(steam, "depotcache"), "Steam", "временный кэш загрузок");
            }
            AddFolderIfExists(Path.Combine(local, "Steam", "htmlcache"), "Steam", "кэш браузера Steam");

            // Chromium browsers (strictly Cache / Code Cache / GPUCache inside profiles)
            var chromium = new (string Name, string UserData)[]
            {
                ("Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data")),
                ("Microsoft Edge", Path.Combine(local, "Microsoft", "Edge", "User Data")),
                ("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"))
            };
            foreach (var (name, userData) in chromium)
            {
                if (!Directory.Exists(userData)) continue;
                foreach (var profile in Directory.EnumerateDirectories(userData))
                {
                    var pName = Path.GetFileName(profile);
                    if (!string.Equals(pName, "Default", StringComparison.OrdinalIgnoreCase) &&
                        !pName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    AddFolderIfExists(Path.Combine(profile, "Cache"), name, $"кэш ({pName})");
                    AddFolderIfExists(Path.Combine(profile, "Code Cache"), name, $"кэш кода ({pName})");
                    AddFolderIfExists(Path.Combine(profile, "GPUCache"), name, $"графический кэш ({pName})");
                }
            }

            // Firefox
            var ffProfiles = Path.Combine(local, "Mozilla", "Firefox", "Profiles");
            if (Directory.Exists(ffProfiles))
            {
                foreach (var profile in Directory.EnumerateDirectories(ffProfiles))
                {
                    AddFolderIfExists(Path.Combine(profile, "cache2", "entries"), "Firefox", $"кэш ({Path.GetFileName(profile)})");
                }
            }

            progress?.Report(new ScanProgress("Готово", items.Count, total));
            return items.OrderByDescending(i => i.SizeBytes).ToList();
        }, ct);
    }

    public Task<List<CleanupItem>> ScanOldInstallersAsync(int minAgeDays = 30, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<CleanupItem>();
            long total = 0;
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (!Directory.Exists(downloads)) return items;

            var cutoff = DateTime.Now.AddDays(-Math.Max(0, minAgeDays));
            try
            {
                var opts = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 3
                };

                foreach (var file in Directory.EnumerateFiles(downloads, "*", opts))
                {
                    ct.ThrowIfCancellationRequested();
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (!InstallerExtensions.Contains(ext)) continue;
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.LastWriteTime > cutoff) continue;
                        var ageDays = (int)(DateTime.Now - fi.LastWriteTime).TotalDays;
                        items.Add(new CleanupItem
                        {
                            Category = CleanupCategory.OldInstallers,
                            Path = file,
                            DisplayName = fi.Name,
                            Reason = $"Установщик в «Загрузках» лежит уже {ageDays} дн. Обычно после установки он не нужен.",
                            SizeBytes = fi.Length,
                            IsDirectory = false,
                            LastModified = fi.LastWriteTime
                        });
                        total += fi.Length;
                    }
                    catch { }
                }
            }
            catch { }

            progress?.Report(new ScanProgress("Готово", items.Count, total));
            return items.OrderByDescending(i => i.SizeBytes).ToList();
        }, ct);
    }

    public Task<List<CleanupItem>> ScanDuplicatesAsync(IReadOnlyList<string> rootFolders, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var bySize = new Dictionary<long, List<string>>();
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = true
            };

            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0;
            foreach (var root in rootFolders.Where(Directory.Exists))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", opts))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var normFile = Path.GetFullPath(file);
                        if (!seenFiles.Add(normFile)) continue;
                        var fi = new FileInfo(normFile);
                        if (fi.Length < 4096) continue; // skip tiny files <4KB
                        if (!bySize.TryGetValue(fi.Length, out var bucket))
                        {
                            bucket = [];
                            bySize[fi.Length] = bucket;
                        }
                        bucket.Add(normFile);
                        scanned++;
                        if (scanned % 250 == 0)
                            progress?.Report(new ScanProgress($"Сравнение размеров ({scanned} файлов)...", 0, 0));
                    }
                    catch { }
                }
            }

            // Stage 2: partial hash (first 4KB + last 4KB)
            var items = new List<CleanupItem>();
            long dupBytes = 0;
            int groupIndex = 0;

            foreach (var kv in bySize.Where(kv => kv.Value.Count >= 2).OrderByDescending(kv => kv.Key))
            {
                ct.ThrowIfCancellationRequested();
                var byPartial = new Dictionary<string, List<string>>();
                foreach (var f in kv.Value)
                {
                    ct.ThrowIfCancellationRequested();
                    var partial = TryPartialHash(f, kv.Key);
                    if (partial is null) continue;
                    if (!byPartial.TryGetValue(partial, out var pb))
                    {
                        pb = [];
                        byPartial[partial] = pb;
                    }
                    pb.Add(f);
                }

                // Stage 3: full SHA-256 only on partial-hash matches
                foreach (var pGroup in byPartial.Values.Where(g => g.Count >= 2))
                {
                    var byFull = new Dictionary<string, List<string>>();
                    foreach (var f in pGroup)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var fullHex = Convert.ToHexString(QuarantineService.ComputeSha256(f, ct));
                            if (!byFull.TryGetValue(fullHex, out var fb))
                            {
                                fb = [];
                                byFull[fullHex] = fb;
                            }
                            fb.Add(f);
                        }
                        catch { }
                    }

                    foreach (var (hash, exactFiles) in byFull.Where(g => g.Value.Count >= 2))
                    {
                        groupIndex++;
                        var groupKey = $"dup:{hash[..16]}";
                        var label = $"Группа {groupIndex} — {exactFiles.Count} одинаковых копий по {PortablePaths.FormatBytes(kv.Key)}";
                        foreach (var f in exactFiles.OrderBy(File.GetCreationTimeUtc))
                        {
                            var fi = new FileInfo(f);
                            items.Add(new CleanupItem
                            {
                                Category = CleanupCategory.Duplicates,
                                Path = f,
                                DisplayName = fi.Name,
                                Reason = "Точная побайтовая копия. Atlas не позволит удалить последнюю копию в группе.",
                                GroupKey = groupKey,
                                GroupLabel = label,
                                SizeBytes = fi.Length,
                                IsDirectory = false,
                                LastModified = fi.LastWriteTime
                            });
                        }
                        dupBytes += kv.Key * (exactFiles.Count - 1);
                        progress?.Report(new ScanProgress($"Найдено групп дубликатов: {groupIndex}...", items.Count, dupBytes));
                    }
                }
            }

            progress?.Report(new ScanProgress("Готово", items.Count, dupBytes));
            return items;
        }, ct);
    }

    public Task<List<CleanupItem>> ScanLargeFilesAsync(IReadOnlyList<string> rootFolders, long minSizeBytes, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<CleanupItem>();
            long total = 0;
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = true
            };

            foreach (var root in rootFolders.Where(Directory.Exists))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", opts))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var fi = new FileInfo(file);
                        if (fi.Length < minSizeBytes) continue;
                        items.Add(new CleanupItem
                        {
                            Category = CleanupCategory.LargeFiles,
                            Path = file,
                            DisplayName = fi.Name,
                            Reason = $"Крупный файл (больше {PortablePaths.FormatBytes(minSizeBytes)}).",
                            SizeBytes = fi.Length,
                            IsDirectory = false,
                            LastModified = fi.LastWriteTime
                        });
                        total += fi.Length;
                        if (items.Count % 10 == 0)
                            progress?.Report(new ScanProgress("Поиск крупных файлов...", items.Count, total));
                    }
                    catch { }
                }
            }

            progress?.Report(new ScanProgress("Готово", items.Count, total));
            return items.OrderByDescending(i => i.SizeBytes).Take(300).ToList();
        }, ct);
    }

    public Task<List<CleanupItem>> ScanBrokenShortcutsAsync(IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<CleanupItem>();
            string[] dirs =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            ];

            foreach (var dir in dirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach (var lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var target = Win32Interop.ResolveShortcutTarget(lnk);
                        if (string.IsNullOrWhiteSpace(target)) continue; // Ignore Store / shell / MSI advertised shortcuts
                        if (!Path.IsPathFullyQualified(target)) continue;
                        if (target.StartsWith(@"\\", StringComparison.Ordinal)) continue; // Ignore offline network shares

                        if (!File.Exists(target) && !Directory.Exists(target))
                        {
                            var fi = new FileInfo(lnk);
                            items.Add(new CleanupItem
                            {
                                Category = CleanupCategory.BrokenShortcuts,
                                Path = lnk,
                                DisplayName = fi.Name,
                                Reason = $"Ведёт к отсутствующему объекту: {target}",
                                SizeBytes = fi.Length,
                                IsDirectory = false,
                                LastModified = fi.LastWriteTime
                            });
                        }
                    }
                }
                catch { }
            }

            progress?.Report(new ScanProgress("Готово", items.Count, items.Sum(i => i.SizeBytes)));
            return items;
        }, ct);
    }

    public async Task<CleanupBatchResult> ExecuteCleanupAsync(
        IReadOnlyList<CleanupItem> selectedItems,
        CleanupMode mode,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await _executionLock.WaitAsync(ct);
        try
        {
            // Enforce last-copy protection for duplicates on backend level
            var safeList = new List<CleanupItem>();
            int skippedLastCopy = 0;

            var dupGroups = selectedItems
                .Where(i => i.Category == CleanupCategory.Duplicates && !string.IsNullOrEmpty(i.GroupKey))
                .GroupBy(i => i.GroupKey);

            var blockedIds = new HashSet<string>();
            foreach (var g in dupGroups)
            {
                // Without authoritative total group counts, always preserve the first item in each group
                var first = g.FirstOrDefault();
                if (first is not null) blockedIds.Add(first.Id);
            }

            foreach (var item in selectedItems)
            {
                if (blockedIds.Contains(item.Id)) { skippedLastCopy++; continue; }
                safeList.Add(item);
            }

            return await ExecuteInternalAsync(safeList, mode, skippedLastCopy, progress, ct);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    public async Task<CleanupBatchResult> ExecuteCleanupWithDuplicateGuardAsync(
        IReadOnlyList<CleanupItem> selectedItems,
        IReadOnlyDictionary<string, int> totalCopiesPerGroup,
        CleanupMode mode,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await _executionLock.WaitAsync(ct);
        try
        {
            var safeList = new List<CleanupItem>();
            int skippedLastCopy = 0;
            var selectedCountByGroup = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in selectedItems)
            {
                if (item.Category == CleanupCategory.Duplicates && !string.IsNullOrEmpty(item.GroupKey))
                {
                    int totalInGroup = totalCopiesPerGroup.TryGetValue(item.GroupKey, out var c) ? c : 1;
                    int alreadySelected = selectedCountByGroup.TryGetValue(item.GroupKey, out var s) ? s : 0;
                    if (alreadySelected + 1 >= totalInGroup)
                    {
                        skippedLastCopy++;
                        continue;
                    }
                    selectedCountByGroup[item.GroupKey] = alreadySelected + 1;
                }
                safeList.Add(item);
            }

            return await ExecuteInternalAsync(safeList, mode, skippedLastCopy, progress, ct);
        }
        finally
        {
            _executionLock.Release();
        }
    }

    private async Task<CleanupBatchResult> ExecuteInternalAsync(
        List<CleanupItem> items,
        CleanupMode mode,
        int skippedLastCopy,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        int succeeded = 0;
        int failed = 0;
        long bytesFreed = 0;

        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = items[i];
            progress?.Report($"Обработка {i + 1} из {items.Count}: {item.DisplayName}");

            var check = _safety.ValidateTarget(item.Path);
            if (!check.IsAllowed)
            {
                failed++;
                continue;
            }

            if (!File.Exists(item.Path) && !Directory.Exists(item.Path))
            {
                continue;
            }

            if (mode == CleanupMode.Quarantine)
            {
                var res = await _quarantine.MoveToQuarantineAsync(item.Path, item.Reason, item.DisplayName, ct);
                if (res.Success) { succeeded++; bytesFreed += res.BytesAffected; }
                else failed++;
            }
            else
            {
                bool ok = await Task.Run(() =>
                {
                    try
                    {
                        if (Directory.Exists(item.Path)) QuarantineService.DeleteDirectoryNoFollow(item.Path);
                        else if (File.Exists(item.Path)) File.Delete(item.Path);
                        return true;
                    }
                    catch { return false; }
                }, ct);

                if (ok)
                {
                    succeeded++;
                    bytesFreed += item.SizeBytes;
                }
                else
                {
                    failed++;
                }
            }
        }

        string actionLabel = mode == CleanupMode.Quarantine ? "Очистка в карантин" : "Очистка (удалено навсегда)";
        _journal.Append("Очистка", actionLabel, $"Обработано: {succeeded}, ошибок: {failed}, оставлено копий: {skippedLastCopy}", bytesFreed, failed == 0);

        var msg = mode == CleanupMode.Quarantine
            ? $"Готово: перемещено в карантин {succeeded} (место освободится после очистки карантина)."
            : $"Готово: удалено {succeeded}, освобождено {PortablePaths.FormatBytes(bytesFreed)}.";
        if (skippedLastCopy > 0) msg += $" Защищено последних копий дубликатов: {skippedLastCopy}.";
        if (failed > 0) msg += $" Пропущено (занято/нет доступа): {failed}.";
        return new CleanupBatchResult(succeeded, failed, skippedLastCopy, bytesFreed, msg);
    }

    public async Task<SmartScanSummary> RunSmartScanAsync(
        DriversService driversService,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        progress?.Report("Проверка временных файлов...");
        var tempTask = ScanTempFilesAsync(null, ct);
        progress?.Report("Проверка безопасных кэшей программ...");
        var cacheTask = ScanAppCachesAsync(null, ct);
        progress?.Report("Проверка старых установщиков...");
        var instTask = ScanOldInstallersAsync(30, null, ct);
        progress?.Report("Проверка битых ярлыков...");
        var lnkTask = ScanBrokenShortcutsAsync(null, ct);
        var binInfo = Win32Interop.QueryRecycleBin();
        progress?.Report("Проверка устройств и драйверов...");
        var drvTask = driversService.ScanDevicesAsync(onlyProblems: true, ct);

        await Task.WhenAll(tempTask, cacheTask, instTask, lnkTask, drvTask);

        return new SmartScanSummary(
            TempBytes: tempTask.Result.Sum(i => i.SizeBytes),
            TempCount: tempTask.Result.Count,
            AppCacheBytes: cacheTask.Result.Sum(i => i.SizeBytes),
            AppCacheCount: cacheTask.Result.Count,
            OldInstallersBytes: instTask.Result.Sum(i => i.SizeBytes),
            OldInstallersCount: instTask.Result.Count,
            BrokenShortcutsCount: lnkTask.Result.Count,
            RecycleBinBytes: binInfo.SizeBytes,
            RecycleBinCount: binInfo.ItemCount,
            DriverIssuesCount: drvTask.Result.Count,
            ScannedAt: DateTimeOffset.Now
        );
    }

    private static string? TryPartialHash(string path, long length)
    {
        try
        {
            const int chunk = 4096;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[chunk];
            int r1 = fs.Read(buf, 0, Math.Min(chunk, (int)Math.Min(length, int.MaxValue)));
            sha.AppendData(buf, 0, r1);
            if (length > chunk)
            {
                fs.Seek(-chunk, SeekOrigin.End);
                int r2 = fs.Read(buf, 0, chunk);
                sha.AppendData(buf, 0, r2);
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        catch
        {
            return null;
        }
    }
}
