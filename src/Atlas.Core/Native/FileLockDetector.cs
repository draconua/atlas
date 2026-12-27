using Atlas.Core.Safety;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Atlas.Core.Native;

public sealed record LockingProcessInfo(
    int ProcessId,
    long StartTimeFileTime,
    string AppName,
    string ProcessName,
    bool IsCriticalSystem,
    bool HasWindow
);

/// <summary>
/// Uses the native Windows Restart Manager API (rstrtmgr.dll) to identify which
/// running processes hold open handles to a locked file or folder.
/// Only sends graceful close requests to user apps with a main window and verifies
/// process identity (PID + start time) before closing. Never force-kills.
/// </summary>
public static class FileLockDetector
{
    private const int RM_SESSION_KEY_LEN = 32;
    private const int CCH_RM_MAX_APP_NAME = 255;
    private const int CCH_RM_MAX_SVC_NAME = 63;
    private const int ERROR_MORE_DATA = 234;

    private static readonly HashSet<string> CriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "services",
        "lsass", "lsm", "winlogon", "dwm", "svchost", "explorer", "fontdrvhost",
        "memory compression", "sihost", "ctfmon", "taskhostw", "audiodg", "atlas"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_APP_NAME + 1)]
        public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCH_RM_MAX_SVC_NAME + 1)]
        public string strServiceShortName;
        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(
        uint pSessionHandle,
        uint nFiles,
        string[] rgsFileNames,
        uint nApplications,
        RM_UNIQUE_PROCESS[]? rgApplications,
        uint nServices,
        string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(
        uint dwSessionHandle,
        out uint pnProcInfoNeeded,
        ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
        ref uint lpdwRebootReasons);

    public static bool IsCriticalProcessName(string? processName, int pid = -1)
    {
        if (pid >= 0 && (pid <= 4 || pid == Environment.ProcessId))
            return true;
        if (string.IsNullOrWhiteSpace(processName))
            return false;
        var clean = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;
        return CriticalProcessNames.Contains(clean);
    }

    public static List<LockingProcessInfo> FindLockingProcesses(string targetPath, int maxDirectorySamples = 25)
    {
        var results = new List<LockingProcessInfo>();
        if (string.IsNullOrWhiteSpace(targetPath)) return results;

        var files = CollectSampleFiles(targetPath, maxDirectorySamples);
        if (files.Length == 0) return results;

        var key = new StringBuilder(RM_SESSION_KEY_LEN + 1);
        int hr = RmStartSession(out uint handle, 0, key);
        if (hr != 0) return results;

        try
        {
            hr = RmRegisterResources(handle, (uint)files.Length, files, 0, null, 0, null);
            if (hr != 0) return results;

            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint needed = 0;
                uint count = 0;
                uint rebootReasons = 0;

                hr = RmGetList(handle, out needed, ref count, null, ref rebootReasons);
                if (hr == 0 && needed == 0) return results;
                if (hr != ERROR_MORE_DATA || needed == 0) return results;

                count = needed;
                var info = new RM_PROCESS_INFO[count];
                hr = RmGetList(handle, out needed, ref count, info, ref rebootReasons);
                if (hr == ERROR_MORE_DATA) continue;
                if (hr != 0) return results;

                var seenPids = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    var item = info[i];
                    int pid = item.Process.dwProcessId;
                    if (!seenPids.Add(pid)) continue;

                    long startFileTime = ((long)item.Process.ProcessStartTime.dwHighDateTime << 32) |
                                         (uint)item.Process.ProcessStartTime.dwLowDateTime;

                    string procName = "";
                    bool hasWindow = false;
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        procName = p.ProcessName;
                        hasWindow = p.MainWindowHandle != IntPtr.Zero;
                    }
                    catch
                    {
                        procName = item.strServiceShortName ?? "";
                    }

                    bool isCritical = item.ApplicationType == RM_APP_TYPE.RmCritical ||
                                      item.ApplicationType == RM_APP_TYPE.RmExplorer ||
                                      item.ApplicationType == RM_APP_TYPE.RmService ||
                                      IsCriticalProcessName(procName, pid);

                    var appName = !string.IsNullOrWhiteSpace(item.strAppName)
                        ? item.strAppName.Trim()
                        : (!string.IsNullOrWhiteSpace(procName) ? procName : $"PID {pid}");

                    results.Add(new LockingProcessInfo(pid, startFileTime, appName, procName, isCritical, hasWindow));
                }
                break;
            }
        }
        catch { }
        finally
        {
            try { RmEndSession(handle); } catch { }
        }

        return results.OrderBy(r => r.IsCriticalSystem).ThenBy(r => r.AppName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Sends a graceful CloseMainWindow request ONLY to non-critical user apps with a visible window
    /// after verifying their PID start time matches. Never force-kills to prevent losing unsaved data.
    /// </summary>
    public static (int Closed, int Refused, int Failed) TryCloseProcesses(IEnumerable<LockingProcessInfo> processes)
    {
        int closed = 0, refused = 0, failed = 0;

        foreach (var info in processes)
        {
            if (info.IsCriticalSystem || !info.HasWindow || IsCriticalProcessName(info.ProcessName, info.ProcessId))
            {
                refused++;
                continue;
            }

            try
            {
                using var proc = Process.GetProcessById(info.ProcessId);
                if (IsCriticalProcessName(proc.ProcessName, proc.Id))
                {
                    refused++;
                    continue;
                }

                // Guard against PID reuse between dialog open and close click
                if (info.StartTimeFileTime > 0)
                {
                    long actualStart;
                    try { actualStart = proc.StartTime.ToFileTimeUtc(); }
                    catch { refused++; continue; }

                    if (Math.Abs(actualStart - info.StartTimeFileTime) > TimeSpan.FromSeconds(2).Ticks)
                    {
                        refused++;
                        continue;
                    }
                }

                if (proc.MainWindowHandle == IntPtr.Zero)
                {
                    refused++;
                    continue;
                }

                if (!proc.CloseMainWindow())
                {
                    failed++;
                    continue;
                }

                if (proc.WaitForExit(2500))
                    closed++;
                else
                    failed++; // User may have a "Save changes?" prompt open — do NOT force-kill!
            }
            catch (ArgumentException)
            {
                closed++;
            }
            catch
            {
                failed++;
            }
        }

        return (closed, refused, failed);
    }

    private static string[] CollectSampleFiles(string targetPath, int maxFiles)
    {
        var full = Path.GetFullPath(targetPath);
        if (File.Exists(full))
            return [full];

        if (!Directory.Exists(full) || SafetyGuard.IsReparsePoint(full))
            return [];

        var list = new List<string>();
        try
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = true,
                MaxRecursionDepth = 4
            };
            foreach (var f in Directory.EnumerateFiles(full, "*", opts))
            {
                list.Add(f);
                if (list.Count >= maxFiles) break;
            }
        }
        catch { }

        return list.ToArray();
    }
}
