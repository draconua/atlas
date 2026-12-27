import { useEffect, useMemo, useRef, useState } from "react";
import {
  ArchiveRestore,
  FolderOpen,
  HardDrive,
  PackageMinus,
  RefreshCw,
  Search,
  Shield,
  Trash2,
  Upload,
} from "lucide-react";
import { api } from "../api";
import { ru } from "../i18n/ru";
import { formatBytes } from "../utils/format";
import { ConfirmDialog } from "../components/ConfirmDialog";
import type {
  DropMatchResult,
  InstalledProgram,
  LeftoverCandidate,
  ProgramDetail,
} from "../types";

interface ProgramsViewProps {
  dropMatch: DropMatchResult | null;
  onClearDropMatch: () => void;
  onOpenTreemap: (path?: string) => void;
  onChanged: () => void;
  onToast: (msg: string) => void;
}

export function ProgramsView({
  dropMatch,
  onClearDropMatch,
  onOpenTreemap,
  onChanged,
  onToast,
}: ProgramsViewProps) {
  const [programs, setPrograms] = useState<InstalledProgram[]>([]);
  const [loadingList, setLoadingList] = useState(false);
  const [query, setQuery] = useState("");
  const [sortBy, setSortBy] = useState<"name" | "size">("name");

  const [selected, setSelected] = useState<InstalledProgram | null>(null);
  const [detail, setDetail] = useState<ProgramDetail | null>(null);
  const [loadingDetail, setLoadingDetail] = useState(false);
  const [selectedPaths, setSelectedPaths] = useState<Set<string>>(new Set());
  const [uninstalling, setUninstalling] = useState(false);
  const [backingUp, setBackingUp] = useState(false);

  const [confirmOpen, setConfirmOpen] = useState(false);
  const [actionMode, setActionMode] = useState<"quarantine" | "delete">("quarantine");
  const inspectSeqRef = useRef(0);

  const loadPrograms = async () => {
    setLoadingList(true);
    try {
      const list = await api.listPrograms();
      setPrograms(list);
    } finally {
      setLoadingList(false);
    }
  };

  useEffect(() => {
    void loadPrograms();
  }, []);

  // Automatically open matched program when user drops a shortcut/exe onto Atlas
  useEffect(() => {
    if (!dropMatch) return;
    if (dropMatch.matchedProgram) {
      void selectProgram(dropMatch.matchedProgram);
    } else if (dropMatch.fallbackCandidates.length > 0) {
      const pseudo: InstalledProgram = {
        id: "dropped",
        name: dropMatch.resolvedPath?.split("\\").pop() ?? "Перетащенный файл",
        publisher: null,
        version: null,
        installDate: null,
        installLocation: null,
        uninstallString: null,
        quietUninstallString: null,
        estimatedSizeBytes: 0,
        registryKey: "",
        registryHive: "",
        displayIcon: null,
      };
      setSelected(pseudo);
      setDetail({
        program: pseudo,
        candidates: dropMatch.fallbackCandidates,
        totalBytes: dropMatch.fallbackCandidates.reduce((s, c) => s + c.sizeBytes, 0),
        drives: [],
      });
      setSelectedPaths(
        new Set(
          dropMatch.fallbackCandidates
            .filter((c) => c.kind !== "registry" && c.confidence === "high")
            .map((c) => c.path),
        ),
      );
    }
  }, [dropMatch]);

  const selectProgram = async (prog: InstalledProgram) => {
    const seq = ++inspectSeqRef.current;
    setSelected(prog);
    setDetail(null);
    setSelectedPaths(new Set());
    setLoadingDetail(true);
    try {
      const info = await api.inspectProgram(prog);
      // Discard stale responses if user clicked another program while scanning.
      if (inspectSeqRef.current !== seq) return;
      setDetail(info);
      setSelectedPaths(new Set());
    } catch (e) {
      if (inspectSeqRef.current !== seq) return;
      onToast(`Не удалось проанализировать программу: ${String(e)}`);
    } finally {
      if (inspectSeqRef.current === seq) {
        setLoadingDetail(false);
      }
    }
  };

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    const list = programs.filter((p) => {
      if (!q) return true;
      return (
        p.name.toLowerCase().includes(q) ||
        (p.publisher?.toLowerCase().includes(q) ?? false)
      );
    });
    return [...list].sort((a, b) =>
      sortBy === "size"
        ? b.estimatedSizeBytes - a.estimatedSizeBytes
        : a.name.toLowerCase().localeCompare(b.name.toLowerCase()),
    );
  }, [programs, query, sortBy]);

  const fileCandidates = useMemo(
    () => (detail?.candidates ?? []).filter((c) => c.kind !== "registry"),
    [detail],
  );

  const selectedCandidates = useMemo(
    () => fileCandidates.filter((c) => selectedPaths.has(c.path)),
    [fileCandidates, selectedPaths],
  );

  const selectedBytes = useMemo(
    () => selectedCandidates.reduce((s, c) => s + c.sizeBytes, 0),
    [selectedCandidates],
  );

  const toggleCandidate = (path: string) => {
    setSelectedPaths((prev) => {
      const next = new Set(prev);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
  };

  const handleBackup = async () => {
    if (!selected) return;
    const toBackup = fileCandidates
      .filter((c) => c.suggestedBackup || selectedPaths.has(c.path))
      .map((c) => c.path);
    if (toBackup.length === 0) {
      onToast("Выберите хотя бы одну папку с настройками или профилем для копии.");
      return;
    }
    setBackingUp(true);
    try {
      const backup = await api.createAppBackup(selected.name, toBackup);
      onToast(`Резервная копия создана (${formatBytes(backup.totalBytes)})`);
      onChanged();
    } catch (e) {
      onToast(`Ошибка резервной копии: ${String(e)}`);
    } finally {
      setBackingUp(false);
    }
  };

  const handleNativeUninstall = async () => {
    if (!selected?.uninstallString) return;
    setUninstalling(true);
    try {
      const outcome = await api.runUninstaller(selected.id);
      if (outcome.status === "cancelled") {
        onToast(outcome.message);
      } else {
        onToast(`${outcome.message}. Обновляю список остатков…`);
        await loadPrograms();
        await selectProgram(selected);
      }
      onChanged();
    } catch (e) {
      onToast(`Не удалось запустить деинсталлятор: ${String(e)}`);
    } finally {
      setUninstalling(false);
    }
  };

  const handleCleanupLeftovers = async () => {
    setConfirmOpen(false);
    if (!selected || selectedCandidates.length === 0) return;
    try {
      const res = await api.executeCleanup({
        mode: actionMode,
        items: selectedCandidates.map((c) => ({
          path: c.path,
          reason: c.reason,
          source: `Удаление: ${selected.name}`,
          kind: c.isDir ? "folder" : "file",
        })),
      });
      const parts = [
        `${actionMode === "quarantine" ? "В карантин" : "Удалено"}: ${res.succeeded}`,
      ];
      if (res.freedBytes > 0) parts.push(`освобождено ${formatBytes(res.freedBytes)}`);
      if (res.sameVolumeQuarantinedBytes > 0) {
        parts.push(`в карантине на том же диске: ${formatBytes(res.sameVolumeQuarantinedBytes)}`);
      }
      if (res.failed > 0) parts.push(`ошибок: ${res.failed}`);
      onToast(parts.join(" · "));
      await selectProgram(selected);
      onChanged();
    } catch (e) {
      onToast(`Ошибка обработки остатков: ${String(e)}`);
    }
  };

  const confBadge = (c: LeftoverCandidate["confidence"]) => {
    if (c === "high") return <span className="pill pill-ok">{ru.confidence.high}</span>;
    if (c === "medium") return <span className="pill pill-warn">{ru.confidence.medium}</span>;
    return <span className="pill pill-muted">{ru.confidence.low}</span>;
  };

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Программы</h1>
          <p className="page-subtitle">
            Выберите программу из списка или перетащите её ярлык в окно Atlas.
          </p>
        </div>
        <div style={{ display: "flex", gap: 8 }}>
          <button type="button" className="btn" onClick={loadPrograms} disabled={loadingList}>
            <RefreshCw size={15} className={loadingList ? "spin" : ""} /> Обновить
          </button>
          {selected && selected.uninstallString && (
            <button
              type="button"
              className="btn btn-primary"
              onClick={handleNativeUninstall}
              disabled={uninstalling}
            >
              <PackageMinus size={15} className={uninstalling ? "spin" : ""} />
              {uninstalling ? "Удаление…" : "Удалить штатно"}
            </button>
          )}
        </div>
      </header>

      <div className="page-body" style={{ overflow: "hidden", display: "flex", flexDirection: "column", gap: 12 }}>
        {dropMatch && (
          <div
            className="card"
            style={{
              padding: "10px 14px",
              display: "flex",
              alignItems: "center",
              justifyContent: "space-between",
              gap: 12,
              borderColor: "var(--accent)",
            }}
          >
            <div style={{ display: "flex", alignItems: "center", gap: 10, minWidth: 0 }}>
              <Upload size={16} style={{ color: "var(--accent)", flexShrink: 0 }} />
              <div style={{ minWidth: 0 }}>
                <div style={{ fontSize: 13, fontWeight: 600 }}>{dropMatch.note}</div>
                <div className="mono" style={{ fontSize: 11, color: "var(--text-muted)", overflow: "hidden", textOverflow: "ellipsis" }}>
                  {dropMatch.resolvedPath ?? dropMatch.droppedPath}
                </div>
              </div>
            </div>
            <button type="button" className="btn btn-ghost btn-sm" onClick={onClearDropMatch}>
              Скрыть
            </button>
          </div>
        )}

        <div className="split-view">
          {/* Left column: compact programs list */}
          <div className="split-col">
            <div style={{ display: "flex", gap: 8 }}>
              <div style={{ position: "relative", flex: 1 }}>
                <Search
                  size={15}
                  style={{
                    position: "absolute",
                    left: 11,
                    top: "50%",
                    transform: "translateY(-50%)",
                    color: "var(--text-muted)",
                  }}
                />
                <input
                  type="search"
                  className="input"
                  style={{ paddingLeft: 34 }}
                  placeholder={`Поиск (${programs.length})…`}
                  value={query}
                  onChange={(e) => setQuery(e.target.value)}
                />
              </div>
              <button
                type="button"
                className={`btn btn-sm ${sortBy === "size" ? "btn-primary" : ""}`}
                onClick={() => setSortBy(sortBy === "name" ? "size" : "name")}
                title="Переключить сортировку"
              >
                {sortBy === "size" ? "По размеру" : "По имени"}
              </button>
            </div>

            <div className="list-panel scroller" style={{ flex: 1 }}>
              {filtered.length === 0 ? (
                <div className="empty-state">
                  {loadingList ? "Сканирование установленных программ…" : "Программы не найдены."}
                </div>
              ) : (
                filtered.map((prog) => {
                  const isSel = selected?.id === prog.id;
                  return (
                    <button
                      key={prog.id}
                      type="button"
                      className={`list-row ${isSel ? "selected" : ""}`}
                      style={{
                        width: "100%",
                        border: "none",
                        borderBottom: "1px solid rgba(148,163,184,0.08)",
                        background: isSel ? "var(--accent-soft)" : "transparent",
                        textAlign: "left",
                        cursor: "pointer",
                        color: "inherit",
                      }}
                      onClick={() => selectProgram(prog)}
                    >
                      <div className="row-main">
                        <div className="row-title">{prog.name}</div>
                        <div className="row-sub">
                          {prog.publisher ?? "Издатель не указан"}
                          {prog.version ? ` · v${prog.version}` : ""}
                        </div>
                      </div>
                      {prog.estimatedSizeBytes > 0 && (
                        <span className="row-size">{formatBytes(prog.estimatedSizeBytes)}</span>
                      )}
                    </button>
                  );
                })
              )}
            </div>
          </div>

          {/* Right column: program card & leftovers */}
          <div className="split-col">
            {!selected ? (
              <div className="card empty-state" style={{ flex: 1 }}>
                <PackageMinus size={36} style={{ color: "var(--accent)", opacity: 0.75 }} />
                <div style={{ fontWeight: 600, fontSize: 15, color: "var(--text-primary)" }}>
                  Выберите программу
                </div>
                <div style={{ maxWidth: 340 }}>
                  Откроется карточка с найденными папками данных, настройками для резервной копии
                  и распределением по дискам.
                </div>
              </div>
            ) : (
              <div
                className="card scroller"
                style={{ flex: 1, display: "flex", flexDirection: "column", gap: 14 }}
              >
                <div style={{ display: "flex", justifyContent: "space-between", gap: 12 }}>
                  <div style={{ minWidth: 0 }}>
                    <h2 style={{ margin: 0, fontSize: 18, fontWeight: 700 }}>{selected.name}</h2>
                    <div style={{ fontSize: 12.5, color: "var(--text-secondary)", marginTop: 2 }}>
                      {selected.publisher ?? "Неизвестный издатель"}
                      {selected.version ? ` · Версия ${selected.version}` : ""}
                      {selected.installDate ? ` · Установлена ${selected.installDate}` : ""}
                    </div>
                  </div>
                  <div style={{ textAlign: "right", flexShrink: 0 }}>
                    <div style={{ fontSize: 11.5, color: "var(--text-muted)" }}>Найдено файлов</div>
                    <div style={{ fontSize: 17, fontWeight: 700 }} className="tabular">
                      {loadingDetail ? "…" : formatBytes(detail?.totalBytes ?? 0)}
                    </div>
                  </div>
                </div>

                {/* Drives distribution for this program */}
                {detail && detail.drives.length > 0 && (
                  <div style={{ display: "flex", flexWrap: "wrap", gap: 8, alignItems: "center" }}>
                    <span style={{ fontSize: 12, color: "var(--text-muted)" }}>Данные на дисках:</span>
                    {detail.drives.map((d) => (
                      <button
                        key={d.drive}
                        type="button"
                        className="btn btn-sm"
                        onClick={() => onOpenTreemap(d.drive)}
                        title="Открыть этот диск на карте пространства"
                      >
                        <HardDrive size={13} style={{ color: "var(--accent)" }} />
                        {d.drive} · {formatBytes(d.bytes)}
                      </button>
                    ))}
                  </div>
                )}

                {/* Backup & leftover actions */}
                <div style={{ display: "flex", flexWrap: "wrap", gap: 8 }}>
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={handleBackup}
                    disabled={backingUp || fileCandidates.length === 0}
                  >
                    <Shield size={14} style={{ color: "var(--ok)" }} />
                    {backingUp ? "Копирование…" : "Сохранить настройки/копию"}
                  </button>
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={() => {
                      setActionMode("quarantine");
                      setConfirmOpen(true);
                    }}
                    disabled={selectedCandidates.length === 0}
                  >
                    <ArchiveRestore size={14} /> В карантин ({selectedCandidates.length})
                  </button>
                  <button
                    type="button"
                    className="btn btn-danger btn-sm"
                    onClick={() => {
                      setActionMode("delete");
                      setConfirmOpen(true);
                    }}
                    disabled={selectedCandidates.length === 0}
                  >
                    <Trash2 size={14} /> Удалить выбранное
                  </button>
                </div>

                <div style={{ fontSize: 12, color: "var(--text-muted)" }}>
                  Связанные папки и возможные остатки (отметьте нужные — Atlas объясняет каждую связь):
                </div>

                <div className="list-panel">
                  {loadingDetail ? (
                    <div className="empty-state">Поиск связанных папок и настроек…</div>
                  ) : (detail?.candidates.length ?? 0) === 0 ? (
                    <div className="empty-state">Связанных файлов не найдено.</div>
                  ) : (
                    detail!.candidates.map((cand) => {
                      const isReg = cand.kind === "registry";
                      const checked = selectedPaths.has(cand.path);
                      return (
                        <div key={cand.id} className="list-row" style={{ alignItems: "flex-start" }}>
                          {isReg ? (
                            <div style={{ width: 16 }} />
                          ) : (
                            <input
                              type="checkbox"
                              className="checkbox-custom"
                              style={{ marginTop: 3 }}
                              checked={checked}
                              aria-label={`Выбрать ${cand.name}`}
                              onChange={() => toggleCandidate(cand.path)}
                            />
                          )}
                          <div className="row-main">
                            <div style={{ display: "flex", alignItems: "center", gap: 6, flexWrap: "wrap" }}>
                              <span className="row-title">{cand.name}</span>
                              {confBadge(cand.confidence)}
                              {cand.suggestedBackup && (
                                <span className="pill pill-accent">Профиль / сохранения</span>
                              )}
                              {isReg && <span className="pill pill-muted">Реестр (только просмотр)</span>}
                            </div>
                            <div className="row-sub" style={{ whiteSpace: "normal" }}>
                              {cand.reason}
                            </div>
                            <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                              {cand.path}
                            </div>
                          </div>
                          {!isReg && (
                            <div style={{ display: "flex", flexDirection: "column", alignItems: "flex-end", gap: 6 }}>
                              <span className="row-size">{formatBytes(cand.sizeBytes)}</span>
                              <div style={{ display: "flex", gap: 4 }}>
                                {cand.isDir && (
                                  <button
                                    type="button"
                                    className="btn btn-ghost btn-sm"
                                    style={{ padding: "2px 6px" }}
                                    onClick={() => onOpenTreemap(cand.path)}
                                    title="Открыть папку на карте пространства"
                                  >
                                    <HardDrive size={13} />
                                  </button>
                                )}
                                <button
                                  type="button"
                                  className="btn btn-ghost btn-sm"
                                  style={{ padding: "2px 6px" }}
                                  onClick={() => api.revealInExplorer(cand.path)}
                                  title="Показать в Проводнике"
                                >
                                  <FolderOpen size={13} />
                                </button>
                              </div>
                            </div>
                          )}
                        </div>
                      );
                    })
                  )}
                </div>
              </div>
            )}
          </div>
        </div>
      </div>

      <ConfirmDialog
        open={confirmOpen}
        title={`Обработка остатков «${selected?.name ?? ""}»`}
        description="Перед очисткой проверьте список, причины совпадения и освобождаемый объём."
        items={selectedCandidates.map((c) => ({
          name: c.name,
          path: c.path,
          reason: c.reason,
          sizeBytes: c.sizeBytes,
        }))}
        totalBytes={selectedBytes}
        mode={actionMode}
        onModeChange={setActionMode}
        onConfirm={handleCleanupLeftovers}
        onCancel={() => setConfirmOpen(false)}
      />
    </>
  );
}
