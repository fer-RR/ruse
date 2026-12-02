import { useSyncExternalStore } from 'react';
import type { RuseFlowNode } from './flow';

let nodes: RuseFlowNode[] = [];
const listeners = new Set<() => void>();

export function getGraphNodes(): RuseFlowNode[] {
  return nodes;
}

export function setGraphNodes(next: RuseFlowNode[]): void {
  if (next === nodes) return;
  nodes = next;
  for (const listener of listeners) listener();
}

export function updateGraphNodes(
  updater: (current: RuseFlowNode[]) => RuseFlowNode[],
): void {
  setGraphNodes(updater(nodes));
}

export function subscribeGraphNodes(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function useGraphNodes(): RuseFlowNode[] {
  return useSyncExternalStore(subscribeGraphNodes, getGraphNodes, () => nodes);
}
