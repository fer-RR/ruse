import { useEffect, useRef } from 'react';
import { useReactFlowStoreApi } from '@xyflow/react';

const GAP = 24;
const DOT_DIAMETER = 1.15;

function positiveModulo(value: number, size: number): number {
  if (!(size > 0)) return 0;
  const remainder = value % size;
  return remainder < 0 ? remainder + size : remainder;
}

/**
 * The dotted canvas field as one CSS-painted layer.
 *
 * React Flow's Background component subscribes to the viewport store and
 * re-renders an SVG pattern on every pan. This version subscribes to the same
 * store but writes the few changing style values straight to the DOM, so
 * panning never enters React. The tiled CSS background is also cheaper than a
 * full-canvas SVG on machines that fall back to software rendering.
 */
export default function DottedBackground({ color }: { color: string }) {
  const ref = useRef<HTMLDivElement>(null);
  const { viewportStore } = useReactFlowStoreApi();

  useEffect(() => {
    const element = ref.current;
    if (!element) return;

    let frame = 0;
    const draw = () => {
      frame = 0;
      const [x, y, zoom] = viewportStore.getState().transform;
      const gap = GAP * zoom;
      const radius = Math.max(0.2, (DOT_DIAMETER * zoom) / 2);
      element.style.setProperty('--dot-gap', `${gap}px`);
      element.style.setProperty('--dot-radius', `${radius}px`);
      element.style.setProperty('--dot-x', `${positiveModulo(x, gap)}px`);
      element.style.setProperty('--dot-y', `${positiveModulo(y, gap)}px`);
    };

    // Coalesce pointer-driven viewport updates to one style write per frame.
    const schedule = () => {
      if (!frame) frame = requestAnimationFrame(draw);
    };

    draw();
    const unsubscribe = viewportStore.subscribe(schedule);
    return () => {
      unsubscribe();
      if (frame) cancelAnimationFrame(frame);
    };
  }, [viewportStore]);

  return (
    <div
      ref={ref}
      className="ruse-dot-background"
      style={{ color }}
      aria-hidden="true"
    />
  );
}
