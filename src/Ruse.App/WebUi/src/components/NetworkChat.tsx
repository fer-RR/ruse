import { memo, useEffect, useRef, useState } from 'react';
import { Check, Copy, Loader2, MessageSquare, Send } from 'lucide-react';
import { send, subscribe } from '../bridge';
import { useI18n } from '../i18n';
import { isChatState } from '../ipcValidation';
import type { ChatStateModel } from '../types';

const emptyChat: ChatStateModel = {
  active: false, hosting: false, connected: false, mode: '', ownerNodeId: '',
  localName: '', peerName: '', peerAddress: '', passcode: '', hostAddress: '',
  port: 7895, error: null, messages: [],
};

function formatTime(value: string): string {
  const date = new Date(value);
  return Number.isNaN(date.getTime())
    ? ''
    : date.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
}

function NetworkChat({ nodeId, port, peerHost, onPortChange, onHostChange }: {
  nodeId: string;
  port: number;
  peerHost: string;
  onPortChange: (port: number) => void;
  onHostChange: (host: string) => void;
}) {
  const { t } = useI18n();
  const [chat, setChat] = useState<ChatStateModel>(emptyChat);
  const [name, setName] = useState(() => {
    try {
      return localStorage.getItem('ruse.chatName') ?? '';
    } catch {
      return '';
    }
  });
  const [host, setHost] = useState(peerHost || '127.0.0.1');
  const [passcode, setPasscode] = useState('');
  const [portDraft, setPortDraft] = useState(String(port));
  const [draft, setDraft] = useState('');
  const [copied, setCopied] = useState('');
  const [localError, setLocalError] = useState('');
  const messagesRef = useRef<HTMLDivElement>(null);
  const composerRef = useRef<HTMLTextAreaElement>(null);
  const mine = chat.ownerNodeId === nodeId;
  const active = mine && chat.active;
  const connected = mine && chat.connected;
  const busy = chat.active && !mine;

  useEffect(() => subscribe((type, payload) => {
    if (type === 'chat-state' && isChatState(payload)) {
      setChat(payload as ChatStateModel);
    }
  }), []);

  useEffect(() => {
    send('chat-status');
  }, []);

  useEffect(() => {
    if (mine && chat.connected) {
      setLocalError('');
      composerRef.current?.focus();
    }
  }, [chat.connected, mine]);

  useEffect(() => {
    if (busy) {
      setLocalError('');
    }
  }, [busy]);

  useEffect(() => {
    try {
      localStorage.setItem('ruse.chatName', name);
    } catch {
      // Name persistence is optional.
    }
  }, [name]);

  useEffect(() => {
    setPortDraft(String(port));
  }, [port]);

  useEffect(() => {
    if (!active) {
      setHost(peerHost || '127.0.0.1');
    }
  }, [peerHost, active]);

  // Remember the address this node actually connected to. On a join it is the
  // host; on a hosted session it is the guest that connected, which is also
  // the voice destination for the combined node.
  useEffect(() => {
    if (!mine || !chat.connected || !chat.peerAddress) {
      return;
    }

    if (chat.peerAddress !== peerHost) {
      onHostChange(chat.peerAddress);
    }
  }, [chat.connected, chat.peerAddress, mine, peerHost, onHostChange]);

  useEffect(() => {
    const list = messagesRef.current;
    if (list) list.scrollTop = list.scrollHeight;
  }, [chat.messages.length, chat.connected]);

  const error = localError || (mine ? chat.error : '');

  const commitPort = () => {
    const value = Number(portDraft);
    if (!Number.isInteger(value) || value < 1 || value > 65535) {
      setPortDraft(String(port));
      setLocalError(t('Choose a port between 1 and 65535.'));
      return;
    }

    setLocalError('');
    if (value !== port) onPortChange(value);
  };

  const startHost = () => {
    if (busy) {
      setLocalError(t('Text is already active on another network link.'));
      return;
    }

    const value = Number(portDraft);
    if (!Number.isInteger(value) || value < 1 || value > 65535) {
      setLocalError(t('Choose a port between 1 and 65535.'));
      return;
    }

    const secret = passcode.trim();
    if (secret.length > 0 && secret.length < 4) {
      setLocalError(t('Use at least 4 characters for the passcode.'));
      return;
    }

    setLocalError('');
    if (value !== port) onPortChange(value);
    send('chat-host', {
      nodeId,
      name: name.trim(),
      port: value,
      loopbackOnly: false,
      passcode: secret,
    });
  };

  const startJoin = () => {
    if (busy) {
      setLocalError(t('Text is already active on another network link.'));
      return;
    }

    const value = Number(portDraft);
    if (!host.trim()) {
      setLocalError(t('Enter the host address.'));
      return;
    }

    const secret = passcode.trim();
    if (!secret) {
      setLocalError(t('Enter the passcode.'));
      return;
    }

    if (!Number.isInteger(value) || value < 1 || value > 65535) {
      setLocalError(t('Choose a port between 1 and 65535.'));
      return;
    }

    setLocalError('');
    if (value !== port) onPortChange(value);
    const address = host.trim();
    onHostChange(address);
    send('chat-join', {
      nodeId,
      name: name.trim(),
      host: address,
      port: value,
      passcode: secret,
    });
  };

  const copy = async (text: string, key: string) => {
    try {
      await navigator.clipboard?.writeText(text);
      setCopied(key);
      window.setTimeout(() => setCopied(current => current === key ? '' : current), 1500);
    } catch {
      setCopied('');
    }
  };

  const sendMessage = () => {
    const text = draft.trim();
    if (!text || !connected) return;
    send('chat-send', { text });
    setDraft('');
  };

  return (
    <section className={`network-card network-chat ${connected ? 'network-chat-connected' : ''}`}>
      <header className="network-card-head">
        <span className="network-card-icon"><MessageSquare size={13} /></span>
        <strong>{t('Text')}</strong>
        <span className={`network-pill ${connected ? 'online' : active ? 'waiting' : ''}`}>
          <i />
          {connected ? chat.peerName : active ? (chat.hosting ? t('Hosting') : t('Connecting...')) : busy ? t('Text busy') : t('Disconnected')}
        </span>
      </header>

      <label className="network-field network-chat-port-field">
        <span>{t('Text port')}</span>
        <input
          type="number"
          min={1}
          max={65535}
          value={portDraft}
          disabled={active || busy}
          onChange={event => setPortDraft(event.target.value)}
          onBlur={commitPort}
          onKeyDown={event => {
            if (event.key === 'Enter') {
              event.currentTarget.blur();
            }
          }}
        />
      </label>

      {error && <div className="network-chat-error" role="alert">{error}</div>}

      {!active && !busy && (
        <div className="network-chat-setup">
          <label className="network-row network-chat-field">
            <span>{t('Your name')}</span>
            <input className="nowheel" value={name} maxLength={32} placeholder={t('Ruse')} onChange={event => setName(event.target.value)} />
          </label>
          <label className="network-row network-chat-field">
            <span>{t('Host address')}</span>
            <input
              className="nowheel"
              value={host}
              maxLength={255}
              autoComplete="off"
              spellCheck={false}
              onChange={event => setHost(event.target.value)}
              onKeyDown={event => { if (event.key === 'Enter') startJoin(); }}
            />
          </label>
          <label className="network-row network-chat-field">
            <span>{t('Passcode')}</span>
            <input
              className="nowheel"
              type="password"
              value={passcode}
              maxLength={64}
              autoComplete="new-password"
              spellCheck={false}
              placeholder={t('Hosts can leave this blank to generate one.')}
              onChange={event => setPasscode(event.target.value)}
              onKeyDown={event => { if (event.key === 'Enter') startJoin(); }}
            />
          </label>

          <div className="network-actions">
            <button type="button" className="small-button" onClick={startHost}>{t('Host text')}</button>
            <button type="button" className="primary-button compact-button" onClick={startJoin}>{t('Connect text')}</button>
          </div>
          <p className="network-chat-note">{t('Passcode-authenticated chat. Traffic is not private from a LAN observer; use a trusted LAN or VPN.')}</p>
        </div>
      )}

      {active && !connected && (
        <div className="network-chat-wait">
          {chat.hosting ? (
            <>
              <span>{t('Hosting')}</span>
              <button type="button" className="network-chat-address" title={t('Copy address')} aria-label={t('Copy address')} onClick={() => copy(`${chat.hostAddress}:${chat.port}`, 'address')}>
                <span>{chat.hostAddress}:{chat.port}</span>
                {copied === 'address' ? <Check size={11} /> : <Copy size={11} />}
              </button>
              {chat.passcode && (
                <button type="button" className="network-chat-code" title={t('Copy passcode')} aria-label={t('Copy passcode')} onClick={() => copy(chat.passcode, 'passcode')}>
                  <span>{chat.passcode}</span>
                  {copied === 'passcode' ? <Check size={11} /> : <Copy size={11} />}
                </button>
              )}
            </>
          ) : (
            <>
              <Loader2 size={16} className="network-spin" />
              <span>{t('Connecting...')}</span>
            </>
          )}
        </div>
      )}

      {connected && (
        <>
          <div className="network-chat-messages" ref={messagesRef} role="log" aria-live="polite" aria-relevant="additions">
            {chat.messages.length === 0 && <div className="network-chat-empty">{t('No messages yet.')}</div>}
            {chat.messages.map(message => (
              <div className={`network-chat-message ${message.mine ? 'mine' : ''}`} key={message.id}>
                {!message.mine && <span>{message.sender}</span>}
                <p>{message.text}</p>
                <time dateTime={message.sentAt}>{formatTime(message.sentAt)}</time>
              </div>
            ))}
          </div>
          <form className="network-chat-compose" onSubmit={event => { event.preventDefault(); sendMessage(); }}>
            <textarea
              ref={composerRef}
              rows={2}
              maxLength={4000}
              value={draft}
              placeholder={t('Message')}
              aria-label={t('Message')}
              onChange={event => setDraft(event.target.value)}
              onKeyDown={event => {
                if (event.key === 'Enter' && !event.shiftKey && !event.nativeEvent.isComposing) {
                  event.preventDefault();
                  sendMessage();
                }
              }}
            />
            <button type="submit" className="primary-button compact-button network-chat-send" disabled={!draft.trim()} aria-label={t('Send')} title={t('Send')}>
              <Send size={13} />
            </button>
          </form>
        </>
      )}

      {active && (
        <button type="button" className="network-connect on" onClick={() => send('chat-stop')}>
          <MessageSquare size={13} /> {t('Disconnect text')}
        </button>
      )}
    </section>
  );
}

// The callbacks only send the current node id/address; ignoring their identity
// keeps telemetry updates from re-rendering the chat panel.
export default memo(NetworkChat, (previous, next) =>
  previous.nodeId === next.nodeId &&
  previous.port === next.port &&
  previous.peerHost === next.peerHost);
