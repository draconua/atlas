use crate::journal;
use crate::portable::{dir_size_and_count, PortablePaths};
use crate::types::{
    DriveUsageForApp, DropMatchResult, InstalledProgram, LeftoverCandidate, ProgramDetail,
    UninstallOutcome,
};
use std::collections::{HashMap, HashSet};
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use uuid::Uuid;

#[cfg(windows)]
use winreg::{
    enums::{HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_32KEY, KEY_WOW64_64KEY},
    RegKey,
};

const UNINSTALL_PATH: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

pub fn list_installed_programs() -> Vec<InstalledProgram> {
    let mut programs = Vec::new();
    let mut seen = HashSet::new();

    #[cfg(windows)]
    {
        let sources = [
            (
                RegKey::predef(HKEY_LOCAL_MACHINE),
                KEY_READ | KEY_WOW64_64KEY,
                "HKLM",
            ),
            (
                RegKey::predef(HKEY_LOCAL_MACHINE),
                KEY_READ | KEY_WOW64_32KEY,
                "HKLM32",
            ),
            (RegKey::predef(HKEY_CURRENT_USER), KEY_READ, "HKCU"),
        ];

        for (root, flags, hive_label) in sources {
            let Ok(uninstall_key) = root.open_subkey_with_flags(UNINSTALL_PATH, flags) else {
                continue;
            };
            for sub_name in uninstall_key.enum_keys().filter_map(|k| k.ok()) {
                let Ok(sub) = uninstall_key.open_subkey_with_flags(&sub_name, flags) else {
                    continue;
                };
                // Skip system components and updates
                let sys_comp: u32 = sub.get_value("SystemComponent").unwrap_or(0);
                if sys_comp == 1 {
                    continue;
                }
                let release_type: String = sub.get_value("ReleaseType").unwrap_or_default();
                if matches!(
                    release_type.as_str(),
                    "Update" | "Security Update" | "Hotfix"
                ) {
                    continue;
                }
                let name: String = sub.get_value("DisplayName").unwrap_or_default();
                let name = name.trim().to_string();
                if name.is_empty() {
                    continue;
                }

                let uninstall_string: Option<String> = sub
                    .get_value::<String, _>("UninstallString")
                    .ok()
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty());
                let quiet_uninstall_string: Option<String> = sub
                    .get_value::<String, _>("QuietUninstallString")
                    .ok()
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty());
                if uninstall_string.is_none() && quiet_uninstall_string.is_none() {
                    continue;
                }

                let dedup_key = format!(
                    "{}|{}",
                    name.to_lowercase(),
                    sub.get_value::<String, _>("DisplayVersion")
                        .unwrap_or_default()
                        .to_lowercase()
                );
                if !seen.insert(dedup_key) {
                    continue;
                }

                let publisher: Option<String> = sub
                    .get_value::<String, _>("Publisher")
                    .ok()
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty());
                let version: Option<String> = sub
                    .get_value::<String, _>("DisplayVersion")
                    .ok()
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty());
                let install_date: Option<String> = sub
                    .get_value::<String, _>("InstallDate")
                    .ok()
                    .map(|s| format_install_date(s.trim()))
                    .filter(|s| !s.is_empty());
                let install_location: Option<String> = sub
                    .get_value::<String, _>("InstallLocation")
                    .ok()
                    .map(|s| s.trim().trim_matches('"').to_string())
                    .filter(|s| !s.is_empty() && Path::new(s).exists());
                let display_icon: Option<String> = sub
                    .get_value::<String, _>("DisplayIcon")
                    .ok()
                    .map(|s| s.trim().to_string())
                    .filter(|s| !s.is_empty());
                let estimated_kb: u32 = sub.get_value("EstimatedSize").unwrap_or(0);

                programs.push(InstalledProgram {
                    id: format!("{}:{}", hive_label, sub_name),
                    name,
                    publisher,
                    version,
                    install_date,
                    install_location,
                    uninstall_string,
                    quiet_uninstall_string,
                    estimated_size_bytes: (estimated_kb as u64) * 1024,
                    registry_key: format!("{}\\{}", UNINSTALL_PATH, sub_name),
                    registry_hive: hive_label.to_string(),
                    display_icon,
                });
            }
        }
    }

    programs.sort_by(|a, b| a.name.to_lowercase().cmp(&b.name.to_lowercase()));
    programs
}

pub fn inspect_program(program: &InstalledProgram) -> ProgramDetail {
    let candidates = find_leftover_candidates(program);
    let mut drive_map: HashMap<String, (u64, usize)> = HashMap::new();
    let mut total_bytes = 0u64;

    for c in &candidates {
        if c.kind == "registry" {
            continue;
        }
        total_bytes += c.size_bytes;
        if let Some(drive) = &c.drive {
            let entry = drive_map.entry(drive.clone()).or_insert((0, 0));
            entry.0 += c.size_bytes;
            entry.1 += 1;
        }
    }

    let mut drives: Vec<DriveUsageForApp> = drive_map
        .into_iter()
        .map(|(drive, (bytes, path_count))| DriveUsageForApp {
            drive,
            bytes,
            path_count,
        })
        .collect();
    drives.sort_by(|a, b| b.bytes.cmp(&a.bytes));

    ProgramDetail {
        program: program.clone(),
        candidates,
        total_bytes,
        drives,
    }
}

pub fn find_leftover_candidates(program: &InstalledProgram) -> Vec<LeftoverCandidate> {
    let mut candidates = Vec::new();
    let mut seen_paths: HashSet<String> = HashSet::new();

    // 1. Install directory if present
    if let Some(loc) = &program.install_location {
        let p = Path::new(loc);
        if p.exists() && is_specific_install_dir(p) {
            let key = p.to_string_lossy().to_lowercase();
            if seen_paths.insert(key) {
                let (sz, _) = dir_size_and_count(p);
                candidates.push(LeftoverCandidate {
                    id: Uuid::new_v4().to_string(),
                    kind: "folder".to_string(),
                    path: loc.clone(),
                    name: p
                        .file_name()
                        .map(|n| n.to_string_lossy().to_string())
                        .unwrap_or_else(|| loc.clone()),
                    size_bytes: sz,
                    reason: format!(
                        "Папка установки, указанная в реестре для «{}»",
                        program.name
                    ),
                    confidence: "high".to_string(),
                    category: "install".to_string(),
                    suggested_backup: false,
                    is_dir: true,
                    drive: extract_drive(loc),
                });
            }
        }
    }

    // Build safe search tokens from app name and publisher
    let tokens = build_match_tokens(&program.name, program.publisher.as_deref());

    let mut search_roots: Vec<(PathBuf, &str, &str, bool)> = Vec::new();
    if let Ok(roaming) = std::env::var("APPDATA") {
        search_roots.push((
            PathBuf::from(roaming),
            "Настройки и профиль пользователя (AppData\\Roaming)",
            "settings",
            true,
        ));
    }
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let local_p = PathBuf::from(&local);
        search_roots.push((
            local_p.clone(),
            "Локальные данные приложения (AppData\\Local — может содержать профиль или кэш)",
            "data",
            true,
        ));
        search_roots.push((
            local_p.join("Programs"),
            "Установленные файлы пользователя (AppData\\Local\\Programs)",
            "install",
            false,
        ));
    }
    if let Ok(up) = std::env::var("USERPROFILE") {
        let up_p = PathBuf::from(up);
        search_roots.push((
            up_p.join("AppData").join("LocalLow"),
            "Данные приложения (AppData\\LocalLow)",
            "data",
            true,
        ));
        search_roots.push((
            up_p.join("Documents"),
            "Возможные сохранения или профили (Документы)",
            "settings",
            true,
        ));
    }
    if let Ok(pdata) = std::env::var("ProgramData") {
        search_roots.push((
            PathBuf::from(pdata),
            "Общие данные программы (ProgramData)",
            "data",
            false,
        ));
    }

    for (root, root_label, category, suggest_backup) in search_roots {
        let Ok(entries) = fs::read_dir(&root) else {
            continue;
        };
        for entry in entries.flatten() {
            let entry_path = entry.path();
            if !entry_path.is_dir() {
                continue;
            }
            let dir_name = entry.file_name().to_string_lossy().to_string();
            let dir_norm = normalize_token(&dir_name);
            if dir_norm.len() < 3 {
                continue;
            }

            let Some((matched_token, confidence)) = match_folder_name(&dir_norm, &tokens) else {
                continue;
            };

            let full = entry_path.to_string_lossy().to_string();
            let key = full.to_lowercase();
            if !seen_paths.insert(key) {
                continue;
            }

            let (sz, _) = dir_size_and_count(&entry_path);
            let reason = format!(
                "{} — имя папки совпадает с «{}»",
                root_label, matched_token
            );
            candidates.push(LeftoverCandidate {
                id: Uuid::new_v4().to_string(),
                kind: "folder".to_string(),
                path: full.clone(),
                name: dir_name,
                size_bytes: sz,
                reason,
                confidence: confidence.to_string(),
                category: category.to_string(),
                suggested_backup: suggest_backup && sz > 0,
                is_dir: true,
                drive: extract_drive(&full),
            });
        }
    }

    // Add registry entry reference
    candidates.push(LeftoverCandidate {
        id: Uuid::new_v4().to_string(),
        kind: "registry".to_string(),
        path: format!("{}\\{}", program.registry_hive, program.registry_key),
        name: program
            .registry_key
            .rsplit('\\')
            .next()
            .unwrap_or(&program.registry_key)
            .to_string(),
        size_bytes: 0,
        reason: "Запись о программе в ветке удаления Windows".to_string(),
        confidence: "high".to_string(),
        category: "registry".to_string(),
        suggested_backup: false,
        is_dir: false,
        drive: None,
    });

    candidates.sort_by(|a, b| {
        conf_rank(&b.confidence)
            .cmp(&conf_rank(&a.confidence))
            .then_with(|| b.size_bytes.cmp(&a.size_bytes))
    });
    candidates
}

fn conf_rank(c: &str) -> u8 {
    match c {
        "high" => 3,
        "medium" => 2,
        _ => 1,
    }
}

pub fn resolve_dropped_path(dropped_path: &str) -> DropMatchResult {
    let p = Path::new(dropped_path);
    let resolved = if p
        .extension()
        .and_then(|e| e.to_str())
        .map(|e| e.eq_ignore_ascii_case("lnk"))
        .unwrap_or(false)
    {
        resolve_lnk_targets(&[dropped_path.to_string()])
            .get(dropped_path)
            .cloned()
            .filter(|s| !s.is_empty())
    } else {
        Some(dropped_path.to_string())
    };

    let programs = list_installed_programs();
    let probe = resolved.as_deref().unwrap_or(dropped_path);
    let probe_stem = Path::new(probe)
        .file_stem()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_default();
    let probe_norm = normalize_token(&probe_stem);

    // 1. Try install location match using proper path component comparison
    let probe_path = Path::new(probe);
    let matched = programs
        .iter()
        .find(|prog| {
            if let Some(loc) = &prog.install_location {
                let loc_path = Path::new(loc);
                if probe_path.starts_with(loc_path) {
                    return true;
                }
            }
            if let Some(icon) = &prog.display_icon {
                let icon_l = icon.to_lowercase();
                if probe_stem.len() >= 4 && icon_l.contains(&probe_stem.to_lowercase()) {
                    return true;
                }
            }
            false
        })
        .cloned()
        // 2. Fallback to name token match
        .or_else(|| {
            if probe_norm.len() < 3 {
                return None;
            }
            programs
                .into_iter()
                .find(|prog| {
                    let pn = normalize_token(&prog.name);
                    pn == probe_norm || pn.contains(&probe_norm) || probe_norm.contains(&pn)
                })
        });

    if let Some(prog) = matched {
        return DropMatchResult {
            dropped_path: dropped_path.to_string(),
            resolved_path: resolved,
            note: format!("Найдена установленная программа: {}", prog.name),
            matched_program: Some(prog),
            fallback_candidates: Vec::new(),
        };
    }

    // No registry match — still offer best-effort folder scan (e.g. portable app)
    let fallback_name = Path::new(probe)
        .file_stem()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_else(|| "Приложение".to_string());
    let fake = InstalledProgram {
        id: "dropped".to_string(),
        name: fallback_name,
        publisher: None,
        version: None,
        install_date: None,
        install_location: Path::new(probe)
            .parent()
            .filter(|dir| is_specific_install_dir(dir))
            .map(|d| d.to_string_lossy().to_string()),
        uninstall_string: None,
        quiet_uninstall_string: None,
        estimated_size_bytes: 0,
        registry_key: String::new(),
        registry_hive: String::new(),
        display_icon: None,
    };
    let mut fallback = find_leftover_candidates(&fake);
    fallback.retain(|c| c.kind != "registry");

    DropMatchResult {
        dropped_path: dropped_path.to_string(),
        resolved_path: resolved,
        matched_program: None,
        fallback_candidates: fallback,
        note: "Точной записи в реестре не найдено — Atlas показал вероятные папки на диске."
            .to_string(),
    }
}

/// Re-reads the installed program record from Windows Registry by `program_id`
/// so command execution never trusts arbitrary strings sent from the WebView.
pub fn run_native_uninstaller_by_id(
    paths: &PortablePaths,
    program_id: &str,
) -> Result<UninstallOutcome, String> {
    let programs = list_installed_programs();
    let program = programs
        .into_iter()
        .find(|p| p.id == program_id)
        .ok_or_else(|| "Программа не найдена в реестре Windows (возможно, уже удалена)".to_string())?;

    let cmd_str = program
        .uninstall_string
        .as_deref()
        .ok_or_else(|| "У этой программы не указана штатная команда удаления".to_string())?;

    let (exe, args) = split_command_line(cmd_str);
    let mut cmd = Command::new(&exe);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        if !args.is_empty() {
            cmd.raw_arg(&args);
        }
    }
    #[cfg(not(windows))]
    {
        if !args.is_empty() {
            cmd.arg(&args);
        }
    }

    let status = cmd
        .status()
        .map_err(|e| format!("Не удалось запустить деинсталлятор ({}): {}", exe, e))?;

    let code = status.code();
    let still_installed = list_installed_programs().iter().any(|p| p.id == program_id);
    let (outcome_status, msg, log_status) = match code {
        Some(0) => (
            "completed",
            if still_installed {
                "Деинсталлятор завершился, но запись ещё остаётся в реестре".to_string()
            } else {
                "Штатное удаление завершено успешно".to_string()
            },
            "ok",
        ),
        Some(3010) | Some(1641) => (
            "reboot_required",
            "Штатное удаление завершено, но для полного эффекта требуется перезагрузка Windows".to_string(),
            "warning",
        ),
        Some(1602) | Some(1223) => (
            "cancelled",
            "Удаление было отменено пользователем".to_string(),
            "warning",
        ),
        _ => (
            "failed",
            format!(
                "Деинсталлятор завершился с кодом {}",
                code.unwrap_or(-1)
            ),
            "warning",
        ),
    };

    let _ = journal::append(
        paths,
        "uninstall",
        "Запуск штатного удаления",
        log_status,
        Some(&program.name),
        &msg,
        program.estimated_size_bytes,
    );

    Ok(UninstallOutcome {
        status: outcome_status.to_string(),
        exit_code: code,
        message: msg,
        program_still_installed: still_installed,
    })
}

/// Resolves a batch of `.lnk` files to their target paths via one safe PowerShell COM call.
pub fn resolve_lnk_targets(lnk_paths: &[String]) -> HashMap<String, String> {
    let mut map = HashMap::new();
    if lnk_paths.is_empty() {
        return map;
    }
    #[cfg(windows)]
    {
        let Ok(payload) = serde_json::to_string(lnk_paths) else {
            return map;
        };
        let script = r#"
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$raw = [Console]::In.ReadToEnd()
$paths = $raw | ConvertFrom-Json
$shell = New-Object -ComObject WScript.Shell
$out = @{}
foreach ($p in $paths) {
  try {
    $sc = $shell.CreateShortcut($p)
    $out[$p] = [string]$sc.TargetPath
  } catch {
    $out[$p] = ''
  }
}
$out | ConvertTo-Json -Compress
"#;
        let child = Command::new("powershell.exe")
            .args(["-NoProfile", "-NonInteractive", "-Command", script])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn();
        if let Ok(mut child) = child {
            if let Some(mut stdin) = child.stdin.take() {
                let _ = stdin.write_all(payload.as_bytes());
            }
            if let Ok(output) = child.wait_with_output() {
                if let Ok(parsed) =
                    serde_json::from_slice::<HashMap<String, String>>(&output.stdout)
                {
                    map = parsed;
                }
            }
        }
    }
    map
}

fn split_command_line(cmd: &str) -> (String, String) {
    let trimmed = cmd.trim();
    if let Some(after_quote) = trimmed.strip_prefix('"') {
        if let Some(end) = after_quote.find('"') {
            return (
                after_quote[..end].to_string(),
                after_quote[end + 1..].trim().to_string(),
            );
        }
    }
    if let Some(idx) = trimmed.find(' ') {
        // Check if path before space already exists as exe
        let lower = trimmed.to_lowercase();
        if let Some(exe_pos) = lower.find(".exe ") {
            return (
                trimmed[..exe_pos + 4].to_string(),
                trimmed[exe_pos + 5..].trim().to_string(),
            );
        }
        return (
            trimmed[..idx].to_string(),
            trimmed[idx + 1..].trim().to_string(),
        );
    }
    (trimmed.to_string(), String::new())
}

fn build_match_tokens(name: &str, publisher: Option<&str>) -> Vec<(String, String, bool)> {
    // Returns (normalized_token, display_token, is_primary)
    let mut out = Vec::new();
    let cleaned_name = strip_version_noise(name);
    // First token is the full cleaned app name (eligible for `high` confidence exact match)
    let norm_full = normalize_token(&cleaned_name);
    if norm_full.len() >= 3 {
        out.push((norm_full, cleaned_name.clone(), true));
    }

    // Individual meaningful words (>= 4 chars, excluding generic words)
    let stop_words: HashSet<&str> = [
        "app", "software", "desktop", "windows", "win64", "win32", "x64", "x86", "setup",
        "installer", "update", "updater", "client", "launcher", "player", "viewer", "studio",
        "editor", "tools", "tool", "free", "pro", "plus", "home", "edition", "version", "core",
        "foundation", "corporation", "corp", "inc", "ltd", "llc", "gmbh", "technologies", "labs",
        "systems", "group", "microsoft", "google", "adobe", "jetbrains",
    ]
    .into_iter()
    .collect();

    for word in cleaned_name.split(|c: char| !c.is_alphanumeric()) {
        let w = word.trim();
        let wn = normalize_token(w);
        // Individual words are secondary (at most `medium`) so they never auto-select another app's folder!
        if wn.len() >= 4 && !stop_words.contains(wn.as_str()) && !out.iter().any(|x| x.0 == wn) {
            out.push((wn, w.to_string(), false));
        }
    }

    if let Some(pub_name) = publisher {
        let pn = normalize_token(pub_name);
        if pn.len() >= 5 && !stop_words.contains(pn.as_str()) && !out.iter().any(|x| x.0 == pn) {
            out.push((pn, pub_name.to_string(), false));
        }
    }
    out
}

fn match_folder_name<'a>(
    dir_norm: &str,
    tokens: &'a [(String, String, bool)],
) -> Option<(&'a str, &'static str)> {
    for (tok, display, is_primary) in tokens {
        if dir_norm == tok {
            return Some((display.as_str(), if *is_primary { "high" } else { "medium" }));
        }
    }
    for (tok, display, is_primary) in tokens {
        if tok.len() >= 5 && dir_norm.contains(tok) {
            return Some((display.as_str(), if *is_primary { "medium" } else { "low" }));
        }
    }
    None
}

fn strip_version_noise(name: &str) -> String {
    let mut parts = Vec::new();
    for p in name.split_whitespace() {
        let trimmed = p.trim_matches(|c: char| c == '(' || c == ')' || c == '[' || c == ']');
        let starts_digit = trimmed.chars().next().map(|c| c.is_ascii_digit()).unwrap_or(false);
        if starts_digit && (trimmed.contains('.') || trimmed.len() <= 4) {
            continue;
        }
        if matches!(
            trimmed.to_ascii_lowercase().as_str(),
            "x64" | "x86" | "64-bit" | "32-bit" | "(64-bit)" | "(32-bit)" | "lts"
        ) {
            continue;
        }
        parts.push(p);
    }
    if parts.is_empty() {
        name.to_string()
    } else {
        parts.join(" ")
    }
}

fn normalize_token(input: &str) -> String {
    input
        .chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(|c| c.to_lowercase())
        .collect()
}

fn is_specific_install_dir(p: &Path) -> bool {
    let s = p.to_string_lossy().to_ascii_lowercase();
    let blocked = [
        r"c:\program files",
        r"c:\program files (x86)",
        r"c:\windows",
        r"c:\users",
    ];
    if s.len() <= 3 {
        return false;
    }
    !blocked.contains(&s.trim_end_matches('\\'))
}

fn extract_drive(path: &str) -> Option<String> {
    let bytes = path.as_bytes();
    if bytes.len() >= 2 && bytes[1] == b':' {
        Some(format!("{}:\\", (bytes[0] as char).to_ascii_uppercase()))
    } else {
        None
    }
}

fn format_install_date(raw: &str) -> String {
    if raw.len() == 8 && raw.chars().all(|c| c.is_ascii_digit()) {
        format!("{}.{}.{}", &raw[6..8], &raw[4..6], &raw[0..4])
    } else {
        raw.to_string()
    }
}
