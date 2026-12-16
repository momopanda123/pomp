import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { roleTitle } from '../bundledDescriptions';
import type { ConversationPartner } from '../conversationProtocol';
import { useT } from '../i18n';
import type { BackgroundAgentJob, SendTarget } from '../protocol';
import { targetKey, useRoster } from '../teamsCache';
import { useWorkState } from '../work/store';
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

const noWorkers: readonly BackgroundAgentJob[] = [];

/** A transient lookup failure must not drop a selected live worker. A scope change or disconnect must. */
function useLiveWorkers(workspaceKey?: string, sessionId?: string) {
  const background = useWorkState('background');
  const known = useRef<{ workspaceKey?: string; sessionId?: string; jobs: readonly BackgroundAgentJob[] }>(undefined);
  const jobs = useMemo(() => {
    if (background?.state === 'archived') return noWorkers;
    const last = known.current;
    const previous = last && last.workspaceKey === workspaceKey && last.sessionId === sessionId ? last.jobs : noWorkers;
    if (background?.state !== 'live' || background.sessionId !== sessionId) return previous;
    // Progress updates alone don't change recipient labels, order or routing.
    const running = background.jobs.filter(job => job.status === 'running');
    return running.length === previous.length && running.every((job, i) => job.id === previous[i]!.id && job.agent === previous[i]!.agent)
      ? previous : running;
  }, [background, sessionId, workspaceKey]);
  useLayoutEffect(() => { known.current = { workspaceKey, sessionId, jobs }; }, [workspaceKey, sessionId, jobs]);
  return jobs;
}

interface RecipientScope {
  workspaceKey?: string; sessionId?: string; partner?: ConversationPartner;
  selectedTarget?: SendTarget; onSelectTarget: (target?: SendTarget) => void;
  newSessionPending: boolean; text: string;
}

export function useRecipients({ workspaceKey, sessionId, partner, selectedTarget, onSelectTarget, newSessionPending, text }: RecipientScope) {
  const t = useT();
  const roster = useRoster();
  const workers = useLiveWorkers(workspaceKey, sessionId);
  // Mentions and slash commands can name this tab too, but never a worker instance.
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

  const choices = useMemo(() => {
    const teams = partner?.kind === 'team' ? catalog.teams.filter(item => relayTarget(item.target, partner)) : catalog.teams;
    if (partner?.kind !== 'agent' && !workers.length) return teams.concat(catalog.agents);
    const agents = catalog.agents.filter(item => relayTarget(item.target, partner));
    for (const job of workers) {
      if (partner?.kind === 'agent' && partner.id && partner.id === job.agent) continue;
      const name = `${roleTitle(roster.role(job.agent), t, job.agent)} #${job.id.slice(-8)}`;
      const target = { kind: 'instance', id: job.id } as const;
      agents.push({ key: targetKey(target), target, avatar: { kind: 'agent', id: job.agent }, name,
        label: `${name} · ${t('agents.status.running')}`, title: `${job.agent} · ${job.id}` });
    }
    if (workers.length) agents.sort(order);
    return teams.concat(agents);
  }, [catalog, roster, workers, partner?.kind, partner?.id, t]);

  const index = useMemo(() => selectedTarget ? choices.findIndex(item => item.target.kind === selectedTarget.kind && item.target.id === selectedTarget.id) : -1,
    [choices, selectedTarget]);
  const selected = choices[index];
  const stepTarget = useCallback((step: number) => {
    // -1 (or past the end) continues this conversation.
    const next = index < 0 && step < 0 ? choices.length - 1 : index + step;
    return choices[next]?.target;
  }, [choices, index]);

  const remembered = useRef<Recipient>(undefined);
  useLayoutEffect(() => { if (selected) remembered.current = selected; }, [selected]);
  const [targetLost, setTargetLost] = useState<string | null>(null);
  const lostAtText = useRef('');
  useEffect(() => { if (targetLost !== null && text !== lostAtText.current) setTargetLost(null); }, [text]);
  useEffect(() => { if (selected) setTargetLost(null); }, [selectedTarget]);
  useEffect(() => { setTargetLost(null); }, [sessionId]);
  useEffect(() => {
    const target = selectedTarget;
    if (!target || selected || newSessionPending || !roster.source || !partner) return;
    onSelectTarget(undefined);
    // A recipient excluded because it is already the current conversation was not lost.
    if (!relayTarget(target, partner)) return;
    if (partner?.kind === 'agent' && partner.id && target.kind === 'instance' && workers.some(job => job.id === target.id && job.agent === partner.id)) return;
    const last = remembered.current;
    const name = last?.key === targetKey(target) ? last.name : target.kind === 'team'
      ? roster.source?.teams.find(team => team.id === target.id)?.title || target.id
      : target.kind === 'agent' ? roleTitle(roster.source?.roles.find(role => role.name === target.id), t, target.id) : `#${target.id.slice(-8)}`;
    lostAtText.current = text;
    setTargetLost(t('composer.targetLost', { name }));
  }, [selectedTarget, selected, onSelectTarget, newSessionPending, roster, partner, workers, t, text]);
  return { mentions: catalog.mentions, resolve: catalog.resolve, choices, selected, stepTarget, targetLost, clearTargetLost: () => setTargetLost(null) };
}
