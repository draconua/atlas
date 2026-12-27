use crate::journal;
use crate::portable::{atomic_write, dir_size_and_count, PortablePaths};
use crate::safety;
use crate::types::QuarantineItem;
use chrono::Utc;
use sha2::{Digest, Sha256};
use std::fs::{self, File};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use uuid::Uuid;

/// Serializes all quarantine manifest and slot mutations within the process.
static QUARANTINE_LOCK: Mutex<()> = Mutex::new(());

pub fn list(paths: &PortablePaths) -> Result<Vec<QuarantineItem>, String> {
    let _guard = QUARANTINE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    load_manifest_unlocked(paths)
}

pub fn list_or_empty(paths: &PortablePaths) -> Vec<QuarantineItem> {
    list(paths).unwrap_or_default()
}

fn load_manifest_unlocked(paths: &PortablePaths) -> Result<Vec<QuarantineItem>, String> {
    if !paths.quarantine_manifest.exists() {
        return Ok(recover_from_slots_unlocked(paths));
    }
    let raw = fs::read_to_string(&paths.quarantine_manifest)
        .map_err(|e| format!("Не удалось прочитать manifest карантина: {}", e))?;
    let mut items: Vec<QuarantineItem> = serde_json::from_str(&raw).map_err(|e| {
        format!(
            "Файл manifest.json карантина повреждён ({}). Перезапись заблокирована для сохранности данных.",
            e
        )
    })?;

    // Reconcile any valid slot folders whose meta.json exists but isn't recorded in manifest.json
    // (e.g., if Atlas crashed between moving payload and saving the manifest).
    let recovered = recover_from_slots_unlocked(paths);
    let existing_ids: std::collections::HashSet<String> =
        items.iter().map(|i| i.id.clone()).collect();
    let mut merged = false;
    for rec in recovered {
        if !existing_ids.contains(&rec.id) {
            items.push(rec);
            merged = true;
        }
    }
    items.sort_by(|a, b| b.quarantined_at.cmp(&a.quarantined_at));
    if merged {
        let _ = save_manifest_unlocked(paths, &items);
    }
    Ok(items)
}

/// If manifest is missing, scans slot `meta.json` files so quarantined items are recoverable.
fn recover_from_slots_unlocked(paths: &PortablePaths) -> Vec<QuarantineItem> {
    let Ok(rd) = fs::read_dir(&paths.quarantine_dir) else {
        return Vec::new();
    };
    let mut recovered = Vec::new();
    for entry in rd.flatten() {
        let meta_path = entry.path().join("meta.json");
        let payload = entry.path().join("payload");
        if meta_path.exists() && payload.exists() {
            if let Ok(raw) = fs::read_to_string(&meta_path) {
                if let Ok(item) = serde_json::from_str::<QuarantineItem>(&raw) {
                    recovered.push(item);
                }
            }
        }
    }
    recovered.sort_by(|a, b| b.quarantined_at.cmp(&a.quarantined_at));
    recovered
}

fn save_manifest_unlocked(paths: &PortablePaths, items: &[QuarantineItem]) -> Result<(), String> {
    let json = serde_json::to_string_pretty(items)
        .map_err(|e| format!("Ошибка сериализации карантина: {}", e))?;
    atomic_write(&paths.quarantine_manifest, json.as_bytes())
}

pub fn summary(paths: &PortablePaths) -> (usize, u64) {
    let items = list_or_empty(paths);
    let total: u64 = items.iter().map(|i| i.size_bytes).sum();
    (items.len(), total)
}

pub struct QuarantineOutcome {
    pub item: QuarantineItem,
    pub same_volume: bool,
}

pub fn move_to_quarantine(
    paths: &PortablePaths,
    target: &Path,
    reason: &str,
    source: &str,
) -> Result<QuarantineOutcome, String> {
    let _guard = QUARANTINE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    paths.ensure_dirs()?;
    safety::validate_removable_path(target, paths)?;

    // Ensure existing manifest is valid BEFORE touching user files!
    let mut items = load_manifest_unlocked(paths)?;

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

    let same_volume = match (safety::extract_volume(target), safety::extract_volume(&paths.quarantine_dir)) {
        (Some(a), Some(b)) => a == b,
        _ => false,
    };

    let item = QuarantineItem {
        id: id.clone(),
        original_path: target.to_string_lossy().to_string(),
        name,
        is_dir,
        size_bytes,
        quarantined_at: Utc::now().to_rfc3339(),
        reason: reason.to_string(),
        source: source.to_string(),
        sha256,
    };

    let slot_dir = paths.quarantine_dir.join(&id);
    fs::create_dir_all(&slot_dir)
        .map_err(|e| format!("Не удалось создать ячейку карантина: {}", e))?;

    // Write durable per-slot metadata BEFORE moving payload so crash recovery always knows origin.
    let meta_json = serde_json::to_string_pretty(&item)
        .map_err(|e| format!("Ошибка сериализации meta.json: {}", e))?;
    atomic_write(&slot_dir.join("meta.json"), meta_json.as_bytes())?;

    let dest = slot_dir.join("payload");
    let move_res = move_path_safe(target, &dest, is_dir);
    match move_res {
        Ok(()) => {}
        Err(MoveError::BeforeSourceDelete(e)) => {
            // Safe to remove empty/incomplete copy because source was untouched.
            let _ = fs::remove_dir_all(&slot_dir);
            return Err(e);
        }
        Err(MoveError::DuringSourceDelete(e)) => {
            // CRITICAL: Keep the verified quarantine copy intact and record it in manifest!
            items.push(item.clone());
            let _ = save_manifest_unlocked(paths, &items);
            let _ = journal::append(
                paths,
                "quarantine",
                "Частичный перенос в карантин (копия сохранена)",
                "warning",
                Some(&item.original_path),
                &e,
                size_bytes,
            );
            return Err(format!(
                "Копия сохранена в карантине, но исходный объект не удалился полностью: {}",
                e
            ));
        }
    }

    items.push(item.clone());
    save_manifest_unlocked(paths, &items)?;

    let _ = journal::append(
        paths,
        "quarantine",
        "Перемещено в карантин",
        "ok",
        Some(&item.original_path),
        if same_volume {
            "На том же диске — место освободится после очистки карантина"
        } else {
            reason
        },
        size_bytes,
    );

    Ok(QuarantineOutcome { item, same_volume })
}

pub fn restore(paths: &PortablePaths, id: &str) -> Result<String, String> {
    let _guard = QUARANTINE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut items = load_manifest_unlocked(paths)?;
    let Some(pos) = items.iter().position(|i| i.id == id) else {
        return Err("Элемент не найден в карантине".to_string());
    };
    let item = items[pos].clone();
    let slot_dir = paths.quarantine_dir.join(&item.id);
    let payload = slot_dir.join("payload");
    if !payload.exists() {
        return Err("Данные элемента отсутствуют в папке карантина".to_string());
    }

    let original = PathBuf::from(&item.original_path);
    if let Some(parent) = original.parent() {
        fs::create_dir_all(parent)
            .map_err(|e| format!("Не удалось создать исходную папку {}: {}", parent.display(), e))?;
    }

    let dest = avoid_overwrite(&original);
    match move_path_safe(&payload, &dest, item.is_dir) {
        Ok(()) => {}
        Err(MoveError::BeforeSourceDelete(e)) => return Err(e),
        Err(MoveError::DuringSourceDelete(e)) => {
            return Err(format!(
                "Файлы восстановлены в {}, но не удалось очистить ячейку карантина: {}",
                dest.display(),
                e
            ));
        }
    }

    items.remove(pos);
    save_manifest_unlocked(paths, &items)?;
    let _ = fs::remove_dir_all(&slot_dir);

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
    let _guard = QUARANTINE_LOCK.lock().unwrap_or_else(|e| e.into_inner());
    let mut items = load_manifest_unlocked(paths)?;
    let Some(pos) = items.iter().position(|i| i.id == id) else {
        return Err("Элемент не найден в карантине".to_string());
    };
    let item = items.remove(pos);
    let slot_dir = paths.quarantine_dir.join(&item.id);
    if slot_dir.exists() {
        fs::remove_dir_all(&slot_dir)
            .map_err(|e| format!("Не удалось удалить ячейку карантина: {}", e))?;
    }
    save_manifest_unlocked(paths, &items)?;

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

enum MoveError {
    BeforeSourceDelete(String),
    DuringSourceDelete(String),
}

fn move_path_safe(src: &Path, dst: &Path, is_dir: bool) -> Result<(), MoveError> {
    if fs::rename(src, dst).is_ok() {
        return Ok(());
    }
    // Cross-volume fallback: STRICT copy with sync_all + SHA-256 + mtime re-check BEFORE touching source!
    if is_dir {
        let mut expected_hashes = std::collections::HashMap::new();
        let (copied_bytes, copied_files) =
            copy_dir_strict_verified(src, dst, src, &mut expected_hashes)
                .map_err(MoveError::BeforeSourceDelete)?;
        verify_dir_matches_snapshot(src, src, &expected_hashes, copied_bytes, copied_files)
            .map_err(MoveError::BeforeSourceDelete)?;
        fs::remove_dir_all(src).map_err(|e| {
            MoveError::DuringSourceDelete(format!(
                "Не удалось удалить исходную папку {}: {}",
                src.display(),
                e
            ))
        })?;
    } else {
        let (copied_len, expected_hash, mtime_before) =
            copy_file_verified(src, dst).map_err(MoveError::BeforeSourceDelete)?;
        // Re-verify source was NOT modified while we copied it
        let meta_after = fs::symlink_metadata(src).map_err(|e| {
            MoveError::BeforeSourceDelete(format!("Не удалось перепроверить {}: {}", src.display(), e))
        })?;
        let mtime_after = meta_after.modified().ok();
        let hash_after = hash_file(src).map_err(|e| {
            MoveError::BeforeSourceDelete(format!("Не удалось перепроверить содержимое {}: {}", src.display(), e))
        })?;
        if meta_after.len() != copied_len || mtime_after != mtime_before || hash_after != expected_hash {
            return Err(MoveError::BeforeSourceDelete(
                "Исходный файл изменился во время переноса — операция отменена ради сохранности новых данных."
                    .to_string(),
            ));
        }
        fs::remove_file(src).map_err(|e| {
            MoveError::DuringSourceDelete(format!(
                "Не удалось удалить исходный файл {}: {}",
                src.display(),
                e
            ))
        })?;
    }
    Ok(())
}

/// Copies a single file, flushes it to disk, and verifies SHA-256 matches the source before returning.
fn copy_file_verified(
    src: &Path,
    dst: &Path,
) -> Result<(u64, String, Option<std::time::SystemTime>), String> {
    use std::io::Write;
    let meta_before = fs::symlink_metadata(src)
        .map_err(|e| format!("Не удалось прочитать свойства {}: {}", src.display(), e))?;
    let src_len = meta_before.len();
    let mtime_before = meta_before.modified().ok();
    let mut reader = File::open(src)
        .map_err(|e| format!("Не удалось открыть исходный файл {}: {}", src.display(), e))?;
    let mut writer = File::create(dst)
        .map_err(|e| format!("Не удалось создать копию {}: {}", dst.display(), e))?;
    let mut src_hasher = Sha256::new();
    let mut buf = [0u8; 65536];
    let mut copied = 0u64;
    loop {
        let n = reader
            .read(&mut buf)
            .map_err(|e| format!("Ошибка чтения {}: {}", src.display(), e))?;
        if n == 0 {
            break;
        }
        src_hasher.update(&buf[..n]);
        writer
            .write_all(&buf[..n])
            .map_err(|e| format!("Ошибка записи {}: {}", dst.display(), e))?;
        copied += n as u64;
    }
    writer
        .sync_all()
        .map_err(|e| format!("Не удалось сохранить данные на диск {}: {}", dst.display(), e))?;
    drop(writer);

    if copied != src_len {
        return Err(format!(
            "Размер копии не совпал ({} вместо {} Б) — исходный файл сохранён.",
            copied, src_len
        ));
    }

    let expected_hash = hex::encode(src_hasher.finalize());
    let actual_hash = hash_file(dst)
        .map_err(|e| format!("Не удалось проверить копию {}: {}", dst.display(), e))?;
    if expected_hash != actual_hash {
        return Err(format!(
            "Контрольная сумма копии не совпала ({}) — исходный файл сохранён.",
            src.display()
        ));
    }
    Ok((copied, expected_hash, mtime_before))
}

/// Strictly copies a directory tree with full SHA-256 verification and records a snapshot per file.
fn copy_dir_strict_verified(
    root: &Path,
    dst: &Path,
    src: &Path,
    snapshot: &mut std::collections::HashMap<String, (u64, String, Option<std::time::SystemTime>)>,
) -> Result<(u64, usize), String> {
    fs::create_dir_all(dst)
        .map_err(|e| format!("Не удалось создать папку {}: {}", dst.display(), e))?;
    let mut total_bytes = 0u64;
    let mut count = 0usize;

    let entries = fs::read_dir(src)
        .map_err(|e| format!("Не удалось прочитать папку {}: {}", src.display(), e))?;
    for entry in entries {
        let entry = entry.map_err(|e| {
            format!("Ошибка перечисления содержимого {}: {}", src.display(), e)
        })?;
        let entry_path = entry.path();
        let meta = fs::symlink_metadata(&entry_path)
            .map_err(|e| format!("Не удалось прочитать метаданные {}: {}", entry_path.display(), e))?;
        if safety::is_link_or_reparse(&meta) {
            return Err(format!(
                "Обнаружена символическая ссылка или junction ({}) — копирование прервано ради целостности данных.",
                entry_path.display()
            ));
        }
        let target = dst.join(entry.file_name());
        if meta.is_dir() {
            let (b, c) = copy_dir_strict_verified(root, &target, &entry_path, snapshot)?;
            total_bytes += b;
            count += c;
        } else if meta.is_file() {
            let (copied, hash, mtime) = copy_file_verified(&entry_path, &target)?;
            let rel = entry_path
                .strip_prefix(root)
                .unwrap_or(&entry_path)
                .to_string_lossy()
                .to_lowercase();
            snapshot.insert(rel, (copied, hash, mtime));
            total_bytes += copied;
            count += 1;
        }
    }
    Ok((total_bytes, count))
}

fn verify_dir_matches_snapshot(
    root: &Path,
    dir: &Path,
    snapshot: &std::collections::HashMap<String, (u64, String, Option<std::time::SystemTime>)>,
    expected_bytes: u64,
    expected_files: usize,
) -> Result<(), String> {
    let mut bytes = 0u64;
    let mut files = 0usize;
    let mut stack = vec![dir.to_path_buf()];
    while let Some(curr) = stack.pop() {
        let entries = fs::read_dir(&curr)
            .map_err(|e| format!("Не удалось проверить {}: {}", curr.display(), e))?;
        for entry in entries {
            let entry = entry.map_err(|e| e.to_string())?;
            let p = entry.path();
            let meta = fs::symlink_metadata(&p).map_err(|e| e.to_string())?;
            if safety::is_link_or_reparse(&meta) {
                return Err(format!("Найдена ссылка внутри {}: {}", curr.display(), p.display()));
            }
            if meta.is_dir() {
                stack.push(p);
            } else if meta.is_file() {
                let rel = p.strip_prefix(root).unwrap_or(&p).to_string_lossy().to_lowercase();
                let Some((sz, exp_hash, exp_mtime)) = snapshot.get(&rel) else {
                    return Err("Во время переноса в папке появился новый файл — операция отменена.".to_string());
                };
                if meta.len() != *sz || meta.modified().ok() != *exp_mtime {
                    return Err("Один из файлов в папке изменился во время переноса — операция отменена.".to_string());
                }
                let curr_hash = hash_file(&p)?;
                if &curr_hash != exp_hash {
                    return Err("Содержимое файла в папке изменилось во время переноса — операция отменена.".to_string());
                }
                bytes += meta.len();
                files += 1;
            }
        }
    }
    if bytes != expected_bytes || files != expected_files {
        return Err("Состав папки изменился во время переноса — исходная папка сохранена.".to_string());
    }
    Ok(())
}

/// Strictly copies a directory tree: refuses symlinks/reparse points and propagates EVERY I/O error.
pub fn copy_dir_strict(src: &Path, dst: &Path) -> Result<(u64, usize), String> {
    fs::create_dir_all(dst)
        .map_err(|e| format!("Не удалось создать папку {}: {}", dst.display(), e))?;
    let mut total_bytes = 0u64;
    let mut count = 0usize;

    let entries = fs::read_dir(src)
        .map_err(|e| format!("Не удалось прочитать папку {}: {}", src.display(), e))?;
    for entry in entries {
        let entry = entry.map_err(|e| {
            format!("Ошибка перечисления содержимого {}: {}", src.display(), e)
        })?;
        let entry_path = entry.path();
        let meta = fs::symlink_metadata(&entry_path)
            .map_err(|e| format!("Не удалось прочитать метаданные {}: {}", entry_path.display(), e))?;
        if safety::is_link_or_reparse(&meta) {
            return Err(format!(
                "Обнаружена символическая ссылка или junction ({}) — копирование прервано ради целостности данных.",
                entry_path.display()
            ));
        }
        let target = dst.join(entry.file_name());
        if meta.is_dir() {
            let (b, c) = copy_dir_strict(&entry_path, &target)?;
            total_bytes += b;
            count += c;
        } else if meta.is_file() {
            let copied = fs::copy(&entry_path, &target).map_err(|e| {
                format!(
                    "Не удалось скопировать {} -> {}: {}",
                    entry_path.display(),
                    target.display(),
                    e
                )
            })?;
            total_bytes += copied;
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
