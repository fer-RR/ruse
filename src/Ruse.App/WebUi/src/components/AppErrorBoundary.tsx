import { Component, type ErrorInfo, type ReactNode } from 'react';
import { send } from '../bridge';

interface AppErrorBoundaryState {
  failed: boolean;
  message: string;
  details: string;
  copied: boolean;
}

export default class AppErrorBoundary extends Component<{ children: ReactNode }, AppErrorBoundaryState> {
  state: AppErrorBoundaryState = { failed: false, message: '', details: '', copied: false };

  static getDerivedStateFromError(error: Error): AppErrorBoundaryState {
    return {
      failed: true,
      message: error.message || 'Unknown UI error',
      details: error.stack ?? error.message ?? '',
      copied: false,
    };
  }

  componentDidCatch(error: Error, info: ErrorInfo): void {
    const details = [
      error.message,
      error.stack ?? '',
      info.componentStack ?? '',
    ].filter(Boolean).join('\n');
    this.setState({ details });
    // Keep the shell alive, but leave a trace in the native log so support
    // reports include what the user saw.
    try {
      send('log-ui-error', { message: error.message, stack: details });
    } catch {
      // The bridge may be unavailable when the UI itself failed.
    }
  }

  private copyDetails = async (): Promise<void> => {
    try {
      await navigator.clipboard.writeText(this.state.details);
      this.setState({ copied: true });
    } catch {
      // Clipboard access can be denied; the details are still on screen.
    }
  };

  render(): ReactNode {
    if (!this.state.failed) {
      return this.props.children;
    }

    return (
      <div className="app-error-boundary" role="alert" aria-live="assertive">
        <h1>Ruse could not render this screen.</h1>
        <p>
          The audio engine may still be running. Reload the interface to reconnect
          without quitting Ruse, or copy the details below into a support report.
        </p>
        <p className="app-error-message"><strong>{this.state.message}</strong></p>
        <pre className="error-details">{this.state.details}</pre>
        <div className="app-error-actions">
          <button type="button" onClick={() => window.location.reload()}>Reload interface</button>
          <button type="button" onClick={() => void this.copyDetails()}>
            {this.state.copied ? 'Copied' : 'Copy details'}
          </button>
          <button type="button" onClick={() => send('open-log')}>Open log</button>
        </div>
      </div>
    );
  }
}
