using Atlas.Core.Safety;
using Atlas.Core.Services;
using Atlas.Core.Storage;
using Atlas.Core.Treemap;
using Xunit;

namespace Atlas.Tests;

public sealed class CoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly PortablePaths _paths;
    private readonly SafetyGuard _safety;
    private readonly JournalService _journal;
    private readonly QuarantineService _quarantine;
    private readonly BackupService _backups;
    private readonly CleanupService _cleanup;

    public CoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"atlas_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        var appRoot = Path.Combine(_tempRoot, "app");
        Directory.CreateDirectory(appRoot);

        _paths = new PortablePaths(appRoot);
        _safety = new SafetyGuard(_paths);
        _journal = new JournalService(_paths);
        _quarantine = new QuarantineService(_paths, _safety, _journal);
        _backups = new BackupService(_paths, _safety, _journal);
        _cleanup = new CleanupService(_safety, _quarantine, _journal);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                QuarantineService.DeleteDirectoryNoFollow(_tempRoot);
        }
        catch { }
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData(@"C:\Program Files")]
    [InlineData(@"C:\Program Files (x86)")]
    [InlineData(@"\\server\share\file.txt")]
    [InlineData(@"\\?\C:\Temp\file.txt")]
    [InlineData("relative\\path.txt")]
    public void SafetyGuard_BlocksProtectedPaths(string path)
    {
        var result = _safety.ValidateTarget(path);
        Assert.False(result.IsAllowed);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public void SafetyGuard_BlocksAtlasOwnDirectoryAndDataAndParent()
    {
        Assert.False(_safety.ValidateTarget(_paths.AppRoot).IsAllowed);
        Assert.False(_safety.ValidateTarget(_paths.DataDir).IsAllowed);
        Assert.False(_safety.ValidateTarget(Path.Combine(_paths.DataDir, "journal.jsonl")).IsAllowed);
        Assert.False(_safety.ValidateTarget(_tempRoot).IsAllowed);
    }

    [Fact]
    public void SafetyGuard_AllowsNormalTempSubfolderFile()
    {
        var file = Path.Combine(_tempRoot, "sandbox", "hello.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "test");
        Assert.True(_safety.ValidateTarget(file).IsAllowed);
    }

    [Fact]
    public async Task Quarantine_MoveRestoreConflictAndDelete_WorksSafely()
    {
        var file = Path.Combine(_tempRoot, "work", "sample.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var content = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        await File.WriteAllBytesAsync(file, content);

        var moveRes = await _quarantine.MoveToQuarantineAsync(file, "Тестовый перенос");
        Assert.True(moveRes.Success);
        Assert.False(File.Exists(file));
        Assert.Single(_quarantine.ListItems());

        // Create conflicting file at original path: restore must refuse to overwrite
        await File.WriteAllTextAsync(file, "new-data");
        var conflictRestore = await _quarantine.RestoreAsync(moveRes.ItemId!);
        Assert.False(conflictRestore.Success);
        Assert.Equal("new-data", await File.ReadAllTextAsync(file));

        // Remove conflict and restore properly
        File.Delete(file);
        var restoreRes = await _quarantine.RestoreAsync(moveRes.ItemId!);
        Assert.True(restoreRes.Success);
        Assert.Equal(content, await File.ReadAllBytesAsync(file));
        Assert.Empty(_quarantine.ListItems());
    }

    [Fact]
    public async Task Backup_CreateRestoreAndDelete_Works()
    {
        var settingsDir = Path.Combine(_tempRoot, "fake_app_settings");
        Directory.CreateDirectory(settingsDir);
        var cfg = Path.Combine(settingsDir, "config.ini");
        await File.WriteAllTextAsync(cfg, "theme=dark");

        var create = await _backups.CreateBackupAsync("MyApp", [settingsDir]);
        Assert.True(create.Success);
        Assert.Single(_backups.ListBackups());

        Directory.Delete(settingsDir, true);
        var restore = await _backups.RestoreBackupAsync(create.ItemId!);
        Assert.True(restore.Success);
        Assert.Equal("theme=dark", await File.ReadAllTextAsync(cfg));

        var del = await _backups.DeleteBackupAsync(create.ItemId!);
        Assert.True(del.Success);
        Assert.Empty(_backups.ListBackups());
    }

    [Fact]
    public void Journal_HandlesMalformedLinesAndAggregatesFreedBytes()
    {
        _journal.Append("Очистка", "Удалено", "Файл 1", 1024, true);
        File.AppendAllText(_paths.JournalFile, "{broken json line\n");
        _journal.Append("Карантин", "Помещено", "Файл 2", 2048, true);

        var all = _journal.GetEntries();
        Assert.Equal(2, all.Count);
        Assert.Equal(3072, _journal.GetTotalBytesFreed());
        Assert.Single(_journal.GetEntries("Очистка"));
    }

    [Fact]
    public async Task Cleanup_DuplicateLastCopyGuard_AlwaysKeepsOneCopy()
    {
        var dir = Path.Combine(_tempRoot, "dups");
        Directory.CreateDirectory(dir);
        var f1 = Path.Combine(dir, "a.bin");
        var f2 = Path.Combine(dir, "b.bin");
        var data = new byte[8192];
        new Random(42).NextBytes(data);
        await File.WriteAllBytesAsync(f1, data);
        await File.WriteAllBytesAsync(f2, data);

        var found = await _cleanup.ScanDuplicatesAsync([dir]);
        Assert.Equal(2, found.Count);

        var counts = found.GroupBy(i => i.GroupKey).ToDictionary(g => g.Key, g => g.Count());
        var res = await _cleanup.ExecuteCleanupWithDuplicateGuardAsync(found, counts, CleanupMode.DeletePermanent);

        Assert.Equal(1, res.Succeeded);
        Assert.Equal(1, res.SkippedLastCopy);
        Assert.True(File.Exists(f1) ^ File.Exists(f2));
    }

    [Fact]
    public void SquarifiedLayout_ProducesBoundedTilesAndGroupsSmallItems()
    {
        var nodes = new List<TreemapNode>();
        nodes.Add(new TreemapNode { Name = "Big", SizeBytes = 5000, FileCount = 1 });
        for (int i = 0; i < 60; i++)
            nodes.Add(new TreemapNode { Name = $"tiny_{i}", SizeBytes = 10, FileCount = 1 });

        var tiles = SquarifiedLayout.Compute(nodes, 0, 0, 800, 600, groupSmall: true);
        Assert.NotEmpty(tiles);
        Assert.Contains(tiles, t => t.Node.IsSyntheticOther);
        Assert.All(tiles, t =>
        {
            Assert.True(t.X >= -0.01 && t.Y >= -0.01);
            Assert.True(t.X + t.Width <= 800.01);
            Assert.True(t.Y + t.Height <= 600.01);
        });
    }

    [Fact]
    public void RecentlyUninstalledStore_PersistsAddsUpdatesAndRemoves()
    {
        var store = new RecentlyUninstalledStore(_paths);
        Assert.Empty(store.List());

        var prog = new InstalledProgram(
            Id: "win32:test-app",
            Name: "Example Tool",
            Publisher: "Example Inc",
            Version: "1.0",
            InstallDate: "01.01.2026",
            EstimatedSizeBytes: 1024,
            InstallLocation: @"C:\Tools\ExampleTool",
            UninstallCommand: "",
            QuietUninstallCommand: "",
            DisplayIconPath: "",
            DisplayIconIndex: 0,
            RegistryKeyPath: "",
            IsMachineHive: false,
            Architecture: "x64",
            Source: ProgramSource.Win32,
            IsGhost: false
        );

        store.AddOrUpdate(prog);
        store.AddOrUpdate(prog); // deduplicate
        var list = store.List();
        Assert.Single(list);
        Assert.Equal("Example Tool", list[0].Name);

        // Reload from disk with fresh instance
        var reloaded = new RecentlyUninstalledStore(_paths);
        Assert.Single(reloaded.List());

        reloaded.Remove(prog.Id);
        Assert.Empty(reloaded.List());
    }

    [Fact]
    public void ProgramsService_BuildMatchTokens_HandlesCompoundAndPublisherNames()
    {
        var tokens = ProgramsService.BuildMatchTokens("ExampleSuite Pro", "AcmeSoft Ltd");
        Assert.Contains("examplesuitepro", tokens);
        Assert.Contains("examplesuite", tokens);
        Assert.Contains("example", tokens);
        Assert.Contains("acmesoft", tokens);
    }

    [Fact]
    public void SettingsStore_PersistsPreferencesAndHandlesCorruptJson()
    {
        var store = new SettingsStore(_paths);
        store.Update(s => s with
        {
            Language = "en",
            WindowWidth = 1400,
            WindowHeight = 900,
            LargeFileMinBytes = 524288000,
            ShowSpaceMapTopList = true
        });

        var reloaded = new SettingsStore(_paths);
        Assert.Equal("en", reloaded.Current.Language);
        Assert.Equal(1400, reloaded.Current.WindowWidth);
        Assert.Equal(524288000, reloaded.Current.LargeFileMinBytes);
        Assert.True(reloaded.Current.ShowSpaceMapTopList);

        // Corrupt JSON should safely fall back to defaults without crashing
        File.WriteAllText(Path.Combine(_paths.DataDir, "settings.json"), "{not-valid-json");
        var safe = new SettingsStore(_paths);
        Assert.Equal("ru", safe.Current.Language);
        Assert.Equal(1240, safe.Current.WindowWidth);
    }

    [Fact]
    public void SafetyGuard_AllowsOnlyChildrenOfSafeWindowsCleanupFolders()
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var wuDir = Path.Combine(winDir, "SoftwareDistribution", "Download");
        var minidumpDir = Path.Combine(winDir, "Minidump");

        // Parent dirs themselves MUST remain blocked
        Assert.False(_safety.ValidateTarget(winDir).IsAllowed);
        Assert.False(_safety.ValidateTarget(Path.Combine(winDir, "System32")).IsAllowed);
        Assert.False(_safety.ValidateTarget(wuDir).IsAllowed);
        Assert.False(_safety.ValidateTarget(minidumpDir).IsAllowed);

        // Children inside safe Windows cleanup folders are allowed
        Assert.True(_safety.ValidateTarget(Path.Combine(wuDir, "sample.tmp")).IsAllowed);
        Assert.True(_safety.ValidateTarget(Path.Combine(minidumpDir, "010126-1000-01.dmp")).IsAllowed);
        Assert.True(_safety.ValidateTarget(Path.Combine(winDir, "MEMORY.DMP")).IsAllowed);
        Assert.True(_safety.ValidateTarget(Path.Combine(winDir, "Logs", "CBS", "CbsPersist_2026.cab")).IsAllowed);
        Assert.False(_safety.ValidateTarget(Path.Combine(winDir, "Logs", "CBS", "CBS.log")).IsAllowed);
    }

    [Fact]
    public void FileLockDetector_ProtectsCriticalSystemProcessesAndAtlas()
    {
        Assert.True(Atlas.Core.Native.FileLockDetector.IsCriticalProcessName("explorer"));
        Assert.True(Atlas.Core.Native.FileLockDetector.IsCriticalProcessName("lsass.exe"));
        Assert.True(Atlas.Core.Native.FileLockDetector.IsCriticalProcessName("csrss"));
        Assert.True(Atlas.Core.Native.FileLockDetector.IsCriticalProcessName("anything", Environment.ProcessId));
        Assert.False(Atlas.Core.Native.FileLockDetector.IsCriticalProcessName("notepad", 99999));

        var (closed, refused, failed) = Atlas.Core.Native.FileLockDetector.TryCloseProcesses(
            [new Atlas.Core.Native.LockingProcessInfo(4, 0, "System", "system", true, false)]);
        Assert.Equal(0, closed);
        Assert.Equal(1, refused);
        Assert.Equal(0, failed);
    }
}
