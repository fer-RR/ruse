// @vitest-environment jsdom
import { act, renderHook } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { publishTelemetry, sameNode, useNodeTelemetry } from './telemetry';
import type { NodeTelemetry, TelemetrySnapshot } from './types';

function node(overrides: Partial<NodeTelemetry> = {}): NodeTelemetry {
  return { level: 0.25, clipping: false, ...overrides };
}

function snapshot(meters: Record<string, NodeTelemetry>): TelemetrySnapshot {
  return {
    meters,
    running: true,
    clipping: false,
    masterGain: 1,
    masterMuted: false,
    micMuted: false,
  };
}

describe('sameNode', () => {
  it('notifies when loudness values change', () => {
    const previous = node({ loudnessIntegrated: -24, loudnessShortTerm: -20 });
    const next = node({ loudnessIntegrated: -23, loudnessShortTerm: -20 });
    expect(sameNode(previous, next)).toBe(false);
  });

  it('does not notify when only the object identity changes', () => {
    const previous = node({ loudnessIntegrated: -24, loudnessRange: 6, loudnessTruePeak: -1 });
    expect(sameNode(previous, { ...previous })).toBe(true);
  });
});

describe('useNodeTelemetry without meters', () => {
  it('keeps the same value when only a meter level changes', () => {
    const id = 'chrome-only-node';
    const { result } = renderHook(() => useNodeTelemetry(id, false));

    act(() => publishTelemetry(snapshot({ [id]: node({ level: 0.1 }) })));
    const first = result.current;
    expect(first?.level).toBe(0.1);

    act(() => publishTelemetry(snapshot({ [id]: node({ level: 0.9 }) })));
    expect(result.current).toBe(first);
  });

  it('updates for non-meter fields', () => {
    const id = 'chrome-non-meter-node';
    const { result } = renderHook(() => useNodeTelemetry(id, false));

    act(() => publishTelemetry(snapshot({ [id]: node({ level: 0.1 }) })));
    act(() => publishTelemetry(snapshot({
      [id]: node({ level: 0.9, recordingStatus: 'REC', recordingSeconds: 12 }),
    })));

    expect(result.current?.recordingStatus).toBe('REC');
    expect(result.current?.recordingSeconds).toBe(12);
  });
});
