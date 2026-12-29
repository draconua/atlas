using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Atlas.App.Views;

public partial class DriversView : UserControl
{
    private readonly MainWindow _main;
    private string _activeTab = "Problems";
    private List<DeviceDriverInfo> _problemDevices = [];
    private List<DeviceDriverInfo> _allDevices = [];
    private List<DriverUpdateItem> _updates = [];
    private List<DriverStorePackage> _storePackages = [];
    private bool _problemsLoaded;
    private bool _allLoaded;
    private bool _updatesLoaded;
    private bool _storeLoaded;
    private bool _isMutating;
    private CancellationTokenSource? _cts;

    public DriversView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (!_problemsLoaded)
                await ScanDevicesAsync(onlyProblems: true);
        };
    }

    private async void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isMutating) return;
        if (sender is not RadioButton rb || rb.Tag is not string tag) return;

        _activeTab = tag;
        InstallUpdatesBtn.Visibility = tag == "Updates" ? Visibility.Visible : Visibility.Collapsed;
        RescanBtn.Visibility = tag == "Store" ? Visibility.Collapsed : Visibility.Visible;
        SelectOldDriversBtn.Visibility = tag == "Store" ? Visibility.Visible : Visibility.Collapsed;
        ClearOldDriversBtn.Visibility = tag == "Store" ? Visibility.Visible : Visibility.Collapsed;
        DeleteDriversBtn.Visibility = tag == "Store" ? Visibility.Visible : Visibility.Collapsed;
        RenderActiveTab();

        // Auto-load each tab on first open without extra clicks
        if (tag == "Problems" && !_problemsLoaded)
            await ScanDevicesAsync(onlyProblems: true);
        else if (tag == "All" && !_allLoaded)
            await ScanDevicesAsync(onlyProblems: false);
        else if (tag == "Updates" && !_updatesLoaded)
            await SearchUpdatesAsync();
        else if (tag == "Store" && !_storeLoaded)
            await ScanDriverStoreAsync();
    }

    private void RenderActiveTab()
    {
        DevicesList.Visibility = Visibility.Collapsed;
        UpdatesList.Visibility = Visibility.Collapsed;
        DriverStoreList.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        FixAllBtn.Visibility = _activeTab == "Problems" && _problemDevices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_activeTab == "Store")
        {
            int oldCount = _storePackages.Count(p => p.IsSuperseded && !p.InUse);
            long oldBytes = _storePackages.Where(p => p.IsSuperseded && !p.InUse).Sum(p => p.SizeBytes);
            TabStore.Content = oldCount > 0 ? $"Старые копии ({oldCount})" : "Старые копии";
            SubtitleText.Text = _storeLoaded
                ? (oldCount > 0
                    ? $"Пакетов: {_storePackages.Count} · устаревших: {oldCount} ({PortablePaths.FormatBytes(oldBytes)})"
                    : $"Пакетов: {_storePackages.Count} · устаревших копий нет")
                : "Чтение хранилища драйверов...";

            if (_storePackages.Count == 0)
            {
                EmptyPanel.Visibility = Visibility.Visible;
                EmptyText.Text = _storeLoaded ? "Сторонних пакетов драйверов не найдено." : "Загрузка...";
            }
            else
            {
                DriverStoreList.ItemsSource = _storePackages;
                DriverStoreList.Visibility = Visibility.Visible;
            }
            UpdateDeleteDriversButton();
            return;
        }

        if (_activeTab == "Updates")
        {
            TabUpdates.Content = _updates.Count > 0 ? $"Обновления ({_updates.Count})" : "Обновления";
            SubtitleText.Text = _updatesLoaded
                ? (_updates.Count > 0 ? $"Доступно обновлений: {_updates.Count}" : "Новых драйверов в Центре обновления Windows нет")
                : "Поиск обновлений...";

            if (_updates.Count == 0)
            {
                EmptyPanel.Visibility = Visibility.Visible;
                EmptyText.Text = _updatesLoaded ? "Обновлений не найдено." : "Загрузка...";
            }
            else
            {
                UpdatesList.ItemsSource = _updates;
                UpdatesList.Visibility = Visibility.Visible;
            }
            UpdateInstallButton();
            return;
        }

        var list = _activeTab == "Problems" ? _problemDevices : _allDevices;
        bool loaded = _activeTab == "Problems" ? _problemsLoaded : _allLoaded;

        TabProblems.Content = _problemDevices.Count > 0 ? $"Проблемные ({_problemDevices.Count})" : "Проблемные";
        SubtitleText.Text = _activeTab == "Problems"
            ? (loaded ? (_problemDevices.Count > 0 ? $"Устройств с ошибками: {_problemDevices.Count}" : "Все устройства работают нормально") : "Проверка...")
            : (loaded ? $"Всего устройств: {_allDevices.Count}" : "Загрузка...");

        if (list.Count == 0)
        {
            EmptyPanel.Visibility = Visibility.Visible;
            EmptyText.Text = !loaded
                ? "Загрузка..."
                : (_activeTab == "Problems" ? "Проблемных устройств нет — все драйверы в порядке." : "Устройства не найдены.");
        }
        else
        {
            DevicesList.ItemsSource = list;
            DevicesList.Visibility = Visibility.Visible;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == "Updates")
            await SearchUpdatesAsync();
        else if (_activeTab == "Store")
            await ScanDriverStoreAsync();
        else
            await ScanDevicesAsync(_activeTab == "Problems");
    }

    private async Task ScanDriverStoreAsync()
    {
        CancelRunning();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ShowBusy("Сканирование сохранённых копий драйверов...");

        try
        {
            var (packages, error) = await _main.Services.Drivers.ScanDriverStoreAsync(cts.Token);
            if (!ReferenceEquals(_cts, cts)) return;

            _storePackages = packages;
            _storeLoaded = string.IsNullOrEmpty(error);
            RenderActiveTab();
            if (!string.IsNullOrEmpty(error))
                _main.ShowToast(error);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_cts, cts)) HideBusy();
        }
    }

    private void SelectOldDrivers_Click(object sender, RoutedEventArgs e)
    {
        int count = 0;
        foreach (var p in _storePackages)
        {
            bool pick = p.IsSuperseded && !p.InUse;
            p.IsSelected = pick;
            if (pick) count++;
        }
        UpdateDeleteDriversButton();
        if (count == 0)
            _main.ShowToast("Устаревших копий драйверов не найдено.");
    }

    private void ClearOldDrivers_Click(object sender, RoutedEventArgs e)
    {
        foreach (var p in _storePackages) p.IsSelected = false;
        UpdateDeleteDriversButton();
    }

    private void StoreCheck_Click(object sender, RoutedEventArgs e) => UpdateDeleteDriversButton();

    private void StoreRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DriverStorePackage pkg || !pkg.CanDelete) return;
        if (IsClickInsideButtonBase(e.OriginalSource as DependencyObject, fe)) return;
        pkg.IsSelected = !pkg.IsSelected;
        UpdateDeleteDriversButton();
        e.Handled = true;
    }

    private void UpdateRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not DriverUpdateItem item) return;
        if (IsClickInsideButtonBase(e.OriginalSource as DependencyObject, fe)) return;
        item.IsSelected = !item.IsSelected;
        UpdateInstallButton();
        e.Handled = true;
    }

    private static bool IsClickInsideButtonBase(DependencyObject? src, DependencyObject stopAt)
    {
        while (src is not null && !ReferenceEquals(src, stopAt))
        {
            if (src is ButtonBase) return true;
            src = src is Visual ? VisualTreeHelper.GetParent(src) : LogicalTreeHelper.GetParent(src);
        }
        return false;
    }

    private void UpdateDeleteDriversButton()
    {
        var selected = _storePackages.Where(p => p.IsSelected && p.CanDelete).ToList();
        long size = selected.Sum(p => p.SizeBytes);
        DeleteDriversBtn.IsEnabled = selected.Count > 0 && !_isMutating;
        DeleteDriversBtn.Content = selected.Count > 0
            ? $"Удалить ({selected.Count} · {PortablePaths.FormatBytes(size)})"
            : "Удалить выбранные";
    }

    private async void DeleteDrivers_Click(object sender, RoutedEventArgs e)
    {
        if (_isMutating) return;
        var selected = _storePackages.Where(p => p.IsSelected && p.CanDelete).ToList();
        if (selected.Count == 0) return;

        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Для удаления старых копий драйверов нужны права администратора.");
            return;
        }

        long totalBytes = selected.Sum(p => p.SizeBytes);
        var listPreview = string.Join("\n", selected.Select(p => $"• {p.OriginalName} ({p.PublishedName}) — {p.VersionText} · {p.SizeFormatted}"));
        if (!ConfirmDialog.Ask(
                _main,
                "Удалить выбранные копии драйверов?",
                $"Будет удалено пакетов: {selected.Count} ({PortablePaths.FormatBytes(totalBytes)}). Активные драйверы устройств не затрагиваются.\n\n{listPreview}",
                "Удалить копии",
                isDanger: true))
        {
            return;
        }

        CancelRunning();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _isMutating = true;
        UpdateDeleteDriversButton();
        ShowBusy("Удаление старых копий драйверов...");
        var progress = new Progress<string>(msg => StatusText.Text = msg);

        try
        {
            var res = await _main.Services.Drivers.DeleteDriverPackagesAsync(selected, progress, cts.Token);
            if (ReferenceEquals(_cts, cts)) HideBusy();
            _main.ShowToast(res.Message);
            _isMutating = false;
            await ScanDriverStoreAsync();
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_cts, cts)) HideBusy();
        }
        finally
        {
            _isMutating = false;
            UpdateDeleteDriversButton();
        }
    }

    private async Task ScanDevicesAsync(bool onlyProblems)
    {
        CancelRunning();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ShowBusy(onlyProblems ? "Проверка устройств..." : "Загрузка списка устройств...");

        try
        {
            var found = await _main.Services.Drivers.ScanDevicesAsync(onlyProblems, cts.Token);
            if (!ReferenceEquals(_cts, cts)) return;

            if (onlyProblems) { _problemDevices = found; _problemsLoaded = true; }
            else { _allDevices = found; _allLoaded = true; }
            RenderActiveTab();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_cts, cts)) HideBusy();
        }
    }

    private async Task SearchUpdatesAsync()
    {
        CancelRunning();
        var cts = new CancellationTokenSource();
        _cts = cts;
        ShowBusy("Поиск драйверов в Центре обновления Windows...");

        try
        {
            var (items, error) = await _main.Services.Drivers.SearchDriverUpdatesAsync(cts.Token);
            if (!ReferenceEquals(_cts, cts)) return;

            _updates = items;
            _updatesLoaded = string.IsNullOrEmpty(error);
            RenderActiveTab();
            if (!string.IsNullOrEmpty(error))
                _main.ShowToast(error);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) HideBusy();
        }
    }

    private async void FixSingleDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not DeviceDriverInfo device) return;
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Для действия с «{device.Name}» нужны права администратора.");
            return;
        }

        if (_isMutating) return;
        CancelRunning();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _isMutating = true;
        ShowBusy($"Подбор и установка драйвера для «{device.Name}»...");
        var progress = new Progress<string>(msg => StatusText.Text = msg);

        try
        {
            var res = await _main.Services.Drivers.TryInstallDriverForDeviceAsync(device, progress, cts.Token);
            if (ReferenceEquals(_cts, cts)) HideBusy();
            _main.ShowToast(res.Message);
            _isMutating = false;
            await ScanDevicesAsync(onlyProblems: true);
            if (_allLoaded) await ScanDevicesAsync(onlyProblems: false);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_cts, cts)) HideBusy();
        }
        finally
        {
            _isMutating = false;
        }
    }

    private async void FixAll_Click(object sender, RoutedEventArgs e)
    {
        if (_problemDevices.Count == 0 || _isMutating) return;
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Для автоматической установки драйверов нужны права администратора.");
            return;
        }

        CancelRunning();
        var cts = new CancellationTokenSource();
        _cts = cts;
        _isMutating = true;
        ShowBusy("Установка драйверов для проблемных устройств...");
        var progress = new Progress<string>(msg => StatusText.Text = msg);

        try
        {
            var res = await _main.Services.Drivers.TryFixAllProblemDevicesAsync(_problemDevices, progress, cts.Token);
            if (ReferenceEquals(_cts, cts)) HideBusy();
            _main.ShowToast(res.Message);
            _isMutating = false;
            await ScanDevicesAsync(onlyProblems: true);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_cts, cts)) HideBusy();
        }
        finally
        {
            _isMutating = false;
        }
    }

    private void CopyHwId_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is DeviceDriverInfo device)
        {
            Clipboard.SetText(device.PrimaryHardwareId);
            _main.ShowToast($"Код скопирован: {device.PrimaryHardwareId}");
        }
    }

    private void UpdateCheck_Click(object sender, RoutedEventArgs e) => UpdateInstallButton();

    private void UpdateInstallButton()
    {
        int sel = _updates.Count(u => u.IsSelected);
        InstallUpdatesBtn.IsEnabled = sel > 0;
        InstallUpdatesBtn.Content = sel > 0 ? $"Установить ({sel})" : "Установить выбранные";
    }

    private async void InstallUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Для установки обновлений драйверов нужны права администратора.");
            return;
        }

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
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Для установки файла драйвера (.inf) нужны права администратора.");
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Выберите файл драйвера (.inf)",
            Filter = "Файлы драйверов (*.inf)|*.inf"
        };
        if (dlg.ShowDialog() != true) return;

        ShowBusy("Установка драйвера...");
        var res = await _main.Services.Drivers.InstallInfDriverAsync(dlg.FileName);
        HideBusy();
        _main.ShowToast(res.Message);
        if (res.Success) await ScanDevicesAsync(onlyProblems: true);
    }

    private async void ExportDrivers_Click(object sender, RoutedEventArgs e)
    {
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Для сохранения копии драйверов нужны права администратора.");
            return;
        }

        var dlg = new OpenFolderDialog { Title = "Папка для копии драйверов" };
        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

        ShowBusy("Сохранение копии драйверов...");
        var res = await _main.Services.Drivers.ExportDriversBackupAsync(dlg.FolderName);
        HideBusy();
        _main.ShowToast(res.Message);
    }

    private async void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin("Для повторного обнаружения оборудования нужны права администратора.");
            return;
        }

        ShowBusy("Перепроверка оборудования...");
        var res = await _main.Services.Drivers.RescanHardwareAsync();
        HideBusy();
        _main.ShowToast(res.Message);
        if (res.Success) await ScanDevicesAsync(onlyProblems: _activeTab == "Problems");
    }

    private void ShowBusy(string text)
    {
        StatusText.Text = text;
        StatusBanner.Visibility = Visibility.Visible;
        RefreshBtn.IsEnabled = false;
        FixAllBtn.IsEnabled = false;
        StopBtn.Visibility = Visibility.Visible;
    }

    private void HideBusy()
    {
        _cts = null;
        StatusBanner.Visibility = Visibility.Collapsed;
        RefreshBtn.IsEnabled = true;
        FixAllBtn.IsEnabled = true;
        StopBtn.Visibility = Visibility.Collapsed;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => CancelRunning();

    public void CancelRunning()
    {
        try { _cts?.Cancel(); } catch { }
    }
}
