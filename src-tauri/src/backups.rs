use crate::journal;
use crate::portable::{atomic_write, PortablePaths};
use crate::quarantine::copy_dir_strict;
use crate::types::{BackupEntry, BackupItem};
use chrono::Utc;
use std::fs;
use std::path::Path;
use std::sync::Mutex;
use uuid::Uuid;

static BACKUPS_LOCK: Mutex<()> = Mutex::new(());

pub fn list(paths: &PortablePaths) -> Result<Vec<BackupItem>, String> {
    let _guard = BACKUPS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    load_manifest_unlocked(paths)
}

pub fn list_or_empty(paths: &PortablePaths) -> Vec<BackupItem> {
    list(paths).unwrap_or_default()
}

fn load_manifest_unlocked(paths: &PortablePaths) -> Result<Vec<BackupItem>, String> {
    if !paths.backups_manifest.exists() {
        return Ok(Vec::new());
    }
    let raw = fs::read_to_string(&paths.backups_manifest)
        .map_err(|e| format!("Не удалось прочитать manifest резервных копий: {}", e))?;
    let mut items: Vec<BackupItem> = serde_json::from_str(&raw).map_err(|e| {
        format!(
            "Файл manifest.json резервных копий повреждён ({}). Перезапись заблокирована.",
            e
        )
    })?;
    // Resolve portable relative folder names against current backups_dir so moving Atlas folder works!
    for item in &mut items {
        let p = Path::new(&item.backup_path);
        if p.is_relative() {
            item.backup_path = paths.backups_dir.join(p).to_string_lossy().to_string();
        }
    }
    items.sort_by(|a, b| b.created_at.cmp(&a.created_at));
    Ok(items)
}

pub fn summary(paths: &PortablePaths) -> (usize, u64) {
    let items = list_or_empty(paths);
    let total: u64 = items.iter().map(|i| i.total_bytes).sum();
    (items.len(), total)
}

fn save_manifest_unlocked(paths: &PortablePaths, items: &[BackupItem]) -> Result<(), String> {
    // Store backup_path relative to backups_dir when inside it for full portability.
    let portable_items: Vec<BackupItem> = items
        .iter()
        .map(|it| {
            let mut copy = it.clone();
            if let Ok(rel) = Path::new(&it.backup_path).strip_prefix(&paths.backups_dir) {
                copy.backup_path = rel.to_string_lossy().to_string();
            }
            copy
        })
        .collect();
    let json = serde_json::to_string_pretty(&portable_items)
        .map_err(|e| format!("Ошибка сериализации резервных копий: {}", e))?;
    atomic_write(&paths.backups_manifest, json.as_bytes())
}

pub fn create_backup(
    paths: &PortablePaths,
    app_name: &str,
    source_paths: &[String],
) -> Result<BackupItem, String> {
    let _guard = BACKUPS_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    paths.ensure_dirs()?;
    if source_paths.is_empty() {
        return Err("Не выбраны папки или файлы для резервной копии".to_string());
    }

    let mut all = load_manifest_unlocked(paths)?;

    let id = Uuid::new_v4().to_string();
    let slug = sanitize_slug(app_name);
    let ts = Utc::now().format("%Y%m%d_%H%M%S");
    let short_id = &id[..6];
    let folder_name = format!("{}_{}_{}", slug, ts, short_id);
    let backup_dir = paths.backups_dir.join(&folder_name);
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

        let res = if src.is_dir() {
            copy_dir_strict(src, &dst)
        } else {
            fs::create_dir_all(&dst)
                .map_err(|e| format!("Не удалось создать папку {}: {}", dst.display(), e))
                .and_then(|_| {
                    let fname = src
                        .file_name()
                        .ok_or_else(|| "Некорректное имя файла".to_string())?;
                    let target_file = dst.join(fname);
                    fs::copy(src, &target_file)
                        .map(|copied| (copied, 1usize))
                        .map_err(|e| format!("Не удалось скопировать {}: {}", src.display(), e))
                })
        };

        let (size, count) = match res {
            Ok(v) => v,
            Err(e) => {
                // Remove partial backup folder so we never record a corrupt backup as OK.
                let _ = fs::remove_dir_all(&backup_dir);
                return Err(e);
            }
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

    all.push(item.clone());
    save_manifest_unlocked(paths, &all)?;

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
