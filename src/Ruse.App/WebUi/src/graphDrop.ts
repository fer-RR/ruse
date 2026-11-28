import { send } from './bridge';
import type { RuseFlowNode } from './flow';
import { isAudioNode } from './layout';
import type { CatalogItem } from './types';

interface GraphDropOptions {
  event: React.DragEvent<HTMLElement>;
  screenToFlowPosition: (point: { x: number; y: number }) => { x: number; y: number };
  nodes: RuseFlowNode[];
  findFreeSpot: (position: { x: number; y: number }, width?: number, height?: number) => { x: number; y: number };
  findLinkAtPoint: (point: { x: number; y: number }) => string | undefined;
  sendAdd: (
    item: CatalogItem,
    position: { x: number; y: number },
    linkId?: string,
    connectTo?: string,
  ) => void;
}

function nodeAt(nodes: RuseFlowNode[], position: { x: number; y: number }) {
  return nodes.find(node => {
    const width = node.measured?.width ?? node.data.width ?? 204;
    const height = node.measured?.height ?? 140;
    return position.x >= node.position.x && position.x <= node.position.x + width &&
      position.y >= node.position.y && position.y <= node.position.y + height;
  });
}

function outputAt(nodes: RuseFlowNode[], position: { x: number; y: number }) {
  return nodes.find(node => {
    if (node.data.kind !== 'output' && node.data.isNetworkOutput !== true) return false;
    const width = node.measured?.width ?? node.data.width ?? 204;
    const height = node.measured?.height ?? 140;
    return position.x >= node.position.x && position.x <= node.position.x + width &&
      position.y >= node.position.y && position.y <= node.position.y + height;
  });
}

/** Handles files, media, library items and templates dropped on the canvas. */
export function handleGraphDrop({
  event,
  screenToFlowPosition,
  nodes,
  findFreeSpot,
  findLinkAtPoint,
  sendAdd,
}: GraphDropOptions) {
  event.preventDefault();
  const files = Array.from(event.dataTransfer.files ?? []);
  if (files.length > 0) {
    const position = screenToFlowPosition({ x: event.clientX, y: event.clientY });
    const output = outputAt(nodes, position);
    const spot = output
      ? { x: Math.max(0, output.position.x - 240), y: output.position.y }
      : findFreeSpot({ x: position.x - 102, y: position.y - 60 });
    window.chrome?.webview?.postMessageWithAdditionalObjects?.(
      { type: 'file-drop', payload: { x: spot.x, y: spot.y, connectTo: output?.id } },
      files,
    );
    return;
  }

  const mediaListRaw = event.dataTransfer.getData('application/ruse-media-list');
  const mediaPath = event.dataTransfer.getData('application/ruse-media');
  let mediaPaths: string[] = [];
  if (mediaListRaw) {
    try {
      const parsed: unknown = JSON.parse(mediaListRaw);
      if (Array.isArray(parsed)) {
        mediaPaths = parsed.filter((path): path is string => typeof path === 'string' && path.length > 0);
      }
    } catch {
      mediaPaths = [];
    }
  } else if (mediaPath) {
    mediaPaths = [mediaPath];
  }
  if (mediaPaths.length > 0) {
    const position = screenToFlowPosition({ x: event.clientX, y: event.clientY });
    const output = outputAt(nodes, position);
    const spot = output
      ? { x: Math.max(0, output.position.x - 240), y: output.position.y }
      : findFreeSpot({ x: position.x - 102, y: position.y - 60 });
    mediaPaths.forEach((path, index) => {
      send('add-file-player', {
        path,
        x: output ? Math.max(0, spot.x - (index % 3) * 220) : spot.x + (index % 3) * 220,
        y: spot.y + Math.floor(index / 3) * 170,
        connectTo: output?.id,
      });
    });
    return;
  }

  const raw = event.dataTransfer.getData('application/ruse-item');
  if (!raw) return;
  const item = JSON.parse(raw) as CatalogItem;
  const position = screenToFlowPosition({ x: event.clientX, y: event.clientY });
  if (item.kind === 'template') {
    send('insert-template', {
      id: item.id,
      x: Math.round((position.x - 180) / 20) * 20,
      y: Math.round((position.y - 100) / 20) * 20,
    });
    return;
  }

  const canInsert = item.kind === 'effect' || item.kind === 'chain' ||
    (item.kind === 'vst3' && !item.isVst3Instrument);
  const linkId = canInsert ? findLinkAtPoint(position) : undefined;
  const halfWidth = item.kind === 'vst3' ? 170 : 102;
  let addPosition = linkId
    ? { x: position.x - halfWidth, y: position.y - 60 }
    : findFreeSpot({ x: position.x, y: position.y }, halfWidth * 2);
  let connectTo = '';
  if (!linkId) {
    const hit = nodeAt(nodes, position);
    if (hit && isAudioNode(hit.data)) connectTo = hit.id;
  }
  if (item.kind === 'sample' && item.filePath) {
    const output = outputAt(nodes, position);
    if (output) {
      addPosition = { x: Math.max(0, output.position.x - 240), y: output.position.y };
      connectTo = output.id;
    }
  }
  sendAdd(item, addPosition, linkId, connectTo);
}
