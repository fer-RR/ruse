import { useEffect, useId, useRef, useState } from 'react';
import type { PointerEvent as ReactPointerEvent, ReactNode } from 'react';
import { Cable, Headphones, Volume2, X } from 'lucide-react';
import { send } from '../bridge';
import { useI18n } from '../i18n';
import type { GraphWarning } from '../types';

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
