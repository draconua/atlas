import { useEffect, useState } from "react";
import { ArchiveRestore, FolderOpen, RotateCcw, Shield, Trash2 } from "lucide-react";
import { api } from "../api";
import { formatBytes, formatDate } from "../utils/format";
import { ConfirmDialog } from "../components/ConfirmDialog";
import type { BackupItem, QuarantineItem } from "../types";

interface QuarantineViewProps {
  onChanged: () => void;
  onToast: (msg: string) => void;
}

export function QuarantineView({ onChanged, onToast }: QuarantineViewProps) {
  const [tab, setTab] = useState<"quarantine" | "backups">("quarantine");
  const [items, setItems] = useState<QuarantineItem[]>([]);
  const [backups, setBackups] = useState<BackupItem[]>([]);
  const [loading, setLoading] = useState(false);
  const [pendingDelete, setPendingDelete] = useState<QuarantineItem | null>(null);

  const load = async () => {
    setLoading(true);
    try {
      const [q, b] = await Promise.all([api.listQuarantine(), api.listBackups()]);
      setItems(q);
      setBackups(b);
    } catch (e) {
      onToast(`Ошибка чтения карантина или копий: ${String(e)}`);
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  const handleRestore = async (item: QuarantineItem) => {
    try {
      const restored = await api.restoreQuarantine(item.id);
      onToast(`Восстановлено: ${restored}`);
      await load();
      onChanged();
    } catch (e) {
      onToast(`Не удалось восстановить: ${String(e)}`);
    }
  };

  const handleDeleteConfirmed = async () => {
    if (!pendingDelete) return;
    const item = pendingDelete;
    setPendingDelete(null);
    try {
      const freed = await api.deleteQuarantine(item.id);
      onToast(`Удалено из карантина навсегда (${formatBytes(freed)})`);
      await load();
      onChanged();
    } catch (e) {
      onToast(`Ошибка удаления: ${String(e)}`);
    }
  };

  const totalQuarantine = items.reduce((s, i) => s + i.sizeBytes, 0);
  const totalBackups = backups.reduce((s, i) => s + i.totalBytes, 0);

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Карантин и копии</h1>
          <p className="page-subtitle">
            Сомнительные остатки можно восстановить на исходное место или удалить окончательно.
          </p>
        </div>
        <div className="tabs">
          <button
            type="button"
            className={`tab-btn ${tab === "quarantine" ? "active" : ""}`}
            onClick={() => setTab("quarantine")}
          >
            <ArchiveRestore size={14} /> Карантин ({items.length}) · {formatBytes(totalQuarantine)}
          </button>
          <button
            type="button"
            className={`tab-btn ${tab === "backups" ? "active" : ""}`}
            onClick={() => setTab("backups")}
          >
            <Shield size={14} /> Резервные копии ({backups.length}) · {formatBytes(totalBackups)}
          </button>
        </div>
      </header>

      <div className="page-body scroller">
        {tab === "quarantine" ? (
          items.length === 0 ? (
            <div className="card empty-state">
              <ArchiveRestore size={34} style={{ color: "var(--accent)", opacity: 0.75 }} />
              <div style={{ fontWeight: 600, color: "var(--text-primary)" }}>
                {loading ? "Загрузка…" : "Карантин пуст"}
              </div>
              <div>
                Когда вы помещаете файлы в карантин, они сохраняются в папке{" "}
                <span className="mono">data/quarantine</span> с возможностью возврата.
              </div>
            </div>
          ) : (
            <div className="list-panel">
              {items.map((item) => (
                <div key={item.id} className="list-row">
                  <div className="row-main">
                    <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
                      <span className="row-title">{item.name}</span>
                      <span className="pill pill-muted">{item.isDir ? "Папка" : "Файл"}</span>
                      <span className="pill pill-warn">{item.source}</span>
                    </div>
                    <div className="row-sub">{item.reason}</div>
                    <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                      Исходный путь: {item.originalPath} · {formatDate(item.quarantinedAt)}
                    </div>
                  </div>
                  <div className="row-size">{formatBytes(item.sizeBytes)}</div>
                  <button type="button" className="btn btn-sm" onClick={() => handleRestore(item)}>
                    <RotateCcw size={13} /> Восстановить
                  </button>
                  <button
                    type="button"
                    className="btn btn-danger btn-sm"
                    onClick={() => setPendingDelete(item)}
                  >
                    <Trash2 size={13} /> Удалить
                  </button>
                </div>
              ))}
            </div>
          )
        ) : backups.length === 0 ? (
          <div className="card empty-state">
            <Shield size={34} style={{ color: "var(--ok)", opacity: 0.75 }} />
            <div style={{ fontWeight: 600, color: "var(--text-primary)" }}>
              Резервных копий пока нет
            </div>
            <div>
              Перед удалением программы можно заранее сохранить её настройки, профили и сохранения.
            </div>
          </div>
        ) : (
          <div className="list-panel">
            {backups.map((b) => (
              <div key={b.id} className="list-row">
                <div className="row-main">
                  <div className="row-title">{b.appName}</div>
                  <div className="row-sub">
                    Объектов: {b.entries.length} · Создано: {formatDate(b.createdAt)}
                  </div>
                  <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                    {b.backupPath}
                  </div>
                </div>
                <div className="row-size">{formatBytes(b.totalBytes)}</div>
                <button
                  type="button"
                  className="btn btn-sm"
                  onClick={() => api.revealInExplorer(b.backupPath)}
                >
                  <FolderOpen size={13} /> Открыть
                </button>
              </div>
            ))}
          </div>
        )}
      </div>

      <ConfirmDialog
        open={pendingDelete !== null}
        title="Удалить из карантина навсегда?"
        description="Это окончательно сотрёт выбранный элемент из папки data/quarantine."
        items={
          pendingDelete
            ? [
                {
                  name: pendingDelete.name,
                  path: pendingDelete.originalPath,
                  reason: pendingDelete.reason,
                  sizeBytes: pendingDelete.sizeBytes,
                },
              ]
            : []
        }
        totalBytes={pendingDelete?.sizeBytes ?? 0}
        mode="delete"
        allowModeSwitch={false}
        confirmLabel="Удалить навсегда"
        onConfirm={handleDeleteConfirmed}
        onCancel={() => setPendingDelete(null)}
      />
    </>
  );
}
