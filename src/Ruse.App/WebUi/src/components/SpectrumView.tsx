import { useEffect, useRef } from 'react';
import { useI18n } from '../i18n';
import { useNodeTelemetry } from '../telemetry';
import { useElementVisible } from '../hooks/useElementVisible';

const WIDTH = 428;
const HEIGHT = 200;
const TOP = 5;
const BOTTOM = HEIGHT - 12;
const DEFAULT_BANDS = 256;
const BAR_COUNT = 32;
const SEGMENT_HEIGHT = 4;
const SEGMENT_GAP = 2;
const FREQUENCY_REFS = [
  [50, '50'], [100, '100'], [250, '250'], [500, '500'], [1000, '1k'],
  [2000, '2k'], [5000, '5k'], [10000, '10k'], [20000, '20k'],
] as const;

function formatHz(value: number | undefined): string {
  if (!value || !Number.isFinite(value)) return '';
  return value >= 1000 ? `${(value / 1000).toFixed(1)} kHz` : `${Math.round(value)} Hz`;
}

function dbToY(value: number, floor: number, ceiling: number): number {
  const span = Math.max(1, ceiling - floor);
  const normalized = Math.max(0, Math.min(1, (value - floor) / span));
  return BOTTOM - normalized * (BOTTOM - TOP);
}

function buildStatic(floor: number, ceiling: number): HTMLCanvasElement {
  const canvas = document.createElement('canvas');
  canvas.width = WIDTH;
  canvas.height = HEIGHT;
  const context = canvas.getContext('2d');
  if (!context) return canvas;

  context.strokeStyle = 'rgba(255,255,255,0.07)';
  context.lineWidth = 1;
  for (const db of [-60, -40, -20, 0]) {
    const y = dbToY(db, floor, ceiling);
    if (y < TOP || y > BOTTOM) continue;
    context.beginPath();
    context.moveTo(0, y);
    context.lineTo(WIDTH, y);
    context.stroke();
  }

  context.font = '9px Consolas, monospace';
  context.textBaseline = 'bottom';
  for (const [frequency, label] of FREQUENCY_REFS) {
    const x = (Math.log(frequency / 20) / Math.log(1000)) * WIDTH;
    context.strokeStyle = 'rgba(255,255,255,0.055)';
    context.beginPath();
    context.moveTo(x, TOP);
    context.lineTo(x, BOTTOM);
    context.stroke();
    context.fillStyle = 'rgba(255,255,255,0.38)';
    context.fillText(label, Math.max(1, Math.min(WIDTH - 18, x)), HEIGHT - 1);
  }

  return canvas;
}

export default function SpectrumView({
  nodeId,
  color,
  floor = -100,
  ceiling = -30,
  bars = false,
}: {
  nodeId: string;
  color: string;
  floor?: number;
  ceiling?: number;
  bars?: boolean;
}) {
  const { t } = useI18n();
  const telemetry = useNodeTelemetry(nodeId);
  const bands = telemetry?.spectrum;
  const peakHz = telemetry?.spectrumPeakHz;
  const ref = useRef<HTMLCanvasElement>(null);
  const targetsRef = useRef<number[]>([]);
  const displayRef = useRef<number[]>([]);
  const peaksRef = useRef<number[]>([]);
  const configRef = useRef({ color, floor, ceiling, t, hasBands: false, bars });
  const staticRef = useRef<HTMLCanvasElement | null>(null);
  const staticKeyRef = useRef('');
  const gradientRef = useRef<{ key: string; gradient: CanvasGradient } | null>(null);
  const wakeRef = useRef<(() => void) | null>(null);
  const dirtyRef = useRef(true);
  const visible = useElementVisible(ref);

  useEffect(() => {
    const target = bands?.length ? bands : new Array(DEFAULT_BANDS).fill(floor);
    targetsRef.current = target;
    configRef.current.hasBands = Boolean(bands?.length);
    if (displayRef.current.length !== target.length) {
      displayRef.current = target.slice();
      peaksRef.current = target.slice();
    }
    dirtyRef.current = true;
    wakeRef.current?.();
  }, [bands, floor]);

  useEffect(() => {
    configRef.current.color = color;
    configRef.current.floor = floor;
    configRef.current.ceiling = ceiling;
    configRef.current.t = t;
    configRef.current.bars = bars;
    gradientRef.current = null;
    dirtyRef.current = true;
    wakeRef.current?.();
  }, [color, floor, ceiling, t, bars]);

  useEffect(() => {
    if (!visible) return;
    let frame: number | null = null;
    let last = 0;
    let disposed = false;

    function schedule() {
      if (disposed || frame != null || document.hidden) return;
      frame = requestAnimationFrame(draw);
    }

    function draw(time: number) {
      frame = null;
      if (disposed || document.hidden) return;

      if (time - last < 33) {
        schedule();
        return;
      }

      last = time;
      let settled = true;
      const canvas = ref.current;
      const context = canvas?.getContext('2d');
      if (context) {
        const config = configRef.current;
        const target = targetsRef.current;
        const display = displayRef.current;
        const peaks = peaksRef.current;
        let changed = dirtyRef.current;
        if (display.length !== target.length) {
          display.length = 0;
          display.push(...target);
          peaks.length = 0;
          peaks.push(...target);
          changed = true;
        }

        for (let index = 0; index < display.length; index++) {
          const difference = target[index] - display[index];
          if (Math.abs(difference) < 0.04) {
            if (display[index] !== target[index]) {
              display[index] = target[index];
              changed = true;
              settled = false;
            }
          } else {
            display[index] += difference * 0.24;
            changed = true;
            settled = false;
          }

          const nextPeak = Math.max(display[index], peaks[index] - 0.45);
          if (nextPeak !== peaks[index]) {
            peaks[index] = nextPeak;
            changed = true;
            settled = false;
          }
        }

        if (changed) {
          dirtyRef.current = false;
          const staticKey = `${config.floor}:${config.ceiling}`;
          if (!staticRef.current || staticKeyRef.current !== staticKey) {
            staticRef.current = buildStatic(config.floor, config.ceiling);
            staticKeyRef.current = staticKey;
          }

          if (!gradientRef.current || gradientRef.current.key !== config.color) {
            const gradient = context.createLinearGradient(0, BOTTOM, 0, TOP);
            gradient.addColorStop(0, config.color);
            gradient.addColorStop(0.68, '#65D6D0');
            gradient.addColorStop(1, '#E5AD51');
            gradientRef.current = { key: config.color, gradient };
          }

          context.clearRect(0, 0, WIDTH, HEIGHT);

          const count = display.length;
          if (config.bars) {
            const barCount = Math.min(BAR_COUNT, count);
            const groupSize = count / barCount;
            const slot = WIDTH / Math.max(1, barCount);
            const gap = Math.max(1, slot * 0.3);
            const barWidth = Math.max(1, slot - gap);
            context.fillStyle = gradientRef.current!.gradient;
            context.globalAlpha = 0.9;
            for (let bar = 0; bar < barCount; bar++) {
              const start = Math.floor(bar * groupSize);
              const end = Math.max(start + 1, Math.floor((bar + 1) * groupSize));
              let level = -Infinity;
              for (let index = start; index < end && index < count; index++) {
                if (display[index] > level) level = display[index];
              }

              const x = bar * slot + gap / 2;
              const levelY = dbToY(level, config.floor, config.ceiling);
              for (let y = BOTTOM - SEGMENT_HEIGHT; y >= levelY; y -= SEGMENT_HEIGHT + SEGMENT_GAP) {
                context.fillRect(x, y, barWidth, SEGMENT_HEIGHT);
              }
            }

            context.globalAlpha = 1;
          } else {
            const barWidth = WIDTH / Math.max(1, count);
            context.beginPath();
            context.moveTo(0, BOTTOM);
            for (let index = 0; index < count; index++) {
              const x = index * barWidth + barWidth / 2;
              context.lineTo(x, dbToY(display[index], config.floor, config.ceiling));
            }

            context.lineTo(WIDTH, BOTTOM);
            context.closePath();
            context.fillStyle = gradientRef.current!.gradient;
            context.globalAlpha = 0.24;
            context.fill();
            context.globalAlpha = 1;

            context.beginPath();
            for (let index = 0; index < count; index++) {
              const x = index * barWidth + barWidth / 2;
              const y = dbToY(display[index], config.floor, config.ceiling);
              if (index === 0) context.moveTo(x, y); else context.lineTo(x, y);
            }

            context.strokeStyle = config.color;
            context.lineWidth = 1.4;
            context.stroke();

            context.beginPath();
            for (let index = 0; index < peaks.length; index++) {
              const x = index * barWidth + barWidth / 2;
              const y = dbToY(peaks[index], config.floor, config.ceiling);
              if (index === 0) context.moveTo(x, y); else context.lineTo(x, y);
            }

            context.strokeStyle = 'rgba(255,255,255,0.42)';
            context.lineWidth = 0.8;
            context.stroke();
          }

          if (staticRef.current) {
            context.drawImage(staticRef.current, 0, 0);
          }

          if (!config.hasBands) {
            context.fillStyle = 'rgba(255,255,255,0.22)';
            context.font = '8px system-ui, sans-serif';
            context.fillText(config.t('Waiting for signal'), 6, BOTTOM - 6);
          }
        }
      }

      // Nothing left to animate: stop the frame loop entirely and let the
      // next telemetry update wake it through wakeRef.
      if (!settled) schedule();
    }

    wakeRef.current = schedule;
    const stop = () => {
      if (frame != null) {
        cancelAnimationFrame(frame);
        frame = null;
      }
    };
    const onVisibility = () => {
      if (document.hidden) stop();
      else schedule();
    };

    schedule();
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      disposed = true;
      wakeRef.current = null;
      stop();
      document.removeEventListener('visibilitychange', onVisibility);
    };
  }, [visible]);

  return (
    <div className="spectrum-view">
      <canvas ref={ref} width={WIDTH} height={HEIGHT} aria-label={t('Live spectrum')} />
      <div className="spectrum-meta">
        <span>{t('20 Hz - 20 kHz')}</span>
        <strong>{formatHz(peakHz)}</strong>
      </div>
    </div>
  );
}
