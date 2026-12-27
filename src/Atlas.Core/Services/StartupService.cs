using Atlas.Core.Native;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.IO;
using System.Runtime.InteropServices;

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

public sealed class ScheduledTaskItem
{
    public string TaskPath { get; init; } = "";
    public string Name { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Author { get; init; } = "";
    public string Command { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string TriggerLabel { get; init; } = "";
    public bool IsEnabled { get; set; }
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

            ReadRunKey(hkcu, RunPath, ApprovedRun, hkcu, StartupSourceKind.HkcuRun, "Пользователь (реестр)", list, ct);
            ReadRunKey(hklm64, RunPath, ApprovedRun, hklm64, StartupSourceKind.HklmRun, "Система (реестр 64-бит)", list, ct);
            // Windows stores StartupApproved\Run32 under the 64-bit HKLM view
            ReadRunKey(hklm32, RunPath, ApprovedRun32, hklm64, StartupSourceKind.HklmRun32, "Система (реестр 32-бит)", list, ct);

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
        RegistryKey approvedHive,
        StartupSourceKind kind,
        string label,
        List<StartupItem> list,
        CancellationToken ct)
    {
        try
        {
            using var key = hive.OpenSubKey(runPath, writable: false);
            if (key is null) return;
            var approvedStates = ReadApprovedStates(approvedHive, approvedPath);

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

    public Task<List<ScheduledTaskItem>> LoadScheduledStartupTasksAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var results = new List<ScheduledTaskItem>();
            dynamic? service = null;
            dynamic? root = null;
            try
            {
                var serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType is null) return results;

                service = Activator.CreateInstance(serviceType);
                if (service is null) return results;
                service.Connect();

                root = service.GetFolder(@"\");
                WalkTaskFolder(root, results, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch { }
            finally
            {
                ReleaseCom(root);
                ReleaseCom(service);
            }

            return results
                .OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }, ct);
    }

    private static void WalkTaskFolder(dynamic folder, List<ScheduledTaskItem> results, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string folderPath = "";
        try { folderPath = (string)folder.Path; } catch { return; }

        // Skip built-in Windows/Office core OS task subtrees to keep the list focused on user/3rd-party startup
        if (folderPath.StartsWith(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase) ||
            folderPath.StartsWith(@"\Microsoft\Office", StringComparison.OrdinalIgnoreCase) ||
            folderPath.Equals(@"\Microsoft\XblGameSave", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        dynamic? tasks = null;
        try
        {
            tasks = folder.GetTasks(1); // TASK_ENUM_HIDDEN = 1
            int count = tasks.Count;
            for (int i = 1; i <= count; i++)
            {
                ct.ThrowIfCancellationRequested();
                dynamic? task = null;
                dynamic? def = null;
                dynamic? regInfo = null;
                dynamic? triggers = null;
                dynamic? actions = null;
                try
                {
                    task = tasks.Item(i);
                    string name = (string)task.Name;
                    string path = (string)task.Path;
                    bool enabled = (bool)task.Enabled;

                    def = task.Definition;
                    string author = "";
                    try
                    {
                        regInfo = def.RegistrationInfo;
                        author = (string)(regInfo.Author ?? "");
                    }
                    catch { }

                    // Collect trigger type
                    string triggerLabel = "";
                    triggers = def.Triggers;
                    int trigCount = triggers.Count;
                    for (int t = 1; t <= trigCount; t++)
                    {
                        dynamic? trig = null;
                        try
                        {
                            trig = triggers.Item(t);
                            int typeCode = (int)trig.Type;
                            string? lbl = typeCode switch
                            {
                                9 => "При входе",
                                8 => "При запуске системы",
                                _ => null
                            };
                            if (lbl is not null) { triggerLabel = lbl; break; }
                        }
                        finally
                        {
                            ReleaseCom(trig);
                        }
                    }

                    if (string.IsNullOrEmpty(triggerLabel))
                        continue;

                    // Collect ExecAction command
                    string execPath = "";
                    string args = "";
                    actions = def.Actions;
                    int actCount = actions.Count;
                    for (int a = 1; a <= actCount; a++)
                    {
                        dynamic? act = null;
                        try
                        {
                            act = actions.Item(a);
                            if ((int)act.Type == 0) // TASK_ACTION_EXEC
                            {
                                execPath = Environment.ExpandEnvironmentVariables(((string)(act.Path ?? "")).Trim('"', ' '));
                                args = ((string)(act.Arguments ?? "")).Trim();
                                break;
                            }
                        }
                        finally
                        {
                            ReleaseCom(act);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(execPath))
                        continue;

                    var cmd = string.IsNullOrEmpty(args) ? execPath : $"\"{execPath}\" {args}";
                    results.Add(new ScheduledTaskItem
                    {
                        TaskPath = path,
                        Name = name,
                        Folder = folderPath,
                        Author = author,
                        Command = cmd,
                        ExecutablePath = execPath,
                        TriggerLabel = triggerLabel,
                        IsEnabled = enabled
                    });
                }
                catch { }
                finally
                {
                    ReleaseCom(actions);
                    ReleaseCom(triggers);
                    ReleaseCom(regInfo);
                    ReleaseCom(def);
                    ReleaseCom(task);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(tasks);
        }

        dynamic? subFolders = null;
        try
        {
            subFolders = folder.GetFolders(0);
            int subCount = subFolders.Count;
            for (int i = 1; i <= subCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                dynamic? sub = null;
                try
                {
                    sub = subFolders.Item(i);
                    WalkTaskFolder(sub, results, ct);
                }
                finally
                {
                    ReleaseCom(sub);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(subFolders);
        }
    }

    public OperationResult SetScheduledTaskEnabled(ScheduledTaskItem item, bool enabled)
    {
        dynamic? service = null;
        dynamic? folder = null;
        dynamic? task = null;
        try
        {
            var serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null)
                return new OperationResult(false, "Планировщик задач Windows недоступен.");

            service = Activator.CreateInstance(serviceType)!;
            service.Connect();
            folder = service.GetFolder(string.IsNullOrWhiteSpace(item.Folder) ? @"\" : item.Folder);
            task = folder.GetTask(item.Name);
            task.Enabled = enabled;
            item.IsEnabled = enabled;

            _journal.Append("Автозагрузка", enabled ? "Задача включена" : "Задача отключена", item.Name, 0, true, item.TaskPath);
            return new OperationResult(true, enabled ? $"Задача «{item.Name}» включена." : $"Задача «{item.Name}» отключена.");
        }
        catch (UnauthorizedAccessException)
        {
            return new OperationResult(false, "Для изменения этой задачи нужны права администратора.");
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070005))
        {
            return new OperationResult(false, "Для изменения этой задачи нужны права администратора.");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Не удалось изменить задачу: {ex.Message}");
        }
        finally
        {
            ReleaseCom(task);
            ReleaseCom(folder);
            ReleaseCom(service);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}
