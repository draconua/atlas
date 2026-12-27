using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using Atlas.Core.Treemap;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Atlas.App.Views;

public partial class SpaceMapView : UserControl
{
    private sealed record DriveComboItem(string Path, string Display);

    private readonly MainWindow _main;
    private CancellationTokenSource? _scanCts;
    private TreemapNode? _scannedRoot;
    private TreemapNode? _currentViewNode;
    private readonly Stack<TreemapNode> _history = new();

    public SpaceMapView(MainWindow main)
    {
        _main = main;
        InitializeComponent();

        LoadDrives();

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

    private void LoadDrives()
    {
        var drives = TreemapService.GetDrives();
        var items = drives.Select(d => new DriveComboItem(d.Name, $"{d.Name}  ({PortablePaths.FormatBytes(d.UsedBytes)} занято)")).ToList();
        DriveCombo.ItemsSource = items;
        if (items.Count > 0) DriveCombo.SelectedIndex = 0;
    }

    public void StartScanForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _main.ShowToast("Указанная папка не существует.");
            return;
        }
        _ = RunScanAsync(path);
    }

    private void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (DriveCombo.SelectedItem is DriveComboItem item)
        {
            _ = RunScanAsync(item.Path);
        }
    }

    private void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Выберите папку для анализа места на диске" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _ = RunScanAsync(dlg.FolderName);
        }
    }

    private async Task RunScanAsync(string rootPath)
    {
        CancelRunning();
        _scanCts = new CancellationTokenSource();
        _history.Clear();
        _scannedRoot = null;
        _currentViewNode = null;
        MapControl.SelectedNode = null;

        ScanBtn.IsEnabled = false;
        StopBtn.Visibility = Visibility.Visible;
        ScanStatusBar.Visibility = Visibility.Visible;
        ScanProgressBar.Visibility = Visibility.Visible;
        ScanStatsText.Text = "Начинаем сканирование...";
        ScanCurrentPathText.Text = rootPath;

        var progress = new Progress<TreemapScanProgress>(p =>
        {
            if (_scanCts is null || (_scanCts.IsCancellationRequested && !p.IsComplete))
                return;

            ScanStatsText.Text = p.IsComplete
                ? (p.WasCanceled
                    ? $"Остановлено: найдено {PortablePaths.FormatBytes(p.TotalBytes)} • файлов: {p.ScannedFiles:N0}"
                    : $"Готово: {PortablePaths.FormatBytes(p.TotalBytes)} • файлов: {p.ScannedFiles:N0} • папок: {p.ScannedFolders:N0}")
                : $"Сканирование: {PortablePaths.FormatBytes(p.TotalBytes)} • файлов: {p.ScannedFiles:N0} • папок: {p.ScannedFolders:N0}";
            ScanCurrentPathText.Text = p.CurrentPath;

            // Live SpaceSniffer-style progressive rendering!
            if (_currentViewNode is null || ReferenceEquals(_currentViewNode, _scannedRoot) || _history.Count == 0)
            {
                MapControl.RootNode = p.RootSnapshot;
                UpdateBreadcrumbs(p.RootSnapshot);
            }
        });

        try
        {
            var fullTree = await _main.Services.Treemap.ScanAsync(rootPath, progress, _scanCts.Token);
            _scannedRoot = fullTree;
            _currentViewNode = fullTree;
            MapControl.RootNode = fullTree;
            UpdateBreadcrumbs(fullTree);
            ScanProgressBar.Visibility = Visibility.Collapsed;
            UpdateNavButtons();
        }
        catch (Exception ex)
        {
            ScanStatsText.Text = $"Ошибка: {ex.Message}";
            ScanProgressBar.Visibility = Visibility.Collapsed;
        }
        finally
        {
            ScanBtn.IsEnabled = true;
            StopBtn.Visibility = Visibility.Collapsed;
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
        UpdateNavButtons();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_history.Count == 0) return;
        _currentViewNode = _history.Pop();
        MapControl.RootNode = _currentViewNode;
        MapControl.SelectedNode = null;
        UpdateBreadcrumbs(_currentViewNode);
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
            UpdateNavButtons();
        }
        else if (_scannedRoot is not null && !ReferenceEquals(_currentViewNode, _scannedRoot))
        {
            _history.Clear();
            _currentViewNode = _scannedRoot;
            MapControl.RootNode = _scannedRoot;
            UpdateBreadcrumbs(_scannedRoot);
            UpdateNavButtons();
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
            SelectedMetaText.Text = "Щёлкните по любому блоку для выбора или дважды для входа в папку";
            OpenInsideBtn.IsEnabled = false;
            ExplorerBtn.IsEnabled = false;
            QuarantineBtn.IsEnabled = false;
            DeleteBtn.IsEnabled = false;
            return;
        }

        SelectedNameText.Text = $"{node.Name}  •  {PortablePaths.FormatBytes(node.SizeBytes)}";
        SelectedMetaText.Text = node.IsSyntheticOther
            ? "Группа мелких элементов — нажмите «Войти», чтобы увидеть список"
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
            "Перемещено пользователем с карты пространства",
            node.Name);

        _main.ShowToast(res.Message);
        if (res.Success)
        {
            TreemapService.PruneDeletedPath(_scannedRoot, node.FullPath);
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            _main.RefreshQuarantineBadge();
        }
    }

    private async Task DeleteNodeAsync(TreemapNode node)
    {
        if (node.IsSyntheticOther || string.IsNullOrWhiteSpace(node.FullPath)) return;
        var safety = _main.Services.Safety.ValidateTarget(node.FullPath);
        if (!safety.IsAllowed)
        {
            _main.ShowToast(safety.Reason ?? "Удаление заблокировано системой безопасности.");
            return;
        }

        if (!ConfirmDialog.Ask(
                _main,
                "Удалить навсегда?",
                $"Объект «{node.Name}» ({PortablePaths.FormatBytes(node.SizeBytes)}) будет удалён без возможности восстановления.\n\nПуть: {node.FullPath}",
                "Удалить навсегда",
                isDanger: true))
        {
            return;
        }

        var path = node.FullPath;
        var size = node.SizeBytes;
        var name = node.Name;

        bool ok = await Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(path)) QuarantineService.DeleteDirectoryNoFollow(path);
                else if (File.Exists(path)) File.Delete(path);
                return true;
            }
            catch { return false; }
        });

        if (ok)
        {
            _main.Services.Journal.Append("Карта пространства", "Удалено навсегда", $"{name} ({PortablePaths.FormatBytes(size)})", size, true, path);
            TreemapService.PruneDeletedPath(_scannedRoot, path);
            MapControl.SelectedNode = null;
            MapControl.RefreshLayout();
            _main.ShowToast($"Удалено навсегда: {name}");
        }
        else
        {
            _main.ShowToast("Не удалось удалить объект. Возможно, он занят другой программой или нужны права администратора.");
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
