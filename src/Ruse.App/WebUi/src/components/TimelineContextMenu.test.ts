import { describe, expect, it } from 'vitest';
import { clampContextMenuPosition } from './TimelineContextMenu';

describe('TimelineContextMenu', () => {
  it('keeps a menu fully inside the viewport', () => {
    expect(clampContextMenuPosition(500, 500, 232, 400, 550, 550))
      .toEqual({ left: 310, top: 142 });
  });

  it('clamps menus opened near the top-left edge', () => {
    expect(clampContextMenuPosition(-20, -10, 232, 120, 800, 600))
      .toEqual({ left: 8, top: 8 });
  });

  it('pins oversized menus to the margin for scrolling', () => {
    expect(clampContextMenuPosition(300, 300, 232, 900, 800, 600))
      .toEqual({ left: 300, top: 8 });
  });
});
