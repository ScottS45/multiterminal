# MultiTerminal AI Workspace Edition

**A multi-AI workspace for Windows, with OpenAI Codex, ChatGPT, Claude Code, Gemini and Claude through Google Antigravity, and local Qwen.** Follow conversations, assign tasks, and review helper results from one window.

MultiTerminal AI Workspace Edition is a fork of [John Hickey’s MultiTerminal](https://github.com/ClarionLive/multiterminal). It builds on his original Windows multi-terminal workspace and incorporates selected changes through [upstream v3.0.1](https://github.com/ClarionLive/multiterminal/releases/tag/v3.0.1).

See the [changelog](CODEX-CHANGELOG.md) and its [illustrated HTML source](CODEX-CHANGELOG-PREVIEW.html) for release notes and earlier changes.

![Conversation and Agent Workspace with sample data](docs/images/ai-workspace-conversation.png)

## AI providers and local models

| Runtime | What you can do |
| --- | --- |
| **OpenAI Codex** | Run docked conversations, reopen saved threads, answer questions and approvals, and assign work to named native or managed Codex helpers. |
| **Anthropic Claude Code** | Open a native Claude Code conversation from the workspace and select compatible profiles and model settings. |
| **ChatGPT** | Open a conversation from a Task Board card for code review, ideas, and summaries. The pane keeps its own history on the same card. |
| **Google Antigravity** | Run supported Gemini and Claude models in their own conversations. A configured Codex lead can delegate to an Antigravity specialist, and an eligible Antigravity lead can send a task to a configured Codex specialist. |
| **Local AI** | Run a configured Qwen profile for tasks such as evidence gathering and advisory review. Local inference requires the companion backend and suitable hardware. |

## A task from assignment to review

1. Create a Task Board card with the requirements and checks. Assign it to a Codex lead and open it in the intended conversation.
2. Give a separate review card to an eligible Gemini specialist through Antigravity. If Local AI is configured, ask Qwen to compare the evidence. Follow the workers' output and approval requests in Agent Workspace.
3. Read the saved results and verify them against the original requirements. A helper can finish its response while the card still needs review. Record the evidence on the card before marking it Done.

## Project memory and learning from reviewed work

When you reopen a conversation, its Task Board checklist, continuation notes, and linked evidence show what's done and what still needs verification.

**Memory and skills** is built into the conversation UI. With the companion local services configured, it can inspect project-scoped checkpoints and guidance and show what was available, what reached the selected turn, and what evidence exists that the agent applied it.

The optional **local learning workflow** can capture corrections and eligible completed work as draft observations for review. Reviewed guidance can be reused on relevant tasks in the same project. Learning works by improving the project guidance and reference material available to agents. The companion services require separate setup. See [project intelligence](docs/project-intelligence.md).

## Changes since the December 3 public release

The [December changelog](CODEX-CHANGELOG.md) covers individual changes. The notes below describe the work added after the December 3 public source snapshot.

### Providers and Agent Workspace

- Run regular Gemini and Claude conversations through a configured Antigravity CLI. Reopen supported provider sessions, choose from its model and reasoning options, and steer an active turn where the provider supports it.
- Delegate a card from Codex to a Gemini or Claude specialist through Antigravity. An eligible Antigravity lead can also delegate a card to Codex. Configured local Qwen reviewers can return advisory results through the same workspace.
- Follow worker output, approvals, questions, and results in Agent Workspace. Each worker has its own conversation. Reopen the lead conversation to review the saved work and its linked card.
- See Antigravity account allowances and, where Claude Code reports them, model-level input, output, and cache counters. Shared allowance windows can include other work.

### Task Board and child assignments

![Task Board with sample assignments](docs/images/ai-workspace-task-board.png)

- Drag a same-project To Do card onto an eligible conversation. Discuss an inactive card without claiming it. Pause a task with its current owner and continuation, then resume from the same card.
- Dispatch independent child tasks while the lead keeps its active card. The managed route saves the parent, worker, and child card and can return the existing dispatch on retry.
- Task detail carries the original requirements, checklist, revision, and evidence. MCP checks these records when closing a task. The helper view distinguishes a response ready for review from verified task completion.

### Conversation, permissions, and desktop tools

- Answer native Codex questions inline and return to pending questions without losing the draft. Use Windows dictation in the composer and check the elapsed time beside Send.
- A raised tab with a top line identifies the selected conversation. A leading dot marks work in progress, and an outline shows the target when you drag a card. The green background completion line and saved tab colors were available in December 3.
- Set Read-only or Read/write for individual project folders. The provider and project configuration determine which file, command, and reference tools are available.
- Open the optional ChatGPT pane from a task card to review code, work through an idea, or summarize findings. The pane and lead conversation keep separate histories linked to the same task.
- See live output and errors when you explicitly update the Codex CLI. The update window keeps the output and verified version available after the command ends.

## December 3 public edition

The original public README described the following workspace features, recovery behavior, and build changes. They remain the starting point for the updates above.

### Codex workspace

- Added a dockable conversation workspace with Conversation, Terminal, and Side by side views. Send a message, steer an active turn, stop the owned turn, and respond to approvals or requests for input from the conversation.
- Added pasted images and image previews, saved conversation history, and native Codex thread recovery. The project launcher can focus an open conversation or offer a new, latest, or selected historical conversation.
- Added Markdown rendering for headings, lists, tables, quotations, links, code highlighting and copying, and project-scoped inline images. The terminal preserves the original message text.
- Improved long transcripts with paged terminal output and incremental browser rendering. Accepted submissions are brought into view, long submissions stay anchored at their start, and incoming output respects manual scrolling. Reasoning has its own scroll area and a follow-latest control.
- Synchronized light and dark themes across the conversation, helpers, and Task Board. The toolbar can show selected actions directly and move others into More.

### Helpers, profiles, and tasks

- Added named native Codex helpers. Their monitors show provider-reported identity, activity, model, reasoning effort, output, and terminal events. Saved assignments retain their session identity and profile settings.
- Added an Attention panel across projects with conversation and helper groups, approval and input indicators, and direct activation. Incoming approval events preserve the user's current focus.
- Added thread token and context reporting and account-window usage and reset information where the CLI provides it. The optional board dispatch allowance uses account readings and can include other activity.
- Added a dockable Task Board with reusable team profiles, explicit assignment and dispatch, native helper links, task and checklist dependencies, ownership and revision checks, continuation notes, and linked evidence. Explicit checklist dependencies preserve their explanations and surface cycles and missing references.
- Added task handoff into a new conversation with saved notes and checks. Assigning a profile records ownership. Running or sending the assignment starts the work.
- Added separate Codex and Claude Code launch choices and model settings. Codex choices use the local model catalog. The reusable starter profile set is imported explicitly.

### Recovery, previews, and project data

- Saved open conversation references on open and close. Startup can restore selected panes without starting model work. Closed helpers stay in history, and missing project folders are skipped on restoration.
- Added local recovery checkpoints and same-thread compact/clear with an optional continuation. The continuation checks ownership, revision, and interruption before submitting.
- Added docked and popup previews for static HTML proposals, Markdown, source, text, and images. Proposals can open from conversation links and Task Board evidence, with tabs, zoom, refresh, and docking. Local file links use project containment or explicit approval.
- Added project-scoped search, dependency inspection, and source-linked wikis through configured local providers. Provider scope and evidence freshness are preserved. Repository and project integrations require their own configuration.
- Retained optional worktree isolation, legacy worktree migration, phone gateway, presence routing, and Claude-based Oracle. These services default off in the Codex Edition and require separate configuration.

### Build, startup, and local control

- Migrated the Windows app, test project, and process harness to .NET 10. The Windows x64 deployment uses WebView2 and the matching .NET runtimes, preserves separate application state, and includes updated desktop assets.
- Added portable Codex discovery, selectable state storage, and a launcher that preserves working installations. Added CLI version and update status with an explicit update action.
- Moved crash-recovery transcript indexing off the startup path, added shutdown cancellation, and added a repository-keyed Git worktree cache for polling. Explicit worktree refreshes request fresh data.
- Added loopback-only project open, status, activation, and owner-confirmed messaging for an idle Codex conversation. Status reads and pane opening start no model turn.
- Added deployment checks for the MCP tool inventory and definitions to catch accidental tool removals or adapter drift.

## Build and get started

On Windows x64, install the .NET 10 SDK and Microsoft Edge WebView2 Runtime. Install Node.js for the MCP adapter if you use it. Install and sign in to the AI client for your chosen provider, or configure a supported local inference backend for Local AI. Start with [Building from source](BUILDING.md), then see [portable startup and recovery](docs/portable-startup.md) and the optional [starter profiles](team-profiles/public/README.md).

### Provider setup and verification

Codex, Claude Code, and Antigravity use their respective configured clients and accounts. The available models and reasoning settings depend on each runtime. Local Qwen, project intelligence, and memory or learning integrations need their companion services. The maintained build has local Windows, REST, and MCP test evidence. Clean-checkout installation and optional runtime checks are part of public release qualification.

## Upstream v3.0.1 integration

| Upstream area | Codex Edition status |
| --- | --- |
| Project opening over REST and duplicate-open fix (PR #103) | Adapted. Concurrent opens share one launch, existing conversations can be focused, and the taskbar can signal when Windows denies foreground activation. Added Codex pane and helper status. |
| Background transcript indexing (PR #105) and port 5000 startup conflict | Background indexing and shutdown cancellation were adapted. Codex startup already leaves the Claude webhook listener off. |
| Helper lifecycle (PR #100), helper resume, idle subagents, and stale-task reminders | Adapted through native Codex events and task ownership. Finished helpers move to history, and stale-task responses are recorded. Recovery fixtures cover 12 stored helper associations. Live helper restoration and Claude transcript/worktree edge cases have separate behavior. |
| Compaction submission and `continueWith` | Adapted using native Codex compaction and an optional next action on the same thread. The Claude terminal's guarded extra Enter and `clear_my_context` implementation remain upstream-specific. |
| Attention, quota/context, and MCP packaging | Added Codex-native monitoring and guarded MCP deployment. The upstream installer packaging checks and its Claude statusline, code review, and phone gateway shipment were not verified in the Codex installer. |
| Deleted-project restore prompt, Project Settings icon and Git changes, and Alt+Tab focus (issues #102, #77, #79, #80 and PR #104) | The Codex edition retains its own project store and settings. Upstream feature parity and the Alt+Tab fix have not been verified. |
| Move Project, multiple GitHub repositories, and GitHub check failure display | Move Project and multi-repository watch were deferred. The upstream GitHub failure display has not been verified in the Codex edition. |
| Claude launch flags and profiles, `mtclaude`, Remote Control, and plugin self-update and installer staging | These upstream Claude workflows were not incorporated as v3.0.1 features. The Codex edition uses its own provider launch, account settings, and deployment workflow. |

The upstream comparison below describes the selected v3.0.1 integration. For the original application and its installation instructions, see the [upstream documentation](https://clarionlive.github.io/multiterminal/html/index.html).

## License and attribution

MultiTerminal is MIT-licensed. Copyright © 2025 John Hickey. See [LICENSE](LICENSE) and [third-party notices](THIRD-PARTY-NOTICES.md).
