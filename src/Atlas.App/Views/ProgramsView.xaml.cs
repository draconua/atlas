using Atlas.App.Helpers;
using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Atlas.App.Views;

public sealed class ProgramRowVm : ObservableObject
{
    private bool _showBatchCheck;
    private bool _isBatchSelected;
    private long _computedSizeBytes;
    private ImageSource? _icon;

    public InstalledProgram Program { get; }
    public bool IsRecentlyUninstalled { get; }
    public string Name => Program.Name;
    public string Initial { get; }

    public bool ShowBatchCheck
    {
        get => _showBatchCheck;
        set
        {
            if (SetProperty(ref _showBatchCheck, value))
                OnPropertyChanged(nameof(BatchCheckVisibility));
        }
    }

    public bool IsBatchSelected
    {
        get => _isBatchSelected;
        set => SetProperty(ref _isBatchSelected, value);
    }

    public long ComputedSizeBytes
    {
        get => _computedSizeBytes;
        set
        {
            if (SetProperty(ref _computedSizeBytes, value))
                OnPropertyChanged(nameof(SizeText));
        }
    }

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
                OnPropertyChanged(nameof(FallbackIconVisibility));
        }
    }

    public long EffectiveSizeBytes => Program.EstimatedSizeBytes > 0 ? Program.EstimatedSizeBytes : _computedSizeBytes;

    public string Subtitle => IsRecentlyUninstalled
        ? (string.IsNullOrWhiteSpace(Program.InstallDate) ? "Удалена — проверьте остатки" : $"Удалена {Program.InstallDate}")
        : (string.IsNullOrWhiteSpace(Program.Publisher) ? Program.Version : $"{Program.Publisher}  {Program.Version}".Trim());

    public string SizeText => EffectiveSizeBytes > 0 ? PortablePaths.FormatBytes(EffectiveSizeBytes) : "";

    public Visibility FallbackIconVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BatchCheckVisibility => _showBatchCheck && !IsRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StoreBadgeVisibility => !IsRecentlyUninstalled && Program.Source == ProgramSource.Store ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GhostBadgeVisibility => !IsRecentlyUninstalled && Program.IsGhost ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstalledBadgeVisibility => IsRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;

    public ProgramRowVm(InstalledProgram program, bool isRecentlyUninstalled = false)
    {
        Program = program;
        IsRecentlyUninstalled = isRecentlyUninstalled;
        Initial = ExtractMonogram(program.Name, maxChars: 1);
    }

    internal static string ExtractMonogram(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text)) return "•";
        var parts = text.Trim().Split([' ', '-', '.', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (maxChars >= 2 && parts.Length >= 2)
        {
            char c1 = FirstLetterOrDigit(parts[0]);
            char c2 = FirstLetterOrDigit(parts[1]);
            if (c1 != '\0' && c2 != '\0')
                return $"{char.ToUpperInvariant(c1)}{char.ToUpperInvariant(c2)}";
        }

        var chars = text.Where(char.IsLetterOrDigit).Take(maxChars).Select(char.ToUpperInvariant).ToArray();
        return chars.Length > 0 ? new string(chars) : "•";
    }

    private static char FirstLetterOrDigit(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (char.IsLetterOrDigit(s[i])) return s[i];
        }
        return '\0';
    }
}

public sealed record CategoryVisualPalette(
    SolidColorBrush Accent,
    SolidColorBrush TileBg,
    SolidColorBrush TileBorder,
    SolidColorBrush TileFg
);

public sealed class PresetCategoryHeaderVm : ObservableObject
{
    private bool _isCollapsed;
    private string _summaryText = "";
    private string _toggleActionText = "Выбрать все";

    public string CategoryName { get; }
    public Brush AccentSwatch { get; }
    public List<PresetRowVm> Items { get; }

    public bool IsCollapsed
    {
        get => _isCollapsed;
        set
        {
            if (SetProperty(ref _isCollapsed, value))
                OnPropertyChanged(nameof(ChevronText));
        }
    }

    public string ChevronText => _isCollapsed ? "▸" : "▾";

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    public string ToggleActionText
    {
        get => _toggleActionText;
        private set => SetProperty(ref _toggleActionText, value);
    }

    public bool AllSelected => Items.Count > 0 && Items.All(i => i.IsSelected);

    public PresetCategoryHeaderVm(string categoryName, Brush accentSwatch, List<PresetRowVm> items, bool isCollapsed)
    {
        CategoryName = categoryName;
        AccentSwatch = accentSwatch;
        Items = items;
        _isCollapsed = isCollapsed;
        RefreshCounts();
    }

    public void RefreshCounts()
    {
        int total = Items.Count;
        int sel = 0;
        int inst = 0;
        for (int i = 0; i < total; i++)
        {
            if (Items[i].IsSelected) sel++;
            if (Items[i].Item.IsInstalled) inst++;
        }

        var parts = new List<string>(3) { $"{total} прогр." };
        if (sel > 0) parts.Add($"выбрано: {sel}");
        if (inst > 0) parts.Add($"на ПК: {inst}");
        SummaryText = string.Join(" · ", parts);
        ToggleActionText = (total > 0 && sel == total) ? "Снять все" : "Выбрать все";
    }
}

public sealed class PresetRowVm : ObservableObject
{
    private bool _showCategoryPill;

    public AppPresetItem Item { get; }
    public string Name => Item.Name;
    public string Category => Item.Category;
    public string Monogram { get; }
    public Brush AvatarBg { get; }
    public Brush AvatarBorder { get; }
    public Brush AvatarFg { get; }

    public string SubtitleLine => string.IsNullOrWhiteSpace(Item.Description)
        ? $"{Item.Id} · {Item.Source}"
        : Item.Description;

    public string PackageIdTooltip => $"{Item.Name}\nПакет: {Item.Id} ({Item.Source})";

    public bool IsSelected
    {
        get => Item.IsSelected;
        set
        {
            if (Item.IsSelected != value)
                Item.IsSelected = value;
        }
    }

    public bool ShowCategoryPill
    {
        get => _showCategoryPill;
        set
        {
            if (SetProperty(ref _showCategoryPill, value))
                OnPropertyChanged(nameof(CategoryPillVisibility));
        }
    }

    public string StatusText => Item.StatusText;
    public Visibility StoreBadgeVisibility => string.Equals(Item.Source, "msstore", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CategoryPillVisibility => _showCategoryPill ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InstalledBadgeVisibility => Item.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusVisibility => !string.IsNullOrWhiteSpace(Item.StatusText) ? Visibility.Visible : Visibility.Collapsed;

    public PresetRowVm(AppPresetItem item, CategoryVisualPalette palette)
    {
        Item = item;
        Monogram = ProgramRowVm.ExtractMonogram(item.Name, maxChars: 2);
        AvatarBg = palette.TileBg;
        AvatarBorder = palette.TileBorder;
        AvatarFg = palette.TileFg;
        Item.PropertyChanged += OnItemPropertyChanged;
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AppPresetItem.IsSelected):
                OnPropertyChanged(nameof(IsSelected));
                break;
            case nameof(AppPresetItem.IsInstalled):
                OnPropertyChanged(nameof(InstalledBadgeVisibility));
                break;
            case nameof(AppPresetItem.StatusText):
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusVisibility));
                break;
        }
    }
}

public partial class ProgramsView : UserControl
{
    private enum PresetFilterMode
    {
        All,
        SelectedOnly,
        SpecificCategory
    }

    private static readonly Dictionary<string, CategoryVisualPalette> CategoryPalettes = new(StringComparer.OrdinalIgnoreCase)
    {
        [WingetService.CatBrowsers] = MakePalette(0xC8, 0x8D, 0x4E, 0x2E, 0x25, 0x1E, 0x4E, 0x3C, 0x2B, 0xE6, 0xB8, 0x86),
        [WingetService.CatCommunication] = MakePalette(0x6E, 0x94, 0xB5, 0x20, 0x28, 0x31, 0x32, 0x42, 0x52, 0xA8, 0xC6, 0xE0),
        [WingetService.CatFilesOffice] = MakePalette(0x9C, 0xA1, 0x6E, 0x27, 0x29, 0x21, 0x3E, 0x41, 0x31, 0xC9, 0xCE, 0xA3),
        [WingetService.CatMedia] = MakePalette(0x9B, 0x77, 0xB0, 0x29, 0x22, 0x30, 0x43, 0x35, 0x4F, 0xCB, 0xB0, 0xDC),
        [WingetService.CatGames] = MakePalette(0x65, 0xA1, 0x7C, 0x1F, 0x2D, 0x25, 0x31, 0x4A, 0x3B, 0x9C, 0xD1, 0xB0),
        [WingetService.CatSystem] = MakePalette(0xB8, 0x7A, 0x5E, 0x2E, 0x23, 0x20, 0x4D, 0x37, 0x31, 0xDF, 0xAF, 0x9A),
        [WingetService.CatDev] = MakePalette(0x6A, 0x9E, 0x9B, 0x1F, 0x2B, 0x2C, 0x31, 0x47, 0x48, 0xA3, 0xCE, 0xCC)
    };

    private static readonly CategoryVisualPalette FallbackPalette =
        MakePalette(0x8C, 0x8C, 0x9C, 0x26, 0x26, 0x2E, 0x3B, 0x3B, 0x47, 0xC4, 0xC4, 0xD2);

    private static CategoryVisualPalette MakePalette(
        byte ar, byte ag, byte ab,
        byte br, byte bg, byte bb,
        byte er, byte eg, byte eb,
        byte fr, byte fg, byte fb)
    {
        static SolidColorBrush Freeze(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
        return new CategoryVisualPalette(Freeze(ar, ag, ab), Freeze(br, bg, bb), Freeze(er, eg, eb), Freeze(fr, fg, fb));
    }

    private static CategoryVisualPalette GetPalette(string? category) =>
        !string.IsNullOrWhiteSpace(category) && CategoryPalettes.TryGetValue(category, out var p) ? p : FallbackPalette;

    private readonly MainWindow _main;
    private List<ProgramRowVm> _allPrograms = [];
    private List<PresetRowVm> _presetRows = [];
    private HashSet<string> _installedPackageIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PresetCategoryHeaderVm> _activeHeaders = [];
    private readonly HashSet<string> _collapsedCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RadioButton> _categoryPillButtons = new(StringComparer.OrdinalIgnoreCase);
    private RadioButton? _allPillButton;
    private RadioButton? _selectedPillButton;
    private PresetFilterMode _presetFilterMode = PresetFilterMode.All;
    private string _selectedCategoryName = "";
    private bool _suppressPillEvents;
    private bool _presetLoaded;
    private bool _installedCheckSucceeded;
    private bool _showingCatalogSearch;
    private bool _isInstalling;
    private InstalledProgram? _selected;
    private bool _selectedIsUninstalled;
    private bool _isOrphanScanCard;
    private List<LeftoverItem> _leftovers = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _sizeCts;
    private CancellationTokenSource? _leftoverCts;
    private CancellationTokenSource? _wingetCheckCts;
    private CancellationTokenSource? _wingetSearchCts;
    private CancellationTokenSource? _wingetInstallCts;
    private int _selectionGeneration;
    private bool _isUninstalling;
    private bool _suppressSelectionClear;

    public ProgramsView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Loaded += ProgramsView_Loaded;
    }

    private async void ProgramsView_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateUninstalledTabLabel();
        if (_allPrograms.Count == 0)
            await LoadProgramsAsync();
    }

    private async Task LoadProgramsAsync()
    {
        try { _loadCts?.Cancel(); } catch { }
        try { _sizeCts?.Cancel(); } catch { }
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        LoadingOverlay.Visibility = Visibility.Visible;
        RefreshBtn.IsEnabled = false;
        SubtitleText.Text = "Сканирование...";

        try
        {
            var programs = await _main.Services.Programs.LoadProgramsAsync(ct);
            bool batchOn = BatchModeToggle.IsChecked == true;
            var rows = programs.Select(p => new ProgramRowVm(p) { ShowBatchCheck = batchOn }).ToList();

            _allPrograms = rows;
            _suppressSelectionClear = true;
            try
            {
                ApplyFilter();
            }
            finally
            {
                _suppressSelectionClear = false;
            }

            // Load shell icons asynchronously and notify individual rows without rebuilding ListBox
            _ = PopulateProgramIconsAsync(rows, ct);

            // Quietly compute real folder sizes using native FastDirectoryScanner without Items.Refresh()
            StartBackgroundSizeCalculation(rows);
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            RefreshBtn.IsEnabled = true;
        }
    }

    private async Task PopulateProgramIconsAsync(List<ProgramRowVm> rows, CancellationToken ct)
    {
        const int batchSize = 16;
        var resolvedBatch = new List<(ProgramRowVm Row, ImageSource Icon)>(batchSize);

        await Task.Run(async () =>
        {
            foreach (var r in rows)
            {
                if (ct.IsCancellationRequested) return;
                var icon = IconLoader.GetIcon(r.Program.DisplayIconPath, r.Program.DisplayIconIndex, large: false);
                if (icon is not null)
                    resolvedBatch.Add((r, icon));

                if (resolvedBatch.Count >= batchSize)
                {
                    var chunk = resolvedBatch.ToArray();
                    resolvedBatch.Clear();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        for (int i = 0; i < chunk.Length; i++)
                            chunk[i].Row.Icon = chunk[i].Icon;
                    }, DispatcherPriority.Background);
                }
            }

            if (!ct.IsCancellationRequested && resolvedBatch.Count > 0)
            {
                var chunk = resolvedBatch.ToArray();
                await Dispatcher.InvokeAsync(() =>
                {
                    for (int i = 0; i < chunk.Length; i++)
                        chunk[i].Row.Icon = chunk[i].Icon;
                }, DispatcherPriority.Background);
            }
        }, ct);
    }

    private void StartBackgroundSizeCalculation(List<ProgramRowVm> rows)
    {
        _sizeCts = new CancellationTokenSource();
        var ct = _sizeCts.Token;

        _ = Task.Run(async () =>
        {
            foreach (var r in rows)
            {
                if (ct.IsCancellationRequested) break;
                if (r.Program.EstimatedSizeBytes > 0) continue;
                if (string.IsNullOrWhiteSpace(r.Program.InstallLocation)) continue;

                long size = await _main.Services.Programs.CalculateSafeProgramSizeAsync(r.Program.InstallLocation, ct);
                if (size > 0 && !ct.IsCancellationRequested)
                {
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        r.ComputedSizeBytes = size;
                        if (_selected is not null && _selected.Id == r.Program.Id)
                            MetaSize.Text = PortablePaths.FormatBytes(size);
                    }, DispatcherPriority.Background);
                }
            }
        }, ct);
    }

    private void UpdateUninstalledTabLabel()
    {
        int count = _main.Services.RecentlyUninstalled.List().Count;
        FilterUninstalled.Content = count > 0 ? $"Остатки ({count})" : "Остатки";
    }

    private List<ProgramRowVm> BuildUninstalledRows()
    {
        return _main.Services.RecentlyUninstalled.List()
            .Select(r => new ProgramRowVm(new InstalledProgram(
                Id: r.Id,
                Name: r.Name,
                Publisher: r.Publisher,
                Version: "",
                InstallDate: r.UninstalledAt.ToString("dd.MM HH:mm"),
                EstimatedSizeBytes: 0,
                InstallLocation: r.InstallLocation,
                UninstallCommand: "",
                QuietUninstallCommand: "",
                DisplayIconPath: "",
                DisplayIconIndex: 0,
                RegistryKeyPath: "",
                IsMachineHive: false,
                Architecture: "",
                Source: ProgramSource.Dropped,
                IsGhost: false,
                IsPortableOrUnlisted: true
            ), isRecentlyUninstalled: true))
            .ToList();
    }

    private void ApplyFilter()
    {
        bool isInstallTab = FilterInstall.IsChecked == true;
        bool isUninstalledTab = FilterUninstalled.IsChecked == true;

        BatchModeToggle.Visibility = isInstallTab ? Visibility.Collapsed : Visibility.Visible;
        SearchSortBar.Visibility = isInstallTab ? Visibility.Collapsed : Visibility.Visible;
        SplitViewGrid.Visibility = isInstallTab ? Visibility.Collapsed : Visibility.Visible;
        InstallPanel.Visibility = isInstallTab ? Visibility.Visible : Visibility.Collapsed;
        ManualLeftoverBar.Visibility = isUninstalledTab ? Visibility.Visible : Visibility.Collapsed;
        if (isInstallTab)
        {
            BatchBar.Visibility = Visibility.Collapsed;
            SubtitleText.Text = "Каталог программ по категориям · тихая пакетная установка через Winget";
            if (!_presetLoaded) _ = LoadPresetTabAsync();
            return;
        }
        else if (BatchModeToggle.IsChecked == true)
        {
            BatchBar.Visibility = Visibility.Visible;
        }

        SortCombo.IsEnabled = !isUninstalledTab;
        UpdateUninstalledTabLabel();

        var query = (SearchBox.Text ?? "").Trim();
        List<ProgramRowVm> list;

        if (isUninstalledTab)
        {
            IEnumerable<ProgramRowVm> u = BuildUninstalledRows();
            if (!string.IsNullOrEmpty(query))
                u = u.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
            list = u.ToList();

            ListEmptyText.Text = "Введите название удалённой программы выше или нажмите «Найти забытые папки».";
            ListEmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            if (_allPrograms.Count == 0)
            {
                ProgramList.ItemsSource = null;
                ListEmptyPanel.Visibility = Visibility.Collapsed;
                return;
            }

            IEnumerable<ProgramRowVm> filtered = _allPrograms;
            if (FilterWin32.IsChecked == true)
                filtered = filtered.Where(p => p.Program.Source == ProgramSource.Win32);
            else if (FilterStore.IsChecked == true)
                filtered = filtered.Where(p => p.Program.Source == ProgramSource.Store);
            else if (FilterGhost.IsChecked == true)
                filtered = filtered.Where(p => p.Program.IsGhost);

            if (!string.IsNullOrEmpty(query))
            {
                filtered = filtered.Where(p =>
                    p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    p.Program.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            filtered = SortCombo.SelectedIndex switch
            {
                1 => filtered.OrderByDescending(p => p.EffectiveSizeBytes).ThenBy(p => p.Name),
                2 => filtered.OrderBy(p => p.Program.Publisher).ThenBy(p => p.Name),
                _ => filtered.OrderByDescending(p => p.Program.IsGhost).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            };

            list = filtered.ToList();
            ListEmptyText.Text = "По вашему запросу ничего не найдено.";
            ListEmptyPanel.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        ProgramList.ItemsSource = list;

        int ghosts = _allPrograms.Count(p => p.Program.IsGhost);
        int store = _allPrograms.Count(p => p.Program.Source == ProgramSource.Store);
        int uninst = _main.Services.RecentlyUninstalled.List().Count;
        var summary = $"{_allPrograms.Count} программ · Store: {store} · Битые: {ghosts}";
        if (uninst > 0) summary += $" · Остатки: {uninst}";
        SubtitleText.Text = summary;
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (FilterInstall.IsChecked == true) _ = LoadPresetTabAsync();
        else _ = LoadProgramsAsync();
    }

    // ======================== CATEGORIZED WINGET INSTALLER ========================

    private async Task LoadPresetTabAsync()
    {
        var items = _main.Services.Winget.LoadAndUpgradePreset(_main.Services.Settings);
        _presetRows = items
            .OrderBy(i => WingetService.GetCategoryOrder(i.Category))
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(i => new PresetRowVm(i, GetPalette(i.Category)))
            .ToList();

        _presetLoaded = true;
        _installedCheckSucceeded = false;
        SelectMissingBtn.IsEnabled = false;

        RebuildCategoryPills();
        RebuildPresetVisibleRows();
        UpdateInstallFooter();

        try { _wingetCheckCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _wingetCheckCts = cts;

        InstallFooterText.Text = $"В наборе: {_presetRows.Count} · проверка уже установленных программ...";
        if (!_isInstalling)
        {
            InstallProgressBar.IsIndeterminate = true;
            InstallProgressBar.Visibility = Visibility.Visible;
        }
        try
        {
            var (installed, error) = await _main.Services.Winget.GetInstalledPackageIdsAsync(cts.Token);
            if (!ReferenceEquals(_wingetCheckCts, cts)) return;

            if (!string.IsNullOrEmpty(error))
            {
                _installedCheckSucceeded = false;
                SelectMissingBtn.IsEnabled = false;
                _main.ShowToast(error);
            }
            else
            {
                _installedCheckSucceeded = true;
                _installedPackageIds = installed;
                SelectMissingBtn.IsEnabled = true;
                // Each row updates its own badge via INotifyPropertyChanged — zero Items.Refresh()!
                for (int i = 0; i < _presetRows.Count; i++)
                    _presetRows[i].Item.IsInstalled = installed.Contains(_presetRows[i].Item.Id);
                RefreshCategoryHeadersAndPills();
            }
            UpdateInstallFooter();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_wingetCheckCts, cts))
            {
                _wingetCheckCts = null;
                if (!_isInstalling)
                {
                    InstallProgressBar.IsIndeterminate = false;
                    InstallProgressBar.Visibility = Visibility.Collapsed;
                }
                UpdateInstallFooter();
            }
        }
    }

    private static string ShortCategoryPillName(string category) => category switch
    {
        WingetService.CatCommunication => "Общение",
        WingetService.CatFilesOffice => "Файлы и офис",
        WingetService.CatMedia => "Медиа",
        WingetService.CatGames => "Игры",
        WingetService.CatSystem => "Система и железо",
        _ => category
    };

    private sealed record CategoryPillTag(PresetFilterMode Mode, string CategoryName);

    private void RebuildCategoryPills()
    {
        _suppressPillEvents = true;
        try
        {
            CategoryPillsPanel.Children.Clear();
            _categoryPillButtons.Clear();
            _allPillButton = null;
            _selectedPillButton = null;

            var categories = _presetRows
                .Select(r => r.Category)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(WingetService.GetCategoryOrder)
                .ThenBy(c => c, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            if (_presetFilterMode == PresetFilterMode.SpecificCategory &&
                !categories.Contains(_selectedCategoryName, StringComparer.OrdinalIgnoreCase))
            {
                _presetFilterMode = PresetFilterMode.All;
                _selectedCategoryName = "";
            }

            _allPillButton = CreateCategoryPill(new CategoryPillTag(PresetFilterMode.All, ""), _presetFilterMode == PresetFilterMode.All);
            _selectedPillButton = CreateCategoryPill(new CategoryPillTag(PresetFilterMode.SelectedOnly, ""), _presetFilterMode == PresetFilterMode.SelectedOnly);

            foreach (var cat in categories)
            {
                bool active = _presetFilterMode == PresetFilterMode.SpecificCategory &&
                              string.Equals(_selectedCategoryName, cat, StringComparison.OrdinalIgnoreCase);
                _categoryPillButtons[cat] = CreateCategoryPill(new CategoryPillTag(PresetFilterMode.SpecificCategory, cat), active);
            }

            UpdateCategoryPillLabels();
        }
        finally
        {
            _suppressPillEvents = false;
        }
    }

    private RadioButton CreateCategoryPill(CategoryPillTag tag, bool isChecked)
    {
        var rb = new RadioButton
        {
            GroupName = "InstallCategoryPills",
            Style = (Style)FindResource("CategoryPillButton"),
            Tag = tag,
            IsChecked = isChecked
        };
        rb.Checked += CategoryPill_Checked;
        CategoryPillsPanel.Children.Add(rb);
        return rb;
    }

    private void CategoryPill_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressPillEvents || !IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is CategoryPillTag tag)
        {
            _presetFilterMode = tag.Mode;
            _selectedCategoryName = tag.CategoryName;
            if (_showingCatalogSearch)
                ToggleCatalogView(false);
            else
                RebuildPresetVisibleRows();
        }
    }

    private void UpdateCategoryPillLabels()
    {
        int totalCount = _presetRows.Count;
        int totalSelected = 0;
        var countsByCat = new Dictionary<string, (int Total, int Selected)>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < _presetRows.Count; i++)
        {
            var r = _presetRows[i];
            if (r.IsSelected) totalSelected++;
            countsByCat.TryGetValue(r.Category, out var c);
            countsByCat[r.Category] = (c.Total + 1, c.Selected + (r.IsSelected ? 1 : 0));
        }

        if (_allPillButton is not null)
            _allPillButton.Content = $"Все · {totalCount}";

        if (_selectedPillButton is not null)
        {
            _selectedPillButton.Content = $"Выбранные · {totalSelected}";
            _selectedPillButton.Visibility = (totalSelected > 0 || _presetFilterMode == PresetFilterMode.SelectedOnly)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        foreach (var (cat, btn) in _categoryPillButtons)
        {
            countsByCat.TryGetValue(cat, out var stat);
            var shortName = ShortCategoryPillName(cat);
            btn.Content = stat.Selected > 0
                ? $"{shortName} · {stat.Selected}/{stat.Total}"
                : $"{shortName} · {stat.Total}";
        }
    }

    private void RefreshCategoryHeadersAndPills()
    {
        for (int i = 0; i < _activeHeaders.Count; i++)
            _activeHeaders[i].RefreshCounts();
        UpdateCategoryPillLabels();
    }

    private List<PresetRowVm> GetFilteredPresetAppRows()
    {
        var filter = (CatalogSearchBox.Text ?? "").Trim();
        IEnumerable<PresetRowVm> query = _presetRows;

        if (_presetFilterMode == PresetFilterMode.SelectedOnly)
            query = query.Where(r => r.IsSelected);
        else if (_presetFilterMode == PresetFilterMode.SpecificCategory)
            query = query.Where(r => string.Equals(r.Category, _selectedCategoryName, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(filter))
        {
            query = query.Where(r =>
                r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.Item.Description.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.Item.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.Category.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        return query.ToList();
    }

    private void RebuildPresetVisibleRows()
    {
        if (_showingCatalogSearch) return;

        var matchingApps = GetFilteredPresetAppRows();
        var flatDisplay = new List<object>(matchingApps.Count + 10);
        _activeHeaders.Clear();

        bool hasSearchFilter = !string.IsNullOrWhiteSpace(CatalogSearchBox.Text);
        bool showAllCategories = _presetFilterMode == PresetFilterMode.All;
        bool showPillOnRow = _presetFilterMode == PresetFilterMode.SelectedOnly;

        if (showAllCategories)
        {
            var groups = matchingApps
                .GroupBy(r => r.Category, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => WingetService.GetCategoryOrder(g.Key))
                .ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);

            foreach (var group in groups)
            {
                var catItems = group.ToList();
                bool collapsed = !hasSearchFilter && _collapsedCategories.Contains(group.Key);
                var header = new PresetCategoryHeaderVm(group.Key, GetPalette(group.Key).Accent, catItems, collapsed);
                _activeHeaders.Add(header);
                flatDisplay.Add(header);

                if (!collapsed)
                {
                    for (int i = 0; i < catItems.Count; i++)
                    {
                        catItems[i].ShowCategoryPill = false;
                        flatDisplay.Add(catItems[i]);
                    }
                }
            }
        }
        else
        {
            if (_presetFilterMode == PresetFilterMode.SpecificCategory && matchingApps.Count > 0)
            {
                var header = new PresetCategoryHeaderVm(_selectedCategoryName, GetPalette(_selectedCategoryName).Accent, matchingApps, isCollapsed: false);
                _activeHeaders.Add(header);
                flatDisplay.Add(header);
            }

            for (int i = 0; i < matchingApps.Count; i++)
            {
                matchingApps[i].ShowCategoryPill = showPillOnRow;
                flatDisplay.Add(matchingApps[i]);
            }
        }

        PresetList.ItemsSource = flatDisplay;

        if (matchingApps.Count == 0)
        {
            InstallEmptyText.Text = hasSearchFilter
                ? "В текущем наборе совпадений нет — нажмите Enter или «В Winget», чтобы найти программу в онлайн-каталоге."
                : (_presetFilterMode == PresetFilterMode.SelectedOnly
                    ? "Пока не выбрана ни одна программа."
                    : "Список пуст. Нажмите «+ Каталог», чтобы добавить стандартные программы.");
            InstallEmptyPanel.Visibility = Visibility.Visible;
        }
        else
        {
            InstallEmptyPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPresetSelectionMutated()
    {
        // Zero synchronous disk I/O on UI thread — debounced background save!
        _main.Services.Winget.ScheduleSavePreset(_presetRows.Select(r => r.Item).ToList());
        RefreshCategoryHeadersAndPills();
        if (_presetFilterMode == PresetFilterMode.SelectedOnly)
            RebuildPresetVisibleRows();
        UpdateInstallFooter();
    }

    private void PresetCheck_Click(object sender, RoutedEventArgs e)
    {
        OnPresetSelectionMutated();
    }

    private void PresetRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not PresetRowVm vm)
            return;

        // Ignore clicks that originated inside CheckBox or Remove Button so they handle themselves once
        if (e.OriginalSource is DependencyObject dep && IsInsideButtonBase(dep, fe))
            return;

        vm.IsSelected = !vm.IsSelected;
        OnPresetSelectionMutated();
        e.Handled = true;
    }

    private static bool IsInsideButtonBase(DependencyObject source, DependencyObject stopAt)
    {
        DependencyObject? cur = source;
        while (cur is not null && !ReferenceEquals(cur, stopAt))
        {
            if (cur is ButtonBase)
                return true;
            cur = cur is Visual || cur is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(cur)
                : LogicalTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void CategoryHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_presetFilterMode != PresetFilterMode.All) return;
        if (sender is not FrameworkElement fe || fe.Tag is not PresetCategoryHeaderVm header) return;

        if (_collapsedCategories.Contains(header.CategoryName))
            _collapsedCategories.Remove(header.CategoryName);
        else
            _collapsedCategories.Add(header.CategoryName);

        RebuildPresetVisibleRows();
        e.Handled = true;
    }

    private void ToggleCategorySelection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not PresetCategoryHeaderVm header) return;
        bool targetState = !header.AllSelected;
        for (int i = 0; i < header.Items.Count; i++)
            header.Items[i].IsSelected = targetState;

        OnPresetSelectionMutated();
    }

    private void SelectMissing_Click(object sender, RoutedEventArgs e)
    {
        if (!_installedCheckSucceeded)
        {
            _main.ShowToast("Сначала дождитесь завершения проверки установленных программ.");
            return;
        }

        var scope = _presetFilterMode is PresetFilterMode.All or PresetFilterMode.SelectedOnly
            ? _presetRows
            : _presetRows.Where(r => string.Equals(r.Category, _selectedCategoryName, StringComparison.OrdinalIgnoreCase)).ToList();

        int picked = 0;
        foreach (var r in scope)
        {
            r.IsSelected = !r.Item.IsInstalled;
            if (r.IsSelected) picked++;
        }
        OnPresetSelectionMutated();
        if (picked == 0)
            _main.ShowToast("Все программы в выбранном списке уже установлены на этом ПК.");
    }

    private void ClearPresetSelection_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _presetRows.Count; i++)
            _presetRows[i].IsSelected = false;
        OnPresetSelectionMutated();
    }

    private void TopUpDefaults_Click(object sender, RoutedEventArgs e)
    {
        var (fullList, added) = _main.Services.Winget.TopUpWithDefaults(_presetRows.Select(r => r.Item).ToList());
        if (added == 0)
        {
            _main.ShowToast("Все стандартные программы из каталога Atlas уже есть в вашем наборе.");
            return;
        }

        _presetRows = fullList.Select(i =>
        {
            i.IsInstalled = _installedCheckSucceeded && _installedPackageIds.Contains(i.Id);
            return new PresetRowVm(i, GetPalette(i.Category));
        }).ToList();

        RebuildCategoryPills();
        RebuildPresetVisibleRows();
        UpdateInstallFooter();
        _main.ShowToast($"Добавлено недостающих программ из каталога: {added}.");
    }

    private void RemoveFromPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not PresetRowVm vm) return;
        _presetRows.Remove(vm);
        _main.Services.Winget.ScheduleSavePreset(_presetRows.Select(r => r.Item).ToList());
        RebuildCategoryPills();
        RebuildPresetVisibleRows();
        UpdateInstallFooter();
        _main.ShowToast($"Убрано из набора: {vm.Name}");
    }

    private async void CapturePc_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        CapturePcBtn.IsEnabled = false;
        InstallBusyText.Text = "Чтение установленных программ с этого ПК...";
        InstallBusyOverlay.Visibility = Visibility.Visible;
        try
        {
            var (added, error) = await _main.Services.Winget.CaptureCurrentPcPresetAsync();
            if (!string.IsNullOrEmpty(error))
            {
                _main.ShowToast(error);
            }
            else
            {
                _main.ShowToast(added.Count > 0
                    ? $"Набор обновлён: добавлено новых программ ({added.Count})."
                    : "Набор уже содержит все найденные программы этого ПК.");
                _showingCatalogSearch = false;
                ToggleCatalogView(false);
                await LoadPresetTabAsync();
            }
        }
        finally
        {
            InstallBusyOverlay.Visibility = Visibility.Collapsed;
            CapturePcBtn.IsEnabled = true;
        }
    }

    private void CatalogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (_showingCatalogSearch && string.IsNullOrWhiteSpace(CatalogSearchBox.Text))
        {
            ToggleCatalogView(false);
            return;
        }
        if (!_showingCatalogSearch)
            RebuildPresetVisibleRows();
    }

    private void CatalogSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = RunCatalogSearchAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && !string.IsNullOrEmpty(CatalogSearchBox.Text))
        {
            CatalogSearchBox.Text = "";
            if (_showingCatalogSearch) ToggleCatalogView(false);
            e.Handled = true;
        }
    }

    private void CatalogSearch_Click(object sender, RoutedEventArgs e) => _ = RunCatalogSearchAsync();

    private async Task RunCatalogSearchAsync()
    {
        var query = (CatalogSearchBox.Text ?? "").Trim();
        if (query.Length < 2)
        {
            _main.ShowToast("Введите минимум 2 символа для поиска в Winget.");
            return;
        }

        try { _wingetSearchCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _wingetSearchCts = cts;

        InstallBusyText.Text = $"Поиск «{query}» в онлайн-каталоге Winget...";
        InstallBusyOverlay.Visibility = Visibility.Visible;
        ToggleCatalogView(true);
        try
        {
            var (results, error) = await _main.Services.Winget.SearchCatalogAsync(query, cts.Token);
            if (!ReferenceEquals(_wingetSearchCts, cts) || !_showingCatalogSearch) return;

            CatalogResultsList.ItemsSource = results;
            InstallEmptyText.Text = results.Count == 0 ? (error ?? "В каталоге Winget ничего не найдено.") : "";
            InstallEmptyPanel.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrEmpty(error)) _main.ShowToast(error);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_wingetSearchCts, cts))
            {
                _wingetSearchCts = null;
                InstallBusyOverlay.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void BackToPreset_Click(object sender, RoutedEventArgs e)
    {
        CatalogSearchBox.Text = "";
        ToggleCatalogView(false);
    }

    private void ToggleCatalogView(bool showingCatalog)
    {
        if (!showingCatalog && _wingetSearchCts is not null)
        {
            try { _wingetSearchCts.Cancel(); } catch { }
            _wingetSearchCts = null;
            InstallBusyOverlay.Visibility = Visibility.Collapsed;
        }

        _showingCatalogSearch = showingCatalog;
        CategoryPillsPanel.Visibility = showingCatalog ? Visibility.Collapsed : Visibility.Visible;
        PresetList.Visibility = showingCatalog ? Visibility.Collapsed : Visibility.Visible;
        CatalogResultsList.Visibility = showingCatalog ? Visibility.Visible : Visibility.Collapsed;
        BackToPresetBtn.Visibility = showingCatalog ? Visibility.Visible : Visibility.Collapsed;
        if (!showingCatalog)
            RebuildPresetVisibleRows();
        UpdateInstallFooter();
    }

    private void AddCatalogToPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not WingetCatalogEntry entry) return;
        if (_presetRows.Any(r => string.Equals(r.Item.Id, entry.Id, StringComparison.OrdinalIgnoreCase)))
        {
            _main.ShowToast($"«{entry.Name}» уже есть в вашем наборе.");
            return;
        }

        var item = new AppPresetItem
        {
            Id = entry.Id,
            Name = entry.Name,
            Category = WingetService.CatAdded,
            Description = string.IsNullOrWhiteSpace(entry.Version) ? "Добавлено из поиска Winget" : $"Добавлено из Winget (версия {entry.Version})",
            Source = entry.Source.ToLowerInvariant(),
            IsSelected = true,
            IsInstalled = _installedCheckSucceeded && _installedPackageIds.Contains(entry.Id)
        };
        _presetRows.Insert(0, new PresetRowVm(item, GetPalette(item.Category)));
        _main.Services.Winget.ScheduleSavePreset(_presetRows.Select(r => r.Item).ToList());
        RebuildCategoryPills();
        _main.ShowToast($"Добавлено в набор: {entry.Name}");
        UpdateInstallFooter();
    }

    private void UpdateInstallFooter()
    {
        int selected = 0;
        int installed = 0;
        for (int i = 0; i < _presetRows.Count; i++)
        {
            if (_presetRows[i].IsSelected) selected++;
            if (_presetRows[i].Item.IsInstalled) installed++;
        }

        StartInstallBtn.IsEnabled = !_isInstalling && !_showingCatalogSearch && selected > 0;
        StartInstallBtn.Content = selected > 0 ? $"Установить ({selected})" : "Установить выбранные";

        if (!_isInstalling)
        {
            InstallFooterText.Text = _showingCatalogSearch
                ? "Добавляйте найденные программы кнопкой «+ В набор»"
                : $"В наборе: {_presetRows.Count} · установлено на ПК: {installed} · выбрано к установке: {selected}";
        }
    }

    private async void StartInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        var targets = _presetRows.Where(r => r.IsSelected).Select(r => r.Item).ToList();
        if (targets.Count == 0) return;

        var preview = string.Join("\n", targets.Select(t => $"• {t.Name} — {t.Id} ({t.Source})"));
        if (!ConfirmDialog.Ask(
                _main,
                "Установить выбранные программы?",
                $"Atlas по очереди скачает и тихо установит выбранные программы ({targets.Count}) через официальный установщик Windows (Winget):\n\n{preview}",
                "Начать установку"))
        {
            return;
        }

        try { _wingetInstallCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _wingetInstallCts = cts;
        _isInstalling = true;
        StopInstallBtn.Visibility = Visibility.Visible;
        StartInstallBtn.IsEnabled = false;
        CapturePcBtn.IsEnabled = false;
        TopUpDefaultsBtn.IsEnabled = false;
        InstallProgressBar.IsIndeterminate = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Maximum = targets.Count;
        InstallProgressBar.Value = 0;

        var progress = new Progress<WingetInstallProgress>(p =>
        {
            InstallFooterText.Text = $"({p.CurrentIndex}/{p.TotalCount}) {p.CurrentAppName} — {p.StateLabel}";
            InstallProgressBar.Value = p.Success || p.StateLabel.StartsWith("Ошибка") ? p.CurrentIndex : Math.Max(0, p.CurrentIndex - 0.5);
            RefreshCategoryHeadersAndPills();
        });

        try
        {
                var res = await _main.Services.Winget.InstallPackagesAsync(targets, progress, cts.Token);
            for (int i = 0; i < targets.Count; i++)
            {
                if (targets[i].IsInstalled)
                    _installedPackageIds.Add(targets[i].Id);
            }
            _main.ShowToast(res.Message);
            InstallFooterText.Text = res.Message;
        }
        finally
        {
            _isInstalling = false;
            _wingetInstallCts = null;
            StopInstallBtn.Visibility = Visibility.Collapsed;
            InstallProgressBar.Visibility = Visibility.Collapsed;
            CapturePcBtn.IsEnabled = true;
            TopUpDefaultsBtn.IsEnabled = true;
            RefreshCategoryHeadersAndPills();
            UpdateInstallFooter();
        }
    }

    private void StopInstall_Click(object sender, RoutedEventArgs e)
    {
        try { _wingetInstallCts?.Cancel(); } catch { }
    }

    // ======================== BATCH UNINSTALL & INSPECTOR CARD ========================

    private void BatchMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool on = BatchModeToggle.IsChecked == true;
        for (int i = 0; i < _allPrograms.Count; i++)
        {
            _allPrograms[i].ShowBatchCheck = on;
            if (!on) _allPrograms[i].IsBatchSelected = false;
        }
        BatchBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        UpdateBatchSummary();
    }

    private void BatchCheck_Click(object sender, RoutedEventArgs e) => UpdateBatchSummary();

    private void BatchClear_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _allPrograms.Count; i++)
            _allPrograms[i].IsBatchSelected = false;
        UpdateBatchSummary();
    }

    private void UpdateBatchSummary()
    {
        int count = _allPrograms.Count(r => r.IsBatchSelected);
        BatchSummaryText.Text = $"Выбрано для удаления: {count}";
        BatchUninstallBtn.IsEnabled = count > 0 && !_isUninstalling;
    }

    private async void BatchUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_isUninstalling) return;
        var targets = _allPrograms.Where(r => r.IsBatchSelected).Select(r => r.Program).ToList();
        if (targets.Count == 0) return;

        if (!ConfirmDialog.Ask(
                _main,
                "Удалить выбранные программы?",
                $"По очереди запустятся штатные мастера удаления для {targets.Count} программ. После завершения Atlas соберёт все их остатки в один список.",
                "Начать удаление"))
        {
            return;
        }

        _isUninstalling = true;
        BatchUninstallBtn.IsEnabled = false;
        var attempted = new List<InstalledProgram>();
        try
        {
            foreach (var target in targets)
            {
                _main.ShowToast($"Удаление ({attempted.Count + 1}/{targets.Count}): {target.Name}...");
                await _main.Services.Programs.RunStandardUninstallAsync(target);
                attempted.Add(target);
            }

            BatchModeToggle.IsChecked = false;
            await LoadProgramsAsync();

            var activeIds = new HashSet<string>(_allPrograms.Select(r => r.Program.Id), StringComparer.OrdinalIgnoreCase);
            var actuallyRemoved = attempted.Where(t => !activeIds.Contains(t.Id)).ToList();
            foreach (var rem in actuallyRemoved)
                _main.Services.RecentlyUninstalled.AddOrUpdate(rem);

            UpdateUninstalledTabLabel();

            if (actuallyRemoved.Count > 0)
            {
                var combinedCard = new InstalledProgram(
                    Id: $"batch:{Guid.NewGuid():N}",
                    Name: $"Пакетное удаление ({actuallyRemoved.Count})",
                    Publisher: string.Join(", ", actuallyRemoved.Select(r => r.Name)),
                    Version: "",
                    InstallDate: "",
                    EstimatedSizeBytes: 0,
                    InstallLocation: "",
                    UninstallCommand: "",
                    QuietUninstallCommand: "",
                    DisplayIconPath: "",
                    DisplayIconIndex: 0,
                    RegistryKeyPath: "",
                    IsMachineHive: false,
                    Architecture: "",
                    Source: ProgramSource.Dropped,
                    IsGhost: false,
                    IsPortableOrUnlisted: true
                );

                ShowProgramCard(combinedCard, isRecentlyUninstalled: true);
                int gen = _selectionGeneration;
                DismissUninstalledBtn.Visibility = Visibility.Collapsed;
                ActionButtonsPanel.Visibility = Visibility.Collapsed;

                var activeLocs = _allPrograms.Select(r => r.Program.InstallLocation).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
                LeftoversProgress.Visibility = Visibility.Visible;
                var found = await _main.Services.Programs.ScanCombinedLeftoversAsync(actuallyRemoved, activeLocs);
                if (gen == _selectionGeneration)
                    DisplayFoundLeftovers(found);
            }
            else
            {
                _main.ShowToast("Программы остались в списке — возможно, удаление было отменено.");
            }
        }
        finally
        {
            _isUninstalling = false;
            UpdateBatchSummary();
        }
    }

    private void ProgramList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionClear && ProgramList.SelectedItem is null)
            return;

        if (ProgramList.SelectedItem is ProgramRowVm vm)
        {
            ShowProgramCard(vm.Program, vm.IsRecentlyUninstalled);
            if (vm.IsRecentlyUninstalled)
                _ = ScanLeftoversInternalAsync(vm.Program);
        }
    }

    public async void HandleDroppedPath(string path)
    {
        if (_allPrograms.Count == 0)
            await LoadProgramsAsync();

        var resolved = _main.Services.Programs.ResolveDroppedPath(path, _allPrograms.Select(r => r.Program).ToList());
        if (resolved is null)
        {
            _main.ShowToast("Не удалось определить программу по перетащенному файлу.");
            return;
        }
        ShowProgramCard(resolved, isRecentlyUninstalled: false);
        _main.ShowToast($"Открыта карточка: {resolved.Name}");
    }

    private void ShowProgramCard(InstalledProgram p, bool isRecentlyUninstalled)
    {
        _selectionGeneration++;
        try { _leftoverCts?.Cancel(); } catch { }

        _selected = p;
        _selectedIsUninstalled = isRecentlyUninstalled;
        _isOrphanScanCard = false;
        _leftovers = [];
        LeftoversList.ItemsSource = null;
        LeftoversList.Visibility = Visibility.Collapsed;
        LeftoversEmpty.Visibility = Visibility.Visible;
        LeftoversEmpty.Text = "Нажмите «Остатки», чтобы проверить хвосты в папках и реестре.";
        LeftoversProgress.Visibility = Visibility.Collapsed;
        LeftoversHeader.Text = "Остатки";
        SelectAllLeftoversBtn.Visibility = Visibility.Collapsed;
        ClearLeftoversBtn.Visibility = Visibility.Collapsed;
        DeleteAllLeftoversBtn.Visibility = Visibility.Collapsed;
        UpdateLeftoverButtons();

        EmptyCardHint.Visibility = Visibility.Collapsed;
        CardPanel.Visibility = Visibility.Visible;
        ActionButtonsPanel.Visibility = Visibility.Visible;
        UninstalledBanner.Visibility = isRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;
        DismissUninstalledBtn.Visibility = isRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;

        CardName.Text = p.Name;
        CardPublisher.Text = isRecentlyUninstalled
            ? (string.IsNullOrWhiteSpace(p.Publisher) ? "Удалённая программа" : p.Publisher)
            : (string.IsNullOrWhiteSpace(p.Publisher) ? "—" : p.Publisher);

        var largeIcon = IconLoader.GetIcon(p.DisplayIconPath, p.DisplayIconIndex, large: true);
        CardIcon.Source = largeIcon;
        CardFallbackInitial.Text = largeIcon is null ? ProgramRowVm.ExtractMonogram(p.Name, maxChars: 2) : "";

        MetaCard.Visibility = isRecentlyUninstalled && string.IsNullOrWhiteSpace(p.InstallLocation)
            ? Visibility.Collapsed
            : Visibility.Visible;

        var matchingRow = _allPrograms.FirstOrDefault(r => r.Program.Id == p.Id);
        long effSize = matchingRow?.EffectiveSizeBytes ?? p.EstimatedSizeBytes;

        MetaVersion.Text = string.IsNullOrWhiteSpace(p.Version) ? "—" : p.Version;
        MetaSize.Text = effSize > 0 ? PortablePaths.FormatBytes(effSize) : "—";
        MetaSource.Text = isRecentlyUninstalled
            ? "Удалена (поиск остатков)"
            : p.Source switch
            {
                ProgramSource.Store => $"Microsoft Store ({p.Architecture})",
                ProgramSource.Dropped => "Внешний файл / поиск по имени",
                _ => p.IsGhost ? "Битая запись" : $"Обычная ({p.Architecture})"
            };
        MetaLocation.Text = string.IsNullOrWhiteSpace(p.InstallLocation) ? "—" : p.InstallLocation;

        UninstallBtn.Visibility = isRecentlyUninstalled ? Visibility.Collapsed : Visibility.Visible;
        UninstallBtn.IsEnabled = p.Source == ProgramSource.Store || !string.IsNullOrWhiteSpace(p.UninstallCommand);
        UninstallAllBtn.Visibility = isRecentlyUninstalled ? Visibility.Collapsed : Visibility.Visible;
        UninstallAllBtn.IsEnabled = UninstallBtn.IsEnabled;
        BackupBtn.Visibility = isRecentlyUninstalled ? Visibility.Collapsed : Visibility.Visible;
        RemoveGhostBtn.Visibility = !isRecentlyUninstalled && p.IsGhost ? Visibility.Visible : Visibility.Collapsed;
        ShowOnMapBtn.IsEnabled = !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation);
        OpenFolderBtn.IsEnabled = !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation);
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        await RunUninstallForProgram(_selected, removeAllLeftovers: false);
    }

    private async void UninstallAll_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        await RunUninstallForProgram(_selected, removeAllLeftovers: true);
    }

    private async Task RunUninstallForProgram(InstalledProgram target, bool removeAllLeftovers = false)
    {
        if (_isUninstalling) return;
        _isUninstalling = true;
        int startGen = _selectionGeneration;
        UninstallBtn.IsEnabled = false;
        UninstallAllBtn.IsEnabled = false;
        try
        {
            _main.ShowToast($"Удаление «{target.Name}»...");

            var res = await _main.Services.Programs.RunStandardUninstallAsync(target);
            _main.ShowToast(res.Message);

            await LoadProgramsAsync();

            bool stillInstalled = _allPrograms.Any(r =>
                string.Equals(r.Program.Id, target.Id, StringComparison.OrdinalIgnoreCase));

            if (!stillInstalled)
            {
                _main.Services.RecentlyUninstalled.AddOrUpdate(target);
                UpdateUninstalledTabLabel();
                if (_selectionGeneration == startGen)
                {
                    ShowProgramCard(target, isRecentlyUninstalled: true);
                    int scanGen = _selectionGeneration;
                    await ScanLeftoversInternalAsync(target);

                    if (removeAllLeftovers && _selectionGeneration == scanGen)
                    {
                        if (_leftovers.Count == 0)
                        {
                            _main.ShowToast($"«{target.Name}» удалена — остатков не найдено.");
                        }
                        else
                        {
                            await ConfirmAndDeleteAllLeftoversAsync(target.Name);
                        }
                    }
                }
            }
            else if (_selectionGeneration == startGen)
            {
                UninstallBtn.IsEnabled = true;
                UninstallAllBtn.IsEnabled = true;
                if (removeAllLeftovers)
                    _main.ShowToast($"«{target.Name}» всё ещё установлена — остатки не тронуты.");
            }
        }
        finally
        {
            _isUninstalling = false;
            UpdateBatchSummary();
        }
    }

    private void DismissUninstalled_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        _main.Services.RecentlyUninstalled.Remove(_selected.Id);
        UpdateUninstalledTabLabel();
        if (FilterUninstalled.IsChecked == true) ApplyFilter();
        CardPanel.Visibility = Visibility.Collapsed;
        EmptyCardHint.Visibility = Visibility.Visible;
        _selected = null;
        _selectedIsUninstalled = false;
    }

    private void ManualLeftoverBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RunManualLeftoverSearch();
            e.Handled = true;
        }
    }

    private void ManualLeftoverSearch_Click(object sender, RoutedEventArgs e) => RunManualLeftoverSearch();

    private void RunManualLeftoverSearch()
    {
        var query = (ManualLeftoverBox.Text ?? "").Trim();
        if (query.Length < 2)
        {
            _main.ShowToast("Введите минимум 2 символа названия программы.");
            return;
        }

        var adHoc = new InstalledProgram(
            Id: $"manual:{query.ToLowerInvariant()}",
            Name: query,
            Publisher: "",
            Version: "",
            InstallDate: "",
            EstimatedSizeBytes: 0,
            InstallLocation: "",
            UninstallCommand: "",
            QuietUninstallCommand: "",
            DisplayIconPath: "",
            DisplayIconIndex: 0,
            RegistryKeyPath: "",
            IsMachineHive: false,
            Architecture: "",
            Source: ProgramSource.Dropped,
            IsGhost: false,
            IsPortableOrUnlisted: true
        );

        ShowProgramCard(adHoc, isRecentlyUninstalled: true);
        DismissUninstalledBtn.Visibility = Visibility.Collapsed;
        _ = ScanLeftoversInternalAsync(adHoc);
    }

    private async void FindOrphans_Click(object sender, RoutedEventArgs e)
    {
        if (_allPrograms.Count == 0)
            await LoadProgramsAsync();

        var orphanCard = new InstalledProgram(
            Id: "orphans:auto",
            Name: "Забытые папки",
            Publisher: "Папки без установленных программ в AppData / ProgramData",
            Version: "",
            InstallDate: "",
            EstimatedSizeBytes: 0,
            InstallLocation: "",
            UninstallCommand: "",
            QuietUninstallCommand: "",
            DisplayIconPath: "",
            DisplayIconIndex: 0,
            RegistryKeyPath: "",
            IsMachineHive: false,
            Architecture: "",
            Source: ProgramSource.Dropped,
            IsGhost: false,
            IsPortableOrUnlisted: true
        );

        ShowProgramCard(orphanCard, isRecentlyUninstalled: true);
        _isOrphanScanCard = true;
        int gen = _selectionGeneration;
        UninstalledBanner.Visibility = Visibility.Collapsed;
        ActionButtonsPanel.Visibility = Visibility.Collapsed;
        LeftoversProgress.Visibility = Visibility.Visible;
        LeftoversEmpty.Visibility = Visibility.Visible;
        LeftoversEmpty.Text = "Сравнение папок данных со списком установленных программ...";
        FindOrphansBtn.IsEnabled = false;

        try
        {
            var orphans = await _main.Services.Programs.ScanOrphanedAppFoldersAsync(_allPrograms.Select(r => r.Program).ToList());
            if (gen != _selectionGeneration) return;

            var mapped = orphans.Select(o => new LeftoverItem
            {
                Path = o.Path,
                DisplayName = o.Name,
                KindLabel = o.LocationLabel,
                Reason = o.Reason,
                SizeBytes = o.SizeBytes,
                IsDirectory = true,
                Confidence = LeftoverConfidence.Medium
            }).ToList();

            DisplayFoundLeftovers(mapped, emptyMessage: "Подозрительных забытых папок не обнаружено.");
        }
        finally
        {
            FindOrphansBtn.IsEnabled = true;
        }
    }

    private void RemoveGhost_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || !_selected.IsGhost) return;
        if (_selected.IsMachineHive && !Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Запись «{_selected.Name}» находится в системном разделе реестра.");
            return;
        }

        if (!ConfirmDialog.Ask(
                _main,
                "Удалить битую запись?",
                $"Запись «{_selected.Name}» ссылается на несуществующую папку. Удалить её из списка программ?",
                "Удалить запись",
                isDanger: true))
        {
            return;
        }

        var res = _main.Services.Programs.RemoveGhostRegistryEntry(_selected);
        _main.ShowToast(res.Message);
        if (res.Success)
        {
            _allPrograms.RemoveAll(r => r.Program.Id == _selected.Id);
            ApplyFilter();
            CardPanel.Visibility = Visibility.Collapsed;
            EmptyCardHint.Visibility = Visibility.Visible;
        }
    }

    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        await RunBackupForProgram(_selected);
    }

    private async Task RunBackupForProgram(InstalledProgram target)
    {
        BackupBtn.IsEnabled = false;
        var candidates = await _main.Services.Programs.FindSettingsBackupCandidatesAsync(target);
        if (candidates.Count == 0)
        {
            _main.ShowToast("Папки настроек в AppData не найдены.");
            BackupBtn.IsEnabled = true;
            return;
        }

        var res = await _main.Services.Backups.CreateBackupAsync(target.Name, candidates);
        _main.ShowToast(res.Message);
        BackupBtn.IsEnabled = true;
    }

    private async void ScanLeftovers_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        await ScanLeftoversInternalAsync(_selected);
    }

    private async Task ScanLeftoversInternalAsync(InstalledProgram target)
    {
        int gen = _selectionGeneration;
        try { _leftoverCts?.Cancel(); } catch { }
        _leftoverCts = new CancellationTokenSource();

        LeftoversProgress.Visibility = Visibility.Visible;
        LeftoversEmpty.Visibility = Visibility.Visible;
        LeftoversEmpty.Text = "Поиск остатков...";
        LeftoversList.Visibility = Visibility.Collapsed;
        SelectAllLeftoversBtn.Visibility = Visibility.Collapsed;
        ClearLeftoversBtn.Visibility = Visibility.Collapsed;

        try
        {
            var activeLocations = _allPrograms
                .Where(r => !string.Equals(r.Program.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                .Select(r => r.Program.InstallLocation)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            var found = target.Source == ProgramSource.Dropped && string.IsNullOrWhiteSpace(target.InstallLocation)
                ? await _main.Services.Programs.ScanLeftoversByQueryAsync(target.Name, null, _leftoverCts.Token, activeLocations)
                : await _main.Services.Programs.ScanLeftoversAsync(target, _leftoverCts.Token, activeLocations);

            if (gen != _selectionGeneration) return;
            DisplayFoundLeftovers(found);
        }
        catch (OperationCanceledException) { }
    }

    private void DisplayFoundLeftovers(List<LeftoverItem> found, string emptyMessage = "Остатков не найдено.")
    {
        _leftovers = found;
        LeftoversProgress.Visibility = Visibility.Collapsed;
        if (found.Count == 0)
        {
            LeftoversEmpty.Visibility = Visibility.Visible;
            LeftoversEmpty.Text = emptyMessage;
            LeftoversList.Visibility = Visibility.Collapsed;
            LeftoversHeader.Text = "Остатки (0)";
            SelectAllLeftoversBtn.Visibility = Visibility.Collapsed;
            ClearLeftoversBtn.Visibility = Visibility.Collapsed;
            DeleteAllLeftoversBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            LeftoversEmpty.Visibility = Visibility.Collapsed;
            LeftoversList.ItemsSource = found;
            LeftoversList.Visibility = Visibility.Visible;
            SelectAllLeftoversBtn.Visibility = Visibility.Visible;
            ClearLeftoversBtn.Visibility = Visibility.Visible;
            DeleteAllLeftoversBtn.Visibility = _selectedIsUninstalled && !_isOrphanScanCard ? Visibility.Visible : Visibility.Collapsed;
            var total = found.Where(f => !f.IsRegistryKey).Sum(f => f.SizeBytes);
            LeftoversHeader.Text = $"Найдено: {found.Count} ({PortablePaths.FormatBytes(total)})";
        }
        UpdateLeftoverButtons();
    }

    private void SelectAllLeftovers_Click(object sender, RoutedEventArgs e)
    {
        int selectedHigh = 0;
        for (int i = 0; i < _leftovers.Count; i++)
        {
            if (_leftovers[i].Confidence == LeftoverConfidence.High)
            {
                _leftovers[i].IsSelected = true;
                selectedHigh++;
            }
            else
            {
                _leftovers[i].IsSelected = false;
            }
        }
        UpdateLeftoverButtons();
        if (selectedHigh == 0 && _leftovers.Count > 0)
            _main.ShowToast("В этом списке только вероятные совпадения — отметьте нужные папки вручную.");
    }

    private void ClearLeftovers_Click(object sender, RoutedEventArgs e)
    {
        for (int i = 0; i < _leftovers.Count; i++)
            _leftovers[i].IsSelected = false;
        UpdateLeftoverButtons();
    }

    private void LeftoverCheck_Click(object sender, RoutedEventArgs e) => UpdateLeftoverButtons();

    private void UpdateLeftoverButtons()
    {
        var selected = _leftovers.Where(l => l.IsSelected).ToList();
        var size = selected.Where(s => !s.IsRegistryKey).Sum(s => s.SizeBytes);
        LeftoverSelectionInfo.Text = selected.Count > 0
            ? $"Выбрано: {selected.Count} ({PortablePaths.FormatBytes(size)})"
            : "Выбрано: 0";
        LeftoverQuarantineBtn.IsEnabled = selected.Count > 0 && selected.All(s => !s.IsRegistryKey);
        LeftoverDeleteBtn.IsEnabled = selected.Count > 0;
    }

    private async void LeftoverQuarantine_Click(object sender, RoutedEventArgs e)
    {
        await ProcessSelectedLeftoversAsync(permanent: false);
    }

    private async void LeftoverDelete_Click(object sender, RoutedEventArgs e)
    {
        var selected = _leftovers.Where(l => l.IsSelected).ToList();
        if (selected.Any(s => s.IsMachineRegistry) && !Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Среди выбранных остатков есть системные разделы реестра.");
            return;
        }

        if (!ConfirmDialog.Ask(
                _main,
                "Удалить выбранные остатки?",
                $"Будет удалено навсегда: {selected.Count} элементов.",
                "Удалить навсегда",
                isDanger: true))
        {
            return;
        }
        await ProcessSelectedLeftoversAsync(permanent: true);
    }

    private async void DeleteAllLeftovers_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || _leftovers.Count == 0 || !_selectedIsUninstalled || _isOrphanScanCard) return;
        await ConfirmAndDeleteAllLeftoversAsync(_selected.Name);
    }

    private async Task ConfirmAndDeleteAllLeftoversAsync(string programName)
    {
        if (_leftovers.Count == 0 || !_selectedIsUninstalled || _isOrphanScanCard) return;

        var snapshot = _leftovers.ToList();
        int gen = _selectionGeneration;

        if (snapshot.Any(s => s.IsMachineRegistry) && !Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Среди остатков есть системные разделы реестра.");
            return;
        }

        long totalSize = snapshot.Where(l => !l.IsRegistryKey).Sum(l => l.SizeBytes);
        var fullList = string.Join("\n", snapshot.Select(l => $"• {l.DisplayName} ({l.SizeFormatted}) — {l.Path}"));

        if (!ConfirmDialog.Ask(
                _main,
                $"Удалить все остатки «{programName}»?",
                $"Будут удалены навсегда все элементы ниже (включая не отмеченные галочкой): {snapshot.Count} ({PortablePaths.FormatBytes(totalSize)}).\n\n{fullList}",
                "Удалить всё",
                isDanger: true))
        {
            return;
        }

        if (gen != _selectionGeneration)
        {
            _main.ShowToast("Список изменился — подтвердите удаление заново.");
            return;
        }

        await ProcessLeftoverBatchAsync(snapshot, permanent: true);
    }

    private async Task ProcessSelectedLeftoversAsync(bool permanent)
    {
        var selected = _leftovers.Where(l => l.IsSelected).ToList();
        await ProcessLeftoverBatchAsync(selected, permanent);
    }

    private async Task ProcessLeftoverBatchAsync(List<LeftoverItem> batch, bool permanent)
    {
        int ok = 0, fail = 0;
        foreach (var item in batch)
        {
            var res = await _main.Services.Programs.RemoveLeftoverAsync(item, permanent);
            if (!res.Success && !item.IsRegistryKey && await _main.TryUnlockPathAsync(item.Path))
            {
                res = await _main.Services.Programs.RemoveLeftoverAsync(item, permanent);
            }

            if (res.Success)
            {
                ok++;
                _leftovers.Remove(item);
            }
            else
            {
                fail++;
            }
        }

        LeftoversList.ItemsSource = _leftovers.ToList();
        UpdateLeftoverButtons();
        _main.RefreshQuarantineBadge();

        if (_leftovers.Count == 0)
        {
            LeftoversList.Visibility = Visibility.Collapsed;
            LeftoversEmpty.Visibility = Visibility.Visible;
            LeftoversEmpty.Text = "Все остатки убраны.";
            LeftoversHeader.Text = "Остатки (0)";
            SelectAllLeftoversBtn.Visibility = Visibility.Collapsed;
            ClearLeftoversBtn.Visibility = Visibility.Collapsed;
            DeleteAllLeftoversBtn.Visibility = Visibility.Collapsed;
            if (_selectedIsUninstalled && _selected is not null)
            {
                _main.Services.RecentlyUninstalled.Remove(_selected.Id);
                UpdateUninstalledTabLabel();
                if (FilterUninstalled.IsChecked == true) ApplyFilter();
            }
        }

        _main.ShowToast($"Готово: обработано {ok}" + (fail > 0 ? $", ошибок: {fail}" : "."));
    }

    private void ShowOnMap_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not null && Directory.Exists(_selected.InstallLocation))
            _main.OpenSpaceMapAt(_selected.InstallLocation);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is not null && Directory.Exists(_selected.InstallLocation))
            Win32Interop.RevealInExplorer(_selected.InstallLocation);
    }

    // Context menu handlers
    private void MenuOpenProgramFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm && !string.IsNullOrWhiteSpace(vm.Program.InstallLocation))
            Win32Interop.RevealInExplorer(vm.Program.InstallLocation);
    }

    private void MenuShowOnMap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm && Directory.Exists(vm.Program.InstallLocation))
            _main.OpenSpaceMapAt(vm.Program.InstallLocation);
    }

    private void MenuScanLeftovers_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm)
        {
            ShowProgramCard(vm.Program, vm.IsRecentlyUninstalled);
            _ = ScanLeftoversInternalAsync(vm.Program);
        }
    }

    private async void MenuBackup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm)
            await RunBackupForProgram(vm.Program);
    }

    private void MenuCopyProgramPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm && !string.IsNullOrWhiteSpace(vm.Program.InstallLocation))
        {
            Clipboard.SetText(vm.Program.InstallLocation);
            _main.ShowToast("Путь скопирован.");
        }
    }

    private async void MenuUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_isUninstalling) return;
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm && !vm.IsRecentlyUninstalled)
        {
            ShowProgramCard(vm.Program, false);
            await RunUninstallForProgram(vm.Program, removeAllLeftovers: false);
        }
    }

    private async void MenuUninstallAll_Click(object sender, RoutedEventArgs e)
    {
        if (_isUninstalling) return;
        if (sender is MenuItem mi && mi.Tag is ProgramRowVm vm && !vm.IsRecentlyUninstalled)
        {
            ShowProgramCard(vm.Program, false);
            await RunUninstallForProgram(vm.Program, removeAllLeftovers: true);
        }
    }

    private void MenuOpenLeftoverPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path && (File.Exists(path) || Directory.Exists(path)))
            Win32Interop.RevealInExplorer(path);
    }

    private void MenuCopyLeftoverPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
        {
            Clipboard.SetText(path);
            _main.ShowToast("Путь скопирован.");
        }
    }

    public void CancelRunning()
    {
        try { _loadCts?.Cancel(); } catch { }
        try { _sizeCts?.Cancel(); } catch { }
        try { _leftoverCts?.Cancel(); } catch { }
        try { _wingetCheckCts?.Cancel(); } catch { }
        try { _wingetSearchCts?.Cancel(); } catch { }
        try { _wingetInstallCts?.Cancel(); } catch { }
    }
}
