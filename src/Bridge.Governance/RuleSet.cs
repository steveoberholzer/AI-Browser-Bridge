using System.Text.RegularExpressions;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

/// <summary>
/// Operator policy rules: persistent rules from the store plus in-memory once/batch/task/session grants.
/// Persistent rules are created only by explicit operator review in the policy editor, never by an agent.
/// </summary>
public sealed class RuleSet
{
    private readonly object _gate = new();
    private readonly IPolicyStore _store;
    private readonly IClock _clock;
    private readonly List<PolicyRule> _ephemeral = [];
    private List<PolicyRule> _persistent;

    public RuleSet(IPolicyStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
        _persistent = store.List().ToList();
    }

    public event EventHandler? Changed;

    public IReadOnlyList<PolicyRule> All
    {
        get { lock (_gate) return [.. _persistent, .. _ephemeral.Where(IsLive)]; }
    }

    public void SavePersistent(PolicyRule rule, string operatorIdentity)
    {
        var r = rule with { Scope = RuleScope.Persistent, CreatedBy = operatorIdentity };
        Validate(r);
        _store.Save(r, operatorIdentity);
        lock (_gate) _persistent = _store.List().ToList();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void DeletePersistent(string id, string operatorIdentity)
    {
        _store.Delete(id, operatorIdentity);
        lock (_gate) _persistent = _store.List().ToList();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Adds a non-persistent grant (once / batch / task / session) created from an operator approval.</summary>
    public PolicyRule AddEphemeral(PolicyRule rule)
    {
        if (rule.Scope == RuleScope.Persistent) throw new ArgumentException("Use SavePersistent for persistent rules.");
        Validate(rule);
        lock (_gate) _ephemeral.Add(rule);
        Changed?.Invoke(this, EventArgs.Empty);
        return rule;
    }

    public void RemoveForTask(string taskId)
    {
        lock (_gate) _ephemeral.RemoveAll(r => r.TaskId == taskId);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Live temporary grants (created from approvals), for the operator's view.</summary>
    public IReadOnlyList<PolicyRule> Ephemeral
    {
        get { lock (_gate) return _ephemeral.Where(IsLive).ToList(); }
    }

    public bool RemoveEphemeral(string ruleId)
    {
        bool removed;
        lock (_gate) removed = _ephemeral.RemoveAll(r => r.Id == ruleId) > 0;
        if (removed) Changed?.Invoke(this, EventArgs.Empty);
        return removed;
    }

    public void ClearEphemeral()
    {
        lock (_gate) _ephemeral.Clear();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public static void Validate(PolicyRule r)
    {
        foreach (var pattern in new[] { r.TargetNamePattern, r.UrlPattern })
            if (pattern is not null)
                _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)); // throws on invalid regex
        if (r.Effect == PolicyEffect.Allow && r.MaxRisk >= RiskLevel.Unknown)
            throw new ArgumentException("Allow rules cannot cover unknown or prohibited risk.");
    }

    private bool IsLive(PolicyRule r) =>
        r.Enabled && (r.ExpiresUtc is null || _clock.UtcNow < r.ExpiresUtc) && (r.RemainingUses is null || r.RemainingUses > 0);

    public IReadOnlyList<PolicyRule> Matching(PolicyContext ctx)
    {
        List<PolicyRule> candidates;
        lock (_gate) candidates = [.. _persistent, .. _ephemeral];
        return candidates.Where(r => IsLive(r) && Matches(r, ctx)).ToList();
    }

    public static bool Matches(PolicyRule r, PolicyContext ctx)
    {
        if (r.ActionTypes.Count > 0 ? !r.ActionTypes.Contains(ctx.Type) : ActionTypeInfo.IsPrivileged(ctx.Type) && r.Effect == PolicyEffect.Allow)
            return false; // privileged types must be listed explicitly to be allowed
        if (r.OriginPattern is not null && !OriginUtil.Matches(ctx.TargetOrigin ?? "", r.OriginPattern)) return false;
        if (r.Environments.Count > 0 && (ctx.Profile is null || !r.Environments.Contains(ctx.Profile.Environment))) return false;
        if (r.ProfileIds.Count > 0 && (ctx.Profile is null || !r.ProfileIds.Contains(ctx.Profile.Id))) return false;
        if (r.AgentId is not null && r.AgentId != ctx.Agent.Id) return false;
        if (r.TaskId is not null && r.TaskId != ctx.Task?.Id) return false;
        if (r.TabId is not null && r.TabId != ctx.Tab?.TabId) return false;
        if (r.DocumentGeneration is { } gen && gen != ctx.Tab?.DocumentGeneration) return false;
        if (r.ExcludeSensitive && (ctx.Element is null || ctx.Element.Sensitive)) return false;
        if (r.TargetNamePattern is not null)
        {
            var name = ctx.Element?.Name;
            if (name is null || !SafeRegex(name, r.TargetNamePattern)) return false;
        }
        if (r.UrlPattern is not null)
        {
            var url = ctx.Type == ActionType.Navigate ? ctx.Action.Url : ctx.Tab?.Url;
            if (url is null || !SafeRegex(url, r.UrlPattern)) return false;
        }
        return true;
    }

    private static bool SafeRegex(string input, string pattern)
    {
        try { return Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Atomically consumes one use of a counted rule. Returns false if exhausted.</summary>
    public bool TryConsume(string ruleId)
    {
        lock (_gate)
        {
            var r = _ephemeral.FirstOrDefault(x => x.Id == ruleId);
            if (r is null) return _persistent.Any(x => x.Id == ruleId && IsLive(x));
            if (!IsLive(r)) return false;
            if (r.RemainingUses is not null) r.RemainingUses--;
            if (r.Scope == RuleScope.Once || r.RemainingUses == 0) _ephemeral.Remove(r);
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
