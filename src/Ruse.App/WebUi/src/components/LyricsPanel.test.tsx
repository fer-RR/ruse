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
    {
      startMs: 0,
      endMs: 7000,
      text: 'Is this the real life?',
      words: [
        { startMs: 0, endMs: 800, text: 'Is ' },
        { startMs: 800, endMs: 1600, text: 'this ' },
        { startMs: 1600, endMs: 4200, text: 'the real ' },
        { startMs: 4200, endMs: 7000, text: 'life?' },
      ],
    },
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
        onScore={vi.fn()}
        onClose={vi.fn()}
      />,
    );

    expect(html).toContain('Bohemian Rhapsody');
    expect(html).toContain('Sing with karaoke scoring');
    expect(html).toContain('lyrics-word active');
    expect(html).toContain('this ');
    expect(html).toContain('WORD');
    expect(html).toContain('LRCLIB');
    expect(html).toContain('Offset');
    expect(html).toContain('Move lyrics panel');
  });
});
