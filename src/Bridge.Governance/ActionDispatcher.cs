using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Microsoft.Extensions.Logging;

namespace Bridge.Governance;

public sealed class GovernanceSettings
{
    public TimeSpan ApprovalTimeout { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>How long a submit request waits for completion before returning 202 with the action id.</summary>
    public TimeSpan SubmitWaitWindow { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan DefaultActionTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public bool TypedConfirmationForCritical { get; set; } = true;
    /// <summary>Folders an agent may upload files from.</summary>
    public IReadOnlyList<string> UploadRoots { get; set; } = UploadFiles.DefaultRoots();
}

/// <summary>
/// The single dispatcher and enforcement path for every agent operation (reads and actions).
/// Order: validate → idempotency → stale check → read-only target resolution → policy → audit (fail closed)
/// → allow / approval / deny → re-evaluate and re-bind immediately before dispatch → execute (serialised per tab).
/// </summary>
public sealed class ActionDispatcher : IDisposable
{
    private readonly IBrowserController _browser;
    private readonly IPolicyEvaluator _policy;
    private readonly RuleSet _rules;
    private readonly LeaseService _leases;
    private readonly ApprovalService _approvals;
    private readonly GovernanceState _gov;
    private readonly TaskService _tasks;
    private readonly AgentRegistry _agents;
    private readonly IAuditWriter _audit;
    private readonly IEventBus _bus;
    private readonly IActionStore _store;
    private readonly IClock _clock;
    private readonly ILogger _log;

    private readonly object _dispatchGate = new();
    private readonly ConcurrentDictionary<string, ActionRecord> _actions = new();
    private readonly ConcurrentDictionary<string, Task<ActionRecord>> _idempotency = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _tabLocks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inflight = new();
    private readonly ConcurrentDictionary<string, Task> _executions = new();
    private CancellationTokenSource _stopCts = new();

    public GovernanceSettings Settings { get; }

    public event EventHandler<ActionRecord>? ActionChanged;

    public ActionDispatcher(IBrowserController browser, IPolicyEvaluator policy, RuleSet rules, LeaseService leases, ApprovalService approvals,
        GovernanceState gov, TaskService tasks, AgentRegistry agents, IAuditWriter audit, IEventBus bus, IActionStore store, IClock clock,
        GovernanceSettings settings, ILogger<ActionDispatcher> log)
    {
        _browser = browser; _policy = policy; _rules = rules; _leases = leases; _approvals = approvals; _gov = gov; _tasks = tasks;
        _agents = agents; _audit = audit; _bus = bus; _store = store; _clock = clock; Settings = settings; _log = log;
        _approvals.Approved += OnApproved;
        _approvals.Closed += OnApprovalClosed;
        _tasks.TaskEnded += (_, t) =>
        {
            _leases.Revoke(l => l.TaskId == t.Id, "task ended", "system");
            _rules.RemoveForTask(t.Id);
            foreach (var a in _approvals.Pending.Where(a => a.Binding.TaskId == t.Id)) _approvals.Cancel(a.Id, "task ended");
        };
    }

    public IReadOnlyList<ActionRecord> Recent(int max) => _actions.Values.OrderByDescending(a => a.CreatedUtc).Take(max).ToList();

    public ActionRecord? Get(string actionId) => _actions.GetValueOrDefault(actionId);

    public ActionRecord? GetForAgent(AgentIdentity agent, string actionId) =>
        _actions.TryGetValue(actionId, out var a) && a.AgentId == agent.Id ? a : null;

    // ------------------------------------------------------------------ submission

    public async Task<ActionRecord> SubmitAsync(AgentIdentity agent, BrowserActionRequest request, string correlationId, CancellationToken ct)
    {
        ActionValidator.Validate(request);
        var hash = ActionHasher.Hash(request);
        if (request.IdempotencyKey is { } key)
        {
            var idemKey = agent.Id + "\u001f" + key;
            if (_store.FindIdempotent(agent.Id, key) is { } prior && !_idempotency.ContainsKey(idemKey))
                throw new BridgeException(ErrorCodes.IdempotencyConflict,
                    "Idempotency key was used by an earlier session; its outcome must be checked manually, it will not be retried.", 409,
                    details: new { actionId = prior.Id, state = prior.State });
            var tcs = new TaskCompletionSource<ActionRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
            var existing = _idempotency.GetOrAdd(idemKey, tcs.Task);
            if (existing != tcs.Task)
            {
                var rec = await existing.ConfigureAwait(false);
                if (rec.ActionHash != hash)
                    throw new BridgeException(ErrorCodes.IdempotencyConflict, "Idempotency key reused with a different action payload.", 409, details: new { actionId = rec.Id });
                return rec; // same command: never executed twice
            }
            try
            {
                var rec = await SubmitCoreAsync(agent, request, hash, correlationId, ct).ConfigureAwait(false);
                tcs.SetResult(rec);
                return rec;
            }
            catch (Exception ex)
            {
                _idempotency.TryRemove(idemKey, out _); // nothing was created; key may be reused
                tcs.SetException(ex);
                throw;
            }
        }
        return await SubmitCoreAsync(agent, request, hash, correlationId, ct).ConfigureAwait(false);
    }

    private async Task<ActionRecord> SubmitCoreAsync(AgentIdentity agent, BrowserActionRequest request, string hash, string correlationId, CancellationToken ct)
    {
        var type = request.Type!.Value;
        var tab = ResolveTab(request.TabId);
        if (request.ExpectedDocumentGeneration is { } expected && expected != tab.DocumentGeneration)
            throw new BridgeException(ErrorCodes.StaleState,
                $"Document generation is {tab.DocumentGeneration}, expected {expected}. Take a fresh snapshot.", 409, retryable: false,
                details: new { currentGeneration = tab.DocumentGeneration, tab.Url });
        var task = request.TaskId is null ? null : _tasks.Get(request.TaskId);
        if (request.TaskId is not null && task is null) throw new BridgeException(ErrorCodes.NotFound, "Task not found.", 404);

        // While a page dialog is open the page is paused: only answering it (or closing the tab) can run.
        PageDialog? dialog = null;
        if (type == ActionType.Dialog)
            dialog = tab.Dialog ?? throw new BridgeException(ErrorCodes.NotFound, "No dialog is open on this tab.", 404);
        else if (tab.Dialog is { } open && type != ActionType.Close)
            throw DialogOpenError(open);

        // Read-only target resolution BEFORE policy so risk uses the real element, not the agent's description.
        ElementInfo? element = null;
        var needsElement = ActionTypeInfo.NeedsTarget(type) || (request.Target is not null && type is ActionType.Key or ActionType.Scroll or ActionType.Screenshot);
        if (needsElement && !_gov.EmergencyStopped && request.Target is { IsCoordinate: false })
            element = await _browser.ResolveTargetAsync(tab.TabId, request.Target, tab.DocumentGeneration, ct).ConfigureAwait(false);
        ElementInfo? destination = null;
        if (type == ActionType.Drag && !_gov.EmergencyStopped && request.Destination is { } dest)
            destination = await _browser.ResolveTargetAsync(tab.TabId, dest, tab.DocumentGeneration, ct).ConfigureAwait(false);
        var manifest = type == ActionType.Upload ? UploadFiles.Inspect(request.Files, Settings.UploadRoots) : null;

        var ctx = BuildContext(agent, request, type, task, tab, element, destination, dialog);
        var decision = _policy.Evaluate(ctx);
        var now = _clock.UtcNow;
        var record = new ActionRecord
        {
            Id = Ids.New("act"), AgentId = agent.Id, AgentName = agent.Name, Request = request with { TabId = tab.TabId }, ActionHash = hash,
            CorrelationId = correlationId, ProfileId = ctx.Profile?.Id, Origin = ctx.TargetOrigin, DocumentGeneration = tab.DocumentGeneration,
            ResolvedTarget = element, ResolvedDestination = destination, UploadManifest = manifest, Dialog = dialog, Risk = decision.Risk, PolicyReason = decision.Reason, PolicyTrail = decision.Trail, State = ActionState.Proposed,
            CreatedUtc = now, UpdatedUtc = now,
        };
        _actions[record.Id] = record;

        // Audit before anything happens. Fail closed for anything that is not pure observation.
        try
        {
            await _audit.WriteAsync(new AuditEvent
            {
                Id = Ids.New("aud"), CorrelationId = correlationId, Category = "action", EventType = "action.proposed", AgentId = agent.Id,
                AgentName = agent.Name, ProfileId = record.ProfileId, ActionId = record.Id, ActionType = type.ToString(), Target = DescribeTarget(record),
                PolicyResult = $"{decision.Effect}:{decision.Risk}", Details = $"{decision.Reason}; intent={Redactor.Truncate(request.Intent, 200)}",
                Before = $"url={Redactor.RedactUrl(tab.Url)}; generation={tab.DocumentGeneration}",
            }, ct).ConfigureAwait(false);
        }
        catch (AuditUnavailableException ex) when (!ActionTypeInfo.IsObservation(type))
        {
            _log.LogError(ex, "Audit unavailable; refusing action {ActionId}", record.Id);
            return Finish(record, ActionState.Failed, ErrorCodes.AuditUnavailable, "Audit persistence failed; mutations are refused (fail closed).");
        }
        catch (AuditUnavailableException ex)
        {
            _log.LogWarning(ex, "Audit unavailable for observation {ActionId}", record.Id);
        }

        switch (decision.Effect)
        {
            case PolicyEffect.Deny:
                record.DenialReason = decision.Reason;
                return Finish(record, ActionState.Denied, decision.ErrorCode ?? ErrorCodes.PolicyDenied, decision.Reason);
            case PolicyEffect.RequireApproval:
                RequestApproval(record, ctx, decision);
                return record;
            default:
                var exec = StartExecution(record, approval: null);
                var window = request.TimeoutMs is { } t && t > 0 ? TimeSpan.FromMilliseconds(Math.Min(t + 2000, 120_000)) : Settings.SubmitWaitWindow;
                await Task.WhenAny(exec, Task.Delay(window, ct)).ConfigureAwait(false);
                return record;
        }
    }

    private TabInfo ResolveTab(string? tabId)
    {
        var tab = tabId is null ? _browser.GetTabs().FirstOrDefault(t => t.IsActive) ?? _browser.GetTabs().FirstOrDefault() : _browser.GetTab(tabId);
        return tab ?? throw new BridgeException(ErrorCodes.NotFound, tabId is null ? "No open tab." : $"Tab {tabId} not found.", 404);
    }

    public static BridgeException DialogOpenError(PageDialog d) => DialogErrors.Open(d);

    private PolicyContext BuildContext(AgentIdentity agent, BrowserActionRequest request, ActionType type, AgentTask? task, TabInfo? tab, ElementInfo? element, ElementInfo? destination = null, PageDialog? dialog = null)
    {
        var targetOrigin = type == ActionType.Navigate
            ? (request.Url == "about:blank" ? "about:" : OriginUtil.GetOrigin(request.Url))
            : element?.FrameUrl is { Length: > 0 } frameUrl ? OriginUtil.GetOrigin(frameUrl) : tab?.Origin;
        return new PolicyContext
        {
            Agent = agent, Task = task, Action = request, Type = type, Profile = _gov.Profile, ProfileConfirmed = _gov.ProfileConfirmed, Tab = tab,
            Element = element, Destination = destination, Dialog = dialog, TargetOrigin = targetOrigin, Mode = _gov.Mode, EmergencyStopped = _gov.EmergencyStopped,
        };
    }

    // ------------------------------------------------------------------ reads (same enforcement path)

    /// <summary>Policy check for read endpoints (snapshot, html, screenshot, console, network). Returns the tab on success.</summary>
    public async Task<TabInfo> AuthorizeReadAsync(AgentIdentity agent, string tabId, string what, string correlationId, CancellationToken ct)
    {
        var tab = ResolveTab(tabId);
        var req = new BrowserActionRequest { Type = what == "screenshot" ? ActionType.Screenshot : ActionType.Inspect, TabId = tab.TabId };
        var ctx = BuildContext(agent, req, req.Type!.Value, null, tab, null);
        var decision = _policy.Evaluate(ctx);
        try
        {
            await _audit.WriteAsync(new AuditEvent
            {
                Id = Ids.New("aud"), CorrelationId = correlationId, Category = "read", EventType = $"read.{what}", AgentId = agent.Id, AgentName = agent.Name,
                ProfileId = ctx.Profile?.Id, ActionType = what, Target = Redactor.RedactUrl(tab.Url), PolicyResult = $"{decision.Effect}:{decision.Risk}",
            }, ct).ConfigureAwait(false);
        }
        catch (AuditUnavailableException ex) { _log.LogWarning(ex, "Audit unavailable for read"); }
        if (!decision.IsAllow)
            throw new BridgeException(decision.ErrorCode ?? ErrorCodes.PolicyDenied, decision.Reason, 403);
        return tab;
    }

    // ------------------------------------------------------------------ approvals

    private void RequestApproval(ActionRecord record, PolicyContext ctx, PolicyDecision decision)
    {
        var profile = ctx.Profile!;
        var critical = decision.Risk >= RiskLevel.Critical;
        var destructive = decision.Reason.Contains("destructive", StringComparison.OrdinalIgnoreCase);
        var expires = _clock.UtcNow + Settings.ApprovalTimeout;
        var approval = new ApprovalRequest
        {
            Id = Ids.New("apr"), ActionId = record.Id,
            Binding = new ApprovalBinding
            {
                ActionHash = ActionHasher.Hash(record.Request), ProfileId = profile.Id, Origin = ctx.TargetOrigin ?? "", DocumentGeneration = record.DocumentGeneration,
                AgentId = record.AgentId, TaskId = record.Request.TaskId, TabId = record.Request.TabId!, ExpiresUtc = expires,
            },
            AgentName = record.AgentName, TaskGoal = ctx.Task?.Goal, ProfileName = profile.DisplayName, Customer = profile.Customer, Environment = profile.Environment,
            TargetDescription = DescribeTarget(record),
            ActionSummary = Summarise(record),
            ActionType = record.Request.Type, SensitiveTarget = record.ResolvedTarget?.Sensitive == true,
            CurrentValue = record.ResolvedTarget?.Sensitive == true ? Redactor.Mask : Redactor.RedactText(record.ResolvedTarget?.CurrentValue),
            ProposedValue = record.Dialog is not null ? (record.Request.Accept == true ? (record.Request.Value is { } answer ? $"Answer: {Redactor.Truncate(Redactor.RedactText(answer), 200)}" : "OK") : "Cancel")
                : record.UploadManifest is { } up ? UploadFiles.Describe(up)
                : record.ResolvedDestination is { } dropOn ? $"Drop on {dropOn.Role ?? dropOn.Tag} \"{Redactor.Truncate(dropOn.Name, 80)}\""
                : record.ResolvedTarget?.Sensitive == true && record.Request.Value is not null ? Redactor.Mask : Redactor.RedactText(record.Request.Value ?? (record.Request.Values is null ? null : string.Join(", ", record.Request.Values))),
            Rationale = Redactor.RedactText(record.Request.Intent), Risk = decision.Risk, RiskReason = decision.Reason,
            Impact = ImpactFor(record, decision),
            Reversibility = "Unknown. The bridge has no rollback information for this action and cannot undo it.",
            Uncertainty = "Risk classification is heuristic. Page content and the agent's stated intent are untrusted. The page may have changed since the snapshot; the bridge re-checks the document generation before dispatch.",
            RequireTypedConfirmation = critical && destructive && Settings.TypedConfirmationForCritical,
            TypedConfirmationText = critical && destructive ? "DELETE" : null,
            CreatedUtc = _clock.UtcNow,
        };
        record.ApprovalId = approval.Id;
        record.ApprovalExpiresUtc = expires;
        Update(record, ActionState.AwaitingApproval);
        _approvals.Create(approval);
        if (record.ResolvedTarget is not null) _ = AttachPreviewAsync(approval, record);
    }

    /// <summary>Adds a picture of the target to the card, for the operator only. Best effort: the card works without it.</summary>
    private async Task AttachPreviewAsync(ApprovalRequest approval, ActionRecord record)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var preview = await _browser.CaptureTargetPreviewAsync(record.Request.TabId!, record.ResolvedTarget!, record.ResolvedDestination, cts.Token).ConfigureAwait(false);
            if (preview is null || approval.State is not (ActionState.AwaitingApproval or ActionState.Discussing)) return;
            approval.Preview = preview;
            _approvals.NotifyChanged(approval);
        }
        catch (Exception ex) { _log.LogDebug(ex, "No target preview for approval {ApprovalId}", approval.Id); }
    }

    private static string ImpactFor(ActionRecord r, PolicyDecision d) => r.Request.Type switch
    {
        ActionType.Fill or ActionType.Select or ActionType.Choose => "Changes a form value. The page may autosave or validate immediately.",
        ActionType.Navigate => $"Loads {Redactor.RedactUrl(r.Request.Url)}. Navigation can trigger server-side actions.",
        ActionType.Click => $"Activates {r.ResolvedTarget?.Role ?? r.ResolvedTarget?.Tag} '{Redactor.Truncate(r.ResolvedTarget?.Name, 80)}'. {d.Reason}.",
        ActionType.Key => $"Sends key {r.Request.Key} to the page.",
        ActionType.Upload => $"Sends {r.UploadManifest?.Count} local file(s) to the site: {UploadFiles.Describe(r.UploadManifest ?? [])}. Once uploaded, the site has a copy.",
        ActionType.Drag => $"Drags {r.ResolvedTarget?.Role ?? r.ResolvedTarget?.Tag} '{Redactor.Truncate(r.ResolvedTarget?.Name, 60)}' onto '{Redactor.Truncate(r.ResolvedDestination?.Name, 60)}'. {d.Reason}.",
        ActionType.DoubleClick => $"Double-clicks {r.ResolvedTarget?.Role ?? r.ResolvedTarget?.Tag} '{Redactor.Truncate(r.ResolvedTarget?.Name, 80)}'. {d.Reason}.",
        ActionType.Dialog when r.Request.Accept == true && r.Dialog?.Kind == DialogKinds.BeforeUnload => "Leaves the page. Anything unsaved on it is lost.",
        ActionType.Dialog when r.Request.Accept == true => "The page goes ahead with what it asked about. The message comes from the page (untrusted), and the bridge can't see what the page does next.",
        ActionType.Dialog => "The page is told Cancel / Stay, and carries on without doing what it asked about.",
        _ => d.Reason,
    };

    private void OnApproved(object? sender, (ApprovalRequest Approval, ApprovalDecisionOptions Options) e)
    {
        if (!_actions.TryGetValue(e.Approval.ActionId, out var record)) return;
        Update(record, ActionState.Approved);
        PolicyRule? pageGrant = null;
        // Uploads, drags and dialog answers are never widened: a later upload (other files), drag (other drop target) or dialog asks again.
        if (record.Request.Type is ActionType.Upload or ActionType.Drag or ActionType.Dialog) { }
        else if (e.Options.Scope is ApprovalGrantScope.Batch or ApprovalGrantScope.Task)
            AddBoundedGrant(record, e.Approval, e.Options);
        else if (e.Options.Scope == ApprovalGrantScope.Page)
            pageGrant = AddPageGrant(record, e.Approval, e.Options);
        _ = StartExecution(record, e.Approval);
        if (pageGrant is not null) ApproveQueuedUnderGrant(pageGrant, e.Approval);
    }

    public static bool CanGrantPage(ActionType type, RiskLevel risk, bool sensitive) =>
        type is ActionType.Fill or ActionType.Select or ActionType.Choose && risk < RiskLevel.Unknown && !sensitive;

    /// <summary>
    /// "All form fields on this page": fill/select on any non-sensitive field, same agent, task, profile, origin, tab and
    /// document generation, no higher risk than the approved action, for a bounded time. Navigating or an SPA route change
    /// bumps the generation and ends it. Clicks, keys and credential fields are never covered.
    /// </summary>
    private PolicyRule? AddPageGrant(ActionRecord record, ApprovalRequest approval, ApprovalDecisionOptions o)
    {
        var type = record.Request.Type!.Value;
        if (!CanGrantPage(type, record.Risk, record.ResolvedTarget?.Sensitive == true)) return null;
        var rule = new PolicyRule
        {
            Id = Ids.New("rule"), Name = $"Form fields on this page (approval {approval.Id})", Effect = PolicyEffect.Allow, Scope = RuleScope.Batch,
            ActionTypes = [ActionType.Fill, ActionType.Select, ActionType.Choose], OriginPattern = approval.Binding.Origin is { Length: > 0 } origin ? origin : null,
            ProfileIds = [approval.Binding.ProfileId], AgentId = record.AgentId, TaskId = record.Request.TaskId,
            TabId = approval.Binding.TabId, DocumentGeneration = approval.Binding.DocumentGeneration, ExcludeSensitive = true,
            MaxRisk = record.Risk, ExpiresUtc = _clock.UtcNow + o.BatchDuration, CreatedUtc = _clock.UtcNow, CreatedBy = approval.DecidedBy ?? "operator",
        };
        _rules.AddEphemeral(rule);
        _ = _audit.WriteAsync("policy", "grant.created", agentId: record.AgentId, operatorIdentity: approval.DecidedBy, approvalRef: approval.Id,
            details: $"rule={rule.Id}; scope=Page; types=Fill,Select,Choose; origin={rule.OriginPattern}; tab={rule.TabId}; generation={rule.DocumentGeneration}; maxRisk={rule.MaxRisk}; expires={rule.ExpiresUtc:u}");
        return rule;
    }

    /// <summary>Approves requests already waiting that the new page grant covers (an agent that queued several fields).</summary>
    private void ApproveQueuedUnderGrant(PolicyRule rule, ApprovalRequest source)
    {
        foreach (var a in _approvals.Pending)
        {
            if (a.Id == source.Id || a.State != ActionState.AwaitingApproval || a.RequireTypedConfirmation) continue;
            if (!_actions.TryGetValue(a.ActionId, out var rec) || rec.IsTerminal) continue;
            var agent = _agents.Agents.FirstOrDefault(x => x.Id == rec.AgentId);
            var tab = _browser.GetTab(a.Binding.TabId);
            if (agent is null || tab is null || tab.DocumentGeneration != a.Binding.DocumentGeneration) continue;
            var task = rec.Request.TaskId is null ? null : _tasks.Get(rec.Request.TaskId);
            var ctx = BuildContext(agent, rec.Request, rec.Request.Type!.Value, task, tab, rec.ResolvedTarget, rec.ResolvedDestination, rec.Dialog);
            if (!RuleSet.Matches(rule, ctx) || rec.Risk > rule.MaxRisk) continue;
            _approvals.Approve(a.Id, source.DecidedBy ?? "operator", new ApprovalDecisionOptions());
            _ = _audit.WriteAsync("approval", "approval.covered", agentId: rec.AgentId, operatorIdentity: source.DecidedBy, actionId: rec.Id, approvalRef: a.Id,
                details: $"approved under page grant {rule.Id} from approval {source.Id}");
        }
    }

    /// <summary>Batch / task grants match the exact action type, origin and resolved control name; no implicit widening.</summary>
    private void AddBoundedGrant(ActionRecord record, ApprovalRequest approval, ApprovalDecisionOptions o)
    {
        var name = record.ResolvedTarget?.Name;
        var rule = new PolicyRule
        {
            Id = Ids.New("rule"), Name = $"{o.Scope} grant from approval {approval.Id}", Effect = PolicyEffect.Allow,
            Scope = o.Scope == ApprovalGrantScope.Batch ? RuleScope.Batch : RuleScope.Task,
            ActionTypes = [record.Request.Type!.Value], OriginPattern = approval.Binding.Origin is { Length: > 0 } origin ? origin : null,
            TargetNamePattern = name is null ? null : "^" + Regex.Escape(name) + "$", ProfileIds = [approval.Binding.ProfileId], AgentId = record.AgentId,
            TaskId = record.Request.TaskId, MaxRisk = record.Risk >= RiskLevel.Unknown ? RiskLevel.Medium : record.Risk,
            RemainingUses = o.Scope == ApprovalGrantScope.Batch ? Math.Max(1, o.BatchCount) : null,
            ExpiresUtc = o.Scope == ApprovalGrantScope.Batch ? _clock.UtcNow + o.BatchDuration : null,
            CreatedUtc = _clock.UtcNow, CreatedBy = approval.DecidedBy ?? "operator",
        };
        if (record.Risk >= RiskLevel.Unknown) return; // unknown-risk actions are never widened
        _rules.AddEphemeral(rule);
        _ = _audit.WriteAsync("policy", "grant.created", agentId: record.AgentId, operatorIdentity: approval.DecidedBy, approvalRef: approval.Id,
            details: $"rule={rule.Id}; scope={rule.Scope}; type={record.Request.Type}; origin={rule.OriginPattern}; name={name}; uses={rule.RemainingUses}; expires={rule.ExpiresUtc:u}");
    }

    private void OnApprovalClosed(object? sender, ApprovalRequest a)
    {
        if (!_actions.TryGetValue(a.ActionId, out var record) || record.IsTerminal) return;
        switch (a.State)
        {
            case ActionState.Denied:
                record.DenialReason = a.DenialReason;
                Finish(record, ActionState.Denied, ErrorCodes.ApprovalDenied, "The operator declined: " + (a.DenialReason ?? "no reason given"));
                break;
            case ActionState.Expired:
                Finish(record, ActionState.Expired, ErrorCodes.ApprovalExpired, "No operator response before the approval expired; nothing was executed.");
                break;
            default:
                Finish(record, ActionState.Cancelled, ErrorCodes.Cancelled, "Approval cancelled: " + a.DenialReason);
                break;
        }
    }

    /// <summary>Operator moved an approval into discussion.</summary>
    public void MarkDiscussing(string actionId)
    {
        if (_actions.TryGetValue(actionId, out var r) && r.State == ActionState.AwaitingApproval) Update(r, ActionState.Discussing);
    }

    public void MarkAwaiting(string actionId)
    {
        if (_actions.TryGetValue(actionId, out var r) && r.State == ActionState.Discussing) Update(r, ActionState.AwaitingApproval);
    }

    // ------------------------------------------------------------------ execution

    private Task StartExecution(ActionRecord record, ApprovalRequest? approval)
    {
        var t = Task.Run(() => ExecuteGuardedAsync(record, approval));
        _executions[record.Id] = t;
        _ = t.ContinueWith(_ => _executions.TryRemove(record.Id, out var __), TaskScheduler.Default);
        return t;
    }

    private async Task ExecuteGuardedAsync(ActionRecord record, ApprovalRequest? approval)
    {
        try { await ExecuteAsync(record, approval).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Unexpected dispatcher failure for {ActionId}", record.Id);
            if (!record.IsTerminal)
                Finish(record, record.State == ActionState.Executing && !ActionTypeInfo.IsObservation(record.Request.Type!.Value) ? ActionState.OutcomeUnknown : ActionState.Failed,
                    ErrorCodes.Internal, "Internal error: " + ex.Message);
        }
    }

    private async Task ExecuteAsync(ActionRecord record, ApprovalRequest? approval)
    {
        var type = record.Request.Type!.Value;
        var tabId = record.Request.TabId!;
        var stopToken = _stopCts.Token;
        var gate = _tabLocks.GetOrAdd(tabId, _ => new SemaphoreSlim(1, 1));
        try { await gate.WaitAsync(stopToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            Finish(record, ActionState.Cancelled, ErrorCodes.EmergencyStop, "Cancelled by emergency stop before dispatch.");
            return;
        }
        try
        {
            if (record.IsTerminal) return; // cancelled while queued

            // Re-evaluate immediately before dispatch against fresh state.
            var tab = _browser.GetTab(tabId);
            if (tab is null) { Finish(record, ActionState.Failed, ErrorCodes.NotFound, "Tab closed before dispatch."); return; }
            var agent = _agents.Agents.FirstOrDefault(a => a.Id == record.AgentId);
            if (agent is null) { Finish(record, ActionState.Failed, ErrorCodes.AgentRevoked, "Agent no longer exists."); return; }
            var task = record.Request.TaskId is null ? null : _tasks.Get(record.Request.TaskId);
            var targeted = record.ResolvedTarget is not null || record.Request.ExpectedDocumentGeneration is not null || approval is not null;
            if (targeted && tab.DocumentGeneration != record.DocumentGeneration)
            {
                Finish(record, ActionState.Failed, approval is null ? ErrorCodes.StaleState : ErrorCodes.ApprovalInvalidated,
                    $"The page changed (generation {record.DocumentGeneration} → {tab.DocumentGeneration}) before dispatch. Nothing was executed; take a fresh snapshot.");
                return;
            }
            // A dialog answer applies only to the dialog it was proposed for; anything else waits while a dialog is open.
            if (record.Dialog is { } proposedDialog && tab.Dialog?.Id != proposedDialog.Id)
            {
                Finish(record, ActionState.Failed, approval is null ? ErrorCodes.StaleState : ErrorCodes.ApprovalInvalidated,
                    "That dialog was already answered or closed before this ran. Nothing was done; take a fresh snapshot.");
                return;
            }
            if (record.Dialog is null && tab.Dialog is { } blocking && type != ActionType.Close)
            {
                Finish(record, ActionState.Failed, ErrorCodes.DialogOpen, DialogOpenError(blocking).Message + " Nothing was executed.");
                return;
            }
            var ctx = BuildContext(agent, record.Request, type, task, tab, record.ResolvedTarget, record.ResolvedDestination, record.Dialog);
            var decision = _policy.Evaluate(ctx);
            if (approval is not null)
            {
                var problem = CheckBinding(approval, record, ctx);
                if (problem is not null) { Finish(record, ActionState.Failed, ErrorCodes.ApprovalInvalidated, problem); return; }
                if (decision.Effect == PolicyEffect.Deny)
                {
                    record.DenialReason = decision.Reason;
                    Finish(record, ActionState.Denied, decision.ErrorCode ?? ErrorCodes.PolicyDenied, "Approved, but denied on re-evaluation before dispatch: " + decision.Reason);
                    return;
                }
            }
            else
            {
                if (decision.Effect == PolicyEffect.Deny)
                {
                    record.DenialReason = decision.Reason;
                    Finish(record, ActionState.Denied, decision.ErrorCode ?? ErrorCodes.PolicyDenied, decision.Reason);
                    return;
                }
                if (decision.Effect == PolicyEffect.RequireApproval || (decision.MatchedRuleId is { } ruleId && !_rules.TryConsume(ruleId)))
                {
                    RequestApproval(record, ctx, decision with { Effect = PolicyEffect.RequireApproval });
                    return;
                }
            }

            try
            {
                await _audit.WriteAsync(new AuditEvent
                {
                    Id = Ids.New("aud"), CorrelationId = record.CorrelationId, Category = "action", EventType = "action.dispatching", AgentId = record.AgentId,
                    AgentName = record.AgentName, ProfileId = record.ProfileId, ActionId = record.Id, ActionType = type.ToString(), Target = DescribeTarget(record),
                    PolicyResult = approval is not null ? "Approved" : $"{decision.Effect}:{decision.Risk}", ApprovalRef = approval?.Id,
                    Details = decision.LeaseId is not null ? $"unrestricted lease {decision.LeaseId}" : decision.Reason,
                }).ConfigureAwait(false);
            }
            catch (AuditUnavailableException) when (!ActionTypeInfo.IsObservation(type))
            {
                Finish(record, ActionState.Failed, ErrorCodes.AuditUnavailable, "Audit persistence failed; mutation refused (fail closed).");
                return;
            }
            catch (AuditUnavailableException) { }

            // An upload sends exactly the files that were proposed (and approved): refuse if any changed since.
            if (record.UploadManifest is { } files && UploadFiles.Verify(files) is { } changed)
            {
                Finish(record, ActionState.Failed, ErrorCodes.ApprovalInvalidated, changed);
                return;
            }

            // Dispatch gate: emergency stop and dispatch are mutually exclusive at this point.
            CancellationTokenSource cts;
            lock (_dispatchGate)
            {
                if (_gov.EmergencyStopped || stopToken.IsCancellationRequested)
                {
                    Finish(record, ActionState.Cancelled, ErrorCodes.EmergencyStop, "Cancelled by emergency stop before dispatch.");
                    return;
                }
                if (record.IsTerminal) return;
                cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                cts.CancelAfter(record.Request.TimeoutMs is { } ms && ms > 0 ? TimeSpan.FromMilliseconds(ms) : Settings.DefaultActionTimeout);
                _inflight[record.Id] = cts;
                Update(record, ActionState.Executing);
            }

            ActionExecutionResult result;
            try
            {
                result = record.Dialog is { } answering
                    ? await _browser.AnswerDialogAsync(tabId, answering.Id, record.Request.Accept == true, record.Request.Value, cts.Token).ConfigureAwait(false)
                    : await _browser.ExecuteAsync(tabId, record.Request, record.ResolvedTarget, record.DocumentGeneration, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = ActionExecutionResult.Fail(stopToken.IsCancellationRequested ? ErrorCodes.EmergencyStop : ErrorCodes.Timeout,
                    stopToken.IsCancellationRequested ? "Interrupted by emergency stop." : "Timed out.", uncertain: !ActionTypeInfo.IsObservation(type));
            }
            catch (BridgeException bex)
            {
                result = ActionExecutionResult.Fail(bex.Code, bex.Message, uncertain: false);
            }
            catch (Exception ex)
            {
                result = ActionExecutionResult.Fail(ErrorCodes.BrowserUnavailable, ex.Message, uncertain: !ActionTypeInfo.IsObservation(type));
            }
            finally
            {
                _inflight.TryRemove(record.Id, out _);
                cts.Dispose();
            }

            record.Result = result;
            if (record.State == ActionState.OutcomeUnknown) { Publish(record); return; } // emergency stop already marked it
            if (result.Success) Finish(record, ActionState.Succeeded, null, null);
            else if (result.OutcomeUncertain) Finish(record, ActionState.OutcomeUnknown, result.ErrorCode ?? ErrorCodes.OutcomeUnknown, (result.ErrorMessage ?? "") + " The action may or may not have taken effect; verify before retrying.");
            else Finish(record, ActionState.Failed, result.ErrorCode, result.ErrorMessage);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Approval binding check: exact action hash, profile, origin, generation, agent, task and expiry.</summary>
    private string? CheckBinding(ApprovalRequest a, ActionRecord r, PolicyContext ctx)
    {
        var b = a.Binding;
        if (ActionHasher.Hash(r.Request) != b.ActionHash) return "Approved payload hash does not match the action.";
        if (ctx.Profile?.Id != b.ProfileId) return "Active profile changed since approval.";
        if ((ctx.TargetOrigin ?? "") != b.Origin) return $"Origin changed since approval ({b.Origin} → {ctx.TargetOrigin}).";
        if (ctx.Tab?.DocumentGeneration != b.DocumentGeneration) return "Page changed since approval.";
        if (ctx.Agent.Id != b.AgentId) return "Agent mismatch.";
        if (r.Request.TaskId != b.TaskId) return "Task mismatch.";
        if (b.TaskId is not null && ctx.Task?.State != TaskState.Active) return "Task ended since approval.";
        if (a.DecidedUtc is { } decided && decided > b.ExpiresUtc) return "Approval was given after expiry.";
        return null;
    }

    // ------------------------------------------------------------------ cancellation & emergency stop

    public bool Cancel(AgentIdentity? agent, string actionId, string reason)
    {
        if (!_actions.TryGetValue(actionId, out var r) || (agent is not null && r.AgentId != agent.Id)) return false;
        if (r.State is ActionState.AwaitingApproval or ActionState.Discussing && r.ApprovalId is not null)
            return _approvals.Cancel(r.ApprovalId, reason);
        if (r.State == ActionState.Executing && _inflight.TryGetValue(actionId, out var cts))
        {
            cts.Cancel();
            return true;
        }
        if (r.State is ActionState.Proposed or ActionState.Approved)
        {
            Finish(r, ActionState.Cancelled, ErrorCodes.Cancelled, reason);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Emergency stop: atomically block dispatch, revoke leases, cancel approvals and queued work,
    /// stop navigation, and mark in-flight mutations as OutcomeUnknown. Never promises rollback.
    /// </summary>
    public async Task EmergencyStopAsync(string operatorIdentity)
    {
        CancellationTokenSource old;
        List<ActionRecord> executing;
        lock (_dispatchGate)
        {
            _gov.TrySetStopped();
            old = _stopCts;
            _stopCts = new CancellationTokenSource();
            executing = _actions.Values.Where(a => a.State == ActionState.Executing).ToList();
            foreach (var a in executing)
                if (!ActionTypeInfo.IsObservation(a.Request.Type!.Value))
                    Finish(a, ActionState.OutcomeUnknown, ErrorCodes.OutcomeUnknown, "Emergency stop while executing: the outcome is unknown until verified.");
        }
        old.Cancel(); // cancels queued (waiting) and in-flight operations
        old.Dispose();
        _leases.RevokeAll("emergency stop", operatorIdentity);
        _rules.ClearEphemeral(); // temporary grants from approvals don't survive a stop
        _approvals.CancelAll("emergency stop");
        foreach (var a in _actions.Values.Where(a => a.State is ActionState.Proposed or ActionState.Approved))
            Finish(a, ActionState.Cancelled, ErrorCodes.EmergencyStop, "Cancelled by emergency stop.");
        try { await _browser.StopAllAsync().ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning(ex, "StopAll failed during emergency stop"); }
        try
        {
            await _audit.WriteAsync("stop", "emergency.stop", operatorIdentity: operatorIdentity,
                details: $"in-flight marked outcome unknown: {string.Join(",", executing.Select(e => e.Id))}").ConfigureAwait(false);
        }
        catch (AuditUnavailableException ex) { _log.LogError(ex, "Audit unavailable during emergency stop"); }
        _bus.Publish(EventTypes.EmergencyStop, new { stoppedUtc = _clock.UtcNow, outcomeUnknown = executing.Select(e => e.Id).ToList() });
        _gov.RaiseChanged();
    }

    /// <summary>Operator-only resume. Always returns to Supervised.</summary>
    public void Resume(string operatorIdentity)
    {
        lock (_dispatchGate) _gov.ClearStopped();
        _ = _audit.WriteAsync("stop", "emergency.resume", operatorIdentity: operatorIdentity, after: "Supervised");
        _bus.Publish(EventTypes.EmergencyResume, new { mode = OperatingMode.Supervised });
    }

    /// <summary>Marks an OutcomeUnknown action as verified by the operator.</summary>
    public void OperatorVerifyOutcome(string actionId, bool succeeded, string operatorIdentity)
    {
        if (!_actions.TryGetValue(actionId, out var r) || r.State != ActionState.OutcomeUnknown) return;
        r.State = succeeded ? ActionState.Succeeded : ActionState.Failed;
        r.ErrorMessage = $"Outcome verified by operator: {(succeeded ? "took effect" : "did not take effect")}.";
        r.UpdatedUtc = _clock.UtcNow;
        _ = _audit.WriteAsync("action", "action.outcome.verified", operatorIdentity: operatorIdentity, actionId: actionId, result: r.State.ToString());
        Save(r);
        Publish(r);
    }

    /// <summary>
    /// The tab's document changed: approvals bound to an older generation can never pass the binding check, so they are
    /// cancelled now instead of leaving a void card in front of the operator. Returns the number cancelled.
    /// </summary>
    public int OnDocumentChanged(string tabId, long currentGeneration)
    {
        var stale = _approvals.Pending.Where(a => a.Binding.TabId == tabId && a.Binding.DocumentGeneration != currentGeneration).ToList();
        foreach (var a in stale) _approvals.Cancel(a.Id, $"the page changed (generation {a.Binding.DocumentGeneration} → {currentGeneration}); nothing was executed - take a fresh snapshot");
        return stale.Count;
    }

    /// <summary>Fails all queued and in-flight work on a crashed tab; pending mutations are never replayed.</summary>
    public void OnTabCrashed(string tabId)
    {
        foreach (var a in _actions.Values.Where(a => a.Request.TabId == tabId && !a.IsTerminal))
        {
            if (a.State == ActionState.Executing && !ActionTypeInfo.IsObservation(a.Request.Type!.Value))
                Finish(a, ActionState.OutcomeUnknown, ErrorCodes.BrowserCrashed, "Browser process failed during execution; outcome unknown. It will not be replayed.");
            else if (a.State is ActionState.AwaitingApproval or ActionState.Discussing && a.ApprovalId is not null)
                _approvals.Cancel(a.ApprovalId, "browser crashed");
            else if (a.State is ActionState.Proposed or ActionState.Approved or ActionState.Executing)
                Finish(a, ActionState.Failed, ErrorCodes.BrowserCrashed, "Browser process failed; the action will not be replayed.");
        }
        if (_inflight.Keys.ToList() is { } ids)
            foreach (var id in ids.Where(id => _actions.TryGetValue(id, out var a) && a.Request.TabId == tabId))
                if (_inflight.TryGetValue(id, out var cts)) cts.Cancel();
    }

    /// <summary>For tests: wait until an action's execution task has finished.</summary>
    public async Task WaitForExecutionAsync(string actionId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (_executions.TryGetValue(actionId, out var t)) { await Task.WhenAny(t, Task.Delay(timeout)).ConfigureAwait(false); return; }
            if (_actions.TryGetValue(actionId, out var r) && r.IsTerminal) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ helpers

    private ActionRecord Finish(ActionRecord r, ActionState state, string? code, string? message)
    {
        lock (r)
        {
            if (r.IsTerminal) return r;
            r.State = state;
            r.ErrorCode = code;
            r.ErrorMessage = message;
            r.UpdatedUtc = _clock.UtcNow;
        }
        Save(r);
        if (state is not ActionState.Proposed)
        {
            _ = _audit.WriteAsync(new AuditEvent
            {
                Id = Ids.New("aud"), CorrelationId = r.CorrelationId, Category = "action", EventType = "action." + state.ToString().ToLowerInvariant(),
                AgentId = r.AgentId, AgentName = r.AgentName, ProfileId = r.ProfileId, ActionId = r.Id, ActionType = r.Request.Type?.ToString(),
                Target = DescribeTarget(r), ApprovalRef = r.ApprovalId, Error = code is null ? null : $"{code}: {message}",
                Result = state.ToString(), After = r.Result is { } res ? $"url={Redactor.RedactUrl(res.UrlAfter)}; generation={res.DocumentGenerationAfter}" : null,
            }).ContinueWith(t => _log.LogError(t.Exception, "Audit write failed after {ActionId}", r.Id), TaskContinuationOptions.OnlyOnFaulted);
        }
        Publish(r);
        return r;
    }

    private void Update(ActionRecord r, ActionState state)
    {
        lock (r)
        {
            if (r.IsTerminal) return;
            r.State = state;
            r.UpdatedUtc = _clock.UtcNow;
        }
        Save(r);
        Publish(r);
    }

    private void Save(ActionRecord r)
    {
        try { _store.Save(r); }
        catch (Exception ex) { _log.LogError(ex, "Failed to persist action {ActionId}", r.Id); }
    }

    private void Publish(ActionRecord r)
    {
        _bus.Publish(EventTypes.ActionUpdated, new { actionId = r.Id, state = r.State, status = ToStatus(r.State), errorCode = r.ErrorCode }, r.AgentId);
        ActionChanged?.Invoke(this, r);
    }

    public static string ToStatus(ActionState s) => s switch
    {
        ActionState.Succeeded => EnvelopeStatus.Completed,
        ActionState.AwaitingApproval => EnvelopeStatus.PendingApproval,
        ActionState.Discussing => EnvelopeStatus.AwaitingOperator,
        ActionState.Denied => EnvelopeStatus.Denied,
        ActionState.Failed or ActionState.OutcomeUnknown => EnvelopeStatus.Failed,
        ActionState.Cancelled or ActionState.Expired => EnvelopeStatus.Cancelled,
        _ => EnvelopeStatus.Executing,
    };

    public static string DescribeTarget(ActionRecord r)
    {
        var req = r.Request;
        return req.Type switch
        {
            ActionType.Navigate => $"url {Redactor.RedactUrl(req.Url)}",
            ActionType.Key => $"key {string.Join("+", (req.Modifiers ?? []).Append(req.Key ?? ""))}",
            ActionType.ExecuteScript => $"script sha256:{Ids.Sha256Hex(req.Script ?? "")[..16]} ({req.Script?.Length} chars)",
            ActionType.Cdp => $"cdp {req.CdpMethod}",
            ActionType.Dialog => r.Dialog is { } d ? $"{d.Kind} dialog \"{Redactor.Truncate(d.Message, 120)}\"" : "page dialog",
            _ when r.ResolvedTarget is { } el => $"{el.Role ?? el.Tag} \"{Redactor.Truncate(el.Name, 80)}\" [{el.Ref}]{(el.FrameUrl is null ? "" : " in frame " + Redactor.RedactUrl(el.FrameUrl))}",
            _ => req.Target?.ToString() ?? req.Type.ToString()!,
        };
    }

    public static string Summarise(ActionRecord r)
    {
        var req = r.Request;
        var value = r.ResolvedTarget?.Sensitive == true ? Redactor.Mask : Redactor.Truncate(Redactor.RedactText(req.Value), 120);
        return req.Type switch
        {
            ActionType.Fill => $"Type \"{value}\" into {DescribeTarget(r)}",
            ActionType.Select => $"Select \"{value ?? string.Join(", ", req.Values ?? [])}\" in {DescribeTarget(r)}",
            ActionType.Choose => $"Choose \"{value}\" in {DescribeTarget(r)}",
            ActionType.Click => $"Click {DescribeTarget(r)}",
            ActionType.Navigate => $"Navigate to {Redactor.RedactUrl(req.Url)}",
            ActionType.Hover => $"Hover over {DescribeTarget(r)}",
            ActionType.DoubleClick => $"Double-click {DescribeTarget(r)}",
            ActionType.RightClick => $"Right-click {DescribeTarget(r)}",
            ActionType.Drag => $"Drag {DescribeTarget(r)} onto {(r.ResolvedDestination is { } dd ? $"{dd.Role ?? dd.Tag} \"{Redactor.Truncate(dd.Name, 80)}\" [{dd.Ref}]" : req.Destination?.ToString())}",
            ActionType.Upload => $"Upload {UploadFiles.Describe(r.UploadManifest ?? [])} via {DescribeTarget(r)}",
            ActionType.Dialog => $"{(req.Accept == true ? (r.Dialog?.Kind == DialogKinds.BeforeUnload ? "Leave the page at" : "Answer OK to") : "Dismiss")} the page's {DescribeTarget(r)}",
            ActionType.Close => $"Close the tab ({req.TabId}{(string.IsNullOrEmpty(r.Origin) ? "" : ", " + r.Origin)})",
            _ => $"{req.Type} {DescribeTarget(r)}",
        };
    }

    public void Dispose()
    {
        _approvals.Approved -= OnApproved;
        _approvals.Closed -= OnApprovalClosed;
        _stopCts.Dispose();
    }
}
