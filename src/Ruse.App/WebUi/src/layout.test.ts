import { describe, expect, it } from 'vitest';
import { chainLayout, clampPositionToRect, filePlayerIdsByFrame, audioLinkDirection, isAudioNode, nodeInFrame, tidyGraphLayout } from './layout';
import type { AudioLinkData, ChainLayoutLink, ChainLayoutNode } from './layout';
import type { FrameModel, NodeModel } from './types';

const nodes: ChainLayoutNode[] = [
  { id: 'mic', kind: 'source' },
  { id: 'effect1', kind: 'modifier' },
  { id: 'effect2', kind: 'modifier' },
  { id: 'effect3', kind: 'modifier' },
  { id: 'effect4', kind: 'modifier' },
  { id: 'output', kind: 'output' },
];

const links: ChainLayoutLink[] = [
  { from: 'mic', to: 'effect1' },
  { from: 'effect1', to: 'effect2' },
  { from: 'effect2', to: 'output' },
  { from: 'mic', to: 'effect3' },
  { from: 'effect3', to: 'effect4' },
  { from: 'effect4', to: 'output' },
];

describe('chainLayout', () => {
  it('places parallel effect chains on separate rows', () => {
    const positions = new Map(chainLayout(nodes, links).map(position => [position.id, position]));

    expect(positions.get('effect1')?.y).toBe(positions.get('mic')?.y);
    expect(positions.get('effect3')?.y).toBeGreaterThan(positions.get('effect1')?.y ?? 0);
    expect(positions.get('effect3')?.x).toBe(positions.get('effect1')?.x);
    expect(positions.get('effect4')?.x).toBe(positions.get('effect2')?.x);
    expect(positions.get('output')?.x).toBeGreaterThan(positions.get('effect2')?.x ?? 0);
    expect(positions.get('output')?.y).toBe(positions.get('mic')?.y);
  });

  it('keeps a shared prefix on one row and branches below it', () => {
    const branchNodes: ChainLayoutNode[] = [
      { id: 'mic', kind: 'source' },
      { id: 'effect1', kind: 'modifier' },
      { id: 'effect2', kind: 'modifier' },
      { id: 'effect3', kind: 'modifier' },
      { id: 'output', kind: 'output' },
    ];
    const branchLinks: ChainLayoutLink[] = [
      { from: 'mic', to: 'effect1' },
      { from: 'effect1', to: 'effect2' },
      { from: 'effect2', to: 'output' },
      { from: 'effect1', to: 'effect3' },
      { from: 'effect3', to: 'output' },
    ];

    const positions = new Map(chainLayout(branchNodes, branchLinks).map(position => [position.id, position]));

    expect(positions.get('effect1')?.y).toBe(positions.get('mic')?.y);
    expect(positions.get('effect2')?.x).toBe(positions.get('effect3')?.x);
    expect(positions.get('effect3')?.y).toBeGreaterThan(positions.get('effect2')?.y ?? 0);
    expect(positions.get('output')?.y).toBe(positions.get('mic')?.y);
  });
});

describe('tidyGraphLayout', () => {
  const frames: FrameModel[] = [
    { id: 'group', name: 'Group 1', x: 0, y: 0, width: 600, height: 400 },
  ];

  it('leaves nodes whose center is inside a frame out of the tidy positions', () => {
    const layoutNodes: ChainLayoutNode[] = [
      { id: 'mic', kind: 'source', x: 100, y: 100, width: 200, height: 140 },
      { id: 'effect', kind: 'modifier', x: 340, y: 100, width: 200, height: 140 },
      { id: 'out', kind: 'output', x: 1200, y: 900, width: 200, height: 140 },
    ];
    const positions = new Map(
      tidyGraphLayout(layoutNodes, [{ from: 'mic', to: 'effect' }, { from: 'effect', to: 'out' }], frames)
        .map(position => [position.id, position]),
    );

    expect(positions.has('mic')).toBe(false);
    expect(positions.has('effect')).toBe(false);
    expect(positions.has('out')).toBe(true);
  });

  it('returns nothing when every node is inside a frame', () => {
    const layoutNodes: ChainLayoutNode[] = [
      { id: 'mic', kind: 'source', x: 100, y: 100, width: 200, height: 140 },
      { id: 'effect', kind: 'modifier', x: 340, y: 100, width: 200, height: 140 },
    ];

    expect(tidyGraphLayout(layoutNodes, [{ from: 'mic', to: 'effect' }], frames)).toEqual([]);
  });

  it('moves the layout below frames instead of placing nodes inside them', () => {
    const layoutNodes: ChainLayoutNode[] = [
      { id: 'mic', kind: 'source', x: 100, y: 600, width: 200, height: 140 },
      { id: 'out', kind: 'output', x: 100, y: 800, width: 200, height: 140 },
    ];
    const positions = tidyGraphLayout(layoutNodes, [{ from: 'mic', to: 'out' }], frames);

    expect(positions).toHaveLength(2);
    for (const position of positions) {
      expect(position.y).toBeGreaterThanOrEqual(frames[0].y + frames[0].height);
      const node = layoutNodes.find(item => item.id === position.id);
      expect(nodeInFrame({ x: position.x, y: position.y, width: node?.width, height: node?.height }, frames[0])).toBe(false);
    }
  });

  it('uses the node center for frame membership', () => {
    expect(nodeInFrame({ x: -100, y: 100, width: 200, height: 140 }, frames[0])).toBe(true);
    expect(nodeInFrame({ x: -101, y: 100, width: 200, height: 140 }, frames[0])).toBe(false);
  });
});

describe('clampPositionToRect', () => {
  const rect = { x: 0, y: 0, width: 800, height: 600 };

  it('keeps a normal node unchanged', () => {
    expect(clampPositionToRect({ x: 100, y: 80 }, 200, 120, rect)).toEqual({ x: 100, y: 80 });
  });

  it('clamps above the visible canvas', () => {
    expect(clampPositionToRect({ x: 100, y: -216 }, 200, 120, rect)).toEqual({ x: 100, y: 0 });
  });

  it('clamps all four edges', () => {
    expect(clampPositionToRect({ x: -50, y: -20 }, 200, 120, rect)).toEqual({ x: 0, y: 0 });
    expect(clampPositionToRect({ x: 700, y: 550 }, 200, 120, rect)).toEqual({ x: 600, y: 480 });
  });

  it('pins an oversized node to the top-left', () => {
    expect(clampPositionToRect({ x: 300, y: 300 }, 900, 700, rect)).toEqual({ x: 0, y: 0 });
  });
});

const node = (id: string, kind: AudioLinkData['kind'], extra: Partial<AudioLinkData> = {}) =>
  ({ id, kind, ...extra } as AudioLinkData);

describe('audioLinkDirection', () => {
  it('connects a source onto an output', () => {
    expect(audioLinkDirection(node('s', 'source'), node('o', 'output'))).toEqual({ from: 's', to: 'o' });
  });

  it('reverses when the moved node is the sink', () => {
    expect(audioLinkDirection(node('o', 'output'), node('s', 'source'))).toEqual({ from: 's', to: 'o' });
  });

  it('chains modifiers using the moved node as the source', () => {
    expect(audioLinkDirection(node('m1', 'modifier'), node('m2', 'modifier'))).toEqual({ from: 'm1', to: 'm2' });
  });

  it('routes a source through a dropped modifier', () => {
    expect(audioLinkDirection(node('m', 'modifier'), node('s', 'source'))).toEqual({ from: 's', to: 'm' });
  });

  it('treats a combined network node as both ends', () => {
    const network = node('n', 'network', { isNetworkInput: true, isNetworkOutput: true });
    expect(audioLinkDirection(network, node('s', 'source'))).toEqual({ from: 's', to: 'n' });
  });

  it('rejects notes, diagnostics and same-node pairs', () => {
    expect(audioLinkDirection(node('s', 'source'), node('t', 'text', { isTextNote: true }))).toBeNull();
    expect(audioLinkDirection(node('s', 'source'), node('s', 'source'))).toBeNull();
    expect(isAudioNode(node('t', 'text', { isTextNote: true }))).toBe(false);
    expect(isAudioNode(node('d', 'modifier', { diagnostics: true }))).toBe(false);
    expect(isAudioNode(node('o', 'output'))).toBe(true);
  });
});

const player = (id: string, extra: Partial<NodeModel> = {}) =>
  ({
    id,
    kind: 'source',
    flavor: 'file',
    title: id,
    subtitle: '',
    accent: '',
    x: 0,
    y: 0,
    width: 200,
    height: 100,
    volume: 1,
    muted: false,
    parameters: [],
    isFilePlayer: true,
    filePath: 'C:\\music\\test.wav',
    ...extra,
  } as NodeModel);

describe('filePlayerIdsByFrame', () => {
  const frames: FrameModel[] = [
    { id: 'left', name: 'Left', x: 0, y: 0, width: 400, height: 300 },
    { id: 'right', name: 'Right', x: 600, y: 0, width: 400, height: 300 },
  ];

  it('collects file players by the center of the node', () => {
    const map = filePlayerIdsByFrame(frames, [
      player('inside', { x: 100, y: 100 }),
      player('outside', { x: 450, y: 100 }),
      player('right', { x: 700, y: 100 }),
      player('edge', { x: 300, y: 200 }),
    ]);

    expect(map.get('left')).toEqual(['inside', 'edge']);
    expect(map.get('right')).toEqual(['right']);
  });

  it('includes players whose center sits exactly on a frame edge', () => {
    const map = filePlayerIdsByFrame(frames, [
      player('left-edge', { x: -100, y: 100 }),
      player('top-edge', { x: 100, y: -50 }),
      player('bottom-edge', { x: 100, y: 250 }),
      player('right-edge', { x: 300, y: 100 }),
    ]);

    expect(map.get('left')).toEqual(['left-edge', 'top-edge', 'bottom-edge', 'right-edge']);
  });

  it('ignores other sources and players without a file', () => {
    const map = filePlayerIdsByFrame(frames, [
      player('mic', { isFilePlayer: false }),
      player('empty', { filePath: '' }),
      player('loaded'),
    ]);

    expect(map.get('left')).toEqual(['loaded']);
    expect(map.has('right')).toBe(false);
  });
});
