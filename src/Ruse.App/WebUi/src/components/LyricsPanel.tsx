import { useMemo } from 'react';
import { GripVertical, Mic, RefreshCw, Trash2, Upload, X } from 'lucide-react';
import { useI18n } from '../i18n';
import { useNodeTelemetry } from '../telemetry';
import type { LyricsState } from '../types';
import { useFloatingPanel } from '../useFloatingPanel';
import '../styles/lyrics.css';

export default function LyricsPanel({
  state,
  onOffset,
  onRefresh,
  onImport,
  onClear,
  onScore,
  onClose,
}: {
  state: LyricsState;
  onOffset: (offsetMs: number) => void;
  onRefresh: () => void;
  onImport: () => void;
  onClear: () => void;
  onScore: () => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const telemetry = useNodeTelemetry(state.nodeId);
  const { panelRef, style, startDrag, moveDrag, endDrag, resetPosition, nudgePosition } =
    useFloatingPanel('ruse.lyrics-panel-position', 620, 360);
  const positionMs = Math.round((telemetry?.filePositionSeconds ?? 0) * 1000);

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

  return (
    <section
      ref={panelRef}
      className="lyrics-panel"
      style={style}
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
            title={t('Sing with karaoke scoring')}
            aria-label={t('Sing with karaoke scoring')}
            onClick={onScore}
          >
            <Mic size={12} />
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
