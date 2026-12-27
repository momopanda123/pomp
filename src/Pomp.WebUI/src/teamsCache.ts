import { createContext, useContext } from 'react';
import { roleTitle } from './bundledDescriptions';
import { useT } from './i18n';
import { createRoster } from './agentRoster';
import type { SendTarget } from './protocol';

/** A refresh updates memoized transcript cards as well as pickers and editors. */
export const RosterContext = createContext(createRoster(null));
export const useRoster = () => useContext(RosterContext);
/** Opens (or switches to) the agent or team tab of a target; absent where tabs do not exist. Relay cards use it for "open tab". */
export const OpenPartnerContext = createContext<((target: SendTarget) => void) | undefined>(undefined);

export function useRoleTitle(name: string): string {
  return roleTitle(useRoster().role(name), useT(), name);
}

/**
 * Generated team member addresses: the host's worker ids (`pomp-<32 hex>`), and `Team<Role><8 hex>N<n>` in older saved conversations.
 * Other instance names were chosen explicitly.
 */
export function isTeamRoundAddress(address: string, role?: string): boolean {
  if (!role) return false;
  if (/^pomp-[0-9a-f]{32}$/.test(address)) return true;
  const match = /^Team([A-Za-z0-9]{0,14})[0-9a-f]{8}N[1-9]\d*$/.exec(address);
  return !!match && match[1] === role.replace(/(^|-)([a-z])/g, (_, _dash, letter: string) => letter.toUpperCase()).replace(/[^A-Za-z0-9]/g, '').slice(0, 14);
}

export const targetKey = (target?: SendTarget): string => target ? JSON.stringify([target.kind, target.id]) : '';

export function targetPayload(target?: SendTarget): { team?: string; agent?: string; agentInstance?: string; main?: true } {
  return target?.kind === 'main' ? { main: true } : target?.kind === 'team' ? { team: target.id } : target?.kind === 'agent' ? { agent: target.id } : target?.kind === 'instance' ? { agentInstance: target.id } : {};
}

export function useTeamTitle(id: string): string {
  return useRoster().team(id)?.title || id;
}
