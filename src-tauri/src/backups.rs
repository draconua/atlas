use crate::journal;
use crate::portable::{atomic_write, PortablePaths};
use crate::quarantine::copy_dir_recursive;
use crate::types::{BackupEntry, BackupItem};
use chrono::Utc;
use std::fs;
use std::path::Path;
use uuid::Uuid;

pub fn list(paths: &PortablePaths) -> Vec<BackupItem> {
    let Ok(raw) = fs::read_to_string(&paths.backups_manifest) else {
        return Vec::new();
    };
    let mut items: Vec<BackupItem> = serde_json::from_str(&raw).unwrap_or_default();
    items.sort_by(|a, b| b.created_at.cmp(&a.created_at));
    items
}

pub fn summary(paths: &PortablePaths) -> (usize, u64) {
    let items = list(paths);
    let total: u64 = items.iter().map(|i| i.total_bytes).sum();
    (items.len(), total)
}

fn save_manifest(paths: &PortablePaths, items: &[BackupItem]) -> Result<(), String> {
    let json = serde_json::to_string_pretty(items)
        .map_err(|e| format!("Ошибка сериализации резервных копий: {}", e))?;
    atomic_write(&paths.backups_manifest, json.as_bytes())
}

pub fn create_backup(
    paths: &PortablePaths,
    app_name: &str,
    source_paths: &[String],
) -> Result<BackupItem, String> {
    paths.ensure_dirs()?;
    if source_paths.is_empty() {
        return Err("Не выбраны папки или файлы для резервной копии".to_string());
    }

    let id = Uuid::new_v4().to_string();
    let slug = sanitize_slug(app_name);
    let ts = Utc::now().format("%Y%m%d_%H%M%S");
    let backup_dir = paths.backups_dir.join(format!("{}_{}", slug, ts));
    fs::create_dir_all(&backup_dir)
        .map_err(|e| format!("Не удалось создать папку резервной копии: {}", e))?;

    let mut entries = Vec::new();
    let mut total_bytes = 0u64;

    for (idx, raw_path) in source_paths.iter().enumerate() {
        let src = Path::new(raw_path);
        if !src.exists() {
            continue;
        }
        let base_name = src
            .file_name()
            .map(|n| sanitize_slug(&n.to_string_lossy()))
            .unwrap_or_else(|| format!("item_{}", idx));
        let rel_folder = format!("{:02}_{}", idx + 1, base_name);
        let dst = backup_dir.join(&rel_folder);

        let (size, count) = if src.is_dir() {
            copy_dir_recursive(src, &dst)?
        } else {
            fs::create_dir_all(&dst)
                .map_err(|e| format!("Не удалось создать папку {}: {}", dst.display(), e))?;
            let fname = src
                .file_name()
                .ok_or_else(|| "Некорректное имя файла".to_string())?;
            let target_file = dst.join(fname);
            let copied = fs::copy(src, &target_file)
                .map_err(|e| format!("Не удалось скопировать {}: {}", src.display(), e))?;
            (copied, 1)
        };

        total_bytes += size;
        entries.push(BackupEntry {
            original_path: raw_path.clone(),
            relative_folder: rel_folder,
            size_bytes: size,
            file_count: count,
        });
    }

    if entries.is_empty() {
        let _ = fs::remove_dir_all(&backup_dir);
        return Err("Выбранные пути не найдены на диске".to_string());
    }

    let item = BackupItem {
        id,
        app_name: app_name.to_string(),
        created_at: Utc::now().to_rfc3339(),
        backup_path: backup_dir.to_string_lossy().to_string(),
        entries,
        total_bytes,
    };

    let mut all = list(paths);
    all.push(item.clone());
    save_manifest(paths, &all)?;

    let _ = journal::append(
        paths,
        "backup",
        "Создана резервная копия настроек",
        "ok",
        Some(&item.backup_path),
        &format!("Программа: {} ({} объектов)", app_name, item.entries.len()),
        total_bytes,
    );

    Ok(item)
}

fn sanitize_slug(input: &str) -> String {
    let cleaned: String = input
        .chars()
        .map(|c| {
            if c.is_alphanumeric() || c == '-' || c == '_' {
                c
            } else {
                '_'
            }
        })
        .collect();
    let trimmed = cleaned.trim_matches('_');
    if trimmed.is_empty() {
        "app".to_string()
    } else {
        trimmed.chars().take(48).collect()
    }
}
