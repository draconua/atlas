use crate::journal;
use crate::portable::{atomic_write, dir_size_and_count, PortablePaths};
use crate::safety;
use crate::types::QuarantineItem;
use chrono::Utc;
use sha2::{Digest, Sha256};
use std::fs::{self, File};
use std::io::Read;
use std::path::{Path, PathBuf};
use uuid::Uuid;

pub fn list(paths: &PortablePaths) -> Vec<QuarantineItem> {
    let Ok(raw) = fs::read_to_string(&paths.quarantine_manifest) else {
        return Vec::new();
    };
    let mut items: Vec<QuarantineItem> = serde_json::from_str(&raw).unwrap_or_default();
    items.sort_by(|a, b| b.quarantined_at.cmp(&a.quarantined_at));
    items
}

fn save_manifest(paths: &PortablePaths, items: &[QuarantineItem]) -> Result<(), String> {
    let json = serde_json::to_string_pretty(items)
        .map_err(|e| format!("Ошибка сериализации карантина: {}", e))?;
    atomic_write(&paths.quarantine_manifest, json.as_bytes())
}

pub fn summary(paths: &PortablePaths) -> (usize, u64) {
    let items = list(paths);
    let total: u64 = items.iter().map(|i| i.size_bytes).sum();
    (items.len(), total)
}

pub fn move_to_quarantine(
    paths: &PortablePaths,
    target: &Path,
    reason: &str,
    source: &str,
) -> Result<QuarantineItem, String> {
    paths.ensure_dirs()?;
    safety::validate_removable_path(target, paths)?;

    let id = Uuid::new_v4().to_string();
    let is_dir = target.is_dir();
    let name = target
        .file_name()
        .map(|n| n.to_string_lossy().to_string())
        .unwrap_or_else(|| target.to_string_lossy().to_string());
    let (size_bytes, _) = dir_size_and_count(target);
    let sha256 = if !is_dir && size_bytes <= 64 * 1024 * 1024 {
        hash_file(target).ok()
    } else {
        None
    };

    let slot_dir = paths.quarantine_dir.join(&id);
    fs::create_dir_all(&slot_dir)
        .map_err(|e| format!("Не удалось создать ячейку карантина: {}", e))?;
    let dest = slot_dir.join("payload");

    move_path(target, &dest, is_dir).map_err(|e| {
        let _ = fs::remove_dir_all(&slot_dir);
        e
    })?;

    let item = QuarantineItem {
        id,
        original_path: target.to_string_lossy().to_string(),
        name,
        is_dir,
        size_bytes,
        quarantined_at: Utc::now().to_rfc3339(),
        reason: reason.to_string(),
        source: source.to_string(),
        sha256,
    };

    let mut items = list(paths);
    items.push(item.clone());
    save_manifest(paths, &items)?;

    let _ = journal::append(
        paths,
        "quarantine",
        "Перемещено в карантин",
        "ok",
        Some(&item.original_path),
        reason,
        size_bytes,
    );

    Ok(item)
}

pub fn restore(paths: &PortablePaths, id: &str) -> Result<String, String> {
    let mut items = list(paths);
    let Some(pos) = items.iter().position(|i| i.id == id) else {
        return Err("Элемент не найден в карантине".to_string());
    };
    let item = items[pos].clone();
    let payload = paths.quarantine_dir.join(&item.id).join("payload");
    if !payload.exists() {
        return Err("Данные элемента отсутствуют в папке карантина".to_string());
    }

    let original = PathBuf::from(&item.original_path);
    if let Some(parent) = original.parent() {
        fs::create_dir_all(parent)
            .map_err(|e| format!("Не удалось создать исходную папку {}: {}", parent.display(), e))?;
    }

    let dest = avoid_overwrite(&original);
    move_path(&payload, &dest, item.is_dir)?;
    let _ = fs::remove_dir_all(paths.quarantine_dir.join(&item.id));

    items.remove(pos);
    save_manifest(paths, &items)?;

    let dest_str = dest.to_string_lossy().to_string();
    let _ = journal::append(
        paths,
        "quarantine",
        "Восстановлено из карантина",
        "ok",
        Some(&dest_str),
        &format!("Источник: {}", item.source),
        item.size_bytes,
    );
    Ok(dest_str)
}

pub fn delete_permanently(paths: &PortablePaths, id: &str) -> Result<u64, String> {
    let mut items = list(paths);
    let Some(pos) = items.iter().position(|i| i.id == id) else {
        return Err("Элемент не найден в карантине".to_string());
    };
    let item = items.remove(pos);
    let slot_dir = paths.quarantine_dir.join(&item.id);
    if slot_dir.exists() {
        fs::remove_dir_all(&slot_dir)
            .map_err(|e| format!("Не удалось удалить ячейку карантина: {}", e))?;
    }
    save_manifest(paths, &items)?;

    let _ = journal::append(
        paths,
        "quarantine",
        "Удалено из карантина навсегда",
        "ok",
        Some(&item.original_path),
        &format!("Освобождено из карантина ({})", item.source),
        item.size_bytes,
    );
    Ok(item.size_bytes)
}

pub fn move_path(src: &Path, dst: &Path, is_dir: bool) -> Result<(), String> {
    if fs::rename(src, dst).is_ok() {
        return Ok(());
    }
    // Cross-volume fallback: copy then remove source
    if is_dir {
        copy_dir_recursive(src, dst)?;
        fs::remove_dir_all(src).map_err(|e| {
            format!(
                "Скопировано, но не удалось удалить исходную папку {}: {}",
                src.display(),
                e
            )
        })?;
    } else {
        fs::copy(src, dst)
            .map_err(|e| format!("Не удалось скопировать файл {}: {}", src.display(), e))?;
        fs::remove_file(src)
            .map_err(|e| format!("Не удалось удалить исходный файл {}: {}", src.display(), e))?;
    }
    Ok(())
}

pub fn copy_dir_recursive(src: &Path, dst: &Path) -> Result<(u64, usize), String> {
    fs::create_dir_all(dst)
        .map_err(|e| format!("Не удалось создать папку {}: {}", dst.display(), e))?;
    let mut total_bytes = 0u64;
    let mut count = 0usize;

    let entries = fs::read_dir(src)
        .map_err(|e| format!("Не удалось прочитать папку {}: {}", src.display(), e))?;
    for entry in entries.flatten() {
        let entry_path = entry.path();
        let meta = match fs::symlink_metadata(&entry_path) {
            Ok(m) => m,
            Err(_) => continue,
        };
        // Skip symlinks during copy so we never escape source root
        if meta.file_type().is_symlink() {
            continue;
        }
        let target = dst.join(entry.file_name());
        if meta.is_dir() {
            let (b, c) = copy_dir_recursive(&entry_path, &target)?;
            total_bytes += b;
            count += c;
        } else if meta.is_file() {
            fs::copy(&entry_path, &target).map_err(|e| {
                format!(
                    "Не удалось скопировать {} -> {}: {}",
                    entry_path.display(),
                    target.display(),
                    e
                )
            })?;
            total_bytes += meta.len();
            count += 1;
        }
    }
    Ok((total_bytes, count))
}

fn avoid_overwrite(original: &Path) -> PathBuf {
    if !original.exists() {
        return original.to_path_buf();
    }
    let parent = original.parent().unwrap_or_else(|| Path::new("."));
    let stem = original
        .file_stem()
        .map(|s| s.to_string_lossy().to_string())
        .unwrap_or_else(|| "file".to_string());
    let ext = original.extension().map(|e| e.to_string_lossy().to_string());

    for n in 1..=99 {
        let candidate_name = match &ext {
            Some(e) => format!("{} (восстановлено {}).{}", stem, n, e),
            None => format!("{} (восстановлено {})", stem, n),
        };
        let candidate = parent.join(candidate_name);
        if !candidate.exists() {
            return candidate;
        }
    }
    parent.join(format!("{} ({})", stem, Uuid::new_v4().simple()))
}

fn hash_file(path: &Path) -> Result<String, String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut hasher = Sha256::new();
    let mut buf = [0u8; 65536];
    loop {
        let n = file.read(&mut buf).map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hex::encode(hasher.finalize()))
}
