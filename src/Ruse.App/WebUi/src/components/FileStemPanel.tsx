import { Download, Settings, Sparkles, X } from 'lucide-react';
import { send } from '../bridge';
import type { RuseFlowNode } from '../flow';
import { useI18n } from '../i18n';

export default function FileStemPanel({
  node,
  phase,
  busy,
  percent,
  error,
  onClose,
}: {
  node: RuseFlowNode['data'];
  phase: string;
  busy: boolean;
  percent: number;
  error?: string;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const modelInstalled = node.stemModelInstalled === true;

  return (
    <div className="file-analysis-panel stem-panel" role="region" aria-label={t('Stem separation')}>
      <div className="file-analysis-head">
        <strong>{t('Stem separation')}</strong>
        <span className="stem-head-actions">
          <button
            type="button"
            className="icon-button compact"
            title={t('Stem settings')}
            aria-label={t('Stem settings')}
            onClick={() => window.dispatchEvent(new CustomEvent('ruse-open-settings', { detail: { tab: 'stems' } }))}
          ><Settings size={12} /></button>
          <button
            type="button"
            className="icon-button compact"
            title={t('Close')}
            aria-label={t('Close')}
            disabled={busy}
            onClick={onClose}
          ><X size={12} /></button>
        </span>
      </div>
      <p className="file-analysis-empty">{t('Splits the file into separate stems. Runs offline and can take several minutes.')}</p>
      <small className="stem-model-line">
        {node.stemModelName ?? t('Stem model')} · {t('{count} stems', { count: node.stemCount ?? 4 })}
      </small>
      <label className="stem-option">
        <input
          type="checkbox"
          checked={node.stemKaraoke === true}
          disabled={busy}
          onChange={event => send('stem-karaoke', { value: event.target.checked })}
        />
        <span>{t('Also create karaoke')}</span>
      </label>
      {!modelInstalled ? (
        <>
          <p className="stem-note">{t('Stem model weights are a research-use download and are not bundled with Ruse.')}</p>
          {busy && (
            <>
              <div
                className="model-progress"
                role="progressbar"
                aria-valuemin={0}
                aria-valuemax={100}
                aria-valuenow={percent}
              >
                <span style={{ width: `${percent}%` }} />
              </div>
              <div className="stem-status">
                <span>{t('Downloading...')} {percent}%</span>
                <button className="small-button" onClick={() => send('stem-cancel', { id: node.id })}>{t('Cancel')}</button>
              </div>
            </>
          )}
          {error && <p className="file-analysis-error">{error}</p>}
          {!busy && (
            <div className="stem-actions">
              <button className="small-button" onClick={() => send('stem-download-model', { id: node.id })}>
                <Download size={11} /> {t('Download model')}
              </button>
            </div>
          )}
        </>
      ) : phase === 'queued' ? (
        <>
          <p className="file-analysis-empty">{t('Queued for stem separation.')}</p>
          <div className="stem-actions">
            <button className="small-button" onClick={() => send('stem-cancel', { id: node.id })}>
              {t('Cancel')}
            </button>
          </div>
        </>
      ) : busy ? (
        <>
          <div
            className="model-progress"
            role="progressbar"
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
          >
            <span style={{ width: `${percent}%` }} />
          </div>
          <div className="stem-status">
            <span>
              {phase === 'preparing' ? t('Preparing...') : t('Separating...')} {percent}%
            </span>
            <button className="small-button" onClick={() => send('stem-cancel', { id: node.id })}>{t('Cancel')}</button>
          </div>
        </>
      ) : (
        <>
          {error && <p className="file-analysis-error">{error}</p>}
          {phase === 'done' && <p className="file-analysis-empty">{t('Stems added to the graph.')}</p>}
          <div className="stem-actions">
            <button className="small-button" onClick={() => send('stem-separate', { id: node.id })}>
              <Sparkles size={11} /> {t('Separate stems')}
            </button>
          </div>
        </>
      )}
    </div>
  );
}

