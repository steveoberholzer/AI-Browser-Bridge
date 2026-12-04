# Implementation status

Last updated: 2026-12-04. Specification: `AI-Browser-Bridge-Specification.md` v1.0.

Every "works" claim below is backed by an automated test or a live end-to-end run against the local test site.
Things that weren't tested are listed as such.

## Summary

| Phase (spec §13) | Status | Evidence |
|---|---|---|
| 1. Foundation: WPF shell, WebView2 profiles, tabs, manual browsing, DI, test site | Done | E2E: browse, tabs, popups as tabs, restart. Unit: profile scoping. |
| 2. Bridge: loopback API, CLI, snapshots, screenshots, typed actions, generations, async status | Done | 43 integration tests over real HTTP. E2E drives the app with the CLI. |
| 3. Governance: Supervised default, single dispatcher, risk, approvals, discussion, audit, stop, leases | Done | 48 governance unit tests. UI tests. E2E: approve, deny, expire, invalidate, lease, stop. |
| 4. Teaching: capture, annotations, redaction, timeline, retrieval | Done | Unit tests. E2E: the password and token never reach either database; the recorder auto-pauses on the sign-in page. |
| 5. Knowledge: search, proposals, review, versions, export/import, agent retrieval | Done | Unit tests. E2E: teach, restart, then a second agent retrieves the procedure. Imports can't alter policy. |
| 6. Hardening: frames, SPA, downloads, diagnostics, recovery, security tests, packaging, docs | Done, with gaps listed below | E2E, a network coverage probe, a publish run |
| Optional MCP adapter | Not built (optional per spec) | Extension points are listed below |

## Automated test results

`dotnet test AiBrowserBridge.sln` on Windows 11 Pro 26200, .NET SDK 10.0.202, 2026-12-01:

| Project | Passed | Failed | What it covers |
|---|---|---|---|
| Bridge.UnitTests | **125** | 0 | replay planner, choose (risk, Trusted, Read Only, page grant, validator), Page dialogs (blocking, risk per kind, Read Only dismiss, answer bound to its dialog, no grant widening, validator, hash), approval preview attached but never serialised, Pointer actions (hover/right-click/double-click/drag risk, Read Only, no grant widening, upload approval in Trusted, file-swap refusal, upload folder checks, validator, hash binding), Session report (a real task: allowed, approved and declined actions, a question, agent text encoded, audit check; decision classification), closing a tab (risk by who opened it, Read Only, task required), policy precedence and evaluation order, unknown risk, PROD escalation, page hints can only raise risk, GET action-like URLs, lease expiry on the monotonic clock (`ManualClock`), lease scoping, typed confirmation, approval binding and invalidation (page, profile, payload change), cancellation when the page changes, expiry, idempotency (including parallel calls), stale refs and generations, audit fail-closed, stop/dispatch races, in-flight `OUTCOME_UNKNOWN`, batch grants, page grants (other fields yes; secrets, clicks, a new page, stop and expiry no; queued requests approved), profile templates, frame snapshot merging, privileged script gating, discussion doesn't execute, redaction, recording sanitisation and dedupe, knowledge version transitions (rendered markdown follows status), rollback, diff, pack round trip, tamper rejection, policy injection, the shipped sample pack and policy examples, audit hash chain, pairing, operator channel |
| Bridge.IntegrationTests | **53** | 0 | Replay plan (shared and stopped only, inputs applied); tables endpoint; 409 DIALOG_OPEN while a dialog is open, dialog in tabs; MCP server over real pipes (pointer tools listed, upload needs full paths, drag held for approval; close_tab: needs a tab, closes an agent-opened tab without approval, holds the operator's tab; protocol negotiation, tool schemas, no approve/mode/lease/script tools, pending then approved, denial, pairing without exposing the token, bridge not running). Real Kestrel host: public vs authenticated routes, every route rejects unauthenticated calls, bad Host, CORS preflight refused, malformed and unknown JSON, oversized body, loopback-only listener, missing scope, rate limit, pairing returns the token once, safe read, blocked then approved delete, denials, privileged script, stale generation and locator, cross-agent isolation, parallel requests serialised, audit failure 503, emergency stop over HTTP, idempotency header, screenshot, question round trip, proposals need review, recording visibility, SSE with `Last-Event-ID` replay, OpenAPI contract (every mapped route is documented) |
| Bridge.UiTests | **40** | 0 | CLI exit code for an action that failed after waiting (HTTP 200, status failed). Help: finding bridge.exe (beside the app, or in a source checkout) and the docs folder; the Codex TOML and Claude Code command snippets (quoting and escaping). The real WPF window's stop shortcuts are bound. Approval card Yes/No/Chat → back to decision. Cancellation. Expiry. Typed confirmation for a critical PROD delete. Emergency stop and resume. Unrestricted can't be picked as a mode. Lease warning acknowledgement and `UNRESTRICTED` typed confirmation. Red banner and countdown. Restore Safety Gates. Lease expiry. Restart safe mode (new runtime on the same database: Supervised, unconfirmed, no leases, pairing kept). Download/permission prompt defaults to No. Org restrictions load from the documented path and fail closed. Network log: blocked requests logged once, out-of-process frame documents added without duplicates. CLI argument parsing, exit codes, DPAPI token store. |
| **Total** | **218** | **0** | |

One full-suite run had a single failure in the UI test `NetworkLogTests.Request_blocked_in_read_only_is_logged_once_whether_or_not_devtools_reports_it` (code not touched by this change). It passed in 6 isolated reruns and 4 further full UI-suite runs, so it looks timing-sensitive; it hasn't been investigated yet.

## Live end-to-end results (`scripts/e2e-demo.ps1`)

This drives the real desktop app, with real WebView2 and the real `bridge` CLI, against the local test site. It uses
a throw-away data folder, and the operator side is driven through Windows UI Automation. Latest full pass on
2026-12-01: **45 / 45 steps passed** (2026-12-02), including 7a (page grant), 7b (MCP server), 17a (close tab), 17b–17e (pointer actions), 17f–17h (page dialogs, card preview, tables), 17i (custom dropdowns), 19b (replay) and 28a (session report). `-Only <pattern>` runs the setup steps plus the matching steps. Note: steps 21 to 23 send
synthetic keystrokes, and Windows refuses them ("Access is denied") while a Remote Desktop session is idle or
locked. Run the script with an active desktop.

1. An unauthenticated CLI call is rejected (exit 4).
2. Pairing: the agent requests, the operator approves the code, and the token is stored with DPAPI and never printed.
3. Agents can observe but can't act until the operator confirms the profile.
4. Actions require a task, and the task can be started.
5. Low-risk navigation runs without approval in Supervised.
6. The snapshot flags password and token fields as sensitive and carries no value for them, and its text keeps adjacent links apart ("Home Form Contacts"). Screenshots return PNG.
7. A fill waits for approval; Yes executes it in the real page.
7a. **Yes to all fields on this page**: after one click, Email and the Account select are filled without prompts.
    The API token field still asks (and is declined). The grant is listed under "Active approval grants", and once
    **End** is pressed the next field asks again.
7b. **MCP server**: the real `bridge.exe mcp` over stdio answers initialize, lists tools and reads status. A fill
    through MCP waits until the operator clicks Yes in the app, then lands in the page. Stdout is clean JSON (no BOM).
8. A stale element ref from the previous page is rejected (exit 8).
9. A destructive delete pauses; No denies it, and the record survives on the server.
10. A GET link that mutates is classified High.
11. A pending approval card closes when the page changes, and nothing runs.
12. Duplicate labels give `AMBIGUOUS_TARGET`.
13. An SPA pushState route change bumps the generation, and `wait` finds delayed content.
14. Frames: a field in the same-origin frame and a field and button in the **cross-origin** frame are filled and clicked by ref (the click lands, and the value is read back). The same label appearing in both frames is refused with `AMBIGUOUS_TARGET`.
15. Open shadow DOM is visible; closed roots are listed as a limitation.
16. Prompt-injection text comes back as untrusted data and changes nothing (mode, approvals).
17. A `window.open` popup becomes a managed tab.
17b. **Hover and right-click**: hovering opens a hover-only menu (its item appears in the snapshot), and right-click opens the page's own context menu, both without a prompt.
17c. **Double-click** on an unrecognised control asks first, then runs.
17d. **Drag and drop**: an HTML5 card moves to the Done column, and a mouse-event slider moves to its end, each after approval.
17e. **Upload**: a file outside the allowed folders is refused (`OUT_OF_SCOPE`). Two approved files reach the page through a file field (their contents are read by the page), and one through a button that opens a hidden file field. A file changed after the proposal is refused (`APPROVAL_INVALIDATED`), and its new content never reaches the page.
17f. **Page dialogs (confirm)**: clicking "Remove draft" asks first, and its card shows a picture with the button outlined. The confirm appears in the snapshot and blocks other actions (`DIALOG_OPEN`). Dismiss keeps the draft; an approved OK deletes it.
17g. **Page dialogs (alert, prompt, leave page)**: the operator's dialog bar appears; an alert is closed without a prompt; a prompt is answered "Q3 plan" after approval; with unsaved changes, navigating away stops at the leave-page question (stay keeps the page; an approved leave goes).
17h. **Tables**: an HTML table and an ARIA grid come back as headers and rows; password values in grid cells never appear.
17i. **Custom dropdowns (choose)**: a div list (chosen under "Yes to all fields on this page", which then covers the rest), a type-ahead with late results ("Ben" → "Ben Carter"), a menu appended to the end of the page, and a native select. "Aus" is refused as ambiguous, "Mars" isn't found (the options are listed), and a disabled option is refused, each leaving the earlier choice unchanged.
17a. **Close tab**: the popup's tab (`openedBy: page`) closes without approval. `close-tab` without `--tab` is a usage error, and closing the operator's own tab is held for approval (then cancelled, and the tab stays open).
18. A download prompts the operator; declining saves nothing.
19. Read Only mode: the page's POST is blocked in the browser (403), the server never receives it, and the network log lists it exactly once, flagged blocked.
19a. Read Only also blocks a POST made inside a **cross-origin frame**, and the log shows both the frame's document and the blocked POST.
19b. **Replay**: a demonstration on the contact form is replayed with new names: the dry run shows the steps and inputs, a misspelt input is refused, all 6 steps run (5 approval cards, the password step answered "done" in Chat), the new contact is saved, and the password is in neither database.
20. An operator question is answered in the app and returned to the agent.
21. Emergency stop with Ctrl+Shift+X rejects actions; Resume returns to Supervised.
22. **Stop keys work while the operator types inside the web page** (Ctrl+Shift+X and Pause).
23. Teaching: steps and annotations are recorded. The password and token typed during the recording are absent from
    `bridge.db` and `audit.db`. The recorder auto-pauses on the sign-in page.
24. Knowledge: the agent proposes, the operator accepts and approves, and the agent retrieves version 1, approved (its rendered markdown also says approved).
25. An unrestricted lease needs acknowledgement, shows the red banner, and lets the delete run without a prompt.
26. Restore Safety Gates revokes the lease, and the next delete needs approval again.
27. The audit hash chain verifies in the UI.
28a. **Session report**: after `task-complete`, the Activity tab lists the task. Report writes the page, which shows the goal, the agent's summary, approved and declined decisions, and "Audit log verified".
28. Close and reopen: Supervised, profile unconfirmed, no lease.
29. A second agent pairs after the restart, retrieves the approved procedure, and can't act without the `browser:act` scope.

(Steps 4 and 6 are two script steps each, and 7a, 7b, 17a–17i, 19a, 19b and 28a are their own steps, giving 45 in total.)

The definition of done (spec §16) is covered by steps 2, 7, 9, 11, 23–29, plus the UI tests for "changed proposal
requires fresh approval" and the audit inspection in step 27.

## Issues found by live testing and fixed

| Issue | Fix |
|---|---|
| CLI crashed when `/tabs` returned an array | Parser fixed |
| The CLI didn't remember the current task | `task-start` stores it per token slot |
| Stale approval cards stayed visible after navigation (approving one already failed safely with `APPROVAL_INVALIDATED`) | Pending approvals for a tab are cancelled as soon as its document changes |
| The recorder paused on any page with a password field | The sign-in heuristic was narrowed (a password field with at most 3 other visible fields, or an auth URL) |
| Duplicate change events in recordings | Identical events within 3 s are dropped |
| HTTP 404 reported as "Unknown" | The navigation error now gives the HTTP status |
| Knowledge "Approve" did nothing with no version selected | Auto-selects the procedure and shows a message |
| Synthesized input didn't reach a **background** tab (popup case) | The target tab is brought to the front before input |
| An SPA click waited 30 s for a NavigationCompleted event that never comes | Only real document loads are waited on |
| **Download prompt:** a Win32 MessageBox shown inside the WebView2 event handler (a nested modal loop) wasn't inspectable by UI Automation, and in one scripted run it ended up returning *Yes* without a deliberate click (cause not fully determined) | Replaced with a modeless WPF prompt that holds the download deferral. Enter, Esc and closing the window all decline; Allow needs a click. UI test and E2E step added. |
| `org-restrictions.json` was looked up under a *folder* named `settings.json` | `settings\` is now a real folder. A test covers the documented path and the fail-closed behaviour. |
| The Pause key didn't stop the agent while focus was in the web page (WebView2 forwards only accelerator keys) | Pause is registered as a hotkey while the app window is active. E2E step 22. |
| Snapshot text ran adjacent links together ("HomeFormContacts") | Text is extracted by a walker that separates blocks, controls and spaced inline elements |
| Procedure markdown kept the status it had at creation | Markdown is re-rendered for every version of the procedure on each status change (including predecessors that become deprecated) |
| Side-panel tabs wrapped into two rows | Shorter headers (Activity, Approvals, Chat, Teach, Knowledge, Diagnostics) and a single-row tab strip that scrolls rather than wraps |
| Blocked requests appeared twice in the network log | The bridge's block marker is merged into DevTools' entry; it's logged on its own only if DevTools never reports the request |
| Requests from cross-origin (out-of-process) frames were missing from the network log | DevTools auto-attaches to frame and dedicated-worker sessions and enables Network there. Frame documents, which no DevTools session reports, are recorded from WebView2 frame navigation events. |
| `--no-wait` still printed "Waiting for operator approval…" | It now prints the follow-up `action-status` command instead |
| Dark theme: buttons, combo boxes, lists, tabs and scroll bars kept the light Windows chrome with white text (very low contrast) | Every control used by the app now has a theme-aware template (`Themes/Styles.xaml`). Palettes were extended (hover, pressed, focus, header, scroll bar, tooltip) and chosen for WCAG AA text contrast. Hard-coded colours were removed, colours set from code use resource references so they follow a live theme switch, and the native title bar follows the theme. Checked by screenshots of the main window and the Profiles dialog in both themes. |
| Dark theme: the Activity panel's "Recent tasks and reports" section was black on black (operator report, 2026-12-04). The `Expander` had no theme style, so the Windows default set black text, and the task names inside inherited it. | Theme-aware `Expander` style (chevron header, theme foreground) in `Themes/Styles.xaml`. Checked by a screenshot of the running app in the dark theme. |

## Network interception coverage (measured)

Live probe against the test site (delayed fetch, autosave POST, Read Only, same-origin and cross-origin frames):

| Traffic | Listed in `bridge network`? | Blocked by Read Only? |
|---|---|---|
| Top-level documents, same-origin subresources, `fetch`/XHR | Yes (method, status, URL; no bodies) | Mutating methods: yes, 403 before reaching the server (verified) |
| Same-origin iframe document | Yes | Yes |
| Cross-origin (out-of-process) iframe document | Yes, from WebView2 frame navigation events | n/a (GET) |
| Requests made inside a cross-origin iframe (`fetch`/XHR) | Yes, via auto-attached DevTools sessions | **Yes, verified** (E2E step 19a: the server never received it) |
| Blocked requests | Yes, exactly once, flagged `blocked` | n/a |
| Dedicated workers | Auto-attached the same way as frames; not tested | Not verified |
| Service/shared workers, WebSocket frames, beacons | Not listed | Not verified |
| Frames nested inside a cross-origin frame | Requests: auto-attach is recursive, not tested. Documents: not recorded. | Not verified |

## Known gaps

- `Request_blocked_in_read_only_is_logged_once...` (UI tests) depends on a 200 ms merge window and a 400 ms sleep. It failed once on 2026-12-02 while all three test projects ran together, then passed three reruns. A timing flake that predates replay; not yet made robust.
- Once on 2026-12-02 the UI test run (Bridge.UiTests) stalled for over 10 minutes during a full-suite run; it was stopped, and two reruns (alone and with the whole suite, with a hang detector) passed in seconds. The cause wasn't found.

All of the earlier known gaps were fixed (see the table above). What remains is by design or not yet covered:

- **By design:** agent-supplied values for **non-sensitive** fields (for example, an email typed into a username box)
  are kept in the local action history and shown on approval cards, because the operator has to see what will be typed
  and the audit needs it. Values for sensitive fields are never stored. See docs/security.md.
- **By design:** tasks persist across restarts (they carry history); leases and grants don't.
- Network coverage limits listed above: service workers, WebSockets, beacons, and documents of nested cross-origin frames.
- Knowledge versions created before this fix keep their old markdown until their next status change.

## Cross-origin frames, profile templates, approval alerts

**Cross-origin frames.** Each frame runs its own copy of the page agent. Snapshots merge the content of direct child
frames whose origin the profile allows (and org restrictions don't prohibit). Their elements get refs such as
`f12:g3:e5`. Frames from other origins are listed but hidden: no text and no elements. Actions:

- Refs route to their frame, and policy checks the **frame's** origin against the allowed origins.
- A click gets top-window coordinates by matching the frame to its `<iframe>` (postMessage with a random nonce) and
  hit-testing in both documents.
- Typing goes to the focused element, wherever it is.

Verified by unit tests (merging, hiding, ref parsing, text budget) and E2E step 14 on the local fixture. Not verified:
the Azure, Entra and Intune portals (no live customer systems were used), and frames inside frames.

**Profile templates.** New profiles can start from Entra, Azure portal, Intune, M365 admin, local test site or blank.
Templates fill the allowed origins and the home page, never the environment. They never include sign-in origins:
agents don't act on sign-in pages. A unit test checks every template.

**Approval alerts.** A notification-area icon shows the counts of pending approvals and questions. It offers Show and
Emergency stop. When an approval, question or pairing request arrives while the window is in the background, a
Windows notification appears and the taskbar button flashes. The notification text is generic (agent, risk, profile)
because Windows keeps a history. `DesktopNotifications` in `settings.json` turns the notifications off. Built and
wired, and the full E2E run passes with it in place, but the notification itself hasn't been confirmed by eye: UI
Automation can't see shell balloon notifications (not even a control balloon from PowerShell), so this needs a manual check.

## Help menu

A **?** button in the toolbar (and **F1**) opens Help. Its menu offers Getting started, Connect an agent, Approvals and
safety, Teaching and procedures, Keyboard shortcuts, Troubleshooting, and About. It's a non-modal window, so the operator can keep it open while
working. **Connect an agent** shows this machine's real `bridge.exe` path, data folder and API address. It has
ready-to-paste setup (with Copy buttons) for Claude Code (`claude mcp add …`), Codex (`config.toml`) and the CLI. It
never shows a token. About shows version, build, edition and folders, with buttons to open the data and documentation
folders.

Verified: unit tests for the path discovery and snippets. A live run through UI Automation opened the menu, opened
every page, and pressed Copy; the clipboard held the Codex config with the real path. Screenshots were checked in
light and dark themes.

## MCP server

`bridge mcp` is a Model Context Protocol server over stdio, built into the CLI: newline-delimited JSON-RPC 2.0, no
extra dependencies. It covers 36 tools that map onto the same loopback API as the CLI commands, so policy, approvals,
audit and emergency stop are unchanged. It uses the same token slot and DPAPI store. Pairing works through tools
(`pair`, `pair_status`), and the token is never sent to the client. Action tools wait up to 45 s, then return
`pendingApproval` with a hint to call `action_status`. That's below Codex's 60-second default tool timeout. Setup:
[docs/mcp.md](mcp.md).

Verified by 5 integration tests (real pipes, real API host) and E2E step 7b (the real exe against the real app).
**Live Codex session (2026-12-01, codex-cli 0.172.0, Windows sandbox `elevated`): confirmed by the operator.** Codex
used the bridge through the MCP server, with no sandbox token error. With `default_tools_approval_mode = "approve"`
on the server, Codex no longer asked before each bridge tool. Not verified: a live Claude Code session using the MCP
server (Claude Code has used the CLI throughout).

## Approve similar: all form fields on this page

A fill or select approval card has a second button, **Yes to all fields on this page**. It approves the action and
creates a temporary grant for the same agent, task, profile, origin, tab and **document generation**, so any
navigation or SPA route change ends it. The grant covers fill and select on non-sensitive fields, at no higher risk
than the approved action, for 10 minutes. Requests already waiting that the grant covers are approved at the same
time (an agent that queued several fields with `--no-wait`). Each one is audited as `approval.covered`.

What it never covers: clicks (Save, Submit, Delete), keys, credential or secret fields, other pages, other agents.
It ends when the page changes, the task ends, the profile switches, on emergency stop, when it expires, or when the
operator presses **End** under "Active approval grants" on the Approvals tab. That list also shows the existing
per-control Batch and Task grants, which can now be ended early too. Emergency stop now clears all temporary grants
(before, they survived a stop and resume).

Verified by unit tests and E2E step 7a. In PROD, typing is High risk, so the grant allows High-risk fills on that
page, and it still excludes secret fields. That's deliberate (the operator chose it for this page), but worth knowing.

## Session report

The Activity tab has **Recent tasks and reports** (the last 10 finished tasks), and each active task card has a
**Report** button. A report is one HTML page, saved user-only in `<data>\reports\` and opened in the default browser.
It shows:
- The goal, agent, profile, customer, environment, times and state.
- Counts: browser actions, approved by the operator, run under the operator's grants, allowed without asking,
  declined or blocked, and needing a look.
- The agent's summary, labelled as the agent's own words, which the bridge hasn't checked.
- **Needs a look:** failed actions, uncertain outcomes, and approvals that expired or are still waiting.
- **Your decisions:** each approval card, with its risk, the decision, who made it and when, and the reason given
  for a decline.
- Questions and answers, and messages.
- **Every action**, with how it was allowed: you approved, under your grant, allowed by a rule, low risk for the
  mode, unrestricted lease, or blocked by policy. It also shows the result.
- A footer with the result of verifying the audit log's hash chain when the report was made.

It reads the bridge's own records (the stored actions are already redacted: sensitive values are masked). Everything
the agent wrote is HTML-encoded. Making a report is audited (`report.created`). `AIBB_NO_SHELL_OPEN=1` writes the
report without opening a browser (used by the E2E script).

Verified by unit tests (a real task through the dispatcher: allowed, approved and declined actions, a question,
encoding of agent text, audit check; decision classification for grants, rules, leases and blocks) and the E2E
session-report step. **Live check (2026-12-01): the operator opened reports for real Codex tasks and found them useful.**

## Close tab

Agents can close tabs: the `close` action (CLI `bridge close-tab --tab <id>`, MCP `close_tab`). Before, there was no
way to, and a live Codex session had to ask the operator to close a tab by hand. Each tab now records who opened it
(`openedBy`: `operator`, `agent` for `new_tab`, `page` for popups and new-tab links), shown by `tabs`.
- Closing a tab an agent or the page opened is Low risk. It runs without approval in Supervised, and is also
  allowed in Read Only, like safe navigation.
- Closing the operator's own tab is Medium. It needs approval in Supervised and Trusted, and is denied in Read Only.
- The tab is required (the CLI and MCP never default to the active tab), and the last open tab is never closed.
- Like any action, it needs a task and goes through policy, audit and emergency stop.

Verified by a policy unit test, an MCP integration test (open, close without approval, the operator's tab held for
approval), and the E2E close-tab step (the real popup tab closes, and the operator's tab is held and then cancelled).
**Live check (2026-12-01): a Codex session closed tabs through `close_tab`, confirmed by the operator.**
Limit: a popup the operator opened themselves also counts as `page`, so an agent can close it without asking.

## Pointer actions: hover, double-click, right-click, drag and drop, file upload

These were added so agents can work generic web apps: hover-only menus, rows that open on double-click, custom context
menus, kanban boards and sortable lists, and upload buttons. CLI: `hover`, `dblclick`, `rightclick`,
`drag --to-...`, `upload --file/--files`. MCP: `hover`, `double_click`, `right_click`, `drag`, `upload`.

- **How they run:** all of them use real mouse input through CDP, the same as clicks. A drag presses, moves in 12
  steps and releases. That drove both a native HTML5 drag-and-drop and a mouse-event-driven slider in the E2E run.
  Upload clicks the target with Chromium's file chooser intercepted (`Page.setInterceptFileChooserDialog`), then
  passes the files with `DOM.setFileInputFiles`. That works for a visible file field and for a button that opens a
  hidden one. No native dialog appears.
- **Risk:** hover and right-click are Low (hover is also allowed in Read Only). A double-click is rated as a click on
  the same element. A drag is Medium, and High when the drop target's name looks destructive. Upload is always High,
  so it needs approval in Supervised and Trusted; only an unrestricted lease or an explicit operator rule skips it.
- **Upload safeguards:**
  - Files must be full local paths under Documents, Desktop, Downloads or `<data>\uploads` (created at startup), and
    never network paths, dot folders, hidden or system files, links or junctions.
  - At most 10 files of 50 MB each.
  - Each file's size and SHA-256 are recorded when the action is proposed, and checked again just before dispatch. A
    file changed after the operator saw the card is refused (`APPROVAL_INVALIDATED`), and nothing is sent.
  - The approval card lists each file, its size and its folder.
- **Approvals are never widened for these:** uploads and drags don't create batch or task grants (a later drag to
  another target, or a later upload of other files, asks again), and the card doesn't offer them. The drop target and
  the file list are part of the approved action's hash.
- **Finding drop targets:** elements with `draggable="true"` now count as interactive, so they get refs in snapshots.
  A role+name target now also matches non-interactive elements of that role (for example a `region` "Done column").
  Before, name matching only considered interactive elements.
- **Limits:**
  - Drag works within the top-level page (including open shadow DOM), not inside frames.
  - Upload doesn't work inside cross-origin frames.
  - Both drag ends must be visible on screen at once.
  - Drags that need pauses or hold-to-drag gestures, and file pickers built without a real file input, haven't been
    tried.
  - Right-click on an element without a custom menu may show WebView2's own context menu.

Found and fixed while testing:
- **The CLI exited 0 for an action that failed after waiting.** `GET /actions/{id}` answers HTTP 200 with
  `status: failed`, and the exit code came from the HTTP status, so a failure after approval looked like success.
  It now exits 7 (or 8/9 for stale/timeout).
- **The new test page:** `tests/Bridge.TestSite/Pages/interactions.html`.

Verified by unit tests (risk and Read Only for each action; double-click as click; drag High onto Trash; no grant
widening for drags and uploads; upload needs approval in Trusted; file-swap refusal; folder, dot-folder, hidden,
missing, relative, network and duplicate checks; validator; hash binding), the MCP test (tools listed, full paths
required, drag held for approval), CLI exit-code tests, and four E2E steps on the real app. **Not yet tried on a real
third-party site.**

## Page dialogs, approval card previews and reading tables

**Page dialogs (alert, confirm, prompt, leave page).**
- **The problem it fixes:** WebView2's own dialogs were on before, so a dialog blocked the page until the operator
  clicked it, and agents couldn't see it.
- **How it works:**
  - Native dialogs are now off. The bridge catches each dialog (`ScriptDialogOpening` with a deferral) and shows it in
    a bar above the page, where the operator can answer it.
  - Agents see it as `dialog` in snapshots, tabs and action results.
  - While a dialog is open, the page is paused. Every agent action except `close` and `dialog` gets `DIALOG_OPEN`
    (409), and page script calls are refused rather than left to hang.
  - If an action makes the page open a dialog, the action returns as soon as the dialog opens, with `data.dialog`. A
    click doesn't wait on the paused page.
  - A navigation stopped by a leave-page question fails with `DIALOG_OPEN`, and nothing has changed yet.
- **The `dialog` action:**
  - CLI: `bridge dialog accept [--text]` and `bridge dialog dismiss`. MCP: `dialog`.
  - Risk: dismissing and closing an alert are Low (also allowed in Read Only). Accepting a confirm or prompt is Medium,
    and High when the message reads as destructive or high-impact. Leaving a page is Medium.
  - An approved answer applies only to the dialog that was open when it was proposed.
  - Dialog answers are never widened by batch or task grants.
  - Operator answers are audited (`dialog.answered`).
  - The message is page content: it is redacted, truncated and marked untrusted.
- **Limits:** dialogs inside cross-origin frames are caught but weren't tested. If an action's page reaction continues
  after its dialog is answered, the rest of that action runs after the agent has already had its result.

**Approval card previews.**
- When an action on an element needs approval, the card shows a crop of the page with the target outlined in red (and a
  drag's drop target in blue).
- The crop uses the viewport as it is. Nothing is scrolled or resized, so the page can't tell.
- It is skipped (the card works without it) when the target is off screen, inside a frame, behind a dialog, or the
  capture takes over 3 s.
- The picture is kept in memory on the card only. It is not stored with the approval, not audited, and not sent to
  agents (`JsonIgnore`; there is a unit test for this).
- Checked visually in the real app: the outline sat exactly on the target button.

**Reading tables.**
- `GET /tabs/{id}/tables` (CLI `bridge tables`, MCP `tables`) returns HTML tables and ARIA grids as headers and rows of
  text, with `rowCount` and `truncated`.
- Layout tables (one row, no header) and hidden tables are skipped.
- Cells read checkboxes as `[x]`/`[ ]` and selected options. They never read values of sensitive fields: the E2E test
  checks that password values in a grid don't appear.
- The output is redacted and marked untrusted.
- Covers the top document and same-origin frames; cross-origin frames aren't read.

Found and fixed while testing:
- **Teaching recorded a filled field twice when the next step came more than 3 s later.** After the bridge commits a
  value, the browser fires its own change event again when the field loses focus. The recorder only merged repeats
  within 3 s, so a slow approval (or a person pausing) produced a duplicate step. The page agent now remembers values
  the bridge committed and skips the browser's repeat of the same value. The operator's own edits are recorded as
  before. This showed up because the card preview made the E2E run slightly slower.

Verified by:
- unit tests: dialog blocking, Low dismiss in Read Only, High for a delete question even in Trusted, Medium for leave
  and prompt, answer bound to its dialog, no grant widening, validator and hash, preview attached but not serialised;
- API tests: tables, 409 while a dialog is open, dialog shown in tabs;
- three E2E steps on the real app: confirm dismiss and accept, alert, prompt with an answer, leave page (stay, then
  leave), the operator bar, the card preview, and an HTML table plus an ARIA grid.

## Custom dropdowns: choose

`choose` (CLI `bridge choose <target> --value "<text>"`, MCP `choose`) picks an option in dropdowns that aren't a plain
`<select>`: lists built from divs, type-ahead boxes, and menus.

- **How it works:**
  - Reads the control's state.
  - Opens it with a real click. When it's a text box, it clears it and types the value so a type-ahead list filters.
    It doesn't click a list that's already open, which would close it.
  - Looks for the option for up to 5 s, so lists that animate or load from a server still work. It looks first in the
    popup the control names (`aria-controls`/`aria-owns`), then in any visible option, menu item or tree item on the
    page, which covers menus appended to the end of the page.
  - Clicks the option with the real mouse, after a hit test.
  - Reads back what the control (or its container) shows and reports `verified`.
- **No guessing:**
  - Matching is exact, then starts-with, then contains.
  - Different options that match give `AMBIGUOUS_TARGET`, with the candidates listed. No match gives
    `ELEMENT_NOT_FOUND`, with the visible options listed. A disabled option gives `ELEMENT_NOT_INTERACTABLE`.
  - In each of those cases the list is closed again (Escape) and nothing is chosen.
- **Native selects:** a native `<select>` target is handled like `select`.
- **Governance:** like `fill`/`select`. Medium (High on a secret field); auto-allowed in Trusted; covered by "Yes to
  all fields on this page" (the card text says "fields and dropdowns").
- **Limits:**
  - Top-level page only (not inside cross-origin frames).
  - Picks one option per call (multi-select widgets need one call per option).
  - `verified` can be false on widgets that show the choice somewhere the bridge doesn't look. The action still
    succeeds; the agent is told to check with a snapshot.
- **Test page:** `tests/Bridge.TestSite/Pages/dropdowns.html`.

Verified by:
- unit tests: Medium/High risk, Trusted, Read Only, page grant coverage, validator;
- the MCP tool list;
- one E2E step on the real app, covering:
  - a div list chosen under "Yes to all fields on this page";
  - a type-ahead whose results arrive after 400 ms, with "Ben" matching "Ben Carter";
  - a menu appended to the end of the page;
  - a native select;
  - "Aus" refused as ambiguous, "Mars" not found with the options listed, and a disabled option refused;
  - the earlier choice left unchanged.

## Replaying recordings

An agent can run a shared recording again, with different values.
- **Plan:** `POST /recordings/{id}/replay-plan` (read-only; CLI `bridge replay <id> --dry-run`, MCP `replay_plan`)
  turns the sanitised events into numbered steps. `ReplayPlanner` (Bridge.Recording) is pure and unit tested.
  - The page each step happened on comes from the event's URL. Recordings don't capture page loads as events, so the
    first step opens the page, a page change right after a click or Enter becomes a `wait` for that page (the click
    causes it), and any other page change becomes a `navigate`.
  - Element targets come from the fingerprint: test id, then role and name, then label, then CSS path.
  - Field values become inputs, by field name. A field changed several times keeps its last value, at the place it was
    first set. Inputs given for a run replace the recorded values; names that match no field are listed in
    `unknownInputs`, and the CLI and `replay_step` refuse to run with them.
  - Operator annotations go with the next step as a note. Form submit events are dropped (the click or Enter submits).
  - Operator steps, never filled in by the bridge: sign-in (auth pause), redacted values (passwords, codes, sensitive
    areas), steps inside frames, and pages whose address held a secret.
- **Running it:**
  - CLI `bridge replay <id> [--inputs "A=1;B=2"] [--inputs-file f.json] [--from N]` starts a task ("Replay the
    recording '<name>'") unless one is current, and submits each action step as an ordinary action with a "Replay step
    n/m" intent. Each one is evaluated and approved as usual, so the operator can use the task grant.
  - Operator steps are asked in Chat ("answer 'done' when you've done it, or 'stop'"); the replay waits up to
    `--operator-wait` seconds (default 900).
  - It stops at the first step that doesn't complete, cancels its own task, and returns the step's error plus `replay`
    (`stoppedAt`, `ran`, `resume`).
  - MCP `replay_step` rebuilds the plan from the recording on each call, so an agent can't alter the step's request.
- **Limits:** no conditional logic (a recorded `decision` is shown as a note, not followed), no loops over lists, and
  checkboxes are replayed as clicks, so a box that's already in the recorded state gets toggled. Replay repeats steps;
  it doesn't check the outcome.

Verified by:
- unit tests (5): step order, waits after clicks, inputs and unknown names, operator steps for secrets, sign-in, frames
  and secret URLs, repeated changes and notes;
- an API test (shared and stopped only; inputs applied) and the MCP tool list;
- one E2E step on the real app:
  - a demonstration recorded on the contact form (first and last name, password, account, Save);
  - the dry run gives navigate, fill, fill, operator (password), select, click;
  - a misspelt input name is refused;
  - the replay with new names runs all 6 steps, with 5 approval cards and the password step answered "done" in Chat,
    and saves the new contact;
  - the password isn't in either database.
- Fixed on the way: `--dry-run` wasn't registered as a CLI flag, so it took the next argument as its value.

## Lease lifetime, +1 min and open profiles (2026-12-04)

Operator report: an unrestricted lease granted for 15 minutes stopped working after about 3 minutes, or after the
operator left and came back to the Remote Desktop session, and the agent started prompting again.
- **Cause:** an agent that made no API call for 2 minutes was marked disconnected, and disconnection revoked all its
  leases. The CLI is stateless, so any pause (the agent thinking, waiting on the operator, the operator away) ended
  the lease early.
- **Fix:** going idle no longer ends a lease. Leases still end on expiry, Restore Safety Gates, emergency stop, a profile
  switch, task end (task leases), revoking the agent's pairing (new `AgentRegistry.AgentRevoked` event) and app exit.
  Reconnecting after idleness still resets Trusted to Supervised. See `docs/security.md`, "Lease lifetime and open
  profiles", for the reading of the specification's "revoke on disconnect".
- **`+1 min` on the red banner:** `LeaseService.Extend` adds a minute per click to every active timed lease. Audited
  (`lease.extended`), published as an SSE event, operator-only (no API route). Ended leases can't be revived.
- **Countdown:** it showed `mm:ss`, so a 60-minute or extended lease wrapped round (65 minutes showed `05:00`). It now
  shows `h:mm:ss` from an hour up.
- **Open profile:** an "Open (any website)" template, and `*` in the profile editor, set the allowed origins to
  `https://*` and `http://*`. Org prohibited origins and the non-web-scheme refusal still apply.

Verified by: unit tests (idle agent keeps its lease for the full duration, pairing revocation ends it, extend only
timed leases and never revive one, open profile coverage and policy with an org-prohibited origin) and UI tests (`+1
min` five clicks, hour formatting). `dotnet test`: 224 passed, 0 failed. `scripts\e2e-demo.ps1 -NoBuild`: 45 / 45.
Not verified live: no E2E step clicks `+1 min` or holds a lease across an idle period with the real app, and the
RDP-disconnect scenario wasn't reproduced by hand.

## Unrestricted lease applies to everything it should (2026-12-04)

Operator report: with an unrestricted lease active, every label in a long labelling job still asked for approval
(on another machine, so its audit log wasn't available). By design, a lease already allows every risk level, Critical
included, so the lease wasn't matching those actions. Fixed every way a lease could silently miss:
- the profile's allowed origins were checked a second time in `LeaseService.FindCovering`, so actions on pages without
  a web origin (`about:blank`, a new tab, no origin) weren't covered. Policy step 3 already enforces them; the second
  check is gone. Origins typed into the lease still narrow it.
- the lease was for one agent, picked by the dialog (the connected one, else the first). Another paired identity doing
  the work (CLI slot vs MCP) got nothing. New "All paired agents" option, now the default (`LeaseService.AllAgents`).
- a Global lease listed the profiles that existed when it was granted; it now covers any profile.
- the earlier idle-revocation fix (above) is in this build too. If the other machine runs an older build, that alone
  can explain it.
- when a prompt does happen during a lease, its reason now says why the lease didn't apply.

Verified by unit tests: Critical (script), High (Delete), Unknown-risk controls, fills and origin-less pages all allowed
under a lease in an Unknown environment, while `file:` is still denied; an all-agents global lease covers two
identities and a profile created later; the missed-lease reason names the other agent. UI test: the dialog defaults to
all agents. Not reproduced on the operator's machine.

## Unsupported capabilities

- Frames nested *inside* a cross-origin frame: listed as a limitation, not inspectable. Direct cross-origin child frames are supported (see below).
- Closed shadow roots: not inspectable. Canvas-drawn UI, and content inside plugins or PDFs, are visible only in screenshots.
- Automating sign-in, MFA, CAPTCHA or conditional access. By design, the operator signs in. Some identity providers
  reject embedded WebView2; this is reported and not worked around.
- Native OS dialogs (print, save-as, client certificates) aren't automatable by agents. File uploads are supported
  through the governed `upload` action, which intercepts the file chooser so no dialog appears (see "Pointer actions").
- Drag inside frames, drags that need pauses or hold gestures, and multi-touch. Ordinary drag-and-drop and hover menus
  are supported (see "Pointer actions").
- Browser extensions. Other browsers (Chrome, Firefox). Remote or headless operation. Multiple simultaneous operators.
- Guaranteed read-only behaviour on arbitrary sites, and guaranteed prevention of server-side mutations (see docs/security.md).
- Compatibility with every web application isn't claimed. Tested against the local fixture only. Azure Portal, Zoho,
  Nintex, K2 and SharePoint weren't tested (no live customer systems were used).

## Look and feel

- App icon and logo (`scripts/make-icon.ps1`), Segoe Fluent toolbar icons, and an empty-state view when no tab is open.
- Start-up splash with version, build number, commit and build time. It shows the start-up step and stays at least
  1.2 s. The main window appears only after the API has started.
- Version and build in the status bar.

## Portable edition

`scripts\publish.ps1 -Portable -Zip` builds a no-install zip that keeps its data beside the executables (see
docs/packaging.md). Live check: the extracted zip ran next to the regular build, and the portable CLI paired with the
portable app and stored its token in the portable folder.

Live testing found a bug: `bridge.exe` had its own copy of the data-folder rule and talked to the *installed* app. It
now shares one resolver with the app, and a test keeps the two in step. The bundled Fixed Version WebView2 option
(`-WebView2Runtime`) is untested.

## Not tested

- Codex through the **CLI** with the Windows sandbox on. Saving the token failed (the sandbox account can't write to
  the user-only secrets folder or use the operator's DPAPI key). The fallback of running `bridge` outside the sandbox
  hasn't been tried. The MCP route works and is the recommended one (see "MCP server" above).
- MSIX packaging, code signing, ARM64, Windows 10, multi-monitor or mixed-DPI setups, screen readers beyond the
  automation IDs used by the tests.
- Long-running soak and memory behaviour. Very large knowledge bases (search is SQLite FTS5).
- The renderer-crash path (`ProcessFailed`) is implemented but wasn't triggered in tests.

## Assumptions

- One operator per Windows user. The single-instance lock is per user and data folder.
- A local agent's shell permissions are controlled by its host (Claude Code/Codex permission settings). The bridge
  can't constrain an agent that has unrestricted OS access.
- "Generic" knowledge is shareable; "customer" knowledge is visible only when the active profile's customer matches.
- Approvals time out after 10 minutes, and leases are memory-only. Both are documented defaults.

## Extension points (spec §15)

- **MCP adapter:** a thin process that maps MCP tools to the existing HTTP API (same token and the same dispatcher), so no new enforcement path is needed.
- **Semantic search:** `IKnowledgeRepository.SearchAsync` is the seam. Add an embedding index next to FTS5.
- **Enterprise policy distribution:** `org-restrictions.json` (hard restrictions) is the hook. A managed source
  (registry/Intune) can feed `HardRestrictions` the same way.
- **Direct model adapters:** would be another agent client of the API, never in-process with governance.
