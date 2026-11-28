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
  it('shows the forced direct low-latency values instead of stale manual settings', () => {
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

    expect(html).toContain('Direct low-latency mode forces 2.5 ms.');
    expect(html).toContain('Direct low-latency mode forces Low (1 device period).');
    expect(html).toContain('Bypassed');
    expect(html).not.toContain('Manual output buffer target');
    expect(html).not.toContain('Manual render queue target');
  });
});
