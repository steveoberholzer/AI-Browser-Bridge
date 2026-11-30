using Bridge.Core.Contracts;
using Bridge.Core.Models;

namespace Bridge.Core.Util;

/// <summary>Convenience helpers so callers produce consistent audit events.</summary>
public static class AuditExtensions
{
    public static Task<AuditEvent> WriteAsync(this IAuditWriter writer, string category, string eventType, string? correlationId = null,
        string? agentId = null, string? agentName = null, string? operatorIdentity = null, string? profileId = null, string? actionId = null,
        string? actionType = null, string? target = null, string? policyResult = null, string? approvalRef = null, string? before = null,
        string? after = null, string? result = null, string? error = null, string? details = null) =>
        writer.WriteAsync(new AuditEvent
        {
            Id = Ids.New("aud"), CorrelationId = correlationId ?? Ids.New("corr"), Category = category, EventType = eventType,
            AgentId = agentId, AgentName = agentName, OperatorIdentity = operatorIdentity, ProfileId = profileId, ActionId = actionId,
            ActionType = actionType, Target = target, PolicyResult = policyResult, ApprovalRef = approvalRef, Before = before, After = after,
            Result = result, Error = error, Details = details
        });
}
