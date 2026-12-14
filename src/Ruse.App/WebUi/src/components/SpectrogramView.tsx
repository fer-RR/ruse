import { useEffect, useRef } from 'react';
import { useI18n } from '../i18n';
import { useNodeTelemetry } from '../telemetry';
import { useElementVisible } from '../hooks/useElementVisible';
import { SpectrogramGlRenderer } from '../spectrogramGl';
import { base64ToBytes } from '../spectrogramCodec';

const WIDTH = 556;
const HEIGHT = 270;
const DATA_HEIGHT = 256;
const LEGEND_WIDTH = 44;
const DATA_WIDTH = WIDTH - LEGEND_WIDTH;
const FREQUENCY_REFS = [
  [20000, '20k'], [10000, '10k'], [5000, '5k'], [2000, '2k'],
  [1000, '1k'], [500, '500'], [250, '250'], [100, '100'],
] as const;

function formatHz(value: number | undefined): string {
  if (!value || !Number.isFinite(value)) return '';
  return value >= 1000 ? `${(value / 1000).toFixed(1)} kHz` : `${Math.round(value)} Hz`;
}

type Rgb = [number, number, number];

function classicColor(t: number): Rgb {
  if (t < 0.34) {
    const k = t / 0.34;
    return [10 + k * 35, 22 + k * 150, 36 + k * 160];
  }

  if (t < 0.68) {
    const k = (t - 0.34) / 0.34;
    return [45 + k * 185, 172 + k * 30, 196 - k * 120];
  }

  const k = (t - 0.68) / 0.32;
  return [230 + k * 25, 202 - k * 95, 76 - k * 40];
}

const VIRIDIS: Rgb[] = [
  [68, 1, 84], [72, 40, 120], [62, 74, 137], [49, 104, 142],
  [38, 130, 142], [31, 158, 137], [53, 183, 121], [109, 205, 89],
  [180, 222, 44], [253, 231, 37],
];

function viridisColor(t: number): Rgb {
  const scaled = Math.max(0, Math.min(1, t)) * (VIRIDIS.length - 1);
  const index = Math.min(VIRIDIS.length - 2, Math.floor(scaled));
  const blend = scaled - index;
  const from = VIRIDIS[index];
  const to = VIRIDIS[index + 1];
  return [
    from[0] + (to[0] - from[0]) * blend,
    from[1] + (to[1] - from[1]) * blend,
    from[2] + (to[2] - from[2]) * blend,
  ];
}

function buildLut(mapper: (t: number) => Rgb): Uint32Array {
  const lut = new Uint32Array(256);
  for (let value = 0; value < 256; value++) {
    const [r, g, b] = mapper(value / 255);
    lut[value] = (255 << 24) | (b << 16) | (g << 8) | r;
  }

  return lut;
}

const PALETTE_LUTS = [buildLut(classicColor), buildLut(viridisColor)];

function frequencyY(frequency: number): number {
  return DATA_HEIGHT - (Math.log(frequency / 20) / Math.log(1000)) * DATA_HEIGHT;
}

function buildOverlay(): HTMLCanvasElement {
  const overlay = document.createElement('canvas');
  overlay.width = WIDTH;
  overlay.height = HEIGHT;
  const context = overlay.getContext('2d');
  if (!context) return overlay;

  context.strokeStyle = 'rgba(255,255,255,0.08)';
  context.lineWidth = 1;
  for (const [frequency] of FREQUENCY_REFS) {
    const y = frequencyY(frequency);
    context.beginPath();
    context.moveTo(0, y);
    context.lineTo(DATA_WIDTH, y);
    context.stroke();
  }

  context.font = '9px Consolas, monospace';
  context.textBaseline = 'bottom';
  for (const [frequency, label] of FREQUENCY_REFS) {
    const y = frequencyY(frequency);
    const labelY = Math.max(9, Math.min(DATA_HEIGHT - 2, y - 1));
    const width = context.measureText(label).width;
    context.fillStyle = 'rgba(0,0,0,0.72)';
    context.fillRect(1, labelY - 9, width + 5, 10);
    context.fillStyle = 'rgba(255,255,255,0.9)';
    context.fillText(label, 3, labelY);
  }

  return overlay;
}

function buildAxis(
  floor: number,
  ceiling: number,
  contrast: number,
  palette: number,
  seconds: number,
): HTMLCanvasElement {
  const canvas = document.createElement('canvas');
  canvas.width = WIDTH;
  canvas.height = HEIGHT;
  const context = canvas.getContext('2d');
  if (!context) return canvas;

  context.font = '9px Consolas, monospace';
  context.textBaseline = 'top';
  context.fillStyle = 'rgba(255,255,255,0.62)';
  context.fillText(`-${seconds.toFixed(1)}s`, 3, DATA_HEIGHT + 3);
  const middle = `-${(seconds / 2).toFixed(1)}s`;
  context.fillText(middle, DATA_WIDTH / 2 - context.measureText(middle).width / 2, DATA_HEIGHT + 3);
  const now = '0s';
  context.fillText(now, DATA_WIDTH - context.measureText(now).width - 3, DATA_HEIGHT + 3);

  const barX = DATA_WIDTH + 7;
  const barWidth = 9;
  const barTop = 7;
  const barBottom = DATA_HEIGHT - 7;
  const barHeight = Math.max(1, barBottom - barTop);
  const curve = 1 / Math.max(0.5, Math.min(2.5, contrast));
  const lut = PALETTE_LUTS[Math.max(0, Math.min(PALETTE_LUTS.length - 1, Math.round(palette)))];
  for (let y = 0; y < barHeight; y++) {
    const normalized = 1 - y / barHeight;
    const value = Math.round(Math.pow(normalized, curve) * 255);
    const packed = lut[Math.max(0, Math.min(255, value))];
    context.fillStyle = `rgb(${packed & 0xff},${(packed >> 8) & 0xff},${(packed >> 16) & 0xff})`;
    context.fillRect(barX, barTop + y, barWidth, 1);
  }

  context.strokeStyle = 'rgba(255,255,255,0.18)';
  context.strokeRect(barX + 0.5, barTop + 0.5, barWidth - 1, barHeight - 1);

  context.font = '8px Consolas, monospace';
  context.fillStyle = 'rgba(255,255,255,0.86)';
  context.fillText(`${Math.round(ceiling)}`, barX + barWidth + 3, barTop - 1);
  const mid = Math.round((ceiling + floor) / 2);
  context.fillStyle = 'rgba(255,255,255,0.62)';
  context.fillText(`${mid}`, barX + barWidth + 3, barTop + barHeight / 2 - 4);
  context.fillText(`${Math.round(floor)}`, barX + barWidth + 3, barBottom - 8);
  context.fillStyle = 'rgba(255,255,255,0.5)';
  context.fillText('dB', barX + barWidth + 3, barTop + 11);

  return canvas;
}

export default function SpectrogramView({
  nodeId,
  floor = -100,
  ceiling = -30,
  contrast = 1,
  palette = 0,
}: {
  nodeId: string;
  floor?: number;
  ceiling?: number;
  contrast?: number;
  palette?: number;
}) {
  const { t, language } = useI18n();
  const telemetry = useNodeTelemetry(nodeId);
  const data = telemetry?.spectrogram;
  const newColumns = telemetry?.spectrogramNewColumns;
  const totalColumns = telemetry?.spectrogramTotalColumns;
  const full = telemetry?.spectrogramFull;
  const capacity = telemetry?.spectrogramColumns ?? 256;
  const bands = telemetry?.spectrogramBands ?? 256;
  const windowSeconds = telemetry?.spectrogramWindowSeconds;
  const peakHz = telemetry?.spectrogramPeakHz;
  const ref = useRef<HTMLCanvasElement>(null);
  const visible = useElementVisible(ref);
  const offscreenRef = useRef<HTMLCanvasElement | null>(null);
  const overlayRef = useRef<HTMLCanvasElement | null>(null);
  const overlayLanguageRef = useRef<string>('');
  const axisRef = useRef<HTMLCanvasElement | null>(null);
  const axisKeyRef = useRef('');
  const historyRef = useRef<Uint8Array | null>(null);
  const capacityRef = useRef(0);
  const bandsRef = useRef(0);
  const lastTotalRef = useRef(-1);
  const glRendererRef = useRef<SpectrogramGlRenderer | null>(null);
  const glCanvasRef = useRef<HTMLCanvasElement | null>(null);

  useEffect(() => {
    const canvas = document.createElement('canvas');
    canvas.width = DATA_WIDTH;
    canvas.height = DATA_HEIGHT;
    glCanvasRef.current = canvas;
    const onContextLost = (event: Event) => {
      event.preventDefault();
      glRendererRef.current?.Dispose();
      glRendererRef.current = null;
      glCanvasRef.current = null;
    };
    canvas.addEventListener('webglcontextlost', onContextLost);
    try {
      glRendererRef.current = new SpectrogramGlRenderer(canvas);
    } catch {
      glRendererRef.current = null;
      glCanvasRef.current = null;
    }

    return () => {
      canvas.removeEventListener('webglcontextlost', onContextLost);
      glRendererRef.current?.Dispose();
      glRendererRef.current = null;
      glCanvasRef.current = null;
    };
  }, []);

  useEffect(() => {
    if (!visible) return;
    const canvas = ref.current;
    const context = canvas?.getContext('2d');
    if (!canvas || !context) return;

    const bandCount = Math.max(1, Math.floor(bands));
    const cap = Math.max(1, Math.floor(capacity));
    const structureChanged = cap !== capacityRef.current || bandCount !== bandsRef.current;
    const bytes = base64ToBytes(data);
    const total = totalColumns ?? 0;
    let isFull = full === true || lastTotalRef.current < 0 || total < lastTotalRef.current || structureChanged;
    const glRenderer = glRendererRef.current;
    const glCanvas = glCanvasRef.current;
    const paletteLut = PALETTE_LUTS[
      Math.max(0, Math.min(PALETTE_LUTS.length - 1, Math.round(palette)))
    ];

    if (glRenderer && glCanvas) {
      glRenderer.Ensure(cap, bandCount);
      glRenderer.SetPalette(palette, paletteLut);
      if (bytes && bytes.length > 0) {
        if (isFull) {
          glRenderer.UploadFull(bytes);
        } else {
          const count = Math.max(0, Math.min(newColumns ?? 0, cap));
          const available = Math.min(count, Math.floor(bytes.length / bandCount));
          if (available > 0) glRenderer.UploadColumns(bytes, available);
        }
      } else if (isFull) {
        glRenderer.Clear();
      }

      glRenderer.Render();
      context.clearRect(0, 0, WIDTH, HEIGHT);
      context.drawImage(glCanvas, 0, 0);
      lastTotalRef.current = total;
    } else {
      let offscreen = offscreenRef.current;
      if (!offscreen || structureChanged) {
        offscreen = document.createElement('canvas');
        offscreen.width = cap;
        offscreen.height = bandCount;
        offscreenRef.current = offscreen;
        historyRef.current = new Uint8Array(cap * bandCount);
        lastTotalRef.current = -1;
        isFull = true;
      }

      const history = historyRef.current!;
      const offContext = offscreen.getContext('2d');
      if (!offContext) return;

      const drawColumns = (columns: number, startColumn: number) => {
        const image = offContext.createImageData(columns, bandCount);
        const pixels = new Uint32Array(image.data.buffer);
        for (let row = 0; row < bandCount; row++) {
          const band = bandCount - 1 - row;
          const rowOffset = row * columns;
          for (let column = 0; column < columns; column++) {
            const value = history[(startColumn + column) * bandCount + band];
            pixels[rowOffset + column] = paletteLut[value];
          }
        }

        offContext.putImageData(image, startColumn, 0);
      };

      if (isFull) {
        history.fill(0);
        if (bytes) {
          const length = Math.min(bytes.length, cap * bandCount);
          history.set(bytes.subarray(0, length));
        }

        drawColumns(cap, 0);
        lastTotalRef.current = total;
      } else if (bytes) {
        const count = Math.max(0, Math.min(newColumns ?? 0, cap));
        const available = Math.min(count, Math.floor(bytes.length / bandCount));
        if (available > 0) {
          const samples = available * bandCount;
          if (available < cap) {
            history.copyWithin(0, samples);
            offContext.drawImage(offscreen, -available, 0);
          } else {
            history.fill(0);
          }

          const destination = (cap - available) * bandCount;
          history.set(bytes.subarray(0, samples), destination);
          drawColumns(available, cap - available);
        }

        lastTotalRef.current = total;
      }

      context.clearRect(0, 0, WIDTH, HEIGHT);
      context.imageSmoothingEnabled = true;
      context.imageSmoothingQuality = 'high';
      context.drawImage(offscreen, 0, 0, cap, bandCount, 0, 0, DATA_WIDTH, DATA_HEIGHT);
    }

    capacityRef.current = cap;
    bandsRef.current = bandCount;

    if (!overlayRef.current || overlayLanguageRef.current !== language) {
      overlayRef.current = buildOverlay();
      overlayLanguageRef.current = language;
    }

    if (overlayRef.current) {
      context.drawImage(overlayRef.current, 0, 0);
    }

    const seconds = windowSeconds && Number.isFinite(windowSeconds)
      ? windowSeconds
      : Math.max(1, capacity) / 31.25;
    const axisKey = `${floor}|${ceiling}|${contrast}|${palette}|${seconds.toFixed(2)}`;
    if (!axisRef.current || axisKeyRef.current !== axisKey) {
      axisRef.current = buildAxis(floor, ceiling, contrast, palette, seconds);
      axisKeyRef.current = axisKey;
    }

    if (axisRef.current) {
      context.drawImage(axisRef.current, 0, 0);
    }
  }, [data, newColumns, totalColumns, full, capacity, bands, language, t, floor, ceiling, contrast, palette, visible]);

  const seconds = windowSeconds && Number.isFinite(windowSeconds)
    ? windowSeconds
    : Math.max(1, capacity) / 31.25;

  return (
    <div className={`spectrogram-view ${bands >= 1024 ? 'spectrogram-ultra' : bands >= 512 ? 'spectrogram-tall' : ''}`}>
      <canvas ref={ref} width={WIDTH} height={HEIGHT} aria-label={t('Live spectrogram')} />
      <div className="spectrum-meta">
        <span>{t('{seconds} s window', { seconds: seconds.toFixed(1) })}</span>
        <strong>{formatHz(peakHz)}</strong>
      </div>
    </div>
  );
}
