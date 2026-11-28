import { useSyncExternalStore } from 'react';

let playheadSample = -1;
let snapshot = { sample: -1 };
const listeners = new Set<() => void>();

function emit(): void {
  snapshot = { sample: playheadSample };
  for (const listener of listeners) listener();
}

export function publishTimelinePlayhead(sample: number): void {
  const next = Number.isFinite(sample) ? Math.max(0, Math.round(sample)) : 0;
  if (next === playheadSample) return;
  playheadSample = next;
  emit();
}

export function resetTimelinePlayhead(sample: number): void {
  playheadSample = -1;
  publishTimelinePlayhead(sample);
}

export function getTimelinePlayhead(fallback: number): number {
  return playheadSample >= 0 ? playheadSample : fallback;
}

export function subscribeTimelinePlayhead(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function useTimelinePlayhead(fallback: number): number {
  const value = useSyncExternalStore(
    listener => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    () => snapshot,
    () => snapshot,
  );
  return value.sample >= 0 ? value.sample : fallback;
}
