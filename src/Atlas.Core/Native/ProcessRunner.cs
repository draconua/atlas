using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Atlas.Core.Native;

/// <summary>
/// Shared helper for running hidden console utilities (winget, pnputil, sc) without
/// flashing windows, buffer deadlocks, or orphaned child processes on cancellation.
/// </summary>
public static class ProcessRunner
{
    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunHiddenAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        Encoding? encoding = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var enc = encoding ?? Encoding.UTF8;
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = enc,
            StandardErrorEncoding = enc
        };
        for (int i = 0; i < arguments.Count; i++)
            psi.ArgumentList.Add(arguments[i]);

        using var proc = Process.Start(psi);
        if (proc is null)
            return (-1, "", $"Не удалось запустить {Path.GetFileName(fileName)}.");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch { }
            throw;
        }
    }

    public static Encoding GetOemEncodingSafe()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch
        {
            return Encoding.UTF8;
        }
    }
}
