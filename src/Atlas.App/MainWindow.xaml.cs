using Atlas.App.Helpers;
using Atlas.App.Views;
using Atlas.Core.Native;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Atlas.App;

public partial class MainWindow : Window
{
    public AppServices Services { get; }

    private OverviewView? _overviewView;
    private ProgramsView? _programsView;
    private SpaceMapView? _spaceMapView;
    private CleanupView? _cleanupView;
    private StartupView? _startupView;
    private DriversView? _driversView;
    private ActivationView? _activationView;
    private QuarantineView? _quarantineView;
    private JournalView? _journalView;

    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    public MainWindow(AppServices services)
    {
        Services = services;
        InitializeComponent();

        // Apply saved language & restore window bounds safely inside virtual screen
        var cfg = Services.Settings.Current;
        Loc.ApplyLanguage(cfg.Language);
        LangRuBtn.IsChecked = !Loc.IsEnglish;
        LangEnBtn.IsChecked = Loc.IsEnglish;

        Width = Math.Clamp(cfg.WindowWidth, MinWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
        Height = Math.Clamp(cfg.WindowHeight, MinHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));
        if (cfg.WindowLeft.HasValue && cfg.WindowTop.HasValue)
        {
            double left = cfg.WindowLeft.Value;
            double top = cfg.WindowTop.Value;
            if (left >= SystemParameters.VirtualScreenLeft - 20 &&
                left + 120 <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                top >= SystemParameters.VirtualScreenTop - 20 &&
                top + 80 <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
        if (cfg.IsMaximized)
            WindowState = WindowState.Maximized;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyAtlasDarkTitleBar(hwnd);
        };

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBar.Visibility = Visibility.Collapsed;
        };

        UpdatePrivilegeUi();
        RefreshQuarantineBadge();
        NavigateTo("Overview");
    }

    private void Lang_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string lang)
        {
            Loc.ApplyLanguage(lang);
            Services.Settings.UpdateBackground(s => s with { Language = lang });
            UpdatePrivilegeUi();
            ShowToast(lang == "en"
                ? "Language switched to English (sidebar & dialogs updated)."
                : "Язык переключён на русский.");
        }
    }

    public async Task<bool> TryUnlockPathAsync(string path)
    {
        var lockers = await Task.Run(() => FileLockDetector.FindLockingProcesses(path));
        if (lockers.Count == 0) return false;

        var dlg = new FileLockedDialog(path, lockers) { Owner = this };
        if (dlg.ShowDialog() != true) return false;

        var (closed, refused, failed) = await Task.Run(() => FileLockDetector.TryCloseProcesses(lockers));
        if (closed > 0)
        {
            ShowToast(Loc.Pick(
                $"Закрыто программ: {closed}" + (refused > 0 ? $", защищённых: {refused}" : "") + (failed > 0 ? $", не закрыто: {failed}" : ""),
                $"Closed apps: {closed}" + (refused > 0 ? $", protected: {refused}" : "") + (failed > 0 ? $", failed: {failed}" : "")));
            return true;
        }
        if (failed > 0)
        {
            ShowToast(Loc.Pick(
                "Программа не закрылась — возможно, открыт запрос сохранения файла.",
                "App did not close — it may have an unsaved changes prompt open."));
        }
        return false;
    }

    private void UpdatePrivilegeUi()
    {
        if (Win32Interop.IsElevated())
        {
            PrivilegeDot.Fill = (Brush)FindResource("SuccessBrush");
            PrivilegeText.Text = Loc.Pick("Режим администратора", "Administrator");
            ElevateBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            PrivilegeDot.Fill = (Brush)FindResource("SlateBrush");
            PrivilegeText.Text = Loc.Pick("Обычный режим", "Standard mode");
            ElevateBtn.Visibility = Visibility.Visible;
        }
    }

    public void RefreshQuarantineBadge()
    {
        try
        {
            int count = Services.Quarantine.ListItems().Count;
            if (count > 0)
            {
                QuarantineBadgeText.Text = count.ToString();
                QuarantineBadge.Visibility = Visibility.Visible;
            }
            else
            {
                QuarantineBadge.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    public void ShowToast(string message)
    {
        Dispatcher.Invoke(() =>
        {
            ToastText.Text = message;
            ToastBar.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    private void ToastClose_Click(object sender, RoutedEventArgs e)
    {
        _toastTimer.Stop();
        ToastBar.Visibility = Visibility.Collapsed;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton rb && rb.Tag is string tag)
        {
            NavigateTo(tag);
        }
    }

    public void NavigateTo(string section)
    {
        switch (section)
        {
            case "Overview":
                NavOverview.IsChecked = true;
                _overviewView ??= new OverviewView(this);
                _overviewView.RefreshSummary();
                ViewHost.Content = _overviewView;
                break;

            case "Programs":
                NavPrograms.IsChecked = true;
                _programsView ??= new ProgramsView(this);
                ViewHost.Content = _programsView;
                break;

            case "SpaceMap":
                NavSpaceMap.IsChecked = true;
                _spaceMapView ??= new SpaceMapView(this);
                ViewHost.Content = _spaceMapView;
                break;

            case "Cleanup":
                NavCleanup.IsChecked = true;
                _cleanupView ??= new CleanupView(this);
                ViewHost.Content = _cleanupView;
                break;

            case "Startup":
                NavStartup.IsChecked = true;
                _startupView ??= new StartupView(this);
                ViewHost.Content = _startupView;
                break;

            case "Drivers":
                NavDrivers.IsChecked = true;
                _driversView ??= new DriversView(this);
                ViewHost.Content = _driversView;
                break;

            case "Activation":
                NavActivation.IsChecked = true;
                _activationView ??= new ActivationView(this);
                ViewHost.Content = _activationView;
                break;

            case "Quarantine":
                NavQuarantine.IsChecked = true;
                _quarantineView ??= new QuarantineView(this);
                _quarantineView.Refresh();
                ViewHost.Content = _quarantineView;
                break;

            case "Journal":
                NavJournal.IsChecked = true;
                _journalView ??= new JournalView(this);
                _journalView.Refresh();
                ViewHost.Content = _journalView;
                break;
        }
    }

    public void OpenSpaceMapAt(string path)
    {
        NavigateTo("SpaceMap");
        _spaceMapView?.StartScanForPath(path);
    }

    public void OpenCleanupCategory(Atlas.Core.Services.CleanupCategory category)
    {
        NavigateTo("Cleanup");
        _cleanupView?.SelectAndScanCategory(category);
    }

    private void ElevateBtn_Click(object sender, RoutedEventArgs e)
    {
        RelaunchAsAdminNow();
    }

    public bool PromptAndRelaunchAsAdmin(string reason)
    {
        if (Win32Interop.IsElevated()) return true;
        if (!ConfirmDialog.Ask(
                this,
                "Нужны права администратора",
                $"{reason}\n\nПерезапустить Atlas от имени администратора?",
                "Перезапустить"))
        {
            return false;
        }
        RelaunchAsAdminNow();
        return false;
    }

    private void RelaunchAsAdminNow()
    {
        if (Win32Interop.TryRelaunchAsAdmin(Services.Lock, out var error))
        {
            Close();
        }
        else if (!string.IsNullOrEmpty(error))
        {
            ShowToast(error);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var first = files[0];
            if (File.Exists(first) || Directory.Exists(first))
            {
                NavigateTo("Programs");
                _programsView?.HandleDroppedPath(first);
            }
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        Services.Settings.Update(s => s with
        {
            WindowWidth = bounds.Width,
            WindowHeight = bounds.Height,
            WindowLeft = bounds.Left,
            WindowTop = bounds.Top,
            IsMaximized = WindowState == WindowState.Maximized
        });
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _toastTimer.Stop();
        _overviewView?.CancelRunning();
        _programsView?.CancelRunning();
        _spaceMapView?.CancelRunning();
        _cleanupView?.CancelRunning();
        _driversView?.CancelRunning();
        Services.Dispose();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}
