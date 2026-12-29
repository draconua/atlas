using Atlas.Core.Native;
using Atlas.Core.Storage;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Atlas.Core.Services;

public sealed class AppPresetItem : ObservableObject
{
    private bool _isSelected = true;
    private bool _isInstalled;
    private string _statusText = "";

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "Другое";
    public string Description { get; set; } = "";
    public string Source { get; set; } = "winget";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    [JsonIgnore]
    public bool IsInstalled
    {
        get => _isInstalled;
        set => SetProperty(ref _isInstalled, value);
    }

    [JsonIgnore]
    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }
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
/// Supports debounced background saving so UI checkbox toggles have zero disk latency.
/// </summary>
public sealed class WingetService
{
    public const int CurrentCatalogVersion = 2;

    public const string CatBrowsers = "Браузеры";
    public const string CatCommunication = "Общение и звонки";
    public const string CatFilesOffice = "Файлы, архивы и офис";
    public const string CatMedia = "Медиа и творчество";
    public const string CatGames = "Игры и лаунчеры";
    public const string CatSystem = "Система и железо";
    public const string CatDev = "Разработка";
    public const string CatAdded = "Добавленные";
    public const string CatFromPc = "С этого ПК";
    public const string CatOther = "Другое";

    private static readonly string[] OrderedCategories =
    [
        CatBrowsers,
        CatCommunication,
        CatFilesOffice,
        CatMedia,
        CatGames,
        CatSystem,
        CatDev,
        CatAdded,
        CatFromPc,
        CatOther
    ];

    private static readonly HashSet<string> LegacyV1Categories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Браузер и общение",
        "Игровые лаунчеры",
        "Медиа и железо",
        "Утилиты и сервисы"
    };

    private readonly PortablePaths _paths;
    private readonly JournalService _journal;
    private readonly string _presetPath;
    private readonly object _presetLock = new();

    private readonly object _debounceLock = new();
    private CancellationTokenSource? _debounceCts;
    private List<AppPresetItem>? _pendingSnapshot;
    private long _saveGeneration;
    private long _writtenGeneration;
    private Task? _activeSaveTask;

    private static readonly Regex ValidIdRegex = new(@"^[A-Za-z0-9][A-Za-z0-9._\-+]{1,127}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions WriteJsonOpts = new() { WriteIndented = true };
    private const int WingetAlreadyInstalledExit = -1978335189; // 0x8A15002B

    private static readonly Lazy<Dictionary<string, AppPresetItem>> BuiltInLookup = new(() =>
    {
        var map = new Dictionary<string, AppPresetItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in CreateDefaultPreset())
            map[item.Id] = item;
        return map;
    });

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

    public static int GetCategoryOrder(string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) return OrderedCategories.Length;
        for (int i = 0; i < OrderedCategories.Length; i++)
        {
            if (string.Equals(OrderedCategories[i], category.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return OrderedCategories.Length - 1;
    }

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
        // 1. Браузеры
        new() { Id = "Google.Chrome", Name = "Google Chrome", Category = CatBrowsers, Description = "Быстрый браузер от Google с синхронизацией", Source = "winget", IsSelected = true },
        new() { Id = "Mozilla.Firefox", Name = "Mozilla Firefox", Category = CatBrowsers, Description = "Независимый браузер с усиленной защитой приватности", Source = "winget", IsSelected = false },
        new() { Id = "Brave.Brave", Name = "Brave", Category = CatBrowsers, Description = "Браузер на базе Chromium со встроенной блокировкой рекламы", Source = "winget", IsSelected = false },
        new() { Id = "Vivaldi.Vivaldi", Name = "Vivaldi", Category = CatBrowsers, Description = "Гибкий браузер с боковыми панелями и группами вкладок", Source = "winget", IsSelected = false },
        new() { Id = "TorProject.TorBrowser", Name = "Tor Browser", Category = CatBrowsers, Description = "Защищённый браузер для анонимного просмотра сайтов", Source = "winget", IsSelected = false },

        // 2. Общение и звонки
        new() { Id = "Telegram.TelegramDesktop", Name = "Telegram Desktop", Category = CatCommunication, Description = "Быстрый официальный клиент Telegram для Windows", Source = "winget", IsSelected = true },
        new() { Id = "Discord.Discord", Name = "Discord", Category = CatCommunication, Description = "Голосовые чаты, сообщества и демонстрация экрана", Source = "winget", IsSelected = true },
        new() { Id = "9NKSQGP7F2NH", Name = "WhatsApp", Category = CatCommunication, Description = "Нативное приложение WhatsApp для звонков и переписки", Source = "msstore", IsSelected = true },
        new() { Id = "OpenWhisperSystems.Signal", Name = "Signal", Category = CatCommunication, Description = "Приватный мессенджер со сквозным шифрованием", Source = "winget", IsSelected = false },
        new() { Id = "Zoom.Zoom", Name = "Zoom", Category = CatCommunication, Description = "Видеозвонки, онлайн-встречи и вебинары", Source = "winget", IsSelected = false },
        new() { Id = "SlackTechnologies.Slack", Name = "Slack", Category = CatCommunication, Description = "Рабочие чаты и командные каналы", Source = "winget", IsSelected = false },
        new() { Id = "Microsoft.Teams", Name = "Microsoft Teams", Category = CatCommunication, Description = "Корпоративные звонки, встречи и совместная работа", Source = "winget", IsSelected = false },
        new() { Id = "Mozilla.Thunderbird", Name = "Thunderbird", Category = CatCommunication, Description = "Бесплатный почтовый клиент и календарь для нескольких ящиков", Source = "winget", IsSelected = false },

        // 3. Файлы, архивы и офис
        new() { Id = "7zip.7zip", Name = "7-Zip", Category = CatFilesOffice, Description = "Лёгкий и быстрый архиватор без рекламы (7z, ZIP, RAR)", Source = "winget", IsSelected = true },
        new() { Id = "RARLab.WinRAR", Name = "WinRAR", Category = CatFilesOffice, Description = "Классический архиватор для работы с RAR и ZIP", Source = "winget", IsSelected = false },
        new() { Id = "voidtools.Everything", Name = "Everything", Category = CatFilesOffice, Description = "Мгновенный поиск файлов и папок по всему диску", Source = "winget", IsSelected = true },
        new() { Id = "Notepad++.Notepad++", Name = "Notepad++", Category = CatFilesOffice, Description = "Быстрый текстовый редактор с вкладками и подсветкой", Source = "winget", IsSelected = false },
        new() { Id = "Obsidian.Obsidian", Name = "Obsidian", Category = CatFilesOffice, Description = "Локальная база знаний и заметок в формате Markdown", Source = "winget", IsSelected = false },
        new() { Id = "TheDocumentFoundation.LibreOffice", Name = "LibreOffice", Category = CatFilesOffice, Description = "Полноценный бесплатный пакет для документов и таблиц", Source = "winget", IsSelected = false },
        new() { Id = "SumatraPDF.SumatraPDF", Name = "SumatraPDF", Category = CatFilesOffice, Description = "Сверхлёгкая программа для чтения PDF, ePub и DjVu", Source = "winget", IsSelected = false },
        new() { Id = "Bitwarden.Bitwarden", Name = "Bitwarden", Category = CatFilesOffice, Description = "Удобный менеджер паролей с открытым исходным кодом", Source = "winget", IsSelected = false },
        new() { Id = "KeePassXCTeam.KeePassXC", Name = "KeePassXC", Category = CatFilesOffice, Description = "Полностью локальный офлайн-менеджер паролей", Source = "winget", IsSelected = false },
        new() { Id = "qBittorrent.qBittorrent", Name = "qBittorrent", Category = CatFilesOffice, Description = "Открытый и лёгкий торрент-клиент без рекламы", Source = "winget", IsSelected = false },

        // 4. Медиа и творчество
        new() { Id = "VideoLAN.VLC", Name = "VLC media player", Category = CatMedia, Description = "Универсальный видеоплеер со всеми кодеками из коробки", Source = "winget", IsSelected = true },
        new() { Id = "clsid2.mpc-hc", Name = "MPC-HC", Category = CatMedia, Description = "Классический минималистичный видеоплеер Media Player Classic", Source = "winget", IsSelected = false },
        new() { Id = "Spotify.Spotify", Name = "Spotify", Category = CatMedia, Description = "Музыкальный стриминг, плейлисты и подкасты", Source = "winget", IsSelected = true },
        new() { Id = "AIMP.AIMP", Name = "AIMP", Category = CatMedia, Description = "Удобный аудиоплеер для локальной коллекции музыки", Source = "winget", IsSelected = false },
        new() { Id = "OBSProject.OBSStudio", Name = "OBS Studio", Category = CatMedia, Description = "Запись видео с экрана и проведение трансляций", Source = "winget", IsSelected = true },
        new() { Id = "ShareX.ShareX", Name = "ShareX", Category = CatMedia, Description = "Быстрые скриншоты, захват областей экрана и подписи", Source = "winget", IsSelected = false },
        new() { Id = "dotPDN.PaintDotNet", Name = "Paint.NET", Category = CatMedia, Description = "Простой и удобный редактор изображений со слоями", Source = "winget", IsSelected = false },
        new() { Id = "GIMP.GIMP.3", Name = "GIMP", Category = CatMedia, Description = "Продвинутый бесплатный графический редактор", Source = "winget", IsSelected = false },
        new() { Id = "BlenderFoundation.Blender", Name = "Blender", Category = CatMedia, Description = "Пакет для 3D-моделирования, анимации и рендеринга", Source = "winget", IsSelected = false },
        new() { Id = "Audacity.Audacity", Name = "Audacity", Category = CatMedia, Description = "Многодорожечная запись и обработка звука", Source = "winget", IsSelected = false },
        new() { Id = "HandBrake.HandBrake", Name = "HandBrake", Category = CatMedia, Description = "Быстрая конвертация и сжатие видеофайлов", Source = "winget", IsSelected = false },
        new() { Id = "Iriun.IriunWebcam", Name = "Iriun Webcam", Category = CatMedia, Description = "Использование камеры телефона как веб-камеры ПК", Source = "winget", IsSelected = false },

        // 5. Игры и лаунчеры
        new() { Id = "Valve.Steam", Name = "Steam", Category = CatGames, Description = "Основная платформа и библиотека компьютерных игр", Source = "winget", IsSelected = true },
        new() { Id = "EpicGames.EpicGamesLauncher", Name = "Epic Games Launcher", Category = CatGames, Description = "Магазин Epic Games, Unreal Engine и раздачи игр", Source = "winget", IsSelected = true },
        new() { Id = "GOG.Galaxy", Name = "GOG GALAXY", Category = CatGames, Description = "Клиент игр без DRM от GOG", Source = "winget", IsSelected = false },
        new() { Id = "ElectronicArts.EADesktop", Name = "EA app", Category = CatGames, Description = "Лаунчер для игр Electronic Arts и подписки EA Play", Source = "winget", IsSelected = false },
        new() { Id = "Ubisoft.Connect", Name = "Ubisoft Connect", Category = CatGames, Description = "Клиент и библиотека игр Ubisoft", Source = "winget", IsSelected = false },
        new() { Id = "Blizzard.BattleNet", Name = "Battle.net", Category = CatGames, Description = "Лаунчер игр Blizzard (Diablo, Warcraft, Overwatch)", Source = "winget", IsSelected = false },
        new() { Id = "Wargaming.GameCenter", Name = "Wargaming Game Center", Category = CatGames, Description = "Единый клиент для запуска игр Wargaming", Source = "winget", IsSelected = false },
        new() { Id = "Mojang.MinecraftLauncher", Name = "Minecraft Launcher", Category = CatGames, Description = "Официальный лаунчер Minecraft", Source = "winget", IsSelected = false },
        new() { Id = "Modrinth.ModrinthApp", Name = "Modrinth App", Category = CatGames, Description = "Удобный менеджер модов и сборок для Minecraft", Source = "winget", IsSelected = false },
        new() { Id = "LizardByte.Sunshine", Name = "Sunshine", Category = CatGames, Description = "Домашний стриминг игр с ПК на телевизор или планшет", Source = "winget", IsSelected = false },

        // 6. Система и железо
        new() { Id = "Microsoft.PowerToys", Name = "Microsoft PowerToys", Category = CatSystem, Description = "Полезные инструменты для Windows: разметка окон, буфер, поиск", Source = "winget", IsSelected = false },
        new() { Id = "Microsoft.WindowsTerminal", Name = "Терминал Windows", Category = CatSystem, Description = "Современный терминал с вкладками для PowerShell и CMD", Source = "winget", IsSelected = false },
        new() { Id = "XP8CLZL93F5Z4P", Name = "NVIDIA App", Category = CatSystem, Description = "Обновление драйверов, оверлей и настройки видеокарт NVIDIA", Source = "msstore", IsSelected = true },
        new() { Id = "Guru3D.Afterburner", Name = "MSI Afterburner", Category = CatSystem, Description = "Оверлей FPS в играх, настройка частот и вентиляторов GPU", Source = "winget", IsSelected = false },
        new() { Id = "REALiX.HWiNFO", Name = "HWiNFO", Category = CatSystem, Description = "Подробные датчики температур, напряжений и частот ПК", Source = "winget", IsSelected = false },
        new() { Id = "CPUID.CPU-Z", Name = "CPU-Z", Category = CatSystem, Description = "Точные сведения о процессоре, плате и оперативной памяти", Source = "winget", IsSelected = false },
        new() { Id = "CrystalDewWorld.CrystalDiskInfo", Name = "CrystalDiskInfo", Category = CatSystem, Description = "Диагностика здоровья, температуры и ресурса SSD/HDD", Source = "winget", IsSelected = false },
        new() { Id = "CrystalDewWorld.CrystalDiskMark", Name = "CrystalDiskMark", Category = CatSystem, Description = "Проверка скорости чтения и записи накопителей", Source = "winget", IsSelected = false },
        new() { Id = "Rufus.Rufus", Name = "Rufus", Category = CatSystem, Description = "Запись загрузочных USB-флешек с образами Windows и Linux", Source = "winget", IsSelected = false },
        new() { Id = "OpenAI.ChatGPT", Name = "ChatGPT", Category = CatSystem, Description = "Настольное приложение ChatGPT для Windows", Source = "winget", IsSelected = false },
        new() { Id = "MacPawWay.ClearVPN", Name = "ClearVPN", Category = CatSystem, Description = "Клиент защищённого сетевого подключения", Source = "winget", IsSelected = false },
        new() { Id = "Ray-lea.Argus", Name = "Argus", Category = CatSystem, Description = "Системный мониторинг процессов и истории нагрузки", Source = "winget", IsSelected = false },
        new() { Id = "Nefarius.HidHide", Name = "HidHide", Category = CatSystem, Description = "Фильтрация и скрытие игровых контроллеров в системе", Source = "winget", IsSelected = false },

        // 7. Разработка
        new() { Id = "Microsoft.VisualStudioCode", Name = "Visual Studio Code", Category = CatDev, Description = "Лёгкий и мощный редактор кода с огромной базой расширений", Source = "winget", IsSelected = false },
        new() { Id = "Google.Antigravity", Name = "Antigravity", Category = CatDev, Description = "Среда разработки с автономными ИИ-агентами", Source = "winget", IsSelected = true },
        new() { Id = "Git.Git", Name = "Git", Category = CatDev, Description = "Распределённая система контроля версий", Source = "winget", IsSelected = false },
        new() { Id = "GitHub.GitHubDesktop", Name = "GitHub Desktop", Category = CatDev, Description = "Наглядный графический клиент для работы с репозиториями Git", Source = "winget", IsSelected = false },
        new() { Id = "OpenJS.NodeJS.24", Name = "Node.js 24", Category = CatDev, Description = "Среда выполнения JavaScript и пакетный менеджер npm", Source = "winget", IsSelected = false },
        new() { Id = "Python.Python.3.12", Name = "Python 3.12", Category = CatDev, Description = "Интерпретатор языка Python и менеджер пакетов pip", Source = "winget", IsSelected = false },
        new() { Id = "Microsoft.DotNet.SDK.10", Name = ".NET SDK 10", Category = CatDev, Description = "Набор инструментов для сборки и запуска приложений .NET 10", Source = "winget", IsSelected = false },
        new() { Id = "Rustlang.Rustup", Name = "Rustup", Category = CatDev, Description = "Официальный установщик компилятора Rust и Cargo", Source = "winget", IsSelected = false },
        new() { Id = "DenoLand.Deno", Name = "Deno", Category = CatDev, Description = "Современная среда выполнения TypeScript и JavaScript", Source = "winget", IsSelected = false },
        new() { Id = "Docker.DockerDesktop", Name = "Docker Desktop", Category = CatDev, Description = "Управление контейнерами и локальными сервисами", Source = "winget", IsSelected = false },
        new() { Id = "Postman.Postman", Name = "Postman", Category = CatDev, Description = "Тестирование и отладка HTTP и REST API", Source = "winget", IsSelected = false },
        new() { Id = "DBeaver.DBeaver.Community", Name = "DBeaver Community", Category = CatDev, Description = "Универсальный клиент для SQL-баз данных", Source = "winget", IsSelected = false },
        new() { Id = "yt-dlp.FFmpeg", Name = "FFmpeg", Category = CatDev, Description = "Консольный набор инструментов кодирования видео и аудио", Source = "winget", IsSelected = false },
        new() { Id = "yt-dlp.yt-dlp", Name = "yt-dlp", Category = CatDev, Description = "Консольная утилита загрузки потокового видео и аудио", Source = "winget", IsSelected = false }
    ];

    public List<AppPresetItem> LoadPreset() => LoadPresetCore(out _);

    private List<AppPresetItem> LoadPresetCore(out bool hadReadError)
    {
        hadReadError = false;
        lock (_presetLock)
        {
            if (!File.Exists(_presetPath))
            {
                var defaults = CreateDefaultPreset();
                try { SavePresetInternal(defaults, flushToDisk: true); } catch { }
                return defaults;
            }

            try
            {
                var json = File.ReadAllText(_presetPath, Encoding.UTF8);
                var items = JsonSerializer.Deserialize<List<AppPresetItem?>>(json);
                if (items is null) return [];

                // Respect intentionally empty [] presets and skip individual malformed elements cleanly
                return items
                    .Where(i => i is not null && IsValidPackageId(i.Id) && IsValidSource(i.Source))
                    .Select(i => NormalizeLoadedItem(i!))
                    .ToList();
            }
            catch
            {
                // Do NOT overwrite corrupt user file automatically
                hadReadError = true;
                return [];
            }
        }
    }

    /// <summary>
    /// Upgrades an existing v1 preset once with newly introduced built-in apps (unchecked)
    /// and migrated granular categories, persisting the upgraded preset atomically BEFORE
    /// recording PresetCatalogVersion so interrupted runs never skip migration.
    /// </summary>
    public List<AppPresetItem> LoadAndUpgradePreset(SettingsStore settings)
    {
        bool fileExistedBefore = File.Exists(_presetPath);
        var loaded = LoadPresetCore(out bool hadReadError);

        if (hadReadError)
            return loaded;

        if (!fileExistedBefore)
        {
            if (settings.Current.PresetCatalogVersion < CurrentCatalogVersion)
                settings.UpdateBackground(s => s with { PresetCatalogVersion = CurrentCatalogVersion });
            return loaded;
        }

        if (settings.Current.PresetCatalogVersion >= CurrentCatalogVersion)
            return loaded;

        // Valid intentionally-empty JSON array (e.g. "[]" or "[ ]") stays empty and marks migration complete
        if (loaded.Count == 0)
        {
            settings.Update(s => s with { PresetCatalogVersion = CurrentCatalogVersion });
            return loaded;
        }

        var existingIds = new HashSet<string>(loaded.Select(i => NormalizePackageId(i.Id)), StringComparer.OrdinalIgnoreCase);
        foreach (var def in CreateDefaultPreset())
        {
            if (existingIds.Add(NormalizePackageId(def.Id)))
            {
                def.IsSelected = false;
                loaded.Add(def);
            }
        }

        var ordered = OrderPresetItems(loaded);
        try
        {
            // Persist upgraded categories, descriptions, and new items synchronously BEFORE bumping version
            SavePreset(ordered);
            settings.Update(s => s with { PresetCatalogVersion = CurrentCatalogVersion });
        }
        catch { }

        return ordered;
    }

    /// <summary>
    /// Adds any built-in catalog apps that are missing from the current preset (with IsSelected = false),
    /// preserving all user selections and custom items.
    /// </summary>
    public (List<AppPresetItem> FullList, int AddedCount) TopUpWithDefaults(IReadOnlyList<AppPresetItem> current)
    {
        var list = current.Select(CloneSnapshotItem).ToList();
        var existingIds = new HashSet<string>(list.Select(i => NormalizePackageId(i.Id)), StringComparer.OrdinalIgnoreCase);
        int added = 0;

        foreach (var def in CreateDefaultPreset())
        {
            if (existingIds.Add(NormalizePackageId(def.Id)))
            {
                def.IsSelected = false;
                list.Add(def);
                added++;
            }
        }

        var ordered = OrderPresetItems(list);
        ScheduleSavePreset(ordered, delayMs: 100);
        return (ordered, added);
    }

    private static List<AppPresetItem> OrderPresetItems(IEnumerable<AppPresetItem> items) =>
        items
            .OrderBy(i => GetCategoryOrder(i.Category))
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private static AppPresetItem NormalizeLoadedItem(AppPresetItem raw)
    {
        var id = raw.Id.Trim();
        BuiltInLookup.Value.TryGetValue(id, out var builtIn);

        var cat = string.IsNullOrWhiteSpace(raw.Category) ? CatOther : raw.Category.Trim();
        if (builtIn is not null && (string.Equals(cat, CatOther, StringComparison.OrdinalIgnoreCase) || LegacyV1Categories.Contains(cat)))
            cat = builtIn.Category;

        var desc = string.IsNullOrWhiteSpace(raw.Description)
            ? (builtIn?.Description ?? "")
            : raw.Description.Trim();

        return new AppPresetItem
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(raw.Name) ? (builtIn?.Name ?? id) : raw.Name.Trim(),
            Category = cat,
            Description = desc,
            Source = raw.Source.Trim().ToLowerInvariant(),
            IsSelected = raw.IsSelected,
            IsInstalled = raw.IsInstalled,
            StatusText = raw.StatusText
        };
    }

    public void SavePreset(IReadOnlyList<AppPresetItem> items)
    {
        long gen;
        lock (_debounceLock)
        {
            gen = ++_saveGeneration;
            try { _debounceCts?.Cancel(); } catch { }
            _debounceCts?.Dispose();
            _debounceCts = null;
            _pendingSnapshot = null;
        }

        lock (_presetLock)
        {
            SavePresetInternal(items, flushToDisk: true);
            if (gen > _writtenGeneration)
                _writtenGeneration = gen;
        }
    }

    /// <summary>
    /// Schedules an atomic background disk write after <paramref name="delayMs"/>, coalescing rapid checkbox clicks
    /// with generation ordering so stale tasks can never overwrite newer data and FlushPendingSave awaits completion.
    /// </summary>
    public void ScheduleSavePreset(IReadOnlyList<AppPresetItem> items, int delayMs = 320)
    {
        var snapshot = items.Select(CloneSnapshotItem).ToList();
        CancellationTokenSource cts;
        CancellationToken token;
        long gen;

        lock (_debounceLock)
        {
            gen = ++_saveGeneration;
            try { _debounceCts?.Cancel(); } catch { }
            _debounceCts?.Dispose();
            cts = new CancellationTokenSource();
            token = cts.Token;
            _debounceCts = cts;
            _pendingSnapshot = snapshot;

            _activeSaveTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                WriteLatestPendingSnapshot(flushToDisk: false, expectedMinGen: gen);
            }, CancellationToken.None);
        }
    }

    public void FlushPendingSave()
    {
        Task? inFlight;
        lock (_debounceLock)
        {
            try { _debounceCts?.Cancel(); } catch { }
            _debounceCts?.Dispose();
            _debounceCts = null;
            inFlight = _activeSaveTask;
        }

        try { inFlight?.Wait(2000); } catch { }
        WriteLatestPendingSnapshot(flushToDisk: true, expectedMinGen: 0);
    }

    private void WriteLatestPendingSnapshot(bool flushToDisk, long expectedMinGen)
    {
        lock (_presetLock)
        {
            List<AppPresetItem>? toWrite;
            long gen;
            lock (_debounceLock)
            {
                gen = _saveGeneration;
                if (_pendingSnapshot is null || gen <= _writtenGeneration || gen < expectedMinGen)
                    return;
                toWrite = _pendingSnapshot;
                _pendingSnapshot = null;
            }

            try
            {
                SavePresetInternal(toWrite, flushToDisk: flushToDisk);
                _writtenGeneration = gen;
            }
            catch { }
        }
    }

    private static AppPresetItem CloneSnapshotItem(AppPresetItem src) => new()
    {
        Id = src.Id,
        Name = src.Name,
        Category = src.Category,
        Description = src.Description,
        Source = src.Source,
        IsSelected = src.IsSelected,
        IsInstalled = src.IsInstalled,
        StatusText = src.StatusText
    };

    private void SavePresetInternal(IReadOnlyList<AppPresetItem> items, bool flushToDisk)
    {
        var sanitized = items
            .Where(i => i is not null && IsValidPackageId(i.Id) && IsValidSource(i.Source))
            .Select(i => new AppPresetItem
            {
                Id = i.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(i.Name) ? i.Id.Trim() : i.Name.Trim(),
                Category = string.IsNullOrWhiteSpace(i.Category) ? CatOther : i.Category.Trim(),
                Description = i.Description?.Trim() ?? "",
                Source = i.Source.Trim().ToLowerInvariant(),
                IsSelected = i.IsSelected
            })
            .ToList();

        var json = JsonSerializer.Serialize(sanitized, WriteJsonOpts);
        PortablePaths.AtomicWriteAllText(_presetPath, json, flushToDisk: flushToDisk);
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
            var (code, _, stderr) = await ProcessRunner.RunHiddenAsync(
                winget,
                ["export", "-o", tempFile, "--accept-source-agreements", "--disable-interactivity"],
                ct: ct);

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

        FlushPendingSave();
        var tempFile = Path.Combine(Path.GetTempPath(), $"atlas_winget_cap_{Guid.NewGuid():N}.json");
        try
        {
            await ProcessRunner.RunHiddenAsync(
                winget,
                ["export", "-o", tempFile, "--accept-source-agreements", "--disable-interactivity"],
                ct: ct);

            var (_, listOut, _) = await ProcessRunner.RunHiddenAsync(
                winget,
                ["list", "--accept-source-agreements", "--disable-interactivity"],
                ct: ct);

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
                    BuiltInLookup.Value.TryGetValue(normId, out var builtIn);
                    var item = new AppPresetItem
                    {
                        Id = normId,
                        Name = builtIn?.Name ?? displayName,
                        Category = builtIn?.Category ?? CatFromPc,
                        Description = builtIn?.Description ?? "Найдено среди установленных программ этого ПК",
                        Source = rawSource.ToLowerInvariant(),
                        IsSelected = false,
                        IsInstalled = true
                    };
                    existing.Add(item);
                    added.Add(item);
                }

                SavePresetInternal(existing, flushToDisk: true);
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
            var (code, stdout, stderr) = await ProcessRunner.RunHiddenAsync(
                winget,
                ["search", "--query", q, "-n", "25", "--accept-source-agreements", "--disable-interactivity"],
                ct: ct);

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

                var (code, stdout, stderr) = await ProcessRunner.RunHiddenAsync(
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
                    ct: ct);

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
}
