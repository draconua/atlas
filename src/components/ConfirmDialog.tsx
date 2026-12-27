import { useEffect, useRef } from "react";
import { ShieldAlert, ShieldCheck, Trash2 } from "lucide-react";
import { formatBytes } from "../utils/format";

export interface ConfirmDialogItem {
  name: string;
  path: string;
  reason: string;
  sizeBytes: number;
}

interface ConfirmDialogProps {
  open: boolean;
  title: string;
  description: string;
  items: ConfirmDialogItem[];
  totalBytes: number;
  mode: "quarantine" | "delete";
  onModeChange?: (mode: "quarantine" | "delete") => void;
  allowModeSwitch?: boolean;
  confirmLabel?: string;
  onConfirm: () => void;
  onCancel: () => void;
}

export function ConfirmDialog({
  open,
  title,
  description,
  items,
  totalBytes,
  mode,
  onModeChange,
  allowModeSwitch = true,
  confirmLabel,
  onConfirm,
  onCancel,
}: ConfirmDialogProps) {
  const dialogRef = useRef<HTMLDialogElement>(null);

  useEffect(() => {
    const dlg = dialogRef.current;
    if (!dlg) return;
    if (open && !dlg.open) {
      dlg.showModal();
    } else if (!open && dlg.open) {
      dlg.close();
    }
  }, [open]);

  const handleClose = () => {
    const dlg = dialogRef.current;
    const value = dlg?.returnValue ?? "";
    if (dlg) dlg.returnValue = "";
    if (value === "confirm") {
      onConfirm();
    } else {
      onCancel();
    }
  };

  return (
    <dialog
      ref={dialogRef}
      className="atlas-dialog"
      aria-labelledby="atlas-confirm-title"
      onClose={handleClose}
    >
      <div className="dialog-head">
        <h1 id="atlas-confirm-title">{title}</h1>
        <p style={{ margin: "6px 0 0", fontSize: 13, color: "var(--text-secondary)" }}>
          {description}
        </p>
      </div>

      <div className="dialog-body scroller">
        <div
          style={{
            display: "flex",
            alignItems: "center",
            justifyContent: "space-between",
            padding: "10px 12px",
            borderRadius: 10,
            background: "rgba(255,255,255,0.03)",
            border: "1px solid var(--border-subtle)",
            marginBottom: 12,
          }}
        >
          <div>
            <div style={{ fontSize: 11.5, color: "var(--text-muted)" }}>
              Будет обработано объектов: {items.length}
            </div>
            <div style={{ fontSize: 18, fontWeight: 700, fontVariantNumeric: "tabular-nums" }}>
              {mode === "quarantine" ? "Объём к переносу" : "Оценка освобождения"}:{" "}
              {formatBytes(totalBytes)}
            </div>
          </div>

          {allowModeSwitch && onModeChange && (
            <div className="tabs">
              <button
                type="button"
                className={`tab-btn ${mode === "quarantine" ? "active" : ""}`}
                onClick={() => onModeChange("quarantine")}
              >
                <ShieldCheck size={14} /> В карантин
              </button>
              <button
                type="button"
                className={`tab-btn ${mode === "delete" ? "active" : ""}`}
                onClick={() => onModeChange("delete")}
              >
                <Trash2 size={14} /> Удалить навсегда
              </button>
            </div>
          )}
        </div>

        <div
          style={{
            display: "flex",
            alignItems: "center",
            gap: 8,
            fontSize: 12,
            color: mode === "quarantine" ? "var(--ok)" : "var(--warn)",
            marginBottom: 10,
          }}
        >
          {mode === "quarantine" ? <ShieldCheck size={15} /> : <ShieldAlert size={15} />}
          <span>
            {mode === "quarantine"
              ? "Файлы будут перемещены в папку data/quarantine — их можно вернуть в любой момент."
              : "Файлы будут удалены напрямую без возможности восстановления из Atlas."}
          </span>
        </div>

        <div className="list-panel">
          {items.slice(0, 60).map((item, idx) => (
            <div key={`${item.path}-${idx}`} className="list-row" style={{ padding: "8px 12px" }}>
              <div className="row-main">
                <div className="row-title">{item.name}</div>
                <div className="row-sub">{item.reason}</div>
                <div className="row-sub mono" style={{ color: "var(--text-muted)" }}>
                  {item.path}
                </div>
              </div>
              <div className="row-size">{formatBytes(item.sizeBytes)}</div>
            </div>
          ))}
          {items.length > 60 && (
            <div className="list-row" style={{ justifyContent: "center", color: "var(--text-muted)" }}>
              И ещё {items.length - 60} объектов…
            </div>
          )}
        </div>
      </div>

      <form method="dialog" className="dialog-foot">
        <button type="submit" value="cancel" className="btn" autoFocus>
          Отмена
        </button>
        <button
          type="submit"
          value="confirm"
          className={`btn ${mode === "delete" ? "btn-danger" : "btn-primary"}`}
        >
          {confirmLabel ?? (mode === "quarantine" ? "Переместить в карантин" : "Удалить навсегда")}
        </button>
      </form>
    </dialog>
  );
}
