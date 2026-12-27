import {
  ArchiveRestore,
  Cpu,
  FolderOpen,
  HardDrive,
  Link2Off,
  PackageMinus,
  Power,
  RefreshCw,
  ScrollText,
  Sparkles,
  Zap,
} from "lucide-react";
import { api } from "../api";
import { formatBytes, formatDate } from "../utils/format";
import type { OverviewStats, SectionId, SmartScanSummary } from "../types";

interface OverviewViewProps {
  stats: OverviewStats | null;
  loading: boolean;
  smartScan: SmartScanSummary | null;
  smartScanning: boolean;
  onRunSmartScan: () => void;
  onRefresh: () => void;
  onNavigate: (section: SectionId) => void;
  onOpenCleanupTab: (tab: "temp_cache" | "app_caches" | "installers" | "shortcuts") => void;
  onOpenTreemap: (path?: string) => void;
}

export function OverviewView({
  stats,
  loading,
  smartScan,
  smartScanning,
  onRunSmartScan,
  onRefresh,
  onNavigate,
  onOpenCleanupTab,
  onOpenTreemap,
}: OverviewViewProps) {
  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Обзор</h1>
          <p className="page-subtitle">
            Всё необходимое в одном окне: программы, место на дисках, очистка и состояние системы.
          </p>
        </div>
        <div style={{ display: "flex", gap: 8 }}>
          <button type="button" className="btn" onClick={onRefresh} disabled={loading}>
            <RefreshCw size={15} className={loading ? "spin" : ""} /> Обновить
          </button>
          <button type="button" className="btn" onClick={() => onOpenTreemap()}>
            <HardDrive size={15} /> Карта пространства
          </button>
          <button
            type="button"
            className="btn btn-primary"
            onClick={onRunSmartScan}
            disabled={smartScanning}
          >
            <Zap size={15} className={smartScanning ? "spin" : ""} />
            {smartScanning ? "Проверяю…" : "Умная проверка"}
          </button>
        </div>
      </header>

      <div className="page-body scroller" style={{ display: "flex", flexDirection: "column", gap: 18 }}>
        {/* Summary stats */}
        <section className="grid-4" aria-label="Сводка">
          <div className="stat-card">
            <span className="stat-label">Установлено программ</span>
            <span className="stat-value">{stats?.programCount ?? "—"}</span>
            <button
              type="button"
              className="btn btn-ghost btn-sm"
              style={{ alignSelf: "flex-start", paddingLeft: 0 }}
              onClick={() => onNavigate("programs")}
            >
              <PackageMinus size={13} /> Открыть список
            </button>
          </div>
          <div className="stat-card">
            <span className="stat-label">В автозагрузке</span>
            <span className="stat-value">{stats?.startupCount ?? "—"}</span>
            <button
              type="button"
              className="btn btn-ghost btn-sm"
              style={{ alignSelf: "flex-start", paddingLeft: 0 }}
              onClick={() => onNavigate("startup")}
            >
              <Power size={13} /> Настроить
            </button>
          </div>
          <div className="stat-card">
            <span className="stat-label">В карантине</span>
            <span className="stat-value">{stats?.portable.quarantineCount ?? 0}</span>
            <span className="stat-hint">
              {formatBytes(stats?.portable.quarantineBytes ?? 0)}
            </span>
          </div>
          <div className="stat-card">
            <span className="stat-label">Резервные копии</span>
            <span className="stat-value">{stats?.portable.backupCount ?? 0}</span>
            <span className="stat-hint">
              {formatBytes(stats?.portable.backupBytes ?? 0)}
            </span>
          </div>
        </section>

        {/* Smart scan results (read-only summary, never deletes automatically) */}
        {smartScan && (
          <section className="card" style={{ borderColor: "color-mix(in srgb, var(--accent) 45%, transparent)" }}>
            <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", marginBottom: 12 }}>
              <div>
                <h2 style={{ margin: 0, fontSize: 15, fontWeight: 700 }}>
                  Итог умной проверки
                </h2>
                <div style={{ fontSize: 12, color: "var(--text-secondary)", marginTop: 2 }}>
                  Ничего не удалено — нажмите на карточку, чтобы спокойно посмотреть и выбрать нужное ({Math.round(smartScan.durationMs / 100) / 10} сек).
                </div>
              </div>
            </div>
            <div className="smart-grid">
              <button type="button" className="smart-card" onClick={() => onOpenCleanupTab("temp_cache")}>
                <Sparkles size={15} style={{ color: "#60a5fa" }} />
                <div style={{ fontSize: 12, color: "var(--text-muted)" }}>Временные файлы</div>
                <div style={{ fontSize: 16, fontWeight: 700 }} className="tabular">
                  {formatBytes(smartScan.tempCacheBytes)}
                </div>
                <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>
                  Объектов: {smartScan.tempCacheCount}
                </div>
              </button>

              <button type="button" className="smart-card" onClick={() => onOpenCleanupTab("app_caches")}>
                <ArchiveRestore size={15} style={{ color: "#2dd4bf" }} />
                <div style={{ fontSize: 12, color: "var(--text-muted)" }}>Кэши программ</div>
                <div style={{ fontSize: 16, fontWeight: 700 }} className="tabular">
                  {formatBytes(smartScan.appCacheBytes)}
                </div>
                <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>
                  Найдено: {smartScan.appCacheCount}
                </div>
              </button>

              <button type="button" className="smart-card" onClick={() => onOpenCleanupTab("installers")}>
                <PackageMinus size={15} style={{ color: "#fbbf24" }} />
                <div style={{ fontSize: 12, color: "var(--text-muted)" }}>Установщики</div>
                <div style={{ fontSize: 16, fontWeight: 700 }} className="tabular">
                  {formatBytes(smartScan.installersBytes)}
                </div>
                <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>
                  Файлов: {smartScan.installersCount}
                </div>
              </button>

              <button type="button" className="smart-card" onClick={() => onOpenCleanupTab("shortcuts")}>
                <Link2Off size={15} style={{ color: "#c084fc" }} />
                <div style={{ fontSize: 12, color: "var(--text-muted)" }}>Битые ярлыки</div>
                <div style={{ fontSize: 16, fontWeight: 700 }} className="tabular">
                  {smartScan.shortcutsCount} шт.
                </div>
                <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>
                  Ведут в пустоту
                </div>
              </button>

              <button type="button" className="smart-card" onClick={() => onNavigate("drivers")}>
                <Cpu
                  size={15}
                  style={{ color: smartScan.driverIssueCount > 0 ? "var(--danger)" : "var(--ok)" }}
                />
                <div style={{ fontSize: 12, color: "var(--text-muted)" }}>Драйверы</div>
                <div style={{ fontSize: 16, fontWeight: 700 }} className="tabular">
                  {smartScan.driverIssueCount > 0 ? `${smartScan.driverIssueCount} проб.` : "В порядке"}
                </div>
                <div style={{ fontSize: 11.5, color: "var(--text-secondary)" }}>
                  Открыть проверку
                </div>
              </button>
            </div>
          </section>
        )}

        {/* Drives */}
        <section>
          <div
            style={{
              display: "flex",
              alignItems: "center",
              justifyContent: "space-between",
              marginBottom: 10,
            }}
          >
            <h2 style={{ margin: 0, fontSize: 15, fontWeight: 700 }}>Диски</h2>
            <span style={{ fontSize: 12, color: "var(--text-muted)" }}>
              Нажмите на диск, чтобы открыть карту пространства в отдельном окне
            </span>
          </div>
          <div className="grid-2">
            {(stats?.drives ?? []).map((drive) => {
              const pct = drive.totalBytes > 0 ? (drive.usedBytes / drive.totalBytes) * 100 : 0;
              return (
                <button
                  key={drive.root}
                  type="button"
                  className="card"
                  style={{
                    textAlign: "left",
                    cursor: "pointer",
                    transition: "border-color 140ms ease, background-color 140ms ease",
                  }}
                  onClick={() => onOpenTreemap(drive.root)}
                >
                  <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between" }}>
                    <div style={{ display: "flex", alignItems: "center", gap: 10 }}>
                      <HardDrive size={18} style={{ color: "var(--accent)" }} />
                      <div>
                        <div style={{ fontWeight: 700, fontSize: 14.5 }}>
                          {drive.label} ({drive.root})
                        </div>
                        <div style={{ fontSize: 12, color: "var(--text-secondary)" }}>
                          Свободно {formatBytes(drive.freeBytes)} из {formatBytes(drive.totalBytes)}
                        </div>
                      </div>
                    </div>
                    <span className="pill pill-accent tabular">{pct.toFixed(0)}%</span>
                  </div>
                  <div className="disk-bar">
                    <div className="disk-bar-fill" style={{ width: `${Math.min(100, pct)}%` }} />
                  </div>
                </button>
              );
            })}
          </div>
        </section>

        {/* Quick actions + portable info */}
        <section className="grid-2">
          <div className="card" style={{ display: "flex", flexDirection: "column", gap: 10 }}>
            <h2 style={{ margin: 0, fontSize: 15, fontWeight: 700 }}>Быстрые действия</h2>
            <div style={{ display: "flex", flexWrap: "wrap", gap: 8 }}>
              <button type="button" className="btn" onClick={() => onOpenCleanupTab("app_caches")}>
                <Sparkles size={15} /> Кэши Telegram, Discord, Steam
              </button>
              <button type="button" className="btn" onClick={() => onNavigate("programs")}>
                <PackageMinus size={15} /> Удалить программу
              </button>
              <button type="button" className="btn" onClick={() => onNavigate("drivers")}>
                <Cpu size={15} /> Обновить драйверы
              </button>
            </div>
            <div style={{ fontSize: 12, color: "var(--text-muted)", marginTop: 4 }}>
              Совет: можно просто перетащить ярлык программы прямо в окно Atlas.
            </div>
          </div>

          <div className="card" style={{ display: "flex", flexDirection: "column", gap: 8 }}>
            <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between" }}>
              <h2 style={{ margin: 0, fontSize: 15, fontWeight: 700 }}>Портативная папка</h2>
              {stats?.portable.dataDir && (
                <button
                  type="button"
                  className="btn btn-sm"
                  onClick={() => api.revealInExplorer(stats.portable.dataDir)}
                >
                  <FolderOpen size={13} /> Открыть
                </button>
              )}
            </div>
            <div className="mono" style={{ color: "var(--text-secondary)", wordBreak: "break-all" }}>
              {stats?.portable.dataDir ?? "—"}
            </div>
            <div style={{ fontSize: 12, color: "var(--text-muted)" }}>
              Все настройки, журнал, карантин и резервные копии хранятся здесь.
              Чтобы убрать Atlas, достаточно удалить его папку.
            </div>
          </div>
        </section>

        {/* Recent journal */}
        <section>
          <div
            style={{
              display: "flex",
              alignItems: "center",
              justifyContent: "space-between",
              marginBottom: 10,
            }}
          >
            <h2 style={{ margin: 0, fontSize: 15, fontWeight: 700 }}>Последние действия</h2>
            <button
              type="button"
              className="btn btn-ghost btn-sm"
              onClick={() => onNavigate("journal")}
            >
              <ScrollText size={13} /> Весь журнал
            </button>
          </div>
          {stats && stats.lastJournal.length > 0 ? (
            <div className="list-panel">
              {stats.lastJournal.map((entry) => (
                <div key={entry.id} className="list-row">
                  <div className="row-main">
                    <div className="row-title">{entry.action}</div>
                    <div className="row-sub">
                      {entry.target ? `${entry.target} · ` : ""}
                      {entry.details}
                    </div>
                  </div>
                  {entry.bytesAffected > 0 && (
                    <span className="row-size">{formatBytes(entry.bytesAffected)}</span>
                  )}
                  <span style={{ fontSize: 11.5, color: "var(--text-muted)", whiteSpace: "nowrap" }}>
                    {formatDate(entry.timestamp)}
                  </span>
                </div>
              ))}
            </div>
          ) : (
            <div className="card" style={{ color: "var(--text-muted)", fontSize: 13 }}>
              Журнал пока пуст. Здесь будут фиксироваться все удаления, резервные копии и проверки.
            </div>
          )}
        </section>
      </div>
    </>
  );
}
