import type { CatalogSnapshot, GraphSnapshot, SettingsModel, TelemetrySnapshot } from './types';
import { bytesToBase64 } from './spectrogramCodec';

export const demoCatalog: CatalogSnapshot = {
  apps: [
    { id: 'demo-discord', kind: 'app', name: 'Discord', subtitle: 'Application', details: 'Discord voice and chat', processId: 1234, processName: 'Discord' },
    { id: 'demo-game', kind: 'app', name: 'Game (Counter-Strike)', subtitle: 'Application', details: 'Game audio session', processId: 5678, processName: 'cs2' },
    { id: 'demo-spotify', kind: 'app', name: 'Spotify', subtitle: 'Application', details: 'Music playback', processId: 9012, processName: 'Spotify' },
  ],
  outputs: [
    { id: 'demo-headphones', kind: 'output', name: 'Headphones', subtitle: 'WASAPI output', details: 'Primary listening device' },
    { id: 'demo-speakers', kind: 'output', name: 'Studio speakers', subtitle: 'WASAPI output', details: 'Nearfield monitors' },
  ],
  inputs: [
    { id: 'demo-mic', kind: 'input', name: 'Microphone', subtitle: 'Input device', details: 'Studio microphone' },
  ],
  virtuals: [
    { id: 'demo-virtual', kind: 'virtual', name: 'Voicemeeter Input', subtitle: 'Virtual output', details: 'Feed Discord or OBS', micHint: 'Voicemeeter Out B1' },
  ],
  effects: [
    { id: 'gain', kind: 'effect', name: 'Gain', subtitle: 'Level', details: 'Adjust signal level' },
    { id: 'high-pass', kind: 'effect', name: 'High-pass', subtitle: 'Filter', details: 'Remove low-frequency rumble' },
    { id: 'compressor', kind: 'effect', name: 'Compressor', subtitle: 'Dynamics', details: 'Control vocal dynamics' },
    { id: 'eq-bell', kind: 'effect', name: 'EQ bell', subtitle: 'Equalizer', details: 'Shape a frequency band' },
  ],
  chains: [
    { id: 'demo-chain', kind: 'chain', name: 'Broadcast voice', subtitle: 'High-pass · Compressor', details: 'Saved voice processing chain' },
  ],
  vst3Plugins: [],
  frameTemplates: [],
  samples: [],
  defaultOutputId: 'demo-headphones',
  defaultOutputName: 'Headphones',
  perAppCaptureAvailable: true,
};

export const demoGraph: GraphSnapshot = {
  version: 1,
  running: true,
  warnings: [],
  nodes: [
    { id: 'discord', kind: 'source', flavor: 'app', title: 'Discord', subtitle: 'Application', accent: '#5B8DEF', processId: 1234, processName: 'Discord', x: 40, y: 60, volume: 1, muted: false, parameters: [], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'game', kind: 'source', flavor: 'app', title: 'Game (Counter-Strike)', subtitle: 'Application', accent: '#5B8DEF', processId: 5678, processName: 'cs2', x: 40, y: 330, volume: 0.85, muted: false, parameters: [], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'mic', kind: 'source', flavor: 'mic', title: 'Microphone', subtitle: 'Input device', accent: '#F0DC5A', x: 40, y: 620, volume: 1, muted: false, parameters: [], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'hp', kind: 'modifier', flavor: 'effect', title: 'High-pass', subtitle: 'Filter', accent: '#E5AD51', x: 390, y: 270, volume: 1, muted: false, parameters: [{ processorIndex: 0, parameterIndex: 0, name: 'Cutoff', min: 20, max: 1000, value: 80, unit: 'Hz', logarithmic: true, isToggle: false, isInteger: false, isChoice: false, options: [] }], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'comp', kind: 'modifier', flavor: 'effect', title: 'Compressor', subtitle: 'Dynamics', accent: '#E5AD51', x: 680, y: 510, volume: 1, muted: false, parameters: [
      { processorIndex: 0, parameterIndex: 0, name: 'Threshold', min: -60, max: 0, value: -18, unit: 'dB', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] },
      { processorIndex: 0, parameterIndex: 1, name: 'Ratio', min: 1, max: 20, value: 4, unit: ':1', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] },
    ], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'spectrum', kind: 'modifier', flavor: 'analysis', title: 'Spectrum', subtitle: 'FFT analyser', accent: '#65D6D0', x: 750, y: 30, volume: 1, muted: false, isSpectrum: true, parameters: [{ processorIndex: 0, parameterIndex: 1, name: 'Smoothing', min: 0, max: 95, value: 55, unit: '%', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] }, { processorIndex: 0, parameterIndex: 2, name: 'Floor', min: -100, max: -20, value: -100, unit: 'dB', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] }, { processorIndex: 0, parameterIndex: 3, name: 'Ceiling', min: -40, max: 0, value: -30, unit: 'dB', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] }], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'spectrogram', kind: 'modifier', flavor: 'analysis', title: 'Spectrogram', subtitle: 'FFT history', accent: '#65D6D0', x: 750, y: 250, volume: 1, muted: false, isSpectrogram: true, parameters: [{ processorIndex: 0, parameterIndex: 1, name: 'Contrast', min: 0.5, max: 2.5, value: 1, unit: 'x', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] }, { processorIndex: 0, parameterIndex: 2, name: 'Quality', min: 0, max: 2, value: 0, unit: '', logarithmic: false, isToggle: false, isInteger: true, isChoice: true, options: ['Standard', 'High', 'Ultra'] }, { processorIndex: 0, parameterIndex: 3, name: 'Floor', min: -140, max: -20, value: -100, unit: 'dB', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] }, { processorIndex: 0, parameterIndex: 4, name: 'Ceiling', min: -60, max: 0, value: -30, unit: 'dB', logarithmic: false, isToggle: false, isInteger: false, isChoice: false, options: [] }, { processorIndex: 0, parameterIndex: 5, name: 'Palette', min: 0, max: 1, value: 0, unit: '', logarithmic: false, isToggle: false, isInteger: true, isChoice: true, options: ['Classic', 'Viridis'] }], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'waveform', kind: 'modifier', flavor: 'analysis', title: 'Waveform', subtitle: 'Time domain', accent: '#65D6D0', x: 40, y: 870, volume: 1, muted: false, isWaveform: true, parameters: [{ processorIndex: 0, parameterIndex: 1, name: 'Trigger', min: 0, max: 2, value: 0, unit: '', logarithmic: false, isToggle: false, isInteger: true, isChoice: true, options: ['Rising', 'Falling', 'Off'] }], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'headphones', kind: 'output', flavor: 'output', title: 'Headphones', subtitle: 'Output device', accent: '#43E39A', x: 940, y: 80, volume: 1, muted: false, parameters: [], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'virtual', kind: 'output', flavor: 'virtual', title: 'Voicemeeter Input', subtitle: 'Virtual output', accent: '#D9A8FF', x: 970, y: 580, volume: 1, muted: false, micHint: 'Voicemeeter Out B1', parameters: [], isRecorder: false, recordingPath: '', recordingFormat: 'Wav24' },
    { id: 'recorder', kind: 'output', flavor: 'recorder', title: 'Session recorder', subtitle: 'File output', accent: '#FF8B72', x: 970, y: 870, volume: 1, muted: false, parameters: [], isRecorder: true, recordingPath: 'C:\\Recordings\\ruse-session.wav', recordingFormat: 'Wav24' },
  ],
  links: [
    { id: 'discord-headphones', from: 'discord', to: 'headphones', kind: 'direct', gain: 1 },
    { id: 'game-headphones', from: 'game', to: 'headphones', kind: 'direct', gain: 0.85 },
    { id: 'mic-hp', from: 'mic', to: 'hp', kind: 'source-modifier', gain: 1 },
    { id: 'hp-comp', from: 'hp', to: 'comp', kind: 'modifier-modifier', gain: 1 },
    { id: 'comp-virtual', from: 'comp', to: 'virtual', kind: 'modifier-output', gain: 1 },
    { id: 'comp-recorder', from: 'comp', to: 'recorder', kind: 'modifier-output', gain: 1 },
    { id: 'discord-virtual', from: 'discord', to: 'virtual', kind: 'direct', gain: 1 },
  ],
};

export const demoSettings: SettingsModel = {
  autoLoadSession: true,
  followPlayingApps: false,
  restoreAppRoutes: false,
  timelineBounceOutputId: '',
  timelineBounceTailSeconds: 2,
  followOutputId: '',
  uiLanguage: 'en',
  theme: 'dark',
  uiScale: 1,
  motionMode: 'system',
  startRoutingOnLaunch: false,
  highlightMutedNodes: true,
  signalGlow: true,
  snapToGrid: true,
  highlightCableOnHover: true,
  cableAnimation: true,
  cablePhysics: false,
  canvasShadows: true,
  cableGlow: true,
  connectorAnimation: true,
  minimapMode: 2,
  startWithWindows: false,
  showWelcomeScreen: true,
  minimizeToTray: true,
  startMinimized: false,
  minimizeToTrayOnMinimize: false,
  showDiagnostics: false,
  controlApiEnabled: false,
  controlApiPort: 47100,
  controlApiUrl: '',
  controlApiToken: '',
  updateAutoCheck: false,
  updateCheckIntervalDays: 1,
  aggressiveOutputCushion: false,
  useGpu: false,
  isolateVst3: true,
  transcriberModel: '',
  transcriberModels: [],
  translatorModel: '',
  translatorTarget: 'en',
  translationGlossary: '',
  translationMemoryEnabled: true,
  translationProvider: 'qwen',
  ttsModel: '',
  ttsSpeed: 1,
  ttsModels: [],
  stemModel: 'htdemucs',
  stemModels: [],
  stemDownload: null,
  stemOutputDirectory: '',
  stemOutputFolder: '',
  stemSampleRate: 48000,
  stemOutputFormat: 'wav',
  stemKaraoke: false,
  streamingAsrEnabled: false,
  speechLatencyMode: 'balanced',
  voskInstalled: false,
  voskSize: "",
  voskDownload: null,
  deepFilterNetInstalled: false,
  deepFilterNetSize: "",
  deepFilterNetDownload: null,
  translatorModels: [],
  opusModels: [],
  installedModelsSize: '0 MB',
  installedModelsCount: 0,
  installedTranslatorModelsSize: '0 MB',
  installedTranslatorModelsCount: 0,
  installedOpusModelsSize: '0 MB',
  installedOpusModelsCount: 0,
  appVersion: 'preview',
  dotNetVersion: 'preview',
  webView2Version: 'preview',
  renderTier: 0,
  dataFolder: '',
  modelsFolder: '',
};

export function createDemoTelemetry(time: number): TelemetrySnapshot {
  const meters: TelemetrySnapshot['meters'] = {};
  for (const node of demoGraph.nodes) {
    const phase = time / 700 + node.id.length;
    const spectrum = node.isSpectrum
      ? Array.from({ length: 256 }, (_, index) => {
          const peak = 40 * Math.exp(-Math.pow((index - 144) / 26, 2));
          const harmonics = 9 * Math.exp(-Math.pow((index - 88) / 20, 2)) +
                            6 * Math.exp(-Math.pow((index - 192) / 24, 2));
          return -80 + peak + harmonics + Math.abs(Math.sin(phase + index * 0.31)) * 4;
        })
      : undefined;
    const spectrogram = node.isSpectrogram
      ? bytesToBase64(Uint8Array.from({ length: 256 * 256 }, (_, index) => {
          const column = Math.floor(index / 256);
          const band = index % 256;
          const peak = 210 * Math.exp(-Math.pow((band - 144) / 26, 2));
          const pulse = 28 * Math.abs(Math.sin(phase * 0.8 + column * 0.2));
          return Math.max(0, Math.min(255, Math.round(peak + pulse - 26)));
        }))
      : undefined;
    const waveform = node.isWaveform
      ? Array.from({ length: 256 }, (_, index) => {
          const position = index / 256;
          return 0.32 * Math.sin(position * Math.PI * 12 + phase) +
                 0.12 * Math.sin(position * Math.PI * 34);
        })
      : undefined;
    meters[node.id] = {
      level: node.kind === 'modifier' && !node.isSpectrum && !node.isSpectrogram && !node.isWaveform
        ? 0
        : 0.25 + Math.abs(Math.sin(phase)) * 0.45,
      clipping: false,
      recordingStatus: node.isRecorder ? 'REC' : undefined,
      recordingSeconds: node.isRecorder ? Math.floor(time / 1000) : undefined,
      ...(spectrum ? { spectrum, spectrumPeakHz: 1000 } : {}),
      ...(waveform ? { waveform, waveformPeak: 0.44 } : {}),
      ...(spectrogram ? {
        spectrogram,
        spectrogramBands: 256,
        spectrogramColumns: 256,
        spectrogramNewColumns: 256,
        spectrogramTotalColumns: Math.floor(time / 100) + 1,
        spectrogramFull: true,
        spectrogramPeakHz: 1000,
        spectrogramWindowSeconds: 4.1,
      } : {}),
    };
  }

  return {
    meters,
    running: true,
    clipping: false,
    masterGain: 1,
    masterMuted: false,
    micMuted: false,
  };
}
