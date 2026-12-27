import { useEffect, useMemo, useRef, useState } from "react";
import { listen } from "@tauri-apps/api/event";
import {
  ArrowLeft,
  ChevronRight,
  FolderOpen,
  FolderSearch,
  HardDrive,
  RefreshCw,
} from "lucide-react";
import { api } from "../api";
import { formatBytes, layoutTreemap } from "../utils/format";
import type { DriveInfo, TreemapNode, TreemapScanResult } from "../types";

const PALETTE = [
  "#0f766e",
  "#0369a1",
  "#4338ca",
  "#6d28d9",
  "#0e7490",
  "#047857",
  "#1d4ed8",
  "#7c3aed",
  "#b45309",
  "#be123c",
];

function colorForNode(node: TreemapNode, index: number): string {
  if (node.name.startsWith("Прочее (")) return "#334155";
  if (!node.isDir) {
    const ext = node.name.split(".").pop()?.toLowerCase() ?? "";
    if (["mp4", "mkv", "avi", "mov"].includes(ext)) return "#9d174d";
    if (["zip", "rar", "7z", "iso"].includes(ext)) return "#b45309";
    if (["exe", "msi", "dll"].includes(ext)) return "#4338ca";
    return "#1e3a5f";
  }
  return PALETTE[index % PALETTE.length];
}

export function TreemapWindow() {
  const [drives, setDrives] = useState<DriveInfo[]>([]);
  const [currentPath, setCurrentPath] = useState<string>(() => {
    const params = new URLSearchParams(window.location.search);
    return params.get("path") || "";
  });
  const [scan, setScan] = useState<TreemapScanResult | null>(null);
  const [nodeStack, setNodeStack] = useState<TreemapNode[]>([]);
  const [hovered, setHovered] = useState<TreemapNode | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const canvasRef = useRef<HTMLDivElement>(null);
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

  const runScan = async (target: string) => {
    if (!target) return;
    setLoading(true);
    setError(null);
    setCurrentPath(target);
    try {
      const res = await api.scanTreemap(target, 4);
      setScan(res);
      setNodeStack([res.root]);
      setHovered(null);
    } catch (e) {
      setError(String(e));
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void api.listDrives().then((list) => {
      setDrives(list);
      const initial = currentPath || list[0]?.root || "C:\\";
      void runScan(initial);
    });

    const unlistenPromise = listen<string>("treemap:navigate", (event) => {
      if (event.payload) {
        void runScan(event.payload);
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

  const handleTileClick = (node: TreemapNode) => {
    if (node.isDir && node.children.length > 0) {
      setNodeStack((prev) => [...prev, node]);
      return;
    }
    if (node.isDir && node.path !== activeNode?.path) {
      void runScan(node.path);
      return;
    }
    void api.revealInExplorer(node.path);
  };

  const goUp = () => {
    if (nodeStack.length > 1) {
      setNodeStack((prev) => prev.slice(0, -1));
    }
  };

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
              onClick={() => runScan(d.root)}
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
              if (p) void runScan(p);
            }}
          >
            <FolderSearch size={14} /> Папка
          </button>
          <button
            type="button"
            className="btn btn-sm"
            onClick={() => runScan(activeNode?.path || currentPath)}
            disabled={loading}
          >
            <RefreshCw size={14} className={loading ? "spin" : ""} /> Обновить
          </button>
          {activeNode && (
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
              onClick={() => setNodeStack(nodeStack.slice(0, idx + 1))}
            >
              {node.name} ({formatBytes(node.sizeBytes)})
            </button>
          </span>
        ))}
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
            return (
              <button
                key={`${rect.node.path}-${idx}`}
                type="button"
                className="treemap-tile"
                style={{
                  left: rect.x,
                  top: rect.y,
                  width: Math.max(0, rect.w),
                  height: Math.max(0, rect.h),
                  backgroundColor: colorForNode(rect.node, idx),
                }}
                onMouseEnter={() => setHovered(rect.node)}
                onMouseLeave={() => setHovered(null)}
                onClick={() => handleTileClick(rect.node)}
                title={`${rect.node.name} — ${formatBytes(rect.node.sizeBytes)}\n${rect.node.path}`}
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
        <div style={{ minWidth: 0, overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
          {hovered ? (
            <>
              <strong style={{ color: "var(--text-primary)" }}>{hovered.name}</strong> ·{" "}
              <span className="tabular">{formatBytes(hovered.sizeBytes)}</span> ·{" "}
              <span className="mono">{hovered.path}</span>
            </>
          ) : (
            "Нажмите на папку, чтобы зайти внутрь, или на файл, чтобы открыть в Проводнике."
          )}
        </div>
        {scan && (
          <div style={{ whiteSpace: "nowrap", fontVariantNumeric: "tabular-nums" }}>
            Файлов: {scan.fileCount.toLocaleString("ru-RU")} · {scan.durationMs} мс
          </div>
        )}
      </div>
    </div>
  );
}
