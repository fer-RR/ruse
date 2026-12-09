import { memo } from 'react';
import { LayoutTemplate, Play, Square, X } from 'lucide-react';
import type { FrameModel } from '../types';

const FRAME_HANDLES = ['n', 's', 'e', 'w', 'ne', 'nw', 'se', 'sw'] as const;
export type FrameHandle = typeof FRAME_HANDLES[number];

type Translator = (text: string, vars?: Record<string, string | number>) => string;

interface FrameLayerProps {
  frames: FrameModel[];
  frameDraft: FrameModel | null;
  altPressed: boolean;
  playersByFrame: Map<string, string[]>;
  t: Translator;
  onMove: (event: React.PointerEvent<HTMLDivElement>, frame: FrameModel) => void;
  onResize: (
    event: React.PointerEvent<HTMLDivElement>,
    frame: FrameModel,
    handle: FrameHandle,
  ) => void;
  onRename: (frame: FrameModel) => void;
  onSaveTemplate: (frame: FrameModel) => void;
  onRemove: (frame: FrameModel) => void;
  onPlayFrame: (frameId: string) => void;
  onStopFrame: (frameId: string) => void;
}

function FrameLayer({
  frames,
  frameDraft,
  altPressed,
  playersByFrame,
  t,
  onMove,
  onResize,
  onRename,
  onSaveTemplate,
  onRemove,
  onPlayFrame,
  onStopFrame,
}: FrameLayerProps) {
  return (
    <div className={`ruse-frame-layer ${altPressed ? 'alt' : ''}`}>
      {frameDraft && (
        <div
          className="ruse-frame draft"
          style={{
            left: frameDraft.x,
            top: frameDraft.y,
            width: frameDraft.width,
            height: frameDraft.height,
          }}
        />
      )}
      {frames.map(frame => {
        const playerIds = playersByFrame.get(frame.id);
        return (
          <div
            className="ruse-frame"
            key={frame.id}
            style={{ left: frame.x, top: frame.y, width: frame.width, height: frame.height }}
          >
            <div className="ruse-frame-header" onPointerDown={event => onMove(event, frame)}>
              <span
                className="ruse-frame-title"
                title={t('Double-click to rename')}
                onDoubleClick={event => {
                  event.stopPropagation();
                  onRename(frame);
                }}
              >
                {frame.name || t('Group')}
              </span>
              {playerIds && (
                <>
                  <button
                    className="ruse-frame-remove ruse-frame-play"
                    title={t('Play all file players in this group')}
                    aria-label={t('Play all file players in this group')}
                    onPointerDown={event => event.stopPropagation()}
                    onClick={event => {
                      event.stopPropagation();
                      onPlayFrame(frame.id);
                    }}
                  >
                    <Play size={10} />
                  </button>
                  <button
                    className="ruse-frame-remove ruse-frame-stop"
                    title={t('Stop all file players in this group')}
                    aria-label={t('Stop all file players in this group')}
                    onPointerDown={event => event.stopPropagation()}
                    onClick={event => {
                      event.stopPropagation();
                      onStopFrame(frame.id);
                    }}
                  >
                    <Square size={10} />
                  </button>
                </>
              )}
              <button
                className="ruse-frame-remove ruse-frame-save"
                title={t('Save as template')}
                aria-label={t('Save {name} as template', { name: frame.name })}
                onPointerDown={event => event.stopPropagation()}
                onClick={event => {
                  event.stopPropagation();
                  onSaveTemplate(frame);
                }}
              >
                <LayoutTemplate size={11} />
              </button>
              <button
                className="ruse-frame-remove"
                title={t('Remove group')}
                aria-label={t('Remove {name}', { name: frame.name })}
                onPointerDown={event => event.stopPropagation()}
                onClick={event => {
                  event.stopPropagation();
                  onRemove(frame);
                }}
              >
                <X size={11} />
              </button>
            </div>
            {FRAME_HANDLES.map(handle => (
              <div
                key={handle}
                className={`ruse-frame-handle ${handle}`}
                onPointerDown={event => onResize(event, frame, handle)}
              />
            ))}
          </div>
        );
      })}
    </div>
  );
}

// The handlers read current nodes/settings through refs, so their identity is
// not part of the visual state. Skip FrameLayer while nodes drag.
export default memo(FrameLayer, (previous, next) =>
  previous.frames === next.frames &&
  previous.frameDraft === next.frameDraft &&
  previous.altPressed === next.altPressed &&
  previous.playersByFrame === next.playersByFrame &&
  previous.onPlayFrame === next.onPlayFrame &&
  previous.onStopFrame === next.onStopFrame &&
  previous.t === next.t);
