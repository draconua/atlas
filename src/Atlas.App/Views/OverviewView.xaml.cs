using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Views;

public partial class OverviewView : UserControl
{
    private readonly MainWindow _main;
    private CancellationTokenSource? _smartCts;

    public OverviewView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        RefreshSummary();
    }

    public void RefreshSummary()
    {
        // Drives (fast local query)
        DrivesList.Items.Clear();
        foreach (var d in TreemapService.GetDrives())
        {
            var card = new Border
            {
                Style = (Style)FindResource("CardBorder"),
                Width = 280,
                Margin = new Thickness(0, 0, 12, 12),
                Cursor = Cursors.Hand,
                Tag = d.Name
            };
            card.MouseLeftButtonDown += (_, _) => _main.OpenSpaceMapAt(d.Name);

            var sp = new StackPanel();
            var top = new Grid();
            top.Children.Add(new TextBlock { Text = $"{d.Name}  {d.Label}", FontWeight = FontWeights.SemiBold });
            top.Children.Add(new TextBlock
            {
                Text = d.FileSystem,
                FontSize = 11,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            sp.Children.Add(top);

            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 1,
                Value = d.UsedRatio,
                Height = 5,
                Margin = new Thickness(0, 10, 0, 8),
                Foreground = d.UsedRatio > 0.88
                    ? (Brush)FindResource("DangerBrush")
                    : (Brush)FindResource("AccentBrush")
            };
            sp.Children.Add(bar);

            var sub = new Grid();
            sub.Children.Add(new TextBlock
            {
                Text = $"Свободно {PortablePaths.FormatBytes(d.FreeBytes)}",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            });
            sub.Children.Add(new TextBlock
            {
                Text = $"из {PortablePaths.FormatBytes(d.TotalBytes)}",
                FontSize = 12,
                Foreground = (Brush)FindResource("TextMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Right
            });
            sp.Children.Add(sub);

            sp.Children.Add(new TextBlock
            {
                Text = "Открыть карту пространства →",
                FontSize = 11.5,
                Foreground = (Brush)FindResource("AccentBrush"),
                Margin = new Thickness(0, 8, 0, 0)
            });

            card.Child = sp;
            DrivesList.Items.Add(card);
        }

        // Summary counters
        var qItems = _main.Services.Quarantine.ListItems();
        var backups = _main.Services.Backups.ListBackups();
        var bin = Win32Interop.QueryRecycleBin();

        StatFreed.Text = PortablePaths.FormatBytes(_main.Services.Journal.GetTotalBytesFreed());
        StatQuarantine.Text = qItems.Count.ToString();
        StatQuarantineSize.Text = $"{PortablePaths.FormatBytes(qItems.Sum(i => i.SizeBytes))} можно вернуть";
        StatBackups.Text = backups.Count.ToString();
        StatBin.Text = PortablePaths.FormatBytes(bin.SizeBytes);
        StatBinCount.Text = $"{bin.ItemCount} объектов";

        // Recent Journal
        RecentJournalHost.Children.Clear();
        var recent = _main.Services.Journal.GetEntries(limit: 6);
        if (recent.Count == 0)
        {
            RecentJournalHost.Children.Add(new TextBlock
            {
                Text = "Пока нет записей. Все удаления, карантин и изменения автозагрузки будут фиксироваться здесь.",
                Foreground = (Brush)FindResource("TextMutedBrush"),
                Margin = new Thickness(16)
            });
        }
        else
        {
            for (int i = 0; i < recent.Count; i++)
            {
                var entry = recent[i];
                var row = new Border
                {
                    Padding = new Thickness(16, 10, 16, 10),
                    BorderBrush = (Brush)FindResource("BorderSubtleBrush"),
                    BorderThickness = i < recent.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0)
                };
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var t1 = new TextBlock { Text = entry.Timestamp.ToString("dd.MM HH:mm"), FontSize = 12, Foreground = (Brush)FindResource("TextMutedBrush") };
                var t2 = new TextBlock { Text = entry.Category, FontSize = 12, Foreground = (Brush)FindResource("TextSecondaryBrush") };
                var t3 = new TextBlock { Text = $"{entry.Action}: {entry.Summary}", FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
                var t4 = new TextBlock
                {
                    Text = entry.BytesFreed > 0 ? PortablePaths.FormatBytes(entry.BytesFreed) : "",
                    FontSize = 12,
                    Foreground = (Brush)FindResource("AccentBrush"),
                    Margin = new Thickness(12, 0, 0, 0)
                };
                Grid.SetColumn(t1, 0); Grid.SetColumn(t2, 1); Grid.SetColumn(t3, 2); Grid.SetColumn(t4, 3);
                g.Children.Add(t1); g.Children.Add(t2); g.Children.Add(t3); g.Children.Add(t4);
                row.Child = g;
                RecentJournalHost.Children.Add(row);
            }
        }
    }

    private async void SmartScan_Click(object sender, RoutedEventArgs e)
    {
        CancelRunning();
        _smartCts = new CancellationTokenSource();

        SmartPanel.Visibility = Visibility.Visible;
        SmartResultsPanel.Visibility = Visibility.Collapsed;
        SmartResultsPanel.Children.Clear();
        SmartProgress.Visibility = Visibility.Visible;
        SmartTitle.Text = "Идёт умная проверка (только чтение — ничего не удаляется)...";
        SmartStatus.Text = "";
        SmartScanBtn.IsEnabled = false;
        CancelSmartBtn.Visibility = Visibility.Visible;

        var progress = new Progress<string>(msg => SmartStatus.Text = msg);
        try
        {
            var summary = await _main.Services.Cleanup.RunSmartScanAsync(_main.Services.Drivers, progress, _smartCts.Token);
            SmartProgress.Visibility = Visibility.Collapsed;
            SmartTitle.Text = $"Проверка завершена — можно освободить около {PortablePaths.FormatBytes(summary.TotalCleanableBytes)}";
            SmartStatus.Text = summary.ScannedAt.ToString("HH:mm:ss");
            SmartResultsPanel.Visibility = Visibility.Visible;

            AddResultChip($"Временные файлы: {PortablePaths.FormatBytes(summary.TempBytes)} ({summary.TempCount})", () => _main.OpenCleanupCategory(CleanupCategory.TempFiles));
            AddResultChip($"Кэши программ: {PortablePaths.FormatBytes(summary.AppCacheBytes)} ({summary.AppCacheCount})", () => _main.OpenCleanupCategory(CleanupCategory.AppCaches));
            AddResultChip($"Старые установщики: {PortablePaths.FormatBytes(summary.OldInstallersBytes)} ({summary.OldInstallersCount})", () => _main.OpenCleanupCategory(CleanupCategory.OldInstallers));
            AddResultChip($"Битые ярлыки: {summary.BrokenShortcutsCount}", () => _main.OpenCleanupCategory(CleanupCategory.BrokenShortcuts));
            AddResultChip($"Корзина: {PortablePaths.FormatBytes(summary.RecycleBinBytes)}", () => _main.NavigateTo("Cleanup"));
            AddResultChip($"Проблемы с драйверами: {summary.DriverIssuesCount}", () => _main.NavigateTo("Drivers"));
        }
        catch (OperationCanceledException)
        {
            SmartProgress.Visibility = Visibility.Collapsed;
            SmartTitle.Text = "Проверка отменена.";
        }
        catch (Exception ex)
        {
            SmartProgress.Visibility = Visibility.Collapsed;
            SmartTitle.Text = $"Не удалось завершить проверку: {ex.Message}";
        }
        finally
        {
            SmartScanBtn.IsEnabled = true;
            CancelSmartBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void AddResultChip(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Style = (Style)FindResource("SecondaryButton"),
            Margin = new Thickness(0, 0, 8, 8)
        };
        btn.Click += (_, _) => onClick();
        SmartResultsPanel.Children.Add(btn);
    }

    private void CancelSmart_Click(object sender, RoutedEventArgs e) => CancelRunning();

    public void CancelRunning()
    {
        try { _smartCts?.Cancel(); } catch { }
        _smartCts = null;
    }

    private void Card_Programs(object sender, MouseButtonEventArgs e) => _main.NavigateTo("Programs");
    private void Card_Quarantine(object sender, MouseButtonEventArgs e) => _main.NavigateTo("Quarantine");
    private void Card_Backups(object sender, MouseButtonEventArgs e) => _main.NavigateTo("Quarantine");
    private void Card_RecycleBin(object sender, MouseButtonEventArgs e) => _main.NavigateTo("Cleanup");
    private void OpenJournal_Click(object sender, RoutedEventArgs e) => _main.NavigateTo("Journal");
}
