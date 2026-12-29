using System.IO;
using System.Runtime.InteropServices;

namespace Atlas.Core.Native;

public readonly record struct FastDirEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    bool IsReparsePoint,
    bool IsCloudPlaceholder,
    long SizeBytes,
    DateTime LastWriteTime
);

/// <summary>
/// High-throughput directory enumerator built on Win32 FindFirstFileExW with FindExInfoBasic
/// and FIND_FIRST_EX_LARGE_FETCH so each directory read returns metadata in minimal syscalls
/// without hydrating OneDrive/cloud placeholders or following reparse points.
/// </summary>
public static class FastDirectoryScanner
{
    private const int FindFirstExLargeFetch = 2;
    private const int FileAttributeDirectory = 0x00000010;
    private const int FileAttributeReparsePoint = 0x00000400;
    private const int FileAttributeOffline = 0x00001000;
    private const int FileAttributeRecallOnDataAccess = 0x00400000;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    private enum FINDEX_INFO_LEVELS
    {
        FindExInfoStandard = 0,
        FindExInfoBasic = 1
    }

    private enum FINDEX_SEARCH_OPS
    {
        FindExSearchNameMatch = 0
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public long ToFileTime() => ((long)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string cFileName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string cAlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileExW(
        string lpFileName,
        FINDEX_INFO_LEVELS fInfoLevelId,
        out WIN32_FIND_DATAW lpFindFileData,
        FINDEX_SEARCH_OPS fSearchOp,
        IntPtr lpSearchFilter,
        int dwAdditionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextFileW(IntPtr hFindFile, out WIN32_FIND_DATAW lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr hFindFile);

    /// <summary>
    /// Enumerates direct children of <paramref name="directoryPath"/> using extended paths when needed.
    /// Silently returns empty list for inaccessible directories.
    /// </summary>
    public static List<FastDirEntry> EnumerateChildren(string directoryPath)
    {
        var results = new List<FastDirEntry>(32);
        if (string.IsNullOrWhiteSpace(directoryPath))
            return results;

        var trimmed = directoryPath.Length > 3
            ? directoryPath.TrimEnd('\\', '/')
            : directoryPath;

        var searchPattern = BuildExtendedSearchPattern(trimmed);
        var handle = FindFirstFileExW(
            searchPattern,
            FINDEX_INFO_LEVELS.FindExInfoBasic,
            out var data,
            FINDEX_SEARCH_OPS.FindExSearchNameMatch,
            IntPtr.Zero,
            FindFirstExLargeFetch);

        if (handle == InvalidHandleValue)
            return results;

        try
        {
            var baseDir = trimmed.EndsWith('\\') ? trimmed : trimmed + "\\";
            do
            {
                var name = data.cFileName;
                if (string.IsNullOrEmpty(name) ||
                    (name.Length == 1 && name[0] == '.') ||
                    (name.Length == 2 && name[0] == '.' && name[1] == '.'))
                {
                    continue;
                }

                uint attrs = data.dwFileAttributes;
                bool isReparse = (attrs & FileAttributeReparsePoint) != 0;
                if (isReparse)
                    continue;

                bool isDir = (attrs & FileAttributeDirectory) != 0;
                bool isCloud = (attrs & (FileAttributeOffline | FileAttributeRecallOnDataAccess)) != 0;
                long size = isDir ? 0 : (((long)data.nFileSizeHigh << 32) | data.nFileSizeLow);

                DateTime mtime = DateTime.MinValue;
                try
                {
                    long ft = data.ftLastWriteTime.ToFileTime();
                    if (ft > 0) mtime = DateTime.FromFileTime(ft);
                }
                catch { }

                results.Add(new FastDirEntry(
                    Name: name,
                    FullPath: baseDir + name,
                    IsDirectory: isDir,
                    IsReparsePoint: isReparse,
                    IsCloudPlaceholder: isCloud,
                    SizeBytes: size,
                    LastWriteTime: mtime));
            }
            while (FindNextFileW(handle, out data));
        }
        finally
        {
            FindClose(handle);
        }

        return results;
    }

    /// <summary>
    /// Computes total logical byte size of a directory tree without following NTFS reparse points
    /// and without allocating per-file FileInfo objects.
    /// </summary>
    public static long CalculateDirectorySize(string rootDir, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            return 0;

        long total = 0;
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch
            {
                continue;
            }

            var children = EnumerateChildren(dir);
            for (int i = 0; i < children.Count; i++)
            {
                if ((i & 255) == 0)
                    ct.ThrowIfCancellationRequested();

                var entry = children[i];
                if (entry.IsDirectory)
                    stack.Push(entry.FullPath);
                else
                    total += entry.SizeBytes;
            }
        }

        return total;
    }

    private static string BuildExtendedSearchPattern(string normalizedPath)
    {
        var withStar = normalizedPath.EndsWith('\\')
            ? normalizedPath + "*"
            : normalizedPath + @"\*";

        if (withStar.StartsWith(@"\\?\", StringComparison.Ordinal))
            return withStar;

        if (withStar.Length >= 240)
        {
            if (withStar.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + withStar[2..];
            return @"\\?\" + withStar;
        }

        return withStar;
    }
}
