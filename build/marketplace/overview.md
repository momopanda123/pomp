# POMP — AI Coding Assistant for Visual Studio

POMP brings AI agents into Visual Studio to help you understand code, make changes, run builds and tests, and investigate problems. Agents work directly with your live editor buffers, solution, Error List, test runner, debugger, and Git while you review every proposed change and control permissions.

Connect a supported subscription account or API key to use your preferred model provider. POMP runs the official [oh-my-pi](https://github.com/can1357/oh-my-pi) (`omp`) engine installed on your PC and installs it automatically when it is missing.

**Links:** [GitHub Repository](https://github.com/momopanda123/pomp) · [Full Documentation (EN)](https://github.com/momopanda123/pomp/blob/master/README.en.md) · [한국어 문서 (KO)](https://github.com/momopanda123/pomp/blob/master/README.md) · [Releases](https://github.com/momopanda123/pomp/releases) · [Issues & Feedback](https://github.com/momopanda123/pomp/issues)

![POMP overview animation](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/pomp-intro.gif)

---

## Features

* **Editor & Solution Explorer integration** — Insert `file:lines` code reference chips from the editor context menu, press `Alt+M` (**Ask POMP**) to ask, preview edits, or move drafts to chat, and multi-select projects, folders, or files in Solution Explorer to attach paths or route work straight to an agent or team.
* **Inline autocomplete & AI summary captions** — Accept inline ghost completions with `Tab` as you type, and click the inline **AI summary** caption on declarations to explain methods and types in place.
* **Live follow, change marks & POMP bookmarks** — Turn on **Live** (`Alt+L`) and **Bookmarks** (`Alt+K`) to follow edits automatically across files, inspect before/after diffs or **Revert** from `+`/`−` line marks, and browse per-conversation `[POMP]` folders in Visual Studio's Bookmarks window.
* **Build, test, debug & Code Check** — Run builds and tests, inspect the Error List and Output window, manage breakpoints, and inspect debugger state and call stacks. **Work › Code Check** combines compiler diagnostics and agent findings so you can send selected issues to fix in one request.
* **Context control & advanced reasoning** — Attach files, symbols, and saved knowledge via `@` mentions in the **Context Basket** with a segmented token breakdown bar. Steer an active turn with **Send now** or ask side questions with `/btw`, switch to **Ultra** (submodel + thinking level) or **Persistent (`∞`)** for longer tasks, and optionally enable per-conversation **Screen Control (Computer Use)** with approval.
* **Agents, teams, advisors & automation** — Customize role agents with their own avatars, models, instructions, and tool scopes; open them in dedicated tabs with **copy / rewind / retry / fork** actions on every reply. Run multi-agent **Teams**, enable live **Advisors**, track **Workflows**, and automate responses to build events or schedules.
* **Flexible model access & remote sharing** — Sign in with supported subscriptions (including OpenAI, Anthropic, Google AI Ultra, Antigravity ACP, and more) or API keys, assign role and helper models, monitor usage live, and share models across PCs on the same network via one-time **Remote** codes.
* **Integrated Visual Studio UI** — Native tool window with Visual Studio theme support, local conversation history, reusable Skills / MCP / Rules / Knowledge, and a UI in 15 languages (English, Korean, Japanese, Simplified and Traditional Chinese, German, French, Spanish, Brazilian Portuguese, Italian, Russian, Polish, Czech, Turkish, Norwegian).

---

## In Action

### Editor Code Reference & Ask POMP (`Alt+M`)
![Editor code block integration](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/howto-code-ref.gif)

### Approval Diff Card → Live Buffer Edit
![Approve a code fix](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/howto-fix.gif)

### Live Follow, `+`/`−` Change Comparison & Bookmarks
![Live follow, change marks and POMP bookmarks](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/howto-live.gif)

### Inline Autocomplete (`Tab`) & AI Summary Captions
![Inline autocomplete and AI summary captions](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/howto-editor-ai.gif)

### Interface Overview
![Visual Studio with POMP](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/vs-overview.png)

| Diff Approval | Multi-Agent Tabs | Work & Code Check | Accounts & Models |
|---|---|---|---|
| ![Approval card](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/approval-card.png) | ![Agent tabs](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/partner-delegation.png) | ![Work tab](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/work-progress.png) | ![Accounts tab](https://raw.githubusercontent.com/momopanda123/pomp/master/docs/media/accounts.png) |

> See all 19 feature videos (including Solution Explorer, Knowledge, Context Basket, Steer/`/btw`, Ultra & Persistent modes, Screen Control, Advisors, Teams, Automation, Tools, and Remote Sharing) in the [GitHub README](https://github.com/momopanda123/pomp/blob/master/README.en.md#feature-videos).

---

## Getting Started

1. Install the POMP package matching your Visual Studio version.
2. Open your solution and open **View › Other Windows › POMP** (`Shift+Alt+Q`).
3. Connect a supported subscription or API key in the **Accounts** tab.
4. Ask a question in chat, select code and press `Alt+M` (**Ask POMP**), or right-click files in Solution Explorer, then review and approve proposed actions.

---

## Control and Privacy

* **Approval by default** — POMP asks before editing files, changing projects or NuGet packages, running builds/tests/commands, or writing to Git. Permissions can be tuned per tool or mode.
* **Safe buffer edits** — Changes are previewed as a diff before approval and applied to the Visual Studio editor buffer as a single undo step without automatically saving to disk. If the file changes while approval is pending, POMP requires a fresh read first.
* **Local storage & encryption** — Conversations, workspace settings, and usage metrics stay local. Saved API keys and tokens are encrypted with Windows user protection (DPAPI).
* **No POMP cloud backend** — Model requests and attached code context go directly to your connected provider; external tools/MCP servers communicate only with their configured endpoints. POMP does not upload your data to its own servers.

---

## Requirements

* **Visual Studio:** 2017 (15.9), 2019 (16.10+), 2022, or 2026.
* **Editions:** Community, Professional, or Enterprise. ARM64 Visual Studio is not supported.
* **Windows:** Windows 10 or 11.
* **Dependencies:** Microsoft Edge WebView2 Runtime 111.0.1661.41 or later and .NET Framework 4.7.2 or later.
* **Model access:** A supported provider account or API key. Provider usage limits and charges may apply.
* **Internet connection:** Required the first time if `omp` is not installed yet, so POMP can install it automatically, and for model requests to online providers.

Use the **VS2017** package for Visual Studio 2017, the **VS2019** package for Visual Studio 2019, and the **VS2022** package for both Visual Studio 2022 and 2026.

Tested on Visual Studio 2019 16.11 and Visual Studio 2026 18.10 experimental instances. Visual Studio 2022 uses the same package as 2026 but has not been tested directly.

---

## License

POMP is source-available under the **PolyForm Noncommercial License 1.0.0** (free for personal and noncommercial use). Bundled open-source packages remain under their respective licenses—see `LICENSE.txt` and `THIRD-PARTY-NOTICES.txt` in the [GitHub repository](https://github.com/momopanda123/pomp) and in the installed package. The [oh-my-pi](https://github.com/can1357/oh-my-pi) (`omp`) engine is not part of the package.
