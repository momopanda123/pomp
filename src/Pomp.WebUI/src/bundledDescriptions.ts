import type { Translate } from './i18n';
import { toolsStrings } from './i18n/toolsStrings';
import type {  ToolsTranslate, ToolsStringKey } from './toolsTranslate';
import type { Role } from './protocol';
import type { SkillInfo } from './toolsProtocol';

const roleLabels: Record<string, ToolsStringKey> = {
  pomp: 'bundled.role.pomp',
  task: 'bundled.role.task',
  developer: 'bundled.role.developer',
  sonic: 'bundled.role.sonic',
  scout: 'bundled.role.scout',
  reviewer: 'bundled.role.reviewer',
  'security-reviewer': 'bundled.role.security-reviewer',
};
export function isBuiltinRoleName(name: string): boolean { return Object.hasOwn(roleLabels, name); }

/** A role's own title as its file (or the engine, for a built-in role) names it: the page never renames a role. */
export function roleTitle(role: Role | undefined, _t: Translate, fallback = ''): string {
  return role?.title || role?.name || fallback;
}

export function roleDescription(role: Role, t: Translate): string {
  return role.scope === 'bundled' ? t(isBuiltinRoleName(role.name) ? roleLabels[role.name] : 'bundled.role.other') : role.description;
}
export function roleJob(role: Role, t: Translate): string {
  return role.scope === 'bundled' ? roleDescription(role, t) : role.job ?? '';
}
export function skillDescription(skill: SkillInfo, t: ToolsTranslate): string {
  if (skill.source !== 'pomp' && skill.source !== 'omp') return skill.description;
  const key = `bundled.skill.${skill.name}` as ToolsStringKey;
  return Object.hasOwn(toolsStrings.en, key) ? t(key) : skill.description || t('bundled.skill.other');
}
