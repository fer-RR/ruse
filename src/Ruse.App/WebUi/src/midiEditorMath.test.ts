import { describe, expect, it } from 'vitest';
import {
  clamp, filterSelection, isBlackKey, noteInViewport, noteName, quantizeSample,
  snapSample,
} from './midiEditorMath';

describe('midi editor math', () => {
  it('names notes across the full MIDI range', () => {
    expect(noteName(0)).toBe('C-1');
    expect(noteName(60)).toBe('C4');
    expect(noteName(127)).toBe('G9');
    expect(isBlackKey(61)).toBe(true);
    expect(isBlackKey(60)).toBe(false);
  });

  it('snaps without moving before zero or past the clip end', () => {
    expect(snapSample(0, 120, 480)).toBe(0);
    expect(snapSample(65, 120, 480)).toBe(120);
    expect(snapSample(479, 120, 480)).toBe(480);
    expect(snapSample(-80, 120, 480)).toBe(0);
  });

  it('quantizes by strength and stays inside the clip', () => {
    expect(quantizeSample(65, 120, 480, 1)).toBe(120);
    expect(quantizeSample(65, 120, 480, 0.5)).toBe(93);
    expect(quantizeSample(65, 120, 480, 0)).toBe(65);
    expect(quantizeSample(470, 120, 480, 1)).toBe(480);
  });

  it('culls notes outside the visible time and pitch range', () => {
    const view = { left: 100, right: 300, top: 700, bottom: 900 };
    expect(noteInViewport({ note: 60, startSample: 48000, lengthSamples: 120 }, 48000, 120, 12, view)).toBe(true);
    expect(noteInViewport({ note: 60, startSample: 960000, lengthSamples: 120 }, 48000, 120, 12, view)).toBe(false);
    expect(noteInViewport({ note: 20, startSample: 48000, lengthSamples: 120 }, 48000, 120, 12, view)).toBe(false);
  });

  it('keeps only selected keys that still exist', () => {
    expect([...filterSelection(new Set(['a', 'b']), [{ key: 'b' }])]).toEqual(['b']);
    expect(clamp(9, 0, 5)).toBe(5);
  });
});
