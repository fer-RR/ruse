import { vi } from 'vitest';

export interface HostMessage {
  type?: string;
  payload?: unknown;
}

/**
 * Minimal WebView2 bridge used by component tests. `messages` records every
 * message the UI posts to the native host, and `emit` simulates a host event.
 */
export function installWebviewBridge() {
  const listeners = new Set<(event: { data: unknown }) => void>();
  const messages: HostMessage[] = [];
  const webview = {
    postMessage: vi.fn((message: unknown) => {
      messages.push(message as HostMessage);
    }),
    addEventListener: vi.fn((_type: 'message', handler: (event: { data: unknown }) => void) => {
      listeners.add(handler);
    }),
    removeEventListener: vi.fn((_type: 'message', handler: (event: { data: unknown }) => void) => {
      listeners.delete(handler);
    }),
  };

  Object.defineProperty(window, 'chrome', {
    configurable: true,
    value: { webview },
  });

  return {
    messages,
    emit(data: unknown) {
      for (const listener of listeners) {
        listener({ data });
      }
    },
    reset() {
      messages.length = 0;
      listeners.clear();
    },
  };
}
