use crate::portable::PortablePaths;
use std::path::{Path, PathBuf};

/// Normalizes a Windows path for safe prefix/equality comparisons.
pub fn normalize_path(path: &Path) -> String {
    let raw = path.to_string_lossy().replace('/', "\\");
    let stripped = raw.strip_prefix("\\\\?\\").unwrap_or(&raw);
    stripped.trim_end_matches('\\').to_ascii_lowercase()
}

/// Returns Ok(()) only if the path is safe to remove or quarantine.
pub fn validate_removable_path(target: &Path, portable: &PortablePaths) -> Result<(), String> {
    if !target.exists() {
        return Err(format!("Путь не существует: {}", target.display()));
    }

    let raw = target.to_string_lossy();
    if raw.trim().is_empty() {
        return Err("Пустой путь не может быть удалён".to_string());
    }

    let norm = normalize_path(target);

    // Block drive roots like "c:" or "d:"
    if norm.len() == 2 && norm.as_bytes()[1] == b':' {
        return Err(format!("Запрещено удалять корень диска: {}", target.display()));
    }

    // Never allow deleting symlinks/junctions recursively or touching Atlas itself
    let meta = std::fs::symlink_metadata(target)
        .map_err(|e| format!("Не удалось получить метаданные {}: {}", target.display(), e))?;
    if meta.file_type().is_symlink() {
        return Err(format!(
            "Пропущена символическая ссылка ради безопасности: {}",
            target.display()
        ));
    }

    let canon = std::fs::canonicalize(target).unwrap_or_else(|_| target.to_path_buf());
    let canon_norm = normalize_path(&canon);

    // Protect Atlas's own folder (Wait: allow deleting only if it's NOT inside app_dir/data_dir)
    let app_norm = normalize_path(&portable.app_dir);
    let data_norm = normalize_path(&portable.data_dir);
    if is_same_or_inside(&canon_norm, &data_norm) || is_same_or_inside(&app_norm, &canon_norm) {
        return Err(format!(
            "Запрещено изменять собственные файлы Atlas: {}",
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
        for critical_sub in ["System32", "SysWOW64", "WinSxS", "Boot", "Drivers", "INF", "Fonts"] {
            let critical_path = win_path.join(critical_sub);
            let crit_norm = normalize_path(&critical_path);
            if is_same_or_inside(&canon_norm, &crit_norm) {
                return Err(format!(
                    "Запрещено удалять системные файлы Windows: {}",
                    target.display()
                ));
            }
        }
    }

    for p in exact_protected {
        let p_norm = normalize_path(&p);
        if canon_norm == p_norm {
            return Err(format!(
                "Запрещено удалять защищённую системную или пользовательскую папку: {}",
                target.display()
            ));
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
