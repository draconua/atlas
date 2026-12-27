import { invoke } from "@tauri-apps/api/core";
import { open } from "@tauri-apps/plugin-dialog";
import type {
  AtlasSettings,
  BackupItem,
  DriverCheckResult,
  DriveInfo,
  DropMatchResult,
  ExecuteCleanupRequest,
  ExecuteCleanupResult,
  InstalledProgram,
  JournalEntry,
  OverviewStats,
  PortableInfo,
  ProgramDetail,
  QuarantineItem,
  ScanResult,
  StartupEntry,
  TreemapScanResult,
  UninstallOutcome,
} from "./types";

export const api = {
  getOverview: () => invoke<OverviewStats>("get_overview"),
  getSettings: () => invoke<AtlasSettings>("get_settings"),
  updateSettings: (settings: AtlasSettings) =>
    invoke<AtlasSettings>("update_settings", { settings }),
  getPortableInfo: () => invoke<PortableInfo>("get_portable_info"),

  listPrograms: () => invoke<InstalledProgram[]>("list_programs"),
  inspectProgram: (program: InstalledProgram) =>
    invoke<ProgramDetail>("inspect_program", { program }),
  resolveDroppedItem: (path: string) =>
    invoke<DropMatchResult>("resolve_dropped_item", { path }),
  runUninstaller: (programId: string) =>
    invoke<UninstallOutcome>("run_uninstaller", { programId }),
  createAppBackup: (appName: string, sourcePaths: string[]) =>
    invoke<BackupItem>("create_app_backup", { appName, sourcePaths }),
  listBackups: () => invoke<BackupItem[]>("list_backups"),

  scanTempCaches: () => invoke<ScanResult>("scan_temp_caches"),
  scanInstallers: () => invoke<ScanResult>("scan_installers"),
  scanLarge: (rootPath: string, minMb: number) =>
    invoke<ScanResult>("scan_large", { rootPath, minMb }),
  scanDuplicates: (rootPath: string, minKb: number) =>
    invoke<ScanResult>("scan_duplicates", { rootPath, minKb }),
  scanBrokenShortcuts: () => invoke<ScanResult>("scan_broken_shortcuts"),
  executeCleanup: (request: ExecuteCleanupRequest) =>
    invoke<ExecuteCleanupResult>("execute_cleanup", { request }),

  listDrives: () => invoke<DriveInfo[]>("list_drives"),
  scanTreemap: (rootPath: string, maxDepth?: number) =>
    invoke<TreemapScanResult>("scan_treemap", { rootPath, maxDepth }),
  openTreemapWindow: (targetPath?: string) =>
    invoke<void>("open_treemap_window", { targetPath }),
  revealInExplorer: (path: string) =>
    invoke<void>("reveal_in_explorer", { path }),

  listQuarantine: () => invoke<QuarantineItem[]>("list_quarantine"),
  restoreQuarantine: (id: string) =>
    invoke<string>("restore_quarantine", { id }),
  deleteQuarantine: (id: string) =>
    invoke<number>("delete_quarantine", { id }),

  listJournal: (limit?: number) =>
    invoke<JournalEntry[]>("list_journal", { limit }),
  clearJournal: () => invoke<void>("clear_journal"),

  listStartup: () => invoke<StartupEntry[]>("list_startup"),
  checkDrivers: () => invoke<DriverCheckResult>("check_drivers"),

  pickFolder: async (title = "Выберите папку") => {
    const selected = await open({
      directory: true,
      multiple: false,
      title,
    });
    return typeof selected === "string" ? selected : null;
  },
};
