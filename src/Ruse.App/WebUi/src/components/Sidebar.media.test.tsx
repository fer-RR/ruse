// @vitest-environment jsdom
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { MediaBin } from './Sidebar';
import type { MediaListModel } from '../types';

const media: MediaListModel = {
  folders: [{ path: 'C:/media', name: 'Media', exists: true }],
  files: [
    {
      path: 'C:/media/one.wav',
      name: 'one.wav',
      folder: 'C:/media',
      extension: 'wav',
      sizeBytes: 1024,
      modifiedUtc: '2026-01-01T00:00:00Z',
    },
    {
      path: 'C:/media/two.wav',
      name: 'two.wav',
      folder: 'C:/media',
      extension: 'wav',
      sizeBytes: 2048,
      modifiedUtc: '2026-01-02T00:00:00Z',
    },
  ],
};

describe('MediaBin keyboard support', () => {
  it('moves through media options and opens the context menu from the keyboard', async () => {
    const user = userEvent.setup();
    render(<MediaBin media={media} waveforms={{}} query="" />);

    const list = screen.getByRole('listbox');
    const options = within(list).getAllByRole('option');
    expect(options).toHaveLength(2);
    options[0].focus();
    await user.keyboard('{ArrowDown}');
    expect(options[1]).toHaveFocus();

    await user.keyboard('{ContextMenu}');
    await waitFor(() => expect(screen.getByRole('menu')).toBeInTheDocument());
    await waitFor(() =>
      expect(screen.getByRole('menuitem', { name: /Add to canvas/ })).toHaveFocus());

    await user.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByRole('menu')).not.toBeInTheDocument());
    expect(options[1]).toHaveFocus();
  });
});

