using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

/// <summary>
/// Agent pairing and authentication. Tokens are 256-bit random values; only their SHA-256 hash is stored.
/// The plain token exists in memory only until the pairing agent collects it once.
/// </summary>
public sealed class AgentRegistry(IAgentStore store, IClock clock, IAuditWriter audit, IEventBus bus)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, PairingRequest> _pairings = [];
    private readonly Dictionary<string, DateTimeOffset> _lastSeen = [];
    public static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ConnectedWindow = TimeSpan.FromMinutes(2);
    public const int MaxPendingPairings = 5;

    public event EventHandler? Changed;
    /// <summary>Raised when an agent becomes active after being disconnected (reconnection).</summary>
    public event EventHandler<AgentIdentity>? AgentConnected;
    /// <summary>The agent went idle (no calls for <see cref="ConnectedWindow"/>). Not a revocation: its leases stay.</summary>
    public event EventHandler<AgentIdentity>? AgentDisconnected;
    /// <summary>The operator revoked the agent's pairing.</summary>
    public event EventHandler<AgentIdentity>? AgentRevoked;

    public IReadOnlyList<AgentIdentity> Agents => store.List();

    public IReadOnlyList<PairingRequest> PendingPairings
    {
        get { ExpirePairings(); lock (_gate) return _pairings.Values.Where(p => p.State == PairingState.Pending).ToList(); }
    }

    public PairingRequest RequestPairing(string agentName, IReadOnlyList<string> scopes, string pollSecretHash)
    {
        agentName = (agentName ?? "").Trim();
        if (agentName.Length is 0 or > 64 || agentName.Any(char.IsControl))
            throw new BridgeException(ErrorCodes.InvalidRequest, "Agent name must be 1-64 printable characters.");
        if (pollSecretHash is not { Length: 64 } || !pollSecretHash.All(Uri.IsHexDigit))
            throw new BridgeException(ErrorCodes.InvalidRequest, "pollSecretHash must be a SHA-256 hex digest of a client-held secret.");
        var requested = (scopes.Count == 0 ? AgentScopes.All : scopes).Where(AgentScopes.All.Contains).Distinct().ToList();
        ExpirePairings();
        var p = new PairingRequest
        {
            Id = Ids.New("pair"), AgentName = agentName, Code = Ids.RandomDigits(6), RequestedScopes = requested, PollSecretHash = pollSecretHash.ToLowerInvariant(),
            CreatedUtc = clock.UtcNow, ExpiresUtc = clock.UtcNow + PairingLifetime, State = PairingState.Pending,
        };
        lock (_gate)
        {
            if (_pairings.Values.Count(x => x.State == PairingState.Pending) >= MaxPendingPairings)
                throw new BridgeException(ErrorCodes.RateLimited, "Too many pending pairing requests.", 429, retryable: true);
            _pairings[p.Id] = p;
        }
        _ = audit.WriteAsync("pairing", "pairing.requested", agentName: agentName, details: $"pairing={p.Id}; scopes={string.Join(",", requested)}");
        Changed?.Invoke(this, EventArgs.Empty);
        return p;
    }

    /// <summary>Poll by the pairing client. Returns the token exactly once after operator approval.</summary>
    public (PairingState State, string? Token, AgentIdentity? Agent) PollPairing(string pairingId, string pollSecret)
    {
        ExpirePairings();
        lock (_gate)
        {
            if (!_pairings.TryGetValue(pairingId, out var p) || !Ids.FixedTimeEqualsHex(Ids.Sha256Hex(pollSecret ?? ""), p.PollSecretHash))
                throw new BridgeException(ErrorCodes.NotFound, "Unknown pairing request.", 404);
            if (p.State == PairingState.Approved && p.PendingToken is not null)
            {
                var token = p.PendingToken;
                p.PendingToken = null;
                p.State = PairingState.Collected;
                return (PairingState.Approved, token, store.Get(p.AgentId!));
            }
            return (p.State, null, null);
        }
    }

    /// <summary>Operator-only: approve a pairing request shown in the desktop UI.</summary>
    public AgentIdentity ApprovePairing(string pairingId, IReadOnlyList<string> grantedScopes, string operatorIdentity)
    {
        PairingRequest p;
        lock (_gate)
        {
            if (!_pairings.TryGetValue(pairingId, out p!) || p.State != PairingState.Pending || clock.UtcNow >= p.ExpiresUtc)
                throw new InvalidOperationException("Pairing request is no longer pending.");
        }
        var token = "aibb_" + Ids.RandomToken(32);
        var agent = new AgentIdentity
        {
            Id = Ids.New("agent"), Name = p.AgentName, Scopes = grantedScopes.Where(AgentScopes.All.Contains).Distinct().ToList(),
            TokenHash = Ids.Sha256Hex(token), CreatedUtc = clock.UtcNow,
        };
        store.Save(agent);
        lock (_gate)
        {
            p.State = PairingState.Approved;
            p.GrantedScopes = agent.Scopes;
            p.AgentId = agent.Id;
            p.PendingToken = token;
        }
        _ = audit.WriteAsync("pairing", "pairing.approved", agentId: agent.Id, agentName: agent.Name, operatorIdentity: operatorIdentity, details: $"scopes={string.Join(",", agent.Scopes)}");
        Changed?.Invoke(this, EventArgs.Empty);
        return agent;
    }

    public void RejectPairing(string pairingId, string operatorIdentity)
    {
        lock (_gate)
        {
            if (!_pairings.TryGetValue(pairingId, out var p) || p.State != PairingState.Pending) return;
            p.State = PairingState.Rejected;
        }
        _ = audit.WriteAsync("pairing", "pairing.rejected", operatorIdentity: operatorIdentity, details: pairingId);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ExpirePairings()
    {
        lock (_gate)
        {
            foreach (var p in _pairings.Values.Where(p => p.State == PairingState.Pending && clock.UtcNow >= p.ExpiresUtc)) p.State = PairingState.Expired;
            foreach (var p in _pairings.Values.Where(p => p.State == PairingState.Approved && p.PendingToken is not null && clock.UtcNow >= p.ExpiresUtc))
            {
                p.PendingToken = null; // uncollected token is discarded
                p.State = PairingState.Expired;
            }
            foreach (var old in _pairings.Values.Where(p => clock.UtcNow - p.CreatedUtc > TimeSpan.FromHours(1)).Select(p => p.Id).ToList()) _pairings.Remove(old);
        }
    }

    /// <summary>Authenticates a bearer token. Returns null for unknown or revoked tokens.</summary>
    public AgentIdentity? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return null;
        var agent = store.FindByTokenHash(Ids.Sha256Hex(token));
        if (agent is null || agent.IsRevoked) return null;
        bool reconnect;
        lock (_gate)
        {
            reconnect = !_lastSeen.TryGetValue(agent.Id, out var last) || clock.UtcNow - last > ConnectedWindow;
            _lastSeen[agent.Id] = clock.UtcNow;
        }
        if (reconnect)
        {
            _ = audit.WriteAsync("pairing", "agent.connected", agentId: agent.Id, agentName: agent.Name);
            AgentConnected?.Invoke(this, agent);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        return agent;
    }

    public bool IsConnected(string agentId)
    {
        lock (_gate) return _lastSeen.TryGetValue(agentId, out var last) && clock.UtcNow - last <= ConnectedWindow;
    }

    public DateTimeOffset? LastSeen(string agentId) { lock (_gate) return _lastSeen.TryGetValue(agentId, out var l) ? l : null; }

    /// <summary>Marks idle agents as disconnected (called periodically).</summary>
    public void SweepDisconnected(Func<string, bool> hasOpenStream)
    {
        List<string> gone;
        lock (_gate)
        {
            gone = _lastSeen.Where(kv => clock.UtcNow - kv.Value > ConnectedWindow && !hasOpenStream(kv.Key)).Select(kv => kv.Key).ToList();
            foreach (var g in gone) _lastSeen.Remove(g);
        }
        foreach (var id in gone)
            if (store.Get(id) is { } a)
            {
                _ = audit.WriteAsync("pairing", "agent.disconnected", agentId: a.Id, agentName: a.Name);
                AgentDisconnected?.Invoke(this, a);
            }
        if (gone.Count > 0) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Touch(string agentId) { lock (_gate) _lastSeen[agentId] = clock.UtcNow; }

    public void Revoke(string agentId, string operatorIdentity)
    {
        var a = store.Get(agentId);
        if (a is null || a.IsRevoked) return;
        store.Save(a with { RevokedUtc = clock.UtcNow });
        lock (_gate) _lastSeen.Remove(agentId);
        _ = audit.WriteAsync("pairing", "agent.revoked", agentId: a.Id, agentName: a.Name, operatorIdentity: operatorIdentity);
        bus.Publish(EventTypes.LeaseRevoked, new { agentId, reason = "agent revoked" }, agentId);
        AgentRevoked?.Invoke(this, a);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

public sealed class TaskService(ITaskStore store, IClock clock, IAuditWriter audit, IEventBus bus)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AgentTask> _active = store.ListActive().ToDictionary(t => t.Id);

    public event EventHandler<AgentTask>? TaskEnded;
    public event EventHandler? Changed;

    public IReadOnlyList<AgentTask> Active { get { lock (_gate) return _active.Values.Where(t => t.State == TaskState.Active).ToList(); } }

    public AgentTask? Get(string id)
    {
        lock (_gate) if (_active.TryGetValue(id, out var t)) return t;
        return store.Get(id);
    }

    public AgentTask Begin(AgentIdentity agent, string goal, string? profileId, IReadOnlyList<string>? origins, IReadOnlyList<ActionType>? types)
    {
        goal = (goal ?? "").Trim();
        if (goal.Length is 0 or > 2000) throw new BridgeException(ErrorCodes.InvalidRequest, "Task goal must be 1-2000 characters.");
        var t = new AgentTask
        {
            Id = Ids.New("task"), AgentId = agent.Id, Goal = Redactor.RedactText(goal)!, ProfileId = profileId,
            RequestedOrigins = origins?.Select(o => o.TrimEnd('/')).ToList() ?? [], RequestedActionTypes = types?.ToList() ?? [],
            State = TaskState.Active, CreatedUtc = clock.UtcNow,
        };
        store.Save(t);
        lock (_gate) _active[t.Id] = t;
        _ = audit.WriteAsync("task", "task.started", agentId: agent.Id, agentName: agent.Name, profileId: profileId, details: $"task={t.Id}; goal={t.Goal}");
        bus.Publish(EventTypes.TaskUpdated, new { taskId = t.Id, state = t.State }, agent.Id);
        Changed?.Invoke(this, EventArgs.Empty);
        return t;
    }

    public AgentTask Complete(AgentIdentity agent, string taskId, string? summary, bool cancelled = false)
    {
        AgentTask t;
        lock (_gate)
        {
            if (!_active.TryGetValue(taskId, out t!) || t.AgentId != agent.Id)
                throw new BridgeException(ErrorCodes.NotFound, "Active task not found for this agent.", 404);
            t.State = cancelled ? TaskState.Cancelled : TaskState.Completed;
            t.CompletedUtc = clock.UtcNow;
            t.Summary = Redactor.RedactText(summary);
            _active.Remove(taskId);
        }
        store.Save(t);
        _ = audit.WriteAsync("task", cancelled ? "task.cancelled" : "task.completed", agentId: agent.Id, agentName: agent.Name, details: $"task={t.Id}; summary={t.Summary}");
        bus.Publish(EventTypes.TaskUpdated, new { taskId = t.Id, state = t.State }, agent.Id);
        TaskEnded?.Invoke(this, t);
        Changed?.Invoke(this, EventArgs.Empty);
        return t;
    }

    /// <summary>Operator ends a task (e.g. from the UI).</summary>
    public void EndByOperator(string taskId, string operatorIdentity)
    {
        AgentTask? t;
        lock (_gate)
        {
            if (!_active.Remove(taskId, out t)) return;
            t.State = TaskState.Cancelled;
            t.CompletedUtc = clock.UtcNow;
        }
        store.Save(t);
        _ = audit.WriteAsync("task", "task.cancelled", agentId: t.AgentId, operatorIdentity: operatorIdentity, details: $"task={t.Id}");
        bus.Publish(EventTypes.TaskUpdated, new { taskId = t.Id, state = t.State }, t.AgentId);
        TaskEnded?.Invoke(this, t);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
