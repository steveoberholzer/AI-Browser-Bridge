namespace Bridge.Core.Api;

public static class EnvelopeStatus
{
    public const string Completed = "completed";
    public const string PendingApproval = "pendingApproval";
    public const string AwaitingOperator = "awaitingOperator";
    public const string Denied = "denied";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
    /// <summary>Extension: approved/admitted and currently running. Poll the action.</summary>
    public const string Executing = "executing";
}

public sealed record ApiError
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public bool Retryable { get; init; }
    public string? CorrelationId { get; init; }
    public object? Details { get; init; }
}

public sealed record Envelope
{
    public required string RequestId { get; init; }
    public required string Status { get; init; }
    public object? Result { get; init; }
    public ApiError? Error { get; init; }
    public string? ActionId { get; init; }
    /// <summary>Detailed lifecycle state for actions (see ActionState).</summary>
    public string? State { get; init; }
}

/// <summary>Stable error codes. Never change existing values.</summary>
public static class ErrorCodes
{
    public const string Unauthorized = "UNAUTHORIZED";
    public const string Forbidden = "FORBIDDEN";
    public const string ScopeMissing = "SCOPE_MISSING";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string MalformedJson = "MALFORMED_JSON";
    public const string NotFound = "NOT_FOUND";
    public const string StaleState = "STALE_STATE";
    public const string StaleElement = "STALE_ELEMENT";
    public const string ElementNotFound = "ELEMENT_NOT_FOUND";
    public const string AmbiguousTarget = "AMBIGUOUS_TARGET";
    public const string ElementNotInteractable = "ELEMENT_NOT_INTERACTABLE";
    public const string IdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string RateLimited = "RATE_LIMITED";
    public const string Timeout = "TIMEOUT";
    public const string EmergencyStop = "EMERGENCY_STOP";
    public const string AgentRevoked = "AGENT_REVOKED";
    public const string HardRestriction = "HARD_RESTRICTION";
    public const string OutOfScope = "OUT_OF_SCOPE";
    public const string OriginNotAllowed = "ORIGIN_NOT_ALLOWED";
    public const string ProfileNotConfirmed = "PROFILE_NOT_CONFIRMED";
    public const string TaskRequired = "TASK_REQUIRED";
    public const string TaskInactive = "TASK_INACTIVE";
    public const string PolicyDenied = "POLICY_DENIED";
    public const string ModeDenied = "MODE_DENIED";
    public const string PrivilegedCapability = "PRIVILEGED_CAPABILITY";
    public const string ApprovalDenied = "APPROVAL_DENIED";
    public const string ApprovalExpired = "APPROVAL_EXPIRED";
    public const string ApprovalInvalidated = "APPROVAL_INVALIDATED";
    public const string Cancelled = "CANCELLED";
    public const string BrowserUnavailable = "BROWSER_UNAVAILABLE";
    public const string BrowserCrashed = "BROWSER_CRASHED";
    public const string NavigationFailed = "NAVIGATION_FAILED";
    public const string ScriptError = "SCRIPT_ERROR";
    public const string Unsupported = "UNSUPPORTED";
    public const string AuditUnavailable = "AUDIT_UNAVAILABLE";
    public const string OutcomeUnknown = "OUTCOME_UNKNOWN";
    public const string InvalidHost = "INVALID_HOST";
    public const string InvalidOrigin = "INVALID_ORIGIN";
    public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";
    public const string Conflict = "CONFLICT";
    public const string Internal = "INTERNAL_ERROR";
    public const string DialogOpen = "DIALOG_OPEN";
}

/// <summary>Thrown by bridge services to map to a stable API error.</summary>
public class BridgeException(string code, string message, int httpStatus = 400, bool retryable = false, object? details = null)
    : Exception(message)
{
    public string Code { get; } = code;
    public int HttpStatus { get; } = httpStatus;
    public bool Retryable { get; } = retryable;
    public object? Details { get; } = details;
}

/// <summary>The error for anything tried while a page dialog is open (the page is paused until it's answered).</summary>
public static class DialogErrors
{
    public static string Message(Bridge.Core.Models.PageDialog d) =>
        $"The page is showing a {d.Kind} dialog and is paused until it's answered: \"{Bridge.Core.Util.Redactor.Truncate(d.Message, 200)}\". Answer it with the dialog action (accept or dismiss) first.";

    public static BridgeException Open(Bridge.Core.Models.PageDialog d) => new(ErrorCodes.DialogOpen, Message(d), 409, details: d);
}
