import { useCallback, useMemo } from 'react';
import { roleTitle } from '../bundledDescriptions';
import type { ConversationPartner } from '../conversationProtocol';
import { useT } from '../i18n';
import type { SendTarget } from '../protocol';
import { targetKey, useRoster } from '../teamsCache';
import { byName } from './ui';

type Named = { kind: 'agent' | 'team'; id: string };
type Recipient = {
  key: string; target: SendTarget; avatar: Named;
  name: string; label: string; title: string;
};
const order = (a: Recipient, b: Recipient) => byName(a.name, b.name);
const named = (target: Named, name: string): Recipient => ({ key: targetKey(target), target, avatar: target, name, label: name, title: target.id });

/** Explicitly addressing this tab continues its conversation. Only team file ids ignore case. */
export function relayTarget(target: SendTarget | undefined, partner?: ConversationPartner) {
  if (!target || target.kind === 'main') return undefined;
  if (!partner?.id || target.kind !== partner.kind) return target;
  const local = target.kind === 'team' ? target.id.toLowerCase() === partner.id.toLowerCase() : target.id === partner.id;
  return local ? undefined : target;
}

/** Recipients are teams and agents only: a running subagent of a conversation is never listed as one. */
export function useRecipients({ partner, selectedTarget }: { partner?: ConversationPartner; selectedTarget?: SendTarget }) {
  const t = useT();
  const roster = useRoster();
  // Mentions and slash commands can name this tab too.
  const catalog = useMemo(() => {
    const teams = roster.runnableTeams.map(team => named({ kind: 'team', id: team.id }, team.title || team.id)).sort(order);
    const agents = roster.roles.map(role => named({ kind: 'agent', id: role.name }, roleTitle(role, t))).sort(order);
    function mentions(query?: string) {
      const matches: Recipient[] = [];
      if (query === undefined) return matches;
      const needle = query.toLocaleLowerCase();
      for (const group of [teams, agents]) for (const entry of group) {
        if (needle && !`${entry.target.id} ${entry.label}`.toLocaleLowerCase().includes(needle)) continue;
        matches.push(entry);
        if (matches.length === 8) return matches;
      }
      return matches;
    }
    function resolve(kind: Named['kind'], id: string): SendTarget | undefined {
      if (kind === 'agent') return agents.find(item => item.target.id === id)?.target;
      const key = id.toLowerCase();
      return teams.find(item => item.target.id.toLowerCase() === key)?.target;
    }
    return { teams, agents, mentions, resolve };
  }, [roster, t]);

  const choices = useMemo(() => [...catalog.teams, ...catalog.agents].filter(item => relayTarget(item.target, partner)),
    [catalog, partner?.kind, partner?.id]);

  const index = useMemo(() => {
    if (!selectedTarget) return -1;
    const team = selectedTarget.kind === 'team' ? selectedTarget.id.toLowerCase() : undefined;
    return choices.findIndex(({ target }) => target.kind === selectedTarget.kind &&
      (team === undefined ? target.id === selectedTarget.id : target.id.toLowerCase() === team));
  }, [choices, selectedTarget]);
  const selected = choices[index];
  const stepTarget = useCallback((step: number) => {
    // -1 (or past the end) continues this conversation.
    const next = index < 0 && step < 0 ? choices.length - 1 : index + step;
    return choices[next]?.target;
  }, [choices, index]);

  // A deleted recipient (or a roster still loading) must never turn into delivery to this tab.
  const targetLost = selectedTarget && !selected ? t('composer.targetLost', { name: selectedTarget.id }) : null;
  return { mentions: catalog.mentions, resolve: catalog.resolve, choices, selected, stepTarget, targetLost };
}
