import { useEffect, useMemo, useState } from "react";
import { FolderOpen, RefreshCw, Search } from "lucide-react";
import { api } from "../api";
import type { StartupEntry } from "../types";

interface StartupViewProps {
  onError: (err: unknown) => void;
  onToast: (msg: string) => void;
}

export function StartupView({ onError, onToast }: StartupViewProps) {
  const [entries, setEntries] = useState<StartupEntry[]>([]);
  const [loading, setLoading] = useState(false);
  const [togglingId, setTogglingId] = useState<string | null>(null);
  const [query, setQuery] = useState("");
  const [scope, setScope] = useState<"all" | "user" | "system">("all");

  const load = async () => {
    setLoading(true);
    try {
      const data = await api.listStartup();
      setEntries(data);
    } catch (e) {
      onError(e);
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  const handleToggle = async (entry: StartupEntry) => {
    if (!entry.canToggle) return;
    setTogglingId(entry.id);
    const nextEnabled = !entry.enabled;
    try {
      await api.setStartupEnabled(entry.id, nextEnabled);
      setEntries((prev) =>
        prev.map((e) => (e.id === entry.id ? { ...e, enabled: nextEnabled } : e)),
      );
      onToast(
        nextEnabled
          ? `«${entry.name}» снова включено в автозагрузке`
          : `«${entry.name}» отключено в автозагрузке (можно вернуть в любой момент)`,
      );
    } catch (e) {
      onError(e);
    } finally {
      setTogglingId(null);
    }
  };

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    return entries.filter((item) => {
      if (scope !== "all" && item.scope !== scope) return false;
      if (!q) return true;
      return (
        item.name.toLowerCase().includes(q) ||
        item.command.toLowerCase().includes(q) ||
        item.location.toLowerCase().includes(q)
      );
    });
  }, [entries, query, scope]);

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Автозагрузка</h1>
          <p className="page-subtitle">
            Выключайте и включайте программы одним переключателем — безопасно и обратимо, как в Диспетчере задач Windows.
          </p>
        </div>
        <button type="button" className="btn btn-primary" onClick={load} disabled={loading}>
          <RefreshCw size={15} className={loading ? "spin" : ""} /> Обновить список
        </button>
      </header>

      <div className="page-body scroller" style={{ display: "flex", flexDirection: "column", gap: 14 }}>
        <div style={{ display: "flex", gap: 10, alignItems: "center", flexWrap: "wrap" }}>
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
              placeholder="Поиск по имени или пути…"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
            />
          </div>

          <div className="tabs">
            {(
              [
                ["all", `Все (${entries.length})`],
                ["user", "Пользователь"],
                ["system", "Система"],
              ] as const
            ).map(([id, label]) => (
              <button
                key={id}
                type="button"
                className={`tab-btn ${scope === id ? "active" : ""}`}
                onClick={() => setScope(id)}
              >
                {label}
              </button>
            ))}
          </div>
        </div>

        <div className="list-panel">
          {filtered.length === 0 ? (
            <div className="empty-state">
              <div>{loading ? "Чтение автозагрузки…" : "Ничего не найдено."}</div>
            </div>
          ) : (
            filtered.map((entry) => (
              <div key={entry.id} className="list-row">
                <button
                  type="button"
                  role="switch"
                  aria-checked={entry.enabled}
                  aria-label={`${entry.enabled ? "Отключить" : "Включить"} ${entry.name}`}
                  className={`switch-btn ${entry.enabled ? "on" : ""}`}
                  disabled={!entry.canToggle || togglingId === entry.id}
                  onClick={() => handleToggle(entry)}
                  title={
                    entry.canToggle
                      ? entry.enabled
                        ? "Отключить запуск с Windows"
                        : "Включить запуск с Windows"
                      : "Одноразовый запуск — переключение недоступно"
                  }
                />
                <div className="row-main">
                  <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                    <span className="row-title">{entry.name}</span>
                    <span className={`pill ${entry.enabled ? "pill-ok" : "pill-muted"}`}>
                      {entry.enabled ? "Включено" : "Отключено"}
                    </span>
                    <span className="pill pill-muted">
                      {entry.scope === "user" ? "Пользователь" : "Система"}
                    </span>
                  </div>
                  <div className="row-sub mono">{entry.command}</div>
                  <div className="row-sub" style={{ color: "var(--text-muted)" }}>
                    Источник: {entry.location}
                  </div>
                </div>
                {entry.targetPath && (
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={() => api.revealInExplorer(entry.targetPath!)}
                  >
                    <FolderOpen size={13} /> В Проводнике
                  </button>
                )}
              </div>
            ))
          )}
        </div>
      </div>
    </>
  );
}
