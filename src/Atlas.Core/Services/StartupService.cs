using Atlas.Core.Native;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.IO;

namespace Atlas.Core.Services;

public enum StartupSourceKind
{
    HkcuRun,
    HklmRun,
    HklmRun32,
    UserStartupFolder,
    CommonStartupFolder
}

public sealed class StartupItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string SourceLabel { get; init; } = "";
    public StartupSourceKind Source { get; init; }
    public bool IsEnabled { get; set; }
    public bool RequiresAdmin => Source is StartupSourceKind.HklmRun or StartupSourceKind.HklmRun32 or StartupSourceKind.CommonStartupFolder;
}

/// <summary>
/// Reads and reversibly toggles Windows startup entries using the exact same
/// StartupApproved binary format used by Windows Task Manager (including Run32).
/// </summary>
public sealed class StartupService
{
    private readonly JournalService _journal;

    private const string RunPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Path = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedRun32 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string ApprovedFolder = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    public StartupService(JournalService journal)
    {
        _journal = journal;
    }

    public Task<List<StartupItem>> LoadItemsAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var list = new List<StartupItem>();

            using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default);
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);

            ReadRunKey(hkcu, RunPath, ApprovedRun, StartupSourceKind.HkcuRun, "Пользователь (реестр)", list, ct);
            ReadRunKey(hklm64, RunPath, ApprovedRun, StartupSourceKind.HklmRun, "Система (реестр 64-бит)", list, ct);
            ReadRunKey(hklm32, RunPath, ApprovedRun32, StartupSourceKind.HklmRun32, "Система (реестр 32-бит)", list, ct);

            ReadStartupFolder(
                Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                Registry.CurrentUser,
                StartupSourceKind.UserStartupFolder,
                "Папка автозагрузки",
                list, ct);

            ReadStartupFolder(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup),
                Registry.LocalMachine,
                StartupSourceKind.CommonStartupFolder,
                "Общая папка автозагрузки",
                list, ct);

            return list.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }, ct);
    }

    private static void ReadRunKey(
        RegistryKey hive,
        string runPath,
        string approvedPath,
        StartupSourceKind kind,
        string label,
        List<StartupItem> list,
        CancellationToken ct)
    {
        try
        {
            using var key = hive.OpenSubKey(runPath, writable: false);
            if (key is null) return;
            var approvedStates = ReadApprovedStates(hive, approvedPath);

            foreach (var name in key.GetValueNames())
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var cmd = key.GetValue(name)?.ToString()?.Trim() ?? "";
                var (exe, _) = ProgramsService.ParseCommandLine(cmd);
                bool enabled = !approvedStates.TryGetValue(name, out var st) || st;

                list.Add(new StartupItem
                {
                    Id = $"{kind}:{name}",
                    Name = name,
                    Command = cmd,
                    ExecutablePath = exe,
                    SourceLabel = label,
                    Source = kind,
                    IsEnabled = enabled
                });
            }
        }
        catch { }
    }

    private static void ReadStartupFolder(
        string folder,
        RegistryKey hive,
        StartupSourceKind kind,
        string label,
        List<StartupItem> list,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return;
        var approvedStates = ReadApprovedStates(hive, ApprovedFolder);

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                ct.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(file);
                if (string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;

                var target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? Win32Interop.ResolveShortcutTarget(file) ?? file
                    : file;
                bool enabled = !approvedStates.TryGetValue(fileName, out var st) || st;

                list.Add(new StartupItem
                {
                    Id = $"{kind}:{fileName}",
                    Name = Path.GetFileNameWithoutExtension(fileName),
                    Command = file,
                    ExecutablePath = target,
                    SourceLabel = label,
                    Source = kind,
                    IsEnabled = enabled
                });
            }
        }
        catch { }
    }

    private static Dictionary<string, bool> ReadApprovedStates(RegistryKey hive, string approvedPath)
    {
        var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = hive.OpenSubKey(approvedPath, writable: false);
            if (key is null) return map;
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is byte[] bytes && bytes.Length >= 1)
                {
                    // Even status byte (0x02, 0x06) = enabled; odd (0x03, 0x07) = disabled
                    map[name] = (bytes[0] & 1) == 0;
                }
            }
        }
        catch { }
        return map;
    }

    public OperationResult SetEnabled(StartupItem item, bool enabled)
    {
        if (item.RequiresAdmin && !Win32Interop.IsElevated())
            return new OperationResult(false, "Для изменения системной автозагрузки нужны права администратора. Нажмите «От администратора» слева внизу.");

        try
        {
            RegistryKey hive = item.Source switch
            {
                StartupSourceKind.HkcuRun or StartupSourceKind.UserStartupFolder => RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Default),
                StartupSourceKind.HklmRun32 => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32),
                _ => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
            };
            using var hiveDispose = hive;
            string approvedPath;
            string valueName;

            switch (item.Source)
            {
                case StartupSourceKind.HkcuRun:
                    approvedPath = ApprovedRun;
                    valueName = item.Name;
                    break;
                case StartupSourceKind.HklmRun:
                    approvedPath = ApprovedRun;
                    valueName = item.Name;
                    break;
                case StartupSourceKind.HklmRun32:
                    approvedPath = ApprovedRun32;
                    valueName = item.Name;
                    break;
                case StartupSourceKind.UserStartupFolder:
                    approvedPath = ApprovedFolder;
                    valueName = Path.GetFileName(item.Command);
                    break;
                case StartupSourceKind.CommonStartupFolder:
                    approvedPath = ApprovedFolder;
                    valueName = Path.GetFileName(item.Command);
                    break;
                default:
                    return new OperationResult(false, "Неизвестный источник автозагрузки.");
            }

            using var key = hive.CreateSubKey(approvedPath, writable: true);
            if (key is null)
                return new OperationResult(false, "Не удалось открыть раздел настроек автозагрузки.");

            var data = new byte[12];
            data[0] = enabled ? (byte)0x02 : (byte)0x03;
            if (!enabled)
            {
                var fileTime = BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc());
                Array.Copy(fileTime, 0, data, 4, 8);
            }

            key.SetValue(valueName, data, RegistryValueKind.Binary);
            item.IsEnabled = enabled;
            _journal.Append("Автозагрузка", enabled ? "Включено" : "Выключено", item.Name, 0, true, item.SourceLabel);
            return new OperationResult(true, enabled ? $"«{item.Name}» включено в автозагрузке." : $"«{item.Name}» отключено (можно вернуть в любой момент).");
        }
        catch (UnauthorizedAccessException)
        {
            return new OperationResult(false, "Недостаточно прав. Запустите Atlas от администратора.");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Не удалось изменить автозагрузку: {ex.Message}");
        }
    }
}
