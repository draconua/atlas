using Atlas.App.Helpers;
using Atlas.Core.Native;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Atlas.App.Views;

public sealed class StartupRowVm : ObservableObject
{
    private ImageSource? _icon;

    public StartupItem Item { get; }
    public string Name => Item.Name;
    public string Initial { get; }
    public string Command => Item.Command;
    public string ExecutablePath => Item.ExecutablePath;
    public string SourceLabel => Item.SourceLabel;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
                OnPropertyChanged(nameof(FallbackIconVisibility));
        }
    }

    public Visibility FallbackIconVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;
    public bool IsEnabled => Item.IsEnabled;

    public StartupRowVm(StartupItem item)
    {
        Item = item;
        Initial = ProgramRowVm.ExtractMonogram(item.Name, 1);
    }

    public void NotifyStateChanged() => OnPropertyChanged(nameof(IsEnabled));
}

public sealed class ScheduledTaskRowVm : ObservableObject
{
    private ImageSource? _icon;

    public ScheduledTaskItem Task { get; }
    public string Name => Task.Name;
    public string Initial { get; }
    public string Command => Task.Command;
    public string ExecutablePath => Task.ExecutablePath;
    public string TriggerLabel => Task.TriggerLabel;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
                OnPropertyChanged(nameof(FallbackIconVisibility));
        }
    }

    public Visibility FallbackIconVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;
    public bool IsEnabled => Task.IsEnabled;

    public ScheduledTaskRowVm(ScheduledTaskItem task)
    {
        Task = task;
        Initial = ProgramRowVm.ExtractMonogram(task.Name, 1);
    }

    public void NotifyStateChanged() => OnPropertyChanged(nameof(IsEnabled));
}

public sealed class ServiceRowVm : ObservableObject
{
    private ImageSource? _icon;

    public ServiceEntryItem Service { get; }
    public string DisplayName => Service.DisplayName;
    public string Initial { get; }
    public string StartModeLabel => Service.StartModeLabel;
    public string SummaryLine => Service.SummaryLine;
    public string ExecutablePath => Service.ExecutablePath;
    public bool IsAutoStart => Service.IsAutoStart;
    public bool CanToggle => Service.CanToggle;
    public Visibility RunningBadgeVisibility => Service.IsRunning ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
                OnPropertyChanged(nameof(FallbackIconVisibility));
        }
    }

    public Visibility FallbackIconVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;

    public ServiceRowVm(ServiceEntryItem service)
    {
        Service = service;
        Initial = ProgramRowVm.ExtractMonogram(service.DisplayName, 1);
    }

    public void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(IsAutoStart));
        OnPropertyChanged(nameof(StartModeLabel));
        OnPropertyChanged(nameof(RunningBadgeVisibility));
    }
}

public sealed class ContextMenuRowVm : ObservableObject
{
    private ImageSource? _icon;

    public ContextMenuItem Item { get; }
    public string Name => Item.Name;
    public string Initial { get; }
    public string ScopeLabel => Item.ScopeLabel;
    public string KindLabel => Item.KindLabel;
    public string TargetPath => Item.TargetPath;
    public string SourceSummary => Item.SourceSummary;
    public bool IsEnabled => Item.IsEnabled;
    public bool CanToggle => Item.CanToggle;
    public Visibility MissingBadgeVisibility => Item.IsMissingTarget ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveBrokenVisibility => Item.CanRemoveBroken ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (SetProperty(ref _icon, value))
                OnPropertyChanged(nameof(FallbackIconVisibility));
        }
    }

    public Visibility FallbackIconVisibility => _icon is null ? Visibility.Visible : Visibility.Collapsed;

    public ContextMenuRowVm(ContextMenuItem item)
    {
        Item = item;
        Initial = ProgramRowVm.ExtractMonogram(item.Name, 1);
    }

    public void NotifyStateChanged() => OnPropertyChanged(nameof(IsEnabled));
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
    private bool _isToggling;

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

    private Task PopulateIconsAsync<TRow>(List<TRow> rows, Func<TRow, string> getPath, Action<TRow, ImageSource> setIcon)
    {
        return Task.Run(async () =>
        {
            var batch = new List<(TRow Row, ImageSource Icon)>(16);
            foreach (var r in rows)
            {
                var icon = IconLoader.GetIcon(getPath(r), 0, false);
                if (icon is not null) batch.Add((r, icon));
                if (batch.Count >= 16)
                {
                    var chunk = batch.ToArray();
                    batch.Clear();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        for (int i = 0; i < chunk.Length; i++)
                            setIcon(chunk[i].Row, chunk[i].Icon);
                    }, DispatcherPriority.Background);
                }
            }
            if (batch.Count > 0)
            {
                var chunk = batch.ToArray();
                await Dispatcher.InvokeAsync(() =>
                {
                    for (int i = 0; i < chunk.Length; i++)
                        setIcon(chunk[i].Row, chunk[i].Icon);
                }, DispatcherPriority.Background);
            }
        });
    }

    private async Task LoadClassicAsync()
    {
        var items = await _main.Services.Startup.LoadItemsAsync();
        var rows = items.Select(i => new StartupRowVm(i)).ToList();
        _allClassic = rows;
        _classicLoaded = true;
        if (_activeTab == "Classic") ApplyFilter();
        _ = PopulateIconsAsync(rows, r => r.ExecutablePath, (r, ic) => r.Icon = ic);
    }

    private async Task LoadTasksAsync()
    {
        LoadingText.Text = "Загрузка задач планировщика...";
        LoadingOverlay.Visibility = Visibility.Visible;
        EmptyPanel.Visibility = Visibility.Collapsed;
        try
        {
            var items = await _main.Services.Startup.LoadScheduledStartupTasksAsync();
            var rows = items.Select(i => new ScheduledTaskRowVm(i)).ToList();
            _allTasks = rows;
            _tasksLoaded = true;
            TabTasks.Content = rows.Count > 0 ? $"Планировщик задач ({rows.Count})" : "Планировщик задач";
            _ = PopulateIconsAsync(rows, r => r.ExecutablePath, (r, ic) => r.Icon = ic);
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
        EmptyPanel.Visibility = Visibility.Collapsed;
        try
        {
            var items = await _main.Services.Startup.LoadServicesAsync();
            var rows = items.Select(i => new ServiceRowVm(i)).ToList();
            _allServices = rows;
            _servicesLoaded = true;
            int thirdParty = rows.Count(r => !r.Service.IsMicrosoft);
            TabServices.Content = thirdParty > 0 ? $"Службы программ ({thirdParty})" : "Службы программ";
            _ = PopulateIconsAsync(rows, r => r.ExecutablePath, (r, ic) => r.Icon = ic);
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
        EmptyPanel.Visibility = Visibility.Collapsed;
        try
        {
            var items = await _main.Services.ContextMenus.LoadItemsAsync();
            var rows = items.Select(i => new ContextMenuRowVm(i)).ToList();
            _allContextMenus = rows;
            _contextMenusLoaded = true;
            int thirdParty = rows.Count(r => !r.Item.IsMicrosoft);
            TabContextMenu.Content = thirdParty > 0 ? $"Меню ПКМ ({thirdParty})" : "Меню ПКМ";
            _ = PopulateIconsAsync(rows, r => r.TargetPath, (r, ic) => r.Icon = ic);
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
                EmptyPanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
                EmptyPanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
                EmptyPanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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
                EmptyPanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is StartupRowVm vm)
            await ToggleClassicItemAsync(vm);
    }

    private async void ToggleTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is ScheduledTaskRowVm vm)
            await ToggleTaskItemAsync(vm);
    }

    private async void ToggleService_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is ServiceRowVm vm)
            await ToggleServiceModeAsync(vm);
    }

    private async void ToggleCtx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is ContextMenuRowVm vm)
            await ToggleContextMenuItemAsync(vm);
    }

    private async Task ToggleClassicItemAsync(StartupRowVm vm)
    {
        if (_isToggling) { vm.NotifyStateChanged(); return; }
        if (vm.Item.RequiresAdmin && !Win32Interop.IsElevated())
        {
            vm.NotifyStateChanged();
            _main.PromptAndRelaunchAsAdmin($"Запись «{vm.Name}» относится к системной автозагрузке.");
            return;
        }

        _isToggling = true;
        try
        {
            bool targetState = !vm.IsEnabled;
            var res = await Task.Run(() => _main.Services.Startup.SetEnabled(vm.Item, targetState));
            vm.NotifyStateChanged();
            _main.ShowToast(res.Message);
        }
        finally
        {
            _isToggling = false;
        }
    }

    private async Task ToggleTaskItemAsync(ScheduledTaskRowVm vm)
    {
        if (_isToggling) { vm.NotifyStateChanged(); return; }
        _isToggling = true;
        try
        {
            bool targetState = !vm.IsEnabled;
            var res = await Task.Run(() => _main.Services.Startup.SetScheduledTaskEnabled(vm.Task, targetState));
            vm.NotifyStateChanged();
            if (!res.Success && res.Message.Contains("администратора", StringComparison.OrdinalIgnoreCase) && !Win32Interop.IsElevated())
                _main.PromptAndRelaunchAsAdmin($"Задача «{vm.Name}» требует прав администратора.");
            else
                _main.ShowToast(res.Message);
        }
        finally
        {
            _isToggling = false;
        }
    }

    private async Task ToggleServiceModeAsync(ServiceRowVm vm)
    {
        if (_isToggling) { vm.NotifyStateChanged(); return; }
        if (vm.Service.IsMicrosoft)
        {
            vm.NotifyStateChanged();
            _main.ShowToast("Встроенные службы Windows защищены от изменения.");
            return;
        }
        if (!Win32Interop.IsElevated())
        {
            vm.NotifyStateChanged();
            _main.PromptAndRelaunchAsAdmin($"Для изменения режима запуска службы «{vm.DisplayName}» нужны права администратора.");
            return;
        }

        _isToggling = true;
        try
        {
            bool turnOnAuto = !vm.IsAutoStart;
            var res = await _main.Services.Startup.SetServiceStartModeAsync(vm.Service, turnOnAuto);
            vm.NotifyStateChanged();
            _main.ShowToast(res.Message);
        }
        finally
        {
            _isToggling = false;
        }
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
        vm.NotifyStateChanged();
        _main.ShowToast(res.Message);
    }

    private async Task ToggleContextMenuItemAsync(ContextMenuRowVm vm)
    {
        if (_isToggling) { vm.NotifyStateChanged(); return; }
        if (vm.Item.IsMicrosoft)
        {
            vm.NotifyStateChanged();
            _main.ShowToast("Встроенный пункт Windows защищён от изменения.");
            return;
        }
        if (vm.Item.RequiresAdmin && !Win32Interop.IsElevated())
        {
            vm.NotifyStateChanged();
            _main.PromptAndRelaunchAsAdmin($"Пункт меню «{vm.Name}» требует прав администратора.");
            return;
        }

        _isToggling = true;
        try
        {
            bool targetState = !vm.IsEnabled;
            var res = await Task.Run(() => _main.Services.ContextMenus.SetEnabled(vm.Item, targetState));
            vm.NotifyStateChanged();
            _main.ShowToast(res.Message);
        }
        finally
        {
            _isToggling = false;
        }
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

    private async void MenuToggleStartup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is StartupRowVm vm) await ToggleClassicItemAsync(vm);
    }

    private async void MenuToggleTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ScheduledTaskRowVm vm) await ToggleTaskItemAsync(vm);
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

    private async void MenuToggleCtx_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ContextMenuRowVm vm) await ToggleContextMenuItemAsync(vm);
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
