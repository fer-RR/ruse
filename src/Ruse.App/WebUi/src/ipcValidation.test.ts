import { describe, expect, it } from 'vitest';
import {
  isChatState,
  isGraphSnapshot,
  isTelemetrySnapshot,
  isTimelineState,
} from './ipcValidation';

describe('IPC validation', () => {
  it('accepts optional telemetry arrays serialized as null', () => {
    expect(isTelemetrySnapshot({
      running: false,
      meters: {
        node: {
          level: 0,
          spectrum: null,
          waveform: null,
          spectrogram: null,
        },
      },
    })).toBe(true);
  });

  it('rejects non-finite telemetry arrays', () => {
    expect(isTelemetrySnapshot({
      running: false,
      meters: { node: { level: 0, spectrum: [0, Number.NaN] } },
    })).toBe(false);
  });

  it('accepts graph warnings and frames serialized as null', () => {
    expect(isGraphSnapshot({
      nodes: [],
      links: [],
      warnings: null,
      frames: null,
      running: false,
    })).toBe(true);
  });

  it('accepts timeline markers serialized as null', () => {
    expect(isTimelineState({
      project: { sampleRate: 48_000, tempo: 120, tracks: [], markers: null },
      playheadSample: 0,
      playing: false,
      sampleRate: 48_000,
    })).toBe(true);
  });

  it('validates and rejects malformed chat state', () => {
    const validChat = {
      active: false,
      hosting: false,
      connected: false,
      mode: '',
      ownerNodeId: '',
      localName: '',
      peerName: '',
      peerAddress: '',
      passcode: '',
      hostAddress: '',
      port: 7895,
      error: null,
      messages: [],
    };

    expect(isChatState(validChat)).toBe(true);
    expect(isChatState({ ...validChat, passcode: 123 })).toBe(false);
    expect(isChatState({ ...validChat, messages: [{ id: '1' }] })).toBe(false);
  });
});
