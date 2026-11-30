namespace Bridge.Core.Models;

/// <summary>
/// A browser profile: one customer/environment identity with its own WebView2 user data folder.
/// Environment identity is chosen by the operator, never inferred from URLs.
/// </summary>
public sealed record BrowserProfile
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string Customer { get; init; } = "";
    public EnvironmentKind Environment { get; init; } = EnvironmentKind.Unknown;
    /// <summary>Origins (scheme://host[:port]) agents may act on. Empty means "not configured" and is treated conservatively.</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];
    public string? PolicyId { get; init; }
    public string HomeUrl { get; init; } = "about:blank";
    public DateTimeOffset CreatedUtc { get; init; }

    /// <summary>Production and unknown environments get the stricter gate set.</summary>
    public bool IsStrict => Environment is EnvironmentKind.Prod or EnvironmentKind.Unknown;
}

public sealed record AgentIdentity
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];
    public required string TokenHash { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? LastSeenUtc { get; set; }
    public DateTimeOffset? RevokedUtc { get; init; }
    public bool IsRevoked => RevokedUtc is not null;
}

public static class AgentScopes
{
    public const string BrowserRead = "browser:read";
    public const string BrowserAct = "browser:act";
    public const string Operator = "operator";
    public const string KnowledgeRead = "knowledge:read";
    public const string KnowledgePropose = "knowledge:propose";
    public const string RecordingsRead = "recordings:read";

    public static readonly IReadOnlyList<string> All =
        [BrowserRead, BrowserAct, Operator, KnowledgeRead, KnowledgePropose, RecordingsRead];
}

public sealed record PairingRequest
{
    public required string Id { get; init; }
    public required string AgentName { get; init; }
    public required string Code { get; init; }
    public IReadOnlyList<string> RequestedScopes { get; init; } = [];
    public required string PollSecretHash { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset ExpiresUtc { get; init; }
    public PairingState State { get; set; }
    public IReadOnlyList<string> GrantedScopes { get; set; } = [];
    public string? AgentId { get; set; }
    /// <summary>Plain token, held in memory only until the agent collects it once.</summary>
    public string? PendingToken { get; set; }
}

public sealed record AgentTask
{
    public required string Id { get; init; }
    public required string AgentId { get; init; }
    public required string Goal { get; init; }
    public string? ProfileId { get; init; }
    public IReadOnlyList<string> RequestedOrigins { get; init; } = [];
    public IReadOnlyList<ActionType> RequestedActionTypes { get; init; } = [];
    public TaskState State { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? CompletedUtc { get; set; }
    public string? Summary { get; set; }
}
