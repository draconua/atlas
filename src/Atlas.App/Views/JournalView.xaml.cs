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
    public bool Success { get; init; } = true;
}

public partial class JournalView : UserControl
{
    private readonly MainWindow _main;
    private List<JournalRowVm> _loadedRows = [];

    public JournalView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Refresh();
    }

    public void Refresh()
    {
        var cat = (CategoryFilter.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Все";
        _loadedRows = _main.Services.Journal.GetEntries(cat, 500)
            .Select(e => new JournalRowVm
            {
                DateText = e.Timestamp.ToString("dd.MM.yyyy HH:mm"),
                Category = e.Category,
                TitleText = $"{e.Action} — {e.Summary}",
                Details = e.Details ?? "",
                FreedText = e.BytesFreed > 0 ? PortablePaths.FormatBytes(e.BytesFreed) : "",
                Success = e.Success
            }).ToList();

        ApplyTextFilter();
    }

    private void ApplyTextFilter()
    {
        var q = (SearchBox?.Text ?? "").Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _loadedRows
            : _loadedRows.Where(r =>
                r.TitleText.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Details.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Category.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        JournalList.ItemsSource = filtered;
        JournalList.Visibility = filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SubtitleText.Text = filtered.Count > 0
            ? $"Записей: {filtered.Count}"
            : "Локальная история всех операций Atlas";
    }

    private void CategoryFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        Refresh();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplyTextFilter();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void OpenData_Click(object sender, RoutedEventArgs e)
    {
        Win32Interop.RevealInExplorer(_main.Services.Paths.DataDir);
    }
}
