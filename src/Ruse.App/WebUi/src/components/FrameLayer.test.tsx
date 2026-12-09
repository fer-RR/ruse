// @vitest-environment jsdom
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import FrameLayer from './FrameLayer';
import type { FrameModel } from '../types';

afterEach(cleanup);

const noop = () => {};
const t = (text: string) => text;

const frames: FrameModel[] = [
  { id: 'with-players', name: 'Stems', x: 0, y: 0, width: 400, height: 300 },
  { id: 'empty', name: 'Other', x: 500, y: 0, width: 400, height: 300 },
];

function renderLayer(
  playersByFrame: Map<string, string[]>,
  onPlayFrame = vi.fn(),
  onStopFrame = vi.fn(),
) {
  render(
    <FrameLayer
      frames={frames}
      frameDraft={null}
      altPressed={false}
      playersByFrame={playersByFrame}
      t={t}
      onMove={noop}
      onResize={noop}
      onRename={noop}
      onSaveTemplate={noop}
      onRemove={noop}
      onPlayFrame={onPlayFrame}
      onStopFrame={onStopFrame}
    />,
  );
  return { onPlayFrame, onStopFrame };
}

describe('FrameLayer transport', () => {
  it('shows the transport only for frames that contain file players', () => {
    renderLayer(new Map([['with-players', ['player-1', 'player-2']]]));

    expect(screen.getAllByLabelText('Play all file players in this group')).toHaveLength(1);
    expect(screen.getAllByLabelText('Stop all file players in this group')).toHaveLength(1);
  });

  it('passes the frame id to the group transport', async () => {
    const user = userEvent.setup();
    const { onPlayFrame, onStopFrame } = renderLayer(
      new Map([['with-players', ['player-1']]]),
    );

    await user.click(screen.getByLabelText('Play all file players in this group'));
    await user.click(screen.getByLabelText('Stop all file players in this group'));

    expect(onPlayFrame).toHaveBeenCalledWith('with-players');
    expect(onStopFrame).toHaveBeenCalledWith('with-players');
  });
});
