using Atlas.App.Helpers;
using Atlas.Core.Native;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace Atlas.App.Views;

/// <summary>
/// Активация Windows/Office через Microsoft Activation Scripts (MAS).
/// irm https://get.activated.win | iex — интерактивное меню MAS;
/// конкретный метод передаётся аргументом скрипта: /HWID, /Ohook, /KMS38, /KMS.
/// </summary>
public partial class ActivationView : UserControl
{
    private const string MasBootstrap = "irm https://get.activated.win | iex";
    private const string WindowsAppId = "55c92734-d682-4d71-983e-d6ec3f16059f";

    private readonly MainWindow _main;

    public ActivationView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
    }

    private void RunHwid_Click(object sender, RoutedEventArgs e) =>
        RunMas("/HWID", "Активация Windows (HWID, постоянная лицензия)");

    private void RunOhook_Click(object sender, RoutedEventArgs e) =>
        RunMas("/Ohook", "Активация Office (Ohook, постоянная активация)");

    private void RunKms38_Click(object sender, RoutedEventArgs e) =>
        RunMas("/KMS38", "Активация Windows KMS38 (до 2038)");

    private void RunOnlineKms_Click(object sender, RoutedEventArgs e) =>
        RunMas("/KMS", "Активация Online KMS (180 дней)");

    private void RunMenu_Click(object sender, RoutedEventArgs e) =>
        RunMasInteractive("Полное меню MAS");

    private void RunMas(string argument, string title)
    {
        if (!StartElevatedMas($"{MasBootstrap} {argument}"))
            return;

        TryJournal($"Запуск MAS ({argument.TrimStart('/')})", title);
        _main.ShowToast(Loc.Pick(
            $"Откроется окно PowerShell: {title}. Подтвердите запрос UAC.",
            $"PowerShell window will open: {title}. Confirm the UAC prompt."));
    }

    private void RunMasInteractive(string title)
    {
        if (!StartElevatedMas(MasBootstrap))
            return;

        TryJournal("Запуск меню MAS", title);
        _main.ShowToast(Loc.Pick(
            "Откроется окно PowerShell с меню MAS. Подтвердите запрос UAC.",
            "MAS menu will open in PowerShell. Confirm the UAC prompt."));
    }

    private bool StartElevatedMas(string psCommand)
    {
        try
        {
            var powershell = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");

            var psi = new ProcessStartInfo
            {
                FileName = powershell,
                Arguments = $"-NoProfile -NoExit -ExecutionPolicy Bypass -Command \"{psCommand}\"",
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return false;
        }
        catch (Win32Exception ex)
        {
            _main.ShowToast(Loc.Pick(
                $"Не удалось запустить PowerShell: {ex.Message}",
                $"Failed to start PowerShell: {ex.Message}"));
            return false;
        }
    }

    private async void CheckStatus_Click(object sender, RoutedEventArgs e)
    {
        CheckBtn.IsEnabled = false;
        StatusBox.Text = Loc.Pick("Проверка состояния лицензии...", "Checking license status...");
        try
        {
            var (text, success) = await QueryActivationStatusAsync();
            StatusBox.Text = text;
            TryJournal("Проверка лицензии", "Проверка статуса активации Windows", success: success);
        }
        catch (Exception ex)
        {
            StatusBox.Text = "Не удалось получить статус: " + ex.Message;
            TryJournal("Проверка лицензии", "Ошибка проверки статуса", success: false, details: ex.Message);
        }
        finally
        {
            CheckBtn.IsEnabled = true;
        }
    }

    private static async Task<(string Text, bool Success)> QueryActivationStatusAsync()
    {
        // Fast path: direct native WMI query bounded to 8s timeout before falling back to PowerShell
        var wmiTask = Task.Run(TryQueryActivationViaWmi);
        var completed = await Task.WhenAny(wmiTask, Task.Delay(TimeSpan.FromSeconds(8)));
        if (completed == wmiTask)
        {
            var wmiResult = await wmiTask;
            if (wmiResult.HasValue)
                return wmiResult.Value;
        }

        // Fallback path via PowerShell CIM if WMI provider timed out or failed
        return await QueryActivationViaPowerShellAsync();
    }

    private static (string Text, bool Success)? TryQueryActivationViaWmi()
    {
        try
        {
            var opts = new System.Management.EnumerationOptions
            {
                Timeout = TimeSpan.FromSeconds(6),
                ReturnImmediately = true
            };
            using var searcher = new ManagementObjectSearcher(
                @"root\CIMV2",
                $"SELECT Name, LicenseStatus, GracePeriodRemaining, PartialProductKey FROM SoftwareLicensingProduct WHERE ApplicationID='{WindowsAppId}' AND PartialProductKey IS NOT NULL",
                opts);

            var sb = new StringBuilder();
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    var key = obj["PartialProductKey"]?.ToString();
                    if (string.IsNullOrWhiteSpace(key)) continue;

                    var name = obj["Name"]?.ToString() ?? "Windows";
                    var statusRaw = obj["LicenseStatus"]?.ToString() ?? "";
                    var graceRaw = obj["GracePeriodRemaining"]?.ToString() ?? "";
                    sb.AppendLine($"{DescribeStatus(name, statusRaw, graceRaw)} (ключ *****-{key})");
                }
            }

            if (sb.Length == 0)
                return ("Активная лицензия Windows не обнаружена.", true);

            return (sb.ToString().TrimEnd(), true);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(string Text, bool Success)> QueryActivationViaPowerShellAsync()
    {
        const string ps = """
            [Console]::OutputEncoding = [Text.Encoding]::UTF8;
            $products = Get-CimInstance SoftwareLicensingProduct -Filter "ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f'" | Where-Object { $_.PartialProductKey };
            if (-not $products) { Write-Output "NO_PRODUCTS"; exit 0 }
            $products | ForEach-Object { "$($_.Name)|$($_.LicenseStatus)|$($_.GracePeriodRemaining)" }
            """;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(ps));
        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var (exitCode, output, error) = await ProcessRunner.RunHiddenAsync(
            powershell,
            ["-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
            Encoding.UTF8,
            cts.Token);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
            return (("Не удалось запросить статус лицензии. " + error).Trim(), false);

        if (output.Contains("NO_PRODUCTS", StringComparison.Ordinal))
            return ("Информация о лицензии Windows не найдена.", false);

        var sb = new StringBuilder();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split('|');
            if (parts.Length < 2) continue;
            sb.AppendLine(DescribeStatus(parts[0], parts[1], parts.Length > 2 ? parts[2] : ""));
        }

        return sb.Length > 0 ? (sb.ToString().TrimEnd(), true) : ("Статус определить не удалось.", false);
    }

    private static string DescribeStatus(string name, string statusRaw, string graceRaw)
    {
        if (!int.TryParse(statusRaw, out var status))
            return $"{name}: статус неизвестен ({statusRaw})";

        int graceDays = int.TryParse(graceRaw, out var g) ? g / 1440 : 0;
        return status switch
        {
            1 => $"✓ {name} — активирована (лицензия активна)",
            5 => $"{name} — режим уведомлений (не активирована)",
            6 => $"{name} — расширенный льготный период ({graceDays} дн.)",
            2 => $"{name} — начальный льготный период ({graceDays} дн.)",
            3 => $"{name} — льготный период после смены оборудования ({graceDays} дн.)",
            0 => $"{name} — не активирована",
            4 => $"{name} — нелицензионный льготный период",
            _ => $"{name} — статус {status}"
        };
    }

    private void TryJournal(string action, string summary, bool success = true, string? details = null)
    {
        try
        {
            _main.Services.Journal.Append("Активация", action, summary, 0, success, details);
        }
        catch { }
    }
}
