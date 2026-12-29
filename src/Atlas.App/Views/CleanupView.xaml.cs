using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Views;

public partial class CleanupView : UserControl
{
    private readonly MainWindow _main;
    private readonly Dictionary<CleanupCategory, List<CleanupItem>> _resultsByCategory = new();
    private CleanupCategory _currentCategory = CleanupCategory.TempFiles;
    private CancellationTokenSource? _scanCts;
    private bool _suppressMinSizeSave;

    public CleanupView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        SearchFolderBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        RestoreMinSizeSelection();
        UpdateBinLabel();
        UpdateCategoryUi();
        Loaded += async (_, _) =>
        {
            if (!_resultsByCategory.ContainsKey(_currentCategory) && IsAutoScanCategory(_currentCategory))
                await RunScanAsync(_currentCategory);
        };
    }

    private void RestoreMinSizeSelection()
    {
        _suppressMinSizeSave = true;
        try
        {
            long saved = _main.Services.Settings.Current.LargeFileMinBytes;
            for (int i = 0; i < MinSizeCombo.Items.Count; i++)
            {
                if (MinSizeCombo.Items[i] is ComboBoxItem cbi &&
                    long.TryParse(cbi.Tag?.ToString(), out var val) &&
                    val == saved)
                {
                    MinSizeCombo.SelectedIndex = i;
                    break;
                }
            }
        }
        finally
        {
            _suppressMinSizeSave = false;
        }
    }

    private void MinSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMinSizeSave || !IsLoaded) return;
        long bytes = GetMinLargeSizeBytes();
        _main.Services.Settings.UpdateBackground(s => s with { LargeFileMinBytes = bytes });
    }

    private static bool IsAutoScanCategory(CleanupCategory cat) => cat is
        CleanupCategory.TempFiles or
        CleanupCategory.AppCaches or
        CleanupCategory.WindowsLeftovers or
        CleanupCategory.OldInstallers or
        CleanupCategory.BrokenShortcuts;

    private void UpdateBinLabel()
    {
        var bin = Win32Interop.QueryRecycleBin();
        EmptyBinBtn.Content = bin.ItemCount > 0
            ? $"Корзина ({PortablePaths.FormatBytes(bin.SizeBytes)})"
            : "Корзина пуста";
        EmptyBinBtn.IsEnabled = bin.ItemCount > 0;
    }

    public void SelectAndScanCategory(CleanupCategory category)
    {
        _currentCategory = category;
        switch (category)
        {
            case CleanupCategory.TempFiles: TabTemp.IsChecked = true; break;
            case CleanupCategory.AppCaches: TabCache.IsChecked = true; break;
            case CleanupCategory.WindowsLeftovers: TabWin.IsChecked = true; break;
            case CleanupCategory.OldInstallers: TabInstallers.IsChecked = true; break;
            case CleanupCategory.Duplicates: TabDuplicates.IsChecked = true; break;
            case CleanupCategory.LargeFiles: TabLarge.IsChecked = true; break;
            case CleanupCategory.BrokenShortcuts: TabShortcuts.IsChecked = true; break;
        }
        UpdateCategoryUi();
        _ = RunScanAsync(category);
    }

    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag && Enum.TryParse<CleanupCategory>(tag, out var cat))
        {
            _currentCategory = cat;
            UpdateCategoryUi();
            if (!_resultsByCategory.ContainsKey(cat) && IsAutoScanCategory(cat))
                _ = RunScanAsync(cat);
        }
    }

    private void UpdateCategoryUi()
    {
        bool needsFolder = _currentCategory is CleanupCategory.Duplicates or CleanupCategory.LargeFiles;
        FolderPickerPanel.Visibility = needsFolder ? Visibility.Visible : Visibility.Collapsed;
        LargeSizePanel.Visibility = _currentCategory == CleanupCategory.LargeFiles ? Visibility.Visible : Visibility.Collapsed;
        SelectHelpersPanel.Visibility = _currentCategory == CleanupCategory.Duplicates ? Visibility.Collapsed : Visibility.Visible;

        if (_resultsByCategory.TryGetValue(_currentCategory, out var list) && list.Count > 0)
        {
            EmptyPanel.Visibility = Visibility.Collapsed;
            ResultsList.Visibility = Visibility.Visible;
            ResultsList.ItemsSource = list;
            SubtitleText.Text = $"Найдено: {list.Count} ({PortablePaths.FormatBytes(list.Sum(i => i.SizeBytes))})";
        }
        else
        {
            ResultsList.Visibility = Visibility.Collapsed;
            EmptyPanel.Visibility = Visibility.Visible;
            bool scanned = _resultsByCategory.ContainsKey(_currentCategory);
            SubtitleText.Text = _currentCategory == CleanupCategory.WindowsLeftovers
                ? "Кэш обновлений, дампы сбоев и отчёты об ошибках Windows"
                : "Безопасная очистка и поиск дубликатов";

            EmptyText.Text = !scanned
                ? (IsAutoScanCategory(_currentCategory)
                    ? "Загрузка..."
                    : "Выберите папку и нажмите «Обновить».")
                : _currentCategory switch
                {
                    CleanupCategory.AppCaches => "Кэши не найдены.",
                    CleanupCategory.WindowsLeftovers => "Хвостов Windows не найдено (для части системных папок могут потребоваться права администратора).",
                    CleanupCategory.Duplicates => "Дубликатов не найдено.",
                    CleanupCategory.LargeFiles => "Крупных файлов не найдено.",
                    CleanupCategory.OldInstallers => "Старых установщиков нет.",
                    CleanupCategory.BrokenShortcuts => "Битых ярлыков нет.",
                    _ => "Временных файлов не найдено."
                };
        }

        UpdateQueueFooter();
    }

    private void PickSearchFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Выберите папку для поиска" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            SearchFolderBox.Text = dlg.FolderName;
    }

    private void Scan_Click(object sender, RoutedEventArgs e) => _ = RunScanAsync(_currentCategory);

    private async Task RunScanAsync(CleanupCategory category)
    {
        CancelRunning();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        var ct = cts.Token;

        ScanBtn.IsEnabled = false;
        CancelBtn.Visibility = Visibility.Visible;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressText.Text = "Сканирование...";
        EmptyPanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Collapsed;

        var progress = new Progress<ScanProgress>(p =>
        {
            if (!ReferenceEquals(_scanCts, cts)) return;
            ProgressText.Text = $"{p.StatusText}  •  найдено: {p.ItemsFound} ({PortablePaths.FormatBytes(p.BytesFound)})";
        });

        try
        {
            List<CleanupItem> items = category switch
            {
                CleanupCategory.TempFiles => await _main.Services.Cleanup.ScanTempFilesAsync(progress, ct),
                CleanupCategory.AppCaches => await _main.Services.Cleanup.ScanAppCachesAsync(progress, ct),
                CleanupCategory.WindowsLeftovers => await _main.Services.Cleanup.ScanWindowsLeftoversAsync(progress, ct),
                CleanupCategory.OldInstallers => await _main.Services.Cleanup.ScanOldInstallersAsync(30, progress, ct),
                CleanupCategory.Duplicates => await _main.Services.Cleanup.ScanDuplicatesAsync([SearchFolderBox.Text], progress, ct),
                CleanupCategory.LargeFiles => await _main.Services.Cleanup.ScanLargeFilesAsync([SearchFolderBox.Text], GetMinLargeSizeBytes(), progress, ct),
                CleanupCategory.BrokenShortcuts => await _main.Services.Cleanup.ScanBrokenShortcutsAsync(progress, ct),
                _ => []
            };

            if (!ReferenceEquals(_scanCts, cts)) return;
            _resultsByCategory[category] = items;
            if (_currentCategory == category)
                UpdateCategoryUi();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                EmptyPanel.Visibility = Visibility.Visible;
                EmptyText.Text = "Сканирование отменено.";
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                EmptyPanel.Visibility = Visibility.Visible;
                EmptyText.Text = $"Ошибка сканирования: {ex.Message}";
            }
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanCts = null;
                ProgressPanel.Visibility = Visibility.Collapsed;
                ScanBtn.IsEnabled = true;
                CancelBtn.Visibility = Visibility.Collapsed;
            }
        }
    }

    private long GetMinLargeSizeBytes()
    {
        if (MinSizeCombo.SelectedItem is ComboBoxItem cbi && long.TryParse(cbi.Tag?.ToString(), out var bytes))
            return bytes;
        return 262144000;
    }

    private void ItemCheck_Click(object sender, RoutedEventArgs e) => UpdateQueueFooter();

    private void CleanupRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not CleanupItem item) return;
        if (e.OriginalSource is DependencyObject dep)
        {
            DependencyObject? cur = dep;
            while (cur is not null && !ReferenceEquals(cur, fe))
            {
                if (cur is ButtonBase) return;
                cur = cur is Visual ? VisualTreeHelper.GetParent(cur) : LogicalTreeHelper.GetParent(cur);
            }
        }
        item.IsSelected = !item.IsSelected;
        UpdateQueueFooter();
        e.Handled = true;
    }

    private void SelectAllInTab_Click(object sender, RoutedEventArgs e)
    {
        if (!_resultsByCategory.TryGetValue(_currentCategory, out var list)) return;
        foreach (var item in list) item.IsSelected = true;
        UpdateQueueFooter();
    }

    private void ClearInTab_Click(object sender, RoutedEventArgs e)
    {
        if (!_resultsByCategory.TryGetValue(_currentCategory, out var list)) return;
        foreach (var item in list) item.IsSelected = false;
        UpdateQueueFooter();
    }

    private List<CleanupItem> GetAllSelected() =>
        _resultsByCategory.Values.SelectMany(l => l).Where(i => i.IsSelected).ToList();

    private Dictionary<string, int> GetDuplicateGroupCounts()
    {
        if (!_resultsByCategory.TryGetValue(CleanupCategory.Duplicates, out var dups))
            return new Dictionary<string, int>();
        return dups.Where(d => !string.IsNullOrEmpty(d.GroupKey))
            .GroupBy(d => d.GroupKey)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
    }

    private void UpdateQueueFooter()
    {
        var selected = GetAllSelected();
        long size = selected.Sum(s => s.SizeBytes);
        QueueSummaryText.Text = $"В очереди на очистку: {selected.Count} объектов ({PortablePaths.FormatBytes(size)})";
        QuarantineQueueBtn.IsEnabled = selected.Count > 0;
        DeleteQueueBtn.IsEnabled = selected.Count > 0;
    }

    private async void QuarantineQueue_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetAllSelected();
        if (selected.Count == 0) return;

        if (!ConfirmDialog.Ask(
                _main,
                "Переместить в карантин?",
                $"В карантин будет перемещено: {selected.Count} ({PortablePaths.FormatBytes(selected.Sum(s => s.SizeBytes))}).",
                "В карантин"))
        {
            return;
        }

        await ExecuteQueueAsync(selected, CleanupMode.Quarantine);
    }

    private async void DeleteQueue_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetAllSelected();
        if (selected.Count == 0) return;

        if (!ConfirmDialog.Ask(
                _main,
                "Удалить выбранные файлы навсегда?",
                $"Будет удалено без возможности восстановления: {selected.Count} ({PortablePaths.FormatBytes(selected.Sum(s => s.SizeBytes))}).",
                "Удалить навсегда",
                isDanger: true))
        {
            return;
        }

        await ExecuteQueueAsync(selected, CleanupMode.DeletePermanent);
    }

    private async Task ExecuteQueueAsync(List<CleanupItem> selected, CleanupMode mode)
    {
        QuarantineQueueBtn.IsEnabled = false;
        DeleteQueueBtn.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;

        var progress = new Progress<string>(msg => ProgressText.Text = msg);
        var groupCounts = GetDuplicateGroupCounts();
        var result = await _main.Services.Cleanup.ExecuteCleanupWithDuplicateGuardAsync(selected, groupCounts, mode, progress);

        ProgressPanel.Visibility = Visibility.Collapsed;
        _main.ShowToast(result.Message);
        _main.RefreshQuarantineBadge();

        foreach (var key in _resultsByCategory.Keys.ToList())
        {
            _resultsByCategory[key] = _resultsByCategory[key]
                .Where(item => File.Exists(item.Path) || Directory.Exists(item.Path))
                .ToList();
        }

        UpdateCategoryUi();
    }

    private void EmptyBin_Click(object sender, RoutedEventArgs e)
    {
        var bin = Win32Interop.QueryRecycleBin();
        if (bin.ItemCount == 0) return;
        if (!ConfirmDialog.Ask(
                _main,
                "Очистить корзину Windows?",
                $"В корзине {bin.ItemCount} объектов ({PortablePaths.FormatBytes(bin.SizeBytes)}).",
                "Очистить корзину",
                isDanger: true))
        {
            return;
        }

        if (Win32Interop.EmptyRecycleBin())
        {
            _main.Services.Journal.Append("Очистка", "Очищена корзина", $"Объектов: {bin.ItemCount}", bin.SizeBytes, true);
            _main.ShowToast($"Корзина очищена. Освобождено {PortablePaths.FormatBytes(bin.SizeBytes)}.");
        }
        else
        {
            _main.ShowToast("Не удалось полностью очистить корзину.");
        }
        UpdateBinLabel();
    }

    private void RevealItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
            Win32Interop.RevealInExplorer(path);
    }

    private void MenuReveal_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
            Win32Interop.RevealInExplorer(path);
    }

    private void MenuMap_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
        {
            var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                _main.OpenSpaceMapAt(dir);
        }
    }

    private void MenuCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path)
        {
            Clipboard.SetText(path);
            _main.ShowToast("Путь скопирован.");
        }
    }

    private async void MenuQuarantineOne_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem mi || mi.Tag is not CleanupItem item) return;
        var res = await _main.Services.Quarantine.MoveToQuarantineAsync(item.Path, item.Reason, item.DisplayName);
        if (!res.Success && await _main.TryUnlockPathAsync(item.Path))
            res = await _main.Services.Quarantine.MoveToQuarantineAsync(item.Path, item.Reason, item.DisplayName);

        _main.ShowToast(res.Message);
        if (res.Success)
        {
            foreach (var key in _resultsByCategory.Keys.ToList())
            {
                _resultsByCategory[key] = _resultsByCategory[key]
                    .Where(i => !string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            _main.RefreshQuarantineBadge();
            UpdateCategoryUi();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRunning();

    public void CancelRunning()
    {
        try { _scanCts?.Cancel(); } catch { }
    }
}
