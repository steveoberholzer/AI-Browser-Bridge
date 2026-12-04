# AI Browser Bridge: local API

The desktop app hosts an HTTP API **in process**, bound to **127.0.0.1 only** (default port 9876; if that port is
busy it tries the next 10 and writes the chosen one to `%LOCALAPPDATA%\AiBrowserBridge\bridge.discovery.json`).

- Base URL: `http://127.0.0.1:9876/api/v1`
- Machine-readable schema: [`src/Bridge.Api/openapi.json`](../src/Bridge.Api/openapi.json) (OpenAPI 3.0.3), also
  served at `GET /api/v1/openapi.json`. A contract test checks that every mapped route is documented.
- The `bridge` CLI wraps every endpoint (`bridge help`). Agents should normally use the CLI.

## Transport rules

| Rule | Behaviour |
|---|---|
| Binding | `127.0.0.1` only. Never `0.0.0.0` or `::`. |
| Host header | Must be `127.0.0.1:<port>` or `localhost:<port>`, otherwise `400 INVALID_HOST` (DNS-rebinding defence). |
| Browser callers | Requests carrying `Origin`, `Referer` or `Sec-Fetch-*` headers are rejected (`403 INVALID_ORIGIN`). There is no CORS. Web pages, including pages inside the bridge's own browser, can't call the API. |
| Auth | `Authorization: Bearer aibb_…` on everything except `/health`, `/openapi.json` and `/pairing/*`. Tokens are stored as SHA-256 hashes on the server side. Never put tokens in URLs. |
| Scopes | `browser:read`, `browser:act`, `operator`, `knowledge:read`, `knowledge:propose`, `recordings:read`. The operator can remove scopes at pairing time. |
| Limits | Body ≤ 256 KiB (`413 PAYLOAD_TOO_LARGE`), 600 req/min per agent and 30 req/min unauthenticated (`429 RATE_LIMITED`), 90 s request timeout (`504`). Unknown JSON fields are rejected (`400`). |
| Content trust | Anything taken from a page (text, DOM, console, network metadata, recordings) is `untrusted-web-content`. |

There is **no** endpoint to approve or deny actions, answer questions, change the mode, grant or revoke leases,
create or edit policies, read files, or run shell commands. Those are operator-only, in the desktop UI.

## Envelope

```json
{ "requestId": "req-…", "status": "completed", "result": { … } }
{ "requestId": "req-…", "status": "pendingApproval", "actionId": "act-…", "result": { "risk": "high", "approvalExpiresUtc": "…" } }
{ "requestId": "req-…", "status": "denied", "error": { "code": "APPROVAL_DENIED", "message": "The operator declined: wrong record", "retryable": false } }
```

| `status` | HTTP (action submit) | Meaning |
|---|---|---|
| `completed` | 200 | Done. `result` holds the outcome. |
| `pendingApproval` | 202 | Waiting for the operator's Yes/No/Chat. Poll `GET /actions/{id}` or listen to events. |
| `awaitingOperator` | 202 | The operator opened a discussion ("Chat about it"). |
| `executing` | 202 | Approved and running. |
| `denied` | 403 | Policy, mode, hard restriction, emergency stop or operator said no. Don't work around it. |
| `failed` | 409 (stale), 422, 503, 504 | See `error.code`. `TIMEOUT` and `OUTCOME_UNKNOWN` mean the action may have happened; verify it. |
| `cancelled` | 200 | Cancelled by you or the operator, or voided because the page changed. |

`POST /actions` waits up to about 20 s for a decision before returning `202`. Approvals expire after 10 minutes.

## Error codes

`UNAUTHORIZED` · `FORBIDDEN` · `SCOPE_MISSING` · `INVALID_REQUEST` · `MALFORMED_JSON` · `NOT_FOUND` · `STALE_STATE`
(page changed since `expectedDocumentGeneration`) · `STALE_ELEMENT` (ref from an older page) · `ELEMENT_NOT_FOUND`
· `AMBIGUOUS_TARGET` (several matches; refine or pass `index`) · `ELEMENT_NOT_INTERACTABLE` · `IDEMPOTENCY_CONFLICT`
· `RATE_LIMITED` · `TIMEOUT` · `EMERGENCY_STOP` · `AGENT_REVOKED` · `HARD_RESTRICTION` · `OUT_OF_SCOPE` ·
`ORIGIN_NOT_ALLOWED` · `PROFILE_NOT_CONFIRMED` · `TASK_REQUIRED` · `TASK_INACTIVE` · `POLICY_DENIED` · `MODE_DENIED`
· `PRIVILEGED_CAPABILITY` (script/CDP) · `APPROVAL_DENIED` · `APPROVAL_EXPIRED` · `APPROVAL_INVALIDATED` (the action,
page, origin, profile or task changed after approval; nothing ran) · `CANCELLED` · `BROWSER_UNAVAILABLE` ·
`BROWSER_CRASHED` · `NAVIGATION_FAILED` · `SCRIPT_ERROR` · `UNSUPPORTED` · `AUDIT_UNAVAILABLE` (fail closed: no mutating
action runs if it can't be audited) · `OUTCOME_UNKNOWN` · `INVALID_HOST` · `INVALID_ORIGIN` · `PAYLOAD_TOO_LARGE` ·
`CONFLICT` · `INTERNAL_ERROR`.

## Endpoints

| Method & path | Scope | Purpose |
|---|---|---|
| `GET /health` | none | Liveness |
| `GET /openapi.json` | none | Schema |
| `POST /pairing/requests` | none | `{agentName, scopes?, pollSecretHash}` → `{id, code}`. The operator compares the code. |
| `GET /pairing/requests/{id}` | `X-Pairing-Secret` header | Pending, rejected, expired, or approved with the token (returned once). Pairings expire after 5 minutes; at most 5 can be pending. |
| `GET /status` | any | Bridge version, your agent and scopes, mode, effective mode, lease, emergency stop, profile and confirmation, your tasks, pending approvals, tabs, capabilities, guidance |
| `GET /tabs` · `POST /tabs` | read · act | List tabs (tabs outside the profile's origins are masked; `openedBy` is `operator`, `agent` or `page`) · open a tab (governed like a navigation). Close a tab with the `close` action. |
| `GET /tabs/{id}/snapshot?maxText=` | read | Text and interactive elements with generation-bound refs, frames, limitations |
| `GET /tabs/{id}/html` | read | Sanitised DOM (no scripts, styles, handlers, hidden inputs or sensitive values) |
| `GET /tabs/{id}/screenshot?x&y&width&height` | read | PNG with an `X-Document-Generation` header |
| `GET /tabs/{id}/network?filter&max` | read | Request metadata only; sensitive headers are redacted and bodies are never captured |
| `GET /tabs/{id}/console?max` | read | Console messages (redacted) |
| `GET /tabs/{id}/tables?maxRows&index` | read | Tables (`<table>`) and grids (`role=table/grid/treegrid`) as `headers` and `rows` of text, with `rowCount` and `truncated` (default 100 rows, max 1000). Untrusted, redacted; values of sensitive fields in cells are never read; checkboxes read as `[x]`/`[ ]`. Top document and same-origin frames only. `DIALOG_OPEN` (409) while a dialog is open. |
| `POST /actions` | act | Submit a typed action (below). Supports the `Idempotency-Key` header or an `idempotencyKey` field. |
| `GET /actions/{id}` · `POST /actions/{id}/cancel` | read · act | Status · cancel your own queued or pending action |
| `POST /tasks` · `GET /tasks/{id}` · `POST /tasks/{id}/complete` | act | Task lifecycle. Completing a task ends task-scoped rules and leases. |
| `POST /operator/questions` · `GET /operator/questions/{id}` | operator | Ask the operator and read the answer |
| `GET/POST /operator/messages` | operator | Messages to and from the operator (you can't post answers or approvals) |
| `GET /events` | any | Server-Sent Events, filtered to your agent; supports `Last-Event-ID` replay |
| `GET /recordings` · `GET /recordings/{id}` | recordings:read | Recordings the operator shared, sanitised |
| `POST /recordings/{id}/replay-plan` | recordings:read | Read-only. Body `{"inputs": {"Field name": "value"}}` (optional, max 100). Returns the recording as numbered `steps`: `kind` `action` (with an `action` request to submit to `POST /actions`, approved like any other) or `operator` (sign-in, unrecorded or secret values, steps inside frames: no request). Also `inputs` (recorded field values: `name`, `recorded`, `value`, `changed`), `unknownInputs`, `notes` (the operator's annotations) and `gaps`. A page change right after a click or Enter becomes a `wait` for that page; any other page change becomes a `navigate`. Targets use the recorded test id, then role and name, then label, then CSS path. |
| `GET /knowledge/search?q&application&tags&includeDrafts&limit` | knowledge:read | Full-text search of approved procedures (customer-scoped) |
| `GET /knowledge/{id}?version&includeDrafts` | knowledge:read | One procedure version with rendered markdown |
| `POST /knowledge/proposals` · `GET /knowledge/proposals/{id}` | knowledge:propose | Propose a new procedure or version; the operator reviews it |

## Actions

```json
{
  "type": "click",
  "taskId": "task-…",
  "tabId": "tab-1",
  "target": { "role": "button", "name": "Save" },
  "expectedDocumentGeneration": 7,
  "intent": "save the new contact",
  "idempotencyKey": "create-contact-hopper-1"
}
```

| `type` | Fields | Base risk (from the resolved element/URL, never from `intent`) |
|---|---|---|
| `navigate` | `url` | Low (same or allowed origin); Medium (other origin when the profile lists none); **High** if the URL looks like an action (`delete`, `remove`, `logout`, `approve`, `action=`, `/do/`, …); Prohibited for non-http(s) schemes |
| `back`, `forward`, `reload` | | Low |
| `choose` | `target` (the dropdown: combobox, button or input that opens the list), `value` (the option's visible text) | Medium, like `fill`/`select` (High on a secret field); covered by "all form fields on this page". Opens the control with a real click (types `value` first when it's a text box, so type-ahead lists filter), waits up to 5 s for the option, matches its name exactly, then by starts-with, then by contains, and clicks it. Several different matching options → `AMBIGUOUS_TARGET`; none → `ELEMENT_NOT_FOUND` listing the visible options; a disabled option → `ELEMENT_NOT_INTERACTABLE` (the list is closed again in each case, nothing chosen). Result: `chosen`, `shown` and `verified` (the control or its container shows the choice). A native `<select>` is handled like `select`. Top-level page only (not inside cross-origin frames). |
| `hover` | `target` | Low (allowed in Read Only) |
| `dialog` | `accept` (true = OK / Leave, false = Cancel / Stay), `value` (a prompt's answer, with accept only) | Answers the dialog the page is showing (`dialog` in snapshots, tabs and action results). Dismissing and closing an alert are Low (allowed in Read Only); accepting a confirm or prompt is Medium, High when the message reads as destructive or high-impact; leaving a page is Medium. The answer applies only to the dialog that was open when proposed (`APPROVAL_INVALIDATED`/`STALE_STATE` otherwise). Never covered by batch/task grants. While a dialog is open every other action except `close` gets `DIALOG_OPEN` (409). An action that makes the page open a dialog returns as soon as it opens, with `data.dialog`; a navigation stopped by a leave-page question fails with `DIALOG_OPEN` and nothing has changed yet. |
| `doubleClick` | `target`, `modifiers` | As for `click` on the same element |
| `rightClick` | `target`, `modifiers` | Low (opens a context menu; choosing an item is a separate click) |
| `drag` | `target`, `destination` (element targets, not coordinates) | Medium; High when the drop target's name looks destructive (trash, bin, delete, remove, archive, discard). Both elements must be visible together and in the top-level page. Never covered by batch/task grants. |
| `upload` | `target` (the upload button or file field), `files` (1–10 full local paths) | **High, always.** Files must be in Documents, Desktop, Downloads or `<data>\uploads`; not in a dot folder, not hidden or system, not a link or junction, at most 50 MB each (`OUT_OF_SCOPE`, `NOT_FOUND` or `INVALID_REQUEST` otherwise). Each file's SHA-256 is recorded when proposed, and the upload fails with `APPROVAL_INVALIDATED` if a file changed before dispatch. Never covered by batch/task grants. The target is clicked with Chromium's file chooser intercepted, so no native dialog appears. |
| `close` | (the tab is `tabId`, required in practice: the CLI and MCP refuse to guess) | Low when an agent or the page opened the tab (`openedBy` is `agent` or `page`); Medium when the operator opened it (approval in Supervised, denied in Read Only). The last open tab is never closed (`INVALID_REQUEST`). |
| `click` | `target` | High: destructive names (delete, remove, purge, reset, disable, archive, …) and high-impact names (deploy, publish, grant, pay, approve, send, submit, restart, …), and links whose URL looks like an action. Medium: mutating names (save, create, update, apply, …), submit buttons, toggles, cross-origin links. Low: ordinary same-origin links and navigational controls. **Unknown**: unrecognised controls, `javascript:` links, coordinate clicks. |
| `fill` | `target`, `value` | Medium; High for password/secret fields (the value is never stored) |
| `select` | `target`, `values` | Medium |
| `key` | `key`, `modifiers`, optional `target` | Low for Tab, Escape, arrows, Page/Home/End without modifiers; otherwise Medium (Enter may submit) |
| `scroll`, `wait`, `screenshot`, `inspect` | | Safe |
| `executeScript` | `script` | Critical and **privileged**: denied unless an unrestricted lease or an explicit operator rule covers it |
| `cdp` | `cdpMethod`, `cdpParams` | Critical and **privileged** (as above) |

Adjustments: in **PROD and Unknown-environment** profiles, Medium becomes High and High becomes Critical. A page may
mark a control as riskier (`data-bridge-risk`), but it can never lower the risk. Operator rules can classify specific
controls (for example, "Prohibited" for deletes in PROD).

Elements inside cross-origin child frames have refs prefixed with their frame (`f12:g3:e5`). They appear only when
the frame's origin is in the profile's allowed origins, and actions on them are checked against that origin. A semantic
target that matches in more than one frame is `AMBIGUOUS_TARGET`.

**Targets** (in order of preference): `ref` from the current snapshot → `role` + `name` → `label` → `testId` → `css`
→ `text` → `x`/`y`. If several elements match, you get `AMBIGUOUS_TARGET` unless you pass `index`. Risk is always
computed from the **resolved element and URL**, never from your `intent`.

**Mode effects:** *Read Only* allows Safe actions and Low-risk navigation only, and the browser also blocks
page-initiated POST/PUT/PATCH/DELETE requests with a 403. *Supervised* (the default) allows Safe and Low and asks for
everything else. *Trusted* also allows Medium click/fill/select/key/navigate and asks for High, Critical and Unknown.
An operator-granted *unrestricted lease* allows actions within its scope without prompts, except hard restrictions and
Prohibited actions. **Critical destructive** actions need the operator to type `DELETE` before Yes is accepted.

## Events (`GET /events`)

`text/event-stream`, `id:` = sequence number. Reconnect with `Last-Event-ID` to replay missed events (from a bounded
in-memory buffer; if the gap is too large you get an `event: reset` and should re-read status and pending actions). Types: `action.updated`, `approval.requested`,
`approval.decided`, `discussion.message`, `question.updated`, `question.answered`, `operator.message`, `task.updated`,
`mode.changed`, `emergency.stop`, `emergency.resume`, `lease.granted`, `lease.extended`, `lease.revoked`, `profile.changed`,
`tab.updated`, `recording.updated`, `knowledge.updated`, `heartbeat`.

```powershell
bridge events --seconds 60          # JSON lines
```

## Examples

PowerShell with raw HTTP (the CLI does all of this for you):

```powershell
$token = "<from pairing; keep it out of history and logs>"
$h = @{ Authorization = "Bearer $token" }
Invoke-RestMethod http://127.0.0.1:9876/api/v1/status -Headers $h
$task = Invoke-RestMethod http://127.0.0.1:9876/api/v1/tasks -Method Post -Headers $h -ContentType application/json `
        -Body '{"goal":"inventory contacts"}'
Invoke-RestMethod http://127.0.0.1:9876/api/v1/actions -Method Post -Headers $h -ContentType application/json `
        -Body (@{ type = "navigate"; url = "http://127.0.0.1:5199/contacts.html"; taskId = $task.result.id } | ConvertTo-Json)
```

CLI:

```powershell
bridge snapshot --max-text 5000
bridge click --ref g3:e12 --expected-generation 3 --intent "open the contact"
echo $secret | bridge fill --label "API key" --value-stdin
bridge action --file action.json --no-wait          # then: bridge action-status <id> --wait 300
bridge ask "Two contacts are called Turing. Which one?" --options "first,second,stop" --wait 600
bridge knowledge-propose --file samples\knowledge\proposal-example.json
```
