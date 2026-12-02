using System.Text.Json.Serialization;

namespace Bridge.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<EnvironmentKind>))]
public enum EnvironmentKind { Unknown = 0, Dev, Uat, Prod }

/// <summary>Operator-selectable operating modes. Unrestricted is only ever reached through an <see cref="OverrideLease"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OperatingMode>))]
public enum OperatingMode { ReadOnly, Supervised, Trusted, Unrestricted }

[JsonConverter(typeof(JsonStringEnumConverter<RiskLevel>))]
public enum RiskLevel { Safe = 0, Low = 1, Medium = 2, High = 3, Critical = 4, Unknown = 5, Prohibited = 6 }

[JsonConverter(typeof(JsonStringEnumConverter<ActionType>))]
public enum ActionType
{
    Navigate, Back, Forward, Reload, Click, Fill, Select, Key, Scroll, Wait, Screenshot, Inspect, ExecuteScript, Cdp, Close, Hover, DoubleClick, RightClick, Drag, Upload, Dialog, Choose
}

/// <summary>Combined action / approval lifecycle (spec §7 approval lifecycle).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ActionState>))]
public enum ActionState
{
    Proposed, AwaitingApproval, Discussing, Approved, Denied, Expired, Cancelled, Executing, Succeeded, Failed, OutcomeUnknown
}

[JsonConverter(typeof(JsonStringEnumConverter<PolicyEffect>))]
public enum PolicyEffect { Allow, Deny, RequireApproval }

[JsonConverter(typeof(JsonStringEnumConverter<RuleScope>))]
public enum RuleScope { Once, Batch, Task, Session, Persistent }

[JsonConverter(typeof(JsonStringEnumConverter<LeaseDuration>))]
public enum LeaseDuration { Minutes, Task, Session, UntilRevoked }

[JsonConverter(typeof(JsonStringEnumConverter<MessageSender>))]
public enum MessageSender { Agent, Operator, System }

[JsonConverter(typeof(JsonStringEnumConverter<MessageKind>))]
public enum MessageKind { Question, Answer, Progress, ApprovalDiscussion, TeachingRequest, CompletionSummary, Info }

[JsonConverter(typeof(JsonStringEnumConverter<QuestionState>))]
public enum QuestionState { Open, Answered, Cancelled, Expired }

[JsonConverter(typeof(JsonStringEnumConverter<TaskState>))]
public enum TaskState { Active, Completed, Cancelled }

[JsonConverter(typeof(JsonStringEnumConverter<RecordingState>))]
public enum RecordingState { Recording, Paused, Stopped }

[JsonConverter(typeof(JsonStringEnumConverter<KnowledgeStatus>))]
public enum KnowledgeStatus { Draft, Review, Approved, Deprecated, Rejected }

[JsonConverter(typeof(JsonStringEnumConverter<ProposalState>))]
public enum ProposalState { Pending, Accepted, Rejected }

[JsonConverter(typeof(JsonStringEnumConverter<PairingState>))]
public enum PairingState { Pending, Approved, Rejected, Expired, Collected }
