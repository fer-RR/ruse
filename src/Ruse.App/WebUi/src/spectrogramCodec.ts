const BASE64 = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
const BASE64_LOOKUP = new Int16Array(128).fill(-1);
for (let index = 0; index < BASE64.length; index++) {
  BASE64_LOOKUP[BASE64.charCodeAt(index)] = index;
}

/** Compact base64 for byte telemetry; avoids relying on browser globals. */
export function bytesToBase64(bytes: Uint8Array): string {
  let result = '';
  for (let index = 0; index < bytes.length; index += 3) {
    const a = bytes[index];
    const b = bytes[index + 1];
    const c = bytes[index + 2];
    result += BASE64[a >> 2];
    result += BASE64[((a & 3) << 4) | ((b ?? 0) >> 4)];
    result += b === undefined ? '=' : BASE64[((b & 15) << 2) | ((c ?? 0) >> 6)];
    result += c === undefined ? '=' : BASE64[c & 63];
  }

  return result;
}

export function base64ToBytes(value: string | undefined): Uint8Array | null {
  if (!value) return null;
  const output = new Uint8Array(Math.floor((value.length * 3) / 4));
  let written = 0;
  let packed = 0;
  let bits = 0;
  for (let index = 0; index < value.length; index++) {
    const code = value.charCodeAt(index);
    if (code === 61) break; // '='
    const digit = code < 128 ? BASE64_LOOKUP[code] : -1;
    if (digit < 0) continue;
    packed = (packed << 6) | digit;
    bits += 6;
    if (bits >= 8) {
      bits -= 8;
      output[written++] = (packed >> bits) & 0xff;
    }
  }

  return written === output.length ? output : output.subarray(0, written);
}

/** Physical texture slot for the next newest column in the ring. */
export function nextRingSlot(write: number, capacity: number): number {
  return capacity <= 0 ? 0 : (write + 1) % capacity;
}

/** Physical texture slot for a logical column (0 = oldest, cap-1 = newest). */
export function ringSlot(write: number, logical: number, capacity: number): number {
  return capacity <= 0 ? 0 : (write + 1 + logical) % capacity;
}
