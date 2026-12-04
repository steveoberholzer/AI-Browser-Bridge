using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

public sealed record LeaseGrantRequest
{
    public required AgentIdentity Agent { get; init; }
    /// <summary>Cover every paired agent (Agent is then ignored). Revoked agents are still denied by policy step 1.</summary>
    public bool AllAgents { get; init; }
    public bool Global { get; init; }
    public IReadOnlyList<string> ProfileIds { get; init; } = [];
    public IReadOnlyList<string> TabIds { get; init; } = [];
    public IReadOnlyList<string> OriginPatterns { get; init; } = [];
    public LeaseDuration DurationKind { get; init; } = LeaseDuration.Minutes;
    public TimeSpan? Duration { get; init; } = TimeSpan.FromMinutes(15);
    public string? TaskId { get; init; }
    public bool Acknowledged { get; init; }
    public string? TypedConfirmation { get; init; }
}

/// <summary>
/// Unrestricted override leases. Held in memory only, so they never survive a restart.
/// Expiry uses the monotonic clock. Agents cannot create or renew leases (no API route exists).
/// </summary>
public sealed class LeaseService(IClock clock, IAuditWriter audit, IEventBus bus, IActionStore store, IProfileStore profiles)
{
    public const string TypedConfirmationPhrase = "UNRESTRICTED";
    private readonly object _gate = new();
    private readonly List<OverrideLease> _leases = [];

    public event EventHandler? Changed;

    public HardRestrictions Restrictions { get; set; } = new();

    public static bool RequiresTypedConfirmation(LeaseGrantRequest r, IEnumerable<BrowserProfile> scopedProfiles) =>
        r.Global || scopedProfiles.Any(p => p.Environment is EnvironmentKind.Prod or EnvironmentKind.Unknown);

    public OverrideLease Grant(LeaseGrantRequest r, string operatorIdentity)
    {
        if (!r.Acknowledged) throw new InvalidOperationException("The unrestricted warning must be acknowledged.");
        var scoped = r.Global ? profiles.List() : r.ProfileIds.Select(profiles.Get).OfType<BrowserProfile>().ToList();
        if (!r.Global && scoped.Count == 0) throw new InvalidOperationException("Select at least one profile for the lease.");
        if (RequiresTypedConfirmation(r, scoped) && !string.Equals(r.TypedConfirmation?.Trim(), TypedConfirmationPhrase, StringComparison.Ordinal))
            throw new InvalidOperationException($"Type {TypedConfirmationPhrase} to confirm a production, unknown-environment or global lease.");
        if (!Restrictions.AllowUnrestrictedInProd && scoped.Any(p => p.Environment == EnvironmentKind.Prod))
            throw new InvalidOperationException("Organisational policy forbids unrestricted leases on production profiles.");
        if (r.DurationKind == LeaseDuration.Task && r.TaskId is null)
            throw new InvalidOperationException("A task-scoped lease requires an active task.");

        var now = clock.UtcNow;
        TimeSpan? expiresMono = r.DurationKind == LeaseDuration.Minutes ? clock.MonotonicNow + (r.Duration ?? TimeSpan.FromMinutes(15)) : null;
        var lease = new OverrideLease
        {
            Id = Ids.New("lease"), AgentId = r.AllAgents ? AllAgents : r.Agent.Id, AgentName = r.AllAgents ? "all paired agents" : r.Agent.Name, Global = r.Global,
            ProfileIds = r.Global ? scoped.Select(p => p.Id).ToList() : r.ProfileIds.ToList(), TabIds = r.TabIds.ToList(),
            OriginPatterns = r.OriginPatterns.ToList(), DurationKind = r.DurationKind, Duration = r.Duration, TaskId = r.TaskId,
            GrantedUtc = now, ExpiresAtMonotonic = expiresMono,
            ExpiresUtcDisplay = expiresMono is null ? null : now + (r.Duration ?? TimeSpan.FromMinutes(15)), GrantedBy = operatorIdentity,
        };
        lock (_gate) _leases.Add(lease);
        store.SaveLease(lease);
        _ = audit.WriteAsync("lease", "lease.granted", agentId: lease.AgentId, agentName: lease.AgentName, operatorIdentity: operatorIdentity,
            details: $"global={lease.Global}; profiles={string.Join(",", lease.ProfileIds)}; tabs={(lease.TabIds.Count == 0 ? "all" : string.Join(",", lease.TabIds))}; origins={(lease.OriginPatterns.Count == 0 ? "profile allowed origins" : string.Join(",", lease.OriginPatterns))}; duration={lease.DurationKind} {lease.Duration}; expires={lease.ExpiresUtcDisplay:u}");
        bus.Publish(EventTypes.LeaseGranted, new { lease.Id, lease.AgentId, lease.ExpiresUtcDisplay, lease.DurationKind }, EventTarget(lease));
        Changed?.Invoke(this, EventArgs.Empty);
        return lease;
    }

    public IReadOnlyList<OverrideLease> Active
    {
        get
        {
            ExpireDue();
            lock (_gate) return _leases.Where(l => l.RevokedUtc is null).ToList();
        }
    }

    public TimeSpan? Remaining(OverrideLease lease) =>
        lease.ExpiresAtMonotonic is { } e ? (e - clock.MonotonicNow is var left && left > TimeSpan.Zero ? left : TimeSpan.Zero) : null;

    public bool IsValid(OverrideLease lease) =>
        lease.RevokedUtc is null && (lease.ExpiresAtMonotonic is null || clock.MonotonicNow < lease.ExpiresAtMonotonic);

    /// <summary>
    /// Finds a valid lease covering this agent, profile, tab, task and origin. When none covers it but a lease is
    /// active, <paramref name="miss"/> says why (shown on the approval card, so a prompt during a lease is explained).
    /// The profile's own allowed origins are NOT re-checked here: policy step 3 has already confined the action to
    /// them, and re-checking made pages without a web origin (about:blank, a new tab) fall through to a prompt.
    /// Only origins the operator typed into the lease narrow it further.
    /// </summary>
    public OverrideLease? FindCovering(string agentId, string? profileId, string? tabId, string? origin, string? taskId, out string? miss)
    {
        ExpireDue();
        miss = null;
        lock (_gate)
        {
            foreach (var l in _leases)
            {
                if (!IsValid(l)) continue;
                string? why =
                    l.AgentId != AllAgents && l.AgentId != agentId ? $"it was granted to agent '{l.AgentName}', not this agent" :
                    profileId is null ? "no profile is active" :
                    !l.Global && !l.ProfileIds.Contains(profileId) ? "it covers a different profile" :
                    l.TabIds.Count > 0 && (tabId is null || !l.TabIds.Contains(tabId)) ? $"it covers only tab {string.Join(", ", l.TabIds)}" :
                    l.DurationKind == LeaseDuration.Task && l.TaskId != taskId ? "it covers a different task" :
                    l.OriginPatterns.Count > 0 && (origin is null || !OriginUtil.InList(origin, l.OriginPatterns)) ? $"it covers only {string.Join(", ", l.OriginPatterns)}" :
                    null;
                if (why is null) { miss = null; return l; }
                miss ??= $"unrestricted lease {l.Id} doesn't apply: {why}";
            }
        }
        return null;
    }

    /// <summary>Agent id of a lease that covers every paired agent.</summary>
    public const string AllAgents = "*";

    public void ExpireDue()
    {
        List<OverrideLease> expired;
        lock (_gate)
        {
            expired = _leases.Where(l => l.RevokedUtc is null && l.ExpiresAtMonotonic is { } e && clock.MonotonicNow >= e).ToList();
            foreach (var l in expired) { l.RevokedUtc = clock.UtcNow; l.RevocationReason = "expired"; }
        }
        foreach (var l in expired) OnRevoked(l, "system");
    }

    public int Revoke(Func<OverrideLease, bool> predicate, string reason, string by)
    {
        List<OverrideLease> revoked;
        lock (_gate)
        {
            revoked = _leases.Where(l => l.RevokedUtc is null && predicate(l)).ToList();
            foreach (var l in revoked) { l.RevokedUtc = clock.UtcNow; l.RevocationReason = reason; }
        }
        foreach (var l in revoked) OnRevoked(l, by);
        return revoked.Count;
    }

    /// <summary>Lease events go to the lease's agent; an all-agents lease is announced to every agent.</summary>
    private static string? EventTarget(OverrideLease l) => l.AgentId == AllAgents ? null : l.AgentId;

    public int RevokeAll(string reason, string by) => Revoke(_ => true, reason, by);

    /// <summary>
    /// Operator-only: adds time to every active timed lease that matches (the banner's "+1 min" button).
    /// Leases without a time limit are left alone. There is no agent route to this.
    /// </summary>
    public int Extend(Func<OverrideLease, bool> predicate, TimeSpan by, string operatorIdentity)
    {
        if (by <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(by), "An extension must add time.");
        ExpireDue();
        List<OverrideLease> extended;
        lock (_gate)
        {
            extended = _leases.Where(l => IsValid(l) && l.ExpiresAtMonotonic is not null && predicate(l)).ToList();
            foreach (var l in extended)
            {
                l.ExpiresAtMonotonic += by;
                l.ExpiresUtcDisplay = (l.ExpiresUtcDisplay ?? clock.UtcNow) + by;
            }
        }
        foreach (var l in extended)
        {
            store.SaveLease(l);
            _ = audit.WriteAsync("lease", "lease.extended", agentId: l.AgentId, agentName: l.AgentName, operatorIdentity: operatorIdentity,
                details: $"lease={l.Id}; added={by}; expires={l.ExpiresUtcDisplay:u}");
            bus.Publish(EventTypes.LeaseExtended, new { l.Id, l.AgentId, l.ExpiresUtcDisplay, remainingSeconds = Remaining(l)?.TotalSeconds }, EventTarget(l));
        }
        if (extended.Count > 0) Changed?.Invoke(this, EventArgs.Empty);
        return extended.Count;
    }

    private void OnRevoked(OverrideLease l, string by)
    {
        store.SaveLease(l);
        _ = audit.WriteAsync("lease", "lease.revoked", agentId: l.AgentId, agentName: l.AgentName, operatorIdentity: by, details: $"lease={l.Id}; reason={l.RevocationReason}");
        bus.Publish(EventTypes.LeaseRevoked, new { l.Id, l.AgentId, reason = l.RevocationReason }, EventTarget(l));
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
