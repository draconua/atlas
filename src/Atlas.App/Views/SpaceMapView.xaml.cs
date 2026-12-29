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

public sealed record TypeBreakdownVm(SpaceCategory Category, string Label, string MetaText, string SizeFormatted, Brush Swatch);

public sealed record CollectedEntryVm(
    string Name,
    string FullPath,
    long SizeBytes,
    bool IsDirectory,
    DateTime LastWriteUtc
)
{
    public string SizeFormatted => PortablePaths.FormatBytes(SizeBytes);
}

public partial class SpaceMapView : UserControl
{
    private readonly MainWindow _main;
    private CancellationTokenSource? _scanCts;
    private TreemapNode? _scannedRoot;
    private TreemapNode? _liveSnapshotRoot;
    private TreemapNode? _currentViewNode;
    private readonly Stack<TreemapNode> _history = new();
    private readonly List<CollectedEntryVm> _collector = [];
    private bool _suppressDriveAutoScan;
    private bool _explicitPathRequested;
    private bool _isProcessingCollector;
    private string _activeScanPath = "";

    private static readonly Dictionary<SpaceCategory, SolidColorBrush> CategorySwatches = new()
    {
        [SpaceCategory.Video] = MakeBrush(0x52, 0x45, 0x5E),
        [SpaceCategory.Archive] = MakeBrush(0x6E, 0x53, 0x38),
        [SpaceCategory.Program] = MakeBrush(0x3E, 0x4E, 0x5E),
        [SpaceCategory.Image] = MakeBrush(0x3F, 0x5A, 0x4B),
        [SpaceCategory.Audio] = MakeBrush(0x68, 0x4B, 0x45),
        [SpaceCategory.Document] = MakeBrush(0x52, 0x54, 0x46),
        [SpaceCategory.Other] = MakeBrush(0x3B, 0x3B, 0x42)
    };

    private static SolidColorBrush MakeBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    public SpaceMapView(MainWindow main)
    {
        _main = main;
        InitializeComponent();

        LoadDrives();
        SidePanelToggle.IsChecked = _main.Services.Settings.Current.ShowSpaceMapTopList;
        ApplySidePanelVisibility(SidePanelToggle.IsChecked == true);
        Loaded += SpaceMapView_Loaded;

        MapControl.DrillDownRequested += (_, node) => DrillInto(node);
        MapControl.RestoreZoomRequested += (_, _) => RestoreToRoot();
        MapControl.OpenInExplorerRequested += (_, node) => Win32Interop.RevealInExplorer(node.FullPath);
        MapControl.CopyPathRequested += (_, node) =>
        {
            if (!string.IsNullOrEmpty(node.FullPath))
            {
                Clipboard.SetText(node.FullPath);
                _main.ShowToast("Путь скопирован в буфер обмена.");
            }
        };
        MapControl.CollectRequested += (_, node) => AddNodeToCollector(node);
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

    private void SidePanelToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool show = SidePanelToggle.IsChecked == true;
        ApplySidePanelVisibility(show);
        if (IsLoaded)
            _main.Services.Settings.UpdateBackground(s => s with { ShowSpaceMapTopList = show });
    }

    private void ApplySidePanelVisibility(bool show)
    {
        if (show)
        {
            TopGapCol.Width = new GridLength(10);
            TopPanelCol.Width = new GridLength(290);
            SidePanel.Visibility = Visibility.Visible;
            RefreshSideData(MapControl.RootNode);
        }
        else
        {
            TopGapCol.Width = new GridLength(0);
            TopPanelCol.Width = new GridLength(0);
            SidePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void SideTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TopListBox.Visibility = SideTabTop.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        TypesPanel.Visibility = SideTabTypes.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CollectorPanel.Visibility = SideTabCollector.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshSideData(MapControl.RootNode);
    }

    private void RefreshSideData(TreemapNode? root)
    {
        if (SidePanel.Visibility != Visibility.Visible) return;

        if (SideTabTop.IsChecked == true)
            RefreshTopList(root);
        else if (SideTabTypes.IsChecked == true)
            RefreshTypesList(root);
        else
            RefreshCollectorUi();
    }

    private void RefreshTopList(TreemapNode? root)
    {
        if (root is null)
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

    private void RefreshTypesList(TreemapNode? root)
    {
        if (root is null)
        {
            TypesListBox.ItemsSource = null;
            return;
        }

        var breakdown = TreemapService.ComputeCategoryBreakdown(root);
        var vms = breakdown.Select(b => new TypeBreakdownVm(
            b.Category,
            b.Label,
            $"{b.FileCount:N0} файлов · {b.Percent:0.#}%",
            PortablePaths.FormatBytes(b.SizeBytes),
            CategorySwatches.GetValueOrDefault(b.Category, CategorySwatches[SpaceCategory.Other])
        )).ToList();

        TypesListBox.ItemsSource = vms;
    }

    private void TypesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TypesListBox.SelectedItem is TypeBreakdownVm vm)
        {
            MapControl.CategoryFilter = vm.Category;
            ClearTypeFilterBar.Visibility = Visibility.Visible;
        }
        else
        {
            MapControl.CategoryFilter = null;
            ClearTypeFilterBar.Visibility = Visibility.Collapsed;
        }
    }

    private void ClearTypeFilter_Click(object sender, RoutedEventArgs e)
    {
        TypesListBox.SelectedItem = null;
        MapControl.CategoryFilter = null;
        ClearTypeFilterBar.Visibility = Visibility.Collapsed;
    }

    private void AddToCollector_Click(object sender, RoutedEventArgs e)
    {
        if (MapControl.SelectedNode is TreemapNode node)
            AddNodeToCollector(node);
    }

    private void AddNodeToCollector(TreemapNode node)
    {
        if (node.IsSyntheticOther || string.IsNullOrWhiteSpace(node.FullPath)) return;

        var safety = _main.Services.Safety.ValidateTarget(node.FullPath);
        if (!safety.IsAllowed)
        {
            _main.ShowToast(safety.Reason ?? "Этот объект защищён и не может быть добавлен в сбор.");
            return;
        }

        var normNew = Path.GetFullPath(node.FullPath).TrimEnd('\\');
        foreach (var existing in _collector)
        {
            var normEx = Path.GetFullPath(existing.FullPath).TrimEnd('\\');
            if (string.Equals(normNew, normEx, StringComparison.OrdinalIgnoreCase))
            {
                _main.ShowToast($"«{node.Name}» уже в корзине сбора.");
                return;
            }
            if (normNew.StartsWith(normEx + "\\", StringComparison.OrdinalIgnoreCase))
            {
                _main.ShowToast($"Уже входит в отложенную папку «{existing.Name}».");
                return;
            }
        }

        // If adding a parent folder, replace any already-collected child entries under it
        int replaced = _collector.RemoveAll(ex =>
        {
            var normEx = Path.GetFullPath(ex.FullPath).TrimEnd('\\');
            return normEx.StartsWith(normNew + "\\", StringComparison.OrdinalIgnoreCase);
        });

        DateTime lastWriteUtc = DateTime.MinValue;
        try
        {
            var attrs = File.GetAttributes(node.FullPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                _main.ShowToast("Ссылки и точки перенаправления нельзя добавлять в сбор.");
                return;
            }
            lastWriteUtc = node.IsDirectory
                ? Directory.GetLastWriteTimeUtc(node.FullPath)
                : File.GetLastWriteTimeUtc(node.FullPath);
        }
        catch
        {
            _main.ShowToast("Объект больше не доступен на диске.");
            return;
        }

        _collector.Add(new CollectedEntryVm(node.Name, node.FullPath, node.SizeBytes, node.IsDirectory, lastWriteUtc));
        if (SidePanelToggle.IsChecked != true)
            SidePanelToggle.IsChecked = true;
        RefreshCollectorUi();

        _main.ShowToast(replaced > 0
            ? $"Добавлено в сбор: {node.Name} (заменено вложенных: {replaced})."
            : $"Добавлено в сбор: {node.Name}.");
    }

    private void RefreshCollectorUi()
    {
        SideTabCollector.Content = _collector.Count > 0 ? $"Сбор ({_collector.Count})" : "Сбор";
        CollectorListBox.ItemsSource = null;
        CollectorListBox.ItemsSource = _collector;

        bool hasItems = _collector.Count > 0;
        CollectorEmptyText.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        CollectorListBox.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        CollectorClearBtn.IsEnabled = hasItems && !_isProcessingCollector;
        CollectorQuarantineBtn.IsEnabled = hasItems && !_isProcessingCollector;
        CollectorDeleteBtn.IsEnabled = hasItems && !_isProcessingCollector;

        long totalBytes = _collector.Sum(c => c.SizeBytes);
        CollectorSummaryText.Text = hasItems
            ? $"{_collector.Count} шт. · {PortablePaths.FormatBytes(totalBytes)}"
            : "0 объектов";
    }

    private void RemoveCollected_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is CollectedEntryVm vm)
        {
            _collector.Remove(vm);
            RefreshCollectorUi();
        }
    }

    private void CollectorClear_Click(object sender, RoutedEventArgs e)
    {
        _collector.Clear();
        RefreshCollectorUi();
    }

    private async void CollectorQuarantine_Click(object sender, RoutedEventArgs e)
    {
        if (_collector.Count == 0) return;
        await ProcessCollectorAsync(permanent: false);
    }

    private async void CollectorDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_collector.Count == 0) return;
        await ProcessCollectorAsync(permanent: true);
    }

    private async Task ProcessCollectorAsync(bool permanent)
    {
        if (_isProcessingCollector) return;
        var snapshot = _collector.ToList();
        if (snapshot.Count == 0) return;

        long totalBytes = snapshot.Sum(s => s.SizeBytes);
        var fullList = string.Join("\n", snapshot.Select(s => $"• {s.Name} ({s.SizeFormatted}) — {s.FullPath}"));

        var title = permanent ? "Удалить все объекты из сбора?" : "Переместить сбор в карантин?";
        var msg = permanent
            ? $"Следующие объекты ({snapshot.Count}, {PortablePaths.FormatBytes(totalBytes)}) будут удалены навсегда:\n\n{fullList}"
            : $"Следующие объекты ({snapshot.Count}, {PortablePaths.FormatBytes(totalBytes)}) будут безопасно перемещены в карантин:\n\n{fullList}";

        if (!ConfirmDialog.Ask(_main, title, msg, permanent ? "Удалить всё" : "В карантин", isDanger: permanent))
            return;

        _isProcessingCollector = true;
        RefreshCollectorUi();
        int ok = 0, fail = 0, skippedChanged = 0;
        try
        {
            foreach (var item in snapshot)
            {
                if (!VerifyCollectedTargetUnchanged(item))
                {
                    skippedChanged++;
                    continue;
                }

                bool success;
                if (!permanent)
                {
                    var res = await _main.Services.Quarantine.MoveToQuarantineAsync(item.FullPath, "Из корзины сбора карты пространства", item.Name);
                    if (!res.Success && await _main.TryUnlockPathAsync(item.FullPath))
                    {
                        if (!VerifyCollectedTargetUnchanged(item)) { skippedChanged++; continue; }
                        res = await _main.Services.Quarantine.MoveToQuarantineAsync(item.FullPath, "Из корзины сбора карты пространства", item.Name);
                    }
                    success = res.Success;
                }
                else
                {
                    var safety = _main.Services.Safety.ValidateTarget(item.FullPath);
                    if (!safety.IsAllowed)
                    {
                        success = false;
                    }
                    else
                    {
                        success = await TryDeletePathAsync(item.FullPath);
                        if (!success && await _main.TryUnlockPathAsync(item.FullPath))
                        {
                            if (!VerifyCollectedTargetUnchanged(item)) { skippedChanged++; continue; }
                            success = await TryDeletePathAsync(item.FullPath);
                        }
                        if (success)
                            _main.Services.Journal.Append("Карта пространства", "Удалено из сбора", $"{item.Name} ({item.SizeFormatted})", item.SizeBytes, true, item.FullPath);
                    }
                }

                if (success)
                {
                    ok++;
                    _collector.RemoveAll(c => string.Equals(c.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));
                    TreemapService.PruneDeletedPath(_scannedRoot, item.FullPath);
                }
                else
                {
                    fail++;
                }
            }
        }
        finally
        {
            _isProcessingCollector = false;
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            RefreshSideData(_currentViewNode);
            RefreshCollectorUi();
            _main.RefreshQuarantineBadge();
        }

        var parts = new List<string> { $"Готово: обработано {ok}" };
        if (skippedChanged > 0) parts.Add($"пропущено изменённых: {skippedChanged}");
        if (fail > 0) parts.Add($"ошибок: {fail}");
        _main.ShowToast(string.Join(", ", parts) + ".");
    }

    private bool VerifyCollectedTargetUnchanged(CollectedEntryVm item)
    {
        if (!_main.Services.Safety.ValidateTarget(item.FullPath).IsAllowed)
            return false;
        try
        {
            if (item.IsDirectory)
            {
                if (!Directory.Exists(item.FullPath)) return false;
                var attrs = File.GetAttributes(item.FullPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0) return false;
                return Directory.GetLastWriteTimeUtc(item.FullPath) == item.LastWriteUtc;
            }
            else
            {
                if (!File.Exists(item.FullPath)) return false;
                var attrs = File.GetAttributes(item.FullPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0) return false;
                return File.GetLastWriteTimeUtc(item.FullPath) == item.LastWriteUtc;
            }
        }
        catch
        {
            return false;
        }
    }

    private static Task<bool> TryDeletePathAsync(string path) => Task.Run(() =>
    {
        try
        {
            if (Directory.Exists(path)) QuarantineService.DeleteDirectoryNoFollow(path);
            else if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch { return false; }
    });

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
        _liveSnapshotRoot = null;
        _currentViewNode = null;
        MapControl.SelectedNode = null;
        MapControl.SetView(null, isZoomed: false, zoomRootName: "");
        MapControl.ResetExpansionState();
        MapControl.CategoryFilter = null;
        TypesListBox.SelectedItem = null;
        ClearTypeFilterBar.Visibility = Visibility.Collapsed;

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

            bool showingLiveRoot = _currentViewNode is null || ReferenceEquals(_currentViewNode, _liveSnapshotRoot);
            _liveSnapshotRoot = p.RootSnapshot;
            if (showingLiveRoot)
            {
                _currentViewNode = p.RootSnapshot;
                MapControl.SetView(p.RootSnapshot, isZoomed: false, zoomRootName: p.RootSnapshot.Name);
                UpdateBreadcrumbs(p.RootSnapshot);
                if (SideTabTop.IsChecked == true) RefreshTopList(p.RootSnapshot);
                UpdateNavButtons();
            }
        });

        bool hadError = false;
        try
        {
            var fullTree = await _main.Services.Treemap.ScanAsync(rootPath, progress, cts.Token);
            if (!ReferenceEquals(_scanCts, cts)) return;

            _scannedRoot = fullTree;
            _liveSnapshotRoot = null;
            _history.Clear();
            SetCurrentViewNode(fullTree, pushHistory: false);
            ScanProgressBar.Visibility = Visibility.Collapsed;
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

    private TreemapNode? GetAnchorRoot()
    {
        return _scannedRoot ?? _liveSnapshotRoot;
    }

    private void SetCurrentViewNode(TreemapNode? node, bool pushHistory, TreemapNode? selectAfter = null)
    {
        if (pushHistory && _currentViewNode is not null && !ReferenceEquals(_currentViewNode, node))
            _history.Push(_currentViewNode);

        _currentViewNode = node;
        var anchor = GetAnchorRoot();
        bool isZoomed = node is not null && anchor is not null && !ReferenceEquals(node, anchor);
        MapControl.SetView(node, isZoomed, anchor?.Name);
        MapControl.SelectedNode = selectAfter;
        UpdateBreadcrumbs(node);
        RefreshSideData(node);
        UpdateNavButtons();
    }

    private void DrillInto(TreemapNode node)
    {
        SetCurrentViewNode(node, pushHistory: true);
    }

    private void RestoreToRoot()
    {
        var anchor = GetAnchorRoot();
        if (anchor is null || ReferenceEquals(_currentViewNode, anchor))
            return;

        var previouslyZoomed = _currentViewNode;
        SetCurrentViewNode(anchor, pushHistory: true, selectAfter: previouslyZoomed);
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_history.Count == 0) return;
        var prev = _history.Pop();
        SetCurrentViewNode(prev, pushHistory: false);
    }

    private void Up_Click(object sender, RoutedEventArgs e)
    {
        if (_currentViewNode?.Parent is not null)
        {
            SetCurrentViewNode(_currentViewNode.Parent, pushHistory: true);
        }
        else if (_scannedRoot is not null && !ReferenceEquals(_currentViewNode, _scannedRoot))
        {
            _history.Clear();
            SetCurrentViewNode(_scannedRoot, pushHistory: false);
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
        var anchor = GetAnchorRoot();
        BackBtn.IsEnabled = _history.Count > 0;
        UpBtn.IsEnabled = _currentViewNode is not null && anchor is not null && !ReferenceEquals(_currentViewNode, anchor);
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
                    SetCurrentViewNode(item, pushHistory: true);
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
            AddToCollectorBtn.IsEnabled = false;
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
        AddToCollectorBtn.IsEnabled = realPath;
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
            _collector.RemoveAll(c => string.Equals(c.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase));
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            RefreshSideData(_currentViewNode);
            RefreshCollectorUi();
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

        bool ok = await TryDeletePathAsync(path);
        if (!ok && await _main.TryUnlockPathAsync(path))
            ok = await TryDeletePathAsync(path);

        if (ok)
        {
            _main.Services.Journal.Append("Карта пространства", "Удалено навсегда", $"{name} ({PortablePaths.FormatBytes(size)})", size, true, path);
            TreemapService.PruneDeletedPath(_scannedRoot, path);
            _collector.RemoveAll(c => string.Equals(c.FullPath, path, StringComparison.OrdinalIgnoreCase));
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            RefreshSideData(_currentViewNode);
            RefreshCollectorUi();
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
