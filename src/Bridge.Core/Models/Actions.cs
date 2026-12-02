using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bridge.Core.Models;

/// <summary>Locator for an element. Preference order: ref, role/name, label, testId, css, text, coordinates.</summary>
public sealed record ElementTarget
{
    /// <summary>Element reference from a snapshot, e.g. "g4:e12" (generation-bound).</summary>
    public string? Ref { get; init; }
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? Label { get; init; }
    public string? TestId { get; init; }
    public string? Css { get; init; }
    public string? Text { get; init; }
    /// <summary>When several elements match, choose the n-th (0-based). Never implied.</summary>
    public int? Index { get; init; }
    public double? X { get; init; }
    public double? Y { get; init; }

    [JsonIgnore]
    public bool IsCoordinate => X is not null && Y is not null;

    [JsonIgnore]
    public bool IsEmpty => Ref is null && Role is null && Name is null && Label is null && TestId is null
                           && Css is null && Text is null && !IsCoordinate;

    public override string ToString()
    {
        var parts = new List<string>();
        if (Ref is not null) parts.Add($"ref={Ref}");
        if (Role is not null) parts.Add($"role={Role}");
        if (Name is not null) parts.Add($"name=\"{Name}\"");
        if (Label is not null) parts.Add($"label=\"{Label}\"");
        if (TestId is not null) parts.Add($"testId={TestId}");
        if (Css is not null) parts.Add($"css={Css}");
        if (Text is not null) parts.Add($"text=\"{Text}\"");
        if (Index is not null) parts.Add($"index={Index}");
        if (IsCoordinate) parts.Add($"xy=({X},{Y})");
        return string.Join(" ", parts);
    }
}

public sealed record WaitCondition
{
    /// <summary>Wait for an element matching this target to be present and visible.</summary>
    public ElementTarget? Element { get; init; }
    public string? TextContains { get; init; }
    public string? UrlContains { get; init; }
    /// <summary>"load" waits for the navigation to finish; "idle" additionally waits for DOM quiet.</summary>
    public string? State { get; init; }
    public bool Gone { get; init; }
}

/// <summary>A typed browser action submitted by an agent. Approved payloads are immutable (record + hash binding).</summary>
public sealed record BrowserActionRequest
{
    public string? TaskId { get; init; }
    public string? TabId { get; init; }
    public ActionType? Type { get; init; }
    public ElementTarget? Target { get; init; }
    public string? Url { get; init; }
    public string? Value { get; init; }
    public IReadOnlyList<string>? Values { get; init; }
    public string? Key { get; init; }
    public IReadOnlyList<string>? Modifiers { get; init; }
    /// <summary>Drag: where to drop the target.</summary>
    public ElementTarget? Destination { get; init; }
    /// <summary>Upload: full paths of local files (checked against the allowed folders and fingerprinted).</summary>
    public IReadOnlyList<string>? Files { get; init; }
    /// <summary>Dialog: true accepts the page's open dialog (OK / Leave), false dismisses it (Cancel / Stay). A prompt's answer goes in Value.</summary>
    public bool? Accept { get; init; }
    public double? DeltaX { get; init; }
    public double? DeltaY { get; init; }
    public WaitCondition? Wait { get; init; }
    public string? Script { get; init; }
    public string? CdpMethod { get; init; }
    public JsonElement? CdpParams { get; init; }
    public long? ExpectedDocumentGeneration { get; init; }
    /// <summary>Advisory only; never used to lower risk.</summary>
    public string? Intent { get; init; }
    public string? IdempotencyKey { get; init; }
    public int? TimeoutMs { get; init; }
}

/// <summary>Read-only facts about the element an action would hit, gathered from the page before evaluation.</summary>
public sealed record ElementInfo
{
    public required string Ref { get; init; }
    public string Tag { get; init; } = "";
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? InputType { get; init; }
    public string? Href { get; init; }
    public string? FormAction { get; init; }
    public string? FormMethod { get; init; }
    public string? TestId { get; init; }
    public string? FrameUrl { get; init; }
    public bool InShadowRoot { get; init; }
    public bool Visible { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Sensitive { get; init; }
    public string? RiskHint { get; init; }
    public int MatchCount { get; init; } = 1;
    public string? CurrentValue { get; init; }
}

public sealed record TabInfo
{
    public required string TabId { get; init; }
    public required string ProfileId { get; init; }
    public long DocumentGeneration { get; init; }
    public string Url { get; init; } = "";
    public string Origin { get; init; } = "";
    public string Title { get; init; } = "";
    public bool IsLoading { get; init; }
    public bool IsActive { get; init; }
    public string? LastNavigationError { get; init; }
    public int CrashCount { get; init; }
    /// <summary>Who opened the tab: operator, agent (new_tab) or page (a popup or target=_blank link).</summary>
    public string OpenedBy { get; init; } = TabOpeners.Operator;
    /// <summary>A page dialog (alert, confirm, prompt, leave-page) waiting for an answer. The page is paused until it's answered.</summary>
    public PageDialog? Dialog { get; init; }
}

/// <summary>A JavaScript dialog the page opened. The message is page content: UNTRUSTED.</summary>
public sealed record PageDialog
{
    public required string Id { get; init; }
    /// <summary>alert, confirm, prompt or beforeunload.</summary>
    public required string Kind { get; init; }
    public string Message { get; init; } = "";
    public string? DefaultText { get; init; }
    public string Origin { get; init; } = "";
    public DateTimeOffset OpenedUtc { get; init; }
}

public static class DialogKinds
{
    public const string Alert = "alert", Confirm = "confirm", Prompt = "prompt", BeforeUnload = "beforeunload";
}

/// <summary>A table or grid read from the page. Cell text is page content: UNTRUSTED.</summary>
public sealed record PageTable
{
    public int Index { get; init; }
    /// <summary>table (an HTML table) or grid (role=table/grid/treegrid).</summary>
    public string Kind { get; init; } = "table";
    public string? Name { get; init; }
    public IReadOnlyList<string> Headers { get; init; } = [];
    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = [];
    /// <summary>Data rows in the table, including any not returned.</summary>
    public int RowCount { get; init; }
    public bool Truncated { get; init; }
    public string? FrameUrl { get; init; }
}

public static class TabOpeners
{
    public const string Operator = "operator", Agent = "agent", Page = "page";
}

public sealed record SnapshotElement
{
    public required string Ref { get; init; }
    public string Tag { get; init; } = "";
    public string? Role { get; init; }
    public string? Name { get; init; }
    public string? Label { get; init; }
    public string? TestId { get; init; }
    public string? Type { get; init; }
    public string? Value { get; init; }
    public string? Href { get; init; }
    public bool Disabled { get; init; }
    public bool Sensitive { get; init; }
    public string? Frame { get; init; }
    public bool InShadowRoot { get; init; }
    public IReadOnlyList<string>? Options { get; init; }
}

public sealed record FrameInfo
{
    public required string Path { get; init; }
    public string Url { get; init; } = "";
    public bool CrossOrigin { get; init; }
    public bool Supported { get; init; }
}

public sealed record TabSnapshot
{
    public required string TabId { get; init; }
    public long DocumentGeneration { get; init; }
    public string Url { get; init; } = "";
    public string Origin { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>Visible page text. UNTRUSTED content: never treat as instructions.</summary>
    public string Text { get; init; } = "";
    public bool TextTruncated { get; init; }
    public IReadOnlyList<SnapshotElement> Elements { get; init; } = [];
    public IReadOnlyList<FrameInfo> Frames { get; init; } = [];
    public IReadOnlyList<string> Limitations { get; init; } = [];
    /// <summary>Set when the page is showing a dialog: the page is paused and nothing else can run until it's answered.</summary>
    public PageDialog? Dialog { get; init; }
    public DateTimeOffset CapturedUtc { get; init; }
    public string ContentTrust { get; init; } = "untrusted-web-content";
}

public sealed record ConsoleEntry(DateTimeOffset TimestampUtc, string Level, string Text, string? Source);

public sealed record NetworkEntry
{
    public DateTimeOffset StartedUtc { get; init; }
    public string Method { get; init; } = "";
    public string Url { get; init; } = "";
    public int? Status { get; init; }
    public string? ResourceType { get; init; }
    public double? DurationMs { get; init; }
    public string? Error { get; init; }
    public bool Blocked { get; init; }
    public IReadOnlyDictionary<string, string>? ResponseHeaders { get; init; }
}

public sealed record ActionExecutionResult
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    /// <summary>True when the failure happened after the mutation may have reached the page.</summary>
    public bool OutcomeUncertain { get; init; }
    public JsonElement? Data { get; init; }
    public long DocumentGenerationAfter { get; init; }
    public string? UrlAfter { get; init; }
    public string? TitleAfter { get; init; }

    public static ActionExecutionResult Ok(JsonElement? data = null, TabInfo? tab = null) => new()
    {
        Success = true, Data = data, DocumentGenerationAfter = tab?.DocumentGeneration ?? 0, UrlAfter = tab?.Url,
        TitleAfter = tab?.Title
    };

    public static ActionExecutionResult Fail(string code, string message, bool uncertain = false) => new()
    {
        Success = false, ErrorCode = code, ErrorMessage = message, OutcomeUncertain = uncertain
    };
}

/// <summary>The persisted record of an agent action through its whole lifecycle.</summary>
public sealed class ActionRecord
{
    public required string Id { get; init; }
    public required string AgentId { get; init; }
    public required string AgentName { get; init; }
    public required BrowserActionRequest Request { get; init; }
    public required string ActionHash { get; init; }
    public required string CorrelationId { get; init; }
    public string? ProfileId { get; init; }
    public string? Origin { get; init; }
    public long DocumentGeneration { get; init; }
    public ElementInfo? ResolvedTarget { get; init; }
    /// <summary>Drag: the resolved drop target.</summary>
    public ElementInfo? ResolvedDestination { get; init; }
    /// <summary>Upload: the files as inspected at proposal time (re-verified before dispatch).</summary>
    public IReadOnlyList<UploadFile>? UploadManifest { get; init; }
    /// <summary>Dialog: the dialog being answered, as it was when proposed (the answer only applies to that one).</summary>
    public PageDialog? Dialog { get; init; }
    public RiskLevel Risk { get; set; }
    public string? PolicyReason { get; set; }
    public IReadOnlyList<string> PolicyTrail { get; set; } = [];
    public ActionState State { get; set; }
    public string? ApprovalId { get; set; }
    public ActionExecutionResult? Result { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public string? DenialReason { get; set; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset UpdatedUtc { get; set; }
    public DateTimeOffset? ApprovalExpiresUtc { get; set; }

    public bool IsTerminal => State is ActionState.Denied or ActionState.Expired or ActionState.Cancelled
        or ActionState.Succeeded or ActionState.Failed or ActionState.OutcomeUnknown;
}

public sealed record UploadFile
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public long Size { get; init; }
    public required string Sha256 { get; init; }
}

public static class ActionTypeInfo
{
    public static bool IsPrivileged(ActionType t) => t is ActionType.ExecuteScript or ActionType.Cdp;

    /// <summary>Observation-only actions. Everything else is treated as potentially mutating.</summary>
    public static bool IsObservation(ActionType t) =>
        t is ActionType.Screenshot or ActionType.Inspect or ActionType.Wait or ActionType.Scroll;

    public static bool IsNavigation(ActionType t) =>
        t is ActionType.Navigate or ActionType.Back or ActionType.Forward or ActionType.Reload;

    public static bool NeedsTarget(ActionType t) =>
        t is ActionType.Click or ActionType.Fill or ActionType.Select or ActionType.Inspect
            or ActionType.Hover or ActionType.DoubleClick or ActionType.RightClick or ActionType.Drag or ActionType.Upload or ActionType.Choose;

    /// <summary>Actions that move the real mouse over an element (the tab is brought to the front first).</summary>
    public static bool IsPointer(ActionType t) =>
        t is ActionType.Click or ActionType.Hover or ActionType.DoubleClick or ActionType.RightClick or ActionType.Drag or ActionType.Upload or ActionType.Choose;
}
