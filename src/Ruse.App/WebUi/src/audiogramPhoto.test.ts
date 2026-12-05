import { describe, expect, it } from 'vitest';
import {
  detectColoredAudiogramMarks,
  photoDbForY,
  photoFrequencyForX,
  snapAudiogramFrequency,
} from './audiogramPhoto';
import { createAudiogramFromPoints } from './audiogram';

function blankPixels(width: number, height: number): Uint8ClampedArray {
  const pixels = new Uint8ClampedArray(width * height * 4);
  for (let index = 3; index < pixels.length; index += 4) pixels[index] = 255;
  return pixels;
}

function fillRect(
  pixels: Uint8ClampedArray,
  width: number,
  x: number,
  y: number,
  size: number,
  color: [number, number, number],
) {
  for (let offsetY = 0; offsetY < size; offsetY++) {
    for (let offsetX = 0; offsetX < size; offsetX++) {
      const index = ((y + offsetY) * width + x + offsetX) * 4;
      pixels[index] = color[0];
      pixels[index + 1] = color[1];
      pixels[index + 2] = color[2];
      pixels[index + 3] = 255;
    }
  }
}

describe('audiogram photo calibration', () => {
  it('maps the two frequency reference points back to their labels', () => {
    expect(photoFrequencyForX(0.1, 0.1, 0.9, 250, 8000)).toBe(250);
    expect(photoFrequencyForX(0.9, 0.1, 0.9, 250, 8000)).toBe(8000);
  });

  it('maps the two level reference points back to their labels', () => {
    expect(photoDbForY(0.1, 0.1, 0.9, 0, 100)).toBe(0);
    expect(photoDbForY(0.9, 0.1, 0.9, 0, 100)).toBe(100);
    expect(photoDbForY(0.5, 0.1, 0.9, 0, 100)).toBe(50);
  });

  it('snaps interpolated frequencies and levels to audiometric values', () => {
    expect(snapAudiogramFrequency(1136)).toBe(1000);
    expect(snapAudiogramFrequency(2700)).toBe(3000);
    expect(photoDbForY(0.53, 0.1, 0.9, 0, 100)).toBe(55);
  });

  it('clamps out-of-range levels', () => {
    expect(photoDbForY(-1, 0.1, 0.9, 0, 100)).toBe(-10);
    expect(photoDbForY(2, 0.1, 0.9, 0, 100)).toBe(120);
  });

  it('builds a normalized image audiogram from marked points', () => {
    const audiogram = createAudiogramFromPoints(
      [{ frequency: 1000, dbHl: 45 }, { frequency: 250, dbHl: 30 }],
      [{ frequency: 250, dbHl: 20 }],
      'scan.png',
      'Audiogram photo',
    );

    expect(audiogram.format).toBe('image');
    expect(audiogram.fileName).toBe('scan.png');
    expect(audiogram.source).toBe('Audiogram photo');
    expect(audiogram.left.map(point => point.frequency)).toEqual([250, 1000]);
    expect(audiogram.left[1].dbHl).toBe(45);
    expect(audiogram.right).toHaveLength(1);
  });

  it('detects red and blue threshold marks and ignores isolated pixels', () => {
    const width = 64;
    const height = 48;
    const pixels = blankPixels(width, height);
    fillRect(pixels, width, 10, 12, 5, [220, 20, 20]);
    fillRect(pixels, width, 42, 28, 5, [20, 20, 220]);
    pixels[(20 * width + 20) * 4] = 220;
    pixels[(20 * width + 20) * 4 + 1] = 20;
    pixels[(20 * width + 20) * 4 + 2] = 20;

    const marks = detectColoredAudiogramMarks(pixels, width, height);

    expect(marks).toHaveLength(2);
    expect(marks.some(mark => mark.ear === 'right')).toBe(true);
    expect(marks.some(mark => mark.ear === 'left')).toBe(true);
    expect(marks.find(mark => mark.ear === 'right')?.x).toBeCloseTo(12 / width, 2);
    expect(marks.find(mark => mark.ear === 'left')?.y).toBeCloseTo(30 / height, 2);
  });
});
