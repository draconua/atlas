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
use std::sync::Mutex;
use tauri::{AppHandle, Emitter, Manager, State, WebviewUrl, WebviewWindowBuilder};
use types::*;

pub struct AppState {
    pub paths: PortablePaths,
    pub settings: Mutex<AtlasSettings>,
}

#[tauri::command]
fn get_overview(state: State<'_, AppState>) -> OverviewStats {
    let drives = treemap::list_drives();
    let (q_count, q_bytes) = quarantine::summary(&state.paths);
    let (b_count, b_bytes) = backups::summary(&state.paths);
    let j_count = journal::count(&state.paths);
    let startup_count = system_info::list_startup_entries().len();
    let program_count = uninstaller::list_installed_programs().len();
    let last_journal = journal::read_all(&state.paths, Some(8));

    OverviewStats {
        drives,
        portable: state.paths.info(q_count, q_bytes, b_count, b_bytes, j_count),
        startup_count,
        program_count,
        last_journal,
    }
}

#[tauri::command]
fn get_settings(state: State<'_, AppState>) -> AtlasSettings {
    state.settings.lock().unwrap().clone()
}

#[tauri::command]
fn update_settings(state: State<'_, AppState>, settings: AtlasSettings) -> Result<AtlasSettings, String> {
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
fn list_programs() -> Vec<InstalledProgram> {
    uninstaller::list_installed_programs()
}

#[tauri::command]
fn inspect_program(program: InstalledProgram) -> ProgramDetail {
    uninstaller::inspect_program(&program)
}

#[tauri::command]
fn resolve_dropped_item(path: String) -> DropMatchResult {
    uninstaller::resolve_dropped_path(&path)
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
    .map_err(|e| format!("Ошибка потока деинсталлятора: {}", e))?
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
    tauri::async_runtime::spawn_blocking(move || scanner::scan_temp_and_caches(&settings))
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
async fn scan_installers(state: State<'_, AppState>) -> Result<ScanResult, String> {
    let settings = state.settings.lock().unwrap().clone();
    tauri::async_runtime::spawn_blocking(move || scanner::scan_old_installers(&settings))
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
async fn scan_large(root_path: String, min_mb: u64) -> Result<ScanResult, String> {
    tauri::async_runtime::spawn_blocking(move || scanner::scan_large_files(&root_path, min_mb))
        .await
        .map_err(|e| e.to_string())?
}

#[tauri::command]
async fn scan_duplicates(root_path: String, min_kb: u64) -> Result<ScanResult, String> {
    tauri::async_runtime::spawn_blocking(move || scanner::scan_duplicates(&root_path, min_kb))
        .await
        .map_err(|e| e.to_string())?
}

#[tauri::command]
async fn scan_broken_shortcuts() -> Result<ScanResult, String> {
    tauri::async_runtime::spawn_blocking(scanner::scan_broken_shortcuts)
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
async fn execute_cleanup(
    state: State<'_, AppState>,
    request: ExecuteCleanupRequest,
) -> Result<ExecuteCleanupResult, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || scanner::execute_cleanup(&paths, request))
        .await
        .map_err(|e| e.to_string())?
}

#[tauri::command]
fn list_drives() -> Vec<DriveInfo> {
    treemap::list_drives()
}

#[tauri::command]
async fn scan_treemap(root_path: String, max_depth: Option<usize>) -> Result<TreemapScanResult, String> {
    tauri::async_runtime::spawn_blocking(move || treemap::scan_directory(&root_path, max_depth))
        .await
        .map_err(|e| e.to_string())?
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
        .inner_size(1160.0, 740.0)
        .min_inner_size(840.0, 560.0)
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
async fn check_drivers(state: State<'_, AppState>) -> Result<DriverCheckResult, String> {
    let paths = state.paths.clone();
    tauri::async_runtime::spawn_blocking(move || system_info::check_drivers(&paths))
        .await
        .map_err(|e| e.to_string())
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
            get_settings,
            update_settings,
            get_portable_info,
            list_programs,
            inspect_program,
            resolve_dropped_item,
            run_uninstaller,
            create_app_backup,
            list_backups,
            scan_temp_caches,
            scan_installers,
            scan_large,
            scan_duplicates,
            scan_broken_shortcuts,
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
            check_drivers,
        ])
        .run(tauri::generate_context!())
        .expect("Ошибка запуска Atlas");
}
