using Atlas.Core.Native;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Atlas.Core.Services;

public sealed class ContextMenuItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string ScopeLabel { get; init; } = "";
    public string KindLabel { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public string CompanyName { get; init; } = "";
    public bool IsMachineHive { get; init; }
    public string RegistrySubKeyPath { get; init; } = "";
    public string Clsid { get; init; } = "";
    public bool IsShellEx { get; init; }
    public bool IsMicrosoft { get; init; }
    public bool IsMissingTarget { get; init; }
    public bool IsEnabled { get; set; }
    public bool RequiresAdmin => IsMachineHive || IsShellEx;
    public bool CanToggle => !IsMicrosoft;
    public bool CanRemoveBroken => IsMissingTarget && !IsMicrosoft && !IsShellEx;
    public string SourceSummary => string.IsNullOrWhiteSpace(CompanyName) ? TargetPath : $"{CompanyName} · {TargetPath}";
}

/// <summary>
/// Manages Windows Explorer right-click context menu verbs (via LegacyDisable)
/// and ShellEx handlers (via official Shell Extensions\Blocked registry key).
/// Built-in Microsoft entries and uncertain handlers are strictly protected.
/// </summary>
public sealed class ContextMenuService
{
    private readonly JournalService _journal;
    private readonly PortablePaths? _paths;

    private const string BlockedExtensionsPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";

    private static readonly Regex ClsidRegex = new(@"^\{[0-9A-Fa-f\-]{36}\}$", RegexOptions.Compiled);

    private static readonly (string KeyPath, string Label)[] Scopes =
    [
        ("*", "Файлы"),
        ("Directory", "Папки"),
        (@"Directory\Background", "Фон папки"),
        ("Drive", "Диски")
    ];

    private static readonly HashSet<string> BuiltInSystemDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell32.dll",
        "windows.storage.dll",
        "explorerframe.dll",
        "zipfldr.dll",
        "sendmail.dll",
        "twext.dll",
        "stobject.dll",
        "appresolver.dll",
        "shdocvw.dll",
        "cscui.dll",
        "dfshim.dll",
        "acppage.dll",
        "rshx32.dll",
        "ntshrui.dll",
        "wpdshext.dll",
        "playto.dll",
        "storageusage.dll",
        "fvecpl.dll",
        "fde.dll",
        "syncui.dll",
        "mstask.dll",
        "ole32.dll",
        "comctl32.dll",
        "cmd.exe",
        "powershell.exe",
        "explorer.exe",
        "notepad.exe",
        "regedit.exe",
        "wt.exe"
    };

    public ContextMenuService(JournalService journal, PortablePaths? paths = null)
    {
        _journal = journal;
        _paths = paths;
    }

    public Task<List<ContextMenuItem>> LoadItemsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var results = new List<ContextMenuItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var blockedClsids = ReadBlockedClsids();

            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var hkcr = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);

            foreach (var (scopeKey, scopeLabel) in Scopes)
            {
                ct.ThrowIfCancellationRequested();
                ReadShellVerbs(hkcu, isMachine: false, scopeKey, scopeLabel, results, seen, ct);
                ReadShellVerbs(hklm, isMachine: true, scopeKey, scopeLabel, results, seen, ct);
                ReadShellExHandlers(hkcu, hkcr, isMachine: false, scopeKey, scopeLabel, blockedClsids, results, seen, ct);
                ReadShellExHandlers(hklm, hkcr, isMachine: true, scopeKey, scopeLabel, blockedClsids, results, seen, ct);
            }

            return results
                .OrderBy(i => i.IsMicrosoft)
                .ThenByDescending(i => i.IsMissingTarget)
                .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(i => i.ScopeLabel, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }, ct);
    }

    private static HashSet<string> ReadBlockedClsids()
    {
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(BlockedExtensionsPath, writable: false);
            if (key is null) return blocked;
            foreach (var name in key.GetValueNames())
            {
                if (ClsidRegex.IsMatch(name.Trim()))
                    blocked.Add(name.Trim());
            }
        }
        catch { }
        return blocked;
    }

    private static void ReadShellVerbs(
        RegistryKey hive,
        bool isMachine,
        string scopeKey,
        string scopeLabel,
        List<ContextMenuItem> results,
        HashSet<string> seen,
        CancellationToken ct)
    {
        var shellPath = $@"Software\Classes\{scopeKey}\shell";
        try
        {
            using var shellKey = hive.OpenSubKey(shellPath, writable: false);
            if (shellKey is null) return;

            foreach (var verb in shellKey.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(verb)) continue;

                var subPath = $@"{shellPath}\{verb}";
                var dedupeKey = $"verb|{(isMachine ? "HKLM" : "HKCU")}|{scopeKey}|{verb}";
                if (!seen.Add(dedupeKey)) continue;

                try
                {
                    using var verbKey = shellKey.OpenSubKey(verb, writable: false);
                    if (verbKey is null) continue;

                    using var cmdKey = verbKey.OpenSubKey("command", writable: false);
                    var rawCmd = cmdKey?.GetValue(null)?.ToString()?.Trim() ?? "";
                    var (exePath, _) = ProgramsService.ParseCommandLine(rawCmd);
                    exePath = ExpandCleanPath(exePath);

                    var rawName = verbKey.GetValue("MUIVerb")?.ToString()
                                  ?? verbKey.GetValue(null)?.ToString()
                                  ?? verb;
                    var displayName = CleanMenuLabel(rawName, verb);
                    bool hasDelegateExecute = cmdKey?.GetValue("DelegateExecute") is not null ||
                                              verbKey.GetValue("ExplorerCommandHandler") is not null ||
                                              verbKey.GetValue("CommandStateHandler") is not null;

                    bool enabled = verbKey.GetValue("LegacyDisable") is null;
                    bool hasPath = !string.IsNullOrWhiteSpace(exePath) && LooksLikeFilePath(exePath);
                    bool missing = hasPath && !File.Exists(exePath);

                    var (isMs, company) = ClassifyBinary(exePath, verb, rawName, cmdKey is not null ? rawCmd : "", hasDelegateExecute);

                    // Skip built-in pure verb stubs with no command unless it's clearly a user entry
                    if (string.IsNullOrWhiteSpace(rawCmd) && isMs)
                        continue;

                    results.Add(new ContextMenuItem
                    {
                        Id = dedupeKey,
                        Name = displayName,
                        ScopeLabel = scopeLabel,
                        KindLabel = "Команда",
                        TargetPath = string.IsNullOrWhiteSpace(exePath) ? rawCmd : exePath,
                        CompanyName = company,
                        IsMachineHive = isMachine,
                        RegistrySubKeyPath = subPath,
                        Clsid = "",
                        IsShellEx = false,
                        IsMicrosoft = isMs,
                        IsMissingTarget = missing,
                        IsEnabled = enabled
                    });
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ReadShellExHandlers(
        RegistryKey hive,
        RegistryKey hkcr,
        bool isMachine,
        string scopeKey,
        string scopeLabel,
        HashSet<string> blockedClsids,
        List<ContextMenuItem> results,
        HashSet<string> seen,
        CancellationToken ct)
    {
        var handlersPath = $@"Software\Classes\{scopeKey}\shellex\ContextMenuHandlers";
        try
        {
            using var handlersKey = hive.OpenSubKey(handlersPath, writable: false);
            if (handlersKey is null) return;

            foreach (var name in handlersKey.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(name)) continue;

                try
                {
                    using var itemKey = handlersKey.OpenSubKey(name, writable: false);
                    var rawClsid = (itemKey?.GetValue(null)?.ToString() ?? name).Trim();
                    if (!ClsidRegex.IsMatch(rawClsid)) continue;

                    var dedupeKey = $"shellex|{scopeKey}|{rawClsid}";
                    if (!seen.Add(dedupeKey)) continue;

                    string dllPath = "";
                    string clsidLabel = "";
                    try
                    {
                        using var clsidKey = hkcr.OpenSubKey($@"CLSID\{rawClsid}", writable: false);
                        clsidLabel = clsidKey?.GetValue(null)?.ToString()?.Trim() ?? "";
                        using var inproc = clsidKey?.OpenSubKey("InprocServer32", writable: false);
                        dllPath = ExpandCleanPath(inproc?.GetValue(null)?.ToString()?.Trim() ?? "");
                    }
                    catch { }

                    var displayName = CleanMenuLabel(
                        ClsidRegex.IsMatch(name) && !string.IsNullOrWhiteSpace(clsidLabel) ? clsidLabel : name,
                        rawClsid);

                    bool hasPath = !string.IsNullOrWhiteSpace(dllPath) && LooksLikeFilePath(dllPath);
                    bool missing = hasPath && !File.Exists(dllPath);
                    var (isMs, company) = ClassifyBinary(dllPath, name, string.IsNullOrWhiteSpace(clsidLabel) ? name : clsidLabel, "", hasDelegateOrModernHandler: string.IsNullOrWhiteSpace(dllPath));

                    results.Add(new ContextMenuItem
                    {
                        Id = dedupeKey,
                        Name = displayName,
                        ScopeLabel = scopeLabel,
                        KindLabel = "Расширение",
                        TargetPath = string.IsNullOrWhiteSpace(dllPath) ? rawClsid : dllPath,
                        CompanyName = company,
                        IsMachineHive = isMachine,
                        RegistrySubKeyPath = $@"{handlersPath}\{name}",
                        Clsid = rawClsid,
                        IsShellEx = true,
                        IsMicrosoft = isMs,
                        IsMissingTarget = missing,
                        IsEnabled = !blockedClsids.Contains(rawClsid)
                    });
                }
                catch { }
            }
        }
        catch { }
    }

    public OperationResult SetEnabled(ContextMenuItem item, bool enabled)
    {
        if (item.IsMicrosoft)
            return new OperationResult(false, "Встроенный пункт Windows защищён от изменения.");

        if (item.RequiresAdmin && !Win32Interop.IsElevated())
            return new OperationResult(false, "Для изменения этого пункта меню нужны права администратора.");

        try
        {
            if (item.IsShellEx)
            {
                if (!ClsidRegex.IsMatch(item.Clsid))
                    return new OperationResult(false, "Некорректный идентификатор расширения.");

                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var blockedKey = hklm.CreateSubKey(BlockedExtensionsPath, writable: true);
                if (blockedKey is null)
                    return new OperationResult(false, "Не удалось открыть список блокировки расширений.");

                if (enabled)
                    blockedKey.DeleteValue(item.Clsid, throwOnMissingValue: false);
                else
                    blockedKey.SetValue(item.Clsid, "Disabled by Atlas", RegistryValueKind.String);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(item.RegistrySubKeyPath) ||
                    !item.RegistrySubKeyPath.StartsWith(@"Software\Classes\", StringComparison.OrdinalIgnoreCase))
                {
                    return new OperationResult(false, "Некорректный путь в реестре.");
                }

                using var hive = item.IsMachineHive
                    ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                    : RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
                using var key = hive.OpenSubKey(item.RegistrySubKeyPath, writable: true);
                if (key is null)
                    return new OperationResult(false, "Пункт меню уже отсутствует в системе.");

                // Re-verify live registration before modifying
                using (var cmdKey = key.OpenSubKey("command", writable: false))
                {
                    var rawCmd = cmdKey?.GetValue(null)?.ToString()?.Trim() ?? "";
                    var (exePath, _) = ProgramsService.ParseCommandLine(rawCmd);
                    exePath = ExpandCleanPath(exePath);
                    var rawName = key.GetValue("MUIVerb")?.ToString() ?? key.GetValue(null)?.ToString() ?? "";
                    bool hasModernHandler = cmdKey?.GetValue("DelegateExecute") is not null ||
                                            key.GetValue("ExplorerCommandHandler") is not null ||
                                            key.GetValue("CommandStateHandler") is not null;
                    var verbName = Path.GetFileName(item.RegistrySubKeyPath);
                    var (liveIsMs, _) = ClassifyBinary(exePath, verbName, rawName, rawCmd, hasModernHandler);
                    if (liveIsMs)
                        return new OperationResult(false, "Встроенный или неопределённый пункт Windows защищён от изменения.");
                }

                if (enabled)
                    key.DeleteValue("LegacyDisable", throwOnMissingValue: false);
                else
                    key.SetValue("LegacyDisable", "", RegistryValueKind.String);
            }

            item.IsEnabled = enabled;
            _journal.Append("Меню ПКМ", enabled ? "Включено" : "Отключено", item.Name, 0, true, $"{item.ScopeLabel} · {item.KindLabel}");
            return new OperationResult(true, enabled ? $"«{item.Name}» снова включено." : $"«{item.Name}» отключено (можно вернуть в любой момент).");
        }
        catch (UnauthorizedAccessException)
        {
            return new OperationResult(false, "Недостаточно прав. Запустите Atlas от администратора.");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Не удалось изменить пункт меню: {ex.Message}");
        }
    }

    public OperationResult RemoveBrokenEntry(ContextMenuItem item)
    {
        if (!item.CanRemoveBroken)
            return new OperationResult(false, "Удалять можно только битые сторонние команды меню.");

        if (item.RequiresAdmin && !Win32Interop.IsElevated())
            return new OperationResult(false, "Для удаления этой записи нужны права администратора.");

        if (string.IsNullOrWhiteSpace(item.RegistrySubKeyPath) ||
            !item.RegistrySubKeyPath.StartsWith(@"Software\Classes\", StringComparison.OrdinalIgnoreCase))
        {
            return new OperationResult(false, "Некорректный путь в реестре.");
        }

        try
        {
            using var hive = item.IsMachineHive
                ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                : RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);

            using (var liveKey = hive.OpenSubKey(item.RegistrySubKeyPath, writable: false))
            {
                if (liveKey is null)
                    return new OperationResult(false, "Пункт меню уже отсутствует в системе.");

                using var cmdKey = liveKey.OpenSubKey("command", writable: false);
                var rawCmd = cmdKey?.GetValue(null)?.ToString()?.Trim() ?? "";
                var (exePath, _) = ProgramsService.ParseCommandLine(rawCmd);
                exePath = ExpandCleanPath(exePath);
                var rawName = liveKey.GetValue("MUIVerb")?.ToString() ?? liveKey.GetValue(null)?.ToString() ?? "";
                bool hasModernHandler = cmdKey?.GetValue("DelegateExecute") is not null ||
                                        liveKey.GetValue("ExplorerCommandHandler") is not null ||
                                        liveKey.GetValue("CommandStateHandler") is not null;
                var verbName = Path.GetFileName(item.RegistrySubKeyPath);
                var (liveIsMs, _) = ClassifyBinary(exePath, verbName, rawName, rawCmd, hasModernHandler);
                if (liveIsMs)
                    return new OperationResult(false, "Встроенный или неопределённый пункт Windows защищён от удаления.");
                if (string.IsNullOrWhiteSpace(exePath) || !LooksLikeFilePath(exePath) || File.Exists(exePath))
                    return new OperationResult(false, "Пункт больше не считается битым — список устарел, обновите его.");

                // Save a portable JSON backup of this registry branch into data/backups before removal
                if (_paths is not null)
                {
                    var snapshot = ExportKeySnapshot(liveKey);
                    var safeName = Regex.Replace(item.Name, @"[^A-Za-z0-9_\-]", "_");
                    var backupPath = Path.Combine(_paths.BackupsDir, $"ctxmenu_{DateTime.Now:yyyyMMdd_HHmmss}_{safeName}.json");
                    var json = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        Hive = item.IsMachineHive ? "HKLM" : "HKCU",
                        KeyPath = item.RegistrySubKeyPath,
                        SavedAt = DateTimeOffset.UtcNow,
                        Data = snapshot
                    }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                    PortablePaths.AtomicWriteAllText(backupPath, json);
                }
            }

            hive.DeleteSubKeyTree(item.RegistrySubKeyPath, throwOnMissingSubKey: false);
            _journal.Append("Меню ПКМ", "Удалён битый пункт", item.Name, 0, true, item.TargetPath);
            return new OperationResult(true, $"Битый пункт «{item.Name}» удалён (копия сохранена в data/backups).");
        }
        catch (UnauthorizedAccessException)
        {
            return new OperationResult(false, "Недостаточно прав. Запустите Atlas от администратора.");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Не удалось удалить пункт: {ex.Message}");
        }
    }

    internal static bool IsProtectedMicrosoftEntry(string binaryPath, string companyName)
    {
        if (!string.IsNullOrWhiteSpace(companyName) &&
            companyName.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(binaryPath))
            return false;

        var norm = binaryPath.Replace('/', '\\');
        var fileName = Path.GetFileName(norm);
        if (BuiltInSystemDlls.Contains(fileName))
            return true;

        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (norm.StartsWith(winDir + @"\System32\", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith(winDir + @"\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith(winDir + @"\WinSxS\", StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith(winDir + @"\servicing\", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static Dictionary<string, object?> ExportKeySnapshot(RegistryKey key)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var vName in key.GetValueNames())
            values[vName] = key.GetValue(vName)?.ToString();

        var subKeys = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var subName in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(subName, writable: false);
            if (sub is not null) subKeys[subName] = ExportKeySnapshot(sub);
        }

        return new Dictionary<string, object?> { ["Values"] = values, ["SubKeys"] = subKeys };
    }

    private static (bool IsMicrosoft, string Company) ClassifyBinary(string path, string keyName, string rawDisplayName, string rawCmd, bool hasDelegateOrModernHandler)
    {
        string company = "";
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                company = (info.CompanyName ?? "").Trim();
            }
            catch { }
        }

        bool isMs = hasDelegateOrModernHandler || IsProtectedMicrosoftEntry(path, company);
        if (!isMs && rawCmd.Contains("WindowsApps\\Microsoft.", StringComparison.OrdinalIgnoreCase))
            isMs = true;
        if (!isMs && (keyName.StartsWith("Windows.", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("open", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("edit", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("print", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("runas", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("find", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("explore", StringComparison.OrdinalIgnoreCase) ||
                      keyName.Equals("OpenInTerminal", StringComparison.OrdinalIgnoreCase)))
        {
            isMs = true;
        }
        if (!isMs && (rawDisplayName.StartsWith("@%SystemRoot%", StringComparison.OrdinalIgnoreCase) ||
                      rawDisplayName.StartsWith("@shell32.dll", StringComparison.OrdinalIgnoreCase)))
            isMs = true;

        return (isMs, company);
    }

    private static string ExpandCleanPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
    }

    private static bool LooksLikeFilePath(string path) =>
        path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static string CleanMenuLabel(string raw, string fallback)
    {
        var text = raw.Trim();
        if (text.StartsWith("@", StringComparison.Ordinal))
            return fallback.Replace("&", "");
        text = text.Replace("&", "").Trim();
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }
}
