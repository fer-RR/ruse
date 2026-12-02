import { demoSettings } from './demo';
import { DIAGNOSTICS_NODE_ID, loadDiagnosticsLayout } from './diagnostics';
import type { RuseFlowNode } from './flow';
import type { CatalogItem, CatalogSnapshot, FrameModel, NodeModel, SettingsModel } from './types';

export const emptyCatalog: CatalogSnapshot = {
  apps: [], outputs: [], inputs: [], virtuals: [], effects: [], chains: [], vst3Plugins: [], frameTemplates: [], samples: [],
  defaultOutputId: '', defaultOutputName: '', perAppCaptureAvailable: true,
};
export const initialSettings: SettingsModel = demoSettings;
export const EMPTY_NODES: NodeModel[] = [];
export const systemItem: CatalogItem = {
  id: 'system', kind: 'system', name: 'System audio', subtitle: 'Windows loopback',
  details: 'Capture everything playing through the default output',
};

export function createDiagnosticsNode(): RuseFlowNode {
  const layout = loadDiagnosticsLayout();
  return {
    id: DIAGNOSTICS_NODE_ID,
    type: 'ruseNode',
    position: { x: layout.x, y: layout.y },
    data: {
      id: DIAGNOSTICS_NODE_ID,
      kind: 'modifier',
      flavor: 'diagnostics',
      title: 'Diagnostics',
      subtitle: 'Live engine telemetry',
      accent: '#65D6D0',
      x: layout.x,
      y: layout.y,
      volume: 1,
      muted: false,
      parameters: [],
      isRecorder: false,
      recordingPath: '',
      recordingFormat: 'Wav24',
      highlightMuted: false,
      diagnostics: true,
    },
  };
}

export interface RenamePrompt { id: string; title: string }
export interface FrameRemoval { frame: FrameModel; nodeIds: string[] }
export interface RecorderRemoval { id: string; title: string; resolve?: (ok: boolean) => void }
export interface CanvasMenu {
  x: number;
  y: number;
  kind: 'node' | 'edge' | 'pane';
  id?: string;
  flowX?: number;
  flowY?: number;
  node?: NodeModel;
}
