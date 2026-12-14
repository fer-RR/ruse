import { renderToStaticMarkup } from 'react-dom/server';
import { describe, expect, it, vi } from 'vitest';
import AudioEngineSettings from './AudioEngineSettings';
import { demoSettings } from '../demo';

vi.mock('../audioOptimizer', () => ({
  useAudioOptimizer: () => ({
    state: { status: 'idle', progress: 0, message: '' },
    run: () => {},
  }),
}));

describe('AudioEngineSettings', () => {
  it('presents profiles first and locks timing in low latency', () => {
    const html = renderToStaticMarkup(
      <AudioEngineSettings
        settings={{
          ...demoSettings,
          audioAutoMode: false,
          lowLatencyMode: true,
          audioBlockSizeMs: 10,
          outputBufferMode: 'manual',
          outputBufferManualMs: 20,
          engineCushionMode: 'manual',
          engineCushionManualMs: 30,
        }}
        onChange={() => {}}
      />
    );

    expect(html).toContain('aria-pressed="true" class="audio-profile-card selected"');
    expect(html).toContain('Test and apply');
    expect(html).toContain('Timing is managed by Low latency. Switch to Custom to edit it.');
    expect(html).toContain('Bypassed (direct callback)');
    expect(html).toContain('Low latency uses a 5 ms capture target.');
    expect(html).not.toContain('Manual output buffer target');
    expect(html).not.toContain('Manual render queue target');
    expect(html).not.toContain('value="30"');
    expect(html).not.toContain('Elastic render queue');
  });

  it('disables shared and raw output when exclusive output is on', () => {
    const html = renderToStaticMarkup(
      <AudioEngineSettings
        settings={{
          ...demoSettings,
          audioAutoMode: false,
          lowLatencyMode: false,
          exclusiveOutput: true,
        }}
        onChange={() => {}}
      />
    );

    expect(html).toContain('Exclusive output overrides shared low-latency and raw output.');
    expect(html).toMatch(/Windows low-latency shared output[\s\S]*?<input type="checkbox" role="switch"[^>]*disabled/);
    expect(html).toMatch(/Raw WASAPI output[\s\S]*?<input type="checkbox" role="switch"[^>]*disabled/);
  });

  it('keeps automatic timing read-only and selects the custom card only in custom mode', () => {
    const automatic = renderToStaticMarkup(
      <AudioEngineSettings
        settings={{ ...demoSettings, audioAutoMode: true, lowLatencyMode: true }}
        onChange={() => {}}
      />
    );
    expect(automatic).toContain('aria-pressed="true" class="audio-profile-card selected"');
    expect(automatic).toContain('Timing is managed by Automatic. Switch to Custom to edit it.');
    expect(automatic).toContain('<select disabled="">');

    const custom = renderToStaticMarkup(
      <AudioEngineSettings
        settings={{ ...demoSettings, audioAutoMode: false, lowLatencyMode: false }}
        onChange={() => {}}
      />
    );
    expect(custom).toContain('Elastic render queue');
    expect(custom).not.toContain('Timing is managed by Custom. Switch to Custom to edit it.');
  });

  it('offers a graph sample rate choice with an automatic default', () => {
    const html = renderToStaticMarkup(
      <AudioEngineSettings
        settings={{ ...demoSettings, graphSampleRate: '96000' }}
        onChange={() => {}}
      />
    );
    expect(html).toContain('Graph sample rate');
    expect(html).toContain('Auto (follow output)');
    expect(html).toContain('96 kHz');
  });

  it('offers optional TPDF dither for 16-bit output', () => {
    const html = renderToStaticMarkup(
      <AudioEngineSettings
        settings={{ ...demoSettings, outputDither: true }}
        onChange={() => {}}
      />
    );
    expect(html).toContain('TPDF dither (16-bit output)');
    expect(html).toContain('Ignored on float and 24-bit endpoints');
    expect(html).toMatch(/TPDF dither \(16-bit output\)[\s\S]*?checked=""/);
  });
});
