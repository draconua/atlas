using Atlas.Core.Native;
using Atlas.Core.Storage;
using System.Windows;
using System.Windows.Controls;

namespace Atlas.App.Views;

public sealed class JournalRowVm
{
    public string DateText { get; init; } = "";
    public string Category { get; init; } = "";
    public string TitleText { get; init; } = "";
    public string Details { get; init; } = "";
    public string FreedText { get; init; } = "";
}

public partial class JournalView : UserControl
{
    private readonly MainWindow _main;

    public JournalView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Refresh();
    }

    public void Refresh()
    {
        var cat = (CategoryFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Все";
        var entries = _main.Services.Journal.GetEntries(cat, 500)
            .Select(e => new JournalRowVm
            {
                DateText = e.Timestamp.ToString("dd.MM.yyyy HH:mm"),
                Category = e.Category,
                TitleText = $"{e.Action} — {e.Summary}",
                Details = e.Details ?? "",
                FreedText = e.BytesFreed > 0 ? PortablePaths.FormatBytes(e.BytesFreed) : ""
            }).ToList();

        JournalList.ItemsSource = entries;
    }

    private void CategoryFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        Refresh();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        Win32Interop.RevealInExplorer(_main.Services.Paths.DataDir);
    }
}
