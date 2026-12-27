using Atlas.App.Helpers;
using Atlas.Core.Native;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace Atlas.App.Views;

public partial class FileLockedDialog : Window
{
    public FileLockedDialog(string targetPath, IReadOnlyList<LockingProcessInfo> lockers)
    {
        InitializeComponent();
        Title = Loc.Pick("Файл занят", "File in use");
        TitleText.Text = Loc.Pick("Объект занят другой программой", "Item is locked by another app");
        PathText.Text = targetPath;

        bool canCloseAny = lockers.Any(l => !l.IsCriticalSystem && l.HasWindow);
        bool hasCritical = lockers.Any(l => l.IsCriticalSystem || !l.HasWindow);

        foreach (var l in lockers)
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new TextBlock
            {
                Text = $"{l.AppName} (PID {l.ProcessId})",
                FontSize = 12.5,
                Foreground = (Brush)FindResource("TextPrimaryBrush")
            };
            var tag = new TextBlock
            {
                Text = (l.IsCriticalSystem || !l.HasWindow)
                    ? Loc.Pick("Защищён — не трогаем", "Protected — kept running")
                    : Loc.Pick("Можно закрыть", "Can close"),
                FontSize = 11.5,
                Foreground = (l.IsCriticalSystem || !l.HasWindow)
                    ? (Brush)FindResource("WarningBrush")
                    : (Brush)FindResource("TextMutedBrush")
            };
            Grid.SetColumn(tag, 1);
            row.Children.Add(name);
            row.Children.Add(tag);
            ProcessListPanel.Children.Add(row);
        }

        HintText.Text = canCloseAny
            ? (hasCritical
                ? Loc.Pick("Atlas закроет только пользовательские программы (системные процессы не затрагиваются).", "Atlas will only close user apps (system processes stay untouched).")
                : Loc.Pick("Atlas аккуратно закроет указанные программы и повторит операцию.", "Atlas will close the listed apps and retry the operation."))
            : Loc.Pick("Объект удерживается системным процессом Windows — закрывать его небезопасно.", "This item is held by a Windows system process and cannot be closed safely.");

        CloseAndRetryBtn.Content = Loc.Pick("Закрыть и повторить", "Close and retry");
        CloseAndRetryBtn.IsEnabled = canCloseAny;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyDarkTitleBar(hwnd, 0x00191717, 0x00342D2D, 0x00F0EBEB);
        };
    }

    private void CloseAndRetry_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
