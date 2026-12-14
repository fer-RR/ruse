import { memo, useCallback, useEffect, useRef, useState } from 'react';
import type { CSSProperties } from 'react';
import { Handle, Position, useUpdateNodeInternals } from '@xyflow/react';
import type { NodeProps } from '@xyflow/react';
import {
  AppWindow, AudioLines, ChevronDown, ChevronUp, Circle, Combine, FileAudio, FileText, FolderOpen, GripVertical, Languages, Layers3, Mic, MonitorSpeaker, Music,
  Play, Power, Puzzle, Radio, Save, Settings, SkipForward, SlidersHorizontal, Square, Timer, Volume2, X,
} from './icons';
import { send } from '../bridge';
import type { RuseFlowNode } from '../flow';
import { useI18n } from '../i18n';
import { withShortcut } from '../shortcuts';
import { TRANSLATION_TARGETS, translationTarget } from '../languages';
import { useNodeActive, useNodeTelemetry } from '../telemetry';
import type { NodeTelemetry } from '../types';
import DiagnosticsNode from './DiagnosticsNode';
import IrControls from './IrControls';
import NoiseProfileControls from './NoiseProfileControls';
import NumberField from './NumberField';
import LoudnessView from './LoudnessView';
import ParameterControl from './ParameterControl';
import ParametricEqView from './ParametricEqView';
import ToneControls from './ToneControls';
import MetronomeControls from './MetronomeControls';
import SynthControls from './SynthControls';
import TranscriptionView from './TranscriptionView';
import TranslationView from './TranslationView';
import SpectrumView from './SpectrumView';
import SpectrogramView from './SpectrogramView';
import WaveformView from './WaveformView';
import GraphicEqualizerView from './GraphicEqualizerView';
import HearingProfileView from './HearingProfileView';
import MixerControls from './MixerControls';
import { formatTime } from './nodeFormat';
import {
  FilePlayerControls, NetworkInputControls, NetworkLinkControls,
  NetworkOutputControls, SourceChannelControls, TextNoteControls, VolumeControl,
} from './NodeSourceControls';

const RECORD_FORMATS = [
  ['Wav24', 'WAV \u00B7 24-bit'],
  ['Wav16', 'WAV \u00B7 16-bit'],
  ['Wav32Float', 'WAV \u00B7 32-bit float'],
  ['Mp3', 'MP3 \u00B7 192 kbps'],
  ['Flac', 'FLAC \u00B7 lossless'],
  ['Aac', 'M4A \u00B7 AAC 192 kbps'],
  ['Wma', 'WMA \u00B7 192 kbps'],
] as const;
const RECORD_RATES = [44100, 48000, 96000] as const;

function FlavorIcon({ flavor }: { flavor: string }) {
  const props = { size: 14, strokeWidth: 1.8, 'aria-hidden': true } as const;
  switch (flavor) {
    case 'app': return <AppWindow {...props} />;
    case 'mic': return <Mic {...props} />;
    case 'system': return <AudioLines {...props} />;
    case 'output': return <MonitorSpeaker {...props} />;
    case 'virtual': return <Radio {...props} />;
    case 'file': return <FileAudio {...props} />;
    case 'metronome': return <Timer {...props} />;
    case 'tone': return <AudioLines {...props} />;
    case 'synth': return <SlidersHorizontal {...props} />;
    case 'tts': return <AudioLines {...props} />;
    case 'network': return <Radio {...props} />;
    case 'timeline': return <Play {...props} />;
    case 'recorder': return <FileAudio {...props} />;
    case 'translator': return <Languages {...props} />;
    case 'vst3': return <Puzzle {...props} />;
    case 'analysis': return <AudioLines {...props} />;
    case 'mixer': return <Combine {...props} />;
    case 'note': return <FileText {...props} />;
    default: return <SlidersHorizontal {...props} />;
  }
}


function NoteDetectorView({ nodeId }: { nodeId: string }) {
  const { t } = useI18n();
  const telemetry = useNodeTelemetry(nodeId);
  const active = telemetry?.noteActive === true && telemetry.noteName;
  const cents = telemetry?.noteCents ?? 0;
  return (
    <div className={`note-detector-view ${active ? 'active' : ''}`}>
      <strong>{active ? telemetry?.noteName : '--'}</strong>
      <span>{active ? `${cents >= 0 ? '+' : ''}${cents.toFixed(1)} cents` : t('No stable note')}</span>
      <span>{active ? `${(telemetry?.noteHz ?? 0).toFixed(1)} Hz` : ''}</span>
      <small>{active ? t('{percent}% confidence', { percent: Math.round((telemetry?.noteConfidence ?? 0) * 100) }) : '\u00A0'}</small>
    </div>
  );
}
function DeepFilterNetControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  if (node.deepFilterNetInstalled) return null;
  return (
    <div className="deepfilter-missing">
      <span>{t('DeepFilterNet model is not installed.')}</span>
      <button
        className="small-button"
        onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'speech' } }))}
      >
        {t('Open Settings')}
      </button>
    </div>
  );
}
function TtsControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const [text, setText] = useState(node.ttsText ?? '');
  const textRef = useRef<HTMLTextAreaElement>(null);
  useEffect(() => setText(node.ttsText ?? ''), [node.ttsText]);
  const installed = node.ttsModelInstalled === true;
  const sources = node.ttsSources ?? [];
  const voices = node.ttsVoices ?? [];
  const supportedLanguages = node.ttsLanguages?.length ? new Set(node.ttsLanguages) : null;
  const languageOptions = [
    ['en', 'English'], ['pt', 'Português (Brasil)'], ['es', 'Español'], ['fr', 'Français'],
    ['de', 'Deutsch'], ['it', 'Italiano'], ['ja', '日本語'], ['ko', '한국어'], ['zh', '简体中文'],
  ] as const;
  const playing = node.ttsStatus === 'Generating' || node.ttsStatus === 'Speaking';
  const commitText = () => {
    if (text !== (node.ttsText ?? '')) {
      send('tts-text', { id: node.id, text });
    }
  };

  useEffect(() => {
    const area = textRef.current;
    if (!area || !playing || document.activeElement === area) return;
    const progress = Math.max(0, Math.min(node.ttsSpokenLength ?? 0, text.length));
    const ratio = progress > 0 && text.length > 0 ? progress / text.length : 1;
    area.scrollTop = Math.max(0, ratio * area.scrollHeight - area.clientHeight * 0.6);
  }, [playing, node.ttsSpokenLength, text.length]);

  return (
    <div className="tts-controls nodrag">
      {!installed && (
        <div className="tts-model-empty">
          <span>{t('No TTS model installed.')}</span>
          <button
            className="small-button"
            onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'speech' } }))}
          >
            {t('Open Settings')}
          </button>
        </div>
      )}
      <textarea
        ref={textRef}
        className="tts-text nowheel"
        value={text}
        placeholder={t('Type text to speak')}
        onChange={event => setText(event.target.value)}
        onBlur={commitText}
      />
      <div className="tts-actions">
        <button className="small-button" onClick={() => send('tts-open-text', { id: node.id })}>{t('Open text file')}</button>
        <button
          className="small-button"
          disabled={!installed || !text.trim()}
          onClick={() => {
            commitText();
            send('tts-jump-latest', { id: node.id });
          }}
        >
          <SkipForward size={11} /> {t('Jump to latest')}
        </button>
        <button
          className={`small-button ${playing ? 'active' : ''}`}
          disabled={!installed || !text.trim() || playing}
          onClick={() => {
            commitText();
            send('tts-speak', { id: node.id });
          }}
        >
          <Volume2 size={11} /> {playing ? t('Playing') : t('Speak')}
        </button>
        <button
          className="small-button"
          disabled={!playing}
          onClick={() => send('tts-stop', { id: node.id })}
        >
          <Square size={11} /> {t('Stop')}
        </button>
      </div>
      <label className="tts-row">
        <span>{t('Read from')}</span>
        <select
          value={node.ttsSourceNodeId ?? ''}
          onChange={event => send('tts-source', { id: node.id, source: event.target.value })}
        >
          <option value="">{t('Manual text')}</option>
          {sources.map(source => (
            <option key={source.id} value={source.id}>{source.title}</option>
          ))}
        </select>
      </label>
      {voices.length > 0 && !(node.ttsCanClone && node.ttsReferencePath) && (
        <label className="tts-row">
          <span>{t('Voice')}</span>
          <select value={node.ttsVoice ?? 0} onChange={event => send('tts-voice', { id: node.id, value: Number(event.target.value) })}>
            {voices.map((voice, index) => <option key={voice} value={index}>{voice}</option>)}
          </select>
        </label>
      )}
      {node.ttsCanClone && (
        <div className="tts-row">
          <span>{t('Reference voice')}</span>
          <span className="tts-reference-name" title={node.ttsReferenceName ?? ''}>
            {node.ttsReferenceName || (node.ttsReferencePath ? '—' : t('Default'))}
          </span>
          <button className="small-button" onClick={() => send('tts-reference', { id: node.id })}>{t('Choose WAV')}</button>
          {node.ttsReferencePath && (
            <button className="small-button" onClick={() => send('tts-reference-clear', { id: node.id })}>{t('Clear')}</button>
          )}
        </div>
      )}
      <label className="tts-row">
        <span>{t('Language')}</span>
        <select
          value={node.ttsLanguage ?? 'auto'}
          onChange={event => send('tts-language', { id: node.id, language: event.target.value })}
        >
          <option value="auto">Auto</option>
          {languageOptions
            .filter(([code]) => !supportedLanguages || supportedLanguages.has(code))
            .map(([code, label]) => <option key={code} value={code}>{label}</option>)}
        </select>
      </label>
      <label className="tts-row">
        <span>{t('Speed')}</span>
        <input
          type="range"
          min={0.5}
          max={2}
          step={0.05}
          value={node.ttsSpeed ?? 1}
          onChange={event => send('tts-speed', { id: node.id, value: Number(event.target.value) })}
        />
        <span>{(node.ttsSpeed ?? 1).toFixed(2)}x</span>
      </label>
      {node.ttsStatus && <div className="tts-status">{t(node.ttsStatus)}</div>}
    </div>
  );
}
function Vst3ControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const status = node.vst3Status ?? 'Loading plugin';
  const tone = status === 'Error' ? 'error' : status === 'Ready' ? 'ready' : 'loading';
  return (
    <div className="vst3-controls nodrag">
      <div className={`vst3-status ${tone}`}>
        <span className="status-dot" />
        <span>{t(status)}</span>
        {node.vst3LatencyMs ? <span className="vst3-latency">{node.vst3LatencyMs} ms</span> : null}
      </div>
      {(node.vst3Vendor || node.vst3Version) && (
        <div className="vst3-meta">
          {node.vst3Vendor}{node.vst3Version ? ` · ${node.vst3Version}` : ''}
        </div>
      )}
      <div className="vst3-actions">
        <button
          className="small-button"
          disabled={!node.vst3HasEditor || status !== 'Ready'}
          onClick={() => send('vst3-editor', { id: node.id, open: !node.vst3EditorOpen })}
        >
          {node.vst3EditorOpen ? t('Close editor') : t('Open editor')}
        </button>
        <button
          className={`small-button midi-toggle ${node.vst3MidiEnabled ? 'on' : 'off'}`}
          disabled={status !== 'Ready'}
          title={t('MIDI input')}
          aria-label={t('MIDI input')}
          aria-pressed={node.vst3MidiEnabled === true}
          onClick={() => send('vst3-midi', { id: node.id, enabled: !node.vst3MidiEnabled })}
        >
          <span className="midi-toggle-dot" />
          <span>MIDI {node.vst3MidiEnabled ? t('On') : t('Off')}</span>
        </button>
        {!node.isVst3Instrument && (
          <button
            className="small-button"
            disabled={status !== 'Ready'}
            title={t('Use as instrument')}
            onClick={() => send('vst3-use-as-instrument', { id: node.id })}
          >
            <Music size={12} /> {t('Use as instrument')}
          </button>
        )}
        <button
          className="icon-button compact"
          disabled={status !== 'Ready'}
          title={t('Save preset')}
          aria-label={t('Save preset')}
          onClick={() => send('vst3-preset-save', { id: node.id })}
        >
          <Save size={12} />
        </button>
        <button
          className="icon-button compact"
          disabled={status !== 'Ready'}
          title={t('Load preset')}
          aria-label={t('Load preset')}
          onClick={() => send('vst3-preset-load', { id: node.id })}
        >
          <FolderOpen size={12} />
        </button>
        {node.isVst3Instrument && (
          <button
            className={`icon-button compact take-button ${node.vst3TakeRecording ? 'active' : ''}`}
            disabled={!node.vst3TakeRecording && status !== 'Ready'}
            title={node.vst3TakeRecording ? t('Stop take') : t('Record take')}
            aria-label={node.vst3TakeRecording ? t('Stop take') : t('Record take')}
            aria-pressed={node.vst3TakeRecording === true}
            onClick={() => send('vst3-record-take', { id: node.id })}
          >
            {node.vst3TakeRecording ? <Square size={12} /> : <Circle size={12} />}
          </button>
        )}
        {node.isVst3Instrument && (
          <button
            className={`icon-button compact midi-record-button ${node.vst3MidiRecording ? 'active' : ''}`}
            disabled={!node.vst3MidiRecording && status !== 'Ready'}
            title={node.vst3MidiRecording ? t('Stop MIDI') : t('Record MIDI')}
            aria-label={node.vst3MidiRecording ? t('Stop MIDI') : t('Record MIDI')}
            aria-pressed={node.vst3MidiRecording === true}
            onClick={() => send('vst3-record-midi', { id: node.id })}
          >
            {node.vst3MidiRecording ? <Square size={12} /> : <Music size={12} />}
          </button>
        )}
        <button className="icon-button compact" title={`${t('Help')}: ${t('VST3 plugins')}`} aria-label={`${t('Help')}: ${t('VST3 plugins')}`} onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-explainer', { detail: 'vst3' }))}>?</button>
      </div>
      {node.vst3MidiEnabled && (
        <div className="vst3-midi-options">
          <label>
            <span>{t('Channel')}</span>
            <select
              value={node.vst3MidiChannel ?? -1}
              onChange={event => send('vst3-midi-channel', { id: node.id, channel: Number(event.target.value) })}
            >
              <option value={-1}>{t('All')}</option>
              {Array.from({ length: 16 }, (_, index) => (
                <option key={index} value={index}>{index + 1}</option>
              ))}
            </select>
          </label>
          <label>
            <input
              type="checkbox"
              checked={node.vst3TransportEnabled !== false}
              onChange={event => send('vst3-transport', { id: node.id, enabled: event.target.checked })}
            />
            <span>{t('Follow transport')}</span>
          </label>
        </div>
      )}
      {node.vst3Error && <div className="node-error">{node.vst3Error}</div>}
    </div>
  );
}

function TranslatorControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t, language } = useI18n();
  const target = translationTarget(node.translatorTarget);
  const opus = node.translatorProvider === 'opus';
  const installed = node.translatorModels?.filter(model => model.installed) ?? [];
  const selected = installed.some(model => model.id === node.translatorModel)
    ? node.translatorModel
    : installed[0]?.id ?? '';
  return (
    <div className="translator-controls nodrag">
      <label className="translator-field">
        <span>{t('Text source')}</span>
        <select
          value={node.translatorTextSourceId ?? ''}
          onChange={event => send('translator-text-source', { id: node.id, source: event.target.value })}
        >
          <option value="">{t('Audio input')}</option>
          {(node.translatorTextSources ?? []).map(source => (
            <option key={source.id} value={source.id}>{source.title}</option>
          ))}
        </select>
      </label>
      <label className="translator-field">
        <span>{t('Translate to')}</span>
        <select
          value={target.code}
          onChange={event => send('translator-target', { id: node.id, target: event.target.value })}
        >
          <option value={language}>{t('Auto (my language)')}</option>
          {TRANSLATION_TARGETS.map(entry => <option key={entry.code} value={entry.code}>{entry.label}</option>)}
        </select>
      </label>
      {target.needsModel && !opus && (installed.length > 0
        ? <label className="translator-field">
            <span>{t('Translation model')}</span>
            <select
              value={selected}
              onChange={event => send('translator-model', { id: node.id, model: event.target.value })}
            >
              {installed.map(model => <option key={model.id} value={model.id}>{model.name}</option>)}
            </select>
          </label>
        : <div className="translator-missing">
            <span>{t('No translation models installed.')}</span>
            <button className="small-button" onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'speech' } }))}>
              {t('Open Settings')}
            </button>
          </div>)}
      <div className="translator-hint">
        <span>{opus
          ? t('OPUS-MT uses one local ONNX model per language pair. No audio leaves your PC.')
          : target.needsModel
            ? t('Whisper listens, then the local model translates. No audio leaves your PC.')
            : t('Whisper translates speech directly into English.')}</span>
        <button className="icon-button compact" title={t('Manage translation models')} aria-label={t('Manage translation models')} onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'speech' } }))}><Settings size={13} /></button>
      </div>
    </div>
  );
}

function RecorderControls({ node, telemetry }: { node: RuseFlowNode['data']; telemetry?: NodeTelemetry }) {
  const { t } = useI18n();
  const mode = node.recorderMode ?? 'Off';
  const autoSave = node.recorderAutoSave === true;
  const saveToSamples = node.recorderSaveToSamples === true;
  const recording = telemetry?.recordingStatus === 'REC';
  const armed = mode === 'Armed' && !recording;
  const fileName = node.recordingPath ? node.recordingPath.split(/[\\/]/).pop() : t('No file selected');
  const silenceMilliseconds = Math.round((node.recorderSilenceStopSeconds ?? 0) * 1000);
  const silenceEnabled = silenceMilliseconds > 0;
  const startThresholdDb = node.recorderStartThresholdDb ?? -40;
  const recordRates: number[] = ['Mp3', 'Aac', 'Wma'].includes(node.recordingFormat)
    ? [44100, 48000]
    : [...RECORD_RATES];
  const recordRate = recordRates.includes(node.recorderSampleRate ?? 48000)
    ? node.recorderSampleRate ?? 48000
    : 48000;
  const [advanced, setAdvanced] = useState(false);
  const lastSilenceRef = useRef(5000);
  const updateNodeInternals = useUpdateNodeInternals();

  useEffect(() => {
    if (silenceMilliseconds > 0) {
      lastSilenceRef.current = silenceMilliseconds;
    }
  }, [silenceMilliseconds]);

  useEffect(() => {
    updateNodeInternals(node.id);
  }, [advanced, node.id, updateNodeInternals]);

  return (
    <div className="recorder-controls nodrag">
      <div className="recorder-mode" role="group" aria-label={t('Recorder mode')}>
        {(['Off', 'Armed', 'On'] as const).map(value => (
          <button
            key={value}
            type="button"
            className={mode === value ? 'active' : ''}
            onClick={() => send('recorder-mode', { id: node.id, mode: value })}
          >{t(value)}</button>
        ))}
      </div>
      <label className="recorder-auto">
        <input
          type="checkbox"
          checked={autoSave}
          disabled={recording}
          onChange={event => send('recorder-autosave', { id: node.id, value: event.target.checked })}
        />
        <span>{t('Auto save (date and time in filename)')}</span>
      </label>
      <label className="recorder-save-location">
        <span>{t('Save auto recordings to')}</span>
        <select
          aria-label={t('Save auto recordings to')}
          value={saveToSamples ? 'samples' : 'recording'}
          disabled={recording}
          onChange={event => send('recorder-save-location', { id: node.id, value: event.target.value === 'samples' })}
        >
          <option value="recording">{t('Ruse Recordings')}</option>
          <option value="samples">{t('Ruse Samples')}</option>
        </select>
      </label>
      <div className="recorder-format">
        <select
          aria-label={t('Recording format')}
          value={node.recordingFormat}
          disabled={recording}
          onChange={event => send('recorder-format', { id: node.id, format: event.target.value })}
        >
          {RECORD_FORMATS.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
        </select>
        <button className="small-button" disabled={recording || autoSave} onClick={() => send('recorder-file', { id: node.id, format: node.recordingFormat })}>
          {node.recordingPath ? t('Change') : t('Choose file')}
        </button>
      </div>
      <label className="recorder-rate">
        <span>{t('Sample rate')}</span>
        <select
          aria-label={t('Sample rate')}
          value={recordRate}
          disabled={recording}
          onChange={event => send('recorder-rate', { id: node.id, value: Number(event.target.value) })}
        >
          {recordRates.map(rate => <option key={rate} value={rate}>{(rate / 1000).toFixed(rate % 1000 === 0 ? 0 : 1)} kHz</option>)}
        </select>
      </label>
      {node.recordingPath ? (
        <button
          type="button"
          className="recorder-path link nodrag"
          title={t('Open destination folder')}
          draggable
          onDragStart={event => {
            if (!node.recordingPath) return;
            event.stopPropagation();
            event.dataTransfer.setData('application/ruse-recording', node.recordingPath);
            event.dataTransfer.effectAllowed = 'copy';
          }}
          onClick={() => send('recorder-open-folder', { id: node.id })}
        >
          {fileName}
        </button>
      ) : (
        <div className="recorder-path" title={node.recordingPath}>
          {autoSave ? (saveToSamples ? t('Auto save to Ruse Samples') : t('Auto save to Ruse Recordings')) : fileName}
        </div>
      )}
      <div className={`recorder-state ${recording ? 'recording' : ''} ${armed ? 'armed' : ''} ${telemetry?.recordingError ? 'error' : ''}`}>
        <span className="status-dot" />
        <span>{telemetry?.recordingStatus ?? mode.toUpperCase()}</span>
        {recording && <span>{formatTime(telemetry?.recordingSeconds ?? 0)}</span>}
      </div>
      {telemetry?.recordingError && <div className="node-error">{telemetry.recordingError}</div>}
      <button
        type="button"
        className="recorder-advanced-toggle"
        aria-expanded={advanced}
        onClick={() => setAdvanced(value => !value)}
      >
        {advanced ? <ChevronUp size={12} /> : <ChevronDown size={12} />}
        <span>{t('Advanced')}</span>
      </button>
      {advanced && (
        <div className="recorder-advanced">
          <div className="recorder-advanced-row">
            <label className="recorder-silence-label">
              <input
                type="checkbox"
                checked={silenceEnabled}
                onChange={event => send('recorder-silence-ms', {
                  id: node.id,
                  value: event.target.checked ? lastSilenceRef.current : 0,
                })}
                aria-label={t('Stop after silence')}
              />
              <span>{t('Stop after silence')}</span>
            </label>
            <span className="recorder-advanced-value">
              <NumberField
                value={silenceEnabled ? silenceMilliseconds : lastSilenceRef.current}
                min={100}
                max={3_600_000}
                step={10}
                disabled={!silenceEnabled}
                onChange={value => send('recorder-silence-ms', { id: node.id, value })}
                ariaLabel={t('Stop after silence')}
              />
              <span>ms</span>
            </span>
          </div>
          <label className="recorder-advanced-row">
            <span>{t('Start threshold')}</span>
            <span className="recorder-advanced-value">
              <NumberField
                value={startThresholdDb}
                min={-80}
                max={0}
                step={1}
                onChange={value => send('recorder-threshold', { id: node.id, value })}
                ariaLabel={t('Start threshold')}
              />
              <span>dB</span>
            </span>
          </label>
          <div className="recorder-advanced-hint">{t('While armed, start above this level')}</div>
        </div>
      )}
    </div>
  );
}

function DbMeterView({ nodeId, vertical }: { nodeId: string; vertical: boolean }) {
  const telemetry = useNodeTelemetry(nodeId);
  const db = telemetry?.db;
  const peakDb = telemetry?.peakDb;
  const dbLeft = telemetry?.dbLeft;
  const dbRight = telemetry?.dbRight;
  const peakDbLeft = telemetry?.peakDbLeft;
  const peakDbRight = telemetry?.peakDbRight;
  const clampDb = (value?: number) => Number.isFinite(value) ? Math.max(-60, Math.min(0, value!)) : -60;
  const leftValue = clampDb(dbLeft ?? db);
  const rightValue = clampDb(dbRight ?? db);
  const leftPeak = clampDb(peakDbLeft ?? peakDb);
  const rightPeak = clampDb(peakDbRight ?? peakDb);
  const stereo = dbLeft != null || dbRight != null;
  const channels = stereo
    ? [{ label: 'L', value: leftValue, peak: leftPeak }, { label: 'R', value: rightValue, peak: rightPeak }]
    : [{ label: '', value: leftValue, peak: leftPeak }];
  const label = (value: number) => value <= -59.9 ? '-\u221E' : value.toFixed(1);
  const fill = (value: number) => value <= -59.9 ? 0 : (value + 60) / 60 * 100;
  const peakFill = (value: number) => value <= -59.9 ? 0 : (value + 60) / 60 * 100;

  if (vertical) {
    return (
      <div className="db-meter-view vertical">
        <div className={`db-meter-readout vertical ${stereo ? 'stereo' : ''}`}>
          {stereo
            ? <><span>L</span><strong>{label(leftValue)}</strong><span>R</span><strong>{label(rightValue)}</strong></>
            : <><strong>{label(leftValue)}</strong><span>dBFS</span></>}
        </div>
        <div className={`db-meter-vertical-body ${stereo ? 'stereo' : ''}`}>
          {channels.map(channel => (
            <div className="db-meter-channel" key={channel.label || 'mono'}>
              <div className="db-meter-column">
                <span style={{ height: `${fill(channel.value)}%` }} />
                <i style={{ bottom: `${peakFill(channel.peak)}%` }} />
              </div>
              {channel.label && <small>{channel.label}</small>}
            </div>
          ))}
          <div className="db-meter-scale vertical">
            <span>0</span><span>-6</span><span>-12</span><span>-18</span><span>-24</span>
            <span>-30</span><span>-36</span><span>-42</span><span>-48</span><span>-54</span><span>-60</span>
          </div>
        </div>
      </div>
    );
  }

  return (
    <div className="db-meter-view horizontal">
      <div className="db-meter-readout">
        <strong>{label(stereo ? Math.max(leftValue, rightValue) : leftValue)}</strong><span>dBFS</span>
      </div>
      {channels.map(channel => (
        <div className="db-meter-channel-row" key={channel.label || 'mono'}>
          {channel.label && <small>{channel.label}</small>}
          <div className="db-meter-track">
            <span style={{ width: `${fill(channel.value)}%` }} />
            <i style={{ left: `${peakFill(channel.peak)}%` }} />
          </div>
        </div>
      ))}
      <div className="db-meter-scale"><span>-60</span><span>-48</span><span>-36</span><span>-24</span><span>-12</span><span>0</span></div>
    </div>
  );
}function formatRate(rate: number): string {
  if (!Number.isFinite(rate) || rate <= 0) return '';
  return rate >= 1000
    ? `${(rate / 1000).toFixed(rate % 1000 === 0 ? 0 : 1)}k`
    : `${Math.round(rate)}`;
}

const DeepFilterNetControls = memo(DeepFilterNetControlsImpl);
const TtsControls = memo(TtsControlsImpl);
const Vst3Controls = memo(Vst3ControlsImpl);
const TranslatorControls = memo(TranslatorControlsImpl);

const NodeParameterRow = memo(function NodeParameterRow({
  nodeId,
  midiEnabled,
  parameter,
  onChange,
}: {
  nodeId: string;
  midiEnabled: boolean;
  parameter: RuseFlowNode['data']['parameters'][number];
  onChange: (processor: number, parameter: number, value: number) => void;
}) {
  const handleChange = useCallback((value: number) => {
    onChange(parameter.processorIndex, parameter.parameterIndex, value);
  }, [onChange, parameter.processorIndex, parameter.parameterIndex]);

  return (
    <ParameterControl
      nodeId={nodeId}
      midiEnabled={midiEnabled}
      parameter={parameter}
      value={parameter.value}
      onChange={handleChange}
    />
  );
});

const PARAMETER_ROW_HEIGHT = 44;
const PARAMETER_OVERSCAN = 4;
const PARAMETER_VIEWPORT_HEIGHT = 360;

const NodeParameterList = memo(function NodeParameterList({
  nodeId,
  midiEnabled,
  parameters,
  onChange,
  virtualize = false,
}: {
  nodeId: string;
  midiEnabled: boolean;
  parameters: RuseFlowNode['data']['parameters'];
  onChange: (processor: number, parameter: number, value: number) => void;
  virtualize?: boolean;
}) {
  const [scrollTop, setScrollTop] = useState(0);
  const scrollRef = useRef<HTMLDivElement>(null);

  const renderRow = (parameter: RuseFlowNode['data']['parameters'][number]) => (
    <NodeParameterRow
      key={`${parameter.processorIndex}-${parameter.parameterIndex}`}
      nodeId={nodeId}
      midiEnabled={midiEnabled}
      parameter={parameter}
      onChange={onChange}
    />
  );

  if (!virtualize) {
    return <>{parameters.map(renderRow)}</>;
  }

  // Large VSTs expose thousands of parameters (OB-Xd has 2,162). Keeping every
  // slider mounted makes the whole canvas layer expensive to lay out and paint
  // when the node enters view. Render only the rows intersecting the scroll
  // viewport plus a small overscan.
  const visibleCount = Math.ceil(PARAMETER_VIEWPORT_HEIGHT / PARAMETER_ROW_HEIGHT) +
    PARAMETER_OVERSCAN * 2;
  const start = Math.max(
    0,
    Math.floor(scrollTop / PARAMETER_ROW_HEIGHT) - PARAMETER_OVERSCAN);
  const end = Math.min(parameters.length, start + visibleCount);

  return (
    <div
      ref={scrollRef}
      className="parameter-virtual-scroll"
      onScroll={event => setScrollTop(event.currentTarget.scrollTop)}
    >
      <div style={{ height: parameters.length * PARAMETER_ROW_HEIGHT, position: 'relative' }}>
        <div
          style={{
            position: 'absolute',
            top: start * PARAMETER_ROW_HEIGHT,
            left: 0,
            right: 0,
            display: 'flex',
            flexDirection: 'column',
            gap: 6,
          }}
        >
          {parameters.slice(start, end).map(renderRow)}
        </div>
      </div>
    </div>
  );
});

function RuseNode({ id, data, selected }: NodeProps<RuseFlowNode>) {
  const { t } = useI18n();
  const isModifier = data.kind === 'modifier';
  const isNetworkLink = data.isNetworkInput === true && data.isNetworkOutput === true;
  const isTextNote = data.isTextNote === true;
  const isDbMeter = data.isDbMeter === true;
  const isLoudness = data.isLoudness === true;
  const isSpectrum = data.isSpectrum === true;
  const isSpectrogram = data.isSpectrogram === true;
  const isWaveform = data.isWaveform === true;
  const isParametricEq = data.isParametricEq === true;
  const isHearingProfile = data.isHearingProfile === true;
  // Meter, visualizer, note and speech bodies subscribe to their own telemetry
  // fields. The node chrome only needs recording, latency, file and badge
  // state, so body-only ticks never re-render the whole node.
  const telemetry = useNodeTelemetry(data.id, false);
  const active = useNodeActive(data.id);
  const updateParameter = useCallback((processor: number, parameter: number, value: number) => {
    send('param', { id: data.id, processor, parameter, value });
  }, [data.id]);
  if (data.diagnostics) {
    return <DiagnosticsNode nodeId={id} />;
  }

  const canParallel = isModifier && !isDbMeter && !isLoudness && !isSpectrum && !isSpectrogram && !isWaveform &&
    !data.isTranscriber && !data.isTranslator && !data.isVst3 && !data.isGraphicEq && !isHearingProfile && !data.isMixer;
  const dbVertical = isDbMeter && (telemetry?.dbMeterVertical ?? true);
  const enabled = data.enabled !== false;
  const invalid = data.invalid === true;
  const recording = telemetry?.recordingStatus === 'REC';
  const installedModels = data.transcriberModels?.filter(model => model.installed) ?? [];
  const selectedModel = installedModels.some(model => model.id === data.transcriberModel)
    ? data.transcriberModel
    : installedModels[0]?.id ?? '';
  const selectedModelInfo = installedModels.find(model => model.id === selectedModel);
  const transcriberModelHints: string[] = [];
  if (selectedModelInfo) {
    if (selectedModelInfo.language === 'English') {
      transcriberModelHints.push(t('English-only model. Choose a Multilingual model for non-English audio.'));
    }
    if ((selectedModelInfo.tier === 'Medium' || selectedModelInfo.tier === 'Large') &&
        telemetry?.usesGpu === false) {
      transcriberModelHints.push(t('Medium and large models are slow on CPU for live audio. Use Base or Small for live transcription.'));
    }
  }
  const spectrumFloor = data.parameters.find(parameter => parameter.name === 'Floor')?.value ?? -100;
  const spectrumCeiling = data.parameters.find(parameter => parameter.name === 'Ceiling')?.value ?? -30;
  const spectrumBars = (data.parameters.find(parameter => parameter.name === 'Mode')?.value ?? 0) >= 1;
  const waveformGain = data.parameters.find(parameter => parameter.name === 'Display gain')?.value ?? 12;
  const doppler3D = data.flavor === 'doppler' &&
    (data.parameters.find(parameter => parameter.name === 'Mode')?.value ?? 0) >= 0.5;
  const visibleParameters = data.flavor !== 'doppler'
    ? data.parameters
    : data.parameters.filter(parameter => doppler3D
      ? !['Speed', 'Direction', 'Loop', 'Elevation'].includes(parameter.name)
      : !['Position X', 'Position Y', 'Position Z', 'Velocity X', 'Velocity Y', 'Velocity Z'].includes(parameter.name));
  const spectrogramContrast = data.parameters.find(parameter => parameter.name === 'Contrast')?.value ?? 1;
  const spectrogramPalette = Math.round(data.parameters.find(parameter => parameter.name === 'Palette')?.value ?? 0);
  const formatRateValue = data.sampleRate && data.sampleRate > 0 ? data.sampleRate : 48000;
  const formatBits = data.bitsPerSample ?? 32;
  const latency = data.kind === 'source' ? telemetry?.inputLatencyMs : data.kind === 'output' ? telemetry?.outputLatencyMs : undefined;
  const captureLatency = data.kind === 'source' ? telemetry?.inputCaptureLatencyMs : undefined;
  const bufferLatency = data.kind === 'source' ? telemetry?.inputBufferLatencyMs : undefined;
  const flowing = enabled && !invalid && active;
  const hasDiagnostics = Boolean(data.showDiagnostics && (data.kind === 'source' || data.kind === 'output'));
  const hasBadges = !enabled || data.faulted || recording || data.duplicateRisk || telemetry?.clipping ||
    telemetry?.clipGuardActive || (data.isTts && data.ttsUsesGpu !== true) ||
    ((data.isTranscriber || data.isTranslator) && typeof telemetry?.usesGpu === 'boolean');

  const classes = [
    'ruse-node',
    hasBadges ? 'has-badges' : '',
    hasDiagnostics ? 'has-diagnostics' : '',

    `node-${data.kind}`,
    selected ? 'selected' : '',
    data.muted && data.highlightMuted ? 'muted' : '',
    telemetry?.clipping ? 'clipping' : '',
    telemetry?.clipGuardActive ? 'guarded' : '',
    data.duplicateRisk ? (data.warningSeverity === 'info' ? 'copy' : 'duplicate') : '',
    recording ? 'recording' : '',
    flowing ? 'flowing' : '',
    data.isTranscriber ? 'transcriber-node' : '',
    data.isTranslator ? 'translator-node' : '',
    data.isVst3 ? 'vst3-node' : '',
    data.isFilePlayer ? 'file-player-node' : '',
    data.isMetronome ? 'metronome-node' : '',
    data.isToneGenerator ? 'tone-node' : '',
    data.isSynthGenerator ? 'synth-node' : '',
    data.isNoteDetector ? 'note-detector-node' : '',
    data.isTts ? 'tts-node' : '',
    isNetworkLink ? 'network-node' : '',
    isTextNote ? 'text-note-node' : '',
    data.isRecorder ? 'recorder-node' : '',
    isSpectrum ? 'spectrum-node' : '',
    isSpectrogram ? 'spectrogram-node' : '',
    isWaveform ? 'waveform-node' : '',
    data.isGraphicEq ? 'graphic-eq-node' : '',
    isParametricEq ? 'parametric-eq-node' : '',
    isHearingProfile ? 'hearing-profile-node' : '',
    data.isMixer ? 'mixer-node' : '',
    data.isConvolutionReverb ? 'convolution-node' : '',
    isDbMeter ? (dbVertical ? 'db-meter-node db-meter-vertical' : 'db-meter-node db-meter-horizontal') : '',
    isLoudness ? 'loudness-node' : '',
    invalid ? 'invalid' : enabled ? '' : 'disabled',
  ].filter(Boolean).join(' ');

  return (
    <div className={classes} style={{ '--accent': data.accent, ...(data.width ? { width: `${data.width}px`, minWidth: `${data.width}px`, maxWidth: `${data.width}px` } : {}) } as CSSProperties} role="group" aria-label={`${data.title}. ${t(data.subtitle)}${data.faulted ? `. ${t('Effect chain faulted')}` : ''}${invalid && data.invalidReason ? `. ${data.invalidReason}` : ''}`}>
      {!isTextNote && data.kind !== 'source' && <Handle id="in" type="target" position={Position.Left} className={`ruse-handle ${flowing ? 'active' : ''}`} />}
      {data.isTts && <Handle id="barge" type="target" position={Position.Left} className="ruse-handle sidechain-handle" style={{ top: '82%' }} />}
      {data.supportsSidechain && <Handle id="sidechain" type="target" position={Position.Left} className="ruse-handle sidechain-handle" style={{ top: '72%' }} />}
      <header className="node-header">
        <span className="node-icon"><FlavorIcon flavor={data.flavor} /></span>
        <strong
          title={invalid && data.invalidReason ? `${data.title} — ${data.invalidReason}` : data.title}
          onDoubleClick={event => {
            event.stopPropagation();
            window.dispatchEvent(new CustomEvent('ruse-rename-node', { detail: { id: data.id, title: data.title, chain: data.flavor === 'chain' } }));
          }}
        >{data.title}</strong>
        {hasBadges && (
          <div className="node-badges">
            {!enabled && <span className="node-badge bypass-badge">BYPASS</span>}
            {data.faulted && <span className="node-badge fault-badge" title={t('Effect chain faulted')}>FAULT</span>}
            {recording && <span className="node-badge rec-badge">REC</span>}
            {data.duplicateRisk && <span className={`node-badge ${data.warningSeverity === 'info' ? 'copy-badge' : 'warn-badge'}`} title={data.duplicateWarning}>{data.warningSeverity === 'info' ? 'COPY' : 'DUP'}</span>}
            {telemetry?.clipping && <span className="node-badge clip-badge">CLIP</span>}
            {telemetry?.clipGuardActive && <span className="node-badge guard-badge" title={t('Clip guard active')}>GUARD</span>}
            {data.isTts && data.ttsUsesGpu !== true && <span className="node-badge cpu-badge">CPU</span>}
            {(data.isTranscriber || data.isTranslator) && typeof telemetry?.usesGpu === 'boolean' && (
              <span className={`node-badge ${telemetry.usesGpu ? 'gpu-badge' : 'cpu-badge'}`}>{telemetry.usesGpu ? 'GPU' : 'CPU'}</span>
            )}
          </div>
        )}
        {data.isMetronome || data.isToneGenerator || data.isSynthGenerator || data.isVst3Instrument || (data.isFilePlayer && data.filePath) ? (
          <span
            className="node-timeline-drag nodrag"
            draggable
            title={t('Drag to timeline')}
            onDragStart={event => {
              event.stopPropagation();
              if (data.isFilePlayer && data.filePath) {
                event.dataTransfer.setData('application/ruse-recording', data.filePath);
              } else {
                event.dataTransfer.setData('application/ruse-generator', JSON.stringify({ id: data.id, title: data.title }));
              }
              event.dataTransfer.effectAllowed = 'copy';
            }}
          ><GripVertical size={13} /></span>
        ) : null}
        {data.supportsSidechain && <button className="node-help nodrag" title={`${t('Help')}: ${t('Sidechain ducker')}`} aria-label={`${t('Help')}: ${t('Sidechain ducker')}`} onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-explainer', { detail: 'sidechain' }))}>?</button>}
        {isModifier && <button className={`node-power nodrag ${enabled ? '' : 'off'}`} title={withShortcut(enabled ? t('Bypass effect') : t('Enable effect'), 'bypass')} aria-label={enabled ? t('Bypass effect') : t('Enable effect')} onClick={() => send('effect-enabled', { id: data.id, value: !enabled })}>
          <Power size={13} />
        </button>}
        <button className="node-remove nodrag" title={withShortcut(t('Remove node'), 'remove')} aria-label={t('Remove {name}', { name: data.title })} onClick={() => {
          if (data.isRecorder && telemetry?.recordingStatus === 'REC') {
            window.dispatchEvent(new CustomEvent('ruse-remove-recorder', { detail: { id: data.id, title: data.title } }));
          } else {
            send('remove', { id: data.id });
          }
        }}>
          <X size={13} />
        </button>
      </header>
      {!isDbMeter && !isLoudness && <div className="node-subtitle">{t(data.subtitle)}</div>}
      {data.showDiagnostics && (data.kind === 'source' || data.kind === 'output') && (
        <div className="node-meta-strip">
          <span title={`${(formatRateValue / 1000).toFixed(1)} kHz / ${formatBits}-bit`}>{formatRate(formatRateValue)} / {formatBits}-bit</span>
          {typeof latency === 'number' && Number.isFinite(latency) && (
            <span title={t('Latency')}>{data.kind === 'source' ? 'IN' : 'OUT'} {latency.toFixed(1)} ms</span>
          )}
          {typeof captureLatency === 'number' && Number.isFinite(captureLatency) && (
            <span title={t('Latency')}>CAP {captureLatency.toFixed(1)} ms</span>
          )}
          {typeof bufferLatency === 'number' && Number.isFinite(bufferLatency) && (
            <span title={t('Latency')}>BUF {bufferLatency.toFixed(1)} ms</span>
          )}
          {data.kind === 'source' && telemetry?.inputResampling && telemetry.inputSampleRate && Math.abs(telemetry.inputSampleRate - 48000) > 1 && (
            <span title={`SRC ${telemetry.inputResamplerLatencyMs?.toFixed(1) ?? '0.0'} ms`}>
              SRC {formatRate(telemetry.inputSampleRate)} to 48k
            </span>
          )}
          {data.kind === 'output' && telemetry?.outputResampling && telemetry.outputSampleRate && Math.abs(telemetry.outputSampleRate - 48000) > 1 && (
            <span title="SRC">SRC 48k to {formatRate(telemetry.outputSampleRate)}</span>
          )}
        </div>
      )}
      {data.flavor === 'app' && data.processId != null && (
        <button className="node-process nodrag" title={t('Choose process')} onClick={() => window.dispatchEvent(new CustomEvent('ruse-pick-process', { detail: { id: data.id, title: data.title, processId: data.processId, processName: data.processName } }))}>
          <AppWindow size={11} />
          PID {data.processId}
          <ChevronDown size={10} />
        </button>
      )}
      {!isDbMeter && !isLoudness && data.micHint && <div className="node-hint" title={data.micHint}>{t('In other apps, choose {name} as the microphone', { name: data.micHint })}</div>}
      {data.showDiagnostics && data.controlId && (
        <div className="node-control-id nodrag" title={`${t('Control ID')}: ${data.controlId}`}>
          <span>{t('Control ID')}</span>
          <code>{data.controlId}</code>
        </div>
      )}
      {isLoudness ? (
        <LoudnessView id={data.id} />
      ) : isDbMeter ? (
        <div className="db-meter-body">
          <DbMeterView nodeId={data.id} vertical={dbVertical} />
        </div>
      ) : isTextNote ? (
        <TextNoteControls node={data} />
      ) : isModifier ? (
        <div className="parameter-list">
          {data.isNoteDetector && <NoteDetectorView nodeId={data.id} />}
          {isSpectrum && <SpectrumView
            nodeId={data.id}
            color={data.accent}
            floor={spectrumFloor}
            ceiling={spectrumCeiling}
            bars={spectrumBars}
          />}
          {isSpectrogram && <SpectrogramView
            nodeId={data.id}
            floor={spectrumFloor}
            ceiling={spectrumCeiling}
            contrast={spectrogramContrast}
            palette={spectrogramPalette}
          />}
          {isWaveform && <WaveformView
            nodeId={data.id}
            color={data.accent}
            gainDb={waveformGain}
          />}
          {data.isMixer && <MixerControls node={data} />}
          {data.isGraphicEq && <GraphicEqualizerView
            nodeId={data.id}
            parameters={data.parameters}
            accent={data.accent}
          />}
          {isHearingProfile && <HearingProfileView
            nodeId={data.id}
            parameters={data.parameters}
            accent={data.accent}
          />}
          {data.isVst3 && <Vst3Controls node={data} />}
          {data.isTranslator && <TranslatorControls node={data} />}
          {data.isTranslator && <TranslationView
            id={data.id}
            target={data.translatorTarget}
          />}
          {data.isTranscriber && (installedModels.length > 0
            ? <div className="transcriber-model-picker nodrag">
                <span>{t('Model')}</span>
                <select value={selectedModel} onChange={event => send('transcriber-model', { id: data.id, model: event.target.value })}>
                  {installedModels.map(model => <option key={model.id} value={model.id} title={model.name}>{t(model.language)} / {t(model.tier)}</option>)}
                </select>
                <button className="icon-button compact" title={t('Manage speech models')} aria-label={t('Manage speech models')} onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'speech' } }))}><Settings size={13} /></button>
              </div>
            : <div className="transcriber-model-empty">
                <span>{t('No speech models installed.')}</span>
                <button className="small-button" onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'speech' } }))}>{t('Open Settings')}</button>
              </div>)}
          {data.isTranscriber && transcriberModelHints.length > 0 && (
            <div className="transcriber-model-hints nodrag">
              {transcriberModelHints.map(hint => <span key={hint}>{hint}</span>)}
            </div>
          )}
          {data.isTranscriber && <TranscriptionView id={data.id} />}
          {data.flavor === 'chain' && !!(data.chainElements?.length) && <div className="chain-chips">
            {data.chainElements.map((name, index) => <span className="chain-chip" key={`${name}-${index}`}>{t(name)}</span>)}
          </div>}
          {data.isConvolutionReverb && <IrControls node={data} />}
          {data.isNoiseSuppression && <NoiseProfileControls node={data} />}
          {data.isDeepFilterNet && <DeepFilterNetControls node={data} />}
          {canParallel && (
            <div className="parallel-controls nodrag">
              <label className="parallel-toggle">
                <input
                  type="checkbox"
                  checked={data.isParallel === true}
                  onChange={event => send('parallel', { id: data.id, value: event.target.checked })}
                />
                <span>{t('Parallel send')}</span>
              </label>
              {data.isParallel && (
                <label className="parallel-send">
                  <span>{t('Send')}</span>
                  <input
                    type="range"
                    min={0}
                    max={1}
                    step={0.01}
                    value={data.send ?? 0.5}
                    onChange={event => send('send', { id: data.id, value: Number(event.target.value) })}
                  />
                  <span>{Math.round((data.send ?? 0.5) * 100)}%</span>
                </label>
              )}
            </div>
          )}
          {data.isParametricEq && <ParametricEqView node={data} />}
          {!data.isMixer && !data.isGraphicEq && !data.isParametricEq && !isHearingProfile && (
            <NodeParameterList
              nodeId={data.id}
              midiEnabled={data.midiEnabled === true}
              parameters={visibleParameters}
              onChange={updateParameter}
              virtualize={visibleParameters.length > 80}
            />
          )}
          {data.flavor === 'doppler' && (
            <p className="node-hint">{t('Elevation sets the pass-by height. Free 3D uses Position/Velocity; Air absorption removes more high frequencies as distance grows.')}</p>
          )}
          {data.flavor === 'chain' && <button className="disconnect-button nodrag" onClick={() => send('chain-open', { id: data.id })}>
            <Layers3 size={12} /> {t('Edit chain')}
          </button>}
        </div>
      ) : (
        <>
          {isNetworkLink
            ? <NetworkLinkControls node={data} />
            : data.isNetworkInput && <NetworkInputControls node={data} />}
          {data.isTts && <TtsControls node={data} />}
          {data.isFilePlayer && <FilePlayerControls node={data} telemetry={telemetry} />}
          {data.isMetronome && <MetronomeControls node={data} />}
          {data.isToneGenerator && <ToneControls node={data} />}
          {data.isSynthGenerator && <SynthControls node={data} />}
          {!isNetworkLink && !isTextNote && <VolumeControl node={data} />}
          {data.kind === 'source' && !data.isFilePlayer && <SourceChannelControls node={data} />}
          {data.isNetworkOutput && !data.isNetworkInput && <NetworkOutputControls node={data} />}
          {data.isRecorder && <RecorderControls node={data} telemetry={telemetry} />}
        </>
      )}
      {!isTextNote && (data.isNoteDetector
        ? <Handle id="key" type="source" position={Position.Right} className={`ruse-handle key-handle ${flowing ? 'active' : ''}`} />
        : data.kind !== 'output' && <Handle id="out" type="source" position={Position.Right} className={`ruse-handle ${flowing ? 'active' : ''}`} />)}
    </div>
  );
}

// React Flow passes positionAbsoluteX/Y on every drag frame. The node body
// does not use them, so only re-render for identity, data or selection changes.
export default memo(RuseNode, (previous, next) =>
  previous.id === next.id &&
  previous.data === next.data &&
  previous.selected === next.selected);
