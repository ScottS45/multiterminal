# MultiTerminal AI Workspace Edition

## Change log

This page tracks changes in the maintained Codex Edition of [John Hickey's MultiTerminal](https://github.com/ClarionLive/multiterminal). For an overview, see the [README](README.md). The upstream integration reference is [MultiTerminal v3.0.1](https://github.com/ClarionLive/multiterminal/releases/tag/v3.0.1), commit [`70549b8`](https://github.com/ClarionLive/multiterminal/commit/70549b896b91d11a0f79f094c310b911ca953651).

### Recent updates

| Date | Highlights |
| --- | --- |
| [December 30, 2026](#20261230217) | Multi-AI update, child tasks, ChatGPT, local Qwen, and project memory |
| [December 3, 2026](#december-3-2026) | Faster conversation history, expanded Usage details, local learning, and regression results |
| [December 2, 2026](#december-2-2026) | Conversation commands, attachments, and Task Board updates |

Older Codex Edition work and upstream integration notes follow below.

## 2026.12.30.217

Build dated December 30, 2026. Windows x64 source release. The December 3 snapshot is the comparison baseline. The application title displays the dated file version.

### Release highlights

- **Multi-AI delegation.** Eligible Codex and Antigravity leads can assign work to each other's configured specialists. Agent Workspace keeps worker output, approvals, and saved results with the linked task.
- **Parallel child tasks and handoff.** Keep the lead's card active while native Codex children work. Drag a card into a conversation, pause while retaining ownership, and check requirements and evidence before closing work.
- **ChatGPT, local Qwen, and project memory.** Open ChatGPT from a task card for a separate review conversation. Use a configured Qwen backend for advisory work. With companion local services, Memory and skills shows the guidance available to a turn, and reviewed observations can become reusable project guidance.
- **Conversation controls.** A raised tab and its top line mark selection. A leading dot shows work in progress. The green completion line was already in the December 3 edition. This update also adds inline Codex questions, Antigravity steering feedback, and live output in the Codex CLI update window.

### Measured performance

These benchmarks cover specific companion workflows.

| Workload | Before | After | Test conditions |
| --- | --- | --- | --- |
| Finding relevant project guidance | 8 of 26 expected matches | 26 of 26 expected matches | Replay of 43 labeled requests, with no irrelevant matches. This measured retrieval of guidance. |
| Reading verification receipts, holdout A | 207.330 ms | 13.642 ms | Scoped query returned identical rows. |
| Reading verification receipts, holdout B | 210.057 ms | 12.735 ms | Scoped query returned identical rows. |

## Detailed changes since December 3

The [December 3 public snapshot](https://github.com/ScottS45/multiterminal/commit/2b635381a281c445d100b2d22686387c86ef5fee) is the comparison baseline below. Build `2026.12.29.163` is the installed reference.

### Conversation tabs, status lines, and the working dot

| What appears on the tab | What it tells you |
| --- | --- |
| **Blue or cyan top line, raised shape, and bold title** | This is the selected conversation. The accent adapts to light, dark, and high-contrast themes. Background tabs remain flat, so the active one is easier to find among several open projects. |
| **● before the title** | The conversation is working. The dot also appears on a background tab and can stay visible for active native helper work, pending approvals, or a queued compaction continuation. It clears when the conversation settles. Hovering shows “Work in progress.” |
| **Green line along the bottom of a background tab** | A response or linked-task completion is ready to revisit. Selecting the tab clears the indicator. This line and saved manual tab colors were already in the December 3 build. The new top line and working dot give separate signals for selection and ongoing activity. |
| **Outline while dragging a Task Board card** | This is the tab that will receive the task. The highlight follows the eligible target under the pointer, including a background tab. |

Rename a docked conversation directly from its tab menu. The name persists with the conversation. The existing custom tab fills and tab reordering continue to work with the updated selected-tab shape.

### Task Board, child tasks, and parallel work

- Start work on the right conversation. Drag a same-project To Do card from Tasks onto an eligible tab or its conversation drop surface. The drop cue shows where it will go, and a restored conversation waits for its composer before claiming and sending the assignment. The drop validates the card revision and eligibility before launch.
- Discuss a card without taking it over. Ordinary Send can stay linked to a same-project card that has returned to To Do, is paused, or is otherwise inactive. Use Run or Start Goal for an explicit assignment. This preserves the existing conversation and review context without taking a new claim.
- Keep the lead's work active while dispatching children. An owned queued child can supply its native assignment header without taking the lead's foreground card slot. Several independent child assignments can run in parallel. In an observed native Luna/Terra run the workers overlapped by about 60 seconds, both completion notices arrived, and the lead's active card stayed active.
- Keep identity, scope, and revision with managed dispatch. The lead chooses an eligible profile and supplies a separate child card. The app persists the reservation with the parent and child conversation identities before starting the worker. A duplicate managed dispatch for the same assignment returns the existing record. Eligible configured Luna and Terra now also have a managed Codex route with their own approval panes.
- Get a usable result back when a helper finishes. Managed results persist with the worker conversation and notify the lead. The open lead can receive a completion notice in its existing conversation when the provider and conversation state permit. Results remain available after reopening. Each worker can be stopped independently from Agent Workspace.
- Tell response completion from task completion. Helper cards show **Response ready** for a finished unlinked native response, **Review needed** when the response is back but the linked card still needs settlement, and **Task completed** when the scoped board records Done. The app reconciles older saved workers with the current card while keeping stopped, failed, and actively working states distinct. Finished unlinked workers can show their response without reloading the worker.
- Carry the real assignment through handoff. Task detail and launch instructions include the original requirements, checklist, revision, continuation notes, outcome and verification. MCP completion checks current ownership and revision, recorded evidence, and explicit confirmation that the requirements were checked. Reports and investigations can record findings as their evidence.
- Pause without losing ownership. Interrupted or temporarily blocked work can remain owned with a continuation. Resume an owned paused or queued card without reclaiming it. Explicit release returns work to To Do. The December 20 lifecycle corrections also cover unfinished checklists, ordinary turns retaining claims, and leaving queued or paused work alone.
- Find completed work more easily. Done uses local completion time and places the project with the most recently finished work first in grouped view, then its newest completions first. Completing a registered project's task can save the project version and changelog together. Repeating Done leaves the version alone.

### Antigravity conversations and cross-provider work

- Use Antigravity as a regular MultiTerminal conversation or a helper. The ACP integration uses the signed-in Antigravity CLI and its advertised model and reasoning options. The supported subscription configuration requires a personal Google account and AI Credit overages disabled. Codex and native Claude Code remain available separately.
- Find and reopen provider sessions. The app can list Antigravity history for the project and reopen or resume the same native session on a runtime that advertises those capabilities. The composer shows provider-advertised settings, and the app checks that requested choices took effect. Switching the runtime in an idle tab preserves the previous conversation in History and carries over the draft and attachments.
- Delegate in both directions. A Codex lead can send a separate card to an eligible Gemini or Claude specialist through Antigravity. An authorized Antigravity lead can send a card back to a configured Codex specialist. Both directions were exercised on isolated Task Board assignments with the saved result retrieved and independently accepted.
- Follow workers in Agent Workspace. The lead sees project helpers and their streamed output, tool activity, pending approvals, model and effort, linked card, and Stop control. Pinned headers and a persistent approval action keep the decision in view in a shallow dock. Compact toolbar links open saved and live helper views.
- Keep routine actions moving within their scope. Managed sessions can register, read their assigned card, project and inbox, and use explicitly enabled project tools. Scoped updates still use the assigned identity and current revision. Out-of-scope operations are declined. Managed work can continue once if a policy denial ended the provider response before a result. An optional approval setting records recent decisions.
- Use configured project tools. Project enablement controls the Clarion reference and source-inspection bridge, reviewed skill lookup, public-page evidence, and scoped file access. Managed CMD and .NET SDK operations can run in an offline private copy of the workspace. Project folder grants and host capabilities determine available actions.
- Steer during an active turn. On compatible Antigravity runtimes, submit a follow-up while the turn is running. The submitted text appears immediately, the composer clears, and a later provider rejection appears in the conversation. An Antigravity lead can also see its helpers while it is working.
- See five-hour and weekly account allowances. Usage distinguishes the Gemini pool and the shared Claude/GPT pool. Board observations show actual model, reasoning, duration and outcome along with same-window allowance changes when available. Quota changes can lag and can include other account activity.
- Review local evidence. Memory and skills shows project-scoped evidence for the selected session and turn, including what was available, selected, delivered, and observed. Eligible completed work can produce a local draft observation for review.

### Local helpers and provider usage

- Use Local AI directly or delegate a bounded advisory check. Configured Qwen profiles appear in the project picker and eligible roster. A linked advisory result returns in Agent Workspace without taking task ownership or closing the card. Older saved local delegations can reopen under their original lead.
- Use automatic local selection where configured. The existing helper bridge can choose an eligible local profile for routine, reasoning, or mechanical work. Explicit named profiles still select the requested profile. Local service setup, qualification, and hardware capacity affect availability.
- Open Local productivity from the dashboard. The native header opens project-scoped metadata with sample counts, time per accepted result, and resource or cost fields where measured. This helps compare recorded work in context.
- See native Claude Code usage in build .163. The result stream can provide per-model uncached input, cache reads and writes, and output. Usage records retain the invocation's task and elapsed time and deduplicate result IDs. Missing or ambiguous counts remain visible. Parser, store, and installation checks passed. An ordinary signed-in Claude Code result on the installed build remains to be verified.

### Conversation, launch, and maintenance

- Answer native Codex questions inline and use **Questions** to return to pending requests. The draft stays in the composer. Supported options and write-ins use the native request's validation.
- Choose an answer from supported short lists in a settled reply and review it before sending. The composer shows elapsed turn time, including waits, and keeps the duration of the last settled turn.
- Dictate into the composer using Windows speech. Updated composer sizing and keyboard handling improve work in compact panes.
- Rate eligible completed Codex replies through native feedback with optional preset reasons. Cancel sends nothing. This action is limited to completed handoff replies and sends without attachments.
- Clear a completed native goal automatically once work settles, so it does not block the next goal. Existing goal state is checked before clearing.
- Configure a default lead, helper limit, and project Folder Access. Folder rules support Read-only and Read/write and remain separate from the Production Folders reference list. Codex requires its Windows sandbox when using configured folder restrictions.
- Follow explicit Codex CLI updates in a terminal-style dialog with live standard output and error, exit status, and version verification. Keep the output open for inspection or copying. Completion-time evidence lookups use a windowless interpreter to avoid attaching a console.

### ChatGPT and desktop tools

- Open ChatGPT from the same Task Board card. Use it for code review, ideas, and summaries, then return to Codex on that card. MultiTerminal keeps the ChatGPT pane's own history and the saved card association while the lead retains ownership. The configured pane can call project file tools and a command route through the Codex app-server sandbox. Live sign-in and actual file and command enforcement are release checks.
- Use the separate local Desktop ChatGPT control plugin where supported. The optional desktop integration can discover projects and Codex conversations, use supported model and reasoning overrides for a turn, and read back the applied settings. A recorded disposable managed conversation exercised explicit and inherited settings through the desktop plugin. The separate desktop plugin is outside this source release.

### Release qualification

The installed build's dated title was verified on a hidden Windows desktop. The public release proposes pairing the date and sequence with the product version, for example **MultiTerminal Codex Edition · Build YYYY.MM.DD.N**.

Public validation still needs a clean Windows build and a December 3 state upgrade. The native two-helper run established overlap and foreground retention. Exact native card binding and pre-start duplicate prevention remained open on that path. The managed Codex route adds persisted card binding and retries, with focused checks and a deployment receipt. Simultaneous managed binding, cancellation, and restart recovery still need live confirmation. Also verify the integrated December 20 Task Board changes, the physical drag path, and any optional provider or sandbox capabilities advertised for the package.

### If you are upgrading from the inherited v2.1.0 tag

The [v2.1.0 tag](https://github.com/ScottS45/multiterminal/tree/v2.1.0) also predates the docked Codex workspace, saved-thread recovery, named helpers, Task Board and Attention panel, local previews, .NET 10/WebView2 build, and the December 3 history and Usage improvements. Those features were already public on December 3. See the [earlier changelog](https://github.com/ScottS45/multiterminal/blob/2b635381a281c445d100b2d22686387c86ef5fee/CODEX-CHANGELOG.md).

## December 3, 2026

### Faster conversation history

![Benchmarks for conversation listing and saving, Usage refresh, and the local learning workflow](docs/images/codex-edition-2026-12-03.png)

*Measured on local workloads. The Usage first scan takes slightly longer because it now collects additional activity details.*

- Conversation pickers and startup restore now read metadata first and load the full transcript only when a conversation is opened. Saves write JSON directly to disk before replacing the previous file.
- In a matched local replay, the first chooser listing improved from 328 ms to 142 ms. The median repeat listing improved from 282 ms to 0.66 ms. For a 0.94 MB conversation, median save time improved from 5.76 ms to 4.66 ms, and managed allocation fell from 1.89 MB to about 7.4 KB.
- On a saved session with lead, helper, and safety-review activity, reopening unchanged Usage improved from 71 ms to 13 ms. The first scan took 161 ms versus 134 ms as it collected the additional activity details.

### Usage and tool activity

- Usage now shows tool-return sizes, repeated calls, wait outcomes, compactions, task attribution, and references to the largest outputs. Saved usage stays visible before live counters arrive.
- Updated the shared launch guidance for Codex, Claude, and exported agent roles to encourage batching related searches and retrieving relevant source ranges through the existing tools. The local evidence runner supports multiple ranges per request and compact diagnostic receipts with reported test counts, while retaining complete source and logs for follow-up.

### Learning project conventions

- The separately configured Codex checkpoint and Continuity integration can now learn supported project conventions from two matching, independently recorded corrections. Verified guidance is applied to relevant work in the same project. Duplicate guidance is suppressed within the same conversation, and conflicting or higher-risk cases remain in review.
- In an isolated test, a fresh task used the corrected convention. An unrelated task and a different project received no guidance. The no-match lookup took 0.49 ms median and 2.20 ms at the 95th percentile, excluding hook startup and model time.

### Checks and measured limits

- Passed 516 application regression tests and an isolated WebView2 check. The local installation retained all 111 MCP tools. The timing figures describe local workloads. Paired local-model trials did not establish token or task-completion savings.

## December 2, 2026

### At a glance

- Conversation commands and file attachments.
- Task Board sorting, settlement, and follow-up.

### Conversations and attachments

- Added a slash-command picker, native Codex goal controls, and a conversation status command. Goals stay linked to their Task Board card while active. Use `/commands` to open the native Codex command menu for the same thread.
- Added file attachments through the file picker, paste, and drag-and-drop. Supported images show a preview. Other files retain their display name and are passed to the agent as local attachment paths.

### Task Board and profiles

- Added date, project, and manual ordering. Done cards sort by completion date, other cards sort by creation date, and project groups can collapse.
- Added task settlement after the lead and helpers finish. Fully checked cards can move to Done, while unfinished cards return to To Do with their notes and checklist. A follow-up in the owning conversation reopens the same completed card and preserves its history.
- Updated the managed lead instructions to track ownership, verification, and follow-up on the linked card.

# Earlier Codex Edition changes

## Unreleased Codex Edition

### December 1, 2026

#### Project dashboard, tabs, and saved conversations

- Added a project conversation picker that can start a new conversation, search saved conversations, or reopen a specific pane without starting a model turn. The picker displays saved context usage when available. Project cards and the conversation header provide access to the picker.
- Added project-scoped browsing of Codex Desktop history, with title search, optional archived chats, paged message previews, and **Continue in MultiTerminal**. Nested registered project roots keep their own conversations.
- Added conversation renaming, manual tab colors, and completion highlighting. The **More** menu includes the actions to set or clear a tab color, close the conversation, and resolve an ownership conflict.
- Improved restore and ownership handling so a conversation already open can be focused and a native thread does not acquire two writers. An idle conflicting pane can be closed so its app-server can release the thread.
- Refined specialist selection and conversation navigation across the dashboard and workspace. The current conversation header shows the project, lead, helpers, context usage, and Codex CLI status together.

#### Helpers, requests, and Task Board

- Added explicit **Close view** for helper monitors. Closing a view preserves helper identity, task links, and transcript history for related follow-up. An eligible completed helper view can close automatically, while helpers with pending input or unfinished linked work remain available.
- Updated the conversation renderer to show native Codex questions with their choices and optional text responses. The desktop validates answers and keeps the request pending until Codex confirms that it is resolved.
- Added collapsible Task Board sections for Suggestions, To Do, In Progress, and Done, with remembered section choices. Added a separate collapse control for the docked Tasks panel where the layout supports it.

#### Files, previews, and clipboard

- Added desktop clipboard image paste in the conversation and extended Markdown image handling for linked local artifacts. Project-specific image folders and individual file approvals retain their existing scope.
- Added explicit handling of clicked local file and folder links. Supported files can be opened in the preview, folders can open in Explorer, and other file types can be selected in Explorer without launching the file.
- Refined file-preview placement across popup and docked views.

### Conversations and terminal output

- Made the native conversation workspace the project launch surface. Dashboard navigation leaves open panes alive. The project chooser can focus an open conversation, start a new one, or reopen the latest or a specific saved conversation.
- Added Conversation, Terminal, and Side by side views for one lead session. The shared composer retains its draft when changing views. A separate Shell action opens PowerShell.
- Added native Codex App Server transport and a separate Claude Code streaming launch. The UI indicates which provider is active. Saved selections retain provider and profile, and supported model and effort settings can be changed between turns.
- Added message composition with screenshot paste, image file drop and attachment picking, plus removable previews. Supported image formats include PNG, JPEG, GIF and WebP.
- Added steering of the exact active Codex turn. A rejected steer keeps the draft. Accepted submissions are scrolled into view, and long submissions anchor at their start.
- Added inline responses to supported user-input and approval requests, with a pending-input banner and a Respond action. Requests can be replayed on view reload. Incoming requests preserve the current workspace focus.
- Added owned turn interruption, cancellation during connection, and owned backend termination as a fallback when interruption is unconfirmed. The next message can reconnect to the saved session.
- Added Markdown rendering for headings, quotations, lists, tables, links and code. Code blocks support highlighting and copying. The lead terminal retains plain message text along with reported commands, streamed output and completed tool details.
- Added paged terminal output with at most 120 entries rendered at once. Scrolling loads adjacent output and older saved history while preserving the viewport. Copy retains all loaded output. New activity records are retained beyond the former 500-record cap.
- Batched browser updates and retained unchanged message nodes. Conversation, terminal and reasoning output follow independently. User scrolling pauses follow mode, and Latest returns to current output.
- Applied the native Light or Dark theme before navigation and synchronized it across conversation, helper and board views. Added configurable toolbar actions and a More menu.

### Helpers, team profiles, and attention

- Added named native Codex helpers with saved per-conversation role instructions, model and reasoning effort. Runtime-reported identity and settings take precedence in the UI. Reopening a saved conversation retains the original helper assignments.
- Added independent helper Conversation, Activity and Terminal views. Activity entries expose reported tool details. The terminal view provides search, follow, jump-to-latest and copy controls.
- Added split, grid, expanded and docked helper layouts. Panes can be pinned, moved, hidden or reopened, with saved workspace sizing. Collapsing a monitor leaves the helper session running.
- Routed live helper output and fallback snapshots by native helper identity, including out-of-order responses. Monitor status labels distinguish live output, snapshots and failed reads.
- Added a cross-project Attention panel grouping open conversations and their helpers, pending approvals, requests for input, and reported failure states. Selecting an entry activates its existing pane.
- Added per-thread usage display for total, input, cached input, derived uncached input, output and reasoning tokens. Exposed reported context capacity, current context counts when supplied, and the account usage and reset windows. Added an optional account-window allowance that can defer Task Board delegation.
- Added role cards with purpose, expected results, skills, interests, model and effort. Search and provider filters help select profiles. A reusable starter pack is imported explicitly, and imported profiles do not overwrite existing matching profiles.

### Task Board and assignment lifecycle

![Task Board flow showing assignment, task execution or draft handoff, helper tracking, and verification](docs/images/task-board-assignment-flow.svg)

- Added a native, dockable project board with task creation, assignment, relationship display, checklist work, continuation notes, and linked evidence. Board state and helper execution state are displayed separately.
- Split ownership from execution. **Assign** records the chosen profile. **Run task** starts a conversation for the assignment. **Draft for lead** prepares a task-ID-bearing message for the user to send.
- Added native helper-to-task linking through assignment headers and dispatch events, checked against project, ancestry, owner and revision. Existing helper sessions can be linked explicitly. A helper finishing does not close its task.
- Added continuation of the same task in a new conversation using its existing notes, summary and checks. The board can open its linked lead conversation or helper monitor.
- Imported the upstream checklist graph builder and dependency-preserving merge. Explicit sibling dependencies and explanations survive append operations, and the board surfaces cycles and missing references.
- Added completion checks for outstanding general and implementation checklist items. Kept owner and revision checks for task updates. Removed the adapter's automatic AI review instruction from ordinary checklist transitions.
- Added scoped stale-task responses and one-shot idle-helper reminders. Approval and input waits count as active. Closed or completed helpers move to history and can return to the active view when reassigned.

### Session recovery and startup

- Added selection of saved open Codex panes at startup. Open-conversation references are written when panes open or close, and restoring a pane does not submit a model turn.
- Preserved original conversation identity and working directory during native resume. Missing projects are skipped, closed sessions remain available through history, and closed helpers are omitted from automatic restore.
- Added mechanical local recovery checkpoints containing references and hashes for saved conversations. Checkpoints support manual capture and optional capture at turn and stop milestones.
- Routed `/compact` and `/clear` through native Codex compaction on the original thread. An explicit next action can trigger one continuation of the same owned task after successful compaction. Ownership, revision and interruption checks run before submission.
- Moved crash-recovery transcript indexing off the startup path and added shutdown cancellation between files and embedding batches. Incomplete files are left for a later pass. Added local crash diagnostics.
- Added repository-keyed worktree-list caching with shared in-flight requests. Polling may reuse a result for up to 30 seconds. An explicit refresh reads Git again.

### Previews, project intelligence, and local control

- Added docked previews for rendered HTML, Markdown, source, text and images, with source and rendered views, tabs, refresh, zoom, path copy and external opening.
- Added modeless proposal popups from project-local HTML links and Task Board cards. Multiple proposals can open in tabs. The selected proposal can move to the docked pane. HTML runs in a static sandbox.
- Added project-local link handling and explicit approval for selected external file or folder links. Approval applies to the requested path and target type. Conversation summaries and task verification can link artifacts without treating a preview as approval.
- Added project-scoped intelligence provider bindings alongside the existing Roslyn index. Configured providers can supply Clarion or other code graph relationships, schema snapshots, and recorded research within the project's scope.
- Added MCP operations for provider status, scoped search, dependency impact, and generating, listing and reading project wikis. The bridge retains evidence provenance and freshness. Default reads do not refresh indexes or query live SQL.
- Added loopback-only REST project opening and status, with one shared launch for concurrent opens and taskbar signaling when Windows denies foreground activation.
- Added direct activation of a project conversation or helper monitor, and owner-confirmed messages to an idle existing Codex thread. The MCP `get_open_project_state` tool exposes the addressed project's open panes without starting model work.

### Build, deployment, and optional integrations

- Migrated the Windows application, test project and process harness to .NET 10. Updated the x64 deployment, executable icon, About artwork, and desktop and Start menu shortcuts.
- Added portable state and executable discovery. The launcher supports a state override, keeps existing adjacent state where present, and uses the per-user local application data directory for new installations.
- Added Codex CLI version and update status on the Dashboard and conversation header. The check is throttled and the update requires an explicit user action.
- Added an MCP deployment guard that compares installed and candidate tool inventories and definitions, checks the deployed adapter, and blocks accidental tool removals.
- Kept optional per-task worktrees, legacy worktree migration, the phone gateway, presence routing, and the Claude-based Oracle advisor available through settings. They default off and use their existing dependencies when enabled.

## Upstream v3.0.1 integration

| Upstream area | What the Codex Edition did |
| --- | --- |
| Background indexing, shutdown and port 5000 | Adapted PR #105 for background recovery and cooperative shutdown. The Codex startup path leaves the Claude webhook listener off. |
| Local REST project opening | Adapted PR #103 and the v3.0.1 duplicate-open and foreground fixes. Reused the native Codex project chooser and added pane and helper state, activation and owner-confirmed messaging. |
| Helper lifecycle, resume, idle and stale work | Adapted the lifecycle improvements around PR #100 using native Codex events, stored helper associations and explicit task ownership. Added history transitions, idle reminders and stale-task responses. |
| Compaction and continuation | Implemented the equivalent workflow with original-thread native compaction and an explicit next action. The upstream Claude terminal keystroke flow remains provider-specific. |
| Attention, usage and MCP deployment | Implemented Codex-native Attention and usage views, and adapted deployment inventory protection to the maintained MCP adapter. |
| Project relocation and multiple GitHub repositories | Deferred. Codex recovery preserves the original working directory, and multi-repository watch depends on upstream project settings and polling. |
| Claude integration and packaging | Claude-specific extra launch flags and profile machinery, the `mtclaude` command, remote control, marketplace plugin updates, and plugin installer staging were outside this integration. |

See the [upstream v3.0.1 release notes](https://github.com/ClarionLive/multiterminal/releases/tag/v3.0.1) for the complete upstream release history.
