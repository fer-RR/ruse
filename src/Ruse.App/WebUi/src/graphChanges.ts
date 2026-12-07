import { NodeChangeset } from '@xyflow/react';
import type { NodeChange } from '@xyflow/react';
import type { RuseFlowNode } from './flow';

/**
 * Drops position changes that would leave the node exactly where it is.
 * With snap-to-grid the rounded position often repeats between frames, so
 * this keeps React Flow from re-rendering for sub-cell pointer movement.
 */
export function applyNodeChangesIfNeeded(
  changes: NodeChange<RuseFlowNode>[],
  nodes: RuseFlowNode[],
): RuseFlowNode[] {
  if (changes.length === 0) return nodes;

  const byId = new Map(nodes.map(node => [node.id, node]));
  const meaningful: NodeChange<RuseFlowNode>[] = [];
  for (const change of changes) {
    if (change.type !== 'position') {
      meaningful.push(change);
      continue;
    }

    const node = byId.get(change.id);
    if (!node) {
      meaningful.push(change);
      continue;
    }

    const samePosition = change.position == null ||
      (change.position.x === node.position.x && change.position.y === node.position.y);
    const sameDragging = change.dragging === undefined || change.dragging === node.dragging;
    if (!samePosition || !sameDragging) {
      meaningful.push(change);
    }
  }

  return meaningful.length === 0
    ? nodes
    : new NodeChangeset<RuseFlowNode>(meaningful).applyTo(nodes);
}
