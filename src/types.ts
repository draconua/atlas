export interface AtlasSettings {
  language: string;
  oldInstallerDays: number;
  largeFileMb: number;
  defaultAction: "quarantine" | "delete";
  scanDownloadsForInstallers: boolean;
  scanDesktopForInstallers: boolean;
  scanBrowserCaches: boolean;
}

export interface PortableInfo {
  appDir: string;
  dataDir: string;
  quarantineDir: string;
  backupsDir: string;
  journalPath: string;
  quarantineCount: number;
  quarantineBytes: number;
  backupCount: number;
  backupBytes: number;
  journalEntries: number;
}

export interface JournalEntry {
  id: string;
  timestamp: string;
  category: "uninstall" | "cleanup" | "quarantine" | "backup" | "drivers" | "system" | string;
  action: string;
  status: "ok" | "warning" | "error" | string;
  target: string | null;
  details: string;
  bytesAffected: number;
}

export interface QuarantineItem {
  id: string;
  originalPath: string;
  name: string;
  isDir: boolean;
  sizeBytes: number;
  quarantinedAt: string;
  reason: string;
  source: string;
  sha256: string | null;
}

export interface BackupEntry {
  originalPath: string;
  relativeFolder: string;
  sizeBytes: number;
  fileCount: number;
}

export interface BackupItem {
  id: string;
  appName: string;
  createdAt: string;
  backupPath: string;
  entries: BackupEntry[];
  totalBytes: number;
}

export interface InstalledProgram {
  id: string;
  name: string;
  publisher: string | null;
  version: string | null;
  installDate: string | null;
  installLocation: string | null;
  uninstallString: string | null;
  quietUninstallString: string | null;
  estimatedSizeBytes: number;
  registryKey: string;
  registryHive: string;
  displayIcon: string | null;
  isStoreApp: boolean;
  storePackageFullName: string | null;
  isGhost: boolean;
  ghostReason: string | null;
}

export interface LeftoverCandidate {
  id: string;
  kind: "folder" | "file" | "registry";
  path: string;
  name: string;
  sizeBytes: number;
  reason: string;
  confidence: "high" | "medium" | "low";
  category: "data" | "cache" | "settings" | "install" | "registry";
  suggestedBackup: boolean;
  isDir: boolean;
  drive: string | null;
}

export interface DriveUsageForApp {
  drive: string;
  bytes: number;
  pathCount: number;
}

export interface ProgramDetail {
  program: InstalledProgram;
  candidates: LeftoverCandidate[];
  totalBytes: number;
  drives: DriveUsageForApp[];
}

export interface DropMatchResult {
  droppedPath: string;
  resolvedPath: string | null;
  matchedProgram: InstalledProgram | null;
  fallbackCandidates: LeftoverCandidate[];
  note: string;
}

export interface CleanupItem {
  id: string;
  category: "temp" | "cache" | "installers" | "duplicates" | "large" | "shortcuts";
  path: string;
  name: string;
  sizeBytes: number;
  reclaimableBytes: number;
  reason: string;
  risk: "safe" | "review";
  isDir: boolean;
  groupId: string | null;
  modifiedAt: string | null;
  extra: string | null;
}

export interface ScanResult {
  category: string;
  items: CleanupItem[];
  totalReclaimableBytes: number;
  scannedPaths: number;
  skippedPaths: number;
  durationMs: number;
}

export interface CleanupActionItem {
  path: string;
  reason: string;
  source: string;
  kind?: "file" | "folder" | "registry";
}

export interface ExecuteCleanupRequest {
  items: CleanupActionItem[];
  mode: "quarantine" | "delete";
}

export interface CleanupItemError {
  path: string;
  error: string;
}

export interface ExecuteCleanupResult {
  succeeded: number;
  failed: number;
  freedBytes: number;
  sameVolumeQuarantinedBytes: number;
  succeededPaths: string[];
  failedItems: CleanupItemError[];
  errors: string[];
}

export interface UninstallOutcome {
  status: "completed" | "cancelled" | "reboot_required" | "failed" | string;
  exitCode: number | null;
  message: string;
  programStillInstalled: boolean;
}

export interface DriveInfo {
  root: string;
  label: string;
  totalBytes: number;
  freeBytes: number;
  usedBytes: number;
}

export interface TreemapNode {
  name: string;
  path: string;
  sizeBytes: number;
  isDir: boolean;
  itemCount: number;
  children: TreemapNode[];
}

export interface TreemapScanResult {
  rootPath: string;
  root: TreemapNode;
  totalBytes: number;
  fileCount: number;
  skippedCount: number;
  durationMs: number;
}

export interface StartupEntry {
  id: string;
  name: string;
  command: string;
  location: string;
  scope: "user" | "system";
  sourceType: "registry" | "folder";
  enabled: boolean;
  targetPath: string | null;
  registryHive: string | null;
  registrySubkey: string | null;
  valueName: string;
  canToggle: boolean;
}

export interface DriverIssue {
  name: string;
  class: string;
  status: string;
  errorCode: number;
  errorDescription: string;
  instanceId: string;
  manufacturer: string | null;
  driverVersion: string | null;
}

export interface DriverCheckResult {
  checkedAt: string;
  totalDevices: number;
  issueCount: number;
  issues: DriverIssue[];
  warning: string | null;
}

export interface DriverUpdateInfo {
  id: string;
  title: string;
  driverClass: string | null;
  driverModel: string | null;
  driverProvider: string | null;
  driverVerDate: string | null;
  sizeBytes: number;
  rebootRequired: boolean;
}

export interface DriverUpdatesSearchResult {
  checkedAt: string;
  updates: DriverUpdateInfo[];
  warning: string | null;
}

export interface DriverUpdateInstallResult {
  installed: number;
  failed: number;
  rebootRequired: boolean;
  messages: string[];
}

export interface SmartScanSummary {
  tempCacheCount: number;
  tempCacheBytes: number;
  appCacheCount: number;
  appCacheBytes: number;
  installersCount: number;
  installersBytes: number;
  shortcutsCount: number;
  shortcutsBytes: number;
  driverIssueCount: number;
  durationMs: number;
  tempCacheResult: ScanResult;
  appCacheResult: ScanResult;
  installersResult: ScanResult;
  shortcutsResult: ScanResult;
  driverResult: DriverCheckResult;
}

export interface OverviewStats {
  drives: DriveInfo[];
  portable: PortableInfo;
  startupCount: number;
  programCount: number;
  lastJournal: JournalEntry[];
  isAdmin: boolean;
}

export type SectionId =
  | "overview"
  | "programs"
  | "cleanup"
  | "startup"
  | "drivers"
  | "quarantine"
  | "journal";
