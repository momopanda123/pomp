# Pomp UI protocol (WebView2 chat UI ⇄ VS host)

This is the contract between the chat page and the host.

- The chat page is `src/Pomp.WebUI`, hosted in WebView2 inside the `Pomp` tool window.
- The host is the `Pomp.Core` session controller.
- The page never talks to omp or to Visual Studio APIs directly (design Layer 1 → Layer 2 only).
- C# mirror: `src/Pomp.Contracts/Ui/UiProtocol.cs`.

## Transport

### Channel and envelope

- Page → host: `window.chrome.webview.postMessage(obj)`. The argument is an object, not a string.
- Host → page: `CoreWebView2.PostWebMessageAsJson(json)`.
- The page listens with `window.chrome.webview.addEventListener("message", e => e.data)`. `e.data` is already an object.
- Envelope: `{ "type": string, "id"?: string, "payload"?: object }`.
- JSON conventions: camelCase property names, enums as camelCase strings, absent optional fields are omitted.
- Unknown `type` values must be ignored in both directions (forward compatibility).

### Startup and replay

- The page sends `ui/ready` once its listeners are installed.
- The host queues everything posted before that, then replays it in order, starting with `host/hello`.
- The host keeps a bounded log of the current session's transcript: the `chat/*` messages, reset by `session/new`.
- After every `ui/ready` the host sends `chat/replayBegin`, that log and `chat/replayEnd`.
  A reloaded page therefore shows the conversation again.
- After every `ui/ready` the host also sends the state messages outside the transcript again (setup, tools, skills, MCP, agents and the work states), also when the same page reloads on its existing channel.

### Inbound limits

The VS host enforces these limits. The constants live in `WebViewUiChannel`.

| limit | value |
|---|---|
| message size | at most 4 MiB, checked before parsing |
| `type` length | at most 64 characters |
| `ui/log` message size | at most 64 KiB |
| `ui/log` rate | token bucket of 200 messages/s, burst 400 |

- A message dropped for size is answered with `error` / `message_too_large`.
- The `ui/log` token bucket is reset on attach and on navigation.
- Excess `ui/log` lines are dropped with one throttled warning.
- Other message types are never rate-limited.
- The page refuses to send a message whose text exceeds omp's per-message limit, about 1 MiB of UTF-8. It keeps the draft.
- Both permission requests and generic questions block new chat submissions and retries. Editable drafts are preserved.
- Generic input/editor Enter handling ignores IME composition, including legacy keyCode 229.
- The chat composer also handles a Chromium race with the Korean IME: a key the IME lets through (Space, punctuation, Enter) can arrive before the IME's commit of the syllable being composed.
  - Text typed that way during an open composition keeps its place: once the composition ends, the caret goes back after it (the late commit had left the caret in front of it, so the next words landed before the space).
  - Enter that arrives with a real key code while the browser still reports the composition (`isComposing`) is held and handled as a normal Enter once the composition ends: it sends, picks from an open list, or breaks the line as usual.
  - Physical letter keys and the Hangul toggle are not proof that composition ended, even when a key event lacks `isComposing` and keyCode 229. Shortcuts and predictions stay suspended until the IME commits, the field loses focus, or the draft is explicitly replaced.

### Outbound queue and delivery failure

When the page is slow, the host folds messages into the message still waiting:

- consecutive `chat/assistantDelta` with the same message and kind, up to 65,536 characters per folded message;
- consecutive `chat/toolUpdate` for the same tool call.

The queue is bounded:

| limit | value |
|---|---|
| one message | at most 2 MiB of UTF-8 JSON |
| outbox | at most 8 MiB and 10,000 messages |
| before `ui/ready` | at most 2,000 messages |
| one post | must complete within 30 s |
| pending approvals and dialogs together | at most 128 requests and 4 MiB |

- When the queue is full, further `chat/toolUpdate` and `chat/notice` messages are dropped and logged.
- Delivery enters a **failed** state instead of silently losing history when:
  - any other message does not fit;
  - a post fails;
  - a post does not complete within 30 s.
- On entering the failed state:
  - pending approvals are denied;
  - pending dialogs are cancelled;
  - the queue is cleared;
  - one `error` with code `ui_delivery_failed` and `retryable: false` is queued.
- Nothing else is delivered until the page sends `ui/ready` again.
- That `ui/ready` starts a new delivery epoch. Its replay begins with the `ui_delivery_failed` error, so the page knows the transcript may be incomplete.
- Pending approvals and dialogs are replayed on every `ui/ready`. A request beyond their limit is denied or cancelled at once.
- Otherwise everything is delivered in order.

### Host-internal messages

The VS host handles these page messages in the WebView channel. They never reach the session.

#### `ui/toggleFocus`

- The page sends it when the `shortcuts.toggleFocus` chord of `host/hello` is pressed inside the page.
- The default chord is `Alt+J`, set in Tools > Options > Pomp > General > Shortcuts.
- Meta and AltGr do not match. IME composition, key repeat and keyCode 229 are ignored.
- The page app does not send it.

#### `ui/vsKey`

Payload: `{ chord }`, for example `"F5"`, `"Ctrl+F5"`, `"Ctrl+Shift+B"`, `"Ctrl+Break"` (modifiers in the order Ctrl, Alt, Shift).

- Keystrokes inside the WebView never reach Visual Studio's key bindings. The page passes on the Visual Studio keys it does not use itself.
- The page sends it from a bubbling window `keydown` listener for a key no element handled (`defaultPrevented` is false), and prevents the key's default:
  - `F1` to `F12` and `Break` with any Ctrl, Alt and Shift;
  - `Ctrl+Shift+B`.
- Not sent: a chord of `host/hello.shortcuts`, bare `F12` (developer tools), `Shift+F10` (a field's context menu), `Alt+F4`, key repeat, IME composition (keyCode 229), Meta and AltGr.
- The VS host runs the command bound to the chord in the Global scope of the current key bindings (Tools > Options > Environment > Keyboard), through `IVsUIShell.PostExecCommand`. It does nothing when no command is bound or the bound command is unavailable.
- The host accepts only the chords listed above.

#### `ui/pasteFiles`

- The chat input reserves its selection and sends `{ requestId, sessionId }` for a paste of files or an image without plain text. A page cannot read their paths.
- The VS host reads the clipboard on its UI thread: the file drop list, else the `PNG` format or the bitmap.
- The originating page receives `ui/pasteFilesResult { requestId, sessionId, files: [{ path, fullPath }], error? }`. Each result belongs to its own inline slot, even if the user keeps typing or changes tabs. A cancelled slot ignores a late result.
- An image is saved as a unique PNG under `<root>/.pomp/local/clipboard/`. On send, inline files occur at their original positions as `<pomp_file_reference>` JSON records in the prompt. The basket lists every inline file too, but only files added to the basket by themselves are sent in the separate attachment list.
- An `@` file or symbol uses a `<pomp_file_reference>` record at its input position. The record preserves the file, original token and, when supplied, owning project, symbol and one-based line and column. It is not a work target. Manually typed `@path` text is still ordinary text.
- An agent or team chosen from that list stays in the message text as `@[agent:developer]` or `@[team:feature-dev]`. The kind and roster ID distinguish identically named roles, teams and files. Mentions never set or clear the one-message recipient.
- **Copy message** puts readable text and an identity for the remembered message on the clipboard. The page restores references, ordered attachments and targets only when both the identity and the text match. Copying identical plain text elsewhere never brings back metadata.
- Folders and missing files are left out.

#### `ui/dropFiles`

- The page sends it when files are dropped on it, with `chrome.webview.postMessageWithAdditionalObjects`: the dropped `FileList` goes as the additional objects.
- Dropped anywhere but the chat input, the payload has no `requestId`: the VS host reads each `CoreWebView2File.Path` from `AdditionalObjects` and adds the files to the basket with `composer/prefill { files }`, without inserting into the input text. Folders and missing files are left out.
- Dropped on the chat input, the input reserves a place at the drop point (at the caret where the browser cannot tell the point; never replacing a selection) and sends `{ requestId, sessionId }` with the drop. The host answers with `ui/pasteFilesResult` for that request, as for a paste, and does not add the files to the basket itself: they show as chips in the text and, through them, in the basket. The host answers also when no file is left, which removes the reserved place.
- `AdditionalObjects` needs WebView2 SDK 1.0.1901.177 (earlier SDKs have the property but throw) and Runtime 113. VS 2017/2019 ship that SDK. VS 2022+ use their own copy, read through reflection.
- Where the runtime lacks the API, the page sends a `ui/status` warning instead. Where the host's WebView2 copy lacks it, the host logs a warning.
- A `text/uri-list` drag (Solution Explorer in VS 2017) is sent as `ui/dropFiles { paths }` (at most 500). The paths come from its `file:` URIs or, because Chromium hides those from pages, from the absolute paths the drag carries as plain text lines; other lines are ignored.
- A drag whose data the page cannot read at all (no types: Solution Explorer in later versions uses Visual Studio's own formats) is sent as `ui/dropFiles { projectItems: true }` with a plain `postMessage`.
  The host then adds Solution Explorer's selected files (the dragged items), only while Solution Explorer is the active window.
- The page accepts a drag as a copy, or as a link when its source allows no copy; no modifier key is needed. A source that only allows a move is refused, since it would then remove its file.
- The page cancels every file drop, so the WebView never navigates to a dropped file. Text dragged from the editor still drops into the chat input.

#### `ui/status`

Payload: `{ text, level: "error"|"warning"|"info" }`.

- These are the page's short notices that are not drawn inside the page. Sources:
  - the chat input and its chips;
  - the conversation header;
  - the partner tab strip;
  - the queue.
- Examples: a failed model, thinking or permission change; why a message was not sent; a lost target; a failed conversation-list request; a failed Live/bookmark change; a failed queue action.
- A slash command's refusal or failure is not a status-bar notice: the page adds it to the chat as a local `warning` notice, see "Slash commands".
  So is a failed rename of the conversation (also from the header), which the host reports with `chat/notice`.
- The VS host shows the text as `POMP: <text>` in the VS status bar, on one line and at most 300 characters.
- The VS host logs errors and warnings. A repeated notice is logged once.
- Dialog and form field errors stay where they are.
- When the page cannot post the message because its channel to Visual Studio failed, the notice shows in the banner above the chat instead.
  It stays until a later notice gets through or the banner is closed.

#### `ui/editorFollow`

Payload: `{ requestId, action: "set", live?, bookmarks? }`.

- It changes only the specified persisted editor toggles.
- The channel intercepts it before session dispatch. It causes no model request, token usage, or engine restart.
- `host/editorFollow` carries `{ live, bookmarks, requestId?, error? }`. It is sent:
  - after page readiness;
  - after Options/menu changes;
  - after each request, echoing its `requestId`, with `error` on failure.
- The page disables these controls until this capability/state payload arrives.
- The page renders only acknowledged values, and reports failed delivery or a missing reply.
- Before forwarding authoritative `session/info` to the page, the VS channel passes `workingDirectory`, `sessionId`, and `isStreaming` to the editor follow service on the UI thread.
- Session switches do not issue an extra model request or unconditionally erase other sessions' records.

## Draft-only voice input

### `dictation/set`, `dictation/reply`

- UI → host: `{ requestId, on }`. Each request has a fresh, nonblank ID of at most 128 characters. For `on: true`, that ID is also the engine capture ID.
- Host → UI: `{ requestId, ok, error? }`. A successful start reply means startup was requested, not that the microphone is ready.
- The host dispatches `dictation_start { captureId }` and `dictation_stop` outside the chat command queue; speech never creates a prompt.
- Repeated stops for one capture issue only one engine stop. Cancelling preparation is not a startup failure. The engine stop waits up to 120 seconds for its final text.

### `dictation/state`

Host → UI: `{ state: \"idle\"|\"starting\"|\"recording\"|\"transcribing\", captureId, text, error? }`.
`captureId` is null before the first capture; idle retains the last capture's final text/error. `text` is the entire cumulative preview, bounded to 24,000 characters, not a delta.

- The page anchors the draft/selection at the start request, so a terminal state batched with startup still applies once.
- It replaces only that capture's span and restores selection after React commits the textarea value, not in a speculative animation frame.
- A different conversation, replacement draft, stale capture, or replayed terminal state must not receive/duplicate speech. Host frames also match their originating engine connection.
- Capture locks typing/sending. Escape or the configured send key stops capture without sending the draft.
- Leaving Chat, hiding the page/control/window, UI detachment, or engine shutdown ends capture. Startup cancellation preserves the original selection and draft.
- Recognition uses the native default microphone and local STT; WebView microphone permissions are not enabled.

## Structured case feedback

### The `present_case_feedback` tool

It accepts only `{ cases: [{ caseId, title, bodyMarkdown, image?, diagram? }] }`.

| field | meaning |
|---|---|
| `image` | workspace-relative path of an existing png/jpg/gif/webp/bmp, ≤ 1 MiB so its data URL fits one page message |
| `diagram` | Mermaid source, ≤ 4,000 characters |

- At most 8 cases may have an image.
- Its result text names the proposal: `(proposal <32 hex>)` inside the text.
- The page shows the proposal as cards inside the assistant reply, in place of that tool call.
- There is one comment box per case and one send for all. There is no separate feedback panel.
- The `case-review` skill tells the model when to use it.

### Ownership and enforcement

- The host issues the proposal ID and captures the current conversation and original turn target.
- Model arguments cannot choose the destination.
- The loaded `pomp-feedback-guard` extension marker is required at execution.
- The extension refuses subagent and unknown callers using the engine's caller identity.
- This is cooperative engine enforcement, not isolation against a compromised engine.
- A stale connection or ended originating turn cannot register a proposal.

### Messages

| type | direction | meaning |
|---|---|---|
| `feedback/command` | UI → host | Refresh, open, save a draft, submit or delete. |
| `feedback/image` | UI → host | Request a case image. |
| `feedback/imageResult` | host → UI | The image as a data URL, or an error. |
| `feedback/state` | host → UI | Feedback snapshot. |

#### `feedback/command`

- Fields: `action: refresh|open|draft|submit|delete`, `requestId`, `root`, `sessionId`.
- Mutations also carry `proposalId` and `revision`.
- Draft and submit also require `draftRevision` and `selections: [{ caseId, selected, comment, extra }]`.
- The cards send `selected` = the comment is not empty, and `extra: ""`.
- A submit with no commented case is refused.
- The queued message holds only the commented cases: id, title, comment. Its shape:
  `User feedback with comments on <n> of <total> cases (proposal <id>, revision <r>).` and further text,
  then a newline and `{"cases":[{caseId,title,comment,extra?}]}`.
- The page shows a message of exactly that shape as the cases and comments in the user bubble.
  In the queue and history preview it shows a one-line summary.
- Any other text, or one that does not parse, is shown as typed.

#### `feedback/image` and `feedback/imageResult`

- Request: `feedback/image { requestId, root, sessionId, proposalId, caseId }`.
- Answer: `feedback/imageResult { requestId, proposalId, caseId, dataUrl?, error? }`.
- When the host reads the image it re-checks the case's image path: inside the workspace, no links, type, size.
- It answers a `data:image/...;base64` URL. The page shows nothing else as an image.
- Nothing comes from the network.

#### `feedback/state`

- Fields: `requestId` matching the request when requested, `root`, `sessionId`, `entries`, optional `proposal`, `error`, and `notice`.
- Creation publishes an unsolicited snapshot.

### Revisions and storage

- Proposal revision and draft revision are separate.
- A stale draft version is refused, not overwritten.
- Storage is local and workspace-scoped under the POMP data directory.
- Mutations take an exclusive cross-process mutation lease.
- Full storage is reported, not evicted.

| limit | value |
|---|---|
| proposals | at most 100 |
| cases per proposal | at most 32 |
| case body | at most 8,000 characters |
| comment, addition | at most 2,000 characters each |

### State transitions

States: `draft → submitted → dispatching → accepted`.

- Draft save never requests a model.
- Final submission preserves the cases and selections as one prompt to the stored target.
- A durable dispatch claim precedes queue admission.
- `accepted` means host queue admission, **not** model success or permission to change files.
- Existing approval checks remain in force.
- A `submitted` record can retry identical content if no dispatch claim was taken.
- `dispatching` after interruption is uncertain and is never automatically resent.
- Accepted records are not resent.
- The chat queue is in memory and is not restored on application exit.
- An accepted record is historical evidence of admission, not proof that the request survived an exit or ran. Inspect chat and queue.

### Rendering

- Card bodies use the existing safe Markdown renderer.
- No arbitrary HTML, scripts, automatic external image fetches, or external publishing are introduced.
- Dirty UI drafts must survive unrelated snapshots.

## Host → UI

Host text the page shows says what happened, the current state or a reason.

- This covers errors, notices, state `message`s, row `note`s and approval bodies.
- It carries no instructions, retry advice or shortcut text.
- An input-validation error may name the accepted limits.
- Text written for the model is exempt: tool results and prompts. Tool cards show it as conversation content.

| type | payload | notes |
|---|---|---|
| `host/hello` | `{ version, vsVersion?, locale?, includeEditorContextByDefault, workTargets?, composerPredictions, wordCompletion, showTurnBenchmarks, autoExpandThinking?, showRemainingQuota?, approvalMode, questionsEnabled, shortcuts }` | First message after `ui/ready`. See "host/hello" below. |
| `host/editorFollow` | `{ live, bookmarks, requestId?, error? }` | Editor follow capability and applied settings. See "Host-internal messages". |
| `bridge/state` | `{ state, message?, attempt?, nextRetryMs?, reason? }` | Engine connection state. See "bridge/state" below. |
| `workspace/trustState` | `{ requestId?, root, required, trusted, fingerprint, files: [{ path, kind, detail? }], truncated?, error? }` | Workspace engine configuration needing trust. See "Workspace trust". |
| `theme/changed` | `{ kind: "dark"\|"light", colors: { [cssVar]: value }, fontFamily?, fontSizePx? }` | Apply every `colors` entry. |
| `session/info` | `{ model?, thinkingLevel?, sessionId?, sessionName?, contextUsage?, isStreaming, workingDirectory?, fastMode? }` | Session state for the composer. See "session/info" below. |
| `chat/turnStarted` | `{ promptId, clientMessageId?, timestamp?, text?, attachments?, requestFiles?, editorContext?, hasEditorContext?, readOnly?, team?, agent?, agentInstance?, main? }` | The host took a user message as a prompt. Time is Unix milliseconds, not when the page replayed it. |
| `chat/steered` | `{ steerId, clientMessageId?, text, attachments?, requestFiles?, editorContext? }` | A message steered into the running agent. See "Steering" below. |
| `chat/subagentAccepted` | `{ messageId, clientMessageId?, text, agentInstance, attachments?, requestFiles?, editorContext? }` | Existing subagent RPC acknowledged a direct message. It is acceptance, not that child's completion or a main turn. |
| `chat/steerWithdrawn` | `{ steerIds }` | Stop took these steered messages back before the agent read them; their bubbles show 전달 안 됨 / Not delivered. See "Steering" below. |
| `chat/assistantStart` | `{ messageId, timestamp? }` | New assistant bubble; original message time in Unix milliseconds. |
| `chat/assistantDelta` | `{ messageId, kind: "text"\|"thinking", delta }` | Append; render markdown incrementally. |
| `chat/assistantNarration` | `{ messageId, text }` | The ended thinking block was narration. See "chat/assistantNarration" below. |
| `chat/assistantEnd` | `{ messageId, stopReason?, errorMessage?, outputTokens?, generationDurationMs? }` | Finalize one bubble. Throughput is its reported output tokens divided by model-call seconds, excluding later tools, approval waits and other calls. |
| `chat/toolStart` | `{ toolCallId, toolName, args?, isHostTool }` | Collapsible tool card inside the current turn. |
| `chat/messageTarget` | `{ sessionId, role, bubbleId, promptId?, entryId?, retryEntryId?, canRetry? }` | Binds a live/replayed bubble to its active turn or persisted entry on the current branch. Bubbles with the same `retryEntryId` share one retry action; each keeps its own fork point. Identical text does not identify a target. |
| `chat/messageActionResult` | `{ requestId, ok, error?, rewindText?, rewindRequestFiles?, rewindAttachments?, rewindReadOnly? }` | Reply to `chat/messageAction {requestId, sessionId, role, bubbleId, action, promptId?, entryId?}`. `cancel` targets the active run. `rewind` branches before the user entry without resending it. The page restores its text, targets, attachments and read-only flag into an empty draft. `retry` branches before the entry and resubmits its original payload; `fork` includes the selected entry. `{requestId, sessionId, action: "continue", promptId}` appends a follow-up only for the latest stopped turn on the current branch, without resending the original prompt or draining a paused queue. |
| `chat/olderHistory` | `{ sessionId, cursor, remaining }` | Older items than those shown remain: pages that no longer fit the replay log, then restored items. `cursor` is opaque to the page. Sent after the initial slice or a replay. Scrolling near the top asks for them with `chat/loadOlder`. |
| `chat/olderLoaded` | `{ requestId, sessionId, ok, stale?, before?, nextCursor?, remaining?, frames? }` | Reply to `chat/loadOlder`. `frames` are the page's transcript messages (`{ type, payload }`, oldest first), from the replay log's earlier part or from the restored items, inserted above the current items with the scroll position kept. `nextCursor` is the next `before`, as opaque as `cursor` (0 = nothing left). `stale` (with `ok: false`) means the cursor cannot be served: the session is no longer the shown one, or its restored history is gone. |
| `chat/toolUpdate` | `{ toolCallId, text }` | Progress text; replace, not append. |
| `chat/toolEnd` | `{ toolCallId, toolName, isError, resultText?, durationMs? }` | `resultText` is already truncated by the host. |
| `chat/turnEnd` | `{ promptId, status: "completed"\|"aborted"\|"error", error?: { code, message, retryable }, benchmark?: { durationMs, outputTokens?, generationDurationMs? } }` | Re-enable input; show an error banner on `error`. Attach any benchmark to the last assistant bubble of this prompt, not to a new transcript row. |
| `chat/notice` | `{ level: "info"\|"warning"\|"error", message }` | Inline system note in the transcript. |
| `chat/advisorNotes` | `{ notes: [{ advisor, severity?, note }] }` | Advisor notes to the chat agent, one card. See "Advisors". |
| `permission/request` | `{ requestId, source: "hostTool"\|"ompApproval", kind, toolName, title, message?, tasks?: [{ agent, task }], target?, diff?, timeoutMs?, canRemember }` | Approval card inside the transcript. See "Request cards". |
| `permission/dismiss` | `{ requestId, reason? }` | The card closes without an answer from this page (`reason: "answered"`: answered elsewhere, e.g. from a messenger). |
| `permission/modeResult` | `{ requestId, ok, mode, error? }` | Exactly one answer per `permission/mode`. |
| `dialog/request` | `{ requestId, method: "select"\|"confirm"\|"input"\|"editor"\|"form", title?, message?, options?, placeholder?, defaultValue?, html?, timeoutMs? }` | Question from omp: an extension dialog, or the `ask` tool's whole form (`method: "form"`, the HTML `<form>` in `html`). See "Request cards". |
| `dialog/dismiss` | `{ requestId, reason? }` | The question closes; `reason: "answered"` when it was answered from a messenger. |
| `session/fastResult` | `{ requestId?, ok, error?, enabled, active }` | Exactly one answer per `session/fast`. |
| `session/modeResult` | `{ requestId, ok, error? }` | Correlated acknowledgement for `session/mode`. |
| `knowledge/draft` | `{ root, path, startLine, endLine, text }` | The editor's POMP ▸ Add to Knowledge. See "Knowledge". |
| `composer/prefill` | `{ sessionId?, text?, codeReference?, codeReferences?, referenceOrder?, inlinePaths?, files?, requestFiles?, includeEditorContext, editorSnapshot?, readOnly?, send, target?, pickTarget? }` | Input from the editor or Solution Explorer's POMP menu. See "composer/prefill" below. |
| `work/open` | `{ view }` | Open that view of the work tab. See "work/open" below. |
| `engine/info` | `{ source: "settings"\|"installed", version?, path? }` | Which omp runs. See "Engine version" below. |
| `session/newResult` | `{ requestId?, status: "completed"\|"failed"\|"cancelled", message?, replaySessionId? }` | Exactly one answer per `session/new`. See "session/newResult" below. |
| `workspace/files` | `{ requestId, files: [{ path, fullPath }], truncated, error? }` | Answer to `workspace/findFiles` / `workspace/pickFiles`. |
| `chat/replayBegin` | `{ truncated }` | Drop the transcript and rebuild it from the following `chat/*` messages. |
| `chat/replayEnd` | `{}` | End of the replayed transcript; live messages follow. |
| `agents/state` | `{ root?, roles: Role[], teams: Team[], diagnostics: string[], main, rolesHidden?, teamsHidden? }` | Agent roles and teams state. |
| `agents/reply` | `{ requestId, ok, error?, name?, transcript?, template?, preview? }` | Answer to `agents/command`. |
| `computer/state` | `{ policy: "off"\|"perConversation", browser, confirmReads, desktop, pending, available, acpScope?, message?, ownerElsewhere? }` | Computer use of this conversation. `ownerElsewhere`: the name of the conversation that holds it on this PC when that is not this one (see `computer/set`). |
| `computer/reply` | `{ requestId, ok, error? }` | Exactly one answer per `computer/set`. |
| `error` | `{ code, message, retryable }` | A host-level error not tied to a turn. |
| `btw/record` | `{ record: BtwRecord }` | A side question's full record at each lifecycle change. See "Side questions (/btw)". |
| `btw/delta` | `{ recordId, delta }` | Answer text of the running side question. |
| `btw/reply` | `{ requestId, ok, error?, record? }` | Exactly one answer per `btw/ask`. |
| `ultra/workerUpdate` | `{ sessionId, promptId, taskId, workerIndex, kind, workerLabel?, status?, assignment?, progressText?, toolCallId?, toolName?, toolArgs?, text?, isError?, tokens?, timestamp? }` | Lifecycle, tool call, status and token updates for one Ultra worker sub-chat. See "Ultra worker sub-chats". |
| `ultra/workerDelta` | `{ sessionId, promptId, taskId, workerIndex, messageId, deltaKind, delta, progressText?, tokens? }` | Streamed thinking or answer text of one Ultra worker sub-chat. |

`kind` of a permission request: `fileWrite` `projectChange` `processExec` `debuggerControl` `breakpointChange`
`bookmarkChange` `packageChange` `vcsWrite` `testRun` `other`.

The page keeps at most 2,000,000 characters of each kind (text, thinking) per assistant message; past that it stops appending and
shows that the answer was cut.

### host/hello

- It is the first message after `ui/ready`.
- It is sent again when:
  - the language option changes the effective locale. The option is Tools > Options > Pomp > General > Chat > Language: Automatic or one of the 15 languages;
  - the approval mode changes;
  - the shortcuts change;
  - a Chat option it carries changes (`includeEditorContextByDefault`, `composerPredictions`, `wordCompletion`, `showTurnBenchmarks`, `autoExpandThinking`, `showRemainingQuota`).
- Nothing else resets it. The page compares nothing; it applies what it gets.
- `locale` is the language's culture (`ko-KR`, `en-US`, `ja-JP`, `zh-TW`, ...) for an explicit choice, else VS's UI culture. The page shows English for a culture it has no texts in.
- `approvalMode` is the applied POMP approval policy: `alwaysAsk` \| `write` \| `yolo`.
  The composer's permission-mode chip shows it. `permission/mode` changes it.
- `chat/questions {requestId, root, sessionId, enabled}` changes the interactive question policy. With it on, an edit approach must be selected through a chat `dialog/request` (`select`) before the agent can change files: the engine's `edit`, `write` to a file, `ast_edit`, `apply_patch` and mutating `lsp` actions, `resolve` (which applies a staged `ast_edit`), and the host's buffer and project-item edits. The list ends with a free-text row and a no-change row; the free-text row is followed by an `input` request, and the text entered there is the selected approach. `delegate_task` and `run_team` also need a selected approach, except in a read-only request. Commands, builds, tests, screen control and other tools are not gated; the normal approvals apply. A tool approval, a clarification answer, or cancellation is not an edit choice. Neither state makes the agent ask about tool use: `approvalMode` and the enabled tools decide that. `chat/questionsResult {requestId, root, sessionId, enabled, ok, error?}` acknowledges the preference; `host/hello.questionsEnabled` publishes it. No engine restart or permission-mode change.
- `wordCompletion` is Tools > Options > Pomp > General > Chat > Word completion (default on; absent from an older host means on).
  While it is true, the page shows the rest of the word being typed and Tab inserts it. See "Word completion".
- `showTurnBenchmarks` is Tools > Options > Pomp > General > Chat > Show turn benchmarks (default on).
  False hides performance metrics on all reply bubbles without discarding measurements; timestamps and actions remain visible.
- `autoExpandThinking` is Tools > Options > Pomp > General > Chat > Auto-expand thinking (default off). True opens new thinking blocks expanded; blocks already shown keep their state.
- `showRemainingQuota` changes only the presentation of account quota graphs. True displays the remaining percentage; false or absent displays the used percentage. Applying it does not fetch usage again or change the underlying limits.

`shortcuts` come from Tools > Options > Pomp > General > Shortcuts.

- They are normalized chord strings such as `"Ctrl+Alt+T"`.
- A key may also be `,` `.` `;` `'`.
- An empty string means none.

| shortcut | default |
|---|---|
| `send` | `Enter`; the other value is `Ctrl+Enter` |
| `sendTargetPicker` | `Ctrl+Alt+T` |
| `previousTarget` | `Alt+,` |
| `nextTarget` | `Alt+.` |
| `previousChatTab` | `Ctrl+PageUp`: the previous chat tab (wraps around), also from the message input |
| `nextChatTab` | `Ctrl+PageDown`: the next chat tab (wraps around), also from the message input |
| `contextBasket` | `Alt+;` |
| `editorContext` | `Alt+'` |
| `liveFollow` | `Alt+L` |
| `liveBookmarks` | `Alt+K` |
| `permissionMode` | `Alt+Q` |
| `allow` | `Alt+A` |
| `deny` | `Alt+D` |
| `toggleFocus` | `Alt+J` |

### host/editorFollow

- VS-host editor capability and applied settings.
- `live` and `bookmarks` are independent toggles.
- It carries live Options/menu synchronization and correlated replies to `ui/editorFollow`.
- Live follows an applied edit 400 ms after the last one: the caret moves to its first changed line and the line is centred.
  It is skipped while an editor has keyboard focus or IME composition; a selection in that file keeps the caret and selection.

### bridge/state

- `state`: `stopped` `starting` `handshaking` `running` `reconnecting` `failed` `stopping`.
- Input is enabled only in `running`.
- `failed` shows *Restart* and *Show log* actions, with two exceptions:
  - `reason: "setupRequired"`: omp has no model provider yet. The page shows the engine setup panel instead. See "Engine setup (accounts / login / model / usage)".
  - `reason: "workspaceTrustRequired"`: the workspace has engine configuration the user has not trusted. The chat shows the trust card instead. See "Workspace trust".

### workspace/trustState

- It lists what omp would load from the workspace that runs code, starts processes, changes approvals or includes outside files.
- `kind`: `settings`, `mcp`, `tools`, `lsp`, `plugins`, `extensions`, `include`.
- `detail`: for example "MCP 서버 2개" or the outside file an include pulls in.
- It is posted when omp is about to start, as the answer to `workspace/trust`, and when an operation discovers that the workspace needs trust again. For the current root, `required && !trusted` supersedes a running bridge: close knowledge dialogs, discard pending requests and show the trust card.
- See "Workspace trust".

### theme/changed

- Apply every `colors` entry with `document.documentElement.style.setProperty(name, value)`.

### session/info

Payload:

| field | meaning |
|---|---|
| `model` | `{ provider, id, name? }` |
| `thinkingLevel` | thinking level |
| `sessionId`, `sessionName` | the session |
| `contextUsage` | `{ tokens, contextWindow, percent, estimated?, breakdown? }` |
| `isStreaming` | a turn is streaming |
| `workingDirectory` | working directory |
| `fastMode` | `{ available, enabled, active }` |
| `mode?` | `{ mode, persistentAvailable, persistentManaged?, persistentThinking?, ultraAvailable, ultraManaged?, ultraWorkers?, ultraWorker?, ultraThinking?, maxUltraWorkers, phase?, startedAt?, deadline?, tokens?, sentMode?, sentTier?, responseTier?, effort?, warning?, confirm, defaultPersistent, maxMinutes, durationMinutes?, tokenLimit }` |

It feeds the composer: the context meter, the model / effort chips and the fast toggle.

**Context usage**

- Native conversations refresh `contextUsage` after every finished assistant message. ACP can also report a live snapshot while streaming. `estimated` marks an estimated total, not a billed token count.
- The bar's filled width is `percent` when `contextWindow` is positive. A zero window means unknown, not unlimited. The source mix can still be displayed.

`contextUsage.breakdown` = `{ systemPrompt, systemTools, hostTools, mcpTools, systemContext, skills, messages, messagesEstimated?, autoCompactBuffer, free, contextWindow, measuredAt }`.
Values are tokens.

- Native figures come from `/context`. ACP shows an estimated split from the start, with the current occupancy taking precedence over the estimated total when available. Selected knowledge is part of `systemContext`, not counted again in the separate next-message basket. Skills and MCP tool definitions have their own shares.
- `systemContext` combines the engine's `System context` and, since omp 18.18.9, `Instruction files` rows.
  Both remain in the existing context-files segment and are excluded from the message estimate.
- `messagesEstimated`: the engine printed no Messages row for this model.
  Then `messages` is the host's estimate: the usage total minus the printed rows. It is shown with ≈.
- `hostTools` and `mcpTools` are the host's estimates of the VS and MCP shares inside `systemTools`.
  They are based on definition sizes, four characters per token.
- The meter paints one segment per source in a fixed order: prompt, tools, MCP, context files, skills, messages.
  It lists them in its popover.
- `breakdown` is absent until a measurement exists.

When the host measures a native conversation:

- The host runs `/context` through the command queue after every terminal `agent_end`.
- It also runs it once for a conversation it has not measured yet: first state, new or switched session.
- It runs only while the engine's command catalog lists `context` with `source: "builtin"`.
  A prompt template or skill of that name never counts: it would start a model turn.
- A measurement never starts while one is still waiting for its output.
- After two refused, late or unreadable measurements in one conversation, the host stops asking for that conversation.

**Fast mode**

- `fastMode` comes from `get_state` (`fastModeEnabled`/`fastModeActive`).
- `available` is true when the model's provider family has a priority tier, or when fast mode is on.
  Families with a priority tier: openai, openai-codex, google, anthropic-messages, openrouter of those classes.

**Reasoning modes**

- `session/mode` is an idle-only selection, not a prompt. Wait for both the correlated success and matching `session/info` before submitting a temporary task. `restoreMode` on the selection and corresponding `chat/send` identifies the prior mode to restore after that task.
- `mode` is the selection (`normal`, `persistent`, `ultra`, or both as `persistent-ultra`); `sentMode` and `sentTier` describe the last outgoing request. A missing tier after dispatch means it was omitted, not `default`. `responseTier` is the raw recognized server echo when present, never a claimed performance improvement.
- `persistentThinking` selects `auto` or a fixed level supported by the current model, only for Persistent. `auto` uses native adaptive Persistent where available, otherwise omp's per-turn selection. On ACP, `auto` prefers the CLI's automatic level, otherwise selects an advertised level from the scope of the user's request when the previous level can be restored. A fixed level uses the model's ordinary reasoning controls with POMP clock tools and limits (`persistentManaged`). Omitting the selector retains the native or ordinary model default. The selection is independent of the last request's `effort`; without a wire observer, `sentMode` and tier evidence are absent.
- Ultra is independent of the ordinary reasoning selector. It stays selected when switching between supported main models in the same conversation, including ACP. `ultraManaged` means ordinary provider reasoning instead of a dedicated Ultra effort. `effort` describes the parent request.
- `ultraWorkers` lists `{worker?, thinking?}` rows in assignment order. Tasks cycle through the rows within a turn. `agent:role-name` selects a role; `model:provider/model-id` pins the actual worker model without changing role permissions. Omitted fields mean automatic assignment or default worker reasoning. `ultraWorker` and `ultraThinking` mirror the first row. Temporary Persistent tasks preserve the full list for restoration.
- `maxUltraWorkers` is the host's limit on both configured rows and concurrent Ultra workers (1–16, default 4). It is not a user-supplied `session/mode` field. The host reads every ACP model's levels on a background CLI session. Until then, or if the CLI refuses that model, `thinkingLevels` is absent for it: its options are unknown, so keep saved overrides when editing other rows.
- In Ultra, `tokens` is the turn's total including its delegated workers. When the engine reports no count, the host uses the sum of the current turn's subagent job tokens instead. The two are never added together; do not add `ultra/worker*` or job tokens to a reported `tokens`.
- `startedAt` and `deadline` are UTC epoch milliseconds. `expired` and `limited` do not schedule another turn.

**Session change**

- A new `sessionId` while the transcript has items means the earlier conversation is gone from omp.
  The UI says so once.

### chat/turnStarted

Payload fields:

| field | meaning |
|---|---|
| `promptId` | the prompt the host started |
| `clientMessageId` | the user message the host took |
| `text`, `attachments: [{ path }]` | the user's input as typed, without editor context |
| `editorContext` | `{ path, startLine?, endLine?, caretLine? }`: the active file actually prepended to the prompt |
| `team`, `agent`, `agentInstance` | the destination the message actually went to |
| `main` | `true` when the conversation answered itself (no one-message target) |

**Turn lifecycle**

- The host took the user message `clientMessageId` as prompt `promptId`.
- It is posted before omp sees the prompt.
- Exactly one `chat/turnEnd` with the same `promptId` follows. It may come at once for validation or engine errors.
- A busy submission is acknowledged by `chat/queued` instead and has no turn yet.

**Text and attachments**

- A page that shows no bubble for `clientMessageId` creates the user bubble from them.
  This happens for a replay, or a prompt started elsewhere.
- Otherwise they are ignored.

**Editor context**

- It updates both optimistic and replayed bubbles with a muted reference chip.
- Its `path` is workspace-relative with forward slashes inside the workspace, otherwise the full path.
  The full path is also the tooltip.
- Lines are 1-based.
- `startLine`/`endLine` are an inclusive non-empty selection range. An end at column 1 excludes that line.
- Otherwise `caretLine` labels the nearby editor lines.
- It is omitted for context-off sends, slash commands, or no active document.
- Restored history recovers it only from POMP's leading `<vs_context>` block, after any host routing brief (and the tab marker an earlier POMP wrote).

**Destination**

- The destination is the explicit target, or the conversation partner the host applied.
- A replayed bubble thus keeps its "→ target" badge.
- With `main: true` there is no badge, and a retry goes to the conversation itself again.

**Restored history of another session**

- It shows the extension's routing brief, such as `<!-- pomp-team:… -->`, at the start of the user text.
- Session titles, previews and archive pages leave it out.

### Completed-turn benchmarks

- Each reply footer displays its own `chat/assistantEnd` measurements once. The optional `chat/turnEnd.benchmark` supplies the whole-turn elapsed tooltip on that prompt’s last reply. When the host supplied no per-call measurements for that reply, the footer uses the turn's measurements as a unit instead. A turn without a reply does not create a footer.
- `durationMs` is the host's monotonic elapsed time from prompt admission to termination, including tools and waits. Queue time before admission is excluded.
- `outputTokens` sums reported assistant `usage.output` across the turn's model calls, including reasoning and tool arguments. Missing, zero-initialized, invalid or incomplete usage suppresses the aggregate rather than reporting a partial count.
- `generationDurationMs` sums provider request durations, or host assistant-start-to-end intervals when the provider omits duration. Tool execution is excluded. The UI computes `outputTokens * 1000 / generationDurationMs` only with known usage and positive duration; otherwise it shows `—` for speed.
- Measurements are never estimated from response length.
- Retained transcript replay preserves the original measurements. Engine-history reconstruction without recorded timing omits the benchmark rather than timing the replay.
- The footer is display metadata, excluded from answer-copy and conversation search. The host collects it regardless of the viewer preference.

### chat/assistantNarration

- The thinking block that just ended was narration: prose the model addressed to the user that the provider sent as thinking.
- The engine marks it with omp 18.12+ `narration: true`, for example Claude Opus 5.5 between tool calls.
- The page moves `text`, the end of that message's thinking, to its answer text.
- A thinking that does not end with `text` is left as it is. This happens when it was capped.
- A message delivered whole, a restored conversation and the conversation preview show narration as answer text directly.

### permission/request, permission/dismiss and permission/modeResult

- `permission/request`: an approval card inside the transcript. See "Request cards (design: 권한 카드)".
- `canRemember` absent means `true`.
- `permission/dismiss`: the card closes without an answer because it timed out or omp cancelled it.
  It leaves its record in the transcript.
- `permission/modeResult`: `mode` is the mode in effect after the answer.
- A new `host/hello` carries the changed mode.

### session/fastResult

- Exactly one answer per `session/fast`.
- `session/info.fastMode` follows.

### composer/prefill

It comes from the code editor or Solution Explorer's POMP menu: ask, explain, review, fix, write tests, add references and choose a recipient.

| field | meaning |
|---|---|
| `sessionId` | originating chat, not the recipient; optional when opening the first chat before the engine has assigned an ID |
| `text` | text for the input |
| `codeReference` | `{ path, projectPath?, startLine, endLine, text }`: snapshot of the live editor selection (or current line), with inclusive one-based line numbers |
| `codeReferences` | ordered snapshots in the same format, inserted together; may accompany reference `files` |
| `referenceOrder` | mixed picker selection only: each `c` takes the next snapshot, each `f` the next file. Every item must occur exactly once. Files are inline references mirrored in the basket, not duplicate attachments. |
| `inlinePaths` | absolute paths from Solution Explorer inserted as inline path chips at the saved draft selection, not request targets; the page lists them in the basket like any chip |
| `files: [{ path, fullPath, projectPath? }]` | files for the context basket; `projectPath` is only valid with `referenceOrder` |
| `requestFiles: [{ path, fullPath, kind?, projectPath?, range? }]` | ordered work targets: display path, absolute path, kind, optional owning project and exact range (see `chat/send`) |
| `includeEditorContext` | turn the editor context on |
| `editorSnapshot` | optional bounded `<vs_context>` block captured from an untitled editor or a caret without an addressable target; requires `includeEditorContext`, excludes `requestFiles` and slash commands |
| `readOnly` | `true` for explain, review or impact analysis without file changes or commands. Appending a new instruction (Ask → `Shift+Enter`, fix or write tests) clears the previous restriction unless `readOnly: true` is explicit. Without new text, omission preserves the draft's policy. |
| `send` | send once, right away |
| `target` | `{ kind: "agent"\|"team", id }`, sent by "to agent or team" |
| `pickTarget` | open the send-target picker |

- With `target`, the page selects it as the one-message send target for the originating chat and focuses the input. This does not activate another conversation.
  The chip then shows that target's picture and name.
- For large rosters, "Find Agent or Team" sends `pickTarget`.
  The send-target picker opens in the same conversation.
- The page shows the chat and adds `files` to the context basket.
- It turns the editor context on when asked.
- For a draft prefill, the page appends `text` and any accompanying references (normalized internally as `insertions`) in one edit at the end of the draft. It never replaces the active selection, including in a rich draft.
- Standalone `codeReference` or `codeReferences` insert at the current conversation's saved selection, without changing the clipboard, selecting another recipient or sending. A reference accepts a path of up to 4096 UTF-16 code units and up to 100,000 UTF-16 code units of source text.
- The editor's copy command instead places the exact selection in `CF_UNICODETEXT` and the same reference (base64 UTF-8 JSON, `data-pomp-code-ref`) in `CF_HTML`. The composer treats it as a reference only when the metadata matches the visible plain text, allowing for newline normalization. Ordinary paste is unchanged.
- The draft shows a compact filename and range. On send, each surviving reference becomes `<pomp_code_reference>{…}</pomp_code_reference>` at its original position; the JSON carries the path, lines and captured text, and escapes `<`. No file is reopened. Editing through a label converts it to ordinary text.
- `send` sends the editor's text once, right away, if the chat can take a message. It does not commit or replace an IME composition in the chat draft. If the request cannot be sent, its text is staged after composition ends; it is not automatically retried.
- A page that was not ready gets it once, at the end of its `ui/ready` snapshot, if within a minute.
- Text is bounded to 4000 characters. Reference paths are at most 1024 characters, target paths 4096; there is no file-count truncation. Oversized prefill payloads are refused.
- A nonempty `requestFiles` disables editor selection context. **Ask in chat** sends only the question, captured scope and references explicitly added in that dialog. The existing draft, its targets, attachments and recipient stay separate. If unavailable, the question is staged instead. A request combining explicit targets with editor context or a recipient choice is draft-only.
- **Move to chat input** and Solution Explorer presets replace the draft's targets and append their `text` without sending. `pickTarget` opens the recipient picker with the scope applied.
- Scope is conversation-local. Ordinary reference additions do not clear it; an explicit editor-context request does.
- Prefilled sends follow the same `workTargets` and `editorSnapshot` checks as [`chat/send`](#chatsend).

### work/open

- It opens the requested Work view, such as `plan`.
- It is an event, not state.
- It is sent once when the user started something outside the page.
- It is ignored while a permission/dialog is up, and for unknown views.
- The page also accepts the Tools ids: `extensions`, `instructions`, `index`, and the older `skills`, `mcp`, `rules`.
- `hooks` opens Work › 자동화.

### Engine version

`engine/info` says which omp runs.

- It is state, also in the `ui/ready` snapshot.
- It is sent at every engine start.

| `source` | meaning |
|---|---|
| `settings` | the omp path of Tools > Options > Pomp |
| `installed` | the official omp installed on this PC (PATH or usual install folders, auto-installed when missing) |

- `version` arrives in a second `engine/info` after one `omp --version` run.
- The page shows no engine text in the ⋯ menu and no banner above the chat.
- See docs/architecture.md §4 "엔진 버전".

### session/newResult

- Exactly one answer per `session/new`.
- The page clears its transcript only on `completed`. Otherwise it shows `message`.
- A fresh `session/new` is confirmed only after the engine settles and reports a different session id; a reused known session-file path is also rejected. An unconfirmed result preserves the old transcript.
- The page latches new/switch requests synchronously, including the interval before React renders. Unrelated engine errors cannot release a pending request; its correlated result or disconnection does.
- `cancelled`: an omp extension vetoed it.
- A non-null `requestId` that is not the page's pending `session/new` is ignored: late, duplicate or abandoned.
- An absent/null id keeps the legacy meaning: a new session started outside the page, for example by a VS command.
- On selection of an already-live conversation, `replaySessionId` identifies the destination whose authoritative `chat/replayBegin`/`chat/replayEnd` follows, even for an empty log. It is not permission to send to that conversation.

### workspace/files

- Answer to `workspace/findFiles` / `workspace/pickFiles` with the same `requestId`.
- `path` is workspace-relative with forward slashes when inside the workspace, else the full path.
- The page ignores a late answer to a superseded request.

### chat/replayBegin and chat/replayEnd

- `chat/replayBegin` is sent after `ui/ready`.
- The page drops the transcript: messages, tool cards, turn state. It rebuilds it from the following `chat/*` messages.
- `truncated`: the oldest part of the session is no longer available, not even through `chat/loadOlder`. Show one notice.
- `chat/replayEnd` ends the replayed transcript. Live messages follow.
- A turn that was still open in the replay stays open. Its `chat/turnEnd` comes live.

### agents/state and agents/reply

- `agents/state` is included in the `ui/ready` snapshot and published on change and on workspace change.
- It has no count limit. A list too large for one message keeps its front and counts the rest in `rolesHidden` / `teamsHidden`.
- `agents/reply` is the answer to `agents/command`.
- `transcript`: `{ agent, messages: [{ role: "user"|"assistant"|"toolResult"|"tool", text }], truncated }`.
  - System/developer messages and engine reminder blocks are removed.
  - An assistant turn that only submitted a result carries that result as `text`.
- `preview` is for team template import.

### computer/state

- Computer use of this conversation; see docs/architecture.md §8.5.
- It is state, also in the `ui/ready` snapshot.
- `desktop`: on now.
- `available`: the toggle can switch it on. The policy is not off and the native guard or ACP desktop adapter is ready.
- `acpScope`: opaque identifier of this ACP connection, absent or null for a native model. Discard open confirmations when it changes.
- `message`: why it is unavailable, or why it was switched off, for example by another conversation or an engine restart.

### error

A host-level error not tied to a turn. It is sent when:

- the VS host drops an inbound message that is too large: `message_too_large`.
  A page waiting for `chat/turnStarted` treats it as a failed send.
- outbound delivery failed: `ui_delivery_failed`. Approvals were denied and the transcript may be incomplete. See "Transport".

### `chat/turnEnd` error codes

| code | when | retryable |
|---|---|---|
| `timeout` | omp did not acknowledge the prompt within 30 s. It may still run, so the UI must not resend blindly. | no |
| `message_too_large` | The prompt frame would exceed omp's 1 MiB frame limit, editor context included. | no |
| `send_failed` | Writing the prompt to omp failed: pipe closed, omp not running. | yes |
| omp's `code` or `prompt_rejected` | omp answered the `prompt` command with `success: false`. | no |
| `connection_lost` | The agent process ended while the turn was open. The message says why, incl. stderr. | yes |
| `provider_error` / `http_<status>` | omp's `prompt_result` reported a provider error. `retryable` comes from omp. | per omp |
| `engine_aborted` | Only with `status: "aborted"`: omp's `prompt_result` reported an abort although POMP sent no stop for the turn. The page says the engine stopped the reply, not the user. | no |

- A turn stopped with *Stop* ends as `aborted` without `error`.
- Normally that comes from omp's own `prompt_result`.
- Otherwise the host ends it once omp has been idle for the settle delay of 5 s.
- omp marks the reply it stopped for POMP "Interrupted by user"; a bare "Request was aborted" is an abort inside the engine. The page labels the two differently.

## UI → Host

| type | payload | meaning |
|---|---|---|
| `ui/ready` | `{}` | The page is ready. |
| `ui/log` | `{ level: "debug"\|"info"\|"warning"\|"error", message }` | Page-side diagnostics into the host log. |
| `ui/editorFollow` | `{ requestId, action: "set", live?, bookmarks? }` | Persist the specified editor-follow toggles. |
| `chat/send` | see [`chat/send`](#chatsend) | Send a message or queue it while busy. |
| `chat/steer` | same as `chat/send` | Send to the running agent now; an ordinary send when nothing runs. See "Steering". |
| `chat/loadOlder` | `{ requestId, sessionId, before }` | Load the page before the cursor `before`: the last `cursor` or `nextCursor` the host sent, returned unchanged. The host serves the pages that no longer fit the replay log first (up to about 512 KB each), then the restored items (about 80 a page, starting at a turn, trimmed to stay under 512 KB). |
| `btw/ask` | `{ requestId, sessionId?, question, recordId? }` | Ask a side question about this conversation; refused when `sessionId` is no longer it. See "Side questions (/btw)". |
| `btw/cancel` | `{ sessionId?, recordId? }` | Cancel the running side question; ignored for another conversation. |
| `workspace/countDraftTokens` | `{ requestId, root, sessionId, modelId, provider, text, attachments?: [{ path }], requestFiles?: RequestFile[], readOnly?: boolean }` | Count the draft, reference/target metadata and knowledge with the local tokenizer. |
| `workspace/countBasketTokens` | `{ requestId, root, sessionId?, includeEditorContext, editorSnapshot?, readOnly?: boolean, attachments?: [{ path }], requestFiles?: RequestFile[] }` | Estimate what the next message adds beyond its text. |
| `workspace/findFiles` | `{ requestId, query, limit? }` | Files for the `@` mention list. |
| `workspace/pickFiles` | `{ requestId }` | Show a multi-select file dialog. |
| `chat/stop` | `{}` | Abort the running turn (design: cancel). |
| `permission/mode` | `{ requestId, mode: "alwaysAsk"\|"write"\|"yolo" }` | The composer's permission-mode chip. |
| `permission/respond` | `{ requestId, decision: "allow"\|"allowForSession"\|"alwaysAllow"\|"deny", note? }` | Answer one approval request. |
| `dialog/respond` | `{ requestId, value?, confirmed?, cancelled?, data? }` | Answer one dialog. |
| `session/fast` | `{ requestId, enabled }` | Toggle omp fast mode. |
| `session/mode` | `{ requestId, sessionId, mode, restoreMode?, persistentThinking?, ultraWorkers?, ultraWorker?, ultraThinking?, maxMinutes? }` | Select normal, persistent, ultra or `persistent-ultra` for this conversation; it is the whole selection, so send what stays too. Only a mode with Ultra accepts workers or worker levels. Only a mode with Persistent accepts `persistentThinking` and whole minutes up to `maxMinutes`. The session echoes the selection and chosen limit (`durationMinutes`). |
| `ui/composerIme` | `{ action: "sample" \| "hangul" \| "latin" \| "resume" }` | Local WebView host only. Preserve Korean IME mode across external focus loss on the same composer. Never includes preedit or draft text. |
| `session/new` | `{ requestId }` | Start a fresh omp session. |
| `bridge/restart` | `{}` | Restart the omp process after `failed`. |
| `workspace/trust` | `{ requestId, action: "refresh"\|"trust"\|"open", root?, fingerprint?, path? }` | Workspace trust actions. |
| `log/open` | `{}` | Show the pomp log in VS. |
| `settings/open` | `{}` | Open Tools > Options > Pomp. |
| `setup/command` | `{ requestId, action, provider?, key?, modelId?, level?, promptId?, value? }` | Engine setup; see "Engine setup". |
| `session/history` | `{ requestId, action }` plus action fields | Session list, switch, preview, rename, compact; see "Sessions". |
| `agents/command` | see [`agents/command`](#agentscommand) | Agent role and team management; see "Agents and teams". |
| `computer/set` | `{ requestId, desktop, acpScope? }` | Switch computer use of this conversation on or off. Echo the active ACP scope for ACP requests. |
| `workspace/agentPlan` | `{ requestId, root, sessionId, base: [{ name, tasks: [{ content, status }] }], phases }` | Replace the selected conversation's agent work plan. |
| `workspace/agentPlanPage` | `{ requestId, root, sessionId, page, size, query? }` | Read one page of that conversation's whole plan. |
| `workspace/agentPlanEdit` | see [`workspace/agentPlanEdit`](#workspaceagentplanedit) | One change to the whole plan. |
| `workspace/agentPlanAction` | `{ requestId, root, sessionId, action: "continue"\|"run"\|"stop", task?, marked? }` | Continue, run a task, or stop the selected plan's engine without selecting its chat. |

### Message details

#### `ui/log`

- The message is limited to 64 KiB.

#### `ui/editorFollow`

- VS host only.
- Answered by `host/editorFollow`.
- Never forwarded to omp.

#### `chat/send`

Payload:

```
{ clientMessageId, text, includeEditorContext, editorSnapshot?, readOnly?, attachments?: [{ path }], requestFiles?: [{ path, kind?, projectPath?, range? }],
  team?: string, agent?: string, agentInstance?: string, main?: true }
```

**Turn start and queueing**

- A main, role, or team message sent while idle starts a turn; while busy it enters the host command queue and receives `chat/queued`, not `chat/turnStarted`.
- `agentInstance` goes directly to the running child even while the main turn is busy. Acceptance is `chat/subagentAccepted`; rejection is a paired failed turn. It does not start a main model turn.

**Attachments**

- `attachments` are full paths, taken from `workspace/files`.
- The host lists them in the prompt for omp to read.

**Request targets**

- Each `requestFiles` path is absolute. A missing `kind` means the whole physical file, even if it is a project or solution descriptor. `solution` and `project` use the saved descriptor to identify logical membership, not the containing directory. `folder` targets a physical directory. The host validates the paths and refuses oversized prompts rather than truncating targets.
- `symbol` and `range` require `range: { startLine, startColumn, endLine, endColumn, label, fingerprint? }`; other kinds cannot have a range. Lines and UTF-16 columns are zero-based and the end is exclusive. `projectPath` is an absolute project descriptor and distinguishes linked files. `label` is a single-line display name, not source text.
- The host checks the exact interval in the workspace buffer (or disk when closed). `fingerprint` is the lowercase SHA-256 of its UTF-8 bytes, preserving line endings. A changed, missing or invalid interval must be reselected.
- If `host/hello.workTargets !== true`, the page refuses sends with `requestFiles` carrying `range` or `projectPath`, `readOnly: true` or an `editorSnapshot`. It never drops these constraints to send to an older host.
- At capture, `composer/prefill`, `workspace/countBasketTokens` and send, `RequireEditorRead` checks workspace trust and project permissions for `editorSnapshot`. For a named document it also validates the absolute path with `PathGuard`; an untitled buffer requires editor-context permission.
- A frozen `<vs_context>` uses `active_path` for a literal path. Legacy `active_file` display headers may include language and dirty-state metadata. `hasEditorContext` distinguishes a frozen context from no context even when there is no link to display.
- A read-only request cannot use a running child, execute an engine slash command or override a running turn through steering. A team round receives a new assignment. If `chat/relayResult.rejectedClientMessageId` is present, that send was refused before submission. A failed response without confirmed rejection is not permission to retry automatically.
- A `solution` path ending in a separator represents VS Open Folder membership, not a recursive `folder` target. Keep that separator on the wire.
- A declaration can carry `range.symbolId` (opaque 64-character lowercase hex), `symbolKind`, and the optional navigation triple `nameLine`, `nameColumn`, `nameLength` (zero-based UTF-16, inside the interval). The host rebinds an identified symbol only if the owner, declaration and source fingerprint still match. Use the confirmed range in subsequent history and retries.
- Queued sends retain the original editor context, not a later active document. Inline path chips are independent of `requestFiles`; their basket rows are not sent as attachments. Admission errors use `queue_rejected` with the client message ID; `draft_rejected` in a turn end means no prompt was submitted. Restore the rejected input without overwriting another draft. Do not automatically resend on an unconfirmed transport outcome.
- For oversized live lines, `read_buffer` accepts a single one-based `startLine` and zero-based UTF-16 `startColumn`; continue at `nextColumn`. Partial rows are not edit anchors.
- Scope replaces active-selection context. The model is asked to read whole-file targets, and to inspect relevant members of broader targets as needed. `read_buffer` is preferred when available; disk-only recipients must disclose that unsaved changes are excluded.
- This is task intent, not a sandbox or permission grant. Reference attachments are context, not extra targets.
- Targets survive queue edit/reorder/dispatch, steering, direct delivery, cross-tab relay, history restoration and retry. Transcript metadata, relay records and run history preserve the same ordered `requestFiles` shape.
- Engine slash-command sends with request targets are rejected; correlated rejection restores the draft and scope.

**Targets**

- `team` is an optional team id. When set, the message is dispatched to that team through `/pomp-team`.
- `agent` is a role name. A message with a team or agent target other than the sending tab's own partner is not run by the sending conversation: the host delivers it to that partner's own tab (opened in the background if needed) as an ordinary message, and the sender gets `chat/relaySent`, `chat/relayStatus` and `chat/relayResult` (below). A first token that is a known slash command is refused with `queue_rejected`.
- `agentInstance` is a running subagent id from this conversation's `workspace/backgroundState` jobs.
- `agentInstance` sends the message through omp `steer_subagent`, not a main-model relay; the child may reject it, particularly with native Codex in-flight restrictions.
- Selecting an agent uses its role ID, including `agent: "pomp"`. Selecting **None** clears the recipient and continues the current chat. At most one of `team`/`agent`/`agentInstance` may be set.
- An unknown child target ends the failed turn with `subagent_rejected`; other invalid targets end with `send_failed` (docs/architecture.md §8.3).
- `main: true` makes the conversation answer itself, without a team conversation's team routing.
- Uses of `main: true`: page actions such as work plan continue and code-review discuss; retries of such answers.
- An editor menu auto-send uses the originating conversation's `sessionId`, without forcing `main`. The page waits for matching session and tab state across a `+` or tab transition; a stale command cannot send into a different conversation.
- `main` combined with another target ends the turn with `send_failed`.
- Without a target, the current conversation's partner applies ("Conversation tabs" below): an agent conversation gets the message as typed, a team conversation through `/pomp-team`.

#### `workspace/countDraftTokens`

- The open context basket requests one total automatically on selection or attachment changes. It passes an empty draft so the displayed total covers only the selected context; old replies are ignored.
- The host counts one text: the work targets, attachment list, draft, read-only instruction (when `readOnly: true`) and the conversation's knowledge block
  (ticked defaults and picks, as the extension's `<pomp_knowledge>` block renders it).
- The host asks a hidden POMP extension command, which counts with the engine's local tokenizer for the current model; no provider request is made.
- Over 128,000 characters, or while a reply runs, the host answers with a characters-based estimate.
- Answered by `workspace/tokenCount`:

```
{ requestId, tokens, estimated,
  method: "catalog-native"|"fallback-native"|"byte-upperbound"|"byte-estimate"|"empty",
  encoding?, error? }
```

- `estimated: true` means there is no exact tokenizer for the model, or the tokenizer is unavailable.
- The basket and knowledge header use the same localized estimate format (`About N tokens` / `약 N토큰`); exact basket counts omit the qualifier.

#### `workspace/countBasketTokens`

- It covers the editor context, reference/target metadata and any read-only instruction. File contents are not pre-attached or counted.
- With editor context on, the host uses `editorSnapshot` if supplied rather than reading the current editor.
- The result is a characters-based estimate: ASCII counts four per token, other characters one each.
- It is not the model's tokenizer.
- Answered by `workspace/basketTokens` `{ requestId, ok, tokens, editorContext, attachments, error? }`.
- The meter shows it as a hatched "basket" segment after the filled part.
- The page sends it, debounced, when the attachments or the editor-context switch change.
- The page also sends it after each new breakdown.

#### `workspace/findFiles`

- Matching is a case-insensitive substring of the workspace-relative path.
- File, document and folder matches are sorted by name, case-insensitively, before applying the limit. Equal names are ordered by path. Open files have no special display priority; `@#` code search retains its relevance ranking.
- `limit` is 1..100, default 30.
- Answered by `workspace/files`.

#### `workspace/pickFiles`

- The dialog starts in the workspace root.
- Answered by `workspace/files`.
- `files` is empty when the user closed the dialog.

#### `chat/stop`

- Pending omp approvals are released (denied) first.

#### `permission/mode`

- The host saves the option Tools > Options > Pomp > General > Agent > Approval mode.
- Saving the mode does not restart any engine or cancel any turn. Subsequent approval decisions use the current setting, including during streaming and while another tab is working. A card already presented keeps waiting for its own response.
- Refused when the host cannot write settings.
- Answered by `permission/modeResult`.
- The host's own gate applies the mode at once.
- Antigravity ACP chats and workers use this same setting. Sessions normalize the CLI mode to `default` so POMP's per-call hook governs permissions consistently. A remaining CLI permission request always needs a one-time user decision, including under `yolo`.
- `write` answers ordinary disk writes and edits, and VS file, project, breakpoint and bookmark changes, without asking. An operation without an identifiable safe target does not qualify as a disk edit.
- Under `write`, process runs, tests, debugger, Git and package changes still ask.
- `yolo` also allows execution. Explicit tool prompts, restricted folders and provider safety prompts still require a person. A project denial is never an approval.
- For the conversation that holds screen control, `yolo` sends the host `computer` tool's input without asking, unless reads are confirmed. Explicit policies, browser control and provider safety checks remain manual.
- Under `write` and `alwaysAsk`, forced prompts always ask; remembered rules never answer them.

#### `permission/respond`

- Exactly one answer per request.
- With `canRemember: false` the host treats `allowForSession`/`alwaysAllow` as `allow`.
- `note` reaches the model only for host tools.

#### `dialog/respond`

- `select`/`input`/`editor` answer with `value`.
- `confirm` answers with `confirmed`.
- Closing answers with `cancelled: true`.
- `form` answers with `data`: an object of the submitted values by control name (string, number, boolean or string array).
  The host forwards it to omp unchanged as `extension_ui_response.data`; a `form` answer without a `data` object counts as cancelled.
- The page reports no timeout. When `timeoutMs` runs out, the host sends `dialog/dismiss` and answers omp with `cancelled: true, timedOut: true`.

#### `session/fast`

- Runs omp `set_fast_mode`: the priority service tier of the current model's family, omp's `/fast`.
- Not queued behind chat commands.
- At most 4 in flight.

#### `session/new`

- The page keeps its transcript and disables sending until `session/newResult`.

#### `workspace/trust`

- `refresh` re-scans.
- `trust` records the `fingerprint` the page showed for `root` and starts omp.
- `trust` is refused when the scan is incomplete, the files have changed since review, or the workspace has changed.
- `open` opens one listed `path` in the VS editor.
- Not queued behind chat commands.
- Answered by `workspace/trustState`.

#### `agents/command`

Payload:

```
{ requestId,
  action: "refresh"|"saveRole"|"deleteRole"|"saveTeam"|"deleteTeam"|"transcript"
        |"previewTeamImport"|"importTeam"|"openRole"|"builtinRole",
  scope?, role?, team?, name?, expectedHash?, subagentId?, sessionId?, text?, previewHash? }
```

- Answered by `agents/reply`.
- See "Agents and teams".

#### `computer/set`

- For a native chat the host writes `computer-state.json` and runs `/pomp-computer-sync`, which makes the host `computer` tool callable or not, with no model request. ACP grants control only to the current top-level conversation on the matching connection, without enabling the underlying native engine. Delegated, unscoped and stale calls are refused. Disabling the switch cancels pending actions; switching between ACP and native models, branching or reconnecting never transfers a grant.
- It runs in order with the chat commands.
- Both directions are carried out at once, also during a reply: the running turn's tool list changes right away.
- Answered by `computer/reply`. The reply goes to the conversation the request was sent in: once the page shows another conversation it
  no longer arrives, so the page drops its pending request on a conversation change, and after 15 s without a reply (unless
  `computer/state.pending` says the host still holds the request) it gives the button back and reports "no response" to the status bar.
- The page handles a typed `/computer` itself: it acts like a click on the composer's screen & input control button (`computer-toggle`, after Live).
  With the option off the button is hidden and the page says in the chat that it is unavailable. A typed `/computer` that cannot switch
  (another conversation holds it or the host refuses) is told in the chat as well; a click on the button reports to the status bar.
- Variants such as `/computer:<suffix>` or ones with unusual whitespace that reach the host are intercepted and refused (`send_failed`).
- One conversation on the PC holds computer use, or several with the option "Screen control in several conversations at once"
  (`ownerElsewhere` is then absent and further holders are listed in the record's `others`). The host keeps the record in `%LOCALAPPDATA%\Pomp\state\computer-owner.json`
  (`{ instance, pid, processStart, sessionId, label, workspace, updatedAt }`), read and written under the named mutex `Local\Pomp.ComputerOwner`.
  - Switching on takes the record first. When another live conversation holds it (another tab of this POMP or another POMP), the reply is
    `{ ok: false, error: "In use by another conversation: <name>" }` and nothing changes.
  - A record whose process has ended (or whose process id now names another process) is stale and counts as free.
  - The record belongs to the tab that switched it on (an agent or team tab). Leaving that tab switches the engine
    off but keeps the record; coming back switches it on again without a request. When the tab comes back with a new conversation
    (an empty conversation is never saved, so the tab starts a new one), the record moves to it in one write and it is switched on there.
  - The record is released when the holder switches it off, when another conversation replaces the holder's inside its own tab (a new
    conversation, the conversation list, deleting it), when the holder's agent or team tab is closed, when omp stops or restarts, and when POMP closes.
  - The host watches the file and re-reads it every 3 seconds; any change re-sends `computer/state` with the new `ownerElsewhere`.

#### `workspace/agentPlan`

- The user's edit of the agent work plan (`session/info.todoPhases`).
- Sent to omp as `set_todos` without a model request.
- Answered by `workspace/agentPlanResult` `{ requestId, ok, error? }`.
- See "Agent work plan editing".

#### `workspace/agentPlanPage`

- Returns one page of the WHOLE plan, with any number of tasks.
- Answered by `workspace/agentPlanPageResult`:

```
{ requestId, ok, error?, revision, editable, editableWhileWorking, page, size, total, completedCount,
  phases: [{ index, name, taskCount }],
  rows: [{ phase, task, content, status }] }
```

- `phase`/`task` index the whole plan.
- `query` filters task content and phase name.
- `total` counts the matches; `completedCount` counts the `completed` tasks of the whole plan.
- `page` is clamped.

#### `workspace/agentPlanEdit`

Payload:

```
{ requestId, root, sessionId, revision,
  op: "addTask"|"updateTask"|"deleteTask"|"addPhase"|"clearCompleted"|"moveTask"|"startTask",
  phase?, task?, toPhase?, toTask?, name?, content?, status? }
```

- Refused unless `revision` is the plan omp holds now.
- Answered by `workspace/agentPlanResult`.
- See "Agent work plan editing".

#### `workspace/agentPlanAction`

- `root` and `sessionId` select a live conversation engine; no fallback to the foreground chat.
- `continue` sends the existing continuation instruction to that engine. `run` sends `task` with the run instruction; `marked: true` means an idle `startTask` edit has already succeeded.
- Model requests use that engine's normal queue and omit the foreground editor context. `stop` pauses that engine's queue and aborts only its work.
- Answered by `workspace/agentPlanResult` `{ requestId, ok, error? }`. Acceptance can mean queued, not completed.
- Plan commands never change the selected chat. Replies go directly to the requesting page even while the selected engine's chat UI is detached. Replies from a previous workspace/page are discarded.
- The plan selector sits in the card header above its action buttons, without a visible label but with an accessible name. It stays usable while actions are pending. Busy Continue queues normally. Stop supersedes a pending action and retires pending start-task callbacks; late replies cannot restart work.

### Agent work plan editing

**Guards**

- The conversation host routes all plan requests by required `root` and `sessionId`. Edits and run/continue actions use the owning engine's serial command queue; stop uses its normal immediate queue-pause path.
- So no prompt starts between its checks and the edit.
- Refused while any of these is active: a turn, an engine run, background work, a host tool, an approval/question, an unpaused queue item.
- Refused while the conversation is recovering or switching.
- Refused when the workspace differs, the requested engine is unavailable, or its current `sessionId` has changed. The foreground conversation does not need to match.

**`base`**

- `base` must equal the plan omp holds now, exactly.
- The host re-reads it with `get_state` just before the edit.
- Otherwise the edit is refused and nothing changes.
- These plans are not editable through `workspace/agentPlan`:
  - a plan beyond the display limits: 20 phases, 200 tasks, names ≤ 200, content ≤ 600 characters;
  - a plan with control characters;
  - a plan with an unknown status.

**`phases`**

- Tasks contain only `content` and `status`. Statuses: `pending`, `in_progress`, `completed`, `abandoned`.
- Name and content must be non-blank and one line.
- Each phase needs at least one task.
- omp (18.4.3 through 18.12.1) does not validate `set_todos`, so the host does.

**Paged editing in the Work tab**

- The Work tab selects a plan independently of the foreground chat and shows its whole plan page by page.
- `conversation/tabsState.plans` carries identity, readiness, activity, `planTaskCount`, `planOpenCount` and `planRevision` for all live conversation engines in the current workspace, including empty plans. Closed/replaced engines are removed. Background updates refresh these summaries without selecting their chat.
- `session/info` still carries these plan counts, revision and `todoPhases` for the foreground conversation.
- `planRevision` is a hash of the whole plan.
- `todoPhases` holds the first 20 phases / 200 tasks.
- The page asks `workspace/agentPlanPage` again whenever the revision changes.
- Each row is edited or deleted with `workspace/agentPlanEdit`, under the same guards as above, except while the agent works:
  - `editable` says the guards above pass; `editableWhileWorking` says only the conversation and the connection are right.
  - While a turn, a tool, an approval/question or background work is active, or queued messages are about to run, an edit is taken only when it leaves the task in progress alone: changing, deleting or moving a task that is not in progress, adding a task (or its initial internal phase), clearing completed tasks. No edit may set `in_progress` (so `startTask` is refused).
  - The reason: the model names its tasks by their text in its todo calls; the task it works on must stay as it knows it.
  - The host reads the plan once more just before `set_todos` and refuses the edit when the model changed it meanwhile.
  - The page asks for the page again when the work starts or ends, so both flags are current.
- After every saved edit the host sends `/pomp-plan-note` (extension `plan-edits.ts`) with the change in words. The model gets it once: with its next tool result while it works, else before its next run. It says the plan as it is now is the user's, so the model does not write back the plan it remembers.
- The UI shows one task list with content/status editing, not a phase-management tab. New tasks append to the final existing group; an empty plan uses `addPhase` to create its first localized Tasks group. Engine phase indexes remain internal to task editing and reordering.
- There is no limit on the number of phases or tasks.
- Text limits still apply: names ≤ 200, content ≤ 600 characters.
- Only a plan whose `set_todos` frame would exceed about 1 MiB is refused.
- Deleting the last task of a phase removes the phase.
- `clearCompleted` (no `phase`/`task`) removes every `completed` task of the whole plan, and each phase it leaves empty; it is refused when there is none. The page result's `completedCount` counts them over the whole plan (not only the query's matches), so the UI disables the button at 0.
- `moveTask` takes the task at `phase`/`task` out and inserts it at index `toTask` of phase `toPhase` (`toTask` counts the destination's tasks once the task has left; `toTask` equal to that count appends). The same place is refused as "Nothing to change". A phase the move leaves empty is removed. The note tells the model the new place and that the plan's order is the order to work in.
- Order matters to omp, not to POMP: omp's `todo` tool starts the earliest `pending` task in plan order whenever a mutation leaves no task `in_progress` and keeps only the earliest of several `in_progress` tasks (`set_todos` itself stores the plan as given). Moving a pending task ahead therefore changes what the agent does next.
- `startTask` makes the task at `phase`/`task` the task in progress, like the todo tool's `start`: every other `in_progress` task goes back to `pending`. A `completed` task is refused. It is idle-only. While idle, the Work tab's per-row run button sends it and, once it is saved, sends `workspace/agentPlanAction` with `action: "run"`, the task text and `marked: true` to the same owner.
- While the selected agent works, the run button sends no plan edit: the plan must not change under the running turn. It sends `workspace/agentPlanAction` with `action: "run"` and `marked: false`. The host queues it on that engine like any busy chat message, asking the agent to switch to the task after the current step and mark it `in_progress` with its todo tool. That conversation's queue still supports Send now (`chat/queue` `steer`). The button is disabled on `completed` tasks and, while that agent works, on the task in progress.
- An empty plan takes edits without a revision.

**Persistence**

- omp keeps the edit in memory only.
- The model's next todo update builds on it and records it in the conversation.
- An engine restart, session switch or context compaction re-reads the last plan recorded in the conversation.
- When unfinished items remain, omp may ask the model to continue at the end of the next run.
- The page shows these limits in the editor.

## Conversation tabs, command queue and agent run history

- All three state messages below are included in every `ui/ready` snapshot.
- They are republished on change.
- Commands are ordered with chat sends on the host's serial command queue.

### Conversation tabs

Each open chat tab owns a separate omp process and conversation: the Default chat tab and one per open agent or team.

| type | direction | payload |
|---|---|---|
| `conversation/tab` | UI → host | `{ requestId, action: "open"\|"activate"\|"close", partner?: { kind: "agent"\|"team", id }, sessionId? }` |
| `conversation/tabReply` | host → UI | `{ requestId, ok, error? }`: only for `close` of a tab that is not the current conversation. |
| `conversation/tabsState` | host → UI | `{ root, sessionId?, partner: { kind, id? }, title?, message?, pendingAction?, pendingRequestId?, pendingPartner?, pendingSessionId?, tabs: [{ sessionId, partner, title?, isRunning?, waiting?, remote? }], plans: [{ sessionId, title, partner, ready, isStreaming, hasPendingAsyncWork, planTaskCount, planOpenCount, planRevision? }] }` |

**Actions**

- `acp:` session IDs are opaque. In those tabs `session/history` lists and switches CLI conversations in this workspace, not omp files. Approval requests are answered once. Existing chat, queue, steering, stop and transcript messages apply.
- `open` with `partner` selects an open conversation with that partner, or opens its latest history or a new conversation. `activate` by session ID selects one specific conversation even when multiple tabs share its partner.
- `close` with `sessionId` keeps the conversation in history. Closing the current tab activates a neighbor. The last open tab cannot be closed.
- `session/new` retains the current partner. If the owner is working or awaiting an answer, the new conversation runs on a separate engine and tab instead of replacing or queuing behind the owner.
- A history `switch` reattaches to an existing live owner instead of opening a second writer for its journal. Opening archived history must not replace a busy engine.
- A tab whose conversation the engine never wrote (no message was sent) starts a new conversation for its partner instead of switching.
- `open`, `activate` and `close` of the current tab answer with exactly one `session/newResult { requestId, status, message?, replaySessionId? }`;
  switching replays that tab's transcript. Other tabs keep responding and awaiting approvals independently.
  A close of a running tab explicitly stops its engine after confirmation. Opening an inactive tab may take time to start or restore its engine,
  but never waits for the current tab's turn. A second tab switch while one is starting is refused by the page.

**State**

- `sessionId`/`partner`/`title`: the current conversation and its agent or team.
- `tabs`: all open conversations in order, identified by `sessionId`. Multiple tabs can use one agent.
- `message`: a team conversation's note that its previous members are gone.
- `tabs[].isRunning` reports each open tab's own active work. Pending operation fields refer to a change of session on an engine, not a lock on other conversations.
- Drafts and attachments stay with their conversation tab. Early tab metadata cannot move a draft before the matching session snapshot; changing workspaces clears the previous workspace's drafts and pending work.
- A workspace replacement binds to the UI page attached when startup commits, including a page opened or reloaded during engine startup.

**Routing**

- With no explicit `team`, `agent`, `agentInstance` or `main`, `chat/send` uses the current conversation's partner.
- `chat/send`, `chat/steer` and `chat/stop` from the WebUI include the displayed `sessionId`. A late command for a different selected conversation cannot send text to or stop that conversation.
- An agent conversation sends the message as typed: the engine extension (`extensions/partner.ts`) gives that conversation the role's instructions, model, thinking level and tools. No subagent. A relayed message from another tab is handled the same way.
- A team conversation sends every message with `/pomp-team`, as before, inside its own conversation.
- A one-message target that differs from the conversation's partner is relayed to that partner's tab. Selecting the current agent stays in the current conversation.
- `chat/teamMessage { id, teamId, from, to, text, fromRole?, toRole? }` is a member-to-member utterance in the owning team transcript. The endpoints are member ids: the host's worker ids (`pomp-<32 hex>`), or omp's agent instance ids in older conversations. Optional role IDs identify their roster roles; the page shows the role title in place of a generated id. Only an observed peer delivery is rendered, not text in which the leader quotes or impersonates a role. Replay deduplicates by message ID, not by matching text.

**Relayed sends**

- `chat/relaySent { relayId, clientMessageId?, text, attachments?, target, status, detail?, sessionId?, approvalId? }` shows the sent message with its recipient. A live delivery can be `sending`, `delivered`, `working`, `waiting`, or `approval`.
- `chat/relayStatus { relayId, status, detail?, sessionId?, approvalId? }` updates it. For `approval`, `detail` is an optional tool name and `approvalId` identifies the current live registration, not an engine request ID. The next request gets a new ID even if it uses the same tool. Questions and paused queues are `waiting`.
- The sender uses `chat/relayApproval { root, sourceSessionId, sessionId, relayId, approvalId, requestId, action }` without activating the destination. `action: "inspect"` retrieves the live permission card; `action: "respond"` adds the original `decision` and optional denial `note`. `chat/relayApprovalReply { sourceSessionId, sessionId, relayId, approvalId, requestId, ok, permission?, error? }` correlates each command. An expired, answered or mismatched registration cannot authorize another action. Sender and recipient answer the same permission.
- `chat/relayResult { relayId, target, status: "done"|"failed"|"stopped", text?, truncated?, error?, sessionId? }` is sent once when the recipient's turn ends: the final answer only, at most 8,000 characters.
- Sent messages and final results are restored from engine custom messages `pomp-relay`. Active delivery status is replayed for live relays. Neither inspected request bodies nor permission replies are saved in the sender's conversation. A result whose sending conversation is not shown waits in memory for this Visual Studio session.
- `conversation/tabsState` carries `tabs[].waiting` for tabs with a pending approval or question.
- `tabs[].remote: { type, label }` marks a tab whose conversation a messenger room is mapped to ([remote-channels.md §6](remote-channels.md#6-라우팅과-대화-매핑)): `type` is the messenger type id (`telegram`, `discord`, `slack`, `mattermost`, `matrix`, `stdio`, `websocket`, `webhook`), `label` the connection's name for the badge. Absent for any other tab.
- Event rules `team.completed` and `agent.completed` fire in the sending conversation when the relay ends.
- User sends and steering are bound to the session and engine connection present at receipt. A command delayed across a conversation change is rejected, never redirected to the replacement conversation.

**Persistence**

- `<workspace>\.pomp\local\chat-tabs.json`, written atomically: `{ selected, conversations: [{ sessionId, partner: { kind, id }, open, slot? }] }`. `open` marks the current conversation of an open tab; every agent or team conversation stays listed with its partner.
- Legacy unassigned history is associated with the configured initial partner. The engine extension reads partners from this file.
- There is no entry count limit. Past 1 MiB, closed conversations listed first are removed first. Unreadable files are preserved and writes are blocked until recovery.
- Session-list `entries[].partner` is `{ kind, id }` for an agent or team conversation, or `null` for a POMP conversation. The page lists only the entries whose partner is the current tab's.
- Reconnection restores picker-selected model/thinking settings even when the engine already reopened the correct session. Interrupted or failed initial transcript loading remains retryable rather than being marked complete.

### Host command queue

| type | direction | payload |
|---|---|---|
| `chat/queued` | host → UI | `{ clientMessageId, itemId }` |
| `chat/queueState` | host → UI | see below |
| `chat/queue` | UI → host | `{ requestId, sessionId?, action: "edit"\|"remove"\|"move"\|"clear"\|"pause"\|"resume"\|"steer", id?, text?, index? }`. The visible session owns the command. A late command cannot change another chat's queue. |
| `chat/queueReply` | host → UI | Reply to `chat/queue`. |

`chat/queueState` payload:

```
{ sessionId?,
  items: [{ id, text, attachments?, includeEditorContext, team?, agent?, agentInstance?, createdAt, canSteer }],
  paused, reason? }
```

**Messages**

- `chat/queued` acknowledges a queued submission, not a started turn.
- `chat/queueState.sessionId` is the original conversation owning the queue; it is null when the queue is empty.
- The page can compare it with `session/info.sessionId` to disable resume in another conversation.
- The host also refuses that resume.
- `move` uses a zero-based final index.
- `edit` changes only typed text.
- `clear` removes all items but does not implicitly resume a paused queue.
- `steer` (the item's 지금 보내기 / Send now button) takes the item out of the queue and steers it into the running agent, see "Steering".
  With nothing running it is sent at once as an ordinary message, also from a paused queue.
  When there is nothing to steer but the engine has not settled (only background work is still running), the item stays in the queue as its first item.
  The tab's own agent shown in `agent` does not prevent steering in the same conversation.
  `canSteer` is false for another recipient, team dispatch, relayed or read-only input, and engine slash commands; the host refuses `steer` for these items.
  When the steer fails, the item goes back to the front of the queue.

**Scope and dispatch**

- The queue belongs to this VS window and is in memory only.
- It retains typed text, attachments, editor-context choice and captured routing target.
- Agent-partner continuation is resolved at dispatch.
- So successive queued messages can continue the remembered instance.
- Normal completion dispatches the first item through normal `chat/send` handling, with a fresh client message id, only after full engine settlement (`prompt_result.sessionSettled` or a current `get_state.isSettled`).
- A completed prompt or stopped stream alone does not release ordinary input: background, admitted, engine-queued or scheduled work must also finish. Ordinary queued messages do not join that work as steering or follow-ups.
- State snapshots predating prompt admission/completion or streaming lifecycle events cannot clear newer activity. After the tracked prompt ends, an unpaused queue rechecks state once per second even when the last snapshot still says `isStreaming: true`: a background continuation can yield nonterminally and its remaining work can drain without a `session_settled` event. The cached streaming bit must not stop polling; only confirmed full settlement releases the next item, and a user-paused queue stays paused.

**Pausing**

- Error, abort, Stop, session change or engine restart pauses retained items.
- Retained items never resume automatically.
- The user must resume in the original conversation or clear the items.
- If the queue is empty, the first fresh submission starts an unpaused queue.
- A submission received before Stop remains paused.
- Queued items are never queued inside omp: the host sends no `prompt` `streamingBehavior`. Only an explicit steer reaches omp's
  steering queue (see "Steering").

**Limits**

- There is no item count limit.
- Each text must fit the normal prompt frame limit.
- The complete queue state has a 1,800 KiB UTF-8 budget, to fit the outbound envelope.
- Rejection is a host `error` with `code: "queue_rejected"`, `retryable: false`, and `clientMessageId` when known. The page restores only that pending input; a late rejection cannot remove a newer conversation's submission.
- On rejection no turn starts.

### Steering

A steer is a message for the agent that is working now, including native Codex (`openai-codex-responses`). The host sends RPC `steer`, not another `prompt`.
omp delivers it in flight when the model and transport support live steering, otherwise at the next supported step of the current agent run (interrupt mode `immediate`). The running turn continues with it.

- `/steer <text>` (page command, also accepted as `/stear <text>`) and the queue's `steer` action send one. Without text (and without attachments) `/steer` is refused with a chat warning.
- A queued `/steer` or `/stear` wrapper remains steerable; the host removes the command prefix before delivery. Other engine slash commands remain ineligible.
- The page sends `chat/steer` only while it sees a running turn or `session/info.isStreaming`; otherwise `/steer <text>` is a
  normal `chat/send`.
- The host composes the message like a send: the editor context when `includeEditorContext` is on, then the attached paths, then the
  text. It goes to this conversation itself: a message with a chosen recipient or a slash command is sent normally instead.
- On the chat command queue, right before the command, the host checks under its state lock that a turn is open or omp is streaming
  and that Stop has not been pressed since. If not, the message is an ordinary send (queued while busy, like `chat/send`).
- A steer never registers an independent host turn: no `chat/turnStarted`, no `chat/turnEnd`, no second host prompt id.
- Provider selection does not turn explicit steering into an ordinary queued request. Admission confirms the engine accepted the message, not that the remote provider has consumed it; provider failures can still surface during the run.
- After omp accepts a steer, `chat/steered` shows the user's bubble where it was sent, marked 작업 중 전달 / Steered. `chat/steered` is part
  of the replayed transcript. A reopened conversation shows it the same way, inside the turn it was steered into, so the turn keeps its
  request and its read-only limit.
- When the run ended before omp took the steer, the host takes it back with `remove_queued_message` (queue `steering`) and sends it
  normally. If omp had already taken it, omp handles it and the host only logs that: omp 18.12.1 starts a run with a steer it gets
  while idle (checked over RPC: `steer` to an idle session answers `success`, then `agent_start` follows and `remove_queued_message`
  answers `removed: false`), so the message is delivered once, as the start of the next run, and its reply streams into the chat.
- Stop after a steer uses `abort_and_restore_queue` instead of `abort`, so a steer omp still holds does not start a new run. A steer
  withdrawn this way is not sent; a notice says how many, and `chat/steerWithdrawn` (part of the replayed transcript) marks the newest
  that many steered bubbles of the run 전달 안 됨 / Not delivered (omp delivers steers in order, so the ones it still held are the newest).
- Failures (omp refused it, too large, connection lost) are a `chat/notice`; nothing is resent.
Messages targeting an existing `agentInstance` use omp `steer_subagent` directly, not a main-model relay. `chat/subagentAccepted`
confirms child admission, not completion; a refused message has a paired failed turn. A running child receives steering at a supported step;
between turns, the message starts a new child turn. Codex children use the same provider capability and recovery rules, not a blanket rejection of steering.

### Side questions (/btw)

`/btw` opens an empty side panel without sending an empty `btw/ask`. `/btw <question>` opens it and asks omp's side question (`btw`) about the current conversation. The panel's input starts the first topic when no question has been submitted yet.

- While Antigravity answers the conversation, the host adds the running request and its tool activity to the question; `btw/record` shows the user's words only.
  A standalone Antigravity conversation is answered by a separate private CLI session.
- omp answers over the conversation's context, including a turn still streaming, as text with no tool use.
  It runs beside the agent: it neither waits for nor blocks the running work.
- Question and answer are never added to the transcript. The host does not log `btw/*` in the replayed transcript; it sends the latest `btw/record` and `btw/reply` again when the page returns to the conversation.
- `btw/ask` without `recordId` starts a topic; with `recordId` (the id of the topic's first record) it is a follow-up, and omp replays
  the topic's earlier turns as context.
- `btw/reply` answers the request; `ok: false` carries omp's reason (one side question at a time, unknown topic, no model, and so on).
- `btw/record` carries omp's `BtwHistoryRecord`: `{ id, leafId, question, answer, status, createdAt, updatedAt, error?, followUps? }`
  with `status` `running`, `complete`, `cancelled`, `error` or `interrupted`. The last record for an id wins.
  A topic's latest turn is its last follow-up, else the record itself.
- `btw/delta` appends answer text to the latest turn of `recordId`.
- A record can arrive before `btw/reply`. When identical questions overlap, the matching request's reply identifies the topic; the question text alone cannot distinguish them.
- Only frames of the current omp process are forwarded. A question for a previous session must not start in a new branch.
- `btw/cancel` cancels the running side question, only of topic `recordId` when given. The page sends it when the panel closes while
  an answer runs, and before a new `/btw` replaces a topic. It never affects the conversation's run.
- The page keeps one panel per conversation. Switching tabs does not cancel the answer; the panel shows it on return.

### Ultra worker sub-chats

In Ultra mode each delegated task streams to a sub-chat of its own, opened from its worker's row in the composer. These streams never create or change main transcript bubbles.

`sessionId`, `promptId` and `taskId` identify the task; `workerIndex` is the zero-based `ultraWorkers` row that runs it. One row can run several tasks in a turn.

`ultra/workerUpdate` by `kind`:

| kind | fields |
|---|---|
| `start` | `status: "running"`, `workerLabel` (role name or model), `assignment` (at most 8,000 characters), `progressText`, `timestamp` |
| `status` | `status: "running"`, `tokens` |
| `toolStart` | `toolCallId`, `toolName`, `toolArgs?` (text, at most 1,000 characters), `progressText` |
| `toolUpdate` | `toolCallId`, `text` (at most 4,000 characters): the output so far; replace, not append. At most five a second per call |
| `toolEnd` | `toolCallId`, `toolName`, `text?` (at most 4,000 characters), `isError` |
| `end` | `status: "completed"\|"error"\|"cancelled"`, `workerLabel`, `text` (final answer or failure, at most 16,000 characters), `progressText`, `tokens?`, `timestamp` |

- `ultra/workerDelta` appends `delta` to the `text` or `thinking` (`deltaKind`) of the worker's message `messageId`.
- `progressText` is one line for the worker's row, at most 160 characters; when absent, the previous line stays.
- `tokens` is the task's running total, not an increment: the reported count, or an estimate until one is reported. `timestamp` is Unix milliseconds.
- A task begins with `start` and has exactly one `end`, also when it is cancelled. The page ignores messages for an unknown or ended task and for another session. It shows the `text` of a completed `end` only when no answer text was streamed.
- The page keeps the last 32 tasks of the turn, 200 entries per task, 8,000 characters per tool output, and 40,000 characters each of text and thinking per message.
- The host replays the streams of the active or latest turn on `ui/ready`, after that turn's `chat/turnStarted`.
- The sub-chats stay readable after the turn ends. The page clears them on a new turn, `chat/replayBegin`, a session or workspace change, and when `session/info` leaves Ultra mode. When the engine connection is lost, running tasks become `cancelled`.

**Native OMP fallback**

- When a turn has no `ultra/worker*` stream, the page maps that turn's `workspace/backgroundState` jobs to the worker rows, in the order it first saw them.
- An open sub-chat reads its job's transcript with `agents/command` (`action: "transcript"`, `subagentId`: the job id), and again every 1.5 seconds while the job runs.
- If `mode.tokens` is absent, the page shows the sum of the workers' tokens.

### Agent run history

| type | direction | payload |
|---|---|---|
| `agents/historyState` | host → UI | see below |
| `agents/history` | UI → host | see below |
| `agents/historyReply` | host → UI | Reply to `agents/history`. |

`agents/historyState` payload:

```
{ entries: [{ id, sessionId, promptId?,
              target: { kind: "main"|"team"|"agent"|"dm", id, title },
              text, startedAt, endedAt?,
              status: "running"|"completed"|"aborted"|"error",
              pinned, label?,
              members: [{ agent, jobId, status, toolCount,
                          tokens: number | null, durationMs: number | null,
                          result: string | null }] }],
  truncated }
```

- `result` is the member's final submitted result, at most 8,000 characters.
- Usage is null when the engine reported none.

`agents/history` payload:

```
{ requestId, action: "refresh"|"delete"|"clear"|"pin"|"unpin"|"label"|"rerun",
  id?, label?, filter?: { kind?, id?, status?, includePinned? }, root?, sessionId?, ids?: string[] }
```

**Actions**

- `refresh` republishes state and replies ok.
- `label` is at most 80 characters, without control characters.
- `clear` applies all supplied filters.
- History sends `clear` with a nonempty `ids` snapshot and the current `root` and `sessionId`. It removes only selected, finished, unpinned requests. Without `ids`, `clear` retains pinned entries unless `includePinned: true`.
- An explicit `delete` can remove a pinned entry.

**Rerun**

- Rerun uses the original recipient, text, references, request targets and read-only setting. It never samples a later active editor. If an original editor snapshot is no longer available in memory, reselect it or retry from the original conversation.
- It sends immediately when idle.
- It enters the host queue when busy or when retained items exist.
- An empty queue's stale pause does not delay an idle rerun.
- A vanished direct-message target remains a direct-message target.
- It then fails normal validation rather than being silently redirected.

**`promptId`**

- `promptId` links a run entry to `chat/turnStarted.promptId`.
- Each `workspace/backgroundState` job also includes `promptId`; it is null without an open turn.
- The host assigns it once, when it first observes that job, and keeps it through progress/end.
- Engine-provided associations are not trusted.
- These ids are at most 128 characters, without control characters.
- They are reset with the engine/session job identity.

**What is stored**

- Team, agent and direct-message turns are recorded.
- Retained: submitted text including explicit code and path references, attached paths, work targets, recipient, read-only setting, presence of editor context and timestamps/status.
- Retained: allowlisted metrics for jobs started during the turn.
- Job progress/end updates those metrics.
- The run-history file does not store composed prompts, automatically captured editor excerpts, tool payloads or contents of attached files.

**Storage**

- Storage is the workspace's `.pomp/local/agent-history.json`, written atomically.
  The former `<DataDirectory>/agent-history/<workspace hash>.json` is moved there on first use.
- There is no entry limit.
- The file keeps its newest entries while it fits one UI message (1.75 MiB).
- Oldest unpinned entries are removed first, then oldest pinned entries if necessary.
- Damaged files reset with a log warning.
- `truncated` indicates that the size bound removed entries.

## Tools, skills and native MCP management

**Tools tab layout**

- The Tools tab has the sub-screens **<agent> 도구 · 스킬 · MCP · 지식 · 규칙**.
  The first holds the tools of the current conversation and names its agent. All agents share the others.
- A skill row's **채팅에서 사용** action puts the command into the chat input. It does not send it.
- Each instruction rule has an enable switch in the rules list. Its matching conditions are independent of its enabled state. Project execution policy is enforced independently of these settings.
- MCP is ordered **MCP 서버 → 추가할 수 있는 서버**.
- The code search index handles lexical refresh automatically.
- It also rebuilds or stops the vector index automatically when the local embedding option changes.
- Sub-screen chips show the item count. A count of 0 is dimmed but still clickable.
- If the user has not chosen a sub-screen and the current one is empty, the page goes to the first sub-screen with items.
- The selection is kept for the current conversation.
- Lists are tables with column names: switches, badges, row-end icons, search and pages of 20.
- An empty list shows only the column names and an empty row. It has no guidance text.
- The create button in the card header stays visible even when the list is empty.
- The refresh action of file-based lists and of the applied-change history also stays when empty.

**State and command rules**

- `tools/state`, `skills/state` and `mcp/state` are state messages, not transcript events.
- They are included in every `ui/ready` snapshot before transcript replay.
- They are republished on lifecycle and resource changes.
- Each command receives its matching reply with the original `requestId`.
- Commands use the host serial queue shared with chat submissions.
- Tool selection is refused while any of these is active: a reply, an inline request, a pending approval or question,
  or an uncertain session switch.
- Skill and MCP changes are refused in the same situations. Metadata refresh is still allowed.
- A change that arrives while busy is refused. It does not wait for idle and then apply silently.

### Main-conversation tools

| type | payload | meaning |
| --- | --- | --- |
| `tools/state` | see below | Registered tools of the main conversation and their selection. |
| `tools/command` | `{ requestId, action, active?, name?, expectedHash? }` | Refresh, set or reset the active tool selection; save or delete a tool preset. |
| `tools/reply` | `{ requestId, ok, error? }` | Result of one `tools/command`. |

#### `tools/state`

```
{ sessionId?,
  tools: [{ name, group: "planning"|"files"|"edit"|"exec"|"web"|"agents"|"host"|"mcp"|"autoresearch"|"other",
            server?, description?, active, defaultActive, startupActive? }],
  pending, available, message? }
```

- The first group, `planning`, opens expanded with `goal` first. `autoresearch` groups the benchmark tools separately. Grouping does not change activation.
- `startupActive` is sent when it differs from `defaultActive`: whether the tool is on without the role's restriction. The built-in default preset selects these tools.
- MCP tools are grouped by server. Unclassified tools appear under `other`.
- Descriptions are bounded to 200 characters.

#### `tools/command`

- `action` is `"refresh"`, `"set"`, `"reset"`, `"savePreset"` or `"deletePreset"`. `active` is a `string[]`.
- `set` replaces the visible selection.
- `savePreset` stores `active` as the preset `name`. It does not change the conversation's selection.
  - `expectedHash` names the preset it replaces. Without it the name must be free, ignoring case.
  - The names of the built-in presets (`기본`, `읽기 도구`, `Default`, `Read tools`) are refused. Those two are a role's `tools` values `all` and `readOnly`.
  - Tools of the stored preset that this conversation does not list stay in it.
  - Every user role and every role of the open project that uses the preset gets the new `tools` line. If one of them cannot be rewritten, nothing is changed. If a file is in use, the preset is saved, the reply names the role, and the role follows at the next engine start.
  - Roles of other projects follow when an engine starts there.
- `deletePreset` needs `name` and `expectedHash`. Roles that used the preset keep their tools. It is refused when a role that uses the preset has a file POMP cannot rewrite.
- Both are refused in an Antigravity conversation. Both republish `agents/state`, which carries the presets.

**Engine side: `/pomp-tools`**

- The POMP extension's local command is `/pomp-tools list|set <json-array>|reset`.
- It uses stock `getAllTools`, `getActiveTools` and awaited `setActiveTools`.
- No inference or user turn is started.
- The host confirms the extension command exists before sending it.
- Missing support reports `available: false`. It never becomes a model prompt.
- Results use a reserved base64 notification prefix and a host-generated correlation id.
- Results are bound to the originating engine connection and session.
- Malformed, stale and management notifications are consumed. They are not displayed as chat notices.

**Defaults and lifetime**

- The tools active at startup are the defaults. This includes active host RPC tools registered later.
- New or switched conversations and engine restarts restore the defaults.
- Selections are process-local. They are not persisted per saved session.
- Disconnect clears the available catalog.
- This changes the main conversation only. Subagent definitions and tool approval/policy rules stay intact.

**Grouping**

- Host tools are grouped by the actual host registry.
- MCP grouping preserves the actual engine names and uses configured server names when possible.
- Stock canonical MCP names use `mcp__<sanitized-server>_<tool>`.
- Double-underscore aliases are recognized defensively.
- Grouping never rewrites a registered tool name.

**Computer-control guard**

- Computer-control permission is validated by `extensions/computer-guard.ts`.
- The guard reads the engine's effective computer/browser enabled settings
  (`cfgComputerEnabled`, `cfgBrowserEnabled`).
- For an enabled capability, `computer-state.json` must hold a POMP allowance for the same `sessionId` and that capability.
  Without it, `eval` is blocked.
- Dynamic code and the prelude are blocked at the outer `eval` as well.
- Direct `computer` and `browser` calls need that capability's allowance for the same session.
  They also need the main session.
- When the installed omp has no such settings API, the launch values apply: desktop off, browser as the Browser control option.
- If reading the settings fails, `eval` is blocked.
- If the state file cannot be read, `eval` and direct control calls are blocked for enabled capabilities.
- Subagents cannot use the screen or the browser.
- A subagent's `eval` is also blocked when a control allowance exists or the state file cannot be read.
- Environment variables alone grant nothing.
- POMP intercepts every command-boundary spelling of `/computer` and never passes it to the engine directly.
  This includes colons, unusual whitespace and FormKC normalization.

**Screen & input control note**

- The same module appends one English section to the system prompt on every turn.
  Its heading is `## Screen & input control (pomp)`.
- While `computer-state.json` holds `desktop: true` for the current `sessionId`, the main agent's section says that screen & input control is enabled and that the model uses only the host `computer` tool.
  Otherwise, and for subagents, it says that control is disabled.
- Both forms forbid launching or using external programs or CLIs (such as Orca) for GUI control.
- It is decided in `before_agent_start` on every turn from the state file.

### Skills

| type | payload | meaning |
| --- | --- | --- |
| `skills/state` | `{ skills, diagnostics }` | Skill rows from every source plus scan diagnostics. |
| `skills/command` | see below | Manage, read, edit or switch one skill. |
| `skills/reply` | `{ requestId, ok, error?, document?, skillImport? }` | Result of one `skills/command`. |

#### `skills/state`

```
{ skills: [{ name, description, source: "project"|"user"|"omp"|"installed"|"pomp",
             scope?: "project"|"user", file?, hash?, invocable, note?, unreadable?, enabled?, catalogId?,
             catalogUpdate?, defaultEnabled?, category? }],
  diagnostics: string[] }
```

- At most 100 project rows and 100 user rows are listed.
- Other rows are capped separately, so they never push project or user rows out.
- At most 20 bounded diagnostics are sent.
- `scope` is on `omp` rows only. The host finds it by name in omp's own skill folders and omits it for a skill from anywhere else.
- `invocable` means the live engine advertises `/skill:<name>`.
- `pomp` rows are the skills built into POMP. See "Skill switches, MCP headers and the POMP catalog".
- `pomp` rows are read-only and are listed even before the engine reports them.
- `defaultEnabled` is the state POMP ships the skill with.
- `category` is the catalog group key.

#### `skills/command`

```
{ requestId,
  action: "refresh"|"create"|"pick"|"import"|"delete"|"open"|"read"|"update"|"enable"|"disable",
  scope?: "project"|"user", name?, description?, body?, content?, expectedHash?, ticket? }
```

- `read` and `update` are described under "In-page resource editing".
- `enable` and `disable` are described under "Skill switches, MCP headers and the POMP catalog".
- A `read` without scope serves a `pomp` row too.
- The page copies a built-in skill with `read` followed by `create`.

**`pick` and `import`**

The Import button imports a skill file from disk. It never takes pasted text.

1. `pick` shows the host's open-file dialog, filtered to `SKILL.md` and `*.md`.
   - The reply carries `skillImport: { ticket, name, description, file, files, bytes }`.
   - Without `skillImport` the user closed the dialog.
   - The dialog runs outside the command queue. The page waits up to 10 minutes for the reply.
2. The page shows that preview with a scope choice.
3. `import` sends `scope` and `ticket`. The page never names a path.

What a chosen file brings:

- A file named `SKILL.md` brings its whole folder, such as `references/` and `scripts/`.
  - `.git` folders are skipped.
  - At most 500 files, 32 MiB and 6 folder levels. A bigger folder is refused.
- Any other `.md` file is copied alone as `SKILL.md`.

Name and checks:

- The name is the frontmatter `name`, else the folder name (`SKILL.md`) or the file name. A frontmatter name that does not match the pattern below is ignored in favour of the folder or file name; it never becomes part of a path.
- It must match `^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$`.
- The `SKILL.md` text must be UTF-8 of at most 32 KiB with a nonempty body.
- A readable frontmatter needs a nonempty `description`.
- A frontmatter POMP's simple reader cannot read (folded text, lists) is still imported.
  The engine reads full YAML. The row then offers open and delete only.

Writing:

- `import` reads the file again. When the name changed since `pick`, it refuses and asks for a new pick.
- It refuses when the scope already has a skill or folder with that name.
- The copy goes into a hidden staging folder in `<scope>/.pomp/skills/`, which is then moved to `<name>/` whole.
- Linked/reparse entries are refused. Nothing is executed and no permission is granted.

**Engine rediscovery**

- `refresh`, `create`, `import`, `update` and `delete` use `/reload keep` to reload skills without a model request or a prompt-cache reset.
- The reply waits for that reload. The page waits up to 60 seconds for any skills reply.
- The automatic reload output is not shown as a chat notice.
- While a reply or request runs, the reload waits for the end of that reply.
- At the end of every reply the host compares the `SKILL.md` files of both scopes (path, size, write time) with what the engine last saw.
  On a change it refreshes the list and reloads the engine. A skill the model wrote is usable right after its reply.
- The model's system prompt names the two skill folders and the file format (`features-guidance`).
- The built-in `chat-style` skill is on by default; `fluent-korean` is off by default. While the engine lists one of them, the `reply-style` module appends its instructions to the main agent's system prompt, because the model does not pick a style rule by its description. A user's own `.pomp/skills/<name>/SKILL.md` (project, then home) wins over the built-in file.

**`create`, `delete`, `open`**

- `create` requires a name matching `^[a-z0-9-]{2,40}$`.
- `create` requires a single-line description of 1–500 characters.
- `create` uses `CreateNew` for `<scope>/.pomp/skills/<name>/SKILL.md`.
- `create` never overwrites. The new file is edited in the page; only `open` opens the VS editor.
- `delete` resolves one unambiguous POMP-scope row and requires its current hash.
- `delete` removes the containing directory only if it is empty.
- `open` resolves the catalog identity. It does not accept a page-supplied path.
- Linked/reparse paths are refused.
- Disconnect clears invocation availability.

**Discovery directories**

- The generated overlay supplies `skills.customDirectories` in this precedence order:
  1. `<workspace>/.pomp/skills`
  2. `<home>/.pomp/skills`
  3. the user's own directories, then the workspace's own directories
  4. POMP's bundled catalog skills, last
- The overlay also writes `skills.enableAgentsUser`, `enableAgentsProject`, `enableClaudeUser`, `enableClaudeProject` and `enableCodexUser` as `false`.
  The engine therefore loads no skills from other programs' folders: `~/.agents`, `<workspace>/.agents` (and `.agent`), `~/.claude`, `<workspace>/.claude` and `~/.codex`.
  Their skills never reach the engine's command list, so they are not rows either.
- The engine's own folders stay on: `~/.omp/agent/skills` and `<workspace>/.omp/skills` (omp's `enablePiUser`/`enablePiProject` keys, not written).
- Stock native discovery reads only one-level `*/SKILL.md` files that have a description.
- Native described one-level POMP skills are omitted from the legacy resource injection and list.
- Deeper or undescribed skills remain in `/resources`.
- They can be loaded explicitly through `/skill`. The commands are registered as `pomp-resources` and `pomp-skill`.
- `/skill NAME` honors the same POMP switches as `/skill:NAME`, including for legacy nested resources. Switching a skill off removes it from the resource announcement as well.

**Host scan limits**

- The host scans POMP skills at depth ≤3.
- The guard is 200,000 entries per scope. One broken entry does not end the scan of its folder.
- Files are at most 32 KiB.
- A body must be nonempty. The structured editor accepts up to 24,000 characters; longer existing skills within the file limit use whole-file editing.
- Descriptions are at most 500 characters.
- Complex YAML metadata is diagnosed.
  Such a skill can still appear as engine-only metadata when the engine reports it.
- Project custom-directory entries take precedence over user entries with the same name.
- Both take precedence over a built-in skill with the same name.
- A user's own copy wins: the built-in row stays hidden while the copy is listed.

**Row sources**

- Native command metadata contains no file path. It has `source: "skill"` and `name: "skill:<name>"`.
- Engine-only rows therefore do not invent a VS-open target.
- Local POMP rows include a verified file and an exact-byte hash.
- Installed VSIX rows reuse cached metadata-only discovery and verified package paths.
- Installed VSIX rows are read-only and non-invocable.
- The model reads installed skills with the `installed_skills` host tool.
- No installed skill body is loaded for the catalog.
- Row `note` values and state `message` values carry a state or a reason only.
- They never carry instructions or shortcut text. The page shows no hint text.

### Rule files

| type | payload | meaning |
| --- | --- | --- |
| `rules/state` | `{ rules, diagnostics }` | Rule files of the project and user scopes. |
| `rules/command` | see below | Manage, read or edit one rule file. |
| `rules/reply` | `{ requestId, ok, error?, document?, created? }` | Result of one `rules/command`. |

#### `rules/state`

```
{ rules: [{ name, scope: "project"|"user", file, hash, description,
            mode: "disabled"|"pinned"|"auto", note?, unreadable? }],
  diagnostics: string[] }
```

- Lists top-level `<workspace>/.pomp/rules/*.mdc` and `~/.pomp/rules/*.mdc`.
- `.disabled/<name>.off` excludes a rule, `.disabled/<name>.auto` makes it eligible for turn selection, and unmarked rules are pinned. Changing only the mode leaves the `.mdc` bytes unchanged.
- Pinned rules have priority over automatic rules within the five-rule, 24,000-character prompt budget. An enabled project rule takes precedence over a user rule of the same name. No filename patterns are evaluated.
- Automatic choices are bound to the current conversation, turn, file and content hash. Missing helper results include no automatic rules.
- There is no file count limit. Each file is at most 32 KiB.
- A list too large for one message keeps its front and counts the rest in `diagnostics`.
- `note` describes an unreadable rule, malformed frontmatter or an empty body.
- Included in the `ui/ready` snapshot and refreshed with the other resources.

#### `rules/command`

```
{ requestId, action: "refresh"|"create"|"import"|"open"|"delete"|"read"|"update"|"setMode",
  scope?, name?, description?, mode?, body?, content?, expectedHash?, moveRoot?, forKnowledge? }
```

- Names of new rules match `^[a-z0-9가-힣-]{2,40}$`.
- `create` writes JSON-quoted frontmatter.
- Its description is at most 500 single-line characters.
- `mode` accepts `disabled`, `pinned` or `auto`. `create` and `import` default to `auto`; `update` preserves the existing mode if omitted.
- `import` writes the pasted strict UTF-8 content.
- The content is at most 32 KiB, has closed frontmatter and a non-empty body.
- `create` and `import` write a sibling temporary file and move it into place without overwriting.
- A move from Knowledge supplies `moveRoot` on rule creation. The reply's `created` receipt is required as `forRule` when removing the original knowledge. In the opposite direction, rule deletion includes the new knowledge's receipt as `forKnowledge`.
- `delete` and `setMode` require the listed rule's `scope`, `name` and `expectedHash`. `setMode` requires `mode`.
- Managing rules does not run a model. A rule never grants tool permissions.

### In-page resource editing

Every item a user writes is created, edited and deleted in the page.
This covers skills, rules, project hooks and the project policy.
The file stays the source of truth. "Open in VS" is a secondary action.

**Common rules**

- New names match `^[a-z0-9-]{2,40}$`; a rule's name can also have Hangul syllables (`가-힣`).
- An existing file the list shows keeps its own name and stays editable and deletable.
- Create never overwrites. It writes a sibling temporary file and moves it.
- Update and delete name the hash the page last saw.
- They are refused when the file changed since. Refresh, then retry.
- Linked/reparse paths are refused.
- Nothing here runs a model or grants a permission.
- These WebView messages come only from the page. Model calls take a separate, permission-gated host-tool route; they never impersonate page commands.

**Size limits**

- Every write is refused when the file it would write exceeds the limit its reader applies.
- The limit is counted in UTF-8 bytes. A Korean character is 3 bytes.
- Skills and rules: 32,768 bytes. Hooks: 65,536 bytes.
- The page blocks such a save with a short "too large" error. It shows no byte counter.

**Unreadable rows**

- A row has `unreadable: true` when the file is over the limit or not UTF-8, for example written by another program.
- For skills, it also covers a `SKILL.md` that does not parse or repeats a taken name.
- Such a skill is named by its folder.
  If that is taken too, it is named `<relative path>/SKILL.md`. Pass the name back unchanged.
- An unreadable row carries a `note` and a streamed whole-file hash.
- The page offers only "open in VS" and delete. `read` and `update` refuse with the note.
- Above 16 MiB the hash is empty: `""`, or `null` for skills. Such a row can only be opened.

**Caps**

- Lists show every file a create can produce.
- Caps: skills 100 per scope, rules 100 per scope, hooks 20.
- A scope at its cap refuses create and import with a message.
- Files beyond a cap are counted in `diagnostics`.

#### Skills and rules

- `create` takes an optional `body`. An empty body gives the starter body, as before.
- `create` and `import` no longer open the VS editor.
- `read { scope?, name }` answers `reply.document = { content, hash, form? }` for one listed row.
- For an installed row the scope is omitted. Engine-only rows have no file.
- Skills and rules use `form: { description, body }` for managed metadata. Saving a rule through the form removes obsolete targeting metadata.
- Otherwise the page edits `content` as text.
- `update { scope, name, expectedHash }` carries either the form fields or `content`.
- With form fields, the host writes the frontmatter as `create` does.
- `content` is validated as `import` is: same limits, and a skill's declared name must stay the same.
- The page copies a built-in skill by `read` and `create` with the body.

#### Project hooks

| type | payload | meaning |
| --- | --- | --- |
| `hooks/state` | `{ hooks, diagnostics, policy }` | Project hook files as ProjectHooks parses them. |
| `hooks/command` | see below | Manage, edit or switch one hook. |
| `hooks/reply` | | Result of one `hooks/command`. |

```
hooks/state:   { hooks: [{ id, name, file, hash, description, event: "onFileSave"|"onBuild"|"",
                           glob, timeoutSeconds, enabled, script, note?, unreadable? }],
                 diagnostics, policy: "none"|"valid"|"invalid" }
hooks/command: { requestId, action: "refresh"|"create"|"update"|"setEnabled"|"delete"|"open",
                 id?, name?, hook?: { description, event, glob, timeoutSeconds, enabled, script },
                 enabled?, expectedHash? }
```

- Lists the top-level `<workspace>/.pomp/hooks/*.md` files, first 20.
- `id` is the file name without `.md`.
- A file that does not parse is listed with `note`. It allows open and delete only.
- The host writes `---` scalar frontmatter: `name`, `description`, `event`, `enabled`, `glob`, `timeoutSeconds`.
- The script is written in one `` ```powershell `` fence.
- The host re-parses the result with `ProjectHook.Parse` before writing.
- Running a hook is unchanged.
  It needs the conversation switch, a valid project policy and a one-time approval per run.

#### Opening role files

- `agents/command` `openRole { scope, name }` opens a project or user role file in the VS editor.
  It is used for a role file the form cannot edit.

#### Terminal jobs and code checks

- `workspace/terminal` `clear` drops finished jobs. `cancelAll` cancels unfinished ones.
- `workspace/codeReview` `deleteRun { runId }` removes one previous run.

### Native MCP files

| type | payload | meaning |
| --- | --- | --- |
| `mcp/state` | `{ servers, restartRequired, message? }` | Writable project and user server definitions. |
| `mcp/command` | see below | Manage MCP servers used by POMP. |
| `mcp/reply` | `{ requestId, ok, error?, output? }` | Result of one `mcp/command`. |

```
mcp/state:   { servers: [{ name, scope: "project"|"user", type: "stdio"|"http"|"sse",
                           command?, args?, env?: { [name]: "••••" }, url?,
                           enabled, error?, hash? }],
               restartRequired, message? }
mcp/command: { requestId, action: "refresh"|"save"|"delete"|"enable"|"disable"|"test"|"restart",
               scope?, name?, server?, expectedHash? }
```

**Listing and paths (native MCP management)**

- Only native writable project and user definitions are listed.
- There is no count limit.
- A list too large for one message keeps its front and says in `message` how many it left out.
- Imported third-party configurations are not edited.
- There is no separate hashes map in state.
- Paths are `<workspace>/.omp/mcp.json` and `<home>/.omp/agent/mcp.json`.
- A named active profile uses `<home>/.omp/profiles/<profile>/agent/mcp.json`.
- An explicit `--profile` (including `--profile=value`) takes precedence over `OMP_PROFILE` and `PI_PROFILE`. `--alias` is not a profile selector.
- An empty profile or `default` selects the default path.
- Home is injectable for host self-tests.

**Secrets**

- Every environment value in state is masked as `••••`.
- Saving the mask preserves that variable's existing actual value.
- A new variable needs a real value.
- Invalid-file and server errors never include raw environment configuration.
- Command, arguments and URL remain ordinary editable fields, not secret fields.

**Save, delete and toggle**

- `save` without `expectedHash` is **create-only**. This includes a missing or empty native file.
- An existing same-scope row refuses it.
- A collision with a relevant user definition or override also refuses it.
- Saving, deleting or toggling an existing row requires the opaque current `row.hash`.
- Stale hashes require a refresh.
- Rename with a previous row hash is unsupported.

**File handling**

- A process-wide lock protects fresh native-file reads before mutation.
- One server or override is edited from current disk data, not from a UI snapshot.
- Unknown top-level keys, unknown server keys and unrelated entries are preserved.
- Opaque project-row hashes cover both the native scope file and the user file, because toggles also clean user overrides.
- Hashes are deliberately conservative.
- Enable removes stale user denylist and allowlist entries and sets the writable definition enabled.
- Disable sets it to false and clears a stale allowlist.
- Native files are at most 1 MiB.
- Duplicate JSON keys and trailing content are rejected.
- Linked/reparse ancestors are refused.
- Writes use unique same-directory temporaries plus atomic replace or move, and clean up.
- Writes are atomic **per file**. They are not a two-file transaction or a cross-process lock.
- A successful user-override cleanup followed by a failed project write is reported as a failure.
  It still sets `restartRequired`. Refresh or retry is required.
- External editors and other VS processes are not serialized by the in-process lock.

**Restart**

- Any successful or partial edit sets `restartRequired`, also in the other running conversations of the window that use the same project or user file.
- Stock RPC `/mcp reload` cannot reconnect the live session.
- `restart` uses the normal host restart path and must actually reach running.
- A successful new engine start clears the banner.

**Test**

- `test` requires the selected scope, name and current row hash. The host checks the effective configuration, profile and workspace trust before connecting; it also verifies that the stock builtin MCP command exists.
- It then runs local `/mcp test <name>` without inference.
- Correlated current-engine `command_output` is captured.
- Terminal escapes are removed and the output is bounded to 8 KiB UTF-8.
- The output is returned only in `mcp/reply.output`, never as a chat notice.
- Stock currently reads only the first whitespace token of the name.
- Testing a server name containing spaces is therefore refused, so a different server is never tested by accident.
- A command-level failure, unknown server, failed connection or absent output fails the reply. Transport errors are summarized without exposing expanded headers or credentials.

### Resource management from ordinary chat

`manage_skills` and `manage_mcp` operate on the same stores as the Tools page. A model call originates on a live engine connection and is bound to its workspace and conversation. Listing metadata is distinct from disclosing a file or changing configuration. Sensitive actions require a one-time host approval, including user-wide writes; a stale hash does not overwrite a newer edit.

- `manage_skills`: list, get, create, import local Markdown or a folder with `SKILL.md`, update, delete, enable, disable, reset. Packaged files are not writable. File changes are rediscovered when the turn ends.
- `manage_mcp`: list, get a sanitized definition, create, update, delete, enable, disable, test and apply/restart. Stored secrets are not returned to the model. Enter literal credentials in the Tools editor, not chat. Configuring a server does not authorize a connection or grant workspace trust. The actual result of a deferred connection test or restart is reported separately from its acceptance.

### Skill switches, MCP headers and the POMP catalog

**Skill switches**

- Skills can be switched off without deleting them.
- `skills/state` rows carry `enabled`. Absent means on.
- `skills/command` `enable` and `disable` take `name`. They work on any source, including engine and plugin rows.
- `enable` is refused, and nothing is stored, when the user's omp configuration disables that skill.
- A switch change also reaches the other running conversations of the window: their engine overlay is rewritten and their `skills/state` is published again.
- POMP keeps its own per-skill on/off overrides in its data folder.
- POMP writes the engine overlay's `disabledExtensions` as the effective off-set.
- That off-set is merged with the `disabledExtensions` of the user's `~/.omp/agent/config.yml`.
- It is also merged with the workspace's `.omp/config.yml`.
- An overlay array replaces the lower layers, so POMP must merge them.
- The same merge applies to `skills.customDirectories`.
- The engine watches the overlay and applies the change without a restart.

**Built-in catalog skills**

- The catalog skills are built into POMP.
- Every entry of `omp-extension/catalog/catalog.json` with `kind: "skill"` is available out of the box.
- Each is listed in Tools › 스킬 as a `pomp` row with `catalogId`, `defaultEnabled` and `category`.
- The row is listed whether or not the engine has reported the skill yet.
- Only the essentials are on by default. This is `defaultEnabled`; absent means off.
- Built-ins and user skills default to on.
- The engine discovers the catalog skills from the overlay's catalog directory, last in `skills.customDirectories`.
- The engine lists the enabled ones to the model by name and description.
- The model loads them itself — as slash commands and on plain-language asks alike.
- Enabling a skill also switches on everything in its transitive `requires`.
- Disabling never cascades.
- `pomp` rows are built into POMP and read-only. `update` and `delete` refuse.
- The page offers only the switch, use and open for `pomp` rows.
- `catalogUpdate` is deprecated and always false.

**MCP headers**

- MCP rows and `save` take `headers` for http and sse servers, for example `Authorization`.
- Header values are masked like `env`. Saving `••••` keeps the stored value.
- `catalogId` is stored in the server entry as `pompCatalog` and returned on the row.

**Catalog messages**

| type | payload | meaning |
| --- | --- | --- |
| `catalog/state` | `{ entries, message? }` | MCP entries of the bundled catalog. |
| `catalog/command` | `{ requestId, action, id?, scope?, inputs? }` | Refresh the catalog or install one MCP entry. |
| `catalog/reply` | `{ requestId, ok, error? }` | Result of one `catalog/command`. |

```
catalog/state:   { entries: [{ id, kind: "mcp", title, description, category, version,
                               publisher?, license?, scopes, installed, requires,
                               needs: ("network"|"token"|"browser"|"node")[],
                               inputs: [{ key, label, secret, required }] }],
                   message? }
catalog/command: { requestId, action: "refresh"|"install", id?, scope?: "project"|"user", inputs? }
```

**`catalog/state`**

- The catalog is a file bundled with POMP: `omp-extension/catalog/catalog.json`.
- It is part of every `ui/ready` snapshot.
- It lists MCP entries only.
- Each entry pins an exact package version or release and says what it needs.
- Catalog skills live on the skills list instead.
- Every MCP change re-sends `catalog/state`.

**Catalog MCP seeding**

- When resources refresh, the host registers every catalog MCP entry once in the user's native `mcp.json`.
- A seeded entry is switched off, has empty inputs and keeps `pompCatalog`.
- The ids the host registered are kept in `<data>/seeded-mcp.json`.
- A server the user deleted is therefore never registered again.
- A later POMP adds only new entries.
- A server of the user's own with the same name is left alone.
- After seeding, the entry is an ordinary server row: edit, switch, test, delete.

**`install`**

- Writes one create-only MCP server to that scope's native `mcp.json`.
- The server has `enabled: false`, the pinned command or URL and the entered inputs.
- An entry with a secret input is user scope only.
- An optional secret left empty omits that variable and keeps the project scope allowed.
- Switching the server on and the restart stay with the MCP row.
- Installing a skill id is rejected, because skills are built in.
- No install downloads or runs anything.
- An `npx` server fetches its pinned package when the engine starts it.

**Config merge sources**

- For the merge, the host reads only `~/.omp/agent/config.yml` (or the active profile's) and `<workspace>/.omp/config.yml`.
- A missing, unreadable or richer-than-expected file is ignored with a warning. It never fails the start.
- Other project settings files still apply beneath the overlay for keys the overlay does not set.
  These are `.omp/settings.json` and `.claude/settings.json`.

### Preview

| type | payload | meaning |
| --- | --- | --- |
| `preview/open` | `{ path }` | Open a workspace `.svg`, `.html` or `.htm` file in a VS document tab. |

**Path checks**

- The host resolves `path` against the workspace root.
- It refuses anything outside the workspace, any linked/reparse path and files over 2 MiB.
- A refusal arrives as a chat notice.

**Sandbox**

- The tab's WebView2 has these switched off: scripts, web messages, host objects, dev tools, context menus,
  downloads and new windows.
- The file is served from a virtual host with a CSP that allows no script and no network.
- Every navigation away from that one file is cancelled.

**Controls and theme**

- Light/dark sets `data-theme` on the file's root element.
- This is the theme contract of the bundled `diagram` and `page-design` skills.
- Width, zoom and redraw are host controls drawn with the VS theme styles.
- Width is either full or 390 px.
- A tab starts in the light or dark theme of VS.
- It follows a VS theme change, both the background and the file theme.

**File changes**

- The tab redraws when the file changes on disk.
- If the file is later removed, grows over the limit or leaves the workspace, the refusal is shown inside the tab.

## Slash commands

| type | direction | payload |
|---|---|---|
| `commands/state` | host → UI | `{ commands: [{ name, source?, aliases?, description?, hint?, subcommands?: [{ name, description? }] }], hidden? }` |

**The list**

- It is the list omp reports: `get_available_commands` once the engine runs, then every `available_commands_update`.
- It has no count limit.
- Past the UI hub's message size, the descriptions go first, then the last commands; dropped commands are counted in `hidden`.
- Names come without the leading `/`.
- While the engine is not running, the host sends `{ commands: [] }`.
- It is posted after `ui/ready` too.
- `source` is where the engine got the command from: `builtin`, `extension`, `skill`, `file`, `custom` or `mcp_prompt`.
- `source` is absent from an older host.
- The page merges the list with its own commands into the palette: the `/` button and typed `/` completion.
- POMP sends registered engine actions as `chat/send`; their results come from the registered handler, not the literal slash text.
- The pinned engine lists only RPC-capable builtins; their text output becomes a `chat/notice` (`format: "pre"`). Builtin `aliases` reserve their spelling from plain skill shortcuts. Known terminal-only actions without a page or registered handler (e.g. `/hotkeys`) are refused before inference.

### Palette

**One entry per function, under one plain name.** The palette shows, in this order:

1. The page's own commands, which it handles itself and never sends on:
   `/goal /new /sessions /rename /model /thinking /effort /persistent /ultra /permissions /compact /accounts /login /usage /work /agents /computer /agent /team /steer /btw /help`.
   `/goal` opens the goal card, see "Goal runs". `/steer` (also `/stear`) posts `chat/steer`; `/btw` opens the side panel and posts `btw/ask` only when a question is supplied. See "Steering" and "Side questions (/btw)".
2. POMP's engine commands under plain names, each with a short label, and only when the engine lists the registered name.
3. The engine's other commands, by name only, with no description and no argument syntax. Left out: `autoresearch` (the engine's benchmark loop, distinct from `/goal`),
   `init` (file), and `annotate` (custom), whose annotation views omp 18.12.1 draws only in
   its terminal UI. A typed `/annotate` for this terminal-only command is refused; the registered `init` and `autoresearch` are callable directly.
4. The enabled skills, plain names, after a "스킬" / "Skills" heading. The heading is a row of the list, not an option.

- `/usage` requests a fresh usage report and prints the result in the originating chat. It does not open Accounts or send a model prompt. `/accounts` opens account management; `/login` opens the provider sign-in chooser without choosing an identity.
- `/effort` opens the thinking-level picker, like `/thinking`.
- `/permissions` opens the permission-mode picker of the composer's chip.
- `pomp-permissions` stays registered for the host's guard check and keeps its own name.

### Attachments with commands

- A command that hands its text to the model takes the context basket's files.
- Such commands are: POMP's `plan`, `map`, `review`, `skill`, `command` and `recipe`, a skill, or a prompt file (source `file`).
- The page sends the basket's paths as `attachments` with such a command only, then empties the basket, as for a message.
- The host puts them after the command's own text under "Work only on these workspace references…".
- The host keeps a space after the name.
- Any other command goes without attachments, and the basket stays. A reference cannot fill in a missing required plan task or resource name.

### POMP engine commands

POMP's engine commands are registered in the engine with a `pomp-` prefix, which keeps them clear of the engine's own commands.
The palette lists the plain name; the host sends the registered one.

| plain name | registered as | does |
|---|---|---|
| `/plan <task>` | `pomp-plan` | A plan-only turn, see "Plan-only turns". |
| `/map [focus]` | `pomp-map` | Explains a bounded structural map of the codebase. |
| `/review [focus]` | `pomp-review` | Reviews the source with the host's diagnostics and evidence-backed findings. |
| `/doctor [prompt-audit [path]]` | `pomp-doctor` | Runs a read-only environment, rules, skills, teams, and knowledge checkup, or with `prompt-audit [path]` audits instruction prompts with the active model without editing files. |
| `/max [model]` | `pomp-max` | Chooses an authenticated model with at least a one-million-token context. |
| `/rules` | `pomp-rules` | Shows pinned and automatic rules and their diagnostics. |
| `/resources` | `pomp-resources` | Lists the `.pomp` skills, commands and agent recipes. |
| `/guard` | `pomp-guard` | Shows the pre-edit guard mode and the files with unsaved Visual Studio changes. |
| `/vs-status` | `pomp-context` | Shows the Visual Studio connection: host, solution, unsaved files, and how many of the offered VS tools this conversation can call (an agent tab has its role's tools only). |
| `/skill NAME`, `/command NAME`, `/recipe NAME` | `pomp-skill`, `pomp-command`, `pomp-recipe` | Load a `.pomp/skills`, `.pomp/commands` or `.pomp/agents` Markdown resource into the conversation. |

- `/goal` is the page's command; the host never receives it as text.
- `/review` is not terminal-UI-only.
  - omp's custom `/review` runs a local review in headless text mode.
  - It also accepts a GitHub PR URL or `pr://owner/repo/N`, and an optional review focus.
- When the engine advertises a non-builtin command of the same name, that command wins over the host's `/review` mapping.
  Examples: `file`, `custom`, `mcp_prompt`, another extension.
- For `builtin` entries, the POMP counterpart wins.
- A short name the user defined is kept; the POMP counterpart is then not listed under that name.
- The registered names, such as `/pomp-review`, keep working when typed, and are not listed.
- POMP's plumbing commands are never listed; typing them still sends them.
  They include `pomp-tools`, `pomp-inline`, `pomp-stop`, `pomp-feedback-guard`, `pomp-relay`, `pomp-team` and `pomp-plan-note`.
- `/pomp-compact` no longer exists.
  - The engine's `compact` is dispatchable over RPC.
  - POMP's compaction hook (`session.compacting`) already adds the Visual Studio facts to every compaction.
  - So the page's `/compact [instructions]` (`session/history` `compact`) is the one command.
  - A typed `/pomp-compact` with arguments runs it.

### Mapping at send

- `chat/send` carries the text exactly as typed; the transcript and its replay show `/plan ship it`. For a registered action the page also sends `expectedCommand` (its engine name). The host verifies it at dispatch, including after queueing: removal or a changed target is an error, not a model prompt.
- Registered commands run in the current tab's engine, including on a team tab. They are not delegated as tasks to team members or forwarded to another conversation or running subagent.
- Only the prompt that goes to the engine is rewritten, by the host (`PompSession.ResolveSlashCommand`), when the text starts with `/name`:
  - A plain name of the table becomes its registered command only if that handler is loaded. A file, extension, custom or MCP command with the same plain name takes precedence.
  - A plain skill name becomes `/skill:name` when the engine lists `skill:name` and no real command has that plain name.
    A command always wins.
  - Known commands start at column zero on the RPC wire, with an ASCII space before arguments. Leading whitespace, a tab or a line break do not turn a command into an ordinary model request. Line breaks inside arguments are preserved.
  - Missing public actions, disabled skills, missing `/skill:name` entries, and namespaced commands shadowed by an RPC builtin refuse with a chat warning. Other unknown names, ordinary text and absolute paths keep their existing pass-through behavior.

### Refusals

- A slash command that cannot run now, or whose argument is missing, is not sent. The page adds a local `warning` notice to the
  chat and keeps the typed text in the input.
- A missing argument names the syntax: "목표가 비어 있어요. 사용법: /goal 목표" / "The goal is empty. Usage: /goal goal".
  The same goes for `/plan`, `/steer`, `/agent`, `/team` (also an unknown name) and `/rename`. Bare `/btw` opens an empty side panel.
- The other page refusals: `/new` or `/permissions` behind another session request; `/rename` and `/compact` behind
  another session request (see "Sessions"); `/computer` with the option off or while it cannot switch; a send that failed.
- POMP's engine commands refuse in the engine and tell it with a `notify` warning, which the host shows as a chat notice, in the
  POMP language: an empty `/plan` task, an empty or unknown `/skill`, `/command` or `/recipe` name.

### Skills in the palette

- Every `skill:<name>` row of the engine's list is listed as `/<name>` in the skills group, sorted by name.
- That covers built-in, user and project skills; the engine omits the ones switched off in Tools › 스킬.
- A skill the page knows to be switched off (`skills/state` rows with `enabled: false`) is not listed.
  This holds even before the engine's list catches up.
- A skill whose plain name a real command already has stays reachable as `/skill:<name>`, listed under that name.
- Native aliases and page aliases also reserve their spelling, so a skill called `stear` is listed as `/skill:stear`. Qualified skills such as `/skill:org/name` stay in the skills group. Tools inserts an explicit skill token inside surrounding prose; a short spelling there would be ordinary text.

## Plan-only turns

`/plan <task>` asks for a plan and changes nothing.
It is typed; the palette lists it when the engine lists `pomp-plan`.

**Flow**

- The host sends `/pomp-plan <task>`.
- The extension module `plan-guard.ts` arms its guard and sends the plan prompt.
- `/plan` without a task shows a chat warning, preserves the draft, and sends nothing. A same-named user command or skill follows its own argument rules.

**Allowed during that one run**

- Reading and searching: `read`, `glob`, `grep`, `find`, `ast_grep`, read-only `lsp` actions.
- The web: `web_search`, `fetch`.
- `todo`: the plan, which shows in Work › 진행, where the user edits and runs it.
- `ask`.
- The POMP host tools that only read: `read_buffer`, `search_codebase`, `build_codebase_context`, `review_source`, and the like.

**Refused**

- Every other `tool_call` is refused with a short reason.
- This includes edits, `bash`, `eval`, `task` (no subagent starts), MCP and extension tools.
- It also includes the host's edit, build, test, Git, debugger and terminal tools.

**Lifting the guard**

- Only these lift it: the end of the run, a new or switched session, or its two-hour age ceiling.
- The end of the run is an `agent_end` that is not followed by a continuation.
- Nothing the model can call or run lifts it.
- The model can put a turn it is already in under the same guard with the extension tool `enter_plan_only`.
  It takes no arguments ("just plan it").
- It is an engine-side filter, not an OS sandbox; the host's approvals and the project policy apply on top.

## Goal runs

A **goal run** (`/goal <text>`) is a separate chat request. Only explicit confirmation on the card authorizes the initial model call and up to six follow-ups, with an optional token budget. Ordinary chat and Persistent do not enable these follow-ups.

| type | direction | payload |
|---|---|---|
| `workspace/goal` | UI → host | `{ requestId, action: "start"\|"cancel", root?, sessionId?, text?, tokenBudget?, fromRequest? }` |
| `workspace/goalState` | host → UI | `{ requestId, ok, stage: "started"\|"cancelled"\|"refused", error? }` |
| `workspace/goalRequest` | host → UI | `{ requestId, root, sessionId, text, tokenBudget? }` |

**Budget and follow-ups**

- `tokenBudget` is an optional whole number from 10,000 to 50,000,000; digit strings with thousands commas are accepted. Invalid budgets are refused.
- Usage starts before the initial goal prompt. Finished assistant messages contribute `input + output + cacheWrite`, excluding cache reads; `totalTokens` is used when the provider supplies only that total. Subagent usage is not included.
- The runner checks once per second while a confirmed goal is pending or active. The six-follow-up cap and optional budget stop new dispatches, not an already-running turn.
- At idle after each turn, another prompt is allowed only for newly observed `todo` progress with unfinished work. No new progress or no remaining work ends the run.


**The goal card**

- Typing `/goal <text>` opens the **goal card** without invoking the native `goal` tool. Tools › Conversation settings only controls tool availability.
- `/goal` without text is an inline composer error.
- `/goal` in an agent or team tab is refused.
- The card is a request card at the end of the conversation.
- It holds the goal text (editable), a "토큰 예산" field, and the question "이 목표를 자동으로 이어서 실행할까요?".
- Buttons: 시작 / 취소.
- Enter starts, Esc cancels; Shift+Enter is a line break in the text.
- The keys act 0.5 s after the card appears.
- 시작 waits while a reply runs.
- Nothing is sent before the answer.

**`workspace/goal`**

- It answers the card.
- `start` runs on the chat command queue.
- `start` is refused with a reason (`workspace/goalState`) when:
  - the text is empty or over 16,000 characters;
  - the budget is wrong;
  - `root`/`sessionId` are not the current ones;
  - there is no workspace or conversation;
  - the conversation is busy: a reply, a pending question, unfinished terminal or agent work;
  - a goal is already starting or running.
- Otherwise the host registers the goal, with token baseline = now.
- The user sees `/goal <text>`. The host dispatches a chat prompt with the goal and the usual question and permission controls.
- The host answers `{ requestId, ok: true, stage: "started" }`.
- `cancel` only clears the card the model asked for (`fromRequest`).

**Cancellation**

- These cancel a goal that is still waiting or running:
  a manual chat message, Stop, a conversation switch, a new conversation, an engine restart.

**Host tool: `chat_sessions`**

- The model reads and messages other conversations of the workspace by the session id that the conversation list copies: `list`, `read`, `send`.
- `send` asks the user first and uses the relay: the other conversation answers in its own tab and its result comes back (`chat/relaySent`, `chat/relayResult`).
- Subagents cannot send.

**Model request: `request_goal_run`**

- The model can ask for a goal run with the host tool `request_goal_run` `{ goal, tokenBudget? }`.
- It posts `workspace/goalRequest`, which opens the very same card.
- The host keeps the request for a page that reloads, until it is answered.
- A request for another conversation is ignored.
- It returns "nothing has started" to the model.
- Only the user's `workspace/goal` `start` starts anything.
- Gates, like `present_case_feedback`:
  - exactly one running turn;
  - the epoch connection;
  - a ready conversation;
  - the engine's `pomp-feedback-guard`, which keeps subagents from calling it: `ctx.agent.kind` must be `main`;
  - an open chat window;
  - no goal starting.

## Composer predictions

| type | direction | payload |
|---|---|---|
| `composer/predict` | UI → host | `{ requestId, sessionId, text }` |
| `composer/prediction` | host → UI | `{ requestId, text?, error? }` |

- `text` of `composer/predict` is the whole draft, at most 4,000 characters.
- It is sent after typing pauses for 500 ms, while `host/hello.composerPredictions` is true.
- The answer `text` is a one-line continuation, at most 200 characters.
- `error` is a code the page ignores.
- The host runs at most one at a time for the current conversation; a newer request cancels the older.
- It runs through the editor-model mode `prompt`: 6 s, 48 tokens, reasoning off.
- The host never logs the draft.

**`permission/request.tasks`**

- It lists every assignment of a `task` tool approval: `agent` and the full `task` text.
- It is present when the host can match the approval to exactly one pending task call of that conversation.
- It is display only; the approve/deny path is unchanged.
- Without it, the page shows `message` as received.

## Word completion

Word completion has no messages of its own: the page completes words locally while `host/hello.wordCompletion` is true.

- Its words come from what the page already has:
  - the prompts sent in this workspace (page storage);
  - the current conversation's user and finished assistant messages;
  - attachment paths and tool `path`-like arguments in the conversation;
  - the paths and symbols of `workspace/files` answers (@mention lookups, the file picker).
- A word is a run of letters, marks, digits and `_` that starts with a letter; at most 20,000 are kept.
- Ranking: prefix match (any case), then frequency, words accepted with Tab, and recency.
- Accepted words are kept per workspace in the page storage key `pomp.wordCompletion:<workspace>`, at most 500.
- It never completes during IME composition, inside a `` ` `` code span, in an @mention or a leading `/command`, in a URL, or with text after the caret on the same line.
- While a word completion shows, Tab inserts it before a composer prediction, and Esc clears both.

## Sessions

`session/history` (UI → host) is answered by exactly one `session/historyState` with the same `requestId`.

- The host runs these requests one after another. The page sends one at a time, except that a `rename` or `compact` may follow
  pending read-only requests (`refresh`, `preview`, `messages`); behind any other pending request the page refuses it and says
  "Another request is being handled. Try again shortly." in the chat.

| action | fields | effect |
|---|---|---|
| `refresh` | | List only. |
| `switch` | `root`, `id` | `switch_session` to that entry, then the transcript is replayed. |
| `messages` | `sessionId`, `cursor?` | A page (40) of the current session's user/assistant texts. |
| `preview` | `id` | Read-only preview of any listed entry, without switching. |
| `rename` | `name`, `root?`, `id?`, `sessionId?` | Renames the current session (`set_session_name`) or a selected listed conversation (via its live tab or by updating its title slot on disk). |
| `delete` | `root`, `id`, `sessionId` | Recycles the selected listed file only if its session identity still matches. |
| `compact` | `instructions?` | omp `compact` of the current session. |

**`switch`**

- Selecting another conversation does not require the displayed one to be idle. An active turn, approval or background task stays with the engine that owns it.
- When omp cannot restore the saved model, the host sends the switch again with `provider`/`modelId` of the current model.
  omp 18.6.3 and later report this as `Could not restore model …`.
- The host then posts an info notice.
- Then the transcript is replayed.

**`preview`**

- The host reads that session file, with the same opaque `id` resolution as `switch`.
- At most 1 MiB is read.
- The answer is `preview: { id, messages: [{ role, text, truncated? }], truncated }`.
- It holds the first 20 user/assistant text messages, at most 2000 characters each.

**`rename`**

- `name` is 1..120 characters, with no control characters.
- Without `id`, it renames the current session; a failure is told in the chat, not in the status bar: the host posts a `warning` `chat/notice` "The conversation could not be
  renamed: reason"; the page's own checks (invalid name, no reply, no connection) are a local warning notice.
- With `root`, `id` and `sessionId` (from the conversation list row menu), the host verifies the workspace, listed identity and file header like `delete`, then renames through the active engine, through the live sibling tab owning that conversation, or by updating/prepending omp's fixed 256-byte title slot on disk. Failures show in the open conversation list.

**`delete`**

- The confirmation captures the selected row's opaque `id`, `sessionId` and workspace `root`, not its position or the current conversation.
- The host checks the workspace, listed identity and actual file header before changing sessions or recycling. Missing or changed identities are refused; refreshing the list never retargets a pending confirmation.
- It moves only that session file and its artifacts folder to the Recycle Bin, never permanently deletes them.
- Deleting noncurrent history leaves the active conversation unchanged. An empty, unnamed current conversation is kept as-is (the UI disables its delete action); no replacement session is created.
- Otherwise the current conversation is replaced by a new one first. The engine keeps its file open for appending, so the host reads the header with shared access and resolves the same selection again after leaving it, checking its identity and measuring the file again before recycling.
- A finished subagent stays live (idle) for follow-up messages and keeps its transcript in the artifacts folder open until the
  engine parks it (`task.agentIdleTtlMs`, 7 minutes by default). So that a conversation can be recycled right after it is left,
  the omp extension (`conversation-leave.ts`) parks the leaving conversation's idle subagents when the main conversation switches
  (new, fork, resume). Parked subagents are revived on demand when the user returns; running ones are not touched.
- A deletion that fails for any other reason than the checks above shows the generic error; the log keeps the cause
  (`Conversation deletion failed: …`).
- POMP's own per-session data is dropped: recent entry, knowledge selection, partner preference, queued items, run history.
- Refused: anything not in the listing, outside the engine sessions folder, or containing links.

**`compact`**

- Custom instructions are at most 2000 characters.
- omp sends no event for a compaction it was asked for, so the host tells the chat itself with `chat/notice`:
  - `info` "Compacting context" when it sends omp `compact`;
  - `info` "Context compacted: N → M tokens" when it is done (N is omp's `tokensBefore`, M the new `contextUsage.tokens`;
    without both only "Context compacted.");
  - `warning` "The context could not be compacted: reason" when it is refused or fails, e.g. while a reply runs, or omp's
    "Nothing to compact (session too small)".
- The `session/historyState` reply still carries `error`, but the page does not show it again. A missing reply (after 6 minutes)
  or a failed post is a local warning notice in the chat.
- `session/info` shows the new context usage. The `/context` breakdown measured before is dropped and measured again.

```
session/historyState: { requestId?, error?, root,
  current?: { sessionId, name? },
  entries: [{ id, sessionId?, title, name?, activityUtc?, modifiedUtc?, visitedUtc?, messageCount?, current?, partner? }],
  messages?, nextCursor?, totalMessages?, sessionId?,
  preview?: { id, messages: [{ role, text, truncated? }], truncated } }
```

**`entries`**

- They are this workspace's omp sessions and the Antigravity sessions known to POMP, newest first. Every conversation lists the same rows;
  an Antigravity row has an `acp:…` id, and `rename`, `delete` and `switch` follow the row's kind, not the conversation that asks.
- History orders conversations by `activityUtc` (last message, not last visit). For older hosts it uses `modifiedUtc`, never `visitedUtc`.
- There is no count limit.
- Rows that would take the message past the UI hub's size are left out and counted in `hidden`.
- They include the sessions POMP has seen.
- They also include the other `.jsonl` files in the folder of the current session file.
  omp keeps one folder per working directory.
- `title` is the session name, else the first user message (at most 120 characters; looked for in the first 1 MiB or so), else the Antigravity CLI's own title, else an empty string. The page labels an empty conversation with its short session ID; that label is never saved as a name.
- `id` is an opaque handle that only `switch` understands.
- The host resolves it to a file inside that folder or to a remembered session; it is never a path from the page.

## Workspace trust

omp (18.4.3 through 18.12.1) trusts every project. From the workspace it loads:

- settings that can auto-approve tools;
- MCP servers, started with the engine's environment;
- tool code;
- files that context files include with `@path`, even outside the workspace.

The full list is in docs/architecture.md "작업 영역 신뢰".

**Gate before start**

- Before starting omp, the host scans for these.
- The user trusts exactly one set per folder; `fingerprint` is computed over paths, contents and include targets.
- When some exist and the user has not trusted exactly that set for this folder, omp is not started.
- `workspace/trustState` then lists the files.
- `bridge/state` becomes `failed` with `reason: "workspaceTrustRequired"`; it is not retried.

**Card**

- The chat shows a card in place of the connection banner.
- It lists the files, each with *파일 열기*.
- *신뢰하고 시작* sends `workspace/trust` `trust` with the fingerprint shown.
- *시작 안 함* keeps the card; nothing is sent.
- Tools › 권한 › 신뢰한 저장소 uses the same `refresh`/`open`/`trust` commands to review and accept the current workspace configuration without leaving the tab.

**Changes and revocation**

- A changed set, such as from a git pull or an agent's edit, asks again on the next start.
- Tools › 권한 › 신뢰한 저장소 revokes trust.
- The trust list lives in POMP's data folder, never in the workspace.

## Engine setup (accounts / login / model / usage)

- A fresh install has no model provider: omp exits at start-up with "No models available" (omp 18.12: "No default model selected").
- The host does not retry that case: `bridge/state` goes straight to `failed` with `reason: "setupRequired"`.
- The page then shows the setup panel in place of the failure banner. The Remote tab stays usable (another PC's models).
- The same panel ("계정 · 모델") opens from the status bar at any time.
- The model and the thinking level are also switched from the composer.

### Sign-in without a terminal: the auth helper

omp can only start its RPC mode once a model is usable.
So sign-in, first run included, runs in a separate, short-lived **auth helper** omp process that the host owns:

```
omp --mode rpc --no-session --no-extensions --no-skills --no-rules -e <package>\extensions\provider-meta.ts --model pomp-setup/setup --api-key pomp-setup-placeholder
```

- `<package>` is the `omp-extension` folder. The environment has `POMP_HOST=1` and `POMP_SETUP_BASE_URL`.
- `provider-meta.ts` registers the placeholder model `pomp-setup/setup` at `POMP_SETUP_BASE_URL`, a closed loopback port, so the placeholder key reaches nobody.
- The helper never prompts a model.
- It shares the user's omp profile, so a credential it stores is the one the chat engine uses.
- It writes no session and no settings.
- It starts on demand: provider list, login.
- It exits after 2 idle minutes, on dispose, and before the engine is restarted after a first sign-in.

Helper RPC calls:

| call | result | use |
|---|---|---|
| `get_login_providers` | `{ providers: [{ id, name, available, authenticated }] }` | Provider list, about 80 providers. |
| `get_logout_accounts` | `{ accounts: [{ credentialId, label, detail?, type, active }] }` | Stored credentials of each authenticated native provider. |
| `login { providerId }` | Response when the sign-in finished or failed | Runs one sign-in (adds a distinct account without removing siblings). |
| `logout { providerId, credentialId }` | `{ remainingSource?, signOutError? }` | Removes a single stored credential row. |

**`get_login_providers`**

- Some sign-in methods store their credential under another provider (omp 18.8 `storeCredentialsAs`).
  Examples: `openai-codex-device` → `openai-codex`, `zai-coding-plan` → `zai`,
  `devin-cli` / `devin-windsurf` → `devin` (added in omp 18.17), and `anthropic-long-lived` → `anthropic` (omp 19.2).
- Such a method stays in `providers`, but the host always sends it as `authenticated: false`.
- Reason: omp answers it from the other provider's stored credential and names no target.
  It would otherwise read as a second account of the same sign-in.
- The host adds `kind` to every entry: `"apiKey"` for an entry omp signs in to with nothing but a pasted API key
  (auth rule `login "api-key"`), `"signIn"` for the rest (also for an entry the engine's rules do not know, such as an extension's).
  The page offers `apiKey` entries with the API keys and shows only `signIn` entries as sign-in tiles.
  An `apiKey` entry that is a model server the user runs (the engine's endpoint types: LiteLLM, llama.cpp, LM Studio, Ollama, vLLM)
  is in neither list: a key alone does not connect it, and the local model server form takes its address.
- A usable `/pomp-provider-meta` reply from the installed omp replaces the previous catalog, including sign-in aliases and key entries.
  Until then the host uses the last saved catalog, or the embedded `OmpProviderDefaults.json` snapshot on first use.

**`login { providerId }`**

While it runs, omp sends `extension_ui_request`s:

| request | fields | host handling |
|---|---|---|
| `open_url` | `url`, `launchUrl?`, `instructions?` | Opens `launchUrl ?? url` in the default browser, http/https only; shown in `login`. |
| `notify` | progress text | Shown as progress. |
| `input` | `title`, `placeholder` | Shown as `login.prompt`; answered with `answerPrompt`. |

- An `input` example: "paste the authorization code".
- `login` for `antigravity-acp` connects the official CLI and discovers its models without opening a tab. No credential, code or callback URL crosses the UI protocol. `setup/state.login` reports progress and the provider's `authenticated` flag records a successful connection in this window. `setModel` and `setThinking` use the ordinary picker commands and preserve the current conversation. With no configured native model the CLI can start the uninitialized conversation.
- A role model `antigravity-acp/<id>` and Ultra worker `model:antigravity-acp/<id>` or `agent:<role>` select an external task worker, not an inference endpoint. Task progress, approvals, cancellation and results use the owning conversation. Selecting a worker does not select a different chat model.
- A provider that needs a secret typed in a terminal answers with an error.
- The page then offers `loginConsole`, the old console sign-in.

### `setup/state` (host → UI)

- Posted after `ui/ready`, after every change, and once per `setup/command`.
- The per-command post carries that command's `requestId`; `error` says why that command failed.
- All fields except `requestId`/`error` are the full current state.

```
{ requestId?, error?,
  providers?: [{ id, name, kind: "apiKey"|"signIn", authenticated, available,
                 accounts?: [{ credentialId, label, detail?, type: "oauth"|"api_key", active }] }], providersError?,   // from the auth helper (listProviders)
  login: { state: "idle"|"running"|"succeeded"|"failed", provider?, message?,
           url?, instructions?,                       // open_url of the running sign-in (already opened in the browser)
           progress?,                                 // latest notify text
           prompt?: { id, message, placeholder? } },
  apiKeyProviders: [{ id, label, envVar }],  // providers the installed engine can use with a saved key
  keys: [{ id, provider, envVar, savedUtc, label?, active }], // saved keys; the key itself never leaves the host
  models?: [{ provider, id, name?, thinkingLevels?: string[] }], modelsError?, currentModel?: { provider, id },
  thinkingLevels?: string[], currentThinking?, // get_available_thinking_levels for the current model; session level
  usage?: { fetchedAt, revision?, reports: [UsageReport], unreportedProviders?: [providerId], reauthProviders?: [providerId], error? },
  usageLoading?: boolean,
  editorModel: { choice: "auto"|"chat"|"model",
                 model?: { provider, id },
                 effective?: { provider, id, name? },
                 resolving?: true, error? },
  modelRoles?: { [role in "smol"|"slow"|"task"|"plan"|"commit"|"vision"]:
                 { choice: "auto"|"model",
                   model?: { provider, id },
                   effective?: { provider, id, name? },
                   resolving?: true, error? } },
  localServers: [{ id, name, address, api, hasKey, savedUtc, shared?, status?, statusDetail? }],
  localServerSyncPending?: true,
  modelShare?: ModelShare,
  restartRecommended? }

ModelShare = { state: "off"|"starting"|"on"|"failed", error, address, port,
  addresses: [{ address, name }],   // up IPv4 addresses of this PC; 127.0.0.1 ("This PC only") last
  models,                           // models the gateway serves while "on", else null
  code: { code, expiresUtc } | null, // the one-time connection code while it is valid
  clients: [{ name, createdUtc }] }  // connected PCs (never their tokens)

UsageReport = { provider, account?, org?, accountId?, credentialId?, credentialIds?, plan?, fetchedAt?,
  limits: [{ label, window?, resetsAt?, resetLabel?,
             usedFraction?, used?, limit?, remaining?, unlimited?, retryAfter?, unit?,
             status: "ok"|"warning"|"exhausted"|"unknown",
             shared?, tier?, modelId? }] }
```

**Field notes**

| field | meaning |
|---|---|
| `providers`, `providersError` | From the auth helper, filled by `listProviders`. |
| `login.url`, `login.instructions` | `open_url` of the running sign-in, already opened in the browser. |
| `login.progress` | Latest `notify` text. |
| `login.prompt` | The sign-in waits for this input. |
| `apiKeyProviders` | Supported built-in entries, then additional key-only services from the running omp catalog. The engine supplies the environment variable for each key. Older catalogs without that mapping keep the built-in defaults. |
| `keys` | Saved keys for currently supported providers. Hidden keys stay in storage. The key itself never leaves the host. |
| `models[].thinkingLevels` | Explicit levels offered by that worker model, as the engine lists them once it is chosen: `off` only for a model that can switch its thinking off. Empty for models without controllable effort; absent when unknown. |
| `thinkingLevels` | `get_available_thinking_levels` for the current model. |
| `currentThinking` | The session's thinking level. |
| `localServers` | Saved model servers, never the key. `api`: the format requests to it go out in (`openai-completions`, `openai-responses` or `anthropic-messages`). `shared`: saved by connecting to another PC's model sharing (a pinned certificate). `status`: live reachability in the running engine (`"online"`, `"offline"`, or `"restartRequired"` for a server added/changed after launch); absent before probed. `statusDetail`: short localized reason when `"offline"`. |
| `modelShare` | This PC's model sharing; absent when the host does not offer it. |
| `localServerSyncPending` | A non-shared local server change was saved but this engine has not acknowledged it yet. Show the pending badge on non-shared server rows, or in the section header when none are shown. Refresh retries the saved change, not the write. |
| `restartRecommended` | Credentials changed (in any chat tab) after the selected tab's running engine started, so it does not offer them yet. |

- Model lists show a provider `id` of a local server by its `name`.

**`editorModel` and `modelRoles`**

- `editorModel`: the helper model ("보조 모델"), separate from the chat model. It serves completions, ask edits, captions, knowledge conversion and composer predictions.
- `modelRoles`: omp chat model roles (`smol`, `slow`, `task`, `plan`, `commit`, `vision`) configured in Accounts > Model selection ("모델 선택"). Non-auto roles are written to each running engine's `pomp-overlay-*.yml` (`modelRoles`) and reloaded live without restarting omp.
- `model` applies to choice `"model"`.
  For `editorModel`, its `provider` is `""` for a value typed in Tools > Options without a provider.
- `effective` is what the engine resolved the choice/role to (`resolveEditorModel` batch resolution).
- `effective` is dropped when the engine restarts or the chat model changes.
  The host re-resolves it if it was known.

**`UsageReport`**

- `account`: an email or account id label.
- `fetchedAt`: this provider's own observation time, when known. A reset that was already past at observation does not override the provider's measured value.
- `plan`: the subscription plan when omp names it, e.g. Codex `metadata.planType` `"prolite"`.
- `window`: e.g. `"5 Hour"`, `"7 Day"`.
- `resetsAt`: ISO 8601, UTC.
- `usedFraction`: 0..1, when known.
- `remaining` is an absolute balance in `unit`, not a fraction. Credit or USD balances may be negative. `unlimited: true` is an explicit provider statement, not the absence of a cap.
- `resetLabel` distinguishes partial replenishment (`tick`, `regen`) or expiry (`expires`) from a full reset.
- `retryAfter: true` describes a recorded refusal or an unblocked sibling in the same credential pool. There is no numerical quota: `status` and `resetsAt` describe when a retry is possible.
- `usage.unreportedProviders` contains provider IDs, not account identities. A missing report is neither a zero balance nor proof that the provider cannot report quota.
- `usage.reauthProviders` is the subset with an OAuth usage refusal (401 or 403). Prompt for sign-in without hiding a second account's measured quota.
- `shared`, `tier`, `modelId` give the omp scope of a limit:
  - `shared`: shared by every model of the account.
  - `tier`: one model family, e.g. opus, sonnet, fable, spark.
  - `modelId`: one model id.
- The composer shows the shared limits plus the current model's own, as omp does; its tooltip shows all of them.

### `setup/command` actions (UI → host)

| action | fields | rule |
|---|---|---|
| `refresh` | | Re-posts `setup/state`. |
| `listProviders` | | Starts the auth helper if needed; fills `providers` or `providersError`. |
| `login` | `provider` | RPC sign-in through the auth helper; one at a time. |
| `answerPrompt` | `promptId`, `value?` | Answers `login.prompt`; ≤ 4096 characters. |
| `cancelLogin` | | Cancels the running sign-in. |
| `loginConsole` | `provider?` | Fallback: `omp login [provider]` in its own console window. |
| `saveKey` | `provider`, `key?`, `id?`, `label?` | Adds an encrypted API key, or updates the key with `id` (blank `key` keeps the secret; empty `label` clears it). |
| `activateKey` | `provider`, `id` | Switches which saved key for `provider` is passed as `envVar`. |
| `removeKey` | `provider`, `id?` | Deletes the saved key with `id` (omitting `id` only deletes when the provider has one key). |
| `saveLocalServer` | `id?`, `name`, `address`, `key?`, `api?` | Saves or replaces a user-run model server. |
| `removeLocalServer` | `id` | Deletes the saved server. |
| `shareEnable` | `enabled` | Turns model sharing on or off. |
| `shareConfigure` | `address`, `port` | Saves the address and port sharing listens on. |
| `shareNewCode` | | Replaces the connection code. |
| `shareRevoke` | `name` | Disconnects a connected PC. |
| `connectSharedModels` | `address`, `code` | Connects to another PC's model sharing and saves it as a model server. |
| `logout` | `provider`, `credentialId?` | With `credentialId`, signs out of that single stored account via RPC; without it, signs out of every sign-in omp stored for the provider. |
| `listModels` | | Saved model servers read again (see below), then `get_available_models` → `models` / `modelsError`. |
| `refreshModels` | | Refresh signed-in providers and saved servers in the running engine, then read `get_available_models`. Other chat tabs reload the shared catalog on their next listing. |
| `setModel` | `provider`, `modelId`, `sessionId?` | `set_model` for the indicated conversation. Reject if the conversation has changed. |
| `listThinking` | | `get_available_thinking_levels` → `thinkingLevels`. |
| `setThinking` | `level`, `sessionId?` | `set_thinking_level`; one of `thinkingLevels`. Same conversation check as `setModel`. |
| `setOrchestrator` | `sessionId`, `modelId`, `preset`, `custom`, `planner?`, `executor?` | ACP only. Both roles contain `{modelId,level}` from `orchestrator.choices`. The executor is the chat model. `custom:false` restores the CLI preset. |
| `setEditorModel` | `choice`, `provider?`, `modelId?` | Saves the helper model, then resolves all model selections. |
| `setModelRole` | `role`, `choice`, `provider?`, `modelId?` | Saves one omp model role (`smol`\|`slow`\|`task`\|`plan`\|`commit`\|`vision`), updates live overlays, then resolves all model selections. |
| `resolveEditorModel` | | Asks the engine which models the helper model and all omp model roles resolve to. |
| `listUsage` | | Returns `usage` for connected providers, including Antigravity ACP. |

**`login`**

- `provider` must match `[a-z0-9][a-z0-9.-]{0,63}`.
- Success → `login.state: "succeeded"`, and `providers` is refreshed.

**`answerPrompt`**

- An absent `value` cancels the prompt.

**`cancelLogin`**

- The helper process is ended.

**`loginConsole`**

- Exit code 0 → `succeeded`.

**`saveKey`**

- `provider` must be one of `apiKeyProviders`.
- `key`: 8..1024 printable characters without spaces.
- The key is encrypted for the current Windows user (DPAPI) under the POMP data folder.
- It is passed to every later omp start as `envVar`.

**`saveLocalServer`**

- Saves a model server the user runs.
- `api`: the format the server speaks, one of omp's ids: `openai-completions` (Chat Completions, the default), `openai-responses`
  or `anthropic-messages`. Another value is refused. A missing `api` keeps the saved format; a new server then gets the default.
  A server connected from another PC's model sharing stays `openai-completions`.
- With `id`, it replaces that server.
- `name`: 1..40 characters, unique, case-insensitive.
- `address`: an absolute http(s) URL without user information or spaces, ≤ 2,048 characters.
- `key`: optional, 8..1024 printable characters, encrypted like the API keys.
- An empty `key` keeps the saved one.
- Stored in `credentials\local-models.json` under the POMP data folder.
- Each server gets an id `local-<slug>` that never changes.
- Every later omp start gets the servers as `POMP_LOCAL_MODELS`: `[{ id, name, address, key?, api? }]`. `api` is present only when
  it is not `openai-completions`, and the file stores it the same way.
- `POMP_LOCAL_MODELS` is limited to 30,000 characters; saving more is refused.
- The POMP extension `local-models.ts` registers each server as provider `id`.
- Its models come from `<address>/models`, or `<address>/v1/models`, and are registered with the saved `api`. The key goes as
  `Authorization: Bearer`; an `anthropic-messages` list request also carries `anthropic-version: 2023-06-01`.
- omp sends turns to `<base>/chat/completions`, `<base>/responses` or `<base>/v1/messages` (`<base>` is the address that listed
  the models; for `anthropic-messages` omp takes a trailing `/v1` off first). To a custom `anthropic-messages` endpoint omp sends
  the request shape it uses for a Claude subscription sign-in (the `claude-cli` user agent, `anthropic-beta` flags, `?beta=true`,
  a billing header and identity line at the top of the system prompt, `_`-prefixed tool names); no extension setting changes that.
- Before every `listModels` the host has the engine read the servers again (`/pomp-local-models <request id>`, answered by a
  `pomp-local-models-result:` notification that never reaches the chat): an answering server's list replaces the old one, a silent
  one keeps it. Skipped while a reply runs. omp's own model cache is not used.
- The page asks for `listModels` on every open of a model picker while servers are saved, keeping the last list in view meanwhile.
- A shared row thinks with the efforts the sharing PC lists for it (`reasoning_efforts`, added to the list by that PC's POMP; empty: no thinking);
  a `provider/id` row without that list thinks like the model in omp's catalog. The efforts go as plain `reasoning_effort` values.
- Non-shared local model servers sync live into running engines over an authenticated `/pomp-local-models` command (bound to the per-launch `POMP_LOCAL_MODELS_TOKEN` HMAC) without setting `restartRecommended` or restarting the engine. Shared model servers (which pin certificates via `NODE_EXTRA_CA_CERTS`) still set `restartRecommended`.

**Model sharing** (`shareEnable`, `shareConfigure`, `shareNewCode`, `shareRevoke`)

- The PC with internet and sign-ins offers its omp sign-ins to PCs on the LAN. Design: `docs/architecture.md` "모델 공유".
- `shareEnable` saves the switch. On: `state` becomes `"starting"` at once and `"on"` or `"failed"` (with `error`) later, each
  change posted as a new `setup/state`.
- `shareConfigure`: `address` is an IPv4 address of this PC, `port` 1024..65535. Restarts sharing when it is on. Connected PCs
  saved the old address, so they connect again with a new code; a certificate that does not cover the new address is replaced.
- `code` is created when sharing starts with no connected PC and by `shareNewCode` (only while `"on"`). It works once, for 10
  minutes; five wrong attempts end it.
- `shareRevoke`: the PC's token is refused within 10 s (the gateway re-reads its clients every 10 s).
- Not queued behind the other setup commands; the sharing service serializes them itself.

**`connectSharedModels`**

- `address`: `host[:port]`, an IPv4 address or a DNS name; port 47611 when omitted.
- `code`: the 24 letters and digits of the sharing PC's code (case and `-` ignored). It is a secret: never logged or posted back.
- The host connects over TLS, checks that the certificate matches the code's fingerprint before sending anything, and registers.
  It answers once the sharing PC admits the new token (≤ 30 s).
- Success saves a model server `https://<address>/v1` with the issued token (encrypted like the keys) and the certificate; the
  engine restart follows `saveLocalServer` (at once when no engine runs, else `restartRecommended`). The same address again replaces
  that server's token and certificate.
- Every omp start gets the certificates of shared servers through `NODE_EXTRA_CA_CERTS`
  (`credentials\local-models-ca.pem`); nothing is added to the Windows certificate store.
- Errors (wrong or used code, another certificate, nothing listening, timeout) come back as `error`.

**`logout`**

- With `credentialId`, the host runs RPC `logout { providerId, credentialId }` through the auth helper and removes only that account. Sibling accounts and their usage reports remain intact.
- Without `credentialId`, the host ends the auth helper and runs `omp auth-broker logout <provider>` (hidden, in POMP's own folder, with no saved keys in its environment, ≤ 20 s; only exit code 0 counts).
- Refused while a sign-in runs.
- The answer carries the re-read `providers` (including refreshed `accounts`).
- A provider still listed there is authenticated another way: POMP-saved API keys and environment variables stay.
- `restartRecommended` is set as for key changes.

**`listModels`, `refreshModels`, `listThinking`**

- Need a running engine. Model lists are bounded by the page's message size, not a fixed row count; `modelsError` reports omitted rows.
- The model picker's refresh and the account refresh both request live discovery, even without saved servers. Normal opens reuse the list.
  Sign-in and changes from another tab reuse fresh discovery results. A failed refresh keeps the previous list and reports `modelsError`.
- Live refresh needs the POMP extension and an idle conversation. It does not start a model turn or switch the selected model.

**`setModel`**

- `session/info` reports the new model.
- The choice applies to the current session. It does not overwrite the configured default.

**`setEditorModel`**

- `choice`: `auto` | `chat` | `model`.
- Saves the options value "보조 모델" / "Helper model": empty, `@chat` or `provider/id`.
- `auto` = omp's fast model `@smol`: the configured `smol` role, else omp's built-in priority list.

**`setModelRole`**

- `role`: `smol` | `slow` | `task` | `plan` | `commit` | `vision`.
- `choice`: `auto` | `model`.
- Saves the corresponding VS option (`ModelRoleSmol`, `ModelRoleSlow`, `ModelRoleTask`, `ModelRolePlan`, `ModelRoleCommit`, `ModelRoleVision`) and immediately rewrites `pomp-overlay-*.yml` across all running conversation tabs.

**`resolveEditorModel`**

- Uses the POMP extension's `/pomp-inline` in mode `resolve` (with batch `specs` for `editor` + all 6 roles); no model is called.
- Result: `editorModel.effective` / `editorModel.error` and `modelRoles[role].effective` / `modelRoles[role].error`.

**`listUsage`**

- Runs hidden, ≤ 45 s; asks each signed-in provider for its limits. Native subscriptions use `omp usage --json`. A connected Antigravity CLI contributes `antigravity-acp` via `agy usage --json`. Its `acp-gemini` and `acp-3p` tiers identify shared Gemini and Claude/GPT limits; a missing CLI report does not remove native subscriptions.
- `usageLoading` is set while it runs. Its command acknowledgement can still contain the previous report. `usage.revision` advances when a lookup finishes (including on error), even when the provider returns the same `fetchedAt`.
- The chat meter and Accounts share an automatic lookup limit of once a minute per conversation, except for a new limit window or a newly connected CLI. Activating a different agent with no cached report starts its own lookup, even on the same provider. Manual refresh bypasses the time limit.

**After a credential change**

- After a successful sign-in or `saveKey` while the engine is not running, the host restarts it by itself.
- While the engine runs, the host re-reads `get_available_models`.
- When the new provider's models are listed, the change is live; no restart.
- Otherwise the state carries `restartRecommended: true` and the page offers *Restart* (`bridge/restart`).
- Every chat tab runs its own engine from the same credentials. A change made in one tab also reaches the others: an idle one
  restarts at once by itself (its conversation is restored), a busy one after its run ends or once another tab is selected. A tab
  still running an older engine when selected carries `restartRecommended: true` in its own state.

**Account screen labels**

- The **보조 모델** choice offers **빠른 모델 / 채팅 모델과 같게 / 모델 직접 선택**: fast model, same as chat model, pick a model.
- A picked model shows the model name with the provider display name below it.
- `provider` and `modelId` are protocol identifiers.
- The picker's hover title keeps the same identifiers as the chat model picker.
- Usage windows are **5시간 / 주간**: 5 hours and weekly. Windows that are not reported are hidden.
- The options page is **일반 / General**; category and setting names follow the POMP language.

## Request cards (design: 권한 카드)

**Placement**

- A pending `permission/request` or `dialog/request` is a card at the end of the transcript, where the conversation is.
- It is never a modal overlay.
- Only the oldest pending request is active; the counter "2 / 3" shows the rest.
- The transcript, the composer and the other tabs stay usable.
- The chat tab shows a dot while a request waits and another tab is active.
- After the answer, a dismiss or a timeout, the card stays as a one-line record: title and outcome.
- Outcomes: 허용함 / 거부함 / 항상 허용함 / 이 대화에서 허용함 / 만료됨 / 취소함 / 답변함.
- A host dismiss without an answer shows 처리됨.

**Keyboard**

- With the focus inside the card, `Enter` = the primary answer: allow once, confirm, or the highlighted option.
- `Esc` = deny or cancel.
- In the deny-note field, `Enter` denies with the note.
- `Enter` counts only while the card is on screen.
  A card below the fold, after the user scrolled up, takes no focus and ignores Enter.
- The chords `shortcuts.allow` and `shortcuts.deny` of `host/hello` answer the active card from anywhere on the page.
- Their defaults are `Alt+A` / `Alt+D`, set in Tools > Options > Pomp > General > Shortcuts.
- A page chord other than `send` holds Ctrl or Alt, or is an F key.
- The host and the page replace anything else, e.g. `Enter`, `A`, `Shift+D`, with the default; so typing never answers a card.
- Nothing answers during IME composition, on key repeat, or within 500 ms of the card appearing (arming).
- The card takes the focus on arrival unless the user is typing an unsent message.
- The focus returns afterwards.

**Buttons**

| button | answer | meaning |
|---|---|---|
| **허용** | `allow` | This call only. |
| **거부** | `deny` | Deny. |
| **항상 허용** | `alwaysAllow` | Persisted; the options page can revoke it. |
| secondary action | `allowForSession` | Allow for the session. |

- An optional note is sent with `deny` for host tools.
- For `source: "ompApproval"` the note field is hidden; omp has no channel for it.
- `canRemember: false` marks omp prompts that omp shows regardless of rules.
  These are a `Reason:` line from the tool's own policy, or a `Provider safety checks:` section from the model provider.
- With `canRemember: false`, offer only *allow once* and *deny*; the page shows no note about it.
- Session grants last for one omp process.
- They are cleared on reconnect/restart and on `session/new`.

**Content**

- Show `title`, `toolName`, `target` and `message`.
- `message` is monospace and preserves line breaks.
- For omp approvals, `message` is omp's own prompt text, such as `Allow tool: bash` followed by the command.
- A host tool's `message` holds the operation details: command, timeout, files.
  It holds at most one consequence sentence.
- When `diff` is present, render it with the Diff view: unified diff, inline mode first, side-by-side later.
- For `edit_buffer_hashline`, `diff` is the complete, exact change that will be applied; never truncated.
- That tool refuses a patch whose diff exceeds 180,000 characters.

**Replies**

- A reply is removed from the page only after it was handed to the host.
- Failure cases: the host is unavailable, posting throws, or the reply is too large.
- The page checks the UTF-8 envelope and the encoded omp reply for size.
- On failure the card stays with an inline error and keeps the user's input.
- It can be retried or cancelled; nothing is truncated silently.
- The same applies to `dialog/respond`.
- `timeoutMs` → a visible countdown.
- When it expires, the host resolves the request itself and sends `permission/dismiss`.
- While a request is pending, the composer stays usable, so the user can type a follow-up.
- *Send* is disabled meanwhile.
- A new conversation or a session switch can be requested while a card waits, but the host does not apply it until the request is answered.

**Forms (`dialog/request` with `method: "form"`)**

- The `ask` tool sends one request with its whole HTML `<form>` in `html`; the page shows it as one card.
- The page parses `html` with `DOMParser` into a field model and draws its own controls from that model.
  The HTML is never inserted: scripts, styles, event handlers, links, frames and the form's own buttons have no effect.
- Context is drawn from paragraphs, headings, lists, tables and preformatted text. Pictures are `<img>` with a `data:image/` or http(s) source and inline `<svg>` (drawn as an image).
  Any other source shows the `alt` text, and so does a picture that does not load; the page's `img-src` policy allows `'self'` and `data:` only, so an http(s) picture shows its `alt` text.
- `data` follows omp's RPC specification ("Extension UI Sub-Protocol"):
  a radio group, a single `<select>` or a lone checkbox gives one option value and is left out when nothing is chosen;
  a checkbox group or `<select multiple>` of two or more options gives an array; a text field gives a string, `number`/`range` a number;
  hidden inputs keep their own values; each `<booldeck>` card gives `true` or `false` under its name, and a skipped card is left out.
- Radio and checkbox groups of two or more options get a free-text **기타 / Other** answer, unless an option is already labelled `Other`.
  The typed text is the radio group's value, or one more entry of the checkbox group's array.
- Preselected options and prefilled values (`checked`, `selected`, `value`) are the starting answers.
- Submit is refused while a field breaks `required`, `min`/`max`, `minlength`/`maxlength`, `email`, `url` or `pattern`: omp fails the whole `ask` call on such data.
  The reason is shown under each field, and the first such field takes the focus.
- Keys: `Enter` in a one-line field and `Ctrl+Enter` anywhere submit; `Enter` in a multi-line field is a line break; `Enter` on an option picks it; `Esc` cancels.
- Cancel answers `cancelled: true`: omp ends the `ask` call and stops the turn. After a timeout omp continues with the form's preselected values.
- Answers typed so far are kept while an approval card takes the form's place.
- An `extension_ui_request` method the host has no dialog for is answered with `cancelled: true` at once, so omp never waits on it.

## Theme variables (`theme/changed.colors`)

| group | variables |
|---|---|
| base | `--pomp-bg`, `--pomp-fg`, `--pomp-muted-fg`, `--pomp-border`, `--pomp-panel-bg` |
| input | `--pomp-input-bg`, `--pomp-input-fg`, `--pomp-input-border`, `--pomp-focus-border` |
| button | `--pomp-button-bg`, `--pomp-button-fg`, `--pomp-button-hover-bg`, `--pomp-button-secondary-bg`, `--pomp-button-secondary-fg` |
| status | `--pomp-link`, `--pomp-accent`, `--pomp-error`, `--pomp-warning`, `--pomp-success` |
| other | `--pomp-code-bg`, `--pomp-selection-bg`, `--pomp-scrollbar`, `--pomp-diff-add-bg`, `--pomp-diff-del-bg` |

- The page must define sensible dark defaults for all of them in CSS.
- So it renders before the first `theme/changed`.

## Keyboard (design: 포커스 정책)

**Composer**

- `Esc` inside the tool window returns focus to the composer.
- `Enter` sends, `Shift+Enter` inserts a newline and `Ctrl+Enter` steers like `/steer` (`host/hello.shortcuts.send` = `Enter`).
- With `Ctrl+Enter`, only Ctrl+Enter sends and Enter inserts a newline.
- While busy, the Send button becomes Stop. New chat and conversation navigation remain available, but a requested switch waits for the current reply to finish.
- Busy means a turn of this page is open or `session/info.isStreaming`.

**Page chords**

The page's own chords come from `host/hello.shortcuts`, set in Tools > Options > Pomp > General > Shortcuts:

| chord | default |
|---|---|
| One-message send-target picker | `Ctrl+Alt+T` |
| Permission-mode picker | none |
| Allow / deny of the active request card | `Alt+A` / `Alt+D` |
| `liveFollow` | `Alt+L` |
| `liveBookmarks` | `Alt+K` |

- A chord is Ctrl/Alt/Shift plus one key.
- None of them acts during IME composition, on repeat, or with AltGraph.
- The Live/bookmark icons' tooltips and accessible names are just their names.
- The current chord is in `aria-keyshortcuts`.
- `liveFollow` and `liveBookmarks` send only `ui/editorFollow`, never a model prompt.
- Clicking either icon or invoking either chord from chat focuses the composer.
- Other editable fields keep their keyboard.
- The matching global VS commands are `Pomp.ToggleLiveFollow` and `Pomp.ToggleLiveBookmarks`.
- They apply the same persisted settings without opening chat or moving editor focus.

**Focus toggle**

- Focus toggling between the editor and the tool window is the VS command `Pomp.ToggleFocus`: default `Alt+J`, global.
- Its key and the keys of the other POMP commands are set in Tools > Options > Pomp > General > Shortcuts.
- They are applied to the IDE key bindings.
- Inside the page the same chord arrives as `host/hello.shortcuts.toggleFocus`; the page then sends `ui/toggleFocus`.
- Reason: WebView2 keeps keystrokes from reaching VS.
- Visual Studio's own keys (F5, Ctrl+F5, Ctrl+Shift+B) reach VS through `ui/vsKey`.
- When a build or run started while the chat had the focus ends, the VS host puts the focus back into the page's field that had it (Visual Studio activates the code editor on leaving debugging). It does not when the user moved the focus meanwhile (see docs/architecture.md).

**Editor commands**

| command | chord | scope |
|---|---|---|
| Editor prompt (`Pomp.InlineEdit`) | `Alt+M` | Text Editor |
| Explain | `Shift+Alt+E` | Text Editor |
| Review | `Shift+Alt+R` | Text Editor |
| Fix | `Shift+Alt+F` | Text Editor |
| Tests | `Shift+Alt+U` | Text Editor |
| Add file | `Shift+Alt+I` | Text Editor |
| Add to knowledge | `Alt+/` | Text Editor |
| Open the chat | `Shift+Alt+Q` | global |
| New conversation | `Shift+Alt+N` | global |

- All are single-stroke chords, every one changeable in the same options page.

## Work views and code checks

**Work tabs**

- The Work views are **워크플로 · 코드 점검 · 자동화**: Workflows, Code check and Automation.
- Workflows shows isolated team results, each connected conversation's task plan (`workspace/agentPlan`) and reusable workflows (`agentHooks/command`).
- The interactive terminal card at the bottom shows only when both the option and engine support are present.
- An approved command job attaches to its tool card in the chat via `origin.sessionId` and `origin.toolCallId`.
- That card shows the job's status, output and cancel.

**Code check messages**

| type | payload | meaning |
|---|---|---|
| `workspace/problemsState` | `{ root, items, truncated, updatedUtc }` | Host → UI: combined problem list. |
| `workspace/problems` | `{ requestId, action: "refresh"\|"open"\|"dismiss", id? }` | UI → host: act on the list. |
| `workspace/problemsReply` | `{ requestId, ok, error? }` | Host → UI: answer to `workspace/problems`. |

Item fields: `{ id, source: "agent"|"compiler", severity: "error"|"warning", code, message, path, line, column?, project?, evidence?, reporter? }`.

- The list merges only agent findings and VS compiler errors/warnings; neither has a count limit.
- `evidence`: the code the finding quotes, up to 4,000 characters.
- `reporter`: the reporting agent, `main` for the base chat, or a role name.
- The POMP extension tells the host the reporter with a hidden notice `pomp-review-reporter:` on each `report_review_findings` call.
- When the merged list exceeds one page message (1.75 MiB), only its first part is sent and `truncated` is true.
- `dismiss` removes agent items only.

**Code check screen**

- Filters: **전체 / 오류 / 경고 / 에이전트**: all, errors, warnings, agent.
- It offers selection, **코드 열기** (open code), **삭제** (delete) for agent items, and refresh.
- **에이전트에게 해결 요청** (ask the agent to fix) puts up to 50 selected items in one `chat/send`.
- The whole request is limited to 12,000 characters.
- It goes to the current send target.
- Editor context, attachments and the basket are not attached.

## Agents and teams

`agents/state` (host → UI) carries discoverable agent roles and teams across project, user, and bundled scopes:

```json
{
  "root": "C:/Project/repo",
  "roles": [
    {
      "name": "reviewer-strict",
      "title": "Strict Reviewer",
      "job": "Code review specialist",
      "description": "Reviews code changes for security, logic errors and edge cases.",
      "instructions": "...",
      "model": "openai-codex/gpt-6-luna",
      "thinkingLevel": "high",
      "tools": "readOnly",
      "scope": "project",
      "file": ".pomp/agents/reviewer-strict.md",
      "hash": "0123456789abcdef...",
      "editable": true,
      "error": null,
      "note": null
    }
  ],
  "teams": [
    {
      "id": "feature-dev",
      "title": "Feature Team",
      "goal": "Design, implement and test requested features",
      "members": ["architect", "implementer", "reviewer-strict"],
      "mode": "lead",
      "instructions": "Coordinate using agent://<id>.",
      "membersOnly": true,
      "scope": "project",
      "file": ".pomp/teams/feature-dev.json",
      "hash": "0123456789abcdef...",
      "missing": [],
      "error": null
    }
  ],
  "diagnostics": []
}
```

**Role fields**

| field | meaning |
|---|---|
| `error` | The file cannot be used, e.g. no frontmatter, no description, too large. Such a role is not a team member. |
| `note` | The role works in omp, but POMP lists it read-only. |
| `tools` | `all`, `readOnly` or `custom`. |
| `toolsPreset` | The name of the preset its tool list comes from, when this user has that preset. |

- `note` cases: multi-line YAML values, block lists, model lists that a rewrite would corrupt.
- `tools: all` means there is no `tools` key.
- `tools: readOnly` means exactly read, find, grep, glob, lsp, yield.
- `tools: custom` means anything else, including `tools: []`.
- `toolPresets: [{ name, tools, hash }]` next to `roles` lists the presets of `~/.pomp/tool-presets.json`.
- There is no rename. A role's name is its file name; a team's id is its file name.
- Teams carry `isolation` (boolean, default false).
  With it, a sequential team uses one isolated copy per run; other modes use one copy per member.
  Their changes come back as isolated results to review and apply; see "Isolated team runs".

**Nested subagents**

- The overlay writes `task.maxRecursionDepth: 1` in every approval mode: only the main agent spawns subagents.
- omp gives subagents no `task` tool. A spawn attempt from inside a subagent (eval `agent()`/`workpool()`) fails with omp's
  "Cannot spawn another agent at task depth 1; maximum depth is 1."
- The main agent's `task` approval is unchanged.

### `agents/command` (UI → host)

The UI sends `agents/command` to manage roles and teams. Each is answered by `agents/reply`.

| action | parameters | effect |
|---|---|---|
| `refresh` | | Republishes `agents/state`. |
| `builtinRole` | `name`, a bundled role | Answers the bundled role as the engine defines it. |
| `saveRole` | `scope`, `role`, `expectedHash?` | Creates or atomically updates a role. |
| `deleteRole` | `scope`, `name`, `expectedHash?` | Deletes a role file, or removes an active bundled role for this user. |
| `saveTeam` | `scope`, `team`, `expectedHash?` | Creates or atomically updates team JSON. |
| `deleteTeam` | `scope`, `name` or `id`, `expectedHash` | Deletes a team file. |
| `transcript` | `subagentId`, `sessionId?` | Queries a subagent transcript. |
| `previewTeamImport` | `text`, `scope` | Answers an import `preview`. |
| `importTeam` | `text`, `scope`, `previewHash` | Imports the roles and the team as new files. |
| `mainRole` | | Answers `main`, the base chat instructions. |
| `saveMain` | `scope`, `instructions`, `expectedHash?` | Writes that scope's `APPEND_SYSTEM.md`. |

**`builtinRole`**

- Answers `role: { description, instructions, model?, thinkingLevel?, tools }`.
- The bundled role is read once per engine with `omp agents unpack --dir <temp>`.
- This is the form's "edit" of a bundled role.

**`saveRole`**

- `scope` is `"project"` or `"user"`.
- `role.builtin: true` marks an edited bundled role.
- `expectedHash` is required when modifying an existing file.
- A new file for `builtin` starts from the engine's definition of that role.
- Frontmatter the form does not write, such as `output` and `spawns`, is kept.
- `tools: "custom"` keeps the role's tool list. This also applies when editing any existing file.
- `toolsPreset` takes the tools of that preset instead of `tools`. An unknown preset is refused. Without it the link is dropped, except that `tools: "custom"` keeps a link to a preset this user does not have.
- The file replaces the bundled role for the engine. Deleting it brings the bundled role back.
- Bundled names are allowed as role names. Only `main` and `sub` are reserved.

**`deleteRole`, `saveTeam`, `deleteTeam`**

- `deleteRole` and `deleteTeam` require `expectedHash` for files. `deleteRole` with `scope: "bundled"` removes an active bundled agent across the user's projects. It cannot target an overriding file, the base chat or an extension.
- `saveTeam` requires `expectedHash` when modifying an existing file.

**`transcript`**

- Queries via `get_subagent_messages`.
- Returns at most 40 text-only messages, each <= 4,000 chars, <= 64 KB total.
- Carries a `truncated` flag.

**`previewTeamImport`**

- Accepts `pomp-team-template` v1 JSON text, ≤ 256 KiB. It holds the team and user-defined member roles; bundled roles are referenced by name.
- Answers `preview: { hash, team: { id, title, mode, members, status }, roles: [{ name, title, status }], problems }`.
- `status` is `new`, `same` or `conflict`. Roles may also be `bundled` or `existing`.

**`importTeam`**

- Creates the new roles, then the team, only as new files.
- Refuses when the preview hash changed, a name conflicts, or `problems` is not empty.
- Removes the files it created when a later write fails.

**`mainRole` and `saveMain`**

- `mainRole` answers `main: { scope, project?: { exists, text, hash? }, user: { exists, text, hash? } }`.
- `saveMain` writes that scope's `APPEND_SYSTEM.md`. Blank text removes it.
- `saveMain` is refused when the file's hash is not `expectedHash`.

**Shared instructions**

- `agents/state` carries `main: { scope?, restartRequired }` for shared instructions only. Avatars and role-specific instructions belong to normal agent records, including `pomp`.
- The engine appends `APPEND_SYSTEM.md` to the chat agent's system prompt.
- Project file: `<root>/.omp/APPEND_SYSTEM.md`. The engine also reads `.claude`, `.codex`, `.gemini`.
- User file: `~/.omp/agent/APPEND_SYSTEM.md`. The project file is read before the user file.
- `scope` names the one the engine takes.
- The engine reads the file only when it starts.
- The host keeps what the file was at the last start, i.e. `Starting`.
- `restartRequired` is true while the engine runs with other instructions. `bridge/restart` applies them.

### Knowledge

One list per workspace, managed in Tools › Knowledge: the workspace's project knowledge and this PC's user knowledge together.
The role and team editors and the context basket read the same list.
Each knowledge item is a single Markdown file with a name, a color and one editable body.

| type | direction | meaning |
|---|---|---|
| `knowledge/state` | host → UI | The full knowledge list and selection. |
| `knowledge/draft` | host → UI | Code selected in the editor. |
| `knowledge/command` | UI → host | A knowledge change or query. |

#### `knowledge/state`

Payload: `{ requestId?, root, sessionId?, selected: string[], rules?: { id, name, selected }[], items: KnowledgeItem[], hidden?: number, autoContext?: { total: number, enabled: number, included: number, estimatedTokens: number }, migration?, summaryPlanId?, summaryJob?, created?, error? }`.

- `migration`: `{ planId?, project?: number, user?: number, blocked: ("project" | "user")[], share?, needsModel?, categories?: { id: string, count: number }[], progress?: { completed: number, total: number, failed: number, skipped: number, current?: string }, localPending?, running?, deferred?, error? }`. Only counts, category IDs, progress and readiness are exposed before consent, never previous-generation names, text, summaries or paths. `share` means previously local material will become shareable. `needsModel: false` indicates deterministic-only updates requiring no AI model. While `running` is true (or `summaryJob.status === "running"`), progress renders inside the locked startup update dialog (no separate chat-top banner) and the dialog cannot be dismissed. A blocked scope cannot receive new items or a scope move.
- `summaryPlanId`: opaque confirmation token for all eligible current knowledge, including hidden rows. Capture it when opening the full update dialog, not on submit. A changed target requires a new confirmation.
- `summaryJob`: `{ jobId, status: "running" | "paused" | "cancelled" | "completed", provider, modelId, thinkingLevel?, total, completed, failed, skipped, fileSteps?, large?, current?, error? }`. Job commands return without waiting for the entire batch. Later pushes report progress. Candidate-only knowledge is excluded. Empty knowledge stays skipped across retries; `large` counts input-limit failures already included in `failed`.
- `migration.progress.total` includes the pending model work. After handoff, `summaryJob` counters still cover only the knowledge targets. Add `fileSteps` (zero if absent) to both `completed + skipped` and `total` for overall progress. Failed targets remain outstanding. Only a successfully saved terminal result reaches 100%.
- Only a trusted workspace can activate an update. Converting saved knowledge requires a selected live model and optional `thinkingLevel`. The model returns exactly `mode` and `autoRetention`; it never writes body text. Credentials, preferences, candidates and internal settings are handled locally. A changed source invalidates consent. Ignore responses belonging to a different workspace.

- There is no count limit.
- Items that would pass one message, 1.75 MiB, are left out and counted in `hidden`.
- `autoContext` summarizes the Knowledge tab before per-conversation exclusions or additions. `total` counts all non-candidate project and user items. `enabled` counts those marked **Pinned** (`mode: "pinned"`, `default: true`), including empty items. `included` counts nonempty items that fit the ordinary conversation selection budget (20 items / 24,000 title and body characters).
- `estimatedTokens` is `ceil(UTF-8 byte length / 4)` for the one rendered `<pomp_knowledge>` block, including its headings, separators and wrapper; no included items means no block and zero tokens. It is an estimate, not a model tokenizer or billing result.
- This summary covers the host's entire list, even when some items are omitted from the payload. Tools › Knowledge shows it unchanged across search and pagination; if absent, it shows no estimate.
- `selected` lists the knowledge ids selected for the current conversation: every pinned knowledge it did not untick, then what it explicitly picked, then helper-model auto-selected knowledge (session-retained or active for the current turn).
- `select` stores explicit picks (`ids`), exclusions (`excluded`) and session-retained auto selections (`autoIds`) in `.pomp/local/knowledge-sessions.json`. Unticking an auto-selected item excludes it for the conversation. Unknown or deferred IDs are retained. Per-turn choices are never persisted. A rewind, retry or branch starts with a copy of the source conversation's current choice.
- `rules` lists the enabled rules (pinned or automatic, a project rule in place of the user's rule of the same name). `id` is `project:<name>` or `user:<name>`. `selected: false` means this conversation leaves the rule out. `selectRule` keeps that in `.pomp/local/rule-sessions.json`; a retry or branch continues it.
- Unasked pushes have no `requestId`.

`KnowledgeItem`:

```
{ id, name, color: "#rrggbb", scope: "project"|"user", revision, rowHash, createdAt, updatedAt,
  roles: string[], teams: string[], candidate: boolean, default: boolean, mode: "pinned"|"auto"|"manual", autoRetention: "session"|"turn",
  body: string, file?: string,
  anchors: [{ id, path, startLine, endLine, status: "current"|"moved"|"changed"|"missing" }],
  proposals: [{ id, text, anchor?: { path, startLine, endLine, status } }] }
```

- An item with pending proposals but no saved body is a candidate. The page lists it with its proposals, without mode, order, edit or delete controls.

#### `knowledge/draft`

Payload: `{ root, path, startLine, endLine, text }`.

- Sent from the editor's POMP ▸ Add to Knowledge. The menu has no list of knowledge.
- The page shows Tools › Knowledge with the add form holding the selected code.
- The person picks a knowledge by name or names a new one.
- The name picker shows up to 8 names containing the typed text.
- Existing matches show their scope. With several exact matches, choose one before saving. Only new names use `create`; an existing destination uses `append` with its ID, scope, revision, file hash and the original code location.
- `path` is workspace-relative. Lines are 1-based inclusive.
- A page that is not ready gets it at the end of its `ui/ready` snapshot, like `composer/prefill`.

#### `knowledge/command`

Payload: `{ requestId, root, action }` plus the action's fields.

- Each command is answered by one full `knowledge/state` with the same `requestId`.
- `root` must be the session's workspace.
- Single-item changes require the current `revision` and `expectedHash` from `item.rowHash`, so a direct editor change also invalidates stale commands. Assignment uses `expectedHashes` for the displayed checklist.
- Moves between Knowledge and Rules create the destination first. Keep the `created` receipt `{ root, scope, id, hash }` (rule name or knowledge ID and the new file's hash). If deletion fails, freeze the form and retry only deletion with the same receipt and original source hash. A missing or changed destination prevents deletion. Copies never delete the source.

| `action` | Fields | Effect |
|---|---|---|
| `refresh` | — | Current knowledge and pending update, if any. Explicit refresh in Tools › Knowledge reopens the update dialog whenever an updatable plan exists. |
| `migrate` | `planId`, for model work `provider`, `modelId`, optional `thinkingLevel` and `server` | Back up confirmed inputs, write current Markdown and convert saved items with the selected model. When credentials also need updating, apply local changes first and confirm the remaining plan against the refreshed catalog. |
| `deferMigration` | `planId` | Suppress this prompt for this run; clicking Refresh in Tools › Knowledge reopens it. |
| `reoptimize` | `planId` (the captured `summaryPlanId`), `provider`, `modelId`, optional `thinkingLevel`, `server?` | Start a separately confirmed AI format update batch of all current knowledge. |
| `cancelReoptimize` | `jobId` | Stop unfinished items, keeping completed results. |
| `retryReoptimize` | `jobId`, optional new model selection as for `migrate` | Resume only the original job's unfinished targets. |
| `create` | `knowledge: { name, color, scope, mode?, autoRetention?, body? }`, `anchor?: { path, startLine, endLine }`, `forMove?` | New knowledge (defaults to `mode: "auto"`, `autoRetention: "session"`). `forMove: true` returns `created` for a move from Rules. |
| `update` | `id`, `revision`, `expectedHash`, `knowledge: { name, color, scope, mode?, autoRetention?, body? }` | Save metadata and the entire Markdown body atomically. Omit `body` for metadata-only changes; `""` clears it. |
| `delete` | `id`, `revision`, `forRule?` | Removes the knowledge. A move to Rules also requires an unchanged rule and no pending proposals. |
| `setMode` | `id`, `revision`, `mode` | Sets the apply mode (`pinned`, `auto`, or `manual`). |
| `setDefault` | `id`, `revision`, `on` | Compatibility alias for `setMode` (`pinned` / `manual`). |
| `move` | `id`, `targetId`, `after` | Places a knowledge item immediately before or after another in this workspace’s display order. No content revision or conversation selection change. |
| `append` | `id`, `scope`, `revision`, `expectedHash`, `text`, `anchor?` | Append text or linked code to this document. |
| `acceptProposal` | `id`, `revision`, `expectedHash`, `proposalId` | Append the proposed text and remove the proposal. |
| `rejectProposal` | `id`, `revision`, `expectedHash`, `proposalId` | Remove only the proposal, deleting an empty candidate after its last proposal. |
| `assign` | `kind: "role"\|"team"`, `name`, `ids`, `visibleIds` | Change only the role or team assignments covered by the edit. |
| `select` | `ids` | Sets the selection of the current conversation. |
| `selectRule` | `id`, `on` | `on: false` leaves an enabled rule out of the current conversation, `on: true` takes it back in. The rule file and its mode do not change. |

- `create`: an existing name (case-insensitive) is an error, even if the item was omitted by the message-size limit.
- `update`: renaming onto another existing name is an error.
- `assign`: `visibleIds` is the set of eligible items being edited. `ids` is its checked subset. Other assignments (including hidden rows) are untouched.
- `migrate` and `reoptimize` require a live model pair (plus optional `thinkingLevel`). For a saved local or shared server also send `server: { address, api }` from the displayed setup, never its key. A changed endpoint or API requires a new job. `restartRecommended` blocks updates and retries.
- Model updates are bound to the approving conversation. Changing conversations invalidates the pending operation. An update that stops before publishing knowledge does not replace an earlier resumable job.

#### Limits and storage

- Name: 1–40 characters, no control characters.
- A new proposal or code selection is limited to 8,000 characters. Code selections span at most 200 lines.
- Markdown documents have no 8,000-character split. The total size per scope is limited to 4 MiB.
- `project`: `.pomp/knowledge/*.md` (shareable). Leases, backups, task records, `.pomp/local/knowledge-order.json` and `.pomp/local/knowledge-sessions.json` are local.
- `user`: `~/.pomp/knowledge/*.md` (`%USERPROFILE%`), available across projects. Leases and backups stay in the user profile.
- Readiness is structural, independent of any stored version number. Startup, refresh and read failures detect pending files. Only recognized knowledge content with intact approval boundaries is eligible for model conversion. Never reset an unreadable file.
- Local selection and order never require a model. Changing the provider, model or POMP version alone never triggers conversion.
- Changing scope acquires both leases and writes the destination first. Unknown IDs keep their order and selections while either scope is unavailable.
- Conflicting project/user IDs are withheld from context and block writes until recovered. A damaged scope is not overwritten; the healthy scope remains usable.
- General file tools cannot modify knowledge files, regardless of approval mode. Use `manage_knowledge` for requested changes and `propose_knowledge` for unapproved suggestions. Neither guesses between same-named items.

#### Content

- The edit dialog, chat, roles, teams and rule transfers use the same Markdown body. A changed revision or file hash rejects the whole edit.
- Code locations and pending proposals live in the same file's frontmatter. Only accepted text belongs to the body. Linked code appears once as a path and line range followed by a fenced block.
- Append skips an existing paragraph or the same code from the same path. Editing preserves intentional repetitions, Markdown indentation and hard breaks.
- Existing Markdown with saved-source markers opens without a model or rewrite. The next save writes one continuous body.

#### Anchors

When building the state, the host looks for the stored lines in the file.

- Files over 2 MiB count as `missing`.
- `current`: found at the stored range.
- `moved`: found exactly once elsewhere. The range is updated without a revision change.
- `changed`: only the first and last lines are found, in order.
- `missing`: otherwise.

#### Delivery to the model

All delivery is inside blocks marked as reference material.
These are not instructions that change tool permissions, approvals or host policy. Tags inside are neutralized.

- **Default knowledge** (`default: true`)
  - Ticked from the start in every conversation's basket; unticking it leaves it out of that conversation only.
  - Every subagent gets the defaults the conversation did not untick from `role-memory.json` `defaults` as its own `<pomp_knowledge>` block.
  - Limit: 20 items / 24,000 characters.
- **Selected knowledge of the conversation** (ticked defaults first)
  - Limit: 20 items / 24,000 characters.
  - Written to `POMP_STATE_DIR/session-knowledge.json` as `{ root, sessionId, items: [{ title, body }], rules?, excludedRules? }`.
  - The omp extension appends it to the main session's system prompt as `<pomp_knowledge>` when root and session match.
  - A resumed conversation keeps its choice, and a branched one takes over its source's. A new one starts with the defaults ticked.
- **Knowledge assigned to a team**
  - Limit: newest 10 / 12,000 characters.
  - Sent as a `<team_knowledge>` block appended to the messages the user sends to that team.
  - Restored transcripts hide the block.
- **Knowledge assigned to a role**
  - Limit: newest 10 / 8,000 characters per role.
  - Written to `POMP_STATE_DIR/role-memory.json` (`root`, `roles`, `defaults`). The title is the knowledge name.
  - The extension adds it to that role's subagent system prompt as `<role_memory>`.
- The main agent's system prompt names both knowledge files (`features-guidance`).

#### Host tools

- `propose_knowledge { tag, text }` adds a pending suggestion to the knowledge named `tag`.
- Without such a knowledge, it creates a new candidate project knowledge.
- Only the user accepts a candidate.
- It posts an unasked `knowledge/state`.
- `manage_knowledge` addresses one exact `tag` (case-insensitive). After approval `get` returns `id`, `revision`, `rowHash`, `scope`, a `body` page and `nextOffset`. Pass `offset: nextOffset` with the same tag, ID, revision and hash to continue. Never include proposals.
- `create` writes a new file. `add` appends Markdown and `edit` replaces the entire body. Both, like `rename` and `delete`, require the ID, revision and hash read for that tag. A stale request fails without overwriting changes.
- Writes are saved directly, not as candidates. Project edits use file-write approval; a user-scope change always requires a decision for that call. No operation selects the knowledge for the conversation or changes role/team assignments.

### Advisors

Agents › 조언자 manages the advisors of the engine's `WATCHDOG.yml`.

- Project file: `<VCS root or engine cwd>/WATCHDOG.yml`.
- User file: in the engine's agent directory.
- An existing `.yaml` is used as the engine would.
- The host reads, validates and writes the file itself with the engine's rules, then asks the engine to apply it.
- The engine extension `extensions/advisor.ts` turns the advisors on and off.

| type | direction | meaning |
|---|---|---|
| `advisors/state` | host → UI | Advisor status, files and roster. |
| `advisors/command` | UI → host | An advisor action. |
| `advisors/reply` | host → UI | The answer to one command. |
| `chat/advisorNotes` | host → UI | Advisor notes delivered to the chat agent. |

#### `advisors/state`

Payload:

```
{ supported, sessionId?, enabled, status,
  advisors: [{ name, model?, status, contextTokens?, contextWindow?, cost? }],
  files: [{ scope, path }], roster: [{ name, scope, enabled, model?, definition? }], rosterHidden?, updatedUtc }
```

- Posted whenever it changes. The `status` command asks for it.
- The host normalizes the top-level `status` and every `advisors[].status`.
- Allowed values: exactly `"off" | "no-model" | "active" | "paused" | "unknown"`.
- Engine mapping: running → active; no_model → no-model; disabled/stopped → off; idle/waiting/suspended → paused.
- Any other engine value → unknown.
- `roster` contains the effective advisors for the main conversation. A `bundled` row includes its `definition` for editing. Files are always `project` or `user`.
- `contextTokens`, `contextWindow` and `cost` are the figures the engine's advisor status reports. `cost` is in US dollars.
- The page shows them as context percent and spend.

#### `advisors/command` and `advisors/reply`

Command payload: `{ requestId, action, scope?, document?, baseHash?, path?, name?, on?, sessionId?, ids?: string[] }`.

Reply payload: `{ requestId, ok, error?, scope?, path?, exists?, hash?, document?, warnings?, applied?, active?, history?, truncated?, notes? }`.

| action | meaning |
|---|---|
| `load` | Returns the scope's `document` and its `hash`. |
| `save` | Writes `document` when `baseHash` still matches. |
| `enable` | Turns advisors on; remains for the whole conversation. |
| `disable` | Turns advisors off; remains for the whole conversation. |
| `status` | Asks for `advisors/state`. |
| `history` | Returns advisor notes and transcript. |
| `clearNotes` | Requires the displayed `sessionId` and selected `ids` (note `historyId` values). Returns remaining notes. The transcript and advisor settings are unchanged. |
| `open` | Opens one file in VS. |
| `select` | Turns one advisor on or off in this conversation. |
| `openHistory` | Exports an advisor transcript and opens it. |

**`load`**

`document` shape:

```
{ instructions?, maxNotesPerUpdate?,
  advisors: [{ name, enabled?, scope?: "main"|"subagent"|"all", includeReasoning?, model?, reviewMode?: "turn"|"agent-end", reviewInterval?,
               syncBacklog?: "off"|"1"|"3"|"5"|"strict", tools?: string[], instructions?, maxNotesPerUpdate? }] }
```

- `tools` absent means default tools. Empty means none.

**`save`**

- Writes only when `baseHash` still matches. Otherwise it is a conflict error, and the page offers reload.
- A saved file whose instructions pull in other files with `@` is stored but not applied.
- In that case the reply has `applied: false`, and the page shows "다음 대화부터 적용".

**`select { name, on }`**

- Turns one advisor on or off in this conversation only.
- The host keeps the conversation's choices: advisor slug → on, over the files' `enabled`.
- The host sends the engine extension `apply { choices, enabled }`.
- The extension applies the files' advisors with those choices via `applyAdvisorConfigs`. Files are untouched.
- The extension also sets the conversation's on/off.
- Turned on while the conversation runs none, only that advisor starts.
- With none left on, the conversation's advisors stop.
- Bundled advisors can be selected even when there are no files.
- Every other command carries the choices too, so a `save` re-applies the files with them.

**`enable` / `disable`**

- These remain for the whole conversation.

**`open`**

- Opens one exact `path` of the latest `files` snapshot in VS.

**`history { name? }`**

- `notes`: every note the advisors gave in this conversation, oldest first.
- Note shape: `[{ historyId, advisor, severity?: "nit"|"concern"|"blocker", note, at? }]`.
- Notes are read from the session's "advisor" custom messages.
- No count limit: the newest notes that fit 160 KiB are sent, 8,000 characters each.
- `history`: the engine's compact advisor transcript.
- With `name`, only that advisor's part is sent: its "### Advisor: name (…)" section.
- `history` is `null` when that advisor does not run.
- Only the newest part is sent, cut at a line start, at most 256 KiB of UTF-8. `truncated` says so.

**`openHistory { name }`**

- Writes that transcript to `<DataDirectory>/exports/advisor-<slug>-<time>.md` and opens it in VS.
- The newest ten exports are kept.
- It fails while that advisor does not run.

#### `chat/advisorNotes`

Payload: `{ notes: [{ advisor, severity?, note }] }`.

- Part of the transcript.
- Sent for each "advisor" custom message the engine delivers to the chat agent.
- Shown as one card and restored with the conversation.
- The host refreshes `advisors/state` after every run.

#### Built-in advisors and page behavior

- `Code Review` and `Test Coverage` are off until selected. Each reviews the end of an agent run.
- Files override built-ins by advisor slug; a project takes precedence over the user file. Editing a built-in saves a copy to the selected file. Deleting the override reveals the underlying entry.
- Each advisor row's switch, `select`, is the page's on/off control.
- An entry's `enabled: false` is edited as **일시 정지** in its form.
- Requests carry the session and a 15-second expiry, so a request queued past the host's timeout never runs.
- Advisor tools pass through the normal tool approvals.

### Event rules between agents and teams

| type | direction | meaning |
|---|---|---|
| `agentHooks/command` | UI → host | Lists, saves, deletes rules, sets `autoForward` or runs a rule now. |
| `agentHooks/state` | host → UI | Rules, forward state, log, the workspace's automation runs and the next scheduled runs. |

- `agentHooks/command` payload: `{ requestId, root, sessionId, action, id?, revision?, rule?, workflow?, enabled?, ids?: string[], eventIds?: string[] }`.
- `action` is `"refresh"|"save"|"delete"|"autoForward"|"runNow"|"clearRuns"|"saveWorkflow"|"deleteWorkflow"|"runWorkflow"`.
- `saveWorkflow` takes `workflow: { name, tasks: string[] }`. Updating, deleting and running a saved workflow require its `id` and current `revision`. A workflow referenced by any rule cannot be deleted.
- `runWorkflow` starts a separate conversation with the saved tasks as its initial plan. Saving alone never starts a run.
- `runNow` takes `id` and `revision`. It runs a `notify`, `prompt` or `workflow` rule once, whether or not it is enabled, without `autoForward`. A `forward` rule or a stale revision is refused in `error`.
- `clearRuns` requires both `ids` (finished workspace runs) and `eventIds` (rule firings in this conversation). An empty array selects nothing. `workspace/hooks` `{ action: "clear", root, sessionId, ids }` separately removes selected finished hook entries by their `history[].id`.
- `agentHooks/state` payload: `{ requestId, root, sessionId, autoForward, forwards, maxForwards, log: [{ id, at, rule, event, source, outcome }], rules, workflows?: [{ id, revision, name, tasks: string[] }], runs?, schedules?, error? }`.
- `runs`: the workspace's automation run history, newest first, at most 100: `[{ id, ruleId, rule, trigger: "schedule"|"catchup"|"manual"|"event", status, at, scheduledFor?, endedAt?, detail?, sessionId?, access?, tokens? }]`. It is kept in `.pomp/local/automation-runs.json`, the same for every conversation and window.
- `status` is `"starting"|"delivered"|"waiting"|"working"|"approval"|"done"|"failed"|"stopped"|"skipped"|"notified"`. `detail` holds the run's note (the missed slots of a catch-up) and its outcome (the start of the final answer, the error, the reason it was skipped or stopped).
- `access` is the run's access (`prompt` and `workflow` runs). `tokens` is the model tokens the run used, when known.
- `schedules`: `[{ id, next? }]` for each enabled `schedule` rule; `next` is the next run (UTC), absent when none is planned.
- `agentHooks/state` answers each command. It is also sent unsolicited after rules fire, whenever a run changes, and once about 15 seconds after the window starts (the Work badge counts runs that need the user without opening Automation).

**Rule shape**

```
{ name, enabled,
  event: "agent.completed"|"agent.failed"|"team.completed"|"team.failed"|"feedback.waiting"
       |"ide.saved"|"ide.build.succeeded"|"ide.build.failed"|"schedule"|"manual",
  sourceKind: "any"|"agent"|"team", sourceId?, glob?, schedule?,
  action: "notify"|"forward"|"prompt"|"workflow", workflowId?, targetKind?: "main"|"agent"|"team", targetId?, message,
  access?: "readOnly"|"mode", tokensPerRun?, tokensPerDay?, runsPerHour?, until?, notify?: "failure"|"always" }
```

- `schedule` (event `schedule` only): a 5-field cron expression `m h dom mon dow` in local time, or `once YYYY-MM-DDTHH:MM`. Fields take `*`, `*/n`, `a`, `a-b`, `a-b/n` and comma lists; day of week is 0–7 with 0 and 7 Sunday; when both day fields are restricted either one matches.
- `schedule` and `manual` rules take `sourceKind: "any"` and never `forward`.
- `prompt` needs a target (whose new conversation runs it) and a message.
- `workflow` requires a saved `workflowId` and a target. `message` may be empty or supply additional instructions.
- Run safety, `prompt` and `workflow` only (other actions refuse these fields): `access` (absent = `readOnly`) — `readOnly` refuses every omp approval, the interactive terminal and every VS tool that needs a permission; `mode` follows the chat's approval mode. The limits hold in the run's conversation until the user sends a message there. `tokensPerRun` and `tokensPerDay` are whole numbers from 10,000 to 50,000,000 (absent = no limit); a run past `tokensPerRun` is stopped, and schedules and events skip a rule whose runs used `tokensPerDay` since local midnight. `runsPerHour` (1–60) caps the runs schedules and events start in the last hour; Run now is held to `tokensPerRun` only. `notify` (absent = `failure`): `failure` posts a chat notice when a run fails, stops or ends for review; `always` also when it is done.
- `until` (any rule but `manual`): `YYYY-MM-DD`, the last local day schedules and events start the rule; later slots are not caught up. Run now still works.
- A run waiting for an approval or an answer posts a notice and is stopped after 30 minutes. A rule whose last 3 finished runs failed is switched off (`enabled: false`, a new revision). While a `mode` run is going and for 60 seconds after it, IDE save and build events start no rules (logged as skipped).

- There is no rule count limit. The rules file is at most 256 KiB.
- Workflow definitions and their automation rules are stored together in the user's POMP data directory, scoped to the workspace. Other automation rules use the workspace's `.pomp/local/agent-hooks.json`.
- They are separate from the IDE save/build hooks of `.pomp/hooks`.

**Actions**

- `notify` posts a chat notice.
- `forward` queues an ordinary chat message through the chat queue and approvals.
- A forwarded message has `clientMessageId` `hook-` plus a suffix, and editor context off.
- The event summary is in an `<event_summary>` data block.
- Individual rule switches govern execution (`autoForward` and project-hook listening default to on for each session).

**Firing limits**

- Each event fires once.
- An agent job that was already finished when first seen raises nothing.
- Events of a turn started by a rule never forward again.
- The same holds for jobs first seen during such a turn.
- At most 10 forwards per conversation.
- A forward never resumes a paused queue.
- A team's result cannot be forwarded back to the same team.

**Routines: IDE events**

- Events: `ide.saved`, `ide.build.succeeded`, `ide.build.failed`. They take `sourceKind: "any"` only.
- `ide.saved` uses the rule's `glob`: workspace-relative, default `**`, ≤ 200 characters.
- They are raised only while the conversation is idle.
- A rule waits 60 seconds between messages.
- A rule is skipped while its previous message is still queued or running.
- The event summary holds the relative path or the build outcome only.

**Runs of their own: schedules, Run now, new conversations**

- The conversation host checks the schedule every 30 seconds while VS has the workspace open. A slot is claimed in `.pomp/local/automation-schedule.json` under the store's cross-process lease, so two windows never both run it.
- Slots before a rule was first seen, edited or switched on (each saves a new revision) never run.
- A slot found within 5 minutes runs as `schedule`. A later one is a `catchup`: only the latest missed slot runs, the earlier ones are counted in its `detail`. A slot older than 7 days is recorded as `skipped`.
- While the rule's previous run is still going, a slot is recorded as `skipped`.
- `notify` posts the notice in the shown conversation.
- `prompt` opens a new conversation tab for the target partner in the background, names it after the rule and delivers the message there. The visible tab does not change.
- The message starts with the rule, the trigger, the slot and the start time (local). Its `clientMessageId` has the `hook-` prefix, so the run's turns never fire rules again.
- Before a rule's next run opens a tab, the previous run's tab closes when it is idle and not shown; its conversation stays in the list.
- An event rule with `prompt` is admitted like `forward` (`autoForward`, the forward limit, chain depth 1; IDE events also need an idle conversation and the cooldown).
- Runs still going when the window closes are recorded as `stopped`.

### Messenger remote control

| type | direction | meaning |
|---|---|---|
| `remote/command` | UI → host | A Remote tab action: `{ requestId, action, ... }`. |
| `remote/state` | host → UI | The window's messenger connections, the types and targets to configure them with, and recent activity. |

- The shapes of both messages are in [remote-channels.md §10](remote-channels.md#10-ui-프로토콜). They belong to the window, not to a conversation: the host passes `remote/command` to its remote channel hub whichever tab is shown.
- `remote/state` is sent on `ui/ready`, whenever the hub's state changes, and once with the same `requestId` in answer to each `remote/command`.
- A messenger message reaches its conversation like an automation run's message (a relayed send, see above): an additional POMP tab or the partner's own conversation opens in the background, the visible tab stays, and the conversation's queue, approvals, permissions and limits apply. Its `clientMessageId` starts with `remote-`. A message the user types in that tab takes the conversation over and lifts the messenger message's access limits.

### Isolated team runs

**Engine setup**

- The engine overlay sets `task.isolation.enabled: true`, `merge: patch`, `apply: false`.
- It sets `worktree.base` to the workspace's `.pomp/local/wt`.
- A team with `isolation` runs only in a Git workspace and always starts new members.
- The extension blocks `isolated` task requests outside such a run.
- The host runs team members itself (`run_team`) and gives each isolated member a work tree of its own.
- In sequential mode the host admits the ordered roster for this turn and shares one worktree across those tasks, including mixed native/ACP teams. Only a settled successful task advances the worktree to the next member.

**Result pickup**

- The host publishes one final patch for a successful sequential run. Failed, denied, or cancelled runs publish no intermediate patch.
- In other modes, the host captures each member's patch from its work tree when the member finishes.
- The host parses every patch strictly.
- Strict UTF-8, ≤ 2 MiB. There is no file count limit per result.
- Only text add/modify/delete. No renames, copies or binaries.
- No paths with `..`, a drive, a backslash or control characters.
- Paths are resolved from the Git repository root.
- A result touching anything outside the workspace, i.e. the solution folder, is listed as `blocked`.
- There is no result count limit. A result that does not fit the 64 MiB of held patches is only reported with its patch path.

| type | direction | meaning |
|---|---|---|
| `workspace/isolationState` | host → UI | The isolated results list. |
| `workspace/isolation` | UI → host | Refresh, apply, discard or open a result's patch. |

#### `workspace/isolationState`

Payload:

```
{ requestId?: string|null,
  items: [{ id, root, agent, job, status: "pending"|"blocked"|"applying"|"applied"|"failed", message, createdAt, patchPath,
            files: [{ path, kind: "create"|"modify"|"delete", added, removed }] }],
  hidden?: number }
```

- Pushed with `requestId: null` when a result arrives or changes.
- Also the answer to every command, with its `requestId`.
- The page shows only items whose `root` is the current workspace. `agent` names the result producer: the team for a sequential run, or the member otherwise.
- Applied and failed items stay for reference until discarded.
- There is no count limit. When held patches pass 64 MiB, the oldest applied and failed items go first.
- A message that would pass the UI hub's size sends the newest items and counts the rest in `hidden`.

#### `workspace/isolation`

Payload: `{ action: "refresh"|"apply"|"discard"|"openPatch", requestId, root?, id? }`.

- Every action except `refresh` needs the item `id` and the current workspace `root`.
- A refused action keeps the item and puts the reason in its `message`.

**`apply`**

- Checks the project policy before applying the patch.
- Refuses files with unsaved editor changes.
- Refuses non-UTF-8 files, missing files to change, existing files to create, and any context mismatch.
- Then shows one approval card with the patch.
- After approval it plans again and writes nothing if a file changed meanwhile.
- Files are written directly. BOM and line endings are kept.
- Written files are restored on failure.

**`discard`**

- Removes the item only. The patch file stays.

### Background agent progress and team correlation

`workspace/backgroundState` includes progress metrics, a parent tool call link, and team correlation for subagent jobs.

| field | meaning |
|---|---|
| `progress` | Progress metrics of the job. |
| `parentToolCallId?` | The parent `task` tool invocation. |
| `team?` | The team ID active for the turn that spawned the job. |
| `promptId` | The host turn open when this job was first observed. |

- `progress`: `{ toolCount: number, tokens: number, cost: number, durationMs: number, recentTools: string[], resolvedModel?: string, thinkingLevel?: string }`.
- `recentTools` holds up to 5 recent tool names, <= 80 chars each.
- `parentToolCallId` is a string, <= 256 chars.
- `team` is a string, <= 40 chars. It is the team of the conversation turn that spawned the subagent job.
- `promptId` is a string or null, <= 128 chars, no controls.
- `promptId` is kept through later progress and terminal states.

**Display**

- A member with `parentToolCallId` attaches to the matching `task` card in the chat.
- The card shows status, tool count, time, recent tools and an individual stop.
- The same card is also visible in the partner tab.
- Only current members without such a call card appear in the collapsible progress row.
- History lists one row per job ID, not per role. A role's active-job count opens that role's tasks.
  A `live` snapshot of another conversation is not listed. Each row leads with the task description, then role, ID and available progress. Active jobs can be stopped individually.
  While the engine generates the label, the first line of the individual assignment (up to 160 characters) serves as its title. The shared prompt is not a title.
  Opening the view sends `workspace/background { action: "refresh" }`.

### Deleting task history

- `workspace/background { action: "delete" | "clear", requestId, root, sessionId, state, id?, ids? }` uses the displayed snapshot's scope. `delete` requires the job ID. History sends `clear` with the selected job `ids`, captured before confirmation and restricted to the active filters. Omitting `ids` clears all eligible jobs.
- In a `live` snapshot, only completed, failed, aborted, cancelled, error or stopped jobs can be deleted. A disconnected `archived` snapshot contains only records; its last known states do not imply live jobs.
- The reply is `workspace/backgroundState` with the matching `controlRequestId`, `controlPending: false`, updated jobs and an error in `controlMessage` if refused. Neither action stops a member, deletes chat messages or removes a role.

### Stopping one member

- `workspace/backgroundState.stopAvailable` is true while the engine lists POMP's `pomp-stop` extension command, or while one of the host's own workers runs.
- The host stops its own workers (`pomp-<32 hex>`) itself, also in a `loading` or `unavailable` snapshot. Any other member needs a `live` one.
  See docs/architecture.md §8.12.
- Request: `workspace/background { action: "stop", requestId, root, sessionId, id }`, with no `generation`.
- It stops that running member only.
- For a member the engine runs, the host sends `/pomp-stop <id> --request <id>`.
- It waits up to 10 seconds for the extension's `pomp-stop-result:` notification.
- That notification never reaches the transcript.
- The answer is the `workspace/backgroundState` carrying `controlRequestId` with `controlPending: false`.
- `controlMessage` says what happened or why not.
- Reasons include: not running, not started by this conversation, engine without the internals.
- Every control request is answered that way, refused ones included: `pause`, `resume`, `cancel`, `stop`.
- With the engine's own control protocol, `controlVersion: 1`, the page keeps pause/resume/cancel and does not add Stop.
