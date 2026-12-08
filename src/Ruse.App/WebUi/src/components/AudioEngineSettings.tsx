import { Gauge } from 'lucide-react';
import { useAudioOptimizer } from '../audioOptimizer';
import { useI18n } from '../i18n';
import type { SettingsModel } from '../types';
import AudioLatencySummary from './AudioLatencySummary';
import NumberField from './NumberField';
import { SettingsSection, ToggleSetting } from './SettingsControls';

export default function AudioEngineSettings({ settings, onChange }: {
  settings: SettingsModel;
  onChange: (settings: SettingsModel) => void;
}) {
  const { t } = useI18n();
  const optimizer = useAudioOptimizer();
  const optimizerBusy = optimizer.state.status === 'running';
  const audioAuto = settings.audioAutoMode !== false;
  const lowLatencyEffective = !audioAuto && settings.lowLatencyMode === true;
  const blockTargetMs = lowLatencyEffective ? 2.5 : audioAuto ? 5 : settings.audioBlockSizeMs ?? 5;
  const bufferMode = settings.outputBufferMode;
  const bufferValue = audioAuto
    ? 'balanced'
    : bufferMode === 'low' || bufferMode === 'safe' || bufferMode === 'manual'
      ? bufferMode
      : 'balanced';
  const cushionValue = audioAuto || settings.engineCushionMode !== 'manual' ? 'auto' : 'manual';
  const captureMode = settings.captureBufferMode === 'manual' ? 'manual' : 'auto';

  return (
    <SettingsSection title="Audio engine" summary={audioAuto ? t('Automatic') : t('Manual')}>
      <ToggleSetting
        label={`${t('Automatic audio settings')} (${t('Recommended')})`}
        description={t('Start here. Uses a 5 ms processing block, a 10 ms render queue and balanced output buffering. Turn this off to unlock the manual timing controls.')}
        checked={audioAuto}
        onChange={value => onChange({ ...settings, audioAutoMode: value, lowLatencyMode: false })}
      />

      <div className="settings-section-head"><span className="eyebrow">{t('Latency overview')}</span></div>
      <AudioLatencySummary settings={settings} />

      <ToggleSetting
        label={`${t('Direct low-latency mode')} (${t('Experimental')})`}
        description={t('Use 2.5 ms processing blocks and send graph output directly to the device, bypassing the output pump buffer. Turns Automatic off. May cause dropouts on some PCs.')}
        checked={lowLatencyEffective}
        onChange={value => onChange({ ...settings, lowLatencyMode: value, audioAutoMode: value ? false : settings.audioAutoMode })}
      />

      <div className="setting-row settings-row-tight">
        <span>
          <strong>{t('Test and apply audio settings')}</strong>
          <small>{t('Pauses routing and plays a quiet test tone on the default Windows output for about 15-20 seconds, then applies the most stable profile and turns Automatic off. Routing resumes afterward if it was running. Other outputs may behave differently.')}</small>
        </span>
        <button className="tool-button" onClick={optimizer.run} disabled={optimizerBusy}>
          <Gauge size={24} /> {optimizerBusy ? t('Testing audio...') : t('Test and apply')}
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
          {!optimizer.state.result.clean && ` ${t('Underruns during test: {count}.', { count: optimizer.state.result.underruns })}`}
        </p>
      )}
      {optimizer.state.status === 'error' && (
        <p className="settings-note update-error">{optimizer.state.error ?? optimizer.state.message}</p>
      )}

      <div className="settings-section-head"><span className="eyebrow">{t('Device mode')}</span></div>
      <ToggleSetting
        label={t('Windows low-latency shared output')}
        description={t('Use WASAPI shared-mode low latency when the driver supports it. Applies to shared output only; exclusive output uses its own path. Takes effect the next time routing starts.')}
        checked={settings.lowLatencyWasapi !== false}
        onChange={value => onChange({ ...settings, lowLatencyWasapi: value })}
      />
      <ToggleSetting
        label={t('Raw WASAPI output')}
        description={t('Bypass Windows audio enhancements for the output stream. Falls back to normal output if the device rejects raw mode. Takes effect the next time routing starts.')}
        checked={settings.rawWasapiOutput === true}
        onChange={value => onChange({ ...settings, rawWasapiOutput: value })}
      />
      <ToggleSetting
        label={t('Exclusive output')}
        description={t('Give Ruse sole access to each output device. Other applications and system sounds may stop playing. Falls back to shared mode when exclusive access is unavailable. Takes effect the next time routing starts.')}
        checked={settings.exclusiveOutput === true}
        onChange={value => onChange({ ...settings, exclusiveOutput: value })}
      />
      {settings.exclusiveOutput === true && (
        <label className="setting-row"><span><strong>{t('Exclusive safety margin')}</strong><small>{t('Extra buffer above two device periods in exclusive mode (0-10 ms). Zero is the lowest latency and the least tolerant of scheduling delays.')}</small></span><NumberField value={settings.exclusiveSafetyMarginMs ?? 2} min={0} max={10} step={1} onChange={value => onChange({ ...settings, exclusiveSafetyMarginMs: value })} ariaLabel={t('Exclusive safety margin')} /></label>
      )}
      <p className="settings-note settings-note-stack">
        {t('Exclusive access overrides Windows low-latency shared output while active. Shared low-latency output is used only when exclusive access is off or unavailable.')}
      </p>
      <ToggleSetting
        label={t('Prefer native passthrough')}
        description={t('Send an eligible route directly to its output device, bypassing the graph. Ruse applies this per cable and turns it off automatically when a route is no longer native-safe.')}
        checked={settings.preferNativePassthrough !== false}
        onChange={value => onChange({ ...settings, preferNativePassthrough: value })}
      />

      <div className="settings-section-head"><span className="eyebrow">{t('Capture and stability')}</span></div>
      <label className="setting-row">
        <span><strong>{t('Capture buffer target')}</strong><small>{t('Audio held after capture before routing. Auto uses two capture packets, so a device with 10 ms packets gets about 20 ms; lower values reduce latency but may click.')}</small></span>
        <select disabled={lowLatencyEffective} value={captureMode} onChange={event => onChange({ ...settings, captureBufferMode: event.target.value })}>
          <option value="auto">{t('Automatic')}</option>
          <option value="manual">{t('Manual')}</option>
        </select>
      </label>
      {captureMode === 'manual' && !lowLatencyEffective && (
        <label className="setting-row"><span><strong>{t('Manual capture buffer target')}</strong><small>{t('Target in milliseconds (5-60 ms).')}</small></span><NumberField value={settings.captureBufferMs ?? 20} min={5} max={60} step={1} onChange={value => onChange({ ...settings, captureBufferMs: value })} ariaLabel={t('Manual capture buffer target')} /></label>
      )}
      <label className="setting-row"><span><strong>{t('Dropout crossfade')}</strong><small>{t('Fade length used when a buffer starves or is trimmed (2-20 ms). Longer is smoother; shorter recovers faster.')}</small></span><NumberField value={settings.crossfadeMs ?? 5} min={2} max={20} step={1} onChange={value => onChange({ ...settings, crossfadeMs: value })} ariaLabel={t('Dropout crossfade')} /></label>

      <div className="settings-section-head"><span className="eyebrow">{t('Manual timing')}</span></div>
      {audioAuto && (
        <p className="settings-note">{t('These controls are fixed by Automatic. Turn it off to edit them.')}</p>
      )}

      <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Processing')}</span></div>
      <label className="setting-row">
        <span><strong>{t('Processing block')}</strong><small>{lowLatencyEffective ? t('Direct low-latency mode forces 2.5 ms.') : t('Audio processed per graph tick. Smaller values reduce latency and increase CPU load.')}</small></span>
        <select disabled={audioAuto || lowLatencyEffective} value={blockTargetMs} onChange={event => onChange({ ...settings, audioBlockSizeMs: Number(event.target.value) })}>
          {![2.5, 5, 7.5, 10].includes(blockTargetMs) && <option value={blockTargetMs}>{blockTargetMs} ms</option>}
          <option value={2.5}>2.5 ms</option>
          <option value={5}>5 ms</option>
          <option value={7.5}>7.5 ms</option>
          <option value={10}>10 ms</option>
        </select>
      </label>

      <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Output buffer')}</span></div>
      {lowLatencyEffective ? (
        <div className="setting-row">
          <span><strong>{t('Output buffer target')}</strong><small>{t('Direct low-latency mode sends the graph straight to the device, so the output pump buffer is bypassed; the engine queue and device period still apply.')}</small></span>
          <span>{t('Bypassed (direct callback)')}</span>
        </div>
      ) : (
        <>
          <label className="setting-row">
            <span><strong>{t('Output buffer target')}</strong><small>{t('Audio kept ready for the sound card. Low uses 1 device period, Balanced 2, Safe 3; Manual uses the value below. Longer buffering protects against dropouts. The device period length is set by the driver.')}</small></span>
            <select disabled={audioAuto} value={bufferValue} onChange={event => onChange({ ...settings, outputBufferMode: event.target.value })}>
              <option value="low">{t('Low (1 device period)')}</option>
              <option value="balanced">{t('Balanced (2 device periods)')}</option>
              <option value="safe">{t('Safe (3 device periods)')}</option>
              <option value="manual">{t('Manual')}</option>
            </select>
          </label>
          {!audioAuto && bufferValue === 'manual' && (
            <label className="setting-row"><span><strong>{t('Manual output buffer target')}</strong><small>{t('Target in milliseconds (2-40 ms).')}</small></span><NumberField value={settings.outputBufferManualMs ?? 10} min={2} max={40} step={1} onChange={value => onChange({ ...settings, outputBufferManualMs: value })} ariaLabel={t('Manual output buffer target')} /></label>
          )}
        </>
      )}

      <div className="settings-section-head settings-subhead"><span className="eyebrow">{t('Render queue')}</span></div>
      <label className="setting-row">
        <span><strong>{t('Render queue target')}</strong><small>{t('Audio queued between graph rendering and the output pump. 2 processing blocks uses twice the block duration; Manual uses the value below.')}</small></span>
        <select disabled={audioAuto || lowLatencyEffective} value={cushionValue} onChange={event => onChange({ ...settings, engineCushionMode: event.target.value })}>
          <option value="auto">{t('2 processing blocks')}</option>
          <option value="manual">{t('Manual')}</option>
        </select>
      </label>
      {!audioAuto && !lowLatencyEffective && cushionValue === 'manual' && (
        <label className="setting-row"><span><strong>{t('Manual render queue target')}</strong><small>{t('Target in milliseconds (2-50 ms). Ruse raises it to at least one processing block.')}</small></span><NumberField value={settings.engineCushionManualMs ?? 10} min={2} max={50} step={1} onChange={value => onChange({ ...settings, engineCushionManualMs: value })} ariaLabel={t('Manual render queue target')} /></label>
      )}
      {!audioAuto && !lowLatencyEffective && (
        <ToggleSetting
          label={t('Elastic render queue')}
          description={t('Start at the render queue target and grow it by up to three blocks after underruns.')}
          checked={settings.elasticRing === true}
          onChange={value => onChange({ ...settings, elasticRing: value })}
        />
      )}
      {lowLatencyEffective && (
        <p className="settings-note">{t('Direct low-latency mode sends the graph straight to the device, so the output pump buffer is bypassed; the engine queue and device period still apply.')}</p>
      )}
      <p className="settings-note">{t('Audio engine changes restart routing when applied.')}</p>
    </SettingsSection>
  );
}
