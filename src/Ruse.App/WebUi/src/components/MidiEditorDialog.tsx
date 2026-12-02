import { useEffect, useId, useMemo, useRef, useState } from 'react';
import type { PointerEvent as ReactPointerEvent } from 'react';
import { Copy, Music, Redo2, Trash2, Undo2, X } from 'lucide-react';
import { useI18n } from '../i18n';
import type {
  TimelineClipModel,
  TimelineMidiControllerModel,
  TimelineMidiNoteModel,
  TimelineMidiPitchBendModel,
} from '../timeline';

const ROW_HEIGHT = 12;
const LOW_NOTE = 21;
const HIGH_NOTE = 108;
const PIXELS_PER_SECOND = 120;
const LANE_HEIGHT = 84;

interface EditableNote extends TimelineMidiNoteModel {
  key: string;
}

interface EditableController extends TimelineMidiControllerModel {
  key: string;
}

interface EditableBend extends TimelineMidiPitchBendModel {
  key: string;
}

type NoteSnapshot = {
  startSample: number;
  lengthSamples: number;
  note: number;
};

type EditorSnapshot = {
  notes: EditableNote[];
  controllers: EditableController[];
  bends: EditableBend[];
};

type DragState = {
  kind: 'move' | 'resize';
  key: string;
  startX: number;
  startY: number;
  start: Record<string, NoteSnapshot>;
  before: EditorSnapshot;
  historyPushed?: boolean;
};

type LaneDragState = {
  key: string;
  startX: number;
  startY: number;
  startSample: number;
  startValue: number;
  before: EditorSnapshot;
  historyPushed?: boolean;
};

let noteKeyCounter = 0;
const nextKey = () => `midi-item-${Date.now().toString(36)}-${noteKeyCounter++}`;

const NOTE_NAMES = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B'];
const noteName = (note: number) =>
  `${NOTE_NAMES[((note % 12) + 12) % 12]}${Math.floor(note / 12) - 1}`;
const isBlackKey = (note: number) => [1, 3, 6, 8, 10].includes(((note % 12) + 12) % 12);
const clamp = (value: number, min: number, max: number) => Math.max(min, Math.min(max, value));
const serializeEditor = (
  notes: TimelineMidiNoteModel[],
  controllers: TimelineMidiControllerModel[],
  bends: TimelineMidiPitchBendModel[],
) => JSON.stringify({
  notes: notes.map(note => [
    note.startSample, note.lengthSamples, note.channel, note.note, note.velocity,
  ]),
  controllers: controllers.map(item => [
    item.startSample, item.channel, item.controller, item.value,
  ]),
  bends: bends.map(item => [item.startSample, item.channel, item.value]),
});

export default function MidiEditorDialog({ trackName, clip, sampleRate, tempo, onSave, onBake, onPreview, onClose }: {
  trackName: string;
  clip: TimelineClipModel;
  sampleRate: number;
  tempo: number;
  onSave: (
    notes: TimelineMidiNoteModel[],
    controllers: TimelineMidiControllerModel[],
    bends: TimelineMidiPitchBendModel[],
  ) => void;
  onBake: () => void;
  onPreview: (note: number, velocity: number) => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const dialogRef = useRef<HTMLDialogElement>(null);
  const previousFocus = useRef<HTMLElement | null>(null);
  const titleId = useId();
  const gridRef = useRef<HTMLDivElement>(null);
  const dragRef = useRef<DragState | null>(null);
  const laneDragRef = useRef<LaneDragState | null>(null);
  const initialNotesRef = useRef(serializeEditor(
    clip.midiNotes ?? [],
    clip.midiControllers ?? [],
    clip.midiPitchBends ?? [],
  ));
  const [notes, setNotes] = useState<EditableNote[]>(() =>
    (clip.midiNotes ?? []).map(note => ({ ...note, key: nextKey() })));
  const [controllers, setControllers] = useState<EditableController[]>(() =>
    (clip.midiControllers ?? []).map(item => ({ ...item, key: nextKey() })));
  const [bends, setBends] = useState<EditableBend[]>(() =>
    (clip.midiPitchBends ?? []).map(item => ({ ...item, key: nextKey() })));
  const [selected, setSelected] = useState<string[]>([]);
  const [snapDivision, setSnapDivision] = useState(4);
  const [confirmDiscard, setConfirmDiscard] = useState(false);
  const [laneSource, setLaneSource] = useState('pitch');
  const historyRef = useRef<EditorSnapshot[]>([]);
  const futureRef = useRef<EditorSnapshot[]>([]);
  const [, setHistoryTick] = useState(0);

  useEffect(() => {
    const dialog = dialogRef.current;
    previousFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    dialog?.showModal();
    const container = gridRef.current?.parentElement?.parentElement;
    if (container) {
      container.scrollTop = Math.max(0, (HIGH_NOTE - 72) * ROW_HEIGHT - container.clientHeight / 2);
    }
    return () => {
      dialog?.close();
      previousFocus.current?.focus();
    };
  }, []);

  const beatSamples = Math.max(1, sampleRate * 60 / Math.max(20, tempo));
  const snapSamples = snapDivision > 0
    ? Math.max(1, Math.round(beatSamples / snapDivision))
    : 1;
  const clipSeconds = clip.lengthSamples / sampleRate;
  const gridWidth = Math.max(240, Math.round(clipSeconds * PIXELS_PER_SECOND));
  const pitchCount = HIGH_NOTE - LOW_NOTE + 1;
  const gridHeight = pitchCount * ROW_HEIGHT;
  const laneMax = laneSource === 'pitch' ? 16383 : 127;

  const isSelected = (key: string) => selected.includes(key);
  const selectedNote = notes.find(note => isSelected(note.key)) ?? null;
  const dirty = useMemo(() => serializeEditor(notes, controllers, bends) !== initialNotesRef.current,
    [notes, controllers, bends]);

  const cloneSnapshot = (): EditorSnapshot => ({
    notes: notes.map(note => ({ ...note })),
    controllers: controllers.map(item => ({ ...item })),
    bends: bends.map(item => ({ ...item })),
  });

  const remember = (snapshot: EditorSnapshot = cloneSnapshot()) => {
    historyRef.current.push(snapshot);
    if (historyRef.current.length > 100) historyRef.current.shift();
    futureRef.current = [];
    setHistoryTick(tick => tick + 1);
  };

  const applySnapshot = (snapshot: EditorSnapshot) => {
    setNotes(snapshot.notes);
    setControllers(snapshot.controllers);
    setBends(snapshot.bends);
  };

  const undo = () => {
    const previous = historyRef.current.pop();
    if (!previous) return;
    futureRef.current.push(cloneSnapshot());
    applySnapshot(previous);
    setSelected(current => current.filter(key => previous.notes.some(note => note.key === key)));
    setHistoryTick(tick => tick + 1);
  };

  const redo = () => {
    const next = futureRef.current.pop();
    if (!next) return;
    historyRef.current.push(cloneSnapshot());
    applySnapshot(next);
    setSelected(current => current.filter(key => next.notes.some(note => note.key === key)));
    setHistoryTick(tick => tick + 1);
  };

  const canUndo = historyRef.current.length > 0;
  const canRedo = futureRef.current.length > 0;

  const gridStyle = useMemo(() => {
    const backgrounds = [
      `repeating-linear-gradient(to bottom, rgba(255,255,255,0.07) 0 1px, transparent 1px ${ROW_HEIGHT}px)`,
      `repeating-linear-gradient(to right, rgba(255,255,255,0.09) 0 1px, transparent 1px ${
        (beatSamples / sampleRate) * PIXELS_PER_SECOND}px)`,
    ];
    const snapPixels = (snapSamples / sampleRate) * PIXELS_PER_SECOND;
    if (snapPixels >= 4) {
      backgrounds.push(
        `repeating-linear-gradient(to right, rgba(255,255,255,0.035) 0 1px, transparent 1px ${snapPixels}px)`);
    }
    return {
      width: gridWidth,
      height: gridHeight,
      backgroundImage: backgrounds.join(','),
    };
  }, [beatSamples, gridHeight, gridWidth, sampleRate, snapSamples]);

  const snap = (samples: number) => Math.max(0,
    Math.min(clip.lengthSamples - snapSamples, Math.round(samples / snapSamples) * snapSamples));
  const snapPointSample = (samples: number) => clamp(
    Math.round(samples / snapSamples) * snapSamples, 0, Math.max(0, clip.lengthSamples - 1));
  const pitchAt = (y: number) =>
    Math.max(LOW_NOTE, Math.min(HIGH_NOTE, HIGH_NOTE - Math.floor(y / ROW_HEIGHT)));
  const laneValueY = (value: number) =>
    LANE_HEIGHT - 8 - (clamp(value, 0, laneMax) / laneMax) * (LANE_HEIGHT - 16);
  const laneValueAt = (y: number) => Math.round(clamp(
    (LANE_HEIGHT - 8 - y) / (LANE_HEIGHT - 16) * laneMax, 0, laneMax));

  const positionFromEvent = (event: ReactPointerEvent) => {
    const rect = gridRef.current?.getBoundingClientRect();
    if (!rect) return null;
    return {
      x: event.clientX - rect.left,
      y: event.clientY - rect.top,
      sample: Math.max(0, ((event.clientX - rect.left) / PIXELS_PER_SECOND) * sampleRate),
    };
  };

  const addNote = (event: ReactPointerEvent) => {
    if (event.target !== event.currentTarget) return;
    const point = positionFromEvent(event);
    if (!point) return;
    const note: EditableNote = {
      key: nextKey(),
      startSample: snap(point.sample),
      lengthSamples: Math.max(snapSamples, Math.round(beatSamples / 2)),
      channel: 0,
      note: pitchAt(point.y),
      velocity: 100,
    };
    note.lengthSamples = Math.min(note.lengthSamples, clip.lengthSamples - note.startSample);
    if (note.lengthSamples <= 0) return;
    remember();
    setNotes(current => [...current, note].sort((a, b) => a.startSample - b.startSample));
    setSelected([note.key]);
    onPreview(note.note, note.velocity);
  };

  const beginDrag = (event: ReactPointerEvent, note: EditableNote) => {
    event.stopPropagation();
    event.preventDefault();
    gridRef.current?.focus();
    const additive = event.ctrlKey || event.metaKey || event.shiftKey;
    if (additive) {
      setSelected(current => current.includes(note.key)
        ? current.filter(key => key !== note.key)
        : [...current, note.key]);
      return;
    }

    const nextSelection = selected.includes(note.key) ? selected : [note.key];
    if (!selected.includes(note.key)) {
      setSelected([note.key]);
    }

    onPreview(note.note, note.velocity);
    const rect = gridRef.current?.getBoundingClientRect();
    if (!rect) return;
    const x = event.clientX - rect.left;
    const width = Math.max(4, (note.lengthSamples / sampleRate) * PIXELS_PER_SECOND);
    const left = (note.startSample / sampleRate) * PIXELS_PER_SECOND;
    const resizing = x >= left + width - 8;
    const start: Record<string, NoteSnapshot> = {};
    for (const key of nextSelection) {
      const item = notes.find(candidate => candidate.key === key);
      if (item) {
        start[key] = {
          startSample: item.startSample,
          lengthSamples: item.lengthSamples,
          note: item.note,
        };
      }
    }

    dragRef.current = {
      kind: resizing && nextSelection.length === 1 ? 'resize' : 'move',
      key: note.key,
      startX: event.clientX,
      startY: event.clientY,
      start,
      before: cloneSnapshot(),
    };
    (event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId);
  };

  const updateDrag = (event: ReactPointerEvent) => {
    const drag = dragRef.current;
    if (!drag) return;
    const deltaX = event.clientX - drag.startX;
    const deltaY = event.clientY - drag.startY;
    if (deltaX === 0 && deltaY === 0) return;
    if (!drag.historyPushed) {
      drag.historyPushed = true;
      remember(drag.before);
    }

    const deltaSamples = (deltaX / PIXELS_PER_SECOND) * sampleRate;
    const deltaPitch = -Math.round(deltaY / ROW_HEIGHT);
    setNotes(current => current.map(note => {
      const snapshot = drag.start[note.key];
      if (!snapshot) return note;
      if (drag.kind === 'move') {
        const nextStart = clamp(
          Math.round((snapshot.startSample + deltaSamples) / snapSamples) * snapSamples,
          0,
          Math.max(0, clip.lengthSamples - note.lengthSamples));
        return {
          ...note,
          startSample: nextStart,
          note: clamp(snapshot.note + deltaPitch, LOW_NOTE, HIGH_NOTE),
        };
      }

      if (note.key !== drag.key) return note;
      const nextLength = Math.max(snapSamples, Math.round(
        (snapshot.lengthSamples + deltaSamples) / snapSamples) * snapSamples);
      return {
        ...note,
        lengthSamples: Math.min(nextLength, clip.lengthSamples - note.startSample),
      };
    }));
  };

  const endDrag = () => {
    dragRef.current = null;
    setNotes(current => [...current].sort((a, b) => a.startSample - b.startSample));
  };

  const removeNote = (key: string) => {
    remember();
    setNotes(current => current.filter(note => note.key !== key));
    setSelected(current => current.filter(item => item !== key));
  };

  const deleteSelection = () => {
    if (selected.length === 0) return;
    remember();
    const keys = new Set(selected);
    setNotes(current => current.filter(note => !keys.has(note.key)));
    setSelected([]);
  };

  const duplicateSelection = () => {
    if (selected.length === 0) return;
    remember();
    const keys = new Set(selected);
    const shift = Math.max(1, Math.round(beatSamples));
    const copies: EditableNote[] = [];
    for (const note of notes) {
      if (!keys.has(note.key)) continue;
      copies.push({
        ...note,
        key: nextKey(),
        startSample: clamp(
          note.startSample + shift,
          0,
          Math.max(0, clip.lengthSamples - note.lengthSamples)),
      });
    }

    if (copies.length === 0) return;
    setNotes(current => [...current, ...copies].sort((a, b) => a.startSample - b.startSample));
    setSelected(copies.map(note => note.key));
  };

  const setVelocity = (value: number) => {
    if (selected.length === 0) return;
    const keys = new Set(selected);
    const velocity = Math.max(1, Math.min(127, value));
    setNotes(current => current.map(note =>
      keys.has(note.key) ? { ...note, velocity } : note));
  };

  const quantize = () => {
    if (snapDivision <= 0) return;
    remember();
    const grid = Math.max(1, Math.round(beatSamples / snapDivision));
    setNotes(current => current
      .map(note => ({
        ...note,
        startSample: clamp(
          Math.round(note.startSample / grid) * grid,
          0,
          Math.max(0, clip.lengthSamples - note.lengthSamples)),
      }))
      .sort((a, b) => a.startSample - b.startSample));
  };

  const lanePoints: Array<{ key: string; startSample: number; value: number }> =
    laneSource === 'pitch'
      ? bends
      : controllers.filter(item => item.controller === Number(laneSource));
  const lanePolyline = [...lanePoints]
    .sort((a, b) => a.startSample - b.startSample)
    .map(point => `${(point.startSample / sampleRate) * PIXELS_PER_SECOND},${laneValueY(point.value)}`)
    .join(' ');

  const addLanePoint = (event: ReactPointerEvent) => {
    if (event.target !== event.currentTarget) return;
    const rect = event.currentTarget.getBoundingClientRect();
    const sample = snapPointSample(((event.clientX - rect.left) / PIXELS_PER_SECOND) * sampleRate);
    const value = laneValueAt(event.clientY - rect.top);
    remember();
    const key = nextKey();
    if (laneSource === 'pitch') {
      setBends(current => [...current, { key, startSample: sample, channel: 0, value }]
        .sort((a, b) => a.startSample - b.startSample));
    } else {
      setControllers(current => [...current, {
        key, startSample: sample, channel: 0, controller: Number(laneSource), value,
      }].sort((a, b) => a.startSample - b.startSample));
    }
  };

  const beginLaneDrag = (event: ReactPointerEvent, point: { key: string; startSample: number; value: number }) => {
    event.stopPropagation();
    event.preventDefault();
    laneDragRef.current = {
      key: point.key,
      startX: event.clientX,
      startY: event.clientY,
      startSample: point.startSample,
      startValue: point.value,
      before: cloneSnapshot(),
    };
    (event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId);
  };

  const updateLaneDrag = (event: ReactPointerEvent) => {
    const drag = laneDragRef.current;
    if (!drag) return;
    const deltaX = event.clientX - drag.startX;
    const deltaY = event.clientY - drag.startY;
    if (deltaX === 0 && deltaY === 0) return;
    if (!drag.historyPushed) {
      drag.historyPushed = true;
      remember(drag.before);
    }

    const startSample = snapPointSample(
      drag.startSample + (deltaX / PIXELS_PER_SECOND) * sampleRate);
    const value = laneValueAt(laneValueY(drag.startValue) + deltaY);
    if (laneSource === 'pitch') {
      setBends(current => current.map(item =>
        item.key === drag.key ? { ...item, startSample, value } : item));
    } else {
      setControllers(current => current.map(item =>
        item.key === drag.key ? { ...item, startSample, value } : item));
    }
  };

  const endLaneDrag = () => {
    laneDragRef.current = null;
  };

  const deleteLanePoint = (key: string) => {
    remember();
    if (laneSource === 'pitch') {
      setBends(current => current.filter(item => item.key !== key));
    } else {
      setControllers(current => current.filter(item => item.key !== key));
    }
  };

  const nudgeLanePoint = (
    point: { key: string; startSample: number; value: number },
    deltaSample: number,
    deltaValue: number,
  ) => {
    remember();
    // The engine keeps lane events with sample < clip length, so the last
    // valid position is length - 1 rather than length itself.
    const startSample = Math.max(0, Math.min(
      Math.max(0, clip.lengthSamples - 1), point.startSample + deltaSample));
    const value = Math.max(0, Math.min(laneMax, point.value + deltaValue));
    if (laneSource === 'pitch') {
      setBends(current => current.map(item =>
        item.key === point.key ? { ...item, startSample, value } : item));
    } else {
      setControllers(current => current.map(item =>
        item.key === point.key ? { ...item, startSample, value } : item));
    }
  };

  const commit = () => ({
    notes: notes.map(note => ({
      startSample: note.startSample,
      lengthSamples: note.lengthSamples,
      channel: note.channel,
      note: note.note,
      velocity: note.velocity,
    })),
    controllers: controllers.map(item => ({
      startSample: item.startSample,
      channel: item.channel,
      controller: item.controller,
      value: item.value,
    })),
    bends: bends.map(item => ({
      startSample: item.startSample,
      channel: item.channel,
      value: item.value,
    })),
  });

  const requestClose = () => {
    if (dirty) {
      setConfirmDiscard(true);
      return;
    }

    onClose();
  };

  const save = () => {
    if (dirty) {
      const data = commit();
      onSave(data.notes, data.controllers, data.bends);
    }
    onClose();
  };

  const bake = () => {
    if (dirty) {
      const data = commit();
      onSave(data.notes, data.controllers, data.bends);
    }
    onBake();
    onClose();
  };

  return (
    <dialog
      ref={dialogRef}
      className="modal wide-modal midi-editor-dialog"
      aria-labelledby={titleId}
      aria-modal="true"
      onCancel={event => { event.preventDefault(); requestClose(); }}
      onClick={event => { if (event.target === dialogRef.current) requestClose(); }}
    >
      <div className="modal-frame">
        <header className="modal-header">
          <h2 id={titleId}>
            <Music size={16} /> {t('MIDI notes')}
            <span className="midi-editor-sub">{trackName} · {clip.name}</span>
            {dirty && <span className="midi-unsaved-dot" title={t('Unsaved changes')} />}
          </h2>
          <button className="icon-button" aria-label={t('Close dialog')} onClick={requestClose}><X size={16} /></button>
        </header>
        <div className="midi-editor-toolbar">
          <span>{notes.length} {t('notes')}</span>
          <button
            className="icon-button compact"
            disabled={!canUndo}
            title={`${t('Undo')} (Ctrl+Z)`}
            aria-label={t('Undo')}
            onClick={undo}
          ><Undo2 size={13} /></button>
          <button
            className="icon-button compact"
            disabled={!canRedo}
            title={`${t('Redo')} (Ctrl+Y)`}
            aria-label={t('Redo')}
            onClick={redo}
          ><Redo2 size={13} /></button>
          <label className="midi-snap">
            <span>{t('Snap')}</span>
            <select
              value={snapDivision}
              onChange={event => setSnapDivision(Number(event.target.value))}
            >
              <option value={1}>1/4</option>
              <option value={2}>1/8</option>
              <option value={4}>1/16</option>
              <option value={8}>1/32</option>
              <option value={0}>{t('Off')}</option>
            </select>
          </label>
          <button
            className="tool-button"
            disabled={snapDivision <= 0 || notes.length === 0}
            onClick={quantize}
          >{t('Quantize')}</button>
          <label className="midi-lane-select">
            <span>{t('Controller')}</span>
            <select value={laneSource} onChange={event => setLaneSource(event.target.value)}>
              <option value="pitch">{t('Pitch bend')}</option>
              <option value="1">CC 1 · Mod</option>
              <option value="11">CC 11 · Expr</option>
              <option value="64">CC 64 · Sustain</option>
              <option value="7">CC 7 · Volume</option>
            </select>
          </label>
          {selectedNote && (
            <label className="midi-velocity">
              <span>{selected.length > 1 ? `${selected.length} × ` : ''}{t('Velocity')}</span>
              <input
                type="range" min={1} max={127} value={selectedNote.velocity}
                onPointerDown={() => remember()}
                onChange={event => setVelocity(Number(event.target.value))}
              />
              <span>{selectedNote.velocity}</span>
            </label>
          )}
          <span className="midi-editor-spacer" />
          {selected.length > 0 && (
            <button className="tool-button" onClick={deleteSelection}><Trash2 size={13} /> {t('Delete')}</button>
          )}
          {selected.length > 0 && (
            <button className="tool-button" onClick={duplicateSelection} title={`${t('Duplicate')} (Ctrl+D)`}><Copy size={13} /> {t('Duplicate')}</button>
          )}
          <button className="tool-button" onClick={bake}>{t('Bake MIDI to audio')}</button>
          <button className="tool-button primary" onClick={save}>{t('Save')}</button>
        </div>
        <div className="midi-editor-body">
          <div className="sr-only" role="status" aria-live="polite">
            {selectedNote
              ? `${noteName(selectedNote.note)} · ${t('Velocity')} ${selectedNote.velocity}`
              : `${notes.length} ${t('notes')}`}
          </div>
          <div className="midi-editor-notes">
            <div className="midi-keyboard" aria-hidden="true">
              {Array.from({ length: pitchCount }, (_, index) => {
                const note = HIGH_NOTE - index;
                const black = isBlackKey(note);
                const label = NOTE_NAMES[((note % 12) + 12) % 12] === 'C' ? noteName(note) : '';
                return (
                  <div key={note} className={`midi-key ${black ? 'black' : ''}`} style={{ height: ROW_HEIGHT }}>
                    {label && <span>{label}</span>}
                  </div>
                );
              })}
            </div>
            <div
              className="midi-grid"
              ref={gridRef}
              style={gridStyle}
              onPointerDown={event => { gridRef.current?.focus(); addNote(event); }}
              onPointerMove={updateDrag}
              onPointerUp={endDrag}
              onPointerCancel={endDrag}
              onKeyDown={event => {
                const mod = event.ctrlKey || event.metaKey;
                if (mod && event.key.toLowerCase() === 'z') {
                  event.preventDefault();
                  if (event.shiftKey) redo(); else undo();
                  return;
                }

                if (mod && event.key.toLowerCase() === 'y') {
                  event.preventDefault();
                  redo();
                  return;
                }

                if (mod && event.key.toLowerCase() === 'd') {
                  event.preventDefault();
                  duplicateSelection();
                  return;
                }

                if (mod && event.key.toLowerCase() === 'a') {
                  event.preventDefault();
                  setSelected(notes.map(note => note.key));
                  return;
                }

                if (mod && event.key.toLowerCase() === 's') {
                  event.preventDefault();
                  save();
                  return;
                }

                if ((event.key === 'Delete' || event.key === 'Backspace') && selected.length > 0) {
                  event.preventDefault();
                  deleteSelection();
                  return;
                }

                if (selected.length === 0) return;
                const step = Math.max(1, snapSamples);
                let deltaX = 0;
                let deltaNote = 0;
                if (event.key === 'ArrowLeft') deltaX = -step;
                else if (event.key === 'ArrowRight') deltaX = step;
                else if (event.key === 'ArrowUp') deltaNote = 1;
                else if (event.key === 'ArrowDown') deltaNote = -1;
                if (deltaX === 0 && deltaNote === 0) return;
                event.preventDefault();
                remember();
                const keys = new Set(selected);
                setNotes(current => current.map(note => {
                  if (!keys.has(note.key)) return note;
                  if (deltaNote !== 0) {
                    return { ...note, note: clamp(note.note + deltaNote, LOW_NOTE, HIGH_NOTE) };
                  }

                  return {
                    ...note,
                    startSample: clamp(
                      note.startSample + deltaX,
                      0,
                      Math.max(0, clip.lengthSamples - note.lengthSamples)),
                  };
                }));
              }}
              tabIndex={0}
              role="application"
              aria-label={t('MIDI notes')}
              aria-keyshortcuts="Control+Z Control+Y Control+A Control+D Delete ArrowUp ArrowDown ArrowLeft ArrowRight"
            >
              {notes.map(note => {
                const width = Math.max(4, (note.lengthSamples / sampleRate) * PIXELS_PER_SECOND);
                const left = (note.startSample / sampleRate) * PIXELS_PER_SECOND;
                const top = (HIGH_NOTE - note.note) * ROW_HEIGHT;
                const opacity = 0.45 + (note.velocity / 127) * 0.55;
                const selectedNoteItem = isSelected(note.key);
                return (
                  <div
                    key={note.key}
                    className={`midi-note ${selectedNoteItem ? 'selected' : ''}`}
                    style={{ left, top: top + 1, width, height: ROW_HEIGHT - 2, opacity }}
                    title={`${noteName(note.note)} · ${note.velocity}`}
                    role="button"
                    tabIndex={selectedNoteItem ? 0 : -1}
                    aria-label={`${noteName(note.note)} · ${t('Velocity')} ${note.velocity}`}
                    aria-pressed={selectedNoteItem}
                    onPointerDown={event => beginDrag(event, note)}
                    onDoubleClick={event => { event.stopPropagation(); removeNote(note.key); }}
                    onKeyDown={event => {
                      if (event.key === 'Enter' || event.key === ' ') {
                        event.preventDefault();
                        setSelected([note.key]);
                        onPreview(note.note, note.velocity);
                      }
                    }}
                  >
                    <span className="midi-note-resize" />
                  </div>
                );
              })}
            </div>
          </div>
          <div className="midi-editor-lane">
            <div className="midi-lane-label" aria-hidden="true">
              {laneSource === 'pitch' ? 'PB' : `CC${laneSource}`}
            </div>
            <div
              className="midi-lane-track"
              style={{ width: gridWidth, height: LANE_HEIGHT }}
              role="group"
              aria-label={laneSource === 'pitch' ? t('Pitch bend') : `CC ${laneSource}`}
              onPointerDown={addLanePoint}
              onPointerMove={updateLaneDrag}
              onPointerUp={endLaneDrag}
              onPointerCancel={endLaneDrag}
            >
              <svg
                className="midi-lane-svg"
                width={gridWidth}
                height={LANE_HEIGHT}
                aria-hidden="true"
              >
                {laneSource === 'pitch' && (
                  <line
                    x1={0} x2={gridWidth}
                    y1={laneValueY(8192)} y2={laneValueY(8192)}
                    stroke="rgba(255,255,255,0.18)"
                    strokeDasharray="3 4"
                  />
                )}
                <polyline
                  points={lanePolyline}
                  fill="none"
                  stroke="var(--cyan)"
                  strokeWidth={1.5}
                />
              </svg>
              {lanePoints.map(point => (
                <div
                  key={point.key}
                  className="midi-lane-point"
                  tabIndex={0}
                  role="slider"
                  aria-label={laneSource === 'pitch' ? t('Pitch bend point') : t('Controller point')}
                  aria-valuemin={0}
                  aria-valuemax={laneMax}
                  aria-valuenow={point.value}
                  aria-valuetext={laneSource === 'pitch' ? `${point.value - 8192}` : `${point.value}`}
                  style={{
                    left: (point.startSample / sampleRate) * PIXELS_PER_SECOND,
                    top: laneValueY(point.value),
                  }}
                  title={laneSource === 'pitch' ? `${point.value - 8192}` : `${point.value}`}
                  onPointerDown={event => beginLaneDrag(event, point)}
                  onDoubleClick={event => { event.stopPropagation(); deleteLanePoint(point.key); }}
                  onKeyDown={event => {
                    const horizontal = Math.max(1, Math.round(beatSamples / 4));
                    if (event.key === 'Delete' || event.key === 'Backspace') {
                      event.preventDefault();
                      deleteLanePoint(point.key);
                    } else if (event.key === 'ArrowLeft' || event.key === 'ArrowRight') {
                      event.preventDefault();
                      nudgeLanePoint(point, event.key === 'ArrowLeft' ? -horizontal : horizontal, 0);
                    } else if (event.key === 'ArrowUp' || event.key === 'ArrowDown') {
                      event.preventDefault();
                      const step = laneSource === 'pitch' ? 128 : 1;
                      nudgeLanePoint(point, 0, event.key === 'ArrowUp' ? step : -step);
                    }
                  }}
                />
              ))}
            </div>
          </div>
        </div>
        {confirmDiscard && (
          <div className="midi-discard" role="alertdialog" aria-label={t('Discard changes?')}>
            <strong>{t('Discard changes?')}</strong>
            <div className="midi-discard-actions">
              <button className="tool-button" onClick={() => setConfirmDiscard(false)}>{t('Keep editing')}</button>
              <button className="tool-button danger" onClick={onClose}>{t('Discard')}</button>
            </div>
          </div>
        )}
      </div>
    </dialog>
  );
}
