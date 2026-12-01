# AI Browser Bridge

A Windows desktop browser that a person and an external coding agent (Claude Code, Codex, or anything that can run a
command) share. The operator browses normally. A paired agent observes and acts through a local, authenticated API and
the `bridge` CLI. Every agent action passes through one policy and approval path that the operator controls.

- **Browse** with per-customer/per-environment profiles (separate cookies and sessions; DEV/UAT/PROD badges).
- **Pair an agent** with a 6-digit code confirmed in the app. Tokens are stored with Windows DPAPI and never printed.
- **Supervise.** Risky actions pause with **Yes / No / Chat about it**. Approvals bind to the exact action, page
  version, origin, profile, agent and task, so a changed proposal or page needs a fresh approval.
- **Delegate deliberately.** Time-limited *unrestricted* leases need a warning to be acknowledged, show a red banner
  with a countdown, and can be revoked at any time. **Emergency stop**: `Ctrl+Shift+X` or `Pause`.
- **Teach by demonstration.** Recordings capture steps and annotations, never passwords or tokens, and pause on
  sign-in pages. Agents turn them into versioned procedures that the operator reviews.
- **Keep knowledge.** SQLite full-text search, proposals, review, versions, rollback, diffs, and sanitised pack
  import/export. Imported knowledge always arrives as an untrusted draft.
- **Audit everything** in an append-only, hash-chained log with verify and export.

No AI API key is needed. The external agent supplies the reasoning; the app supplies tools, state, recording and governance.

> **Limits, stated plainly.** Browser-side governance cannot guarantee that an arbitrary site won't change data. A
> button labelled "View" can still delete something on the server. Server-side least privilege is the real protection.
> An agent that also has unrestricted shell access on your machine is outside this app's security boundary. Embedded
> WebView2 sign-in may be refused by some identity providers; the app reports this and does not work around it. See
> [docs/security.md](docs/security.md) and [docs/implementation-status.md](docs/implementation-status.md).

## Prerequisites

| Requirement | Notes |
|---|---|
| Windows 10 1809+ / Windows 11, x64 | Tested on Windows 11 Pro 26200 |
| .NET 10 SDK (10.0.2xx) | To build. Published builds are self-contained. |
| Microsoft Edge WebView2 Runtime | Included with Windows 11. The app tells you if it is missing. |
| Python 3 (optional) | Only to regenerate `openapi.json` (`scripts/gen-openapi.py`) |

Nothing is installed system-wide. All data lives in `%LOCALAPPDATA%\AiBrowserBridge` (override with `AIBB_DATA_DIR`).

## Build, test, run

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build.ps1           # build everything
powershell -ExecutionPolicy Bypass -File scripts\test.ps1            # unit + integration + UI tests
powershell -ExecutionPolicy Bypass -File scripts\test.ps1 -E2E       # ...plus the live end-to-end demo
powershell -ExecutionPolicy Bypass -File scripts\run.ps1             # local test site + app
powershell -ExecutionPolicy Bypass -File scripts\run.ps1 -Isolated   # same, with a throw-away data folder
powershell -ExecutionPolicy Bypass -File scripts\e2e-demo.ps1        # scripted demo against the local test site
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Zip    # self-contained folder/zip (docs/packaging.md)
```

Or directly: `dotnet build AiBrowserBridge.sln`, then `dotnet test AiBrowserBridge.sln`.

The **local test site** (`tests/Bridge.TestSite`, http://127.0.0.1:5199) is a deterministic fixture: a form, a
contact list with delete buttons, SPA routing, frames, shadow DOM, duplicate labels, autosave, a GET link that
mutates, a POST that only reads, a delayed response, a popup, a download, prompt-injection text, and password and
token fields. Use it for demos and tests. Never use live customer systems for automated tests.

## Five-minute walkthrough

1. `scripts\run.ps1`. The app opens on the **Local Test Site** profile in **Supervised** mode.
2. In a terminal, add `src\Bridge.AgentCli\bin\Debug\net10.0-windows` to `PATH`, then:
   ```powershell
   bridge health
   bridge pair --name my-agent        # shows a code; approve the same code in the app (Diagnostics > Agents)
   ```
3. In the app, click **Confirm profile** in the bar under the toolbar. Agents can't act until you do.
4. ```powershell
   bridge task-start "Try the bridge on the test site"
   bridge navigate http://127.0.0.1:5199/contacts.html
   bridge snapshot                                   # page text + elements with refs like g2:e5
   bridge click --role button --name "Delete contact Turing"
   ```
   The delete is high risk, so an approval card appears in the app. Click **No** and the CLI exits with code 5
   (`APPROVAL_DENIED`).
5. Try **Unrestricted…** (acknowledge the warning; the red banner appears) and **Restore Safety Gates**. Try the
   emergency stop (`Ctrl+Shift+X`). Open **Teach** and **Knowledge**, and see **Diagnostics > Audit** (Verify hash chain).

**Portable:** `scripts\publish.ps1 -Portable -Zip` makes a no-install zip that keeps all its data in a `data`
folder beside the executables. See [docs/packaging.md](docs/packaging.md#portable-edition).

## Connecting Claude Code and Codex

Two ways in, both through the same policy and approvals. No API key is needed. In the app, **Help → Connect an
agent** (or F1) shows the exact commands for this machine, with Copy buttons.

- **MCP (recommended, and the way to use it from Codex):** register `bridge.exe mcp` as an MCP server and the
  agent gets native tools (`snapshot`, `click`, `fill`, ...). Setup for Claude Code and Codex: [docs/mcp.md](docs/mcp.md).
- **CLI:** the agent runs `bridge` commands through its terminal permissions.

Details and recommended permission settings: [AGENTS.md](AGENTS.md) and [CLAUDE.md](CLAUDE.md). For the CLI, in short:

1. Put `bridge.exe` on `PATH` (or call it by full path).
2. Give each agent its own token slot so their identities and audit trails stay separate:
   `$env:AIBB_AGENT = "claude"` or `$env:AIBB_AGENT = "codex"`.
3. Have the agent run `bridge pair --name "Claude Code"` (or `"Codex"`) and approve the code in the app.
4. The agent reads `bridge status` (which includes guidance) and `bridge help`, then works through tasks.

## Repository layout

```text
AiBrowserBridge.sln
src/Bridge.Core           contracts, models, state machines, redaction (no WPF/WebView2 dependency)
src/Bridge.Browser        WebView2 controller, injected page agent (Scripts/bridge-agent.js), CDP input
src/Bridge.Api            loopback HTTP API, auth, OpenAPI (openapi.json)
src/Bridge.Governance     risk classifier, policy evaluator, approvals, leases, the single ActionDispatcher
src/Bridge.Recording      demonstration capture and sanitisation
src/Bridge.Knowledge      SQLite stores, knowledge repository, search, packs
src/Bridge.Operator       questions, messages, discussions
src/Bridge.Audit          append-only hash-chained audit log
src/Bridge.AgentCli       the `bridge` CLI
src/Bridge.Desktop        WPF shell, view models, composition root
tests/                    unit, integration (real HTTP), UI (view models + real window), test site
docs/                     api, security (threat model), implementation status, packaging, troubleshooting
samples/                  knowledge pack, proposal example, policy rules, org restrictions
scripts/                  build, test, run, e2e demo, publish, OpenAPI generator
```

## Documentation

- [docs/api.md](docs/api.md): HTTP API, envelopes, error codes, CLI and examples. The schema is in
  [src/Bridge.Api/openapi.json](src/Bridge.Api/openapi.json) and is also served at `/api/v1/openapi.json`.
- [docs/mcp.md](docs/mcp.md): the MCP server (`bridge mcp`) and how to register it in Claude Code and Codex.
- [docs/security.md](docs/security.md): threat model, enforcement boundary, defaults and trade-offs.
- [docs/implementation-status.md](docs/implementation-status.md): what is tested, results, known gaps and unsupported capabilities.
- [docs/packaging.md](docs/packaging.md): Windows packaging and deployment.
- [docs/troubleshooting.md](docs/troubleshooting.md): common problems and fixes.
- [AGENTS.md](AGENTS.md) and [CLAUDE.md](CLAUDE.md): instructions for agents using the bridge and for agents working on this code.
