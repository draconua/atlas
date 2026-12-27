using Atlas.App.Helpers;
using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Views;

public sealed class ProgramRowVm
{
    public InstalledProgram Program { get; }
    public bool IsRecentlyUninstalled { get; }
    public bool ShowBatchCheck { get; set; }
    public bool IsBatchSelected { get; set; }
    public long ComputedSizeBytes { get; set; }
    public ImageSource? Icon { get; set; }
    public string Name => Program.Name;
    public long EffectiveSizeBytes => Program.EstimatedSizeBytes > 0 ? Program.EstimatedSizeBytes : ComputedSizeBytes;
    public string Subtitle => IsRecentlyUninstalled
        ? (string.IsNullOrWhiteSpace(Program.InstallDate) ? "Удалена — проверьте остатки" : $"Удалена {Program.InstallDate}")
        : (string.IsNullOrWhiteSpace(Program.Publisher) ? Program.Version : $"{Program.Publisher}  {Program.Version}".Trim());
    public string SizeText => EffectiveSizeBytes > 0 ? PortablePaths.FormatBytes(EffectiveSizeBytes) : "";
    public Visibility BatchCheckVisibility => ShowBatchCheck && !IsRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StoreBadgeVisibility => !IsRecentlyUninstalled && Program.Source == ProgramSource.Store ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GhostBadgeVisibility => !IsRecentlyUninstalled && Program.IsGhost ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstalledBadgeVisibility => IsRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;

    public ProgramRowVm(InstalledProgram program, bool isRecentlyUninstalled = false)
    {
        Program = program;
        IsRecentlyUninstalled = isRecentlyUninstalled;
    }
}

public sealed class PresetRowVm
{
    public AppPresetItem Item { get; }
    public string Name => Item.Name;
    public string Category => Item.Category;
    public string IdLine => $"{Item.Id} · {Item.Source}";
    public bool IsSelected
    {
        get => Item.IsSelected;
        set => Item.IsSelected = value;
    }
    public string StatusText => Item.StatusText;
    public Visibility InstalledBadgeVisibility => Item.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusVisibility => !string.IsNullOrWhiteSpace(Item.StatusText) ? Visibility.Visible : Visibility.Collapsed;

    public PresetRowVm(AppPresetItem item) => Item = item;
}

public partial class ProgramsView : UserControl
{
    private readonly MainWindow _main;
    private List<ProgramRowVm> _allPrograms = [];
    private List<PresetRowVm> _presetRows = [];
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

            // Background real icons
            _ = Task.Run(() =>
            {
                foreach (var r in rows)
                {
                    if (ct.IsCancellationRequested) break;
                    r.Icon = IconLoader.GetIcon(r.Program.DisplayIconPath, r.Program.DisplayIconIndex, large: false);
                }
                Dispatcher.BeginInvoke(() => ProgramList.Items.Refresh());
            }, ct);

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

            // Quietly compute real folder sizes for programs missing EstimatedSize
            StartBackgroundSizeCalculation(rows);
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            RefreshBtn.IsEnabled = true;
        }
    }

    private void StartBackgroundSizeCalculation(List<ProgramRowVm> rows)
    {
        _sizeCts = new CancellationTokenSource();
        var ct = _sizeCts.Token;

        _ = Task.Run(async () =>
        {
            int updated = 0;
            foreach (var r in rows)
            {
                if (ct.IsCancellationRequested) break;
                if (r.Program.EstimatedSizeBytes > 0) continue;
                if (string.IsNullOrWhiteSpace(r.Program.InstallLocation)) continue;

                long size = await _main.Services.Programs.CalculateSafeProgramSizeAsync(r.Program.InstallLocation, ct);
                if (size > 0)
                {
                    r.ComputedSizeBytes = size;
                    updated++;
                    bool isSelectedNow = _selected is not null && _selected.Id == r.Program.Id;
                    if (isSelectedNow || updated % 6 == 0)
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (isSelectedNow && _selected is not null && _selected.Id == r.Program.Id)
                                MetaSize.Text = PortablePaths.FormatBytes(size);
                            if (updated % 6 == 0)
                                ProgramList.Items.Refresh();
                        });
                    }
                }
            }
            if (!ct.IsCancellationRequested && updated > 0)
            {
                _ = Dispatcher.BeginInvoke(() => ProgramList.Items.Refresh());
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
            SubtitleText.Text = "Пакетная установка программ через Winget (набор хранится в data/)";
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
            ListEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            if (_allPrograms.Count == 0)
            {
                ProgramList.ItemsSource = null;
                ListEmptyText.Visibility = Visibility.Collapsed;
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
            ListEmptyText.Text = "Ничего не найдено.";
            ListEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private async Task LoadPresetTabAsync()
    {
        var items = _main.Services.Winget.LoadPreset();
        _presetRows = items.Select(i => new PresetRowVm(i)).ToList();
        PresetList.ItemsSource = _presetRows;
        _presetLoaded = true;
        _installedCheckSucceeded = false;
        SelectMissingBtn.IsEnabled = false;
        UpdateInstallFooter();

        try { _wingetCheckCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _wingetCheckCts = cts;

        // Keep preset list readable and interactive while checking installed status in background
        InstallFooterText.Text = $"В наборе: {_presetRows.Count} · проверка установленных программ...";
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
                SelectMissingBtn.IsEnabled = true;
                foreach (var r in _presetRows)
                    r.Item.IsInstalled = installed.Contains(r.Item.Id);
                PresetList.Items.Refresh();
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

    private void PresetCheck_Click(object sender, RoutedEventArgs e)
    {
        _main.Services.Winget.SavePreset(_presetRows.Select(r => r.Item).ToList());
        UpdateInstallFooter();
    }

    private void SelectMissing_Click(object sender, RoutedEventArgs e)
    {
        if (!_installedCheckSucceeded)
        {
            _main.ShowToast("Сначала дождитесь успешной проверки установленных программ.");
            return;
        }
        int picked = 0;
        foreach (var r in _presetRows)
        {
            r.Item.IsSelected = !r.Item.IsInstalled;
            if (r.Item.IsSelected) picked++;
        }
        _main.Services.Winget.SavePreset(_presetRows.Select(r => r.Item).ToList());
        PresetList.Items.Refresh();
        UpdateInstallFooter();
        if (picked == 0)
            _main.ShowToast("Все программы из набора уже установлены на этом ПК.");
    }

    private void ClearPresetSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _presetRows) r.Item.IsSelected = false;
        _main.Services.Winget.SavePreset(_presetRows.Select(r => r.Item).ToList());
        PresetList.Items.Refresh();
        UpdateInstallFooter();
    }

    private void RemoveFromPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not PresetRowVm vm) return;
        _presetRows.Remove(vm);
        _main.Services.Winget.SavePreset(_presetRows.Select(r => r.Item).ToList());
        PresetList.ItemsSource = null;
        PresetList.ItemsSource = _presetRows;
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

    private void CatalogSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = RunCatalogSearchAsync();
            e.Handled = true;
        }
    }

    private void CatalogSearch_Click(object sender, RoutedEventArgs e) => _ = RunCatalogSearchAsync();

    private async Task RunCatalogSearchAsync()
    {
        var query = (CatalogSearchBox.Text ?? "").Trim();
        if (query.Length < 2)
        {
            _main.ShowToast("Введите минимум 2 символа для поиска.");
            return;
        }

        try { _wingetSearchCts?.Cancel(); } catch { }
        var cts = new CancellationTokenSource();
        _wingetSearchCts = cts;

        InstallBusyText.Text = $"Поиск «{query}» в каталоге Winget...";
        InstallBusyOverlay.Visibility = Visibility.Visible;
        ToggleCatalogView(true);
        try
        {
            var (results, error) = await _main.Services.Winget.SearchCatalogAsync(query, cts.Token);
            if (!ReferenceEquals(_wingetSearchCts, cts)) return;

            CatalogResultsList.ItemsSource = results;
            InstallEmptyText.Text = results.Count == 0 ? (error ?? "В каталоге Winget ничего не найдено.") : "";
            InstallEmptyText.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
        ToggleCatalogView(false);
        InstallEmptyText.Visibility = Visibility.Collapsed;
    }

    private void ToggleCatalogView(bool showingCatalog)
    {
        _showingCatalogSearch = showingCatalog;
        PresetList.Visibility = showingCatalog ? Visibility.Collapsed : Visibility.Visible;
        CatalogResultsList.Visibility = showingCatalog ? Visibility.Visible : Visibility.Collapsed;
        BackToPresetBtn.Visibility = showingCatalog ? Visibility.Visible : Visibility.Collapsed;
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
            Category = "Добавленные",
            Source = entry.Source.ToLowerInvariant(),
            IsSelected = true
        };
        _presetRows.Insert(0, new PresetRowVm(item));
        _main.Services.Winget.SavePreset(_presetRows.Select(r => r.Item).ToList());
        PresetList.ItemsSource = null;
        PresetList.ItemsSource = _presetRows;
        _main.ShowToast($"Добавлено в набор: {entry.Name}");
        UpdateInstallFooter();
    }

    private void UpdateInstallFooter()
    {
        int selected = _presetRows.Count(r => r.Item.IsSelected);
        int installed = _presetRows.Count(r => r.Item.IsInstalled);
        StartInstallBtn.IsEnabled = !_isInstalling && !_showingCatalogSearch && selected > 0;
        StartInstallBtn.Content = selected > 0 ? $"Установить ({selected})" : "Установить выбранные";

        if (!_isInstalling)
        {
            InstallFooterText.Text = _showingCatalogSearch
                ? "Добавляйте найденные программы кнопкой «+ В набор»"
                : $"В наборе: {_presetRows.Count} · уже установлено: {installed} · выбрано: {selected}";
        }
    }

    private async void StartInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        var targets = _presetRows.Where(r => r.Item.IsSelected).Select(r => r.Item).ToList();
        if (targets.Count == 0) return;

        var preview = string.Join("\n", targets.Select(t => $"• {t.Name} ({t.Id})"));
        if (!ConfirmDialog.Ask(
                _main,
                "Установить выбранные программы?",
                $"Atlas по очереди скачает и установит {targets.Count} программ через официальный установщик Windows (Winget):\n\n{preview}",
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
        InstallProgressBar.IsIndeterminate = false;
        InstallProgressBar.Visibility = Visibility.Visible;
        InstallProgressBar.Maximum = targets.Count;
        InstallProgressBar.Value = 0;

        var progress = new Progress<WingetInstallProgress>(p =>
        {
            InstallFooterText.Text = $"({p.CurrentIndex}/{p.TotalCount}) {p.CurrentAppName} — {p.StateLabel}";
            InstallProgressBar.Value = p.Success || p.StateLabel.StartsWith("Ошибка") ? p.CurrentIndex : Math.Max(0, p.CurrentIndex - 0.5);
            PresetList.Items.Refresh();
        });

        try
        {
            var res = await _main.Services.Winget.InstallPackagesAsync(targets, progress, cts.Token);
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
            PresetList.Items.Refresh();
            UpdateInstallFooter();
        }
    }

    private void StopInstall_Click(object sender, RoutedEventArgs e)
    {
        try { _wingetInstallCts?.Cancel(); } catch { }
    }

    private void BatchMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool on = BatchModeToggle.IsChecked == true;
        foreach (var r in _allPrograms)
        {
            r.ShowBatchCheck = on;
            if (!on) r.IsBatchSelected = false;
        }
        BatchBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        ProgramList.Items.Refresh();
        UpdateBatchSummary();
    }

    private void BatchCheck_Click(object sender, RoutedEventArgs e) => UpdateBatchSummary();

    private void BatchClear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var r in _allPrograms) r.IsBatchSelected = false;
        ProgramList.Items.Refresh();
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
        LeftoversEmpty.Text = "Нажмите «Найти остатки».";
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
        CardIcon.Source = IconLoader.GetIcon(p.DisplayIconPath, p.DisplayIconIndex, large: true);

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
        // Only auto-select high-confidence matches; probable/orphaned folders require deliberate manual ticking
        int selectedHigh = 0;
        foreach (var l in _leftovers)
        {
            if (l.Confidence == LeftoverConfidence.High)
            {
                l.IsSelected = true;
                selectedHigh++;
            }
            else
            {
                l.IsSelected = false;
            }
        }
        LeftoversList.Items.Refresh();
        UpdateLeftoverButtons();
        if (selectedHigh == 0 && _leftovers.Count > 0)
            _main.ShowToast("В этом списке только вероятные совпадения — отметьте нужные папки вручную.");
    }

    private void ClearLeftovers_Click(object sender, RoutedEventArgs e)
    {
        foreach (var l in _leftovers) l.IsSelected = false;
        LeftoversList.Items.Refresh();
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

        // Snapshot list & card generation BEFORE opening confirmation dialog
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

        LeftoversList.ItemsSource = null;
        LeftoversList.ItemsSource = _leftovers;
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
