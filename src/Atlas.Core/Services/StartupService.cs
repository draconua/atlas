using Atlas.Core.Native;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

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

public sealed class ServiceEntryItem
{
    public string ServiceName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public string BinaryPath { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public string CompanyName { get; init; } = "";
    public string StartMode { get; set; } = ""; // Auto, DelayedAuto, Manual, Disabled
    public string State { get; set; } = "";     // Running, Stopped, etc.
    public bool IsMicrosoft { get; init; }

    public bool IsAutoStart => StartMode is "Auto" or "DelayedAuto";
    public bool IsRunning => string.Equals(State, "Running", StringComparison.OrdinalIgnoreCase);
    public bool CanToggle => !IsMicrosoft;
    public string StartModeLabel => StartMode switch
    {
        "Auto" => "Авто",
        "DelayedAuto" => "Отложенный авто",
        "Manual" => "Вручную",
        "Disabled" => "Отключена",
        _ => StartMode
    };
    public string StateLabel => State switch
    {
        "Running" => "Работает",
        "Stopped" => "Остановлена",
        "Start Pending" => "Запускается",
        "Stop Pending" => "Останавливается",
        _ => State
    };
    public string SummaryLine => string.IsNullOrWhiteSpace(CompanyName) ? ExecutablePath : $"{CompanyName} · {ExecutablePath}";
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

    private static readonly Regex ValidServiceNameRegex = new(@"^[A-Za-z0-9._\- ]{1,128}$", RegexOptions.Compiled);

    private static readonly string[] CoreMicrosoftServicePrefixes =
    [
        "WinDefend", "SecurityHealthService", "WdNisSvc", "Sense", "mpssvc", "wuauserv",
        "TrustedInstaller", "RpcSs", "RpcEptMapper", "DcomLaunch", "EventLog", "BFE",
        "Dhcp", "Dnscache", "Lanman", "Schedule", "PlugPlay", "Power", "ProfSvc",
        "SamSs", "Winmgmt", "CryptSvc", "BITS", "CoreMessagingRegistrar", "W32Time",
        "AudioSrv", "AudioEndpointBuilder", "Spooler", "Themes", "Appinfo", "LSM",
        "Netlogon", "NlaSvc", "nsi", "UserManager", "StateRepository", "WinHttpAutoProxySvc"
    ];

    public Task<List<ServiceEntryItem>> LoadServicesAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var results = new List<ServiceEntryItem>();
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var searcher = new ManagementObjectSearcher(
                    "SELECT Name, DisplayName, Description, PathName, StartMode, State, ServiceType FROM Win32_Service");

                foreach (ManagementObject obj in searcher.Get())
                {
                    ct.ThrowIfCancellationRequested();
                    using (obj)
                    {
                        var name = obj["Name"]?.ToString()?.Trim() ?? "";
                        if (string.IsNullOrWhiteSpace(name)) continue;

                        var display = obj["DisplayName"]?.ToString()?.Trim() ?? name;
                        var desc = obj["Description"]?.ToString()?.Trim() ?? "";
                        var rawPath = obj["PathName"]?.ToString()?.Trim() ?? "";
                        var startMode = obj["StartMode"]?.ToString()?.Trim() ?? "Manual";
                        var state = obj["State"]?.ToString()?.Trim() ?? "";

                        if (string.Equals(startMode, "Auto", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                using var svcKey = hklm.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}", writable: false);
                                if (svcKey?.GetValue("DelayedAutostart") is int delayed && delayed == 1)
                                    startMode = "DelayedAuto";
                            }
                            catch { }
                        }

                        var (exe, _) = ProgramsService.ParseCommandLine(rawPath);
                        exe = Environment.ExpandEnvironmentVariables(exe.Trim().Trim('"'));

                        string company = "";
                        if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
                        {
                            try { company = (FileVersionInfo.GetVersionInfo(exe).CompanyName ?? "").Trim(); }
                            catch { }
                        }

                        bool isMs = IsProtectedMicrosoftService(name, exe, company);

                        results.Add(new ServiceEntryItem
                        {
                            ServiceName = name,
                            DisplayName = display,
                            Description = desc,
                            BinaryPath = rawPath,
                            ExecutablePath = exe,
                            CompanyName = company,
                            StartMode = startMode,
                            State = state,
                            IsMicrosoft = isMs
                        });
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return results
                .OrderBy(s => s.IsMicrosoft)
                .ThenByDescending(s => s.IsAutoStart)
                .ThenBy(s => s.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }, ct);
    }

    internal static bool IsProtectedMicrosoftService(string serviceName, string executablePath, string companyName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return true;

        foreach (var prefix in CoreMicrosoftServicePrefixes)
        {
            if (serviceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (!string.IsNullOrWhiteSpace(companyName) &&
            companyName.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var norm = executablePath.Replace('/', '\\');
            if (Path.GetFileName(norm).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
                return true;

            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            if (norm.StartsWith(winDir + @"\System32\", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(winDir + @"\SysWOW64\", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(winDir + @"\WinSxS\", StringComparison.OrdinalIgnoreCase) ||
                norm.StartsWith(winDir + @"\servicing\", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool? CheckLiveServiceIsProtected(string serviceName)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var svcKey = hklm.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}", writable: false);
            if (svcKey is null) return null;

            var rawPath = svcKey.GetValue("ImagePath")?.ToString()?.Trim() ?? "";
            var (exe, _) = ProgramsService.ParseCommandLine(rawPath);
            exe = Environment.ExpandEnvironmentVariables(exe.Trim().Trim('"'));

            string company = "";
            if (!string.IsNullOrWhiteSpace(exe) && File.Exists(exe))
            {
                try { company = (FileVersionInfo.GetVersionInfo(exe).CompanyName ?? "").Trim(); }
                catch { }
            }
            return IsProtectedMicrosoftService(serviceName, exe, company);
        }
        catch
        {
            return null;
        }
    }

    public async Task<OperationResult> SetServiceStartModeAsync(ServiceEntryItem item, bool autoStart, CancellationToken ct = default)
    {
        if (item.IsMicrosoft)
            return new OperationResult(false, "Встроенная служба Windows защищена от изменения.");

        if (!ValidServiceNameRegex.IsMatch(item.ServiceName))
            return new OperationResult(false, "Некорректное имя службы.");

        if (!Win32Interop.IsElevated())
            return new OperationResult(false, "Для изменения режима запуска служб нужны права администратора.");

        var liveProtected = CheckLiveServiceIsProtected(item.ServiceName);
        if (liveProtected is null)
            return new OperationResult(false, "Не удалось проверить актуальные параметры службы — обновите список.");
        if (liveProtected.Value)
            return new OperationResult(false, "Служба относится к компонентам Windows и защищена от изменения.");

        var modeArg = autoStart ? "auto" : "demand";
        var (exitCode, stdout, stderr) = await RunScAsync(["config", item.ServiceName, "start=", modeArg], ct);
        if (exitCode == 0)
        {
            item.StartMode = autoStart ? "Auto" : "Manual";
            var action = autoStart ? "Автозапуск включён" : "Переведено в ручной запуск";
            _journal.Append("Службы", action, item.DisplayName, 0, true, item.ServiceName);
            return new OperationResult(true, $"Служба «{item.DisplayName}»: {action.ToLowerInvariant()}.");
        }

        var err = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
        return new OperationResult(false, $"Не удалось изменить службу «{item.DisplayName}» (код {exitCode}). {err}".Trim());
    }

    public async Task<OperationResult> StopOrStartServiceAsync(ServiceEntryItem item, bool start, CancellationToken ct = default)
    {
        if (item.IsMicrosoft)
            return new OperationResult(false, "Встроенная служба Windows защищена от изменения.");

        if (!ValidServiceNameRegex.IsMatch(item.ServiceName))
            return new OperationResult(false, "Некорректное имя службы.");

        if (!Win32Interop.IsElevated())
            return new OperationResult(false, "Для управления службами нужны права администратора.");

        var liveProtected = CheckLiveServiceIsProtected(item.ServiceName);
        if (liveProtected is null)
            return new OperationResult(false, "Не удалось проверить актуальные параметры службы — обновите список.");
        if (liveProtected.Value)
            return new OperationResult(false, "Служба относится к компонентам Windows и защищена от изменения.");

        var verb = start ? "start" : "stop";
        var (exitCode, stdout, stderr) = await RunScAsync([verb, item.ServiceName], ct);
        if (exitCode == 0)
        {
            item.State = start ? "Running" : "Stopped";
            _journal.Append("Службы", start ? "Запущена" : "Остановлена", item.DisplayName, 0, true, item.ServiceName);
            return new OperationResult(true, start ? $"Служба «{item.DisplayName}» запущена." : $"Служба «{item.DisplayName}» остановлена.");
        }

        var err = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
        return new OperationResult(false, $"Не удалось {(start ? "запустить" : "остановить")} службу «{item.DisplayName}» (код {exitCode}). {err}".Trim());
    }

    private static Encoding GetOemEncodingSafe()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunScAsync(string[] arguments, CancellationToken ct)
    {
        var scPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe");
        var oemEnc = GetOemEncodingSafe();
        var psi = new ProcessStartInfo
        {
            FileName = scPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = oemEnc,
            StandardErrorEncoding = oemEnc
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null)
            return (-1, "", "Не удалось запустить sc.exe");

        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(outTask, errTask);
        await proc.WaitForExitAsync(ct);
        return (proc.ExitCode, outTask.Result, errTask.Result);
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}
