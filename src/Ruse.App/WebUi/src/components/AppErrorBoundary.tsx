import { Component, type ErrorInfo, type ReactNode } from 'react';

interface AppErrorBoundaryState {
  failed: boolean;
}

export default class AppErrorBoundary extends Component<{ children: ReactNode }, AppErrorBoundaryState> {
  state: AppErrorBoundaryState = { failed: false };

  static getDerivedStateFromError(): AppErrorBoundaryState {
    return { failed: true };
  }

  componentDidCatch(_error: Error, _info: ErrorInfo): void {
    // The shell stays alive; the user can reload without losing the audio process.
  }

  render(): ReactNode {
    if (!this.state.failed) {
      return this.props.children;
    }

    return (
      <div style={{ padding: 32, color: '#e8edf4', background: '#11161e', minHeight: '100vh', fontFamily: 'system-ui, sans-serif' }}>
        <h1 style={{ marginTop: 0, fontSize: 20 }}>Ruse could not render this screen.</h1>
        <p style={{ color: '#aab6c8', maxWidth: 640, lineHeight: 1.6 }}>
          The audio engine may still be running. Reload the interface to reconnect without quitting Ruse.
        </p>
        <button
          type="button"
          style={{ padding: '8px 14px', borderRadius: 6, border: '1px solid #3b4658', background: '#1d2530', color: '#e8edf4', cursor: 'pointer' }}
          onClick={() => window.location.reload()}
        >
          Reload interface
        </button>
      </div>
    );
  }
}
