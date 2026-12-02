# Ruse 0.9.32

Ruse 0.9.32 is a canvas-interaction performance pass. Dragging nodes no longer
re-renders the contents of every node, the timeline, the frame layer, or the
unaffected cables.

## What changed

- `RuseNode` now re-renders only when its `id`, `data` or selection changes.
  React Flow passes new absolute-position props on every drag frame, but the
  node body does not use them.
- `RuseEdge`, `FrameLayer` and `TimelinePanel` are memoized. Frame handlers
  read current nodes and settings through refs, so their changing identity no
  longer forces the frame layer to re-render during a drag.
- The timeline stays out of the drag render path unless its state,
  automation targets, node set or intro visibility changes.
- While the pointer is down, node shadows and edge drop-shadow filters are
  removed, existing glow/animation suppression stays, and the dragged node
  gets `will-change: transform`. This cuts repaint work without changing the
  idle look.
- The graph node count and output list are derived from the server graph
  instead of the per-frame node positions, so they stay stable while dragging.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 92/92 (Vitest) and TypeScript with no errors.
- Manual dev-browser check: dragging a node still moves it, auto-connect and
  selection still work, and the console is clean.

## Remaining follow-ups

- Isolate the `ReactFlow` subtree from the App shell so a drag only re-renders
  the canvas.
- Profile cable physics on a large graph and cap or auto-disable it past a
  cable budget.
- Consider coalescing high-polling-pointer position updates to animation
  frames.
