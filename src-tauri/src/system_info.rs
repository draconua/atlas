use crate::journal;
use crate::portable::PortablePaths;
use crate::types::{DriverCheckResult, DriverIssue, StartupEntry};
use chrono::Utc;
use std::collections::HashMap;
use std::fs;
use std::path::PathBuf;
use std::process::Command;

#[cfg(windows)]
use winreg::{
    enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ},
    RegKey,
};

pub fn list_startup_entries() -> Vec<StartupEntry> {
    let mut entries = Vec::new();

    #[cfg(windows)]
    {
        let approved_user = read_startup_approved(
            HKEY_CURRENT_USER,
            r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
        );
        let approved_sys = read_startup_approved(
            HKEY_LOCAL_MACHINE,
            r"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run",
        );

        let reg_sources = [
            (
                HKEY_CURRENT_USER,
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                "HKCU\\...\\Run",
                "user",
                &approved_user,
            ),
            (
                HKEY_CURRENT_USER,
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                "HKCU\\...\\RunOnce",
                "user",
                &approved_user,
            ),
            (
                HKEY_LOCAL_MACHINE,
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\Run",
                "HKLM\\...\\Run",
                "system",
                &approved_sys,
            ),
            (
                HKEY_LOCAL_MACHINE,
                r"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
                "HKLM\\...\\RunOnce",
                "system",
                &approved_sys,
            ),
        ];

        for (hive, sub_path, location, scope, approved_map) in reg_sources {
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
                    name,
                    command,
                    location: location.to_string(),
                    scope: scope.to_string(),
                    source_type: "registry".to_string(),
                    enabled,
                    target_path,
                });
            }
        }
    }

    // Startup folders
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
        ));
    }

    for (folder, location, scope) in folders {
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
            entries.push(StartupEntry {
                id: format!("folder:{}", full),
                name,
                command: full.clone(),
                location: location.to_string(),
                scope: scope.to_string(),
                source_type: "folder".to_string(),
                enabled: true,
                target_path: Some(full),
            });
        }
    }

    entries.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
    entries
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
                // Ignore disconnected phantom "Unknown" devices unless they carry a real error code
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
            // In Windows StartupApproved binary flag: 0x02 / 0x06 = enabled, 0x03 = disabled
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
