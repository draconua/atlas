using Atlas.Core.Services;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;

namespace Atlas.App.Views;

public partial class DriversView : UserControl
{
    private readonly MainWindow _main;
    private string _activeTab = "Problems";
    private List<DeviceDriverInfo> _problemDevices = [];
    private List<DeviceDriverInfo> _allDevices = [];
    private List<DriverUpdateItem> _updates = [];
    private CancellationTokenSource? _cts;

    public DriversView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_problemDevices.Count == 0) await ScanDevicesAsync(onlyProblems: true);
        };
    }

    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            _activeTab = tag;
            PrimaryActionBtn.Content = tag == "Updates" ? "Найти обновления" : "Проверить устройства";
            InstallUpdatesBtn.Visibility = tag == "Updates" ? Visibility.Visible : Visibility.Collapsed;
            RenderActiveTab();
        }
    }

    private void RenderActiveTab()
    {
        DevicesList.Visibility = Visibility.Collapsed;
        UpdatesList.Visibility = Visibility.Collapsed;
        EmptyText.Visibility = Visibility.Collapsed;

        if (_activeTab == "Updates")
        {
            if (_updates.Count == 0)
            {
                EmptyText.Visibility = Visibility.Visible;
                EmptyText.Text = "Нажмите «Найти обновления», чтобы проверить официальные драйверы через Центр обновления Windows.";
            }
            else
            {
                UpdatesList.ItemsSource = null;
                UpdatesList.ItemsSource = _updates;
                UpdatesList.Visibility = Visibility.Visible;
            }
            UpdateInstallButton();
            return;
        }

        var list = _activeTab == "Problems" ? _problemDevices : _allDevices;
        if (list.Count == 0)
        {
            EmptyText.Visibility = Visibility.Visible;
            EmptyText.Text = _activeTab == "Problems"
                ? "Проблемных устройств не обнаружено — все драйверы работают нормально."
                : "Нажмите «Проверить устройства», чтобы загрузить полный список оборудования.";
        }
        else
        {
            DevicesList.ItemsSource = list;
            DevicesList.Visibility = Visibility.Visible;
        }
    }

    private async void PrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == "Updates")
            await SearchUpdatesAsync();
        else
            await ScanDevicesAsync(_activeTab == "Problems");
    }

    private async Task ScanDevicesAsync(bool onlyProblems)
    {
        CancelRunning();
        _cts = new CancellationTokenSource();
        ShowBusy(onlyProblems ? "Проверка устройств на ошибки..." : "Загрузка всех устройств...");

        try
        {
            var found = await _main.Services.Drivers.ScanDevicesAsync(onlyProblems, _cts.Token);
            if (onlyProblems) _problemDevices = found;
            else _allDevices = found;
            RenderActiveTab();
        }
        catch (OperationCanceledException) { }
        finally
        {
            HideBusy();
        }
    }

    private async Task SearchUpdatesAsync()
    {
        CancelRunning();
        _cts = new CancellationTokenSource();
        ShowBusy("Проверка официальных обновлений драйверов в Центре обновления Windows (может занять до 30 сек)...");

        try
        {
            var (items, error) = await _main.Services.Drivers.SearchDriverUpdatesAsync(_cts.Token);
            _updates = items;
            RenderActiveTab();
            if (!string.IsNullOrEmpty(error))
                _main.ShowToast(error);
            else if (items.Count == 0)
                _main.ShowToast("Новых официальных обновлений драйверов не найдено.");
        }
        finally
        {
            HideBusy();
        }
    }

    private void UpdateCheck_Click(object sender, RoutedEventArgs e) => UpdateInstallButton();

    private void UpdateInstallButton()
    {
        int sel = _updates.Count(u => u.IsSelected);
        InstallUpdatesBtn.IsEnabled = sel > 0;
        InstallUpdatesBtn.Content = sel > 0 ? $"Установить обновления ({sel})" : "Установить выбранные обновления";
    }

    private async void InstallUpdates_Click(object sender, RoutedEventArgs e)
    {
        var ids = _updates.Where(u => u.IsSelected).Select(u => u.UpdateId).ToList();
        if (ids.Count == 0) return;

        ShowBusy("Загрузка и установка драйверов...");
        var progress = new Progress<string>(msg => StatusText.Text = msg);
        var res = await _main.Services.Drivers.InstallDriverUpdatesAsync(ids, progress);
        HideBusy();
        _main.ShowToast(res.Message);
        if (res.Success) await SearchUpdatesAsync();
    }

    private async void InstallInf_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Выберите файл драйвера (.inf)",
            Filter = "Файлы драйверов (*.inf)|*.inf"
        };
        if (dlg.ShowDialog() != true) return;

        ShowBusy("Установка локального драйвера...");
        var res = await _main.Services.Drivers.InstallInfDriverAsync(dlg.FileName);
        HideBusy();
        _main.ShowToast(res.Message);
        if (res.Success) await ScanDevicesAsync(onlyProblems: true);
    }

    private async void ExportDrivers_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Выберите папку для сохранения копии всех драйверов" };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

        ShowBusy("Сохранение резервной копии драйверов...");
        var res = await _main.Services.Drivers.ExportDriversBackupAsync(dlg.FolderName);
        HideBusy();
        _main.ShowToast(res.Message);
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        ShowBusy("Повторное обнаружение оборудования...");
        var res = await _main.Services.Drivers.RescanHardwareAsync();
        HideBusy();
        _main.ShowToast(res.Message);
        if (res.Success) await ScanDevicesAsync(onlyProblems: _activeTab == "Problems");
    }

    private void ShowBusy(string text)
    {
        StatusText.Text = text;
        StatusBanner.Visibility = Visibility.Visible;
        PrimaryActionBtn.IsEnabled = false;
    }

    private void HideBusy()
    {
        StatusBanner.Visibility = Visibility.Collapsed;
        PrimaryActionBtn.IsEnabled = true;
    }

    public void CancelRunning()
    {
        try { _cts?.Cancel(); } catch { }
    }
}
