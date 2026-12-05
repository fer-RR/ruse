export const PHOTO_MIN_FREQUENCY = 125;
export const PHOTO_MAX_FREQUENCY = 8000;
export const PHOTO_MIN_DB_HL = -10;
export const PHOTO_MAX_DB_HL = 120;

export interface DetectedAudiogramMark {
  x: number;
  y: number;
  ear: 'left' | 'right';
  area: number;
}

const SNAP_FREQUENCIES = [125, 250, 500, 750, 1000, 1500, 2000, 3000, 4000, 6000, 8000] as const;

function clamp(value: number, min: number, max: number): number {
  return Math.max(min, Math.min(max, value));
}

export function snapAudiogramFrequency(value: number): number {
  const clamped = clamp(value, PHOTO_MIN_FREQUENCY, PHOTO_MAX_FREQUENCY);
  let best: number = SNAP_FREQUENCIES[0];
  let bestDistance = Infinity;
  for (const frequency of SNAP_FREQUENCIES) {
    const distance = Math.abs(Math.log(clamped / frequency));
    if (distance < bestDistance) {
      best = frequency;
      bestDistance = distance;
    }
  }
  return best;
}

export function photoFrequencyForX(
  x: number,
  x1: number,
  x2: number,
  frequency1: number,
  frequency2: number,
): number | null {
  if (x1 === x2) return null;
  const start = Math.log2(frequency1 / PHOTO_MIN_FREQUENCY);
  const end = Math.log2(frequency2 / PHOTO_MIN_FREQUENCY);
  const octave = start + ((x - x1) / (x2 - x1)) * (end - start);
  return snapAudiogramFrequency(PHOTO_MIN_FREQUENCY * 2 ** octave);
}

export function photoDbForY(
  y: number,
  y1: number,
  y2: number,
  level1: number,
  level2: number,
): number | null {
  if (y1 === y2) return null;
  const value = level1 + ((y - y1) / (y2 - y1)) * (level2 - level1);
  return Math.round(clamp(value, PHOTO_MIN_DB_HL, PHOTO_MAX_DB_HL) / 5) * 5;
}

function collectColorMarks(
  pixels: Uint8ClampedArray,
  width: number,
  height: number,
  ear: 'left' | 'right',
): DetectedAudiogramMark[] {
  const total = width * height;
  const mask = new Uint8Array(total);
  for (let index = 0; index < total; index++) {
    const offset = index * 4;
    const r = pixels[offset];
    const g = pixels[offset + 1];
    const b = pixels[offset + 2];
    if (ear === 'right') {
      if (r >= 90 && r - g >= 24 && r - b >= 18 && r >= Math.max(g, b) * 1.18) {
        mask[index] = 1;
      }
    } else if (b >= 80 && b - r >= 18 && b - g >= 8 && b >= Math.max(r, g) * 1.12) {
      mask[index] = 1;
    }
  }

  const visited = new Uint8Array(total);
  const stack = new Int32Array(total);
  const minArea = Math.max(6, Math.round(total * 0.000004));
  const maxArea = Math.max(400, Math.round(total * 0.012));
  const marks: DetectedAudiogramMark[] = [];

  for (let index = 0; index < total; index++) {
    if (mask[index] === 0 || visited[index] !== 0) continue;
    let top = 0;
    stack[top++] = index;
    visited[index] = 1;
    let count = 0;
    let sumX = 0;
    let sumY = 0;
    let minX = width;
    let maxX = 0;
    let minY = height;
    let maxY = 0;

    while (top > 0) {
      const current = stack[--top];
      const x = current % width;
      const y = (current - x) / width;
      count++;
      sumX += x;
      sumY += y;
      if (x < minX) minX = x;
      if (x > maxX) maxX = x;
      if (y < minY) minY = y;
      if (y > maxY) maxY = y;

      const startX = Math.max(0, x - 1);
      const endX = Math.min(width - 1, x + 1);
      const startY = Math.max(0, y - 1);
      const endY = Math.min(height - 1, y + 1);
      for (let nextY = startY; nextY <= endY; nextY++) {
        for (let nextX = startX; nextX <= endX; nextX++) {
          const next = nextY * width + nextX;
          if (mask[next] !== 0 && visited[next] === 0) {
            visited[next] = 1;
            stack[top++] = next;
          }
        }
      }
    }

    if (count < minArea || count > maxArea) continue;
    const boxWidth = maxX - minX + 1;
    const boxHeight = maxY - minY + 1;
    if (boxWidth < 3 || boxHeight < 3) continue;
    if (boxWidth / boxHeight > 8 || boxHeight / boxWidth > 8) continue;
    if (minX <= 1 || minY <= 1 || maxX >= width - 2 || maxY >= height - 2) continue;
    marks.push({ x: sumX / count / width, y: sumY / count / height, ear, area: count });
  }

  return marks;
}

export function detectColoredAudiogramMarks(
  pixels: Uint8ClampedArray,
  width: number,
  height: number,
): DetectedAudiogramMark[] {
  return [
    ...collectColorMarks(pixels, width, height, 'right'),
    ...collectColorMarks(pixels, width, height, 'left'),
  ].sort((a, b) => b.area - a.area);
}

