import type { ThemeId } from './themes';

export type NodeKind = 'source' | 'output' | 'modifier' | 'network' | 'text';
export type LinkKind = 'direct' | 'source-modifier' | 'modifier-modifier' | 'modifier-output' | 'sidechain' | 'barge-key';
export type CatalogKind = 'app' | 'system' | 'metronome' | 'tone' | 'synth' | 'tts' | 'network' | 'network-in' | 'network-out' | 'output' | 'input' | 'virtual' | 'effect' | 'mixer' | 'chain' | 'file-player' | 'sample' | 'text-note' | 'recorder' | 'vst3' | 'template';

export interface ChainElement {
  typeId: string;
  parameters: Record<string, number>;
}

export interface CatalogItem {
  id: string;
  kind: CatalogKind;
  name: string;
  subtitle: string;
  details: string;
  processId?: number;
  processName?: string;
  active?: boolean;
  deviceId?: string;
  deviceName?: string;
  direction?: string;
  provider?: string;
  virtual?: boolean;
  isVst3Instrument?: boolean;
  isDefault?: boolean;
  badge?: string;
  micHint?: string;
  iconDataUrl?: string;
  filePath?: string;
  parameters?: ParameterModel[];
  elements?: ChainElement[];
}

export interface CatalogSnapshot {
  apps: CatalogItem[];
  outputs: CatalogItem[];
  inputs: CatalogItem[];
  virtuals: CatalogItem[];
  effects: CatalogItem[];
  chains: CatalogItem[];
  vst3Plugins: CatalogItem[];
  frameTemplates: CatalogItem[];
  samples: CatalogItem[];
  sampleDirectory?: string;
  defaultOutputId: string;
  defaultOutputName: string;
  perAppCaptureAvailable: boolean;
  perAppCaptureMessage?: string;
}

export interface MediaFolderModel {
  path: string;
  name: string;
  exists: boolean;
}

export interface MediaFileModel {
  path: string;
  name: string;
  folder: string;
  extension: string;
  sizeBytes: number;
  modifiedUtc: string;
}

export interface MediaListModel {
  folders: MediaFolderModel[];
  files: MediaFileModel[];
  error?: string | null;
}

export interface ParameterModel {
  processorIndex: number;
  parameterIndex: number;
  name: string;
  min: number;
  max: number;
  value: number;
  unit: string;
  logarithmic: boolean;
  isToggle: boolean;
  isInteger: boolean;
  isChoice: boolean;
  options: string[];
  midiBinding?: string;
  midiLearning?: boolean;
}

export interface FileAnalysis {
  fileName: string;
  extension: string;
  fileSizeBytes: number;
  lastModifiedUtc?: string | null;
  durationSeconds: number;
  sampleRate: number;
  channels: number;
  bitsPerSample: number;
  encoding: string;
  bitrateKbps: number;
  frameCount: number;
  peakDb: number;
  truePeakDb: number;
  rmsDb: number;
  crestFactorDb: number;
  integratedLufs: number;
  loudnessRange: number;
  dcOffsetLeft: number;
  dcOffsetRight: number;
  stereoCorrelation: number;
  stereoBalanceDb: number;
  silencePercent: number;
  clippedSamples: number;
  analyzedUtc: string;
}

export interface NodeModel {
  id: string;
  controlId?: string;
  kind: NodeKind;
  flavor: string;
  title: string;
  subtitle: string;
  accent: string;
  x: number;
  y: number;
  width?: number;
  height?: number;
  volume: number;
  muted: boolean;
  solo?: boolean;
  groupGain?: number;
  groupMuted?: boolean;
  groupSolo?: boolean;
  color?: string;
  groupId?: string;
  groupKey?: string;
  supportsSidechain?: boolean;
  micHint?: string;
  deviceId?: string;
  processId?: number;
  processName?: string;
  sampleRate?: number;
  bitsPerSample?: number;
  channels?: number;
  channelLayout?: string;
  channelMode?: string;
  effectiveChannelMode?: string;
  channelPair?: number;
  monoChannel?: number;
  includeLfe?: boolean;
  hasChannelChoice?: boolean;
  hasSurroundLayout?: boolean;
  hasLfe?: boolean;
  showDiagnostics?: boolean;
  midiEnabled?: boolean;
  parameters: ParameterModel[];
  enabled?: boolean;
  faulted?: boolean;
  faultCount?: number;
  isSpectrum?: boolean;
  isSpectrogram?: boolean;
  isWaveform?: boolean;
  isGraphicEq?: boolean;
  isParametricEq?: boolean;
  isHearingProfile?: boolean;
  isMixer?: boolean;
  mixerWidth?: number;
  mixerAutoGain?: boolean;
  mixerCrossfade?: number;
  mixerInputs?: MixerInputModel[];
  eqBandTypes?: string[];
  isConvolutionReverb?: boolean;
  irPath?: string;
  irName?: string;
  irError?: string;
  isNoiseSuppression?: boolean;
  isDeepFilterNet?: boolean;
  deepFilterNetInstalled?: boolean;
  noiseProfilePath?: string;
  noiseProfileName?: string;
  noiseProfileError?: string;
  isParallel?: boolean;
  send?: number;
  isFilePlayer?: boolean;
  canFreezeEffects?: boolean;
  filePath?: string;
  fileOutputId?: string;
  fileOutputs?: Array<{ id: string; name: string }>;
  fileLoop?: boolean;
  fileSpeed?: number;
  fileRootNote?: number;
  fileTargetNote?: number;
  filePitchCents?: number;
  fileTapeMode?: boolean;
  fileAnalysis?: FileAnalysis | null;
  fileAnalysisError?: string;
  stemModelInstalled?: boolean;
  stemModelName?: string;
  stemCount?: number;
  stemKaraoke?: boolean;
  stemPhase?: string;
  stemProgress?: number;
  stemError?: string;
  isMetronome?: boolean;
  metronomeBpm?: number;
  metronomeBeatsPerBar?: number;
  isToneGenerator?: boolean;
  toneFrequency?: number;
  toneWaveform?: string;
  toneLevelDb?: number;
  isSynthGenerator?: boolean;
  synthFrequency?: number;
  synthWaveform?: string;
  synthLevelDb?: number;
  synthHarmonics?: number;
  synthDetuneCents?: number;
  synthNoise?: number;
  synthCutoffHz?: number;
  synthResonance?: number;
  synthMovement?: number;
  synthLfoRateHz?: number;
  synthStereoWidth?: number;
  isNoteDetector?: boolean;
  isNetworkInput?: boolean;
  isNetworkOutput?: boolean;
  networkHost?: string;
  networkPort?: number;
  networkLocalIp?: string;
  networkError?: string;
  networkBufferedMs?: number;
  chatPort?: number;
  isTts?: boolean;
  ttsText?: string;
  ttsSpokenLength?: number;
  ttsSourceNodeId?: string;
  ttsModel?: string;
  ttsSpeed?: number;
  ttsVoice?: number;
  ttsLanguage?: string;
  ttsLanguages?: string[];
  ttsVoices?: string[];
  ttsReferencePath?: string;
  ttsReferenceName?: string;
  ttsCanClone?: boolean;
  ttsUsesGpu?: boolean;
  ttsStatus?: string;
  ttsModelInstalled?: boolean;
  ttsSources?: Array<{ id: string; title: string; kind: string }>;
  isDbMeter?: boolean;
  isLoudness?: boolean;
  isTranscriber?: boolean;
  transcriberModel?: string;
  isTranslator?: boolean;
  translatorTarget?: string;
  translatorModel?: string;
  translatorProvider?: string;
  translatorTextSourceId?: string;
  translatorTextSources?: Array<{ id: string; title: string; kind: string }>;
  translatorModels?: TranslatorModelInfo[];
  isVst3?: boolean;
  isVst3Instrument?: boolean;
  vst3TakeRecording?: boolean;
  vst3MidiRecording?: boolean;
  vst3Identifier?: string;
  vst3Status?: string;
  vst3Vendor?: string;
  vst3Version?: string;
  vst3Error?: string;
  vst3HasEditor?: boolean;
  vst3EditorOpen?: boolean;
  vst3LatencyMs?: number;
  vst3MidiEnabled?: boolean;
  vst3MidiChannel?: number;
  vst3TransportEnabled?: boolean;
  midiGainBinding?: string;
  midiMuteBinding?: string;
  midiGainLearning?: boolean;
  midiMuteLearning?: boolean;
  isRecorder: boolean;
  recordingPath: string;
  recordingFormat: string;
  recorderSampleRate?: number;
  recorderMode?: string;
  recorderAutoSave?: boolean;
  recorderSaveToSamples?: boolean;
  recorderSilenceStopSeconds?: number;
  recorderStartThresholdDb?: number;
  chainName?: string;
  chainElements?: string[];
  duplicateRisk?: boolean;
  duplicateWarning?: string;
  warningSeverity?: 'warning' | 'info' | string;
  invalid?: boolean;
  invalidReason?: string;
  isTextNote?: boolean;
  textContent?: string;
  textFileName?: string;
}

export interface NodeStateUpdate {
  id: string;
  volume?: number;
  muted?: boolean;
  solo?: boolean;
  groupGain?: number;
  groupMuted?: boolean;
  groupSolo?: boolean;
  enabled?: boolean;
  send?: number;
  parallel?: boolean;
  color?: string;
  accent?: string;
}

export interface MixerStateUpdate {
  id: string;
  graphVersion?: number;
  width: number;
  autoGain: boolean;
  crossfade: number;
}

export interface MixerInputStateUpdate {
  mixerId: string;
  graphVersion?: number;
  input: MixerInputModel;
}

export interface MixerInputModel {
  linkId: string;
  title: string;
  gain: number;
  pan: number;
  delayMs: number;
  muted: boolean;
  solo: boolean;
  busB: boolean;
  inverted: boolean;
}

export interface LinkStateUpdate {
  id: string;
  gain: number;
  pan?: number;
  delayMs?: number;
  enabled: boolean;
  solo?: boolean;
  busB?: boolean;
  inverted?: boolean;
  native: boolean;
  nativeRate: number;
}

export interface LinkModel {
  id: string;
  from: string;
  to: string;
  kind: LinkKind;
  gain: number;
  pan?: number;
  delayMs?: number;
  enabled?: boolean;
  solo?: boolean;
  busB?: boolean;
  inverted?: boolean;
  native?: boolean;
  nativeFallback?: boolean;
  nativeRate?: number;
  nativeBlockedReason?: string;
}

export interface GraphWarning {
  sourceId: string;
  outputId: string;
  deviceName: string;
  message: string;
  severity: 'warning' | 'info' | string;
}

export interface GraphSnapshot {
  version: number;
  nodes: NodeModel[];
  links: LinkModel[];
  frames?: FrameModel[];
  warnings?: GraphWarning[];
  running: boolean;
}

export interface FrameModel {
  id: string;
  name: string;
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface FirstRouteResult {
  sourceId: string;
  sourceTitle: string;
  outputTitle: string;
  warning?: string;
  severity?: 'warning' | 'info' | string;
}

export interface LyricsWord {
  startMs: number;
  endMs: number;
  text: string;
}

export interface LyricsLine {
  startMs: number;
  endMs: number;
  text: string;
  words?: LyricsWord[];
}

export interface LyricsState {
  nodeId: string;
  status: 'loading' | 'synced' | 'plain' | 'instrumental' | 'notfound' | 'error' | 'cleared';
  title: string;
  artist: string;
  album: string;
  provider?: string | null;
  providerId?: number | null;
  offsetMs: number;
  instrumental: boolean;
  plainLyrics?: string | null;
  error?: string | null;
  lines: LyricsLine[];
}

export interface ScoreNote {
  startMs: number;
  endMs: number;
  midi: number;
}

export interface ScoreState {
  nodeId: string;
  status: 'preparing' | 'ready' | 'running' | 'finished' | 'error' | string;
  progress: number;
  error?: string | null;
  total: number;
  best: number;
  pitchScore: number;
  rhythmScore: number;
  expressionScore: number;
  notesHit: number;
  notesTotal: number;
  combo: number;
  pitchValid: boolean;
  pitchMidi: number;
  pitchCents: number;
  pitchHz: number;
  pitchConfidence: number;
  positionSeconds: number;
  durationSeconds: number;
  currentNoteStartMs: number;
  currentNoteEndMs: number;
  currentNoteMidi: number;
  latencyMs: number;
  toleranceSemitones: number;
  micDeviceId: string;
  micName: string;
}

export interface NodeTelemetry {
  level: number;
  levelLeft?: number;
  levelRight?: number;
  meterDbLeft?: number;
  meterDbRight?: number;
  clipping: boolean;
  clipGuardActive?: boolean;
  filePlaying?: boolean;
  filePaused?: boolean;
  filePositionSeconds?: number;
  fileDurationSeconds?: number;
  recordingStatus?: string;
  recordingSeconds?: number;
  recordingError?: string;
  spectrum?: number[];
  spectrumPeakHz?: number;
  spectrogram?: string;
  spectrogramPeakHz?: number;
  spectrogramBands?: number;
  spectrogramColumns?: number;
  spectrogramNewColumns?: number;
  spectrogramTotalColumns?: number;
  spectrogramFull?: boolean;
  spectrogramWindowSeconds?: number;
  waveform?: number[];
  waveformPeak?: number;
  db?: number;
  peakDb?: number;
  dbLeft?: number;
  dbRight?: number;
  peakDbLeft?: number;
  peakDbRight?: number;
  dbMeterVertical?: boolean;
  loudnessIntegrated?: number;
  loudnessShortTerm?: number;
  loudnessRange?: number;
  loudnessTruePeak?: number;
  transcriptionStatus?: string;
  transcript?: string;
  partialTranscript?: string;
  translatedTranscript?: string;
  translatedPartial?: string;
  detectedLanguage?: string;
  transcriptionError?: string;
  transcriptionLevel?: number;
  transcriptionHasAudio?: boolean;
  transcriptionElapsed?: number;
  usesGpu?: boolean;
  noteName?: string;
  noteMidi?: number;
  noteCents?: number;
  noteHz?: number;
  noteConfidence?: number;
  noteActive?: boolean;
  inputLatencyMs?: number;
  inputCaptureLatencyMs?: number;
  inputBufferLatencyMs?: number;
  outputLatencyMs?: number;
  inputSampleRate?: number;
  inputResampling?: boolean;
  inputResamplerLatencyMs?: number;
  outputSampleRate?: number;
  outputResampling?: boolean;
  networkPackets?: number;
  networkLostPackets?: number;
  networkUnderruns?: number;
  networkStreamResets?: number;
}

export interface DiagnosticInfo {
  cpuPercent: number;
  cpuShare: number;
  gpuPercent?: number | null;
  renderTier: number;
  workingSetMb: number;
  managedMb: number;
  threads: number;
  processUptimeSeconds: number;
  nodeCount: number;
  linkCount: number;
  sourceCount: number;
  sourcesRunning: number;
  worstBacklogMs: number;
  sourceFillRateMsPerSec: number;
  outputRingFillPercent: number;
  underrunsPerMinute: number;
  skippedFramesPerMinute: number;
  latencyMeanMs: number;
  latencyStdDevMs: number;
  estimatedDriftPpm: number;
  skippedFrames: number;
  overflowedFrames: number;
  outputCount: number;
  outputsRunning: number;
  worstLatencyMs: number;
  inputLatencyMs: number;
  roundTripLatencyMs: number;
  engineBlockMs: number;
  captureBufferMs: number;
  outputTargetMs: number;
  outputDirect: boolean;
  outputBufferedMs: number;
  endpointLatencyMs: number;
  engineQueueMs: number;
  elasticCushionMs: number;
  elasticGrowths: number;
  graphRenderMs: number;
  adaptiveTargetMs: number;
  directTrimEvents: number;
  directTrimmedFrames: number;
  outputMode: string;
  asioBufferFrames: number;
  asioBufferMs: number;
  chainLatencyMs: number;
  shortReadFrames: number;
  outputUnderruns: number;
  endpointStarvedFrames: number;
  endpointStarvedReads: number;
  endpointDroppedFrames: number;
  tapDroppedFrames: number;
  nativeSkippedFrames: number;
  renderAllocatedBytes: number;
  captureAllocatedBytes: number;
  lowLatency: boolean;
  telemetryMs: number;
  audioFormat: string;
  gpuAvailable?: boolean;
  gpuDeviceName?: string;
  gpuStatusError?: string;
  gpuFallbackReason?: string;
}

export interface TelemetrySnapshot {
  meters: Record<string, NodeTelemetry>;
  running: boolean;
  clipping: boolean;
  masterGain: number;
  masterMuted: boolean;
  micMuted: boolean;
  diagnostics?: DiagnosticInfo | null;
}

export interface TranscriberModelInfo {
  id: string;
  language: string;
  name: string;
  tier: string;
  sizeMb: number;
  vramMb?: number;
  installed: boolean;
  installedSize?: string;
  note?: string;
}

export interface TranscriberDownload {
  id: string;
  phase: string;
  percent: number;
  message: string;
}

export interface TranslatorModelInfo {
  id: string;
  name: string;
  tier: string;
  sizeMb: number;
  vramMb?: number;
  installed: boolean;
  installedSize?: string;
  license?: string;
  note?: string;
}

export interface OpusModelInfo {
  id: string;
  name: string;
  source: string;
  target: string;
  sizeMb: number;
  installed: boolean;
  installedSize?: string;
  license?: string;
  note?: string;
}

export interface TtsModelInfo {
  id: string;
  name: string;
  languages: string;
  sizeMb: number;
  installed: boolean;
  installedSize?: string;
  license?: string;
  note?: string;
}

export interface TtsDownload {
  id: string;
  phase: string;
  percent: number;
  message: string;
}
export interface TranslatorDownload {
  id: string;
  phase: string;
  percent: number;
  message: string;
}

export interface StemModelInfo {
  id: string;
  name: string;
  stemCount: number;
  sizeMb: number;
  installed: boolean;
  installedSize?: string;
  license?: string;
  note?: string;
}

export interface StemDownload {
  id: string;
  phase: string;
  percent: number;
  message: string;
}

export interface MidiTransportActionInfo {
  action: string;
  binding: string;
  learning: boolean;
}

export interface SettingsModel {
  autoLoadSession: boolean;
  followPlayingApps: boolean;
  restoreAppRoutes: boolean;
  timelineBounceOutputId: string;
  timelineBounceTailSeconds: number;
  followOutputId: string;
  uiLanguage: string;
  theme: ThemeId;
  uiScale: number;
  motionMode: 'system' | 'reduced' | 'full';
  startRoutingOnLaunch: boolean;
  fileAutoplay: boolean;
  highlightMutedNodes: boolean;
  signalGlow: boolean;
  snapToGrid: boolean;
  highlightCableOnHover: boolean;
  cableAnimation: boolean;
  cablePhysics: boolean;
  canvasShadows: boolean;
  cableGlow: boolean;
  connectorAnimation: boolean;
  minimapMode: number;
  startWithWindows: boolean;
  showWelcomeScreen: boolean;
  minimizeToTray: boolean;
  startMinimized: boolean;
  minimizeToTrayOnMinimize: boolean;
  showDiagnostics: boolean;
  controlApiEnabled: boolean;
  controlApiPort: number;
  controlApiUrl?: string;
  controlApiToken?: string;
  updateAutoCheck: boolean;
  updateCheckIntervalDays: number;
  clipGuard?: boolean;
  lowLatencyWasapi?: boolean;
  rawWasapiOutput?: boolean;
  exclusiveOutput?: boolean;
  outputDither?: boolean;
  graphSampleRate?: string;
  preferNativePassthrough?: boolean;
  audioAutoMode?: boolean;
  lowLatencyMode?: boolean;
  directMasterOutput?: boolean;
  audioBlockSizeMs?: number;
  outputBufferMode?: string;
  outputBufferManualMs?: number;
  captureBufferMode?: string;
  captureBufferMs?: number;
  exclusiveSafetyMarginMs?: number;
  crossfadeMs?: number;
  engineCushionMode?: string;
  engineCushionManualMs?: number;
  elasticRing?: boolean;
  useGpu: boolean;
  isolateVst3: boolean;
  midiEnabled?: boolean;
  midiInputDevice?: string;
  midiOpen?: boolean;
  midiError?: string;
  midiInputs?: Array<{ name: string }>;
  midiTransportInputDevice?: string;
  midiTransportOpen?: boolean;
  midiTransportError?: string;
  midiOutputDevice?: string;
  midiOutputOpen?: boolean;
  midiOutputError?: string;
  midiOutputs?: Array<{ name: string }>;
  midiTransportActions?: MidiTransportActionInfo[];
  gpuAvailable?: boolean;
  gpuDeviceName?: string;
  gpuStatusError?: string;
  gpuFallbackReason?: string;
  transcriberModel: string;
  transcriberModels: TranscriberModelInfo[];
  transcriberDownload?: TranscriberDownload | null;
  translatorModel: string;
  translatorTarget: string;
  translationGlossary: string;
  translationMemoryEnabled: boolean;
  translatorModels: TranslatorModelInfo[];
  translationProvider: string;
  ttsModel: string;
  ttsSpeed?: number;
  ttsModels: TtsModelInfo[];
  ttsDownload?: TtsDownload | null;
  stemModel: string;
  stemModels: StemModelInfo[];
  stemDownload?: StemDownload | null;
  stemOutputDirectory?: string;
  stemOutputFolder?: string;
  stemSampleRate?: number;
  stemOutputFormat?: string;
  stemKaraoke?: boolean;
  streamingAsrEnabled?: boolean;
  speechLatencyMode?: string;
  voskInstalled?: boolean;
  voskSize?: string;
  voskDownload?: TtsDownload | null;
  deepFilterNetInstalled?: boolean;
  deepFilterNetSize?: string;
  deepFilterNetDownload?: TtsDownload | null;
  installedTtsModelsSize?: string;
  installedTtsModelsCount?: number;
  opusModels: OpusModelInfo[];
  translatorDownload?: TranslatorDownload | null;
  installedOpusModelsSize?: string;
  installedOpusModelsCount?: number;
  installedTranslatorModelsSize?: string;
  installedTranslatorModelsCount?: number;
  installedModelsSize?: string;
  installedModelsCount?: number;
  appVersion?: string;
  dotNetVersion?: string;
  webView2Version?: string;
  renderTier?: number;
  dataFolder?: string;
  modelsFolder?: string;
  userFolder?: string;
  storageRestartRequired?: boolean;
  storageWarning?: string;
}

export interface StatusMessage {
  text: string;
  isError: boolean;
  actionLabel?: string;
  action?: string;
}

export interface HistorySnapshot {
  canUndo: boolean;
  canRedo: boolean;
  undoLabel: string;
  redoLabel: string;
}

export interface ChainEditorRequest {
  name: string;
  previousName?: string;
  nodeId?: string;
  elements: ChainElement[];
}

export interface ChatMessageModel {
  id: string;
  sender: string;
  text: string;
  sentAt: string;
  mine: boolean;
}

export interface ChatStateModel {
  active: boolean;
  hosting: boolean;
  connected: boolean;
  mode: 'host' | 'join' | '';
  ownerNodeId: string;
  localName: string;
  peerName: string;
  peerAddress: string;
  passcode: string;
  hostAddress: string;
  port: number;
  error?: string | null;
  messages: ChatMessageModel[];
}
