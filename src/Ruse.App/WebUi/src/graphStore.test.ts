import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  getGraphNodes,
  setGraphNodes,
  subscribeGraphNodes,
  updateGraphNodes,
} from './graphStore';
import type { RuseFlowNode } from './flow';

function node(id: string): RuseFlowNode {
  return {
    id,
    type: 'ruseNode',
    position: { x: 0, y: 0 },
    data: { id } as RuseFlowNode['data'],
  };
}

describe('graph node store', () => {
  beforeEach(() => {
    setGraphNodes([]);
  });

  it('notifies subscribers when nodes change', () => {
    const listener = vi.fn();
    const unsubscribe = subscribeGraphNodes(listener);

    setGraphNodes([node('a')]);
    expect(getGraphNodes().map(item => item.id)).toEqual(['a']);
    expect(listener).toHaveBeenCalledTimes(1);

    updateGraphNodes(current => [...current, node('b')]);
    expect(getGraphNodes().map(item => item.id)).toEqual(['a', 'b']);
    expect(listener).toHaveBeenCalledTimes(2);

    unsubscribe();
    setGraphNodes([]);
    expect(listener).toHaveBeenCalledTimes(2);
  });

  it('does not notify when the updater returns the same array', () => {
    const listener = vi.fn();
    subscribeGraphNodes(listener);
    const current = getGraphNodes();

    updateGraphNodes(nodes => nodes);
    expect(listener).not.toHaveBeenCalled();
    expect(getGraphNodes()).toBe(current);
  });
});
