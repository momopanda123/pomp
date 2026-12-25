import { localeFromHost, makeTranslate } from './i18n';
import type { ToolsStringKey } from './i18n/toolsStrings';

export type { ToolsStringKey };
export type ToolsTranslate = (key: ToolsStringKey, params?: Record<string, string | number>) => string;

export const toolsTranslate = (locale: string): ToolsTranslate => makeTranslate(localeFromHost(locale));
