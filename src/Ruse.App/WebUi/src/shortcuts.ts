export const SHORTCUTS = {
  undo: 'Ctrl+Z',
  redo: 'Ctrl+Y',
  redoAlt: 'Ctrl+Shift+Z',
  duplicate: 'Ctrl+D',
  search: 'Ctrl+F',
  library: 'Ctrl+L',
  save: 'Ctrl+S',
  load: 'Ctrl+O',
  mixer: 'Ctrl+M',
  timeline: 'Ctrl+T',
  diagnostics: 'Ctrl+Shift+D',
  settings: 'Ctrl+,',
  transport: 'Ctrl+R',
  timelinePlay: 'Space',
  muteSelected: 'M',
  muteMics: 'Ctrl+Shift+M',
  bypass: 'B',
  remove: 'Del',
  removeAlt: 'Backspace',
  disconnect: 'Alt / Ctrl + click',
  tidy: 'T',
  fit: 'F',
  resetZoom: '0',
  zoomIn: '+',
  zoomOut: '-',
  refresh: 'F5',
  escape: 'Escape',
  librarySections: 'Ctrl+1-5',
  help: 'F1 / ?',
} as const;

export type ShortcutAction = keyof typeof SHORTCUTS;

export function withShortcut(label: string, action: ShortcutAction): string {
  return `${label} (${SHORTCUTS[action]})`;
}

const INTERACTIVE_SELECTOR =
  'button, input, select, textarea, summary, a[href], ' +
  '[role="menuitem"], [role="slider"], [role="checkbox"], [role="radio"], ' +
  '[role="button"], [role="switch"], [role="tab"], [role="option"]';

const SPACE_OWNED_SELECTOR =
  'input[type="checkbox"], input[type="radio"], ' +
  '[role="checkbox"], [role="radio"], [role="switch"]';

const TIMELINE_TRANSPORT_SELECTOR = '.timeline-transport';

/** True when the keyboard focus is on a control that owns its own keys. */
export function isInteractiveTarget(target: unknown): boolean {
  if (!target || typeof target !== 'object') return false;
  const element = target as {
    isContentEditable?: boolean;
    closest?: (selector: string) => unknown;
    tagName?: string;
  };
  if (element.isContentEditable) return true;
  if (typeof element.closest === 'function') {
    return element.closest(INTERACTIVE_SELECTOR) != null;
  }
  return ['BUTTON', 'INPUT', 'SELECT', 'TEXTAREA'].includes((element.tagName ?? '').toUpperCase());
}

/**
 * Checkboxes, radios and switches own Space for their toggle. Other
 * interactive controls keep native Space activation too; only the transport
 * buttons opt into the global timeline shortcut.
 */
export function isSpaceOwnedByControl(target: unknown): boolean {
  if (!target || typeof target !== 'object') return false;
  const element = target as { closest?: (selector: string) => unknown };
  return typeof element.closest === 'function' &&
    element.closest(SPACE_OWNED_SELECTOR) != null;
}

export function isTimelineTransportTarget(target: unknown): boolean {
  if (!target || typeof target !== 'object') return false;
  const element = target as { closest?: (selector: string) => unknown };
  return typeof element.closest === 'function' &&
    element.closest(TIMELINE_TRANSPORT_SELECTOR) != null;
}

export function hasOpenDialog(): boolean {
  return typeof document !== 'undefined' && document.querySelector('dialog[open]') != null;
}

export function hasOpenMenu(): boolean {
  return typeof document !== 'undefined' && document.querySelector('[role="menu"]') != null;
}

/** Global shortcuts must yield to modals and to focused controls. */
export function shouldIgnoreShortcut(
  event: { defaultPrevented?: boolean; ctrlKey?: boolean; metaKey?: boolean; target?: unknown },
  modalOpen: boolean,
): boolean {
  if (event.defaultPrevented || modalOpen || hasOpenDialog()) return true;
  return !(event.ctrlKey || event.metaKey) && isInteractiveTarget(event.target);
}
