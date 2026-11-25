import { createContext, useContext, useMemo } from 'react';
import type { ReactNode } from 'react';

export type Language = 'en' | 'pt-BR' | 'es' | 'fr' | 'de' | 'it' | 'ja' | 'ko' | 'zh-CN';

export const LANGUAGES: ReadonlyArray<{ id: Language; label: string }> = [
  { id: 'en', label: 'English' },
  { id: 'pt-BR', label: 'Português (Brasil)' },
  { id: 'es', label: 'Español' },
  { id: 'fr', label: 'Français' },
  { id: 'de', label: 'Deutsch' },
  { id: 'it', label: 'Italiano' },
  { id: 'ja', label: '日本語' },
  { id: 'ko', label: '한국어' },
  { id: 'zh-CN', label: '简体中文' },
];

type Dictionary = Record<string, string>;

const DICTIONARIES: Partial<Record<Language, Dictionary>> = {};

const loaders: Partial<Record<Language, () => Promise<Dictionary>>> = {
  'pt-BR': () => import('./locales/pt-BR').then(module => module.ptBR),
  es: () => import('./locales/es').then(module => module.es),
  fr: () => import('./locales/fr').then(module => module.fr),
  de: () => import('./locales/de').then(module => module.de),
  it: () => import('./locales/it').then(module => module.it),
  ja: () => import('./locales/ja').then(module => module.ja),
  ko: () => import('./locales/ko').then(module => module.ko),
  'zh-CN': () => import('./locales/zh-CN').then(module => module.zhCN),
};

const LANGUAGE_IDS = new Set(LANGUAGES.map(language => language.id));

export function normalizeLanguage(value?: string | null): Language {
  return value && LANGUAGE_IDS.has(value as Language) ? value as Language : 'en';
}

export function isLanguageLoaded(language: Language): boolean {
  return language === 'en' || DICTIONARIES[language] != null;
}

export async function ensureLanguage(language: Language): Promise<void> {
  if (isLanguageLoaded(language)) {
    return;
  }

  const load = loaders[language];
  if (!load) {
    return;
  }

  DICTIONARIES[language] = await load();
}

export function translate(language: Language, text: string, vars?: Record<string, string | number>): string {
  let result = DICTIONARIES[language]?.[text] ?? text;
  if (vars) {
    for (const [name, value] of Object.entries(vars)) {
      result = result.split(`{${name}}`).join(String(value));
    }
  }
  return result;
}

interface I18nValue {
  language: Language;
  t: (text: string, vars?: Record<string, string | number>) => string;
}

const I18nContext = createContext<I18nValue>({
  language: 'en',
  t: (text, vars) => translate('en', text, vars),
});

export function I18nProvider({ language, children }: { language: Language; children: ReactNode }) {
  const value = useMemo<I18nValue>(() => ({
    language,
    t: (text, vars) => translate(language, text, vars),
  }), [language]);

  return <I18nContext.Provider value={value}>{children}</I18nContext.Provider>;
}

export function useI18n(): I18nValue {
  return useContext(I18nContext);
}
