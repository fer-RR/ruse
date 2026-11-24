export interface TimelineAutomationPoint {
  sample: number;
  value: number;
  curve: number;
}

export interface TimelineAutomationLaneModel {
  id: string;
  targetNodeId: string;
  processorIndex: number;
  parameterIndex: number;
  points: TimelineAutomationPoint[];
}

export interface TimelineMidiNoteModel {
  startSample: number;
  lengthSamples: number;
  channel: number;
  note: number;
  velocity: number;
}

export interface TimelineMidiControllerModel {
  startSample: number;
  channel: number;
  controller: number;
  value: number;
}

export interface TimelineMidiPitchBendModel {
  startSample: number;
  channel: number;
  value: number;
}

export interface TimelineClipModel {
  id: string;
  name: string;
  sourcePath: string;
  startSample: number;
  lengthSamples: number;
  sourceOffsetSamples: number;
  gain: number;
  pitchSemitones: number;
  fadeInSamples: number;
  fadeOutSamples: number;
  loop: boolean;
  isMidi: boolean;
  midiNotes: TimelineMidiNoteModel[];
  midiControllers: TimelineMidiControllerModel[];
  midiPitchBends: TimelineMidiPitchBendModel[];
  peaks: number[];
}

export interface TimelineTrackModel {
  id: string;
  name: string;
  sourceNodeId?: string;
  generatorNodeId?: string;
  gain: number;
  muted: boolean;
  solo: boolean;
  clips: TimelineClipModel[];
  automation: TimelineAutomationLaneModel[];
}

export interface TimelineMarkerModel {
  id: string;
  name: string;
  startSample: number;
  endSample: number;
  color?: string;
}

export interface TimelineProjectModel {
  version: number;
  sampleRate: number;
  tempo: number;
  timeSignatureNumerator: number;
  timeSignatureDenominator: number;
  loopStartSample: number;
  loopEndSample: number;
  markers: TimelineMarkerModel[];
  tracks: TimelineTrackModel[];
}

export interface TimelineState {
  project: TimelineProjectModel;
  playheadSample: number;
  playing: boolean;
  sampleRate: number;
  canUndo?: boolean;
  canRedo?: boolean;
  recording?: boolean;
  metronome?: boolean;
  countInBeats?: number;
  countInOnRecord?: boolean;
  bouncing?: boolean;
  bounceProgress?: number;
}

export interface TimelineAutomationTarget {
  nodeId: string;
  trackId?: string;
  section?: 'track' | 'shared';
  label: string;
  processorIndex: number;
  parameterIndex: number;
  min: number;
  max: number;
  value: number;
}

