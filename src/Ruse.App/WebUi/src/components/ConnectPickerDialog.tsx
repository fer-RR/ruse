import { useEffect, useRef } from 'react';
import { useI18n } from '../i18n';
import type { NodeModel } from '../types';
import { Modal } from './Dialogs';

export default function ConnectPickerDialog({
  from,
  candidates,
  onConnect,
  onClose,
}: {
  from: NodeModel;
  candidates: NodeModel[];
  onConnect: (id: string) => void;
  onClose: () => void;
}) {
  const { t } = useI18n();
  const first = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    first.current?.focus();
  }, []);

  return (
    <Modal
      title={t('Connect {name} to...', { name: from.title })}
      onClose={onClose}
      className="small-modal"
    >
      <p className="modal-copy">
        {candidates.length > 0
          ? t('Choose a node to connect to.')
          : t('There are no compatible nodes to connect to.')}
      </p>
      <div className="connect-picker" role="listbox" aria-label={t('Connect to')}>
        {candidates.map((candidate, index) => (
          <button
            key={candidate.id}
            ref={index === 0 ? first : undefined}
            type="button"
            role="option"
            aria-selected={false}
            className="connect-picker-item"
            onClick={() => onConnect(candidate.id)}
          >
            <span>{candidate.title}</span>
            <small>{candidate.kind}</small>
          </button>
        ))}
      </div>
      <div className="modal-actions">
        <button type="button" className="primary-button" onClick={onClose}>{t('Cancel')}</button>
      </div>
    </Modal>
  );
}
