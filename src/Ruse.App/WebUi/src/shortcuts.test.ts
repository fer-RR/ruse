import { describe, expect, it } from 'vitest';
import {
  isInteractiveTarget, isSpaceOwnedByControl, isTimelineTransportTarget, shouldIgnoreShortcut,
} from './shortcuts';

describe('shortcut guards', () => {
  it('treats form controls and menu items as interactive', () => {
    expect(isInteractiveTarget({ tagName: 'BUTTON' })).toBe(true);
    expect(isInteractiveTarget({ tagName: 'INPUT' })).toBe(true);
    expect(isInteractiveTarget({ tagName: 'DIV', isContentEditable: true })).toBe(true);
    expect(isInteractiveTarget({
      closest: (selector: string) => selector.includes('button') ? {} : null,
    })).toBe(true);
    expect(isInteractiveTarget({ tagName: 'DIV' })).toBe(false);
    expect(isInteractiveTarget(null)).toBe(false);
  });

  it('ignores plain shortcuts on controls but allows modifier shortcuts', () => {
    expect(shouldIgnoreShortcut({ target: { tagName: 'BUTTON' } }, false)).toBe(true);
    expect(shouldIgnoreShortcut({ target: { tagName: 'BUTTON' }, ctrlKey: true }, false)).toBe(false);
    expect(shouldIgnoreShortcut({ target: { tagName: 'DIV' } }, false)).toBe(false);
  });

  it('ignores shortcuts while a modal is open or the event was handled', () => {
    expect(shouldIgnoreShortcut({ target: { tagName: 'DIV' } }, true)).toBe(true);
    expect(shouldIgnoreShortcut({ defaultPrevented: true, target: { tagName: 'DIV' } }, false)).toBe(true);
  });

  it('keeps Space on toggles but gives it to the timeline from transport controls', () => {
    expect(isSpaceOwnedByControl({ tagName: 'BUTTON' })).toBe(false);
    expect(isSpaceOwnedByControl({ tagName: 'DIV' })).toBe(false);
    expect(isSpaceOwnedByControl({
      tagName: 'INPUT',
      closest: (selector: string) => selector.includes('checkbox') ? {} : null,
    })).toBe(true);
    expect(isSpaceOwnedByControl({ tagName: 'BUTTON', closest: () => null })).toBe(false);
    expect(isSpaceOwnedByControl(null)).toBe(false);

    expect(isTimelineTransportTarget({
      tagName: 'BUTTON',
      closest: (selector: string) => selector.includes('timeline-transport') ? {} : null,
    })).toBe(true);
    expect(isTimelineTransportTarget({ tagName: 'BUTTON', closest: () => null })).toBe(false);
    expect(isTimelineTransportTarget(null)).toBe(false);
  });

  it('treats pattern owners and links as interactive', () => {
    expect(isInteractiveTarget({
      tagName: 'SUMMARY',
      closest: (selector: string) => selector.includes('summary') ? {} : null,
    })).toBe(true);
    expect(isInteractiveTarget({
      tagName: 'A',
      closest: (selector: string) => selector.includes('a[href]') ? {} : null,
    })).toBe(true);
  });
});
