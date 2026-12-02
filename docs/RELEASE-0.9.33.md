# Ruse 0.9.33

Ruse 0.9.33 finishes the canvas-interaction performance pass: node state now
lives in the canvas, so dragging a node no longer re-renders the App shell. It
also adds settings for the remaining expensive visual effects.

## Canvas isolation

- Node state moved into a small `graphStore` external store, and the complete
  `ReactFlow` subtree moved into `GraphCanvas`. The App shell reads nodes through
  `getGraphNodes()` only when it needs them; it no longer subscribes to drag
  updates.
- `GraphCanvas` now owns edges, edge selection, zoom, the mini-map, graph
  reconciliation, node drag/auto-connect, frame rendering and the route hint.
- The command, mixer, timeline and library remain interactive because they
  still receive their own state; they simply stay out of the drag render path.

## Visual performance settings

Under **Settings > Workspace > Visual feedback**:

- **Canvas shadows**: draws soft shadows under nodes and canvas panels. Turn it
  off on large graphs if dragging feels slow.
- **Cable glow**: draws the glow around native and selected cables. Turn it off
  to reduce repaint cost.
- **Cable physics** remains available, now labelled with its CPU cost.
- Cable animation, connector animation and signal glow remain separately
  toggleable.

The pointer-down interaction state still removes shadows and edge filters
temporarily, so dragging stays smooth even when the permanent options are on.

## Validation

- Debug build: 0 warnings, 0 errors.
- Regression: 19/19.
- Web UI: 94/94 (17 files) and TypeScript with no errors.
- Dev-browser check: dragging a node still moves it, the console is clean, and
  turning off Canvas shadows / Cable glow removes the node box shadow and edge
  filter immediately.

## Remaining follow-ups

- Profile cable physics on a large graph and cap or auto-disable it past a
  cable budget.
- Consider coalescing high-polling-pointer position changes to animation frames.
