namespace Bridge.Core.Models;

/// <summary>
/// A recording turned into steps an agent can run again. Each "action" step is an ordinary agent action: it goes
/// through policy and approval like any other. "operator" steps are ones the bridge never does for the operator
/// (signing in, secret or unrecorded values, steps inside frames).
/// </summary>
public sealed record ReplayPlan
{
    public required string RecordingId { get; init; }
    public required string Name { get; init; }
    public string Application { get; init; } = "";
    public string Goal { get; init; } = "";
    public IReadOnlyList<ReplayStep> Steps { get; init; } = [];
    /// <summary>Recorded field values that can be changed for this run (by field name).</summary>
    public IReadOnlyList<ReplayInput> Inputs { get; init; } = [];
    /// <summary>Inputs given for this run that match no recorded field (probably a typo).</summary>
    public IReadOnlyList<string> UnknownInputs { get; init; } = [];
    /// <summary>Operator notes left at the end of the recording, and warnings about the plan.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    public IReadOnlyList<string> Gaps { get; init; } = [];
    public string ContentTrust { get; init; } = "";
}

public static class ReplayStepKinds
{
    public const string Action = "action";
    public const string Operator = "operator";
}

public sealed record ReplayStep
{
    public int Number { get; init; }
    public required string Kind { get; init; }
    public required string Summary { get; init; }
    /// <summary>For action steps: the request to submit (add taskId/tabId). Null for operator steps.</summary>
    public BrowserActionRequest? Action { get; init; }
    /// <summary>The input name that supplies this step's value, when it has one.</summary>
    public string? Input { get; init; }
    /// <summary>The operator's annotations recorded just before this step.</summary>
    public string? Note { get; init; }
}

public sealed record ReplayInput
{
    public required string Name { get; init; }
    public string? Recorded { get; init; }
    public string? Value { get; init; }
    public bool Changed { get; init; }
}
