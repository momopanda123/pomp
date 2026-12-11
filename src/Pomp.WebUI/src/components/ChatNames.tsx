import { createContext, useContext, useMemo, type ReactNode } from 'react';
import { roleTitle } from '../bundledDescriptions';
import { useT } from '../i18n';
import type { TranscriptItem } from '../state';
import { effectiveRoles, effectiveTeams, isTeamRoundAddress, MAIN_ROLE, RolesContext, TeamsContext } from '../teamsCache';
import { DestinationAvatar } from './AgentsTables';
import { revealControls } from './RevealControls';

type Partner = { kind: 'agent' | 'team' | 'main'; id: string; displayName?: string };
type Match = { start: number; name: string; partner: Partner };
/** `typed`: the user's own words, where a name counts only when it is written after `@`; other text may name an agent or team as it is. */
type Matcher = (text: string, typed?: boolean) => Iterable<Match>;
export const ChatNames = createContext<Matcher | undefined>(undefined);

// Use only catalogued names and host-attributed participants, never labels claimed by a model in prose.
export function useChatNames(items: readonly TranscriptItem[], teamId?: string): Matcher {
  const roles = useContext(RolesContext), teams = useContext(TeamsContext), t = useT();
  // Keep the matcher stable when another token streams in without changing the team roster.
  const peers = useMemo(() => {
    const roster = new Map<string, string>();
    if (teamId) for (const item of items) {
      if (item.kind !== 'teamMessage' || item.teamId !== teamId) continue;
      if (item.fromRole || !roster.has(item.from)) roster.set(item.from, item.fromRole || item.from);
      if (item.messageKind !== 'result' && (item.toRole || !roster.has(item.to))) roster.set(item.to, item.toRole || item.to);
    }
    return JSON.stringify([...roster]);
  }, [items, teamId]);
  return useMemo(() => {
    const names = new Map<string, Partner | null>();
    const add = (label: string, partner: Partner) => {
      const key = label.trim().toLowerCase();
      if (!key) return;
      const old = names.get(key);
      names.set(key, old === undefined || (old?.kind === partner.kind && old.id === partner.id) ? partner : null);
    };
    const titles = new Map<string, string>();
    for (const role of effectiveRoles(roles)) {
      const partner: Partner = { kind: 'agent', id: role.name };
      const title = roleTitle(role, t);
      titles.set(role.name, title);
      add(role.name, partner); add(title, partner);
    }
    for (const team of effectiveTeams(teams)) if (!team.error) {
      const partner: Partner = { kind: 'team', id: team.id };
      add(team.id, partner); add(team.title, partner);
    }
    names.set(MAIN_ROLE.title.toLowerCase(), { kind: 'main', id: MAIN_ROLE.name });
    for (const [nick, role] of JSON.parse(peers) as [string, string][])
      names.set(nick.toLowerCase(), { kind: 'agent', id: role, displayName: isTeamRoundAddress(nick, role) ? titles.get(role) || role : undefined });
    const alternatives = [...names.keys()].filter(n => names.get(n)).sort((a, b) => b.length - a.length).map(n => n.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')).join('|');
    const word = '[\\p{L}\\p{M}\\p{N}_-]';
    // Korean postpositions are attached to names (ScoutOne과, 설계자에게는); longer identifiers are not names.
    const suffix = '(?:에게서|한테서|에게|한테|에서|으로|부터|까지|처럼|보다|이랑|하고|께서|은|는|이|가|을|를|의|에|와|과|도|로|만|랑|께)(?:는|은|도|만)?|입니다|이에요|예요|이다|이라고|라고|이라는|라는';
    // Try an email only at the start of its local part. Retrying every suffix of a long
    // word with no @ would rescan the paragraph quadratically before rendering it.
    const protectedText = '(?:https?://|(?<![\\w.+-])[\\w.+-]+@)[^\\s<>]+|(`+)[\\s\\S]*?(?:\\1(?!`)|$)';
    const name = `(${alternatives})(?=(?:${suffix})?(?!${word}|[/\\\\]|\\.[\\p{L}\\p{N}_]))`;
    const start = `(?<!${word}|[/\\\\])`;
    const anywhere = new RegExp(`${protectedText}|${start}${name}`, 'giu');
    // The `@` stays ordinary text in front of the name, so the message reads as it was written.
    const tagged = new RegExp(`${protectedText}|(?<=${start}@)${name}`, 'giu');
    return function* (text: string, typed = false) {
      for (const match of text.matchAll(typed ? tagged : anywhere)) {
        const name = match[2];
        if (name) yield { start: match.index, name, partner: names.get(name.toLowerCase())! };
      }
    };
  }, [roles, teams, t, peers]);
}

export function ChatName({ name, partner }: Pick<Match, 'name' | 'partner'>) {
  return <strong className="chat-name"><span className="chat-name-icon" aria-hidden="true"><DestinationAvatar kind={partner.kind} id={partner.id} size={14} decorativeInitial /></span><bdi>{revealControls(partner.displayName ?? name)}</bdi></strong>;
}

export function ChatText({ text, reveal = false, typed = false }: { text: string; reveal?: boolean; typed?: boolean }) {
  const matcher = useContext(ChatNames);
  const plain = (s: string) => reveal ? revealControls(s) : s;
  if (!matcher) return plain(text);
  const nodes: ReactNode[] = []; let pos = 0;
  for (const match of matcher(text, typed)) {
    if (pos < match.start) nodes.push(plain(text.slice(pos, match.start)));
    nodes.push(<ChatName key={match.start} {...match} />); pos = match.start + match.name.length;
  }
  return nodes.length ? <>{nodes}{plain(text.slice(pos))}</> : plain(text);
}
