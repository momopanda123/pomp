# POMP

[한국어](README.md) | **English**

**An AI coding partner inside Visual Studio.** In a window next to the editor, an AI agent reads and changes code, builds,
runs tests and debugs for you. Supports Visual Studio 2017 (15.9), 2019 (16.10+), 2022 and 2026.

| Component | Version | What it does |
|---|---|---|
| POMP | 0.8.0 | The Visual Studio extension: chat UI, Visual Studio tools, approval cards, agents and teams |
| omp | The one installed on your PC | [oh-my-pi](https://github.com/can1357/oh-my-pi) (MIT), the conversation and agent engine. Not part of the VSIX; POMP installs it when it is missing |

![POMP intro](docs/media/pomp-intro.gif)

<!-- howto-videos -->
## Feature videos

**Editor code block integration** — Select code and insert a `file:lines` reference chip from the right-click icon row, or press `Alt+M` to ask in place, preview edits, or move the draft to chat.

![Editor code block integration](docs/media/howto-code-ref.gif)

**Solution Explorer integration** — Multi-select projects, folders, or files in Solution Explorer to insert path references, ask POMP, or send scoped work straight to an agent or team.

![Solution Explorer integration](docs/media/howto-explorer.gif)

**Approve a code fix** — Inspect the proposed diff on the approval card; once allowed, the change lands straight in the editor buffer while saving stays with you.

![Approve a code fix](docs/media/howto-fix.gif)

**Live follow, change marks and POMP bookmarks** — Turn on Live (`Alt+L`) and bookmarks (`Alt+K`) to follow edits automatically, inspect or revert changes from `+`/`−` marks, and browse per-conversation `[POMP]` folders in the Bookmarks window.

![Live follow, change marks and POMP bookmarks](docs/media/howto-live.gif)

<table>
  <tr>
    <td align="center" valign="top" width="50%"><b>Inline autocomplete & AI explain captions</b><br>Accept inline ghost completions with <code>Tab</code>, and click the inline AI summary caption on declarations to explain code in place.</td>
    <td align="center" valign="top" width="50%"><b>Add to knowledge</b><br>Save selected lines as named knowledge and include them with chats and agents.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-editor-ai.gif" width="100%" alt="Inline autocomplete & AI explain captions"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-knowledge.gif" width="100%" alt="Add to knowledge"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>Context basket & breakdown bar</b><br>Add files and knowledge to the basket with <code>@</code> mentions and inspect per-category token usage from the segmented context bar.</td>
    <td align="center" valign="top" width="50%"><b>Steer (Send now) & <code>/btw</code></b><br>Steer a running turn immediately with Send now on a queued message, and ask side questions with <code>/btw</code> without interrupting the work.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-basket.gif" width="100%" alt="Context basket & breakdown bar"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-steer.gif" width="100%" alt="Steer (Send now) & /btw"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>Reasoning modes (<code>Ultra</code> · <code>Persistent</code>)</b><br>Pick a submodel and thinking level in <code>Ultra</code> mode, or switch on <code>Persistent</code> (∞) with a custom time limit for longer tasks.</td>
    <td align="center" valign="top" width="50%"><b>Screen control (Computer Use)</b><br>Enable per-conversation screen & input control with confirmation, approve GUI actions, and let POMP inspect and drive desktop windows.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-modes.gif" width="100%" alt="Reasoning modes (Ultra · Persistent)"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-computer.gif" width="100%" alt="Screen control (Computer Use)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>Agent/team tabs & rewind/retry/fork</b><br>Open role agents or teams in their own icon tabs and use copy, rewind, retry, and fork directly on any reply.</td>
    <td align="center" valign="top" width="50%"><b>Advisors</b><br>Turn on an advisor to monitor the main agent, post inline review notes, and keep a review transcript.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-partner.gif" width="100%" alt="Agent/team tabs & rewind/retry/fork"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-advisor.gif" width="100%" alt="Advisors"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>Roles, team setup & run</b><br>Customize role avatars and models, group roles into a team, and run collaborative team sessions.</td>
    <td align="center" valign="top" width="50%"><b>Work tab (workflows & code check)</b><br>Track conversation and saved workflows, inspect compiler and agent findings in Code check, and send selected items to fix.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-team.gif" width="100%" alt="Roles, team setup & run"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-work.gif" width="100%" alt="Work tab (workflows & code check)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>Automation rules</b><br>Trigger notifications, chat forwards, workflows, or scripts on events such as failed builds or schedules.</td>
    <td align="center" valign="top" width="50%"><b>Tools tab (conversation, skills, MCP, rules)</b><br>Manage per-conversation tools, skills, MCP servers, knowledge, and rules in one place.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-automation.gif" width="100%" alt="Automation rules"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-tools.gif" width="100%" alt="Tools tab (conversation, skills, MCP, rules)"></td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><b>Accounts, model selection & usage</b><br>Connect subscriptions (including Antigravity ACP), assign role and helper models, and check live usage from the composer.</td>
    <td align="center" valign="top" width="50%"><b>Remote model sharing & connection</b><br>Connect from another PC using the sharing PC's address and one-time code, then pick a shared model. Demo connection details.</td>
  </tr>
  <tr>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-accounts.gif" width="100%" alt="Accounts, model selection & usage"></td>
    <td align="center" valign="top" width="50%"><img src="docs/media/howto-remote.gif" width="100%" alt="Remote model sharing & connection"></td>
  </tr>
</table>
<!-- /howto-videos -->

## POMP and omp

- **omp** is the engine: model calls, the tool-call loop, subagents, skills and MCP, conversation history. POMP runs the official omp installed on your PC. It looks at the path set in the options, then `PATH`, then the usual install folders, and installs omp with the official install script when there is none (needs an internet connection). The script runs only when it matches the SHA-256 pinned in POMP; otherwise the install stops.
- **POMP** connects omp to Visual Studio: the editor, solution, builds, tests, debugger, Git and NuGet become the agent's tools, and every change or run waits for an approval card.
- The omp version is not pinned. POMP never changes an omp that is already installed; you update it yourself. Details: [Architecture](docs/architecture.md) (Korean).

## Features

| Feature | What it does |
|---|---|
| Right from the editor | Explain, review, fix or write tests for the selected code from the right-click **POMP** menu or a shortcut; **Ask POMP** asks in place. |
| Only what you approve | Changes are shown as a diff; only what you allow goes into the editor buffer. Saving stays with you. |
| Live marks | The editor follows the agent's edits in any language and marks changed lines with `+`/`−`; click one for a before/after comparison and **Revert**. |
| POMP bookmarks | Each request leaves the first changed line of each file in a per-conversation folder of the Bookmarks window. |
| Context basket · knowledge | Put files, folders and symbols in the basket as the scope of a question; keep selected lines as knowledge to send along. |
| Steer · BTW | While the agent works, **Send now** on a queued message (or `/steer`) delivers it to the running turn; `/btw` asks a side question without touching the work. |
| Agents · teams · advisors | Hand work to role agents and teams; advisors watch the work and comment. |
| Work and Tools tabs | Conversation plans, saved workflows, code checks and automation; conversation tools, skills, MCP, knowledge and rules. |
| Accounts · models | Subscription sign-in, API keys or your own model server; pick a model per chat and agent and see usage. |
| Remote tab | A PC without internet borrows the models of a signed-in PC on the same network, with a connection code; editing and builds stay in its own Visual Studio. |
| Messenger remote control | Continue conversations from Telegram, Discord, Slack, Mattermost, Matrix or an in-house messenger, answer approvals there, and route each room to an agent or team. |
| 15 languages | English, Korean, Japanese, Chinese (Simplified, Traditional), German, French, Spanish, Portuguese (Brazil), Italian, Russian, Polish, Czech, Turkish and Norwegian. Follows the Visual Studio language; an option changes it. |
| `.pomp` folder | Project agents, rules, skills and policies travel with the repository; conversations stay in `.pomp\local\` (not committed). |

## Screenshots

<table>
  <tr>
    <td align="center"><img src="docs/media/chat-explain.png" width="260" alt="Explaining selected code"><br>Explaining selected code</td>
    <td align="center"><img src="docs/media/approval-card.png" width="260" alt="Approval card"><br>Approval before running</td>
    <td align="center"><img src="docs/media/partner-delegation.png" width="260" alt="Delegating to an agent"><br>Delegating to an agent</td>
  </tr>
</table>

![POMP in Visual Studio](docs/media/vs-overview.png)

## Install

Requirements
- Windows 10/11 with Visual Studio 2017 15.9, 2019 16.10+, 2022 or 2026 (Community, Professional or Enterprise)
- Microsoft Edge WebView2 Runtime 111 or later (already present on Windows 11 and with current Visual Studio)
- An AI model provider account (subscription sign-in) or an API key

2017 and 2019 are 32-bit programs, 2022 and 2026 are 64-bit. One 64-bit package covers both 2022 and 2026:

| Package | Name in Manage Extensions | Installs into |
|---|---|---|
| `Pomp.VS2017-<version>.vsix` | POMP (VS2017) | Visual Studio 2017 15.9 (no native CodeLens captions) |
| `Pomp.VS2019-<version>.vsix` | POMP (VS2019) | Visual Studio 2019 16.10 – 16.11 |
| `Pomp.VS2022-<version>.vsix` | POMP (VS2022) | Visual Studio 2022 (17.x) · 2026 (18.x) |

Steps
1. **Visual Studio Marketplace** (listing in preparation): in Visual Studio, open **Extensions > Manage Extensions** and search
   for `POMP`.
2. **VSIX file**: pick the package for your version (table above), close all Visual Studio windows and double-click it. To build
   the packages yourself, run `powershell -NoProfile -File build\build.ps1` (output in `artifacts\`); see the
   [development guide](docs/development.md) (Korean) for prerequisites.
3. Reopen Visual Studio and open **View > Other Windows > POMP** (or `Shift+Alt+Q`).

## Quick start

1. **Connect a provider.** The Accounts tab opens the first time. Sign in with a subscription (pick a provider tile under **Connect with a subscription** —
   OpenAI, Anthropic and Muse Code come first, search for the rest; a browser opens), enter an API key, which is stored
   encrypted for your Windows user, or add a local model server. A PC without internet connects to another PC's models in the Remote tab.
   Once a provider is connected, the dot at the top right turns green.
2. **Ask about code.** Select a method and press `Shift+Alt+E` (or right-click > **POMP > Explain This Code**). The answer appears
   in the Chat tab; the chip under your prompt shows the file and lines that were sent.
3. **Chat.** `Enter` sends, `Ctrl+Enter` steers a running task, `Shift+Enter` adds a line, `@` mentions files/folders/symbols, `/` lists commands
   (`/new`, `/sessions`, `/model`, `/effort`, `/permissions`, `/compact`, `/help`). The chips under the input box choose the model, thinking
   level (brain icon), fast mode (lightning) and the permission mode. Messages sent while the agent is answering are queued. Optional
   composer predictions appear after typing pauses; Tab accepts and Esc dismisses.
4. **Approve changes.** When the agent wants to change a file or run something, an approval card shows the diff: **Allow**,
   **Deny**, **Always allow** or **Allow for this session** (the last two apply to every request of that tool, and the card
   says so). Applied edits undo with one `Ctrl+Z` per file; POMP never saves for you.
5. **Hand work to an agent.** Click `+` in the partner tab row of the chat and pick a role (for example **reviewer**). The tab is its own
   conversation with that agent: you talk to it directly, its `+` starts a new conversation with it and its list keeps its earlier ones.
   Track delegated jobs in **Agents > Task history**. Delete finished jobs individually or clear all finished jobs in the conversation. Create roles and teams in **Agents > Roles / Teams** and turn on **Code Review** or **Test Coverage** in **Advisors**.
   Set up event rules and project hooks in **Automation**.

## Shortcuts

| Keys | Action |
|---|---|
| `Shift+Alt+Q` | Open POMP |
| `Shift+Alt+N` | New conversation |
| `Shift+Alt+E` / `R` / `F` / `U` | Explain / review / fix / write tests for this code |
| `Shift+Alt+I` | Add the current file to the context basket |
| `Alt+M` | Ask POMP |
| `Alt+/` | Add the selected lines to a knowledge |
| `Alt+J` | Switch focus between editor and chat |
| `Alt+;` / `Alt+'` | Open the context basket / toggle editor context |
| `Alt+L` / `Alt+K` | Toggle Live edit following / POMP change bookmarks |
| `Ctrl+Alt+T`, `Alt+,` / `Alt+.` | Send-target (agent or team) list / previous and next target |
| `Alt+Q` | Choose the permission mode |
| `Alt+A` / `Alt+D` | Allow / deny the approval card |

Every key, including the chat window's, is set in Tools > Options > Pomp > General > Shortcuts.

## Documentation

| Document | Contents |
|---|---|
| [Overview](docs/overview.md) | What POMP is, how it works, what it can do, safety model |
| [Quick start](docs/quick-start.md) | From install to the first question, change and delegation |
| [Screen guide](docs/screen-guide.md) | Every tab and button, with real screenshots |
| [Agents and teams](docs/agent-teams.md) | Roles, teams, partners, member stop and automation |
| [Messenger remote control](docs/remote-channels.md) | Continue POMP conversations from Telegram, Discord, Slack, Mattermost, Matrix or an in-house messenger |
| [Development](docs/development.md) | Build, debugging, layout, implemented scope |
| [Architecture](docs/architecture.md) · [UI protocol](docs/ui-protocol.md) | Implementation reference and internal message formats |
| [Marketplace overview](build/marketplace/overview.md) | English feature and safety summary |

## Safety

- The default approval mode asks every time (`Always ask`). File and project changes, builds, tests, shell commands, Git, NuGet
  and debugger actions run only after approval. "Allow for this session" and "Always allow" stop asking for that tool.
- Allowing omp's own subagent (`task`) lets it run to the end without asking per tool; the approval card says so.
  Team and Ultra workers that POMP runs itself still ask for each worker's tool approvals after you allow them to start.
- POMP is not an OS sandbox. Review an untrusted repository's tool rules, MCP settings and other executable configuration
  in the workspace trust card before starting.
- Messenger remote control answers only paired users and, by default, asks for every tool approval. "Always allow" cannot
  be granted from a messenger.
- The network tools (web search, URL reads, GitHub, browser) are allowed by default and logged; the option
  *Block network tools* turns them off.
- Usage statistics stay in `%LOCALAPPDATA%\Pomp\usage-metrics.json` on this PC and are never sent anywhere.

## License

**POMP** (this repository's code, documents and UI) is source-available software made and distributed by
**`momopanda123`** under the **PolyForm Noncommercial License 1.0.0**: free for personal and noncommercial use, no
commercial use. See [`LICENSE.txt`](LICENSE.txt). Marketplace publisher ID: **`momopanda123`**.

POMP's conversation and agent engine **omp** uses the official **MIT-licensed** distribution of
[oh-my-pi](https://github.com/can1357/oh-my-pi). The VSIX package does not bundle `omp.exe` or the Bun runtime; POMP
runs the official `omp` installed on the user's PC (installing it automatically with the official install script when
absent, or using the custom executable path in POMP options). See [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt)
and the VSIX package's `WebUI/THIRD-PARTY-NOTICES.txt` for full third-party notices.

Other companies' product and service names in these documents and in the product are trademarks of their owners. POMP is not
affiliated with them and uses the names only to refer to what it works with.
