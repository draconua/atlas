use crate::journal;
use crate::portable::{dir_size_and_count, PortablePaths};
use crate::quarantine;
use crate::safety;
use crate::types::{
    AtlasSettings, CleanupItem, CleanupItemError, ExecuteCleanupRequest, ExecuteCleanupResult,
    ScanResult,
};
use crate::uninstaller::resolve_lnk_targets;
use chrono::{DateTime, Utc};
use sha2::{Digest, Sha256};
use std::collections::{HashMap, HashSet};
use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::{Instant, SystemTime};
use uuid::Uuid;

pub fn scan_temp_and_caches(settings: &AtlasSettings) -> ScanResult {
    let start = Instant::now();
    let mut items = Vec::new();
    let mut scanned = 0usize;
    let mut skipped = 0usize;

    // 1. User TEMP folder children
    if let Ok(temp) = std::env::var("TEMP") {
        collect_folder_children(
            Path::new(&temp),
            "temp",
            "Временные файлы текущего пользователя (%TEMP%)",
            "safe",
            &mut items,
            &mut scanned,
            &mut skipped,
        );
    }

    // 2. Windows Temp children
    if let Ok(win) = std::env::var("WINDIR") {
        let win_temp = Path::new(&win).join("Temp");
        collect_folder_children(
            &win_temp,
            "temp",
            "Системные временные файлы Windows (Windows\\Temp)",
            "safe",
            &mut items,
            &mut scanned,
            &mut skipped,
        );
    }

    // 3. Crash dumps & Windows error reporting
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let lp = PathBuf::from(&local);
        for (sub, reason) in [
            (
                lp.join("CrashDumps"),
                "Дампы сбоев приложений — нужны только для отладки",
            ),
            (
                lp.join("Microsoft").join("Windows").join("WER"),
                "Отчёты об ошибках Windows",
            ),
            (
                lp.join("D3DSCache"),
                "Кэш шейдеров Direct3D (пересоздаётся автоматически)",
            ),
        ] {
            if sub.exists() {
                collect_folder_children(
                    &sub,
                    "cache",
                    reason,
                    "safe",
                    &mut items,
                    &mut scanned,
                    &mut skipped,
                );
            }
        }

        if settings.scan_browser_caches {
            for (path, reason) in [
                (
                    lp.join("npm-cache"),
                    "Кэш пакетов npm (перекачается при необходимости)",
                ),
                (
                    lp.join("pip").join("Cache"),
                    "Кэш пакетов Python pip (перекачается при необходимости)",
                ),
            ] {
                if path.exists() {
                    scanned += 1;
                    let (sz, _) = dir_size_and_count(&path);
                    if sz > 0 {
                        items.push(CleanupItem {
                            id: Uuid::new_v4().to_string(),
                            category: "cache".to_string(),
                            path: path.to_string_lossy().to_string(),
                            name: friendly_cache_name(&path),
                            size_bytes: sz,
                            reclaimable_bytes: sz,
                            reason: reason.to_string(),
                            risk: "safe".to_string(),
                            is_dir: true,
                            group_id: None,
                            modified_at: None,
                            extra: Some("Безопасно".to_string()),
                        });
                    }
                }
            }
        }
    }

    items.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
    let total_reclaimable_bytes = items.iter().map(|i| i.reclaimable_bytes).sum();

    ScanResult {
        category: "temp_cache".to_string(),
        items,
        total_reclaimable_bytes,
        scanned_paths: scanned,
        skipped_paths: skipped,
        duration_ms: start.elapsed().as_millis() as u64,
    }
}

/// Scans ONLY safe cache directories of popular apps (Telegram, Discord, Steam, browsers).
/// Never touches chats, logins, passwords, cookies, or game saves.
pub fn scan_app_caches() -> ScanResult {
    let start = Instant::now();
    let mut items = Vec::new();
    let mut scanned = 0usize;
    let mut skipped = 0usize;

    let mut targets: Vec<(PathBuf, &str, &str)> = Vec::new();

    if let Ok(roaming) = std::env::var("APPDATA") {
        let rp = PathBuf::from(&roaming);
        // Telegram Desktop
        targets.push((
            rp.join("Telegram Desktop").join("tdata").join("user_data").join("cache"),
            "Telegram — Кэш файлов и миниатюр",
            "Только временный кэш. Переписки, вход и настройки не затрагиваются.",
        ));
        targets.push((
            rp.join("Telegram Desktop").join("tdata").join("user_data").join("media_cache"),
            "Telegram — Кэш фото и видео",
            "Только временный медиа-кэш. Переписки и аккаунт не затрагиваются.",
        ));
        targets.push((
            rp.join("Telegram Desktop").join("tdata").join("emoji"),
            "Telegram — Кэш эмодзи и стикеров",
            "Подгрузится снова при открытии чатов. Переписки не затрагиваются.",
        ));
        // Discord
        targets.push((
            rp.join("discord").join("Cache").join("Cache_Data"),
            "Discord — Кэш картинок и вложений",
            "Только кэш. Логин, серверы и сообщения не затрагиваются.",
        ));
        targets.push((
            rp.join("discord").join("Code Cache"),
            "Discord — Кэш интерфейса",
            "Пересоздаётся автоматически. Аккаунт не затрагивается.",
        ));
        targets.push((
            rp.join("discord").join("GPUCache"),
            "Discord — Кэш графики",
            "Пересоздаётся автоматически. Аккаунт не затрагивается.",
        ));
    }

    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        let lp = PathBuf::from(&local);
        // Steam HTML cache
        targets.push((
            lp.join("Steam").join("htmlcache"),
            "Steam — Кэш магазина и браузера",
            "Только веб-кэш Steam. Игры, логин и сохранения не затрагиваются.",
        ));
        // Browsers
        targets.push((
            lp.join("Google").join("Chrome").join("User Data").join("Default").join("Cache").join("Cache_Data"),
            "Google Chrome — Кэш страниц",
            "Только кэш страниц. Пароли, вкладки, история и входы не затрагиваются.",
        ));
        targets.push((
            lp.join("Google").join("Chrome").join("User Data").join("Default").join("Code Cache"),
            "Google Chrome — Кэш скриптов",
            "Только кэш. Пароли, вкладки и входы не затрагиваются.",
        ));
        targets.push((
            lp.join("Microsoft").join("Edge").join("User Data").join("Default").join("Cache").join("Cache_Data"),
            "Microsoft Edge — Кэш страниц",
            "Только кэш страниц. Пароли, вкладки и входы не затрагиваются.",
        ));
        targets.push((
            lp.join("Microsoft").join("Edge").join("User Data").join("Default").join("Code Cache"),
            "Microsoft Edge — Кэш скриптов",
            "Только кэш. Пароли, вкладки и входы не затрагиваются.",
        ));
        targets.push((
            lp.join("BraveSoftware").join("Brave-Browser").join("User Data").join("Default").join("Cache").join("Cache_Data"),
            "Brave — Кэш страниц",
            "Только кэш страниц. Пароли, вкладки и входы не затрагиваются.",
        ));
        targets.push((
            lp.join("BraveSoftware").join("Brave-Browser").join("User Data").join("Default").join("Code Cache"),
            "Brave — Кэш скриптов",
            "Только кэш. Пароли, вкладки и входы не затрагиваются.",
        ));

        // Firefox profiles
        let ff_profiles = lp.join("Mozilla").join("Firefox").join("Profiles");
        if let Ok(rd) = fs::read_dir(&ff_profiles) {
            for entry in rd.flatten() {
                let c2 = entry.path().join("cache2");
                if c2.exists() {
                    scanned += 1;
                    let (sz, _) = dir_size_and_count(&c2);
                    if sz > 0 {
                        items.push(CleanupItem {
                            id: Uuid::new_v4().to_string(),
                            category: "cache".to_string(),
                            path: c2.to_string_lossy().to_string(),
                            name: format!(
                                "Firefox — Кэш профиля ({})",
                                entry.file_name().to_string_lossy()
                            ),
                            size_bytes: sz,
                            reclaimable_bytes: sz,
                            reason: "Только кэш страниц. Пароли, закладки и история не затрагиваются."
                                .to_string(),
                            risk: "safe".to_string(),
                            is_dir: true,
                            group_id: None,
                            modified_at: None,
                            extra: Some("Без паролей".to_string()),
                        });
                    }
                }
            }
        }
    }

    // Steam install folder caches
    if let Some(steam_root) = find_steam_root() {
        targets.push((
            steam_root.join("appcache").join("httpcache"),
            "Steam — Кэш обложек и страниц",
            "Только кэш. Установленные игры и сохранения не затрагиваются.",
        ));
        targets.push((
            steam_root.join("dumps"),
            "Steam — Дампы сбоев",
            "Временные отчёты об ошибках Steam. Игры и сохранения не затрагиваются.",
        ));
        targets.push((
            steam_root.join("logs"),
            "Steam — Журналы работы",
            "Старые служебные журналы Steam. Игры и сохранения не затрагиваются.",
        ));
    }

    for (path, label, reason) in targets {
        scanned += 1;
        if !path.exists() {
            skipped += 1;
            continue;
        }
        let (sz, _) = dir_size_and_count(&path);
        if sz == 0 {
            continue;
        }
        items.push(CleanupItem {
            id: Uuid::new_v4().to_string(),
            category: "cache".to_string(),
            path: path.to_string_lossy().to_string(),
            name: label.to_string(),
            size_bytes: sz,
            reclaimable_bytes: sz,
            reason: reason.to_string(),
            risk: "safe".to_string(),
            is_dir: true,
            group_id: None,
            modified_at: None,
            extra: Some("Кэш".to_string()),
        });
    }

    items.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
    let total_reclaimable_bytes = items.iter().map(|i| i.reclaimable_bytes).sum();

    ScanResult {
        category: "app_caches".to_string(),
        items,
        total_reclaimable_bytes,
        scanned_paths: scanned,
        skipped_paths: skipped,
        duration_ms: start.elapsed().as_millis() as u64,
    }
}

fn find_steam_root() -> Option<PathBuf> {
    #[cfg(windows)]
    {
        use winreg::{enums::HKEY_CURRENT_USER, RegKey};
        let hkcu = RegKey::predef(HKEY_CURRENT_USER);
        if let Ok(key) = hkcu.open_subkey(r"SOFTWARE\Valve\Steam") {
            if let Ok(p) = key.get_value::<String, _>("SteamPath") {
                let pb = PathBuf::from(p.replace('/', "\\"));
                if pb.exists() {
                    return Some(pb);
                }
            }
        }
    }
    let fallback = PathBuf::from(r"C:\Program Files (x86)\Steam");
    fallback.exists().then_some(fallback)
}

pub fn scan_old_installers(settings: &AtlasSettings) -> ScanResult {
    let start = Instant::now();
    let mut items = Vec::new();
    let mut scanned = 0usize;
    let mut skipped = 0usize;

    let min_age_secs = settings.old_installer_days * 24 * 3600;
    let now = SystemTime::now();
    let exts = ["exe", "msi", "msix", "msixbundle", "appx"];

    let mut roots = Vec::new();
    if let Ok(up) = std::env::var("USERPROFILE") {
        let up_p = PathBuf::from(up);
        if settings.scan_downloads_for_installers {
            roots.push((up_p.join("Downloads"), "Загрузки"));
        }
        if settings.scan_desktop_for_installers {
            roots.push((up_p.join("Desktop"), "Рабочий стол"));
        }
    }

    for (root, label) in roots {
        let Ok(rd) = fs::read_dir(&root) else {
            skipped += 1;
            continue;
        };
        for entry in rd.flatten() {
            scanned += 1;
            let p = entry.path();
            if !p.is_file() {
                continue;
            }
            let ext = p
                .extension()
                .and_then(|e| e.to_str())
                .map(|e| e.to_ascii_lowercase())
                .unwrap_or_default();
            if !exts.contains(&ext.as_str()) {
                continue;
            }
            let Ok(meta) = fs::metadata(&p) else {
                skipped += 1;
                continue;
            };
            let modified = meta.modified().unwrap_or(now);
            let age_secs = now.duration_since(modified).map(|d| d.as_secs()).unwrap_or(0);
            if age_secs < min_age_secs {
                continue;
            }
            let days = age_secs / 86_400;
            let sz = meta.len();
            if sz == 0 {
                continue;
            }
            let name = p
                .file_name()
                .map(|n| n.to_string_lossy().to_string())
                .unwrap_or_default();
            items.push(CleanupItem {
                id: Uuid::new_v4().to_string(),
                category: "installers".to_string(),
                path: p.to_string_lossy().to_string(),
                name,
                size_bytes: sz,
                reclaimable_bytes: sz,
                reason: format!(
                    "Файл установщика (.{}) лежит в папке «{}» уже {} дн.",
                    ext, label, days
                ),
                risk: "review".to_string(),
                is_dir: false,
                group_id: None,
                modified_at: Some(format_sys_time(modified)),
                extra: Some(format!("{} дн.", days)),
            });
        }
    }

    items.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
    let total_reclaimable_bytes = items.iter().map(|i| i.reclaimable_bytes).sum();

    ScanResult {
        category: "installers".to_string(),
        items,
        total_reclaimable_bytes,
        scanned_paths: scanned,
        skipped_paths: skipped,
        duration_ms: start.elapsed().as_millis() as u64,
    }
}

pub fn scan_large_files(root_path: &str, min_mb: u64) -> Result<ScanResult, String> {
    let start = Instant::now();
    let root = Path::new(root_path);
    if !root.exists() {
        return Err(format!("Папка не найдена: {}", root_path));
    }

    let threshold = min_mb.max(10) * 1024 * 1024;
    let mut items = Vec::new();
    let mut scanned = 0usize;
    let mut skipped = 0usize;

    for entry in walkdir::WalkDir::new(root)
        .follow_links(false)
        .into_iter()
    {
        let Ok(entry) = entry else {
            skipped += 1;
            continue;
        };
        if !entry.file_type().is_file() {
            continue;
        }
        scanned += 1;
        let Ok(meta) = entry.metadata() else {
            skipped += 1;
            continue;
        };
        let sz = meta.len();
        if sz < threshold {
            continue;
        }
        let p = entry.path();
        items.push(CleanupItem {
            id: Uuid::new_v4().to_string(),
            category: "large".to_string(),
            path: p.to_string_lossy().to_string(),
            name: p
                .file_name()
                .map(|n| n.to_string_lossy().to_string())
                .unwrap_or_default(),
            size_bytes: sz,
            reclaimable_bytes: sz,
            reason: format!("Крупный файл (больше {} МБ)", min_mb.max(10)),
            risk: "review".to_string(),
            is_dir: false,
            group_id: None,
            modified_at: meta.modified().ok().map(format_sys_time),
            extra: None,
        });
    }

    items.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
    items.truncate(200);
    let total_reclaimable_bytes = items.iter().map(|i| i.reclaimable_bytes).sum();

    Ok(ScanResult {
        category: "large".to_string(),
        items,
        total_reclaimable_bytes,
        scanned_paths: scanned,
        skipped_paths: skipped,
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

pub fn scan_duplicates(root_path: &str, min_kb: u64) -> Result<ScanResult, String> {
    let start = Instant::now();
    let root = Path::new(root_path);
    if !root.exists() {
        return Err(format!("Папка не найдена: {}", root_path));
    }

    let min_bytes = min_kb.max(16) * 1024;
    let mut by_size: HashMap<u64, Vec<PathBuf>> = HashMap::new();
    let mut scanned = 0usize;
    let mut skipped = 0usize;

    for entry in walkdir::WalkDir::new(root)
        .follow_links(false)
        .into_iter()
    {
        let Ok(entry) = entry else {
            skipped += 1;
            continue;
        };
        if !entry.file_type().is_file() {
            continue;
        }
        scanned += 1;
        let Ok(meta) = entry.metadata() else {
            skipped += 1;
            continue;
        };
        let sz = meta.len();
        if sz < min_bytes {
            continue;
        }
        by_size.entry(sz).or_default().push(entry.into_path());
    }

    // Stage 2: partial hash (head + tail 64KB)
    let mut by_partial: HashMap<(u64, String), Vec<PathBuf>> = HashMap::new();
    for (sz, files) in by_size {
        if files.len() < 2 {
            continue;
        }
        for path in files {
            match partial_hash(&path, sz) {
                Ok(h) => by_partial.entry((sz, h)).or_default().push(path),
                Err(_) => skipped += 1,
            }
        }
    }

    // Stage 3: full SHA-256 hash
    let mut by_full: HashMap<(u64, String), Vec<PathBuf>> = HashMap::new();
    for ((sz, _), files) in by_partial {
        if files.len() < 2 {
            continue;
        }
        for path in files {
            match full_hash(&path) {
                Ok(h) => by_full.entry((sz, h)).or_default().push(path),
                Err(_) => skipped += 1,
            }
        }
    }

    let mut groups: Vec<(u64, String, Vec<PathBuf>)> = by_full
        .into_iter()
        .filter(|(_, files)| files.len() >= 2)
        .map(|((sz, h), files)| (sz, h, files))
        .collect();
    groups.sort_by(|a, b| (b.0 * (b.2.len() as u64 - 1)).cmp(&(a.0 * (a.2.len() as u64 - 1))));

    let mut items = Vec::new();
    let mut total_reclaimable_bytes = 0u64;

    for (sz, hash, files) in groups.into_iter().take(120) {
        let group_id = hash[..12].to_string();
        let copies = files.len();
        total_reclaimable_bytes += sz * (copies as u64 - 1);

        for (idx, p) in files.into_iter().enumerate() {
            let mod_at = fs::metadata(&p)
                .ok()
                .and_then(|m| m.modified().ok())
                .map(format_sys_time);
            let name = p
                .file_name()
                .map(|n| n.to_string_lossy().to_string())
                .unwrap_or_default();
            let reason = if idx == 0 {
                format!(
                    "Точный дубликат (оригинал в группе из {} шт., SHA-256 {}…)",
                    copies, group_id
                )
            } else {
                format!(
                    "Точная копия #{} (совпадает по SHA-256 {}…)",
                    idx + 1,
                    group_id
                )
            };
            items.push(CleanupItem {
                id: Uuid::new_v4().to_string(),
                category: "duplicates".to_string(),
                path: p.to_string_lossy().to_string(),
                name,
                size_bytes: sz,
                reclaimable_bytes: if idx == 0 { 0 } else { sz },
                reason,
                risk: "review".to_string(),
                is_dir: false,
                group_id: Some(group_id.clone()),
                modified_at: mod_at,
                extra: Some(if idx == 0 {
                    "Оригинал".to_string()
                } else {
                    "Копия".to_string()
                }),
            });
        }
    }

    Ok(ScanResult {
        category: "duplicates".to_string(),
        items,
        total_reclaimable_bytes,
        scanned_paths: scanned,
        skipped_paths: skipped,
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

pub fn scan_broken_shortcuts() -> ScanResult {
    let start = Instant::now();
    let mut lnks = Vec::new();
    let mut scanned = 0usize;
    let mut skipped = 0usize;

    let mut roots = Vec::new();
    if let Ok(up) = std::env::var("USERPROFILE") {
        let up_p = PathBuf::from(up);
        roots.push(up_p.join("Desktop"));
        roots.push(
            up_p.join("AppData")
                .join("Roaming")
                .join("Microsoft")
                .join("Windows")
                .join("Start Menu")
                .join("Programs"),
        );
    }
    if let Ok(pub_dir) = std::env::var("PUBLIC") {
        roots.push(PathBuf::from(pub_dir).join("Desktop"));
    }

    for root in roots {
        if !root.exists() {
            continue;
        }
        for entry in walkdir::WalkDir::new(root)
            .max_depth(3)
            .follow_links(false)
            .into_iter()
        {
            let Ok(entry) = entry else {
                skipped += 1;
                continue;
            };
            if !entry.file_type().is_file() {
                continue;
            }
            let p = entry.path();
            let is_lnk = p
                .extension()
                .and_then(|e| e.to_str())
                .map(|e| e.eq_ignore_ascii_case("lnk"))
                .unwrap_or(false);
            if is_lnk {
                scanned += 1;
                lnks.push(p.to_string_lossy().to_string());
            }
        }
    }

    let targets = resolve_lnk_targets(&lnks);
    let mut items = Vec::new();

    for lnk in lnks {
        let Some(target) = targets.get(&lnk) else {
            continue;
        };
        if target.trim().is_empty() {
            continue;
        }
        if !Path::new(target).exists() {
            let p = Path::new(&lnk);
            let sz = fs::metadata(p).map(|m| m.len()).unwrap_or(0);
            items.push(CleanupItem {
                id: Uuid::new_v4().to_string(),
                category: "shortcuts".to_string(),
                path: lnk.clone(),
                name: p
                    .file_name()
                    .map(|n| n.to_string_lossy().to_string())
                    .unwrap_or_default(),
                size_bytes: sz,
                reclaimable_bytes: sz,
                reason: format!("Ярлык ссылается на отсутствующий файл: {}", target),
                risk: "safe".to_string(),
                is_dir: false,
                group_id: None,
                modified_at: None,
                extra: Some(target.clone()),
            });
        }
    }

    let total_reclaimable_bytes = items.iter().map(|i| i.reclaimable_bytes).sum();
    ScanResult {
        category: "shortcuts".to_string(),
        items,
        total_reclaimable_bytes,
        scanned_paths: scanned,
        skipped_paths: skipped,
        duration_ms: start.elapsed().as_millis() as u64,
    }
}

pub fn execute_cleanup(
    paths: &PortablePaths,
    req: ExecuteCleanupRequest,
) -> Result<ExecuteCleanupResult, String> {
    let mode = req.mode.as_str();
    if mode != "quarantine" && mode != "delete" {
        return Err(format!(
            "Неизвестный режим очистки: «{}». Допустимы только quarantine или delete.",
            req.mode
        ));
    }

    let mut succeeded = 0usize;
    let mut failed = 0usize;
    let mut freed_bytes = 0u64;
    let mut same_volume_quarantined_bytes = 0u64;
    let mut succeeded_paths = Vec::new();
    let mut failed_items = Vec::new();
    let mut errors = Vec::new();
    let mut seen = HashSet::new();

    for item in req.items {
        if item.kind.as_deref() == Some("registry") {
            continue;
        }
        let norm = item.path.to_lowercase();
        if !seen.insert(norm) {
            continue;
        }
        let target = Path::new(&item.path);
        if mode == "quarantine" {
            match quarantine::move_to_quarantine(paths, target, &item.reason, &item.source) {
                Ok(outcome) => {
                    succeeded += 1;
                    succeeded_paths.push(item.path.clone());
                    if outcome.same_volume {
                        same_volume_quarantined_bytes += outcome.item.size_bytes;
                    } else {
                        freed_bytes += outcome.item.size_bytes;
                    }
                }
                Err(e) => {
                    failed += 1;
                    failed_items.push(CleanupItemError {
                        path: item.path.clone(),
                        error: e.clone(),
                    });
                    errors.push(e.clone());
                    let _ = journal::append(
                        paths,
                        "cleanup",
                        "Ошибка помещения в карантин",
                        "error",
                        Some(&item.path),
                        &e,
                        0,
                    );
                }
            }
        } else {
            if let Err(e) = safety::validate_removable_path(target, paths) {
                failed += 1;
                failed_items.push(CleanupItemError {
                    path: item.path.clone(),
                    error: e.clone(),
                });
                errors.push(e.clone());
                let _ = journal::append(
                    paths,
                    "cleanup",
                    "Удаление заблокировано защитой",
                    "warning",
                    Some(&item.path),
                    &e,
                    0,
                );
                continue;
            }
            let (sz, _) = dir_size_and_count(target);
            let res = if target.is_dir() {
                fs::remove_dir_all(target)
            } else {
                fs::remove_file(target)
            };
            match res {
                Ok(()) => {
                    succeeded += 1;
                    succeeded_paths.push(item.path.clone());
                    freed_bytes += sz;
                    let _ = journal::append(
                        paths,
                        "cleanup",
                        "Удалено",
                        "ok",
                        Some(&item.path),
                        &item.reason,
                        sz,
                    );
                }
                Err(e) => {
                    failed += 1;
                    let msg = annotate_admin_error(format!("{}: {}", item.path, e), e.raw_os_error());
                    failed_items.push(CleanupItemError {
                        path: item.path.clone(),
                        error: msg.clone(),
                    });
                    errors.push(msg.clone());
                    let _ = journal::append(
                        paths,
                        "cleanup",
                        "Ошибка удаления",
                        "error",
                        Some(&item.path),
                        &msg,
                        0,
                    );
                }
            }
        }
    }

    Ok(ExecuteCleanupResult {
        succeeded,
        failed,
        freed_bytes,
        same_volume_quarantined_bytes,
        succeeded_paths,
        failed_items,
        errors,
    })
}

fn collect_folder_children(
    folder: &Path,
    category: &str,
    reason: &str,
    risk: &str,
    items: &mut Vec<CleanupItem>,
    scanned: &mut usize,
    skipped: &mut usize,
) {
    let Ok(rd) = fs::read_dir(folder) else {
        *skipped += 1;
        return;
    };
    for entry in rd.flatten() {
        *scanned += 1;
        let p = entry.path();
        let Ok(meta) = fs::symlink_metadata(&p) else {
            *skipped += 1;
            continue;
        };
        if meta.file_type().is_symlink() {
            continue;
        }
        let is_dir = meta.is_dir();
        let sz = if is_dir {
            dir_size_and_count(&p).0
        } else {
            meta.len()
        };
        if sz == 0 {
            continue;
        }
        let name = p
            .file_name()
            .map(|n| n.to_string_lossy().to_string())
            .unwrap_or_default();
        items.push(CleanupItem {
            id: Uuid::new_v4().to_string(),
            category: category.to_string(),
            path: p.to_string_lossy().to_string(),
            name,
            size_bytes: sz,
            reclaimable_bytes: sz,
            reason: reason.to_string(),
            risk: risk.to_string(),
            is_dir,
            group_id: None,
            modified_at: meta.modified().ok().map(format_sys_time),
            extra: None,
        });
    }
}

fn annotate_admin_error(msg: String, raw_os_error: Option<i32>) -> String {
    if raw_os_error == Some(5) || msg.to_lowercase().contains("access is denied") || msg.contains("Отказано в доступе") {
        format!("ADMIN_REQUIRED:Недостаточно прав доступа ({}).", msg)
    } else {
        msg
    }
}

fn friendly_cache_name(path: &Path) -> String {
    let s = path.to_string_lossy().to_lowercase();
    if s.contains("chrome") && s.contains("code cache") {
        "Google Chrome — Code Cache".to_string()
    } else if s.contains("chrome") {
        "Google Chrome — Кэш страниц".to_string()
    } else if s.contains("edge") {
        "Microsoft Edge — Кэш страниц".to_string()
    } else if s.contains("brave") {
        "Brave — Кэш страниц".to_string()
    } else if s.contains("npm-cache") {
        "npm — Кэш пакетов".to_string()
    } else if s.contains("pip") {
        "Python pip — Кэш пакетов".to_string()
    } else {
        path.file_name()
            .map(|n| n.to_string_lossy().to_string())
            .unwrap_or_else(|| path.to_string_lossy().to_string())
    }
}

fn partial_hash(path: &Path, size: u64) -> Result<String, String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut hasher = Sha256::new();
    const CHUNK: usize = 65_536;
    let mut buf = vec![0u8; CHUNK];

    let n = file.read(&mut buf).map_err(|e| e.to_string())?;
    hasher.update(&buf[..n]);

    if size > (CHUNK as u64) * 2 {
        file.seek(SeekFrom::End(-(CHUNK as i64)))
            .map_err(|e| e.to_string())?;
        let n2 = file.read(&mut buf).map_err(|e| e.to_string())?;
        hasher.update(&buf[..n2]);
    }
    Ok(hex::encode(hasher.finalize()))
}

fn full_hash(path: &Path) -> Result<String, String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut hasher = Sha256::new();
    let mut buf = [0u8; 65_536];
    loop {
        let n = file.read(&mut buf).map_err(|e| e.to_string())?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hex::encode(hasher.finalize()))
}

fn format_sys_time(t: SystemTime) -> String {
    let dt: DateTime<Utc> = t.into();
    dt.to_rfc3339()
}
