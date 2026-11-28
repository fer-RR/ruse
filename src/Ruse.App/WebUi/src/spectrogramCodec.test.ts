import { describe, expect, it } from 'vitest';
import { base64ToBytes, bytesToBase64, nextRingSlot, ringSlot } from './spectrogramCodec';

function bytes(length: number): Uint8Array {
  const result = new Uint8Array(length);
  for (let index = 0; index < length; index++) result[index] = (index * 73 + 19) & 0xff;
  return result;
}

describe('spectrogram byte codec', () => {
  it('encodes known padding cases', () => {
    expect(bytesToBase64(new Uint8Array([0]))).toBe('AA==');
    expect(bytesToBase64(new Uint8Array([255]))).toBe('/w==');
    expect(bytesToBase64(new Uint8Array([1, 2, 3]))).toBe('AQID');
  });

  it.each([1, 2, 3, 4, 5, 255, 256, 1024, 65_536])(
    'round-trips %i bytes',
    length => {
      const input = bytes(length);
      const decoded = base64ToBytes(bytesToBase64(input));
      expect(decoded).not.toBeNull();
      expect(decoded!.length).toBe(length);
      expect(Array.from(decoded!)).toEqual(Array.from(input));
    },
  );

  it('handles empty and malformed values', () => {
    expect(bytesToBase64(new Uint8Array(0))).toBe('');
    expect(base64ToBytes(undefined)).toBeNull();
    expect(base64ToBytes('')).toBeNull();
    expect(Array.from(base64ToBytes('AQ ID')!)).toEqual([1, 2, 3]);
  });
});

describe('spectrogram ring slots', () => {
  it('wraps the next write slot', () => {
    expect(nextRingSlot(0, 256)).toBe(1);
    expect(nextRingSlot(255, 256)).toBe(0);
    expect(nextRingSlot(5, 0)).toBe(0);
  });

  it('maps logical columns newest to write', () => {
    expect(ringSlot(255, 0, 256)).toBe(0);
    expect(ringSlot(255, 255, 256)).toBe(255);
    expect(ringSlot(0, 0, 256)).toBe(1);
    expect(ringSlot(0, 255, 256)).toBe(0);
  });
});
