using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using Atlas.Core.Treemap;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Views;

public sealed record DriveComboItem(string Path, string Display)
{
    public override string ToString() => Display;
}

public sealed record TopEntryVm(TreemapNode Node, string Name, string SizeFormatted, string ShareText);

public partial class SpaceMapView : UserControl
{
    private readonly MainWindow _main;
    private CancellationTokenSource? _scanCts;
    private TreemapNode? _scannedRoot;
    private TreemapNode? _currentViewNode;
    private readonly Stack<TreemapNode> _history = new();
    private bool _suppressDriveAutoScan;
    private bool _explicitPathRequested;
    private string _activeScanPath = "";

    public SpaceMapView(MainWindow main)
    {
        _main = main;
        InitializeComponent();

        LoadDrives();
        TopListToggle.IsChecked = _main.Services.Settings.Current.ShowSpaceMapTopList;
        ApplyTopPanelVisibility(TopListToggle.IsChecked == true);
        Loaded += SpaceMapView_Loaded;

        MapControl.DrillDownRequested += (_, node) => DrillInto(node);
        MapControl.OpenInExplorerRequested += (_, node) => Win32Interop.RevealInExplorer(node.FullPath);
        MapControl.CopyPathRequested += (_, node) =>
        {
            if (!string.IsNullOrEmpty(node.FullPath))
            {
                Clipboard.SetText(node.FullPath);
                _main.ShowToast("Путь скопирован в буфер обмена.");
            }
        };
        MapControl.QuarantineRequested += async (_, node) => await QuarantineNodeAsync(node);
        MapControl.DeleteRequested += async (_, node) => await DeleteNodeAsync(node);

        var dpd = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
            Controls.TreemapControl.SelectedNodeProperty,
            typeof(Controls.TreemapControl));
        dpd?.AddValueChanged(MapControl, (_, _) => UpdateSelectedUi());
    }

    private void SpaceMapView_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_explicitPathRequested && _scannedRoot is null && _scanCts is null && DriveCombo.SelectedItem is DriveComboItem item)
        {
            _ = RunScanAsync(item.Path);
        }
    }

    private void LoadDrives()
    {
        _suppressDriveAutoScan = true;
        try
        {
            var drives = TreemapService.GetDrives();
            var items = drives.Select(d => new DriveComboItem(d.Name, $"{d.Name}  ({PortablePaths.FormatBytes(d.UsedBytes)} из {PortablePaths.FormatBytes(d.TotalBytes)})")).ToList();
            DriveCombo.ItemsSource = items;
            if (items.Count > 0) DriveCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressDriveAutoScan = false;
        }
    }

    private void TopListToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool show = TopListToggle.IsChecked == true;
        ApplyTopPanelVisibility(show);
        if (IsLoaded)
            _main.Services.Settings.Update(s => s with { ShowSpaceMapTopList = show });
    }

    private void ApplyTopPanelVisibility(bool show)
    {
        if (show)
        {
            TopGapCol.Width = new GridLength(10);
            TopPanelCol.Width = new GridLength(270);
            TopListPanel.Visibility = Visibility.Visible;
            RefreshTopList(MapControl.RootNode);
        }
        else
        {
            TopGapCol.Width = new GridLength(0);
            TopPanelCol.Width = new GridLength(0);
            TopListPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshTopList(TreemapNode? root)
    {
        if (TopListPanel.Visibility != Visibility.Visible || root is null)
        {
            TopListBox.ItemsSource = null;
            return;
        }

        long total = Math.Max(1, root.SizeBytes);
        var top = root.Children
            .Where(c => c.SizeBytes > 0)
            .OrderByDescending(c => c.SizeBytes)
            .Take(20)
            .Select(c =>
            {
                double pct = c.SizeBytes * 100.0 / total;
                var kind = c.IsDirectory ? "Папка" : TreemapNode.CategoryLabel(c.Category);
                return new TopEntryVm(c, c.Name, PortablePaths.FormatBytes(c.SizeBytes), $"{kind} · {pct:0.#}%");
            })
            .ToList();

        TopListBox.ItemsSource = top;
    }

    private void TopListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TopListBox.SelectedItem is TopEntryVm vm)
            MapControl.SelectedNode = vm.Node;
    }

    private void TopListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TopListBox.SelectedItem is TopEntryVm vm && (vm.Node.IsDirectory || vm.Node.IsSyntheticOther))
            DrillInto(vm.Node);
    }

    private void DriveCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDriveAutoScan || !IsLoaded) return;
        if (DriveCombo.SelectedItem is DriveComboItem item)
        {
            _explicitPathRequested = true;
            _ = RunScanAsync(item.Path);
        }
    }

    public void StartScanForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _main.ShowToast("Указанная папка не существует.");
            return;
        }
        _explicitPathRequested = true;
        _ = RunScanAsync(path);
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activeScanPath) && Directory.Exists(_activeScanPath))
            _ = RunScanAsync(_activeScanPath);
        else if (DriveCombo.SelectedItem is DriveComboItem item)
            _ = RunScanAsync(item.Path);
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Выберите папку" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _explicitPathRequested = true;
            _ = RunScanAsync(dlg.FolderName);
        }
    }

    private async Task RunScanAsync(string rootPath)
    {
        CancelRunning();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _activeScanPath = rootPath;
        _history.Clear();
        _scannedRoot = null;
        _currentViewNode = null;
        MapControl.SelectedNode = null;

        ScanBtn.IsEnabled = false;
        StopBtn.Visibility = Visibility.Visible;
        ScanStatusBar.Visibility = Visibility.Visible;
        ScanProgressBar.Visibility = Visibility.Visible;
        HeaderSummaryText.Text = $"{rootPath} — сканирование...";
        ScanStatsText.Text = "Сканирование...";
        ScanCurrentPathText.Text = rootPath;

        var progress = new Progress<TreemapScanProgress>(p =>
        {
            if (!ReferenceEquals(_scanCts, cts)) return;
            if (cts.IsCancellationRequested && !p.IsComplete) return;

            var summary = $"{PortablePaths.FormatBytes(p.TotalBytes)} · {p.ScannedFiles:N0} файлов · {p.ScannedFolders:N0} папок";
            ScanStatsText.Text = p.IsComplete
                ? (p.WasCanceled ? $"Остановлено: {summary}" : summary)
                : $"Сканирование: {summary}";
            HeaderSummaryText.Text = $"{rootPath} — {summary}";
            ScanCurrentPathText.Text = p.CurrentPath;

            if (_currentViewNode is null || ReferenceEquals(_currentViewNode, _scannedRoot) || _history.Count == 0)
            {
                MapControl.RootNode = p.RootSnapshot;
                UpdateBreadcrumbs(p.RootSnapshot);
                RefreshTopList(p.RootSnapshot);
            }
        });

        bool hadError = false;
        try
        {
            var fullTree = await _main.Services.Treemap.ScanAsync(rootPath, progress, cts.Token);
            if (!ReferenceEquals(_scanCts, cts)) return;

            _scannedRoot = fullTree;
            _currentViewNode = fullTree;
            MapControl.RootNode = fullTree;
            UpdateBreadcrumbs(fullTree);
            RefreshTopList(fullTree);
            ScanProgressBar.Visibility = Visibility.Collapsed;
            UpdateNavButtons();
        }
        catch (Exception ex)
        {
            hadError = true;
            if (ReferenceEquals(_scanCts, cts))
            {
                ScanStatsText.Text = $"Ошибка: {ex.Message}";
                ScanProgressBar.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            if (ReferenceEquals(_scanCts, cts))
            {
                _scanCts = null;
                ScanBtn.IsEnabled = true;
                StopBtn.Visibility = Visibility.Collapsed;
                if (!cts.IsCancellationRequested && !hadError)
                    ScanStatusBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void DrillInto(TreemapNode node)
    {
        if (_currentViewNode is not null)
            _history.Push(_currentViewNode);

        _currentViewNode = node;
        MapControl.RootNode = node;
        MapControl.SelectedNode = null;
        UpdateBreadcrumbs(node);
        RefreshTopList(node);
        UpdateNavButtons();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_history.Count == 0) return;
        _currentViewNode = _history.Pop();
        MapControl.RootNode = _currentViewNode;
        MapControl.SelectedNode = null;
        UpdateBreadcrumbs(_currentViewNode);
        RefreshTopList(_currentViewNode);
        UpdateNavButtons();
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_currentViewNode?.Parent is not null)
        {
            _history.Push(_currentViewNode);
            _currentViewNode = _currentViewNode.Parent;
            MapControl.RootNode = _currentViewNode;
            MapControl.SelectedNode = null;
            UpdateBreadcrumbs(_currentViewNode);
            RefreshTopList(_currentViewNode);
            UpdateNavButtons();
        }
        else if (_scannedRoot is not null && !ReferenceEquals(_currentViewNode, _scannedRoot))
        {
            _history.Clear();
            _currentViewNode = _scannedRoot;
            MapControl.RootNode = _scannedRoot;
            UpdateBreadcrumbs(_scannedRoot);
            RefreshTopList(_scannedRoot);
            UpdateNavButtons();
        }
    }

    private void View_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Back && Keyboard.FocusedElement is not TextBox)
        {
            Up_Click(sender, e);
            e.Handled = true;
        }
    }

    private void UpdateNavButtons()
    {
        BackBtn.IsEnabled = _history.Count > 0;
        UpBtn.IsEnabled = _currentViewNode is not null && _scannedRoot is not null && !ReferenceEquals(_currentViewNode, _scannedRoot);
    }

    private void UpdateBreadcrumbs(TreemapNode? node)
    {
        BreadcrumbPanel.Children.Clear();
        if (node is null) return;

        var chain = new List<TreemapNode>();
        var cur = node;
        while (cur is not null)
        {
            chain.Add(cur);
            cur = cur.Parent;
        }
        chain.Reverse();

        for (int i = 0; i < chain.Count; i++)
        {
            var item = chain[i];
            var btn = new Button
            {
                Content = item.Name,
                Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(5, 2, 5, 2),
                FontSize = 12,
                Foreground = i == chain.Count - 1
                    ? (Brush)FindResource("TextPrimaryBrush")
                    : (Brush)FindResource("TextSecondaryBrush")
            };
            btn.Click += (_, _) =>
            {
                if (!ReferenceEquals(item, _currentViewNode))
                {
                    if (_currentViewNode is not null) _history.Push(_currentViewNode);
                    _currentViewNode = item;
                    MapControl.RootNode = item;
                    UpdateBreadcrumbs(item);
                    RefreshTopList(item);
                    UpdateNavButtons();
                }
            };
            BreadcrumbPanel.Children.Add(btn);
            if (i < chain.Count - 1)
            {
                BreadcrumbPanel.Children.Add(new TextBlock
                {
                    Text = "›",
                    Margin = new Thickness(2, 0, 2, 0),
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }
    }

    private void UpdateSelectedUi()
    {
        var node = MapControl.SelectedNode;
        if (node is null)
        {
            SelectedNameText.Text = "Ничего не выбрано";
            SelectedMetaText.Visibility = Visibility.Collapsed;
            OpenInsideBtn.IsEnabled = false;
            ExplorerBtn.IsEnabled = false;
            QuarantineBtn.IsEnabled = false;
            DeleteBtn.IsEnabled = false;
            return;
        }

        double total = Math.Max(1, MapControl.RootNode?.SizeBytes ?? node.SizeBytes);
        double pct = node.SizeBytes * 100.0 / total;
        var datePart = node.LastModified.Year >= 1980 ? $"  ·  {node.LastModified:dd.MM.yyyy}" : "";
        SelectedNameText.Text = $"{node.Name}  ·  {PortablePaths.FormatBytes(node.SizeBytes)} ({pct:0.#}%){datePart}";
        SelectedMetaText.Visibility = Visibility.Visible;
        SelectedMetaText.Text = node.IsSyntheticOther
            ? "Сгруппированные мелкие файлы"
            : node.FullPath;

        OpenInsideBtn.IsEnabled = node.IsDirectory || node.IsSyntheticOther;
        bool realPath = !node.IsSyntheticOther && !string.IsNullOrWhiteSpace(node.FullPath);
        ExplorerBtn.IsEnabled = realPath;
        QuarantineBtn.IsEnabled = realPath;
        DeleteBtn.IsEnabled = realPath;
    }

    private void OpenInside_Click(object sender, RoutedEventArgs e)
    {
        if (MapControl.SelectedNode is TreemapNode n && (n.IsDirectory || n.IsSyntheticOther))
            DrillInto(n);
    }

    private void Explorer_Click(object sender, RoutedEventArgs e)
    {
        if (MapControl.SelectedNode is TreemapNode n && !string.IsNullOrWhiteSpace(n.FullPath))
            Win32Interop.RevealInExplorer(n.FullPath);
    }

    private async void Quarantine_Click(object sender, RoutedEventArgs e)
    {
        if (MapControl.SelectedNode is TreemapNode n)
            await QuarantineNodeAsync(n);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (MapControl.SelectedNode is TreemapNode n)
            await DeleteNodeAsync(n);
    }

    private async Task QuarantineNodeAsync(TreemapNode node)
    {
        if (node.IsSyntheticOther || string.IsNullOrWhiteSpace(node.FullPath)) return;
        var res = await _main.Services.Quarantine.MoveToQuarantineAsync(
            node.FullPath,
            "Перемещено с карты пространства",
            node.Name);

        if (!res.Success && await _main.TryUnlockPathAsync(node.FullPath))
        {
            res = await _main.Services.Quarantine.MoveToQuarantineAsync(
                node.FullPath,
                "Перемещено с карты пространства",
                node.Name);
        }

        _main.ShowToast(res.Message);
        if (res.Success)
        {
            TreemapService.PruneDeletedPath(_scannedRoot, node.FullPath);
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            RefreshTopList(_currentViewNode);
            _main.RefreshQuarantineBadge();
        }
    }

    private async Task DeleteNodeAsync(TreemapNode node)
    {
        if (node.IsSyntheticOther || string.IsNullOrWhiteSpace(node.FullPath)) return;
        var safety = _main.Services.Safety.ValidateTarget(node.FullPath);
        if (!safety.IsAllowed)
        {
            _main.ShowToast(safety.Reason ?? "Удаление заблокировано.");
            return;
        }

        if (!ConfirmDialog.Ask(
                _main,
                "Удалить навсегда?",
                $"Объект «{node.Name}» ({PortablePaths.FormatBytes(node.SizeBytes)}) будет удалён без возможности восстановления.\n\n{node.FullPath}",
                "Удалить навсегда",
                isDanger: true))
        {
            return;
        }

        var path = node.FullPath;
        var size = node.SizeBytes;
        var name = node.Name;

        async Task<bool> TryDelete() => await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(path)) QuarantineService.DeleteDirectoryNoFollow(path);
                else if (File.Exists(path)) File.Delete(path);
                return true;
            }
            catch { return false; }
        });

        bool ok = await TryDelete();
        if (!ok && await _main.TryUnlockPathAsync(path))
            ok = await TryDelete();

        if (ok)
        {
            _main.Services.Journal.Append("Карта пространства", "Удалено навсегда", $"{name} ({PortablePaths.FormatBytes(size)})", size, true, path);
            TreemapService.PruneDeletedPath(_scannedRoot, path);
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            RefreshTopList(_currentViewNode);
            _main.ShowToast($"Удалено навсегда: {name}");
        }
        else
        {
            _main.ShowToast("Не удалось удалить. Возможно, файл занят или нужны права администратора.");
        }
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        MapControl.FilterText = FilterBox.Text;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelRunning();

    public void CancelRunning()
    {
        try { _scanCts?.Cancel(); } catch { }
    }
}
