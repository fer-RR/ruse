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
  it('locks engine queue controls that direct low-latency mode ignores', () => {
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
    expect(html).toContain(
      'Direct low-latency mode sends the graph straight to the device, so the output pump buffer is bypassed; the engine queue and device period still apply.'
    );
    expect(html).toContain('Bypassed (direct callback)');
    expect(html).not.toContain('Manual output buffer target');
    expect(html).not.toContain('Manual render queue target');
    expect(html).not.toContain('value="30"');
    expect(html).not.toContain('Elastic render queue');
  });
});
