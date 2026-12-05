import {
  memo, useCallback, useEffect, useId, useMemo, useRef, useState,
} from 'react';
import type { PointerEvent as ReactPointerEvent } from 'react';
import {
  ClipboardPaste, Copy, Music, Pause, Pencil, Play, Redo2, Scissors, Square,
  Trash2, Undo2, X, ZoomIn, ZoomOut, MousePointer2,
} from 'lucide-react';
import { useI18n } from '../i18n';
import { useTimelinePlayhead } from '../timelinePlayhead';
import type {
  TimelineClipModel,
  TimelineMidiControllerModel,
  TimelineMidiNoteModel,
  TimelineMidiPitchBendModel,
} from '../timeline';
import {
  NOTE_NAMES, clamp, filterSelection, isBlackKey, noteBounds, noteInViewport,
  noteName, quantizeSample, snapSample,
} from '../midiEditorMath';
import type {
  KeyboardEvent as ReactKeyboardEvent,
  MouseEvent as ReactMouseEvent,
  WheelEvent as ReactWheelEvent,
} from 'react';

const MIN_ROW_HEIGHT = 7;
const MAX_ROW_HEIGHT = 22;
const DEFAULT_ROW_HEIGHT = 12;
const MIN_PIXELS_PER_SECOND = 30;
const MAX_PIXELS_PER_SECOND = 520;
const DEFAULT_PIXELS_PER_SECOND = 120;
const KEY_WIDTH = 46;
const RULER_HEIGHT = 18;
const VELOCITY_HEIGHT = 56;
const LANE_HEIGHT = 76;
const LOW_NOTE = 0;
const HIGH_NOTE = 127;
const PITCH_COUNT = HIGH_NOTE - LOW_NOTE + 1;
const VIRTUAL_MARGIN = 180;
const HISTORY_LIMIT = 100;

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
  kind: 'move' | 'resize' | 'create';
  key: string;
  startX: number;
  startY: number;
  start: Record<string, NoteSnapshot>;
  before: EditorSnapshot;
  createStartSample?: number;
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

type VelocityDragState = {
  key: string;
  startY: number;
  startVelocity: number;
  before: EditorSnapshot;
  historyPushed?: boolean;
};

type MarqueeState = {
  startX: number;
  startY: number;
  x: number;
  y: number;
  additive: boolean;
};

type ClipboardState = {
  notes: TimelineMidiNoteModel[];
};

type SnapOption = {
  id: string;
  label: string;
  divisionsPerQuarter: number;
  triplet: boolean;
};

const SNAP_OPTIONS: SnapOption[] = [
  { id: '1/4', label: '1/4', divisionsPerQuarter: 1, triplet: false },
  { id: '1/8', label: '1/8', divisionsPerQuarter: 2, triplet: false },
  { id: '1/16', label: '1/16', divisionsPerQuarter: 4, triplet: false },
  { id: '1/32', label: '1/32', divisionsPerQuarter: 8, triplet: false },
  { id: '1/8T', label: '1/8 T', divisionsPerQuarter: 2, triplet: true },
  { id: '1/16T', label: '1/16 T', divisionsPerQuarter: 4, triplet: true },
];

let noteKeyCounter = 0;
const nextKey = () => `midi-item-${Date.now().toString(36)}-${noteKeyCounter++}`;

const laneValueY = (value: number, max: number) =>
  LANE_HEIGHT - 8 - (clamp(value, 0, max) / max) * (LANE_HEIGHT - 16);

const laneValueAt = (y: number, max: number) =>
  Math.round(clamp((LANE_HEIGHT - 8 - y) / (LANE_HEIGHT - 16) * max, 0, max));

const velocityHeight = (velocity: number) =>
  Math.max(2, Math.round((clamp(velocity, 1, 127) / 127) * (VELOCITY_HEIGHT - 10)));

const MidiNoteView = memo(function MidiNoteView({
  note,
  selected,
  rowHeight,
  pixelsPerSecond,
  sampleRate,
  onPointerDown,
  onDoubleClick,
  onKeyDown,
}: {
  note: EditableNote;
  selected: boolean;
  rowHeight: number;
  pixelsPerSecond: number;
  sampleRate: number;
  onPointerDown: (event: ReactPointerEvent, note: EditableNote) => void;
  onDoubleClick: (event: ReactMouseEvent, note: EditableNote) => void;
  onKeyDown: (event: ReactKeyboardEvent, note: EditableNote) => void;
}) {
  const width = Math.max(4, (note.lengthSamples / sampleRate) * pixelsPerSecond);
  const left = (note.startSample / sampleRate) * pixelsPerSecond;
  const top = (HIGH_NOTE - note.note) * rowHeight;
  return (
    <div
      className={`midi-note ${selected ? 'selected' : ''}`}
      style={{
        left,
        top: top + 1,
        width,
        height: Math.max(4, rowHeight - 2),
        opacity: 0.45 + (note.velocity / 127) * 0.55,
      }}
      title={`${noteName(note.note)} · ${note.velocity}`}
      role="button"
      tabIndex={selected ? 0 : -1}
      aria-label={`${noteName(note.note)} · ${note.velocity}`}
      aria-pressed={selected}
      onPointerDown={event => onPointerDown(event, note)}
      onDoubleClick={event => onDoubleClick(event, note)}
      onKeyDown={event => onKeyDown(event, note)}
    >
      <span className="midi-note-resize" />
    </div>
  );
});

export default function MidiEditorDialog({
  trackName,
  clip,
  sampleRate,
  tempo,
  timeSignatureNumerator,
  timeSignatureDenominator,
  playing,
  playheadSample,
  onSave,
  onBake,
  onPreview,
  onPlay,
  onPause,
  onStop,
  onSeek,
  onClose,
}: {
  trackName: string;
  clip: TimelineClipModel;
  sampleRate: number;
  tempo: number;
  timeSignatureNumerator: number;
  timeSignatureDenominator: number;
  playing: boolean;
  playheadSample: number;
  onSave: (
    notes: TimelineMidiNoteModel[],
    controllers: TimelineMidiControllerModel[],
    bends: TimelineMidiPitchBendModel[],
  ) => void;
  onBake: () => void;
  onPreview: (note: number, velocity: number) => void;
  onPlay: () => void;
  onPause: () => void;
  onStop: () => void;
  onSeek: (sample: number) => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const dialogRef = useRef<HTMLDialogElement>(null);
  const previousFocus = useRef<HTMLElement | null>(null);
  const titleId = useId();
  const bodyRef = useRef<HTMLDivElement>(null);
  const gridRef = useRef<HTMLDivElement>(null);
  const dragRef = useRef<DragState | null>(null);
  const laneDragRef = useRef<LaneDragState | null>(null);
  const velocityDragRef = useRef<VelocityDragState | null>(null);
  const marqueeRef = useRef<MarqueeState | null>(null);
  const scrollFrameRef = useRef(0);
  const dragFrameRef = useRef(0);
  const laneFrameRef = useRef(0);
  const velocityFrameRef = useRef(0);
  const pendingDragPoint = useRef<{ x: number; y: number } | null>(null);
  const pendingLanePoint = useRef<{ x: number; y: number } | null>(null);
  const pendingVelocityY = useRef<number | null>(null);
  const historyRef = useRef<EditorSnapshot[]>([]);
  const futureRef = useRef<EditorSnapshot[]>([]);
  const clipboardRef = useRef<ClipboardState | null>(null);
  const previewRef = useRef(onPreview);
  previewRef.current = onPreview;

  const [notes, setNotes] = useState<EditableNote[]>(() =>
    (clip.midiNotes ?? []).map(note => ({ ...note, key: nextKey() })));
  const [controllers, setControllers] = useState<EditableController[]>(() =>
    (clip.midiControllers ?? []).map(item => ({ ...item, key: nextKey() })));
  const [bends, setBends] = useState<EditableBend[]>(() =>
    (clip.midiPitchBends ?? []).map(item => ({ ...item, key: nextKey() })));
  const [selected, setSelected] = useState<Set<string>>(() => new Set());
  const [snapId, setSnapId] = useState('1/16');
  const [quantizeStrength, setQuantizeStrength] = useState(1);
  const [quantizeSelectedOnly, setQuantizeSelectedOnly] = useState(false);
  const [tool, setTool] = useState<'select' | 'draw'>('draw');
  const [laneSource, setLaneSource] = useState<'pitch' | 'cc'>('pitch');
  const [ccNumber, setCcNumber] = useState(1);
  const [pixelsPerSecond, setPixelsPerSecond] = useState(DEFAULT_PIXELS_PER_SECOND);
  const [rowHeight, setRowHeight] = useState(DEFAULT_ROW_HEIGHT);
  const [followPlayhead, setFollowPlayhead] = useState(true);
  const [dirty, setDirty] = useState(false);
  const [, setHistoryTick] = useState(0);
  const [hasClipboard, setHasClipboard] = useState(false);
  const [confirmDiscard, setConfirmDiscard] = useState(false);
  const [viewport, setViewport] = useState({ left: 0, top: 0, width: 0, height: 0 });
  const [marquee, setMarquee] = useState<MarqueeState | null>(null);
  const currentPlayhead = useTimelinePlayhead(playheadSample);

  const quarterSamples = Math.max(1, Math.round(sampleRate * 60 / Math.max(20, tempo)));
  const beatsPerBar = Math.max(1, Math.round(timeSignatureNumerator || 4));
  const denominator = Math.max(1, Math.round(timeSignatureDenominator || 4));
  const beatSamples = Math.max(1, Math.round(quarterSamples * 4 / denominator));
  const barSamples = Math.max(1, Math.round(beatSamples * beatsPerBar));
  const snapOption = SNAP_OPTIONS.find(option => option.id === snapId) ?? null;
  const snapSamples = snapOption
    ? Math.max(1, Math.round(quarterSamples /
        (snapOption.divisionsPerQuarter * (snapOption.triplet ? 1.5 : 1))))
    : 1;
  const clipSeconds = clip.lengthSamples / sampleRate;
  const gridWidth = Math.max(
    240,
    Math.round(clipSeconds * pixelsPerSecond),
    Math.max(0, viewport.width - KEY_WIDTH));
  const gridHeight = PITCH_COUNT * rowHeight;
  const laneMax = laneSource === 'pitch' ? 16383 : 127;
  const barPixels = (barSamples / sampleRate) * pixelsPerSecond;
  const noteByKey = useMemo(() => new Map(notes.map(note => [note.key, note])), [notes]);
  const selectedNote = useMemo(
    () => notes.find(note => selected.has(note.key)) ?? null,
    [notes, selected]);

  const markDirty = useCallback(() => setDirty(true), []);
  const previewNote = useCallback((note: number, velocity: number) => {
    previewRef.current(note, velocity);
  }, []);

  const snapshot = useCallback((): EditorSnapshot => ({
    notes: notes.slice(),
    controllers: controllers.slice(),
    bends: bends.slice(),
  }), [notes, controllers, bends]);

  const remember = useCallback((before?: EditorSnapshot) => {
    historyRef.current.push(before ?? snapshot());
    const limit = notes.length > 5000 ? 40 : HISTORY_LIMIT;
    if (historyRef.current.length > limit) {
      historyRef.current.splice(0, historyRef.current.length - limit);
    }
    futureRef.current = [];
    setDirty(true);
    setHistoryTick(tick => tick + 1);
  }, [notes.length, snapshot]);

  const applySnapshot = useCallback((snapshotValue: EditorSnapshot) => {
    setNotes(snapshotValue.notes);
    setControllers(snapshotValue.controllers);
    setBends(snapshotValue.bends);
    setSelected(current => filterSelection(current, snapshotValue.notes));
    setDirty(true);
    setHistoryTick(tick => tick + 1);
  }, []);

  const undo = useCallback(() => {
    const previous = historyRef.current.pop();
    if (!previous) return;
    futureRef.current.push(snapshot());
    applySnapshot(previous);
  }, [applySnapshot, snapshot]);

  const redo = useCallback(() => {
    const next = futureRef.current.pop();
    if (!next) return;
    historyRef.current.push(snapshot());
    applySnapshot(next);
  }, [applySnapshot, snapshot]);

  const canUndo = historyRef.current.length > 0;
  const canRedo = futureRef.current.length > 0;

  const updateViewport = useCallback(() => {
    const element = bodyRef.current;
    if (!element) return;
    setViewport(current => {
      if (current.left === element.scrollLeft &&
          current.top === element.scrollTop &&
          current.width === element.clientWidth &&
          current.height === element.clientHeight) {
        return current;
      }

      return {
        left: element.scrollLeft,
        top: element.scrollTop,
        width: element.clientWidth,
        height: element.clientHeight,
      };
    });
  }, []);

  const requestViewportUpdate = useCallback(() => {
    if (scrollFrameRef.current) return;
    scrollFrameRef.current = requestAnimationFrame(() => {
      scrollFrameRef.current = 0;
      updateViewport();
    });
  }, [updateViewport]);

  useEffect(() => {
    const dialog = dialogRef.current;
    previousFocus.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    dialog?.showModal();
    requestAnimationFrame(() => {
      const container = bodyRef.current;
      if (container) {
        container.scrollTop = Math.max(0, (HIGH_NOTE - 60) * DEFAULT_ROW_HEIGHT - container.clientHeight / 2);
      }
      updateViewport();
      gridRef.current?.focus();
    });

    return () => {
      dialog?.close();
      previousFocus.current?.focus();
    };
  }, [updateViewport]);

  useEffect(() => {
    const element = bodyRef.current;
    if (!element || typeof ResizeObserver === 'undefined') return;
    const observer = new ResizeObserver(requestViewportUpdate);
    observer.observe(element);
    return () => observer.disconnect();
  }, [requestViewportUpdate]);

  useEffect(() => {
    requestViewportUpdate();
  }, [pixelsPerSecond, rowHeight, requestViewportUpdate]);

  useEffect(() => () => {
    if (scrollFrameRef.current) cancelAnimationFrame(scrollFrameRef.current);
    if (dragFrameRef.current) cancelAnimationFrame(dragFrameRef.current);
    if (laneFrameRef.current) cancelAnimationFrame(laneFrameRef.current);
    if (velocityFrameRef.current) cancelAnimationFrame(velocityFrameRef.current);
  }, []);

  const gridStyle = useMemo(() => {
    const beatPixels = (beatSamples / sampleRate) * pixelsPerSecond;
    const barPixelsLocal = (barSamples / sampleRate) * pixelsPerSecond;
    const snapPixels = (snapSamples / sampleRate) * pixelsPerSecond;
    const backgrounds = [
      `repeating-linear-gradient(to bottom, rgba(255,255,255,0.07) 0 1px, transparent 1px ${rowHeight}px)`,
    ];
    if (barPixelsLocal >= 4) {
      backgrounds.push(
        `repeating-linear-gradient(to right, rgba(255,255,255,0.16) 0 1px, transparent 1px ${barPixelsLocal}px)`);
    }
    if (beatPixels >= 4) {
      backgrounds.push(
        `repeating-linear-gradient(to right, rgba(255,255,255,0.09) 0 1px, transparent 1px ${beatPixels}px)`);
    }
    if (snapPixels >= 4) {
      backgrounds.push(
        `repeating-linear-gradient(to right, rgba(255,255,255,0.035) 0 1px, transparent 1px ${snapPixels}px)`);
    }
    return { width: gridWidth, height: gridHeight, backgroundImage: backgrounds.join(',') };
  }, [beatSamples, barSamples, gridHeight, gridWidth, pixelsPerSecond, rowHeight, sampleRate, snapSamples]);

  const gridView = useMemo(() => ({
    left: Math.max(0, viewport.left - KEY_WIDTH),
    right: Math.max(0, viewport.left + viewport.width - KEY_WIDTH),
    top: Math.max(0, viewport.top - RULER_HEIGHT),
    bottom: Math.max(0,
      viewport.top + viewport.height - RULER_HEIGHT - VELOCITY_HEIGHT - LANE_HEIGHT),
  }), [viewport]);

  const visibleNotes = useMemo(() => {
    if (viewport.width <= 0 || viewport.height <= 0) return [];
    return notes.filter(note =>
      noteInViewport(note, sampleRate, pixelsPerSecond, rowHeight, gridView, VIRTUAL_MARGIN));
  }, [gridView, notes, pixelsPerSecond, rowHeight, sampleRate, viewport.height, viewport.width]);

  const visibleLanePoints = useMemo(() => {
    const points = laneSource === 'pitch'
      ? bends
      : controllers.filter(item => item.controller === ccNumber);
    if (viewport.width <= 0) return [];
    return points.filter(point => {
      const x = (point.startSample / sampleRate) * pixelsPerSecond;
      return x >= gridView.left - VIRTUAL_MARGIN && x <= gridView.right + VIRTUAL_MARGIN;
    });
  }, [bends, ccNumber, controllers, gridView, laneSource, pixelsPerSecond, sampleRate, viewport.width]);

  const lanePolyline = useMemo(() => [...visibleLanePoints]
    .sort((a, b) => a.startSample - b.startSample)
    .map(point => `${(point.startSample / sampleRate) * pixelsPerSecond},${laneValueY(point.value, laneMax)}`)
    .join(' '), [laneMax, pixelsPerSecond, sampleRate, visibleLanePoints]);

  const rulerLabels = useMemo(() => {
    if (barPixels <= 0) return [];
    const first = Math.max(0, Math.floor(gridView.left / barPixels) - 1);
    const last = Math.min(
      Math.ceil(clip.lengthSamples / barSamples),
      Math.ceil(gridView.right / barPixels) + 1);
    const step = Math.max(1, Math.ceil(46 / barPixels));
    const labels: Array<{ bar: number; x: number }> = [];
    for (let bar = first; bar <= last; bar += step) {
      labels.push({ bar, x: bar * barPixels });
    }
    return labels;
  }, [barPixels, barSamples, clip.lengthSamples, gridView.left, gridView.right]);

  const playheadX = ((currentPlayhead - clip.startSample) / sampleRate) * pixelsPerSecond;
  const playheadVisible = playheadX >= 0 && playheadX <= gridWidth;

  useEffect(() => {
    if (!playing || !followPlayhead || !playheadVisible) return;
    const element = bodyRef.current;
    if (!element) return;
    const x = playheadX + KEY_WIDTH;
    const left = element.scrollLeft + KEY_WIDTH;
    const right = element.scrollLeft + element.clientWidth - 32;
    if (x < left || x > right) {
      element.scrollLeft = Math.max(0, x - 72);
      requestViewportUpdate();
    }
  }, [followPlayhead, playheadVisible, playheadX, playing, requestViewportUpdate]);

  const positionFromEvent = (event: ReactPointerEvent) => {
    const rect = gridRef.current?.getBoundingClientRect();
    if (!rect) return null;
    return {
      x: event.clientX - rect.left,
      y: event.clientY - rect.top,
      sample: Math.max(0, ((event.clientX - rect.left) / pixelsPerSecond) * sampleRate),
    };
  };

  const pitchAt = (y: number) =>
    clamp(HIGH_NOTE - Math.floor(y / rowHeight), LOW_NOTE, HIGH_NOTE);

  const createNote = useCallback((point: { sample: number; y: number }) => {
    const startSample = snapSample(point.sample, snapSamples, clip.lengthSamples - 1);
    const defaultLength = snapOption ? snapSamples : Math.max(1, Math.round(quarterSamples / 4));
    const lengthSamples = Math.min(defaultLength, clip.lengthSamples - startSample);
    if (lengthSamples <= 0) return null;
    const note: EditableNote = {
      key: nextKey(),
      startSample,
      lengthSamples,
      channel: 0,
      note: pitchAt(point.y),
      velocity: 100,
    };
    remember();
    setNotes(current => [...current, note].sort((a, b) => a.startSample - b.startSample));
    setSelected(new Set([note.key]));
    previewNote(note.note, note.velocity);
    return note;
  }, [clip.lengthSamples, previewNote, quarterSamples, remember, snapOption, snapSamples]);

  const addNote = (event: ReactPointerEvent) => {
    if (event.target !== event.currentTarget) return;
    if (event.button !== 0) return;
    const point = positionFromEvent(event);
    if (!point) return;
    if (tool === 'select') {
      const start = { startX: point.x, startY: point.y, x: point.x, y: point.y, additive: event.shiftKey || event.ctrlKey || event.metaKey };
      marqueeRef.current = start;
      setMarquee(start);
      if (!start.additive) setSelected(new Set());
      (event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId);
      return;
    }

    const note = createNote(point);
    if (!note) return;
    dragRef.current = {
      kind: 'create',
      key: note.key,
      startX: event.clientX,
      startY: event.clientY,
      start: {},
      before: snapshot(),
      createStartSample: note.startSample,
      historyPushed: true,
    };
    gridRef.current?.setPointerCapture?.(event.pointerId);
  };

  const beginDrag = useCallback((event: ReactPointerEvent, note: EditableNote) => {
    event.stopPropagation();
    event.preventDefault();
    gridRef.current?.focus();
    const additive = event.ctrlKey || event.metaKey || event.shiftKey;
    if (additive) {
      setSelected(current => {
        const next = new Set(current);
        if (next.has(note.key)) next.delete(note.key);
        else next.add(note.key);
        return next;
      });
      return;
    }

    const nextSelection = selected.has(note.key) ? new Set(selected) : new Set([note.key]);
    if (!selected.has(note.key)) setSelected(nextSelection);
    previewNote(note.note, note.velocity);
    const rect = gridRef.current?.getBoundingClientRect();
    if (!rect) return;
    const x = event.clientX - rect.left;
    const width = Math.max(4, (note.lengthSamples / sampleRate) * pixelsPerSecond);
    const left = (note.startSample / sampleRate) * pixelsPerSecond;
    const resizeThreshold = Math.min(8, Math.max(3, width / 3));
    const resizing = x >= left + width - resizeThreshold;
    const start: Record<string, NoteSnapshot> = {};
    for (const key of nextSelection) {
      const item = noteByKey.get(key);
      if (item) {
        start[key] = {
          startSample: item.startSample,
          lengthSamples: item.lengthSamples,
          note: item.note,
        };
      }
    }

    dragRef.current = {
      kind: resizing && nextSelection.size === 1 ? 'resize' : 'move',
      key: note.key,
      startX: event.clientX,
      startY: event.clientY,
      start,
      before: snapshot(),
    };
    (event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId);
  }, [noteByKey, pixelsPerSecond, previewNote, sampleRate, selected, snapshot]);

  const updateDragAt = useCallback((clientX: number, clientY: number) => {
    const drag = dragRef.current;
    if (!drag) return;
    const rect = gridRef.current?.getBoundingClientRect();
    if (!rect) return;
    if (drag.kind === 'create') {
      const note = notes.find(item => item.key === drag.key);
      if (!note) return;
      const pointerSample = Math.max(0, ((clientX - rect.left) / pixelsPerSecond) * sampleRate);
      const length = Math.max(
        snapSamples,
        snapSample(
          pointerSample - (drag.createStartSample ?? note.startSample),
          snapSamples,
          clip.lengthSamples - note.startSample));
      setNotes(current => current.map(item => item.key === drag.key
        ? { ...item, lengthSamples: clamp(length, 1, clip.lengthSamples - item.startSample) }
        : item));
      markDirty();
      return;
    }

    const deltaX = clientX - drag.startX;
    const deltaY = clientY - drag.startY;
    if (deltaX === 0 && deltaY === 0) return;
    if (!drag.historyPushed) {
      drag.historyPushed = true;
      remember(drag.before);
    }

    const deltaSamples = (deltaX / pixelsPerSecond) * sampleRate;
    const deltaPitch = -Math.round(deltaY / rowHeight);
    setNotes(current => current.map(note => {
      const snapshot = drag.start[note.key];
      if (!snapshot) return note;
      if (drag.kind === 'move') {
        const nextStart = snapSample(
          snapshot.startSample + deltaSamples,
          snapSamples,
          Math.max(0, clip.lengthSamples - note.lengthSamples));
        return {
          ...note,
          startSample: nextStart,
          note: clamp(snapshot.note + deltaPitch, LOW_NOTE, HIGH_NOTE),
        };
      }

      if (note.key !== drag.key) return note;
      const nextLength = Math.max(snapSamples, snapSample(
        snapshot.lengthSamples + deltaSamples, snapSamples, clip.lengthSamples - note.startSample));
      return {
        ...note,
        lengthSamples: Math.min(nextLength, clip.lengthSamples - note.startSample),
      };
    }));
    markDirty();
  }, [clip.lengthSamples, markDirty, notes, pixelsPerSecond, remember, rowHeight, sampleRate, snapSamples]);

  const flushDragFrame = useCallback(() => {
    if (dragFrameRef.current) {
      cancelAnimationFrame(dragFrameRef.current);
      dragFrameRef.current = 0;
    }
    const point = pendingDragPoint.current;
    pendingDragPoint.current = null;
    if (point) updateDragAt(point.x, point.y);
  }, [updateDragAt]);

  const queueDrag = useCallback((clientX: number, clientY: number) => {
    pendingDragPoint.current = { x: clientX, y: clientY };
    if (dragFrameRef.current) return;
    dragFrameRef.current = requestAnimationFrame(() => {
      dragFrameRef.current = 0;
      const point = pendingDragPoint.current;
      pendingDragPoint.current = null;
      if (point) updateDragAt(point.x, point.y);
    });
  }, [updateDragAt]);

  const endDrag = useCallback(() => {
    flushDragFrame();
    dragRef.current = null;
    setNotes(current => [...current].sort((a, b) => a.startSample - b.startSample));
  }, [flushDragFrame]);

  const updateMarquee = useCallback((x: number, y: number) => {
    const current = marqueeRef.current;
    if (!current) return;
    const next = { ...current, x, y };
    marqueeRef.current = next;
    setMarquee(next);
  }, []);

  const finishMarquee = useCallback(() => {
    const current = marqueeRef.current;
    marqueeRef.current = null;
    setMarquee(null);
    if (!current) return;
    const left = Math.min(current.startX, current.x);
    const right = Math.max(current.startX, current.x);
    const top = Math.min(current.startY, current.y);
    const bottom = Math.max(current.startY, current.y);
    if (Math.abs(right - left) < 3 || Math.abs(bottom - top) < 3) return;
    const hits = notes.filter(note => {
      const bounds = noteBounds(note, sampleRate, pixelsPerSecond, rowHeight);
      return bounds.right >= left && bounds.left <= right &&
        bounds.bottom >= top && bounds.top <= bottom;
    });
    setSelected(prev => {
      const next = current.additive ? new Set(prev) : new Set<string>();
      for (const note of hits) next.add(note.key);
      return next;
    });
  }, [notes, pixelsPerSecond, rowHeight, sampleRate]);

  const onGridPointerMove = (event: ReactPointerEvent) => {
    if (marqueeRef.current) {
      const point = positionFromEvent(event);
      if (point) updateMarquee(point.x, point.y);
      return;
    }
    if (dragRef.current) {
      queueDrag(event.clientX, event.clientY);
    }
  };

  const onGridPointerUp = () => {
    if (marqueeRef.current) {
      finishMarquee();
      return;
    }
    endDrag();
  };

  const deleteSelection = useCallback(() => {
    if (selected.size === 0) return;
    remember();
    setNotes(current => current.filter(note => !selected.has(note.key)));
    setSelected(new Set());
  }, [remember, selected]);

  const transposeSelection = useCallback((semitones: number) => {
    if (selected.size === 0) return;
    remember();
    setNotes(current => current.map(note => selected.has(note.key)
      ? { ...note, note: clamp(note.note + semitones, LOW_NOTE, HIGH_NOTE) }
      : note));
  }, [remember, selected]);

  const copySelection = useCallback(() => {
    if (selected.size === 0) return;
    clipboardRef.current = {
      notes: notes
        .filter(note => selected.has(note.key))
        .map(note => ({
          startSample: note.startSample,
          lengthSamples: note.lengthSamples,
          channel: note.channel,
          note: note.note,
          velocity: note.velocity,
        })),
    };
    setHasClipboard(true);
  }, [notes, selected]);

  const cutSelection = useCallback(() => {
    copySelection();
    deleteSelection();
  }, [copySelection, deleteSelection]);

  const pasteSelection = useCallback(() => {
    const clipboard = clipboardRef.current;
    if (!clipboard || clipboard.notes.length === 0) return;
    const earliest = Math.min(...clipboard.notes.map(note => note.startSample));
    const playheadInside = currentPlayhead >= clip.startSample &&
      currentPlayhead < clip.startSample + clip.lengthSamples;
    const target = playheadInside ? currentPlayhead - clip.startSample : 0;
    const shift = target - earliest;
    remember();
    const copies = clipboard.notes.map(note => {
      const startSample = clamp(
        note.startSample + shift,
        0,
        Math.max(0, clip.lengthSamples - note.lengthSamples));
      return { ...note, key: nextKey(), startSample };
    });
    setNotes(current => [...current, ...copies].sort((a, b) => a.startSample - b.startSample));
    setSelected(new Set(copies.map(note => note.key)));
  }, [clip.lengthSamples, clip.startSample, currentPlayhead, remember]);

  const duplicateSelection = useCallback(() => {
    if (selected.size === 0) return;
    remember();
    const shift = Math.max(1, Math.round(beatSamples));
    const copies: EditableNote[] = [];
    for (const note of notes) {
      if (!selected.has(note.key)) continue;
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
    setSelected(new Set(copies.map(note => note.key)));
  }, [beatSamples, clip.lengthSamples, notes, remember, selected]);

  const setVelocity = useCallback((value: number) => {
    if (selected.size === 0) return;
    markDirty();
    const velocity = clamp(Math.round(value), 1, 127);
    setNotes(current => current.map(note => selected.has(note.key)
      ? { ...note, velocity }
      : note));
  }, [markDirty, selected]);

  const quantize = useCallback(() => {
    if (!snapOption || notes.length === 0) return;
    const keys = quantizeSelectedOnly && selected.size > 0 ? selected : null;
    remember();
    setNotes(current => current
      .map(note => {
        if (keys && !keys.has(note.key)) return note;
        return {
          ...note,
          startSample: quantizeSample(
            note.startSample,
            snapSamples,
            Math.max(0, clip.lengthSamples - note.lengthSamples),
            quantizeStrength),
        };
      })
      .sort((a, b) => a.startSample - b.startSample));
  }, [clip.lengthSamples, notes.length, quantizeSelectedOnly, quantizeStrength, remember, selected, snapOption, snapSamples]);

  const addLanePoint = (event: ReactPointerEvent) => {
    if (event.target !== event.currentTarget) return;
    if (event.button !== 0) return;
    const rect = event.currentTarget.getBoundingClientRect();
    const sample = snapSample(
      ((event.clientX - rect.left) / pixelsPerSecond) * sampleRate,
      snapSamples,
      Math.max(0, clip.lengthSamples - 1));
    const value = laneValueAt(event.clientY - rect.top, laneMax);
    remember();
    const key = nextKey();
    if (laneSource === 'pitch') {
      setBends(current => [...current, { key, startSample: sample, channel: 0, value }]
        .sort((a, b) => a.startSample - b.startSample));
    } else {
      setControllers(current => [...current, {
        key, startSample: sample, channel: 0, controller: ccNumber, value,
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
      before: snapshot(),
    };
    (event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId);
  };

  const updateLaneDragAt = useCallback((clientX: number, clientY: number) => {
    const drag = laneDragRef.current;
    if (!drag) return;
    const deltaX = clientX - drag.startX;
    const deltaY = clientY - drag.startY;
    if (deltaX === 0 && deltaY === 0) return;
    if (!drag.historyPushed) {
      drag.historyPushed = true;
      remember(drag.before);
    }

    const startSample = snapSample(
      drag.startSample + (deltaX / pixelsPerSecond) * sampleRate,
      snapSamples,
      Math.max(0, clip.lengthSamples - 1));
    const value = laneValueAt(laneValueY(drag.startValue, laneMax) + deltaY, laneMax);
    if (laneSource === 'pitch') {
      setBends(current => current.map(item =>
        item.key === drag.key ? { ...item, startSample, value } : item));
    } else {
      setControllers(current => current.map(item =>
        item.key === drag.key ? { ...item, startSample, value } : item));
    }
    markDirty();
  }, [clip.lengthSamples, laneMax, laneSource, markDirty, pixelsPerSecond, remember, sampleRate, snapSamples]);

  const flushLaneDragFrame = useCallback(() => {
    if (laneFrameRef.current) {
      cancelAnimationFrame(laneFrameRef.current);
      laneFrameRef.current = 0;
    }
    const point = pendingLanePoint.current;
    pendingLanePoint.current = null;
    if (point) updateLaneDragAt(point.x, point.y);
  }, [updateLaneDragAt]);

  const queueLaneDrag = useCallback((clientX: number, clientY: number) => {
    pendingLanePoint.current = { x: clientX, y: clientY };
    if (laneFrameRef.current) return;
    laneFrameRef.current = requestAnimationFrame(() => {
      laneFrameRef.current = 0;
      const point = pendingLanePoint.current;
      pendingLanePoint.current = null;
      if (point) updateLaneDragAt(point.x, point.y);
    });
  }, [updateLaneDragAt]);

  const endLaneDrag = () => {
    flushLaneDragFrame();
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
    const startSample = clamp(point.startSample + deltaSample, 0, Math.max(0, clip.lengthSamples - 1));
    const value = clamp(point.value + deltaValue, 0, laneMax);
    if (laneSource === 'pitch') {
      setBends(current => current.map(item =>
        item.key === point.key ? { ...item, startSample, value } : item));
    } else {
      setControllers(current => current.map(item =>
        item.key === point.key ? { ...item, startSample, value } : item));
    }
  };

  const beginVelocityDrag = (event: ReactPointerEvent, note: EditableNote) => {
    event.stopPropagation();
    event.preventDefault();
    if (!selected.has(note.key)) setSelected(new Set([note.key]));
    velocityDragRef.current = {
      key: note.key,
      startY: event.clientY,
      startVelocity: note.velocity,
      before: snapshot(),
    };
    (event.currentTarget as HTMLElement).setPointerCapture?.(event.pointerId);
  };

  const updateVelocityDragAt = useCallback((clientY: number) => {
    const drag = velocityDragRef.current;
    if (!drag) return;
    const deltaY = clientY - drag.startY;
    if (Math.abs(deltaY) < 1) return;
    if (!drag.historyPushed) {
      drag.historyPushed = true;
      remember(drag.before);
    }
    const value = clamp(Math.round(drag.startVelocity - (deltaY / (VELOCITY_HEIGHT - 10)) * 127), 1, 127);
    setNotes(current => current.map(note => note.key === drag.key ? { ...note, velocity: value } : note));
    markDirty();
  }, [markDirty, remember]);

  const flushVelocityDragFrame = useCallback(() => {
    if (velocityFrameRef.current) {
      cancelAnimationFrame(velocityFrameRef.current);
      velocityFrameRef.current = 0;
    }
    const y = pendingVelocityY.current;
    pendingVelocityY.current = null;
    if (y !== null) updateVelocityDragAt(y);
  }, [updateVelocityDragAt]);

  const queueVelocityDrag = useCallback((clientY: number) => {
    pendingVelocityY.current = clientY;
    if (velocityFrameRef.current) return;
    velocityFrameRef.current = requestAnimationFrame(() => {
      velocityFrameRef.current = 0;
      const y = pendingVelocityY.current;
      pendingVelocityY.current = null;
      if (y !== null) updateVelocityDragAt(y);
    });
  }, [updateVelocityDragAt]);

  const endVelocityDrag = () => {
    flushVelocityDragFrame();
    velocityDragRef.current = null;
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

  const autoSave = () => {
    if (!dirty) return;
    const data = commit();
    onSave(data.notes, data.controllers, data.bends);
    setDirty(false);
  };

  const requestClose = () => {
    if (dirty) {
      setConfirmDiscard(true);
      return;
    }
    onClose();
  };

  const save = () => {
    autoSave();
    onClose();
  };

  const bake = () => {
    autoSave();
    onBake();
    onClose();
  };

  const playClip = () => {
    autoSave();
    if (currentPlayhead < clip.startSample || currentPlayhead >= clip.startSample + clip.lengthSamples) {
      onSeek(clip.startSample);
    }
    onPlay();
  };

  const fitClip = () => {
    const width = Math.max(120, (bodyRef.current?.clientWidth ?? 720) - KEY_WIDTH - 24);
    setPixelsPerSecond(clamp(width / Math.max(0.25, clipSeconds), MIN_PIXELS_PER_SECOND, MAX_PIXELS_PER_SECOND));
  };

  const handleWheel = (event: ReactWheelEvent) => {
    if (!event.ctrlKey && !event.altKey) return;
    event.preventDefault();
    if (event.ctrlKey) {
      setPixelsPerSecond(value => clamp(
        value * (event.deltaY < 0 ? 1.15 : 0.87),
        MIN_PIXELS_PER_SECOND,
        MAX_PIXELS_PER_SECOND));
    } else {
      setRowHeight(value => clamp(
        value * (event.deltaY < 0 ? 1.12 : 0.89),
        MIN_ROW_HEIGHT,
        MAX_ROW_HEIGHT));
    }
  };

  const onGridKeyDown = (event: ReactKeyboardEvent) => {
    const mod = event.ctrlKey || event.metaKey;
    if (mod && event.key.toLowerCase() === 'z') {
      event.preventDefault();
      if (event.shiftKey) redo();
      else undo();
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
      setSelected(new Set(notes.map(note => note.key)));
      return;
    }
    if (mod && event.key.toLowerCase() === 'c') {
      event.preventDefault();
      copySelection();
      return;
    }
    if (mod && event.key.toLowerCase() === 'x') {
      event.preventDefault();
      cutSelection();
      return;
    }
    if (mod && event.key.toLowerCase() === 'v') {
      event.preventDefault();
      pasteSelection();
      return;
    }
    if (mod && event.key.toLowerCase() === 's') {
      event.preventDefault();
      save();
      return;
    }
    if ((event.key === 'Delete' || event.key === 'Backspace') && selected.size > 0) {
      event.preventDefault();
      deleteSelection();
      return;
    }
    if (event.key === 'Escape') {
      event.preventDefault();
      requestClose();
      return;
    }
    if (selected.size === 0) return;
    const step = Math.max(1, snapSamples);
    let deltaX = 0;
    let deltaNote = 0;
    if (event.key === 'ArrowLeft') deltaX = -step;
    else if (event.key === 'ArrowRight') deltaX = step;
    else if (event.key === 'ArrowUp') deltaNote = event.shiftKey ? 12 : 1;
    else if (event.key === 'ArrowDown') deltaNote = event.shiftKey ? -12 : -1;
    if (deltaX === 0 && deltaNote === 0) return;
    event.preventDefault();
    remember();
    setNotes(current => current.map(note => {
      if (!selected.has(note.key)) return note;
      if (deltaNote !== 0) {
        return { ...note, note: clamp(note.note + deltaNote, LOW_NOTE, HIGH_NOTE) };
      }

      return {
        ...note,
        startSample: clamp(note.startSample + deltaX, 0,
          Math.max(0, clip.lengthSamples - note.lengthSamples)),
      };
    }));
  };

  const handleNoteDoubleClick = useCallback((event: ReactMouseEvent, item: EditableNote) => {
    event.stopPropagation();
    setSelected(new Set([item.key]));
    previewNote(item.note, item.velocity);
  }, [previewNote]);

  const handleNoteKeyDown = useCallback((event: ReactKeyboardEvent, item: EditableNote) => {
    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault();
      setSelected(new Set([item.key]));
      previewNote(item.note, item.velocity);
    }
  }, [previewNote]);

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
          <div className="midi-transport">
            <button
              className="icon-button compact"
              aria-label={playing ? t('Pause') : t('Play')}
              title={playing ? t('Pause') : t('Play')}
              onClick={() => playing ? onPause() : playClip()}
            >{playing ? <Pause size={13} /> : <Play size={13} />}</button>
            <button
              className="icon-button compact"
              aria-label={t('Stop')}
              title={t('Stop')}
              onClick={() => onStop()}
            ><Square size={12} /></button>
            <button
              className={`tool-button ${followPlayhead ? 'active' : ''}`}
              aria-pressed={followPlayhead}
              title={t('Follow playhead')}
              onClick={() => setFollowPlayhead(value => !value)}
            >{t('Follow')}</button>
          </div>
          <span>{notes.length} {t('notes')}</span>
          <button className="icon-button compact" disabled={!canUndo} title={`${t('Undo')} (Ctrl+Z)`} aria-label={t('Undo')} onClick={undo}><Undo2 size={13} /></button>
          <button className="icon-button compact" disabled={!canRedo} title={`${t('Redo')} (Ctrl+Y)`} aria-label={t('Redo')} onClick={redo}><Redo2 size={13} /></button>
          <div className="midi-tool-group" role="group" aria-label={t('Edit tool')}>
            <button className={`tool-button ${tool === 'draw' ? 'active' : ''}`} aria-pressed={tool === 'draw'} aria-label={t('Draw')} title={t('Draw')} onClick={() => setTool('draw')}><Pencil size={12} /></button>
            <button className={`tool-button ${tool === 'select' ? 'active' : ''}`} aria-pressed={tool === 'select'} aria-label={t('Select')} title={t('Select')} onClick={() => setTool('select')}><MousePointer2 size={12} /></button>
          </div>
          <label className="midi-snap">
            <span>{t('Snap')}</span>
            <select value={snapId} onChange={event => setSnapId(event.target.value)}>
              {SNAP_OPTIONS.map(option => <option key={option.id} value={option.id}>{option.label}</option>)}
              <option value="off">{t('Off')}</option>
            </select>
          </label>
          <button className="tool-button" disabled={!snapOption || notes.length === 0} onClick={quantize}>{t('Quantize')}</button>
          <label className="midi-quantize-strength" title={t('Strength')}>
            <span>{t('Strength')}</span>
            <input type="range" min={0} max={100} value={quantizeStrength * 100}
              onChange={event => setQuantizeStrength(Number(event.target.value) / 100)} />
          </label>
          <label className="midi-check" title={t('Selected only')}>
            <input type="checkbox" checked={quantizeSelectedOnly} onChange={event => setQuantizeSelectedOnly(event.target.checked)} />
            <span>{t('Selected only')}</span>
          </label>
          <label className="midi-lane-select">
            <span>{t('Controller')}</span>
            <select value={laneSource} onChange={event => setLaneSource(event.target.value as 'pitch' | 'cc')}>
              <option value="pitch">{t('Pitch bend')}</option>
              <option value="cc">CC</option>
            </select>
          </label>
          {laneSource === 'cc' && (
            <input className="midi-cc-number" type="number" min={0} max={127} value={ccNumber}
              aria-label={t('Controller')} title={t('Controller')}
              onChange={event => setCcNumber(clamp(Number(event.target.value) || 0, 0, 127))} />
          )}
          {selectedNote && (
            <label className="midi-velocity">
              <span>{selected.size > 1 ? `${selected.size} × ` : ''}{t('Velocity')}</span>
              <input type="range" min={1} max={127} value={selectedNote.velocity}
                onPointerDown={() => remember()}
                onChange={event => setVelocity(Number(event.target.value))} />
              <span>{selectedNote.velocity}</span>
            </label>
          )}
          <span className="midi-editor-spacer" />
          <div className="midi-tool-group" role="group" aria-label={t('Copy notes')}>
            <button className="icon-button compact" disabled={selected.size === 0} title={t('Copy notes')} aria-label={t('Copy notes')} onClick={copySelection}><Copy size={13} /></button>
            <button className="icon-button compact" disabled={selected.size === 0} title={t('Cut notes')} aria-label={t('Cut notes')} onClick={cutSelection}><Scissors size={13} /></button>
            <button className="icon-button compact" disabled={!hasClipboard} title={t('Paste notes')} aria-label={t('Paste notes')} onClick={pasteSelection}><ClipboardPaste size={13} /></button>
          </div>
          {selected.size > 0 && <button className="tool-button" onClick={() => transposeSelection(-1)} title={t('Transpose')} aria-label={`${t('Transpose')} -1`}>−1</button>}
          {selected.size > 0 && <button className="tool-button" onClick={() => transposeSelection(1)} title={t('Transpose')} aria-label={`${t('Transpose')} +1`}>+1</button>}
          {selected.size > 0 && <button className="tool-button" onClick={deleteSelection}><Trash2 size={13} /> {t('Delete')}</button>}
          {selected.size > 0 && <button className="tool-button" onClick={duplicateSelection} title={`${t('Duplicate')} (Ctrl+D)`}><Copy size={13} /> {t('Duplicate')}</button>}
          <div className="midi-zoom" role="group" aria-label={t('Zoom in or out')}>
            <button className="icon-button compact" title={t('Zoom out')} aria-label={t('Zoom out')} onClick={() => setPixelsPerSecond(value => clamp(value * 0.67, MIN_PIXELS_PER_SECOND, MAX_PIXELS_PER_SECOND))}><ZoomOut size={12} /></button>
            <button className="icon-button compact" title={t('Zoom in')} aria-label={t('Zoom in')} onClick={() => setPixelsPerSecond(value => clamp(value * 1.5, MIN_PIXELS_PER_SECOND, MAX_PIXELS_PER_SECOND))}><ZoomIn size={12} /></button>
            <button className="tool-button" onClick={fitClip}>{t('Fit')}</button>
            <button className="icon-button compact" title={t('Pitch zoom out')} aria-label={t('Pitch zoom out')} onClick={() => setRowHeight(value => clamp(value * 0.85, MIN_ROW_HEIGHT, MAX_ROW_HEIGHT))}>−</button>
            <button className="icon-button compact" title={t('Pitch zoom in')} aria-label={t('Pitch zoom in')} onClick={() => setRowHeight(value => clamp(value * 1.18, MIN_ROW_HEIGHT, MAX_ROW_HEIGHT))}>+</button>
          </div>
          <button className="tool-button" onClick={bake}>{t('Bake MIDI to audio')}</button>
          <button className="tool-button primary" onClick={save}>{t('Save')}</button>
        </div>
        <div
          className="midi-editor-body"
          ref={bodyRef}
          onScroll={requestViewportUpdate}
          onWheel={handleWheel}
        >
          <div className="sr-only" role="status" aria-live="polite">
            {selectedNote
              ? `${noteName(selectedNote.note)} · ${t('Velocity')} ${selectedNote.velocity}`
              : `${notes.length} ${t('notes')}`}
          </div>
          <div className="midi-ruler-row" style={{ width: gridWidth + KEY_WIDTH }}>
            <div className="midi-ruler-corner">{t('Bar')}</div>
            <div className="midi-ruler" style={{ width: gridWidth }}>
              {rulerLabels.map(label => (
                <span
                  key={label.bar}
                  className="midi-ruler-label"
                  style={{ left: label.x }}
                >{label.bar + 1}</span>
              ))}
            </div>
          </div>
          <div className="midi-editor-notes">
            <div className="midi-keyboard" aria-hidden="true" style={{ height: gridHeight }}>
              {Array.from({ length: PITCH_COUNT }, (_, index) => {
                const note = HIGH_NOTE - index;
                const black = isBlackKey(note);
                const label = NOTE_NAMES[((note % 12) + 12) % 12] === 'C' ? noteName(note) : '';
                return (
                  <div key={note} className={`midi-key ${black ? 'black' : ''}`} style={{ height: rowHeight }}>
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
              onPointerMove={onGridPointerMove}
              onPointerUp={onGridPointerUp}
              onPointerCancel={() => { marqueeRef.current = null; setMarquee(null); endDrag(); }}
              onKeyDown={onGridKeyDown}
              tabIndex={0}
              role="application"
              aria-label={t('MIDI notes')}
              aria-keyshortcuts="Control+Z Control+Y Control+A Control+C Control+X Control+V Control+D Delete ArrowUp ArrowDown ArrowLeft ArrowRight"
            >
              {playheadVisible && (
                <div className="midi-playhead" style={{ left: playheadX }} aria-hidden="true" />
              )}
              {visibleNotes.map(note => (
                <MidiNoteView
                  key={note.key}
                  note={note}
                  selected={selected.has(note.key)}
                  rowHeight={rowHeight}
                  pixelsPerSecond={pixelsPerSecond}
                  sampleRate={sampleRate}
                  onPointerDown={beginDrag}
                  onDoubleClick={handleNoteDoubleClick}
                  onKeyDown={handleNoteKeyDown}
                />
              ))}
              {marquee && (
                <div
                  className="midi-marquee"
                  style={{
                    left: Math.min(marquee.startX, marquee.x),
                    top: Math.min(marquee.startY, marquee.y),
                    width: Math.abs(marquee.x - marquee.startX),
                    height: Math.abs(marquee.y - marquee.startY),
                  }}
                />
              )}
            </div>
          </div>
          <div className="midi-velocity-lane">
            <div className="midi-lane-label" aria-hidden="true">VEL</div>
            <div
              className="midi-velocity-track"
              style={{ width: gridWidth, height: VELOCITY_HEIGHT }}
              role="group"
              aria-label={t('Velocity')}
              onPointerMove={event => queueVelocityDrag(event.clientY)}
              onPointerUp={endVelocityDrag}
              onPointerCancel={endVelocityDrag}
            >
              {visibleNotes.map(note => (
                <button
                  key={note.key}
                  type="button"
                  className={`midi-velocity-bar ${selected.has(note.key) ? 'selected' : ''}`}
                  style={{
                    left: (note.startSample / sampleRate) * pixelsPerSecond,
                    height: velocityHeight(note.velocity),
                  }}
                  title={`${noteName(note.note)} · ${note.velocity}`}
                  aria-label={`${noteName(note.note)} · ${t('Velocity')} ${note.velocity}`}
                  onPointerDown={event => beginVelocityDrag(event, note)}
                />
              ))}
            </div>
          </div>
          <div className="midi-editor-lane">
            <div className="midi-lane-label" aria-hidden="true">
              {laneSource === 'pitch' ? 'PB' : `CC${ccNumber}`}
            </div>
            <div
              className="midi-lane-track"
              style={{ width: gridWidth, height: LANE_HEIGHT }}
              role="group"
              aria-label={laneSource === 'pitch' ? t('Pitch bend') : `CC ${ccNumber}`}
              onPointerDown={addLanePoint}
              onPointerMove={event => {
                if (laneDragRef.current) {
                  queueLaneDrag(event.clientX, event.clientY);
                }
              }}
              onPointerUp={endLaneDrag}
              onPointerCancel={endLaneDrag}
            >
              <svg className="midi-lane-svg" width={gridWidth} height={LANE_HEIGHT} aria-hidden="true">
                {laneSource === 'pitch' && (
                  <line
                    x1={0} x2={gridWidth}
                    y1={laneValueY(8192, laneMax)} y2={laneValueY(8192, laneMax)}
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
              {visibleLanePoints.map(point => (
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
                    left: (point.startSample / sampleRate) * pixelsPerSecond,
                    top: laneValueY(point.value, laneMax),
                  }}
                  title={laneSource === 'pitch' ? `${point.value - 8192}` : `${point.value}`}
                  onPointerDown={event => beginLaneDrag(event, point)}
                  onDoubleClick={event => { event.stopPropagation(); deleteLanePoint(point.key); }}
                  onKeyDown={event => {
                    const horizontal = Math.max(1, snapSamples);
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
