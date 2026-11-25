import { useLayoutEffect } from 'react';
import type { ReactNode, RefObject } from 'react';

export interface TimelineMenuItem {
  id: string;
  label: string;
  icon?: ReactNode;
  disabled?: boolean;
  onClick: () => void;
}

const MARGIN = 8;
const MENU_WIDTH = 232;
const ITEM_HEIGHT = 32;
const MENU_CHROME = 14;

function clampToViewport(x: number, y: number, width: number, height: number) {
  return clampContextMenuPosition(
    x,
    y,
    width,
    height,
    window.innerWidth,
    window.innerHeight,
  );
}

export function clampContextMenuPosition(
  x: number,
  y: number,
  width: number,
  height: number,
  viewportWidth: number,
  viewportHeight: number,
) {
  return {
    left: Math.max(MARGIN, Math.min(x, viewportWidth - width - MARGIN)),
    top: Math.max(MARGIN, Math.min(y, viewportHeight - height - MARGIN)),
  };
}

export default function TimelineContextMenu({
  x, y, ariaLabel, items, onClose, menuRef,
}: {
  x: number;
  y: number;
  ariaLabel: string;
  items: TimelineMenuItem[];
  onClose: () => void;
  menuRef: RefObject<HTMLDivElement | null>;
}) {
  const estimated = clampToViewport(
    x,
    y,
    MENU_WIDTH,
    items.length * ITEM_HEIGHT + MENU_CHROME,
  );

  useLayoutEffect(() => {
    const element = menuRef.current;
    if (!element) return;

    const reposition = () => {
      const rect = element.getBoundingClientRect();
      const clamped = clampToViewport(x, y, rect.width, rect.height);
      element.style.left = `${clamped.left}px`;
      element.style.top = `${clamped.top}px`;
    };

    reposition();
    window.addEventListener('resize', reposition);
    return () => window.removeEventListener('resize', reposition);
  }, [menuRef, x, y, items.length]);

  return (
    <div
      className="context-layer"
      onPointerDown={event => {
        if (event.target === event.currentTarget) onClose();
      }}
    >
      <div
        ref={menuRef}
        className="context-menu"
        role="menu"
        aria-label={ariaLabel}
        style={{ left: estimated.left, top: estimated.top }}
        onPointerDown={event => event.stopPropagation()}
      >
        {items.map(item => (
          <button
            key={item.id}
            role="menuitem"
            tabIndex={0}
            disabled={item.disabled}
            onClick={() => {
              item.onClick();
              onClose();
            }}
          >
            {item.icon}<span className="menu-label">{item.label}</span>
          </button>
        ))}
      </div>
    </div>
  );
}
