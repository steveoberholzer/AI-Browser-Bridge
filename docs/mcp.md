# MCP server

`bridge mcp` runs a [Model Context Protocol](https://modelcontextprotocol.io) server over stdio. Agents that support
MCP (Claude Code, Codex and others) then get the bridge as native tools (`snapshot`, `click`, `fill`,
`action_status`, `ask`, and so on) instead of running shell commands.

It's the same client as the CLI, so it uses the same rules:
- It talks to the same loopback API and goes through the same policy, approvals, audit and emergency stop.
- It uses the same token slot (`AIBB_AGENT`) and DPAPI-protected token store.
- It remembers the current task the same way.

Nothing in it can approve actions, change the mode, grant leases, edit policy or run script. The API has no such
routes for agents, and there are no such tools. The token is never sent to the client.

## Set it up

Use the full path to `bridge.exe`: from a build, `src\Bridge.AgentCli\bin\Debug\net10.0-windows\bridge.exe`; from
the portable zip, `bridge.exe` next to `AiBrowserBridge.exe`. Give each agent its own token slot.

**Claude Code** (user scope, so it's available in every project):

```powershell
claude mcp add --scope user browser-bridge --env AIBB_AGENT=claude -- "C:\path\to\bridge.exe" mcp
```

**Codex**: add this to `~/.codex/config.toml`:

```toml
[mcp_servers.browser_bridge]
command = 'C:\path\to\bridge.exe'
args = ["mcp"]
env = { AIBB_AGENT = "codex" }
tool_timeout_sec = 120
default_tools_approval_mode = "approve"
```

**About `default_tools_approval_mode`:** without it, Codex asks before each bridge tool, even in Full Access mode.
"Always allow" only saves a rule for that one tool (`[mcp_servers.browser_bridge.tools.<tool>] approval_mode`).
Setting it once for the server removes those prompts. That's safe here because Codex's prompt isn't the safety
check: this app still applies policy and shows its own approval card for every risky browser action. Leave the
line out if you want Codex to ask as well. `codex mcp get browser_bridge` shows the effective setting.

Codex starts MCP servers itself rather than inside the sandbox it uses for shell commands, so `bridge mcp` runs as you.
It can read the DPAPI token and the data folder, which shell commands in the sandbox can't (see
[troubleshooting](troubleshooting.md)). This is the recommended way to use the bridge from Codex. It has been confirmed
in a live Codex session (codex-cli 0.172.0, Windows sandbox `elevated`).

**Portable edition**: the MCP server finds the data folder the same way the CLI does (the portable marker next to
`bridge.exe`), so point the config at the portable `bridge.exe`.

## Pair

If the slot already has a token (from `bridge pair` with the same `AIBB_AGENT`), there's nothing to do. Otherwise
the agent calls the `pair` tool, which returns a 6-digit code. Tell the operator the code; they check that it
matches and approve it in the app (Diagnostics → Agents). The agent then calls `pair_status`, which stores the token.

## How tools behave

- Every result is the API's JSON envelope (`status`, `result` or `error`) as text. Page-derived content is marked
  `untrusted-web-content`.
- `screenshot` returns an image.
- **Waiting for the operator:** action tools wait up to `waitSeconds` (default 45, below Codex's 60-second default tool
  timeout). If the action is still pending, the result has `status: pendingApproval`, the `actionId` and a hint. The
  agent calls `action_status` to keep waiting. Pending isn't an error.
- **Errors:** denied, failed, cancelled and unauthorised results are tool errors (`isError: true`). So are
  `NOT_PAIRED`, `BRIDGE_NOT_RUNNING` and `INVALID_ARGUMENT`.
- **Targets** are objects: `{ "ref": "g4:e12" }`, `{ "role": "button", "name": "Save" }`, `{ "label": "Last name" }`,
  `{ "testId": "..." }`, `{ "css": "..." }`, `{ "text": "...", "index": 0 }` or `{ "x": 10, "y": 20 }`.
- **Common action arguments:** `intent`, `tab`, `taskId`, `expectedGeneration`, `idempotencyKey`, `waitSeconds`.
- The server reads the app's port from the discovery file on each call, so it keeps working if the app restarts on
  another port.
- Cancelling a tool call (`notifications/cancelled`) stops the wait. The action itself stays pending in the app; use
  `cancel` to withdraw it.

Tools: `status`, `tabs`, `snapshot`, `screenshot`, `html`, `network`, `console`, `task_start`, `task_status`,
`task_complete`, `new_tab`, `close_tab`, `navigate`, `back`, `forward`, `reload`, `click`, `double_click`,
`right_click`, `hover`, `drag` (`target` and `to`), `upload` (`target` and `files`, full paths), `dialog` (`accept`,
optional `text`), `tables` (`maxRows`, `index`), `choose` (`target`, `value`: custom dropdowns), `fill`, `select`, `key`, `scroll`,
`wait`, `inspect`, `action_status`, `cancel`, `ask`, `question_status`, `say`, `messages`, `knowledge_search`,
`knowledge_get`, `knowledge_propose`, `proposal_status`, `recordings`, `recording_get`, `replay_plan` (`recordingId`, `inputs`), `replay_step` (`recordingId`, `step`,
`inputs`: runs one action step, rebuilt from the recording, as a normal action), `pair`, `pair_status`.

Protocol: JSON-RPC 2.0 over stdio, one message per line. Versions 2025-11-25, 2025-06-18, 2025-03-26 and 2024-11-05
(the client's version is used when supported). Capabilities: tools. Diagnostics go to stderr; stdout carries only
protocol messages.

## Tested

- **Integration tests (`McpTests`)** drive the server over real pipes against a real API host. They cover protocol
  negotiation, tool schemas, no approve/mode/lease/policy/script tools, and pending approval then the operator's Yes
  then completed. They also cover denial as a tool error, argument errors, the screenshot image, pairing through
  tools without the token reaching the client, and the bridge not running.
- **E2E step 7b** starts the real `bridge.exe mcp` against the real app. It checks initialize, the tool list and
  status, and a fill that waits until the operator clicks Yes in the app and then lands in the page. It also checks
  that stdout is clean JSON (no BOM).

- **Live Codex session:** confirmed working by the operator. Codex used the bridge through `bridge mcp`, with no
  sandbox token error. With `default_tools_approval_mode = "approve"`, there were no per-tool Codex prompts.

Not yet tested with a live Claude Code session using MCP (Claude Code has used the CLI).
