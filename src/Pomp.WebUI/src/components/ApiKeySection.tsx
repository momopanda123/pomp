import { useEffect, useId, useMemo, useRef, useState, type FormEvent, type KeyboardEvent } from 'react';
import { useT } from '../i18n';
import { LOCAL_SERVER_API_LABELS, apiKeyProblem, formatSavedDate, localAddressProblem, providerLabel, type SetupState } from '../setup';
import { LOCAL_SERVER_APIS, type LocalServerApi, type SetupLocalServer, type SetupSavedKey } from '../protocol';
import type { SetupCommands } from '../setupCommands';
import { Icon } from './Icon';
import { Note } from './Note';
import { plainControls, revealControls } from './RevealControls';
import { AccountKindBadge } from './AccountsSection';
import { ViewSection } from './ViewSection';
import { Actions, Badge, Cell, DataTable, Field, FormActions, IconButton, Pager, Row, SearchBox, Toolbar, matches, refocus, usePaged } from './ui';

interface ApiKeySectionProps {
  setup: SetupState;
  cmd: SetupCommands;
  locale: string;
  inert: boolean;
  /** Whether "Add key" is open until the user decides (open on a first run without any account, closed otherwise). */
  defaultOpen: boolean;
}

/** The provider choice that saves a model server the user runs instead of an API key. */
const LOCAL = '__local';
const SAVED_SEARCH_MIN = 10;

type SavedRow = { kind: 'key'; name: string; saved: SetupSavedKey } | { kind: 'local'; server: SetupLocalServer };

/**
 * API keys and local model servers: the saved keys and servers as a table (provider or server, state, edit/delete) and "Add key".
 * "Add key" first asks what the key is for, with the same searchable tiles as "Add an account": the local model server, then every
 * provider the host takes a key for (the engine's own list, about 75). The choice opens an in-page form: for a provider it takes the
 * key; for "local model server" a name, the server's address, the API format it speaks and an optional key. A key exists only in this component's input state and
 * in the one `saveKey`/`saveLocalServer` command; it is cleared as soon as that is posted and is never put into reducer state,
 * storage, a log message or an error text.
 */
export function ApiKeySection({ setup, cmd, locale, inert, defaultOpen }: ApiKeySectionProps) {
  const t = useT();
  const titleId = useId();
  const keyRef = useRef<HTMLInputElement>(null);
  const nameRef = useRef<HTMLInputElement>(null);
  const pickRef = useRef<HTMLInputElement>(null);
  const [userOpen, setUserOpen] = useState<boolean | undefined>(undefined);
  const [apiKey, setApiKey] = useState('');
  /** What the key is for: a provider id, {@link LOCAL}, or '' while the choice is still open. */
  const [providerId, setProviderId] = useState('');
  const [pickQuery, setPickQuery] = useState('');
  const [serverName, setServerName] = useState('');
  const [address, setAddress] = useState('');
  const [api, setApi] = useState<LocalServerApi>(LOCAL_SERVER_APIS[0]);
  /** The local server being edited (its id), or undefined for a new entry. */
  const [editingId, setEditingId] = useState<string | undefined>(undefined);
  // Another PC's share is omp's gateway: its format is not the user's to choose.
  const editingShared = editingId !== undefined && setup.localServers.some((server) => server.id === editingId && server.shared);
  // Only a deliberate open or close keeps the form's state across account snapshots.
  const open = userOpen ?? defaultOpen;

  const keyProviders = setup.apiKeyProviders;
  const local = providerId === LOCAL;
  const keyProvider = keyProviders.find((provider) => provider.id === providerId);
  const trimmedKey = apiKey.trim();
  const problem = apiKeyProblem(trimmedKey);
  const save = cmd.feedback(local ? 'saveLocalServer' : 'saveKey');
  const name = serverName.trim();
  const nameTaken = setup.localServers.some((server) => server.id !== editingId && server.name.toLowerCase() === name.toLowerCase());
  const addressBad = address.trim() !== '' && localAddressProblem(address.trim());
  const canSave = !save.pending && !inert && (local
    ? name !== '' && !nameTaken && address.trim() !== '' && !addressBad && (trimmedKey === '' || problem === null)
    : keyProvider !== undefined && problem === null);
  const keyError = apiKey === '' ? undefined : problem === 'chars' ? t('setup.key.chars') : problem === 'long' ? t('setup.key.long') : undefined;

  const changeKey = (value: string): void => {
    // Typing a new key retires the previous answer ("Saved" / an error) unless a save is still waiting for its answer.
    if (apiKey === '' && value !== '' && cmd.sent.saveKey && !save.pending) cmd.clear('saveKey');
    setApiKey(value);
  };

  const saveKey = (event: FormEvent): void => {
    event.preventDefault();
    if (!canSave) return;
    const key = trimmedKey;
    // The key leaves with the command and is cleared at once; if posting failed the user keeps what they typed. The form stays open for the answer.
    const posted = local
      ? cmd.post('saveLocalServer', (requestId) => ({ requestId, action: 'saveLocalServer', ...(editingId ? { id: editingId } : {}), name, address: address.trim(), ...(key ? { key } : {}), ...(editingShared ? {} : { api }) }))
      : keyProvider !== undefined && cmd.post('saveKey', (requestId) => ({ requestId, action: 'saveKey', provider: keyProvider.id, key }));
    if (posted) setApiKey('');
  };

  const removeKey = (provider: string): void => {
    cmd.post('removeKey', (requestId) => ({ requestId, action: 'removeKey', provider }), provider);
  };
  const removeServer = (id: string): void => {
    cmd.post('removeLocalServer', (requestId) => ({ requestId, action: 'removeLocalServer', id }), id);
  };

  const openForm = (): void => {
    for (const slot of ['saveKey', 'saveLocalServer'] as const) { const answer = cmd.feedback(slot); if (answer.done || answer.error) cmd.clear(slot); }
    setUserOpen(true);
    window.setTimeout(() => (providerId === LOCAL ? nameRef : providerId ? keyRef : pickRef).current?.focus(), 0);
  };
  const editServer = (id: string): void => {
    const server = setup.localServers.find((item) => item.id === id);
    if (!server) return;
    setProviderId(LOCAL); setEditingId(id); setServerName(server.name); setAddress(server.address); setApi(server.api); setApiKey('');
    openForm();
    window.setTimeout(() => nameRef.current?.focus(), 0);
  };
  const closeForm = (): void => {
    setApiKey(''); // a half-typed key is not kept behind a closed form
    setEditingId(undefined); setServerName(''); setAddress(''); setApi(LOCAL_SERVER_APIS[0]);
    setProviderId(''); setPickQuery('');
    setUserOpen(false);
  };
  const pickProvider = (id: string): void => {
    setProviderId(id);
    setEditingId(undefined);
    window.setTimeout(() => (id === LOCAL ? nameRef : keyRef).current?.focus(), 0);
  };
  /** Back to the choice of what the key is for; what was typed stays for the next choice. */
  const repick = (): void => {
    setProviderId('');
    window.setTimeout(() => pickRef.current?.focus(), 0);
  };
  const closeOnEscape = (event: KeyboardEvent<HTMLElement>): void => {
    if (event.key !== 'Escape' || event.nativeEvent.isComposing || save.pending) return;
    event.preventDefault(); event.stopPropagation();
    closeForm();
  };

  // The answer decides: a saved key or server closes the form (its "Saved" note shows) and the focus goes to "Add key"; a refusal keeps
  // the form open with the reason next to Save and the focus in the field to fill again (the form was locked while it waited).
  const waited = useRef(false);
  useEffect(() => {
    if (save.pending) { waited.current = true; return; }
    if (!waited.current) return;
    waited.current = false;
    if (save.done) { closeForm(); if (!setup.restartRecommended) refocus('key-toggle'); }
    else if (save.error) window.setTimeout(() => (local ? nameRef : keyRef).current?.focus(), 0);
  }, [save.pending, save.done, save.error]);

  // What a key can be added for. The local model server comes first (it is not a provider, and on a later page nobody would find it),
  // then the host's providers in its order: POMP's own first, then the engine's by id.
  const choices = useMemo(() => {
    const saved = new Set(setup.keys.map((key) => key.provider));
    return [
      { id: LOCAL, label: t('setup.local.option'), hostName: '', envVar: '', saved: false },
      ...keyProviders.map((provider) => ({ id: provider.id, label: providerLabel(provider.id, provider.label), hostName: provider.label, envVar: provider.envVar, saved: saved.has(provider.id) })),
    ].filter((choice) => matches(pickQuery, choice.label, choice.hostName, choice.envVar, choice.id === LOCAL ? undefined : choice.id));
  }, [keyProviders, setup.keys, pickQuery, t]);
  const pickPaged = usePaged(choices, pickQuery);

  const savedCount = setup.keys.length + setup.localServers.length;
  const [query, setQuery] = useState('');
  const savedRows = useMemo<SavedRow[]>(() => [
    ...setup.keys.map((saved): SavedRow => ({ kind: 'key', saved, name: providerLabel(saved.provider, setup.apiKeyProviders.find((provider) => provider.id === saved.provider)?.label) })),
    ...setup.localServers.map((server): SavedRow => ({ kind: 'local', server })),
  ], [setup.keys, setup.localServers, setup.apiKeyProviders]);
  // A server's format is searchable where its row shows it: every format but the first.
  const shownRows = useMemo(() => savedRows.filter((row) => row.kind === 'key' ? matches(query, row.name, row.saved.envVar)
    : matches(query, row.server.name, row.server.address, row.server.api === LOCAL_SERVER_APIS[0] ? undefined : LOCAL_SERVER_API_LABELS[row.server.api])), [savedRows, query]);
  const paged = usePaged(shownRows, query);
  const saved = cmd.feedback('saveKey').done || cmd.feedback('saveLocalServer').done;

  return (
    <ViewSection sectionKey="setup-key" className="setup-section key-section" title={t('setup.key.title')} headingId={titleId} aria-labelledby={titleId} data-testid="setup-key"
      status={savedCount} bodyClassName="ui-flush"
      actions={
        <button type="button" className="btn small" data-testid="key-toggle" aria-expanded={open} disabled={inert || open} onClick={openForm}>
          <Icon name="plus" size={12} />{t('apikey.add')}
        </button>
      }>

      {open && !keyProvider && !local && (
        <div className="key-picker" data-testid="key-picker" onKeyDown={closeOnEscape}>
          <Toolbar>
            <SearchBox value={pickQuery} onChange={setPickQuery} label={t('setup.add.search')} testId="key-provider-search" inputRef={pickRef} />
            <button type="button" className="btn small" data-testid="key-cancel" onClick={closeForm}>{t('dialog.cancel')}</button>
          </Toolbar>
          <div className="prov-grid" data-testid="key-provider-list" role="list" aria-label={t('setup.key.provider')}>
            {pickPaged.slice.map((choice) => (
              <div role="listitem" key={choice.id} className="prov-cell">
                <button
                  type="button"
                  className={`prov-tile${choice.saved ? ' connected' : ''}`}
                  data-testid={choice.id === LOCAL ? 'key-provider-local' : `key-provider-${choice.id}`}
                  data-provider={choice.id === LOCAL ? undefined : choice.id}
                  disabled={inert}
                  title={plainControls(choice.id === LOCAL ? choice.label : `${choice.hostName} (${choice.id})`)}
                  onClick={() => pickProvider(choice.id)}
                >
                  <span className="prov-tile-text">
                    <span className="prov-tile-name">{revealControls(choice.label)}</span>
                    {choice.envVar && <span className="prov-tile-method ui-mono">{revealControls(choice.envVar)}</span>}
                  </span>
                  {choice.saved && (
                    <span className="prov-tile-check" title={t('setup.key.saved')}>
                      <Icon name="check" size={13} />
                      <span className="sr-only">{t('setup.key.saved')}</span>
                    </span>
                  )}
                </button>
              </div>
            ))}
          </div>
          {choices.length === 0 && <div className="ui-empty-rows prov-empty" aria-hidden="true" />}
          <Pager paged={pickPaged} testId="key-provider-pager" />
        </div>
      )}

      {open && (keyProvider || local) && (
        <form className="ui-form key-form" autoComplete="off" noValidate onSubmit={saveKey} data-testid="key-form" onKeyDown={closeOnEscape}>
          <Field label={t('setup.key.provider')}>{(id) => (
            <button id={id} type="button" className="btn key-chosen" data-testid="key-provider" data-provider={local ? undefined : keyProvider?.id}
              disabled={save.pending || editingId !== undefined} title={t('setup.key.change')} onClick={repick}>
              <span className="key-chosen-name">{revealControls(local ? t('setup.local.option') : providerLabel(keyProvider!.id, keyProvider!.label))}</span>
              {!local && keyProvider!.envVar && <span className="ui-sub ui-mono">{revealControls(keyProvider!.envVar)}</span>}
              <Icon name="chevronDown" size={12} />
            </button>
          )}</Field>
          {local && <>
            <Field label={t('setup.local.name')} error={nameTaken ? t('setup.local.nameTaken') : undefined}>{(id) => (
              <input id={id} ref={nameRef} type="text" data-testid="local-name" maxLength={40} autoComplete="off" spellCheck={false} value={serverName}
                disabled={save.pending} aria-invalid={nameTaken || undefined} onChange={(event) => setServerName(event.target.value)} />
            )}</Field>
            <Field label={t('setup.local.address')} error={addressBad ? t('setup.local.addressInvalid') : undefined}>{(id) => (
              <input id={id} type="url" className="ui-mono" data-testid="local-address" maxLength={2048} autoComplete="off" autoCapitalize="off" spellCheck={false} value={address}
                disabled={save.pending} aria-invalid={addressBad || undefined} onChange={(event) => setAddress(event.target.value)} />
            )}</Field>
            {!editingShared && (
              <Field label={t('setup.local.api')}>{(id) => (
                <select id={id} data-testid="local-api" value={api} disabled={save.pending} onChange={(event) => setApi(event.target.value as LocalServerApi)}>
                  {LOCAL_SERVER_APIS.map((value) => <option key={value} value={value}>{LOCAL_SERVER_API_LABELS[value]}</option>)}
                </select>
              )}</Field>
            )}
          </>}
          <Field label={t('setup.key.label')} error={keyError}>{(id) => (
            <input
              id={id}
              ref={keyRef}
              type="password"
              className="ui-mono"
              data-testid="key-input"
              autoComplete="off"
              autoCapitalize="off"
              spellCheck={false}
              value={apiKey}
              disabled={save.pending}
              aria-invalid={keyError !== undefined || undefined}
              onChange={(event) => changeKey(event.target.value)}
            />
          )}</Field>
          {save.error && <Note tone="error" text={save.error} />}
          <FormActions>
            <button type="button" className="btn" data-testid="key-cancel" disabled={save.pending} onClick={closeForm}>{t('dialog.cancel')}</button>
            <button type="submit" className="btn primary" data-testid="key-save" disabled={!canSave}>
              {save.pending ? t('setup.key.saving') : t('setup.key.save')}
            </button>
          </FormActions>
        </form>
      )}

      {savedCount > SAVED_SEARCH_MIN && <Toolbar><SearchBox value={query} onChange={setQuery} testId="saved-keys-search" /></Toolbar>}
      <DataTable columns="minmax(0, 1fr) auto auto" label={t('setup.key.title')} testId="saved-keys" empty={!shownRows.length} emptyRows={1}
        head={[t('setup.key.provider'), t('ui.col.status'), '']}>
        {paged.slice.map((row) => {
          if (row.kind === 'local') return localRow(row.server);
          const { saved, name } = row;
          const date = formatSavedDate(saved.savedUtc, locale);
          const removal = cmd.sent.removeKey?.tag === saved.provider ? cmd.feedback('removeKey') : undefined;
          return (
            <Row key={saved.provider} testId={`saved-key-${saved.provider}`}>
              <Cell className="key-provider-cell">
                <span className="key-provider-text">
                  <span className="key-provider-name"><strong>{revealControls(name)}</strong><AccountKindBadge kind="apiKey" /></span>
                  <span className="ui-sub ui-mono" title={saved.envVar}>{revealControls([saved.envVar, date].filter(Boolean).join(' · '))}</span>
                  {removal?.error && <span className="ui-sub ui-err" role="alert">{revealControls(removal.error)}</span>}
                </span>
              </Cell>
              <Cell><Badge tone="ok" icon="check">{t('setup.key.saved')}</Badge></Cell>
              <Actions>
                <IconButton icon="trash" tone="danger" testId={`remove-key-${saved.provider}`} label={t('setup.keys.removeFor', { name })}
                  disabled={inert || removal?.pending} onClick={() => removeKey(saved.provider)} />
              </Actions>
            </Row>
          );
        })}
      </DataTable>
      <Pager paged={paged} testId="saved-keys-pager" />
      {saved && !open && <div className="acct-inset"><Note tone="ok" text={t('setup.key.saved')} onDismiss={() => { cmd.clear('saveKey'); cmd.clear('saveLocalServer'); }} /></div>}
    </ViewSection>
  );

  /** A saved local model server: name, address, live reachability status, edit and delete. */
  function localRow(server: SetupLocalServer) {
    // Another PC's server is its address alone (the Remote tab shows no dates either); a server the user runs keeps its saved date.
    const date = server.shared ? '' : formatSavedDate(server.savedUtc, locale);
    const removal = cmd.sent.removeLocalServer?.tag === server.id ? cmd.feedback('removeLocalServer') : undefined;
    const statusBadge = server.status === 'offline'
      ? <Badge tone="error" icon="unlink" testId={`local-status-${server.id}`} title={server.statusDetail ? plainControls(server.statusDetail) : undefined}>{t('setup.local.offline')}</Badge>
      : server.status === 'restartRequired'
        ? <Badge tone="warn" icon="restart" testId={`local-status-${server.id}`}>{t('setup.local.restartRequired')}</Badge>
        : server.status === 'online'
          ? <Badge tone="ok" icon="check" testId={`local-status-${server.id}`}>{t('setup.local.online')}</Badge>
          : <Badge tone="ok" icon="check" testId={`local-status-${server.id}`}>{t('setup.key.saved')}</Badge>;
    return (
      <Row key={server.id} testId={`saved-local-${server.id}`}>
        <Cell className="key-provider-cell">
          <span className="key-provider-text">
            <span className="key-provider-name"><strong>{revealControls(server.name)}</strong>{server.shared
              ? <Badge tone="info" icon="screen" testId={`shared-badge-${server.id}`}>{t('setup.local.sharedBadge')}</Badge>
              : <Badge>{t('setup.local.badge')}</Badge>}{server.api !== LOCAL_SERVER_APIS[0] && <Badge testId={`api-badge-${server.id}`}>{LOCAL_SERVER_API_LABELS[server.api]}</Badge>}{server.hasKey && !server.shared && <AccountKindBadge kind="apiKey" />}</span>
            <span className="ui-sub ui-mono" title={server.address}>{revealControls([server.address, date].filter(Boolean).join(' · '))}</span>
            {server.status === 'offline' && server.statusDetail && !removal?.error && <span className="ui-sub" data-testid={`local-status-detail-${server.id}`}>{revealControls(server.statusDetail)}</span>}
            {removal?.error && <span className="ui-sub ui-err" role="alert">{revealControls(removal.error)}</span>}
          </span>
        </Cell>
        <Cell>{statusBadge}</Cell>
        <Actions>
          <IconButton icon="edit" testId={`edit-local-${server.id}`} label={t('setup.local.editFor', { name: server.name })}
            disabled={inert || open || removal?.pending} onClick={() => editServer(server.id)} />
          <IconButton icon="trash" tone="danger" testId={`remove-local-${server.id}`} label={t('setup.local.removeFor', { name: server.name })}
            disabled={inert || removal?.pending || editingId === server.id} onClick={() => removeServer(server.id)} />
        </Actions>
      </Row>
    );
  }
}
