using System.Collections.ObjectModel;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bridge.Desktop.ViewModels;

public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Runs inline; used by tests and when already on the UI thread.</summary>
public sealed class InlineDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

public sealed class WpfDispatcher(System.Windows.Threading.Dispatcher d) : IUiDispatcher
{
    public void Post(Action action)
    {
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action);
    }
}

/// <summary>Mode, emergency stop, unrestricted banner and approvals. Operator-only surface.</summary>
public sealed partial class GovernanceViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly IUiDispatcher _ui;
    private bool _syncingMode;

    public string OperatorIdentity { get; }

    public GovernanceViewModel(BridgeRuntime rt, IUiDispatcher ui, string operatorIdentity)
    {
        _rt = rt;
        _ui = ui;
        OperatorIdentity = operatorIdentity;
        _selectedMode = rt.Governance.Mode;
        rt.Governance.Changed += (_, _) => _ui.Post(Refresh);
        rt.Leases.Changed += (_, _) => _ui.Post(Refresh);
        rt.Rules.Changed += (_, _) => _ui.Post(RefreshGrants);
        rt.Approvals.Changed += (_, a) => _ui.Post(() => OnApprovalChanged(a));
        foreach (var a in rt.Approvals.Pending) Approvals.Add(new ApprovalItemViewModel(a, rt, operatorIdentity, ui));
        Refresh();
    }

    public IReadOnlyList<OperatingMode> SelectableModes { get; } = [OperatingMode.ReadOnly, OperatingMode.Supervised, OperatingMode.Trusted];

    public ObservableCollection<ApprovalItemViewModel> Approvals { get; } = [];
    public ObservableCollection<OverrideLease> Leases { get; } = [];
    /// <summary>Temporary allow grants created from approvals (batch, task, page). The operator can end any of them.</summary>
    public ObservableCollection<GrantItem> Grants { get; } = [];
    [ObservableProperty] private bool _hasGrants;

    private void RefreshGrants()
    {
        var live = _rt.Rules.Ephemeral.Where(r => r.Effect == PolicyEffect.Allow).ToList();
        Grants.Clear();
        foreach (var r in live) Grants.Add(new GrantItem(r.Id, r.Name, GrantItem.Describe(r, _rt.Clock.UtcNow)));
        HasGrants = Grants.Count > 0;
    }

    [RelayCommand]
    private void EndGrant(GrantItem? grant)
    {
        if (grant is null) return;
        if (_rt.Rules.RemoveEphemeral(grant.Id))
            _ = _rt.Audit.WriteAsync("policy", "grant.ended", operatorIdentity: OperatorIdentity, details: $"rule={grant.Id}; ended by operator");
        RefreshGrants();
    }

    [ObservableProperty] private OperatingMode _selectedMode;
    [ObservableProperty] private bool _isEmergencyStopped;
    [ObservableProperty] private bool _isUnrestrictedActive;
    [ObservableProperty] private string _unrestrictedBannerText = "";
    [ObservableProperty] private string _leaseCountdown = "";
    [ObservableProperty] private bool _hasTimedLease;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private int _pendingApprovalCount;

    public event EventHandler<ApprovalItemViewModel>? ApprovalArrived;

    partial void OnSelectedModeChanged(OperatingMode value)
    {
        if (_syncingMode) return;
        try
        {
            _rt.Governance.SetMode(value, OperatorIdentity);
            LastError = null;
        }
        catch (InvalidOperationException ex)
        {
            LastError = ex.Message;
            _ui.Post(Refresh);
        }
    }

    private void OnApprovalChanged(ApprovalRequest a)
    {
        var existing = Approvals.FirstOrDefault(x => x.Id == a.Id);
        var pending = a.State is ActionState.AwaitingApproval or ActionState.Discussing;
        if (existing is null && pending)
        {
            var vm = new ApprovalItemViewModel(a, _rt, OperatorIdentity, _ui);
            Approvals.Add(vm);
            ApprovalArrived?.Invoke(this, vm);
        }
        else if (existing is not null && !pending) Approvals.Remove(existing);
        else existing?.Refresh();
        PendingApprovalCount = Approvals.Count;
    }

    public void Refresh()
    {
        _syncingMode = true;
        SelectedMode = _rt.Governance.Mode;
        _syncingMode = false;
        IsEmergencyStopped = _rt.Governance.EmergencyStopped;
        var active = _rt.Leases.Active;
        Leases.Clear();
        foreach (var l in active) Leases.Add(l);
        IsUnrestrictedActive = active.Count > 0;
        UnrestrictedBannerText = active.Count == 0 ? "" : string.Join("   |   ", active.Select(l =>
            $"UNRESTRICTED: {(l.AgentId == LeaseService.AllAgents ? "all paired agents" : $"agent '{l.AgentName}'")} may create, delete, deploy and run raw script/CDP without prompts on {(l.Global ? "ALL paired profiles" : string.Join(", ", l.ProfileIds.Select(id => _rt.Profiles.Get(id)?.DisplayName ?? id)))}" +
            $"{(l.TabIds.Count > 0 ? $" (tabs {string.Join(",", l.TabIds)})" : "")}{(l.OriginPatterns.Count > 0 ? $" origins {string.Join(",", l.OriginPatterns)}" : "")}"));
        PendingApprovalCount = Approvals.Count;
        Tick();
    }

    /// <summary>Called every second by the desktop timer.</summary>
    public void Tick()
    {
        var active = _rt.Leases.Active;
        if (active.Count != Leases.Count) { Refresh(); return; }
        HasTimedLease = active.Any(l => l.ExpiresAtMonotonic is not null);
        LeaseCountdown = string.Join("  ", active.Select(l => _rt.Leases.Remaining(l) is { } r ? $"expires in {FormatRemaining(r)}" : l.DurationKind switch
        {
            LeaseDuration.Task => "until task ends",
            LeaseDuration.Session => "until session ends",
            _ => "until revoked",
        }));
        foreach (var a in Approvals) a.Tick();
        if (Grants.Count > 0) RefreshGrants(); // countdowns and expiry
    }

    [RelayCommand]
    private async Task EmergencyStop()
    {
        await _rt.Dispatcher.EmergencyStopAsync(OperatorIdentity);
        _ui.Post(Refresh);
    }

    [RelayCommand]
    private void Resume()
    {
        _rt.Dispatcher.Resume(OperatorIdentity);
        Refresh();
    }

    [RelayCommand]
    private void RestoreSafetyGates()
    {
        _rt.Leases.RevokeAll("operator restored safety gates", OperatorIdentity);
        Refresh();
    }

    /// <summary>m:ss under an hour, h:mm:ss above (a 60-minute lease, or one extended past an hour, must not show 00:xx).</summary>
    public static string FormatRemaining(TimeSpan r) =>
        r.TotalHours >= 1 ? $"{(int)r.TotalHours}:{r.Minutes:00}:{r.Seconds:00}" : $"{r.Minutes}:{r.Seconds:00}";

    /// <summary>Banner "+1 min": each click adds a minute to every active timed lease.</summary>
    [RelayCommand]
    private void ExtendLeases()
    {
        _rt.Leases.Extend(_ => true, TimeSpan.FromMinutes(1), OperatorIdentity);
        Tick();
    }

    [RelayCommand]
    private void RevokeLease(OverrideLease? lease)
    {
        if (lease is null) return;
        _rt.Leases.Revoke(l => l.Id == lease.Id, "revoked by operator", OperatorIdentity);
        Refresh();
    }
}

public sealed partial class ApprovalItemViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly IUiDispatcher _ui;
    private readonly string _operator;

    public ApprovalItemViewModel(ApprovalRequest request, BridgeRuntime rt, string operatorIdentity, IUiDispatcher ui)
    {
        Request = request;
        _rt = rt;
        _operator = operatorIdentity;
        _ui = ui;
        _state = request.State;
        Tick();
    }

    public ApprovalRequest Request { get; }
    public string Id => Request.Id;
    public string Header => $"{Request.AgentName} wants to: {Request.ActionSummary}";
    public string Context => $"Task: {Request.TaskGoal ?? "(none)"}\nProfile: {Request.ProfileName} · Customer: {Request.Customer} · Environment: {Request.Environment}";
    public string Target => Request.TargetDescription;
    public string Values => Request.CurrentValue is null && Request.ProposedValue is null ? "" : $"Current: {Request.CurrentValue ?? "(n/a)"}\nProposed: {Request.ProposedValue ?? "(n/a)"}";
    public string Rationale => string.IsNullOrWhiteSpace(Request.Rationale) ? "(agent gave no rationale)" : $"Agent's stated intent (advisory, untrusted): {Request.Rationale}";
    public string RiskText => $"Risk: {Request.Risk} - {Request.RiskReason}";
    public bool IsHighRisk => Request.Risk >= RiskLevel.High;
    public string Impact => Request.Impact;
    public string Reversibility => Request.Reversibility;
    public string Uncertainty => Request.Uncertainty;
    public bool RequiresTypedConfirmation => Request.RequireTypedConfirmation;
    public string TypedConfirmationPrompt => $"Critical action. Type {Request.TypedConfirmationText} to confirm. Resource: {Request.TargetDescription}";
    // Uploads and drags are never widened (the dispatcher ignores grants for them), so the card doesn't offer it.
    public bool CanWiden => Request.Risk < RiskLevel.Unknown && Request.ActionType is not (ActionType.Upload or ActionType.Drag or ActionType.Dialog);
    /// <summary>Fill/select on a non-sensitive field: the operator may allow all form fields on this page for 10 minutes.</summary>
    public bool CanAllowPage => Request.ActionType is { } t && ActionDispatcher.CanGrantPage(t, Request.Risk, Request.SensitiveTarget);

    [ObservableProperty] private ActionState _state;
    [ObservableProperty] private string _expiresIn = "";
    [ObservableProperty] private string? _typedConfirmation;
    [ObservableProperty] private string? _denyReason;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private ApprovalGrantScope _grantScope = ApprovalGrantScope.Once;
    [ObservableProperty] private int _batchCount = 3;
    [ObservableProperty] private string? _chatText;

    public bool IsDiscussing => State == ActionState.Discussing;
    partial void OnStateChanged(ActionState value) => OnPropertyChanged(nameof(IsDiscussing));

    public IReadOnlyList<ApprovalGrantScope> GrantScopes { get; } = [ApprovalGrantScope.Once, ApprovalGrantScope.Batch, ApprovalGrantScope.Task];

    public void Tick()
    {
        var left = Request.Binding.ExpiresUtc - _rt.Clock.UtcNow;
        ExpiresIn = left > TimeSpan.Zero ? $"Expires in {left:mm\\:ss} (no response = not executed)" : "Expired";
    }

    public void Refresh()
    {
        State = Request.State;
        if (Request.Preview is not null && _preview is null) { OnPropertyChanged(nameof(PreviewImage)); OnPropertyChanged(nameof(HasPreview)); OnPropertyChanged(nameof(PreviewBoxes)); OnPropertyChanged(nameof(PreviewWidth)); OnPropertyChanged(nameof(PreviewHeight)); }
    }

    // ---- picture of the target (operator only; taken from the page as it was when the action was proposed)
    private System.Windows.Media.Imaging.BitmapImage? _preview;
    public bool HasPreview => Request.Preview is not null;
    public double PreviewWidth => Request.Preview?.Width ?? 0;
    public double PreviewHeight => Request.Preview?.Height ?? 0;
    public IReadOnlyList<PreviewBox> PreviewBoxes => Request.Preview?.Boxes ?? [];
    public System.Windows.Media.ImageSource? PreviewImage
    {
        get
        {
            if (_preview is not null || Request.Preview is not { } p) return _preview;
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.StreamSource = new System.IO.MemoryStream(p.Png);
                bmp.EndInit();
                bmp.Freeze();
                _preview = bmp;
            }
            catch { _preview = null; }
            return _preview;
        }
    }

    [RelayCommand]
    private void Yes()
    {
        try
        {
            var ok = _rt.Approvals.Approve(Id, _operator, new ApprovalDecisionOptions
            {
                Scope = CanWiden ? GrantScope : ApprovalGrantScope.Once, BatchCount = BatchCount, TypedConfirmation = TypedConfirmation,
            });
            Error = ok ? null : "This approval is no longer pending (it may have expired or been cancelled).";
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        Refresh();
    }

    [RelayCommand]
    private void YesPage()
    {
        if (!CanAllowPage) return;
        GrantScope = ApprovalGrantScope.Page;
        Yes();
    }

    [RelayCommand]
    private void No()
    {
        if (!_rt.Approvals.Deny(Id, _operator, string.IsNullOrWhiteSpace(DenyReason) ? null : DenyReason))
            Error = "This approval is no longer pending.";
        Refresh();
    }

    [RelayCommand]
    private void Chat()
    {
        if (State == ActionState.AwaitingApproval && _rt.Approvals.StartDiscussion(Id, _operator))
        {
            _rt.Dispatcher.MarkDiscussing(Request.ActionId);
            _rt.Operator.PostSystem("Operator opened a discussion about this action. It is paused and will not run unless approved.", Request.ActionId, Request.Binding.AgentId);
        }
        Refresh();
    }

    [RelayCommand]
    private void SendChat()
    {
        if (string.IsNullOrWhiteSpace(ChatText)) return;
        _rt.Operator.PostFromOperator(ChatText!, MessageKind.ApprovalDiscussion, Request.Binding.AgentId, Request.ActionId, Request.ActionId);
        ChatText = "";
    }

    [RelayCommand]
    private void BackToDecision()
    {
        if (_rt.Approvals.ResumeAwaiting(Id)) _rt.Dispatcher.MarkAwaiting(Request.ActionId);
        Refresh();
    }
}

public sealed record GrantItem(string Id, string Name, string Summary)
{
    public static string Describe(PolicyRule r, DateTimeOffset now)
    {
        var name = r.TargetNamePattern is { } p ? System.Text.RegularExpressions.Regex.Unescape(p.TrimStart('^').TrimEnd('$')) : "any control";
        var what = r.TabId is not null ? "form fields (fill/select, no secrets) on one page" : $"{string.Join("/", r.ActionTypes)} on '{name}'";
        var bound = r.RemainingUses is { } n ? $"{n} use{(n == 1 ? "" : "s")} left" : r.Scope == RuleScope.Task ? "until the task ends" : "";
        var left = r.ExpiresUtc is { } e && e > now ? $"expires in {e - now:mm\\:ss}" : "";
        return string.Join(" · ", new[] { what, r.OriginPattern ?? "", "max risk " + r.MaxRisk, bound, left }.Where(s => s.Length > 0));
    }
}

public sealed record DurationOption(string Label, LeaseDuration Kind, TimeSpan? Duration);

/// <summary>The unrestricted override dialog's logic: explicit acknowledgement, typed confirmation for PROD/global.</summary>
public sealed partial class UnrestrictedViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly string _operator;
    private readonly string? _currentTabId;

    public UnrestrictedViewModel(BridgeRuntime rt, string operatorIdentity, string? currentTabId)
    {
        _rt = rt;
        _operator = operatorIdentity;
        _currentTabId = currentTabId;
        var paired = rt.Agents.Agents.Where(a => !a.IsRevoked).ToList();
        // "All paired agents" is the default: a lease for one agent silently does nothing when a different paired
        // identity (CLI slot vs MCP, Claude vs Codex) is the one doing the work.
        Agents = paired.Count == 0 ? [] : [AllAgentsOption, .. paired];
        _selectedAgent = Agents.FirstOrDefault();
        _selectedDuration = Durations[0];
        UpdateTasks();
    }

    public static readonly AgentIdentity AllAgentsOption = new() { Id = LeaseService.AllAgents, Name = "All paired agents (recommended)", TokenHash = "-" };

    public IReadOnlyList<AgentIdentity> Agents { get; }
    public IReadOnlyList<DurationOption> Durations { get; } =
    [
        new("15 minutes (default)", LeaseDuration.Minutes, TimeSpan.FromMinutes(15)),
        new("30 minutes", LeaseDuration.Minutes, TimeSpan.FromMinutes(30)),
        new("60 minutes", LeaseDuration.Minutes, TimeSpan.FromMinutes(60)),
        new("Until the selected task ends", LeaseDuration.Task, null),
        new("This session (ends on restart)", LeaseDuration.Session, null),
        new("Until I revoke it (never persists across restart)", LeaseDuration.UntilRevoked, null),
    ];

    public BrowserProfile? Profile => _rt.Governance.Profile;
    public string ProfileSummary => Profile is null ? "(no profile)" : $"{Profile.DisplayName} - customer {Profile.Customer} - {Profile.Environment}";
    public string OriginSummary => Profile is null || Profile.AllowedOrigins.Count == 0 ? "(profile has no allowed origins configured)" : string.Join(", ", Profile.AllowedOrigins);

    public string Warning =>
        "While this lease is active the agent may create, delete, deploy, change configuration or permissions, and perform irreversible " +
        "operations in the browser WITHOUT further prompts, including raw JavaScript and DevTools-protocol commands. " +
        "It does not grant operating-system access and cannot bypass the target system's own permissions. Audit stays on and secrets are still " +
        "redacted from audit and knowledge, but an agent with raw browser access can see any sensitive data shown in the page.";

    [ObservableProperty] private AgentIdentity? _selectedAgent;
    [ObservableProperty] private bool _global;
    [ObservableProperty] private bool _currentTabOnly;
    [ObservableProperty] private string _extraOrigins = "";
    [ObservableProperty] private DurationOption _selectedDuration;
    [ObservableProperty] private AgentTask? _selectedTask;
    [ObservableProperty] private bool _acknowledged;
    [ObservableProperty] private string _typedConfirmation = "";
    [ObservableProperty] private string? _error;

    public ObservableCollection<AgentTask> Tasks { get; } = [];

    partial void OnSelectedAgentChanged(AgentIdentity? value) { UpdateTasks(); Notify(); }
    partial void OnGlobalChanged(bool value) => Notify();
    partial void OnAcknowledgedChanged(bool value) => Notify();
    partial void OnTypedConfirmationChanged(string value) => Notify();
    partial void OnSelectedDurationChanged(DurationOption value) => Notify();
    partial void OnSelectedTaskChanged(AgentTask? value) => Notify();
    partial void OnCurrentTabOnlyChanged(bool value) => Notify();

    private void Notify()
    {
        OnPropertyChanged(nameof(RequiresTypedConfirmation));
        OnPropertyChanged(nameof(CanGrant));
        OnPropertyChanged(nameof(ScopeSummary));
    }

    private void UpdateTasks()
    {
        Tasks.Clear();
        if (SelectedAgent is null) return;
        foreach (var t in _rt.Tasks.Active.Where(t => SelectedAgent.Id == LeaseService.AllAgents || t.AgentId == SelectedAgent.Id)) Tasks.Add(t);
        SelectedTask = Tasks.FirstOrDefault();
    }

    private IReadOnlyList<BrowserProfile> ScopedProfiles => Global ? _rt.Profiles.List() : Profile is null ? [] : [Profile];

    public bool RequiresTypedConfirmation => LeaseService.RequiresTypedConfirmation(new LeaseGrantRequest { Agent = SelectedAgent ?? Placeholder, Global = Global }, ScopedProfiles);

    private static readonly AgentIdentity Placeholder = new() { Id = "-", Name = "-", TokenHash = "-" };

    public bool CanGrant =>
        SelectedAgent is not null && Acknowledged && (Global || Profile is not null) &&
        (!RequiresTypedConfirmation || TypedConfirmation.Trim() == LeaseService.TypedConfirmationPhrase) &&
        (SelectedDuration.Kind != LeaseDuration.Task || SelectedTask is not null);

    public string ScopeSummary =>
        $"Agent: {SelectedAgent?.Name ?? "(none paired)"}\n" +
        $"Profiles: {(Global ? "ALL paired profiles (global)" : ProfileSummary)}\n" +
        $"Tabs: {(CurrentTabOnly && _currentTabId is not null ? _currentTabId : "all tabs of the scoped profiles")}\n" +
        $"Origins: {(string.IsNullOrWhiteSpace(ExtraOrigins) ? OriginSummary : ExtraOrigins)}\n" +
        $"Duration: {SelectedDuration.Label}";

    public OverrideLease? Grant()
    {
        if (!CanGrant) { Error = "Complete the acknowledgement" + (RequiresTypedConfirmation ? $" and type {LeaseService.TypedConfirmationPhrase}" : "") + "."; return null; }
        try
        {
            var origins = ExtraOrigins.Split([',', '\n', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            return _rt.Leases.Grant(new LeaseGrantRequest
            {
                Agent = SelectedAgent!, AllAgents = SelectedAgent!.Id == LeaseService.AllAgents, Global = Global, ProfileIds = Profile is null ? [] : [Profile.Id],
                TabIds = CurrentTabOnly && _currentTabId is not null ? [_currentTabId] : [], OriginPatterns = origins,
                DurationKind = SelectedDuration.Kind, Duration = SelectedDuration.Duration, TaskId = SelectedTask?.Id,
                Acknowledged = Acknowledged, TypedConfirmation = TypedConfirmation,
            }, _operator);
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
            return null;
        }
    }
}
