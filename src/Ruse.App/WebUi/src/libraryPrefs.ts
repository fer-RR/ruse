export const LIBRARY_EXPANDED_KEY = 'ruse.libraryExpanded.v1';

/**
 * Loads persisted library section expansion. The VST3 section defaults to
 * collapsed so its plugin scan stays lazy until the user opens it.
 */
export function loadExpandedSections(
  read: (key: string) => string | null = key => localStorage.getItem(key),
): Record<string, boolean> {
  try {
    const raw = read(LIBRARY_EXPANDED_KEY);
    const parsed = raw ? JSON.parse(raw) as unknown : null;
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return {
        plugins: false,
        ...Object.fromEntries(Object.entries(parsed as Record<string, unknown>)
          .filter((entry): entry is [string, boolean] => typeof entry[1] === 'boolean')),
      };
    }
  } catch {
  }

  return { plugins: false };
}
