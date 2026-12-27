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

    public StartupRowVm(StartupItem item)
    {
        Item = item;
    }
}

public partial class StartupView : UserControl
{
    private readonly MainWindow _main;
    private List<StartupRowVm> _all = [];

    public StartupView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (_all.Count == 0) await LoadAsync();
        };
    }

    private async Task LoadAsync()
    {
        var items = await _main.Services.Startup.LoadItemsAsync();
        var rows = items.Select(i => new StartupRowVm(i)).ToList();

        _ = Task.Run(() =>
        {
            foreach (var r in rows)
                r.Icon = IconLoader.GetIcon(r.ExecutablePath, 0, false);
            Dispatcher.BeginInvoke(() => StartupList.Items.Refresh());
        });

        _all = rows;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var q = (SearchBox.Text ?? "").Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _all
            : _all.Where(r =>
                r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Command.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        StartupList.ItemsSource = filtered;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb && cb.Tag is StartupRowVm vm)
        {
            if (vm.Item.RequiresAdmin && !Win32Interop.IsElevated())
            {
                _main.PromptAndRelaunchAsAdmin($"Запись «{vm.Name}» относится к системной автозагрузке.");
                StartupList.Items.Refresh();
                return;
            }
            bool targetState = !vm.IsEnabled;
            var res = _main.Services.Startup.SetEnabled(vm.Item, targetState);
            _main.ShowToast(res.Message);
            StartupList.Items.Refresh();
        }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string path)
            Win32Interop.RevealInExplorer(path);
    }
}
