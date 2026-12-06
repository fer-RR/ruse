import { useMemo, useRef, useState } from 'react';
import type { MouseEvent as ReactMouseEvent } from 'react';
import { useI18n } from '../i18n';
import { buildHearingProfile, createAudiogramFromPoints } from '../audiogram';
import type { AudiogramData, AudiogramPoint, Ear, HearingProfile } from '../audiogram';
import { detectColoredAudiogramMarks, photoDbForY, photoFrequencyForX } from '../audiogramPhoto';
import type { DetectedAudiogramMark } from '../audiogramPhoto';
import { Modal } from './Dialogs';

const REFERENCE_FREQUENCIES = [125, 250, 500, 1000, 2000, 4000, 8000] as const;
const REFERENCE_LEVELS = [-10, 0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120] as const;

type CalibrationStep = 'frequency-1' | 'frequency-2' | 'level-1' | 'level-2' | 'points';

interface Calibration {
  frequency1: number;
  frequency2: number;
  level1: number;
  level2: number;
  x1: number | null;
  x2: number | null;
  y1: number | null;
  y2: number | null;
}

interface PhotoPoint {
  id: number;
  x: number;
  y: number;
  ear: Ear;
}

interface MappedPoint extends PhotoPoint {
  frequency: number;
  dbHl: number;
}

function clamp(value: number, min: number, max: number): number {
  return Math.max(min, Math.min(max, value));
}

function samePoint(a: { x: number; y: number }, b: { x: number; y: number }, distance = 0.012): boolean {
  return Math.hypot(a.x - b.x, a.y - b.y) < distance;
}

function isCalibrated(calibration: Calibration): boolean {
  return calibration.x1 != null && calibration.x2 != null && calibration.x1 !== calibration.x2 &&
    calibration.y1 != null && calibration.y2 != null && calibration.y1 !== calibration.y2;
}

function mergePhotoPoints(points: PhotoPoint[], additions: Array<{ x: number; y: number; ear: Ear }>): PhotoPoint[] {
  const next = [...points];
  let id = next.reduce((highest, point) => Math.max(highest, point.id), 0);
  for (const addition of additions) {
    const index = next.findIndex(point => point.ear === addition.ear && samePoint(point, addition));
    if (index >= 0) {
      next[index] = { ...next[index], x: addition.x, y: addition.y };
    } else {
      next.push({ ...addition, id: ++id });
    }
  }
  return next;
}

export default function AudiogramPhotoImport({
  fileName,
  imageUrl,
  onClose,
  onReady,
}: {
  fileName: string;
  imageUrl: string;
  onClose: () => void;
  onReady: (audiogram: AudiogramData, profile: HearingProfile) => void;
}) {
  const { t } = useI18n();
  const imageRef = useRef<HTMLImageElement>(null);
  const [imageLoaded, setImageLoaded] = useState(false);
  const [step, setStep] = useState<CalibrationStep>('frequency-1');
  const [ear, setEar] = useState<Ear>('left');
  const [points, setPoints] = useState<PhotoPoint[]>([]);
  const [message, setMessage] = useState('');
  const [detecting, setDetecting] = useState(false);
  const [zoom, setZoom] = useState(1);
  const [calibration, setCalibration] = useState<Calibration>({
    frequency1: 250,
    frequency2: 8000,
    level1: 0,
    level2: 100,
    x1: null,
    x2: null,
    y1: null,
    y2: null,
  });

  const calibrated = isCalibrated(calibration);
  const mappedPoints = useMemo(() => {
    if (!calibrated) return [];
    const keyed = new Map<string, MappedPoint>();
    for (const point of points) {
      const frequency = photoFrequencyForX(
        point.x,
        calibration.x1!,
        calibration.x2!,
        calibration.frequency1,
        calibration.frequency2,
      );
      const dbHl = photoDbForY(
        point.y,
        calibration.y1!,
        calibration.y2!,
        calibration.level1,
        calibration.level2,
      );
      if (frequency == null || dbHl == null) continue;
      keyed.set(`${point.ear}:${frequency}`, { ...point, frequency, dbHl });
    }
    return [...keyed.values()].sort((a, b) =>
      a.ear.localeCompare(b.ear) || a.frequency - b.frequency);
  }, [points, calibration, calibrated]);

  const left = mappedPoints.filter(point => point.ear === 'left');
  const right = mappedPoints.filter(point => point.ear === 'right');
  const canUse = calibrated && mappedPoints.length > 0;

  const updateCalibration = (patch: Partial<Calibration>) => {
    setCalibration(current => ({ ...current, ...patch }));
  };

  const resetAxes = () => {
    setCalibration(current => ({
      ...current,
      x1: null,
      x2: null,
      y1: null,
      y2: null,
    }));
    setStep('frequency-1');
    setPoints([]);
    setMessage('');
  };

  const removePoint = (id: number) => {
    setPoints(current => current.filter(point => point.id !== id));
  };

  const handleImageClick = (event: ReactMouseEvent<HTMLDivElement>) => {
    if (!imageLoaded && !imageRef.current?.complete) return;
    const rect = event.currentTarget.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return;
    const x = clamp((event.clientX - rect.left) / rect.width, 0, 1);
    const y = clamp((event.clientY - rect.top) / rect.height, 0, 1);

    if (step === 'frequency-1') {
      updateCalibration({ x1: x });
      setStep('frequency-2');
      setMessage('');
      return;
    }
    if (step === 'frequency-2') {
      if (calibration.x1 == null || x <= calibration.x1 + 0.02) {
        setMessage(t('Click the right reference line after the left one.'));
        return;
      }
      updateCalibration({ x2: x });
      setStep('level-1');
      setMessage('');
      return;
    }
    if (step === 'level-1') {
      updateCalibration({ y1: y });
      setStep('level-2');
      setMessage('');
      return;
    }
    if (step === 'level-2') {
      if (calibration.y1 == null || y <= calibration.y1 + 0.02) {
        setMessage(t('Click the lower reference line after the upper one.'));
        return;
      }
      updateCalibration({ y2: y });
      setStep('points');
      setMessage(t('Axes calibrated. Now click each threshold symbol.'));
      return;
    }

    const frequency = photoFrequencyForX(
      x,
      calibration.x1!,
      calibration.x2!,
      calibration.frequency1,
      calibration.frequency2,
    );
    const dbHl = photoDbForY(
      y,
      calibration.y1!,
      calibration.y2!,
      calibration.level1,
      calibration.level2,
    );
    if (frequency == null || dbHl == null) {
      setMessage(t('Set the axis references first.'));
      return;
    }

    setPoints(current => {
      const next = current.filter(point => {
        if (point.ear !== ear) return true;
        return photoFrequencyForX(
          point.x,
          calibration.x1!,
          calibration.x2!,
          calibration.frequency1,
          calibration.frequency2,
        ) !== frequency;
      });
      const id = next.reduce((highest, point) => Math.max(highest, point.id), 0) + 1;
      return [...next, { id, x, y, ear }];
    });
    setMessage('');
  };

  const detectMarks = () => {
    const image = imageRef.current;
    if (!image || !calibrated || detecting) return;
    setDetecting(true);
    setMessage('');
    requestAnimationFrame(() => {
      try {
        const maxEdge = 1200;
        const scale = Math.min(1, maxEdge / Math.max(image.naturalWidth, image.naturalHeight));
        const width = Math.max(1, Math.round(image.naturalWidth * scale));
        const height = Math.max(1, Math.round(image.naturalHeight * scale));
        const canvas = document.createElement('canvas');
        canvas.width = width;
        canvas.height = height;
        const context = canvas.getContext('2d', { willReadFrequently: true });
        if (!context) {
          setMessage(t('Could not read the image.'));
          return;
        }
        context.drawImage(image, 0, 0, width, height);
        const pixels = context.getImageData(0, 0, width, height).data;
        const xMin = Math.min(calibration.x1!, calibration.x2!) - 0.08;
        const xMax = Math.max(calibration.x1!, calibration.x2!) + 0.08;
        const yMin = Math.min(calibration.y1!, calibration.y2!) - 0.05;
        const yMax = Math.max(calibration.y1!, calibration.y2!) + 0.05;
        const found = detectColoredAudiogramMarks(pixels, width, height)
          .filter(mark => mark.x >= xMin && mark.x <= xMax && mark.y >= yMin && mark.y <= yMax);

        const selected: DetectedAudiogramMark[] = [];
        for (const mark of found) {
          if (selected.some(existing => existing.ear === mark.ear && samePoint(existing, mark, 0.018))) continue;
          selected.push(mark);
        }

        if (selected.length === 0) {
          setMessage(t('No colored marks found.'));
          return;
        }

        setPoints(current => mergePhotoPoints(current, selected));
        setMessage(t('Detected {count} colored marks. Review them before applying.', { count: selected.length }));
      } catch {
        setMessage(t('Could not read the image.'));
      } finally {
        setDetecting(false);
      }
    });
  };

  const useThresholds = () => {
    if (!canUse) return;
    const leftPoints: AudiogramPoint[] = left.map(point => ({ frequency: point.frequency, dbHl: point.dbHl }));
    const rightPoints: AudiogramPoint[] = right.map(point => ({ frequency: point.frequency, dbHl: point.dbHl }));
    const audiogram = createAudiogramFromPoints(leftPoints, rightPoints, fileName, 'Audiogram photo');
    onReady(audiogram, buildHearingProfile(audiogram));
  };

  const stepInstruction = step === 'frequency-1'
    ? t('Click the {frequency} vertical line', { frequency: `${calibration.frequency1} Hz` })
    : step === 'frequency-2'
      ? t('Click the {frequency} vertical line', { frequency: `${calibration.frequency2} Hz` })
      : step === 'level-1'
        ? t('Click the {db} dB horizontal line', { db: calibration.level1 })
        : step === 'level-2'
          ? t('Click the {db} dB horizontal line', { db: calibration.level2 })
          : t('Click a threshold symbol');

  return (
    <Modal title={t('Import audiogram photo')} onClose={onClose} className="audiogram-photo-modal">
      <div className="audiogram-photo-body">
        <p className="audiogram-photo-note">
          {t('Use an upright, cropped image of the audiogram. Mark two reference lines on each axis, then click the threshold symbols.')}
        </p>

        <div className="audiogram-photo-reference">
          <label>
            <span>{t('Frequency axis')}</span>
            <select
              value={calibration.frequency1}
              onChange={event => updateCalibration({ frequency1: Number(event.target.value) })}
            >
              {REFERENCE_FREQUENCIES
                .filter(frequency => frequency < calibration.frequency2)
                .map(frequency => <option key={frequency} value={frequency}>{frequency} Hz</option>)}
            </select>
            <select
              value={calibration.frequency2}
              onChange={event => updateCalibration({ frequency2: Number(event.target.value) })}
            >
              {REFERENCE_FREQUENCIES
                .filter(frequency => frequency > calibration.frequency1)
                .map(frequency => <option key={frequency} value={frequency}>{frequency} Hz</option>)}
            </select>
          </label>
          <label>
            <span>{t('Level axis')}</span>
            <select
              value={calibration.level1}
              onChange={event => updateCalibration({ level1: Number(event.target.value) })}
            >
              {REFERENCE_LEVELS
                .filter(level => level < calibration.level2)
                .map(level => <option key={level} value={level}>{level} dB HL</option>)}
            </select>
            <select
              value={calibration.level2}
              onChange={event => updateCalibration({ level2: Number(event.target.value) })}
            >
              {REFERENCE_LEVELS
                .filter(level => level > calibration.level1)
                .map(level => <option key={level} value={level}>{level} dB HL</option>)}
            </select>
          </label>
          <button type="button" className="small-button" onClick={resetAxes}>{t('Reset axes')}</button>
        </div>

        <div className="audiogram-photo-instruction">
          <strong>{stepInstruction}</strong>
          <span>{mappedPoints.length > 0 ? t('{count} points placed', { count: mappedPoints.length }) : t('No points yet.')}</span>
        </div>

        <div className="audiogram-photo-zoom">
          <span>{t('Zoom')}</span>
          <button type="button" className="small-button" disabled={zoom <= 1} onClick={() => setZoom(value => Math.max(1, value - 0.5))}>−</button>
          <span>{Math.round(zoom * 100)}%</span>
          <button type="button" className="small-button" disabled={zoom >= 3} onClick={() => setZoom(value => Math.min(3, value + 0.5))}>+</button>
        </div>

        <div className="audiogram-photo-frame-wrap">
          <div className="audiogram-photo-frame" style={{ zoom }} onClick={handleImageClick}>
            <img
              ref={imageRef}
              src={imageUrl}
              alt=""
              draggable={false}
              onLoad={() => setImageLoaded(true)}
              onError={() => setMessage(t('Could not read the image.'))}
            />
            <div className="audiogram-photo-overlay">
              {calibration.x1 != null && (
                <div className="audiogram-photo-guide vertical" style={{ left: `${calibration.x1 * 100}%` }}>
                  <span>{calibration.frequency1} Hz</span>
                </div>
              )}
              {calibration.x2 != null && (
                <div className="audiogram-photo-guide vertical" style={{ left: `${calibration.x2 * 100}%` }}>
                  <span>{calibration.frequency2} Hz</span>
                </div>
              )}
              {calibration.y1 != null && (
                <div className="audiogram-photo-guide horizontal" style={{ top: `${calibration.y1 * 100}%` }}>
                  <span>{calibration.level1} dB</span>
                </div>
              )}
              {calibration.y2 != null && (
                <div className="audiogram-photo-guide horizontal" style={{ top: `${calibration.y2 * 100}%` }}>
                  <span>{calibration.level2} dB</span>
                </div>
              )}
              {points.map(point => (
                <span
                  key={point.id}
                  className={`audiogram-photo-point ${point.ear}`}
                  style={{ left: `${point.x * 100}%`, top: `${point.y * 100}%` }}
                />
              ))}
            </div>
          </div>
        </div>

        <div className="audiogram-photo-tools">
          <div className="audiogram-photo-ear">
            <button
              type="button"
              className={`small-button ${ear === 'left' ? 'active' : ''}`}
              onClick={() => setEar('left')}
            >
              {t('Left ear')}
            </button>
            <button
              type="button"
              className={`small-button ${ear === 'right' ? 'active' : ''}`}
              onClick={() => setEar('right')}
            >
              {t('Right ear')}
            </button>
          </div>
          <button type="button" className="small-button" disabled={!calibrated || detecting} onClick={detectMarks}>
            {detecting ? t('Detecting...') : t('Detect colored marks')}
          </button>
          <button
            type="button"
            className="small-button"
            disabled={points.length === 0}
            onClick={() => setPoints(current => current.slice(0, -1))}
          >
            {t('Undo last point')}
          </button>
          <button
            type="button"
            className="small-button"
            disabled={points.length === 0}
            onClick={() => setPoints([])}
          >
            {t('Clear points')}
          </button>
        </div>

        {message && <p className="audiogram-photo-message">{message}</p>}

        <div className="audiogram-photo-table-wrap">
          <table className="hearing-import-table">
            <thead>
              <tr><th>{t('Ear')}</th><th>Hz</th><th>dB HL</th><th /></tr>
            </thead>
            <tbody>
              {mappedPoints.length === 0 ? (
                <tr><td colSpan={4} className="audiogram-photo-empty">{t('No points yet.')}</td></tr>
              ) : mappedPoints.map(point => (
                <tr key={`${point.ear}-${point.frequency}`}>
                  <td>{point.ear === 'left' ? 'L' : 'R'}</td>
                  <td>{point.frequency}</td>
                  <td>{point.dbHl}</td>
                  <td>
                    <button
                      type="button"
                      className="small-button"
                      aria-label={t('Delete point')}
                      onClick={() => removePoint(point.id)}
                    >
                      {t('Delete')}
                    </button>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>

        <div className="audiogram-photo-actions">
          <button type="button" className="small-button" onClick={onClose}>{t('Cancel')}</button>
          <button type="button" className="small-button" disabled={!canUse} onClick={useThresholds}>
            {t('Use these thresholds')}
          </button>
        </div>
      </div>
    </Modal>
  );
}
