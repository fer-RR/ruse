type RecordValue = Record<string, unknown>;

const MAX_ITEMS = 20000;

function isRecord(value: unknown): value is RecordValue {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isString(value: unknown): value is string {
  return typeof value === 'string';
}

function isFiniteNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isFinite(value);
}

function isArrayOf<T>(value: unknown, check: (item: unknown) => boolean): value is T[] {
  return Array.isArray(value) && value.length <= MAX_ITEMS && value.every(check);
}

function isCatalogItem(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.id) &&
    isString(value.kind) &&
    isString(value.name) &&
    isString(value.subtitle) &&
    isString(value.details);
}

export function isCatalogSnapshot(value: unknown): boolean {
  if (!isRecord(value)) return false;
  return ['apps', 'outputs', 'inputs', 'virtuals', 'effects', 'chains', 'vst3Plugins', 'frameTemplates', 'samples']
    .every(key => isArrayOf(value[key], isCatalogItem)) &&
    isString(value.defaultOutputId) &&
    isString(value.defaultOutputName);
}

function isGraphNode(value: unknown): boolean {
  if (!isRecord(value)) return false;
  return isString(value.id) &&
    isString(value.kind) &&
    isString(value.title) &&
    isFiniteNumber(value.x) &&
    isFiniteNumber(value.y) &&
    Array.isArray(value.parameters);
}

function isGraphWarning(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.message) &&
    isString(value.severity) &&
    (value.sourceId === undefined || isString(value.sourceId)) &&
    (value.outputId === undefined || isString(value.outputId)) &&
    (value.deviceName === undefined || isString(value.deviceName));
}

function isFrame(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.id) &&
    isString(value.name) &&
    isFiniteNumber(value.x) &&
    isFiniteNumber(value.y) &&
    isFiniteNumber(value.width) &&
    isFiniteNumber(value.height);
}

function isMarker(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.id) &&
    isString(value.name) &&
    isFiniteNumber(value.startSample) &&
    isFiniteNumber(value.endSample);
}

function isGraphLink(value: unknown): boolean {
  if (!isRecord(value)) return false;
  return isString(value.id) &&
    isString(value.from) &&
    isString(value.to) &&
    isString(value.kind) &&
    isFiniteNumber(value.gain);
}

export function isGraphSnapshot(value: unknown): boolean {
  if (!isRecord(value)) return false;
  return isArrayOf(value.nodes, isGraphNode) &&
    isArrayOf(value.links, isGraphLink) &&
    (value.warnings == null || isArrayOf(value.warnings, isGraphWarning)) &&
    (value.frames == null || isArrayOf(value.frames, isFrame)) &&
    typeof value.running === 'boolean';
}

function isTimelineClip(value: unknown): boolean {
  if (!isRecord(value)) return false;
  return isString(value.id) &&
    isString(value.name) &&
    isFiniteNumber(value.startSample) &&
    isFiniteNumber(value.lengthSamples) &&
    isFiniteNumber(value.sourceOffsetSamples) &&
    Array.isArray(value.peaks);
}

function isTimelineTrack(value: unknown): boolean {
  if (!isRecord(value)) return false;
  return isString(value.id) &&
    isString(value.name) &&
    isFiniteNumber(value.gain) &&
    typeof value.muted === 'boolean' &&
    typeof value.solo === 'boolean' &&
    isArrayOf(value.clips, isTimelineClip) &&
    Array.isArray(value.automation);
}

export function isTimelineState(value: unknown): boolean {
  if (!isRecord(value) || !isRecord(value.project)) return false;
  const project = value.project;
  return isFiniteNumber(project.sampleRate) &&
    isFiniteNumber(project.tempo) &&
    isArrayOf(project.tracks, isTimelineTrack) &&
    (project.markers == null || isArrayOf(project.markers, isMarker)) &&
    isFiniteNumber(value.playheadSample) &&
    typeof value.playing === 'boolean' &&
    isFiniteNumber(value.sampleRate);
}

function isMediaFile(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.path) &&
    isString(value.name) &&
    isString(value.folder) &&
    isString(value.extension) &&
    isFiniteNumber(value.sizeBytes) &&
    isString(value.modifiedUtc);
}

export function isMediaList(value: unknown): boolean {
  return isRecord(value) &&
    Array.isArray(value.folders) &&
    isArrayOf(value.files, isMediaFile);
}

export function isMediaWaveform(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.path) &&
    Array.isArray(value.peaks) &&
    value.peaks.every(isFiniteNumber);
}

export function isSettingsModel(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.uiLanguage) &&
    isString(value.theme) &&
    Array.isArray(value.transcriberModels) &&
    Array.isArray(value.translatorModels) &&
    Array.isArray(value.ttsModels);
}

export function isTelemetrySnapshot(value: unknown): boolean {
  if (!isRecord(value) || typeof value.running !== 'boolean' || !isRecord(value.meters)) {
    return false;
  }

  for (const meter of Object.values(value.meters)) {
    if (!isRecord(meter)) return false;
    if (meter.level != null && !isFiniteNumber(meter.level)) return false;
    if (meter.spectrum != null && !isArrayOf(meter.spectrum, isFiniteNumber)) return false;
    if (meter.waveform != null && !isArrayOf(meter.waveform, isFiniteNumber)) return false;
    if (meter.spectrogram != null &&
        (!isString(meter.spectrogram) || meter.spectrogram.length > 16_000_000)) {
      return false;
    }
  }

  return true;
}

function isChatMessage(value: unknown): boolean {
  return isRecord(value) &&
    isString(value.id) &&
    isString(value.sender) &&
    isString(value.text) &&
    isString(value.sentAt) &&
    typeof value.mine === 'boolean';
}

export function isChatState(value: unknown): boolean {
  return isRecord(value) &&
    typeof value.active === 'boolean' &&
    typeof value.hosting === 'boolean' &&
    typeof value.connected === 'boolean' &&
    isString(value.mode) &&
    isString(value.ownerNodeId) &&
    isString(value.localName) &&
    isString(value.peerName) &&
    isString(value.peerAddress) &&
    isString(value.passcode) &&
    isString(value.hostAddress) &&
    isFiniteNumber(value.port) &&
    (value.error === undefined || value.error === null || isString(value.error)) &&
    isArrayOf(value.messages, isChatMessage);
}
