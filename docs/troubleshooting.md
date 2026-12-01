# Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `bridge health` exits **3** ("bridge not running") | Start the app. Check `%LOCALAPPDATA%\AiBrowserBridge\bridge.discovery.json` for the port. If you use `AIBB_DATA_DIR`, set the **same** value for the app and the CLI. |
| Exit **4** `NOT_PAIRED` / `UNAUTHORIZED` | Run `bridge pair`. Each `AIBB_AGENT` slot has its own token. The operator may have revoked the agent (Diagnostics > Agents). |
| Exit **4** `SCOPE_MISSING` | The operator didn't grant that scope at pairing time. Pair again and ask for the scope. |
| Exit **5** `PROFILE_NOT_CONFIRMED` | Expected after every start or profile switch. The operator clicks **Confirm profile**. |
| Exit **5** `TASK_REQUIRED` | Run `bridge task-start "<goal>"` first. The CLI remembers the task per slot. |
| Exit **5** `MODE_DENIED` | Read Only mode allows observation only. Ask the operator to change the mode, if appropriate. |
| Exit **5** `EMERGENCY_STOP` | The operator pressed stop. Wait for them to resume; don't retry in a loop. |
| Exit **6** and nothing happens | An approval card or question is waiting in the app (the Approvals or Chat tab). Approvals expire after 10 minutes. |
| Exit **8** `STALE_STATE` / `STALE_ELEMENT` | The page changed (navigation, SPA route change, reload). Take a fresh `bridge snapshot` and use the new refs. |
| `AMBIGUOUS_TARGET` | Several elements match. Use a `ref`, add `--role`, or pass `--index`. |
| `ELEMENT_NOT_FOUND` inside a frame | Cross-origin frames are visible only if their origin is in the profile's allowed origins (see `limitations` in the snapshot). Frames nested inside a cross-origin frame and closed shadow roots aren't visible. |
| Exit **9** `TIMEOUT` / `OUTCOME_UNKNOWN` | The action may or may not have happened. Check the page before retrying. Use `--idempotency-key` for safe retries. |
| "WebView2 Runtime not found" at start-up | Install the Evergreen WebView2 Runtime (needs admin; see docs/packaging.md). |
| Sign-in page refuses to load, or says the browser isn't supported | Some identity providers or conditional-access policies block embedded browsers. This is by design; the bridge doesn't work around it. Use a supported profile/tenant, or do that part manually in your normal browser. |
| Clicks seem to do nothing on a background tab | The bridge brings the target tab to the front before input. If a site ignores synthetic input, try a different target (label or role) or ask the operator. |
| Download didn't save | Downloads need the operator to click **Save file**. Files go to `%LOCALAPPDATA%\AiBrowserBridge\profiles\<id>\downloads`. |
| Network list is missing requests | Documents, subresources and fetch/XHR are listed, including inside cross-origin frames. Service-worker requests, WebSocket traffic, beacons, and documents of frames nested inside cross-origin frames aren't. Bodies are never captured. Blocked entries can take about 3 s to appear. |
| "AI Browser Bridge is already running" | The app is single-instance per user and data folder. Close the other window or end `AiBrowserBridge.exe`. A different `AIBB_DATA_DIR` can run side by side but needs a free port. |
| Port 9876 in use | The app tries the next 10 ports and publishes the chosen one in the discovery file, which the CLI reads automatically. |
| Org restrictions don't apply | The file must be at `%LOCALAPPDATA%\AiBrowserBridge\settings\org-restrictions.json`. An invalid file applies strict fallback restrictions; check the log. |
| Codex: `pair` fails saving the token (access denied under `%LOCALAPPDATA%\AiBrowserBridge\secrets`), or later commands are unauthorised | Codex's sandbox runs commands as a separate account that can't use the operator's token. Best fix: use the MCP server instead (`bridge mcp`, registered in `~/.codex/config.toml`; see docs/mcp.md), which Codex starts outside its sandbox. Otherwise run `bridge` commands with escalated permissions (outside the sandbox) and always allow only `bridge.exe`. See AGENTS.md, "Permissions for the agent host". |
| Codex asks before every bridge tool, even with Full Access | Codex prompts for MCP tools separately from its shell approvals. Add `default_tools_approval_mode = "approve"` under `[mcp_servers.browser_bridge]` in `~/.codex/config.toml` (Help → Connect an agent includes it). The app's own approval cards still apply. |
| MCP tools return `NOT_PAIRED` | The token slot in the MCP config (`AIBB_AGENT`) has no token yet. Have the agent call `pair`, approve the code in the app, then `pair_status`. Or run `bridge pair` with the same `AIBB_AGENT`. |
| MCP tool calls time out while waiting for approval | Tools wait 45 s by default and then return `pendingApproval` with a hint to call `action_status`. If the client's tool timeout is shorter, lower `waitSeconds` or raise the client's timeout (Codex: `tool_timeout_sec`). |
| `powershell -File script.ps1` is blocked | Use `powershell -ExecutionPolicy Bypass -File ...` (this affects only that process). |
| Logs | `%LOCALAPPDATA%\AiBrowserBridge\logs` (redacted, kept 14 days). The audit is in the app: Diagnostics > Audit (verify, export). |
| Start from a clean state for testing | `scripts\run.ps1 -Isolated`, or set `AIBB_DATA_DIR` to an empty folder for both the app and the CLI. |
