import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { GripVertical, RefreshCw, Trash2, Upload, X } from 'lucide-react';
import { useI18n } from '../i18n';
import { useNodeTelemetry } from '../telemetry';
import type { LyricsState } from '../types';
import '../styles/lyrics.css';

const POSITION_KEY = 'ruse.lyrics-panel-position';

type PanelPosition = { x: number; y: number };

function readPosition(): PanelPosition | null {
  try {
    const raw = window.localStorage.getItem(POSITION_KEY);
    if (!raw) return null;
    const parsed = JSON.parse(raw) as Partial<PanelPosition>;
    if (typeof parsed.x !== 'number' || typeof parsed.y !== 'number') return null;
    return { x: parsed.x, y: parsed.y };
  } catch {
    return null;
  }
}

export default function LyricsPanel({
  state,
  onOffset,
  onRefresh,
  onImport,
  onClear,
  onClose,
}: {
  state: LyricsState;
  onOffset: (offsetMs: number) => void;
  onRefresh: () => void;
  onImport: () => void;
  onClear: () => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const telemetry = useNodeTelemetry(state.nodeId);
  const panelRef = useRef<HTMLElement | null>(null);
  const dragRef = useRef<{ pointerId: number; dx: number; dy: number } | null>(null);
  const [position, setPosition] = useState<PanelPosition | null>(readPosition);
  const positionRef = useRef<PanelPosition | null>(position);
  const positionMs = Math.round((telemetry?.filePositionSeconds ?? 0) * 1000);

  const setPanelPosition = useCallback((next: PanelPosition | null) => {
    positionRef.current = next;
    setPosition(next);
  }, []);

  const persistPosition = useCallback((next: PanelPosition | null) => {
    try {
      if (next) {
        window.localStorage.setItem(POSITION_KEY, JSON.stringify(next));
      } else {
        window.localStorage.removeItem(POSITION_KEY);
      }
    } catch {
      // Storage is optional; dragging still works without persistence.
    }
  }, []);

  const clamp = useCallback((x: number, y: number) => {
    const panel = panelRef.current;
    const width = panel?.offsetWidth ?? 620;
    const height = panel?.offsetHeight ?? 360;
    const margin = 8;
    const maxX = Math.max(margin, window.innerWidth - width - margin);
    const maxY = Math.max(margin, window.innerHeight - height - margin);
    return {
      x: Math.min(Math.max(margin, x), maxX),
      y: Math.min(Math.max(margin, y), maxY),
    };
  }, []);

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

  const currentIndex = useMemo(() => {
    if (state.lines.length === 0) return -1;
    let index = -1;
    for (let i = 0; i < state.lines.length; i++) {
      if (state.lines[i].startMs <= positionMs) {
        index = i;
      } else {
        break;
      }
    }

    return index;
  }, [positionMs, state.lines]);

  const current = currentIndex >= 0 ? state.lines[currentIndex] : state.lines[0];
  const next = state.lines[currentIndex >= 0 ? currentIndex + 1 : 1];
  const previous = currentIndex > 0 ? state.lines[currentIndex - 1] : undefined;
  const currentWordIndex = useMemo(() => {
    if (!current?.words?.length) return -1;
    let index = -1;
    for (let i = 0; i < current.words.length; i++) {
      if (current.words[i].startMs <= positionMs) {
        index = i;
      } else {
        break;
      }
    }

    return index;
  }, [current, positionMs]);

  const startDrag = (event: React.PointerEvent<HTMLElement>) => {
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

  const moveDrag = (event: React.PointerEvent<HTMLElement>) => {
    const drag = dragRef.current;
    if (!drag || drag.pointerId !== event.pointerId) return;
    setPanelPosition(clamp(event.clientX - drag.dx, event.clientY - drag.dy));
  };

  const endDrag = (event: React.PointerEvent<HTMLElement>) => {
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

  const resetPosition = (event: React.MouseEvent<HTMLElement>) => {
    if ((event.target as HTMLElement).closest('button')) return;
    setPanelPosition(null);
    persistPosition(null);
  };

  const nudgePosition = (event: React.KeyboardEvent<HTMLElement>) => {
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

  return (
    <section
      ref={panelRef}
      className="lyrics-panel"
      style={position
        ? { left: position.x, top: position.y, right: 'auto', bottom: 'auto' }
        : undefined}
      aria-label={t('Lyrics')}
    >
      <header
        className="lyrics-panel-head"
        onPointerDown={startDrag}
        onPointerMove={moveDrag}
        onPointerUp={endDrag}
        onPointerCancel={endDrag}
        onDoubleClick={resetPosition}
      >
        <div className="lyrics-panel-title">
          <strong>{state.title || t('Lyrics')}</strong>
          <small>
            {state.artist}
            {state.provider ? ` · ${state.provider}` : ''}
            {state.status === 'synced'
              ? current?.words?.length ? ' · WORD' : ' · LRC'
              : state.status === 'plain' ? ' · TXT' : ''}
          </small>
        </div>
        <div className="lyrics-panel-actions">
          <button
            type="button"
            className="icon-button compact lyrics-drag-handle"
            title={t('Move lyrics panel')}
            aria-label={t('Move lyrics panel')}
            onKeyDown={nudgePosition}
          >
            <GripVertical size={12} />
          </button>
          <button
            type="button"
            className="icon-button compact"
            title={t('Refresh')}
            aria-label={t('Refresh')}
            onClick={onRefresh}
          >
            <RefreshCw size={12} />
          </button>
          <button
            type="button"
            className="icon-button compact"
            title={t('Import lyrics')}
            aria-label={t('Import lyrics')}
            onClick={onImport}
          >
            <Upload size={12} />
          </button>
          <button
            type="button"
            className="icon-button compact"
            title={t('Remove')}
            aria-label={t('Remove')}
            onClick={onClear}
          >
            <Trash2 size={12} />
          </button>
          <button
            type="button"
            className="icon-button compact"
            title={t('Close')}
            aria-label={t('Close')}
            onClick={onClose}
          >
            <X size={12} />
          </button>
        </div>
      </header>

      <div className="lyrics-panel-body" aria-live="polite">
        {state.status === 'loading' && <p className="lyrics-message">{t('Looking for lyrics...')}</p>}
        {state.status === 'notfound' && (
          <div className="lyrics-message">
            <strong>{t('No lyrics found.')}</strong>
            <span>{[state.artist, state.title].filter(Boolean).join(' · ')}</span>
          </div>
        )}
        {state.status === 'instrumental' && (
          <p className="lyrics-message">{t('No lyrics found.')} · instrumental</p>
        )}
        {state.status === 'error' && (
          <p className="lyrics-message error">{state.error ?? t('No lyrics found.')}</p>
        )}
        {state.status === 'synced' && (
          <div className="lyrics-lines">
            {previous && <p className="lyrics-line previous">{previous.text}</p>}
            {current
              ? (
                <p className="lyrics-line current">
                  {current.words?.length
                    ? current.words.map((word, index) => (
                      <span
                        key={`${word.startMs}-${index}`}
                        className={[
                          'lyrics-word',
                          index < currentWordIndex ? 'sung' : '',
                          index === currentWordIndex ? 'active' : '',
                        ].filter(Boolean).join(' ')}
                      >
                        {word.text}
                      </span>
                    ))
                    : current.text}
                </p>
              )
              : <p className="lyrics-line current">{state.lines[0]?.text}</p>}
            {next && <p className="lyrics-line next">{next.text}</p>}
          </div>
        )}
        {state.status === 'plain' && state.plainLyrics && (
          <pre className="lyrics-plain">{state.plainLyrics}</pre>
        )}
      </div>

      <footer className="lyrics-panel-foot">
        <span>{t('Offset')}</span>
        <button type="button" className="small-button" onClick={() => onOffset(state.offsetMs - 100)}>-100 ms</button>
        <span className="lyrics-offset-value">{state.offsetMs > 0 ? '+' : ''}{state.offsetMs} ms</span>
        <button type="button" className="small-button" onClick={() => onOffset(state.offsetMs + 100)}>+100 ms</button>
        <span className="lyrics-panel-note">LRCLIB</span>
      </footer>
    </section>
  );
}
