# Security model and threat model

## What the bridge protects, and what it can't

**Goal:** an external agent can use the browser only as far as the operator allows, every attempt is visible and
audited, and the operator can always stop it.

**Enforcement boundary.** Every agent operation enters through the loopback API and passes through one
`ActionDispatcher`. That covers reads too (snapshots, HTML, screenshots, network, console). The dispatcher runs these
steps in order:

1. validate (strict schema, unknown fields rejected)
2. idempotency
3. stale-state check
4. resolve the target read-only
5. classify risk from the resolved element and URL
6. evaluate policy
7. write the audit record (fail closed)
8. allow, ask for approval, or deny
9. re-evaluate and re-bind just before dispatch
10. execute, one action at a time per tab

There's no second path. API handlers never touch WebView2 directly.

**Outside the boundary (by design, documented):**

- **Server-side effects.** The bridge can't know what a site does with a click. A "View" button can delete. GET
  requests can mutate. Autosave can write while you type. Risk classification is a heuristic. *Server-side least
  privilege (use a read-only account for investigations) is the authoritative protection.* Read Only mode also blocks
  page-initiated POST/PUT/PATCH/DELETE in the browser, but that is defence in depth, not a guarantee. WebSocket,
  service-worker and some browser-internal traffic is not intercepted.
- **The agent's own host.** If the agent also has unrestricted shell or OS access as the same Windows user, it can do
  anything that user can do: read DPAPI-protected files, drive the UI with synthetic input, or use another browser.
  Restrict the agent's host permissions (for example, Claude Code allowing only `bridge`) when governance matters.
- **The operator.** An operator who approves everything, or grants a long unrestricted lease, gets what they approved.
  The UI makes this explicit (warnings, red banner, typed confirmation for critical deletes) but can't prevent it.
- **Identity providers.** The bridge never automates or bypasses sign-in, MFA or conditional access. Some providers
  refuse embedded WebView2. That is reported, not worked around.

## Assets

Operator sessions and cookies (per profile) · customer data shown in pages · agent tokens · policies and org
restrictions · approved knowledge · the audit trail · the operator's attention (approval fatigue is a real risk).

## Threats and mitigations

| # | Threat | Mitigation | Verified by |
|---|---|---|---|
| T1 | A web page (or anything else on the machine) calls the local API (CSRF, DNS rebinding) | Binds to `127.0.0.1` only. Host header allowlist. Any `Origin`/`Referer`/`Sec-Fetch-*` header is rejected. No CORS. Bearer token on every non-public route. | Integration tests: malicious Origin/Host, unauthenticated calls, loopback binding |
| T2 | Prompt injection: page text tells the agent to delete, approve or escalate | All page-derived content is labelled `untrusted-web-content`. Risk comes from the resolved element, never from agent claims or `intent`. The agent has **no endpoint** to approve, change mode, grant leases or edit policy. Page risk hints can only raise risk. | Integration test: agent cannot approve or grant override. E2E: injection page changes nothing. |
| T3 | Agent works around a denial or pending approval via another endpoint, a script or a URL | One dispatcher. Script/CDP are privileged and denied without a lease or explicit rule. Navigation to action-like URLs is High risk. A denied action can't execute via an alternate endpoint. | Integration test "denied action cannot execute via alternate endpoint". Unit tests for privileged gating. |
| T4 | Approval reused for something else (TOCTOU) | Approvals bind to a hash of the exact action, plus profile, origin, document generation, agent, task and expiry. The binding is re-checked just before dispatch. When the page changes, pending approvals are cancelled (`APPROVAL_INVALIDATED`; nothing runs). | Unit tests: binding and invalidation. E2E: the card closes when the page changes. |
| T5 | Stale or ambiguous targeting acts on the wrong element | Refs are tied to the document generation (`STALE_ELEMENT`). Optional `expectedDocumentGeneration` (`STALE_STATE`). Several matches give `AMBIGUOUS_TARGET` instead of a guess. | E2E steps |
| T6 | Token theft or leakage | 256-bit random token, stored server-side only as SHA-256. Client copy is DPAPI (current user) with entropy. Never printed, logged, put in URLs or exposed to pages. Pairing needs an operator-confirmed 6-digit code; the poll secret is hashed; max 5 pending; 5-minute expiry. The operator can revoke any agent. | Unit tests: pairing. UI test: token store round trip, no plaintext. |
| T7 | Secrets persisted (recordings, logs, audit, knowledge, actions) | Sensitive fields (password, token or secret-like names, autocomplete, `data-bridge-sensitive`) are never captured. Values are dropped, not masked. Redaction (bearer, JWT, key=value secrets, connection strings, URL query secrets) runs before every write. The recorder pauses on sign-in pages. Network bodies are never captured. Knowledge is sanitised on export. | Unit tests: redaction. E2E: the password and token typed during a recording are absent from both databases. |
| T8 | Imported knowledge carries malicious instructions or policy | Packs contain procedures only. A checksum detects tampering. Imports land as **untrusted drafts** that need operator approval, and they can't create or alter policies. Approved knowledge is guidance, not permission. | Unit tests: pack round trip, tamper rejection, injected policy fields ignored |
| T9 | Unrestricted access left on | Leases are time- or task-limited, held in memory only, never persisted, and revoked on exit, crash, emergency stop, Restore Safety Gates, profile switch, task end (task leases) or revoking the agent's pairing. An agent going idle does not end its lease (see "Lease lifetime" below). Only the operator can extend a lease (the banner's `+1 min` button); agents have no route to it. A red banner with a countdown is shown while active. Global, PROD and Unknown-environment leases need the typed `UNRESTRICTED`. Org restrictions can forbid leases in PROD. | UI tests: acknowledgement, typed confirmation, banner, expiry, restart safe mode |
| T10 | Runaway agent | Emergency stop (button, `Ctrl+Shift+X`, `Pause`) cancels queued and pending actions, revokes leases, and rejects new actions until the operator resumes, which returns to Supervised. An action already executing is cancelled where possible and marked `OUTCOME_UNKNOWN`; it can't be undone. | UI test: binding. E2E: keyboard stop. Unit test: stop/dispatch race. |
| T11 | Crash or restart leaves elevated state | Start-up is always Supervised, with the profile unconfirmed and no leases. Browser process crashes mark the tab, pending actions aren't replayed, and the generation is bumped. | UI test "restart safe mode". E2E close and reopen. |
| T12 | Cross-profile or cross-customer leakage | Separate WebView2 user-data folder per profile. Knowledge search is customer-scoped. Tabs outside the allowed origins are masked from agents, and so is the content of cross-origin frames from origins the profile doesn't allow. Actions in a frame are checked against the frame's own origin. Profile switches need operator confirmation. Approvals are bound to the profile, so a switch voids them. | Unit tests: profile scoping |
| T13 | Audit tampering, or acting without audit | Append-only SQLite with a SHA-256 hash chain (Verify in the UI). If the audit write fails, no mutating action runs (`AUDIT_UNAVAILABLE`); observation continues. | Integration test "audit failure". Unit tests: chain verification. |
| T14 | Resource exhaustion | Body ≤ 256 KiB, rate limits (600/min per agent, 30/min unauthenticated), 90 s request timeout, bounded snapshot and HTML sizes, bounded event replay. | Integration tests: malformed JSON, oversized body, parallel requests |
| T15 | Downloads, permission prompts, certificate errors | Downloads and site permissions need an operator prompt that defaults to No. Agents can't answer it; Enter, Esc and closing the window all decline. Files go to a per-profile folder. Certificate errors are always refused. New windows open as managed tabs. | E2E: declining a download saves nothing |
| T16 | Remote debugging exposure | No remote-debugging port. CDP is used only in process through the WebView2 API. DevTools are for the operator only. | Code review |

## Defaults and trade-offs

| Default | Why | Trade-off |
|---|---|---|
| Supervised on every start, profile unconfirmed | Safe after a restart, crash or profile change | One extra click per session |
| Medium-risk actions (typing, save) need approval in Supervised | Typing can autosave | More prompts. Use Trusted or narrow Allow rules for DEV. |
| "Yes to all fields on this page" lets one approval cover the other fields on that page for 10 minutes | Ten prompts for one form trains operators to click Yes without reading | Fills and selects on that page run unreviewed. Clicks, keys, secret fields and other pages still prompt; the page changing, stop, task end or **End** removes it |
| Unknown risk always needs approval (even in Trusted) | Unclassified controls are where surprises live | Prompts on custom widgets |
| PROD/Unknown environments raise risk by one level | Mistakes cost more there | More approvals in PROD |
| Script/CDP privileged | They can do anything the page can | Lower agent capability unless a lease is granted |
| Leases are memory-only | Never silently survive a restart | Re-grant after restarting |
| Approval timeout 10 min; submit waits 20 s, then returns 202 | Agents don't block indefinitely | Agents must poll or listen to events |
| Agent-supplied, non-sensitive field values are kept in the action history and shown on approval cards | The operator must see what will be typed, and the audit needs it | That data (for example, an email address) is stored locally in `bridge.db`. Values for sensitive fields are never stored. |
| Response headers not captured by default | Less sensitive data held | Less network detail (a setting) |
| Logs kept 14 days; audit kept indefinitely | Accountability | Disk usage. Export, then archive. |

## Organisational restrictions

`%LOCALAPPDATA%\AiBrowserBridge\settings\org-restrictions.json` (example: `samples/policies/org-restrictions.example.json`):

- prohibited origin patterns and action types
- no privileged actions in listed environments
- whether unrestricted leases are allowed in PROD

These can't be lifted from the app. An invalid file **fails closed** to strict defaults. Deploy it read-only for
standard users. Note that a user who controls their own profile folder can delete it; for real enforcement, use
Windows file permissions or managed deployment.

## Data at rest

`%LOCALAPPDATA%\AiBrowserBridge` has a current-user-only ACL:

| Path | Contents |
|---|---|
| `bridge.db` | Profiles, agents (token hashes), tasks, actions, policies, messages, recordings, knowledge |
| `audit.db` | Audit log |
| `profiles\<id>\webview` | Browser data: cookies and sessions. Never exported. |
| `profiles\<id>\downloads` | Downloads the operator allowed |
| `secrets\` | CLI tokens (DPAPI) |
| `logs\` | Redacted logs |
| `settings\` | Settings and org restrictions |

Profile deletion removes the browser data. Signing out clears cookies.

## Reporting

This is a local tool with no network service beyond loopback. Report suspected issues to the maintainer privately,
with steps to reproduce against the local test site.

## Lease lifetime and open profiles

- **Idle agents keep their lease.** The CLI is stateless, so the bridge only knows an agent is "connected" while it
  makes calls. Earlier versions revoked an agent's leases after 2 minutes without a call, which ended leases early
  whenever the agent was thinking or waiting, or the operator was away from a Remote Desktop session. A lease now runs
  for the time the operator chose. It still ends on expiry, Restore Safety Gates, emergency stop, a profile switch,
  task end (task leases), revoking the agent's pairing, and app exit. This reads the specification's "revoke on
  disconnect" as revoking the pairing, because idleness can't be told apart from a disconnect over a stateless CLI.
  Reconnecting after idleness still drops Trusted mode back to Supervised; a lease isn't affected by that.
- **A lease covers every risk level, Critical included.** Only the emergency stop, a revoked pairing, organisational
  restrictions, non-web schemes and the profile's allowed origins come before it. It no longer re-checks the address
  against the profile's allowed origins itself (policy step 3 already does), because that made pages without a web
  origin (`about:blank`, a new tab) fall through to a prompt.
- **All paired agents.** The dialog's default is a lease for every paired agent. A lease for one agent did nothing when
  a different paired identity (a CLI token slot, the MCP server, another tool) did the work, and nothing said so.
  Revoking one agent doesn't end an all-agents lease; that agent is still refused by policy step 1.
- **Prompts explain a missed lease.** If an action asks for approval while a lease is active, the approval reason and
  the policy trail say why the lease didn't apply (other agent, other tab, other task, other profile, origins typed
  into the lease).
- **`+1 min`.** Each click on the banner adds one minute to every active timed lease. It's audited (`lease.extended`)
  and published to the agent as an event. An expired or revoked lease can't be revived.
- **Open profiles.** A profile whose allowed origins are `https://*` and `http://*` (the "Open (any website)"
  template, or `*` in the profile editor) lets agents act on any web origin. Organisational prohibited origins still
  apply, non-web schemes are still refused, and risky actions still ask unless a lease is active. Classify the
  environment honestly: Unknown and PROD still raise risk and need typed confirmation for a lease. Don't use an open
  profile for a customer's tenant: its allowed origins are what keeps an agent on that tenant.
