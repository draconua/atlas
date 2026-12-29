using Atlas.Core.Native;
using System.Windows;
using System.Windows.Interop;

namespace Atlas.App.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmText = "Подтвердить", bool isDanger = false)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        BodyText.Text = message;
        ConfirmBtn.Content = confirmText;
        if (isDanger)
            ConfirmBtn.Style = (Style)FindResource("DangerButton");

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyAtlasDarkTitleBar(hwnd);
        };
    }

    public static bool Ask(Window owner, string title, string message, string confirmText = "Подтвердить", bool isDanger = false)
    {
        var dlg = new ConfirmDialog(title, message, confirmText, isDanger) { Owner = owner };
        return dlg.ShowDialog() == true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
