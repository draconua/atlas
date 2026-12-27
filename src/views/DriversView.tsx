import { useEffect, useState } from "react";
import {
  AlertTriangle,
  CheckCircle2,
  Cpu,
  Download,
  FilePlus2,
  RefreshCw,
} from "lucide-react";
import { api } from "../api";
import { formatBytes, formatDate } from "../utils/format";
import { ConfirmDialog } from "../components/ConfirmDialog";
import type {
  DriverCheckResult,
  DriverUpdatesSearchResult,
} from "../types";

interface DriversViewProps {
  initialCheckResult?: DriverCheckResult | null;
  onError: (err: unknown) => void;
  onToast: (msg: string) => void;
}

export function DriversView({ initialCheckResult, onError, onToast }: DriversViewProps) {
  const [tab, setTab] = useState<"errors" | "updates">("errors");
  const [result, setResult] = useState<DriverCheckResult | null>(initialCheckResult ?? null);
  const [loading, setLoading] = useState(false);

  const [updatesRes, setUpdatesRes] = useState<DriverUpdatesSearchResult | null>(null);
  const [searchingUpdates, setSearchingUpdates] = useState(false);
  const [selectedUpdateIds, setSelectedUpdateIds] = useState<Set<string>>(new Set());
  const [installing, setInstalling] = useState(false);
  const [confirmInstallOpen, setConfirmInstallOpen] = useState(false);

  useEffect(() => {
    if (initialCheckResult) setResult(initialCheckResult);
  }, [initialCheckResult]);

  const runCheck = async () => {
    setLoading(true);
    try {
      const res = await api.checkDrivers();
      setResult(res);
      if (res.warning) {
        onToast(res.warning);
      } else if (res.issueCount === 0) {
        onToast(`Проверено устройств: ${res.totalDevices}. Проблемных драйверов не найдено.`);
      } else {
        onToast(`Найдено устройств с ошибками: ${res.issueCount}`);
      }
    } catch (e) {
      onError(e);
    } finally {
      setLoading(false);
    }
  };

  const handleRescanDevices = async () => {
    setLoading(true);
    try {
      const msg = await api.rescanPnpDevices();
      onToast(msg);
      await runCheck();
    } catch (e) {
      onError(e);
      setLoading(false);
    }
  };

  const handleSearchUpdates = async (silent = false) => {
    setSearchingUpdates(true);
    try {
      const res = await api.searchDriverUpdates();
      setUpdatesRes(res);
      setSelectedUpdateIds(new Set());
      if (silent) return;
      if (res.warning) {
        onToast(res.warning);
      } else if (res.updates.length === 0) {
        onToast("Новых официальных обновлений драйверов не найдено.");
      } else {
        onToast(`Найдено обновлений драйверов: ${res.updates.length}`);
      }
    } catch (e) {
      if (!silent) onError(e);
    } finally {
      setSearchingUpdates(false);
    }
  };

  const toggleUpdate = (id: string) => {
    setSelectedUpdateIds((prev) => {
      const next = new Set(prev);
      if (next.has(id)) next.delete(id);
      else next.add(id);
      return next;
    });
  };

  const handleInstallSelected = async () => {
    setConfirmInstallOpen(false);
    const ids = Array.from(selectedUpdateIds);
    if (ids.length === 0) return;
    setInstalling(true);
    try {
      const res = await api.installDriverUpdates(ids);
      const summary = `Установлено: ${res.installed}, ошибок: ${res.failed}${
        res.rebootRequired ? ". Требуется перезагрузка Windows." : ""
      }`;
      onToast(summary);
      await handleSearchUpdates(true);
    } catch (e) {
      onError(e);
    } finally {
      setInstalling(false);
    }
  };

  const handleInstallFromInf = async () => {
    try {
      const infPath = await api.pickInfFile();
      if (!infPath) return;
      setInstalling(true);
      const msg = await api.installDriverFromInf(infPath);
      onToast(msg);
      await runCheck();
    } catch (e) {
      onError(e);
    } finally {
      setInstalling(false);
    }
  };

  const selectedUpdates = (updatesRes?.updates ?? []).filter((u) =>
    selectedUpdateIds.has(u.id),
  );
  const selectedUpdatesBytes = selectedUpdates.reduce((s, u) => s + u.sizeBytes, 0);

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Драйверы</h1>
          <p className="page-subtitle">
            Проверка ошибок устройств и обновление драйверов через официальный Центр обновления Windows или файл .inf.
          </p>
        </div>
        <div style={{ display: "flex", gap: 8 }}>
          {tab === "errors" ? (
            <>
              <button type="button" className="btn" onClick={handleRescanDevices} disabled={loading}>
                Опросить устройства
              </button>
              <button type="button" className="btn btn-primary" onClick={runCheck} disabled={loading}>
                <RefreshCw size={15} className={loading ? "spin" : ""} /> Проверить ошибки
              </button>
            </>
          ) : (
            <>
              <button
                type="button"
                className="btn"
                onClick={handleInstallFromInf}
                disabled={installing}
              >
                <FilePlus2 size={15} /> Из файла .inf
              </button>
              <button
                type="button"
                className="btn btn-primary"
                onClick={() => handleSearchUpdates(false)}
                disabled={searchingUpdates || installing}
              >
                <RefreshCw size={15} className={searchingUpdates ? "spin" : ""} />
                {searchingUpdates ? "Ищу обновления…" : "Найти обновления"}
              </button>
            </>
          )}
        </div>
      </header>

      <div className="page-body scroller" style={{ display: "flex", flexDirection: "column", gap: 14 }}>
        <div style={{ display: "flex", justifyContent: "space-between", alignItems: "center", gap: 10, flexWrap: "wrap" }}>
          <div className="tabs">
            <button
              type="button"
              className={`tab-btn ${tab === "errors" ? "active" : ""}`}
              onClick={() => setTab("errors")}
            >
              Ошибки устройств {result && result.issueCount > 0 ? `(${result.issueCount})` : ""}
            </button>
            <button
              type="button"
              className={`tab-btn ${tab === "updates" ? "active" : ""}`}
              onClick={() => setTab("updates")}
            >
              Обновления драйверов{" "}
              {updatesRes && updatesRes.updates.length > 0 ? `(${updatesRes.updates.length})` : ""}
            </button>
          </div>

          {tab === "updates" && selectedUpdates.length > 0 && (
            <button
              type="button"
              className="btn btn-primary btn-sm"
              disabled={installing}
              onClick={() => setConfirmInstallOpen(true)}
            >
              <Download size={14} className={installing ? "spin" : ""} />
              {installing
                ? "Установка…"
                : `Установить выбранные (${selectedUpdates.length})`}
            </button>
          )}
        </div>

        {tab === "errors" ? (
          !result ? (
            <div className="card empty-state">
              <Cpu size={34} style={{ color: "var(--accent)", opacity: 0.8 }} />
              <div style={{ fontWeight: 600, fontSize: 15, color: "var(--text-primary)" }}>
                Проверка выполняется только вручную
              </div>
              <div style={{ maxWidth: 460 }}>
                Atlas проверит список устройств Windows и покажет только те, у которых есть ошибка
                или не установлен драйвер.
              </div>
            </div>
          ) : (
            <>
              <div className="grid-3">
                <div className="stat-card">
                  <span className="stat-label">Всего устройств</span>
                  <span className="stat-value">{result.totalDevices}</span>
                  <span className="stat-hint">Проверено: {formatDate(result.checkedAt)}</span>
                </div>
                <div className="stat-card">
                  <span className="stat-label">С проблемами</span>
                  <span
                    className="stat-value"
                    style={{ color: result.issueCount > 0 ? "var(--danger)" : "var(--ok)" }}
                  >
                    {result.issueCount}
                  </span>
                  <span className="stat-hint">Ошибки или отсутствует драйвер</span>
                </div>
                <div className="stat-card">
                  <span className="stat-label">Статус</span>
                  <span className="stat-value" style={{ fontSize: 16, marginTop: 4 }}>
                    {result.warning
                      ? "Ограничение"
                      : result.issueCount === 0
                        ? "Всё в порядке"
                        : "Требуется внимание"}
                  </span>
                  <span className="stat-hint">
                    {result.warning ?? "Результат записан в журнал"}
                  </span>
                </div>
              </div>

              {result.warning && (
                <div className="card" style={{ borderColor: "var(--warn)", color: "var(--warn)" }}>
                  {result.warning}
                </div>
              )}

              {result.issues.length === 0 && !result.warning ? (
                <div className="card empty-state">
                  <CheckCircle2 size={34} style={{ color: "var(--ok)" }} />
                  <div style={{ fontWeight: 600, color: "var(--text-primary)" }}>
                    Проблем с драйверами не обнаружено
                  </div>
                  <div>Все активные устройства работают нормально.</div>
                </div>
              ) : (
                <div className="list-panel">
                  {result.issues.map((issue) => (
                    <div key={issue.instanceId} className="list-row">
                      <AlertTriangle size={18} style={{ color: "var(--danger)", flexShrink: 0 }} />
                      <div className="row-main">
                        <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                          <span className="row-title">{issue.name}</span>
                          <span className="pill pill-danger">Код {issue.errorCode}</span>
                          <span className="pill pill-muted">{issue.class}</span>
                        </div>
                        <div className="row-sub" style={{ color: "var(--text-primary)" }}>
                          {issue.errorDescription}
                        </div>
                        <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                          {issue.manufacturer ? `${issue.manufacturer} · ` : ""}
                          {issue.instanceId}
                        </div>
                      </div>
                      <span className="pill pill-warn">{issue.status}</span>
                    </div>
                  ))}
                </div>
              )}
            </>
          )
        ) : !updatesRes ? (
          <div className="card empty-state">
            <Download size={34} style={{ color: "var(--accent)", opacity: 0.8 }} />
            <div style={{ fontWeight: 600, fontSize: 15, color: "var(--text-primary)" }}>
              Безопасное обновление драйверов
            </div>
            <div style={{ maxWidth: 480 }}>
              Atlas ищет обновления только через официальный Центр обновления Windows — никаких
              сторонних сборок и подозрительных сайтов. Если у вас уже скачан официальный драйвер
              в виде файла <span className="mono">.inf</span>, его можно установить кнопкой сверху.
            </div>
          </div>
        ) : updatesRes.warning ? (
          <div className="card" style={{ borderColor: "var(--warn)", color: "var(--warn)" }}>
            {updatesRes.warning}
          </div>
        ) : updatesRes.updates.length === 0 ? (
          <div className="card empty-state">
            <CheckCircle2 size={34} style={{ color: "var(--ok)" }} />
            <div style={{ fontWeight: 600, color: "var(--text-primary)" }}>
              Все доступные драйверы актуальны
            </div>
            <div>Проверено: {formatDate(updatesRes.checkedAt)}</div>
          </div>
        ) : (
          <div className="list-panel">
            {updatesRes.updates.map((upd) => {
              const checked = selectedUpdateIds.has(upd.id);
              return (
                <div key={upd.id} className={`list-row ${checked ? "selected" : ""}`}>
                  <input
                    type="checkbox"
                    className="checkbox-custom"
                    checked={checked}
                    aria-label={`Выбрать ${upd.title}`}
                    onChange={() => toggleUpdate(upd.id)}
                  />
                  <div className="row-main">
                    <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                      <span className="row-title">{upd.title}</span>
                      {upd.driverClass && <span className="pill pill-muted">{upd.driverClass}</span>}
                      {upd.rebootRequired && (
                        <span className="pill pill-warn">Потребуется перезагрузка</span>
                      )}
                    </div>
                    <div className="row-sub">
                      {upd.driverProvider ? `${upd.driverProvider} · ` : ""}
                      {upd.driverModel ? `${upd.driverModel} · ` : ""}
                      {upd.driverVerDate ? `Дата драйвера: ${upd.driverVerDate}` : "Официальный пакет Windows Update"}
                    </div>
                  </div>
                  {upd.sizeBytes > 0 && (
                    <span className="row-size">{formatBytes(upd.sizeBytes)}</span>
                  )}
                </div>
              );
            })}
          </div>
        )}
      </div>

      <ConfirmDialog
        open={confirmInstallOpen}
        title="Установить обновления драйверов?"
        description="Пакеты будут скачаны и установлены через официальный Центр обновления Windows. Для этого могут понадобиться права администратора."
        items={selectedUpdates.map((u) => ({
          name: u.title,
          path: u.driverProvider ?? "Windows Update",
          reason: u.driverModel ?? u.driverClass ?? "Официальное обновление драйвера",
          sizeBytes: u.sizeBytes,
        }))}
        totalBytes={selectedUpdatesBytes}
        mode="quarantine"
        allowModeSwitch={false}
        confirmLabel="Установить драйверы"
        onConfirm={handleInstallSelected}
        onCancel={() => setConfirmInstallOpen(false)}
      />
    </>
  );
}
