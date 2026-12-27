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

public partial class StartupView : UserControl
{
    private readonly MainWindow _main;
    private List<StartupRowVm> _allClassic = [];
    private List<ScheduledTaskRowVm> _allTasks = [];
    private bool _classicLoaded;
    private bool _tasksLoaded;
    private bool _showingTasks;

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
        _showingTasks = TabTasks.IsChecked == true;
        StartupList.Visibility = _showingTasks ? Visibility.Collapsed : Visibility.Visible;
        TasksList.Visibility = _showingTasks ? Visibility.Visible : Visibility.Collapsed;

        if (_showingTasks && !_tasksLoaded)
            await LoadTasksAsync();
        else if (!_showingTasks && !_classicLoaded)
            await LoadClassicAsync();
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
        if (!_showingTasks) ApplyFilter();
    }

    private async Task LoadTasksAsync()
    {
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
            if (_showingTasks) ApplyFilter();
        }
    }

    private void ApplyFilter()
    {
        var q = (SearchBox.Text ?? "").Trim();
        if (_showingTasks)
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
        }
        else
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
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        _ = _showingTasks ? LoadTasksAsync() : LoadClassicAsync();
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
        {
            _main.PromptAndRelaunchAsAdmin($"Задача «{vm.Name}» требует прав администратора.");
        }
        else
        {
            _main.ShowToast(res.Message);
        }
        TasksList.Items.Refresh();
    }

    private void MenuToggleStartup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is StartupRowVm vm) ToggleClassicItem(vm);
    }

    private void MenuToggleTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is ScheduledTaskRowVm vm) ToggleTaskItem(vm);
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
            _main.ShowToast("Команда скопирована.");
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
            Win32Interop.RevealInExplorer(path);
    }
}
