import { useEffect, useMemo, useState } from "react";
import {
  FolderOpen,
  FolderSearch,
  RefreshCw,
  Sparkles,
} from "lucide-react";
import { api } from "../api";
import { ru } from "../i18n/ru";
import { formatBytes, formatDate } from "../utils/format";
import { ConfirmDialog } from "../components/ConfirmDialog";
import type { CleanupItem, ScanResult } from "../types";

export type CleanupTabId =
  | "temp_cache"
  | "app_caches"
  | "installers"
  | "duplicates"
  | "large"
  | "shortcuts"
  | "queue";

interface CleanupViewProps {
  initialTab?: CleanupTabId;
  prefilledResults?: Partial<Record<CleanupTabId, ScanResult>>;
  queue: Map<string, CleanupItem>;
  onQueueChange: (next: Map<string, CleanupItem>) => void;
  onChanged: () => void;
  onError: (err: unknown) => void;
  onToast: (msg: string) => void;
}

export function CleanupView({
  initialTab,
  prefilledResults,
  queue,
  onQueueChange,
  onChanged,
  onError,
  onToast,
}: CleanupViewProps) {
  const [tab, setTab] = useState<CleanupTabId>(initialTab ?? "temp_cache");
  const [results, setResults] = useState<Partial<Record<CleanupTabId, ScanResult>>>(
    prefilledResults ?? {},
  );
  const [scanning, setScanning] = useState<CleanupTabId | null>(null);
  const [searchRoot, setSearchRoot] = useState<string>("");
  const [minLargeMb, setMinLargeMb] = useState<number>(250);
  const [confirmOpen, setConfirmOpen] = useState(false);
  const [mode, setMode] = useState<"quarantine" | "delete">("quarantine");

  useEffect(() => {
    if (initialTab) setTab(initialTab);
  }, [initialTab]);

  useEffect(() => {
    if (prefilledResults) {
      setResults((prev) => ({ ...prev, ...prefilledResults }));
    }
  }, [prefilledResults]);

  const runScan = async (target: CleanupTabId) => {
    setScanning(target);
    try {
      let res: ScanResult;
      if (target === "temp_cache") {
        res = await api.scanTempCaches();
      } else if (target === "app_caches") {
        res = await api.scanAppCaches();
      } else if (target === "installers") {
        res = await api.scanInstallers();
      } else if (target === "shortcuts") {
        res = await api.scanBrokenShortcuts();
      } else if (target === "large") {
        const folder = searchRoot || (await api.pickFolder("Выберите папку для поиска крупных файлов"));
        if (!folder) {
          setScanning(null);
          return;
        }
        setSearchRoot(folder);
        res = await api.scanLarge(folder, minLargeMb);
      } else if (target === "duplicates") {
        const folder = searchRoot || (await api.pickFolder("Выберите папку для поиска дубликатов"));
        if (!folder) {
          setScanning(null);
          return;
        }
        setSearchRoot(folder);
        res = await api.scanDuplicates(folder, 128);
      } else {
        setScanning(null);
        return;
      }
      setResults((prev) => ({ ...prev, [target]: res }));
      onToast(`Найдено: ${res.items.length} · Можно освободить: ${formatBytes(res.totalReclaimableBytes)}`);
    } catch (e) {
      onError(e);
    } finally {
      setScanning(null);
    }
  };

  const toggleItem = (item: CleanupItem) => {
    const next = new Map(queue);
    if (next.has(item.path)) {
      next.delete(item.path);
    } else {
      next.set(item.path, item);
    }
    onQueueChange(next);
  };

  const addAllCurrent = (items: CleanupItem[], onlyRecommended: boolean) => {
    const next = new Map(queue);
    for (const item of items) {
      if (onlyRecommended && item.category === "duplicates" && item.reclaimableBytes === 0) {
        continue;
      }
      if (onlyRecommended && item.risk !== "safe" && item.category !== "duplicates") {
        continue;
      }
      next.set(item.path, item);
    }
    onQueueChange(next);
  };

  const queueItems = useMemo(() => Array.from(queue.values()), [queue]);
  const queueBytes = useMemo(
    () => queueItems.reduce((sum, item) => sum + item.sizeBytes, 0),
    [queueItems],
  );

  const handleExecute = async () => {
    setConfirmOpen(false);
    if (queueItems.length === 0) return;

    const dupGroups = new Map<string, number>();
    const dupResult = results.duplicates;
    if (dupResult) {
      for (const it of dupResult.items) {
        if (it.groupId) dupGroups.set(it.groupId, (dupGroups.get(it.groupId) ?? 0) + 1);
      }
      const queuedByGroup = new Map<string, number>();
      for (const q of queueItems) {
        if (q.category === "duplicates" && q.groupId) {
          queuedByGroup.set(q.groupId, (queuedByGroup.get(q.groupId) ?? 0) + 1);
        }
      }
      for (const [gid, count] of queuedByGroup.entries()) {
        if ((dupGroups.get(gid) ?? 0) > 0 && count >= (dupGroups.get(gid) ?? 0)) {
          onToast(`В группе дубликатов #${gid.slice(0, 6)} выбраны все копии — снимите галочку хотя бы с одной.`);
          return;
        }
      }
    }

    try {
      const res = await api.executeCleanup({
        mode,
        items: queueItems.map((i) => ({
          path: i.path,
          reason: i.reason,
          source: `Очистка: ${ru.categories[i.category]}`,
          kind: i.isDir ? "folder" : "file",
        })),
      });
      const succeededSet = new Set(res.succeededPaths);
      const nextQueue = new Map(queue);
      for (const p of succeededSet) nextQueue.delete(p);
      onQueueChange(nextQueue);

      setResults((prev) => {
        const copy = { ...prev };
        for (const k of Object.keys(copy) as CleanupTabId[]) {
          const r = copy[k];
          if (r && succeededSet.size > 0) {
            copy[k] = {
              ...r,
              items: r.items.filter((it) => !succeededSet.has(it.path)),
            };
          }
        }
        return copy;
      });
      const parts = [
        `${mode === "quarantine" ? "В карантин" : "Удалено"}: ${res.succeeded}`,
      ];
      if (res.freedBytes > 0) parts.push(`освобождено ${formatBytes(res.freedBytes)}`);
      if (res.sameVolumeQuarantinedBytes > 0) {
        parts.push(`в карантине на том же диске: ${formatBytes(res.sameVolumeQuarantinedBytes)}`);
      }
      if (res.failed > 0) {
        const firstErr = res.failedItems[0]?.error ?? res.errors[0] ?? "";
        if (firstErr.startsWith("ADMIN_REQUIRED:")) {
          onError(firstErr);
        } else {
          parts.push(`ошибок: ${res.failed}${firstErr ? ` (${firstErr})` : ""}`);
        }
      }
      onToast(parts.join(" · "));
      onChanged();
    } catch (e) {
      onError(e);
    }
  };

  const currentResult = results[tab];

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Очистка и поиск</h1>
          <p className="page-subtitle">
            Собирайте нужные находки в один список, проверяйте причины и очищайте безопасно.
          </p>
        </div>
        <button
          type="button"
          className="btn btn-primary"
          disabled={queueItems.length === 0}
          onClick={() => setConfirmOpen(true)}
        >
          <Sparkles size={15} />
          Очистить список ({queueItems.length}) · {formatBytes(queueBytes)}
        </button>
      </header>

      <div className="page-body scroller" style={{ display: "flex", flexDirection: "column", gap: 14 }}>
        <div style={{ display: "flex", justifyContent: "space-between", flexWrap: "wrap", gap: 10 }}>
          <div className="tabs">
            {(
              [
                ["temp_cache", "Временные файлы"],
                ["app_caches", "Кэши программ"],
                ["installers", "Старые установщики"],
                ["duplicates", "Дубликаты"],
                ["large", "Крупные файлы"],
                ["shortcuts", "Битые ярлыки"],
                ["queue", `Общий список (${queueItems.length})`],
              ] as const
            ).map(([id, label]) => (
              <button
                key={id}
                type="button"
                className={`tab-btn ${tab === id ? "active" : ""}`}
                onClick={() => setTab(id)}
              >
                {label}
              </button>
            ))}
          </div>
        </div>

        {tab === "app_caches" && (
          <div
            className="card"
            style={{
              padding: "10px 14px",
              fontSize: 12.5,
              color: "var(--ok)",
              borderColor: "color-mix(in srgb, var(--ok) 35%, transparent)",
            }}
          >
            Telegram, Discord, Steam, Chrome, Edge, Brave, Firefox: очищаются только временные папки
            кэша. Переписки, пароли, входы и сохранения игр не затрагиваются.
          </div>
        )}

        {tab !== "queue" && (
          <div
            className="card"
            style={{
              display: "flex",
              alignItems: "center",
              justifyContent: "space-between",
              gap: 12,
              flexWrap: "wrap",
              padding: "12px 16px",
            }}
          >
            <div style={{ display: "flex", alignItems: "center", gap: 10, flexWrap: "wrap" }}>
              {(tab === "duplicates" || tab === "large") && (
                <>
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={async () => {
                      const picked = await api.pickFolder("Выберите папку для анализа");
                      if (picked) setSearchRoot(picked);
                    }}
                  >
                    <FolderSearch size={14} />
                    {searchRoot ? searchRoot : "Выбрать папку"}
                  </button>
                  {tab === "large" && (
                    <label style={{ display: "flex", alignItems: "center", gap: 6, fontSize: 12.5, color: "var(--text-secondary)" }}>
                      От (МБ):
                      <input
                        type="number"
                        className="input"
                        style={{ width: 82, padding: "4px 8px" }}
                        min={10}
                        value={minLargeMb}
                        onChange={(e) => setMinLargeMb(Number(e.target.value) || 100)}
                      />
                    </label>
                  )}
                </>
              )}
              {currentResult && (
                <span style={{ fontSize: 12.5, color: "var(--text-secondary)" }}>
                  Проверено: {currentResult.scannedPaths} · Пропущено: {currentResult.skippedPaths} ·{" "}
                  {currentResult.durationMs} мс
                </span>
              )}
            </div>

            <div style={{ display: "flex", gap: 8 }}>
              {currentResult && currentResult.items.length > 0 && (
                <button
                  type="button"
                  className="btn btn-sm"
                  onClick={() =>
                    addAllCurrent(
                      currentResult.items,
                      tab === "temp_cache" || tab === "app_caches" || tab === "duplicates",
                    )
                  }
                >
                  Добавить подходящие в список
                </button>
              )}
              <button
                type="button"
                className="btn btn-primary btn-sm"
                onClick={() => runScan(tab)}
                disabled={scanning === tab}
              >
                <RefreshCw size={14} className={scanning === tab ? "spin" : ""} />
                {scanning === tab ? "Сканирование…" : "Сканировать"}
              </button>
            </div>
          </div>
        )}

        {tab === "queue" ? (
          queueItems.length === 0 ? (
            <div className="card empty-state">
              <Sparkles size={34} style={{ color: "var(--accent)", opacity: 0.75 }} />
              <div style={{ fontWeight: 600, color: "var(--text-primary)" }}>
                Общий список пока пуст
              </div>
              <div>
                Отмечайте файлы в любых вкладках выше — они соберутся здесь для единого просмотра
                перед очисткой.
              </div>
            </div>
          ) : (
            <div className="list-panel">
              {queueItems.map((item) => (
                <div key={item.path} className="list-row">
                  <div className="row-main">
                    <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
                      <span className="row-title">{item.name}</span>
                      <span className="pill pill-accent">{ru.categories[item.category]}</span>
                    </div>
                    <div className="row-sub">{item.reason}</div>
                    <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                      {item.path}
                    </div>
                  </div>
                  <span className="row-size">{formatBytes(item.sizeBytes)}</span>
                  <button
                    type="button"
                    className="btn btn-ghost btn-sm"
                    onClick={() => toggleItem(item)}
                  >
                    Убрать
                  </button>
                </div>
              ))}
            </div>
          )
        ) : !currentResult ? (
          <div className="card empty-state">
            <Sparkles size={34} style={{ color: "var(--accent)", opacity: 0.75 }} />
            <div style={{ fontWeight: 600, color: "var(--text-primary)" }}>
              Нажмите «Сканировать», чтобы начать проверку
            </div>
            <div>
              Ничего не удаляется автоматически — каждый найденный файл показывается с объяснением.
            </div>
          </div>
        ) : currentResult.items.length === 0 ? (
          <div className="card empty-state">В этой категории ничего не найдено.</div>
        ) : (
          <div className="list-panel">
            {currentResult.items.map((item) => {
              const checked = queue.has(item.path);
              return (
                <div key={item.id} className={`list-row ${checked ? "selected" : ""}`}>
                  <input
                    type="checkbox"
                    className="checkbox-custom"
                    checked={checked}
                    aria-label={`Добавить ${item.name} в список очистки`}
                    onChange={() => toggleItem(item)}
                  />
                  <div className="row-main">
                    <div style={{ display: "flex", alignItems: "center", gap: 6, flexWrap: "wrap" }}>
                      <span className="row-title">{item.name}</span>
                      <span className={`pill ${item.risk === "safe" ? "pill-ok" : "pill-warn"}`}>
                        {item.extra ?? (item.risk === "safe" ? "Безопасно" : "Проверить")}
                      </span>
                      {item.groupId && (
                        <span className="pill pill-muted mono">#{item.groupId.slice(0, 6)}</span>
                      )}
                    </div>
                    <div className="row-sub">{item.reason}</div>
                    <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                      {item.path}
                      {item.modifiedAt ? ` · ${formatDate(item.modifiedAt)}` : ""}
                    </div>
                  </div>
                  <span className="row-size">{formatBytes(item.sizeBytes)}</span>
                  <button
                    type="button"
                    className="btn btn-ghost btn-sm"
                    onClick={() => api.revealInExplorer(item.path)}
                    title="Показать в Проводнике"
                  >
                    <FolderOpen size={13} />
                  </button>
                </div>
              );
            })}
          </div>
        )}
      </div>

      <ConfirmDialog
        open={confirmOpen}
        title="Подтвердите очистку"
        description="Проверьте список файлов, причины и оценку места."
        items={queueItems.map((i) => ({
          name: i.name,
          path: i.path,
          reason: i.reason,
          sizeBytes: i.sizeBytes,
        }))}
        totalBytes={queueBytes}
        mode={mode}
        onModeChange={setMode}
        confirmLabel={mode === "quarantine" ? "В карантин" : "Удалить навсегда"}
        onConfirm={handleExecute}
        onCancel={() => setConfirmOpen(false)}
      />
    </>
  );
}
