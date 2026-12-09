import { useCallback, useEffect, useRef, useState } from 'react';
import type { CSSProperties, KeyboardEvent, PointerEvent as ReactPointerEvent } from 'react';

export type PanelPosition = { x: number; y: number };

function readPosition(storageKey: string): PanelPosition | null {
  try {
    const raw = window.localStorage.getItem(storageKey);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<PanelPosition>;
    if (typeof parsed.x !== 'number' || typeof parsed.y !== 'number') return null;
    return { x: parsed.x, y: parsed.y };
  } catch {
    return null;
  }
}

/**
 * Keeps a fixed-position panel draggable and inside the viewport. The position
 * is stored in localStorage so the panel reopens where the user left it.
 */
export function useFloatingPanel(storageKey: string, fallbackWidth = 620, fallbackHeight = 360) {
  const panelRef = useRef<HTMLElement | null>(null);
  const dragRef = useRef<{ pointerId: number; dx: number; dy: number } | null>(null);
  const [position, setPosition] = useState<PanelPosition | null>(() => readPosition(storageKey));
  const positionRef = useRef<PanelPosition | null>(position);

  const setPanelPosition = useCallback((next: PanelPosition | null) => {
    positionRef.current = next;
    setPosition(next);
  }, []);

  const persistPosition = useCallback((next: PanelPosition | null) => {
    try {
      if (next) {
        window.localStorage.setItem(storageKey, JSON.stringify(next));
      } else {
        window.localStorage.removeItem(storageKey);
      }
    } catch {
      // Storage is optional; dragging still works without persistence.
    }
  }, [storageKey]);

  const clamp = useCallback((x: number, y: number) => {
    const panel = panelRef.current;
    const width = panel?.offsetWidth ?? fallbackWidth;
    const height = panel?.offsetHeight ?? fallbackHeight;
    const margin = 8;
    const maxX = Math.max(margin, window.innerWidth - width - margin);
    const maxY = Math.max(margin, window.innerHeight - height - margin);
    return {
      x: Math.min(Math.max(margin, x), maxX),
      y: Math.min(Math.max(margin, y), maxY),
    };
  }, [fallbackHeight, fallbackWidth]);

  useEffect(() => {
    const keepVisible = () => {
      const current = positionRef.current;
      if (!current) return;
      const next = clamp(current.x, current.y);
      if (next.x !== current.x || next.y !== current.y) {
        setPanelPosition(next);
        persistPosition(next);
      }
    };
    keepVisible();
    window.addEventListener('resize', keepVisible);
    return () => window.removeEventListener('resize', keepVisible);
  }, [clamp, persistPosition, setPanelPosition]);

  const startDrag = (event: ReactPointerEvent<HTMLElement>) => {
    if (event.button !== 0) return;
    if ((event.target as HTMLElement).closest('button, a, input, select, textarea')) return;
    const rect = panelRef.current?.getBoundingClientRect();
    if (!rect) return;
    dragRef.current = {
      pointerId: event.pointerId,
      dx: event.clientX - rect.left,
      dy: event.clientY - rect.top,
    };
    event.currentTarget.setPointerCapture(event.pointerId);
  };

  const moveDrag = (event: ReactPointerEvent<HTMLElement>) => {
    const drag = dragRef.current;
    if (!drag || drag.pointerId !== event.pointerId) return;
    setPanelPosition(clamp(event.clientX - drag.dx, event.clientY - drag.dy));
  };

  const endDrag = (event: ReactPointerEvent<HTMLElement>) => {
    const drag = dragRef.current;
    if (!drag || drag.pointerId !== event.pointerId) return;
    dragRef.current = null;
    persistPosition(positionRef.current);
    try {
      event.currentTarget.releasePointerCapture(event.pointerId);
    } catch {
      // The pointer may already be released.
    }
  };

  const resetPosition = (event: { target: EventTarget | null }) => {
    if ((event.target as HTMLElement | null)?.closest('button')) return;
    setPanelPosition(null);
    persistPosition(null);
  };

  const nudgePosition = (event: KeyboardEvent<HTMLElement>) => {
    const step = event.shiftKey ? 32 : 8;
    const rect = panelRef.current?.getBoundingClientRect();
    const base = positionRef.current ?? (rect ? { x: rect.left, y: rect.top } : { x: 8, y: 8 });
    let x = base.x;
    let y = base.y;
    switch (event.key) {
      case 'ArrowLeft': x -= step; break;
      case 'ArrowRight': x += step; break;
      case 'ArrowUp': y -= step; break;
      case 'ArrowDown': y += step; break;
      default: return;
    }

    event.preventDefault();
    const next = clamp(x, y);
    setPanelPosition(next);
    persistPosition(next);
  };

  const style: CSSProperties | undefined = position
    ? { left: position.x, top: position.y, right: 'auto', bottom: 'auto' }
    : undefined;

  return {
    panelRef,
    style,
    startDrag,
    moveDrag,
    endDrag,
    resetPosition,
    nudgePosition,
  };
}
