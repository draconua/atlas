use crate::journal;
use crate::portable::PortablePaths;
use crate::types::{
    DriverCheckResult, DriverIssue, DriverUpdateInfo, DriverUpdateInstallResult,
    DriverUpdatesSearchResult, StartupEntry,
};
use chrono::Utc;
use std::collections::HashMap;
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};

#[cfg(windows)]
use winreg::{
    enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WRITE},
    RegKey, RegValue,
};

const APPROVED_RUN_PATH: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
const APPROVED_FOLDER_PATH: &str =
    r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

#[cfg(windows)]
pub fn is_elevated() -> bool {
    use windows_sys::Win32::Foundation::{CloseHandle, HANDLE};
    use windows_sys::Win32::Security::{
        GetTokenInformation, TokenElevation, TOKEN_ELEVATION, TOKEN_QUERY,
    };
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    unsafe {
        let mut token: HANDLE = std::ptr::null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return false;
        }
        let mut elevation = TOKEN_ELEVATION { TokenIsElevated: 0 };
        let mut ret_len = 0u32;
        let ok = GetTokenInformation(
            token,
            TokenElevation,
            &mut elevation as *mut _ as *mut _,
            std::mem::size_of::<TOKEN_ELEVATION>() as u32,
            &mut ret_len,
        );
        CloseHandle(token);
        ok != 0 && elevation.TokenIsElevated != 0
    }
}

#[cfg(not(windows))]
pub fn is_elevated() -> bool {
    false
}

#[cfg(windows)]
pub fn relaunch_as_admin() -> Result<(), String> {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::UI::Shell::{ShellExecuteExW, SHELLEXECUTEINFOW};

    let exe = std::env::current_exe()
        .map_err(|e| format!("Не удалось определить путь к Atlas: {}", e))?;
    let verb: Vec<u16> = OsStr::new("runas").encode_wide().chain(Some(0)).collect();
    let file: Vec<u16> = exe.as_os_str().encode_wide().chain(Some(0)).collect();

    let mut info = SHELLEXECUTEINFOW {
        cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: 0,
        hwnd: std::ptr::null_mut(),
        lpVerb: verb.as_ptr(),
        lpFile: file.as_ptr(),
        lpParameters: std::ptr::null(),
        lpDirectory: std::ptr::null(),
        nShow: 1, // SW_SHOWNORMAL
        hInstApp: std::ptr::null_mut(),
        lpIDList: std::ptr::null_mut(),
        lpClass: std::ptr::null(),
        hkeyClass: std::ptr::null_mut(),
        dwHotKey: 0,
        Anonymous: unsafe { std::mem::zeroed() },
        hProcess: std::ptr::null_mut(),
    };

    let ok = unsafe { ShellExecuteExW(&mut info) };
    if ok == 0 {
        return Err("Перезапуск от имени администратора был отменён.".to_string());
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn relaunch_as_admin() -> Result<(), String> {
    Err("Доступно только в Windows".to_string())
}

pub fn list_startup_entries() -> Vec<StartupEntry> {
    let mut entries = Vec::new();

    #[cfg(windows)]
    {
        let approved_user_run = read_startup_approved(HKEY_CURRENT_USER, APPROVED_RUN_PATH);
        let approved_sys_run = read_startup_approved(HKEY_LOCAL_MACHINE, APPROVED_RUN_PATH);
        let approved_user_folder = read_startup_approved(HKEY_CURRENT_USER, APPROVED_FOLDER_PATH);
        let approved_sys_folder = read_startup_approved(HKEY_LOCAL_MACHINE, APPROVED_FOLDER_PATH);

        let empty_approved: HashMap<String, bool> = HashMap::new();
        let reg_sources = [
            (
                HKEY_CURRENT_USER,
                "HKCU",
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                "HKCU\\...\\Run",
                "user",
                &approved_user_run,
                true,
            ),
            (
                HKEY_CURRENT_USER,
                "HKCU",
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                "HKCU\\...\\RunOnce",
                "user",
                &empty_approved,
                false,
            ),
            (
                HKEY_LOCAL_MACHINE,
                "HKLM",
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                "HKLM\\...\\Run",
                "system",
                &approved_sys_run,
                true,
            ),
            (
                HKEY_LOCAL_MACHINE,
                "HKLM",
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                "HKLM\\...\\RunOnce",
                "system",
                &empty_approved,
                false,
            ),
        ];

        for (hive, hive_label, sub_path, location, scope, approved_map, can_toggle) in reg_sources {
            let root = RegKey::predef(hive);
            let Ok(key) = root.open_subkey_with_flags(sub_path, KEY_READ) else {
                continue;
            };
            for (name, val) in key.enum_values().filter_map(|v| v.ok()) {
                let command = val.to_string();
                let enabled = approved_map.get(&name.to_lowercase()).copied().unwrap_or(true);
                let target_path = extract_exe_path(&command);
                entries.push(StartupEntry {
                    id: format!("{}:{}", location, name),
                    name: name.clone(),
                    command,
                    location: location.to_string(),
                    scope: scope.to_string(),
                    source_type: "registry".to_string(),
                    enabled,
                    target_path,
                    registry_hive: Some(hive_label.to_string()),
                    registry_subkey: Some(APPROVED_RUN_PATH.to_string()),
                    value_name: name,
                    can_toggle,
                });
            }
        }

        // Startup folders with real StartupApproved status
        let mut folders = Vec::new();
        if let Ok(appdata) = std::env::var("APPDATA") {
            folders.push((
                PathBuf::from(appdata)
                    .join("Microsoft")
                    .join("Windows")
                    .join("Start Menu")
                    .join("Programs")
                    .join("Startup"),
                "Папка автозагрузки (Пользователь)",
                "user",
                "HKCU",
                &approved_user_folder,
            ));
        }
        if let Ok(pdata) = std::env::var("ProgramData") {
            folders.push((
                PathBuf::from(pdata)
                    .join("Microsoft")
                    .join("Windows")
                    .join("Start Menu")
                    .join("Programs")
                    .join("StartUp"),
                "Папка автозагрузки (Все пользователи)",
                "system",
                "HKLM",
                &approved_sys_folder,
            ));
        }

        for (folder, location, scope, hive_label, approved_map) in folders {
            let Ok(rd) = fs::read_dir(&folder) else {
                continue;
            };
            for item in rd.flatten() {
                let p = item.path();
                let name = item.file_name().to_string_lossy().to_string();
                if name.eq_ignore_ascii_case("desktop.ini") {
                    continue;
                }
                let full = p.to_string_lossy().to_string();
                let enabled = approved_map.get(&name.to_lowercase()).copied().unwrap_or(true);
                entries.push(StartupEntry {
                    id: format!("folder:{}", full),
                    name: name.clone(),
                    command: full.clone(),
                    location: location.to_string(),
                    scope: scope.to_string(),
                    source_type: "folder".to_string(),
                    enabled,
                    target_path: Some(full),
                    registry_hive: Some(hive_label.to_string()),
                    registry_subkey: Some(APPROVED_FOLDER_PATH.to_string()),
                    value_name: name,
                    can_toggle: true,
                });
            }
        }
    }

    entries.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
    entries
}

/// Reversibly toggles a startup entry the exact same way Windows Task Manager does (`StartupApproved`).
pub fn set_startup_enabled(
    paths: &PortablePaths,
    entry_id: &str,
    enabled: bool,
) -> Result<bool, String> {
    let entries = list_startup_entries();
    let Some(entry) = entries.into_iter().find(|e| e.id == entry_id) else {
        return Err("Пункт автозагрузки не найден (возможно, список устарел)".to_string());
    };
    if !entry.can_toggle {
        return Err("Одноразовый запуск (RunOnce) не поддерживает переключение".to_string());
    }

    #[cfg(windows)]
    {
        let hive = match entry.registry_hive.as_deref() {
            Some("HKCU") => RegKey::predef(HKEY_CURRENT_USER),
            Some("HKLM") => RegKey::predef(HKEY_LOCAL_MACHINE),
            _ => return Err("Не удалось определить ветку автозагрузки".to_string()),
        };
        let subkey_path = entry
            .registry_subkey
            .as_deref()
            .ok_or_else(|| "Путь автозагрузки не определён".to_string())?;

        let (key, _) = hive
            .create_subkey_with_flags(subkey_path, KEY_WRITE)
            .map_err(|e| {
                if e.raw_os_error() == Some(5) || e.kind() == std::io::ErrorKind::PermissionDenied {
                    "ADMIN_REQUIRED:Для изменения системной автозагрузки нужны права администратора."
                        .to_string()
                } else {
                    format!("Не удалось открыть параметры автозагрузки: {}", e)
                }
            })?;

        let mut bytes = [0u8; 12];
        if enabled {
            bytes[0] = 0x02;
        } else {
            bytes[0] = 0x03;
            // Write current Windows FILETIME (100-ns intervals since 1601-01-01)
            let unix_secs = Utc::now().timestamp().max(0) as u64;
            let filetime = (unix_secs + 11_644_473_600u64) * 10_000_000u64;
            bytes[4..12].copy_from_slice(&filetime.to_le_bytes());
        }

        let reg_val = RegValue {
            vtype: winreg::enums::RegType::REG_BINARY,
            bytes: bytes.to_vec(),
        };
        key.set_raw_value(&entry.value_name, &reg_val).map_err(|e| {
            if e.raw_os_error() == Some(5) || e.kind() == std::io::ErrorKind::PermissionDenied {
                "ADMIN_REQUIRED:Для изменения системной автозагрузки нужны права администратора."
                    .to_string()
            } else {
                format!("Не удалось сохранить состояние автозагрузки: {}", e)
            }
        })?;

        let _ = journal::append(
            paths,
            "system",
            if enabled {
                "Включено в автозагрузке"
            } else {
                "Отключено в автозагрузке"
            },
            "ok",
            Some(&entry.name),
            &entry.location,
            0,
        );
        return Ok(enabled);
    }

    #[cfg(not(windows))]
    Err("Доступно только в Windows".to_string())
}

pub fn check_drivers(paths: &PortablePaths) -> DriverCheckResult {
    let checked_at = Utc::now().to_rfc3339();
    #[cfg(windows)]
    {
        let script = r#"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {
  $all = Get-PnpDevice -ErrorAction Stop
  $issues = $all | Where-Object { $_.Status -ne 'OK' -or ($_.Problem -and $_.Problem -ne 'CM_PROB_NONE') } | ForEach-Object {
    [PSCustomObject]@{
      name = [string]$_.FriendlyName
      class = [string]$_.Class
      status = [string]$_.Status
      errorCode = [int]$_.ConfigManagerErrorCode
      instanceId = [string]$_.InstanceId
      manufacturer = [string]$_.Manufacturer
    }
  }
  [PSCustomObject]@{
    total = ($all | Measure-Object).Count
    issues = @($issues)
  } | ConvertTo-Json -Depth 4 -Compress
} catch {
  [PSCustomObject]@{ error = $_.Exception.Message } | ConvertTo-Json -Compress
}
"#;

        let output = Command::new("powershell.exe")
            .args(["-NoProfile", "-NonInteractive", "-Command", script])
            .output();

        let Ok(out) = output else {
            return DriverCheckResult {
                checked_at,
                total_devices: 0,
                issue_count: 0,
                issues: Vec::new(),
                warning: Some("Не удалось запустить проверку устройств Windows".to_string()),
            };
        };

        let Ok(val) = serde_json::from_slice::<serde_json::Value>(&out.stdout) else {
            return DriverCheckResult {
                checked_at,
                total_devices: 0,
                issue_count: 0,
                issues: Vec::new(),
                warning: Some("Не удалось разобрать ответ системы о драйверах".to_string()),
            };
        };

        if let Some(err) = val.get("error").and_then(|v| v.as_str()) {
            return DriverCheckResult {
                checked_at,
                total_devices: 0,
                issue_count: 0,
                issues: Vec::new(),
                warning: Some(format!("Система вернула ошибку: {}", err)),
            };
        }

        let total = val.get("total").and_then(|v| v.as_u64()).unwrap_or(0) as usize;
        let mut issues = Vec::new();
        if let Some(arr) = val.get("issues").and_then(|v| v.as_array()) {
            for item in arr {
                let code = item.get("errorCode").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
                let status = item
                    .get("status")
                    .and_then(|v| v.as_str())
                    .unwrap_or("Unknown")
                    .to_string();
                if status.eq_ignore_ascii_case("Unknown") && code == 0 {
                    continue;
                }
                let raw_name = item
                    .get("name")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .trim();
                let instance_id = item
                    .get("instanceId")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .to_string();
                let name = if raw_name.is_empty() {
                    instance_id.clone()
                } else {
                    raw_name.to_string()
                };
                issues.push(DriverIssue {
                    name,
                    class: item
                        .get("class")
                        .and_then(|v| v.as_str())
                        .unwrap_or("Неизвестно")
                        .to_string(),
                    status,
                    error_code: code,
                    error_description: describe_pnp_error(code),
                    instance_id,
                    manufacturer: item
                        .get("manufacturer")
                        .and_then(|v| v.as_str())
                        .map(|s| s.to_string())
                        .filter(|s| !s.is_empty()),
                    driver_version: None,
                });
            }
        }

        let _ = journal::append(
            paths,
            "drivers",
            "Ручная проверка драйверов и устройств",
            if issues.is_empty() { "ok" } else { "warning" },
            None,
            &format!(
                "Проверено устройств: {}, с ошибками или без драйвера: {}",
                total,
                issues.len()
            ),
            0,
        );

        return DriverCheckResult {
            checked_at,
            total_devices: total,
            issue_count: issues.len(),
            issues,
            warning: None,
        };
    }

    #[cfg(not(windows))]
    DriverCheckResult {
        checked_at,
        total_devices: 0,
        issue_count: 0,
        issues: Vec::new(),
        warning: Some("Проверка драйверов доступна только в Windows".to_string()),
    }
}

/// Searches official Windows Update catalog for available driver updates.
pub fn search_driver_updates(paths: &PortablePaths) -> DriverUpdatesSearchResult {
    let checked_at = Utc::now().to_rfc3339();
    #[cfg(windows)]
    {
        let script = r#"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {
  $session = New-Object -ComObject Microsoft.Update.Session
  $searcher = $session.CreateUpdateSearcher()
  $res = $searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0")
  $list = @()
  foreach ($u in $res.Updates) {
    $dateStr = ''
    try { if ($u.DriverVerDate) { $dateStr = $u.DriverVerDate.ToString('dd.MM.yyyy') } } catch {}
    $sizeVal = 0
    try { $sizeVal = [int64]$u.MaxDownloadSize } catch {}
    $reboot = $false
    try { $reboot = ($u.InstallationBehavior.RebootBehavior -ne 0) } catch {}
    $list += [PSCustomObject]@{
      id = [string]$u.Identity.UpdateID
      title = [string]$u.Title
      driverClass = [string]$u.DriverClass
      driverModel = [string]$u.DriverModel
      driverProvider = [string]$u.DriverProvider
      driverVerDate = $dateStr
      sizeBytes = $sizeVal
      rebootRequired = $reboot
    }
  }
  [PSCustomObject]@{ updates = $list } | ConvertTo-Json -Depth 4 -Compress
} catch {
  [PSCustomObject]@{ error = $_.Exception.Message } | ConvertTo-Json -Compress
}
"#;
        let output = Command::new("powershell.exe")
            .args(["-NoProfile", "-NonInteractive", "-Command", script])
            .output();

        let Ok(out) = output else {
            return DriverUpdatesSearchResult {
                checked_at,
                updates: Vec::new(),
                warning: Some("Не удалось запустить поиск обновлений драйверов".to_string()),
            };
        };

        let Ok(val) = serde_json::from_slice::<serde_json::Value>(&out.stdout) else {
            return DriverUpdatesSearchResult {
                checked_at,
                updates: Vec::new(),
                warning: Some("Не удалось разобрать ответ службы обновлений Windows".to_string()),
            };
        };

        if let Some(err) = val.get("error").and_then(|v| v.as_str()) {
            return DriverUpdatesSearchResult {
                checked_at,
                updates: Vec::new(),
                warning: Some(format!("Служба обновлений Windows недоступна: {}", err)),
            };
        }

        let mut updates = Vec::new();
        if let Some(arr) = val.get("updates").and_then(|v| v.as_array()) {
            for item in arr {
                let id = item.get("id").and_then(|v| v.as_str()).unwrap_or("").trim().to_string();
                let title = item.get("title").and_then(|v| v.as_str()).unwrap_or("").trim().to_string();
                if id.is_empty() || title.is_empty() {
                    continue;
                }
                updates.push(DriverUpdateInfo {
                    id,
                    title,
                    driver_class: non_empty(item.get("driverClass")),
                    driver_model: non_empty(item.get("driverModel")),
                    driver_provider: non_empty(item.get("driverProvider")),
                    driver_ver_date: non_empty(item.get("driverVerDate")),
                    size_bytes: item.get("sizeBytes").and_then(|v| v.as_u64()).unwrap_or(0),
                    reboot_required: item.get("rebootRequired").and_then(|v| v.as_bool()).unwrap_or(false),
                });
            }
        }

        let _ = journal::append(
            paths,
            "drivers",
            "Поиск обновлений драйверов",
            "ok",
            None,
            &format!("Найдено доступных обновлений Windows Update: {}", updates.len()),
            0,
        );

        return DriverUpdatesSearchResult {
            checked_at,
            updates,
            warning: None,
        };
    }

    #[cfg(not(windows))]
    DriverUpdatesSearchResult {
        checked_at,
        updates: Vec::new(),
        warning: Some("Доступно только в Windows".to_string()),
    }
}

/// Downloads and installs selected official driver updates from Windows Update.
pub fn install_driver_updates(
    paths: &PortablePaths,
    update_ids: Vec<String>,
) -> Result<DriverUpdateInstallResult, String> {
    if update_ids.is_empty() {
        return Err("Не выбраны драйверы для обновления".to_string());
    }
    if !is_elevated() {
        return Err(
            "ADMIN_REQUIRED:Для установки обновлений драйверов нужны права администратора."
                .to_string(),
        );
    }

    #[cfg(windows)]
    {
        let payload = serde_json::to_string(&update_ids).map_err(|e| e.to_string())?;
        let script = r#"
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {
  $ids = @(([Console]::In.ReadToEnd()) | ConvertFrom-Json)
  $session = New-Object -ComObject Microsoft.Update.Session
  $searcher = $session.CreateUpdateSearcher()
  $res = $searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0")
  $toInstall = New-Object -ComObject Microsoft.Update.UpdateColl
  $msgs = @()
  $skipped = 0
  foreach ($u in $res.Updates) {
    if ($ids -contains ([string]$u.Identity.UpdateID)) {
      if (-not $u.EulaAccepted) {
        $skipped++
        $msgs += ("Требуется принять лицензию в Центре обновления Windows: " + $u.Title)
        continue
      }
      [void]$toInstall.Add($u)
    }
  }
  $missing = $ids.Count - ($toInstall.Count + $skipped)
  if ($missing -gt 0) { $skipped += $missing }
  if ($toInstall.Count -eq 0) {
    [PSCustomObject]@{ installed = 0; failed = $skipped; reboot = $false; messages = $msgs } | ConvertTo-Json -Compress
    exit 0
  }
  $downloader = $session.CreateUpdateDownloader()
  $downloader.Updates = $toInstall
  $dlRes = $downloader.Download()
  $ready = New-Object -ComObject Microsoft.Update.UpdateColl
  for ($i = 0; $i -lt $toInstall.Count; $i++) {
    $u = $toInstall.Item($i)
    if ($u.IsDownloaded) {
      [void]$ready.Add($u)
    } else {
      $skipped++
      $msgs += ("Не удалось загрузить: " + $u.Title)
    }
  }
  if ($ready.Count -eq 0) {
    [PSCustomObject]@{ installed = 0; failed = $skipped; reboot = $false; messages = $msgs } | ConvertTo-Json -Compress
    exit 0
  }

  $installer = $session.CreateUpdateInstaller()
  $installer.Updates = $ready
  $inRes = $installer.Install()

  $okCount = 0
  $failCount = $skipped
  for ($i = 0; $i -lt $ready.Count; $i++) {
    $u = $ready.Item($i)
    $r = $inRes.GetUpdateResult($i)
    if ($r.ResultCode -eq 2) {
      $okCount++
      $msgs += ("Установлено: " + $u.Title)
    } else {
      $failCount++
      $msgs += ("Не удалось (" + $r.ResultCode + "): " + $u.Title)
    }
  }
  [PSCustomObject]@{
    installed = $okCount
    failed = $failCount
    reboot = [bool]$inRes.RebootRequired
    messages = $msgs
  } | ConvertTo-Json -Depth 3 -Compress
} catch {
  [PSCustomObject]@{ error = $_.Exception.Message } | ConvertTo-Json -Compress
}
"#;
        let mut child = Command::new("powershell.exe")
            .args(["-NoProfile", "-NonInteractive", "-Command", script])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()
            .map_err(|e| format!("Не удалось запустить установку обновлений: {}", e))?;
        if let Some(mut stdin) = child.stdin.take() {
            let _ = stdin.write_all(payload.as_bytes());
        }
        let output = child.wait_with_output().map_err(|e| e.to_string())?;
        let val: serde_json::Value = serde_json::from_slice(&output.stdout)
            .map_err(|_| "Не удалось прочитать результат установки драйверов".to_string())?;

        if let Some(err) = val.get("error").and_then(|v| v.as_str()) {
            return Err(format!("Ошибка обновления драйверов: {}", err));
        }

        let installed = val.get("installed").and_then(|v| v.as_u64()).unwrap_or(0) as usize;
        let failed = val.get("failed").and_then(|v| v.as_u64()).unwrap_or(0) as usize;
        let reboot_required = val.get("reboot").and_then(|v| v.as_bool()).unwrap_or(false);
        let messages: Vec<String> = val
            .get("messages")
            .and_then(|v| v.as_array())
            .map(|a| a.iter().filter_map(|x| x.as_str().map(|s| s.to_string())).collect())
            .unwrap_or_default();

        let _ = journal::append(
            paths,
            "drivers",
            "Установка обновлений драйверов",
            if failed == 0 { "ok" } else { "warning" },
            None,
            &format!(
                "Установлено: {}, ошибок: {}{}",
                installed,
                failed,
                if reboot_required { ", нужна перезагрузка" } else { "" }
            ),
            0,
        );

        return Ok(DriverUpdateInstallResult {
            installed,
            failed,
            reboot_required,
            messages,
        });
    }

    #[cfg(not(windows))]
    Err("Доступно только в Windows".to_string())
}

/// Installs an official downloaded driver package from a local `.inf` file using `pnputil`.
pub fn install_driver_from_inf(paths: &PortablePaths, inf_path: &str) -> Result<String, String> {
    let p = Path::new(inf_path);
    if !p.exists() || !p.is_file() {
        return Err("Выбранный файл драйвера не найден".to_string());
    }
    let is_inf = p
        .extension()
        .and_then(|e| e.to_str())
        .map(|e| e.eq_ignore_ascii_case("inf"))
        .unwrap_or(false);
    if !is_inf {
        return Err("Выберите файл драйвера с расширением .inf".to_string());
    }
    if !is_elevated() {
        return Err(
            "ADMIN_REQUIRED:Для установки драйвера из файла .inf нужны права администратора."
                .to_string(),
        );
    }

    let output = Command::new("pnputil.exe")
        .args(["/add-driver", inf_path, "/install"])
        .output()
        .map_err(|e| format!("Не удалось запустить установку драйвера: {}", e))?;

    let ok = output.status.success();
    let msg = if ok {
        format!("Драйвер успешно установлен из {}", p.file_name().unwrap_or_default().to_string_lossy())
    } else {
        format!(
            "Установка драйвера завершилась с кодом {}",
            output.status.code().unwrap_or(-1)
        )
    };

    let _ = journal::append(
        paths,
        "drivers",
        "Установка драйвера из .inf",
        if ok { "ok" } else { "error" },
        Some(inf_path),
        &msg,
        0,
    );

    if ok {
        Ok(msg)
    } else {
        Err(msg)
    }
}

pub fn rescan_pnp_devices() -> Result<String, String> {
    if !is_elevated() {
        return Err(
            "ADMIN_REQUIRED:Для повторного поиска подключённых устройств нужны права администратора."
                .to_string(),
        );
    }
    let status = Command::new("pnputil.exe")
        .arg("/scan-devices")
        .status()
        .map_err(|e| format!("Не удалось запустить опрос устройств: {}", e))?;
    if status.success() {
        Ok("Windows заново опросила подключённые устройства".to_string())
    } else {
        Err(format!(
            "Повторный опрос устройств завершился с кодом {}",
            status.code().unwrap_or(-1)
        ))
    }
}

fn non_empty(v: Option<&serde_json::Value>) -> Option<String> {
    v.and_then(|x| x.as_str())
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
}

#[cfg(windows)]
fn read_startup_approved(hive: winreg::HKEY, path: &str) -> HashMap<String, bool> {
    let mut map = HashMap::new();
    let root = RegKey::predef(hive);
    let Ok(key) = root.open_subkey_with_flags(path, KEY_READ) else {
        return map;
    };
    for (name, val) in key.enum_values().filter_map(|v| v.ok()) {
        let bytes = val.bytes;
        if let Some(&first) = bytes.first() {
            map.insert(name.to_lowercase(), first % 2 == 0);
        }
    }
    map
}

fn extract_exe_path(cmd: &str) -> Option<String> {
    let trimmed = cmd.trim();
    if let Some(rest) = trimmed.strip_prefix('"') {
        if let Some(end) = rest.find('"') {
            return Some(rest[..end].to_string());
        }
    }
    let lower = trimmed.to_lowercase();
    if let Some(pos) = lower.find(".exe") {
        return Some(trimmed[..pos + 4].to_string());
    }
    None
}

fn describe_pnp_error(code: u32) -> String {
    match code {
        0 => "Статус устройства требует внимания (проверьте подключение)".to_string(),
        1 => "Устройство настроено неправильно".to_string(),
        10 => "Устройство не может запуститься".to_string(),
        12 => "Недостаточно свободных ресурсов для устройства".to_string(),
        14 => "Требуется перезагрузка Windows".to_string(),
        18 => "Требуется переустановка драйвера".to_string(),
        19 => "Повреждена запись в реестре для драйвера".to_string(),
        22 => "Устройство отключено вручную".to_string(),
        28 => "Драйвер для этого устройства не установлен".to_string(),
        31 => "Устройство работает неправильно — Windows не смогла загрузить драйвер".to_string(),
        32 => "Служба драйвера отключена в реестре".to_string(),
        37 => "Не удалось инициализировать драйвер устройства".to_string(),
        39 => "Не удалось загрузить драйвер (возможно, повреждён или отсутствует)".to_string(),
        43 => "Устройство сообщило об ошибке и было остановлено Windows".to_string(),
        45 => "Устройство сейчас не подключено к компьютеру".to_string(),
        _ => format!("Ошибка устройства (код Windows {})", code),
    }
}
