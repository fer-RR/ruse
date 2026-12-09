import { useSyncExternalStore } from 'react';
import type { ScoreNote, ScoreState } from './types';

let score: ScoreState | null = null;
let notes: ScoreNote[] = [];
const scoreListeners = new Set<() => void>();
const noteListeners = new Set<() => void>();

export function publishScore(next: ScoreState | null): void {
  score = next;
  scoreListeners.forEach(listener => listener());
}

export function publishScoreNotes(next: ScoreNote[]): void {
  notes = next;
  noteListeners.forEach(listener => listener());
}

export function useScoreState(): ScoreState | null {
  return useSyncExternalStore(
    listener => {
      scoreListeners.add(listener);
      return () => scoreListeners.delete(listener);
    },
    () => score,
    () => score,
  );
}

export function useScoreNotes(): ScoreNote[] {
  return useSyncExternalStore(
    listener => {
      noteListeners.add(listener);
      return () => noteListeners.delete(listener);
    },
    () => notes,
    () => notes,
  );
}
