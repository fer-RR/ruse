import { describe, expect, it } from 'vitest';
import { ensureLanguage, isLanguageLoaded, normalizeLanguage, translate } from './i18n';

describe('i18n', () => {
  it('normalizes unknown languages to English', () => {
    expect(normalizeLanguage('pt-BR')).toBe('pt-BR');
    expect(normalizeLanguage('not-a-language')).toBe('en');
    expect(normalizeLanguage(undefined)).toBe('en');
  });

  it('loads every locale chunk on demand', async () => {
    for (const language of ['pt-BR', 'es', 'fr', 'de', 'it', 'ja', 'ko', 'zh-CN'] as const) {
      await ensureLanguage(language);
      expect(isLanguageLoaded(language)).toBe(true);
    }

    expect(translate('pt-BR', 'Count-in')).not.toBe('Count-in');
    expect(translate('ja', 'Count-in')).not.toBe('Count-in');
  });
});
