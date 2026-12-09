import type { ScoreNote } from './types';

/**
 * Moves a sung MIDI note into the octave of a reference note. Scoring is
 * octave-agnostic; this is only for drawing the pitch trail next to the notes
 * so a deeper or higher voice still lines up visually.
 */
export function foldToOctave(midi: number, reference: number): number {
  if (!Number.isFinite(midi) || !Number.isFinite(reference)) return midi;
  return midi - 12 * Math.round((midi - reference) / 12);
}

/** Returns the reference note covering a playback position, if any. */
export function noteAt(notes: ScoreNote[], seconds: number): ScoreNote | null {
  if (notes.length === 0 || !Number.isFinite(seconds)) return null;
  const timeMs = seconds * 1000;
  let low = 0;
  let high = notes.length - 1;
  let best = -1;
  while (low <= high) {
    const mid = low + ((high - low) >> 1);
    if (notes[mid].startMs <= timeMs) {
      best = mid;
      low = mid + 1;
    } else {
      high = mid - 1;
    }
  }
  if (best < 0) return null;
  return timeMs <= notes[best].endMs ? notes[best] : null;
}
