import { renderToStaticMarkup } from 'react-dom/server';
import { describe, expect, it, vi } from 'vitest';
import LyricsPanel from './LyricsPanel';
import type { LyricsState } from '../types';

const state: LyricsState = {
  nodeId: 'karaoke',
  status: 'synced',
  title: 'Bohemian Rhapsody',
  artist: 'Queen',
  album: '',
  provider: 'LRCLIB',
  offsetMs: 0,
  instrumental: false,
  lines: [
    { startMs: 0, endMs: 7000, text: 'Is this the real life?' },
    { startMs: 7000, endMs: 14000, text: 'Is this just fantasy?' },
  ],
};

describe('LyricsPanel', () => {
  it('renders the current synced line and provider', () => {
    const html = renderToStaticMarkup(
      <LyricsPanel
        state={state}
        onOffset={vi.fn()}
        onRefresh={vi.fn()}
        onImport={vi.fn()}
        onClear={vi.fn()}
        onClose={vi.fn()}
      />,
    );

    expect(html).toContain('Bohemian Rhapsody');
    expect(html).toContain('Is this the real life?');
    expect(html).toContain('LRCLIB');
    expect(html).toContain('Offset');
  });
});
