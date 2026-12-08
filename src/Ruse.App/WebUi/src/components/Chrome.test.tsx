// @vitest-environment jsdom
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { Toolbar } from './Chrome';

const noop = () => {};

function renderToolbar(running: boolean, onTransport = vi.fn()) {
  render(
    <Toolbar
      running={running}
      audioPlaying={false}
      micMuted={false}
      canUndo={false}
      canRedo={false}
      undoLabel=""
      redoLabel=""
      onTransport={onTransport}
      onRefresh={noop}
      onSave={noop}
      onLoad={noop}
      onClear={noop}
      onUndo={noop}
      onRedo={noop}
      onTidy={noop}
      onMicMute={noop}
      onSettings={noop}
      mixerOpen={false}
      onMixer={noop}
      diagnosticsOpen={false}
      onDiagnostics={noop}
      timelineOpen={false}
      onTimeline={noop}
      onCheckRoute={noop}
    />,
  );
  return onTransport;
}

describe('Toolbar routing switch', () => {
  it('includes the visible ON/OFF state in its accessible name', () => {
    renderToolbar(true);
    expect(screen.getByRole('switch', { name: 'Routing ON' })).toBeChecked();
  });

  it('exposes the OFF state and toggles routing', async () => {
    const user = userEvent.setup();
    const onTransport = renderToolbar(false);
    const toggle = screen.getByRole('switch', { name: 'Routing OFF' });
    expect(toggle).not.toBeChecked();
    await user.click(toggle);
    expect(onTransport).toHaveBeenCalledWith(true);
  });
});

