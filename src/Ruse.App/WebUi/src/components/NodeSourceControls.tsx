import { memo, useEffect, useMemo, useRef, useState } from 'react';
import type { MouseEvent as ReactMouseEvent } from 'react';
import { useUpdateNodeInternals } from '@xyflow/react';
import {
  Activity, Check, ChevronDown, ChevronUp, ClipboardPaste, Copy, FileText, FolderOpen, Mic, Play, Radio, Save, Settings, Sparkles, Square, Volume2, VolumeX, X,
} from './icons';
import { send } from '../bridge';
import { formatGainDb, nextVolumeValue } from '../gain';
import type { RuseFlowNode } from '../flow';
import { useI18n } from '../i18n';
import { withShortcut } from '../shortcuts';
import { useCoalescedCallback } from '../useCoalescedCallback';
import { useNodeTelemetry } from '../telemetry';
import type { NodeTelemetry } from '../types';
import FileStemPanel from './FileStemPanel';
import LazySelect from './LazySelect';
import NumberField from './NumberField';
import NetworkChat from './NetworkChat';
import { formatBytes, formatDb, formatTime, noteName, NOTE_OPTIONS } from './nodeFormat';
function VolumeControlImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const { id, muted } = node;
  const [local, setLocal] = useState(node.volume);
  useEffect(() => setLocal(node.volume), [node.volume]);
  const { queue, flush } = useCoalescedCallback((next: number) => {
    send('gain', { id, value: next });
  });
  const commit = (next: number, immediate = false) => {
    setLocal(next);
    queue(next);
    if (immediate) flush();
  };

  const midiAction = (event: ReactMouseEvent<HTMLButtonElement>, target: string) => {
    event.preventDefault();
    event.stopPropagation();
    send(event.type === 'contextmenu' ? 'midi-unbind-node' : 'midi-learn-node', { id, target });
  };

  const midiButton = (target: 'gain' | 'mute', binding?: string, learning?: boolean, label?: string) =>
    !node.midiEnabled ? null : (
      <button
        type="button"
        className={`param-midi ${binding ? 'bound' : ''} ${learning ? 'learning' : ''}`}
        title={binding
          ? t('MIDI: {binding}. Click to relearn, right-click to clear.', { binding })
          : `${t('Learn MIDI')}${label ? `: ${label}` : ''}`}
        aria-label={binding
          ? t('MIDI: {binding}. Click to relearn, right-click to clear.', { binding })
          : t('Learn MIDI')}
        onClick={event => midiAction(event, target)}
        onContextMenu={event => midiAction(event, target)}
      >
        MIDI
      </button>
    );

  return (
    <div className="node-volume nodrag">
      <span className="volume-slider">
        <input
          aria-label={t('Node volume')}
          aria-valuetext={formatGainDb(local)}
          type="range"
          min={0}
          max={1.5}
          step={0.01}
          value={local}
          onChange={event => commit(Number(event.target.value))}
          onPointerUp={flush}
          onPointerCancel={flush}
          onDoubleClick={() => commit(1, true)}
          onKeyDown={event => {
            const next = nextVolumeValue(event, local);
            if (next !== null) {
              event.preventDefault();
              commit(next, true);
            }
          }}
        />
        <small className="volume-db">{formatGainDb(local)}</small>
      </span>
      <span>{Math.round(local * 100)}%</span>
      {midiButton('gain', node.midiGainBinding, node.midiGainLearning, t('Node volume'))}
      <button
        className={`icon-button compact ${muted ? 'danger-text' : ''}`}
        title={withShortcut(muted ? t('Unmute node') : t('Mute node'), 'muteSelected')}
        aria-label={muted ? t('Unmute node') : t('Mute node')}
        onClick={() => send('mute', { id, value: !muted })}
      >
        {muted ? <VolumeX /> : <Volume2 />}
      </button>
      {midiButton('mute', node.midiMuteBinding, node.midiMuteLearning, t('Mute node'))}
    </div>
  );
}

function SourceChannelControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const channels = Math.max(0, node.channels ?? 0);
  const mode = node.channelMode ?? 'Auto';
  const effectiveMode = node.effectiveChannelMode ?? mode;
  const pair = node.channelPair ?? 0;
  const mono = node.monoChannel ?? 0;
  const pairOptions = useMemo(() => {
    const count = Math.ceil(channels / 2);
    return Array.from({ length: count }, (_, index) => {
      const first = index * 2 + 1;
      const second = Math.min(index * 2 + 2, channels);
      return {
        value: String(index),
        label: second > first
          ? `${t('Channels')} ${first}+${second}`
          : `${t('Channel')} ${first}`,
      };
    });
  }, [channels, t]);
  const monoOptions = useMemo(
    () => Array.from({ length: channels }, (_, index) => ({
      value: String(index),
      label: `${t('Channel')} ${index + 1}`,
    })),
    [channels, t]);
  const modeOptions = useMemo(() => [
    { value: 'Auto', label: t('Auto') },
    { value: 'StereoPair', label: t('Stereo pair') },
    { value: 'Mono', label: t('Mono') },
    ...(node.hasSurroundLayout || mode === 'SurroundDownmix'
      ? [{ value: 'SurroundDownmix', label: t('Surround downmix') }]
      : []),
  ], [mode, node.hasSurroundLayout, t]);

  if (!node.hasChannelChoice || channels <= 2) return null;

  const commit = (next: {
    mode?: string;
    pair?: number;
    mono?: number;
    lfe?: boolean;
  }) => send('source-channels', {
    id: node.id,
    mode: next.mode ?? mode,
    pair: next.pair ?? pair,
    mono: next.mono ?? mono,
    lfe: next.lfe ?? node.includeLfe === true,
  });

  return (
    <div className="source-channel-controls nodrag">
      <div className="source-channel-head">
        <span>{t('Input channels')}</span>
        <b title={node.channelLayout}>{node.channelLayout}</b>
      </div>
      <label className="source-channel-row">
        <span>{t('Mode')}</span>
        <LazySelect
          value={mode}
          options={modeOptions}
          onChange={value => commit({ mode: value })}
          ariaLabel={t('Input channels')}
        />
      </label>
      {effectiveMode === 'StereoPair' && pairOptions.length > 1 && (
        <label className="source-channel-row">
          <span>{t('Channels')}</span>
          <LazySelect
            value={String(pair)}
            options={pairOptions}
            onChange={value => commit({ mode: 'StereoPair', pair: Number(value) })}
            ariaLabel={t('Channels')}
          />
        </label>
      )}
      {mode === 'Mono' && monoOptions.length > 1 && (
        <label className="source-channel-row">
          <span>{t('Channel')}</span>
          <LazySelect
            value={String(mono)}
            options={monoOptions}
            onChange={value => commit({ mono: Number(value) })}
            ariaLabel={t('Channel')}
          />
        </label>
      )}
      {effectiveMode === 'SurroundDownmix' && node.hasLfe && (
        <label className="source-channel-lfe" title={t('Adds the LFE channel at low level with a 120 Hz low-pass.')}>
          <input
            type="checkbox"
            checked={node.includeLfe === true}
            onChange={event => commit({ lfe: event.target.checked })}
          />
          <span>{t('Include LFE')}</span>
        </label>
      )}
    </div>
  );
}

export const SourceChannelControls = memo(SourceChannelControlsImpl);

function FilePlayerControls({ node, telemetry }: { node: RuseFlowNode['data']; telemetry?: NodeTelemetry }) {
  const { t } = useI18n();
  const [seekValue, setSeekValue] = useState<number | null>(null);
  const [analyzing, setAnalyzing] = useState(false);
  const [analysisDismissed, setAnalysisDismissed] = useState(false);
  const [stemsOpen, setStemsOpen] = useState(false);
  const [advanced, setAdvanced] = useState(false);
  const updateNodeInternals = useUpdateNodeInternals();
  const stemPhase = node.stemPhase ?? 'idle';
  const stemBusy = stemPhase === 'downloading' || stemPhase === 'separating' ||
    stemPhase === 'preparing' || stemPhase === 'queued';
  const stemPercent = Math.max(0, Math.min(100, node.stemProgress ?? 0));
  const stemError = node.stemError;
  const showStemPanel = stemsOpen || stemBusy;
  const controlsRef = useRef<HTMLDivElement>(null);
  const previousFilePath = useRef(node.filePath);
  const fileName = node.filePath ? node.filePath.split(/[\\/]/).pop() : t('No file selected');
  const hasFile = Boolean(node.filePath);
  const playing = telemetry?.filePlaying === true;
  const paused = telemetry?.filePaused === true;
  const position = telemetry?.filePositionSeconds ?? 0;
  const duration = telemetry?.fileDurationSeconds ?? 0;
  const sliderValue = seekValue ?? (duration > 0 ? Math.round((position / duration) * 1000) : 0);
  const canSeek = hasFile && duration > 0 && (playing || paused);
  const analysis = node.fileAnalysis;
  const rootNote = node.fileRootNote ?? 60;
  const targetNote = node.fileTargetNote ?? 60;
  const pitchCents = Math.round(node.filePitchCents ?? 0);
  const rootNoteOptions = useMemo(
    () => NOTE_OPTIONS.map(note => ({ value: String(note), label: noteName(note) })),
    []);
  const targetNoteOptions = useMemo(
    () => NOTE_OPTIONS
      .filter(note => note >= rootNote - 24 && note <= rootNote + 24)
      .map(note => ({ value: String(note), label: noteName(note) })),
    [rootNote]);
  const transpose = targetNote - rootNote + pitchCents / 100;
  const commitNote = (root: number, target: number, cents: number) =>
    send('file-player-note', { id: node.id, root, target, cents });
  const showAnalysis = Boolean(analysis) && !analysisDismissed;
  const showAnalysisPanel = analyzing || showAnalysis || Boolean(node.fileAnalysisError);

  useEffect(() => {
    if (node.fileAnalysis || node.fileAnalysisError) setAnalyzing(false);
  }, [node.fileAnalysis, node.fileAnalysisError]);

  useEffect(() => {
    if (previousFilePath.current === node.filePath) return;
    previousFilePath.current = node.filePath;
    setAnalyzing(false);
    setAnalysisDismissed(true);
  }, [node.filePath]);

  useEffect(() => {
    const root = controlsRef.current?.closest('.ruse-node');
    if (!root) return;
    root.classList.toggle('file-analysis-open', showAnalysisPanel);
    return () => root.classList.remove('file-analysis-open');
  }, [showAnalysisPanel]);

  useEffect(() => {
    updateNodeInternals(node.id);
  }, [advanced, node.id, updateNodeInternals]);

  const commitSeek = () => {
    if (seekValue === null || duration <= 0) return;
    send('file-player-seek', { id: node.id, seconds: (duration * seekValue) / 1000 });
    setSeekValue(null);
  };

  return (
    <div className="file-player-controls nodrag" ref={controlsRef}>
      <div
        className="file-player-name"
        title={node.filePath ?? ''}
        draggable={hasFile}
        onDragStart={event => {
          if (!node.filePath) return;
          event.stopPropagation();
          event.dataTransfer.setData('application/ruse-recording', node.filePath);
          event.dataTransfer.effectAllowed = 'copy';
        }}
      >{fileName}</div>
      <div className="file-player-position">
        <span>{formatTime(position)}</span>
        <input
          type="range"
          min={0}
          max={1000}
          value={sliderValue}
          disabled={!canSeek}
          onChange={event => setSeekValue(Number(event.target.value))}
          onPointerUp={commitSeek}
          onPointerCancel={commitSeek}
          onKeyUp={commitSeek}
          aria-label={t('Position')}
        />
        <span>{formatTime(duration)}</span>
      </div>
      {node.fileOutputs && node.fileOutputs.length > 0 && (
        <label className="file-player-output">
          <span>{t('Output')}</span>
          <LazySelect
            value={node.fileOutputId ?? ''}
            options={[
              { value: '', label: t('None') },
              ...(node.fileOutputs ?? []).map(output => ({ value: output.id, label: output.name })),
            ]}
            onChange={value => send('file-player-output', { id: node.id, outputId: value })}
            ariaLabel={t('Output')}
          />
        </label>
      )}
      <div className="file-player-actions">
        {playing || paused ? (
          <button className="small-button" onClick={() => send(playing ? 'file-player-pause' : 'file-player-resume', { id: node.id })}>
            {playing ? t('Pause') : t('Resume')}
          </button>
        ) : (
          <button className="small-button" disabled={!hasFile} onClick={() => send('file-player-start', { id: node.id })}>
            <Play size={11} /> {t('Start')}
          </button>
        )}
        <button className="small-button" disabled={!playing && !paused} onClick={() => send('file-player-stop', { id: node.id })}>
          <Square size={11} /> {t('Stop')}
        </button>
        <button className="small-button" onClick={() => send('file-player-file', { id: node.id })}>{t('Choose file')}</button>
        <button
          type="button"
          className="file-player-advanced-toggle"
          aria-expanded={advanced}
          onClick={() => setAdvanced(value => !value)}
        >
          {advanced ? <ChevronUp size={12} /> : <ChevronDown size={12} />}
          <span>{t('Advanced')}</span>
        </button>
        {advanced && (
          <>
            <button className="small-button" disabled={!hasFile} onClick={() => send('file-player-restart', { id: node.id })}>{t('Restart')}</button>
            <button
              className="small-button"
              disabled={!hasFile || analyzing}
              onClick={() => {
                setAnalysisDismissed(false);
                setAnalyzing(true);
                send('file-player-analyze', { id: node.id });
              }}
            >
              <Activity size={11} /> {analyzing ? t('Analyzing...') : t('Analyze')}
            </button>
            <button
              className="small-button"
              disabled={!hasFile}
              title={t('Separate stems')}
              onClick={() => setStemsOpen(true)}
            >
              <Sparkles size={11} /> {t('Stems')}
            </button>
            <button
              className="small-button"
              disabled={!hasFile}
              title={t('Find lyrics')}
              onClick={() => send('lyrics-find', { id: node.id, refresh: false })}
            >
              <FileText size={11} /> {t('Lyrics')}
            </button>
            <button
              className="small-button"
              disabled={!hasFile}
              title={t('Sing with karaoke scoring')}
              onClick={() => send('score-open', { id: node.id })}
            >
              <Mic size={11} /> {t('Sing')}
            </button>
            <button
              className="icon-button compact"
              title={t('Stem settings')}
              aria-label={t('Stem settings')}
              onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'stems' } }))}
            >
              <Settings size={12} />
            </button>
            <label className="file-player-speed">
              <span>{t('Speed')}</span>
              <LazySelect
                value={String(node.fileSpeed ?? 1)}
                options={[0.5, 0.75, 1, 1.25, 1.5, 2].map(speed => ({
                  value: String(speed),
                  label: `${speed}x`,
                }))}
                onChange={value => send('file-player-speed', { id: node.id, value: Number(value) })}
                ariaLabel={t('Speed')}
              />
            </label>
            <label className="file-player-loop">
              <input
                type="checkbox"
                checked={node.fileLoop === true}
                onChange={event => send('file-player-loop', { id: node.id, value: event.target.checked })}
              />
              <span>{t('Loop')}</span>
            </label>
          </>
        )}
      </div>
      {advanced && (
        <div className="file-player-note nodrag">
          <label>
            <span>{t('Root')}</span>
            <LazySelect
              value={String(rootNote)}
              options={rootNoteOptions}
              onChange={value => {
                const nextRoot = Number(value);
                commitNote(nextRoot, Math.max(nextRoot - 24, Math.min(nextRoot + 24, targetNote)), pitchCents);
              }}
              title={t('Sample root note')}
              ariaLabel={t('Sample root note')}
            />
          </label>
          <button
            type="button"
            className="icon-button compact"
            title={t('Detect root note')}
            aria-label={t('Detect root note')}
            disabled={!hasFile}
            onClick={() => send('file-player-detect-note', { id: node.id })}
          ><Activity size={11} /></button>
          <label>
            <span>{t('Note')}</span>
            <LazySelect
              value={String(targetNote)}
              options={targetNoteOptions}
              onChange={value => commitNote(rootNote, Number(value), pitchCents)}
              title={t('Target note')}
              ariaLabel={t('Target note')}
            />
          </label>
          <label className="file-player-tape" title={t('Pitch and length follow each other')}>
            <input
              type="checkbox"
              checked={node.fileTapeMode === true}
              onChange={event => send('file-player-tape', { id: node.id, value: event.target.checked })}
            />
            <span>{t('Tape')}</span>
          </label>
          <label className="file-player-cents">
            <span>{t('Fine')}</span>
            <input
              type="range"
              min={-100}
              max={100}
              step={1}
              value={pitchCents}
              onChange={event => commitNote(rootNote, targetNote, Number(event.target.value))}
              aria-label={t('Fine tune')}
            />
            <span>{pitchCents > 0 ? '+' : ''}{pitchCents}¢</span>
          </label>
          <span className="file-player-transpose" title={t('Transpose')}>
            {transpose > 0.001 ? '+' : ''}{transpose.toFixed(2)} st
          </span>
        </div>
      )}
      {advanced && <SourceChannelControls node={node} />}
      {showAnalysisPanel && (
        <div className="file-analysis-panel" role="region" aria-label={t('File analysis')}>
          <div className="file-analysis-head">
            <strong>{t('File analysis')}</strong>
            <button
              type="button"
              className="icon-button compact"
              title={t('Close')}
              aria-label={t('Close')}
              onClick={() => {
                setAnalysisDismissed(true);
                setAnalyzing(false);
              }}
            ><X size={12} /></button>
          </div>
          {analyzing ? (
            <p className="file-analysis-empty">{t('Analyzing...')}</p>
          ) : node.fileAnalysisError ? (
            <p className="file-analysis-error">{node.fileAnalysisError}</p>
          ) : analysis ? (
            <div className="file-analysis-grid">
              <div><span>{t('Format')}</span><b>{analysis.extension || '—'} · {analysis.encoding}</b></div>
              <div><span>{t('Duration')}</span><b>{formatTime(analysis.durationSeconds)}</b></div>
              <div><span>{t('Size')}</span><b>{formatBytes(analysis.fileSizeBytes)}</b></div>
              <div><span>{t('Bitrate')}</span><b>{analysis.bitrateKbps > 0 ? `${analysis.bitrateKbps} kbps` : '—'}</b></div>
              <div><span>{t('Sample rate')}</span><b>{analysis.sampleRate} Hz</b></div>
              <div><span>{t('Channels')}</span><b>{analysis.channels}</b></div>
              <div><span>{t('Bits')}</span><b>{analysis.bitsPerSample || '—'}</b></div>
              <div><span>{t('Frames')}</span><b>{analysis.frameCount.toLocaleString()}</b></div>
              <div><span>{t('Peak')}</span><b>{formatDb(analysis.peakDb)}</b></div>
              <div><span>{t('True peak')}</span><b>{formatDb(analysis.truePeakDb)}</b></div>
              <div><span>{t('RMS')}</span><b>{formatDb(analysis.rmsDb)}</b></div>
              <div><span>{t('Crest')}</span><b>{analysis.crestFactorDb.toFixed(1)} dB</b></div>
              <div><span>{t('Integrated')}</span><b>{analysis.integratedLufs.toFixed(1)} LUFS</b></div>
              <div><span>{t('Loudness range')}</span><b>{analysis.loudnessRange.toFixed(1)} LU</b></div>
              <div><span>{t('Silence')}</span><b>{analysis.silencePercent.toFixed(1)}%</b></div>
              <div><span>{t('Clipped')}</span><b>{analysis.clippedSamples.toLocaleString()}</b></div>
              <div><span>{t('DC L / R')}</span><b>{analysis.dcOffsetLeft.toFixed(4)} / {analysis.dcOffsetRight.toFixed(4)}</b></div>
              <div><span>{t('Correlation')}</span><b>{analysis.stereoCorrelation.toFixed(2)}</b></div>
              <div><span>{t('Balance')}</span><b>{analysis.stereoBalanceDb.toFixed(1)} dB</b></div>
              {analysis.lastModifiedUtc && <div><span>{t('Modified')}</span><b>{new Date(analysis.lastModifiedUtc).toLocaleDateString()}</b></div>}
            </div>
          ) : null}
        </div>
      )}
      {showStemPanel && (
        <FileStemPanel
          node={node}
          phase={stemPhase}
          busy={stemBusy}
          percent={stemPercent}
          error={stemError}
          onClose={() => setStemsOpen(false)}
        />
      )}
    </div>
  );
}

function NetworkAddress({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const [copied, setCopied] = useState(false);
  const ip = node.networkLocalIp ?? '';
  const copy = async () => {
    if (!ip) return;
    try {
      if (navigator.clipboard) {
        await navigator.clipboard.writeText(ip);
      } else {
        const area = document.createElement('textarea');
        area.value = ip;
        document.body.appendChild(area);
        area.select();
        document.execCommand('copy');
        area.remove();
      }
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1200);
    } catch {
    }
  };

  return (
    <div className="network-ip">
      <span>{t('Your LAN IP')}: {ip || '—'}</span>
      <button className="icon-button compact" title={copied ? t('Copied') : t('Copy')} aria-label={copied ? t('Copied') : t('Copy')} onClick={copy}>
        {copied ? <Check size={12} /> : <Copy size={12} />}
      </button>
    </div>
  );
}
function NetworkInputControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  return (
    <div className="network-controls nodrag">
      <label className="network-row">
        <span>{t('Listen IP')}</span>
        <input className="nowheel" value="0.0.0.0" readOnly />
      </label>
      <label className="network-row">
        <span>{t('UDP port')}</span>
        <NumberField
          value={node.networkPort ?? 7890}
          min={1}
          max={65535}
          step={1}
          onChange={value => send('network-input-port', { id: node.id, value })}
          ariaLabel={t('UDP port')}
        />
      </label>
      {node.muted
        ? <div className="network-status">{t('Disconnected')}</div>
        : node.networkError
        ? <div className="network-error">{node.networkError}</div>
        : <div className="network-status">{t('Listening on UDP')} {node.networkPort ?? 7890} · {Math.round(node.networkBufferedMs ?? 0)} ms</div>}
      <NetworkAddress node={node} />
      <div className="network-actions">
        <button className="small-button" onClick={() => send('mute', { id: node.id, value: !node.muted })}>{node.muted ? t('Connect') : t('Disconnect')}</button>
      </div>
    </div>
  );
}

function NetworkOutputControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const [host, setHost] = useState(node.networkHost ?? '127.0.0.1');
  useEffect(() => setHost(node.networkHost ?? '127.0.0.1'), [node.networkHost]);
  const commitHost = () => {
    if (host.trim()) send('network-output-host', { id: node.id, value: host.trim() });
  };
  return (
    <div className="network-controls nodrag">
      <label className="network-row">
        <span>{t('Destination IP')}</span>
        <input className="nowheel" value={host} onChange={event => setHost(event.target.value)} onBlur={commitHost} />
      </label>
      <label className="network-row">
        <span>{t('UDP port')}</span>
        <NumberField
          value={node.networkPort ?? 7890}
          min={1}
          max={65535}
          step={1}
          onChange={value => send('network-output-port', { id: node.id, value })}
          ariaLabel={t('UDP port')}
        />
      </label>
      {node.muted
        ? <div className="network-status">{t('Disconnected')}</div>
        : node.networkError
          ? <div className="network-error">{node.networkError}</div>
          : <div className="network-status">{t('Sending UDP PCM')}</div>}
      <NetworkAddress node={node} />
      <div className="network-actions">
        <button className="small-button" onClick={() => send('mute', { id: node.id, value: !node.muted })}>{node.muted ? t('Connect') : t('Disconnect')}</button>
      </div>
    </div>
  );
}
function TextNoteControlsImpl({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const [text, setText] = useState(node.textContent ?? '');
  const [copied, setCopied] = useState(false);
  const areaRef = useRef<HTMLTextAreaElement>(null);

  useEffect(() => {
    if (document.activeElement !== areaRef.current) {
      setText(node.textContent ?? '');
    }
  }, [node.textContent]);

  useEffect(() => {
    if (text === (node.textContent ?? '')) {
      return;
    }

    const timer = window.setTimeout(() => {
      send('text-note-text', { id: node.id, text });
    }, 400);
    return () => window.clearTimeout(timer);
  }, [text, node.id, node.textContent]);

  const commit = () => {
    if (text !== (node.textContent ?? '')) {
      send('text-note-text', { id: node.id, text });
    }
  };

  const copy = async () => {
    try {
      await navigator.clipboard?.writeText(text);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1200);
    } catch {
      setCopied(false);
    }
  };

  const paste = async () => {
    try {
      const clipboard = await navigator.clipboard?.readText();
      if (!clipboard) {
        return;
      }

      const area = areaRef.current;
      const start = area?.selectionStart ?? text.length;
      const end = area?.selectionEnd ?? start;
      const next = text.slice(0, start) + clipboard + text.slice(end);
      setText(next);
      requestAnimationFrame(() => {
        area?.focus();
        const position = start + clipboard.length;
        area?.setSelectionRange(position, position);
      });
    } catch {
      // Clipboard read can be denied; Ctrl+V still works.
    }
  };

  const lines = text.length === 0 ? 1 : text.split('\n').length;
  const words = text.trim().length === 0 ? 0 : text.trim().split(/\s+/).length;

  return (
    <>
      <div className="text-note-body nodrag">
        <div className="text-note-toolbar">
          <span className="text-note-file" title={node.textFileName ?? ''}>
            {node.textFileName || t('Unsaved note')}
          </span>
          <button type="button" className="icon-button compact" title={copied ? t('Copied') : t('Copy text')} aria-label={copied ? t('Copied') : t('Copy text')} onClick={copy}>
            {copied ? <Check size={12} /> : <Copy size={12} />}
          </button>
          <button type="button" className="icon-button compact" title={t('Paste text')} aria-label={t('Paste text')} onClick={paste}>
            <ClipboardPaste size={12} />
          </button>
          <button type="button" className="icon-button compact" title={t('Load text')} aria-label={t('Load text')} onClick={() => send('text-note-load', { id: node.id })}>
            <FolderOpen size={12} />
          </button>
          <button type="button" className="icon-button compact" title={t('Save text')} aria-label={t('Save text')} onClick={() => { commit(); send('text-note-commit', { id: node.id }); send('text-note-save', { id: node.id }); }}>
            <Save size={12} />
          </button>
        </div>
        <textarea
          ref={areaRef}
          className="text-note-input nowheel"
          value={text}
          maxLength={200000}
          spellCheck
          placeholder={t('Write notes, lyrics, or a script...')}
          aria-label={t('Text note')}
          onChange={event => setText(event.target.value)}
          onBlur={() => { commit(); send('text-note-commit', { id: node.id }); }}
        />
        <div className="text-note-footer">
          <span>{words} {t('words')}</span>
          <span>{text.length} {t('characters')}</span>
          <span>{lines} {t('lines')}</span>
        </div>
      </div>
    </>
  );
}

function NetworkLinkControls({ node }: { node: RuseFlowNode['data'] }) {
  const { t } = useI18n();
  const telemetry = useNodeTelemetry(node.id, false);
  const [host, setHost] = useState(node.networkHost ?? '127.0.0.1');
  useEffect(() => setHost(node.networkHost ?? '127.0.0.1'), [node.networkHost]);
  const commitHost = () => {
    if (host.trim()) send('network-output-host', { id: node.id, value: host.trim() });
  };
  const voicePort = node.networkPort ?? 7890;
  const textPort = node.chatPort ?? 7895;

  return (
    <div className="network-link nodrag">
      <section className="network-card network-voice">
        <header className="network-card-head">
          <span className="network-card-icon"><Radio size={13} /></span>
          <strong>{t('Voice')}</strong>
          <span className={`network-pill ${node.muted ? '' : 'online'}`}>
            <i />
            {node.muted ? t('Disconnected') : t('Connected')}
          </span>
        </header>

        <div className="network-field-grid">
          <label className="network-field network-field-destination">
            <span>{t('Destination IP')}</span>
            <input className="nowheel" value={host} onChange={event => setHost(event.target.value)} onBlur={commitHost} />
          </label>
          <label className="network-field network-field-port">
            <span>{t('Voice port')}</span>
            <NumberField
              value={voicePort}
              min={1}
              max={65535}
              step={1}
              onChange={value => send('network-voice-port', { id: node.id, value })}
              ariaLabel={t('Voice port')}
            />
          </label>
        </div>

        {node.muted
          ? <div className="network-note">{t('Disconnected')}</div>
          : node.networkError
            ? <div className="network-note error">{node.networkError}</div>
            : <div className="network-note"><span className="network-note-dot" />{t('Voice in/out on UDP')} {voicePort} · {Math.round(node.networkBufferedMs ?? 0)} ms</div>}

        {!node.muted && telemetry && ((telemetry.networkLostPackets ?? 0) > 0 ||
          (telemetry.networkStreamResets ?? 0) > 0) && (
          <div className="network-note error">
            {t('Packets lost')} {telemetry.networkLostPackets ?? 0} · {t('Stream resets')} {telemetry.networkStreamResets ?? 0}
          </div>
        )}

        <NetworkAddress node={node} />
        <VolumeControl node={node} />
        <button
          className={`network-connect ${node.muted ? 'off' : 'on'}`}
          onClick={() => send('mute', { id: node.id, value: !node.muted })}
        >
          {node.muted ? <Volume2 size={13} /> : <VolumeX size={13} />}
          {node.muted ? t('Connect voice') : t('Disconnect voice')}
        </button>
      </section>

      <NetworkChat
        nodeId={node.id}
        port={textPort}
        peerHost={host}
        onPortChange={value => send('network-chat-port', { id: node.id, value })}
        onHostChange={value => send('network-output-host', { id: node.id, value })}
      />
    </div>
  );
}

export const VolumeControl = memo(VolumeControlImpl);
export const NetworkInputControls = memo(NetworkInputControlsImpl);
export const NetworkOutputControls = memo(NetworkOutputControlsImpl);
export const TextNoteControls = memo(TextNoteControlsImpl);
export { FilePlayerControls, NetworkLinkControls };