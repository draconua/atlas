import { useCallback, useEffect, useState } from "react";
import { getCurrentWebview } from "@tauri-apps/api/webview";
import { Upload } from "lucide-react";
import { api } from "./api";
import { Sidebar } from "./components/Sidebar";
import { OverviewView } from "./views/OverviewView";
import { ProgramsView } from "./views/ProgramsView";
import { CleanupView } from "./views/CleanupView";
import { StartupView } from "./views/StartupView";
import { DriversView } from "./views/DriversView";
import { QuarantineView } from "./views/QuarantineView";
import { JournalView } from "./views/JournalView";
import { TreemapWindow } from "./views/TreemapWindow";
import type { CleanupItem, DropMatchResult, OverviewStats, SectionId } from "./types";

export function App() {
  const isTreemap = new URLSearchParams(window.location.search).get("window") === "treemap";
  if (isTreemap) {
    return <TreemapWindow />;
  }
  return <MainShell />;
}

function MainShell() {
  const [section, setSection] = useState<SectionId>("overview");
  const [stats, setStats] = useState<OverviewStats | null>(null);
  const [loadingStats, setLoadingStats] = useState(false);
  const [queue, setQueue] = useState<Map<string, CleanupItem>>(() => new Map());
  const [toast, setToast] = useState<string | null>(null);
  const [draggingOver, setDraggingOver] = useState(false);
  const [dropMatch, setDropMatch] = useState<DropMatchResult | null>(null);

  const showToast = useCallback((msg: string) => {
    setToast(msg);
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
      showToast(`Ошибка чтения состояния системы: ${String(e)}`);
    } finally {
      setLoadingStats(false);
    }
  }, [showToast]);

  useEffect(() => {
    void refreshOverview();
  }, [refreshOverview]);

  // Native Tauri drag-and-drop for .lnk / .exe shortcuts onto Atlas window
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
            .catch((e) => showToast(`Не удалось разобрать перетащенный объект: ${String(e)}`));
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
  }, [showToast]);

  const openTreemap = async (targetPath?: string) => {
    try {
      await api.openTreemapWindow(targetPath);
    } catch (e) {
      showToast(`Не удалось открыть карту пространства: ${String(e)}`);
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
      />

      <main className="main-stage" data-section={section}>
        {section === "overview" && (
          <OverviewView
            stats={stats}
            loading={loadingStats}
            onRefresh={refreshOverview}
            onNavigate={setSection}
            onOpenTreemap={openTreemap}
          />
        )}
        {section === "programs" && (
          <ProgramsView
            dropMatch={dropMatch}
            onClearDropMatch={() => setDropMatch(null)}
            onOpenTreemap={openTreemap}
            onChanged={refreshOverview}
            onToast={showToast}
          />
        )}
        {section === "cleanup" && (
          <CleanupView
            queue={queue}
            onQueueChange={setQueue}
            onChanged={refreshOverview}
            onToast={showToast}
          />
        )}
        {section === "startup" && <StartupView />}
        {section === "drivers" && <DriversView onToast={showToast} />}
        {section === "quarantine" && (
          <QuarantineView onChanged={refreshOverview} onToast={showToast} />
        )}
        {section === "journal" && <JournalView onToast={showToast} />}
      </main>

      {draggingOver && (
        <div className="drop-overlay">
          <div className="drop-box">
            <Upload size={38} style={{ color: "var(--accent)", marginBottom: 10 }} />
            <div style={{ fontSize: 18, fontWeight: 700 }}>Отпустите ярлык или .exe здесь</div>
            <div style={{ fontSize: 13, color: "var(--text-secondary)", marginTop: 4 }}>
              Atlas найдёт программу и покажет все связанные файлы и остатки.
            </div>
          </div>
        </div>
      )}

      {toast && (
        <div className="toast" role="status" aria-live="polite">
          <span>{toast}</span>
        </div>
      )}
    </div>
  );
}
