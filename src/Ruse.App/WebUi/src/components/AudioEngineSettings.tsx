import type { ReactNode } from 'react';
import { ChevronRight, Gauge, SlidersHorizontal, Zap } from './icons';
import { useAudioOptimizer } from '../audioOptimizer';
import { useI18n } from '../i18n';
import type { SettingsModel } from '../types';
import AudioLatencySummary from './AudioLatencySummary';
import NumberField from './NumberField';
import { SettingsSection, ToggleSetting } from './SettingsControls';

type AudioProfile = 'automatic' | 'low' | 'custom';

function formatMs(value: number): string {
  return `${Number.isInteger(value) ? value : value.toFixed(1)} ms`;
}

function ProfileCard({ selected, icon, title, badge, description, onSelect }: {
  selected: boolean;
  icon: ReactNode;
  title: string;
  badge?: string;
  description: string;
  onSelect: () => void;
}) {
  return (
    <button
      type="button"
      aria-pressed={selected}
      className={`audio-profile-card${selected ? ' selected' : ''}`}
      onClick={onSelect}
    >
      <span className="audio-profile-head">
        {icon}
        <strong>{title}</strong>
        {badge && <span className="audio-profile-badge">{badge}</span>}
      </span>
      <span className="audio-profile-description">{description}</span>
    </button>
  );
}

export default function AudioEngineSettings({ settings, onChange }: {
  settings: SettingsModel;
  onChange: (settings: SettingsModel) => void;
}) {
  const { t } = useI18n();
  const optimizer = useAudioOptimizer();
  const optimizerBusy = optimizer.state.status === 'running';
  const audioAuto = settings.audioAutoMode !== false;
  const lowLatency = !audioAuto && settings.lowLatencyMode === true;
  const profile: AudioProfile = audioAuto ? 'automatic' : lowLatency ? 'low' : 'custom';
  const profileLabel = profile === 'automatic'
    ? t('Automatic')
    : profile === 'low'
      ? t('Low latency')
      : t('Custom');
  const directMaster = !audioAuto && settings.directMasterOutput === true;
  const directEffective = lowLatency || directMaster;
  const exclusive = settings.exclusiveOutput === true;
  const timingLocked = profile !== 'custom';
  const captureLocked = lowLatency;
  const blockMs = lowLatency ? 2.5 : audioAuto ? 5 : settings.audioBlockSizeMs ?? 5;
  const queueMs = lowLatency
    ? 2.5
    : audioAuto
      ? 10
      : settings.engineCushionMode === 'manual'
        ? Math.max(blockMs, settings.engineCushionManualMs ?? 10)
        : blockMs * 2;
  const bufferMode = settings.outputBufferMode;
  const bufferValue = audioAuto
    ? 'balanced'
    : lowLatency
      ? 'low'
      : bufferMode === 'low' || bufferMode === 'safe' || bufferMode === 'manual'
        ? bufferMode
        : 'balanced';
  const cushionValue = settings.engineCushionMode === 'manual' ? 'manual' : 'auto';
  const captureMode = settings.captureBufferMode === 'manual' ? 'manual' : 'auto';
  const advancedSummary =
    `${formatMs(blockMs)} · ${directEffective ? t('Direct output') : t('Shared')}` +
    (exclusive ? ` · ${t('Exclusive')}` : '');

  const selectProfile = (next: AudioProfile) => {
    if (next === 'automatic') {
      onChange({ ...settings, audioAutoMode: true, lowLatencyMode: false });
    } else if (next === 'low') {
      onChange({
        ...settings,
        audioAutoMode: false,
        lowLatencyMode: true,
        directMasterOutput: true,
      });
    } else {
      onChange({
        ...settings,
        audioAutoMode: false,
        lowLatencyMode: false,
        directMasterOutput: lowLatency || settings.directMasterOutput === true,
      });
    }
  };

  return (
    <SettingsSection title="Audio engine" summary={profileLabel}>
      <p className="settings-note settings-note-stack">
        {t('Choose how Ruse should balance delay and stability. Automatic is the best starting point.')}
      </p>

      <div className="audio-profile-grid" role="group" aria-label={t('Audio profile')}>
        <ProfileCard
          selected={profile === 'automatic'}
          icon={<Gauge size={15} />}
          title={t('Automatic')}
          badge={t('Recommended')}
          description={t('Balanced 5 ms processing and a 10 ms render queue. Best for most systems.')}
          onSelect={() => selectProfile('automatic')}
        />
        <ProfileCard
          selected={profile === 'low'}
          icon={<Zap size={15} />}
          title={t('Low latency')}
          description={t('2.5 ms processing and direct device output. Lower delay, more sensitive to CPU load.')}
          onSelect={() => selectProfile('low')}
        />
        <ProfileCard
          selected={profile === 'custom'}
          icon={<SlidersHorizontal size={15} />}
          title={t('Custom')}
          description={t('Edit timing and device options yourself.')}
          onSelect={() => selectProfile('custom')}
        />
      </div>

      <div className="audio-optimizer">
        <div className="audio-optimizer-copy">
          <strong>{t('Not sure which to choose?')}</strong>
          <small>{t('Run a quiet 20–30 second test on the default Windows output and apply the most stable profile. Routing pauses and resumes automatically.')}</small>
        </div>
        <button type="button" className="tool-button audio-optimizer-button" onClick={optimizer.run} disabled={optimizerBusy}>
          <Gauge /> {optimizerBusy ? t('Testing audio...') : t('Test and apply')}
        </button>
      </div>
      {optimizerBusy && (
        <>
          <p className="settings-note" aria-live="polite">{optimizer.state.message || t('Testing audio...')}</p>
          <div className="update-progress"><span style={{ width: `${Math.round((optimizer.state.progress ?? 0) * 100)}%` }} /></div>
        </>
      )}
      {optimizer.state.status === 'done' && optimizer.state.result && (
        <p className="settings-note settings-note-stack">
          {optimizer.state.message}{' '}
          {t('Measured maximum latency: {ms} ms.', { ms: optimizer.state.result.maxLatencyMs.toFixed(1) })}
          {!optimizer.state.result.clean && optimizer.state.result.underruns > 0 &&
            ` ${t('Underruns during test: {count}.', { count: optimizer.state.result.underruns })}`}
        </p>
      )}
      {optimizer.state.status === 'error' && (
        <p className="settings-note update-error">{optimizer.state.error ?? optimizer.state.message}</p>
      )}

      <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Latency overview')}</span></div>
      <div className="audio-readout-card">
        <AudioLatencySummary
          settings={settings}
          onEnableLive={() => onChange({ ...settings, showDiagnostics: true })}
        />
      </div>

      <details className="audio-advanced">
        <summary className="audio-advanced-summary">
          <ChevronRight className="settings-collapse-chevron" />
          <span className="eyebrow">{t('Advanced audio settings')}</span>
          <span className="settings-summary">{advancedSummary}</span>
        </summary>
        <div className="audio-advanced-body">
          <p className="settings-note">
            {t('Only change these if you know your device. The profile above keeps the safe defaults.')}
          </p>
          {timingLocked && (
            <p className="settings-note settings-warning">
              {t('Timing is managed by {profile}. Switch to Custom to edit it.', { profile: profileLabel })}
            </p>
          )}

          <div className="settings-section-head"><span className="eyebrow">{t('Device mode')}</span></div>
          <ToggleSetting
            label={t('Exclusive output')}
            description={t('Give Ruse sole access to each output device. Other applications and system sounds may stop playing. Falls back to shared mode when exclusive access is unavailable. Takes effect the next time routing starts.')}
            checked={exclusive}
            onChange={value => onChange({ ...settings, exclusiveOutput: value })}
          />
          {exclusive && (
            <label className="setting-row">
              <span>
                <strong>{t('Exclusive safety margin')}</strong>
                <small>{t('Extra buffer above two device periods in exclusive mode (0-10 ms). Zero is the lowest latency and the least tolerant of scheduling delays.')}</small>
              </span>
              <NumberField
                value={settings.exclusiveSafetyMarginMs ?? 2}
                min={0}
                max={10}
                step={1}
                onChange={value => onChange({ ...settings, exclusiveSafetyMarginMs: value })}
                ariaLabel={t('Exclusive safety margin')}
              />
            </label>
          )}
          <ToggleSetting
            label={t('Windows low-latency shared output')}
            description={t('Use WASAPI shared-mode low latency when the driver supports it. Applies to shared output only; exclusive output uses its own path. Takes effect the next time routing starts.')}
            checked={!exclusive && settings.lowLatencyWasapi !== false}
            disabled={exclusive}
            onChange={value => onChange({ ...settings, lowLatencyWasapi: value })}
          />
          <ToggleSetting
            label={t('Raw WASAPI output')}
            description={t('Bypass Windows audio enhancements for the output stream. Falls back to normal output if the device rejects raw mode. Takes effect the next time routing starts.')}
            checked={!exclusive && settings.rawWasapiOutput === true}
            disabled={exclusive}
            onChange={value => onChange({ ...settings, rawWasapiOutput: value })}
          />
          <ToggleSetting
            label={t('TPDF dither (16-bit output)')}
            description={t('Add triangular dither before 16-bit output. Ignored on float and 24-bit endpoints. Off by default.')}
            checked={settings.outputDither === true}
            onChange={value => onChange({ ...settings, outputDither: value })}
          />
          {exclusive && (
            <p className="settings-note settings-note-stack">
              {t('Exclusive output overrides shared low-latency and raw output.')}
            </p>
          )}
          <ToggleSetting
            label={t('Prefer native passthrough')}
            description={t('Send an eligible route directly to its output device, bypassing the graph. Ruse applies this per cable and turns it off automatically when a route is no longer native-safe.')}
            checked={settings.preferNativePassthrough !== false}
            onChange={value => onChange({ ...settings, preferNativePassthrough: value })}
          />

          <label className="setting-row">
            <span>
              <strong>{t('Graph sample rate')}</strong>
              <small>{t('Auto follows the primary output device. Changing this rebuilds the graph; an active timeline stays at its project rate.')}</small>
            </span>
            <select
              value={settings.graphSampleRate ?? 'auto'}
              onChange={event => onChange({ ...settings, graphSampleRate: event.target.value })}
            >
              <option value="auto">{t('Auto (follow output)')}</option>
              <option value="44100">44.1 kHz</option>
              <option value="48000">48 kHz</option>
              <option value="96000">96 kHz</option>
            </select>
          </label>

          <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Direct output')}</span></div>
          <ToggleSetting
            label={t('Direct master output')}
            description={t('Send the primary graph output straight to the device. Only the first device output uses this path; recorders follow the direct clock automatically.')}
            checked={directEffective}
            disabled={profile !== 'custom'}
            onChange={value => onChange({ ...settings, directMasterOutput: value })}
          />
          <p className="settings-note settings-note-stack">
            {profile === 'low'
              ? t('Direct output is always on in Low latency.')
              : profile === 'automatic'
                ? t('Automatic chooses direct output itself.')
                : t('Recorders follow the direct clock automatically.')}
          </p>

          <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Timing')}</span></div>
          <label className="setting-row">
            <span>
              <strong>{t('Processing block')}</strong>
              <small>{t('Audio processed per graph tick. Smaller values reduce latency and increase CPU load.')}</small>
            </span>
            <select
              disabled={timingLocked}
              value={blockMs}
              onChange={event => onChange({ ...settings, audioBlockSizeMs: Number(event.target.value) })}
            >
              {![2.5, 5, 7.5, 10].includes(blockMs) && <option value={blockMs}>{formatMs(blockMs)}</option>}
              <option value={2.5}>2.5 ms</option>
              <option value={5}>5 ms</option>
              <option value={7.5}>7.5 ms</option>
              <option value={10}>10 ms</option>
            </select>
          </label>

          {directEffective ? (
            <div className="setting-row">
              <span>
                <strong>{t('Output buffer target')}</strong>
                <small>{t('Direct output sends the graph straight to the device, so the primary output bypasses the output pump buffer. Secondary outputs still use their own buffer.')}</small>
              </span>
              <span>{t('Bypassed (direct callback)')}</span>
            </div>
          ) : (
            <>
              <label className="setting-row">
                <span>
                  <strong>{t('Output buffer target')}</strong>
                  <small>{t('Audio kept ready for the sound card. Low uses 1 device period, Balanced 2, Safe 3; Manual uses the value below. Longer buffering protects against dropouts. The device period length is set by the driver.')}</small>
                </span>
                <select
                  disabled={timingLocked}
                  value={bufferValue}
                  onChange={event => onChange({ ...settings, outputBufferMode: event.target.value })}
                >
                  <option value="low">{t('Low (1 device period)')}</option>
                  <option value="balanced">{t('Balanced (2 device periods)')}</option>
                  <option value="safe">{t('Safe (3 device periods)')}</option>
                  <option value="manual">{t('Manual')}</option>
                </select>
              </label>
              {!timingLocked && bufferValue === 'manual' && (
                <label className="setting-row">
                  <span><strong>{t('Manual output buffer target')}</strong><small>{t('Target in milliseconds (2-40 ms).')}</small></span>
                  <NumberField
                    value={settings.outputBufferManualMs ?? 10}
                    min={2}
                    max={40}
                    step={1}
                    onChange={value => onChange({ ...settings, outputBufferManualMs: value })}
                    ariaLabel={t('Manual output buffer target')}
                  />
                </label>
              )}
            </>
          )}

          {lowLatency ? (
            <div className="setting-row">
              <span>
                <strong>{t('Render queue target')}</strong>
                <small>{t('Low latency uses one processing block so the graph can react immediately.')}</small>
              </span>
              <span>{formatMs(queueMs)}</span>
            </div>
          ) : (
            <>
              <label className="setting-row">
                <span>
                  <strong>{t('Render queue target')}</strong>
                  <small>{t('Audio queued between graph rendering and the output pump. Automatic uses two processing blocks; Manual uses the value below.')}</small>
                </span>
                <select
                  disabled={timingLocked}
                  value={audioAuto ? 'auto' : cushionValue}
                  onChange={event => onChange({ ...settings, engineCushionMode: event.target.value })}
                >
                  <option value="auto">{t('2 processing blocks')}</option>
                  <option value="manual">{t('Manual')}</option>
                </select>
              </label>
              {!timingLocked && cushionValue === 'manual' && (
                <label className="setting-row">
                  <span><strong>{t('Manual render queue target')}</strong><small>{t('Target in milliseconds (2-50 ms). Ruse raises it to at least one processing block.')}</small></span>
                  <NumberField
                    value={settings.engineCushionManualMs ?? 10}
                    min={2}
                    max={50}
                    step={1}
                    onChange={value => onChange({ ...settings, engineCushionManualMs: value })}
                    ariaLabel={t('Manual render queue target')}
                  />
                </label>
              )}
            </>
          )}
          {profile === 'custom' && (
            <>
              <ToggleSetting
                label={t('Elastic render queue')}
                description={t('Start at the render queue target and grow it by up to three blocks after underruns.')}
                checked={settings.elasticRing === true}
                onChange={value => onChange({ ...settings, elasticRing: value })}
              />
              <p className="settings-note settings-note-stack">
                {t('The elastic queue adds recovery headroom after an underrun.')}
              </p>
            </>
          )}

          <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Capture and recovery')}</span></div>
          <label className="setting-row">
            <span>
              <strong>{t('Capture buffer target')}</strong>
              <small>{t('Audio held after capture before routing. Auto uses two capture packets, so a device with 10 ms packets gets about 20 ms; lower values reduce latency but may click.')}</small>
            </span>
            <select
              disabled={captureLocked}
              value={captureLocked ? 'auto' : captureMode}
              onChange={event => onChange({ ...settings, captureBufferMode: event.target.value })}
            >
              <option value="auto">{t('Automatic')}</option>
              <option value="manual">{t('Manual')}</option>
            </select>
          </label>
          {captureLocked && (
            <p className="settings-note settings-note-stack">
              {t('Low latency uses a 5 ms capture target.')}
            </p>
          )}
          {!captureLocked && captureMode === 'manual' && (
            <>
              <label className="setting-row">
                <span><strong>{t('Manual capture buffer target')}</strong><small>{t('Target in milliseconds (5-60 ms).')}</small></span>
                <NumberField
                  value={settings.captureBufferMs ?? 20}
                  min={5}
                  max={60}
                  step={1}
                  onChange={value => onChange({ ...settings, captureBufferMs: value })}
                  ariaLabel={t('Manual capture buffer target')}
                />
              </label>
              <p className="settings-note settings-note-stack">
                {t('Manual capture overrides the automatic two-packet target.')}
              </p>
            </>
          )}
          <label className="setting-row">
            <span>
              <strong>{t('Dropout crossfade')}</strong>
              <small>{t('Fade length used when a buffer starves or is trimmed (2-20 ms). Longer is smoother; shorter recovers faster.')}</small>
            </span>
            <NumberField
              value={settings.crossfadeMs ?? 5}
              min={2}
              max={20}
              step={1}
              onChange={value => onChange({ ...settings, crossfadeMs: value })}
              ariaLabel={t('Dropout crossfade')}
            />
          </label>
          <p className="settings-note">
            {t('Audio engine changes restart routing when applied.')}
          </p>
        </div>
      </details>
    </SettingsSection>
  );
}
