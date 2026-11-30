using System.Text.Json.Serialization;

namespace Bridge.Core.Models;

public sealed record OperatorMessage
{
    public required string Id { get; init; }
    public string? ThreadId { get; init; }
    public string? AgentId { get; init; }
    public string? TaskId { get; init; }
    public string? ActionId { get; init; }
    public MessageSender Sender { get; init; }
    public MessageKind Kind { get; init; }
    public required string Text { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed record OperatorQuestion
{
    public required string Id { get; init; }
    public required string AgentId { get; init; }
    public string AgentName { get; init; } = "";
    public string? TaskId { get; init; }
    public string? ActionId { get; init; }
    public MessageKind Kind { get; init; } = MessageKind.Question;
    public required string Text { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public QuestionState State { get; set; }
    public string? Answer { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? AnsweredUtc { get; set; }
    public DateTimeOffset ExpiresUtc { get; init; }
}

public sealed record Recording
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Application { get; init; } = "";
    public string Goal { get; init; } = "";
    public EnvironmentKind Environment { get; init; }
    public string? ProfileId { get; init; }
    public string Customer { get; init; } = "";
    public RecordingState State { get; set; }
    public bool AvailableToAgents { get; set; } = true;
    public DateTimeOffset StartedUtc { get; init; }
    public DateTimeOffset? StoppedUtc { get; set; }
    public List<string> Gaps { get; init; } = [];
    public List<string> SensitiveSelectors { get; init; } = [];
}

public sealed record ElementFingerprint
{
    public string Tag { get; init; } = "";
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? Label { get; init; }
    public string? TestId { get; init; }
    public string? Css { get; init; }
    public string? InputType { get; init; }
    public string? Frame { get; init; }
    public bool InShadowRoot { get; init; }
}

public sealed record RecordingEvent
{
    public required string Id { get; init; }
    public required string RecordingId { get; init; }
    public int Sequence { get; init; }
    /// <summary>navigate, click, change, select, submit, key, annotation, decision, expected, exception, gap, auth-pause, auth-resume</summary>
    public required string Kind { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
    public ElementFingerprint? Element { get; init; }
    /// <summary>Value after redaction. Null when redacted or not applicable.</summary>
    public string? Value { get; init; }
    public bool Redacted { get; init; }
    public string? RedactionReason { get; init; }
    public string? Note { get; init; }
    public string? BeforeSummary { get; init; }
    public string? AfterSummary { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
}

public sealed record ProcedureInput
{
    public required string Name { get; init; }
    public string Type { get; init; } = "string";
    public bool Required { get; init; }
    public string? Description { get; init; }
}

public sealed record ProcedureStep
{
    public required string Intent { get; init; }
    public string? Verify { get; init; }
    public RiskLevel? Risk { get; init; }
    public IReadOnlyList<ElementTarget> Locators { get; init; } = [];
    public string? Notes { get; init; }
}

public sealed record ProcedureException
{
    public required string Condition { get; init; }
    public required string Action { get; init; }
}

/// <summary>Structured procedure body (the YAML example in the specification, as JSON).</summary>
public sealed record ProcedureContent
{
    public string Purpose { get; init; } = "";
    public IReadOnlyList<ProcedureInput> Inputs { get; init; } = [];
    public IReadOnlyList<string> Preconditions { get; init; } = [];
    public IReadOnlyList<ProcedureStep> Steps { get; init; } = [];
    public IReadOnlyList<ProcedureException> Exceptions { get; init; } = [];
    public string Success { get; init; } = "";
    public IReadOnlyList<string> BusinessRules { get; init; } = [];
    public IReadOnlyList<string> SourceRecordingIds { get; init; } = [];
    public IReadOnlyList<string> KnownLimitations { get; init; } = [];
    public IReadOnlyList<string> Evidence { get; init; } = [];
    public string? AppVersion { get; init; }
    public DateTimeOffset? ValidatedUtc { get; init; }
}

public sealed record Procedure
{
    /// <summary>Stable slug, e.g. "zoho.create-contact".</summary>
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Application { get; init; } = "";
    /// <summary>"generic" or "customer".</summary>
    public string Scope { get; init; } = "generic";
    public string? Customer { get; init; }
    public EnvironmentKind? Environment { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTimeOffset CreatedUtc { get; init; }
}

public sealed record ProcedureVersion
{
    public required string ProcedureId { get; init; }
    public int Version { get; init; }
    public KnowledgeStatus Status { get; init; }
    public required ProcedureContent Content { get; init; }
    public string Markdown { get; init; } = "";
    public required string Provenance { get; init; }
    public string CreatedBy { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public string? ReviewedBy { get; init; }
    public DateTimeOffset? ReviewedUtc { get; init; }
    public int? ParentVersion { get; init; }
    public string ContentHash { get; init; } = "";
    /// <summary>True when the version originated from an imported pack and has not been re-reviewed locally.</summary>
    public bool Untrusted { get; init; }
}

public sealed record ProcedureWithVersion(Procedure Procedure, ProcedureVersion Version);

public sealed record KnowledgeProposal
{
    public required string Id { get; init; }
    public required string AgentId { get; init; }
    public string AgentName { get; init; } = "";
    /// <summary>Existing procedure id for a revision, or the proposed new id.</summary>
    public required string ProcedureId { get; init; }
    public int? BaseVersion { get; init; }
    public required string Title { get; init; }
    public string Application { get; init; } = "";
    public string Scope { get; init; } = "generic";
    public string? Customer { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public required ProcedureContent Content { get; init; }
    public string? Rationale { get; init; }
    public ProposalState State { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string? ReviewNote { get; set; }
    public int? ResultingVersion { get; set; }
}

public sealed record KnowledgeQuery
{
    public string? Text { get; init; }
    public string? Application { get; init; }
    public string? Customer { get; init; }
    public EnvironmentKind? Environment { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool IncludeNonApproved { get; init; }
    public int Limit { get; init; } = 20;
}

public sealed record KnowledgePack
{
    public int SchemaVersion { get; init; } = 1;
    public string Name { get; init; } = "";
    public DateTimeOffset ExportedUtc { get; init; }
    public IReadOnlyList<KnowledgePackEntry> Procedures { get; init; } = [];
    /// <summary>SHA-256 over the canonical JSON of <see cref="Procedures"/>.</summary>
    public string Checksum { get; init; } = "";
}

public sealed record KnowledgePackEntry
{
    public required Procedure Procedure { get; init; }
    public required IReadOnlyList<ProcedureVersion> Versions { get; init; }
}

public sealed record AuditEvent
{
    public long Sequence { get; init; }
    public required string Id { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
    public required string CorrelationId { get; init; }
    /// <summary>action, approval, lease, mode, stop, pairing, profile, knowledge, recording, policy, operator, system</summary>
    public required string Category { get; init; }
    public required string EventType { get; init; }
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }
    public string? OperatorIdentity { get; init; }
    public string? ProfileId { get; init; }
    public string? ActionId { get; init; }
    public string? ActionType { get; init; }
    public string? Target { get; init; }
    public string? PolicyResult { get; init; }
    public string? ApprovalRef { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }
    public string? Result { get; init; }
    public string? Error { get; init; }
    public string? Details { get; init; }
    public string? PreviousHash { get; init; }
    public string? Hash { get; init; }
}

public sealed record BridgeEvent
{
    public long Sequence { get; init; }
    public required string Type { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
    /// <summary>When set, only this agent receives the event; null = broadcast to all authenticated agents.</summary>
    [JsonIgnore]
    public string? AgentId { get; init; }
    public object? Data { get; init; }
}
