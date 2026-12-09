import { useEffect, useRef, useState } from 'react';
import { GripVertical, Mic, Play, Square, X } from 'lucide-react';
import { useI18n } from '../i18n';
import { foldToOctave, noteAt } from '../scoreMath';
import { useScoreNotes, useScoreState } from '../scoreStore';
import type { CatalogItem, LyricsState } from '../types';
import { useFloatingPanel } from '../useFloatingPanel';
import '../styles/score.css';

const NOTE_NAMES = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B'];

function noteName(midi: number): string {
  if (!Number.isFinite(midi) || midi <= 0) return '—';
  const rounded = Math.round(midi);
  const pitch = ((rounded % 12) + 12) % 12;
  return `${NOTE_NAMES[pitch]}${Math.floor(rounded / 12) - 1}`;
}

function rating(total: number, t: (text: string) => string): string {
  if (total >= 95) return t('Superstar');
  if (total >= 80) return t('Fantastic');
  if (total >= 60) return t('Good');
  if (total >= 35) return t('Keep going');
  return t('Try again');
}

export default function ScorePanel({
  inputs,
  lyrics,
  onStart,
  onStop,
  onLatency,
  onClose,
}: {
  inputs: CatalogItem[];
  lyrics: LyricsState | null;
  onStart: (latencyMs: number, tolerance: number, micDeviceId: string) => void;
  onStop: () => void;
  onLatency: (value: number) => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const state = useScoreState();
  const notes = useScoreNotes();
  const micId = (item: CatalogItem) => item.deviceId || item.id;
  const micOptions = inputs
    .filter(item => Boolean(micId(item)))
    .sort((a, b) => Number(Boolean(a.virtual)) - Number(Boolean(b.virtual)));
  const defaultMicId = micOptions.length > 0 ? micId(micOptions[0]) : '';
  const [latency, setLatency] = useState(() => Math.round(state?.latencyMs ?? 100));
  const [tolerance, setTolerance] = useState(() => state?.toleranceSemitones ?? 1);
  const [micDeviceId, setMicDeviceId] = useState(() => state?.micDeviceId || defaultMicId);
  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const trailRef = useRef<Array<{ position: number; midi: number }>>([]);
  const lastPositionRef = useRef(0);
  const { panelRef, style, startDrag, moveDrag, endDrag, resetPosition, nudgePosition } =
    useFloatingPanel('ruse.score-panel-position', 860, 400);

  useEffect(() => {
    const next = state?.micDeviceId || defaultMicId;
    if (!micDeviceId && next) setMicDeviceId(next);
  }, [defaultMicId, micDeviceId, state?.micDeviceId]);

  const positionMs = Math.round((state?.positionSeconds ?? 0) * 1000);
  const lyricLine = lyrics?.lines.reduce<LyricsState['lines'][number] | null>(
    (current, line) => line.startMs <= positionMs ? line : current, null);

  useEffect(() => {
    if (!state) return;
    const trail = trailRef.current;
    if (state.status !== 'running' && state.status !== 'finished') {
      trail.length = 0;
      lastPositionRef.current = state.positionSeconds;
      return;
    }

    const pitchPosition = Math.max(0, state.positionSeconds - (state.latencyMs ?? 0) / 1000);
    if (lastPositionRef.current > 0 && Math.abs(pitchPosition - lastPositionRef.current) > 1.5) {
      trail.length = 0;
    }

    lastPositionRef.current = pitchPosition;
    if (state.pitchValid) {
      const reference = noteAt(notes, pitchPosition);
      trail.push({
        position: pitchPosition,
        midi: reference ? foldToOctave(state.pitchMidi, reference.midi) : state.pitchMidi,
      });
      if (trail.length > 300) trail.shift();
    }

    const cutoff = pitchPosition - 8;
    while (trail.length > 0 && trail[0].position < cutoff) trail.shift();
  }, [notes, state]);

  useEffect(() => {
    const canvas = canvasRef.current;
    if (!canvas || !state) return;
    const context = canvas.getContext('2d');
    if (!context) return;

    const dpr = window.devicePixelRatio || 1;
    const width = Math.max(1, canvas.clientWidth);
    const height = Math.max(1, canvas.clientHeight);
    if (canvas.width !== Math.round(width * dpr) || canvas.height !== Math.round(height * dpr)) {
      canvas.width = Math.round(width * dpr);
      canvas.height = Math.round(height * dpr);
    }

    context.setTransform(dpr, 0, 0, dpr, 0, 0);
    context.clearRect(0, 0, width, height);

    const styles = getComputedStyle(canvas);
    const accent = styles.getPropertyValue('--cyan').trim() || '#65d6d0';
    const good = styles.getPropertyValue('--signal').trim() || '#43e39a';
    const muted = styles.getPropertyValue('--text-3').trim() || '#8794a6';
    const line = styles.getPropertyValue('--line').trim() || '#293444';

    const position = state.positionSeconds;
    const pitchPosition = Math.max(0, position - (state.latencyMs ?? 0) / 1000);
    const start = Math.max(0, position - 2);
    const span = 7;
    const end = start + span;
    const xFor = (seconds: number) => ((seconds - start) / span) * width;

    const midis = notes.map(note => note.midi);
    let low = Math.min(48, ...midis) - 2;
    let high = Math.max(72, ...midis) + 2;
    low = Math.max(36, Math.min(low, 60));
    high = Math.min(88, Math.max(high, low + 12));
    const yFor = (midi: number) => height - ((midi - low) / (high - low)) * (height - 20) - 10;

    context.lineWidth = 1;
    for (let midi = Math.ceil(low); midi <= high; midi++) {
      context.strokeStyle = midi % 12 === 0 ? line : `${line}80`;
      context.beginPath();
      context.moveTo(0, yFor(midi));
      context.lineTo(width, yFor(midi));
      context.stroke();
      if (midi % 12 === 0) {
        context.fillStyle = muted;
        context.font = '9px Consolas, monospace';
        context.fillText(noteName(midi), 4, yFor(midi) - 2);
      }
    }

    for (const note of notes) {
      const noteStart = note.startMs / 1000;
      const noteEnd = note.endMs / 1000;
      if (noteEnd < start || noteStart > end) continue;
      const x = Math.max(0, xFor(noteStart));
      const right = Math.min(width, xFor(noteEnd));
      const top = yFor(note.midi + 0.45);
      const bottom = yFor(note.midi - 0.45);
      const current = Math.abs(note.startMs - state.currentNoteStartMs) < 1 &&
        note.midi === state.currentNoteMidi;
      context.fillStyle = current ? good : `${accent}90`;
      context.globalAlpha = current ? 0.9 : 0.45;
      context.beginPath();
      context.roundRect(x, Math.min(top, bottom), Math.max(2, right - x), Math.max(3, Math.abs(bottom - top)), 3);
      context.fill();
      context.globalAlpha = 1;
    }

    const trail = trailRef.current;
    if (trail.length > 0) {
      context.strokeStyle = good;
      context.lineWidth = 2;
      context.beginPath();
      let started = false;
      for (const point of trail) {
        if (point.position < start || point.position > end) continue;
        const x = xFor(point.position);
        const y = yFor(point.midi);
        if (!started) {
          context.moveTo(x, y);
          started = true;
        } else {
          context.lineTo(x, y);
        }
      }
      context.stroke();
    }

    if (state.pitchValid) {
      const referenceMidi = state.currentNoteMidi > 0
        ? state.currentNoteMidi
        : noteAt(notes, pitchPosition)?.midi ?? 0;
      const displayMidi = referenceMidi > 0
        ? foldToOctave(state.pitchMidi, referenceMidi)
        : state.pitchMidi;
      const x = xFor(pitchPosition);
      const y = yFor(displayMidi);
      context.fillStyle = good;
      context.beginPath();
      context.arc(Math.max(2, Math.min(width - 2, x)), Math.max(2, Math.min(height - 2, y)), 4, 0, Math.PI * 2);
      context.fill();
    }

    context.strokeStyle = `${muted}80`;
    context.setLineDash([3, 4]);
    context.beginPath();
    context.moveTo(xFor(position), 0);
    context.lineTo(xFor(position), height);
    context.stroke();
    context.setLineDash([]);
  }, [state, notes]);

  if (!state) return null;

  const busy = state.status === 'preparing';
  const running = state.status === 'running';
  const finished = state.status === 'finished';
  const canStart = (state.status === 'ready' || finished) && !busy;

  return (
    <section ref={panelRef} className="score-panel" style={style} aria-label={t('Karaoke score')}>
      <header
        className="score-panel-head"
        onPointerDown={startDrag}
        onPointerMove={moveDrag}
        onPointerUp={endDrag}
        onPointerCancel={endDrag}
        onDoubleClick={resetPosition}
      >
        <div className="score-panel-title">
          <Mic size={15} />
          <div>
            <strong>{t('Karaoke score')}</strong>
            <small>{lyricLine?.text || t('Sing along')}</small>
          </div>
        </div>
        <div className="score-panel-actions">
          <button
            className="icon-button compact score-drag-handle"
            type="button"
            title={t('Move score panel')}
            aria-label={t('Move score panel')}
            onKeyDown={nudgePosition}
          >
            <GripVertical size={12} />
          </button>
          <button className="icon-button compact" type="button" title={t('Close')} aria-label={t('Close')} onClick={onClose}>
            <X size={13} />
          </button>
        </div>
      </header>

      <div className="score-panel-body">
        {busy && (
          <div className="score-preparing" role="status">
            <strong>{t('Listening to the vocal stem...')}</strong>
            <div className="score-progress" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(state.progress * 100)}>
              <span style={{ width: `${Math.round(state.progress * 100)}%` }} />
            </div>
            <small>{Math.round(state.progress * 100)}%</small>
          </div>
        )}

        {state.status === 'error' && (
          <div className="score-error" role="alert">
            <strong>{t('Scoring is unavailable.')}</strong>
            <p>{state.error ?? t('This song has no reference melody.')}</p>
          </div>
        )}

        {(state.status === 'ready' || running || finished) && (
          <>
            {(running || finished) && (
            <div className="score-summary">
              <div className="score-value">{Math.round(state.total)}</div>
              <div className="score-meta">
                <strong>{rating(state.total, t)}</strong>
                <span>{t('{hit} of {total} notes', { hit: state.notesHit, total: state.notesTotal })}</span>
                <span>{t('Combo')} {state.combo}</span>
                {state.best > 0 && <span>{t('Best')} {Math.round(state.best)}</span>}
                <div className="score-components">
                  <span><b>{Math.round(state.pitchScore ?? 0)}</b> {t('Pitch')}</span>
                  <span><b>{Math.round(state.rhythmScore ?? 0)}</b> {t('Rhythm')}</span>
                  <span><b>{Math.round(state.expressionScore ?? 0)}</b> {t('Expression')}</span>
                </div>
              </div>
              <div className="score-pitch">
                <strong>{state.pitchValid ? noteName(state.pitchMidi) : '—'}</strong>
                <span>{state.pitchValid && Number.isFinite(state.pitchCents) ? `${state.pitchCents > 0 ? '+' : ''}${state.pitchCents.toFixed(0)} ct` : t('Listening')}</span>
                <small>{noteName(state.currentNoteMidi)}</small>
              </div>
            </div>
            )}

            <canvas ref={canvasRef} className="score-lane" aria-label={t('Pitch lane')} />

            {lyricLine && (
              <p className="score-lyrics">
                {lyricLine.words?.length
                  ? lyricLine.words.map((word, index) => (
                    <span
                      key={`${word.startMs}-${index}`}
                      className={[
                        'score-word',
                        word.startMs <= positionMs ? 'sung' : '',
                        word.startMs <= positionMs && word.endMs >= positionMs ? 'active' : '',
                      ].filter(Boolean).join(' ')}
                    >
                      {word.text}
                    </span>
                  ))
                  : lyricLine.text}
              </p>
            )}
          </>
        )}

        <div className="score-controls">
          <button
            type="button"
            className="primary-button"
            disabled={busy}
            onClick={() => running ? onStop() : onStart(latency, tolerance, micDeviceId)}
          >
            {running ? <><Square size={12} /> {t('Stop')}</> : <><Play size={12} /> {t('Start')}</>}
          </button>

          <label className="score-control score-mic">
            <span>{t('Microphone')}</span>
            <select
              value={micDeviceId}
              disabled={running}
              onChange={event => setMicDeviceId(event.target.value)}
            >
              {micOptions.map(item => (
                <option key={micId(item)} value={micId(item)}>{item.name}</option>
              ))}
              {micDeviceId && !micOptions.some(item => micId(item) === micDeviceId) && (
                <option value={micDeviceId}>{state.micName || micDeviceId}</option>
              )}
              {micOptions.length === 0 && !micDeviceId && (
                <option value="">{t('No microphone')}</option>
              )}
            </select>
          </label>

          <label className="score-control">
            <span>{t('Difficulty')}</span>
            <select
              value={String(tolerance)}
              disabled={running}
              onChange={event => setTolerance(Number(event.target.value))}
            >
              <option value="2">{t('Easy')}</option>
              <option value="1">{t('Medium')}</option>
              <option value="0.5">{t('Hard')}</option>
            </select>
          </label>

          <label className="score-control score-latency">
            <span>{t('Latency')}</span>
            <input
              type="range"
              min={0}
              max={300}
              step={10}
              value={latency}
              onChange={event => {
                const value = Number(event.target.value);
                setLatency(value);
                onLatency(value);
              }}
            />
            <small>{latency} ms</small>
          </label>

          <span className="score-hint">
            {canStart
              ? t('Reference ready: {count} notes. Start when you are ready.', { count: state.notesTotal })
              : running
                ? t('Sing with the karaoke.')
                : ''}
          </span>
        </div>
      </div>
    </section>
  );
}
