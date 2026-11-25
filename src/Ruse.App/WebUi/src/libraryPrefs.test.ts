import { describe, expect, it } from 'vitest';
import { LIBRARY_EXPANDED_KEY, loadExpandedSections } from './libraryPrefs';

describe('library section preferences', () => {
  it('keeps the VST3 section collapsed by default', () => {
    expect(loadExpandedSections(() => null)).toEqual({ plugins: false });
  });

  it('preserves explicit expansion', () => {
    const stored = JSON.stringify({ plugins: true, effects: false, media: true });
    expect(loadExpandedSections(() => stored)).toEqual({
      plugins: true,
      effects: false,
      media: true,
    });
  });

  it('falls back safely on invalid storage', () => {
    expect(loadExpandedSections(key => key === LIBRARY_EXPANDED_KEY ? '{' : null))
      .toEqual({ plugins: false });
  });
});
