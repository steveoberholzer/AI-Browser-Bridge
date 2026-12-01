using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

/// <summary>
/// Approval lifecycle with atomic transitions:
/// AwaitingApproval ⇄ Discussing → Approved | Denied | Expired | Cancelled.
/// Only operator-facing code calls Approve/Deny/StartDiscussion. No response means no execution.
/// </summary>
public sealed class ApprovalService(IClock clock, IEventBus bus, IAuditWriter audit, IActionStore store) : IApprovalService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ApprovalRequest> _byId = [];

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    public event EventHandler<ApprovalRequest>? Changed;

    /// <summary>Raised (outside the lock) when an approval reaches Approved; the dispatcher subscribes to execute.</summary>
    public event EventHandler<(ApprovalRequest Approval, ApprovalDecisionOptions Options)>? Approved;

    /// <summary>Raised when an approval ends without approval (denied/expired/cancelled).</summary>
    public event EventHandler<ApprovalRequest>? Closed;

    public IReadOnlyList<ApprovalRequest> Pending
    {
        get { lock (_gate) return _byId.Values.Where(a => a.State is ActionState.AwaitingApproval or ActionState.Discussing).OrderBy(a => a.CreatedUtc).ToList(); }
    }

    public IReadOnlyList<ApprovalRequest> Recent(int max)
    {
        lock (_gate) return _byId.Values.OrderByDescending(a => a.CreatedUtc).Take(max).ToList();
    }

    public ApprovalRequest? Get(string approvalId) { lock (_gate) return _byId.GetValueOrDefault(approvalId); }

    public ApprovalRequest? GetForAction(string actionId) { lock (_gate) return _byId.Values.FirstOrDefault(a => a.ActionId == actionId); }

    /// <summary>Tells the UI an approval's display changed (for example, its preview arrived). No state change.</summary>
    public void NotifyChanged(ApprovalRequest request) => Changed?.Invoke(this, request);

    public ApprovalRequest Create(ApprovalRequest request)
    {
        request.State = ActionState.AwaitingApproval;
        lock (_gate) _byId[request.Id] = request;
        store.SaveApproval(request);
        bus.Publish(EventTypes.ApprovalRequested, new { approvalId = request.Id, request.ActionId, request.Risk, expiresUtc = request.Binding.ExpiresUtc }, request.Binding.AgentId);
        Changed?.Invoke(this, request);
        return request;
    }

    private bool Transition(string id, ActionState[] from, ActionState requested, Action<ApprovalRequest>? mutate, out ApprovalRequest? approval)
    {
        var to = requested;
        lock (_gate)
        {
            approval = _byId.GetValueOrDefault(id);
            if (approval is null || !from.Contains(approval.State)) return false;
            // Expiry is checked inside the same critical section as the decision: an expired request can never be approved.
            if (to == ActionState.Approved && clock.UtcNow >= approval.Binding.ExpiresUtc)
            {
                approval.State = ActionState.Expired;
                approval.DecidedUtc = clock.UtcNow;
                to = ActionState.Expired;
            }
            else
            {
                approval.State = to;
                mutate?.Invoke(approval);
            }
        }
        store.SaveApproval(approval);
        bus.Publish(EventTypes.ApprovalDecided, new { approvalId = approval.Id, approval.ActionId, state = approval.State, reason = approval.DenialReason }, approval.Binding.AgentId);
        Changed?.Invoke(this, approval);
        return approval.State == requested;
    }

    public bool Approve(string approvalId, string operatorIdentity, ApprovalDecisionOptions options)
    {
        var current = Get(approvalId);
        if (current is null) return false;
        if (current.RequireTypedConfirmation && !string.Equals(options.TypedConfirmation?.Trim(), current.TypedConfirmationText, StringComparison.Ordinal))
            throw new InvalidOperationException($"Type '{current.TypedConfirmationText}' to confirm this critical action.");
        var ok = Transition(approvalId, [ActionState.AwaitingApproval, ActionState.Discussing], ActionState.Approved, a =>
        {
            a.DecidedUtc = clock.UtcNow;
            a.DecidedBy = operatorIdentity;
        }, out var approval);
        if (approval is null) return false;
        _ = audit.WriteAsync("approval", ok ? "approval.approved" : "approval.expired", correlationId: approval.Id, agentName: approval.AgentName,
            agentId: approval.Binding.AgentId, operatorIdentity: operatorIdentity, actionId: approval.ActionId, approvalRef: approval.Id,
            target: approval.TargetDescription, details: $"scope={options.Scope}; batch={options.BatchCount}; hash={approval.Binding.ActionHash}");
        if (ok) Approved?.Invoke(this, (approval, options));
        else Closed?.Invoke(this, approval);
        return ok;
    }

    public bool Deny(string approvalId, string operatorIdentity, string? reason)
    {
        var ok = Transition(approvalId, [ActionState.AwaitingApproval, ActionState.Discussing], ActionState.Denied, a =>
        {
            a.DecidedUtc = clock.UtcNow;
            a.DecidedBy = operatorIdentity;
            a.DenialReason = Redactor.RedactText(reason);
        }, out var approval);
        if (ok && approval is not null)
        {
            _ = audit.WriteAsync("approval", "approval.denied", correlationId: approval.Id, agentId: approval.Binding.AgentId, agentName: approval.AgentName,
                operatorIdentity: operatorIdentity, actionId: approval.ActionId, approvalRef: approval.Id, details: reason);
            Closed?.Invoke(this, approval);
        }
        return ok;
    }

    public bool StartDiscussion(string approvalId, string operatorIdentity)
    {
        var ok = Transition(approvalId, [ActionState.AwaitingApproval], ActionState.Discussing, a => a.DiscussionThreadId ??= a.Id, out var approval);
        if (ok && approval is not null)
            _ = audit.WriteAsync("approval", "approval.discussing", correlationId: approval.Id, agentId: approval.Binding.AgentId, operatorIdentity: operatorIdentity, actionId: approval.ActionId, approvalRef: approval.Id);
        return ok;
    }

    public bool ResumeAwaiting(string approvalId) =>
        Transition(approvalId, [ActionState.Discussing], ActionState.AwaitingApproval, null, out _);

    public bool Cancel(string approvalId, string reason)
    {
        var ok = Transition(approvalId, [ActionState.AwaitingApproval, ActionState.Discussing], ActionState.Cancelled, a =>
        {
            a.DecidedUtc = clock.UtcNow;
            a.DenialReason = reason;
        }, out var approval);
        if (ok && approval is not null)
        {
            _ = audit.WriteAsync("approval", "approval.cancelled", correlationId: approval.Id, agentId: approval.Binding.AgentId, actionId: approval.ActionId, approvalRef: approval.Id, details: reason);
            Closed?.Invoke(this, approval);
        }
        return ok;
    }

    public void CancelAll(string reason)
    {
        foreach (var a in Pending) Cancel(a.Id, reason);
    }

    public void ExpireDue()
    {
        var now = clock.UtcNow;
        foreach (var a in Pending.Where(a => now >= a.Binding.ExpiresUtc))
        {
            if (Transition(a.Id, [ActionState.AwaitingApproval, ActionState.Discussing], ActionState.Expired, x => x.DecidedUtc = now, out var approval) && approval is not null)
            {
                _ = audit.WriteAsync("approval", "approval.expired", correlationId: approval.Id, agentId: approval.Binding.AgentId, actionId: approval.ActionId, approvalRef: approval.Id);
                Closed?.Invoke(this, approval);
            }
        }
    }
}
