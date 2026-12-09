// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ScorePanel from './ScorePanel';
import { publishScore, publishScoreNotes } from '../scoreStore';
import type { CatalogItem, ScoreState } from '../types';

afterEach(() => {
  cleanup();
  publishScore(null);
  publishScoreNotes([]);
});

function state(overrides: Partial<ScoreState> = {}): ScoreState {
  return {
    nodeId: 'karaoke',
    status: 'ready',
    progress: 1,
    total: 0,
    best: 0,
    pitchScore: 0,
    rhythmScore: 0,
    expressionScore: 0,
    notesHit: 0,
    notesTotal: 12,
    combo: 0,
    pitchValid: false,
    pitchMidi: 0,
    pitchCents: 0,
    pitchHz: 0,
    pitchConfidence: 0,
    positionSeconds: 0,
    durationSeconds: 180,
    currentNoteStartMs: 0,
    currentNoteEndMs: 0,
    currentNoteMidi: 0,
    latencyMs: 100,
    toleranceSemitones: 1,
    micDeviceId: '',
    micName: '',
    ...overrides,
  };
}

describe('ScorePanel', () => {
  it('starts from the ready state with the current latency and difficulty', async () => {
    publishScore(state());
    const onStart = vi.fn();
    const user = userEvent.setup();

    render(
      <ScorePanel
        inputs={[]}
        lyrics={null}
        onStart={onStart}
        onStop={() => {}}
        onLatency={() => {}}
        onClose={() => {}}
      />,
    );

    expect(screen.getByText('Karaoke score')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Move score panel' })).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Start' }));
    expect(onStart).toHaveBeenCalledWith(100, 1, '');
  });

  it('uses the catalog id when a microphone item has no device id', async () => {
    publishScore(state());
    const inputs: CatalogItem[] = [{
      id: 'mic-catalog',
      kind: 'input',
      name: 'Built-in microphone',
      subtitle: '',
      details: '',
    }];
    const onStart = vi.fn();
    const user = userEvent.setup();

    render(
      <ScorePanel
        inputs={inputs}
        lyrics={null}
        onStart={onStart}
        onStop={() => {}}
        onLatency={() => {}}
        onClose={() => {}}
      />,
    );

    expect(screen.getByRole('combobox', { name: 'Microphone' })).toHaveValue('mic-catalog');
    await user.click(screen.getByRole('button', { name: 'Start' }));
    expect(onStart).toHaveBeenCalledWith(100, 1, 'mic-catalog');
  });

  it('passes the selected microphone to the backend', async () => {
    publishScore(state({ micDeviceId: 'mic-a', micName: 'USB microphone' }));
    const inputs: CatalogItem[] = [{
      id: 'mic-a',
      kind: 'input',
      name: 'USB microphone',
      subtitle: '',
      details: '',
      deviceId: 'mic-a',
    }];
    const onStart = vi.fn();
    const user = userEvent.setup();

    render(
      <ScorePanel
        inputs={inputs}
        lyrics={null}
        onStart={onStart}
        onStop={() => {}}
        onLatency={() => {}}
        onClose={() => {}}
      />,
    );

    expect(screen.getByRole('combobox', { name: 'Microphone' })).toHaveValue('mic-a');
    await user.click(screen.getByRole('button', { name: 'Start' }));
    expect(onStart).toHaveBeenCalledWith(100, 1, 'mic-a');
  });

  it('shows the running score and a stop action', () => {
    publishScore(state({ status: 'running', total: 84, notesHit: 8, combo: 4 }));
    const onStop = vi.fn();

    render(
      <ScorePanel
        inputs={[]}
        lyrics={null}
        onStart={() => {}}
        onStop={onStop}
        onLatency={() => {}}
        onClose={() => {}}
      />,
    );

    expect(screen.getByText('84')).toBeTruthy();
    expect(screen.getByRole('button', { name: 'Stop' })).toBeTruthy();
  });

  it('shows the backend error', () => {
    publishScore(state({
      status: 'error',
      error: 'Scoring needs the vocal stem. Separate stems first.',
    }));

    render(
      <ScorePanel
        inputs={[]}
        lyrics={null}
        onStart={() => {}}
        onStop={() => {}}
        onLatency={() => {}}
        onClose={() => {}}
      />,
    );

    expect(screen.getByText('Scoring needs the vocal stem. Separate stems first.')).toBeTruthy();
  });
});
