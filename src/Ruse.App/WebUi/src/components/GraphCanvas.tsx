import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  MiniMap, Panel, ReactFlow, ViewportPortal,
  NodeChangeset, useReactFlow, useReactFlowStoreApi, useViewportStore,
} from '@xyflow/react';
import type { Connection, Edge, EdgeChangeset } from '@xyflow/react';
import type { KeyboardEvent as ReactKeyboardEvent } from 'react';
import { Maximize2, Minus, Plus, X } from './icons';
import { send } from '../bridge';
import { useI18n } from '../i18n';
import type { RuseFlowNode } from '../flow';
import { audioLinkDirection, clampPositionToRect, filePlayerIdsByFrame, isAudioNode, nearestFreePosition } from '../layout';
import { themeGraphDotColor } from '../themes';
import { createDiagnosticsNode } from '../appConfig';
import { DIAGNOSTICS_NODE_ID, loadDiagnosticsLayout, saveDiagnosticsLayout } from '../diagnostics';
import { getGraphNodes, setGraphNodes, updateGraphNodes, useGraphNodes } from '../graphStore';
import { applyNodeChangesIfNeeded } from '../graphChanges';
import RuseNode from './RuseNode';
import RuseEdge from './RuseEdge';
import RuseConnectionLine from './RuseConnectionLine';
import DottedBackground from './DottedBackground';
import FrameLayer, { type FrameHandle } from './FrameLayer';
import RouteHintOverlay from './RouteHintOverlay';
import type { FrameModel, GraphSnapshot, SettingsModel } from '../types';

const RouteCheckDialog = lazy(() => import('./RouteCheckDialog'));
const nodeTypes = { ruseNode: RuseNode };
const edgeTypes = { ruseEdge: RuseEdge };

/**
 * The minimap only exists when a node is outside the viewport. Keeping the
 * viewport subscription in this leaf means panning does not re-render the
 * entire ReactFlow subtree in GraphCanvas.
 */
function MiniMapGate({ enabled, timelineOpen }: { enabled: boolean; timelineOpen: boolean }) {
  const { nodesStore, viewportStore } = useReactFlowStoreApi();
  const [show, setShow] = useState(false);

  // The gate stays a leaf so panning never re-renders GraphCanvas. It reacts
  // to viewport and node changes through their stores instead of polling, so
  // an idle canvas does no work at all.
  useEffect(() => {
    if (!enabled) {
      setShow(false);
      return;
    }

    const update = () => {
      const { width, height, transform } = viewportStore.getState();
      if (!width || !height) {
        setShow(false);
        return;
      }

      const [tx, ty, zoom] = transform;
      const left = -tx / zoom;
      const top = -ty / zoom;
      const right = (width - tx) / zoom;
      const bottom = (height - ty) / zoom;
      const next = nodesStore.getState().nodes.some(node => {
        const nodeWidth = node.measured?.width ?? 204;
        const nodeHeight = node.measured?.height ?? 140;
        return node.position.x + nodeWidth < left ||
          node.position.x > right ||
          node.position.y + nodeHeight < top ||
          node.position.y > bottom;
      });
      setShow(current => current === next ? current : next);
    };

    update();
    const unsubscribeViewport = viewportStore.subscribe(update);
    const unsubscribeNodes = nodesStore.subscribe(update);
    return () => {
      unsubscribeViewport();
      unsubscribeNodes();
    };
  }, [enabled, nodesStore, viewportStore]);

  if (!show) return null;
  return (
    <MiniMap
      className="ruse-minimap"
      style={timelineOpen ? { bottom: 'min(var(--timeline-dock-height, 340px), calc(100% - 120px))' } : undefined}
      pannable
      zoomable
      nodeColor={node => (node.data as RuseFlowNode['data']).accent}
      nodeStrokeWidth={2}
      maskColor="rgba(7, 10, 14, 0.76)"
    />
  );
}

/** Isolated zoom label so viewport changes do not re-render GraphCanvas. */
function ZoomReadout() {
  const percent = useViewportStore(state => Math.round(state.transform[2] * 100));
  return <>{percent}%</>;
}

interface GraphCanvasProps {
  graph: GraphSnapshot;
  settings: SettingsModel;
  theme: string;
  frames: FrameModel[];
  onFramesChange: React.Dispatch<React.SetStateAction<FrameModel[]>>;
  frameEditing: React.MutableRefObject<boolean>;
  frameDraft: FrameModel | null;
  altPressed: boolean;
  timelineOpen: boolean;
  rejectedLinkId: string | null;
  showRouteCheck: boolean;
  running: boolean;
  onCloseRouteCheck: () => void;
  onOpenFirstRoute: () => void;
  onOpenMixer: () => void;
  onRemoveInvalid: () => void;
  confirmRecorderRemoval: (ids: string[]) => Promise<boolean>;
  onNodeMenu: (event: React.MouseEvent, node: RuseFlowNode) => void;
  onEdgeMenu: (event: React.MouseEvent, edge: Edge) => void;
  onPaneMenu: (event: React.MouseEvent, point: { x: number; y: number }) => void;
  onConnectPicker: (nodeId: string) => void;
  onCanvasClick: () => void;
  onFitGraph: () => void;
  frameTipDismissed: boolean;
  onDismissFrameTip: () => void;
  zCounter: React.MutableRefObject<number>;
  pendingMoves: React.MutableRefObject<Map<string, { x: number; y: number; at: number }>>;
  draggingRef: React.MutableRefObject<boolean>;
  connectingRef: React.MutableRefObject<boolean>;
  setInteracting: (value: boolean) => void;
  flushPendingTelemetry: () => void;
  onFrameMove: (event: React.PointerEvent<HTMLDivElement>, frame: FrameModel) => void;
  onFrameResize: (
    event: React.PointerEvent<HTMLDivElement>,
    frame: FrameModel,
    handle: FrameHandle,
  ) => void;
  onFrameRename: (frame: FrameModel) => void;
  onFrameSaveTemplate: (frame: FrameModel) => void;
  onFrameRemove: (frame: FrameModel) => void;
}

export default function GraphCanvas({
  graph,
  settings,
  theme,
  frames,
  onFramesChange,
  frameEditing,
  frameDraft,
  altPressed,
  timelineOpen,
  rejectedLinkId,
  showRouteCheck,
  running,
  onCloseRouteCheck,
  onOpenFirstRoute,
  onOpenMixer,
  onRemoveInvalid,
  confirmRecorderRemoval,
  onNodeMenu,
  onEdgeMenu,
  onPaneMenu,
  onConnectPicker,
  onCanvasClick,
  onFitGraph,
  frameTipDismissed,
  onDismissFrameTip,
  zCounter,
  pendingMoves,
  draggingRef,
  connectingRef,
  setInteracting,
  flushPendingTelemetry,
  onFrameMove,
  onFrameResize,
  onFrameRename,
  onFrameSaveTemplate,
  onFrameRemove,
}: GraphCanvasProps) {
  const { t } = useI18n();
  const flow = useReactFlow();
  const nodes = useGraphNodes();
  const frameFilePlayers = useMemo(
    () => filePlayerIdsByFrame(frames, graph.nodes),
    [frames, graph.nodes],
  );
  const playFrameFilePlayers = useCallback((frameId: string) => {
    send('frame-file-players', { id: frameId, playing: true });
  }, []);
  const stopFrameFilePlayers = useCallback((frameId: string) => {
    send('frame-file-players', { id: frameId, playing: false });
  }, []);
  const [selectedEdgeIds, setSelectedEdgeIds] = useState<Set<string>>(() => new Set());
  const graphSeen = useRef(false);
  const autoFitDone = useRef(false);
  const autoFitTimers = useRef<{ first: number; settle: number } | null>(null);
  const programmaticFit = useRef(false);
  const fitGraphRef = useRef(onFitGraph);
  fitGraphRef.current = onFitGraph;

  // The first graph gets one automatic fit. Any canvas interaction cancels the
  // retry immediately so a late graph publish cannot pull the view back.
  const cancelAutoFit = useCallback(() => {
    if (programmaticFit.current) {
      return;
    }

    autoFitDone.current = true;
    graphSeen.current = true;
    const timers = autoFitTimers.current;
    if (timers) {
      window.clearTimeout(timers.first);
      window.clearTimeout(timers.settle);
      autoFitTimers.current = null;
    }
  }, []);
  const pendingNodeChanges = useRef(new NodeChangeset<RuseFlowNode>());
  const pendingNodeFrame = useRef(0);
  const settingsRef = useRef(settings);
  settingsRef.current = settings;

  const flushPendingNodeChanges = useCallback(() => {
    if (pendingNodeFrame.current) {
      cancelAnimationFrame(pendingNodeFrame.current);
      pendingNodeFrame.current = 0;
    }

    const changes = pendingNodeChanges.current;
    if (changes.toArray().length === 0) {
      return;
    }

    pendingNodeChanges.current = new NodeChangeset();
    updateGraphNodes(current => applyNodeChangesIfNeeded(changes, current));
  }, []);

  const onNodesChange = useCallback((changes: NodeChangeset<RuseFlowNode>) => {
    const all = changes.toArray();
    if (all.length === 0) {
      return;
    }

    // Position changes arrive on every pointermove. Coalesce them to one
    // animation frame; selection/dimension/remove changes still apply now.
    const positionOnly = changes.getByType('position').length === all.length;
    if (!positionOnly) {
      flushPendingNodeChanges();
      updateGraphNodes(current => applyNodeChangesIfNeeded(changes, current));
      return;
    }

    pendingNodeChanges.current.add(all);
    if (pendingNodeFrame.current) {
      return;
    }

    pendingNodeFrame.current = requestAnimationFrame(() => {
      pendingNodeFrame.current = 0;
      const queued = pendingNodeChanges.current;
      pendingNodeChanges.current = new NodeChangeset();
      if (queued.toArray().length > 0) {
        updateGraphNodes(current => applyNodeChangesIfNeeded(queued, current));
      }
    });
  }, [flushPendingNodeChanges]);

  useEffect(() => () => {
    if (pendingNodeFrame.current) {
      cancelAnimationFrame(pendingNodeFrame.current);
      pendingNodeFrame.current = 0;
    }
  }, []);

  // Map the server graph onto React Flow nodes. This lives here so the App
  // shell does not participate in node rendering or graph reconciliation.
  useEffect(() => {
    const current = new Map(getGraphNodes().map(node => [node.id, node]));
    const wasSeen = graphSeen.current;
    const viewport = flow.getViewport();
    const now = performance.now();
    const graphIds = new Set(graph.nodes.map(node => node.id));
    for (const id of pendingMoves.current.keys()) {
      if (!graphIds.has(id)) pendingMoves.current.delete(id);
      else if (now - pendingMoves.current.get(id)!.at > 2500) pendingMoves.current.delete(id);
    }
    const fileOutputs = graph.nodes
      .filter(node => node.kind === 'output' && !node.isRecorder)
      .map(node => ({ id: node.id, name: node.title }));
    const mapped: RuseFlowNode[] = graph.nodes.map(model => {
      const existing = current.get(model.id);
      let x = model.x;
      let y = model.y;
      const pending = pendingMoves.current.get(model.id);
      if (pending) {
        if (Math.abs(pending.x - x) < 0.5 && Math.abs(pending.y - y) < 0.5) pendingMoves.current.delete(model.id);
        else {
          x = pending.x;
          y = pending.y;
        }
      }
      const sameFile = existing !== undefined && existing.data.filePath === model.filePath;
      return {
        id: model.id,
        type: 'ruseNode',
        position: { x, y },
        selected: existing?.selected ?? false,
        zIndex: existing?.zIndex ?? ++zCounter.current,
        data: {
          ...model,
          fileAnalysis: sameFile ? existing?.data.fileAnalysis : model.fileAnalysis,
          fileAnalysisError: sameFile ? existing?.data.fileAnalysisError : model.fileAnalysisError,
          fileOutputs,
          showDiagnostics: settingsRef.current.showDiagnostics,
          midiEnabled: settingsRef.current.midiEnabled === true,
          highlightMuted: settingsRef.current.highlightMutedNodes,
          transcriberModels: settingsRef.current.transcriberModels,
          translatorModels: settingsRef.current.translatorModels,
        },
      } satisfies RuseFlowNode;
    });

    if (settingsRef.current.showDiagnostics) {
      const existing = current.get(DIAGNOSTICS_NODE_ID);
      mapped.push(existing ?? { ...createDiagnosticsNode(), zIndex: ++zCounter.current });
    }

    setGraphNodes(mapped);

    if (!frameEditing.current) onFramesChange(graph.frames ?? []);

    if (wasSeen) {
      requestAnimationFrame(() => {
        const next = flow.getViewport();
        if (Math.abs(next.x - viewport.x) > 0.5 ||
            Math.abs(next.y - viewport.y) > 0.5 ||
            Math.abs(next.zoom - viewport.zoom) > 0.001) {
          flow.setViewport(viewport);
        }
      });
    }
    // Node gain/mute/color deltas update the flow store directly. Only a
    // structural graph revision needs the full node remap.
  }, [graph.version, onFramesChange, flow, frameEditing, zCounter]);

  // Fit the first real graph once. A restored session can arrive after an empty
  // startup snapshot, and React Flow may not have measured the nodes yet when
  // the first snapshot arrives, so retry once after the viewport settles.
  //
  // Do not depend on graph.version here: any graph publish (volume, mute, app
  // session, frame, catalog) used to re-arm the timers and repeatedly fit the
  // view. Mark the fit as scheduled immediately and keep the timers across
  // later graph updates; user movement cancels the retry through onMoveStart.
  useEffect(() => {
    if (autoFitDone.current || graph.nodes.length === 0 || nodes.length === 0) {
      return;
    }

    autoFitDone.current = true;
    const fit = () => {
      programmaticFit.current = true;
      fitGraphRef.current();
      window.setTimeout(() => {
        programmaticFit.current = false;
      }, 220);
    };
    const first = window.setTimeout(fit, 250);
    const settle = window.setTimeout(() => {
      fit();
      graphSeen.current = true;
      autoFitTimers.current = null;
    }, 1200);
    autoFitTimers.current = { first, settle };
  }, [graph.nodes.length, nodes.length]);

  useEffect(() => () => {
    const timers = autoFitTimers.current;
    if (timers) {
      window.clearTimeout(timers.first);
      window.clearTimeout(timers.settle);
      autoFitTimers.current = null;
    }
  }, []);

  useEffect(() => {
    updateGraphNodes(current => {
      const flagged = current.map(node => node.data.showDiagnostics === settings.showDiagnostics
        ? node
        : { ...node, data: { ...node.data, showDiagnostics: settings.showDiagnostics } });
      const exists = flagged.some(node => node.id === DIAGNOSTICS_NODE_ID);
      if (settings.showDiagnostics && !exists) {
        return [...flagged, { ...createDiagnosticsNode(), zIndex: ++zCounter.current }];
      }
      if (!settings.showDiagnostics && exists) {
        return flagged.filter(node => node.id !== DIAGNOSTICS_NODE_ID);
      }
      return flagged;
    });
  }, [settings.showDiagnostics, zCounter]);

  useEffect(() => {
    updateGraphNodes(current => current.map(node => node.data.isTranscriber
      ? { ...node, data: { ...node.data, transcriberModels: settings.transcriberModels } }
      : node));
  }, [settings.transcriberModels]);

  useEffect(() => {
    updateGraphNodes(current => current.map(node => node.data.isTranslator
      ? { ...node, data: { ...node.data, translatorModels: settings.translatorModels } }
      : node));
  }, [settings.translatorModels]);

  useEffect(() => {
    updateGraphNodes(current => current.map(node => node.data.midiEnabled === (settings.midiEnabled === true)
      ? node
      : { ...node, data: { ...node.data, midiEnabled: settings.midiEnabled === true } }));
  }, [settings.midiEnabled]);

  useEffect(() => {
    updateGraphNodes(current => current.map(node => ({
      ...node,
      data: { ...node.data, highlightMuted: settings.highlightMutedNodes },
    })));
  }, [settings.highlightMutedNodes]);

  useEffect(() => {
    const ids = new Set(graph.links.map(link => link.id));
    setSelectedEdgeIds(current => {
      if ([...current].every(id => ids.has(id))) return current;
      return new Set([...current].filter(id => ids.has(id)));
    });
  }, [graph.links]);

  // Edge color and native labels only depend on a few node fields. Keep the
  // lookup stable when a gain/mute delta replaces the graph node list.
  const edgeNodeSignature = useMemo(() => graph.nodes.map(node =>
    `${node.id}:${node.accent ?? ''}:${node.sampleRate ?? 0}:${node.isNoteDetector ? 1 : 0}`
  ).join('|'), [graph.nodes]);
  const edgeNodeById = useMemo(() => new Map(graph.nodes.map(node => [node.id, node])),
    [edgeNodeSignature]);

  const edges = useMemo<Edge[]>(() => {
    return graph.links.map(link => {
      const source = edgeNodeById.get(link.from);
      return {
        id: link.id,
        source: link.from,
        target: link.to,
        sourceHandle: source?.isNoteDetector ? 'key' : 'out',
        targetHandle: link.kind === 'barge-key' ? 'barge' : link.kind === 'sidechain' ? 'sidechain' : 'in',
        type: 'ruseEdge',
        data: {
          kind: link.kind,
          native: link.native === true,
          nativeRate: link.native === true ? (link.nativeRate || source?.sampleRate) : undefined,
          rejected: rejectedLinkId === link.id,
          physics: settings.cablePhysics,
        },
        animated: false,
        selected: selectedEdgeIds.has(link.id),
        interactionWidth: 22,
        style: { stroke: source?.accent ?? '#5B8DEF', strokeWidth: 2, opacity: 0.84 },
      };
    });
  }, [graph.links, edgeNodeById, rejectedLinkId, settings.cablePhysics, selectedEdgeIds]);

  const onEdgesChange = (changes: EdgeChangeset<Edge>) => {
    for (const change of changes.getByType('remove')) {
      send('disconnect', { id: change.id });
      setSelectedEdgeIds(current => {
        if (!current.has(change.id)) return current;
        const next = new Set(current);
        next.delete(change.id);
        return next;
      });
    }

    for (const change of changes.getByType('select')) {
      setSelectedEdgeIds(current => {
        if (current.has(change.id) === change.selected) return current;
        const next = new Set(current);
        if (change.selected) next.add(change.id);
        else next.delete(change.id);
        return next;
      });
    }
  };

  // Alt or Ctrl click on a cable disconnects it in one gesture, matching the
  // node editors that use Alt+click to break a link.
  const onEdgeClick = (event: React.MouseEvent, edge: Edge) => {
    if (!event.altKey && !event.ctrlKey && !event.metaKey) return;
    event.preventDefault();
    event.stopPropagation();
    setSelectedEdgeIds(current => {
      if (!current.has(edge.id)) return current;
      const next = new Set(current);
      next.delete(edge.id);
      return next;
    });
    send('disconnect', { id: edge.id });
  };

  const onConnect = (connection: Connection) => {
    if (connection.source && connection.target) {
      send('connect', {
        from: connection.source,
        to: connection.target,
        kind: connection.targetHandle === 'barge'
          ? 'barge-key'
          : connection.targetHandle === 'sidechain' ? 'sidechain' : '',
      });
    }
  };

  const nodeById = useMemo(() => new Map(graph.nodes.map(node => [node.id, node])), [graph.nodes]);
  const sourceSignature = useMemo(() => graph.nodes
    .filter(node => node.kind === 'source')
    .map(node => `${node.id}:${node.muted ? 1 : 0}`)
    .join('|'), [graph.nodes]);
  const isValidConnection = useCallback((connection: Connection | Edge) => {
    const source = connection.source ? nodeById.get(connection.source) : undefined;
    const target = connection.target ? nodeById.get(connection.target) : undefined;
    if (!source || !target || source.id === target.id) return false;
    if (source.isNoteDetector && connection.targetHandle !== 'sidechain') return false;
    if (connection.targetHandle === 'barge') {
      return source.kind === 'modifier' &&
             (source.isTranscriber === true || source.isTranslator === true) &&
             target.isTts === true;
    }
    const sourceSide = source.kind === 'source' || source.isNetworkInput === true;
    if (connection.targetHandle === 'sidechain') {
      return (sourceSide || source.kind === 'modifier') &&
             target.kind === 'modifier' && target.supportsSidechain === true;
    }
    return ((sourceSide || source.kind === 'modifier') && target.kind !== 'source');
  }, [nodeById]);

  const hasAudioLink = useCallback((from: string, to: string) =>
    graph.links.some(link =>
      link.from === from && link.to === to && link.kind !== 'sidechain' && link.kind !== 'barge-key'),
    [graph.links]);

  const wouldCreateLoop = useCallback((from: string, to: string) => {
    const pending = [to];
    const seen = new Set<string>();
    while (pending.length > 0) {
      const id = pending.pop()!;
      if (id === from) return true;
      if (!seen.add(id)) continue;
      for (const link of graph.links) {
        if (link.from === id && link.kind !== 'sidechain' && link.kind !== 'barge-key') {
          pending.push(link.to);
        }
      }
    }
    return false;
  }, [graph.links]);

  const bringNodeToFront = (id: string) => {
    const currentTop = getGraphNodes().reduce((top, node) => Math.max(top, node.zIndex ?? 0), 0);
    zCounter.current = Math.max(zCounter.current, currentTop) + 1;
    const zIndex = zCounter.current;
    updateGraphNodes(current => current.map(node => node.id === id ? { ...node, zIndex } : node));
  };

  const clampToVisibleCanvas = (
    position: { x: number; y: number },
    width: number,
    height: number,
  ) => {
    const canvas = document.querySelector<HTMLElement>('.react-flow');
    if (!canvas) return position;

    const rect = canvas.getBoundingClientRect();
    const topLeft = flow.screenToFlowPosition({ x: rect.left, y: rect.top });
    const bottomRight = flow.screenToFlowPosition({ x: rect.right, y: rect.bottom });
    return clampPositionToRect(position, width, height, {
      x: topLeft.x,
      y: topLeft.y,
      width: bottomRight.x - topLeft.x,
      height: bottomRight.y - topLeft.y,
    });
  };

  const onNodeDragStop = (_event: unknown, node: RuseFlowNode, draggedNodes?: RuseFlowNode[]) => {
    flushPendingNodeChanges();
    const current = getGraphNodes();
    const others = current.map(item => ({
      id: item.id,
      x: item.position.x,
      y: item.position.y,
      width: item.measured?.width ?? 204,
      height: item.measured?.height ?? 120,
    }));
    const moving = others.find(item => item.id === node.id);
    if (!moving) {
      draggingRef.current = false;
      setInteracting(false);
      flushPendingTelemetry();
      return;
    }
    const free = clampToVisibleCanvas(
      nearestFreePosition({ ...moving, x: node.position.x, y: node.position.y }, others),
      moving.width,
      moving.height,
    );
    if (free.x !== node.position.x || free.y !== node.position.y) {
      updateGraphNodes(current => current.map(item => item.id === node.id ? { ...item, position: free } : item));
    }

    const draggedRect = {
      x: node.position.x,
      y: node.position.y,
      width: moving.width,
      height: moving.height,
    };
    let connectTarget: RuseFlowNode | undefined;
    let bestOverlap = 0;
    // Skip auto-connect during a multi-node drag so one gesture cannot wire
    // several nodes to whatever happens to overlap.
    if ((!draggedNodes || draggedNodes.length <= 1) && isAudioNode(node.data)) {
      for (const candidate of current) {
        if (candidate.id === node.id || !isAudioNode(candidate.data)) continue;
        if (!audioLinkDirection(node.data, candidate.data)) continue;
        const targetRect = {
          x: candidate.position.x,
          y: candidate.position.y,
          width: candidate.measured?.width ?? candidate.data.width ?? 204,
          height: candidate.measured?.height ?? 140,
        };
        const overlapWidth = Math.max(0, Math.min(draggedRect.x + draggedRect.width, targetRect.x + targetRect.width) - Math.max(draggedRect.x, targetRect.x));
        const overlapHeight = Math.max(0, Math.min(draggedRect.y + draggedRect.height, targetRect.y + targetRect.height) - Math.max(draggedRect.y, targetRect.y));
        const overlap = overlapWidth * overlapHeight;
        const threshold = Math.min(draggedRect.width * draggedRect.height, targetRect.width * targetRect.height) * 0.35;
        if (overlap >= threshold && overlap > bestOverlap) {
          bestOverlap = overlap;
          connectTarget = candidate;
        }
      }
    }

    if (connectTarget) {
      const direction = audioLinkDirection(node.data, connectTarget.data);
      if (direction && !hasAudioLink(direction.from, direction.to) && !wouldCreateLoop(direction.from, direction.to)) {
        send('connect', { from: direction.from, to: direction.to, gain: 1, enabled: true });
      }
    }

    draggingRef.current = false;
    setInteracting(false);
    flushPendingTelemetry();

    if (node.data.diagnostics) {
      saveDiagnosticsLayout({ ...loadDiagnosticsLayout(), x: free.x, y: free.y });
      return;
    }

    pendingMoves.current.set(node.id, { ...free, at: performance.now() });
    send('move', { id: node.id, x: free.x, y: free.y });
  };

  const onNodesDelete = (deleted: RuseFlowNode[]) => {
    for (const node of deleted) {
      if (!node.data.diagnostics) send('remove', { id: node.id });
    }
  };

  const onCanvasKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    const target = event.target as HTMLElement;
    if (target !== event.currentTarget && !target.classList.contains('react-flow__pane')) {
      return;
    }

    if (event.ctrlKey || event.metaKey || event.altKey) {
      return;
    }

    const selected = flow.getNodes().filter(node => node.selected && !node.data.diagnostics);
    if ((event.key === 'c' || event.key === 'C') && selected.length === 1) {
      event.preventDefault();
      onConnectPicker(selected[0].id);
      return;
    }

    let dx = 0;
    let dy = 0;
    switch (event.key) {
      case 'ArrowLeft': dx = -1; break;
      case 'ArrowRight': dx = 1; break;
      case 'ArrowUp': dy = -1; break;
      case 'ArrowDown': dy = 1; break;
      default: return;
    }

    if (selected.length === 0) {
      return;
    }

    event.preventDefault();
    const step = event.shiftKey ? 1 : 10;
    const at = performance.now();
    for (const node of selected) {
      const x = node.position.x + dx * step;
      const y = node.position.y + dy * step;
      updateGraphNodes(current =>
        current.map(item => item.id === node.id ? { ...item, position: { x, y } } : item));
      pendingMoves.current.set(node.id, { x, y, at });
      send('move', { id: node.id, x, y });
    }
  };

  return (
    <>
      <ReactFlow
        nodes={nodes}
        edges={edges}
        tabIndex={0}
        forceColorMode={settings.theme === 'light' ? 'light' : 'dark'}
        aria-label={t('Routing canvas')}
        aria-keyshortcuts="ArrowUp ArrowDown ArrowLeft ArrowRight C"
        onKeyDown={onCanvasKeyDown}
        nodeTypes={nodeTypes}
        edgeTypes={edgeTypes}
        onNodesChange={onNodesChange}
        onEdgesChange={onEdgesChange}
        onConnect={onConnect}
        onMoveStart={cancelAutoFit}
        onConnectStart={() => { cancelAutoFit(); connectingRef.current = true; setInteracting(true); }}
        onConnectEnd={() => {
          connectingRef.current = false;
          setInteracting(false);
          flushPendingTelemetry();
        }}
        connectOnClick
        connectionRadius={42}
        onNodeClick={(_event, node) => { cancelAutoFit(); bringNodeToFront(node.id); onCanvasClick(); }}
        onNodeDragStart={(_event, node) => {
          cancelAutoFit();
          draggingRef.current = true;
          setInteracting(true);
          bringNodeToFront(node.id);
        }}
        onNodeDragStop={onNodeDragStop}
        onNodesDelete={onNodesDelete}
        onBeforeDelete={async ({ nodes: deleting, edges: deletingEdges }) => {
          const hasDiagnostics = deleting.some(node => node.data.diagnostics);
          const deletable = deleting.filter(node => !node.data.diagnostics);
          if (!(await confirmRecorderRemoval(deletable.map(node => node.id)))) return false;
          return hasDiagnostics ? { nodes: deletable, edges: deletingEdges } : true;
        }}
        onNodeContextMenu={(event, node) => {
          event.preventDefault();
          if (node.data.diagnostics) return;
          onNodeMenu(event, node);
        }}
        onEdgeContextMenu={(event, edge) => {
          event.preventDefault();
          onEdgeMenu(event, edge);
        }}
        onEdgeClick={(event, edge) => { cancelAutoFit(); onEdgeClick(event, edge); }}
        onPaneContextMenu={event => {
          event.preventDefault();
          const position = flow.screenToFlowPosition({ x: event.clientX, y: event.clientY });
          onPaneMenu(event as React.MouseEvent, position);
        }}
        onPaneClick={() => { cancelAutoFit(); onCanvasClick(); }}
        isValidConnection={isValidConnection}
        minZoom={0.25}
        maxZoom={2.5}
        snapToGrid={settings.snapToGrid}
        snapGrid={[20, 20]}
        zIndexMode="manual"
        deleteKeyCode={['Delete', 'Backspace']}
        connectionLineComponent={RuseConnectionLine}
        connectionLineStyle={{ stroke: '#65D6D0', strokeWidth: 2, strokeDasharray: '5 4' }}
        connectionDragThreshold={0}
        onlyRenderVisibleElements
        proOptions={{ hideAttribution: true }}
        defaultEdgeOptions={{ type: 'ruseEdge' }}
      >
        <DottedBackground color={themeGraphDotColor(theme)} />
        <ViewportPortal>
          <FrameLayer
            frames={frames}
            frameDraft={frameDraft}
            altPressed={altPressed}
            playersByFrame={frameFilePlayers}
            t={t}
            onMove={onFrameMove}
            onResize={onFrameResize}
            onRename={onFrameRename}
            onSaveTemplate={onFrameSaveTemplate}
            onRemove={onFrameRemove}
            onPlayFrame={playFrameFilePlayers}
            onStopFrame={stopFrameFilePlayers}
          />
        </ViewportPortal>
        <Panel position="top-left" className="graph-caption">
          <span>{t('Routing canvas')}</span>
          <strong>{t('{nodes} nodes · {cables} cables', { nodes: graph.nodes.length, cables: edges.length })}</strong>
        </Panel>
        {!frameTipDismissed && frames.length === 0 && graph.nodes.length >= 2 && (
          <Panel position="bottom-center" className="frame-tip">
            <span>{t('Hold Ctrl and drag on empty canvas to draw a Frame. Drag its title bar to move the whole group.')}</span>
            <button type="button" className="icon-button compact" aria-label={t('Close')} title={t('Close')} onClick={onDismissFrameTip}><X size={11} /></button>
          </Panel>
        )}
        <Panel position="bottom-left" className="canvas-controls">
          <button title={t('Zoom out')} aria-label={t('Zoom out')} onClick={() => flow.zoomOut({ duration: 120 })}><Minus size={24} /></button>
          <button title={t('Reset zoom')} aria-label={t('Reset zoom')} onClick={() => flow.zoomTo(1, { duration: 160 })}><ZoomReadout /></button>
          <button title={t('Zoom in')} aria-label={t('Zoom in')} onClick={() => flow.zoomIn({ duration: 120 })}><Plus size={24} /></button>
          <button title={t('Fit graph (F)')} aria-label={t('Fit graph')} onClick={() => { cancelAutoFit(); onFitGraph(); }}><Maximize2 size={24} /></button>
        </Panel>
        <MiniMapGate
          enabled={graph.nodes.length > 0 && settings.minimapMode !== 1}
          timelineOpen={timelineOpen}
        />
        <RouteHintOverlay nodes={nodes} links={graph.links} sourceSignature={sourceSignature} />
      </ReactFlow>
      {showRouteCheck && (
        <Suspense fallback={null}>
          <RouteCheckDialog
            nodes={nodes}
            links={graph.links}
            warnings={graph.warnings}
            running={running}
            onOpenFirstRoute={onOpenFirstRoute}
            onOpenMixer={onOpenMixer}
            onRemoveInvalid={onRemoveInvalid}
            onClose={onCloseRouteCheck}
          />
        </Suspense>
      )}
    </>
  );
}
