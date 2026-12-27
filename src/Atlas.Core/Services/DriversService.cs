using Atlas.Core.Native;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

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

public sealed class DriverStorePackage
{
    public string PublishedName { get; init; } = "";
    public string OriginalName { get; init; } = "";
    public string Provider { get; init; } = "";
    public string ClassName { get; init; } = "";
    public string ClassGuid { get; init; } = "";
    public string VersionText { get; init; } = "";
    public DateTime? DriverDate { get; init; }
    public Version? ParsedVersion { get; init; }
    public long SizeBytes { get; set; }
    public string RepositoryFolder { get; set; } = "";
    public bool InUse { get; set; }
    public string InUseDevices { get; init; } = "";
    public bool IsSuperseded { get; set; }
    public bool IsSelected { get; set; }

    public bool CanDelete => !InUse;
    public string SizeFormatted => SizeBytes > 0 ? PortablePaths.FormatBytes(SizeBytes) : "—";
    public string DateFormatted => DriverDate.HasValue ? DriverDate.Value.ToString("dd.MM.yyyy") : "";
    public string StatusLabel => InUse ? "Используется" : (IsSuperseded ? "Устаревшая копия" : "Не используется");
    public string Subtitle => string.IsNullOrWhiteSpace(InUseDevices)
        ? $"{Provider} · {ClassName}".Trim(' ', '·')
        : $"{Provider} · {InUseDevices}".Trim(' ', '·');
}

/// <summary>
/// Manages device diagnostics (native WMI), official Windows Update driver updates (native COM),
/// local .inf installation and driver export (hidden pnputil.exe with CreateNoWindow = true).
/// Zero flashing CMD/PowerShell windows.
/// </summary>
public sealed class DriversService
{
    private readonly JournalService _journal;
    private static readonly Regex OemInfRegex = new(@"^oem\d+\.inf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public DriversService(JournalService journal)
    {
        _journal = journal;
    }

    public Task<(List<DriverStorePackage> Packages, string? Error)> ScanDriverStoreAsync(CancellationToken ct = default)
    {
        return Task.Run(async () =>
        {
            var activeInfs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool activeQueryOk = false;
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT InfName FROM Win32_PnPSignedDriver");
                foreach (ManagementObject obj in searcher.Get())
                {
                    ct.ThrowIfCancellationRequested();
                    using (obj)
                    {
                        var inf = obj["InfName"]?.ToString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(inf))
                            activeInfs.Add(inf);
                    }
                }
                activeQueryOk = true;
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            if (!activeQueryOk)
                return (new List<DriverStorePackage>(), "Не удалось проверить активные драйверы устройств (WMI) — удаление временно недоступно.");

            var pnpPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");
            var (exitCode, stdout, stderr) = await RunHiddenProcessAsync(
                pnpPath,
                ["/enum-drivers", "/devices", "/format", "xml"],
                ct);

            List<DriverStorePackage> packages;
            if (!string.IsNullOrWhiteSpace(stdout) && stdout.Contains("<PnpUtil", StringComparison.OrdinalIgnoreCase))
            {
                packages = ParseDriverStoreXml(stdout, activeInfs);
            }
            else
            {
                var (txtCode, txtOut, txtErr) = await RunHiddenProcessAsync(
                    pnpPath,
                    ["/enum-drivers", "/devices"],
                    ct);
                if (string.IsNullOrWhiteSpace(txtOut) && txtCode != 0 && exitCode != 0)
                    return (new List<DriverStorePackage>(), $"Не удалось прочитать хранилище драйверов: {(string.IsNullOrWhiteSpace(txtErr) ? stderr : txtErr).Trim()}");
                packages = ParseDriverStoreText(txtOut, activeInfs);
            }

            // Enrich with folder path and byte size from DriverDatabase -> DriverStore\FileRepository
            var repoRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            foreach (var pkg in packages)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var infKey = hklm.OpenSubKey($@"SYSTEM\DriverDatabase\DriverInfFiles\{pkg.PublishedName}", writable: false);
                    var activeFolder = infKey?.GetValue("Active")?.ToString();
                    if (string.IsNullOrWhiteSpace(activeFolder) && infKey?.GetValue(null) is string[] arr && arr.Length > 0)
                        activeFolder = arr[0];

                    if (!string.IsNullOrWhiteSpace(activeFolder))
                    {
                        var folderName = Path.GetFileName(activeFolder.Trim());
                        var fullRepoPath = Path.Combine(repoRoot, folderName);
                        if (Directory.Exists(fullRepoPath))
                        {
                            pkg.RepositoryFolder = fullRepoPath;
                            pkg.SizeBytes = ComputeDirectorySizeNoFollow(fullRepoPath, ct);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            var ordered = packages
                .OrderByDescending(p => p.IsSuperseded)
                .ThenBy(p => p.InUse)
                .ThenByDescending(p => p.SizeBytes)
                .ThenBy(p => p.OriginalName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return (ordered, (string?)null);
        }, ct);
    }

    internal static List<DriverStorePackage> ParseDriverStoreXml(string xml, HashSet<string> signedActiveInfs)
    {
        var list = new List<DriverStorePackage>();
        if (string.IsNullOrWhiteSpace(xml)) return list;

        int xmlStart = xml.IndexOf('<');
        if (xmlStart > 0) xml = xml[xmlStart..];

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch
        {
            return list;
        }

        foreach (var drv in doc.Descendants("Driver"))
        {
            var pubName = (drv.Attribute("DriverName")?.Value ?? "").Trim();
            if (!OemInfRegex.IsMatch(pubName)) continue;

            var origName = (drv.Element("OriginalName")?.Value ?? "").Trim();
            var provider = (drv.Element("ProviderName")?.Value ?? "").Trim();
            var className = (drv.Element("ClassName")?.Value ?? "").Trim();
            var classGuid = (drv.Element("ClassGuid")?.Value ?? "").Trim();
            var verRaw = (drv.Element("DriverVersion")?.Value ?? "").Trim();
            var (date, verText, parsedVer) = ParseDriverVersionField(verRaw);

            var devNames = drv.Element("Devices")?
                .Elements("Device")
                .Select(d => (d.Element("DeviceDescription")?.Value ?? d.Attribute("InstanceId")?.Value ?? "").Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList() ?? [];

            bool inUse = devNames.Count > 0 ||
                         (drv.Element("Devices")?.Elements("Device").Any() == true) ||
                         signedActiveInfs.Contains(pubName);

            list.Add(new DriverStorePackage
            {
                PublishedName = pubName,
                OriginalName = string.IsNullOrWhiteSpace(origName) ? pubName : origName,
                Provider = provider,
                ClassName = className,
                ClassGuid = classGuid,
                VersionText = verText,
                DriverDate = date,
                ParsedVersion = parsedVer,
                InUse = inUse,
                InUseDevices = string.Join(", ", devNames)
            });
        }

        MarkSupersededPackages(list);
        return list;
    }

    internal static List<DriverStorePackage> ParseDriverStoreText(string text, HashSet<string> signedActiveInfs)
    {
        var list = new List<DriverStorePackage>();
        if (string.IsNullOrWhiteSpace(text)) return list;

        string pub = "", orig = "", provider = "", className = "", classGuid = "", verRaw = "";
        var devices = new List<string>();
        bool hasAnyDevice = false;

        void Flush()
        {
            if (!OemInfRegex.IsMatch(pub)) return;
            var (date, verText, parsedVer) = ParseDriverVersionField(verRaw);
            list.Add(new DriverStorePackage
            {
                PublishedName = pub,
                OriginalName = string.IsNullOrWhiteSpace(orig) ? pub : orig,
                Provider = provider,
                ClassName = className,
                ClassGuid = classGuid,
                VersionText = verText,
                DriverDate = date,
                ParsedVersion = parsedVer,
                InUse = hasAnyDevice || signedActiveInfs.Contains(pub),
                InUseDevices = string.Join(", ", devices.Distinct(StringComparer.OrdinalIgnoreCase).Take(3))
            });
            pub = orig = provider = className = classGuid = verRaw = "";
            devices.Clear();
            hasAnyDevice = false;
        }

        foreach (var rawLine in text.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Published Name:", StringComparison.OrdinalIgnoreCase))
            {
                Flush();
                pub = line["Published Name:".Length..].Trim();
            }
            else if (line.StartsWith("Original Name:", StringComparison.OrdinalIgnoreCase))
                orig = line["Original Name:".Length..].Trim();
            else if (line.StartsWith("Provider Name:", StringComparison.OrdinalIgnoreCase))
                provider = line["Provider Name:".Length..].Trim();
            else if (line.StartsWith("Class Name:", StringComparison.OrdinalIgnoreCase))
                className = line["Class Name:".Length..].Trim();
            else if (line.StartsWith("Class GUID:", StringComparison.OrdinalIgnoreCase))
                classGuid = line["Class GUID:".Length..].Trim();
            else if (line.StartsWith("Driver Version:", StringComparison.OrdinalIgnoreCase))
                verRaw = line["Driver Version:".Length..].Trim();
            else if (line.StartsWith("Instance ID:", StringComparison.OrdinalIgnoreCase))
                hasAnyDevice = true;
            else if (line.StartsWith("Device Description:", StringComparison.OrdinalIgnoreCase))
                devices.Add(line["Device Description:".Length..].Trim());
        }
        Flush();

        MarkSupersededPackages(list);
        return list;
    }

    private static void MarkSupersededPackages(List<DriverStorePackage> packages)
    {
        var groups = packages.GroupBy(
            p => (p.OriginalName.ToLowerInvariant(), p.ClassGuid.ToLowerInvariant(), p.Provider.ToLowerInvariant()));

        foreach (var group in groups)
        {
            var ordered = group
                .OrderByDescending(p => p.ParsedVersion ?? new Version(0, 0, 0, 0))
                .ThenByDescending(p => p.DriverDate ?? DateTime.MinValue)
                .ThenByDescending(p => p.InUse)
                .ToList();

            if (ordered.Count < 2) continue;

            // Keep index 0 (newest version) and every package currently in use
            var newest = ordered[0];
            for (int i = 1; i < ordered.Count; i++)
            {
                var candidate = ordered[i];
                if (candidate.InUse) continue;

                bool strictlyOlder = false;
                if (newest.ParsedVersion is not null && candidate.ParsedVersion is not null)
                    strictlyOlder = candidate.ParsedVersion < newest.ParsedVersion;
                if (!strictlyOlder && newest.DriverDate.HasValue && candidate.DriverDate.HasValue)
                    strictlyOlder = candidate.DriverDate.Value < newest.DriverDate.Value;
                if (!strictlyOlder && newest.ParsedVersion == candidate.ParsedVersion && newest.DriverDate == candidate.DriverDate)
                    strictlyOlder = false;

                if (strictlyOlder)
                    candidate.IsSuperseded = true;
            }
        }
    }

    private static (DateTime? Date, string VersionText, Version? ParsedVersion) ParseDriverVersionField(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, "", null);
        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        DateTime? date = null;
        string verText = "";
        Version? parsed = null;

        foreach (var part in parts)
        {
            if (date is null && DateTime.TryParseExact(part, ["MM/dd/yyyy", "M/d/yyyy", "dd.MM.yyyy", "yyyy-MM-dd"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                date = dt;
            }
            else if (parsed is null && Version.TryParse(part, out var v))
            {
                parsed = v;
                verText = part;
            }
            else if (string.IsNullOrEmpty(verText))
            {
                verText = part;
            }
        }
        return (date, verText, parsed);
    }

    private static long ComputeDirectorySizeNoFollow(string rootDir, CancellationToken ct)
    {
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            foreach (var entry in FastDirectoryScanner.EnumerateChildren(dir))
            {
                if (entry.IsDirectory) stack.Push(entry.FullPath);
                else total += entry.SizeBytes;
            }
        }
        return total;
    }

    public async Task<OperationResult> DeleteDriverPackagesAsync(
        IReadOnlyList<DriverStorePackage> packages,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!Win32Interop.IsElevated())
            return new OperationResult(false, "Для удаления старых копий драйверов нужны права администратора.");

        var targets = packages.ToList();
        if (targets.Count == 0)
            return new OperationResult(false, "Не выбрано ни одной копии драйвера.");

        var pnpPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "pnputil.exe");

        // Re-verify live driver store state right before deleting any package
        var (livePackages, scanErr) = await ScanDriverStoreAsync(ct);
        if (!string.IsNullOrEmpty(scanErr))
            return new OperationResult(false, scanErr);
        var liveMap = livePackages.ToDictionary(p => p.PublishedName, StringComparer.OrdinalIgnoreCase);

        int deleted = 0;
        int skipped = 0;
        int failed = 0;
        long freedBytes = 0;

        for (int i = 0; i < targets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var pkg = targets[i];
            if (pkg.InUse || !OemInfRegex.IsMatch(pkg.PublishedName))
            {
                skipped++;
                continue;
            }
            if (!liveMap.TryGetValue(pkg.PublishedName, out var live) ||
                live.InUse ||
                !string.Equals(live.OriginalName, pkg.OriginalName, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(live.VersionText, pkg.VersionText, StringComparison.OrdinalIgnoreCase))
            {
                skipped++;
                continue;
            }

            progress?.Report($"Удаление ({i + 1}/{targets.Count}): {pkg.OriginalName} ({pkg.PublishedName})...");
            // Never pass /force so Windows itself continues protecting active drivers
            var (exitCode, _, stderr) = await RunHiddenProcessAsync(pnpPath, ["/delete-driver", pkg.PublishedName], ct);
            if (exitCode == 0 || exitCode == 3010)
            {
                deleted++;
                freedBytes += pkg.SizeBytes;
                _journal.Append("Драйверы", "Удалена старая копия", $"{pkg.OriginalName} ({pkg.PublishedName})", pkg.SizeBytes, true, pkg.VersionText);
            }
            else
            {
                failed++;
                _journal.Append("Драйверы", "Не удалось удалить копию", $"{pkg.OriginalName} ({pkg.PublishedName})", 0, false, stderr.Trim());
            }
        }

        var msg = $"Удалено копий: {deleted} ({PortablePaths.FormatBytes(freedBytes)})" +
                  (skipped > 0 ? $", пропущено активных: {skipped}" : "") +
                  (failed > 0 ? $", ошибок: {failed}" : "") + ".";
        return new OperationResult(deleted > 0 || (failed == 0 && skipped == 0), msg);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunHiddenProcessAsync(
        string fileName,
        string[] arguments,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi);
        if (proc is null)
            return (-1, "", "Не удалось запустить системную утилиту.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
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
