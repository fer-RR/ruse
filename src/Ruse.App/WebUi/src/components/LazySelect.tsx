import { useEffect, useRef, useState } from 'react';
import type { CSSProperties } from 'react';
import { flushSync } from 'react-dom';

export interface LazySelectOption {
  value: string;
  label: string;
}

/**
 * A native select that only mounts its option list while the picker is open.
 * Large note/velocity lists otherwise sit in the DOM even when the control is
 * closed, which makes the whole canvas layer more expensive to lay out.
 */
export default function LazySelect({
  value,
  options,
  onChange,
  ariaLabel,
  title,
  className,
  style,
  disabled,
}: {
  value: string;
  options: LazySelectOption[];
  onChange: (value: string) => void;
  ariaLabel?: string;
  title?: string;
  className?: string;
  style?: CSSProperties;
  disabled?: boolean;
}) {
  const [open, setOpen] = useState(false);
  const selectRef = useRef<HTMLSelectElement>(null);
  const selected = options.find(option => option.value === value);

  useEffect(() => {
    if (!open) return;
    const onPointerDown = (event: PointerEvent) => {
      if (!selectRef.current?.contains(event.target as Node)) {
        setOpen(false);
      }
    };
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') setOpen(false);
    };
    document.addEventListener('pointerdown', onPointerDown, true);
    document.addEventListener('keydown', onKeyDown, true);
    return () => {
      document.removeEventListener('pointerdown', onPointerDown, true);
      document.removeEventListener('keydown', onKeyDown, true);
    };
  }, [open]);

  const openPicker = () => {
    if (disabled) return;
    if (!open) {
      // The options must exist before the native picker opens. flushSync
      // commits them in the same user gesture so showPicker() sees them.
      flushSync(() => setOpen(true));
    }

    const select = selectRef.current;
    if (!select) return;
    try {
      select.showPicker?.();
    } catch {
      // Older WebView2 builds may reject showPicker outside a direct
      // activation. Focus so the next click opens the native list.
      select.focus();
    }
  };

  return (
    <select
      ref={selectRef}
      value={value}
      disabled={disabled}
      aria-label={ariaLabel}
      title={title}
      className={className}
      style={style}
      onPointerDown={event => {
        if (!open) {
          event.preventDefault();
          openPicker();
        }
      }}
      onKeyDown={event => {
        if (!open && (event.key === 'Enter' || event.key === ' ' || event.key === 'ArrowDown')) {
          event.preventDefault();
          openPicker();
        }
      }}
      onChange={event => {
        onChange(event.target.value);
        setOpen(false);
      }}
      onBlur={() => setOpen(false)}
    >
      {open ? (
        <>
          {!selected && value !== '' && <option value={value}>{value}</option>}
          {options.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
        </>
      ) : selected
        ? <option value={selected.value}>{selected.label}</option>
        : value !== ''
          ? <option value={value}>{value}</option>
          : null}
    </select>
  );
}
