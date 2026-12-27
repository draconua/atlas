use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AtlasSettings {
    pub language: String,
    pub old_installer_days: u64,
    pub large_file_mb: u64,
    pub default_action: String, // "quarantine" | "delete"
    pub scan_downloads_for_installers: bool,
    pub scan_desktop_for_installers: bool,
    pub scan_browser_caches: bool,
}

impl Default for AtlasSettings {
    fn default() -> Self {
        Self {
            language: "ru".to_string(),
            old_installer_days: 30,
            large_file_mb: 250,
            default_action: "quarantine".to_string(),
            scan_downloads_for_installers: true,
            scan_desktop_for_installers: true,
            scan_browser_caches: true,
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PortableInfo {
    pub app_dir: String,
    pub data_dir: String,
    pub quarantine_dir: String,
    pub backups_dir: String,
    pub journal_path: String,
    pub quarantine_count: usize,
    pub quarantine_bytes: u64,
    pub backup_count: usize,
    pub backup_bytes: u64,
    pub journal_entries: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct JournalEntry {
    pub id: String,
    pub timestamp: String,
    pub category: String, // "uninstall" | "cleanup" | "quarantine" | "backup" | "drivers" | "system"
    pub action: String,
    pub status: String, // "ok" | "warning" | "error"
    pub target: Option<String>,
    pub details: String,
    pub bytes_affected: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct QuarantineItem {
    pub id: String,
    pub original_path: String,
    pub name: String,
    pub is_dir: bool,
    pub size_bytes: u64,
    pub quarantined_at: String,
    pub reason: String,
    pub source: String,
    pub sha256: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupItem {
    pub id: String,
    pub app_name: String,
    pub created_at: String,
    pub backup_path: String,
    pub entries: Vec<BackupEntry>,
    pub total_bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupEntry {
    pub original_path: String,
    pub relative_folder: String,
    pub size_bytes: u64,
    pub file_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct InstalledProgram {
    pub id: String,
    pub name: String,
    pub publisher: Option<String>,
    pub version: Option<String>,
    pub install_date: Option<String>,
    pub install_location: Option<String>,
    pub uninstall_string: Option<String>,
    pub quiet_uninstall_string: Option<String>,
    pub estimated_size_bytes: u64,
    pub registry_key: String,
    pub registry_hive: String, // "HKLM" | "HKLM32" | "HKCU" | "APPX"
    pub display_icon: Option<String>,
    #[serde(default)]
    pub is_store_app: bool,
    #[serde(default)]
    pub store_package_full_name: Option<String>,
    #[serde(default)]
    pub is_ghost: bool,
    #[serde(default)]
    pub ghost_reason: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LeftoverCandidate {
    pub id: String,
    pub kind: String, // "folder" | "file" | "registry"
    pub path: String,
    pub name: String,
    pub size_bytes: u64,
    pub reason: String,
    pub confidence: String, // "high" | "medium" | "low"
    pub category: String,   // "data" | "cache" | "settings" | "install" | "registry"
    pub suggested_backup: bool,
    pub is_dir: bool,
    pub drive: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProgramDetail {
    pub program: InstalledProgram,
    pub candidates: Vec<LeftoverCandidate>,
    pub total_bytes: u64,
    pub drives: Vec<DriveUsageForApp>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriveUsageForApp {
    pub drive: String,
    pub bytes: u64,
    pub path_count: usize,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DropMatchResult {
    pub dropped_path: String,
    pub resolved_path: Option<String>,
    pub matched_program: Option<InstalledProgram>,
    pub fallback_candidates: Vec<LeftoverCandidate>,
    pub note: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CleanupItem {
    pub id: String,
    pub category: String, // "temp" | "cache" | "installers" | "duplicates" | "large" | "shortcuts"
    pub path: String,
    pub name: String,
    pub size_bytes: u64,
    pub reclaimable_bytes: u64,
    pub reason: String,
    pub risk: String, // "safe" | "review"
    pub is_dir: bool,
    pub group_id: Option<String>,
    pub modified_at: Option<String>,
    pub extra: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ScanResult {
    pub category: String,
    pub items: Vec<CleanupItem>,
    pub total_reclaimable_bytes: u64,
    pub scanned_paths: usize,
    pub skipped_paths: usize,
    pub duration_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExecuteCleanupRequest {
    pub items: Vec<CleanupActionItem>,
    pub mode: String, // "quarantine" | "delete"
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CleanupActionItem {
    pub path: String,
    pub reason: String,
    pub source: String,
    pub kind: Option<String>, // "file" | "folder" | "registry"
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CleanupItemError {
    pub path: String,
    pub error: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExecuteCleanupResult {
    pub succeeded: usize,
    pub failed: usize,
    pub freed_bytes: u64,
    pub same_volume_quarantined_bytes: u64,
    pub succeeded_paths: Vec<String>,
    pub failed_items: Vec<CleanupItemError>,
    pub errors: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct UninstallOutcome {
    pub status: String, // "completed" | "cancelled" | "reboot_required" | "failed"
    pub exit_code: Option<i32>,
    pub message: String,
    pub program_still_installed: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriveInfo {
    pub root: String,
    pub label: String,
    pub total_bytes: u64,
    pub free_bytes: u64,
    pub used_bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TreemapNode {
    pub name: String,
    pub path: String,
    pub size_bytes: u64,
    pub is_dir: bool,
    pub item_count: u64,
    pub children: Vec<TreemapNode>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TreemapScanResult {
    pub root_path: String,
    pub root: TreemapNode,
    pub total_bytes: u64,
    pub file_count: u64,
    pub skipped_count: u64,
    pub duration_ms: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StartupEntry {
    pub id: String,
    pub name: String,
    pub command: String,
    pub location: String,
    pub scope: String, // "user" | "system"
    pub source_type: String, // "registry" | "folder"
    pub enabled: bool,
    pub target_path: Option<String>,
    #[serde(default)]
    pub registry_hive: Option<String>,
    #[serde(default)]
    pub registry_subkey: Option<String>,
    #[serde(default)]
    pub value_name: String,
    #[serde(default)]
    pub can_toggle: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverIssue {
    pub name: String,
    pub class: String,
    pub status: String,
    pub error_code: u32,
    pub error_description: String,
    pub instance_id: String,
    pub manufacturer: Option<String>,
    pub driver_version: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverCheckResult {
    pub checked_at: String,
    pub total_devices: usize,
    pub issue_count: usize,
    pub issues: Vec<DriverIssue>,
    pub warning: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverUpdateInfo {
    pub id: String,
    pub title: String,
    pub driver_class: Option<String>,
    pub driver_model: Option<String>,
    pub driver_provider: Option<String>,
    pub driver_ver_date: Option<String>,
    pub size_bytes: u64,
    pub reboot_required: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverUpdatesSearchResult {
    pub checked_at: String,
    pub updates: Vec<DriverUpdateInfo>,
    pub warning: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverUpdateInstallResult {
    pub installed: usize,
    pub failed: usize,
    pub reboot_required: bool,
    pub messages: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SmartScanSummary {
    pub temp_cache_count: usize,
    pub temp_cache_bytes: u64,
    pub app_cache_count: usize,
    pub app_cache_bytes: u64,
    pub installers_count: usize,
    pub installers_bytes: u64,
    pub shortcuts_count: usize,
    pub shortcuts_bytes: u64,
    pub driver_issue_count: usize,
    pub duration_ms: u64,
    pub temp_cache_result: ScanResult,
    pub app_cache_result: ScanResult,
    pub installers_result: ScanResult,
    pub shortcuts_result: ScanResult,
    pub driver_result: DriverCheckResult,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OverviewStats {
    pub drives: Vec<DriveInfo>,
    pub portable: PortableInfo,
    pub startup_count: usize,
    pub program_count: usize,
    pub last_journal: Vec<JournalEntry>,
    pub is_admin: bool,
}
