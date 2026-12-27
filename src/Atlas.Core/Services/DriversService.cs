using Atlas.Core.Native;
using Atlas.Core.Storage;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace Atlas.Core.Services;

public sealed record DeviceDriverInfo(
    string DeviceId,
    string Name,
    string DeviceClass,
    string Manufacturer,
    string DriverVersion,
    string DriverDate,
    int ErrorCode,
    string ErrorDescription,
    bool HasProblem,
    IReadOnlyList<string> HardwareIds,
    IReadOnlyList<string> CompatibleIds
)
{
    public string PrimaryHardwareId => HardwareIds.Count > 0 ? HardwareIds[0] : DeviceId;
    public string ActionLabel => ErrorCode == 22 ? "Включить" : "Установить драйвер";
}

public sealed class DriverUpdateItem
{
    public string UpdateId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public string DriverClass { get; init; } = "";
    public string DriverManufacturer { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public string DriverDate { get; init; } = "";
    public long SizeBytes { get; init; }
    public bool IsSelected { get; set; }
    public string SizeFormatted => SizeBytes > 0 ? PortablePaths.FormatBytes(SizeBytes) : "Не указан";
}

/// <summary>
/// Manages device diagnostics (native WMI), official Windows Update driver updates (native COM),
/// local .inf installation and driver export (hidden pnputil.exe with CreateNoWindow = true).
/// Zero flashing CMD/PowerShell windows.
/// </summary>
public sealed class DriversService
{
    private readonly JournalService _journal;

    public DriversService(JournalService journal)
    {
        _journal = journal;
    }

    public Task<List<DeviceDriverInfo>> ScanDevicesAsync(bool onlyProblems, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var signedMap = new Dictionary<string, (string Version, string Date, string Provider)>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using var driverSearcher = new ManagementObjectSearcher("SELECT DeviceID, DriverVersion, DriverDate, DriverProviderName FROM Win32_PnPSignedDriver");
                foreach (ManagementObject obj in driverSearcher.Get())
                {
                    ct.ThrowIfCancellationRequested();
                    using (obj)
                    {
                        var devId = obj["DeviceID"]?.ToString();
                        if (string.IsNullOrWhiteSpace(devId)) continue;
                        var ver = obj["DriverVersion"]?.ToString() ?? "";
                        var date = FormatWmiDate(obj["DriverDate"]?.ToString());
                        var provider = obj["DriverProviderName"]?.ToString() ?? "";
                        signedMap[devId] = (ver, date, provider);
                    }
                }
            }
            catch { }

            var results = new List<DeviceDriverInfo>();
            try
            {
                string query = onlyProblems
                    ? "SELECT DeviceID, Name, Caption, PNPClass, Manufacturer, ConfigManagerErrorCode, HardwareID, CompatibleID FROM Win32_PnPEntity WHERE ConfigManagerErrorCode <> 0"
                    : "SELECT DeviceID, Name, Caption, PNPClass, Manufacturer, ConfigManagerErrorCode, HardwareID, CompatibleID FROM Win32_PnPEntity";

                using var entitySearcher = new ManagementObjectSearcher(query);
                foreach (ManagementObject obj in entitySearcher.Get())
                {
                    ct.ThrowIfCancellationRequested();
                    using (obj)
                    {
                        var devId = obj["DeviceID"]?.ToString() ?? "";
                        int code = 0;
                        if (obj["ConfigManagerErrorCode"] is not null)
                            int.TryParse(obj["ConfigManagerErrorCode"].ToString(), out code);

                        bool hasProblem = code != 0;
                        if (onlyProblems && !hasProblem) continue;

                        var name = obj["Name"]?.ToString() ?? obj["Caption"]?.ToString() ?? devId;
                        var pnpClass = obj["PNPClass"]?.ToString() ?? "Другие устройства";
                        var manuf = obj["Manufacturer"]?.ToString() ?? "";
                        var hwIds = (obj["HardwareID"] as string[])?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? [];
                        var compatIds = (obj["CompatibleID"] as string[])?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? [];

                        string ver = "";
                        string date = "";
                        if (signedMap.TryGetValue(devId, out var drv))
                        {
                            ver = drv.Version;
                            date = drv.Date;
                            if (string.IsNullOrWhiteSpace(manuf)) manuf = drv.Provider;
                        }

                        results.Add(new DeviceDriverInfo(
                            DeviceId: devId,
                            Name: name,
                            DeviceClass: pnpClass,
                            Manufacturer: manuf,
                            DriverVersion: ver,
                            DriverDate: date,
                            ErrorCode: code,
                            ErrorDescription: DescribeErrorCode(code),
                            HasProblem: hasProblem,
                            HardwareIds: hwIds,
                            CompatibleIds: compatIds
                        ));
                    }
                }
            }
            catch { }

            return results
                .OrderByDescending(d => d.HasProblem)
                .ThenBy(d => d.DeviceClass, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }, ct);
    }

    public Task<(List<DriverUpdateItem> Updates, string? Error)> SearchDriverUpdatesAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var items = new List<DriverUpdateItem>();
            dynamic? session = null;
            dynamic? searcher = null;
            dynamic? result = null;
            try
            {
                var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
                if (sessionType is null)
                    return (items, "Служба обновления Windows недоступна на этой системе.");

                session = Activator.CreateInstance(sessionType);
                if (session is null)
                    return (items, "Не удалось инициализировать службу обновления Windows.");

                searcher = session.CreateUpdateSearcher();
                searcher.Online = true;
                ct.ThrowIfCancellationRequested();

                result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");
                int count = result.Updates.Count;
                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    dynamic u = result.Updates.Item(i);
                    try
                    {
                        string id = u.Identity.UpdateID;
                        string title = u.Title ?? "Обновление драйвера";
                        string desc = u.Description ?? "";
                        string drvClass = "";
                        string drvManuf = "";
                        string drvVer = "";
                        string drvDate = "";
                        long size = 0;

                        try { drvClass = u.DriverClass ?? ""; } catch { }
                        try { drvManuf = u.DriverManufacturer ?? ""; } catch { }
                        try { drvVer = u.DriverVerDate != null ? ((DateTime)u.DriverVerDate).ToString("dd.MM.yyyy") : ""; } catch { }
                        try { size = (long)u.MaxDownloadSize; } catch { }

                        items.Add(new DriverUpdateItem
                        {
                            UpdateId = id,
                            Title = title,
                            Description = desc,
                            DriverClass = drvClass,
                            DriverManufacturer = drvManuf,
                            DriverVersion = drvDate,
                            DriverDate = drvVer,
                            SizeBytes = size
                        });
                    }
                    finally
                    {
                        ReleaseCom(u);
                    }
                }
                return (items, (string?)null);
            }
            catch (OperationCanceledException)
            {
                return (items, "Поиск обновлений отменён.");
            }
            catch (COMException ex)
            {
                return (items, $"Не удалось проверить обновления Windows (код 0x{ex.HResult:X8}). Проверьте подключение к интернету и службу Центра обновления Windows.");
            }
            catch (Exception ex)
            {
                return (items, $"Ошибка проверки обновлений: {ex.Message}");
            }
            finally
            {
                ReleaseCom(result);
                ReleaseCom(searcher);
                ReleaseCom(session);
            }
        }, ct);
    }

    public Task<OperationResult> InstallDriverUpdatesAsync(
        IReadOnlyList<string> updateIds,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return Task.FromResult(new OperationResult(false, "Для установки драйверов нужны права администратора. Нажмите «От администратора» слева внизу."));

        if (updateIds.Count == 0)
            return Task.FromResult(new OperationResult(false, "Не выбрано ни одного обновления драйвера."));

        return Task.Run(() =>
        {
            dynamic? session = null;
            dynamic? searcher = null;
            dynamic? searchResult = null;
            dynamic? toInstall = null;
            dynamic? downloader = null;
            dynamic? installer = null;
            try
            {
                var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
                var collType = Type.GetTypeFromProgID("Microsoft.Update.UpdateColl");
                if (sessionType is null || collType is null)
                    return new OperationResult(false, "Служба обновления Windows недоступна.");

                progress?.Report("Поиск выбранных пакетов...");
                session = Activator.CreateInstance(sessionType)!;
                searcher = session.CreateUpdateSearcher();
                searchResult = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");

                toInstall = Activator.CreateInstance(collType)!;
                var idSet = new HashSet<string>(updateIds, StringComparer.OrdinalIgnoreCase);

                int found = searchResult.Updates.Count;
                for (int i = 0; i < found; i++)
                {
                    dynamic u = searchResult.Updates.Item(i);
                    string uid = u.Identity.UpdateID;
                    if (idSet.Contains(uid))
                    {
                        if (!u.EulaAccepted) u.AcceptEula();
                        toInstall.Add(u);
                    }
                    ReleaseCom(u);
                }

                if (toInstall.Count == 0)
                    return new OperationResult(false, "Выбранные обновления больше не доступны в Центре обновления Windows.");

                progress?.Report($"Загрузка драйверов ({toInstall.Count})...");
                downloader = session.CreateUpdateDownloader();
                downloader.Updates = toInstall;
                var dlResult = downloader.Download();
                int dlCode = dlResult.ResultCode;
                if (dlCode != 2 && dlCode != 3)
                    return new OperationResult(false, "Не удалось загрузить драйверы из Центра обновления Windows.");

                progress?.Report("Установка драйверов...");
                installer = session.CreateUpdateInstaller();
                installer.Updates = toInstall;
                var instResult = installer.Install();
                bool rebootRequired = instResult.RebootRequired;
                int instCode = instResult.ResultCode;

                bool ok = instCode == 2 || instCode == 3;
                var msg = instCode switch
                {
                    2 => rebootRequired ? "Драйверы установлены. Для завершения потребуется перезагрузка ПК." : "Драйверы успешно установлены.",
                    3 => rebootRequired ? "Драйверы установлены частично. Потребуется перезагрузка ПК." : "Часть драйверов установлена с предупреждениями.",
                    _ => "Не удалось установить выбранные драйверы."
                };

                _journal.Append("Драйверы", "Обновление из Windows Update", msg, 0, ok);
                return new OperationResult(ok, msg);
            }
            catch (COMException ex)
            {
                return new OperationResult(false, $"Ошибка установки драйверов (код 0x{ex.HResult:X8}).");
            }
            catch (Exception ex)
            {
                return new OperationResult(false, $"Ошибка установки драйверов: {ex.Message}");
            }
            finally
            {
                ReleaseCom(installer);
                ReleaseCom(downloader);
                ReleaseCom(toInstall);
                ReleaseCom(searchResult);
                ReleaseCom(searcher);
                ReleaseCom(session);
            }
        }, ct);
    }

    public Task<OperationResult> EnableDeviceAsync(string deviceId, CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return Task.FromResult(new OperationResult(false, "Для включения устройства нужны права администратора."));

        if (string.IsNullOrWhiteSpace(deviceId))
            return Task.FromResult(new OperationResult(false, "Не указан идентификатор устройства."));

        return RunHiddenPnpUtilAsync(["/enable-device", deviceId], "Включение устройства", deviceId, ct);
    }

    public async Task<OperationResult> TryInstallDriverForDeviceAsync(
        DeviceDriverInfo device,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return new OperationResult(false, "Для установки драйвера нужны права администратора.");

        if (device.ErrorCode == 22)
        {
            progress?.Report($"Включение «{device.Name}»...");
            return await EnableDeviceAsync(device.DeviceId, ct);
        }

        progress?.Report($"Поиск драйвера в Центре обновления Windows для «{device.Name}»...");
        var (matchedIds, searchErr) = await FindMatchingDriverUpdateIdsAsync([device], ct);

        if (!string.IsNullOrEmpty(searchErr))
            return new OperationResult(false, searchErr);

        if (matchedIds.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var instRes = await InstallDriverUpdatesAsync(matchedIds, progress, ct);
            if (instRes.Success)
                await RescanHardwareAsync(ct);
            return instRes;
        }

        // Trigger PnP rescan in case Windows already has a compatible driver cached locally
        progress?.Report("Перепроверка локального хранилища драйверов Windows...");
        await RescanHardwareAsync(ct);

        return new OperationResult(
            false,
            $"Windows Update не нашёл точный драйвер для «{device.Name}». Используйте «Установить .inf» или скопируйте код оборудования.");
    }

    public async Task<OperationResult> TryFixAllProblemDevicesAsync(
        IReadOnlyList<DeviceDriverInfo> problems,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return new OperationResult(false, "Для установки драйверов нужны права администратора.");

        // Never auto-enable intentionally disabled (ErrorCode == 22) devices in bulk
        var needDriver = problems.Where(d => d.ErrorCode != 22).ToList();
        int disabledSkipped = problems.Count - needDriver.Count;

        if (needDriver.Count == 0)
            return new OperationResult(true, disabledSkipped > 0
                ? $"Отключённых устройств: {disabledSkipped}. Включайте их вручную кнопкой «Включить»."
                : "Проблемных устройств, требующих драйвера, нет.");

        progress?.Report("Поиск подходящих драйверов в Центре обновления Windows...");
        var (matchedIds, err) = await FindMatchingDriverUpdateIdsAsync(needDriver, ct);
        if (!string.IsNullOrEmpty(err))
            return new OperationResult(false, err);

        string driverMsg;
        bool driverOk = false;
        if (matchedIds.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var inst = await InstallDriverUpdatesAsync(matchedIds, progress, ct);
            driverOk = inst.Success;
            driverMsg = inst.Message;
        }
        else
        {
            driverMsg = "Точных драйверов в Windows Update не найдено — при необходимости установите через .inf.";
        }

        progress?.Report("Перепроверка оборудования...");
        await RescanHardwareAsync(ct);

        if (disabledSkipped > 0)
            driverMsg += $" Отключённые устройства ({disabledSkipped}) не затрагивались.";
        return new OperationResult(driverOk, driverMsg);
    }

    private Task<(List<string> Ids, string? Error)> FindMatchingDriverUpdateIdsAsync(
        IReadOnlyList<DeviceDriverInfo> devices,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            var matched = new List<string>();
            var deviceIdsExact = new HashSet<string>(
                devices.SelectMany(d => d.HardwareIds.Concat(d.CompatibleIds))
                       .Where(s => !string.IsNullOrWhiteSpace(s))
                       .Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase);

            dynamic? session = null;
            dynamic? searcher = null;
            dynamic? result = null;
            dynamic? updates = null;
            try
            {
                var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
                if (sessionType is null)
                    return (new List<string>(), "Служба обновления Windows недоступна.");

                session = Activator.CreateInstance(sessionType)!;
                searcher = session.CreateUpdateSearcher();
                searcher.Online = true;
                ct.ThrowIfCancellationRequested();

                result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");
                updates = result.Updates;
                int count = updates.Count;
                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    dynamic u = updates.Item(i);
                    dynamic? identity = null;
                    try
                    {
                        string hwId = "";
                        try { hwId = (u.DriverHardwareID as string ?? "").Trim(); } catch { }
                        if (string.IsNullOrWhiteSpace(hwId)) continue;

                        if (deviceIdsExact.Contains(hwId))
                        {
                            identity = u.Identity;
                            string uid = identity.UpdateID;
                            if (!string.IsNullOrWhiteSpace(uid) && !matched.Contains(uid, StringComparer.OrdinalIgnoreCase))
                                matched.Add(uid);
                        }
                    }
                    finally
                    {
                        ReleaseCom(identity);
                        ReleaseCom(u);
                    }
                }
                return (matched, (string?)null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (COMException ex)
            {
                return (new List<string>(), $"Не удалось обратиться к Центру обновления Windows (код 0x{ex.HResult:X8}).");
            }
            catch (Exception ex)
            {
                return (new List<string>(), $"Ошибка поиска драйверов: {ex.Message}");
            }
            finally
            {
                ReleaseCom(updates);
                ReleaseCom(result);
                ReleaseCom(searcher);
                ReleaseCom(session);
            }
        }, ct);
    }

    public Task<OperationResult> InstallInfDriverAsync(string infPath, CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return Task.FromResult(new OperationResult(false, "Для установки .inf-драйвера нужны права администратора."));

        if (!File.Exists(infPath) || !infPath.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(new OperationResult(false, "Выберите корректный файл драйвера с расширением .inf."));

        return RunHiddenPnpUtilAsync(["/add-driver", infPath, "/install"], "Установка .inf-драйвера", Path.GetFileName(infPath), ct);
    }

    public Task<OperationResult> ExportDriversBackupAsync(string targetFolder, CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return Task.FromResult(new OperationResult(false, "Для сохранения копии драйверов нужны права администратора."));

        if (string.IsNullOrWhiteSpace(targetFolder))
            return Task.FromResult(new OperationResult(false, "Не выбрана папка для сохранения драйверов."));

        Directory.CreateDirectory(targetFolder);
        return RunHiddenPnpUtilAsync(["/export-driver", "*", targetFolder], "Резервная копия драйверов", targetFolder, ct);
    }

    public Task<OperationResult> RescanHardwareAsync(CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return Task.FromResult(new OperationResult(false, "Для повторного поиска устройств нужны права администратора."));

        return RunHiddenPnpUtilAsync(["/scan-devices"], "Поиск устройств", "Перепроверка оборудования", ct);
    }

    private async Task<OperationResult> RunHiddenPnpUtilAsync(string[] arguments, string actionLabel, string summary, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new OperationResult(false, "Не удалось запустить системную утилиту pnputil.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            var stdout = stdoutTask.Result;
            var stderr = stderrTask.Result;
            await proc.WaitForExitAsync(ct);

            bool ok = proc.ExitCode == 0 || proc.ExitCode == 3010;
            var msg = ok
                ? (proc.ExitCode == 3010 ? $"{actionLabel}: выполнено (может потребоваться перезагрузка)." : $"{actionLabel}: успешно выполнено.")
                : $"{actionLabel}: ошибка (код {proc.ExitCode}). {(!string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : "")}";

            _journal.Append("Драйверы", actionLabel, summary, 0, ok, string.IsNullOrWhiteSpace(stdout) ? null : stdout[..Math.Min(400, stdout.Length)]);
            return new OperationResult(ok, msg);
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Ошибка выполнения операции: {ex.Message}");
        }
    }

    private static string DescribeErrorCode(int code) => code switch
    {
        0 => "Работает нормально",
        1 => "Устройство настроено неправильно",
        3 => "Драйвер повреждён или системе не хватает памяти",
        10 => "Устройство не может запуститься",
        12 => "Не хватает свободных ресурсов",
        14 => "Требуется перезагрузка компьютера",
        18 => "Нужно переустановить драйвер",
        19 => "Ошибка в параметрах реестра",
        22 => "Устройство отключено",
        24 => "Устройство отсутствует или не подключено",
        28 => "Драйвер не установлен",
        29 => "Устройство отключено в настройках BIOS/UEFI",
        31 => "Не удалось загрузить нужные драйверы",
        32 => "Драйвер отключён",
        39 => "Windows не удалось загрузить драйвер (повреждён или отсутствует)",
        43 => "Устройство сообщило о сбое и было остановлено",
        45 => "Устройство сейчас не подключено к компьютеру",
        52 => "Windows не может проверить цифровую подпись драйвера",
        _ => $"Ошибка устройства (код {code})"
    };

    private static string FormatWmiDate(string? dmtf)
    {
        if (string.IsNullOrWhiteSpace(dmtf) || dmtf.Length < 8) return "";
        if (DateTime.TryParseExact(dmtf[..8], "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var dt))
            return dt.ToString("dd.MM.yyyy");
        return "";
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}
