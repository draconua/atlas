using Atlas.Core.Safety;
using Atlas.Core.Treemap;
using System.IO;

namespace Atlas.Core.Services;

public sealed record DriveSummary(
    string Name,
    string Label,
    string FileSystem,
    long TotalBytes,
    long FreeBytes,
    long UsedBytes
)
{
    public double UsedRatio => TotalBytes > 0 ? Math.Clamp((double)UsedBytes / TotalBytes, 0, 1) : 0;
}

public sealed record TreemapScanProgress(
    TreemapNode RootSnapshot,
    long ScannedFiles,
    long ScannedFolders,
    long TotalBytes,
    string CurrentPath,
    bool IsComplete,
    bool WasCanceled
);

/// <summary>
/// Progressive background disk scanner that skips NTFS reparse points/junctions
/// and emits throttled immutable snapshots so the UI renders SpaceSniffer-style live blocks.
/// </summary>
public sealed class TreemapService
{
    public static IReadOnlyList<DriveSummary> GetDrives()
    {
        var list = new List<DriveSummary>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable))
                    continue;
                long total = d.TotalSize;
                long free = d.AvailableFreeSpace;
                list.Add(new DriveSummary(
                    Name: d.Name,
                    Label: string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Локальный диск" : d.VolumeLabel,
                    FileSystem: d.DriveFormat,
                    TotalBytes: total,
                    FreeBytes: free,
                    UsedBytes: Math.Max(0, total - free)
                ));
            }
            catch { }
        }
        return list;
    }

    public Task<TreemapNode?> ScanAsync(
        string rootPath,
        IProgress<TreemapScanProgress>? progress,
        CancellationToken ct)
    {
        return Task.Run<TreemapNode?>(() =>
        {
            var normalized = Path.GetFullPath(rootPath);
            if (!Directory.Exists(normalized))
                return null;

            var rootNode = new TreemapNode
            {
                Name = normalized.TrimEnd('\\').Length <= 2 ? normalized : Path.GetFileName(normalized.TrimEnd('\\')),
                FullPath = normalized,
                IsDirectory = true,
                Category = SpaceCategory.Folder
            };

            long scannedFiles = 0;
            long scannedFolders = 0;
            long totalBytes = 0;
            string currentPath = normalized;
            var lastEmit = Environment.TickCount64;
            var sync = new object();
            var emitGate = new object();

            void MaybeEmit(bool force = false, bool complete = false, bool canceled = false)
            {
                if (progress is null) return;
                if (!force && !Monitor.TryEnter(emitGate)) return;
                if (force) Monitor.Enter(emitGate);
                try
                {
                    long now = Environment.TickCount64;
                    if (!force && now - lastEmit < 220) return;
                    lastEmit = now;

                    TreemapNode snapshot;
                    long filesSnap, foldersSnap, bytesSnap;
                    string pathSnap;
                    lock (sync)
                    {
                        snapshot = BuildSnapshot(rootNode, maxDepth: 2);
                        filesSnap = Interlocked.Read(ref scannedFiles);
                        foldersSnap = Interlocked.Read(ref scannedFolders);
                        bytesSnap = Interlocked.Read(ref totalBytes);
                        pathSnap = currentPath;
                    }
                    progress.Report(new TreemapScanProgress(snapshot, filesSnap, foldersSnap, bytesSnap, pathSnap, complete, canceled));
                }
                finally
                {
                    Monitor.Exit(emitGate);
                }
            }

            try
            {
                ScanDirectory(normalized, rootNode, depth: 0, () => Interlocked.Increment(ref scannedFiles), () => Interlocked.Increment(ref scannedFolders), b => Interlocked.Add(ref totalBytes, b), p => currentPath = p, sync, () => MaybeEmit(), ct);
                lock (sync)
                {
                    SortTree(rootNode);
                }
                MaybeEmit(force: true, complete: true, canceled: false);
                return rootNode;
            }
            catch (OperationCanceledException)
            {
                lock (sync)
                {
                    SortTree(rootNode);
                }
                MaybeEmit(force: true, complete: true, canceled: true);
                return rootNode;
            }
        }, CancellationToken.None);
    }

    private static void ScanDirectory(
        string dirPath,
        TreemapNode node,
        int depth,
        Action incFile,
        Action incFolder,
        Action<long> addBytes,
        Action<string> setCurrentPath,
        object sync,
        Action maybeEmit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        incFolder();
        setCurrentPath(dirPath);

        string[]? entries = null;
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            };
            entries = Directory.GetFileSystemEntries(dirPath, "*", opts);
        }
        catch
        {
            return;
        }

        var localFiles = new List<TreemapNode>();
        var localDirs = new List<(string Path, TreemapNode Node)>();

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    var childDir = new TreemapNode
                    {
                        Name = Path.GetFileName(entry),
                        FullPath = entry,
                        IsDirectory = true,
                        Category = SpaceCategory.Folder,
                        Parent = node
                    };
                    localDirs.Add((entry, childDir));
                }
                else
                {
                    var fi = new FileInfo(entry);
                    long len = fi.Length;
                    incFile();
                    addBytes(len);

                    var fileNode = new TreemapNode
                    {
                        Name = fi.Name,
                        FullPath = entry,
                        SizeBytes = len,
                        FileCount = 1,
                        IsDirectory = false,
                        Category = TreemapNode.ClassifyExtension(fi.Name),
                        LastModified = fi.LastWriteTime,
                        Parent = node
                    };
                    localFiles.Add(fileNode);
                }
            }
            catch { }
        }

        long filesBytes = 0;
        foreach (var f in localFiles) filesBytes += f.SizeBytes;

        lock (sync)
        {
            node.Children.AddRange(localFiles);
            foreach (var d in localDirs) node.Children.Add(d.Node);
            PropagateSize(node, filesBytes, localFiles.Count);
        }
        maybeEmit();

        if (depth == 0 && localDirs.Count > 1)
        {
            // Scan top-level subfolders in parallel for SpaceSniffer-like speed
            Parallel.ForEach(
                localDirs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
                    CancellationToken = ct
                },
                item =>
                {
                    ScanDirectory(item.Path, item.Node, depth + 1, incFile, incFolder, addBytes, setCurrentPath, sync, maybeEmit, ct);
                });
        }
        else
        {
            foreach (var (subPath, subNode) in localDirs)
            {
                ScanDirectory(subPath, subNode, depth + 1, incFile, incFolder, addBytes, setCurrentPath, sync, maybeEmit, ct);
            }
        }
    }

    private static void PropagateSize(TreemapNode node, long addBytes, long addFiles)
    {
        if (addBytes == 0 && addFiles == 0) return;
        TreemapNode? cur = node;
        while (cur is not null)
        {
            cur.SizeBytes += addBytes;
            cur.FileCount += addFiles;
            cur = cur.Parent;
        }
    }

    private static TreemapNode BuildSnapshot(TreemapNode source, int maxDepth, int currentDepth = 0)
    {
        var children = new List<TreemapNode>();
        if (currentDepth < maxDepth && source.Children.Count > 0)
        {
            // Take top 60 children by size for smooth live snapshot rendering
            foreach (var c in source.Children.OrderByDescending(x => x.SizeBytes).Take(60))
            {
                if (c.SizeBytes <= 0) continue;
                children.Add(c.IsDirectory
                    ? BuildSnapshot(c, maxDepth, currentDepth + 1)
                    : c);
            }
        }
        return source.ShallowCloneWithChildren(children);
    }

    private static void SortTree(TreemapNode node)
    {
        if (node.Children.Count == 0) return;
        node.Children.Sort((a, b) => b.SizeBytes.CompareTo(a.SizeBytes));
        // Trim empty zero-byte leaf directories only? Keep them if small, sort descending.
        foreach (var child in node.Children)
        {
            if (child.IsDirectory) SortTree(child);
        }
    }

    public static void PruneDeletedPath(TreemapNode? root, string deletedPath)
    {
        if (root is null || string.IsNullOrWhiteSpace(deletedPath)) return;
        var norm = Path.GetFullPath(deletedPath).TrimEnd('\\');
        RemoveRecursive(root, norm);
    }

    private static bool RemoveRecursive(TreemapNode parent, string normTarget)
    {
        for (int i = parent.Children.Count - 1; i >= 0; i--)
        {
            var child = parent.Children[i];
            if (!string.IsNullOrEmpty(child.FullPath) &&
                string.Equals(child.FullPath.TrimEnd('\\'), normTarget, StringComparison.OrdinalIgnoreCase))
            {
                long lostBytes = child.SizeBytes;
                long lostFiles = child.FileCount;
                parent.Children.RemoveAt(i);
                var cur = parent;
                while (cur is not null)
                {
                    cur.SizeBytes = Math.Max(0, cur.SizeBytes - lostBytes);
                    cur.FileCount = Math.Max(0, cur.FileCount - lostFiles);
                    cur = cur.Parent;
                }
                return true;
            }
            if (child.IsDirectory && RemoveRecursive(child, normTarget))
                return true;
        }
        return false;
    }
}
