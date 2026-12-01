# MultiTerminal Codex Edition

A Windows desktop workspace for running Codex conversations, coordinating helpers, and managing project work. This fork adapts [John Hickey's MultiTerminal](https://github.com/ClarionLive/multiterminal). The original MIT license, copyright, and third-party notices are retained.

**Release status.** This README documents the maintained Codex Edition and its integration of selected changes through upstream [MultiTerminal v3.0.1](https://github.com/ClarionLive/multiterminal/releases/tag/v3.0.1) (November 27, 2026, commit `70549b8`). The Codex Edition application source and installer have yet to be published on this fork. The existing public checkout contains the earlier upstream application.

For individual changes by subsystem, see the [detailed Codex Edition changelog](CODEX-CHANGELOG.md).

## What changed in this edition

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

The maintained Codex edition was built and tested locally, including Windows UI, REST, and MCP checks with isolated state. Those checks do not establish a fresh installation from this public checkout. For the original application and its installation instructions, see the [upstream documentation](https://clarionlive.github.io/multiterminal/html/index.html).

## License

MIT. Copyright (c) 2025 John Hickey. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
