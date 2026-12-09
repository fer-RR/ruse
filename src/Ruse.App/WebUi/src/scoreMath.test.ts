import { describe, expect, it } from 'vitest';
import { foldToOctave, noteAt } from './scoreMath';
import type { ScoreNote } from './types';

const notes: ScoreNote[] = [
  { startMs: 0, endMs: 1000, midi: 60 },
  { startMs: 1000, endMs: 2000, midi: 64 },
];

describe('foldToOctave', () => {
  it('moves a lower or higher voice into the reference octave', () => {
    expect(foldToOctave(48, 60)).toBe(60);
    expect(foldToOctave(72, 60)).toBe(60);
    expect(foldToOctave(60, 60)).toBe(60);
    expect(foldToOctave(52, 64)).toBe(64);
  });
});

describe('noteAt', () => {
  it('finds the reference note at a playback position', () => {
    expect(noteAt(notes, 0.5)?.midi).toBe(60);
    expect(noteAt(notes, 1.4)?.midi).toBe(64);
    expect(noteAt(notes, 2.1)).toBeNull();
    expect(noteAt([], 0.5)).toBeNull();
  });
});
