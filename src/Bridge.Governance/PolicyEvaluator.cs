using System.Text.RegularExpressions;
using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

/// <summary>
/// Central policy evaluation, in the specified order:
/// 1 emergency stop / revocation; 2 authentication and hard restrictions; 3 scope / profile / origin;
/// 4 valid override lease; 5 explicit deny; 6 applicable allow rule; 7 risk evaluation; 8 approval or deny.
/// Pure: does not consume rule uses (the dispatcher does that atomically right before dispatch).
/// </summary>
public sealed class PolicyEvaluator(RuleSet rules, LeaseService leases) : IPolicyEvaluator
{
    public HardRestrictions Restrictions => leases.Restrictions;

    public PolicyDecision Evaluate(PolicyContext ctx)
    {
        var trail = new List<string>();
        PolicyDecision Deny(string code, string reason, RiskLevel risk = RiskLevel.Unknown, string? rule = null)
        {
            trail.Add($"DENY: {reason}");
            return new PolicyDecision { Effect = PolicyEffect.Deny, ErrorCode = code, Reason = reason, Risk = risk, MatchedRuleId = rule, Trail = trail };
        }

        // 1. Emergency stop / revocation
        if (ctx.EmergencyStopped) return Deny(ErrorCodes.EmergencyStop, "Emergency stop is active. The operator must resume.");
        if (ctx.Agent.IsRevoked) return Deny(ErrorCodes.AgentRevoked, "Agent pairing has been revoked.");
        trail.Add("1 stop/revocation: clear");

        // 2. Hard restrictions (organisational prohibitions apply even to unrestricted leases)
        var (risk, riskReason) = ClassifyRisk(ctx);
        if (Restrictions.ProhibitedActionTypes.Contains(ctx.Type))
            return Deny(ErrorCodes.HardRestriction, $"Action type {ctx.Type} is prohibited by organisational policy.", RiskLevel.Prohibited);
        if (ctx.TargetOrigin is { Length: > 0 } o && OriginUtil.InList(o, Restrictions.ProhibitedOriginPatterns))
            return Deny(ErrorCodes.HardRestriction, $"Origin {o} is prohibited by organisational policy.", RiskLevel.Prohibited);
        if (ActionTypeInfo.IsPrivileged(ctx.Type) && ctx.Profile is not null && Restrictions.NoPrivilegedActionsIn.Contains(ctx.Profile.Environment))
            return Deny(ErrorCodes.HardRestriction, $"Raw script/CDP is prohibited in {ctx.Profile.Environment}.", RiskLevel.Prohibited);
        if (risk == RiskLevel.Prohibited) return Deny(ErrorCodes.HardRestriction, riskReason, RiskLevel.Prohibited);
        trail.Add("2 hard restrictions: clear");

        // 3. Scope / profile / origin
        if (ctx.Profile is null) return Deny(ErrorCodes.OutOfScope, "No browser profile is selected.", risk);
        if (!ctx.ProfileConfirmed) return Deny(ErrorCodes.ProfileNotConfirmed, "The operator has not confirmed the active profile and environment.", risk);
        if (ctx.Tab is not null && ctx.Tab.ProfileId != ctx.Profile.Id) return Deny(ErrorCodes.OutOfScope, "Tab belongs to a different profile.", risk);
        if (!ActionTypeInfo.IsObservation(ctx.Type))
        {
            if (ctx.Task is null) return Deny(ErrorCodes.TaskRequired, "Start a task (POST /tasks) before submitting non-observation actions.", risk);
            if (ctx.Task.AgentId != ctx.Agent.Id) return Deny(ErrorCodes.OutOfScope, "Task belongs to a different agent.", risk);
            if (ctx.Task.State != TaskState.Active) return Deny(ErrorCodes.TaskInactive, "Task is no longer active.", risk);
            if (ctx.Task.RequestedActionTypes.Count > 0 && !ctx.Task.RequestedActionTypes.Contains(ctx.Type))
                return Deny(ErrorCodes.OutOfScope, $"Action type {ctx.Type} is outside the task's requested scope.", risk);
            if (ctx.Task.RequestedOrigins.Count > 0 && !OriginUtil.InList(ctx.TargetOrigin ?? "", ctx.Task.RequestedOrigins))
                return Deny(ErrorCodes.OutOfScope, $"Origin {ctx.TargetOrigin} is outside the task's requested scope.", risk);
        }
        if (ctx.Profile.AllowedOrigins.Count > 0 && ctx.TargetOrigin is { Length: > 0 } to && to != "about:" && !OriginUtil.InList(to, ctx.Profile.AllowedOrigins))
            return Deny(ErrorCodes.OriginNotAllowed, $"Origin {to} is not in the profile's allowed origins.", risk);
        trail.Add("3 scope/profile/origin: in scope");

        // 4. Valid override lease
        // Any risk level, Critical included: the operator granted it. Only steps 1-3 (stop, revocation, org restrictions,
        // profile scope) come before it.
        var lease = leases.FindCovering(ctx.Agent.Id, ctx.Profile.Id, ctx.Tab?.TabId, ctx.TargetOrigin, ctx.Task?.Id, out var leaseMiss);
        if (lease is not null)
        {
            trail.Add($"4 lease {lease.Id}: ALLOW (unrestricted, risk {risk})");
            return new PolicyDecision { Effect = PolicyEffect.Allow, Risk = risk, Reason = $"Unrestricted lease {lease.Id} ({riskReason})", LeaseId = lease.Id, Trail = trail };
        }
        trail.Add(leaseMiss is null ? "4 lease: none" : $"4 lease: none ({leaseMiss})");
        if (leaseMiss is not null) riskReason += $". Note: {leaseMiss}";

        // 5. Explicit deny
        var matching = rules.Matching(ctx);
        var deny = matching.FirstOrDefault(r => r.Effect == PolicyEffect.Deny);
        if (deny is not null) return Deny(ErrorCodes.PolicyDenied, $"Denied by rule '{deny.Name}'.", risk, deny.Id);
        trail.Add("5 explicit deny: none");

        // Operator classification rules may assign a risk for known semantic controls.
        var assigned = matching.Where(r => r.AssignRisk is not null).Select(r => r.AssignRisk!.Value).ToList();
        if (assigned.Count > 0)
        {
            risk = assigned.Max();
            riskReason = $"classified by operator rule as {risk}";
            if (risk == RiskLevel.Prohibited) return Deny(ErrorCodes.PolicyDenied, "Operator rule classifies this control as prohibited.", risk);
        }
        var requireApproval = matching.FirstOrDefault(r => r.Effect == PolicyEffect.RequireApproval);

        // 6. Applicable allow rule
        if (requireApproval is null)
        {
            var allow = matching.Where(r => r.Effect == PolicyEffect.Allow && risk <= r.MaxRisk && risk != RiskLevel.Unknown)
                .OrderBy(r => r.Scope).FirstOrDefault();
            if (allow is not null)
            {
                trail.Add($"6 allow rule '{allow.Name}' ({allow.Scope}): ALLOW");
                return new PolicyDecision { Effect = PolicyEffect.Allow, Risk = risk, Reason = $"Allowed by rule '{allow.Name}' ({riskReason})", MatchedRuleId = allow.Id, Trail = trail };
            }
        }
        trail.Add("6 allow rule: none");

        // 7. Risk evaluation against the operating mode
        trail.Add($"7 risk: {risk} ({riskReason}); mode {ctx.Mode}");
        if (ActionTypeInfo.IsPrivileged(ctx.Type))
            return Deny(ErrorCodes.PrivilegedCapability, "Raw JavaScript/CDP is a privileged capability: it needs an unrestricted lease or an explicit, tightly scoped operator rule.", risk);

        if (requireApproval is not null)
            return Approval($"Rule '{requireApproval.Name}' requires approval ({riskReason}).");

        switch (ctx.Mode)
        {
            case OperatingMode.ReadOnly:
                if (risk == RiskLevel.Safe) return AllowByMode();
                if (risk == RiskLevel.Low && (ActionTypeInfo.IsNavigation(ctx.Type) || ctx.Type is ActionType.Close or ActionType.Hover or ActionType.Dialog)) return AllowByMode();
                return Deny(ErrorCodes.ModeDenied, $"Read Only mode permits observation and safe navigation only ({riskReason}).", risk);
            case OperatingMode.Trusted:
                if (risk <= RiskLevel.Low) return AllowByMode();
                if (risk == RiskLevel.Medium && ctx.Type is ActionType.Fill or ActionType.Select or ActionType.Navigate or ActionType.Key or ActionType.Click or ActionType.DoubleClick or ActionType.Dialog or ActionType.Choose)
                    return AllowByMode();
                return Approval(riskReason);
            default: // Supervised (and any unexpected value)
                if (risk <= RiskLevel.Low) return AllowByMode();
                return Approval(riskReason);
        }

        PolicyDecision AllowByMode()
        {
            trail.Add("8 ALLOW by mode");
            return new PolicyDecision { Effect = PolicyEffect.Allow, Risk = risk, Reason = $"{ctx.Mode} mode permits {risk} actions ({riskReason})", Trail = trail };
        }

        PolicyDecision Approval(string reason)
        {
            trail.Add("8 REQUIRE APPROVAL");
            return new PolicyDecision { Effect = PolicyEffect.RequireApproval, Risk = risk, Reason = reason, Trail = trail };
        }
    }

    public (RiskLevel Risk, string Reason) ClassifyRisk(PolicyContext ctx) => RiskClassifier.Classify(ctx);
}

/// <summary>
/// Conservative built-in risk heuristics. Button text, HTTP verbs and the agent's stated intent are never
/// sufficient to lower risk; page-supplied hints may only raise it.
/// </summary>
public static partial class RiskClassifier
{
    [GeneratedRegex(@"\b(delete|remove|destroy|drop|purge|erase|terminate|revoke|uninstall|wipe|reset|disable|deactivate|archive|discard|trash)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Destructive();

    [GeneratedRegex(@"\b(deploy|publish|release|grant|permission|role|assign|transfer|pay|purchase|buy|approve|reject|send|submit|execute|run|restart|stop|start|scale|rotate|regenerate|share|invite)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HighImpact();

    [GeneratedRegex(@"\b(save|create|update|apply|add|new|confirm|ok|yes|next|continue|upload|import|sign|edit|change|set|enable|move|copy|rename|merge|close|finish|done)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Mutating();

    [GeneratedRegex(@"(delete|remove|destroy|drop|purge|logout|signout|sign-out|unsubscribe|cancel|approve|reject|action=|/do/|execute|reset)", RegexOptions.IgnoreCase)]
    private static partial Regex ActionLikeUrl();

    [GeneratedRegex(@"\b(trash|bin|recycle|archive|discard|delete|remove)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DropBin();

    [GeneratedRegex(@"^(Tab|Escape|Esc|ArrowUp|ArrowDown|ArrowLeft|ArrowRight|PageUp|PageDown|Home|End|Shift|Control|Alt)$", RegexOptions.IgnoreCase)]
    private static partial Regex NavigationKey();

    public static (RiskLevel, string) Classify(PolicyContext ctx)
    {
        var (risk, reason) = Base(ctx);
        // Page-supplied hint (data-bridge-risk) is untrusted: it may raise risk, never lower it.
        if (ctx.Element?.RiskHint is { } hint && Enum.TryParse<RiskLevel>(hint, true, out var hinted) && hinted > risk && hinted <= RiskLevel.Critical)
            (risk, reason) = (hinted, $"{reason}; page marks control as {hinted}");
        if (ctx.Profile?.IsStrict == true && risk is RiskLevel.Medium or RiskLevel.High)
        {
            risk += 1;
            reason += $"; raised for {ctx.Profile.Environment} environment";
        }
        return (risk, reason);
    }

    private static (RiskLevel, string) Base(PolicyContext ctx)
    {
        var el = ctx.Element;
        switch (ctx.Type)
        {
            case ActionType.Screenshot or ActionType.Inspect or ActionType.Wait or ActionType.Scroll:
                return (RiskLevel.Safe, "observation");
            case ActionType.ExecuteScript or ActionType.Cdp:
                return (RiskLevel.Critical, "privileged: raw script/CDP can perform any operation the page can; never read-only");
            case ActionType.Navigate:
            {
                var url = ctx.Action.Url ?? "";
                if (url == "about:blank") return (RiskLevel.Safe, "blank page");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return (RiskLevel.Unknown, "unparseable URL");
                if (u.Scheme is not ("http" or "https")) return (RiskLevel.Prohibited, $"navigation to non-web scheme '{u.Scheme}:' is not permitted");
                if (ActionLikeUrl().IsMatch(u.PathAndQuery)) return (RiskLevel.High, "URL looks like an action endpoint (GET requests can mutate)");
                var current = ctx.Tab?.Origin;
                if (!string.IsNullOrEmpty(current) && current != "about:" && current != OriginUtil.GetOrigin(url))
                    return ctx.Profile?.AllowedOrigins.Count > 0 ? (RiskLevel.Low, "navigation to another allowed origin") : (RiskLevel.Medium, "cross-origin navigation");
                return (RiskLevel.Low, "same-origin navigation (navigation can still trigger server-side writes)");
            }
            case ActionType.Back or ActionType.Forward:
                return (RiskLevel.Low, "history navigation");
            case ActionType.Reload:
                return (RiskLevel.Low, "reload (may re-run page logic)");
            case ActionType.Hover:
                return el is null ? (RiskLevel.Unknown, "target not resolved") : (RiskLevel.Low, "hover (moves the mouse over it; may open a menu or tooltip)");
            case ActionType.RightClick:
                return el is null ? (RiskLevel.Unknown, "target not resolved") : (RiskLevel.Low, "right-click (opens a context menu; choosing an item is a separate click)");
            case ActionType.Upload:
            {
                var n = ctx.Action.Files?.Count ?? 0;
                return (RiskLevel.High, $"uploads {n} local file{(n == 1 ? "" : "s")} to the site");
            }
            case ActionType.Drag:
            {
                if (el is null || ctx.Destination is null) return (RiskLevel.Unknown, "drag source or drop target not resolved");
                var dest = ctx.Destination.Name ?? "";
                if (Destructive().IsMatch(dest) || DropBin().IsMatch(dest)) return (RiskLevel.High, $"drops onto '{Redactor.Truncate(dest, 40)}'");
                return (RiskLevel.Medium, $"drag '{Redactor.Truncate(el.Name, 30)}' onto '{Redactor.Truncate(dest, 30)}' (moves or reorders content)");
            }
            case ActionType.Dialog:
            {
                if (ctx.Dialog is not { } d) return (RiskLevel.Unknown, "no dialog is open");
                if (ctx.Action.Accept != true) return (RiskLevel.Low, $"dismisses the page's {d.Kind} (Cancel / Stay)");
                var msg = d.Message ?? "";
                if (d.Kind == DialogKinds.Alert) return (RiskLevel.Low, "closes an alert (its only button is OK)");
                if (d.Kind == DialogKinds.BeforeUnload) return (RiskLevel.Medium, "leaves the page; anything unsaved on it is lost");
                if (Destructive().IsMatch(msg)) return (RiskLevel.High, $"confirms a destructive question: '{Redactor.Truncate(msg, 60)}'");
                if (HighImpact().IsMatch(msg)) return (RiskLevel.High, $"confirms a high-impact question: '{Redactor.Truncate(msg, 60)}'");
                return (RiskLevel.Medium, $"answers OK to the page's {d.Kind}: '{Redactor.Truncate(msg, 60)}'");
            }
            case ActionType.Close:
                return ctx.Tab?.OpenedBy is TabOpeners.Agent or TabOpeners.Page
                    ? (RiskLevel.Low, $"closing a tab opened by {(ctx.Tab.OpenedBy == TabOpeners.Agent ? "an agent" : "the page")} (anything unsaved in it is lost)")
                    : (RiskLevel.Medium, "closing a tab the operator opened (anything unsaved in it is lost)");
            case ActionType.Fill:
                if (el?.Sensitive == true) return (RiskLevel.High, "credential/secret field");
                return (RiskLevel.Medium, "typing changes form state and may trigger autosave");
            case ActionType.Select:
                return (RiskLevel.Medium, "selection changes form state and may trigger autosave");
            case ActionType.Choose:
                if (el?.Sensitive == true) return (RiskLevel.High, "credential/secret field");
                return el is null ? (RiskLevel.Unknown, "target not resolved") : (RiskLevel.Medium, "choosing an option changes form state and may trigger autosave");
            case ActionType.Key:
            {
                var key = ctx.Action.Key ?? "";
                var hasModifier = ctx.Action.Modifiers?.Any(m => !m.Equals("Shift", StringComparison.OrdinalIgnoreCase)) == true;
                if (!hasModifier && NavigationKey().IsMatch(key)) return (RiskLevel.Low, "navigation key");
                return (RiskLevel.Medium, $"key '{key}' may submit or edit content");
            }
            case ActionType.Click or ActionType.DoubleClick:
            {
                if (el is null) return ctx.Action.Target?.IsCoordinate == true ? (RiskLevel.Unknown, "coordinate click: target unknown") : (RiskLevel.Unknown, "target not resolved");
                var name = el.Name ?? "";
                if (Destructive().IsMatch(name)) return (RiskLevel.High, $"destructive control '{Redactor.Truncate(name, 40)}'");
                if (HighImpact().IsMatch(name)) return (RiskLevel.High, $"high-impact control '{Redactor.Truncate(name, 40)}'");
                var isLink = el.Tag == "a" && el.Href is not null;
                if (isLink)
                {
                    if (el.Href!.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return (RiskLevel.Unknown, "script link");
                    if (ActionLikeUrl().IsMatch(el.Href)) return (RiskLevel.High, "link URL looks like an action endpoint");
                    var linkOrigin = OriginUtil.GetOrigin(el.Href);
                    if (linkOrigin != "" && ctx.Tab?.Origin is { } o && linkOrigin != o) return (RiskLevel.Medium, "cross-origin link");
                    if (Mutating().IsMatch(name)) return (RiskLevel.Medium, $"link labelled '{Redactor.Truncate(name, 40)}'");
                    return (RiskLevel.Low, "same-origin link");
                }
                if (Mutating().IsMatch(name)) return (RiskLevel.Medium, $"mutating control '{Redactor.Truncate(name, 40)}'");
                if (el.InputType is "submit" || string.Equals(el.FormMethod, "post", StringComparison.OrdinalIgnoreCase))
                    return (RiskLevel.Medium, "submits a form");
                if (el.Role is "tab" or "treeitem" or "link" or "option" or "menuitemradio" || el.Tag is "summary" or "details" or "label")
                    return (RiskLevel.Low, $"navigational control ({el.Role ?? el.Tag})");
                if (el.Role is "checkbox" or "switch" or "radio" || el.InputType is "checkbox" or "radio")
                    return (RiskLevel.Medium, "toggles a value");
                return (RiskLevel.Unknown, $"unrecognised control '{Redactor.Truncate(name, 40)}' ({el.Role ?? el.Tag})");
            }
            default:
                return (RiskLevel.Unknown, "unclassified action");
        }
    }
}
