using Atlas.Core.Native;
using Atlas.Core.Storage;
using System.Windows;
using System.Windows.Controls;

namespace Atlas.App.Views;

public sealed class QuarantineRowVm
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Reason { get; init; } = "";
    public string OriginalPath { get; init; } = "";
    public string SizeFormatted { get; init; } = "";
}

public sealed class BackupRowVm
{
    public string Id { get; init; } = "";
    public string ProgramName { get; init; } = "";
    public string CreatedText { get; init; } = "";
    public string SizeFormatted { get; init; } = "";
    public string FolderPath { get; init; } = "";
}

public partial class QuarantineView : UserControl
{
    private readonly MainWindow _main;
    private string _tab = "Quarantine";

    public QuarantineView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Refresh();
    }

    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _tab = tag;
            Refresh();
        }
    }

    public void Refresh()
    {
        QuarantineList.Visibility = Visibility.Collapsed;
        BackupsList.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        PurgeAllBtn.Visibility = _tab == "Quarantine" ? Visibility.Visible : Visibility.Collapsed;

        var qRaw = _main.Services.Quarantine.ListItems();
        var bRaw = _main.Services.Backups.ListBackups();
        TabQuarantine.Content = qRaw.Count > 0 ? $"Карантин ({qRaw.Count})" : "Карантин";
        TabBackups.Content = bRaw.Count > 0 ? $"Копии настроек ({bRaw.Count})" : "Копии настроек";

        if (_tab == "Quarantine")
        {
            var items = qRaw
                .Select(i => new QuarantineRowVm
                {
                    Id = i.Id,
                    DisplayName = i.DisplayName,
                    Reason = $"{i.QuarantinedAt:dd.MM.yyyy HH:mm}  •  {i.Reason}",
                    OriginalPath = i.OriginalPath,
                    SizeFormatted = PortablePaths.FormatBytes(i.SizeBytes)
                }).ToList();

            PurgeAllBtn.IsEnabled = items.Count > 0;
            if (items.Count == 0)
            {
                EmptyPanel.Visibility = Visibility.Visible;
                EmptyText.Text = "Карантин пуст.";
            }
            else
            {
                QuarantineList.ItemsSource = items;
                QuarantineList.Visibility = Visibility.Visible;
            }
        }
        else
        {
            var backups = bRaw
                .Select(b => new BackupRowVm
                {
                    Id = b.Id,
                    ProgramName = b.ProgramName,
                    CreatedText = $"Создана {b.CreatedAt:dd.MM.yyyy HH:mm}  •  элементов: {b.Entries.Count}",
                    SizeFormatted = PortablePaths.FormatBytes(b.TotalSizeBytes),
                    FolderPath = b.FolderPath
                }).ToList();

            if (backups.Count == 0)
            {
                EmptyPanel.Visibility = Visibility.Visible;
                EmptyText.Text = "Сохранённых копий настроек пока нет. Их можно создавать в карточке любой программы.";
            }
            else
            {
                BackupsList.ItemsSource = backups;
                BackupsList.Visibility = Visibility.Visible;
            }
        }

        _main.RefreshQuarantineBadge();
    }

    private async void RestoreQuarantine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            var res = await _main.Services.Quarantine.RestoreAsync(id);
            _main.ShowToast(res.Message);
            Refresh();
        }
    }

    private async void DeleteQuarantine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        if (!ConfirmDialog.Ask(_main, "Удалить из карантина навсегда?", "Восстановить объект после этого будет невозможно.", "Удалить навсегда", isDanger: true))
            return;

        var res = await _main.Services.Quarantine.DeletePermanentlyAsync(id);
        _main.ShowToast(res.Message);
        Refresh();
    }

    private async void PurgeAll_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDialog.Ask(_main, "Очистить весь карантин?", "Все объекты внутри карантина будут удалены навсегда.", "Очистить", isDanger: true))
            return;

        var res = await _main.Services.Quarantine.PurgeAllAsync();
        _main.ShowToast(res.Message);
        Refresh();
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
        {
            var res = await _main.Services.Backups.RestoreBackupAsync(id, overwriteExisting: false);
            _main.ShowToast(res.Message);
        }
    }

    private void OpenBackupFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
            Win32Interop.RevealInExplorer(path);
    }

    private async void DeleteBackup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string id) return;
        if (!ConfirmDialog.Ask(_main, "Удалить копию настроек?", "Копия будет удалена из папки data/backups.", "Удалить", isDanger: true))
            return;

        var res = await _main.Services.Backups.DeleteBackupAsync(id);
        _main.ShowToast(res.Message);
        Refresh();
    }

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        Win32Interop.RevealInExplorer(_main.Services.Paths.DataDir);
    }
}
