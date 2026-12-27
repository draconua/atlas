pub mod backups;
pub mod journal;
pub mod portable;
pub mod quarantine;
pub mod safety;
pub mod scanner;
pub mod system_info;
pub mod treemap;
pub mod types;
pub mod uninstaller;

use portable::PortablePaths;
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::Instant;
use tauri::{AppHandle, Emitter, Manager, State, WebviewUrl, WebviewWindowBuilder};
use types::*;

pub struct AppState {
    pub paths: PortablePaths,
    pub settings: Mutex<AtlasSettings>,
    /// Tracks every path explicitly returned by a scan/inspection in this session
    /// so cleanup commands never operate on arbitrary un-scanned paths.
    pub allowed_paths: Arc<Mutex<HashSet<String>>>,
    /// Tracks duplicate group membership so cleanup refuses removing every copy at once.
    pub duplicate_groups: Arc<Mutex<HashMap<String, Vec<String>>>>,
    /// Serializes cleanup operations so concurrent calls cannot bypass duplicate protection.
    pub cleanup_lock: Arc<Mutex<()>>,
}

fn register_paths(state: &AppState, raw_paths: impl IntoIterator<Item = String>) {
    let mut set = state.allowed_paths.lock().unwrap_or_else(|e| e.into_inner());
    for p in raw_paths {
        if !p.is_empty() && !p.starts_with("__other__:") {
            set.insert(p.to_lowercase());
        }
    }
}

fn register_treemap_nodes(state: &AppState, node: &TreemapNode) {
    let mut paths = Vec::new();
    // Never register the scan root itself as removable — only its children.
    for ch in &node.children {
        collect_treemap_paths(ch, &mut paths);
    }
    register_paths(state, paths);
}

fn collect_treemap_paths(node: &TreemapNode, out: &mut Vec<String>) {
    if !node.path.starts_with("__other__:") {
        out.push(node.path.clone());
    }
    for ch in &node.children {
        collect_treemap_paths(ch, out);
    }
}

fn register_duplicates(state: &AppState, res: &ScanResult) {
    let mut map: HashMap<String, Vec<String>> = HashMap::new();
    for item in &res.items {
        if let Some(gid) = &item.group_id {
            map.entry(gid.clone()).or_default().push(item.path.to_lowercase());
        }
    }
    let mut groups = state
        .duplicate_groups
        .lock()
        .unwrap_or_else(|e| e.into_inner());
    for (k, v) in map {
        groups.insert(k, v);
    }
}

#[tauri::command]
fn get_overview(state: State<'_, AppState>) -> OverviewStats {
    let drives = treemap::list_drives();
    let (q_count, q_bytes) = quarantine::summary(&state.paths);
    let (b_count, b_bytes) = backups::summary(&state.paths);
    let j_count = journal::count(&state.paths);
    let startup_count = system_info::list_startup_entries().len();
    let program_count = uninstaller::list_win32_programs().len();
    let last_journal = journal::read_all(&state.paths, Some(8));

    OverviewStats {
        drives,
        portable: state.paths.info(q_count, q_bytes, b_count, b_bytes, j_count),
        startup_count,
        program_count,
        last_journal,
        is_admin: system_info::is_elevated(),
    }
}

#[tauri::command]
fn relaunch_as_admin() -> Result<(), String> {
    system_info::relaunch_as_admin()
}

#[tauri::command]
fn get_settings(state: State<'_, AppState>) -> AtlasSettings {
    state.settings.lock().unwrap().clone()
}

#[tauri::command]
fn update_settings(
    state: State<'_, AppState>,
    settings: AtlasSettings,
) -> Result<AtlasSettings, String> {
    state.paths.save_settings(&settings)?;
    *state.settings.lock().unwrap() = settings.clone();
    let _ = journal::append(
        &state.paths,
        "system",
        "Обновлены настройки Atlas",
        "ok",
        None,
        &format!(
            "Действие по умолчанию: {}, порог установщиков: {} дн., крупные файлы: {} МБ",
            settings.default_action, settings.old_installer_days, settings.large_file_mb
        ),
        0,
    );
    Ok(settings)
}

#[tauri::command]
fn get_portable_info(state: State<'_, AppState>) -> PortableInfo {
    let (q_count, q_bytes) = quarantine::summary(&state.paths);
    let (b_count, b_bytes) = backups::summary(&state.paths);
    let j_count = journal::count(&state.paths);
    state.paths.info(q_count, q_bytes, b_count, b_bytes, j_count)
}

#[tauri::command]
async fn list_programs() -> Result<Vec<InstalledProgram>, String> {
    tauri::async_runtime::spawn_blocking(uninstaller::list_installed_programs)
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn inspect_program(state: State<'_, AppState>, program: InstalledProgram) -> Result<ProgramDetail, String> {
    if program.id == "dropped" {
        let detail = uninstaller::inspect_program(&program);
        register_paths(
            &state,
            detail
                .candidates
                .iter()
                .filter(|c| c.kind != "registry")
                .map(|c| c.path.clone()),
        );
        return Ok(detail);
    }
    // Strictly re-read program metadata from Windows instead of trusting UI-supplied fields.
    let verified = uninstaller::list_installed_programs()
        .into_iter()
        .find(|p| p.id == program.id)
        .ok_or_else(|| "Программа не найдена в списке Windows (возможно, уже удалена)".to_string())?;
    let detail = uninstaller::inspect_program(&verified);
    register_paths(
        &state,
        detail
            .candidates
            .iter()
            .filter(|c| c.kind != "registry")
            .map(|c| c.path.clone()),
    );
    Ok(detail)
}

#[tauri::command]
fn resolve_dropped_item(state: State<'_, AppState>, path: String) -> DropMatchResult {
    let res = uninstaller::resolve_dropped_path(&path);
    register_paths(
        &state,
        res.fallback_candidates
            .iter()
            .filter(|c| c.kind != "registry")
            .map(|c| c.path.clone()),
    );
    res
}

#[tauri::command]
async fn run_uninstaller(
    state: State<'_, AppState>,
    program_id: String,
) -> Result<UninstallOutcome, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || {
        uninstaller::run_native_uninstaller_by_id(&paths, &program_id)
    })
    .await
    .map_err(|e| format!("Ошибка запуска удаления: {}", e))?
}

#[tauri::command]
fn remove_ghost_program(state: State<'_, AppState>, program_id: String) -> Result<String, String> {
    uninstaller::remove_ghost_program(&state.paths, &program_id)
}

#[tauri::command]
fn create_app_backup(
    state: State<'_, AppState>,
    app_name: String,
    source_paths: Vec<String>,
) -> Result<BackupItem, String> {
    backups::create_backup(&state.paths, &app_name, &source_paths)
}

#[tauri::command]
fn list_backups(state: State<'_, AppState>) -> Result<Vec<BackupItem>, String> {
    backups::list(&state.paths)
}

#[tauri::command]
async fn scan_temp_caches(state: State<'_, AppState>) -> Result<ScanResult, String> {
    let settings = state.settings.lock().unwrap().clone();
    let res = tauri::async_runtime::spawn_blocking(move || scanner::scan_temp_and_caches(&settings))
        .await
        .map_err(|e| e.to_string())?;
    register_paths(&state, res.items.iter().map(|i| i.path.clone()));
    Ok(res)
}

#[tauri::command]
async fn scan_app_caches(state: State<'_, AppState>) -> Result<ScanResult, String> {
    let res = tauri::async_runtime::spawn_blocking(scanner::scan_app_caches)
        .await
        .map_err(|e| e.to_string())?;
    register_paths(&state, res.items.iter().map(|i| i.path.clone()));
    Ok(res)
}

#[tauri::command]
async fn scan_installers(state: State<'_, AppState>) -> Result<ScanResult, String> {
    let settings = state.settings.lock().unwrap().clone();
    let res = tauri::async_runtime::spawn_blocking(move || scanner::scan_old_installers(&settings))
        .await
        .map_err(|e| e.to_string())?;
    register_paths(&state, res.items.iter().map(|i| i.path.clone()));
    Ok(res)
}

#[tauri::command]
async fn scan_large(
    state: State<'_, AppState>,
    root_path: String,
    min_mb: u64,
) -> Result<ScanResult, String> {
    let res = tauri::async_runtime::spawn_blocking(move || scanner::scan_large_files(&root_path, min_mb))
        .await
        .map_err(|e| e.to_string())??;
    register_paths(&state, res.items.iter().map(|i| i.path.clone()));
    Ok(res)
}

#[tauri::command]
async fn scan_duplicates(
    state: State<'_, AppState>,
    root_path: String,
    min_kb: u64,
) -> Result<ScanResult, String> {
    let res = tauri::async_runtime::spawn_blocking(move || scanner::scan_duplicates(&root_path, min_kb))
        .await
        .map_err(|e| e.to_string())??;
    register_paths(&state, res.items.iter().map(|i| i.path.clone()));
    register_duplicates(&state, &res);
    Ok(res)
}

#[tauri::command]
async fn scan_broken_shortcuts(state: State<'_, AppState>) -> Result<ScanResult, String> {
    let res = tauri::async_runtime::spawn_blocking(scanner::scan_broken_shortcuts)
        .await
        .map_err(|e| e.to_string())?;
    register_paths(&state, res.items.iter().map(|i| i.path.clone()));
    Ok(res)
}

#[tauri::command]
async fn run_smart_scan(state: State<'_, AppState>) -> Result<SmartScanSummary, String> {
    let settings = state.settings.lock().unwrap().clone();
    let paths = state.paths.clone();
    let start = Instant::now();

    let (temp_res, app_res, inst_res, sh_res, drv_res) =
        tauri::async_runtime::spawn_blocking(move || {
            let t = scanner::scan_temp_and_caches(&settings);
            let a = scanner::scan_app_caches();
            let i = scanner::scan_old_installers(&settings);
            let s = scanner::scan_broken_shortcuts();
            let d = system_info::check_drivers(&paths);
            (t, a, i, s, d)
        })
        .await
        .map_err(|e| e.to_string())?;

    register_paths(&state, temp_res.items.iter().map(|i| i.path.clone()));
    register_paths(&state, app_res.items.iter().map(|i| i.path.clone()));
    register_paths(&state, inst_res.items.iter().map(|i| i.path.clone()));
    register_paths(&state, sh_res.items.iter().map(|i| i.path.clone()));

    let total_bytes = temp_res.total_reclaimable_bytes
        + app_res.total_reclaimable_bytes
        + inst_res.total_reclaimable_bytes
        + sh_res.total_reclaimable_bytes;

    let _ = journal::append(
        &state.paths,
        "system",
        "Выполнена умная проверка",
        "ok",
        None,
        &format!(
            "Временные: {}, кэши программ: {}, установщики: {}, ярлыки: {}, проблемы драйверов: {}",
            temp_res.items.len(),
            app_res.items.len(),
            inst_res.items.len(),
            sh_res.items.len(),
            drv_res.issue_count
        ),
        total_bytes,
    );

    Ok(SmartScanSummary {
        temp_cache_count: temp_res.items.len(),
        temp_cache_bytes: temp_res.total_reclaimable_bytes,
        app_cache_count: app_res.items.len(),
        app_cache_bytes: app_res.total_reclaimable_bytes,
        installers_count: inst_res.items.len(),
        installers_bytes: inst_res.total_reclaimable_bytes,
        shortcuts_count: sh_res.items.len(),
        shortcuts_bytes: sh_res.total_reclaimable_bytes,
        driver_issue_count: drv_res.issue_count,
        duration_ms: start.elapsed().as_millis() as u64,
        temp_cache_result: temp_res,
        app_cache_result: app_res,
        installers_result: inst_res,
        shortcuts_result: sh_res,
        driver_result: drv_res,
    })
}

#[tauri::command]
async fn execute_cleanup(
    state: State<'_, AppState>,
    request: ExecuteCleanupRequest,
) -> Result<ExecuteCleanupResult, String> {
    let lock = Arc::clone(&state.cleanup_lock);
    let allowed_ref = Arc::clone(&state.allowed_paths);
    let groups_ref = Arc::clone(&state.duplicate_groups);
    let paths = state.paths.clone();

    tauri::async_runtime::spawn_blocking(move || {
        // Hold cleanup_lock across snapshot + validation + execution so newly discovered
        // duplicate groups and concurrent requests are always seen consistently.
        let _cleanup_guard = lock.lock().unwrap_or_else(|e| e.into_inner());
        let allowed_snapshot: HashSet<String> = allowed_ref
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        let groups_snapshot: HashMap<String, Vec<String>> = groups_ref
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone();

        for item in &request.items {
            if item.kind.as_deref() == Some("registry") {
                return Err("Записи Windows нельзя удалять через очистку файлов.".to_string());
            }
            if !allowed_snapshot.contains(&item.path.to_lowercase()) {
                return Err(format!(
                    "Объект не найден в результатах проверки — сначала выполните сканирование: {}",
                    item.path
                ));
            }
        }

        let req_norms: Vec<String> = request
            .items
            .iter()
            .map(|i| safety::normalize_path(Path::new(&i.path)))
            .collect();
        for (gid, members) in groups_snapshot.iter() {
            let existing: Vec<String> = members
                .iter()
                .filter(|m| Path::new(m).exists())
                .map(|m| safety::normalize_path(Path::new(m)))
                .collect();
            if existing.is_empty() {
                continue;
            }
            let would_remove_all = existing
                .iter()
                .all(|m| req_norms.iter().any(|r| safety::is_same_or_inside(m, r)));
            if would_remove_all {
                return Err(format!(
                    "Нельзя убрать последнюю копию файла (группа дубликатов #{}). Оставьте хотя бы один экземпляр.",
                    &gid[..gid.len().min(6)]
                ));
            }
        }

        scanner::execute_cleanup(&paths, request)
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
fn list_drives() -> Vec<DriveInfo> {
    treemap::list_drives()
}

#[tauri::command]
async fn scan_treemap(
    state: State<'_, AppState>,
    root_path: String,
    max_depth: Option<usize>,
) -> Result<TreemapScanResult, String> {
    let res = tauri::async_runtime::spawn_blocking(move || treemap::scan_directory(&root_path, max_depth))
        .await
        .map_err(|e| e.to_string())??;
    register_treemap_nodes(&state, &res.root);
    Ok(res)
}

#[tauri::command]
fn open_treemap_window(app: AppHandle, target_path: Option<String>) -> Result<(), String> {
    let target_path_for_event = target_path.clone().filter(|p| !p.trim().is_empty());
    let encoded_query = match &target_path_for_event {
        Some(p) => format!("?window=treemap&path={}", url_encode(p)),
        None => "?window=treemap".to_string(),
    };

    if let Some(existing) = app.get_webview_window("treemap") {
        let _ = existing.unminimize();
        let _ = existing.show();
        let _ = existing.set_focus();
        if let Some(p) = target_path_for_event {
            let _ = app.emit_to("treemap", "treemap:navigate", p);
        }
        return Ok(());
    }

    let url = WebviewUrl::App(format!("index.html{}", encoded_query).into());
    WebviewWindowBuilder::new(&app, "treemap", url)
        .title("Atlas — Карта пространства")
        .inner_size(1180.0, 760.0)
        .min_inner_size(860.0, 560.0)
        .resizable(true)
        .build()
        .map_err(|e| format!("Не удалось открыть окно карты пространства: {}", e))?;

    Ok(())
}

#[tauri::command]
fn reveal_in_explorer(path: String) -> Result<(), String> {
    treemap::reveal_in_explorer(&path)
}

#[tauri::command]
fn list_quarantine(state: State<'_, AppState>) -> Result<Vec<QuarantineItem>, String> {
    quarantine::list(&state.paths)
}

#[tauri::command]
fn restore_quarantine(state: State<'_, AppState>, id: String) -> Result<String, String> {
    quarantine::restore(&state.paths, &id)
}

#[tauri::command]
fn delete_quarantine(state: State<'_, AppState>, id: String) -> Result<u64, String> {
    quarantine::delete_permanently(&state.paths, &id)
}

#[tauri::command]
fn list_journal(state: State<'_, AppState>, limit: Option<usize>) -> Vec<JournalEntry> {
    journal::read_all(&state.paths, limit)
}

#[tauri::command]
fn clear_journal(state: State<'_, AppState>) -> Result<(), String> {
    journal::clear(&state.paths)
}

#[tauri::command]
fn list_startup() -> Vec<StartupEntry> {
    system_info::list_startup_entries()
}

#[tauri::command]
fn set_startup_enabled(
    state: State<'_, AppState>,
    entry_id: String,
    enabled: bool,
) -> Result<bool, String> {
    system_info::set_startup_enabled(&state.paths, &entry_id, enabled)
}

#[tauri::command]
async fn check_drivers(state: State<'_, AppState>) -> Result<DriverCheckResult, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || system_info::check_drivers(&paths))
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
async fn search_driver_updates(
    state: State<'_, AppState>,
) -> Result<DriverUpdatesSearchResult, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || system_info::search_driver_updates(&paths))
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
async fn install_driver_updates(
    state: State<'_, AppState>,
    update_ids: Vec<String>,
) -> Result<DriverUpdateInstallResult, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || {
        system_info::install_driver_updates(&paths, update_ids)
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
async fn install_driver_from_inf(
    state: State<'_, AppState>,
    inf_path: String,
) -> Result<String, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || {
        system_info::install_driver_from_inf(&paths, &inf_path)
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
async fn rescan_pnp_devices() -> Result<String, String> {
    tauri::async_runtime::spawn_blocking(system_info::rescan_pnp_devices)
        .await
        .map_err(|e| e.to_string())?
}

fn url_encode(input: &str) -> String {
    let mut out = String::with_capacity(input.len() * 2);
    for b in input.bytes() {
        if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
            out.push(b as char);
        } else {
            out.push_str(&format!("%{:02X}", b));
        }
    }
    out
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run(paths: PortablePaths) {
    let settings = paths.load_settings();
    let state = AppState {
        paths,
        settings: Mutex::new(settings),
        allowed_paths: Arc::new(Mutex::new(HashSet::new())),
        duplicate_groups: Arc::new(Mutex::new(HashMap::new())),
        cleanup_lock: Arc::new(Mutex::new(())),
    };

    tauri::Builder::default()
        .plugin(tauri_plugin_dialog::init())
        .manage(state)
        .on_window_event(|window, event| {
            // Closing the main window exits Atlas cleanly by also closing the secondary treemap window.
            if window.label() == "main" {
                if let tauri::WindowEvent::CloseRequested { .. } = event {
                    if let Some(treemap) = window.app_handle().get_webview_window("treemap") {
                        let _ = treemap.close();
                    }
                }
            }
        })
        .invoke_handler(tauri::generate_handler![
            get_overview,
            relaunch_as_admin,
            get_settings,
            update_settings,
            get_portable_info,
            list_programs,
            inspect_program,
            resolve_dropped_item,
            run_uninstaller,
            remove_ghost_program,
            create_app_backup,
            list_backups,
            scan_temp_caches,
            scan_app_caches,
            scan_installers,
            scan_large,
            scan_duplicates,
            scan_broken_shortcuts,
            run_smart_scan,
            execute_cleanup,
            list_drives,
            scan_treemap,
            open_treemap_window,
            reveal_in_explorer,
            list_quarantine,
            restore_quarantine,
            delete_quarantine,
            list_journal,
            clear_journal,
            list_startup,
            set_startup_enabled,
            check_drivers,
            search_driver_updates,
            install_driver_updates,
            install_driver_from_inf,
            rescan_pnp_devices,
        ])
        .run(tauri::generate_context!())
        .expect("Ошибка запуска Atlas");
}
