// @vitest-environment jsdom
import axe from 'axe-core';
import { render } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { Toolbar } from './Chrome';

const noop = () => {};

describe('accessibility smoke', () => {
  it('has no serious axe violations in the toolbar', async () => {
    const { container } = render(
      <Toolbar
        running={false}
        audioPlaying={false}
        micMuted={false}
        canUndo
        canRedo={false}
        undoLabel="add"
        redoLabel=""
        onTransport={noop}
        onRefresh={noop}
        onSave={noop}
        onLoad={noop}
        onClear={noop}
        onUndo={noop}
        onRedo={noop}
        onTidy={noop}
        onMicMute={noop}
        onSettings={noop}
        mixerOpen
        onMixer={noop}
        diagnosticsOpen={false}
        onDiagnostics={noop}
        timelineOpen={false}
        onTimeline={noop}
        onCheckRoute={noop}
      />,
    );

    const results = await axe.run(container, {
      rules: {
        // jsdom has no layout/paint, so axe cannot evaluate rendered contrast.
        'color-contrast': { enabled: false },
      },
    });
    const serious = results.violations.filter(
      violation => violation.impact === 'serious' || violation.impact === 'critical',
    );
    expect(serious.map(violation => violation.id)).toEqual([]);
  });
});

