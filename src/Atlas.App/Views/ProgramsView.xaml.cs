using Atlas.App.Helpers;
using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Atlas.App.Views;

public sealed class ProgramRowVm
{
    public InstalledProgram Program { get; }
    public ImageSource? Icon { get; set; }
    public string Name => Program.Name;
    public string Subtitle => string.IsNullOrWhiteSpace(Program.Publisher) ? Program.Version : $"{Program.Publisher}  {Program.Version}".Trim();
    public string SizeText => Program.EstimatedSizeBytes > 0 ? PortablePaths.FormatBytes(Program.EstimatedSizeBytes) : "";
    public Visibility StoreBadgeVisibility => Program.Source == ProgramSource.Store ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GhostBadgeVisibility => Program.IsGhost ? Visibility.Visible : Visibility.Collapsed;

    public ProgramRowVm(InstalledProgram program)
    {
        Program = program;
    }
}

public partial class ProgramsView : UserControl
{
    private readonly MainWindow _main;
    private List<ProgramRowVm> _allPrograms = [];
    private InstalledProgram? _selected;
    private List<LeftoverItem> _leftovers = [];
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _leftoverCts;
    private int _selectionGeneration;

    public ProgramsView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Loaded += ProgramsView_Loaded;
    }

    private async void ProgramsView_Loaded(object sender, RoutedEventArgs e)
    {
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
        SubtitleText.Text = "Сканирование установленных программ...";

        try
        {
            var programs = await _main.Services.Programs.LoadProgramsAsync(ct);
            var rows = programs.Select(p => new ProgramRowVm(p)).ToList();

            // Load real icons asynchronously on background thread (frozen BitmapSource)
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
            ApplyFilter();
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            RefreshBtn.IsEnabled = true;
        }
    }

    private void ApplyFilter()
    {
        if (_allPrograms.Count == 0)
        {
            ProgramList.ItemsSource = null;
            return;
        }

        var query = (SearchBox.Text ?? "").Trim();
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

        var list = filtered.ToList();
        ProgramList.ItemsSource = list;

        int ghosts = _allPrograms.Count(p => p.Program.IsGhost);
        int store = _allPrograms.Count(p => p.Program.Source == ProgramSource.Store);
        SubtitleText.Text = $"Найдено программ: {_allPrograms.Count} (Store: {store}, битых записей: {ghosts}). Можно перетащить ярлык прямо в окно.";
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyFilter();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadProgramsAsync();

    private void ProgramList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProgramList.SelectedItem is ProgramRowVm vm)
        {
            ShowProgramCard(vm.Program);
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
        ShowProgramCard(resolved);
        _main.ShowToast($"Открыта карточка: {resolved.Name}");
    }

    private void ShowProgramCard(InstalledProgram p)
    {
        _selectionGeneration++;
        try { _leftoverCts?.Cancel(); } catch { }

        _selected = p;
        _leftovers = [];
        LeftoversList.ItemsSource = null;
        LeftoversList.Visibility = Visibility.Collapsed;
        LeftoversEmpty.Visibility = Visibility.Visible;
        LeftoversEmpty.Text = "Нажмите «Найти остатки», чтобы Atlas проверил папки данных, кэш, ярлыки и реестр. Галочки не ставятся автоматически.";
        LeftoversProgress.Visibility = Visibility.Collapsed;
        LeftoversHeader.Text = "Остатки программы";
        UpdateLeftoverButtons();

        EmptyCardHint.Visibility = Visibility.Collapsed;
        CardPanel.Visibility = Visibility.Visible;

        CardName.Text = p.Name;
        CardPublisher.Text = string.IsNullOrWhiteSpace(p.Publisher) ? "Издатель не указан" : p.Publisher;
        CardIcon.Source = IconLoader.GetIcon(p.DisplayIconPath, p.DisplayIconIndex, large: true);

        MetaVersion.Text = string.IsNullOrWhiteSpace(p.Version) ? "—" : p.Version;
        MetaSize.Text = p.EstimatedSizeBytes > 0 ? PortablePaths.FormatBytes(p.EstimatedSizeBytes) : "Не указан";
        MetaSource.Text = p.Source switch
        {
            ProgramSource.Store => $"Microsoft Store ({p.Architecture})",
            ProgramSource.Dropped => "Портативный или внешний файл",
            _ => p.IsGhost ? "Битая запись (папка не найдена)" : $"Обычная программа ({p.Architecture})"
        };
        MetaLocation.Text = string.IsNullOrWhiteSpace(p.InstallLocation) ? "Не указана" : p.InstallLocation;

        UninstallBtn.IsEnabled = p.Source == ProgramSource.Store || !string.IsNullOrWhiteSpace(p.UninstallCommand);
        RemoveGhostBtn.Visibility = p.IsGhost ? Visibility.Visible : Visibility.Collapsed;
        ShowOnMapBtn.IsEnabled = !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation);
        OpenFolderBtn.IsEnabled = !string.IsNullOrWhiteSpace(p.InstallLocation) && Directory.Exists(p.InstallLocation);
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        var target = _selected;
        UninstallBtn.IsEnabled = false;
        _main.ShowToast($"Запущено штатное удаление «{target.Name}»...");

        var res = await _main.Services.Programs.RunStandardUninstallAsync(target);
        _main.ShowToast(res.Message);
        UninstallBtn.IsEnabled = true;

        if (res.Success)
        {
            await ScanLeftoversInternalAsync(target);
            await LoadProgramsAsync();
        }
    }

    private void RemoveGhost_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null || !_selected.IsGhost) return;
        if (!ConfirmDialog.Ask(
                _main,
                "Удалить битую запись?",
                $"Запись «{_selected.Name}» ссылается на несуществующую папку. Удалить её из списка установленных программ Windows?",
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
            _main.ShowToast("Для этой программы не найдены папки настроек в AppData.");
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
        LeftoversEmpty.Text = "Поиск оставшихся файлов, ярлыков и записей реестра...";
        LeftoversList.Visibility = Visibility.Collapsed;

        try
        {
            var found = await _main.Services.Programs.ScanLeftoversAsync(target, _leftoverCts.Token);
            if (gen != _selectionGeneration) return; // Ignore stale response

            _leftovers = found;
            LeftoversProgress.Visibility = Visibility.Collapsed;
            if (found.Count == 0)
            {
                LeftoversEmpty.Text = "Чисто — очевидных остатков не обнаружено.";
                LeftoversHeader.Text = "Остатки программы (0)";
            }
            else
            {
                LeftoversEmpty.Visibility = Visibility.Collapsed;
                LeftoversList.ItemsSource = found;
                LeftoversList.Visibility = Visibility.Visible;
                var total = found.Where(f => !f.IsRegistryKey).Sum(f => f.SizeBytes);
                LeftoversHeader.Text = $"Найдено остатков: {found.Count} ({PortablePaths.FormatBytes(total)})";
            }
            UpdateLeftoverButtons();
        }
        catch (OperationCanceledException) { }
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
        var count = _leftovers.Count(l => l.IsSelected);
        if (!ConfirmDialog.Ask(
                _main,
                "Удалить выбранные остатки?",
                $"Выбранные элементы ({count}) будут удалены навсегда без помещения в карантин.",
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
