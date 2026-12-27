import { createContext, useContext, useEffect, useState } from 'react';
import { en, ko, type MessageKey } from './i18n/messages';

export type { MessageKey };

/**
 * Tiny i18n, selected by `host/hello.locale`. Korean and English are part of the page; every other language is
 * i18n/locales/<code>.json, loaded when it is used. A text without a translation is shown in English.
 */
const translations = {
  ja: () => import('./i18n/locales/ja.json'),
  'zh-Hans': () => import('./i18n/locales/zh-Hans.json'),
  'zh-Hant': () => import('./i18n/locales/zh-Hant.json'),
  de: () => import('./i18n/locales/de.json'),
  fr: () => import('./i18n/locales/fr.json'),
  es: () => import('./i18n/locales/es.json'),
  'pt-BR': () => import('./i18n/locales/pt-BR.json'),
  it: () => import('./i18n/locales/it.json'),
  ru: () => import('./i18n/locales/ru.json'),
  pl: () => import('./i18n/locales/pl.json'),
  cs: () => import('./i18n/locales/cs.json'),
  tr: () => import('./i18n/locales/tr.json'),
  nb: () => import('./i18n/locales/nb.json'),
};
export type Locale = 'ko' | 'en' | keyof typeof translations;

const tables: { [locale in Locale]?: Partial<Record<MessageKey, string>> } = { ko, en };

export type Translate = (key: MessageKey, params?: Record<string, string | number>) => string;

/** Picks the UI language from the host culture ("ko-KR", "zh-TW"): English for one POMP has no texts in, Korean when nothing is known. */
export function localeFromHost(locale: unknown): Locale {
  if (typeof locale !== 'string' || !locale) return 'ko';
  const [language, ...parts] = locale.toLowerCase().split('-');
  const code = language === 'zh' ? (parts.some(part => ['hant', 'cht', 'tw', 'hk', 'mo'].includes(part)) ? 'zh-Hant' : 'zh-Hans')
    : language === 'pt' ? 'pt-BR' : language === 'no' || language === 'nn' ? 'nb' : language;
  return code === 'ko' || Object.hasOwn(translations, code) ? code as Locale : 'en';
}

const isLoaded = (locale: Locale): boolean => tables[locale] !== undefined;

async function loadLocale(locale: Locale): Promise<void> {
  if (locale === 'ko' || locale === 'en' || isLoaded(locale)) return;
  tables[locale] = (await translations[locale]()).default as Partial<Record<MessageKey, string>>;
}

const LAST_LOCALE = 'pomp.locale';

/** The language the page showed last: it starts in that one until the host says which. */
export function rememberedLocale(): Locale {
  try { return localeFromHost(localStorage.getItem(LAST_LOCALE)); } catch { return 'ko'; }
}

/** Before the first paint: the texts of the remembered language. */
export const loadRememberedLocale = (): Promise<void> => loadLocale(rememberedLocale()).catch(() => {});

/** The language to show: the wanted one once its texts are here, the one before until then. */
export function useLoadedLocale(wanted: Locale): Locale {
  // Never the unloaded `wanted`: setting it once loaded would then change nothing and not render again.
  const [shown, setShown] = useState<Locale>(() => isLoaded(wanted) ? wanted : 'en');
  useEffect(() => {
    let current = true;
    void loadLocale(wanted).catch(() => { tables[wanted] = {}; }).then(() => { if (current) setShown(wanted); });
    try { localStorage.setItem(LAST_LOCALE, wanted); } catch { /* storage is off: only the first paint is affected */ }
    return () => { current = false; };
  }, [wanted]);
  return isLoaded(wanted) ? wanted : shown;
}

export function makeTranslate(locale: Locale): Translate {
  return (key, params) => {
    const text = tables[locale]?.[key] ?? en[key] ?? key; // an unexpected key (e.g. from a newer host) degrades to its name instead of crashing
    if (!params) return text;
    return text.replace(/\{(\w+)\}/g, (match, name: string) => {
      const value = params[name];
      return value === undefined ? match : String(value);
    });
  };
}

export const LocaleContext = createContext<Locale>('ko');
export const useLocale = (): Locale => useContext(LocaleContext);

export const I18nContext = createContext<Translate>(makeTranslate('ko'));

/** Translation function for the current locale. */
export function useT(): Translate {
  return useContext(I18nContext);
}
