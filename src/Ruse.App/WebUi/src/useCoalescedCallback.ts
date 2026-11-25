import { useCallback, useEffect, useRef } from 'react';

export function useCoalescedCallback<T>(callback: (value: T) => void, delayMs = 50) {
  const callbackRef = useRef(callback);
  const pending = useRef<{ value: T } | null>(null);
  const timer = useRef<number | null>(null);

  useEffect(() => {
    callbackRef.current = callback;
  }, [callback]);

  const flush = useCallback(() => {
    if (timer.current !== null) {
      window.clearTimeout(timer.current);
      timer.current = null;
    }
    const next = pending.current;
    pending.current = null;
    if (next !== null) {
      callbackRef.current(next.value);
    }
  }, []);

  const queue = useCallback((value: T) => {
    pending.current = { value };
    if (timer.current === null) {
      timer.current = window.setTimeout(() => {
        timer.current = null;
        const next = pending.current;
        pending.current = null;
        if (next !== null) {
          callbackRef.current(next.value);
        }
      }, delayMs);
    }
  }, [delayMs]);

  useEffect(() => () => flush(), [flush]);

  return { queue, flush };
}
