using Atlas.Core.Native;
using Atlas.Core.Safety;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Windows.Management.Deployment;

namespace Atlas.Core.Services;

public enum ProgramSource
{
    Win32,
    Store,
    Dropped
}

public sealed record InstalledProgram(
    string Id,
    string Name,
    string Publisher,
    string Version,
    string InstallDate,
    long EstimatedSizeBytes,
    string InstallLocation,
    string UninstallCommand,
    string QuietUninstallCommand,
    string DisplayIconPath,
    int DisplayIconIndex,
    string RegistryKeyPath,
    bool IsMachineHive,
    string Architecture,
    ProgramSource Source,
    bool IsGhost,
    string? PackageFullName = null,
    bool IsPortableOrUnlisted = false
);

public enum LeftoverConfidence
{
    High,
    Medium
}

public sealed class LeftoverItem : ObservableObject
{
    private bool _isSelected;

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..10];
    public string Path { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string KindLabel { get; init; } = "";
    public string Reason { get; init; } = "";
    public long SizeBytes { get; init; }
    public bool IsRegistryKey { get; init; }
    public bool IsMachineRegistry { get; init; }
    public RegistryView RegistryViewKind { get; init; } = RegistryView.Default;
    public bool IsDirectory { get; init; }
    public LeftoverConfidence Confidence { get; init; }
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
    public string ConfidenceLabel => Confidence == LeftoverConfidence.High ? "Точно связано" : "Вероятно связано";
    public string SizeFormatted => IsRegistryKey ? "Реестр" : PortablePaths.FormatBytes(SizeBytes);
}

public sealed class OrphanedFolderItem
{
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
    public string LocationLabel { get; init; } = "";
    public long SizeBytes { get; init; }
    public DateTime LastModified { get; init; }
    public int DaysUnused { get; init; }
    public string Reason { get; init; } = "";
    public bool IsSelected { get; set; }
    public string SizeFormatted => PortablePaths.FormatBytes(SizeBytes);
    public string DateFormatted => LastModified.Year >= 1980 ? LastModified.ToString("dd.MM.yyyy") : "";
}

public sealed class ProgramsService
{
    private readonly SafetyGuard _safety;
    private readonly QuarantineService _quarantine;
    private readonly JournalService _journal;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "common", "shared", "system", "update", "updater", "setup",
        "install", "installer", "uninstall", "uninstaller", "program", "programs", "software",
        "application", "applications", "data", "files", "local", "roaming", "cache", "temp",
        "client", "desktop", "launcher", "service", "services", "driver", "drivers", "runtime",
        "redistributable", "package", "packages", "version", "release", "beta", "alpha", "corp",
        "corporation", "inc", "ltd", "llc", "gmbh", "technologies", "technology", "studio",
        "studios", "labs", "group", "foundation", "community", "edition", "professional", "home",
        "x64", "x86", "win64", "win32", "bit", "apps", "google", "mozilla", "adobe", "valve"
    };

    public ProgramsService(SafetyGuard safety, QuarantineService quarantine, JournalService journal)
    {
        _safety = safety;
        _quarantine = quarantine;
        _journal = journal;
    }

    public Task<List<InstalledProgram>> LoadProgramsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var list = new List<InstalledProgram>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var base64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var base32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var baseUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);

            ReadRegistryUninstall(base64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", true, "x64", list, seen, ct);
            ReadRegistryUninstall(base32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", true, "x86", list, seen, ct);
            ReadRegistryUninstall(baseUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", false, "Пользователь", list, seen, ct);

            // Native WinRT Microsoft Store apps — zero PowerShell!
            ReadStoreApps(list, ct);

            return list
                .OrderByDescending(p => p.IsGhost)
                .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }, ct);
    }

    private static void ReadRegistryUninstall(
        RegistryKey hive,
        string subKeyPath,
        bool isMachine,
        string arch,
        List<InstalledProgram> target,
        HashSet<string> seen,
        CancellationToken ct)
    {
        try
        {
            using var root = hive.OpenSubKey(subKeyPath, writable: false);
            if (root is null) return;

            foreach (var name in root.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var key = root.OpenSubKey(name, writable: false);
                    if (key is null) continue;

                    var sysComp = key.GetValue("SystemComponent");
                    if (sysComp is int sc && sc == 1) continue;

                    var parentKey = key.GetValue("ParentKeyName") as string;
                    if (!string.IsNullOrWhiteSpace(parentKey)) continue;

                    var releaseType = key.GetValue("ReleaseType") as string;
                    if (string.Equals(releaseType, "Security Update", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(releaseType, "Hotfix", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var displayName = (key.GetValue("DisplayName") as string)?.Trim();
                    if (string.IsNullOrWhiteSpace(displayName)) continue;

                    var uninstall = (key.GetValue("UninstallString") as string)?.Trim() ?? "";
                    var quietUninstall = (key.GetValue("QuietUninstallString") as string)?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(uninstall) && string.IsNullOrWhiteSpace(quietUninstall))
                        continue;

                    var version = (key.GetValue("DisplayVersion") as string)?.Trim() ?? "";
                    var publisher = (key.GetValue("Publisher") as string)?.Trim() ?? "";
                    var installDate = FormatInstallDate((key.GetValue("InstallDate") as string)?.Trim());
                    var installLocation = ExpandSafe((key.GetValue("InstallLocation") as string)?.Trim() ?? "");

                    long estimatedBytes = 0;
                    var estObj = key.GetValue("EstimatedSize");
                    if (estObj is int estInt && estInt > 0) estimatedBytes = estInt * 1024L;
                    else if (estObj is long estLong && estLong > 0) estimatedBytes = estLong * 1024L;

                    var (iconPath, iconIndex) = ParseIconLocation((key.GetValue("DisplayIcon") as string)?.Trim() ?? "");
                    var (uninstallExe, _) = ParseCommandLine(uninstall);

                    if (string.IsNullOrEmpty(iconPath) && !string.IsNullOrEmpty(uninstallExe) &&
                        !uninstallExe.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        iconPath = uninstallExe;
                    }

                    var dedupKey = $"{displayName}|{version}|{publisher}";
                    if (!seen.Add(dedupKey)) continue;

                    bool isGhost = DetectGhost(installLocation, uninstall, uninstallExe, iconPath);
                    var fullKeyPath = $"{(isMachine ? "HKLM" : "HKCU")}\\{subKeyPath}\\{name}";

                    target.Add(new InstalledProgram(
                        Id: $"win32:{fullKeyPath}",
                        Name: displayName,
                        Publisher: publisher,
                        Version: version,
                        InstallDate: installDate,
                        EstimatedSizeBytes: estimatedBytes,
                        InstallLocation: installLocation,
                        UninstallCommand: uninstall,
                        QuietUninstallCommand: quietUninstall,
                        DisplayIconPath: iconPath,
                        DisplayIconIndex: iconIndex,
                        RegistryKeyPath: $"{subKeyPath}\\{name}",
                        IsMachineHive: isMachine,
                        Architecture: arch,
                        Source: ProgramSource.Win32,
                        IsGhost: isGhost
                    ));
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ReadStoreApps(List<InstalledProgram> target, CancellationToken ct)
    {
        try
        {
            var pm = new PackageManager();
            var packages = pm.FindPackagesForUser("");
            foreach (var pkg in packages)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage || pkg.IsBundle || pkg.IsStub)
                        continue;

                    var sig = pkg.SignatureKind;
                    if (sig == Windows.ApplicationModel.PackageSignatureKind.System)
                        continue;

                    string displayName;
                    try { displayName = pkg.DisplayName; }
                    catch { continue; }

                    if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var publisher = "";
                    try { publisher = pkg.PublisherDisplayName ?? ""; } catch { }

                    var version = $"{pkg.Id.Version.Major}.{pkg.Id.Version.Minor}.{pkg.Id.Version.Build}.{pkg.Id.Version.Revision}";
                    var installPath = "";
                    try { installPath = pkg.InstalledLocation?.Path ?? ""; } catch { }

                    var installDate = "";
                    try
                    {
                        var dt = pkg.InstalledDate;
                        if (dt.Year >= 2000) installDate = dt.ToString("dd.MM.yyyy");
                    }
                    catch { }

                    var arch = pkg.Id.Architecture.ToString();
                    var fullName = pkg.Id.FullName;

                    // Try locating logo png for crisp icon fallback
                    var logoPath = "";
                    try
                    {
                        if (!string.IsNullOrEmpty(pkg.Logo?.LocalPath) && File.Exists(pkg.Logo.LocalPath))
                            logoPath = pkg.Logo.LocalPath;
                    }
                    catch { }

                    target.Add(new InstalledProgram(
                        Id: $"store:{fullName}",
                        Name: displayName,
                        Publisher: publisher,
                        Version: version,
                        InstallDate: installDate,
                        EstimatedSizeBytes: 0,
                        InstallLocation: installPath,
                        UninstallCommand: "",
                        QuietUninstallCommand: "",
                        DisplayIconPath: logoPath,
                        DisplayIconIndex: 0,
                        RegistryKeyPath: "",
                        IsMachineHive: false,
                        Architecture: arch,
                        Source: ProgramSource.Store,
                        IsGhost: false,
                        PackageFullName: fullName
                    ));
                }
                catch { }
            }
        }
        catch
        {
            // WinRT PackageManager unavailable on exotic environments; ignore gracefully
        }
    }

    private static bool DetectGhost(string installLocation, string rawUninstall, string uninstallExe, string iconPath)
    {
        bool isMsi = rawUninstall.Contains("msiexec", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(installLocation))
        {
            if (Directory.Exists(installLocation)) return false;

            // InstallLocation is explicitly set and missing; verify exe is also missing
            if (!isMsi && !string.IsNullOrWhiteSpace(uninstallExe) && File.Exists(uninstallExe))
                return false;
            if (!string.IsNullOrWhiteSpace(iconPath) && File.Exists(iconPath))
                return false;

            return true;
        }

        // Conservative: without InstallLocation, only flag if non-MSI uninstall exe clearly points to a non-existent path
        if (!isMsi && !string.IsNullOrWhiteSpace(uninstallExe) && Path.IsPathFullyQualified(uninstallExe) && !File.Exists(uninstallExe))
        {
            if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
                return true;
        }

        return false;
    }

    public InstalledProgram? ResolveDroppedPath(string droppedPath, IReadOnlyList<InstalledProgram> knownPrograms)
    {
        if (string.IsNullOrWhiteSpace(droppedPath)) return null;
        var full = Path.GetFullPath(droppedPath);

        string targetPath = full;
        if (full.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = Win32Interop.ResolveShortcutTarget(full);
            if (!string.IsNullOrWhiteSpace(resolved))
                targetPath = resolved;
        }

        var targetDir = Directory.Exists(targetPath) ? targetPath : Path.GetDirectoryName(targetPath) ?? "";
        var baseName = Path.GetFileNameWithoutExtension(full);

        // Try exact folder/icon/uninstall match first
        var match = knownPrograms.FirstOrDefault(p =>
            (!string.IsNullOrWhiteSpace(p.InstallLocation) && !string.IsNullOrWhiteSpace(targetDir) &&
             SafetyGuard.IsSameOrUnder(targetDir.TrimEnd('\\'), p.InstallLocation.TrimEnd('\\'))) ||
            (!string.IsNullOrWhiteSpace(p.DisplayIconPath) &&
             string.Equals(p.DisplayIconPath, targetPath, StringComparison.OrdinalIgnoreCase)));

        if (match is not null) return match;

        // Try normalized name match
        var normDrop = NormalizeForMatch(baseName);
        if (normDrop.Length >= 3)
        {
            match = knownPrograms.FirstOrDefault(p =>
                string.Equals(NormalizeForMatch(p.Name), normDrop, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }

        // Create unlisted/portable card so user can still inspect leftovers & jump to Space Map
        return new InstalledProgram(
            Id: $"dropped:{targetPath}",
            Name: string.IsNullOrWhiteSpace(baseName) ? Path.GetFileName(targetPath) : baseName,
            Publisher: "Перетащенный объект",
            Version: "",
            InstallDate: "",
            EstimatedSizeBytes: 0,
            InstallLocation: targetDir,
            UninstallCommand: "",
            QuietUninstallCommand: "",
            DisplayIconPath: File.Exists(targetPath) ? targetPath : "",
            DisplayIconIndex: 0,
            RegistryKeyPath: "",
            IsMachineHive: false,
            Architecture: "",
            Source: ProgramSource.Dropped,
            IsGhost: false,
            IsPortableOrUnlisted: true
        );
    }

    public async Task<OperationResult> RunStandardUninstallAsync(InstalledProgram program, CancellationToken ct = default)
    {
        if (program.Source == ProgramSource.Store && !string.IsNullOrWhiteSpace(program.PackageFullName))
        {
            try
            {
                var pm = new PackageManager();
                var op = pm.RemovePackageAsync(program.PackageFullName);
                var tcs = new TaskCompletionSource<DeploymentResult>();
                op.Completed = (info, status) =>
                {
                    try { tcs.TrySetResult(info.GetResults()); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                };
                using var reg = ct.Register(() => { try { op.Cancel(); } catch { } });
                var result = await tcs.Task;
                bool ok = result.ExtendedErrorCode is null;
                _journal.Append("Программы", ok ? "Удалено приложение Store" : "Ошибка удаления Store", program.Name, 0, ok, result.ErrorText);
                return ok
                    ? new OperationResult(true, $"Приложение «{program.Name}» удалено штатно.")
                    : new OperationResult(false, $"Не удалось удалить: {result.ErrorText}");
            }
            catch (Exception ex)
            {
                return new OperationResult(false, $"Ошибка удаления приложения Store: {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(program.UninstallCommand))
            return new OperationResult(false, "У этой программы нет встроенной команды удаления.");

        var (exe, args) = ParseCommandLine(program.UninstallCommand);
        if (string.IsNullOrWhiteSpace(exe))
            return new OperationResult(false, "Не удалось разобрать команду удаления.");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = true
            };
            using var proc = Process.Start(psi);
            if (proc is null)
                return new OperationResult(false, "Не удалось запустить программу удаления.");

            await proc.WaitForExitAsync(ct);
            bool ok = proc.ExitCode == 0 || proc.ExitCode == 3010;
            _journal.Append("Программы", "Штатное удаление", $"{program.Name} (код завершения: {proc.ExitCode})", 0, ok);
            return ok
                ? new OperationResult(true, proc.ExitCode == 3010
                    ? "Программа удалена (может потребоваться перезагрузка). Теперь можно найти остатки."
                    : "Штатный мастер удаления завершил работу. Теперь можно найти оставшиеся файлы.")
                : new OperationResult(false, $"Мастер удаления завершился с кодом {proc.ExitCode}. Проверьте, действительно ли программа удалена.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new OperationResult(false, "Запуск удаления отменён пользователем.");
        }
        catch (OperationCanceledException)
        {
            return new OperationResult(false, "Ожидание завершения удаления было остановлено. Вы можете проверить остатки вручную.");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Не удалось запустить удаление: {ex.Message}");
        }
    }

    public OperationResult RemoveGhostRegistryEntry(InstalledProgram program)
    {
        if (string.IsNullOrWhiteSpace(program.RegistryKeyPath))
            return new OperationResult(false, "Путь в реестре не найден.");

        if (program.IsMachineHive && !Win32Interop.IsElevated())
            return new OperationResult(false, "Для удаления общей записи реестра нужны права администратора. Нажмите «От администратора» слева внизу.");

        try
        {
            var view = program.IsMachineHive && string.Equals(program.Architecture, "x86", StringComparison.OrdinalIgnoreCase)
                ? RegistryView.Registry32
                : (program.IsMachineHive ? RegistryView.Registry64 : RegistryView.Default);
            using var hive = RegistryKey.OpenBaseKey(program.IsMachineHive ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, view);
            var parentPath = Path.GetDirectoryName(program.RegistryKeyPath);
            var keyName = Path.GetFileName(program.RegistryKeyPath);
            if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(keyName))
                return new OperationResult(false, "Некорректный путь записи реестра.");

            using var parent = hive.OpenSubKey(parentPath, writable: true);
            if (parent is null)
                return new OperationResult(false, "Не удалось открыть раздел реестра.");

            // Re-verify ghost status right before deleting
            using (var checkKey = parent.OpenSubKey(keyName, writable: false))
            {
                if (checkKey is null)
                    return new OperationResult(false, "Запись реестра уже удалена.");
                var curLoc = ExpandSafe((checkKey.GetValue("InstallLocation") as string)?.Trim() ?? "");
                var curUninst = (checkKey.GetValue("UninstallString") as string)?.Trim() ?? "";
                var (curExe, _) = ParseCommandLine(curUninst);
                var (curIcon, _) = ParseIconLocation((checkKey.GetValue("DisplayIcon") as string)?.Trim() ?? "");
                if (!DetectGhost(curLoc, curUninst, curExe, curIcon))
                    return new OperationResult(false, "Программа была восстановлена или её файлы существуют — удаление отменено.");
            }

            parent.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
            _journal.Append("Программы", "Удалена битая запись", program.Name, 0, true, program.RegistryKeyPath);
            return new OperationResult(true, $"Запись «{program.Name}» удалена из списка программ.");
        }
        catch (UnauthorizedAccessException)
        {
            return new OperationResult(false, "Недостаточно прав. Запустите Atlas от администратора.");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Не удалось удалить запись: {ex.Message}");
        }
    }

    public Task<List<string>> FindSettingsBackupCandidatesAsync(InstalledProgram program, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var tokens = BuildMatchTokens(program.Name, program.Publisher);
            var candidates = new List<string>();
            if (tokens.Count == 0) return candidates;

            string[] roots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            ];

            foreach (var root in roots.Where(Directory.Exists))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root))
                    {
                        var folderName = Path.GetFileName(dir);
                        if (MatchesTokens(folderName, tokens) && !SafetyGuard.IsReparsePoint(dir))
                            candidates.Add(dir);
                    }
                }
                catch { }
            }

            return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);
    }

    private static readonly HashSet<string> OrphanIgnoreFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "windows", "packages", "temp", "programs", "connecteddevicesplatform",
        "comms", "d3dscache", "diagnostics", "elevateddiagnostics", "fontcache", "identities",
        "intel", "amd", "nvidia", "nvidia corporation", "realtek", "package cache", "peerdistrepub",
        "publishers", "speech", "virtualstore", "winget", "dotnet", "nuget", "npm", "npm-cache",
        "pip", "uv", "cargo", "rustup", "google", "mozilla", "bravesoftware", "crashdumps",
        "squirreltemp", "start menu", "templates", "application data", "low", "history", "cache",
        "logs", "atlas", "adobe", "apple computer", "cef", "clr_optimization", "common files",
        "dxcache", "glcache", "gtk", "iconcache", "inetcache", "jetbrains", "localsettings",
        "msocache", "node-gyp", "onedrive", "openssh", "pipenv", "pkgconfig", "powershell",
        "python", "regid", "roaming", "scoop", "ssh", "symbols", "temporary internet files",
        "themes", "updates", "usoshared", "vs", "vscode", "windows defender", "windowsapps",
        "windows nt", "windows photo viewer", "windows portable devices", "windows sidebar",
        "windows security", "x64", "x86", "yarn", "pnpm", "chocolatey", "composer", "go",
        "gradle", "maven", "nvm", "pyenv", "conda", "anaconda", "miniconda", "docker", "wsl",
        "cursor", "antigravity", "openai", "codex", "git", "github", "cloudflare"
    };

    public Task<long> CalculateSafeProgramSizeAsync(string installLocation, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(installLocation) || !Directory.Exists(installLocation))
                return 0L;

            var check = _safety.ValidateTarget(installLocation);
            if (!check.IsAllowed)
                return 0L;

            return QuarantineService.CalculateDirectorySizeSafe(installLocation, ct);
        }, ct);
    }

    public Task<List<LeftoverItem>> ScanCombinedLeftoversAsync(
        IReadOnlyList<InstalledProgram> targets,
        IEnumerable<string>? protectedInstallLocations = null,
        CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var merged = new List<LeftoverItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                var found = await ScanLeftoversAsync(target, ct, protectedInstallLocations);
                foreach (var item in found)
                {
                    var key = item.IsRegistryKey
                        ? $"reg:{item.IsMachineRegistry}:{item.RegistryViewKind}:{item.Path}"
                        : $"fs:{item.Path}";
                    if (seen.Add(key))
                        merged.Add(item);
                }
            }

            return merged
                .OrderBy(r => r.Confidence)
                .ThenBy(r => r.IsRegistryKey)
                .ThenByDescending(r => r.SizeBytes)
                .ToList();
        }, ct);
    }

    public Task<List<OrphanedFolderItem>> ScanOrphanedAppFoldersAsync(
        IReadOnlyList<InstalledProgram> installedPrograms,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var knownTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in installedPrograms)
            {
                foreach (var t in BuildMatchTokens(p.Name, p.Publisher))
                {
                    var norm = NormalizeForMatch(t);
                    if (norm.Length >= 3) knownTokens.Add(norm);
                }
                if (!string.IsNullOrWhiteSpace(p.InstallLocation))
                {
                    var dirName = Path.GetFileName(p.InstallLocation.TrimEnd('\\'));
                    var normDir = NormalizeForMatch(dirName);
                    if (normDir.Length >= 3) knownTokens.Add(normDir);
                }
                if (!string.IsNullOrWhiteSpace(p.PackageFullName))
                {
                    var prefix = p.PackageFullName.Split('_')[0];
                    var normPkg = NormalizeForMatch(prefix);
                    if (normPkg.Length >= 3) knownTokens.Add(normPkg);
                }
            }

            var roots = new (string Dir, string Label)[]
            {
                (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppData\\Roaming"),
                (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AppData\\Local"),
                (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ProgramData")
            };

            var results = new List<OrphanedFolderItem>();
            var cutoff = DateTime.Now.AddDays(-3);

            foreach (var (root, label) in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                ct.ThrowIfCancellationRequested();

                IEnumerable<string> dirs;
                try { dirs = Directory.EnumerateDirectories(root); }
                catch { continue; }

                foreach (var dir in dirs)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (SafetyGuard.IsReparsePoint(dir)) continue;
                        var name = Path.GetFileName(dir);
                        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('.') || name.StartsWith('$'))
                            continue;
                        if (OrphanIgnoreFolders.Contains(name))
                            continue;

                        var norm = NormalizeForMatch(name);
                        if (norm.Length < 4) continue;

                        if (knownTokens.Any(tok =>
                            string.Equals(norm, tok, StringComparison.OrdinalIgnoreCase) ||
                            (tok.Length >= 5 && norm.Contains(tok, StringComparison.OrdinalIgnoreCase)) ||
                            (norm.Length >= 5 && tok.Contains(norm, StringComparison.OrdinalIgnoreCase))))
                        {
                            continue;
                        }

                        if (!_safety.ValidateTarget(dir).IsAllowed) continue;

                        var mtime = Directory.GetLastWriteTime(dir);
                        if (mtime > cutoff) continue;

                        long size = QuarantineService.CalculateDirectorySizeSafe(dir, ct);
                        if (size < 64 * 1024) continue;

                        int days = Math.Max(0, (int)(DateTime.Now - mtime).TotalDays);
                        results.Add(new OrphanedFolderItem
                        {
                            Path = dir,
                            Name = name,
                            LocationLabel = label,
                            SizeBytes = size,
                            LastModified = mtime,
                            DaysUnused = days,
                            Reason = $"Не найдено установленной программы с таким названием (не менялась {days} дн.)"
                        });
                    }
                    catch { }
                }
            }

            return results.OrderByDescending(r => r.SizeBytes).Take(120).ToList();
        }, ct);
    }

    public Task<List<LeftoverItem>> ScanLeftoversAsync(InstalledProgram program, CancellationToken ct = default, IEnumerable<string>? protectedInstallLocations = null)
    {
        return ScanLeftoversCoreAsync(program.Name, program.Publisher, program.InstallLocation, protectedInstallLocations, ct);
    }

    public Task<List<LeftoverItem>> ScanLeftoversByQueryAsync(string queryName, string? knownInstallPath = null, CancellationToken ct = default, IEnumerable<string>? protectedInstallLocations = null)
    {
        var trimmed = (queryName ?? "").Trim();
        if (trimmed.Length < 2)
            return Task.FromResult(new List<LeftoverItem>());

        return ScanLeftoversCoreAsync(trimmed, "", knownInstallPath ?? "", protectedInstallLocations, ct);
    }

    private Task<List<LeftoverItem>> ScanLeftoversCoreAsync(string appName, string publisher, string installLocation, IEnumerable<string>? protectedInstallLocations, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var results = new List<LeftoverItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tokens = BuildMatchTokens(appName, publisher);
            var protectedDirs = (protectedInstallLocations ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFullPath(p).TrimEnd('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool IsProtectedByActiveProgram(string candidateDir)
            {
                if (protectedDirs.Count == 0) return false;
                var norm = Path.GetFullPath(candidateDir).TrimEnd('\\');
                return protectedDirs.Any(pd => SafetyGuard.IsSameOrUnder(pd, norm) || SafetyGuard.IsSameOrUnder(norm, pd));
            }

            // 1. Install location itself if still exists
            if (!string.IsNullOrWhiteSpace(installLocation) && Directory.Exists(installLocation))
            {
                var check = _safety.ValidateTarget(installLocation);
                if (check.IsAllowed && seen.Add(installLocation))
                {
                    long size = QuarantineService.CalculateDirectorySizeSafe(installLocation, ct);
                    results.Add(new LeftoverItem
                    {
                        Path = installLocation,
                        DisplayName = Path.GetFileName(installLocation.TrimEnd('\\')),
                        KindLabel = "Папка установки",
                        Reason = $"Указана в карточке программы «{appName}» как место установки.",
                        SizeBytes = size,
                        IsDirectory = true,
                        Confidence = LeftoverConfidence.High
                    });
                }
            }

            // 2. User data, common data, and matching Program Files folders
            var searchRoots = new (string Path, string Label, bool RequireExactToken)[]
            {
                (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Настройки и профиль", false),
                (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Локальные данные и кэш", false),
                (Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Общие данные программ", false),
                (Path.GetTempPath(), "Временные файлы", false),
                (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Папка программ (x64)", true),
                (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Папка программ (x86)", true)
            };

            if (tokens.Count > 0)
            {
                foreach (var (root, label, exactOnly) in searchRoots)
                {
                    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        foreach (var dir in Directory.EnumerateDirectories(root))
                        {
                            ct.ThrowIfCancellationRequested();
                            var name = Path.GetFileName(dir);
                            var (matched, confidence, reasonWord) = EvaluateMatch(name, appName, tokens);
                            if (!matched) continue;
                            if (exactOnly && confidence != LeftoverConfidence.High) continue;
                            if (!seen.Add(dir)) continue;

                            var check = _safety.ValidateTarget(dir);
                            if (!check.IsAllowed) continue;
                            if (IsProtectedByActiveProgram(dir)) continue;

                            long size = QuarantineService.CalculateDirectorySizeSafe(dir, ct);
                            results.Add(new LeftoverItem
                            {
                                Path = dir,
                                DisplayName = name,
                                KindLabel = label,
                                Reason = $"Название папки совпадает с «{reasonWord}».",
                                SizeBytes = size,
                                IsDirectory = true,
                                Confidence = confidence
                            });
                        }
                    }
                    catch { }
                }

                // 3. Shortcuts pointing to missing install location or matching app name
                string[] shortcutDirs =
                [
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                    Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
                ];

                foreach (var dir in shortcutDirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        foreach (var lnk in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!seen.Add(lnk)) continue;
                            var linkName = Path.GetFileNameWithoutExtension(lnk);
                            var target = Win32Interop.ResolveShortcutTarget(lnk);

                            bool targetPointsToInstall = !string.IsNullOrWhiteSpace(target) &&
                                !string.IsNullOrWhiteSpace(installLocation) &&
                                SafetyGuard.IsSameOrUnder(target, installLocation);

                            var (nameMatch, conf, reasonWord) = EvaluateMatch(linkName, appName, tokens);
                            if (!targetPointsToInstall && !nameMatch) continue;
                            if (!_safety.ValidateTarget(lnk).IsAllowed) continue;

                            results.Add(new LeftoverItem
                            {
                                Path = lnk,
                                DisplayName = Path.GetFileName(lnk),
                                KindLabel = "Ярлык",
                                Reason = targetPointsToInstall
                                    ? $"Ярлык ссылается на папку программы «{appName}»."
                                    : $"Название ярлыка совпадает с «{reasonWord}».",
                                SizeBytes = new FileInfo(lnk).Length,
                                IsDirectory = false,
                                Confidence = targetPointsToInstall ? LeftoverConfidence.High : conf
                            });
                        }
                    }
                    catch { }
                }

                // 4. Registry leftover keys (explicit 64/32 views)
                using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                ScanRegistryLeftovers(hkcu, @"SOFTWARE", false, RegistryView.Default, appName, tokens, results, seen, ct);
                ScanRegistryLeftovers(hklm64, @"SOFTWARE", true, RegistryView.Registry64, appName, tokens, results, seen, ct);
                ScanRegistryLeftovers(hklm32, @"SOFTWARE", true, RegistryView.Registry32, appName, tokens, results, seen, ct);
            }

            return results
                .OrderBy(r => r.Confidence)
                .ThenBy(r => r.IsRegistryKey)
                .ThenByDescending(r => r.SizeBytes)
                .ToList();
        }, ct);
    }

    private static void ScanRegistryLeftovers(
        RegistryKey hive,
        string subPath,
        bool isMachine,
        RegistryView viewKind,
        string appName,
        List<string> tokens,
        List<LeftoverItem> results,
        HashSet<string> seen,
        CancellationToken ct)
    {
        try
        {
            using var root = hive.OpenSubKey(subPath, writable: false);
            if (root is null) return;
            var viewSuffix = viewKind == RegistryView.Registry32 ? " (32-бит)" : (viewKind == RegistryView.Registry64 ? " (64-бит)" : "");
            var hiveLabel = isMachine ? $"HKLM{viewSuffix}" : "HKCU";

            foreach (var keyName in root.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                if (string.Equals(keyName, "Microsoft", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(keyName, "Classes", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(keyName, "Policies", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(keyName, "WOW6432Node", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var (matched, conf, reasonWord) = EvaluateMatch(keyName, appName, tokens);
                if (!matched) continue;

                var fullKey = $"{hiveLabel}\\{viewKind}\\{subPath}\\{keyName}";
                if (!seen.Add(fullKey)) continue;

                results.Add(new LeftoverItem
                {
                    Path = $"{subPath}\\{keyName}",
                    DisplayName = $"{hiveLabel}\\...\\{keyName}",
                    KindLabel = isMachine ? $"Реестр (система{viewSuffix})" : "Реестр (пользователь)",
                    Reason = $"Раздел настроек в реестре совпадает с «{reasonWord}».",
                    SizeBytes = 0,
                    IsRegistryKey = true,
                    IsMachineRegistry = isMachine,
                    RegistryViewKind = viewKind,
                    Confidence = conf
                });
            }
        }
        catch { }
    }

    public async Task<OperationResult> RemoveLeftoverAsync(LeftoverItem item, bool permanent, CancellationToken ct = default)
    {
        if (item.IsRegistryKey)
        {
            if (item.IsMachineRegistry && !Win32Interop.IsElevated())
                return new OperationResult(false, "Для удаления системного раздела реестра нужны права администратора.");

            try
            {
                using var hive = RegistryKey.OpenBaseKey(
                    item.IsMachineRegistry ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                    item.IsMachineRegistry ? item.RegistryViewKind : RegistryView.Default);
                var parentPath = Path.GetDirectoryName(item.Path);
                var keyName = Path.GetFileName(item.Path);
                if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(keyName))
                    return new OperationResult(false, "Некорректный путь в реестре.");

                using var parent = hive.OpenSubKey(parentPath, writable: true);
                parent?.DeleteSubKeyTree(keyName, throwOnMissingSubKey: false);
                _journal.Append("Остатки программ", "Удалён ключ реестра", item.DisplayName, 0, true, item.Path);
                return new OperationResult(true, "Раздел реестра удалён.");
            }
            catch (Exception ex)
            {
                return new OperationResult(false, $"Не удалось удалить ключ реестра: {ex.Message}");
            }
        }

        if (!permanent)
            return await _quarantine.MoveToQuarantineAsync(item.Path, item.Reason, item.DisplayName, ct);

        var check = _safety.ValidateTarget(item.Path);
        if (!check.IsAllowed)
            return new OperationResult(false, check.Reason ?? "Удаление заблокировано.");

        return await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(item.Path)) QuarantineService.DeleteDirectoryNoFollow(item.Path);
                else if (File.Exists(item.Path)) File.Delete(item.Path);
                _journal.Append("Остатки программ", "Удалено навсегда", item.DisplayName, item.SizeBytes, true, item.Path);
                return new OperationResult(true, "Удалено.", item.SizeBytes);
            }
            catch (Exception ex)
            {
                return new OperationResult(false, $"Не удалось удалить: {ex.Message}");
            }
        }, ct);
    }

    private static readonly Regex WordSplitRegex = new(@"[^a-zA-Zа-яА-Я0-9]+", RegexOptions.Compiled);
    private static readonly Regex DigitsOnlyRegex = new(@"^\d+$", RegexOptions.Compiled);
    private static readonly Regex CamelSplitRegex = new(@"(?<=[a-zа-я])(?=[A-ZА-Я])", RegexOptions.Compiled);

    internal static List<string> BuildMatchTokens(string name, string publisher)
    {
        var tokens = new List<string>();
        var normName = NormalizeForMatch(name);
        if (normName.Length >= 4 && !StopWords.Contains(normName))
            tokens.Add(normName);

        foreach (var word in WordSplitRegex.Split(name ?? ""))
        {
            if (word.Length >= 4 && !StopWords.Contains(word) && !DigitsOnlyRegex.IsMatch(word))
                tokens.Add(word.ToLowerInvariant());

            // Also split CamelCase brand tokens generically (e.g. "MyAppName" -> "myapp", "name")
            var camelParts = CamelSplitRegex.Split(word);
            if (camelParts.Length >= 2)
            {
                foreach (var cp in camelParts)
                {
                    if (cp.Length >= 5 && !StopWords.Contains(cp))
                        tokens.Add(cp.ToLowerInvariant());
                }
            }
        }

        // Include distinct publisher brand token if available (non-generic)
        if (!string.IsNullOrWhiteSpace(publisher))
        {
            foreach (var pw in WordSplitRegex.Split(publisher))
            {
                if (pw.Length >= 5 && !StopWords.Contains(pw) && !DigitsOnlyRegex.IsMatch(pw))
                    tokens.Add(pw.ToLowerInvariant());
            }
        }

        return tokens.Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
    }

    private static bool MatchesTokens(string candidate, List<string> tokens)
    {
        var norm = NormalizeForMatch(candidate);
        if (norm.Length < 4) return false;
        return tokens.Any(t => string.Equals(norm, NormalizeForMatch(t), StringComparison.OrdinalIgnoreCase));
    }

    private static (bool Matched, LeftoverConfidence Confidence, string ReasonWord) EvaluateMatch(string candidate, string appName, List<string> tokens)
    {
        var normCand = NormalizeForMatch(candidate);
        var normApp = NormalizeForMatch(appName);
        if (normCand.Length < 4) return (false, LeftoverConfidence.Medium, "");

        if (normApp.Length >= 4 && string.Equals(normCand, normApp, StringComparison.OrdinalIgnoreCase))
            return (true, LeftoverConfidence.High, appName);

        foreach (var token in tokens)
        {
            var nt = NormalizeForMatch(token);
            if (nt.Length < 4) continue;
            if (string.Equals(normCand, nt, StringComparison.OrdinalIgnoreCase))
                return (true, LeftoverConfidence.High, token);
            if (nt.Length >= 6 && normCand.Contains(nt, StringComparison.OrdinalIgnoreCase) && !StopWords.Contains(candidate))
                return (true, LeftoverConfidence.Medium, token);
        }

        return (false, LeftoverConfidence.Medium, "");
    }

    private static string NormalizeForMatch(string s)
    {
        return WordSplitRegex.Replace(s ?? "", "").ToLowerInvariant();
    }

    private static string ExpandSafe(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return Environment.ExpandEnvironmentVariables(value.Trim('"', ' '));
    }

    private static string FormatInstallDate(string? yyyymmdd)
    {
        if (string.IsNullOrWhiteSpace(yyyymmdd) || yyyymmdd.Length != 8) return "";
        if (DateTime.TryParseExact(yyyymmdd, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var dt))
            return dt.ToString("dd.MM.yyyy");
        return "";
    }

    private static (string Path, int Index) ParseIconLocation(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", 0);
        int idx = 0;
        var clean = raw.Trim();
        var comma = clean.LastIndexOf(',');
        if (comma > 0 && int.TryParse(clean[(comma + 1)..].Trim(), out var parsed))
        {
            idx = parsed;
            clean = clean[..comma].Trim();
        }
        return (ExpandSafe(clean), idx);
    }

    public static (string Exe, string Args) ParseCommandLine(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return ("", "");
        var s = command.Trim();

        if (s.StartsWith('"'))
        {
            int endQuote = s.IndexOf('"', 1);
            if (endQuote > 1)
            {
                var exe = Environment.ExpandEnvironmentVariables(s[1..endQuote]);
                var args = s[(endQuote + 1)..].Trim();
                return (exe, args);
            }
        }

        var lower = s.ToLowerInvariant();
        int exeIdx = lower.IndexOf(".exe", StringComparison.Ordinal);
        if (exeIdx > 0)
        {
            var exe = Environment.ExpandEnvironmentVariables(s[..(exeIdx + 4)].Trim());
            var args = s[(exeIdx + 4)..].Trim();
            return (exe, args);
        }

        int space = s.IndexOf(' ');
        if (space > 0)
            return (Environment.ExpandEnvironmentVariables(s[..space]), s[(space + 1)..].Trim());

        return (Environment.ExpandEnvironmentVariables(s), "");
    }
}
