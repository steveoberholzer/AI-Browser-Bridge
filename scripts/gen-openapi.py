"""Generates src/Bridge.Api/openapi.json (OpenAPI 3.0.3) from a compact route table.

Run: python scripts/gen-openapi.py   (the file is embedded into Bridge.Api and served at /api/v1/openapi.json)
Keep this table in sync with src/Bridge.Api/ApiRoutes.cs; tests/Bridge.IntegrationTests checks that every mapped route is documented.
"""
import json, pathlib

ROOT = pathlib.Path(__file__).resolve().parent.parent
ref = lambda n: {"$ref": f"#/components/schemas/{n}"}
arr = lambda s: {"type": "array", "items": s}
S, I, B, N = {"type": "string"}, {"type": "integer"}, {"type": "boolean"}, {"type": "number"}
enum = lambda *v: {"type": "string", "enum": list(v)}

schemas = {
    "Envelope": {
        "type": "object", "required": ["requestId", "status"],
        "description": "Every JSON response uses this envelope. HTTP status and `status` agree: 200 completed, 202 pendingApproval/awaitingOperator/executing, "
                       "403 denied, 409 stale page state, 429 rate limited, 503 audit or browser unavailable, 504 timeout, 422 other failures.",
        "properties": {
            "requestId": S, "status": ref("Status"), "result": {"description": "Endpoint-specific payload."},
            "error": ref("ApiError"), "actionId": S, "state": S,
        },
    },
    "Status": enum("completed", "pendingApproval", "awaitingOperator", "denied", "failed", "cancelled", "executing"),
    "ApiError": {"type": "object", "required": ["code", "message"], "properties": {
        "code": {"type": "string", "description": "Stable machine code, e.g. UNAUTHORIZED, STALE_STATE, STALE_ELEMENT, ELEMENT_NOT_FOUND, AMBIGUOUS_TARGET, "
                 "IDEMPOTENCY_CONFLICT, EMERGENCY_STOP, PRIVILEGED_CAPABILITY, APPROVAL_DENIED, APPROVAL_INVALIDATED, APPROVAL_EXPIRED, AUDIT_UNAVAILABLE, "
                 "OUTCOME_UNKNOWN, PROFILE_NOT_CONFIRMED, TASK_REQUIRED, OUT_OF_SCOPE, MODE_DENIED, POLICY_DENIED, INVALID_HOST, INVALID_ORIGIN, "
                 "PAYLOAD_TOO_LARGE, MALFORMED_JSON, RATE_LIMITED, TIMEOUT, NAVIGATION_FAILED."},
        "message": S, "retryable": B, "correlationId": S, "details": {}}},
    "ActionType": enum("navigate", "back", "forward", "reload", "click", "fill", "select", "key", "scroll", "wait", "screenshot", "inspect", "executeScript", "cdp"),
    "ElementTarget": {"type": "object", "additionalProperties": False,
        "description": "Preference order: ref (from a snapshot, generation-bound), role+name, label, testId, css, text; x/y coordinates are a last resort. "
                       "When several elements match the request fails with AMBIGUOUS_TARGET unless index is given.",
        "properties": {"ref": S, "role": S, "name": S, "label": S, "testId": S, "css": S, "text": S, "index": I, "x": N, "y": N}},
    "WaitCondition": {"type": "object", "additionalProperties": False, "properties": {
        "element": ref("ElementTarget"), "textContains": S, "urlContains": S, "state": enum("load", "idle"), "gone": B}},
    "ActionRequest": {"type": "object", "required": ["type"], "additionalProperties": False,
        "description": "Unknown fields are rejected. Fields not valid for the action type are rejected (strict per-type validation).",
        "properties": {
            "type": ref("ActionType"), "taskId": S, "tabId": {"type": "string", "description": "Defaults to the active tab."},
            "target": ref("ElementTarget"), "url": S, "value": S, "values": arr(S), "key": S, "modifiers": arr(enum("Alt", "Control", "Meta", "Shift")),
            "deltaX": N, "deltaY": N, "wait": ref("WaitCondition"),
            "script": {"type": "string", "description": "executeScript only. Privileged: requires an unrestricted lease or explicit operator rule."},
            "cdpMethod": S, "cdpParams": {"type": "object"},
            "expectedDocumentGeneration": {"type": "integer", "description": "Reject with STALE_STATE if the page changed since your snapshot."},
            "intent": {"type": "string", "description": "Shown to the operator as advisory, untrusted text. Never lowers risk."},
            "idempotencyKey": S, "timeoutMs": I}},
    "ActionResult": {"type": "object", "properties": {
        "actionId": S, "state": enum("proposed", "awaitingApproval", "discussing", "approved", "executing", "succeeded", "failed", "denied", "cancelled", "expired", "outcomeUnknown"),
        "type": ref("ActionType"), "tabId": S, "risk": enum("safe", "low", "medium", "high", "critical", "unknown", "prohibited"),
        "policy": S, "approvalId": S, "approvalExpiresUtc": {"type": "string", "format": "date-time"}, "target": S,
        "data": {"description": "Action-specific output (e.g. fill echoes non-sensitive values; screenshot returns base64)."},
        "urlAfter": S, "titleAfter": S, "documentGenerationAfter": I}},
    "Tab": {"type": "object", "properties": {"tabId": S, "documentGeneration": I, "url": S, "origin": S, "title": S, "isLoading": B, "isActive": B, "lastNavigationError": S}},
    "SnapshotElement": {"type": "object", "properties": {
        "ref": S, "tag": S, "role": S, "name": S, "type": S, "value": {"type": "string", "description": "Omitted for sensitive fields."}, "href": S,
        "sensitive": B, "disabled": B, "visible": B, "frame": S, "inShadowRoot": B, "testId": S, "riskHint": S}},
    "Snapshot": {"type": "object", "properties": {
        "tabId": S, "documentGeneration": I, "url": S, "origin": S, "title": S, "text": S, "textTruncated": B, "elements": arr(ref("SnapshotElement")),
        "frames": arr({"type": "object", "properties": {"path": S, "url": S, "crossOrigin": B, "supported": B}}), "limitations": arr(S),
        "contentTrust": {"type": "string", "enum": ["untrusted-web-content"]}, "capturedUtc": {"type": "string", "format": "date-time"}}},
    "Task": {"type": "object", "properties": {"id": S, "agentId": S, "goal": S, "profileId": S, "requestedOrigins": arr(S), "state": enum("active", "completed", "cancelled", "endedByOperator"), "createdUtc": S}},
    "Question": {"type": "object", "properties": {"id": S, "text": S, "kind": S, "options": arr(S), "state": enum("open", "answered", "cancelled", "expired"),
        "answer": S, "createdUtc": S, "answeredUtc": S, "expiresUtc": S, "taskId": S, "actionId": S}},
    "ProcedureContent": {"type": "object", "properties": {
        "purpose": S, "inputs": arr({"type": "object", "required": ["name"], "properties": {"name": S, "type": S, "required": B, "description": S}}),
        "preconditions": arr(S),
        "steps": arr({"type": "object", "required": ["intent"], "properties": {"intent": S, "verify": S, "risk": S, "locators": arr(ref("ElementTarget")), "notes": S}}),
        "exceptions": arr({"type": "object", "required": ["condition", "action"], "properties": {"condition": S, "action": S}}),
        "success": S, "businessRules": arr(S), "sourceRecordingIds": arr(S), "knownLimitations": arr(S), "evidence": arr(S), "appVersion": S}},
}

def op(summary, scope=None, body=None, params=None, responses=None, desc=None, auth=True, tag="browser"):
    o = {"summary": summary, "tags": [tag], "responses": responses or {
        "200": {"description": "completed", "content": {"application/json": {"schema": ref("Envelope")}}},
        "401": {"description": "missing/invalid token"}, "403": {"description": "denied or missing scope"}, "429": {"description": "rate limited"}}}
    if desc: o["description"] = desc
    if scope: o["x-required-scope"] = scope
    if not auth: o["security"] = []
    if body: o["requestBody"] = {"required": True, "content": {"application/json": {"schema": body}}}
    if params: o["parameters"] = params
    return o

q = lambda name, schema=S, d=None: {"name": name, "in": "query", "required": False, "schema": schema, **({"description": d} if d else {})}
pid = lambda name="id": {"name": name, "in": "path", "required": True, "schema": S}

paths = {
    "/health": {"get": op("Liveness (no auth)", auth=False, tag="meta")},
    "/openapi.json": {"get": op("This document (no auth)", auth=False, tag="meta")},
    "/pairing/requests": {"post": op("Request pairing (no auth). Returns a 6-digit code the operator must confirm in the app.", auth=False, tag="pairing",
        body={"type": "object", "required": ["agentName", "pollSecretHash"], "properties": {"agentName": S, "scopes": arr(S),
              "pollSecretHash": {"type": "string", "description": "Lower-case hex SHA-256 of a random secret only the client knows."}}})},
    "/pairing/requests/{id}": {"get": op("Poll pairing. Send the raw secret in X-Pairing-Secret. The token is returned exactly once on approval.", auth=False, tag="pairing",
        params=[pid(), {"name": "X-Pairing-Secret", "in": "header", "required": True, "schema": S}])},
    "/status": {"get": op("Bridge, agent, mode, profile, tasks, tabs, capabilities and guidance", tag="meta")},
    "/tabs": {"get": op("List tabs (tabs outside allowed origins are masked)", "browser:read"),
              "post": op("Open a tab (governed like navigation)", "browser:act", body={"type": "object", "properties": {"url": S, "taskId": S, "intent": S, "idempotencyKey": S}})},
    "/tabs/{id}/snapshot": {"get": op("Page text + interactive elements with generation-bound refs. Untrusted content.", "browser:read", params=[pid(), q("maxText", I)])},
    "/tabs/{id}/html": {"get": op("Sanitised DOM (no scripts, styles, handlers or sensitive values). Untrusted content.", "browser:read", params=[pid()])},
    "/tabs/{id}/screenshot": {"get": op("PNG screenshot (optionally clipped)", "browser:read", params=[pid(), q("x", N), q("y", N), q("width", N), q("height", N)],
        responses={"200": {"description": "image/png; X-Document-Generation header", "content": {"image/png": {"schema": {"type": "string", "format": "binary"}}}}})},
    "/tabs/{id}/network": {"get": op("Network metadata (no bodies, sensitive headers redacted)", "browser:read", params=[pid(), q("filter"), q("max", I)])},
    "/tabs/{id}/console": {"get": op("Console messages (redacted, untrusted)", "browser:read", params=[pid(), q("max", I)])},
    "/actions": {"post": op("Submit a typed browser action. All actions pass policy; may return 202 pendingApproval.", "browser:act", body=ref("ActionRequest"),
        params=[{"name": "Idempotency-Key", "in": "header", "required": False, "schema": S}],
        desc="The request waits up to ~20 s for a decision, then returns 202 with actionId; poll GET /actions/{id} or listen to events. "
             "Approvals bind to the exact payload, page generation, origin, profile, agent and task.")},
    "/actions/{id}": {"get": op("Action status and result", "browser:read", params=[pid()])},
    "/actions/{id}/cancel": {"post": op("Cancel your own queued or pending action", "browser:act", params=[pid()])},
    "/tasks": {"post": op("Start a task (required before non-observation actions)", "browser:act", tag="tasks",
        body={"type": "object", "required": ["goal"], "properties": {"goal": S, "origins": arr(S), "actionTypes": arr(ref("ActionType"))}})},
    "/tasks/{id}": {"get": op("Task status", tag="tasks", params=[pid()])},
    "/tasks/{id}/complete": {"post": op("Complete or cancel a task (ends task-scoped leases and grants)", tag="tasks", params=[pid()],
        body={"type": "object", "properties": {"summary": S, "cancelled": B}})},
    "/operator/questions": {"post": op("Ask the operator a question", "operator", tag="operator", body={"type": "object", "required": ["text"], "properties": {
        "text": S, "kind": enum("question", "clarification", "confirmation", "blocker"), "taskId": S, "actionId": S, "options": arr(S), "timeoutSeconds": I}})},
    "/operator/questions/{id}": {"get": op("Question state and answer", "operator", tag="operator", params=[pid()])},
    "/operator/messages": {"get": op("Messages for this agent", "operator", tag="operator", params=[q("since", {"type": "string", "format": "date-time"}), q("actionId")]),
        "post": op("Send a message to the operator (agents cannot post answers or approvals)", "operator", tag="operator",
            body={"type": "object", "required": ["text"], "properties": {"text": S, "kind": enum("info", "progress", "blocker", "question"), "taskId": S, "actionId": S, "threadId": S}})},
    "/events": {"get": op("Server-Sent Events: action, approval, question, message, mode, lease, knowledge and tab events. Supports Last-Event-ID replay.", tag="events",
        params=[{"name": "Last-Event-ID", "in": "header", "required": False, "schema": S}],
        responses={"200": {"description": "text/event-stream", "content": {"text/event-stream": {"schema": S}}}})},
    "/recordings": {"get": op("Recordings the operator shared with agents", "recordings:read", tag="knowledge")},
    "/recordings/{id}": {"get": op("Recording with sanitised events (untrusted)", "recordings:read", tag="knowledge", params=[pid()])},
    "/knowledge/search": {"get": op("Search approved procedures (customer-scoped)", "knowledge:read", tag="knowledge",
        params=[q("q"), q("application"), q("tags", d="comma separated"), q("includeDrafts", B), q("limit", I)])},
    "/knowledge/{id}": {"get": op("Get a procedure version (approved unless includeDrafts=true)", "knowledge:read", tag="knowledge",
        params=[pid(), q("version", I), q("includeDrafts", B)])},
    "/knowledge/proposals": {"post": op("Propose new or updated knowledge; the operator reviews it", "knowledge:propose", tag="knowledge",
        body={"type": "object", "required": ["procedureId", "title", "content"], "properties": {"procedureId": S, "baseVersion": I, "title": S, "application": S,
              "scope": enum("generic", "customer"), "tags": arr(S), "content": ref("ProcedureContent"), "rationale": S}})},
    "/knowledge/proposals/{id}": {"get": op("Proposal state", "knowledge:propose", tag="knowledge", params=[pid()])},
}

doc = {
    "openapi": "3.0.3",
    "info": {"title": "AI Browser Bridge API", "version": "1.0.0",
             "description": "Loopback-only API for paired agents. Bearer token required except for health, openapi and pairing. "
                            "Requests carrying Origin/Referer/Sec-Fetch-* headers (i.e. from web pages) are rejected. "
                            "All page-derived content is untrusted. There is no endpoint to approve actions, change mode or grant leases."},
    "servers": [{"url": "http://127.0.0.1:9876/api/v1", "description": "Default; actual port is in %LOCALAPPDATA%\\AiBrowserBridge\\bridge.discovery.json"}],
    "security": [{"bearer": []}],
    "components": {"securitySchemes": {"bearer": {"type": "http", "scheme": "bearer", "description": "Token from pairing (aibb_…). Never put it in URLs."}}, "schemas": schemas},
    "paths": paths,
}
out = ROOT / "src" / "Bridge.Api" / "openapi.json"
out.write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
print(f"wrote {out} with {len(paths)} paths")
