use crate::portable::PortablePaths;
use std::path::{Path, PathBuf};

/// Normalizes a Windows path for safe prefix/equality comparisons.
pub fn normalize_path(path: &Path) -> String {
    let raw = path.to_string_lossy().replace('/', "\\");
    let stripped = raw.strip_prefix("\\\\?\\").unwrap_or(&raw);
    stripped.trim_end_matches('\\').to_ascii_lowercase()
}

pub fn extract_volume(path: &Path) -> Option<String> {
    let norm = normalize_path(path);
    let bytes = norm.as_bytes();
    if bytes.len() >= 2 && bytes[1] == b':' {
        Some(format!("{}:", (bytes[0] as char).to_ascii_uppercase()))
    } else {
        None
    }
}

/// Returns true if metadata indicates a symlink or Windows NTFS reparse point/junction.
pub fn is_link_or_reparse(meta: &std::fs::Metadata) -> bool {
    if meta.file_type().is_symlink() {
        return true;
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;
        if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            return true;
        }
    }
    false
}

/// Returns Ok(()) only if the path is strictly verified safe to remove or quarantine.
pub fn validate_removable_path(target: &Path, portable: &PortablePaths) -> Result<(), String> {
    let raw = target.to_string_lossy();
    if raw.trim().is_empty() {
        return Err("Пустой путь не может быть удалён".to_string());
    }

    let meta = std::fs::symlink_metadata(target)
        .map_err(|e| format!("Не удалось получить метаданные {}: {}", target.display(), e))?;
    if is_link_or_reparse(&meta) {
        return Err(format!(
            "Пропущена ссылка или точка соединения NTFS ради безопасности: {}",
            target.display()
        ));
    }

    let norm = normalize_path(target);
    // Block drive roots like "c:" or "d:"
    if norm.len() == 2 && norm.as_bytes()[1] == b':' {
        return Err(format!("Запрещено удалять корень диска: {}", target.display()));
    }

    // Fail closed if canonicalization fails.
    let canon = std::fs::canonicalize(target)
        .map_err(|e| format!("Не удалось проверить канонический путь {}: {}", target.display(), e))?;
    let canon_norm = normalize_path(&canon);

    // Protect Atlas's own folder (exe, libraries, data/) AND any ancestor containing Atlas.
    let app_canon = std::fs::canonicalize(&portable.app_dir).unwrap_or_else(|_| portable.app_dir.clone());
    let data_canon = std::fs::canonicalize(&portable.data_dir).unwrap_or_else(|_| portable.data_dir.clone());
    let app_norm = normalize_path(&app_canon);
    let data_norm = normalize_path(&data_canon);

    if is_same_or_inside(&canon_norm, &app_norm)
        || is_same_or_inside(&app_norm, &canon_norm)
        || is_same_or_inside(&canon_norm, &data_norm)
        || is_same_or_inside(&data_norm, &canon_norm)
    {
        return Err(format!(
            "Запрещено изменять собственные файлы Atlas или содержащую их папку: {}",
            target.display()
        ));
    }

    // Exact protected roots (cannot delete these folders themselves)
    let mut exact_protected: Vec<PathBuf> = Vec::new();
    for env_key in [
        "WINDIR",
        "SystemRoot",
        "ProgramFiles",
        "ProgramFiles(x86)",
        "ProgramW6432",
        "ProgramData",
        "USERPROFILE",
        "PUBLIC",
        "APPDATA",
        "LOCALAPPDATA",
    ] {
        if let Ok(val) = std::env::var(env_key) {
            exact_protected.push(PathBuf::from(val));
        }
    }
    if let Ok(up) = std::env::var("USERPROFILE") {
        let up_path = PathBuf::from(&up);
        exact_protected.push(up_path.join("AppData"));
        exact_protected.push(up_path.join("AppData").join("LocalLow"));
        exact_protected.push(up_path.join("Desktop"));
        exact_protected.push(up_path.join("Documents"));
        exact_protected.push(up_path.join("Downloads"));
        exact_protected.push(up_path.join("Pictures"));
        exact_protected.push(up_path.join("Videos"));
        exact_protected.push(up_path.join("Music"));
        if let Some(users_root) = up_path.parent() {
            exact_protected.push(users_root.to_path_buf());
        }
    }
    if let Ok(win) = std::env::var("WINDIR") {
        let win_path = PathBuf::from(win);
        exact_protected.push(win_path.join("Temp"));
        // Block anything inside critical Windows directories
        for critical_sub in [
            "System32",
            "SysWOW64",
            "WinSxS",
            "Boot",
            "Drivers",
            "INF",
            "Fonts",
            "Installer",
            "assembly",
        ] {
            let critical_path = win_path.join(critical_sub);
            let crit_canon = std::fs::canonicalize(&critical_path).unwrap_or(critical_path);
            let crit_norm = normalize_path(&crit_canon);
            if is_same_or_inside(&canon_norm, &crit_norm) {
                return Err(format!(
                    "Запрещено удалять системные файлы Windows: {}",
                    target.display()
                ));
            }
        }
    }

    for p in exact_protected {
        let p_canon = std::fs::canonicalize(&p).unwrap_or(p);
        let p_norm = normalize_path(&p_canon);
        if canon_norm == p_norm {
            return Err(format!(
                "Запрещено удалять защищённую системную или пользовательскую папку: {}",
                target.display()
            ));
        }
    }

    // Check inside directory: refuse if it contains any reparse point when deleting recursively.
    if meta.is_dir() {
        check_no_nested_reparse(target)?;
    }

    Ok(())
}

fn check_no_nested_reparse(dir: &Path) -> Result<(), String> {
    let entries = std::fs::read_dir(dir)
        .map_err(|e| format!("Не удалось проверить содержимое {}: {}", dir.display(), e))?;
    for entry in entries {
        let entry = entry.map_err(|e| {
            format!(
                "Ошибка чтения элемента в {}: {}",
                dir.display(),
                e
            )
        })?;
        let p = entry.path();
        let meta = std::fs::symlink_metadata(&p).map_err(|e| {
            format!("Ошибка чтения метаданных {}: {}", p.display(), e)
        })?;
        if is_link_or_reparse(&meta) {
            return Err(format!(
                "Внутри папки найдена символическая ссылка/junction ({}) — операция остановлена ради безопасности.",
                p.display()
            ));
        }
        if meta.is_dir() {
            check_no_nested_reparse(&p)?;
        }
    }
    Ok(())
}

pub fn is_same_or_inside(candidate_norm: &str, root_norm: &str) -> bool {
    if root_norm.is_empty() {
        return false;
    }
    candidate_norm == root_norm
        || candidate_norm
            .strip_prefix(root_norm)
            .map(|rest| rest.starts_with('\\'))
            .unwrap_or(false)
}
