import type { RuseFlowNode } from './flow';
import type {
  GraphSnapshot,
  LinkStateUpdate,
  MixerInputModel,
  MixerInputStateUpdate,
  MixerStateUpdate,
  NodeStateUpdate,
} from './types';

export function applyNodeStateToGraph(graph: GraphSnapshot, update: NodeStateUpdate): GraphSnapshot {
  return {
    ...graph,
    nodes: graph.nodes.map(node => node.id === update.id
      ? {
          ...node,
          volume: update.volume ?? node.volume,
          muted: update.muted ?? node.muted,
          solo: update.solo ?? node.solo,
          groupGain: update.groupGain ?? node.groupGain,
          groupMuted: update.groupMuted ?? node.groupMuted,
          groupSolo: update.groupSolo ?? node.groupSolo,
          enabled: update.enabled ?? node.enabled,
          send: update.send ?? node.send,
          isParallel: update.parallel ?? node.isParallel,
          color: update.color !== undefined ? (update.color || undefined) : node.color,
          accent: update.accent ?? node.accent,
        }
      : node),
  };
}

export function applyNodeStateToFlow(nodes: RuseFlowNode[], update: NodeStateUpdate): RuseFlowNode[] {
  return nodes.map(node => node.id === update.id
    ? {
        ...node,
        data: {
          ...node.data,
          volume: update.volume ?? node.data.volume,
          muted: update.muted ?? node.data.muted,
          solo: update.solo ?? node.data.solo,
          groupGain: update.groupGain ?? node.data.groupGain,
          groupMuted: update.groupMuted ?? node.data.groupMuted,
          groupSolo: update.groupSolo ?? node.data.groupSolo,
          enabled: update.enabled ?? node.data.enabled,
          send: update.send ?? node.data.send,
          isParallel: update.parallel ?? node.data.isParallel,
          color: update.color !== undefined ? (update.color || undefined) : node.data.color,
          accent: update.accent ?? node.data.accent,
        },
      }
    : node);
}

export function applyMixerStateToGraph(graph: GraphSnapshot, update: MixerStateUpdate): GraphSnapshot {
  return {
    ...graph,
    nodes: graph.nodes.map(node => node.id === update.id
      ? {
          ...node,
          mixerWidth: update.width,
          mixerAutoGain: update.autoGain,
          mixerCrossfade: update.crossfade,
        }
      : node),
  };
}

export function applyMixerStateToFlow(nodes: RuseFlowNode[], update: MixerStateUpdate): RuseFlowNode[] {
  return nodes.map(node => node.id === update.id
    ? {
        ...node,
        data: {
          ...node.data,
          mixerWidth: update.width,
          mixerAutoGain: update.autoGain,
          mixerCrossfade: update.crossfade,
        },
      }
    : node);
}

function replaceMixerInput(
  inputs: MixerInputModel[] | undefined,
  input: MixerInputModel,
): MixerInputModel[] | undefined {
  if (!inputs) return inputs;
  const index = inputs.findIndex(item => item.linkId === input.linkId);
  if (index < 0) return inputs;
  const next = inputs.slice();
  next[index] = input;
  return next;
}

export function applyMixerInputStateToGraph(
  graph: GraphSnapshot,
  update: MixerInputStateUpdate,
): GraphSnapshot {
  return {
    ...graph,
    nodes: graph.nodes.map(node => node.id === update.mixerId
      ? { ...node, mixerInputs: replaceMixerInput(node.mixerInputs, update.input) }
      : node),
  };
}

export function applyMixerInputStateToFlow(
  nodes: RuseFlowNode[],
  update: MixerInputStateUpdate,
): RuseFlowNode[] {
  return nodes.map(node => node.id === update.mixerId
    ? {
        ...node,
        data: {
          ...node.data,
          mixerInputs: replaceMixerInput(node.data.mixerInputs, update.input),
        },
      }
    : node);
}

export function applyLinkState(graph: GraphSnapshot, update: LinkStateUpdate): GraphSnapshot {
  return {
    ...graph,
    links: graph.links.map(link => link.id === update.id
      ? {
          ...link,
          gain: update.gain,
          enabled: update.enabled,
          native: update.native,
          nativeRate: update.nativeRate,
        }
      : link),
  };
}

type ParameterUpdate = {
  id: string;
  processor: number;
  parameter: number;
  value: number;
};

/**
 * Applies a burst of parameter changes in one pass. MIDI mappings can queue
 * many changes per telemetry tick; rebuilding every node for each message
 * would make the canvas compete with the audio UI. Unchanged values keep both
 * the parameter object and the node identity so memoized controls can skip.
 */
export function applyParameterUpdates(
  nodes: RuseFlowNode[],
  updates: readonly ParameterUpdate[],
): RuseFlowNode[] {
  if (updates.length === 0) return nodes;

  const byNode = new Map<string, Map<string, number>>();
  for (const update of updates) {
    let values = byNode.get(update.id);
    if (!values) {
      values = new Map();
      byNode.set(update.id, values);
    }

    values.set(`${update.processor}:${update.parameter}`, update.value);
  }

  let changedAny = false;
  const next = nodes.map(node => {
    const values = byNode.get(node.id);
    if (!values || values.size === 0) return node;
    let changed = false;
    const parameters = node.data.parameters.map(parameter => {
      const value = values.get(`${parameter.processorIndex}:${parameter.parameterIndex}`);
      if (value === undefined ||
          parameter.value === value ||
          (Number.isNaN(parameter.value) && Number.isNaN(value))) {
        return parameter;
      }

      changed = true;
      return { ...parameter, value };
    });

    if (!changed) return node;
    changedAny = true;
    return { ...node, data: { ...node.data, parameters } };
  });

  return changedAny ? next : nodes;
}

export function applyParameterUpdate(
  nodes: RuseFlowNode[],
  update: ParameterUpdate,
): RuseFlowNode[] {
  return applyParameterUpdates(nodes, [update]);
}

export function applySourceState(
  nodes: RuseFlowNode[],
  update: Record<string, unknown> & { id: string },
): RuseFlowNode[] {
  return nodes.map(node => node.id === update.id
    ? { ...node, data: { ...node.data, ...update } }
    : node);
}
