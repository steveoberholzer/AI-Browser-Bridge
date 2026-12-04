using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Microsoft.Extensions.Logging;

namespace Bridge.Governance;

/// <summary>
/// Composes the governance services around a browser controller and wires cross-cutting rules:
/// reconnection resets Trusted to Supervised, pairing revocation and profile switches revoke leases, and a
/// housekeeping tick expires approvals, leases and questions. An agent going idle does NOT revoke its leases:
/// agents call the API in bursts (the CLI is stateless), so idleness says nothing about intent, and a lease the
/// operator granted for 15 minutes must last 15 minutes.
/// </summary>
public sealed class BridgeRuntime : IDisposable
{
    public IClock Clock { get; }
    public IEventBus Events { get; }
    public IAuditWriter Audit { get; }
    public GovernanceState Governance { get; }
    public LeaseService Leases { get; }
    public RuleSet Rules { get; }
    public PolicyEvaluator Policy { get; }
    public ApprovalService Approvals { get; }
    public AgentRegistry Agents { get; }
    public TaskService Tasks { get; }
    public ActionDispatcher Dispatcher { get; }
    public IOperatorChannel Operator { get; }
    public IProfileStore Profiles { get; }
    public IBrowserController Browser { get; }

    public BridgeRuntime(IBrowserController browser, IClock clock, IEventBus events, IAuditWriter audit, IProfileStore profiles, IAgentStore agentStore,
        ITaskStore taskStore, IActionStore actionStore, IPolicyStore policyStore, IOperatorChannel operatorChannel, GovernanceSettings settings, ILoggerFactory logs)
    {
        Browser = browser; Clock = clock; Events = events; Audit = audit; Profiles = profiles; Operator = operatorChannel;
        Governance = new GovernanceState(clock, events, audit);
        Leases = new LeaseService(clock, audit, events, actionStore, profiles);
        Rules = new RuleSet(policyStore, clock);
        Policy = new PolicyEvaluator(Rules, Leases);
        Approvals = new ApprovalService(clock, events, audit, actionStore);
        Agents = new AgentRegistry(agentStore, clock, audit, events);
        Tasks = new TaskService(taskStore, clock, audit, events);
        Dispatcher = new ActionDispatcher(browser, Policy, Rules, Leases, Approvals, Governance, Tasks, Agents, audit, events, actionStore, clock, settings,
            logs.CreateLogger<ActionDispatcher>());

        Agents.AgentConnected += OnAgentConnected;
        Agents.AgentDisconnected += OnAgentDisconnected;
        Agents.AgentRevoked += OnAgentRevoked;
        Governance.Changed += OnGovernanceChanged;
        _lastProfileId = Governance.Profile?.Id;
    }

    private string? _lastProfileId;

    private void OnAgentConnected(object? sender, AgentIdentity agent)
    {
        Governance.ResetToSafeMode($"agent {agent.Name} (re)connected");
        Operator.PostSystem($"Agent '{agent.Name}' connected.", agentId: agent.Id);
    }

    private void OnAgentDisconnected(object? sender, AgentIdentity agent)
    {
        var held = Leases.Active.Count(l => l.AgentId == agent.Id || l.AgentId == LeaseService.AllAgents);
        Operator.PostSystem(held == 0
            ? $"Agent '{agent.Name}' disconnected or idle."
            : $"Agent '{agent.Name}' is idle. Its unrestricted lease stays active until it ends or you restore the safety gates.", agentId: agent.Id);
    }

    private void OnAgentRevoked(object? sender, AgentIdentity agent)
    {
        Leases.Revoke(l => l.AgentId == agent.Id, "agent revoked", "system");
        Operator.PostSystem($"Agent '{agent.Name}' was revoked; its leases ended.", agentId: agent.Id);
    }

    private void OnGovernanceChanged(object? sender, EventArgs e)
    {
        var current = Governance.Profile?.Id;
        if (current == _lastProfileId) return;
        _lastProfileId = current;
        // Profile switch: non-global leases for other profiles end; approvals bound to the old profile are cancelled.
        Leases.Revoke(l => !l.Global || current is null || !l.ProfileIds.Contains(current), "profile switched", "system");
        foreach (var a in Approvals.Pending.Where(a => a.Binding.ProfileId != current)) Approvals.Cancel(a.Id, "profile switched");
        Rules.ClearEphemeral();
    }

    /// <summary>Periodic housekeeping; the desktop calls this every second.</summary>
    public void Tick()
    {
        Approvals.ExpireDue();
        Leases.ExpireDue();
        Operator.ExpireDue();
        Agents.SweepDisconnected(id => Events.SubscriberCount(id) > 0);
    }

    public void Dispose()
    {
        Agents.AgentConnected -= OnAgentConnected;
        Agents.AgentDisconnected -= OnAgentDisconnected;
        Agents.AgentRevoked -= OnAgentRevoked;
        Governance.Changed -= OnGovernanceChanged;
        Dispatcher.Dispose();
    }
}
