import type { NodeChangeset, PositionChange } from '@xyflow/react';
import type { RuseFlowNode } from './flow';

/**
 * Drops position changes that would leave the node exactly where it is.
 * With snap-to-grid the rounded position often repeats between frames, so
 * this keeps React Flow from re-rendering for sub-cell pointer movement.
 */
export function applyNodeChangesIfNeeded(
  changes: NodeChangeset<RuseFlowNode>,
  nodes: RuseFlowNode[],
): RuseFlowNode[] {
  if (changes.toArray().length === 0) return nodes;

  const byId = new Map(nodes.map(node => [node.id, node]));
  for (const change of changes.getByType('position') as PositionChange[]) {
    const node = byId.get(change.id);
    if (!node) continue;

    const samePosition = change.position == null ||
      (change.position.x === node.position.x && change.position.y === node.position.y);
    const sameDragging = change.dragging === undefined || change.dragging === node.dragging;
    if (samePosition && sameDragging) changes.remove(change);
  }

  return changes.toArray().length === 0 ? nodes : changes.applyTo(nodes);
}
