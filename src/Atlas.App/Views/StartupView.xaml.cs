using Atlas.App.Helpers;
using Atlas.Core.Native;
using Atlas.Core.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Atlas.App.Views;

public sealed class StartupRowVm
{
    public StartupItem Item { get; }
    public ImageSource? Icon { get; set; }
    public string Name => Item.Name;
    public string Command => Item.Command;
    public string ExecutablePath => Item.ExecutablePath;
    public string SourceLabel => Item.SourceLabel;
    public bool IsEnabled
    {
        get => Item.IsEnabled;
        set => Item.IsEnabled = value;
    }

    public StartupRowVm(StartupItem item) => Item = item;
}

public sealed class ScheduledTaskRowVm
{
    public ScheduledTaskItem Task { get; }
    public ImageSource? Icon { get; set; }
    public string Name => Task.Name;
    public string Command => Task.Command;
    public string ExecutablePath => Task.ExecutablePath;
    public string TriggerLabel => Task.TriggerLabel;
    public bool IsEnabled
    {
        get => Task.IsEnabled;
        set => Task.IsEnabled = value;
    }

    public ScheduledTaskRowVm(ScheduledTaskItem task) => Task = task;
}

public sealed class ServiceRowVm
{
    public ServiceEntryItem Service { get; }
    public ImageSource? Icon { get; set; }
    public string DisplayName => Service.DisplayName;
    public string StartModeLabel => Service.StartModeLabel;
    public string SummaryLine => Service.SummaryLine;
    public string ExecutablePath => Service.ExecutablePath;
    public bool IsAutoStart => Service.IsAutoStart;
    public bool CanToggle => Service.CanToggle;
    public Visibility RunningBadgeVisibility => Service.IsRunning ? Visibility.Visible : Visibility.Collapsed;

    public ServiceRowVm(ServiceEntryItem service) => Service = service;
}

public sealed class ContextMenuRowVm
{
    public ContextMenuItem Item { get; }
    public ImageSource? Icon { get; set; }
    public string Name => Item.Name;
    public string ScopeLabel => Item.ScopeLabel;
    public string KindLabel => Item.KindLabel;
    public string TargetPath => Item.TargetPath;
    public string SourceSummary => Item.SourceSummary;
    public bool IsEnabled => Item.IsEnabled;
    public bool CanToggle => Item.CanToggle;
    public Visibility MissingBadgeVisibility => Item.IsMissingTarget ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveBrokenVisibility => Item.CanRemoveBroken ? Visibility.Visible : Visibility.Collapsed;

    public ContextMenuRowVm(ContextMenuItem item) => Item = item;
}

public partial class StartupView : UserControl
{
    private readonly MainWindow _main;
    private string _activeTab = "Classic";
    private List<StartupRowVm> _allClassic = [];
    private List<ScheduledTaskRowVm> _allTasks = [];
    private List<ServiceRowVm> _allServices = [];
    private List<ContextMenuRowVm> _allContextMenus = [];
    private bool _classicLoaded;
    private bool _tasksLoaded;
    private bool _servicesLoaded;
    private bool _contextMenusLoaded;

    public StartupView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (!_classicLoaded) await LoadClassicAsync();
        };
    }

    private async void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is not RadioButton rb || rb.Tag is not string tag) return;

        _activeTab = tag;
        StartupList.Visibility = tag == "Classic" ? Visibility.Visible : Visibility.Collapsed;
        TasksList.Visibility = tag == "Tasks" ? Visibility.Visible : Visibility.Collapsed;
        ServicesList.Visibility = tag == "Services" ? Visibility.Visible : Visibility.Collapsed;
        ContextMenuList.Visibility = tag == "ContextMenu" ? Visibility.Visible : Visibility.Collapsed;
        HideMicrosoftCheck.Visibility = tag is "Services" or "ContextMenu" ? Visibility.Visible : Visibility.Collapsed;

        if (tag == "Classic" && !_classicLoaded)
            await LoadClassicAsync();
        else if (tag == "Tasks" && !_tasksLoaded)
            await LoadTasksAsync();
        else if (tag == "Services" && !_servicesLoaded)
            await LoadServicesAsync();
        else if (tag == "ContextMenu" && !_contextMenusLoaded)
            await LoadContextMenusAsync();
        else
            ApplyFilter();
    }

    private async Task LoadClassicAsync()
    {
        var items = await _main.Services.Startup.LoadItemsAsync();
        var rows = items.Select(i => new StartupRowVm(i)).ToList();

        _ = Task.Run(() =>
        {
            foreach (var r in rows)
                r.Icon = IconLoader.GetIcon(r.ExecutablePath, 0, false);
            Dispatcher.BeginInvoke(() => StartupList.Items.Refresh());
        });

        _allClassic = rows;
        _classicLoaded = true;
        if (_activeTab == "Classic") ApplyFilter();
    }

    private async Task LoadTasksAsync()
    {
        LoadingText.Text = "Загрузка задач планировщика...";
        LoadingOverlay.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        try
        {
            var items = await _main.Services.Startup.LoadScheduledStartupTasksAsync();
            var rows = items.Select(i => new ScheduledTaskRowVm(i)).ToList();

            _ = Task.Run(() =>
            {
                foreach (var r in rows)
                    r.Icon = IconLoader.GetIcon(r.ExecutablePath, 0, false);
                Dispatcher.BeginInvoke(() => TasksList.Items.Refresh());
            });

            _allTasks = rows;
            _tasksLoaded = true;
            TabTasks.Content = rows.Count > 0 ? $"Планировщик задач ({rows.Count})" : "Планировщик задач";
        }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            if (_activeTab == "Tasks") ApplyFilter();
        }
    }

    private async Task LoadServicesAsync()
    {
        LoadingText.Text = "Загрузка служб Windows...";
        LoadingOverlay.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        try
        {
            var items = await _main.Services.Startup.LoadServicesAsync();
            var rows = items.Select(i => new ServiceRowVm(i)).ToList();

            _ = Task.Run(() =>
            {
                foreach (var r in rows)
                    r.Icon = IconLoader.GetIcon(r.ExecutablePath, 0, false);
                Dispatcher.BeginInvoke(() => ServicesList.Items.Refresh());
            });

            _allServices = rows;
            _servicesLoaded = true;
            int thirdParty = rows.Count(r => !r.Service.IsMicrosoft);
            TabServices.Content = thirdParty > 0 ? $"Службы программ ({thirdParty})" : "Службы программ";
        }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            if (_activeTab == "Services") ApplyFilter();
        }
    }

    private async Task LoadContextMenusAsync()
    {
        LoadingText.Text = "Чтение пунктов меню правой кнопки...";
        LoadingOverlay.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        try
        {
            var items = await _main.Services.ContextMenus.LoadItemsAsync();
            var rows = items.Select(i => new ContextMenuRowVm(i)).ToList();

            _ = Task.Run(() =>
            {
                foreach (var r in rows)
                    r.Icon = IconLoader.GetIcon(r.TargetPath, 0, false);
                Dispatcher.BeginInvoke(() => ContextMenuList.Items.Refresh());
            });

            _allContextMenus = rows;
            _contextMenusLoaded = true;
            int thirdParty = rows.Count(r => !r.Item.IsMicrosoft);
            TabContextMenu.Content = thirdParty > 0 ? $"Меню ПКМ ({thirdParty})" : "Меню ПКМ";
        }
        finally
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            if (_activeTab == "ContextMenu") ApplyFilter();
        }
    }

    private void ApplyFilter()
    {
        var q = (SearchBox.Text ?? "").Trim();
        bool hideMs = HideMicrosoftCheck.IsChecked == true;

        switch (_activeTab)
        {
            case "Tasks":
            {
                var filtered = string.IsNullOrEmpty(q)
                    ? _allTasks
                    : _allTasks.Where(r =>
                        r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.Command.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
                TasksList.ItemsSource = filtered;
                EmptyText.Text = _tasksLoaded ? "Сторонних задач автозапуска не найдено." : "Загрузка...";
                EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                SubtitleText.Text = $"Скрытый автозапуск (Планировщик задач): {_allTasks.Count}";
                break;
            }
            case "Services":
            {
                IEnumerable<ServiceRowVm> src = _allServices;
                if (hideMs) src = src.Where(r => !r.Service.IsMicrosoft);
                if (!string.IsNullOrEmpty(q))
                {
                    src = src.Where(r =>
                        r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.Service.ServiceName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.SummaryLine.Contains(q, StringComparison.OrdinalIgnoreCase));
                }
                var filtered = src.ToList();
                ServicesList.ItemsSource = filtered;
                EmptyText.Text = _servicesLoaded ? "Подходящих служб не найдено." : "Загрузка...";
                EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                int autoCount = filtered.Count(f => f.IsAutoStart);
                SubtitleText.Text = $"Показано служб: {filtered.Count} · в автозапуске: {autoCount}";
                break;
            }
            case "ContextMenu":
            {
                IEnumerable<ContextMenuRowVm> src = _allContextMenus;
                if (hideMs) src = src.Where(r => !r.Item.IsMicrosoft);
                if (!string.IsNullOrEmpty(q))
                {
                    src = src.Where(r =>
                        r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.SourceSummary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.ScopeLabel.Contains(q, StringComparison.OrdinalIgnoreCase));
                }
                var filtered = src.ToList();
                ContextMenuList.ItemsSource = filtered;
                EmptyText.Text = _contextMenusLoaded ? "Пунктов меню не найдено." : "Загрузка...";
                EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                int broken = filtered.Count(f => f.Item.IsMissingTarget);
                SubtitleText.Text = broken > 0
                    ? $"Пунктов меню ПКМ: {filtered.Count} · с битым путём: {broken}"
                    : $"Пунктов меню ПКМ: {filtered.Count}";
                break;
            }
            default:
            {
                var filtered = string.IsNullOrEmpty(q)
                    ? _allClassic
                    : _allClassic.Where(r =>
                        r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        r.Command.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
                StartupList.ItemsSource = filtered;
                EmptyText.Text = _classicLoaded ? "Записей автозагрузки не найдено." : "Загрузка...";
                EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                SubtitleText.Text = $"Обычная автозагрузка: {_allClassic.Count}";
                break;
            }
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void HideMicrosoft_Click(object sender, RoutedEventArgs e) => ApplyFilter();

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _ = _activeTab switch
        {
            "Tasks" => LoadTasksAsync(),
            "Services" => LoadServicesAsync(),
            "ContextMenu" => LoadContextMenusAsync(),
            _ => LoadClassicAsync()
        };
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is StartupRowVm vm)
            ToggleClassicItem(vm);
    }

    private void ToggleTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is ScheduledTaskRowVm vm)
            ToggleTaskItem(vm);
    }

    private async void ToggleService_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is ServiceRowVm vm)
            await ToggleServiceModeAsync(vm);
    }

    private void ToggleCtx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is ContextMenuRowVm vm)
            ToggleContextMenuItem(vm);
    }

    private void ToggleClassicItem(StartupRowVm vm)
    {
        if (vm.Item.RequiresAdmin && !Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Запись «{vm.Name}» относится к системной автозагрузке.");
            StartupList.Items.Refresh();
            return;
        }
        var res = _main.Services.Startup.SetEnabled(vm.Item, !vm.IsEnabled);
        _main.ShowToast(res.Message);
        StartupList.Items.Refresh();
    }

    private void ToggleTaskItem(ScheduledTaskRowVm vm)
    {
        var res = _main.Services.Startup.SetScheduledTaskEnabled(vm.Task, !vm.IsEnabled);
        if (!res.Success && res.Message.Contains("администратора", StringComparison.OrdinalIgnoreCase) && !Win32Interop.IsElevated())
            _main.PromptAndRelaunchAsAdmin($"Задача «{vm.Name}» требует прав администратора.");
        else
            _main.ShowToast(res.Message);
        TasksList.Items.Refresh();
    }

    private async Task ToggleServiceModeAsync(ServiceRowVm vm)
    {
        if (vm.Service.IsMicrosoft)
        {
            _main.ShowToast("Встроенные службы Windows защищены от изменения.");
            ServicesList.Items.Refresh();
            return;
        }
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Для изменения режима запуска службы «{vm.DisplayName}» нужны права администратора.");
            ServicesList.Items.Refresh();
            return;
        }

        bool turnOnAuto = !vm.IsAutoStart;
        var res = await _main.Services.Startup.SetServiceStartModeAsync(vm.Service, turnOnAuto);
        _main.ShowToast(res.Message);
        ServicesList.Items.Refresh();
        ApplyFilter();
    }

    private async Task StartOrStopServiceAsync(ServiceRowVm vm, bool start)
    {
        if (vm.Service.IsMicrosoft) return;
        if (!Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Для управления службой «{vm.DisplayName}» нужны права администратора.");
            return;
        }
        var res = await _main.Services.Startup.StopOrStartServiceAsync(vm.Service, start);
        _main.ShowToast(res.Message);
        ServicesList.Items.Refresh();
    }

    private void ToggleContextMenuItem(ContextMenuRowVm vm)
    {
        if (vm.Item.IsMicrosoft)
        {
            _main.ShowToast("Встроенный пункт Windows защищён от изменения.");
            ContextMenuList.Items.Refresh();
            return;
        }
        if (vm.Item.RequiresAdmin && !Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Пункт меню «{vm.Name}» требует прав администратора.");
            ContextMenuList.Items.Refresh();
            return;
        }

        var res = _main.Services.ContextMenus.SetEnabled(vm.Item, !vm.IsEnabled);
        _main.ShowToast(res.Message);
        ContextMenuList.Items.Refresh();
    }

    private void RemoveBrokenCtx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ContextMenuRowVm vm) return;
        if (vm.Item.RequiresAdmin && !Win32Interop.IsElevated())
        {
            _main.PromptAndRelaunchAsAdmin($"Для удаления записи «{vm.Name}» нужны права администратора.");
            return;
        }
        if (!ConfirmDialog.Ask(
                _main,
                "Удалить битый пункт меню?",
                $"Пункт «{vm.Name}» указывает на несуществующий файл:\n{vm.TargetPath}\n\nУдалить его из меню правой кнопки?",
                "Удалить пункт",
                isDanger: true))
        {
            return;
        }

        var res = _main.Services.ContextMenus.RemoveBrokenEntry(vm.Item);
        _main.ShowToast(res.Message);
        if (res.Success)
        {
            _allContextMenus.Remove(vm);
            ApplyFilter();
        }
    }

    private void MenuToggleStartup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is StartupRowVm vm) ToggleClassicItem(vm);
    }

    private void MenuToggleTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ScheduledTaskRowVm vm) ToggleTaskItem(vm);
    }

    private async void MenuToggleServiceMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ServiceRowVm vm) await ToggleServiceModeAsync(vm);
    }

    private async void MenuStartService_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ServiceRowVm vm) await StartOrStopServiceAsync(vm, start: true);
    }

    private async void MenuStopService_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ServiceRowVm vm) await StartOrStopServiceAsync(vm, start: false);
    }

    private void MenuToggleCtx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ContextMenuRowVm vm) ToggleContextMenuItem(vm);
    }

    private void MenuOpenStartupFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string path) Win32Interop.RevealInExplorer(path);
    }

    private void MenuCopyCommand_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string cmd && !string.IsNullOrEmpty(cmd))
        {
            Clipboard.SetText(cmd);
            _main.ShowToast("Скопировано в буфер обмена.");
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
            Win32Interop.RevealInExplorer(path);
    }
}
