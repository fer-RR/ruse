import { renderToStaticMarkup } from 'react-dom/server';
import { describe, expect, it } from 'vitest';
import AudioLatencySummary from './AudioLatencySummary';
import { demoSettings } from '../demo';

describe('AudioLatencySummary', () => {
  it('shows Auto values and ignores a stale low-latency mode', () => {
    const html = renderToStaticMarkup(
      <AudioLatencySummary settings={{ ...demoSettings, audioAutoMode: true, lowLatencyMode: true }} />
    );

    expect(html).toContain('Automatic (5 ms)');
    expect(html).toContain('Automatic (10 ms)');
    expect(html).toContain('Balanced (2 device periods)');
    expect(html).not.toContain('Direct graph (no render queue)');
  });

  it('clamps a manual render queue to the processing block', () => {
    const html = renderToStaticMarkup(
      <AudioLatencySummary
        settings={{
          ...demoSettings,
          audioAutoMode: false,
          lowLatencyMode: false,
          audioBlockSizeMs: 10,
          engineCushionMode: 'manual',
          engineCushionManualMs: 2,
          outputBufferMode: 'manual',
          outputBufferManualMs: 8,
        }}
      />
    );

    expect(html).toContain('10 ms');
    expect(html).toContain('8 ms');
    expect(html).not.toContain('2 ms');
  });

  it('shows direct master output even outside the 2.5 ms profile', () => {
    const html = renderToStaticMarkup(
      <AudioLatencySummary
        settings={{
          ...demoSettings,
          audioAutoMode: false,
          lowLatencyMode: false,
          directMasterOutput: true,
          audioBlockSizeMs: 5,
          outputBufferMode: 'balanced',
        }}
      />
    );

    expect(html).toContain('Bypassed (direct callback)');
    expect(html).not.toContain('Balanced (2 device periods)');
  });

  it('shows the direct low-latency profile when Auto is off', () => {
    const html = renderToStaticMarkup(
      <AudioLatencySummary settings={{ ...demoSettings, audioAutoMode: false, lowLatencyMode: true }} />
    );

    expect(html).toContain('2.5 ms');
    expect(html).toContain('Bypassed (direct callback)');
    expect(html).not.toContain('2 blocks (10 ms)');
    expect(html).not.toContain('Direct graph (no render queue)');
  });
});

