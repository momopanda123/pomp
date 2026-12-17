import { memo, useCallback, useContext, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type FocusEvent, type KeyboardEvent, type ReactNode, type RefObject } from 'react';
import { isAcpChat, ModeContext, persistentLabel, ultraHint, type PersistentPicker } from '../modeContext';
import { focusControlOrInput } from '../composerControls';
import { useT, type Translate } from '../i18n';
import type { SessionInfoPayload } from '../protocol';
import { groupModelsWithServers, modelKey, parseModelKey, hostProviderName, localizedProviderName, thinkingLabel, unavailableLocalServerCopy, type ModelGroup, type SetupReply, type SetupState } from '../setup';
import { useSetupCommands } from '../setupCommands';
import { reportStatus } from '../statusBar';
import { ClampedText } from './ClampedText';
import { FastToggle } from './ComposerMeters';
import { Icon, type IconName } from './Icon';
import { Note } from './Note';
import { plainControls, revealControls } from './RevealControls';
import { Badge, type BadgeTone } from './ui';
import { SectionRefresh } from './ViewSection';

const PAGE_STEP = 6;

/** omp's thinking levels, lowest first (`omp --thinking`). */
const STANDARD_LEVELS: readonly string[] = ['off', 'minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'auto'];

// ---- The popover -------------------------------------------------------------------------------------------------------

export interface PickerItem {
  id: string;
  label: string;
  title?: string;
  current?: boolean;
  /** Muted text at the right edge (the raw level next to its translation). */
  hint?: string;
  /** Render `hint` in monospace with clean truncation (e.g. host:port of an offline server). */
  monoHint?: boolean;
  /** Shown but not choosable (a thinking level the current model does not offer, or an offline server). */
  disabled?: boolean;
  /** Items with the same `groupKey` follow each other under one header (`group` is its text). */
  groupKey?: string;
  group?: string;
  /** Optional status badge beside the group header (e.g. Offline for an unreachable model server). */
  groupBadge?: { text: string; tone?: BadgeTone };
  /** Replaces the generic option test id (a few fixed lists name their rows). */
  testId?: string;
  /** A picture before the label (the send-target list's role and team pictures). */
  icon?: ReactNode;
  /** Keep the first option available to clear the choice, even while filtering. */
  reset?: boolean;
}

/** One disabled row representing a saved local server that is offline, awaiting restart, or has 0 models. */
export function unavailableServerPickerItem(
  group: ModelGroup,
  t: Translate,
  options?: { groupKey?: string; group?: string },
): PickerItem {
  const unavailable = group.unavailable!;
  const copy = unavailableLocalServerCopy(unavailable, t);
  const kindTag = unavailable.kind === 'offline' ? 'offline' : unavailable.kind === 'restartRequired' ? 'restart' : 'empty';
  return {
    id: `__local-status:${unavailable.server.id}`,
    label: copy.label,
    hint: copy.hint,
    monoHint: true,
    title: copy.title,
    disabled: true,
    groupKey: options?.groupKey ?? group.provider,
    group: options?.group ?? group.label,
    groupBadge: { text: copy.badge, tone: copy.tone },
    testId: `picker-local-${kindTag}-${unavailable.server.id}`,
  };
}

interface PopoverProps {
  /** `up`: floats above the picker row (composer). `inline`: part of the page flow below the chip (account panel). */
  placement: 'up' | 'inline';
  /** The element whose top the floating popover must stay below (its room is measured from there). */
  anchorRef: RefObject<HTMLElement | null>;
  id: string;
  testId: string;
  /** Accessible name of the list. */
  label: string;
  items: PickerItem[];
  search?: { value: string; onChange: (value: string) => void; placeholder: string; label: string };
  refreshModels?: { busy: boolean; onClick: () => void };
  status?: ReactNode;
  footer?: ReactNode;
  onChoose: (item: PickerItem) => void;
  /** Closes this innermost popup before an enclosing editor handles Escape. */
  onEscape?: () => void;
  /** How the current item shows: a check in a leading column (default), or a tinted row with no check column (the send-target list). */
  markCurrent?: 'check' | 'background';
}

const optionId = (id: string, index: number): string => `${id}-o${index}`;

/**
 * A listbox with an optional search box: arrow keys move, Enter chooses (never while an IME composes), the mouse highlights what it
 * moves over. Escape and clicks outside are handled by the owner. Focus starts in the search box (or on the list).
 */
export function PickerPopover({ placement, anchorRef, id, testId, label, items, search, refreshModels, status, footer, onChoose, onEscape, markCurrent = 'check' }: PopoverProps) {
  const t = useT();
  const popRef = useRef<HTMLDivElement>(null);
  const listRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const pointer = useRef<{ x: number; y: number } | null>(null);
  /** The row the user moved to; null = the default (the current item, or the first match while searching). */
  const [picked, setPicked] = useState<number | null>(null);

  const count = items.length;
  const hasReset = items[0]?.reset === true;
  const matchStart = hasReset ? 1 : 0;
  const firstEnabledMatch = items.findIndex((item, index) => index >= matchStart && !item.disabled);
  // Enter after typing chooses the first enabled match, never an implicit reset (even with no matches).
  const firstMatch = firstEnabledMatch >= 0 ? firstEnabledMatch : (count > matchStart ? matchStart : -1);
  const currentIndex = items.findIndex(item => item.current);
  const firstEnabled = items.findIndex(item => !item.disabled);
  const defaultIndex = search?.value
    ? firstMatch
    : currentIndex >= 0
      ? currentIndex
      : firstEnabled >= 0
        ? firstEnabled
        : 0;
  const activeIndex = count === 0 ? -1 : Math.min(picked ?? defaultIndex, count - 1);
  const activeId = activeIndex >= 0 ? optionId(id, activeIndex) : undefined;

  useEffect(() => {
    (inputRef.current ?? listRef.current)?.focus({ preventScroll: true });
  }, []);

  // The focus fell to the page (the focused "retry" button went away with the error it belonged to): bring it back, so that the
  // keys (arrows, Enter, Escape) keep working.
  useEffect(() => {
    const active = document.activeElement;
    if (active === document.body || active === null) (inputRef.current ?? listRef.current)?.focus({ preventScroll: true });
  });

  // A floating popover never grows past the top of the visible page (below the tab bar): it gets the room above it.
  useLayoutEffect(() => {
    if (placement !== 'up') return;
    const pop = popRef.current;
    const anchor = anchorRef.current;
    if (!pop || !anchor) return;
    const apply = (): void => {
      // The popover's bottom edge is fixed by CSS (it may sit above the whole composer, not just the chip row): its room is
      // everything between that edge and the top of what is visible — the nearest ancestor that clips (the tab page under the
      // tab bar), else the window.
      let top = 0;
      for (let element = pop.parentElement; element; element = element.parentElement) {
        if (getComputedStyle(element).overflowY !== 'visible') {
          top = Math.max(0, element.getBoundingClientRect().top);
          break;
        }
      }
      const room = Math.min(pop.getBoundingClientRect().bottom, anchor.getBoundingClientRect().top) - top - 6;
      // In a very short pane the list gets what room there is (it scrolls) rather than a minimum that runs off the top.
      pop.style.setProperty('--pop-max', `${Math.floor(Math.max(90, Math.min(room, 440)))}px`);
    };
    apply();
    window.addEventListener('resize', apply);
    return () => window.removeEventListener('resize', apply);
  }, [placement, anchorRef]);

  useEffect(() => {
    if (activeId) document.getElementById(activeId)?.scrollIntoView({ block: 'nearest' });
  }, [activeId, items]);

  const runs = useMemo(() => {
    const out: { key: string; group?: string; groupBadge?: PickerItem['groupBadge']; entries: { item: PickerItem; index: number }[] }[] = [];
    items.forEach((item, index) => {
      const key = item.groupKey ?? '';
      const last = out[out.length - 1];
      if (last && last.key === key) last.entries.push({ item, index });
      else out.push({ key, group: item.group, groupBadge: item.groupBadge, entries: [{ item, index }] });
    });
    return out;
  }, [items]);

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    // The legacy IME keyCode must be checked as well: Enter that ends a Korean composition is not a choice.
    if (event.defaultPrevented || event.nativeEvent.isComposing || event.keyCode === 229) return;
    if (event.key === 'Escape' && onEscape) {
      event.preventDefault(); event.stopPropagation(); onEscape(); return;
    }
    const target = event.target;
    if (target !== inputRef.current && target !== listRef.current) return; // keys on the footer button are its own
    const go = (index: number): void => {
      event.preventDefault();
      if (count > 0) setPicked(Math.min(count - 1, Math.max(0, index)));
    };
    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        if (count > 0) setPicked((activeIndex + 1) % count);
        break;
      case 'ArrowUp':
        event.preventDefault();
        if (count > 0) setPicked((activeIndex <= 0 ? count : activeIndex) - 1);
        break;
      case 'PageDown':
        go(activeIndex + PAGE_STEP);
        break;
      case 'PageUp':
        go(activeIndex - PAGE_STEP);
        break;
      case 'Home':
        if (target === listRef.current || (hasReset && !search?.value)) go(0);
        break;
      case 'End':
        if (target === listRef.current) go(count - 1);
        break;
      case 'Enter': {
        event.preventDefault();
        if (event.repeat) break; // a held key chooses nothing (the choice may open a confirmation that Enter would answer)
        const item = items[activeIndex];
        if (item && !item.disabled) onChoose(item);
        break;
      }
    }
  };

  return (
    // tabIndex -1: a click on text inside the popover leaves the focus within it (not on the page), so Escape still closes it.
    <div className={`picker-pop ${placement}`} ref={popRef} tabIndex={-1} data-testid={testId} onKeyDown={onKeyDown}>
      {search && (
        <div className="picker-search">
          <Icon name="search" size={12} />
          <input
            ref={inputRef}
            type="text"
            className="picker-search-input"
            data-testid={`${testId}-search`}
            role="combobox"
            aria-expanded="true"
            aria-controls={id}
            aria-autocomplete="list"
            aria-activedescendant={activeId}
            aria-label={search.label}
            placeholder={search.placeholder}
            autoComplete="off"
            autoCapitalize="off"
            spellCheck={false}
            value={search.value}
            onChange={(event) => {
              setPicked(null);
              search.onChange(event.target.value);
            }}
          />
          {refreshModels && <SectionRefresh testId={`${testId}-refresh`} label={t('setup.key.refresh')} {...refreshModels} />}
        </div>
      )}
      <div
        className="picker-list"
        id={id}
        ref={listRef}
        role="listbox"
        aria-label={label}
        tabIndex={search ? undefined : -1}
        aria-activedescendant={search ? undefined : activeId}
        data-testid={`${testId}-list`}
      >
        {runs.map((run) => {
          const options = run.entries.map(({ item, index }) => (
            <button
              type="button"
              role="option"
              tabIndex={-1}
              key={item.id}
              id={optionId(id, index)}
              className={`picker-option${index === activeIndex ? ' active' : ''}${item.disabled ? ' disabled' : ''}${item.reset ? ' reset' : ''}${markCurrent === 'background' && item.current ? ' current' : ''}`}
              aria-selected={item.current === true}
              aria-disabled={item.disabled || undefined}
              data-testid={item.testId ?? 'picker-option'}
              data-current={item.current ? 'true' : undefined}
              title={plainControls(item.title ?? item.label)}
              onMouseDown={(event) => event.preventDefault()} // keep the focus in the search box
              onMouseMove={(event) => {
                // Real pointer movement only: the synthetic move of a list scrolling under a still pointer (no movement, same point)
                // must not steal the keyboard's row. A real first move counts, so the row under the pointer lights up at once.
                const last = pointer.current;
                pointer.current = { x: event.clientX, y: event.clientY };
                const moved = event.movementX !== 0 || event.movementY !== 0 || (last !== null && (last.x !== event.clientX || last.y !== event.clientY));
                if (moved && index !== activeIndex) setPicked(index);
              }}
              onClick={() => {
                if (!item.disabled) onChoose(item);
              }}
            >
              {markCurrent === 'check' && <span className="picker-check" aria-hidden="true">
                {item.current && <Icon name="check" size={12} />}
              </span>}
              {item.icon && <span className="picker-icon" aria-hidden="true">{item.icon}</span>}
              <span className="picker-label">{revealControls(item.label)}</span>
              {item.hint && <span className={item.monoHint ? 'picker-hint ui-mono' : 'picker-hint'}>{revealControls(item.hint)}</span>}
            </button>
          ));
          return run.group !== undefined ? (
            <div role="group" aria-label={plainControls(run.groupBadge ? `${run.group} (${run.groupBadge.text})` : run.group)} key={`g:${run.key}`}>
              <div className="picker-group" aria-hidden="true">
                <span className="picker-group-label">{revealControls(run.group)}</span>
                {run.groupBadge && <Badge tone={run.groupBadge.tone}>{revealControls(run.groupBadge.text)}</Badge>}
              </div>
              {options}
            </div>
          ) : (
            options
          );
        })}
      </div>
      {status}
      {footer}
    </div>
  );
}

// ---- The chip (trigger) -------------------------------------------------------------------------------------------------

interface ChipProps {
  icon: IconName;
  text: string;
  title: string;
  ariaLabel: string;
  disabled: boolean;
  expanded: boolean;
  controls: string | undefined;
  busy: boolean;
  testId: string;
  chipRef: RefObject<HTMLButtonElement | null>;
  onClick: () => void;
}

function Chip({ icon, text, title, ariaLabel, disabled, expanded, controls, busy, testId, chipRef, onClick }: ChipProps) {
  return (
    <button
      type="button"
      ref={chipRef}
      className="chip"
      data-testid={testId}
      disabled={disabled}
      title={title}
      aria-label={ariaLabel}
      aria-haspopup="listbox"
      aria-expanded={expanded}
      aria-controls={expanded ? controls : undefined}
      aria-busy={busy || undefined}
      onClick={onClick}
      onKeyDown={(event) => {
        if (event.key === 'ArrowDown' && !expanded && !event.nativeEvent.isComposing) {
          event.preventDefault();
          onClick();
        }
      }}
    >
      {busy ? <span className="spinner" aria-hidden="true" /> : <Icon name={icon} size={12} />}
      <span className="chip-text">{revealControls(text)}</span>
      <Icon name="chevronDown" size={11} className="chip-caret" />
    </button>
  );
}

// ---- The pickers --------------------------------------------------------------------------------------------------------

function persistentItems(t: Translate, picker: PersistentPicker, disabled = false): PickerItem[] {
  return picker.levels.map(level => ({
    id: level, testId: `persistent-thinking-${level}`, current: level === picker.value,
    label: persistentLabel(t, level), disabled: disabled || picker.disabled,
  }));
}

function choosePersistent(picker: PersistentPicker, item: PickerItem) {
  const level = picker.levels.find(level => level === item.id);
  if (level && !item.current && !picker.disabled) picker.choose(level);
}

export function PersistentThinkingPicker({ picker }: { picker: PersistentPicker }) {
  const t = useT();
  const id = useId();
  const button = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState(false);
  const label = persistentLabel(t, picker.value);
  const title = `${t('mode.persistent')} · ${t('picker.thinkingShort')}: ${label}`;
  const close = () => {
    setOpen(false);
    button.current?.focus({ preventScroll: true });
  };
  return <div className="mode-persistent-thinking" onBlur={event => {
    if (!event.currentTarget.contains(event.relatedTarget)) setOpen(false);
  }}>
    <button type="button" className="btn small" ref={button} data-testid="persistent-thinking" aria-label={title} title={title}
      aria-haspopup="listbox" aria-expanded={open} aria-controls={open ? id : undefined} disabled={picker.disabled}
      onClick={() => setOpen(!open)}>
      <span>{label}</span><Icon name="chevronDown" size={11} />
    </button>
    {open && <PickerPopover placement="up" anchorRef={button} id={id} testId="persistent-thinking-picker"
      label={title} items={persistentItems(t, picker)} onEscape={close} onChoose={item => { close(); choosePersistent(picker, item); }} />}
  </div>;
}

export interface ModelPickersProps {
  session: SessionInfoPayload | null;
  setup: SetupState | null;
  /** Answers to this page's commands (see `AppState.setupReplies`). */
  replies: SetupReply[];
  /** omp is running: its models can be listed and switched. */
  connected: boolean;
  /** `composer`: chips in a row, the popover floats above them. `panel`: stacked with labels, the popover opens in the flow. */
  variant: 'composer' | 'panel';
  /** Opens the account panel (the model popover offers it at its foot). */
  onManage?: () => void;
  /** Called after a choice or when a popover closes by choosing, so that the caller can put the focus where it belongs. */
  onChosen?: () => void;
  /** Slash commands request a picker without synthesizing DOM clicks. */
  pickerRequest?: { kind: 'model' | 'thinking'; revision: number };
}

type Kind = 'model' | 'thinking';

/**
 * The model and thinking-level pickers: two chips showing what is current, each opening a small listbox. The model list has a
 * search box and is grouped by provider.
 * Choosing sends `setModel` / `setThinking`; the chip shows the choice (with a spinner) until `session/info` confirms it or the
 * host answers with an error, which is shown under the chips.
 */
function ModelPickersView({ session, setup, replies, connected, variant, onManage, onChosen, pickerRequest }: ModelPickersProps) {
  const t = useT();
  const { post, feedback, clear, sent } = useSetupCommands(replies);
  const baseId = useId();
  const rootRef = useRef<HTMLDivElement>(null);
  const modelChip = useRef<HTMLButtonElement>(null);
  const thinkingChip = useRef<HTMLButtonElement>(null);
  const [open, setOpen] = useState<Kind | null>(null);
  const [query, setQuery] = useState('');
  const [pendingModel, setPendingModel] = useState<{ key: string; name: string } | null>(null);
  const [pendingLevel, setPendingLevel] = useState<string | null>(null);
  // A level chosen in Ultra: Ultra ends first (normal reasoning), then this level is set.
  const [levelAfterUltra, setLevelAfterUltra] = useState<{ sessionId?: string; key: string; level: string } | null>(null);
  const placement = variant === 'composer' ? 'up' : 'inline';

  const models = setup?.models;
  const providers = setup?.providers;
  const label = useCallback((provider: string) => localizedProviderName(hostProviderName(providers, provider), t), [providers, t]);

  // What is current: the session reports it (it follows `set_model` asynchronously); the setup state is the fallback.
  const sessionModel = session?.model;
  const known = sessionModel ?? setup?.currentModel;
  const acp = isAcpChat(session, setup?.currentModel);
  const currentKey = known ? modelKey(known) : '';
  const sameModel = !sessionModel || !setup?.currentModel ||
    (sessionModel.provider === setup.currentModel.provider && sessionModel.id === setup.currentModel.id);
  const listedName = known ? models?.find((model) => model.provider === known.provider && model.id === known.id)?.name : undefined;
  const sessionName = sessionModel?.name;
  const currentName = known ? sessionName || listedName || known.id : undefined;
  const currentLevel = session?.thinkingLevel || (sameModel ? setup?.currentThinking : undefined);
  const modes = useContext(ModeContext);
  const selected = modes?.info?.mode ?? 'normal';
  const ultra = selected === 'ultra';
  const ultraManaged = modes?.info?.ultraManaged;
  const ultraWorker = modes?.info?.ultraWorker;
  const persistent = modes?.persistent;
  const locked = ultra && !ultraManaged;
  const modeDisabled = !connected || !!pendingModel || !!pendingLevel || !modes || modes.disabled;
  // The Persistent toggle shows the choice from the click on (its confirmation panel included), like Fast and 제안;
  // pressed again before confirming, it cancels that choice.
  const persistentShown = (modes?.pendingMode ?? selected) === 'persistent';
  const persistentCancels = modes?.pendingMode === 'persistent' && selected !== 'persistent' && !!modes.cancel;
  const persistentBlocked = !persistentCancels && (modeDisabled || (!modes?.info?.persistentAvailable && selected !== 'persistent'));
  const ultraAvailable = modes?.info?.ultraAvailable === true;

  const modelAnswer = feedback('setModel');
  const levelAnswer = feedback('setThinking');
  const modelsAnswer = feedback('models');
  const levelsAnswer = feedback('thinking');

  // The chosen value stays on the chip until the session reports it; a failed or lost answer gives the old value back.
  useEffect(() => {
    if (!pendingModel) return;
    if (currentKey === pendingModel.key || modelAnswer.error) {
      setPendingModel(null);
      return;
    }
    if (!modelAnswer.done) return;
    const timer = window.setTimeout(() => setPendingModel(null), 5000);
    return () => window.clearTimeout(timer);
  }, [pendingModel, currentKey, modelAnswer.done, modelAnswer.error]);
  useEffect(() => {
    if (pendingLevel === null) return;
    if (currentLevel === pendingLevel || levelAnswer.error) {
      setPendingLevel(null);
      return;
    }
    if (!levelAnswer.done) return;
    const timer = window.setTimeout(() => setPendingLevel(null), 5000);
    return () => window.clearTimeout(timer);
  }, [pendingLevel, currentLevel, levelAnswer.done, levelAnswer.error]);

  useEffect(() => {
    if (!connected) setOpen(null);
  }, [connected]);

  // A new session or model owns its own settings; delayed acknowledgements must not override the new chips.
  useLayoutEffect(() => {
    setPendingModel(null);
    clear('setModel');
  }, [session?.sessionId, clear]);
  useLayoutEffect(() => {
    setPendingLevel(null);
    clear('setThinking');
    clear('thinking');
  }, [session?.sessionId, currentKey, clear]);

  // Do not let a still-open Persistent choice turn into an ordinary chat effort after a scope change.
  useLayoutEffect(() => {
    setOpen(previous => previous === 'thinking' ? null : previous);
  }, [session?.sessionId, currentKey, selected]);

  // A click outside, or the focus leaving, closes the popover (Escape is handled on the root).
  useEffect(() => {
    if (open === null) return;
    const onPointerDown = (event: PointerEvent): void => {
      if (event.target instanceof Node && rootRef.current?.contains(event.target)) return;
      setOpen(null);
    };
    document.addEventListener('pointerdown', onPointerDown, true);
    return () => document.removeEventListener('pointerdown', onPointerDown, true);
  }, [open]);

  const onRootBlur = (event: FocusEvent<HTMLDivElement>): void => {
    const next = event.relatedTarget;
    if (open !== null && next instanceof Node && !rootRef.current?.contains(next)) setOpen(null);
  };
  const onRootKeyDown = (event: KeyboardEvent<HTMLDivElement>): void => {
    if (event.defaultPrevented || event.key !== 'Escape' || open === null || event.nativeEvent.isComposing || event.keyCode === 229) return;
    event.preventDefault();
    event.stopPropagation(); // Escape closes the popover only; it must not also move the focus away (see useEscapeToComposer)
    const chip = open === 'model' ? modelChip : thinkingChip;
    setOpen(null);
    focusControlOrInput(chip.current, rootRef.current?.closest('.composer')?.querySelector<HTMLElement>('[data-pomp-composer]'));
  };

  // ---- commands ----
  const requestModels = (action: 'listModels' | 'refreshModels'): void => {
    if (!modelsAnswer.pending) post('models', (requestId) => ({ requestId, action }), action);
  };
  const requestLevels = (): void => {
    if (!feedback('thinking').pending) post('thinking', (requestId) => ({ requestId, action: 'listThinking' }));
  };

  const toggle = (kind: Kind): void => {
    if (!connected || (kind === 'thinking' && pendingModel)) return;
    if (open === kind) {
      setOpen(null);
      return;
    }
    setQuery('');
    setOpen(kind);
    if (kind === 'model') {
      // Saved model servers (another PC's share among them) can change while the list is shown: they are read again on every open,
      // the last list staying in view meanwhile.
      if (!models || setup?.modelsError || (setup?.localServers.length ?? 0) > 0) requestModels('listModels');
    } else {
      requestLevels(); // the levels depend on the current model, so they are asked for on every open
    }
  };

  const requestedRevision = useRef<number | undefined>(undefined);
  useEffect(() => {
    if (!pickerRequest || pickerRequest.revision === requestedRevision.current || !connected) return;
    requestedRevision.current = pickerRequest.revision;
    if (open !== pickerRequest.kind) toggle(pickerRequest.kind);
  }, [pickerRequest, connected]);

  const finish = (kind: Kind): void => {
    setOpen(null);
    if (onChosen) onChosen();
    else (kind === 'model' ? modelChip : thinkingChip).current?.focus();
  };

  const chooseModel = (item: PickerItem): void => {
    const model = parseModelKey(item.id);
    if (model && item.id !== currentKey) {
      const posted = post('setModel', (requestId) => ({ requestId, action: 'setModel', provider: model.provider, modelId: model.id }));
      if (posted) setPendingModel({ key: item.id, name: item.label });
    }
    finish('model');
  };

  const chooseLevel = (item: PickerItem): void => {
    if (item.id === 'mode:ultra') {
      if (!modeDisabled) modes.change('ultra');
    } else if (persistent) {
      if (!modeDisabled) choosePersistent(persistent, item);
    } else if (ultra) {
      if (!modeDisabled) { modes.change('normal'); setLevelAfterUltra({ sessionId: session?.sessionId, key: currentKey, level: item.id }); }
    } else if (item.id !== currentLevel) {
      const posted = post('setThinking', (requestId) => ({ requestId, action: 'setThinking', level: item.id }));
      if (posted) setPendingLevel(item.id);
    }
    finish('thinking');
  };
  // Once the switch to normal reasoning has settled: the chosen level, unless it is already the one normal reasoning came back with.
  // A refused or failed switch leaves Ultra on and sets nothing.
  useEffect(() => {
    if (!levelAfterUltra || modes?.pending) return;
    setLevelAfterUltra(null);
    if (session?.sessionId !== levelAfterUltra.sessionId || currentKey !== levelAfterUltra.key ||
        selected !== 'normal' || levelAfterUltra.level === currentLevel) return;
    const posted = post('setThinking', (requestId) => ({ requestId, action: 'setThinking', level: levelAfterUltra.level }));
    if (posted) setPendingLevel(levelAfterUltra.level);
  }, [levelAfterUltra, modes?.pending, selected, currentLevel, post, session?.sessionId, currentKey]);

  // ---- the model list ----
  const localServers = setup?.localServers;
  const modelItems = useMemo<PickerItem[]>(() => {
    if (!models) return [];
    return groupModelsWithServers(models, localServers, query, label, t).flatMap((group) =>
      group.unavailable
        ? [unavailableServerPickerItem(group, t)]
        : group.models.map((model) => ({
            id: modelKey(model),
            label: model.name || model.id,
            title: `${model.provider}/${model.id}`,
            current: modelKey(model) === currentKey,
            groupKey: group.provider,
            group: group.label,
          })),
    );
  }, [models, localServers, query, label, currentKey, t]);

  const modelsError = setup?.modelsError ?? modelsAnswer.error;
  const modelStatus = modelsAnswer.pending || (!models && !modelsError) ? (
    <div className="picker-status" role="status" data-testid="picker-loading">
      <span className="spinner" aria-hidden="true" />
      <span>{t('picker.loading')}</span>
    </div>
  ) : null;
  const refreshModels = { busy: modelsAnswer.pending, onClick: () => requestModels('refreshModels') };
  const modelFailure =
    modelsError && !modelsAnswer.pending ? (
      <div className="picker-status error" role="alert" data-testid="picker-error">
        <span className="picker-status-text">
          <strong>{t('picker.loadFailed')}</strong>
          <ClampedText text={modelsError} />
        </span>
        {sent.models?.tag !== 'refreshModels' && (
          <button type="button" className="btn subtle" data-testid="picker-retry" onClick={() => requestModels('listModels')}>
            {t('picker.retry')}
          </button>
        )}
      </div>
    ) : null;

  const modelFooter = onManage ? (
    <div className="picker-foot">
      <button
        type="button"
        className="btn subtle small"
        data-testid="picker-manage"
        onClick={() => {
          setOpen(null);
          onManage();
        }}
      >
        {t('picker.manage')}
      </button>
    </div>
  ) : null;

  // ---- the thinking list ----
  const levels = sameModel ? setup?.thinkingLevels : undefined;
  const levelItems = useMemo<PickerItem[]>(() => {
    if (open !== 'thinking') return [];
    // Special modes are not thinking levels, even if an engine lists them alongside fixed efforts.
    const fixed = !persistent && levels ? acp ? levels : levels.filter(level => level !== 'ultra' && level !== 'persistent') : [];
    const all = !acp && fixed.length > 1 ? [...STANDARD_LEVELS.filter(level => level !== 'auto' || fixed.includes(level)), ...fixed.filter(level => !STANDARD_LEVELS.includes(level))] : fixed;
    // In Ultra a level is a way out of it: choosing one returns to normal reasoning at that level.
    const items = persistent ? persistentItems(t, persistent, modeDisabled) : all.map<PickerItem>((level) => {
      const shown = thinkingLabel(t, level);
      const offered = fixed.includes(level);
      return {
        id: level,
        label: shown,
        title: offered ? level : `${level}: ${t('picker.levelUnsupported')}`,
        current: !ultra && level === currentLevel,
        disabled: !offered || (ultra && modeDisabled),
        hint: !offered ? t('picker.levelUnsupported') : shown.toLowerCase() === level.toLowerCase() ? undefined : level,
      };
    });
    if (ultraAvailable) {
      const hint = ultraHint(t, ultraManaged, ultraWorker);
      items.push({ id: 'mode:ultra', testId: 'mode-ultra', label: t('mode.ultra'), title: hint,
        hint, current: ultra, disabled: modeDisabled });
    }
    return items;
  }, [open, acp, levels, currentLevel, t, persistent, modeDisabled, ultraAvailable, ultra, ultraManaged, ultraWorker]);
  let levelStatus: ReactNode = null;
  if (!levels) {
    levelStatus = levelsAnswer.error ? (
      <div className="picker-status error" role="alert" data-testid="picker-error">
        <span className="picker-status-text">
          <strong>{t('picker.thinkingLoadFailed')}</strong>
          <ClampedText text={levelsAnswer.error} />
        </span>
        <button type="button" className="btn subtle" data-testid="picker-retry" onClick={requestLevels}>
          {t('picker.retry')}
        </button>
      </div>
    ) : (
      <div className="picker-status" role="status" data-testid="picker-loading">
        <span className="spinner" aria-hidden="true" />
        <span>{t('picker.thinkingLoading')}</span>
      </div>
    );
  } else if ((levels.length <= 1 && !ultraAvailable && !persistent && !ultra) || !levelItems.length) {
    levelStatus = (
      <div className="picker-status" role="status" data-testid="picker-fixed">
        <span>{t('picker.thinkingFixed')}</span>
      </div>
    );
  }

  // ---- what the chips show ----
  const shownModel = pendingModel ? pendingModel.name : currentName;
  const shownLevel = pendingLevel ?? currentLevel;
  const modelText = shownModel ?? t('status.noModel');
  const effortText = shownLevel ? thinkingLabel(t, shownLevel) : t('picker.thinkingShort');
  const levelText = persistent ? persistentLabel(t, persistent.value)
    : locked ? t(`mode.${selected}`) : ultra ? (shownLevel ? `${t('mode.ultra')} · ${effortText}` : t('mode.ultra'))
    : effortText;
  // Attributes cannot carry markup: host text in them gets its control characters shown as markers (plainControls).
  // The model chip names the model only; the context usage has its own meter (and tooltip) above the input.
  const modelTitle = plainControls(known ? `${t('status.model')}: ${known.provider}/${known.id}` : t('status.noModel'));
  const levelTitle = plainControls(persistent ? `${t('mode.persistent')} · ${levelText}`
    : locked ? t('mode.locked', { mode: levelText })
      : `${t('status.thinking')}: ${shownLevel ?? '-'}`);
  const modelListId = `${baseId}-models`;
  const levelListId = `${baseId}-levels`;
  const inline = placement === 'inline';

  const modelPopover =
    open === 'model' ? (
      <PickerPopover
        placement={placement}
        anchorRef={rootRef}
        id={modelListId}
        testId="model-popover"
        label={t('status.model')}
        items={modelItems}
        search={{ value: query, onChange: setQuery, placeholder: t('picker.searchPlaceholder'), label: t('picker.search') }}
        refreshModels={refreshModels}
        status={
          <>
            {modelStatus}
            {modelFailure}
          </>
        }
        footer={modelFooter}
        onChoose={chooseModel}
      />
    ) : null;
  const levelPopover =
    open === 'thinking' ? (
      <PickerPopover
        placement={placement}
        anchorRef={rootRef}
        id={levelListId}
        testId="thinking-popover"
        label={t('status.thinking')}
        items={levelItems}
        status={levelStatus}
        onChoose={chooseLevel}
      />
    ) : null;

  const modelChipView = (
    <Chip
      icon="cpu"
      text={modelText}
      title={modelTitle}
      ariaLabel={plainControls(t('picker.modelAria', { name: modelText }))}
      disabled={!connected}
      expanded={open === 'model'}
      controls={modelListId}
      busy={pendingModel !== null && !modelAnswer.error}
      testId="model-chip"
      chipRef={modelChip}
      onClick={() => toggle('model')}
    />
  );
  const levelChipView = (
    <Chip
      icon="brain"
      text={levelText}
      title={levelTitle}
      ariaLabel={plainControls(t('picker.thinkingAria', { name: levelText }))}
      disabled={!connected || !!pendingModel || (!!persistent && modeDisabled)}
      expanded={open === 'thinking'}
      controls={levelListId}
      busy={levelAnswer.pending || (pendingLevel !== null && !levelAnswer.error)}
      testId="thinking-chip"
      chipRef={thinkingChip}
      onClick={() => toggle('thinking')}
    />
  );

  // Above the input a failed change goes to the VS status bar (and the POMP log) and is cleared at once, so the chip row stays as it is;
  // in the account panel it stays as a note under its field.
  const composerNotes = variant === 'composer';
  useEffect(() => {
    if (!composerNotes || !modelAnswer.error) return;
    reportStatus(`${t('picker.modelFailed')} — ${modelAnswer.error}`);
    clear('setModel');
  }, [composerNotes, modelAnswer.error]);
  useEffect(() => {
    if (!composerNotes || !levelAnswer.error) return;
    reportStatus(`${t('picker.thinkingFailed')} — ${levelAnswer.error}`);
    clear('setThinking');
  }, [composerNotes, levelAnswer.error]);
  const notes = composerNotes ? null : (
    <>
      {modelAnswer.error && (
        <Note tone="error" text={t('picker.modelFailed')} detail={modelAnswer.error} onDismiss={() => clear('setModel')} />
      )}
      {levelAnswer.error && (
        <Note tone="error" text={t('picker.thinkingFailed')} detail={levelAnswer.error} onDismiss={() => clear('setThinking')} />
      )}
    </>
  );

  return (
    <div className={`pickers pickers-${variant}`} ref={rootRef} data-testid={`pickers-${variant}`} onKeyDown={onRootKeyDown} onBlur={onRootBlur}>
      {inline ? (
        <>
          <div className="picker-field">
            <span className="picker-field-label">{t('setup.model.current')}</span>
            <div className="picker">
              {modelChipView}
              {modelPopover}
            </div>
          </div>
          <div className="picker-field">
            <span className="picker-field-label">{t('status.thinking')}</span>
            <div className="picker">
              {levelChipView}
              {levelPopover}
            </div>
          </div>
        </>
      ) : (
        <>
          <div className="picker-row">
            <div className="picker picker-model">{modelChipView}</div>
            {!(persistent && modes?.pending) && <div className="picker picker-thinking" data-persistent={persistent ? true : undefined}>{levelChipView}</div>}
            {modes?.info && <button type="button" className="icon-btn persistent-toggle" data-testid="persistent-toggle"
              aria-pressed={persistentShown} aria-label={t('mode.persistent')}
              aria-disabled={persistentBlocked}
              title={persistentCancels ? t('mode.disable')
                : selected !== 'persistent' && !modes?.info?.persistentAvailable ? `${t('mode.persistent')} · ${t('picker.levelUnsupported')}`
                : modeDisabled ? t('mode.busyTip') : t(selected === 'persistent' ? 'mode.disable' : 'mode.enable')}
              onClick={() => {
                if (persistentBlocked || !modes) return;
                if (persistentCancels) { modes.cancel?.(); return; }
                setOpen(null); modes.change(selected === 'persistent' ? 'normal' : 'persistent');
              }}><Icon name="infinity" size={16} /></button>}
            <FastToggle key={`${session?.sessionId}:${currentKey}`} acp={acp} fast={session?.fastMode} connected={connected && !pendingModel} />
          </div>
          {modelPopover}
          {levelPopover}
        </>
      )}
      {notes && (modelAnswer.error || levelAnswer.error) && <div className="picker-notes">{notes}</div>}
    </div>
  );
}

export const ModelPickers = memo(ModelPickersView);
