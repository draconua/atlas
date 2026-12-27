import { useEffect, useMemo, useState } from "react";
import { RefreshCw, Search, Trash2 } from "lucide-react";
import { api } from "../api";
import { ru } from "../i18n/ru";
import { formatBytes, formatDate } from "../utils/format";
import { ConfirmDialog } from "../components/ConfirmDialog";
import type { JournalEntry } from "../types";

export function JournalView({ onToast }: { onToast: (msg: string) => void }) {
  const [entries, setEntries] = useState<JournalEntry[]>([]);
  const [loading, setLoading] = useState(false);
  const [query, setQuery] = useState("");
  const [category, setCategory] = useState<string>("all");
  const [confirmClear, setConfirmClear] = useState(false);

  const load = async () => {
    setLoading(true);
    try {
      setEntries(await api.listJournal(500));
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    return entries.filter((e) => {
      if (category !== "all" && e.category !== category) return false;
      if (!q) return true;
      return (
        e.action.toLowerCase().includes(q) ||
        (e.target?.toLowerCase().includes(q) ?? false) ||
        e.details.toLowerCase().includes(q)
      );
    });
  }, [entries, query, category]);

  const handleClear = async () => {
    setConfirmClear(false);
    await api.clearJournal();
    setEntries([]);
    onToast("Журнал очищен");
  };

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Журнал</h1>
          <p className="page-subtitle">
            Локальная история действий Atlas (<span className="mono">data/journal.jsonl</span>).
          </p>
        </div>
        <div style={{ display: "flex", gap: 8 }}>
          <button type="button" className="btn" onClick={load} disabled={loading}>
            <RefreshCw size={15} className={loading ? "spin" : ""} /> Обновить
          </button>
          <button
            type="button"
            className="btn btn-danger"
            onClick={() => setConfirmClear(true)}
            disabled={entries.length === 0}
          >
            <Trash2 size={15} /> Очистить
          </button>
        </div>
      </header>

      <div className="page-body scroller" style={{ display: "flex", flexDirection: "column", gap: 14 }}>
        <div style={{ display: "flex", gap: 10, flexWrap: "wrap", alignItems: "center" }}>
          <div style={{ position: "relative", flex: 1, minWidth: 220 }}>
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
              placeholder="Фильтр по действию, пути или причине…"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
            />
          </div>
          <div className="tabs">
            {(["all", "uninstall", "cleanup", "quarantine", "backup", "drivers"] as const).map(
              (cat) => (
                <button
                  key={cat}
                  type="button"
                  className={`tab-btn ${category === cat ? "active" : ""}`}
                  onClick={() => setCategory(cat)}
                >
                  {cat === "all"
                    ? "Все"
                    : ru.journalCategories[cat as keyof typeof ru.journalCategories] ?? cat}
                </button>
              ),
            )}
          </div>
        </div>

        <div className="list-panel">
          {filtered.length === 0 ? (
            <div className="empty-state">Записей пока нет.</div>
          ) : (
            filtered.map((entry) => {
              const catLabel =
                ru.journalCategories[entry.category as keyof typeof ru.journalCategories] ??
                entry.category;
              const pillClass =
                entry.status === "error"
                  ? "pill-danger"
                  : entry.status === "warning"
                    ? "pill-warn"
                    : "pill-ok";
              return (
                <div key={entry.id} className="list-row">
                  <div className="row-main">
                    <div style={{ display: "flex", alignItems: "center", gap: 8 }}>
                      <span className="row-title">{entry.action}</span>
                      <span className={`pill ${pillClass}`}>{catLabel}</span>
                    </div>
                    <div className="row-sub">{entry.details}</div>
                    {entry.target && (
                      <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                        {entry.target}
                      </div>
                    )}
                  </div>
                  {entry.bytesAffected > 0 && (
                    <span className="row-size">{formatBytes(entry.bytesAffected)}</span>
                  )}
                  <span style={{ fontSize: 11.5, color: "var(--text-muted)", whiteSpace: "nowrap" }}>
                    {formatDate(entry.timestamp)}
                  </span>
                </div>
              );
            })
          )}
        </div>
      </div>

      <ConfirmDialog
        open={confirmClear}
        title="Очистить журнал?"
        description="Файл journal.jsonl будет удалён. Файлы в карантине и резервные копии не пострадают."
        items={[]}
        totalBytes={0}
        mode="delete"
        allowModeSwitch={false}
        confirmLabel="Очистить журнал"
        onConfirm={handleClear}
        onCancel={() => setConfirmClear(false)}
      />
    </>
  );
}
