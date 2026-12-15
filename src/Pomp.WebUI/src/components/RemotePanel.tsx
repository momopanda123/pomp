import { useId, useState } from 'react';
import { useT } from '../i18n';
import { send } from '../protocol';
import type { RemoteChannels } from '../remoteChannels';
import type { SetupReply, SetupState } from '../setup';
import { useRetireSeenOnLeave, type SetupCommands, type Slot } from '../setupCommands';
import { useRefreshOnShow } from '../useRefreshOnShow';
import { Icon } from './Icon';
import { MessengerSection } from './MessengerSection';
import { ModelShareSection } from './ModelShareSection';
import { revealControls } from './RevealControls';
import { SharedModelConnectSection } from './SharedModelConnectSection';
import { ViewChips } from './tools/ViewChips';

interface RemotePanelProps {
  /** Latest `setup/state` of the host; null until the first one arrives. */
  setup: SetupState | null;
  /** Answers to setup commands (see `AppState.setupReplies`); the page reads its own through `cmd`. */
  replies: SetupReply[];
  /** The setup commands of the Accounts, Remote and Agents pages (one for all, created in `App`). */
  cmd: SetupCommands;
  /** omp has no model yet (first run): only connecting to another PC is offered, there is nothing to share. */
  required: boolean;
  /** omp is running: the restart after a new connection can be asked for. */
  connected: boolean;
  /** Messenger connections (`remote/state` / `remote/command`), kept by `App` while this page is off screen. */
  remote: RemoteChannels;
}

type RemoteView = 'messenger' | 'share';
/** The view last chosen on this page: it stays while the page is unmounted (another tab on screen). */
let lastView: RemoteView = 'messenger';

/** What this page posts through the shared commands: an answer the user has seen here is forgotten when the page goes off screen. */
const REMOTE_SLOTS: readonly Slot[] = ['refresh', 'shareEnable', 'shareConfigure', 'shareNewCode', 'shareRevoke', 'connectSharedModels'];

/**
 * Remote: model sharing between PCs on the same network (docs/screen-guide.md "원격 탭"). The PC with internet and AI sign-ins shares
 * its models ("Share my models with another PC"); a PC without them connects with the address and one-time code ("Use another PC's
 * models"). Both run over the `setup/state` / `setup/command` channel of the Accounts tab. Messenger: talking to POMP conversations from
 * Telegram, Discord, Slack, Mattermost, Matrix or an in-house messenger (docs/remote-channels.md), over `remote/state` / `remote/command`.
 *
 * The typed connection code is a secret: it exists only in the connect form's input state and in the one `connectSharedModels`
 * command, is cleared as soon as that is posted, and is never put into reducer state, storage, a log message or an error text.
 */
export function RemotePanel({ setup, cmd, required, connected, remote }: RemotePanelProps) {
  const t = useT();
  const id = useId();
  const [view, setView] = useState<RemoteView>(() => required ? 'share' : lastView);
  const choose = (next: RemoteView) => { lastView = next; setView(next); };
  useRetireSeenOnLeave(cmd, REMOTE_SLOTS);

  useRefreshOnShow(true, () => {
    cmd.post('refresh', (requestId) => ({ requestId, action: 'refresh' }));
  });
  const refreshAnswer = cmd.feedback('refresh');

  return (
    <div className="setup-page">
      <section className="setup-panel" aria-labelledby={`${id}-title`} tabIndex={-1} data-testid="remote-panel">
        <div className="setup-head sr-only">
          <span id={`${id}-title`} className="setup-title">{t('remote.title')}</span>
        </div>

        {/* The same view chips as the Work, Tools and Agents tabs. */}
        <ViewChips<RemoteView> prefix="remote" label={t('remote.view.label')} active={view} onChange={choose}
          views={[{ id: 'messenger', label: t('remote.view.messenger') }, { id: 'share', label: t('remote.view.share') }]} />

        <div className="setup-body" id={`remote-${view}`} role="tabpanel" aria-labelledby={`remote-tab-${view}`}>
          {view === 'messenger' && <MessengerSection remote={remote} inert={false} />}

          {view === 'share' && setup?.restartRecommended && (
            <div className="setup-notice" role="status" data-testid="remote-restart">
              <Icon name="info" size={13} />
              <span className="setup-notice-text">{t('setup.restartNotice')}</span>
              <button type="button" className="btn primary" disabled={!connected} onClick={() => send('bridge/restart', {})}>
                <Icon name="restart" size={12} />
                {t('setup.restart')}
              </button>
            </div>
          )}

          {view === 'share' && !setup && (
            <div className="setup-loading" role={refreshAnswer.error ? 'alert' : 'status'}>
              {refreshAnswer.error ? <Icon name="error" size={12} /> : <span className="spinner" aria-hidden="true" />}
              <span className="setup-running-text">{refreshAnswer.error ? revealControls(refreshAnswer.error) : t('setup.loading')}</span>
              {!refreshAnswer.pending && (
                <button type="button" className="btn subtle" onClick={() => cmd.post('refresh', (requestId) => ({ requestId, action: 'refresh' }))}>
                  {t('setup.reload')}
                </button>
              )}
            </div>
          )}

          {view === 'share' && setup && (
            <>
              {!required && setup.modelShare && <ModelShareSection share={setup.modelShare} cmd={cmd} inert={false} />}
              <SharedModelConnectSection cmd={cmd} inert={false} />
            </>
          )}
        </div>
      </section>
    </div>
  );
}
