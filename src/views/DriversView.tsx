import { useState } from "react";
import { AlertTriangle, CheckCircle2, Cpu, RefreshCw } from "lucide-react";
import { api } from "../api";
import { formatDate } from "../utils/format";
import type { DriverCheckResult } from "../types";

export function DriversView({ onToast }: { onToast: (msg: string) => void }) {
  const [result, setResult] = useState<DriverCheckResult | null>(null);
  const [loading, setLoading] = useState(false);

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
      onToast(`Ошибка проверки драйверов: ${String(e)}`);
    } finally {
      setLoading(false);
    }
  };

  return (
    <>
      <header className="page-header">
        <div>
          <h1 className="page-title">Драйверы</h1>
          <p className="page-subtitle">
            Ручная проверка устройств Windows на ошибки или отсутствующие драйверы.
          </p>
        </div>
        <button type="button" className="btn btn-primary" onClick={runCheck} disabled={loading}>
          <RefreshCw size={15} className={loading ? "spin" : ""} /> Проверить устройства
        </button>
      </header>

      <div className="page-body scroller" style={{ display: "flex", flexDirection: "column", gap: 14 }}>
        {!result ? (
          <div className="card empty-state">
            <Cpu size={34} style={{ color: "var(--accent)", opacity: 0.8 }} />
            <div style={{ fontWeight: 600, fontSize: 15, color: "var(--text-primary)" }}>
              Проверка выполняется только вручную
            </div>
            <div style={{ maxWidth: 460 }}>
              Atlas опросит список PnP-устройств Windows и покажет только те, у которых есть
              код ошибки или отсутствует драйвер. Ничего не загружается и не меняется автоматически.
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
                  {result.warning ? "Ограничение" : result.issueCount === 0 ? "Всё в порядке" : "Требуется внимание"}
                </span>
                <span className="stat-hint">
                  {result.warning ?? "Запись сохранена в журнале Atlas"}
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
                <div>Все активные устройства работают в штатном режиме.</div>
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
        )}
      </div>
    </>
  );
}
