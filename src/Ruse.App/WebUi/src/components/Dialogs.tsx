import { memo, useEffect, useId, useRef, useState } from 'react';
import type { PointerEvent as ReactPointerEvent, ReactNode } from 'react';
import { Activity, AudioLines, Cable, Check, Copy, Download, Eye, EyeOff, Upload, FileText, FolderCog, FolderOpen, Headphones, Keyboard, LayoutGrid, MonitorDown, Music, RefreshCw, SlidersHorizontal, Volume2, X } from 'lucide-react';
import { send, subscribe } from '../bridge';
import { LANGUAGES, normalizeLanguage, useI18n } from '../i18n';
import { TRANSLATION_TARGETS } from '../languages';
import { SHORTCUTS } from '../shortcuts';
import { THEME_OPTIONS } from '../themes';
import type { CatalogItem, GraphWarning, SettingsModel } from '../types';
import ModelCatalog from './ModelCatalog';
import NumberField from './NumberField';
import TranslationModelCatalog from './TranslationModelCatalog';
import OpusModelCatalog from './OpusModelCatalog';
import TtsModelCatalog from './TtsModelCatalog';
import StemModelCatalog from './StemModelCatalog';
import { formatBytes, useUpdates } from '../updates';
import { nextTabId } from '../tabs';
import { midiTransportLabel } from '../midiTransport';
import AudioEngineSettings from './AudioEngineSettings';
import { SettingsSection, ToggleSetting } from './SettingsControls';

const UI_SCALE_OPTIONS = [
  { value: 0.75, label: '75%' },
  { value: 0.8, label: '80%' },
  { value: 0.9, label: '90%' },
  { value: 1, label: '100%' },
  { value: 1.1, label: '110%' },
  { value: 1.25, label: '125%' },
  { value: 1.5, label: '150%' },
] as const;

export function Modal({ title, onClose, children, className = '', movable = false }: {
  title: string;
  onClose: () => void;
  children: ReactNode;
  className?: string;
  movable?: boolean;
}) {
  const { t } = useI18n();
  const ref = useRef<HTMLDialogElement>(null);
  const titleId = useId();
  const previousFocus = useRef<HTMLElement | null>(null);
  const [offset, setOffset] = useState({ x: 0, y: 0 });
  useEffect(() => {
    previousFocus.current = document.activeElement as HTMLElement | null;
    const dialog = ref.current;
    dialog?.showModal();
    return () => {
      dialog?.close();
      previousFocus.current?.focus?.();
    };
  }, []);

  const startMove = (event: ReactPointerEvent<HTMLElement>) => {
    if (!movable || event.button !== 0 || (event.target as HTMLElement).closest('button')) return;
    const dialog = ref.current;
    if (!dialog) return;
    event.preventDefault();
    const rect = dialog.getBoundingClientRect();
    const maxX = Math.max(0, (window.innerWidth - rect.width) / 2);
    const maxY = Math.max(0, (window.innerHeight - rect.height) / 2);
    const startX = event.clientX;
    const startY = event.clientY;
    const origin = offset;
    let frame = 0;
    let pending: PointerEvent | null = null;
    const apply = () => {
      frame = 0;
      const moveEvent = pending;
      pending = null;
      if (!moveEvent) return;
      setOffset({
        x: Math.min(maxX, Math.max(-maxX, origin.x + moveEvent.clientX - startX)),
        y: Math.min(maxY, Math.max(-maxY, origin.y + moveEvent.clientY - startY)),
      });
    };
    const move = (moveEvent: PointerEvent) => {
      pending = moveEvent;
      if (frame === 0) frame = requestAnimationFrame(apply);
    };
    const up = () => {
      if (frame !== 0) {
        cancelAnimationFrame(frame);
        frame = 0;
      }
      apply();
      window.removeEventListener('pointermove', move);
      window.removeEventListener('pointerup', up);
      window.removeEventListener('pointercancel', up);
    };
    window.addEventListener('pointermove', move);
    window.addEventListener('pointerup', up);
    window.addEventListener('pointercancel', up);
  };

  return (
    <dialog
      ref={ref}
      className={`modal ${movable ? 'movable' : ''} ${className}`}
      style={movable ? { transform: `translate(${offset.x}px, ${offset.y}px)` } : undefined}
      aria-labelledby={titleId}
      aria-modal="true"
      onCancel={event => { event.preventDefault(); onClose(); }}
      onClick={event => { if (event.target === ref.current) onClose(); }}
    >
      <div className="modal-frame">
        <header className="modal-header" onPointerDown={movable ? startMove : undefined}><h2 id={titleId}>{title}</h2><button type="button" className="icon-button" aria-label={t('Close dialog')} onClick={onClose}><X size={16} /></button></header>
        {children}
      </div>
    </dialog>
  );
}

export function PromptDialog({ title, label, value, submitLabel, onSubmit, onClose }: {
  title: string;
  label: string;
  value: string;
  submitLabel?: string;
  onSubmit: (value: string) => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const [text, setText] = useState(value);
  return (
    <Modal title={title} onClose={onClose} className="small-modal">
      <form onSubmit={event => { event.preventDefault(); if (text.trim()) onSubmit(text.trim()); }}>
        <label className="field-label">{label}<input autoFocus maxLength={80} value={text} onChange={event => setText(event.target.value)} /></label>
        <div className="modal-actions"><button type="button" className="tool-button" onClick={onClose}>{t('Cancel')}</button><button type="submit" className="primary-button">{submitLabel ?? t('Apply')}</button></div>
      </form>
    </Modal>
  );
}

export function ConfirmDialog({ title, body, confirmLabel, onConfirm, onClose }: {
  title: string;
  body?: string;
  confirmLabel: string;
  onConfirm: () => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  return (
    <Modal title={title} onClose={onClose} className="small-modal">
      {body && <p className="modal-copy">{body}</p>}
      <div className="modal-actions"><button className="tool-button" onClick={onClose}>{t('Cancel')}</button><button className="danger-button" onClick={onConfirm}>{confirmLabel}</button></div>
    </Modal>
  );
}

export function StorageFolderDialog({ kind, path, onConfirm, onClose }: {
  kind: 'data' | 'models' | 'user';
  path: string;
  onConfirm: (copyExisting: boolean) => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const [copyExisting, setCopyExisting] = useState(true);
  const title = kind === 'data' ? t('Change data folder') : kind === 'models' ? t('Change models folder') : t('Change user folder');
  return (
    <Modal title={title} onClose={onClose} className="small-modal">
      <p className="modal-copy settings-note storage-warning">{t('This moves the Ruse folder to a new location. Restart Ruse after the change.')}</p>
      <p className="modal-copy settings-path"><span title={path}>{path}</span></p>
      <label className="settings-storage-check">
        <input type="checkbox" checked={copyExisting} onChange={event => setCopyExisting(event.target.checked)} />
        <span>{t('Copy existing files to the new folder')}</span>
      </label>
      <p className="settings-note">{t('Old files are left in place.')}</p>
      <div className="modal-actions">
        <button type="button" className="tool-button" onClick={onClose}>{t('Cancel')}</button>
        <button type="button" className="primary-button" onClick={() => onConfirm(copyExisting)}>{t('Change folder')}</button>
      </div>
    </Modal>
  );
}

export function TrayPromptDialog({ onKeep, onQuit, onCancel }: {
  onKeep: () => void;
  onQuit: () => void;
  onCancel: () => void;
}) {
  const { t } = useI18n();
  return (
    <Modal title={t('Close to tray')} onClose={onCancel} className="small-modal">
      <p className="modal-copy">{t('Keep Ruse running in the notification area when the window is closed? Audio keeps routing while it is hidden. You can change this later in Settings.')}</p>
      <div className="modal-actions">
        <button className="tool-button" onClick={onCancel}>{t('Cancel')}</button>
        <button className="tool-button" onClick={onQuit}>{t('Quit Ruse')}</button>
        <button className="primary-button" onClick={onKeep}>{t('Keep in tray')}</button>
      </div>
    </Modal>
  );
}

export function RemoveFrameDialog({ frameName, nodeCount, onRemoveFrame, onRemoveWithNodes, onClose }: {
  frameName: string;
  nodeCount: number;
  onRemoveFrame: () => void;
  onRemoveWithNodes: () => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  return (
    <Modal title={t('Remove group')} onClose={onClose} className="small-modal">
      <p className="modal-copy">{t('“{name}” contains {count} nodes. Remove the group only, or delete the nodes inside too?', { name: frameName, count: nodeCount })}</p>
      <div className="modal-actions">
        <button className="tool-button" onClick={onClose}>{t('Cancel')}</button>
        <button className="tool-button" onClick={onRemoveFrame}>{t('Keep nodes')}</button>
        <button className="danger-button" onClick={onRemoveWithNodes}>{t('Delete nodes too')}</button>
      </div>
    </Modal>
  );
}

export function DuplicateAudioDialog({ warning, onClose }: {
  warning?: GraphWarning;
  onClose: () => void;
}) {
  const { t } = useI18n();
  return (
    <Modal title={t('Avoid hearing it twice')} onClose={onClose} className="audio-help-modal">
      <div className="audio-help">
        <div className="audio-help-problem">
          <strong>{warning?.severity === 'info'
            ? t('The original audio still plays elsewhere')
            : warning?.deviceName
              ? t('{device} is playing two copies', { device: warning.deviceName })
              : t('This route can play the same audio twice')}</strong>
          <p>{warning?.message ?? t('Windows is already playing this source, and Ruse is sending a second copy to the same device.')}</p>
        </div>
        <p className="modal-copy">{t('Pick the setup that matches what you are doing:')}</p>
        <div className="audio-help-options">
          <div>
            <span className="audio-help-icon"><Headphones size={16} /></span>
            <span><strong>{t('Use a different output')}</strong><small>{t("Send Windows' sounds to another device.")}</small></span>
          </div>
          <div>
            <span className="audio-help-icon"><Cable size={16} /></span>
            <span><strong>{t('Use a virtual cable')}</strong><small>{t('Set Windows or the app to a virtual output, capture that cable in Ruse, then send Ruse to your speakers. Ruse becomes the only audible copy.')}</small></span>
          </div>
          <div>
            <span className="audio-help-icon"><Volume2 size={16} /></span>
            <span><strong>{t('Monitoring only')}</strong><small>{t('If you intentionally want both paths, keep the route and ignore the warning.')}</small></span>
          </div>
        </div>
        <p className="settings-note">{t('Ruse cannot safely mute the original for you: the capture can follow the same mute. A virtual cable or a different output is the reliable fix.')}</p>
        <div className="modal-actions">
          <button className="tool-button" onClick={() => send('open-sound-settings')}>{t('Open Windows sound settings')}</button>
          <button className="primary-button" onClick={onClose}>{t('Got it')}</button>
        </div>
      </div>
    </Modal>
  );
}

const SHORTCUT_LIST: ReadonlyArray<readonly [string, string]> = [
  [SHORTCUTS.undo, 'Undo'],
  [`${SHORTCUTS.redo} / ${SHORTCUTS.redoAlt}`, 'Redo'],
  [SHORTCUTS.duplicate, 'Duplicate selected node'],
  [SHORTCUTS.search, 'Focus library search'],
  [SHORTCUTS.library, 'Show or hide the library'],
  [SHORTCUTS.save, 'Save preset'],
  [SHORTCUTS.load, 'Load preset'],
  [SHORTCUTS.mixer, 'Show or hide the mixer'],
  [SHORTCUTS.timeline, 'Show the timeline'],
  [SHORTCUTS.diagnostics, 'Show live diagnostics'],
  [SHORTCUTS.librarySections, 'Jump to Sources, Outputs, Inputs, Virtuals or Effects'],
  [`${SHORTCUTS.remove} / ${SHORTCUTS.removeAlt}`, 'Remove selected nodes or cables'],
  [SHORTCUTS.muteSelected, 'Mute selected node'],
  [SHORTCUTS.bypass, 'Bypass effect'],
  [SHORTCUTS.fit, 'Fit graph'],
  [SHORTCUTS.tidy, 'Tidy graph'],
  [SHORTCUTS.resetZoom, 'Reset zoom'],
  [`${SHORTCUTS.zoomIn} / ${SHORTCUTS.zoomOut}`, 'Zoom in or out'],
  [SHORTCUTS.transport, 'Start or stop routing'],
  [SHORTCUTS.timelinePlay, 'Start or stop the timeline'],
  [SHORTCUTS.muteMics, 'Mute every microphone input'],
  [SHORTCUTS.settings, 'Open Settings'],
  [SHORTCUTS.refresh, 'Refresh applications and devices'],
  [SHORTCUTS.escape, 'Cancel a connection or close a menu'],
  ['Ctrl drag', 'Draw a group frame'],
  ['Alt drag frame edge', 'Resize a group frame'],
  ['Middle drag', 'Pan the canvas'],
  [SHORTCUTS.help, 'Open Settings'],
];

const LICENSES: ReadonlyArray<readonly [string, string, string]> = [
  ['OpenAI Whisper', 'MIT', 'Speech recognition code and model weights'],
  ['Whisper.net / whisper.cpp', 'MIT', 'Whisper bindings and native runtime'],
  ['LLamaSharp / llama.cpp', 'MIT', 'Offline translation runtime'],
  ['Qwen2.5 Instruct', 'Apache-2.0', 'Offline translation model weights'],
  ['OwnAudioVst / VST 3 SDK', 'MIT', 'VST3 plugin hosting and native editor windows'],
  ['NAudio', 'MIT', 'Audio capture and WASAPI'],
  ['WebView2', 'Microsoft', 'Embedded browser runtime and SDK'],
  ['React / React DOM / React Flow', 'MIT', 'Web interface'],
  ['Lucide', 'ISC', 'Interface icons'],
];
const SETTINGS_TABS = [
  { id: 'behavior', label: 'Behavior', Icon: SlidersHorizontal },
  { id: 'workspace', label: 'Workspace', Icon: LayoutGrid },
  { id: 'shortcuts', label: 'Shortcuts', Icon: Keyboard },
  { id: 'audio', label: 'Audio', Icon: Headphones },
  { id: 'speech', label: 'Speech & translation', Icon: AudioLines },
  { id: 'stems', label: 'Stems', Icon: Music },
  { id: 'diagnostics', label: 'Info', Icon: Activity },
] as const;

export type SettingsTab = typeof SETTINGS_TABS[number]['id'];
const SETTINGS_TAB_IDS = SETTINGS_TABS.map(({ id }) => id);

export const SettingsDialog = memo(function SettingsDialog({ settings, onChange, onClose, initialTab = 'behavior', outputs, graphOutputs = [], virtualInputs = [], virtualOutputs = [], vstPlugins = [], onFirstRoute, onSendSupportReport }: {
  settings: SettingsModel;
  onChange: (settings: SettingsModel) => void;
  onClose: () => void;
  initialTab?: SettingsTab;
  outputs: CatalogItem[];
  graphOutputs?: CatalogItem[];
  virtualInputs?: CatalogItem[];
  virtualOutputs?: CatalogItem[];
  vstPlugins?: CatalogItem[];
  onFirstRoute?: () => void;
  onSendSupportReport?: () => void;
}) {
  const { t } = useI18n();
  const [tab, setTab] = useState<SettingsTab>(initialTab);
  const [gpuAtOpen] = useState(settings.useGpu);
  const [showToken, setShowToken] = useState(false);
  const [controlToken, setControlToken] = useState('');
  const [glossaryDraft, setGlossaryDraft] = useState(settings.translationGlossary ?? '');
  const updates = useUpdates();
  const updateBusy = updates.state.status === 'checking' || updates.state.status === 'downloading' || updates.state.status === 'applying';
  useEffect(() => {
    const unsubscribe = subscribe((type, payload) => {
      if (type === 'control-token') {
        setControlToken((payload as { token?: string } | null)?.token ?? '');
      }
    });
    send('control-token');
    return unsubscribe;
  }, [settings.controlApiEnabled, settings.controlApiPort]);

  useEffect(() => {
    if (tab === 'audio') send('vst3-scan-if-needed');
  }, [tab]);
  useEffect(() => setTab(initialTab), [initialTab]);
  useEffect(() => setGlossaryDraft(settings.translationGlossary ?? ''), [settings.translationGlossary]);
  const installed = settings.transcriberModels.filter(model => model.installed);
  const selectedModel = installed.some(model => model.id === settings.transcriberModel)
    ? settings.transcriberModel
    : installed[0]?.id ?? '';
  const installedTts = settings.ttsModels.filter(model => model.installed);
  const selectedTts = installedTts.some(model => model.id === settings.ttsModel)
    ? settings.ttsModel
    : installedTts[0]?.id ?? '';
  const installedTranslators = settings.translatorModels.filter(model => model.installed);
  const selectedTranslator = installedTranslators.some(model => model.id === settings.translatorModel)
    ? settings.translatorModel
    : installedTranslators[0]?.id ?? '';
  const closeSettings = () => {
    if (glossaryDraft !== (settings.translationGlossary ?? '')) {
      onChange({ ...settings, translationGlossary: glossaryDraft });
    }
    onClose();
  };

  return (
    <Modal title={t('Settings')} onClose={closeSettings} className="settings-modal" movable>
      <div
        className="settings-tabs"
        role="tablist"
        aria-label={t('Settings sections')}
        onKeyDown={event => {
          const next = nextTabId(SETTINGS_TAB_IDS, tab, event.key);
          if (!next) return;
          event.preventDefault();
          setTab(next);
          document.getElementById(`settings-tab-${next}`)?.focus();
        }}
      >
        {SETTINGS_TABS.map(({ id, label, Icon }) => (
          <button
            key={id}
            id={`settings-tab-${id}`}
            type="button"
            role="tab"
            aria-selected={tab === id}
            aria-controls="settings-panel"
            tabIndex={tab === id ? 0 : -1}
            className={`settings-tab ${tab === id ? 'active' : ''}`}
            onClick={() => setTab(id)}
          >
            <Icon size={14} /> {t(label)}
          </button>
        ))}
      </div>
      <div className="settings-panel" id="settings-panel" role="tabpanel" aria-labelledby={`settings-tab-${tab}`}>
        {tab === 'speech' && (
          <>
            <SettingsSection title="Hardware" summary={settings.useGpu ? 'GPU' : 'CPU'}>
              <ToggleSetting
                label={t('GPU acceleration')}
                description={t('Run speech and translation models on the GPU. Requires a Vulkan-capable driver; falls back to CPU.')}
                checked={settings.useGpu}
                onChange={value => onChange({ ...settings, useGpu: value })}
              />
              <p className="settings-note">
                {settings.gpuAvailable
                  ? t('GPU: {device}', { device: settings.gpuDeviceName ?? 'Vulkan' })
                  : `${t('No Vulkan GPU detected.')}${settings.gpuStatusError ? ` ${settings.gpuStatusError}` : ''}`}
              </p>
              {settings.gpuFallbackReason && (
                <p className="settings-note gpu-restart-note">
                  {t('Last model load fell back to CPU: {reason}', { reason: settings.gpuFallbackReason })}
                </p>
              )}
              {settings.useGpu !== gpuAtOpen && (
                <p className="settings-note gpu-restart-note">
                  {t('You may need to restart Ruse for the GPU change to take effect.')}
                </p>
              )}
            </SettingsSection>
            <SettingsSection
              title="Transcribe speech"
              summary={`${t('{count} installed', { count: settings.installedModelsCount ?? installed.length })} / ${settings.installedModelsSize ?? '0 MB'}`}
            >
              <label className="setting-row">
                <span><strong>{t('Speech latency')}</strong><small>{t('Lower latency commits speech sooner and uses a tighter thread budget.')}</small></span>
                <select value={settings.speechLatencyMode === 'dubbing' ? 'dubbing' : 'balanced'} onChange={event => onChange({ ...settings, speechLatencyMode: event.target.value })}>
                  <option value="balanced">{t('Balanced')}</option>
                  <option value="dubbing">{t('Dubbing (faster)')}</option>
                </select>
              </label>
              <label className="setting-row">
                <span><strong>{t('Default speech model')}</strong><small>{t('Used by new Transcriber nodes; each node can override it.')}</small></span>
                {installed.length > 0
                  ? <select value={selectedModel} onChange={event => onChange({ ...settings, transcriberModel: event.target.value })}>
                      {installed.map(model => <option key={model.id} value={model.id} title={model.name}>{t(model.language)} / {t(model.tier)}</option>)}
                    </select>
                  : <span className="model-missing">{t('No models installed')}</span>}
              </label>
              <div className="settings-section-head">
                <span className="eyebrow">{t('Speech')}</span>
              </div>
              <ModelCatalog
                models={settings.transcriberModels}
                selectedModel={selectedModel}
                download={settings.transcriberDownload}
                onSelectDefault={id => onChange({ ...settings, transcriberModel: id })}
              />
            </SettingsSection>
            <SettingsSection
              title="Translation"
              summary={settings.translationProvider === 'opus'
                ? `${t('{count} installed', { count: settings.installedOpusModelsCount ?? 0 })} / ${settings.installedOpusModelsSize ?? '0 MB'}`
                : `${t('{count} installed', { count: settings.installedTranslatorModelsCount ?? installedTranslators.length })} / ${settings.installedTranslatorModelsSize ?? '0 MB'}`}
            >
              <label className="setting-row">
                <span><strong>{t('Translation engine')}</strong><small>{t('Qwen is flexible and works for any language pair. OPUS-MT is smaller and runs on ONNX Runtime.')}</small></span>
                <select value={settings.translationProvider} onChange={event => onChange({ ...settings, translationProvider: event.target.value })}>
                  <option value="qwen">{t('Qwen (recommended)')}</option>
                  <option value="opus">{t('OPUS-MT (ONNX)')}</option>
                </select>
              </label>
              <label className="setting-row">
                <span><strong>{t('Default translation language')}</strong><small>{t('Used by new Translator nodes; each node can override it.')}</small></span>
                <select value={settings.translatorTarget} onChange={event => onChange({ ...settings, translatorTarget: event.target.value })}>
                  <option value={normalizeLanguage(settings.uiLanguage)}>{t('Auto (my language)')}</option>
                  {TRANSLATION_TARGETS.map(target => <option key={target.code} value={target.code}>{target.label}</option>)}
                </select>
              </label>
              <label className="setting-row setting-row-stack">
                <span><strong>{t('Glossary')}</strong><small>{t('One source=target term per line. Qwen translations preserve these terms.')}</small></span>
                <textarea className="settings-textarea" rows={3} maxLength={4000} disabled={settings.translationProvider === 'opus'} value={glossaryDraft} onChange={event => setGlossaryDraft(event.target.value)} onBlur={() => { if (glossaryDraft !== (settings.translationGlossary ?? '')) onChange({ ...settings, translationGlossary: glossaryDraft }); }} />
              </label>
              <ToggleSetting
                label={t('Translation memory')}
                description={t('Reuse previous translations for identical source text.')}
                checked={settings.translationMemoryEnabled !== false}
                onChange={value => onChange({ ...settings, translationMemoryEnabled: value })}
              />
              {settings.translationProvider === 'qwen' ? (
                <>
                  <label className="setting-row">
                    <span><strong>{t('Default translation model')}</strong><small>{t('Used when the target language is not English.')}</small></span>
                    {installedTranslators.length > 0
                      ? <select value={selectedTranslator} onChange={event => onChange({ ...settings, translatorModel: event.target.value })}>
                          {installedTranslators.map(model => <option key={model.id} value={model.id} title={model.name}>{model.name}</option>)}
                        </select>
                      : <span className="model-missing">{t('No models installed')}</span>}
                  </label>
                  <div className="settings-section-head">
                    <span className="eyebrow">{t('Translation models')}</span>
                  </div>
                  <TranslationModelCatalog
                    models={settings.translatorModels}
                    selectedModel={selectedTranslator}
                    download={settings.translatorDownload}
                    onSelectDefault={id => onChange({ ...settings, translatorModel: id })}
                  />
                </>
              ) : (
                <OpusModelCatalog models={settings.opusModels} download={settings.translatorDownload} />
              )}
            </SettingsSection>
            <SettingsSection
              title="Text to speech"
              summary={`${t('{count} installed', { count: settings.installedTtsModelsCount ?? installedTts.length })} / ${settings.installedTtsModelsSize ?? '0 MB'}`}
            >
              <label className="setting-row">
                <span><strong>{t('Default TTS model')}</strong><small>{t('Used by new Text to speech nodes; each node can use the default.')}</small></span>
                {installedTts.length > 0
                  ? <select value={selectedTts} onChange={event => onChange({ ...settings, ttsModel: event.target.value })}>
                      {installedTts.map(model => <option key={model.id} value={model.id} title={model.name}>{model.name}</option>)}
                    </select>
                  : <span className="model-missing">{t('No models installed')}</span>}
              </label>
              <TtsModelCatalog
                models={settings.ttsModels}
                selectedModel={selectedTts}
                download={settings.ttsDownload}
                onSelectDefault={id => onChange({ ...settings, ttsModel: id })}
              />
            </SettingsSection>
            <SettingsSection
              title="Live speech"
              summary={settings.streamingAsrEnabled ? (settings.voskInstalled ? t('On') : t('No models installed')) : t('Off')}
            >
              <ToggleSetting
                label={t('Low-latency partial transcripts')}
                description={t('Use Vosk for live partial text while Whisper produces the final transcript. English-only experimental model.')}
                checked={settings.streamingAsrEnabled === true}
                onChange={value => onChange({ ...settings, streamingAsrEnabled: value })}
              />
              <p className="settings-note">
                {settings.voskInstalled
                  ? `${t('Vosk English model installed.')} ${settings.voskSize ? `(${settings.voskSize})` : ''}`
                  : t('Install the Vosk English model to enable live partial transcripts.')}
              </p>
              <div className="settings-actions">
                <button className="tool-button" onClick={() => send('vosk-download')} disabled={settings.voskInstalled || settings.voskDownload?.phase === 'downloading'}>
                  <Download size={14} /> {t('Install Vosk model')}
                </button>
                {settings.voskInstalled && <button className="tool-button" onClick={() => send('vosk-delete')}>{t('Delete')}</button>}
              </div>
              {settings.voskDownload && (
                <p className="settings-note">{settings.voskDownload.phase} {settings.voskDownload.percent}% {settings.voskDownload.message}</p>
              )}
            </SettingsSection>
            <SettingsSection
              title="DeepFilterNet (optional)"
              summary={settings.deepFilterNetInstalled ? (settings.deepFilterNetSize || t('Installed')) : t('Not installed')}
            >
              <p className="settings-note">
                {t('Full-band neural speech cleanup for noisy voice routes. Speech only; adds about 40 ms latency.')}
              </p>
              <div className="settings-actions">
                <button
                  className="tool-button"
                  onClick={() => send('deepfilternet-download')}
                  disabled={settings.deepFilterNetInstalled || settings.deepFilterNetDownload?.phase === 'downloading'}
                >
                  <Download size={14} /> {t('Install DeepFilterNet model')}
                </button>
                {settings.deepFilterNetInstalled && (
                  <button className="tool-button" onClick={() => send('deepfilternet-delete')}>{t('Delete')}</button>
                )}
              </div>
              {settings.deepFilterNetDownload && (
                <p className="settings-note">
                  {settings.deepFilterNetDownload.phase} {settings.deepFilterNetDownload.percent}% {settings.deepFilterNetDownload.message}
                </p>
              )}
            </SettingsSection>
          </>
        )}

        {tab === 'stems' && (
          <>
            <SettingsSection
              title="Stem separation"
              summary={(settings.stemModels ?? []).find(model => model.id === settings.stemModel)?.name ?? t('Not installed')}
            >
              <StemModelCatalog
                models={settings.stemModels ?? []}
                selectedModel={settings.stemModel}
                download={settings.stemDownload}
                onSelectDefault={id => onChange({ ...settings, stemModel: id })}
              />
            </SettingsSection>
            <SettingsSection
              title="Stem output"
              summary={`${settings.stemSampleRate ?? 48000} Hz / ${(settings.stemOutputFormat ?? 'wav').toUpperCase()}`}
            >
              <ToggleSetting
                label={t('Also create karaoke')}
                description={t('Adds a Karaoke stem by summing the non-vocal stems.')}
                checked={settings.stemKaraoke === true}
                onChange={value => onChange({ ...settings, stemKaraoke: value })}
              />
              <label className="setting-row">
                <span><strong>{t('Sample rate')}</strong><small>{t('The player resamples to 48 kHz when needed; exporting at 48 kHz avoids that step.')}</small></span>
                <select value={settings.stemSampleRate ?? 48000} onChange={event => onChange({ ...settings, stemSampleRate: Number(event.target.value) })}>
                  <option value={44100}>44.1 kHz</option>
                  <option value={48000}>48 kHz</option>
                </select>
              </label>
              <label className="setting-row">
                <span><strong>{t('Output format')}</strong><small>{t('FLAC is lossless and usually smaller than float WAV.')}</small></span>
                <select value={settings.stemOutputFormat ?? 'wav'} onChange={event => onChange({ ...settings, stemOutputFormat: event.target.value })}>
                  <option value="wav">{t('WAV (32-bit float)')}</option>
                  <option value="flac">{t('FLAC (24-bit)')}</option>
                </select>
              </label>
              <div className="setting-row">
                <span><strong>{t('Stem output folder')}</strong><small>{settings.stemOutputFolder}</small></span>
                <span className="settings-actions">
                  <button className="tool-button" onClick={() => send('stem-choose-folder')}><FolderCog size={12} /> {t('Change folder')}</button>
                  <button className="tool-button" onClick={() => send('stem-open-folder')}><FolderOpen size={12} /> {t('Open folder')}</button>
                  {settings.stemOutputDirectory && (
                    <button className="tool-button" onClick={() => onChange({ ...settings, stemOutputDirectory: '' })}>{t('Use default')}</button>
                  )}
                </span>
              </div>
              <p className="settings-note">{t('The default stem folder is Documents/Ruse/Stems.')}</p>
            </SettingsSection>
          </>
        )}

        {tab === 'behavior' && (
          <>
            <SettingsSection title="Startup">
              <ToggleSetting label={t('Restore last session on launch')} description={t('Reopen the graph that was saved when Ruse last closed.')} checked={settings.autoLoadSession} onChange={value => onChange({ ...settings, autoLoadSession: value })} />
              <ToggleSetting label={t('Start routing on launch')} description={t('Start the restored graph after the workspace finishes loading.')} checked={settings.startRoutingOnLaunch} onChange={value => onChange({ ...settings, startRoutingOnLaunch: value })} />
              <ToggleSetting label={t('Start with Windows')} description={t('Add Ruse to your per-user Windows startup apps.')} checked={settings.startWithWindows} onChange={value => onChange({ ...settings, startWithWindows: value })} />
              <ToggleSetting label={t('Show welcome screen on launch')} description={t('Open the welcome screen with a guided setup shortcut when Ruse starts.')} checked={settings.showWelcomeScreen} onChange={value => onChange({ ...settings, showWelcomeScreen: value })} />
              <ToggleSetting label={t('Close to tray')} description={t('Hide Ruse in the notification area when the window is closed; audio keeps routing.')} checked={settings.minimizeToTray} onChange={value => onChange({ ...settings, minimizeToTray: value })} />
              <ToggleSetting label={t('Minimize to tray')} description={t('Hide the window instead of minimizing it to the taskbar.')} checked={settings.minimizeToTrayOnMinimize} onChange={value => onChange({ ...settings, minimizeToTrayOnMinimize: value })} />
              <ToggleSetting label={t('Start minimized to tray')} description={t('Open Ruse hidden in the notification area. Useful with Start with Windows.')} checked={settings.startMinimized} onChange={value => onChange({ ...settings, startMinimized: value })} />
              <ToggleSetting label={t('Keep app sources connected')} description={t('Reconnect existing app sources automatically when their process restarts. This also enables Auto-add and more frequent app scans.')} checked={settings.followPlayingApps} onChange={value => onChange({ ...settings, followPlayingApps: value })} />
              <ToggleSetting label={t('Restore removed app routes')} description={t('When you add an app again, reconnect the cables it used before you removed it. The effect chain and output must still exist.')} checked={settings.restoreAppRoutes} onChange={value => onChange({ ...settings, restoreAppRoutes: value })} />
              <label className="setting-row"><span><strong>{t('Auto-add new apps to')}</strong><small>{t('Add a source and connect it to this output when an app starts playing.')}</small></span><select disabled={!settings.followPlayingApps} value={settings.followOutputId} onChange={event => onChange({ ...settings, followOutputId: event.target.value })}><option value="">{t('Do not auto-add')}</option>{outputs.map(output => <option key={output.id} value={output.id}>{output.name}</option>)}</select></label>
              {!settings.followPlayingApps && (
                <p className="settings-note">{t('Turn on Keep app sources connected to enable Auto-add new apps.')}</p>
              )}
            </SettingsSection>

            <SettingsSection title="Guided setup" summary={t('Recommended')}>
              <p className="settings-note">{t('Reopen this guide any time from Settings.')}</p>
              <div className="settings-actions">
                <button type="button" className="tool-button" onClick={() => { onFirstRoute?.(); onClose(); }}>{t('Set up my first route')}</button>
              </div>
            </SettingsSection>

            <SettingsSection title="Control API" summary={settings.controlApiEnabled ? t('On') : t('Off')}>
              <ToggleSetting
                label={t('Enable control API')}
                description={t('Allow local apps to control Ruse over HTTP and WebSocket.')}
                checked={settings.controlApiEnabled}
                onChange={value => {
                  setShowToken(false);
                  onChange({ ...settings, controlApiEnabled: value });
                }}
              />
              <label className="setting-row settings-row-tight">
                <span><strong>{t('Port')}</strong><small>{t('0 chooses a free port.')}</small></span>
                <NumberField
                  value={settings.controlApiPort ?? 47100}
                  min={0}
                  max={65535}
                  step={1}
                  disabled={!settings.controlApiEnabled}
                  onChange={value => onChange({ ...settings, controlApiPort: value })}
                  ariaLabel={t('Port')}
                />
              </label>
              {settings.controlApiEnabled && (
                <>
                  <label className="setting-row settings-row-tight">
                    <span><strong>{t('API URL')}</strong></span>
                    <input
                      className="settings-text-field"
                      readOnly
                      value={settings.controlApiUrl ?? ''}
                      onFocus={event => event.currentTarget.select()}
                    />
                  </label>
                  <div className="setting-row settings-row-tight">
                    <span><strong>{t('API token')}</strong></span>
                    <span className="secret-field">
                      <input
                        className="settings-text-field"
                        type={showToken ? 'text' : 'password'}
                        readOnly
                        aria-label={t('API token')}
                        value={controlToken}
                        onFocus={event => event.currentTarget.select()}
                      />
                      <button
                        type="button"
                        className="icon-button compact"
                        title={showToken ? t('Hide token') : t('Show token')}
                        aria-label={showToken ? t('Hide token') : t('Show token')}
                        onClick={() => setShowToken(value => !value)}
                      >
                        {showToken ? <EyeOff size={14} /> : <Eye size={14} />}
                      </button>
                    </span>
                  </div>
                </>
              )}
              <p className="settings-note">{t('Changes restart the control server.')}</p>
            </SettingsSection>

            <SettingsSection title="Help">
              <div className="settings-actions">
                <button className="tool-button" onClick={() => send('show-splash')}>{t('Show welcome screen')}</button>
                <button className="tool-button" onClick={() => send('create-desktop-shortcut')}><MonitorDown size={14} /> {t('Add desktop shortcut')}</button>
                <button className="tool-button" onClick={() => send('open-sound-settings')}>{t('Open Windows sound settings')}</button>
              </div>
              <p className="settings-note">{t('If you hear the same sound twice, the source is already playing on the output device. The warning banner explains how to avoid it.')}</p>
            </SettingsSection>
          </>
        )}

        {tab === 'audio' && (
          <>
            <SettingsSection title="Output safety" summary={settings.clipGuard !== false ? t('On') : t('Off')}>
              <ToggleSetting label={t('Clip guard')} description={t('Reduce peaks and soft-limit the mix before hard clipping.')} checked={settings.clipGuard !== false} onChange={value => onChange({ ...settings, clipGuard: value })} />
              <p className="settings-note">{t('The guard engages briefly on loud transients; a GUARD badge appears on the affected output.')}</p>
            </SettingsSection>

            <SettingsSection title="Timeline bounce" summary={t('Offline')}>
              <label className="setting-row">
                <span><strong>{t('Bounce output')}</strong><small>{t('Render the graph through this output when bouncing or freezing the timeline. Its volume, mute and group state are applied.')}</small></span>
                <select value={settings.timelineBounceOutputId} onChange={event => onChange({ ...settings, timelineBounceOutputId: event.target.value })}>
                  <option value="">{t('First device output')}</option>
                  {settings.timelineBounceOutputId && !graphOutputs.some(output => output.id === settings.timelineBounceOutputId) && (
                    <option value={settings.timelineBounceOutputId}>{t('Unavailable on this canvas (uses first output)')}</option>
                  )}
                  {graphOutputs.map(output => <option key={output.id} value={output.id}>{output.name}</option>)}
                </select>
              </label>
              <label className="setting-row">
                <span><strong>{t('Tail seconds')}</strong><small>{t('Extra time rendered after the last clip so reverb and delay tails finish.')}</small></span>
                <NumberField value={settings.timelineBounceTailSeconds} min={0} max={30} step={1} onChange={value => onChange({ ...settings, timelineBounceTailSeconds: value })} ariaLabel={t('Tail seconds')} />
              </label>
            </SettingsSection>

            <AudioEngineSettings settings={settings} onChange={onChange} />

            <SettingsSection
              title="Virtual buses"
              summary={virtualInputs.length + virtualOutputs.length > 0 ? `${virtualInputs.length} in / ${virtualOutputs.length} out` : t('Recommended')}
            >
              <p className="settings-note">{t('Virtual buses carry audio between apps without a physical cable. Send Ruse to a virtual output and capture its matching input in another app, or capture a virtual input to bring another app\'s audio into Ruse.')}</p>
              <div className="virtual-bus-grid">
                <div className="virtual-bus-column">
                  <div className="virtual-bus-heading"><Cable size={13} /> {t('Virtual inputs')}</div>
                  {virtualInputs.length > 0 ? (
                    <ul className="virtual-bus-list">
                      {virtualInputs.map(item => (
                        <li key={item.id}>
                          <strong title={item.name}>{item.name}</strong>
                          <small>{item.provider || item.subtitle}</small>
                        </li>
                      ))}
                    </ul>
                  ) : <p className="virtual-bus-empty">{t('None detected')}</p>}
                </div>
                <div className="virtual-bus-column">
                  <div className="virtual-bus-heading"><Cable size={13} /> {t('Virtual outputs')}</div>
                  {virtualOutputs.length > 0 ? (
                    <ul className="virtual-bus-list">
                      {virtualOutputs.map(item => (
                        <li key={item.id}>
                          <strong title={item.name}>{item.name}</strong>
                          <small>{item.provider || item.subtitle}</small>
                        </li>
                      ))}
                    </ul>
                  ) : <p className="virtual-bus-empty">{t('None detected')}</p>}
                </div>
              </div>
              {(virtualInputs.length === 0 || virtualOutputs.length === 0) && (
                <div className="virtual-bus-recommend">
                  <strong>{t('Install a virtual bus')}</strong>
                  <p>{t('Install a virtual audio device to use these routes. VB-CABLE is free donationware from VB-Audio; VoiceMeeter adds multiple buses. Third-party drivers are not bundled with Ruse.')}</p>
                  <div className="virtual-bus-links">
                    <span><strong>VB-CABLE</strong><code>vb-audio.com/Cable</code></span>
                    <span><strong>VoiceMeeter</strong><code>vb-audio.com/Voicemeeter</code></span>
                  </div>
                </div>
              )}
              <div className="settings-actions">
                <button className="tool-button" onClick={() => send('refresh')}><RefreshCw size={14} /> {t('Refresh devices')}</button>
              </div>
            </SettingsSection>

            <SettingsSection
              title={`${t('MIDI input')} (${t('Experimental')})`}
              summary={settings.midiEnabled ? (settings.midiOpen ? t('On') : t('Off')) : t('Off')}
            >
              <ToggleSetting label={t('Enable MIDI input')} description={t('Listen for notes and control changes from a MIDI device.')} checked={settings.midiEnabled === true} onChange={value => onChange({ ...settings, midiEnabled: value })} />
              <label className="setting-row settings-row-tight">
                <span><strong>{t('Device')}</strong><small>{t('Use CC messages or note on/off to control effect parameters.')}</small></span>
                <select disabled={!settings.midiEnabled} value={settings.midiInputDevice ?? ''} onChange={event => onChange({ ...settings, midiInputDevice: event.target.value })}>
                  <option value="">{t('No MIDI device')}</option>
                  {(settings.midiInputs ?? []).map(input => <option key={input.name} value={input.name}>{input.name}</option>)}
                </select>
              </label>
              <label className="setting-row settings-row-tight">
                <span><strong>{t('Transport input')}</strong><small>{t('Optional second port for MCU buttons. On multi-port controllers this is often MIDIIN2.')}</small></span>
                <select disabled={!settings.midiEnabled} value={settings.midiTransportInputDevice ?? ''} onChange={event => onChange({ ...settings, midiTransportInputDevice: event.target.value })}>
                  <option value="">{t('Same as device')}</option>
                  {(settings.midiInputs ?? []).map(input => <option key={input.name} value={input.name}>{input.name}</option>)}
                </select>
              </label>
              <label className="setting-row settings-row-tight">
                <span><strong>{t('Output device')}</strong><small>{t('Sends transport LED feedback to the controller.')}</small></span>
                <select disabled={!settings.midiEnabled} value={settings.midiOutputDevice ?? ''} onChange={event => onChange({ ...settings, midiOutputDevice: event.target.value })}>
                  <option value="">{t('None')}</option>
                  {(settings.midiOutputs ?? []).map(output => <option key={output.name} value={output.name}>{output.name}</option>)}
                </select>
              </label>
              <p className="settings-note settings-note-stack">
                {settings.midiEnabled
                  ? (settings.midiOpen ? t('MIDI input is open.') : (settings.midiError ?? t('No MIDI input is open.')))
                  : t('MIDI is disabled.')}
                {settings.midiEnabled &&
                 settings.midiTransportInputDevice &&
                 settings.midiTransportInputDevice !== settings.midiInputDevice ? (
                  <>
                    <br />
                    {settings.midiTransportOpen
                      ? t('Transport input is open.')
                      : (settings.midiTransportError ?? t('Transport input is not open.'))}
                  </>
                ) : null}
                <br />
                {t('Click the MIDI badge on an effect parameter, then move a control or press a note to bind it.')}
                {settings.midiOutputDevice && settings.midiOutputError ? <><br />{settings.midiOutputError}</> : null}
              </p>
              <div className="settings-actions"><button className="tool-button" onClick={() => send('midi-refresh')}>{t('Refresh MIDI devices')}</button></div>

              <div className="midi-transport">
                <div className="midi-transport-head">
                  <strong>{t('MIDI transport')}</strong>
                  <button className="tool-button" onClick={() => send('midi-transport-preset')}>{t('MCU preset')}</button>
                </div>
                <p className="settings-note">{t('Transport bindings are global.')}</p>
                <div className="midi-transport-grid">
                  {(settings.midiTransportActions ?? []).map(item => (
                    <div className="midi-transport-row" key={item.action}>
                      <span>{item.action === 'play-pause' ? `${t('Play')} / ${t('Pause')}` : t(midiTransportLabel(item.action))}</span>
                      <code>{item.binding || '—'}</code>
                      {item.learning
                        ? <>
                            <em>{t('Listening')}</em>
                            <button className="small-button" onClick={() => send('midi-unbind-transport', { action: item.action })}>{t('Cancel')}</button>
                          </>
                        : <button className="small-button" onClick={() => send('midi-learn-transport', { action: item.action })}>{t('Learn MIDI')}</button>}
                      {!item.learning && item.binding && (
                        <button className="small-button" onClick={() => send('midi-unbind-transport', { action: item.action })}>{t('Clear')}</button>
                      )}
                    </div>
                  ))}
                </div>
              </div>
            </SettingsSection>

            <SettingsSection title="VST3 plugins" summary={t('{count} installed', { count: vstPlugins.length })}>
              <ToggleSetting
                label={t('Isolate VST3 plugins')}
                description={t('Run each VST3 in a separate process so a crashing plugin cannot close Ruse. New VST3 nodes use this setting.')}
                checked={settings.isolateVst3 !== false}
                onChange={value => onChange({ ...settings, isolateVst3: value })}
              />
              <div className="settings-actions">
                <button className="tool-button" onClick={() => send('vst3-rescan')}><FolderOpen size={14} /> {t('Rescan VST3 plugins')}</button>
              </div>
              <div className="vst-plugin-list">
                {vstPlugins.length === 0
                  ? <p className="settings-note">{t('No VST3 effects found.')}</p>
                  : vstPlugins.map(plugin => (
                    <div key={plugin.id} title={plugin.details ?? plugin.name}>
                      <strong>{plugin.name}</strong>
                      <small>{plugin.subtitle}</small>
                    </div>
                  ))}
              </div>
            </SettingsSection>
          </>
        )}

        {tab === 'workspace' && (
          <>
            <SettingsSection title="Interface" summary={
              settings.theme === 'dark' ? t('Dark')
                : settings.theme === 'light' ? t('Light')
                : THEME_OPTIONS.find(option => option.id === settings.theme)?.label ?? 'Dark'
            }>
              <div className="setting-row theme-picker">
                <span><strong>{t('Theme')}</strong><small>{t('Choose the workspace colour scheme.')}</small></span>
                <div className="theme-grid" role="radiogroup" aria-label={t('Theme')}>
                  {THEME_OPTIONS.map(option => {
                    const selected = (settings.theme || 'dark') === option.id;
                    const label = option.id === 'dark' ? t('Dark') : option.id === 'light' ? t('Light') : option.label;
                    return (
                      <button
                        key={option.id}
                        type="button"
                        role="radio"
                        aria-checked={selected}
                        className={`theme-choice ${selected ? 'active' : ''}`}
                        onClick={() => onChange({ ...settings, theme: option.id })}
                      >
                        <span className="theme-chip" style={{ background: option.chip }} aria-hidden="true" />
                        <span>{label}</span>
                        {selected && <Check size={11} aria-hidden="true" />}
                      </button>
                    );
                  })}
                </div>
              </div>
              <label className="setting-row">
                <span><strong>{t('Language')}</strong><small>{t('Interface language. Audio status and device names stay in English.')}</small></span>
                <select value={normalizeLanguage(settings.uiLanguage)} onChange={event => onChange({ ...settings, uiLanguage: event.target.value })}>
                  {LANGUAGES.map(language => <option key={language.id} value={language.id}>{language.label}</option>)}
                </select>
              </label>
              <label className="setting-row">
                <span><strong>{t('Interface scale')}</strong><small>{t('Scale the interface without changing audio settings.')}</small></span>
                <select value={settings.uiScale} onChange={event => onChange({ ...settings, uiScale: Number(event.target.value) })}>
                  {UI_SCALE_OPTIONS.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}
                </select>
              </label>
              <label className="setting-row">
                <span><strong>{t('Motion')}</strong><small>{t('Use the Windows animation setting, or override it for Ruse only.')}</small></span>
                <select value={settings.motionMode ?? 'system'} onChange={event => onChange({ ...settings, motionMode: event.target.value as SettingsModel['motionMode'] })}>
                  <option value="system">{t('Follow Windows')}</option>
                  <option value="reduced">{t('Reduce motion')}</option>
                  <option value="full">{t('Full motion')}</option>
                </select>
              </label>
            </SettingsSection>
            <SettingsSection title="Visual feedback">
              <ToggleSetting label={t('Signal glow')} description={t('Glow active nodes and matching library items while sound is flowing.')} checked={settings.signalGlow} onChange={value => onChange({ ...settings, signalGlow: value })} />
              <ToggleSetting label={t('Cable animation')} description={t('Show small packets moving along cables that carry signal.')} checked={settings.cableAnimation} onChange={value => onChange({ ...settings, cableAnimation: value })} />
              <ToggleSetting label={t('Cable physics')} description={t('Let cables sag and spring when nodes move. This costs extra CPU on large graphs.')} checked={settings.cablePhysics} onChange={value => onChange({ ...settings, cablePhysics: value })} />
              <ToggleSetting label={t('Canvas shadows')} description={t('Draw soft shadows under nodes and canvas panels. Turn off on large graphs if dragging feels slow.')} checked={settings.canvasShadows} onChange={value => onChange({ ...settings, canvasShadows: value })} />
              <ToggleSetting label={t('Cable glow')} description={t('Draw a glow around native and selected cables. Turn off to reduce repaint cost.')} checked={settings.cableGlow} onChange={value => onChange({ ...settings, cableGlow: value })} />
              <ToggleSetting label={t('Animate active connectors')} description={t('Pulse the input and output dots on nodes while signal is flowing.')} checked={settings.connectorAnimation} onChange={value => onChange({ ...settings, connectorAnimation: value })} />
              <ToggleSetting label={t('Highlight cables on hover')} description={t('Brighten a cable when the pointer moves over it.')} checked={settings.highlightCableOnHover} onChange={value => onChange({ ...settings, highlightCableOnHover: value })} />
              <ToggleSetting label={t('Highlight muted nodes')} description={t('Use a red outline when a node is muted.')} checked={settings.highlightMutedNodes} onChange={value => onChange({ ...settings, highlightMutedNodes: value })} />
              <p className="settings-note">{t('On large graphs, turning off shadows, cable glow and cable physics gives the smoothest dragging.')}</p>
            </SettingsSection>
            <SettingsSection title="Navigation">
              <ToggleSetting label={t('Snap to grid')} description={t('Align dragged nodes to the 20 px canvas grid.')} checked={settings.snapToGrid} onChange={value => onChange({ ...settings, snapToGrid: value })} />
              <label className="setting-row"><span><strong>{t('Mini-map')}</strong><small>{t('Show the overview only when part of the graph is off-screen.')}</small></span><select value={settings.minimapMode === 0 ? 2 : settings.minimapMode} onChange={event => onChange({ ...settings, minimapMode: Number(event.target.value) })}><option value={2}>{t('When needed')}</option><option value={1}>{t('Never')}</option></select></label>
            </SettingsSection>
          </>
        )}

        {tab === 'shortcuts' && (
          <SettingsSection title="Keyboard shortcuts" summary={SHORTCUT_LIST.length}>
            <div className="shortcut-list settings-shortcut-list">
              {SHORTCUT_LIST.map(([key, description]) => <div key={key}><kbd>{key}</kbd><span>{t(description)}</span></div>)}
            </div>
            <p className="settings-note">{t("Drag from a node's OUT port to another node's IN port. Drop an effect or saved chain directly on a cable to insert it inline. Double-click a node's name to rename it.")}</p>
          </SettingsSection>
        )}

        {tab === 'diagnostics' && (
          <>
            <SettingsSection title="Diagnostics" summary={settings.showDiagnostics ? t('On') : t('Off')}>
              <ToggleSetting
                label={t('Show live diagnostics')}
                description={t('Overlay audio buffers, delays, CPU/GPU use, frame timing and engine cost while Ruse runs.')}
                checked={settings.showDiagnostics}
                onChange={value => onChange({ ...settings, showDiagnostics: value })}
              />
              <div className="settings-actions">
                <button className="tool-button" onClick={() => send('copy-diagnostics')}><Copy size={14} /> {t('Copy diagnostics')}</button>
                <button className="tool-button" onClick={() => send('open-log')}><FileText size={14} /> {t('Open log')}</button>
              </div>
              <p className="settings-note">{t('Full diagnostics are copied while live diagnostics is on; otherwise a basic summary is copied.')}</p>
            </SettingsSection>
            <SettingsSection title="System" summary={settings.appVersion}>
              <dl className="diagnostics-grid">
                <div><dt>Ruse</dt><dd>{settings.appVersion ?? t('unknown')}</dd></div>
                <div><dt>.NET</dt><dd>{settings.dotNetVersion ?? t('unknown')}</dd></div>
                <div><dt>WebView2</dt><dd>{settings.webView2Version ?? t('unknown')}</dd></div>
                <div><dt>{t('WPF render tier')}</dt><dd>{settings.renderTier ?? 0}</dd></div>
                <div><dt>{t('Models')}</dt><dd>{settings.installedModelsCount ?? 0} / {settings.installedModelsSize ?? '0 MB'}</dd></div>
                <div className="wide settings-path">
                  <dt>{t('Data folder')}</dt>
                  <dd>
                    <span title={settings.dataFolder}>{settings.dataFolder || '-'}</span>
                    <button className="tool-button" disabled={!settings.dataFolder} title={t('Open folder')} aria-label={`${t('Open folder')}: ${t('Data folder')}`} onClick={() => send('open-data-folder')}><FolderOpen size={12} /></button>
                    <button className="tool-button" disabled={!settings.dataFolder} title={t('Copy path')} aria-label={`${t('Copy path')}: ${t('Data folder')}`} onClick={() => void navigator.clipboard?.writeText(settings.dataFolder ?? '')}><Copy size={12} /></button>
                    <button className="tool-button" disabled={!settings.dataFolder} title={t('Change folder')} aria-label={`${t('Change folder')}: ${t('Data folder')}`} onClick={() => send('choose-storage-folder', { kind: 'data' })}><FolderCog size={12} /></button>
                  </dd>
                </div>
                <div className="wide settings-path">
                  <dt>{t('Models folder')}</dt>
                  <dd>
                    <span title={settings.modelsFolder}>{settings.modelsFolder || '-'}</span>
                    <button className="tool-button" disabled={!settings.modelsFolder} title={t('Open folder')} aria-label={`${t('Open folder')}: ${t('Models folder')}`} onClick={() => send('open-models-folder')}><FolderOpen size={12} /></button>
                    <button className="tool-button" disabled={!settings.modelsFolder} title={t('Copy path')} aria-label={`${t('Copy path')}: ${t('Models folder')}`} onClick={() => void navigator.clipboard?.writeText(settings.modelsFolder ?? '')}><Copy size={12} /></button>
                    <button className="tool-button" disabled={!settings.modelsFolder} title={t('Change folder')} aria-label={`${t('Change folder')}: ${t('Models folder')}`} onClick={() => send('choose-storage-folder', { kind: 'models' })}><FolderCog size={12} /></button>
                  </dd>
                </div>
                <div className="wide settings-path">
                  <dt>{t('User folder')}</dt>
                  <dd>
                    <span title={settings.userFolder}>{settings.userFolder || '-'}</span>
                    <button className="tool-button" disabled={!settings.userFolder} title={t('Open folder')} aria-label={`${t('Open folder')}: ${t('User folder')}`} onClick={() => send('open-user-folder')}><FolderOpen size={12} /></button>
                    <button className="tool-button" disabled={!settings.userFolder} title={t('Copy path')} aria-label={`${t('Copy path')}: ${t('User folder')}`} onClick={() => void navigator.clipboard?.writeText(settings.userFolder ?? '')}><Copy size={12} /></button>
                    <button className="tool-button" disabled={!settings.userFolder} title={t('Change folder')} aria-label={`${t('Change folder')}: ${t('User folder')}`} onClick={() => send('choose-storage-folder', { kind: 'user' })}><FolderCog size={12} /></button>
                  </dd>
                </div>
              </dl>
              {settings.storageWarning && <p className="settings-note storage-warning">{settings.storageWarning}</p>}
              {settings.storageRestartRequired && <p className="settings-note">{t('Restart Ruse to use the new folder locations.')}</p>}
            </SettingsSection>
            <SettingsSection title="Updates" summary={updates.state.latestVersion ? `v${updates.state.latestVersion}` : undefined}>
              <div className="update-summary">
                <span><strong>{t('Current version')}</strong><small>{settings.appVersion || updates.state.currentVersion || t('unknown')}</small></span>
                <button className="tool-button" onClick={updates.check} disabled={updateBusy}>
                  <RefreshCw size={14} /> {t('Check for updates')}
                </button>
              </div>
              <ToggleSetting
                label={t('Check for updates automatically')}
                description={t('Check GitHub for a new release on startup and periodically while Ruse is running.')}
                checked={settings.updateAutoCheck}
                onChange={value => onChange({ ...settings, updateAutoCheck: value })}
              />
              <label className="setting-row">
                <span><strong>{t('Check frequency')}</strong><small>{t('How often to check when automatic updates are enabled.')}</small></span>
                <select
                  disabled={!settings.updateAutoCheck}
                  value={settings.updateCheckIntervalDays ?? 1}
                  onChange={event => onChange({ ...settings, updateCheckIntervalDays: Number(event.target.value) })}
                >
                  <option value={1}>{t('Every day')}</option>
                  <option value={7}>{t('Every 7 days')}</option>
                  <option value={30}>{t('Every 30 days')}</option>
                </select>
              </label>
              {updates.state.status === 'checking' && (
                <>
                  <p className="settings-note">{t('Checking for updates…')}</p>
                  <div className="update-progress indeterminate"><span /></div>
                </>
              )}
              {updates.state.status === 'current' && (
                <p className="settings-note">{t('Ruse is up to date.')}</p>
              )}
              {updates.state.status === 'available' && (
                <>
                  <p className="settings-note">{t('Version {version} is available.', { version: updates.state.latestVersion ?? '' })}</p>
                  {updates.state.notes && (
                    <>
                      <p className="settings-note settings-note-stack">{t('Release notes')}</p>
                      <div className="update-notes">{updates.state.notes}</div>
                    </>
                  )}
                  <div className="settings-actions">
                    <button className="primary-button" onClick={updates.download}><Download size={14} /> {t('Download update')}</button>
                  </div>
                </>
              )}
              {updates.state.status === 'downloading' && (
                <>
                  <p className="settings-note">{t('Downloading update… {percent}%', { percent: Math.round((updates.state.progress ?? 0) * 100) })}</p>
                  <div className="update-progress"><span style={{ width: `${Math.round((updates.state.progress ?? 0) * 100)}%` }} /></div>
                  <p className="settings-note settings-note-stack">{formatBytes(updates.state.downloadedBytes)} / {formatBytes(updates.state.totalBytes)}</p>
                </>
              )}
              {(updates.state.status === 'ready' || updates.state.status === 'applying') && (
                <>
                  <p className="settings-note">{t('The update is verified and ready. Ruse will restart to finish.')}</p>
                  {updates.state.status === 'applying' && <div className="update-progress indeterminate"><span /></div>}
                  {updates.state.status === 'ready' && (
                    <div className="settings-actions">
                      <button className="primary-button" onClick={updates.apply}><RefreshCw size={14} /> {t('Restart and update')}</button>
                    </div>
                  )}
                </>
              )}
              {updates.state.error && <p className="settings-note update-error">{t('Update failed: {message}', { message: updates.state.error })}</p>}
              <p className="settings-note">{t('Updates are downloaded from the official GitHub release page and verified with SHA-256 before installing.')}</p>
            </SettingsSection>
            <SettingsSection title="Support">
              <p className="settings-note">{t('Reports are sent to the Ruse developer. No report is sent automatically.')}</p>
              <div className="settings-actions">
                <button className="primary-button" onClick={onSendSupportReport} disabled={!onSendSupportReport}>
                  <Upload size={14} /> {t('Send bug report')}
                </button>
                <button className="tool-button" onClick={() => send('export-support-bundle')}><Download size={14} /> {t('Export support bundle')}</button>
                <button className="tool-button" onClick={() => send('open-support-folder')}><FolderOpen size={14} /> {t('Open support folder')}</button>
              </div>
            </SettingsSection>
            <SettingsSection title="Data folders">
              <div className="settings-actions">
                <button className="tool-button" onClick={() => send('open-data-folder')}><FolderOpen size={14} /> {t('Open data folder')}</button>
                <button className="tool-button" onClick={() => send('open-models-folder')}><FolderOpen size={14} /> {t('Open models folder')}</button>
                <button className="tool-button" onClick={() => send('open-user-folder')}><FolderOpen size={14} /> {t('Open user folder')}</button>
              </div>
            </SettingsSection>
            <SettingsSection title="Licences" summary={LICENSES.length}>
              <div className="license-list">
                {LICENSES.map(([name, licence, detail]) => (
                  <div key={name}><strong>{name}</strong><span>{licence}</span><small>{t(detail)}</small></div>
                ))}
              </div>
              <p className="settings-note">{t('OpenAI Whisper code and model weights are released under the MIT licence. Third-party notices are included with the app.')}</p>
            </SettingsSection>
          </>
        )}
      </div>
      <div className="modal-actions"><button className="primary-button" onClick={onClose}>{t('Done')}</button></div>
    </Modal>
  );
});
