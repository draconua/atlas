import { useEffect, useMemo, useRef, useState } from "react";
import { listen } from "@tauri-apps/api/event";
import {
  ArchiveRestore,
  ArrowLeft,
  ChevronRight,
  FolderOpen,
  FolderSearch,
  HardDrive,
  RefreshCw,
  Trash2,
} from "lucide-react";
import { api } from "../api";
import { formatBytes, layoutTreemap } from "../utils/format";
import { ConfirmDialog } from "../components/ConfirmDialog";
import type { DriveInfo, TreemapNode, TreemapScanResult } from "../types";

function colorForNode(node: TreemapNode): string {
  if (node.path.startsWith("__other__:")) return "#334155";
  if (node.isDir) return "#0f766e";
  const ext = node.name.split(".").pop()?.toLowerCase() ?? "";
  if (["mp4", "mkv", "avi", "mov", "wmv", "webm"].includes(ext)) return "#be185d";
  if (["zip", "rar", "7z", "iso", "tar", "gz"].includes(ext)) return "#b45309";
  if (["exe", "msi", "dll", "sys", "bat", "appx"].includes(ext)) return "#4338ca";
  if (["png", "jpg", "jpeg", "webp", "gif", "bmp", "psd"].includes(ext)) return "#0284c7";
  if (["mp3", "wav", "flac", "ogg", "m4a"].includes(ext)) return "#7c3aed";
  return "#1e3a5f";
}

interface ContextMenuState {
  x: number;
  y: number;
  node: TreemapNode;
}

export function TreemapWindow() {
  const [drives, setDrives] = useState<DriveInfo[]>([]);
  const [currentPath, setCurrentPath] = useState<string>(() => {
    const params = new URLSearchParams(window.location.search);
    return params.get("path") || "";
  });
  const [scan, setScan] = useState<TreemapScanResult | null>(null);
  const [nodeStack, setNodeStack] = useState<TreemapNode[]>([]);
  const [selectedNode, setSelectedNode] = useState<TreemapNode | null>(null);
  const [hovered, setHovered] = useState<TreemapNode | null>(null);
  const [contextMenu, setContextMenu] = useState<ContextMenuState | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [toast, setToast] = useState<string | null>(null);

  const [confirmOpen, setConfirmOpen] = useState(false);
  const [actionMode, setActionMode] = useState<"quarantine" | "delete">("quarantine");
  const [actionTarget, setActionTarget] = useState<TreemapNode | null>(null);

  const canvasRef = useRef<HTMLDivElement>(null);
  const scanSeqRef = useRef(0);
  const [bounds, setBounds] = useState({ width: 960, height: 520 });

  useEffect(() => {
    const el = canvasRef.current;
    if (!el) return;
    const ro = new ResizeObserver((entries) => {
      const r = entries[0]?.contentRect;
      if (r) setBounds({ width: Math.floor(r.width), height: Math.floor(r.height) });
    });
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  useEffect(() => {
    if (!toast) return;
    const t = window.setTimeout(() => setToast(null), 4200);
    return () => window.clearTimeout(t);
  }, [toast]);

  useEffect(() => {
    const closeMenu = () => setContextMenu(null);
    window.addEventListener("click", closeMenu);
    return () => window.removeEventListener("click", closeMenu);
  }, []);

  const runScan = async (target: string, preserveParentStack = false) => {
    if (!target || target.startsWith("__other__:")) return;
    const seq = ++scanSeqRef.current;
    setLoading(true);
    setError(null);
    setCurrentPath(target);
    setSelectedNode(null);
    setContextMenu(null);
    try {
      const res = await api.scanTreemap(target, 4);
      if (scanSeqRef.current !== seq) return;
      setScan(res);
      if (preserveParentStack) {
        setNodeStack((prev) => {
          const idx = prev.findIndex((n) => n.path.toLowerCase() === res.root.path.toLowerCase());
          if (idx >= 0) {
            return [...prev.slice(0, idx), res.root];
          }
          return [...prev, res.root];
        });
      } else {
        setNodeStack([res.root]);
      }
      setHovered(null);
    } catch (e) {
      if (scanSeqRef.current !== seq) return;
      setError(String(e));
    } finally {
      if (scanSeqRef.current === seq) {
        setLoading(false);
      }
    }
  };

  useEffect(() => {
    void api.listDrives().then((list) => {
      setDrives(list);
      const initial = currentPath || list[0]?.root || "C:\\";
      void runScan(initial, false);
    });

    const unlistenPromise = listen<string>("treemap:navigate", (event) => {
      if (event.payload) {
        void runScan(event.payload, false);
      }
    });
    return () => {
      void unlistenPromise.then((fn) => fn());
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const activeNode = nodeStack[nodeStack.length - 1] ?? null;

  const rects = useMemo(() => {
    if (!activeNode) return [];
    return layoutTreemap(activeNode.children, 0, 0, bounds.width, bounds.height);
  }, [activeNode, bounds.width, bounds.height]);

  const enterNode = (node: TreemapNode) => {
    if (node.path.startsWith("__other__:") && node.children.length > 0) {
      setNodeStack((prev) => [...prev, node]);
      setSelectedNode(null);
      return;
    }
    if (node.isDir && node.children.length > 0) {
      setNodeStack((prev) => [...prev, node]);
      setSelectedNode(null);
      return;
    }
    if (node.isDir && node.path !== activeNode?.path) {
      void runScan(node.path, true);
    }
  };

  const goUp = () => {
    if (nodeStack.length > 1) {
      setNodeStack((prev) => prev.slice(0, -1));
      setSelectedNode(null);
    }
  };

  const requestAction = (node: TreemapNode, mode: "quarantine" | "delete") => {
    if (node.path.startsWith("__other__:")) return;
    setActionTarget(node);
    setActionMode(mode);
    setConfirmOpen(true);
    setContextMenu(null);
  };

  const executeAction = async () => {
    setConfirmOpen(false);
    if (!actionTarget) return;
    const node = actionTarget;
    setActionTarget(null);
    try {
      const res = await api.executeCleanup({
        mode: actionMode,
        items: [
          {
            path: node.path,
            reason: "Выбрано вручную на карте пространства",
            source: "Карта пространства",
            kind: node.isDir ? "folder" : "file",
          },
        ],
      });
      if (res.failed > 0) {
        const msg = res.failedItems[0]?.error ?? res.errors[0] ?? "Не удалось обработать объект";
        setToast(msg.replace("ADMIN_REQUIRED:", ""));
      } else {
        setToast(
          actionMode === "quarantine"
            ? `«${node.name}» перемещено в карантин`
            : `«${node.name}» удалено (${formatBytes(res.freedBytes)})`,
        );
      }
      const reloadTarget =
        activeNode && !activeNode.path.startsWith("__other__:")
          ? activeNode.path
          : currentPath;
      if (reloadTarget) {
        // Reset parent snapshots so navigating Back never displays stale deleted items.
        await runScan(reloadTarget, false);
      }
    } catch (e) {
      setToast(String(e).replace("ADMIN_REQUIRED:", ""));
    }
  };

  const isRealNode = (node: TreemapNode | null) =>
    Boolean(node && !node.path.startsWith("__other__:"));

  const inspectorNode = hovered ?? selectedNode;

  return (
    <div className="treemap-shell" data-section="treemap">
      <div className="treemap-toolbar">
        <div style={{ display: "flex", alignItems: "center", gap: 8, marginRight: 8 }}>
          <HardDrive size={18} style={{ color: "var(--accent)" }} />
          <strong style={{ fontSize: 15 }}>Карта пространства</strong>
        </div>

        <div className="tabs">
          {drives.map((d) => (
            <button
              key={d.root}
              type="button"
              className={`tab-btn ${currentPath.toUpperCase().startsWith(d.root.toUpperCase()) ? "active" : ""}`}
              onClick={() => runScan(d.root, false)}
            >
              {d.root} · свободно {formatBytes(d.freeBytes)}
            </button>
          ))}
        </div>

        <div style={{ marginLeft: "auto", display: "flex", gap: 8 }}>
          <button
            type="button"
            className="btn btn-sm"
            onClick={async () => {
              const p = await api.pickFolder("Выберите папку для карты пространства");
              if (p) void runScan(p, false);
            }}
          >
            <FolderSearch size={14} /> Папка
          </button>
          <button
            type="button"
            className="btn btn-sm"
            onClick={() => {
              const target =
                activeNode && !activeNode.path.startsWith("__other__:")
                  ? activeNode.path
                  : currentPath;
              void runScan(target, nodeStack.length > 1);
            }}
            disabled={loading}
          >
            <RefreshCw size={14} className={loading ? "spin" : ""} /> Обновить
          </button>
          {activeNode && !activeNode.path.startsWith("__other__:") && (
            <button
              type="button"
              className="btn btn-primary btn-sm"
              onClick={() => api.revealInExplorer(activeNode.path)}
            >
              <FolderOpen size={14} /> В Проводнике
            </button>
          )}
        </div>
      </div>

      <div className="treemap-breadcrumbs">
        <button
          type="button"
          className="btn btn-ghost btn-sm"
          disabled={nodeStack.length <= 1}
          onClick={goUp}
        >
          <ArrowLeft size={14} /> Назад
        </button>
        {nodeStack.map((node, idx) => (
          <span key={`${node.path}-${idx}`} style={{ display: "inline-flex", alignItems: "center", gap: 4 }}>
            {idx > 0 && <ChevronRight size={13} style={{ color: "var(--text-muted)" }} />}
            <button
              type="button"
              className="btn btn-ghost btn-sm"
              style={{
                color: idx === nodeStack.length - 1 ? "var(--text-primary)" : "var(--text-secondary)",
                fontWeight: idx === nodeStack.length - 1 ? 700 : 500,
              }}
              onClick={() => {
                setNodeStack(nodeStack.slice(0, idx + 1));
                setSelectedNode(null);
              }}
            >
              {node.name} ({formatBytes(node.sizeBytes)})
            </button>
          </span>
        ))}
      </div>

      <div className="treemap-legend" aria-label="Обозначения цветов">
        <span><i className="legend-dot" style={{ background: "#0f766e" }} />Папки</span>
        <span><i className="legend-dot" style={{ background: "#be185d" }} />Видео</span>
        <span><i className="legend-dot" style={{ background: "#b45309" }} />Архивы</span>
        <span><i className="legend-dot" style={{ background: "#4338ca" }} />Программы</span>
        <span><i className="legend-dot" style={{ background: "#0284c7" }} />Картинки</span>
        <span><i className="legend-dot" style={{ background: "#7c3aed" }} />Аудио</span>
        <span><i className="legend-dot" style={{ background: "#334155" }} />Прочее</span>
        <span style={{ marginLeft: "auto" }}>
          1 клик — выбрать · 2 клика — открыть папку · правый клик — меню
        </span>
      </div>

      <div className="treemap-canvas" ref={canvasRef}>
        {loading ? (
          <div className="empty-state" style={{ height: "100%" }}>
            <RefreshCw size={28} className="spin" style={{ color: "var(--accent)" }} />
            <div>Сканирование {currentPath}…</div>
          </div>
        ) : error ? (
          <div className="empty-state" style={{ height: "100%", color: "var(--danger)" }}>
            {error}
          </div>
        ) : rects.length === 0 ? (
          <div className="empty-state" style={{ height: "100%" }}>
            Нет доступных файлов или папок для отображения.
          </div>
        ) : (
          rects.map((rect, idx) => {
            const showLabel = rect.w >= 68 && rect.h >= 34;
            const showSize = rect.w >= 68 && rect.h >= 50;
            const isSelected = selectedNode?.path === rect.node.path && selectedNode?.name === rect.node.name;
            return (
              <button
                key={`${rect.node.path}-${rect.node.name}-${idx}`}
                type="button"
                className={`treemap-tile ${isSelected ? "selected" : ""}`}
                style={{
                  left: rect.x,
                  top: rect.y,
                  width: Math.max(0, rect.w),
                  height: Math.max(0, rect.h),
                  backgroundColor: colorForNode(rect.node),
                }}
                onMouseEnter={() => setHovered(rect.node)}
                onMouseLeave={() => setHovered(null)}
                onClick={(e) => {
                  e.stopPropagation();
                  setSelectedNode(rect.node);
                  setContextMenu(null);
                }}
                onDoubleClick={() => enterNode(rect.node)}
                onContextMenu={(e) => {
                  e.preventDefault();
                  e.stopPropagation();
                  setSelectedNode(rect.node);
                  setContextMenu({
                    x: Math.min(e.clientX, window.innerWidth - 220),
                    y: Math.min(e.clientY, window.innerHeight - 170),
                    node: rect.node,
                  });
                }}
                title={`${rect.node.name} — ${formatBytes(rect.node.sizeBytes)}`}
              >
                {showLabel && (
                  <span
                    style={{
                      fontSize: 12,
                      fontWeight: 600,
                      whiteSpace: "nowrap",
                      overflow: "hidden",
                      textOverflow: "ellipsis",
                      width: "100%",
                    }}
                  >
                    {rect.node.name}
                  </span>
                )}
                {showSize && (
                  <span
                    style={{
                      fontSize: 11,
                      opacity: 0.85,
                      fontVariantNumeric: "tabular-nums",
                    }}
                  >
                    {formatBytes(rect.node.sizeBytes)}
                  </span>
                )}
              </button>
            );
          })
        )}
      </div>

      <div className="treemap-footer">
        <div style={{ minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", flex: 1 }}>
          {inspectorNode ? (
            <>
              <strong style={{ color: "var(--text-primary)" }}>{inspectorNode.name}</strong> ·{" "}
              <span className="tabular">{formatBytes(inspectorNode.sizeBytes)}</span>
              {isRealNode(inspectorNode) && (
                <>
                  {" "}· <span className="mono">{inspectorNode.path}</span>
                </>
              )}
            </>
          ) : (
            "Выберите любой блок, чтобы открыть его в Проводнике, убрать в карантин или удалить."
          )}
        </div>

        <div style={{ display: "flex", alignItems: "center", gap: 6, flexShrink: 0 }}>
          {selectedNode && selectedNode.isDir && (
            <button type="button" className="btn btn-sm" onClick={() => enterNode(selectedNode)}>
              Открыть
            </button>
          )}
          {isRealNode(selectedNode) && (
            <>
              <button
                type="button"
                className="btn btn-sm"
                onClick={() => api.revealInExplorer(selectedNode!.path)}
              >
                <FolderOpen size={13} /> В Проводнике
              </button>
              <button
                type="button"
                className="btn btn-sm"
                onClick={() => requestAction(selectedNode!, "quarantine")}
              >
                <ArchiveRestore size={13} /> В карантин
              </button>
              <button
                type="button"
                className="btn btn-danger btn-sm"
                onClick={() => requestAction(selectedNode!, "delete")}
              >
                <Trash2 size={13} /> Удалить
              </button>
            </>
          )}
          {scan && !selectedNode && (
            <span style={{ whiteSpace: "nowrap", fontVariantNumeric: "tabular-nums" }}>
              Файлов: {scan.fileCount.toLocaleString("ru-RU")} · {scan.durationMs} мс
            </span>
          )}
        </div>
      </div>

      {contextMenu && (
        <div
          className="context-menu"
          style={{ left: contextMenu.x, top: contextMenu.y }}
          onClick={(e) => e.stopPropagation()}
        >
          {contextMenu.node.isDir && (
            <button
              type="button"
              className="context-item"
              onClick={() => {
                enterNode(contextMenu.node);
                setContextMenu(null);
              }}
            >
              <FolderOpen size={15} /> Открыть папку
            </button>
          )}
          {isRealNode(contextMenu.node) && (
            <>
              <button
                type="button"
                className="context-item"
                onClick={() => {
                  void api.revealInExplorer(contextMenu.node.path);
                  setContextMenu(null);
                }}
              >
                <FolderSearch size={15} /> Показать в Проводнике
              </button>
              <button
                type="button"
                className="context-item"
                onClick={() => requestAction(contextMenu.node, "quarantine")}
              >
                <ArchiveRestore size={15} /> Переместить в карантин
              </button>
              <button
                type="button"
                className="context-item danger"
                onClick={() => requestAction(contextMenu.node, "delete")}
              >
                <Trash2 size={15} /> Удалить навсегда
              </button>
            </>
          )}
        </div>
      )}

      {toast && (
        <div className="toast" role="status" aria-live="polite">
          <span>{toast}</span>
        </div>
      )}

      <ConfirmDialog
        open={confirmOpen}
        title={actionMode === "quarantine" ? "Переместить в карантин?" : "Удалить объект навсегда?"}
        description="Проверьте выбранный блок перед выполнением действия."
        items={
          actionTarget
            ? [
                {
                  name: actionTarget.name,
                  path: actionTarget.path,
                  reason: "Выбрано вручную на карте пространства",
                  sizeBytes: actionTarget.sizeBytes,
                },
              ]
            : []
        }
        totalBytes={actionTarget?.sizeBytes ?? 0}
        mode={actionMode}
        onModeChange={setActionMode}
        onConfirm={executeAction}
        onCancel={() => {
          setConfirmOpen(false);
          setActionTarget(null);
        }}
      />
    </div>
  );
}
