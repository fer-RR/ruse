import { NodeChangeset } from '@xyflow/react';
import { describe, expect, it } from 'vitest';
import type { RuseFlowNode } from './flow';
import { applyNodeChangesIfNeeded } from './graphChanges';

function node(id: string, x = 0, y = 0, dragging = false): RuseFlowNode {
  return {
    id,
    type: 'ruseNode',
    position: { x, y },
    dragging,
    data: {
      id,
      kind: 'modifier',
      flavor: '',
      title: id,
      subtitle: '',
      accent: '',
      x,
      y,
      volume: 1,
      muted: false,
      parameters: [],
      isRecorder: false,
      recordingPath: '',
      recordingFormat: '',
      highlightMuted: false,
    },
  };
}

describe('applyNodeChangesIfNeeded', () => {
  it('keeps the same array when a snapped position did not move', () => {
    const nodes = [node('a', 20, 40, true)];
    const next = applyNodeChangesIfNeeded(new NodeChangeset([
      { id: 'a', type: 'position', position: { x: 20, y: 40 }, dragging: true },
    ]), nodes);
    expect(next).toBe(nodes);
  });

  it('applies real movement and drag-state transitions', () => {
    const nodes = [node('a', 20, 40)];
    const moved = applyNodeChangesIfNeeded(new NodeChangeset([
      { id: 'a', type: 'position', position: { x: 40, y: 40 }, dragging: true },
    ]), nodes);
    expect(moved[0]).not.toBe(nodes[0]);
    expect(moved[0].position).toEqual({ x: 40, y: 40 });
    expect(moved[0].dragging).toBe(true);

    const stopped = applyNodeChangesIfNeeded(new NodeChangeset([
      { id: 'a', type: 'position', dragging: false },
    ]), moved);
    expect(stopped[0].dragging).toBe(false);
  });

  it('always applies non-position changes', () => {
    const nodes = [node('a')];
    const next = applyNodeChangesIfNeeded(new NodeChangeset([
      { id: 'a', type: 'select', selected: true },
    ]), nodes);
    expect(next[0].selected).toBe(true);
  });
});
