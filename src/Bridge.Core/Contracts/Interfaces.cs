using Bridge.Core.Models;

namespace Bridge.Core.Contracts;

/// <summary>Time source. MonotonicNow is used for lease expiry so wall-clock changes cannot extend leases.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
    TimeSpan MonotonicNow { get; }
}

/// <summary>Abstract browser surface. Implementations must marshal to their UI thread and never expose engine objects.</summary>
public interface IBrowserController
{
    string? ActiveProfileId { get; }
    IReadOnlyList<TabInfo> GetTabs();
    TabInfo? GetTab(string tabId);
    Task<TabInfo> CreateTabAsync(string? url, CancellationToken ct);
    Task<TabSnapshot> GetSnapshotAsync(string tabId, int maxTextLength, CancellationToken ct);
    Task<string> GetSanitisedHtmlAsync(string tabId, CancellationToken ct);
    Task<byte[]> CaptureScreenshotAsync(string tabId, ScreenshotClip? clip, CancellationToken ct);
    IReadOnlyList<NetworkEntry> GetNetwork(string tabId, string? filter, int max);
    IReadOnlyList<ConsoleEntry> GetConsole(string tabId, int max);
    /// <summary>Read-only resolution of a target to the element it would hit.</summary>
    Task<ElementInfo> ResolveTargetAsync(string tabId, ElementTarget target, long expectedGeneration, CancellationToken ct);
    /// <summary>Executes an action that has already passed governance. Must verify the generation before dispatch.</summary>
    Task<ActionExecutionResult> ExecuteAsync(string tabId, BrowserActionRequest action, ElementInfo? resolved, long expectedGeneration, CancellationToken ct);
    /// <summary>Emergency: stop navigation in every tab and cancel what can be cancelled.</summary>
    Task StopAllAsync();
    /// <summary>Tables and grids on the page (read-only), with at most maxRows data rows each.</summary>
    Task<IReadOnlyList<PageTable>> GetTablesAsync(string tabId, int maxRows, CancellationToken ct);
    /// <summary>A cropped picture of the target (and drop target) for the approval card, or null if it can't be taken. Never changes the page.</summary>
    Task<TargetPreview?> CaptureTargetPreviewAsync(string tabId, ElementInfo target, ElementInfo? destination, CancellationToken ct);
    /// <summary>Answers the tab's open dialog, if it is still the one with this id. Has already passed governance.</summary>
    Task<ActionExecutionResult> AnswerDialogAsync(string tabId, string dialogId, bool accept, string? text, CancellationToken ct);
}

public sealed record ScreenshotClip(double X, double Y, double Width, double Height);

/// <summary>Picture for an approval card: PNG bytes plus the boxes to outline, in image pixels.</summary>
public sealed record TargetPreview(byte[] Png, int Width, int Height, IReadOnlyList<PreviewBox> Boxes);

public sealed record PreviewBox(double X, double Y, double Width, double Height, string Label);

public sealed record PolicyContext
{
    public required AgentIdentity Agent { get; init; }
    public AgentTask? Task { get; init; }
    public required BrowserActionRequest Action { get; init; }
    public required ActionType Type { get; init; }
    public BrowserProfile? Profile { get; init; }
    public bool ProfileConfirmed { get; init; }
    public TabInfo? Tab { get; init; }
    public ElementInfo? Element { get; init; }
    /// <summary>Drag: the resolved drop target.</summary>
    public ElementInfo? Destination { get; init; }
    /// <summary>Dialog: the dialog being answered.</summary>
    public PageDialog? Dialog { get; init; }
    /// <summary>Origin the action applies to (navigation target for navigate).</summary>
    public string? TargetOrigin { get; init; }
    public OperatingMode Mode { get; init; }
    public bool EmergencyStopped { get; init; }
}

public interface IPolicyEvaluator
{
    PolicyDecision Evaluate(PolicyContext context);
    /// <summary>Classify risk only (used by the simulator and approval dialog).</summary>
    (RiskLevel Risk, string Reason) ClassifyRisk(PolicyContext context);
}

public interface IApprovalService
{
    IReadOnlyList<ApprovalRequest> Pending { get; }
    ApprovalRequest? Get(string approvalId);
    ApprovalRequest? GetForAction(string actionId);
    ApprovalRequest Create(ApprovalRequest request);
    /// <summary>Operator-only. Not reachable from the agent API.</summary>
    bool Approve(string approvalId, string operatorIdentity, ApprovalDecisionOptions options);
    bool Deny(string approvalId, string operatorIdentity, string? reason);
    bool StartDiscussion(string approvalId, string operatorIdentity);
    bool ResumeAwaiting(string approvalId);
    bool Cancel(string approvalId, string reason);
    void CancelAll(string reason);
    void ExpireDue();
    event EventHandler<ApprovalRequest>? Changed;
}

public interface IKnowledgeRepository
{
    Task<IReadOnlyList<ProcedureWithVersion>> SearchAsync(KnowledgeQuery query, CancellationToken ct = default);
    Task<Procedure?> GetProcedureAsync(string id, CancellationToken ct = default);
    Task<ProcedureVersion?> GetVersionAsync(string id, int? version, bool approvedOnly, CancellationToken ct = default);
    Task<IReadOnlyList<ProcedureVersion>> GetVersionsAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<Procedure>> ListProceduresAsync(CancellationToken ct = default);
    Task<ProcedureVersion> AddVersionAsync(Procedure procedure, ProcedureContent content, string provenance, string createdBy, KnowledgeStatus status, bool untrusted, CancellationToken ct = default);
    Task<ProcedureVersion> TransitionAsync(string id, int version, KnowledgeStatus newStatus, string reviewer, CancellationToken ct = default);
    Task<ProcedureVersion> RollbackAsync(string id, int toVersion, string reviewer, CancellationToken ct = default);
    Task<KnowledgeProposal> AddProposalAsync(KnowledgeProposal proposal, CancellationToken ct = default);
    Task<KnowledgeProposal?> GetProposalAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<KnowledgeProposal>> ListProposalsAsync(ProposalState? state, CancellationToken ct = default);
    Task UpdateProposalAsync(KnowledgeProposal proposal, CancellationToken ct = default);
}

public interface IRecordingService
{
    Recording? Active { get; }
    Recording Start(string name, string application, string goal, BrowserProfile profile, IReadOnlyList<string>? sensitiveSelectors = null);
    void Pause(string reason = "operator");
    void Resume();
    void Stop(bool availableToAgents);
    /// <summary>Raw captured event from the page (untrusted); sanitised before persistence.</summary>
    RecordingEvent? Capture(RawCaptureEvent raw);
    RecordingEvent Annotate(string kind, string note);
    bool UndoLast();
    Task<IReadOnlyList<Recording>> ListAsync(bool agentVisibleOnly, CancellationToken ct = default);
    Task<Recording?> GetAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<RecordingEvent>> GetEventsAsync(string id, CancellationToken ct = default);
    /// <summary>Replay steps for a stopped recording shared with agents; null when there's no such recording.</summary>
    Task<ReplayPlan?> PlanReplayAsync(string id, IReadOnlyDictionary<string, string>? inputs, CancellationToken ct = default);
    event EventHandler? Changed;
}

/// <summary>Untrusted event as posted by the injected recorder script.</summary>
public sealed record RawCaptureEvent
{
    public string? Kind { get; init; }
    public string? Url { get; init; }
    public string? Title { get; init; }
    public ElementFingerprint? Element { get; init; }
    public string? Value { get; init; }
    public bool SensitiveHint { get; init; }
    public string? SensitiveReason { get; init; }
    public bool AuthContext { get; init; }
}

public interface IRecordingStore
{
    Task SaveRecordingAsync(Recording recording, CancellationToken ct = default);
    Task AppendEventAsync(RecordingEvent evt, CancellationToken ct = default);
    Task DeleteEventAsync(string eventId, CancellationToken ct = default);
    Task<IReadOnlyList<Recording>> ListRecordingsAsync(CancellationToken ct = default);
    Task<Recording?> GetRecordingAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<RecordingEvent>> GetEventsAsync(string recordingId, CancellationToken ct = default);
    Task<int> DeleteRecordingsOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
}

public interface IOperatorChannel
{
    OperatorQuestion Ask(AgentIdentity agent, string text, MessageKind kind, string? taskId, string? actionId, IReadOnlyList<string>? options, TimeSpan? timeout);
    OperatorQuestion? GetQuestion(string id);
    IReadOnlyList<OperatorQuestion> OpenQuestions { get; }
    bool Answer(string questionId, string answer, string operatorIdentity);
    bool CancelQuestion(string questionId, string reason);
    OperatorMessage PostFromAgent(AgentIdentity agent, string text, MessageKind kind, string? taskId, string? actionId, string? threadId);
    OperatorMessage PostFromOperator(string text, MessageKind kind, string? agentId, string? actionId, string? threadId);
    OperatorMessage PostSystem(string text, string? actionId = null, string? agentId = null);
    IReadOnlyList<OperatorMessage> Messages(string? agentId, DateTimeOffset? since, int max = 200);
    void ExpireDue();
    event EventHandler<OperatorMessage>? MessagePosted;
    event EventHandler<OperatorQuestion>? QuestionChanged;
}

public interface IAuditWriter
{
    /// <summary>Appends an event. Throws <see cref="AuditUnavailableException"/> when persistence fails.</summary>
    Task<AuditEvent> WriteAsync(AuditEvent evt, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEvent>> ReadAsync(long afterSequence, int max, CancellationToken ct = default);
    Task<(bool Valid, long CheckedCount, string? Problem)> VerifyChainAsync(CancellationToken ct = default);
}

public sealed class AuditUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IEventBus
{
    BridgeEvent Publish(string type, object? data, string? agentId = null);
    /// <summary>Events after the given sequence still in the replay buffer; returns false if the gap is too old.</summary>
    bool TryReplay(long afterSequence, string agentId, out IReadOnlyList<BridgeEvent> events);
    IAsyncEnumerable<BridgeEvent> SubscribeAsync(string agentId, CancellationToken ct);
    /// <summary>Registers a subscriber synchronously (so no event is missed between replay and live streaming).</summary>
    (System.Threading.Channels.ChannelReader<BridgeEvent> Reader, IDisposable Registration) Subscribe(string agentId);
    int SubscriberCount(string agentId);
    event EventHandler<BridgeEvent>? Published;
}
