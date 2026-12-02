using System.Globalization;
using System.Net;
using System.Text;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Knowledge;

/// <summary>How an action came to run (or not), in the operator's terms.</summary>
public enum ReportDecision
{
    ApprovedByYou, DeclinedByYou, NoResponse, ApprovalWithdrawn, AwaitingYou,
    UnderYourGrant, AllowedByRule, AllowedByMode, AllowedByLease, BlockedByPolicy, Other,
}

public sealed record SessionReportData
{
    public required AgentTask Task { get; init; }
    public string AgentName { get; init; } = "";
    public BrowserProfile? Profile { get; init; }
    public IReadOnlyList<ActionRecord> Actions { get; init; } = [];
    public IReadOnlyDictionary<string, ApprovalRequest> Approvals { get; init; } = new Dictionary<string, ApprovalRequest>();
    public IReadOnlyList<OperatorQuestion> Questions { get; init; } = [];
    public IReadOnlyList<OperatorMessage> Messages { get; init; } = [];
    /// <summary>Result of verifying the audit log's hash chain when the report was made; null if not checked.</summary>
    public (bool Valid, long CheckedCount, string? Problem)? AuditCheck { get; init; }
    public DateTimeOffset GeneratedUtc { get; init; }
    public string GeneratedBy { get; init; } = "";
}

/// <summary>Reads a task's stored history for the session report. Read-only; nothing is changed.</summary>
public sealed class SessionReportStore(BridgeDatabase db)
{
    public IReadOnlyList<AgentTask> RecentTasks(int max) =>
        db.QueryJson("SELECT Json FROM Tasks ORDER BY CreatedUtc DESC LIMIT $m", ("$m", max))
            .Select(j => BridgeJson.Deserialize<AgentTask>(j)!).ToList();

    public SessionReportData? Load(string taskId, IReadOnlyList<AgentIdentity> agents, IReadOnlyList<BrowserProfile> profiles, DateTimeOffset now, string generatedBy)
    {
        var task = db.QueryJson("SELECT Json FROM Tasks WHERE Id=$t", ("$t", taskId)).Select(j => BridgeJson.Deserialize<AgentTask>(j)).FirstOrDefault();
        if (task is null) return null;
        var actions = db.QueryJson("SELECT Json FROM Actions WHERE TaskId=$t ORDER BY CreatedUtc", ("$t", taskId))
            .Select(j => BridgeJson.Deserialize<ActionRecord>(j)!).ToList();
        var approvals = db.QueryJson("SELECT Json FROM Approvals WHERE ActionId IN (SELECT Id FROM Actions WHERE TaskId=$t) ORDER BY CreatedUtc", ("$t", taskId))
            .Select(j => BridgeJson.Deserialize<ApprovalRequest>(j)!).GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.Last());
        var questions = db.QueryJson("SELECT Json FROM OperatorQuestions WHERE json_extract(Json,'$.taskId')=$t ORDER BY CreatedUtc", ("$t", taskId))
            .Select(j => BridgeJson.Deserialize<OperatorQuestion>(j)!).ToList();
        var messages = db.QueryJson("""
            SELECT Json FROM OperatorMessages
            WHERE json_extract(Json,'$.taskId')=$t OR ActionId IN (SELECT Id FROM Actions WHERE TaskId=$t)
            ORDER BY CreatedUtc
            """, ("$t", taskId)).Select(j => BridgeJson.Deserialize<OperatorMessage>(j)!).ToList();
        return new SessionReportData
        {
            Task = task,
            AgentName = agents.FirstOrDefault(a => a.Id == task.AgentId)?.Name ?? actions.FirstOrDefault()?.AgentName ?? task.AgentId,
            Profile = profiles.FirstOrDefault(p => p.Id == task.ProfileId),
            Actions = actions, Approvals = approvals, Questions = questions, Messages = messages,
            GeneratedUtc = now, GeneratedBy = generatedBy,
        };
    }
}

/// <summary>
/// One-page HTML summary of what an agent did during a task and what the operator decided. Everything the agent or a
/// page supplied (goal, intents, summary, questions, target names) is HTML-encoded and labelled as the agent's words.
/// </summary>
public static class SessionReport
{
    public static ReportDecision Decide(ActionRecord a, ApprovalRequest? ap)
    {
        if (ap is not null)
            return ap.State switch
            {
                ActionState.Denied => ReportDecision.DeclinedByYou,
                ActionState.Expired => ReportDecision.NoResponse,
                ActionState.Cancelled => ReportDecision.ApprovalWithdrawn,
                ActionState.AwaitingApproval or ActionState.Discussing => ReportDecision.AwaitingYou,
                _ => ap.DecidedBy is null ? ReportDecision.Other : ReportDecision.ApprovedByYou,
            };
        if (a.State == ActionState.Denied) return ReportDecision.BlockedByPolicy;
        var reason = a.PolicyReason ?? "";
        if (reason.StartsWith("Allowed by rule", StringComparison.Ordinal))
            return reason.Contains("grant from approval", StringComparison.Ordinal) || reason.Contains("Form fields on this page", StringComparison.Ordinal)
                ? ReportDecision.UnderYourGrant : ReportDecision.AllowedByRule;
        if (reason.StartsWith("Unrestricted lease", StringComparison.Ordinal)) return ReportDecision.AllowedByLease;
        if (reason.Contains(" mode permits ", StringComparison.Ordinal)) return ReportDecision.AllowedByMode;
        return ReportDecision.Other;
    }

    public static string Label(ReportDecision d) => d switch
    {
        ReportDecision.ApprovedByYou => "You approved",
        ReportDecision.DeclinedByYou => "You declined",
        ReportDecision.NoResponse => "Expired (no answer)",
        ReportDecision.ApprovalWithdrawn => "Approval withdrawn",
        ReportDecision.AwaitingYou => "Waiting for you",
        ReportDecision.UnderYourGrant => "Under your grant",
        ReportDecision.AllowedByRule => "Allowed by a rule",
        ReportDecision.AllowedByMode => "Allowed (low risk)",
        ReportDecision.AllowedByLease => "Unrestricted lease",
        ReportDecision.BlockedByPolicy => "Blocked by policy",
        _ => "Other",
    };

    public static string Describe(ActionRecord a)
    {
        var r = a.Request;
        var target = TargetText(a);
        return r.Type switch
        {
            ActionType.Fill => $"Type \"{r.Value}\" into {target}",
            ActionType.Select or ActionType.Choose => $"Choose \"{r.Value ?? string.Join(", ", r.Values ?? [])}\" in {target}",
            ActionType.Click => $"Click {target}",
            ActionType.Key => $"Press {r.Key}" + (target == "the page" ? "" : $" in {target}"),
            ActionType.Navigate => $"Go to {r.Url}",
            ActionType.Back => "Go back",
            ActionType.Forward => "Go forward",
            ActionType.Reload => "Reload the page",
            ActionType.Close => $"Close tab {r.TabId}",
            ActionType.Hover => $"Hover over {target}",
            ActionType.DoubleClick => $"Double-click {target}",
            ActionType.RightClick => $"Right-click {target}",
            ActionType.Drag => $"Drag {target} onto \"{a.ResolvedDestination?.Name ?? a.Request.Destination?.ToString()}\"",
            ActionType.Upload => $"Upload {string.Join(", ", (a.UploadManifest ?? []).Select(f => f.Name))} via {target}",
            ActionType.Dialog => $"{(r.Accept == true ? "Answer OK to" : "Dismiss")} the page's {a.Dialog?.Kind ?? "dialog"} \"{Redactor.Truncate(a.Dialog?.Message, 120)}\"",
            ActionType.Screenshot => "Take a screenshot",
            ActionType.Inspect => $"Inspect {target}",
            ActionType.Scroll => "Scroll",
            ActionType.Wait => "Wait for the page",
            _ => $"{r.Type} {target}",
        };
    }

    private static string TargetText(ActionRecord a)
    {
        var el = a.ResolvedTarget;
        var name = el?.Name ?? a.Request.Target?.Name ?? a.Request.Target?.Label ?? a.Request.Target?.Text;
        var role = el?.Role ?? a.Request.Target?.Role;
        if (!string.IsNullOrWhiteSpace(name)) return role is null ? $"\"{name}\"" : $"the \"{name}\" {role}";
        return a.Request.Target?.ToString() is { Length: > 0 } t ? t : "the page";
    }

    public static string Result(ActionRecord a) => a.State switch
    {
        ActionState.Succeeded => "Done",
        ActionState.Failed => "Failed" + (a.ErrorMessage is { Length: > 0 } m ? ": " + m : ""),
        ActionState.OutcomeUnknown => "Outcome unknown: check the page",
        ActionState.Denied => "Not run" + ((a.DenialReason ?? a.ErrorMessage) is { Length: > 0 } why ? ": " + why : ""),
        ActionState.Expired => "Not run",
        ActionState.Cancelled => "Cancelled" + (a.ErrorMessage is { Length: > 0 } c ? ": " + c : ""),
        _ => a.State.ToString(),
    };

    public static string RenderHtml(SessionReportData d, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        string T(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        string D(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

        var task = d.Task;
        var rows = d.Actions.Select(a => (A: a, Ap: a.ApprovalId is { } id && d.Approvals.TryGetValue(id, out var ap) ? ap : null))
            .Select(x => (x.A, x.Ap, Dec: Decide(x.A, x.Ap))).ToList();
        var mutating = rows.Where(r => !ActionTypeInfo.IsObservation(r.A.Request.Type ?? ActionType.Screenshot)).ToList();
        int Count(params ReportDecision[] ds) => rows.Count(r => ds.Contains(r.Dec));
        var problems = rows.Where(r => r.A.State is ActionState.Failed or ActionState.OutcomeUnknown || r.Dec is ReportDecision.NoResponse or ReportDecision.AwaitingYou).ToList();
        var decisions = rows.Where(r => r.Ap is not null).ToList();
        var end = task.CompletedUtc;
        var duration = (end ?? d.GeneratedUtc) - task.CreatedUtc;
        var state = task.State switch
        {
            TaskState.Active => "Still running",
            TaskState.Completed => "Completed",
            _ => "Cancelled",
        };

        var sb = new StringBuilder();
        sb.Append("""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Session report</title>
            <style>
            :root { --ink:#1b1f24; --muted:#5b6470; --line:#dde1e6; --soft:#f5f7f9; --ok:#1f7a3a; --warn:#9a5b00; --bad:#b3261e; --accent:#2457c5; }
            * { box-sizing:border-box }
            body { font:13px/1.45 "Segoe UI", system-ui, sans-serif; color:var(--ink); margin:0; background:#fff }
            main { max-width:980px; margin:0 auto; padding:28px 32px 40px }
            header { border-bottom:2px solid var(--ink); padding-bottom:12px; margin-bottom:16px }
            .kicker { font-size:11px; letter-spacing:.08em; text-transform:uppercase; color:var(--muted) }
            h1 { font-size:21px; margin:4px 0 6px; font-weight:600 }
            h2 { font-size:14px; margin:22px 0 8px; padding-bottom:4px; border-bottom:1px solid var(--line) }
            .meta { color:var(--muted) } .meta b { color:var(--ink); font-weight:600 }
            .tiles { display:grid; grid-template-columns:repeat(6, 1fr); gap:8px; margin:14px 0 4px }
            .tile { border:1px solid var(--line); border-radius:6px; padding:8px 10px; background:var(--soft) }
            .tile .n { font-size:20px; font-weight:600; font-variant-numeric:tabular-nums }
            .tile .l { font-size:11px; color:var(--muted) }
            .tile.bad .n { color:var(--bad) } .tile.ok .n { color:var(--ok) }
            .quote { border-left:3px solid var(--line); padding:6px 12px; background:var(--soft); white-space:pre-wrap }
            .note { font-size:11px; color:var(--muted) }
            table { width:100%; border-collapse:collapse; font-size:12px }
            th { text-align:left; font-weight:600; color:var(--muted); border-bottom:1px solid var(--line); padding:4px 6px }
            td { border-bottom:1px solid var(--line); padding:4px 6px; vertical-align:top }
            td.t { white-space:nowrap; font-variant-numeric:tabular-nums; color:var(--muted); width:62px }
            td.r { white-space:nowrap; width:70px } td.d { white-space:nowrap; width:130px }
            .intent { display:block; color:var(--muted); font-size:11px }
            .pill { display:inline-block; padding:0 6px; border-radius:9px; font-size:11px; border:1px solid var(--line) }
            .ApprovedByYou, .UnderYourGrant { color:var(--ok); border-color:#b9dcc4 }
            .DeclinedByYou, .BlockedByPolicy { color:var(--bad); border-color:#efc1bd }
            .NoResponse, .AwaitingYou, .ApprovalWithdrawn { color:var(--warn); border-color:#ecd3a8 }
            .problem { color:var(--bad) }
            ul.plain { margin:0; padding-left:18px }
            footer { margin-top:24px; padding-top:8px; border-top:1px solid var(--line); font-size:11px; color:var(--muted) }
            .check-ok { color:var(--ok) } .check-bad { color:var(--bad); font-weight:600 }
            @media print { main { padding:0 } h2 { break-after:avoid } tr { break-inside:avoid } .tiles { grid-template-columns:repeat(6, 1fr) } }
            @media (max-width:720px) { .tiles { grid-template-columns:repeat(3, 1fr) } }
            </style></head><body><main>
            """);

        sb.Append("<header><div class=\"kicker\">AI Browser Bridge · session report</div>");
        sb.Append($"<h1>{E(task.Goal)}</h1>");
        sb.Append("<div class=\"meta\">");
        sb.Append($"<b>{E(d.AgentName)}</b> · ");
        if (d.Profile is { } p)
            sb.Append($"profile <b>{E(p.DisplayName)}</b>{(p.Customer.Length > 0 ? $" ({E(p.Customer)})" : "")} · <b>{p.Environment.ToString().ToUpperInvariant()}</b> · ");
        sb.Append($"{D(task.CreatedUtc)}{(end is { } e ? " to " + T(e) : "")} ({FormatDuration(duration)}) · <b>{state}</b>");
        sb.Append($"<br>Task {E(task.Id)}</div></header>");

        sb.Append("<div class=\"tiles\">");
        Tile(sb, mutating.Count, "browser actions", "");
        Tile(sb, Count(ReportDecision.ApprovedByYou), "you approved", "ok");
        Tile(sb, Count(ReportDecision.UnderYourGrant), "ran under your grants", "");
        Tile(sb, mutating.Count(r => r.Dec is ReportDecision.AllowedByMode or ReportDecision.AllowedByRule or ReportDecision.AllowedByLease), "allowed without asking", "");
        Tile(sb, Count(ReportDecision.DeclinedByYou, ReportDecision.BlockedByPolicy), "declined or blocked", "");
        Tile(sb, problems.Count, "need a look", problems.Count > 0 ? "bad" : "");
        sb.Append("</div>");
        var reads = rows.Count - mutating.Count;
        sb.Append($"<div class=\"note\">Plus {reads} read-only action{(reads == 1 ? "" : "s")} (screenshots, inspections, waits). Page reads such as snapshots aren't actions and aren't counted.</div>");

        if (!string.IsNullOrWhiteSpace(task.Summary))
        {
            sb.Append("<h2>Agent's summary</h2>");
            sb.Append($"<div class=\"quote\">{E(task.Summary)}</div>");
            sb.Append("<div class=\"note\">Written by the agent. The bridge hasn't checked it; compare it with the actions below.</div>");
        }

        sb.Append("<h2>Needs a look</h2>");
        if (problems.Count == 0) sb.Append("<p>Nothing: no failed actions, uncertain outcomes or unanswered approvals.</p>");
        else
        {
            sb.Append("<ul class=\"plain\">");
            foreach (var r in problems)
                sb.Append($"<li><span class=\"problem\">{E(r.A.State == ActionState.OutcomeUnknown ? "Outcome unknown" : r.A.State == ActionState.Failed ? "Failed" : Label(r.Dec))}</span> at {T(r.A.CreatedUtc)}: {E(Describe(r.A))}{(r.A.ErrorMessage is { Length: > 0 } m ? $" <span class=\"note\">({E(m)})</span>" : "")}</li>");
            sb.Append("</ul>");
        }

        sb.Append("<h2>Your decisions</h2>");
        if (decisions.Count == 0) sb.Append("<p>The agent didn't ask for any approvals.</p>");
        else
        {
            sb.Append("<table><tr><th>Time</th><th>What the agent asked to do</th><th>Risk</th><th>Decision</th></tr>");
            foreach (var r in decisions)
            {
                var ap = r.Ap!;
                var when = ap.DecidedUtc is { } du ? $"{T(du)}" : "";
                var by = ap.DecidedBy is { Length: > 0 } b ? $" by {E(b)}" : "";
                var why = ap.DenialReason is { Length: > 0 } dr && r.Dec != ReportDecision.ApprovedByYou ? $"<span class=\"intent\">{E(dr)}</span>" : "";
                sb.Append($"<tr><td class=\"t\">{T(ap.CreatedUtc)}</td><td>{E(ap.ActionSummary)}{Intent(r.A)}</td><td class=\"r\">{ap.Risk}</td>");
                sb.Append($"<td class=\"d\"><span class=\"pill {r.Dec}\">{Label(r.Dec)}</span><span class=\"intent\">{when}{by}</span>{why}</td></tr>");
            }
            sb.Append("</table>");
            var grants = rows.Count(r => r.Dec == ReportDecision.UnderYourGrant);
            if (grants > 0)
                sb.Append($"<div class=\"note\">{grants} further action{(grants == 1 ? "" : "s")} ran under grants you gave (\"Yes to all fields on this page\", batch or task grants). They're marked \"Under your grant\" below.</div>");
        }

        if (d.Questions.Count > 0 || d.Messages.Any(m => m.Sender != MessageSender.System && m.Kind is not (MessageKind.Question or MessageKind.Answer or MessageKind.CompletionSummary)))
        {
            sb.Append("<h2>Questions and messages</h2><table><tr><th>Time</th><th>From</th><th>Text</th></tr>");
            foreach (var q in d.Questions)
            {
                var answer = q.State switch
                {
                    QuestionState.Answered => $"<span class=\"intent\">You answered: {E(q.Answer)}</span>",
                    QuestionState.Open => "<span class=\"intent\">Not answered yet</span>",
                    _ => $"<span class=\"intent\">{q.State}</span>",
                };
                sb.Append($"<tr><td class=\"t\">{T(q.CreatedUtc)}</td><td class=\"r\">Agent asked</td><td>{E(q.Text)}{answer}</td></tr>");
            }
            foreach (var m in d.Messages.Where(m => m.Sender != MessageSender.System && m.Kind is not (MessageKind.Question or MessageKind.Answer or MessageKind.CompletionSummary)))
                sb.Append($"<tr><td class=\"t\">{T(m.CreatedUtc)}</td><td class=\"r\">{(m.Sender == MessageSender.Operator ? "You" : "Agent")}</td><td>{E(m.Text)}</td></tr>");
            sb.Append("</table>");
        }

        sb.Append("<h2>Every action</h2>");
        if (rows.Count == 0) sb.Append("<p>No actions were submitted under this task.</p>");
        else
        {
            sb.Append("<table><tr><th>Time</th><th>Action</th><th>Risk</th><th>How it was allowed</th><th>Result</th></tr>");
            foreach (var r in rows)
                sb.Append($"<tr><td class=\"t\">{T(r.A.CreatedUtc)}</td><td>{E(Describe(r.A))}{Intent(r.A)}</td><td class=\"r\">{r.A.Risk}</td>" +
                          $"<td class=\"d\"><span class=\"pill {r.Dec}\">{Label(r.Dec)}</span></td><td>{E(Result(r.A))}</td></tr>");
            sb.Append("</table>");
        }

        sb.Append("<footer>");
        if (d.AuditCheck is { } ac)
            sb.Append(ac.Valid
                ? $"<span class=\"check-ok\">Audit log verified</span>: the hash chain of all {ac.CheckedCount} entries is intact. "
                : $"<span class=\"check-bad\">Audit log check FAILED</span>: {E(ac.Problem)}. Treat this report with caution. ");
        sb.Append($"Generated {D(d.GeneratedUtc)}{(d.GeneratedBy.Length > 0 ? " by " + E(d.GeneratedBy) : "")} from the bridge's records. ");
        sb.Append("Values typed into sensitive fields are masked, and secrets in text are redacted. The goal, intents, summary and questions are the agent's own words. Page content isn't included.");
        sb.Append("</footer></main></body></html>");
        return sb.ToString();

        static void Tile(StringBuilder sb, int n, string label, string cls) =>
            sb.Append($"<div class=\"tile {cls}\"><div class=\"n\">{n}</div><div class=\"l\">{label}</div></div>");
        static string Intent(ActionRecord a) =>
            a.Request.Intent is { Length: > 0 } i ? $"<span class=\"intent\">Agent: {WebUtility.HtmlEncode(i)}</span>" : "";
    }

    public static string FormatDuration(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{Math.Max(0, (int)t.TotalSeconds)} s"
        : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min"
        : $"{(int)t.TotalHours} h {t.Minutes} min";
}
