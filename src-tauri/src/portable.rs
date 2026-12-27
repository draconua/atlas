use crate::types::{AtlasSettings, PortableInfo};
use std::fs;
use std::path::{Path, PathBuf};

#[derive(Debug, Clone)]
pub struct PortablePaths {
    pub app_dir: PathBuf,
    pub data_dir: PathBuf,
    pub quarantine_dir: PathBuf,
    pub backups_dir: PathBuf,
    pub webview_dir: PathBuf,
    pub settings_path: PathBuf,
    pub journal_path: PathBuf,
    pub quarantine_manifest: PathBuf,
    pub backups_manifest: PathBuf,
}

impl PortablePaths {
    pub fn resolve() -> Self {
        let exe_dir = std::env::current_exe()
            .ok()
            .and_then(|p| p.parent().map(|d| d.to_path_buf()))
            .unwrap_or_else(|| std::env::current_dir().unwrap_or_else(|_| PathBuf::from(".")));

        // When running from cargo dev/target output, keep `data/` at project root so everything stays tidy.
        let app_dir = detect_dev_root(&exe_dir).unwrap_or(exe_dir);
        let data_dir = app_dir.join("data");
        let quarantine_dir = data_dir.join("quarantine");
        let backups_dir = data_dir.join("backups");
        let webview_dir = data_dir.join("webview2");

        Self {
            settings_path: data_dir.join("settings.json"),
            journal_path: data_dir.join("journal.jsonl"),
            quarantine_manifest: quarantine_dir.join("manifest.json"),
            backups_manifest: backups_dir.join("manifest.json"),
            app_dir,
            data_dir,
            quarantine_dir,
            backups_dir,
            webview_dir,
        }
    }

    pub fn ensure_dirs(&self) -> Result<(), String> {
        for dir in [
            &self.data_dir,
            &self.quarantine_dir,
            &self.backups_dir,
            &self.webview_dir,
        ] {
            fs::create_dir_all(dir)
                .map_err(|e| format!("Не удалось создать папку {}: {}", dir.display(), e))?;
        }
        Ok(())
    }

    pub fn load_settings(&self) -> AtlasSettings {
        if let Ok(raw) = fs::read_to_string(&self.settings_path) {
            if let Ok(parsed) = serde_json::from_str::<AtlasSettings>(&raw) {
                return parsed;
            }
        }
        AtlasSettings::default()
    }

    pub fn save_settings(&self, settings: &AtlasSettings) -> Result<(), String> {
        self.ensure_dirs()?;
        let data = serde_json::to_string_pretty(settings)
            .map_err(|e| format!("Ошибка сериализации настроек: {}", e))?;
        atomic_write(&self.settings_path, data.as_bytes())
    }

    pub fn info(&self, q_count: usize, q_bytes: u64, b_count: usize, b_bytes: u64, j_count: usize) -> PortableInfo {
        PortableInfo {
            app_dir: self.app_dir.to_string_lossy().to_string(),
            data_dir: self.data_dir.to_string_lossy().to_string(),
            quarantine_dir: self.quarantine_dir.to_string_lossy().to_string(),
            backups_dir: self.backups_dir.to_string_lossy().to_string(),
            journal_path: self.journal_path.to_string_lossy().to_string(),
            quarantine_count: q_count,
            quarantine_bytes: q_bytes,
            backup_count: b_count,
            backup_bytes: b_bytes,
            journal_entries: j_count,
        }
    }
}

fn detect_dev_root(exe_dir: &Path) -> Option<PathBuf> {
    let dir_name = exe_dir.file_name()?.to_string_lossy().to_ascii_lowercase();
    if dir_name != "debug" && dir_name != "release" {
        return None;
    }
    let parent = exe_dir.parent()?;
    if !parent.file_name()?.to_string_lossy().eq_ignore_ascii_case("target") {
        return None;
    }
    let tauri_root = parent.parent()?;
    if tauri_root.join("Cargo.toml").exists() {
        if let Some(project_root) = tauri_root.parent() {
            if project_root.join("package.json").exists() {
                return Some(project_root.to_path_buf());
            }
        }
        return Some(tauri_root.to_path_buf());
    }
    None
}

pub fn atomic_write(path: &Path, bytes: &[u8]) -> Result<(), String> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)
            .map_err(|e| format!("Не удалось создать папку {}: {}", parent.display(), e))?;
    }
    let tmp = path.with_extension("tmp");
    fs::write(&tmp, bytes)
        .map_err(|e| format!("Не удалось записать {}: {}", tmp.display(), e))?;
    if path.exists() {
        fs::remove_file(path)
            .map_err(|e| format!("Не удалось обновить {}: {}", path.display(), e))?;
    }
    fs::rename(&tmp, path)
        .map_err(|e| format!("Не удалось переместить временный файл {}: {}", path.display(), e))
}

pub fn dir_size_and_count(path: &Path) -> (u64, u64) {
    if !path.exists() {
        return (0, 0);
    }
    if path.is_file() {
        let len = fs::metadata(path).map(|m| m.len()).unwrap_or(0);
        return (len, 1);
    }
    let mut size = 0u64;
    let mut count = 0u64;
    for entry in walkdir::WalkDir::new(path)
        .follow_links(false)
        .into_iter()
        .filter_map(|e| e.ok())
    {
        if entry.file_type().is_file() {
            count += 1;
            size += entry.metadata().map(|m| m.len()).unwrap_or(0);
        }
    }
    (size, count)
}
