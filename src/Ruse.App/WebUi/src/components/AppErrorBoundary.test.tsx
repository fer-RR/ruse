// @vitest-environment jsdom
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import AppErrorBoundary from './AppErrorBoundary';
import { installWebviewBridge } from '../test/webviewBridge';

function Bomb(): never {
  throw new Error('render exploded');
}

describe('AppErrorBoundary', () => {
  beforeEach(() => {
    vi.spyOn(console, 'error').mockImplementation(() => {});
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('shows the failure details and reports them to the host log', async () => {
    const user = userEvent.setup();
    const bridge = installWebviewBridge();
    render(
      <AppErrorBoundary>
        <Bomb />
      </AppErrorBoundary>,
    );

    expect(screen.getByRole('alert')).toHaveTextContent('Ruse could not render this screen.');
    expect(screen.getByText('render exploded')).toBeInTheDocument();
    expect(bridge.messages.some(message => message.type === 'log-ui-error')).toBe(true);

    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText },
    });
    await user.click(screen.getByRole('button', { name: 'Copy details' }));
    expect(writeText).toHaveBeenCalledWith(expect.stringContaining('render exploded'));
    expect(screen.getByRole('button', { name: 'Copied' })).toBeInTheDocument();
  });
});

