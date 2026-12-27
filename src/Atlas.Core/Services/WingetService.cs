using Atlas.Core.Storage;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Atlas.Core.Services;

public sealed class AppPresetItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "Другое";
    public string Source { get; set; } = "winget";
    public bool IsSelected { get; set; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsInstalled { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string StatusText { get; set; } = "";
}

public sealed record WingetCatalogEntry(
    string Name,
    string Id,
    string Version,
    string Source
);

public sealed record WingetInstallProgress(
    int CurrentIndex,
    int TotalCount,
    string CurrentAppName,
    string PackageId,
    string StateLabel,
    bool Success
);

/// <summary>
/// Manages portable Winget presets stored in data/app_preset.json and runs hidden
/// Winget search / export / sequential install operations without flashing consoles.
/// </summary>
public sealed class WingetService
{
    private readonly PortablePaths _paths;
    private readonly JournalService _journal;
    private readonly string _presetPath;
    private readonly object _presetLock = new();

    private static readonly Regex ValidIdRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{1,127}$", RegexOptions.Compiled);
    private const int WingetAlreadyInstalledExit = -1978335189; // 0x8A15002B

    private static readonly string[] IgnoredRuntimePrefixes =
    [
        "Microsoft.VCRedist.",
        "Microsoft.VCLibs.",
        "Microsoft.DotNet.Native.",
        "Microsoft.DotNet.DesktopRuntime.",
        "Microsoft.DotNet.Runtime.",
        "Microsoft.UI.Xaml.",
        "Microsoft.WindowsAppRuntime.",
        "Microsoft.AppInstaller",
        "Microsoft.DirectX",
        "Microsoft.GameInput",
        "Microsoft.XNARedist",
        "Microsoft.WindowsSDK.",
        "Microsoft.VisualStudio.",
        "Nvidia.PhysX",
        "OpenAI.CodexPrimaryRuntime"
    ];

    public WingetService(PortablePaths paths, JournalService journal)
    {
        _paths = paths;
        _journal = journal;
        _presetPath = Path.Combine(paths.DataDir, "app_preset.json");
    }

    public string PresetFilePath => _presetPath;

    public static bool IsValidPackageId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && ValidIdRegex.IsMatch(id.Trim());

    public static bool IsValidSource(string? source) =>
        string.Equals(source, "winget", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(source, "msstore", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSystemRuntimeId(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return true;
        foreach (var prefix in IgnoredRuntimePrefixes)
        {
            if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return id.StartsWith("ARP\\", StringComparison.OrdinalIgnoreCase) ||
               id.StartsWith("MSIX\\", StringComparison.OrdinalIgnoreCase);
    }

    public static List<AppPresetItem> CreateDefaultPreset() =>
    [
        // Браузер и общение
        new() { Id = "Google.Chrome", Name = "Google Chrome", Category = "Браузер и общение", Source = "winget", IsSelected = true },
        new() { Id = "Discord.Discord", Name = "Discord", Category = "Браузер и общение", Source = "winget", IsSelected = true },
        new() { Id = "Telegram.TelegramDesktop", Name = "Telegram Desktop", Category = "Браузер и общение", Source = "winget", IsSelected = true },
        new() { Id = "9NKSQGP7F2NH", Name = "WhatsApp", Category = "Браузер и общение", Source = "msstore", IsSelected = true },
        new() { Id = "SlackTechnologies.Slack", Name = "Slack", Category = "Браузер и общение", Source = "winget", IsSelected = false },
        new() { Id = "Microsoft.Teams", Name = "Microsoft Teams", Category = "Браузер и общение", Source = "winget", IsSelected = false },

        // Игровые лаунчеры
        new() { Id = "Valve.Steam", Name = "Steam", Category = "Игровые лаунчеры", Source = "winget", IsSelected = true },
        new() { Id = "EpicGames.EpicGamesLauncher", Name = "Epic Games Launcher", Category = "Игровые лаунчеры", Source = "winget", IsSelected = true },
        new() { Id = "ElectronicArts.EADesktop", Name = "EA app", Category = "Игровые лаунчеры", Source = "winget", IsSelected = true },
        new() { Id = "Ubisoft.Connect", Name = "Ubisoft Connect", Category = "Игровые лаунчеры", Source = "winget", IsSelected = true },
        new() { Id = "Blizzard.BattleNet", Name = "Battle.net", Category = "Игровые лаунчеры", Source = "winget", IsSelected = true },
        new() { Id = "Wargaming.GameCenter", Name = "Wargaming Game Center", Category = "Игровые лаунчеры", Source = "winget", IsSelected = false },
        new() { Id = "Modrinth.ModrinthApp", Name = "Modrinth App", Category = "Игровые лаунчеры", Source = "winget", IsSelected = false },
        new() { Id = "Mojang.MinecraftLauncher", Name = "Minecraft Launcher", Category = "Игровые лаунчеры", Source = "winget", IsSelected = false },

        // Медиа и железо
        new() { Id = "OBSProject.OBSStudio", Name = "OBS Studio", Category = "Медиа и железо", Source = "winget", IsSelected = true },
        new() { Id = "Spotify.Spotify", Name = "Spotify", Category = "Медиа и железо", Source = "winget", IsSelected = true },
        new() { Id = "XP8CLZL93F5Z4P", Name = "NVIDIA App", Category = "Медиа и железо", Source = "msstore", IsSelected = true },
        new() { Id = "qBittorrent.qBittorrent", Name = "qBittorrent", Category = "Медиа и железо", Source = "winget", IsSelected = false },
        new() { Id = "LizardByte.Sunshine", Name = "Sunshine", Category = "Медиа и железо", Source = "winget", IsSelected = false },
        new() { Id = "Iriun.IriunWebcam", Name = "Iriun Webcam", Category = "Медиа и железо", Source = "winget", IsSelected = false },

        // Утилиты и сервисы
        new() { Id = "Google.Antigravity", Name = "Antigravity", Category = "Утилиты и сервисы", Source = "winget", IsSelected = true },
        new() { Id = "OpenAI.ChatGPT", Name = "ChatGPT", Category = "Утилиты и сервисы", Source = "winget", IsSelected = true },
        new() { Id = "MacPawWay.ClearVPN", Name = "ClearVPN", Category = "Утилиты и сервисы", Source = "winget", IsSelected = false },
        new() { Id = "Ray-lea.Argus", Name = "Argus", Category = "Утилиты и сервисы", Source = "winget", IsSelected = false },
        new() { Id = "Nefarius.HidHide", Name = "HidHide", Category = "Утилиты и сервисы", Source = "winget", IsSelected = false },
        new() { Id = "Microsoft.WindowsTerminal", Name = "Терминал Windows", Category = "Утилиты и сервисы", Source = "winget", IsSelected = false },

        // Разработка
        new() { Id = "Git.Git", Name = "Git", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "OpenJS.NodeJS.24", Name = "Node.js", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "Python.Python.3.12", Name = "Python 3.12", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "Microsoft.DotNet.SDK.10", Name = ".NET SDK 10", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "Rustlang.Rustup", Name = "Rustup", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "DenoLand.Deno", Name = "Deno", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "yt-dlp.FFmpeg", Name = "FFmpeg", Category = "Разработка", Source = "winget", IsSelected = false },
        new() { Id = "yt-dlp.yt-dlp", Name = "yt-dlp", Category = "Разработка", Source = "winget", IsSelected = false }
    ];

    public List<AppPresetItem> LoadPreset()
    {
        lock (_presetLock)
        {
            if (!File.Exists(_presetPath))
            {
                var defaults = CreateDefaultPreset();
                try { SavePresetInternal(defaults); } catch { }
                return defaults;
            }

            try
            {
                var json = File.ReadAllText(_presetPath, Encoding.UTF8);
                var items = JsonSerializer.Deserialize<List<AppPresetItem>>(json);
                if (items is null) return [];

                // Respect intentionally empty [] presets without overwriting with defaults
                return items
                    .Where(i => IsValidPackageId(i.Id) && IsValidSource(i.Source))
                    .Select(i => new AppPresetItem
                    {
                        Id = i.Id.Trim(),
                        Name = string.IsNullOrWhiteSpace(i.Name) ? i.Id.Trim() : i.Name.Trim(),
                        Category = string.IsNullOrWhiteSpace(i.Category) ? "Другое" : i.Category.Trim(),
                        Source = i.Source.Trim().ToLowerInvariant(),
                        IsSelected = i.IsSelected
                    })
                    .ToList();
            }
            catch
            {
                // Do NOT overwrite corrupt user file automatically
                return [];
            }
        }
    }

    public void SavePreset(IReadOnlyList<AppPresetItem> items)
    {
        lock (_presetLock)
        {
            SavePresetInternal(items);
        }
    }

    private void SavePresetInternal(IReadOnlyList<AppPresetItem> items)
    {
        var sanitized = items
            .Where(i => IsValidPackageId(i.Id) && IsValidSource(i.Source))
            .Select(i => new AppPresetItem
            {
                Id = i.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(i.Name) ? i.Id.Trim() : i.Name.Trim(),
                Category = string.IsNullOrWhiteSpace(i.Category) ? "Другое" : i.Category.Trim(),
                Source = i.Source.Trim().ToLowerInvariant(),
                IsSelected = i.IsSelected
            })
            .ToList();

        var json = JsonSerializer.Serialize(sanitized, new JsonSerializerOptions { WriteIndented = true });
        PortablePaths.AtomicWriteAllText(_presetPath, json);
    }

    public List<AppPresetItem> ResetDefaultPreset()
    {
        var defaults = CreateDefaultPreset();
        SavePreset(defaults);
        return defaults;
    }

    public static string? FindWingetPath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "winget.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "winget.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }
        return null;
    }

    public async Task<(HashSet<string> Ids, string? Error)> GetInstalledPackageIdsAsync(CancellationToken ct = default)
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var winget = FindWingetPath();
        if (winget is null)
            return (installed, "Установщик Winget не найден на этом компьютере.");

        var tempFile = Path.Combine(Path.GetTempPath(), $"atlas_winget_chk_{Guid.NewGuid():N}.json");
        try
        {
            var (code, _, stderr) = await RunWingetAsync(
                winget,
                ["export", "-o", tempFile, "--accept-source-agreements", "--disable-interactivity"],
                ct);

            if (!File.Exists(tempFile))
                return (installed, $"Не удалось получить список программ из Winget (код {code}). {stderr.Trim()}".Trim());

            var json = await File.ReadAllTextAsync(tempFile, Encoding.UTF8, ct);
            var parsed = ParseWingetExportJson(json);
            if (parsed.Count == 0 && code != 0)
                return (installed, $"Winget вернул ошибку (код {code}).");

            foreach (var (id, _) in parsed)
                AddNormalizedId(installed, id);

            return (installed, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (installed, $"Ошибка проверки установленных программ: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    public async Task<(List<AppPresetItem> Added, string? Error)> CaptureCurrentPcPresetAsync(CancellationToken ct = default)
    {
        var winget = FindWingetPath();
        if (winget is null)
            return ([], "Установщик Winget не найден на этом компьютере.");

        var tempFile = Path.Combine(Path.GetTempPath(), $"atlas_winget_cap_{Guid.NewGuid():N}.json");
        try
        {
            await RunWingetAsync(
                winget,
                ["export", "-o", tempFile, "--accept-source-agreements", "--disable-interactivity"],
                ct);

            var (_, listOut, _) = await RunWingetAsync(
                winget,
                ["list", "--accept-source-agreements", "--disable-interactivity"],
                ct);

            var nameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ParseWingetTable(listOut))
            {
                if (!string.IsNullOrWhiteSpace(row.Id) && !string.IsNullOrWhiteSpace(row.Name))
                    nameMap[NormalizePackageId(row.Id)] = row.Name;
            }

            var exported = new List<(string Id, string Source)>();
            if (File.Exists(tempFile))
            {
                var json = await File.ReadAllTextAsync(tempFile, Encoding.UTF8, ct);
                exported = ParseWingetExportJson(json);
            }

            var added = new List<AppPresetItem>();
            lock (_presetLock)
            {
                var existing = LoadPreset();
                var existingIds = new HashSet<string>(
                    existing.Select(e => NormalizePackageId(e.Id)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var (rawId, rawSource) in exported)
                {
                    var normId = NormalizePackageId(rawId);
                    if (!IsValidPackageId(normId) || !IsValidSource(rawSource)) continue;
                    if (IsSystemRuntimeId(normId)) continue;
                    if (existingIds.Contains(normId)) continue;

                    existingIds.Add(normId);
                    var displayName = nameMap.TryGetValue(normId, out var n) ? n : normId;
                    var item = new AppPresetItem
                    {
                        Id = normId,
                        Name = displayName,
                        Category = "С этого ПК",
                        Source = rawSource.ToLowerInvariant(),
                        IsSelected = false,
                        IsInstalled = true
                    };
                    existing.Add(item);
                    added.Add(item);
                }

                SavePresetInternal(existing);
            }
            _journal.Append("Установка", "Снимок набора программ", $"Добавлено новых: {added.Count}", 0, true, _presetPath);
            return (added, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ([], $"Не удалось прочитать список программ через Winget: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    public async Task<(List<WingetCatalogEntry> Results, string? Error)> SearchCatalogAsync(string query, CancellationToken ct = default)
    {
        var q = (query ?? "").Trim();
        if (q.Length < 2)
            return ([], "Введите минимум 2 символа для поиска.");

        var winget = FindWingetPath();
        if (winget is null)
            return ([], "Установщик Winget не найден на этом компьютере.");

        try
        {
            var (code, stdout, stderr) = await RunWingetAsync(
                winget,
                ["search", "--query", q, "-n", "20", "--accept-source-agreements", "--disable-interactivity"],
                ct);

            var entries = ParseWingetTable(stdout)
                .Where(e => IsValidPackageId(e.Id) && IsValidSource(e.Source))
                .ToList();

            if (entries.Count == 0 && code != 0 && !string.IsNullOrWhiteSpace(stderr))
                return ([], $"Ошибка поиска в Winget: {stderr.Trim()}");

            return (entries, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ([], $"Ошибка поиска в Winget: {ex.Message}");
        }
    }

    public async Task<OperationResult> InstallPackagesAsync(
        IReadOnlyList<AppPresetItem> items,
        IProgress<WingetInstallProgress>? progress,
        CancellationToken ct = default)
    {
        var winget = FindWingetPath();
        if (winget is null)
            return new OperationResult(false, "Установщик Winget не найден на этом компьютере.");

        var valid = items.Where(i => IsValidPackageId(i.Id) && IsValidSource(i.Source)).ToList();
        if (valid.Count == 0)
            return new OperationResult(false, "Не выбрано ни одной корректной программы для установки.");

        int installedCount = 0;
        int alreadyCount = 0;
        int failedCount = 0;

        for (int i = 0; i < valid.Count; i++)
        {
            var item = valid[i];
            try
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new WingetInstallProgress(i + 1, valid.Count, item.Name, item.Id, "Установка...", false));

                var (code, stdout, stderr) = await RunWingetAsync(
                    winget,
                    [
                        "install",
                        "--exact",
                        "--id", item.Id,
                        "--source", item.Source,
                        "--accept-package-agreements",
                        "--accept-source-agreements",
                        "--disable-interactivity"
                    ],
                    ct);

                if (code == 0)
                {
                    installedCount++;
                    item.IsInstalled = true;
                    item.StatusText = "Установлено";
                    progress?.Report(new WingetInstallProgress(i + 1, valid.Count, item.Name, item.Id, "Установлено", true));
                }
                else if (code == WingetAlreadyInstalledExit ||
                         stdout.Contains("already installed", StringComparison.OrdinalIgnoreCase) ||
                         stdout.Contains("уже установлен", StringComparison.OrdinalIgnoreCase))
                {
                    alreadyCount++;
                    item.IsInstalled = true;
                    item.StatusText = "Уже установлена";
                    progress?.Report(new WingetInstallProgress(i + 1, valid.Count, item.Name, item.Id, "Уже установлена", true));
                }
                else
                {
                    failedCount++;
                    item.StatusText = $"Ошибка ({code})";
                    progress?.Report(new WingetInstallProgress(i + 1, valid.Count, item.Name, item.Id, $"Ошибка (код {code})", false));
                    _journal.Append("Установка", "Ошибка установки", item.Name, 0, false, !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : item.Id);
                }
            }
            catch (OperationCanceledException)
            {
                var cancelMsg = $"Установка остановлена: установлено {installedCount}, уже было {alreadyCount}, ошибок {failedCount}.";
                _journal.Append("Установка", "Прервано", cancelMsg, 0, false);
                return new OperationResult(false, cancelMsg);
            }
            catch (Exception ex)
            {
                failedCount++;
                item.StatusText = "Ошибка";
                _journal.Append("Установка", "Ошибка установки", item.Name, 0, false, ex.Message);
            }
        }

        var summary = $"Готово: установлено {installedCount}" +
                      (alreadyCount > 0 ? $", уже было {alreadyCount}" : "") +
                      (failedCount > 0 ? $", ошибок {failedCount}" : "") + ".";
        _journal.Append("Установка", "Пакетная установка Winget", summary, 0, failedCount == 0);
        return new OperationResult(failedCount == 0, summary);
    }

    internal static List<(string Id, string Source)> ParseWingetExportJson(string json)
    {
        var list = new List<(string Id, string Source)>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Sources", out var sources) || sources.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var src in sources.EnumerateArray())
            {
                string srcName = "winget";
                if (src.TryGetProperty("SourceDetails", out var sd) &&
                    sd.TryGetProperty("Name", out var nProp))
                {
                    srcName = nProp.GetString() ?? "winget";
                }
                if (!IsValidSource(srcName)) continue;

                if (!src.TryGetProperty("Packages", out var pkgs) || pkgs.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var pkg in pkgs.EnumerateArray())
                {
                    if (pkg.TryGetProperty("PackageIdentifier", out var idProp))
                    {
                        var id = idProp.GetString()?.Trim() ?? "";
                        if (IsValidPackageId(id))
                            list.Add((id, srcName.ToLowerInvariant()));
                    }
                }
            }
        }
        catch { }
        return list;
    }

    internal static List<WingetCatalogEntry> ParseWingetTable(string output)
    {
        var results = new List<WingetCatalogEntry>();
        if (string.IsNullOrWhiteSpace(output)) return results;

        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.None);
        int sepIdx = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length >= 20 && trimmed.All(c => c == '-'))
            {
                sepIdx = i;
                break;
            }
        }

        if (sepIdx <= 0) return results;
        var header = lines[sepIdx - 1];

        int idCol = header.IndexOf("Id", StringComparison.Ordinal);
        int verCol = header.IndexOf("Version", StringComparison.Ordinal);
        int srcCol = header.IndexOf("Source", StringComparison.Ordinal);
        if (idCol <= 0) return results;

        for (int i = sepIdx + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Length <= idCol) continue;

            string name = SafeSlice(line, 0, idCol).Trim();
            string id = verCol > idCol ? SafeSlice(line, idCol, verCol - idCol).Trim() : SafeSlice(line, idCol, line.Length - idCol).Trim();
            string ver = "";
            string src = "winget";

            if (verCol > idCol && line.Length > verCol)
            {
                int verEnd = srcCol > verCol ? srcCol : line.Length;
                ver = SafeSlice(line, verCol, verEnd - verCol).Trim();
                // Handle optional "Available" column between Version and Source in `winget list`
                var verParts = ver.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (verParts.Length > 0) ver = verParts[0];
            }

            if (srcCol > 0 && line.Length > srcCol)
                src = SafeSlice(line, srcCol, line.Length - srcCol).Trim();

            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                results.Add(new WingetCatalogEntry(name, id, ver, string.IsNullOrWhiteSpace(src) ? "winget" : src));
        }

        return results;
    }

    private static string SafeSlice(string s, int start, int length)
    {
        if (start < 0 || start >= s.Length || length <= 0) return "";
        int len = Math.Min(length, s.Length - start);
        return s.Substring(start, len);
    }

    private static string NormalizePackageId(string id)
    {
        var trimmed = id.Trim();
        if (trimmed.EndsWith(".EXE", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed;
    }

    private static void AddNormalizedId(HashSet<string> set, string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return;
        set.Add(rawId.Trim());
        var norm = NormalizePackageId(rawId);
        if (!string.IsNullOrWhiteSpace(norm)) set.Add(norm);
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunWingetAsync(
        string wingetPath,
        string[] arguments,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = wingetPath,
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
            return (-1, "", "Не удалось запустить winget.exe");

        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        var errTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await Task.WhenAll(outTask, errTask);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, outTask.Result, errTask.Result);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}
