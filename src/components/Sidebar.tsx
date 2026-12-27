import {
  ArchiveRestore,
  Compass,
  Cpu,
  ExternalLink,
  HardDrive,
  Home,
  PackageMinus,
  Power,
  ScrollText,
  Shield,
  Sparkles,
} from "lucide-react";
import { ru } from "../i18n/ru";
import type { SectionId } from "../types";

interface SidebarProps {
  active: SectionId;
  onSelect: (section: SectionId) => void;
  onOpenTreemap: () => void;
  quarantineCount: number;
  queueCount: number;
  isAdmin: boolean;
}

const PRIMARY_ITEMS: { id: SectionId; label: string; icon: typeof Home }[] = [
  { id: "overview", label: ru.nav.overview, icon: Home },
  { id: "programs", label: ru.nav.programs, icon: PackageMinus },
  { id: "cleanup", label: ru.nav.cleanup, icon: Sparkles },
];

const SYSTEM_ITEMS: { id: SectionId; label: string; icon: typeof Home }[] = [
  { id: "startup", label: ru.nav.startup, icon: Power },
  { id: "drivers", label: ru.nav.drivers, icon: Cpu },
  { id: "quarantine", label: ru.nav.quarantine, icon: ArchiveRestore },
  { id: "journal", label: ru.nav.journal, icon: ScrollText },
];

export function Sidebar({
  active,
  onSelect,
  onOpenTreemap,
  quarantineCount,
  queueCount,
  isAdmin,
}: SidebarProps) {
  return (
    <aside className="sidebar" aria-label="Разделы Atlas">
      <div className="brand">
        <div className="brand-mark" aria-hidden="true">
          <Compass size={19} strokeWidth={2.4} />
        </div>
        <div>
          <div className="brand-title">{ru.appName}</div>
          <div className="brand-sub">{ru.tagline}</div>
        </div>
      </div>

      <nav className="nav-group" aria-label="Основные разделы">
        {PRIMARY_ITEMS.map(({ id, label, icon: Icon }) => (
          <button
            key={id}
            type="button"
            data-section={id}
            className={`nav-item ${active === id ? "active" : ""}`}
            aria-current={active === id ? "page" : undefined}
            onClick={() => onSelect(id)}
          >
            <span className="nav-icon">
              <Icon size={17} />
            </span>
            <span>{label}</span>
            {id === "cleanup" && queueCount > 0 && (
              <span className="nav-badge">{queueCount}</span>
            )}
          </button>
        ))}

        <button
          type="button"
          data-section="treemap"
          className="nav-item"
          onClick={onOpenTreemap}
          title="Открыть карту пространства в отдельном окне"
        >
          <span className="nav-icon">
            <HardDrive size={17} />
          </span>
          <span>{ru.nav.treemap}</span>
          <ExternalLink size={13} className="nav-external" />
        </button>
      </nav>

      <div className="nav-divider" />

      <nav className="nav-group" aria-label="Система и безопасность">
        {SYSTEM_ITEMS.map(({ id, label, icon: Icon }) => (
          <button
            key={id}
            type="button"
            data-section={id}
            className={`nav-item ${active === id ? "active" : ""}`}
            aria-current={active === id ? "page" : undefined}
            onClick={() => onSelect(id)}
          >
            <span className="nav-icon">
              <Icon size={17} />
            </span>
            <span>{label}</span>
            {id === "quarantine" && quarantineCount > 0 && (
              <span className="nav-badge">{quarantineCount}</span>
            )}
          </button>
        ))}
      </nav>

      <div className="sidebar-footer">
        <div className="sidebar-footer-title">
          <Shield size={13} style={{ color: isAdmin ? "var(--warn)" : "var(--ok)" }} />
          {isAdmin ? "Режим администратора" : "Без облака и телеметрии"}
        </div>
        <div>
          {isAdmin
            ? "Доступны системные разделы. Перетаскивание ярлыков Windows в этом режиме ограничивает."
            : <>Все данные хранятся рядом с Atlas в папке <span className="mono">data/</span>.</>}
        </div>
      </div>
    </aside>
  );
}
