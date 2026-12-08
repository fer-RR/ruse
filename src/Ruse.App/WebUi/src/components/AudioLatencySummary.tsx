import { useI18n } from '../i18n';
import { useGlobalTelemetry } from '../telemetry';
import type { SettingsModel } from '../types';

export default function AudioLatencySummary({ settings }: { settings: SettingsModel }) {
  const { t } = useI18n();
  const telemetry = useGlobalTelemetry();
  const liveAudio = telemetry.running ? telemetry.diagnostics : null;
  const audioAuto = settings.audioAutoMode !== false;
  const lowLatencyEffective = !audioAuto && settings.lowLatencyMode === true;
  const blockMs = settings.audioBlockSizeMs ?? 5;
  const configuredBlock = lowLatencyEffective
    ? '2.5 ms'
    : audioAuto
      ? t('Automatic ({ms} ms)', { ms: 5 })
      : `${blockMs} ms`;
  const configuredQueue = lowLatencyEffective
    ? '2.5 ms'
    : audioAuto
      ? t('Automatic ({ms} ms)', { ms: 10 })
      : settings.engineCushionMode === 'manual'
        ? `${Math.max(blockMs, settings.engineCushionManualMs ?? 10)} ms`
        : t('2 blocks ({ms} ms)', { ms: blockMs * 2 });
  const configuredBuffer = lowLatencyEffective
    ? t('Bypassed (direct callback)')
    : audioAuto
      ? t('Balanced (2 device periods)')
      : settings.outputBufferMode === 'manual'
        ? `${settings.outputBufferManualMs ?? 10} ms`
        : settings.outputBufferMode === 'safe'
          ? t('Safe (3 device periods)')
          : settings.outputBufferMode === 'low'
            ? t('Low (1 device period)')
            : t('Balanced (2 device periods)');
  const configuredCapture = lowLatencyEffective
    ? `${Math.min(settings.captureBufferMs ?? 20, 5)} ms`
    : settings.captureBufferMode === 'manual'
      ? `${settings.captureBufferMs ?? 20} ms`
      : t('Automatic');
  const liveTotal = liveAudio ? liveAudio.roundTripLatencyMs : 0;

  return (
    <>
      <dl className="diagnostics-grid">
        <div><dt>{t('Capture buffer')}</dt><dd>{liveAudio ? `${liveAudio.captureBufferMs.toFixed(1)} ms` : configuredCapture}</dd></div>
        <div><dt>{t('Processing block')}</dt><dd>{liveAudio ? `${liveAudio.engineBlockMs.toFixed(1)} ms` : configuredBlock}</dd></div>
        <div><dt>{t('Render queue')}</dt><dd>{liveAudio ? `${liveAudio.engineQueueMs.toFixed(1)} ms` : configuredQueue}</dd></div>
        <div><dt>{t('Output buffer target')}</dt><dd>{liveAudio ? (liveAudio.outputDirect ? t('Bypassed (direct callback)') : `${liveAudio.outputTargetMs.toFixed(1)} ms`) : configuredBuffer}</dd></div>
        <div><dt>{t('Endpoint latency')}</dt><dd>{liveAudio ? (liveAudio.endpointLatencyMs > 0 ? `${liveAudio.endpointLatencyMs.toFixed(1)} ms` : t('Not reported by driver')) : t('No live value')}</dd></div>
        {liveAudio && liveAudio.asioBufferFrames > 0 && (
          <div><dt>{t('ASIO buffer')}</dt><dd>{`${liveAudio.asioBufferFrames} frames (${liveAudio.asioBufferMs.toFixed(1)} ms)`}</dd></div>
        )}
        <div><dt>{t('Input latency')}</dt><dd>{liveAudio ? `${liveAudio.inputLatencyMs.toFixed(1)} ms` : configuredCapture}</dd></div>
        <div><dt>{t('Estimated round trip')}</dt><dd>{liveAudio ? `${liveTotal.toFixed(1)} ms` : t('No live value')}</dd></div>
      </dl>
      <p className="settings-note settings-note-stack">
        {liveAudio
          ? t('Live values show the maximum across running outputs. Running outputs: {outputs}. Engine underruns per minute: {underruns}.', { outputs: liveAudio.outputsRunning, underruns: liveAudio.underrunsPerMinute.toFixed(1) })
          : t('Routing is stopped. Showing configured values; start routing to see measured values.')}
      </p>
      <p className="settings-note">
        {t('Estimated round trip adds input capture, render queue, output buffer and endpoint period. It excludes effect latency and device or hardware time.')}
      </p>
      {liveAudio && liveAudio.asioBufferFrames > 0 && (
        <p className="settings-note">
          {t('ASIO bypasses the Windows audio engine. The driver is exclusive while routing: other apps cannot play through it.')}
        </p>
      )}
    </>
  );
}

