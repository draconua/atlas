using Atlas.Core.Native;
using Atlas.Core.Treemap;
using System.Collections.Concurrent;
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

public sealed record CategoryBreakdownEntry(
    SpaceCategory Category,
    string Label,
    long SizeBytes,
    long FileCount,
    double Percent
);

/// <summary>
/// High-speed multi-threaded disk scanner built on Win32 FindFirstFileExW (FindExInfoBasic + LARGE_FETCH).
/// Skips NTFS reparse points/junctions, never hydrates cloud placeholders, and emits throttled
/// immutable snapshots so the UI renders SpaceSniffer-style live blocks.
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

    public static List<CategoryBreakdownEntry> ComputeCategoryBreakdown(TreemapNode? root)
    {
        if (root is null) return [];

        var sizeByCat = new Dictionary<SpaceCategory, long>();
        var countByCat = new Dictionary<SpaceCategory, long>();
        long total = 0;

        var stack = new Stack<TreemapNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur.IsDirectory)
            {
                for (int i = 0; i < cur.Children.Count; i++)
                    stack.Push(cur.Children[i]);
            }
            else if (cur.SizeBytes > 0)
            {
                var cat = cur.Category == SpaceCategory.Folder ? SpaceCategory.Other : cur.Category;
                sizeByCat[cat] = sizeByCat.GetValueOrDefault(cat) + cur.SizeBytes;
                countByCat[cat] = countByCat.GetValueOrDefault(cat) + Math.Max(1, cur.FileCount);
                total += cur.SizeBytes;
            }
        }

        if (total <= 0) return [];

        return sizeByCat
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new CategoryBreakdownEntry(
                Category: kv.Key,
                Label: TreemapNode.CategoryLabel(kv.Key),
                SizeBytes: kv.Value,
                FileCount: countByCat.GetValueOrDefault(kv.Key),
                Percent: kv.Value * 100.0 / total))
            .ToList();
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
                    if (!force && now - lastEmit < 200) return;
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

            bool wasCanceled = false;
            var queue = new ConcurrentQueue<(string Path, TreemapNode Node)>();
            queue.Enqueue((normalized, rootNode));
            int pendingWork = 1;
            using var doneSignal = new ManualResetEventSlim(false);

            int workerCount = Math.Clamp(Environment.ProcessorCount, 4, 12);
            var tasks = new Task[workerCount];

            for (int w = 0; w < workerCount; w++)
            {
                tasks[w] = Task.Run(() =>
                {
                    while (!ct.IsCancellationRequested && !doneSignal.IsSet)
                    {
                        if (!queue.TryDequeue(out var work))
                        {
                            if (Volatile.Read(ref pendingWork) <= 0)
                            {
                                doneSignal.Set();
                                break;
                            }
                            Thread.Sleep(1);
                            continue;
                        }

                        try
                        {
                            ProcessDirectory(work.Path, work.Node);
                        }
                        finally
                        {
                            if (Interlocked.Decrement(ref pendingWork) == 0)
                                doneSignal.Set();
                        }
                    }
                }, CancellationToken.None);
            }

            void ProcessDirectory(string dirPath, TreemapNode node)
            {
                if (ct.IsCancellationRequested) return;
                Interlocked.Increment(ref scannedFolders);
                Volatile.Write(ref currentPath, dirPath);

                var entries = FastDirectoryScanner.EnumerateChildren(dirPath);
                if (entries.Count == 0) return;

                var localFiles = new List<TreemapNode>(entries.Count);
                var localDirs = new List<(string Path, TreemapNode Node)>();
                long filesBytes = 0;

                for (int i = 0; i < entries.Count; i++)
                {
                    if (ct.IsCancellationRequested) break;
                    var e = entries[i];
                    if (e.IsDirectory)
                    {
                        localDirs.Add((e.FullPath, new TreemapNode
                        {
                            Name = e.Name,
                            FullPath = e.FullPath,
                            IsDirectory = true,
                            Category = SpaceCategory.Folder,
                            LastModified = e.LastWriteTime,
                            Parent = node
                        }));
                    }
                    else
                    {
                        // Do not hydrate cloud-only placeholders; treat their logical size safely
                        long len = e.SizeBytes;
                        filesBytes += len;
                        localFiles.Add(new TreemapNode
                        {
                            Name = e.Name,
                            FullPath = e.FullPath,
                            SizeBytes = len,
                            FileCount = 1,
                            IsDirectory = false,
                            Category = TreemapNode.ClassifyExtension(e.Name),
                            LastModified = e.LastWriteTime,
                            Parent = node
                        });
                    }
                }

                if (localFiles.Count > 0)
                {
                    Interlocked.Add(ref scannedFiles, localFiles.Count);
                    Interlocked.Add(ref totalBytes, filesBytes);
                }

                lock (sync)
                {
                    if (localFiles.Count > 0)
                        node.Children.AddRange(localFiles);
                    for (int i = 0; i < localDirs.Count; i++)
                        node.Children.Add(localDirs[i].Node);
                    PropagateSize(node, filesBytes, localFiles.Count);
                }

                if (!ct.IsCancellationRequested && localDirs.Count > 0)
                {
                    Interlocked.Add(ref pendingWork, localDirs.Count);
                    for (int i = 0; i < localDirs.Count; i++)
                        queue.Enqueue(localDirs[i]);
                }

                MaybeEmit();
            }

            try
            {
                // Wake up and finish cleanly on cancellation
                using var reg = ct.Register(() => doneSignal.Set());
                Task.WaitAll(tasks);
                wasCanceled = ct.IsCancellationRequested;
            }
            catch
            {
                wasCanceled = true;
            }

            lock (sync)
            {
                SortTree(rootNode);
            }
            MaybeEmit(force: true, complete: true, canceled: wasCanceled);
            return rootNode;
        }, CancellationToken.None);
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
