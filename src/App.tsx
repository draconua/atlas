import { useCallback, useEffect, useState } from "react";
import { getCurrentWebview } from "@tauri-apps/api/webview";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { ShieldAlert, Upload } from "lucide-react";
import { api } from "./api";
import { Sidebar } from "./components/Sidebar";
import { OverviewView } from "./views/OverviewView";
import { ProgramsView } from "./views/ProgramsView";
import { CleanupView, type CleanupTabId } from "./views/CleanupView";
import { StartupView } from "./views/StartupView";
import { DriversView } from "./views/DriversView";
import { QuarantineView } from "./views/QuarantineView";
import { JournalView } from "./views/JournalView";
import { TreemapWindow } from "./views/TreemapWindow";
import type {
  CleanupItem,
  DropMatchResult,
  OverviewStats,
  ScanResult,
  SectionId,
  SmartScanSummary,
} from "./types";

export function App() {
  const isTreemap = new URLSearchParams(window.location.search).get("window") === "treemap";
  if (isTreemap) {
    return <TreemapWindow />;
  }
  return <MainShell />;
}

function MainShell() {
  const [section, setSection] = useState<SectionId>("overview");
  const [cleanupTab, setCleanupTab] = useState<CleanupTabId>("temp_cache");
  const [prefilledCleanup, setPrefilledCleanup] = useState<Partial<Record<CleanupTabId, ScanResult>>>({});

  const [stats, setStats] = useState<OverviewStats | null>(null);
  const [loadingStats, setLoadingStats] = useState(false);
  const [smartScan, setSmartScan] = useState<SmartScanSummary | null>(null);
  const [smartScanning, setSmartScanning] = useState(false);

  const [queue, setQueue] = useState<Map<string, CleanupItem>>(() => new Map());
  const [toast, setToast] = useState<string | null>(null);
  const [adminPrompt, setAdminPrompt] = useState<string | null>(null);
  const [draggingOver, setDraggingOver] = useState(false);
  const [dropMatch, setDropMatch] = useState<DropMatchResult | null>(null);

  const showToast = useCallback((msg: string) => {
    setToast(msg);
  }, []);

  const handleError = useCallback((err: unknown) => {
    const text = String(err);
    if (text.includes("ADMIN_REQUIRED:")) {
      const clean = text.split("ADMIN_REQUIRED:").slice(1).join("").trim();
      setAdminPrompt(clean || "Для этого действия нужны права администратора.");
      return;
    }
    setToast(text);
  }, []);

  useEffect(() => {
    if (!toast) return;
    const t = window.setTimeout(() => setToast(null), 4600);
    return () => window.clearTimeout(t);
  }, [toast]);

  const refreshOverview = useCallback(async () => {
    setLoadingStats(true);
    try {
      const data = await api.getOverview();
      setStats(data);
    } catch (e) {
      handleError(e);
    } finally {
      setLoadingStats(false);
    }
  }, [handleError]);

  useEffect(() => {
    void refreshOverview();
  }, [refreshOverview]);

  const handleRunSmartScan = async () => {
    setSmartScanning(true);
    try {
      const summary = await api.runSmartScan();
      setSmartScan(summary);
      setPrefilledCleanup({
        temp_cache: summary.tempCacheResult,
        app_caches: summary.appCacheResult,
        installers: summary.installersResult,
        shortcuts: summary.shortcutsResult,
      });
      await refreshOverview();
      showToast("Умная проверка завершена — ничего не удалено, можно просмотреть находки.");
    } catch (e) {
      handleError(e);
    } finally {
      setSmartScanning(false);
    }
  };

  const handleOpenCleanupTab = (tab: "temp_cache" | "app_caches" | "installers" | "shortcuts") => {
    setCleanupTab(tab);
    setSection("cleanup");
  };

  const handleRelaunchAdmin = async () => {
    setAdminPrompt(null);
    try {
      await api.relaunchAsAdmin();
      showToast("Открывается окно Atlas с правами администратора…");
      // Close the current non-elevated instance so two Atlas windows never share data/ concurrently.
      window.setTimeout(() => {
        void getCurrentWindow().close();
      }, 450);
    } catch (e) {
      showToast(String(e));
    }
  };

  useEffect(() => {
    let active = true;
    let unlisten: (() => void) | undefined;

    getCurrentWebview()
      .onDragDropEvent((event) => {
        if (!active) return;
        if (event.payload.type === "over" || event.payload.type === "enter") {
          setDraggingOver(true);
        } else if (event.payload.type === "leave") {
          setDraggingOver(false);
        } else if (event.payload.type === "drop") {
          setDraggingOver(false);
          const first = event.payload.paths[0];
          if (!first) return;
          void api
            .resolveDroppedItem(first)
            .then((res) => {
              setDropMatch(res);
              setSection("programs");
            })
            .catch((e) => handleError(e));
        }
      })
      .then((fn) => {
        unlisten = fn;
      })
      .catch(() => {
        /* ignore outside Tauri runtime */
      });

    return () => {
      active = false;
      unlisten?.();
    };
  }, [handleError]);

  const openTreemap = async (targetPath?: string) => {
    try {
      await api.openTreemapWindow(targetPath);
    } catch (e) {
      handleError(e);
    }
  };

  return (
    <div className="app-shell">
      <Sidebar
        active={section}
        onSelect={setSection}
        onOpenTreemap={() => openTreemap()}
        quarantineCount={stats?.portable.quarantineCount ?? 0}
        queueCount={queue.size}
        isAdmin={stats?.isAdmin ?? false}
      />

      <main className="main-stage" data-section={section}>
        {section === "overview" && (
          <OverviewView
            stats={stats}
            loading={loadingStats}
            smartScan={smartScan}
            smartScanning={smartScanning}
            onRunSmartScan={handleRunSmartScan}
            onRefresh={refreshOverview}
            onNavigate={setSection}
            onOpenCleanupTab={handleOpenCleanupTab}
            onOpenTreemap={openTreemap}
          />
        )}
        {section === "programs" && (
          <ProgramsView
            dropMatch={dropMatch}
            onClearDropMatch={() => setDropMatch(null)}
            onOpenTreemap={openTreemap}
            onChanged={refreshOverview}
            onError={handleError}
            onToast={showToast}
          />
        )}
        {section === "cleanup" && (
          <CleanupView
            initialTab={cleanupTab}
            prefilledResults={prefilledCleanup}
            queue={queue}
            onQueueChange={setQueue}
            onChanged={refreshOverview}
            onError={handleError}
            onToast={showToast}
          />
        )}
        {section === "startup" && <StartupView onError={handleError} onToast={showToast} />}
        {section === "drivers" && (
          <DriversView
            initialCheckResult={smartScan?.driverResult ?? null}
            onError={handleError}
            onToast={showToast}
          />
        )}
        {section === "quarantine" && (
          <QuarantineView onChanged={refreshOverview} onToast={showToast} />
        )}
        {section === "journal" && <JournalView onToast={showToast} />}
      </main>

      {draggingOver && (
        <div className="drop-overlay">
          <div className="drop-box">
            <Upload size={38} style={{ color: "var(--accent)", marginBottom: 10 }} />
            <div style={{ fontSize: 18, fontWeight: 700 }}>Отпустите ярлык или файл программы здесь</div>
            <div style={{ fontSize: 13, color: "var(--text-secondary)", marginTop: 4 }}>
              Atlas найдёт программу и покажет все связанные с ней папки.
            </div>
          </div>
        </div>
      )}

      {adminPrompt && (
        <div className="admin-banner" role="alert">
          <ShieldAlert size={18} style={{ color: "var(--warn)", flexShrink: 0 }} />
          <div style={{ flex: 1 }}>{adminPrompt}</div>
          <button type="button" className="btn btn-sm" onClick={() => setAdminPrompt(null)}>
            Позже
          </button>
          <button type="button" className="btn btn-primary btn-sm" onClick={handleRelaunchAdmin}>
            От администратора
          </button>
        </div>
      )}

      {toast && !adminPrompt && (
        <div className="toast" role="status" aria-live="polite">
          <span>{toast}</span>
        </div>
      )}
    </div>
  );
}
