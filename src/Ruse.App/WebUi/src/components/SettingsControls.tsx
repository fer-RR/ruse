import { useState } from 'react';
import type { ReactNode } from 'react';
import { ChevronRight } from 'lucide-react';
import { useI18n } from '../i18n';

const SETTINGS_SECTIONS_KEY = 'ruse.settingsSections';
let sectionStates: Record<string, boolean> | null = null;

function getSectionStates(): Record<string, boolean> {
  if (sectionStates) return sectionStates;
  try {
    const raw = localStorage.getItem(SETTINGS_SECTIONS_KEY);
    const parsed = raw ? JSON.parse(raw) as unknown : null;
    if (parsed && typeof parsed === 'object') {
      sectionStates = parsed as Record<string, boolean>;
      return sectionStates;
    }
  } catch {
    // Ignore malformed preferences and fall back to open sections.
  }

  sectionStates = {};
  return sectionStates;
}

function rememberSection(title: string, open: boolean): void {
  try {
    const states = getSectionStates();
    states[title] = open;
    localStorage.setItem(SETTINGS_SECTIONS_KEY, JSON.stringify(states));
  } catch {
    // Preferences are optional; collapsing still works for this session.
  }
}

export function ToggleSetting({ label, description, checked, onChange, disabled = false }: {
  label: string;
  description: string;
  checked: boolean;
  onChange: (value: boolean) => void;
  disabled?: boolean;
}) {
  return (
    <label className="setting-row setting-row-toggle">
      <span><strong>{label}</strong><small>{description}</small></span>
      <input type="checkbox" role="switch" checked={checked} disabled={disabled} onChange={event => onChange(event.target.checked)} />
    </label>
  );
}

export function SettingsSection({ title, summary, children }: {
  title: string;
  summary?: ReactNode;
  children: ReactNode;
}) {
  const { t } = useI18n();
  const [open, setOpen] = useState(() => getSectionStates()[title] !== false);
  return (
    <div className="settings-section settings-collapse-section">
      <button
        type="button"
        className="settings-collapse"
        aria-expanded={open}
        onClick={() => setOpen(value => {
          rememberSection(title, !value);
          return !value;
        })}
      >
        <ChevronRight className="settings-collapse-chevron" size={24} />
        <span className="eyebrow">{t(title)}</span>
        {summary != null && <span className="settings-summary">{summary}</span>}
      </button>
      {open && <div className="settings-collapse-body">{children}</div>}
    </div>
  );
}
