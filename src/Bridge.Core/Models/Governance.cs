namespace Bridge.Core.Models;

/// <summary>
/// An operator-authored policy rule. Rules are kept separate from learned procedural knowledge;
/// imported knowledge packs can never create or alter rules.
/// </summary>
public sealed record PolicyRule
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public PolicyEffect Effect { get; init; }
    public RuleScope Scope { get; init; } = RuleScope.Persistent;
    /// <summary>Empty = any non-privileged action type. Privileged types (script/CDP) must be listed explicitly.</summary>
    public IReadOnlyList<ActionType> ActionTypes { get; init; } = [];
    /// <summary>Origin glob, e.g. "https://*.example.com". Null = any origin.</summary>
    public string? OriginPattern { get; init; }
    /// <summary>Regex over the resolved element's accessible name (not the agent's claim).</summary>
    public string? TargetNamePattern { get; init; }
    /// <summary>Regex over the navigation URL path (navigate actions).</summary>
    public string? UrlPattern { get; init; }
    public IReadOnlyList<EnvironmentKind> Environments { get; init; } = [];
    public IReadOnlyList<string> ProfileIds { get; init; } = [];
    public string? AgentId { get; init; }
    public string? TaskId { get; init; }
    /// <summary>Allow rules never apply above this risk.</summary>
    public RiskLevel MaxRisk { get; init; } = RiskLevel.Medium;
    /// <summary>For Deny/RequireApproval classification rules: the risk to assign when matched.</summary>
    public RiskLevel? AssignRisk { get; init; }
    /// <summary>Page grants: only this tab...</summary>
    public string? TabId { get; init; }
    /// <summary>...and only this document generation (any navigation or SPA route change ends the grant).</summary>
    public long? DocumentGeneration { get; init; }
    /// <summary>Never matches credential/secret fields, or actions whose target wasn't resolved.</summary>
    public bool ExcludeSensitive { get; init; }
    public int? RemainingUses { get; set; }
    public DateTimeOffset? ExpiresUtc { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string CreatedBy { get; init; } = "operator";
    public bool Enabled { get; init; } = true;
    public string? Notes { get; init; }
}

/// <summary>Organisational hard restrictions. Evaluated before leases: even Unrestricted cannot pass them.</summary>
public sealed record HardRestrictions
{
    public IReadOnlyList<string> ProhibitedOriginPatterns { get; init; } = [];
    public IReadOnlyList<ActionType> ProhibitedActionTypes { get; init; } = [];
    public IReadOnlyList<EnvironmentKind> NoPrivilegedActionsIn { get; init; } = [];
    public bool AllowUnrestrictedInProd { get; init; } = true;
}

public sealed record OverrideLease
{
    public required string Id { get; init; }
    public required string AgentId { get; init; }
    public required string AgentName { get; init; }
    /// <summary>Global = all explicitly paired profiles within organisational boundaries.</summary>
    public bool Global { get; init; }
    public IReadOnlyList<string> ProfileIds { get; init; } = [];
    /// <summary>Empty = all tabs of the scoped profiles.</summary>
    public IReadOnlyList<string> TabIds { get; init; } = [];
    /// <summary>Empty = the profile's allowed origins.</summary>
    public IReadOnlyList<string> OriginPatterns { get; init; } = [];
    public LeaseDuration DurationKind { get; init; }
    public TimeSpan? Duration { get; init; }
    public string? TaskId { get; init; }
    public DateTimeOffset GrantedUtc { get; init; }
    /// <summary>Monotonic timestamp (IClock.MonotonicNow) at which the lease expires.</summary>
    public TimeSpan? ExpiresAtMonotonic { get; init; }
    public DateTimeOffset? ExpiresUtcDisplay { get; init; }
    public DateTimeOffset? RevokedUtc { get; set; }
    public string? RevocationReason { get; set; }
    public string GrantedBy { get; init; } = "operator";
}

public sealed record PolicyDecision
{
    public PolicyEffect Effect { get; init; }
    public RiskLevel Risk { get; init; }
    public required string Reason { get; init; }
    public string? ErrorCode { get; init; }
    public string? MatchedRuleId { get; init; }
    public string? LeaseId { get; init; }
    public IReadOnlyList<string> Trail { get; init; } = [];

    public bool IsAllow => Effect == PolicyEffect.Allow;
}

/// <summary>An approval is bound to the exact action and the state it was proposed against.</summary>
public sealed record ApprovalBinding
{
    public required string ActionHash { get; init; }
    public required string ProfileId { get; init; }
    public required string Origin { get; init; }
    public long DocumentGeneration { get; init; }
    public required string AgentId { get; init; }
    public string? TaskId { get; init; }
    public required string TabId { get; init; }
    public DateTimeOffset ExpiresUtc { get; init; }
}

public sealed class ApprovalRequest
{
    public required string Id { get; init; }
    public required string ActionId { get; init; }
    public required ApprovalBinding Binding { get; init; }
    public required string AgentName { get; init; }
    public string? TaskGoal { get; init; }
    public required string ProfileName { get; init; }
    public string Customer { get; init; } = "";
    public EnvironmentKind Environment { get; init; }
    public required string TargetDescription { get; init; }
    public required string ActionSummary { get; init; }
    public ActionType? ActionType { get; init; }
    public bool SensitiveTarget { get; init; }
    public string? CurrentValue { get; init; }
    public string? ProposedValue { get; init; }
    public string? Rationale { get; init; }
    public RiskLevel Risk { get; init; }
    public required string RiskReason { get; init; }
    public string Impact { get; init; } = "";
    public string Reversibility { get; init; } = "Unknown - no rollback information available.";
    public string Uncertainty { get; init; } = "";
    public bool RequireTypedConfirmation { get; init; }
    public string? TypedConfirmationText { get; init; }
    public ActionState State { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? DecidedUtc { get; set; }
    public string? DecidedBy { get; set; }
    public string? DenialReason { get; set; }
    public string? DiscussionThreadId { get; set; }
    /// <summary>Picture of the target for the operator. Kept in memory only, never stored or sent to agents.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Bridge.Core.Contracts.TargetPreview? Preview { get; set; }
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ApprovalGrantScope>))]
public enum ApprovalGrantScope { Once, Batch, Task, Page }

public sealed record ApprovalDecisionOptions
{
    public ApprovalGrantScope Scope { get; init; } = ApprovalGrantScope.Once;
    public int BatchCount { get; init; }
    public TimeSpan BatchDuration { get; init; } = TimeSpan.FromMinutes(10);
    public string? TypedConfirmation { get; init; }
}
