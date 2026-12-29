using Atlas.Core.Safety;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using System.Windows;

namespace Atlas.App;

public sealed class AppServices : IDisposable
{
    public PortablePaths Paths { get; }
    public InstanceLock Lock { get; }
    public SettingsStore Settings { get; }
    public SafetyGuard Safety { get; }
    public JournalService Journal { get; }
    public QuarantineService Quarantine { get; }
    public BackupService Backups { get; }
    public RecentlyUninstalledStore RecentlyUninstalled { get; }
    public ProgramsService Programs { get; }
    public TreemapService Treemap { get; }
    public CleanupService Cleanup { get; }
    public StartupService Startup { get; }
    public ContextMenuService ContextMenus { get; }
    public DriversService Drivers { get; }
    public WingetService Winget { get; }

    public AppServices()
    {
        Paths = new PortablePaths();
        Lock = new InstanceLock(Paths.LockFile);
        Settings = new SettingsStore(Paths);
        Safety = new SafetyGuard(Paths);
        Journal = new JournalService(Paths);
        Quarantine = new QuarantineService(Paths, Safety, Journal);
        Backups = new BackupService(Paths, Safety, Journal);
        RecentlyUninstalled = new RecentlyUninstalledStore(Paths);
        Programs = new ProgramsService(Safety, Quarantine, Journal);
        Treemap = new TreemapService();
        Cleanup = new CleanupService(Safety, Quarantine, Journal);
        Startup = new StartupService(Journal);
        ContextMenus = new ContextMenuService(Journal, Paths);
        Drivers = new DriversService(Journal);
        Winget = new WingetService(Paths, Journal);
    }

    public void Dispose()
    {
        try { Winget.FlushPendingSave(); } catch { }
        try { Settings.Save(); } catch { }
        finally { Lock.Dispose(); }
    }
}

public partial class App : Application
{
    private AppServices? _services;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"Произошла непредвиденная ошибка:\n{args.Exception.Message}",
                "Atlas",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };

        _services = new AppServices();
        if (!_services.Lock.IsAcquired)
        {
            MessageBox.Show(
                "Другой экземпляр Atlas уже запущен. Закройте его перед повторным запуском.",
                "Atlas",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            _services.Dispose();
            Shutdown(0);
            return;
        }

        var window = new MainWindow(_services);
        MainWindow = window;
        window.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }
}
