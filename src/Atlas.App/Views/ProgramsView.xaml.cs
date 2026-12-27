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
    public ImageSource? Icon { get; set; }
    public string Name => Program.Name;
    public string Subtitle => IsRecentlyUninstalled
        ? (string.IsNullOrWhiteSpace(Program.InstallDate) ? "Удалена — проверьте остатки" : $"Удалена {Program.InstallDate}")
        : (string.IsNullOrWhiteSpace(Program.Publisher) ? Program.Version : $"{Program.Publisher}  {Program.Version}".Trim());
    public string SizeText => Program.EstimatedSizeBytes > 0 ? PortablePaths.FormatBytes(Program.EstimatedSizeBytes) : "";
    public Visibility StoreBadgeVisibility => !IsRecentlyUninstalled && Program.Source == ProgramSource.Store ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GhostBadgeVisibility => !IsRecentlyUninstalled && Program.IsGhost ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstalledBadgeVisibility => IsRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;

    public ProgramRowVm(InstalledProgram program, bool isRecentlyUninstalled = false)
    {
        Program = program;
        IsRecentlyUninstalled = isRecentlyUninstalled;
    }
}

public partial class ProgramsView : UserControl
{
    private readonly MainWindow _main;
    private List<ProgramRowVm> _allPrograms = [];
    private InstalledProgram? _selected;
    private bool _selectedIsUninstalled;
    private List<LeftoverItem> _leftovers = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _leftoverCts;
    private int _selectionGeneration;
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
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        LoadingOverlay.Visibility = Visibility.Visible;
        RefreshBtn.IsEnabled = false;
        SubtitleText.Text = "Сканирование...";

        try
        {
            var programs = await _main.Services.Programs.LoadProgramsAsync(ct);
            var rows = programs.Select(p => new ProgramRowVm(p)).ToList();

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
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            RefreshBtn.IsEnabled = true;
        }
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
        bool isUninstalledTab = FilterUninstalled.IsChecked == true;
        ManualLeftoverBar.Visibility = isUninstalledTab ? Visibility.Visible : Visibility.Collapsed;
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

            ListEmptyText.Text = "Введите название уже удалённой программы выше, чтобы найти её остатки.";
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
                1 => filtered.OrderByDescending(p => p.Program.EstimatedSizeBytes).ThenBy(p => p.Name),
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

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadProgramsAsync();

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
        _leftovers = [];
        LeftoversList.ItemsSource = null;
        LeftoversList.Visibility = Visibility.Collapsed;
        LeftoversEmpty.Visibility = Visibility.Visible;
        LeftoversEmpty.Text = "Нажмите «Найти остатки».";
        LeftoversProgress.Visibility = Visibility.Collapsed;
        LeftoversHeader.Text = "Остатки";
        SelectAllLeftoversBtn.Visibility = Visibility.Collapsed;
        ClearLeftoversBtn.Visibility = Visibility.Collapsed;
        UpdateLeftoverButtons();

        EmptyCardHint.Visibility = Visibility.Collapsed;
        CardPanel.Visibility = Visibility.Visible;
        UninstalledBanner.Visibility = isRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;
        DismissUninstalledBtn.Visibility = isRecentlyUninstalled ? Visibility.Visible : Visibility.Collapsed;

        CardName.Text = p.Name;
        CardPublisher.Text = isRecentlyUninstalled
            ? "Удалённая программа"
            : (string.IsNullOrWhiteSpace(p.Publisher) ? "—" : p.Publisher);
        CardIcon.Source = IconLoader.GetIcon(p.DisplayIconPath, p.DisplayIconIndex, large: true);

        MetaCard.Visibility = isRecentlyUninstalled && string.IsNullOrWhiteSpace(p.InstallLocation)
            ? Visibility.Collapsed
            : Visibility.Visible;

        MetaVersion.Text = string.IsNullOrWhiteSpace(p.Version) ? "—" : p.Version;
        MetaSize.Text = p.EstimatedSizeBytes > 0 ? PortablePaths.FormatBytes(p.EstimatedSizeBytes) : "—";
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
        BackupBtn.Visibility = isRecentlyUninstalled ? Visibility.Collapsed : Visibility.Visible;
        RemoveGhostBtn.Visibility = !isRecentlyUninstalled && p.IsGhost ? Visibility.Visible : Visibility.Collapsed;
        ShowOnMapBtn.IsEnabled = !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation);
        OpenFolderBtn.IsEnabled = !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation);
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var target = _selected;
        int startGen = _selectionGeneration;

        UninstallBtn.IsEnabled = false;
        _main.ShowToast($"Удаление «{target.Name}»...");

        var res = await _main.Services.Programs.RunStandardUninstallAsync(target);
        _main.ShowToast(res.Message);

        // Refresh installed list on the left WITHOUT wiping the active card on the right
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
                await ScanLeftoversInternalAsync(target);
            }
        }
        else if (_selectionGeneration == startGen)
        {
            UninstallBtn.IsEnabled = true;
        }
    }

    private void DismissUninstalled_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        _main.Services.RecentlyUninstalled.Remove(_selected.Id);
        UpdateUninstalledTabLabel();
        if (FilterUninstalled.IsChecked == true)
            ApplyFilter();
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
        BackupBtn.IsEnabled = false;
        var candidates = await _main.Services.Programs.FindSettingsBackupCandidatesAsync(_selected);
        if (candidates.Count == 0)
        {
            _main.ShowToast("Папки настроек в AppData не найдены.");
            BackupBtn.IsEnabled = true;
            return;
        }

        var res = await _main.Services.Backups.CreateBackupAsync(_selected.Name, candidates);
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

            _leftovers = found;
            LeftoversProgress.Visibility = Visibility.Collapsed;
            if (found.Count == 0)
            {
                LeftoversEmpty.Text = "Остатков не найдено.";
                LeftoversHeader.Text = "Остатки (0)";
            }
            else
            {
                LeftoversEmpty.Visibility = Visibility.Collapsed;
                LeftoversList.ItemsSource = found;
                LeftoversList.Visibility = Visibility.Visible;
                SelectAllLeftoversBtn.Visibility = Visibility.Visible;
                ClearLeftoversBtn.Visibility = Visibility.Visible;
                var total = found.Where(f => !f.IsRegistryKey).Sum(f => f.SizeBytes);
                LeftoversHeader.Text = $"Найдено: {found.Count} ({PortablePaths.FormatBytes(total)})";
            }
            UpdateLeftoverButtons();
        }
        catch (OperationCanceledException) { }
    }

    private void SelectAllLeftovers_Click(object sender, RoutedEventArgs e)
    {
        // Only auto-select high-confidence matches; probable matches require explicit user click
        bool anyHigh = _leftovers.Any(l => l.Confidence == LeftoverConfidence.High);
        foreach (var l in _leftovers)
            l.IsSelected = !anyHigh || l.Confidence == LeftoverConfidence.High;
        LeftoversList.Items.Refresh();
        UpdateLeftoverButtons();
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

    private async Task ProcessSelectedLeftoversAsync(bool permanent)
    {
        var selected = _leftovers.Where(l => l.IsSelected).ToList();
        int ok = 0, fail = 0;
        foreach (var item in selected)
        {
            var res = await _main.Services.Programs.RemoveLeftoverAsync(item, permanent);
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

    public void CancelRunning()
    {
        try { _loadCts?.Cancel(); } catch { }
        try { _leftoverCts?.Cancel(); } catch { }
    }
}
