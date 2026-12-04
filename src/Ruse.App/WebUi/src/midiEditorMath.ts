export const NOTE_NAMES = ['C', 'C#', 'D', 'D#', 'E', 'F', 'F#', 'G', 'G#', 'A', 'A#', 'B'];

export const clamp = (value: number, min: number, max: number) =>
  Math.max(min, Math.min(max, value));

export const noteName = (note: number) =>
  `${NOTE_NAMES[((note % 12) + 12) % 12]}${Math.floor(note / 12) - 1}`;

export const isBlackKey = (note: number) =>
  [1, 3, 6, 8, 10].includes(((note % 12) + 12) % 12);

export function snapSample(samples: number, grid: number, maxSample: number): number {
  const step = Math.max(1, grid);
  return clamp(Math.round(samples / step) * step, 0, Math.max(0, maxSample));
}

export function quantizeSample(
  samples: number,
  grid: number,
  maxSample: number,
  strength: number,
): number {
  const target = snapSample(samples, grid, maxSample);
  return Math.round(samples + (target - samples) * clamp(strength, 0, 1));
}

export function noteBounds(
  note: { note: number; startSample: number; lengthSamples: number },
  sampleRate: number,
  pixelsPerSecond: number,
  rowHeight: number,
) {
  const top = (127 - note.note) * rowHeight;
  return {
    left: (note.startSample / sampleRate) * pixelsPerSecond,
    right: ((note.startSample + note.lengthSamples) / sampleRate) * pixelsPerSecond,
    top,
    bottom: top + rowHeight,
  };
}

export function noteInViewport(
  note: { note: number; startSample: number; lengthSamples: number },
  sampleRate: number,
  pixelsPerSecond: number,
  rowHeight: number,
  view: { left: number; right: number; top: number; bottom: number },
  margin = 0,
): boolean {
  const bounds = noteBounds(note, sampleRate, pixelsPerSecond, rowHeight);
  return bounds.right >= view.left - margin &&
    bounds.left <= view.right + margin &&
    bounds.bottom >= view.top - margin &&
    bounds.top <= view.bottom + margin;
}

export function filterSelection(selected: Set<string>, notes: { key: string }[]): Set<string> {
  const alive = new Set(notes.map(note => note.key));
  return new Set([...selected].filter(key => alive.has(key)));
}
