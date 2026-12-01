using System.IO;
using System.Collections.ObjectModel;
using Bridge.Audit;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using Bridge.Knowledge;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bridge.Desktop.ViewModels;

public sealed partial class ActivityItem : ObservableObject
{
    public ActivityItem(ActionRecord r) => Record = r;
    public ActionRecord Record { get; }
    public string Id => Record.Id;
    public string Time => Record.CreatedUtc.ToLocalTime().ToString("HH:mm:ss");
    public string Agent => Record.AgentName;
    public string Type => Record.Request.Type?.ToString() ?? "";
    public string Target => ActionDispatcher.DescribeTarget(Record);
    public string Risk => Record.Risk.ToString();
    public string State => Record.State.ToString();
    public string Detail => Record.ErrorMessage ?? Record.PolicyReason ?? "";
    public bool IsOutcomeUnknown => Record.State == ActionState.OutcomeUnknown;
    public void Refresh()
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(Detail));
        OnPropertyChanged(nameof(IsOutcomeUnknown));
        OnPropertyChanged(nameof(Risk));
    }
}

public sealed partial class ActivityViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly string _operator;
    private readonly Dictionary<string, ActivityItem> _index = [];
    private readonly SessionReports? _reports;
    private readonly IUiDispatcher _ui;

    public ActivityViewModel(BridgeRuntime rt, IUiDispatcher ui, string operatorIdentity, SessionReports? reports = null)
    {
        _rt = rt;
        _ui = ui;
        _operator = operatorIdentity;
        _reports = reports;
        rt.Dispatcher.ActionChanged += (_, r) => ui.Post(() => OnAction(r));
        rt.Tasks.Changed += (_, _) => ui.Post(RefreshTasks);
        RefreshTasks();
    }

    public ObservableCollection<ActivityItem> Items { get; } = [];
    public ObservableCollection<AgentTask> Tasks { get; } = [];
    /// <summary>Finished tasks, newest first (for session reports).</summary>
    public ObservableCollection<AgentTask> RecentTasks { get; } = [];
    public bool ReportsAvailable => _reports is not null;
    [ObservableProperty] private string? _reportStatus;

    private void OnAction(ActionRecord r)
    {
        if (_index.TryGetValue(r.Id, out var item)) { item.Refresh(); return; }
        item = new ActivityItem(r);
        _index[r.Id] = item;
        Items.Insert(0, item);
        while (Items.Count > 2000) { _index.Remove(Items[^1].Id); Items.RemoveAt(Items.Count - 1); }
    }

    private void RefreshTasks()
    {
        Tasks.Clear();
        foreach (var t in _rt.Tasks.Active) Tasks.Add(t);
        if (_reports is null) return;
        RecentTasks.Clear();
        try { foreach (var t in _reports.Recent(25).Where(t => t.State != TaskState.Active).Take(10)) RecentTasks.Add(t); }
        catch (Exception ex) { ReportStatus = "Couldn't list recent tasks: " + ex.Message; }
    }

    [RelayCommand]
    private async Task OpenReport(AgentTask? t)
    {
        if (t is null || _reports is null) return;
        ReportStatus = "Making the report…";
        try
        {
            var path = await _reports.OpenAsync(t.Id);
            _ui.Post(() => ReportStatus = path is null ? "That task wasn't found." : $"Report saved to {path}");
        }
        catch (Exception ex) { _ui.Post(() => ReportStatus = "Report failed: " + ex.Message); }
    }

    [RelayCommand] private void MarkTookEffect(ActivityItem? i) { if (i is not null) { _rt.Dispatcher.OperatorVerifyOutcome(i.Id, true, _operator); i.Refresh(); } }
    [RelayCommand] private void MarkNoEffect(ActivityItem? i) { if (i is not null) { _rt.Dispatcher.OperatorVerifyOutcome(i.Id, false, _operator); i.Refresh(); } }
    [RelayCommand] private void CancelAction(ActivityItem? i) { if (i is not null) _rt.Dispatcher.Cancel(null, i.Id, "cancelled by operator"); }
    [RelayCommand] private void EndTask(AgentTask? t) { if (t is not null) _rt.Tasks.EndByOperator(t.Id, _operator); }
}

public sealed partial class QuestionItem(OperatorQuestion q) : ObservableObject
{
    public OperatorQuestion Question { get; } = q;
    public string Header => $"{Question.AgentName} asks ({Question.Kind}):";
    public string Text => Question.Text;
    public string Options => Question.Options.Count == 0 ? "" : "Options: " + string.Join(" / ", Question.Options);
    [ObservableProperty] private string? _answer;
}

public sealed partial class ChatViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly string _operator;

    public ChatViewModel(BridgeRuntime rt, IUiDispatcher ui, string operatorIdentity)
    {
        _rt = rt;
        _operator = operatorIdentity;
        foreach (var m in rt.Operator.Messages(null, null, 300)) Messages.Add(m);
        foreach (var q in rt.Operator.OpenQuestions) Questions.Add(new QuestionItem(q));
        rt.Operator.MessagePosted += (_, m) => ui.Post(() => { Messages.Add(m); while (Messages.Count > 1000) Messages.RemoveAt(0); });
        rt.Operator.QuestionChanged += (_, q) => ui.Post(() =>
        {
            var existing = Questions.FirstOrDefault(x => x.Question.Id == q.Id);
            if (q.State == QuestionState.Open && existing is null) { Questions.Add(new QuestionItem(q)); QuestionArrived?.Invoke(this, EventArgs.Empty); }
            else if (q.State != QuestionState.Open && existing is not null) Questions.Remove(existing);
        });
        rt.Agents.Changed += (_, _) => ui.Post(RefreshAgents);
        RefreshAgents();
    }

    public event EventHandler? QuestionArrived;
    public ObservableCollection<OperatorMessage> Messages { get; } = [];
    public ObservableCollection<QuestionItem> Questions { get; } = [];
    public ObservableCollection<AgentIdentity> Agents { get; } = [];

    [ObservableProperty] private AgentIdentity? _selectedAgent;
    [ObservableProperty] private string? _draft;
    [ObservableProperty] private string _connectionNotice = "";

    public void RefreshAgents()
    {
        var selected = SelectedAgent?.Id;
        Agents.Clear();
        foreach (var a in _rt.Agents.Agents.Where(a => !a.IsRevoked)) Agents.Add(a);
        SelectedAgent = Agents.FirstOrDefault(a => a.Id == selected) ?? Agents.FirstOrDefault(a => _rt.Agents.IsConnected(a.Id)) ?? Agents.FirstOrDefault();
        var connected = Agents.Where(a => _rt.Agents.IsConnected(a.Id)).Select(a => a.Name).ToList();
        ConnectionNotice = Agents.Count == 0 ? "No agent is paired. Run 'bridge pair' from your agent's terminal."
            : connected.Count == 0 ? "No agent is currently connected or responding. Messages will wait until an agent polls."
            : "Connected: " + string.Join(", ", connected);
    }

    [RelayCommand]
    private void Send()
    {
        if (string.IsNullOrWhiteSpace(Draft)) return;
        _rt.Operator.PostFromOperator(Draft!, MessageKind.Info, SelectedAgent?.Id, null, null);
        Draft = "";
    }

    [RelayCommand]
    private void AnswerQuestion(QuestionItem? q)
    {
        if (q is null || string.IsNullOrWhiteSpace(q.Answer)) return;
        _rt.Operator.Answer(q.Question.Id, q.Answer!, _operator);
    }

    [RelayCommand]
    private void CancelQuestion(QuestionItem? q)
    {
        if (q is not null) _rt.Operator.CancelQuestion(q.Question.Id, "cancelled by operator");
    }
}

public sealed partial class TeachingViewModel : ObservableObject
{
    private readonly IRecordingService _rec;
    private readonly Func<BrowserProfile?> _profile;
    private readonly Func<bool, Task> _setBrowserRecording;
    private readonly IUiDispatcher _ui;

    public TeachingViewModel(IRecordingService rec, Func<BrowserProfile?> profile, Func<bool, Task> setBrowserRecording, IUiDispatcher ui)
    {
        _rec = rec;
        _profile = profile;
        _setBrowserRecording = setBrowserRecording;
        _ui = ui;
        rec.Changed += (_, _) => ui.Post(() => _ = RefreshAsync());
        _ = RefreshAsync();
    }

    public ObservableCollection<RecordingEvent> Timeline { get; } = [];
    public ObservableCollection<Core.Models.Recording> Recordings { get; } = [];
    public IReadOnlyList<string> AnnotationKinds { get; } = ["annotation", "decision", "expected", "exception"];

    [ObservableProperty] private string _procedureName = "";
    [ObservableProperty] private string _application = "";
    [ObservableProperty] private string _goal = "";
    [ObservableProperty] private string _sensitiveSelectors = "";
    [ObservableProperty] private string _annotationKind = "annotation";
    [ObservableProperty] private string _annotationText = "";
    [ObservableProperty] private bool _shareWithAgents = true;
    [ObservableProperty] private string _stateText = "Not recording";
    [ObservableProperty] private bool _isRecording;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string? _error;
    [ObservableProperty] private Core.Models.Recording? _selectedRecording;

    public bool IsIdle => !IsRecording && !IsPaused;
    partial void OnIsRecordingChanged(bool value) => OnPropertyChanged(nameof(IsIdle));
    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(IsIdle));
    partial void OnSelectedRecordingChanged(Core.Models.Recording? value) => _ = LoadTimeline(value?.Id);

    public async Task RefreshAsync()
    {
        var active = _rec.Active;
        IsRecording = active?.State == RecordingState.Recording;
        IsPaused = active?.State == RecordingState.Paused;
        StateText = active is null ? "Not recording" : $"{(IsRecording ? "● RECORDING" : "❚❚ PAUSED")}: {active.Name}";
        var list = await _rec.ListAsync(false);
        _ui.Post(() =>
        {
            Recordings.Clear();
            foreach (var r in list.Take(100)) Recordings.Add(r);
        });
        if (active is not null) await LoadTimeline(active.Id);
    }

    private async Task LoadTimeline(string? id)
    {
        if (id is null) return;
        var events = await _rec.GetEventsAsync(id);
        _ui.Post(() =>
        {
            Timeline.Clear();
            foreach (var e in events) Timeline.Add(e);
        });
    }

    [RelayCommand]
    private async Task Start()
    {
        var profile = _profile();
        if (profile is null) { Error = "Select and confirm a profile first."; return; }
        try
        {
            var selectors = SensitiveSelectors.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            _rec.Start(ProcedureName, Application, Goal, profile, selectors);
            await _setBrowserRecording(true);
            Error = null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { Error = ex.Message; }
        await RefreshAsync();
    }

    [RelayCommand] private async Task Pause() { _rec.Pause(); await RefreshAsync(); }
    [RelayCommand] private async Task Resume() { _rec.Resume(); await RefreshAsync(); }
    [RelayCommand] private async Task Undo() { _rec.UndoLast(); await RefreshAsync(); }

    [RelayCommand]
    private async Task Annotate()
    {
        if (string.IsNullOrWhiteSpace(AnnotationText)) return;
        try { _rec.Annotate(AnnotationKind, AnnotationText); AnnotationText = ""; Error = null; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { Error = ex.Message; }
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task Stop()
    {
        var id = _rec.Active?.Id;
        _rec.Stop(ShareWithAgents);
        await _setBrowserRecording(false);
        await RefreshAsync();
        SelectedRecording = Recordings.FirstOrDefault(r => r.Id == id);
    }
}

public sealed partial class KnowledgeViewModel : ObservableObject
{
    private readonly IKnowledgeRepository _repo;
    private readonly KnowledgePackService _packs;
    private readonly IEventBus _bus;
    private readonly string _operator;
    private readonly IUiDispatcher _ui;

    public KnowledgeViewModel(IKnowledgeRepository repo, KnowledgePackService packs, IEventBus bus, string operatorIdentity, IUiDispatcher ui)
    {
        _repo = repo;
        _packs = packs;
        _bus = bus;
        _operator = operatorIdentity;
        _ui = ui;
        bus.Published += (_, e) => { if (e.Type == EventTypes.KnowledgeUpdated) ui.Post(() => _ = RefreshAsync()); };
        _ = RefreshAsync();
    }

    public ObservableCollection<KnowledgeProposal> Proposals { get; } = [];
    public ObservableCollection<Procedure> Procedures { get; } = [];
    public ObservableCollection<ProcedureVersion> Versions { get; } = [];

    [ObservableProperty] private KnowledgeProposal? _selectedProposal;
    [ObservableProperty] private Procedure? _selectedProcedure;
    [ObservableProperty] private ProcedureVersion? _selectedVersion;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string? _message;
    [ObservableProperty] private string _reviewNote = "";

    public event EventHandler? ProposalArrived;

    partial void OnSelectedProposalChanged(KnowledgeProposal? value)
    {
        if (value is null) return;
        var p = new Procedure { Id = value.ProcedureId, Title = value.Title, Application = value.Application, Scope = value.Scope, Customer = value.Customer, Tags = value.Tags };
        Detail = $"PROPOSAL from {value.AgentName} ({value.CreatedUtc.ToLocalTime():g})\nRationale: {value.Rationale}\n\n" +
                 MarkdownRenderer.Render(p, value.Content, value.BaseVersion is { } b ? b + 1 : 1, KnowledgeStatus.Draft);
    }

    partial void OnSelectedProcedureChanged(Procedure? value) => _ = LoadVersions(value?.Id);

    partial void OnSelectedVersionChanged(ProcedureVersion? value)
    {
        if (value is null) return;
        Detail = (value.Untrusted ? "⚠ UNTRUSTED (imported) - review carefully before approving.\n\n" : "") +
                 $"Provenance: {value.Provenance} · created by {value.CreatedBy} {value.CreatedUtc.ToLocalTime():g}" +
                 (value.ReviewedBy is null ? "" : $" · reviewed by {value.ReviewedBy} {value.ReviewedUtc?.ToLocalTime():g}") + "\n\n" + value.Markdown;
    }

    public async Task RefreshAsync()
    {
        var proposals = await _repo.ListProposalsAsync(ProposalState.Pending);
        var procs = await _repo.ListProceduresAsync();
        _ui.Post(() =>
        {
            var hadCount = Proposals.Count;
            Proposals.Clear();
            foreach (var p in proposals) Proposals.Add(p);
            if (Proposals.Count > hadCount) ProposalArrived?.Invoke(this, EventArgs.Empty);
            var sel = SelectedProcedure?.Id;
            Procedures.Clear();
            foreach (var p in procs) Procedures.Add(p);
            if (sel is not null) SelectedProcedure = Procedures.FirstOrDefault(p => p.Id == sel);
        });
    }

    private async Task LoadVersions(string? id)
    {
        if (id is null) return;
        var versions = await _repo.GetVersionsAsync(id);
        _ui.Post(() =>
        {
            Versions.Clear();
            foreach (var v in versions.OrderByDescending(v => v.Version)) Versions.Add(v);
            SelectedVersion = Versions.FirstOrDefault();
        });
    }

    [RelayCommand]
    private async Task AcceptProposal()
    {
        var p = SelectedProposal;
        if (p is null) return;
        var existing = await _repo.GetProcedureAsync(p.ProcedureId);
        var procedure = existing ?? new Procedure { Id = p.ProcedureId, Title = p.Title, Application = p.Application, Scope = p.Scope, Customer = p.Customer, Tags = p.Tags };
        var v = await _repo.AddVersionAsync(procedure, p.Content, $"proposal:{p.Id} by {p.AgentName}", _operator, KnowledgeStatus.Review, false);
        p.State = ProposalState.Accepted;
        p.ResultingVersion = v.Version;
        p.ReviewNote = ReviewNote;
        await _repo.UpdateProposalAsync(p);
        _bus.Publish(EventTypes.KnowledgeUpdated, new { proposalId = p.Id, state = p.State, procedureId = p.ProcedureId, version = v.Version }, p.AgentId);
        Message = $"Proposal accepted into {p.ProcedureId} v{v.Version} (in review). Review it below, then press Approve to make it active.";
        await RefreshAsync();
        SelectedProcedure = Procedures.FirstOrDefault(x => x.Id == p.ProcedureId);
    }

    [RelayCommand]
    private async Task RejectProposal()
    {
        var p = SelectedProposal;
        if (p is null) return;
        p.State = ProposalState.Rejected;
        p.ReviewNote = ReviewNote;
        await _repo.UpdateProposalAsync(p);
        _bus.Publish(EventTypes.KnowledgeUpdated, new { proposalId = p.Id, state = p.State }, p.AgentId);
        await RefreshAsync();
    }

    private async Task Transition(KnowledgeStatus to)
    {
        var v = SelectedVersion;
        if (v is null) { Message = "Select a procedure and a version first."; return; }
        try
        {
            await _repo.TransitionAsync(v.ProcedureId, v.Version, to, _operator);
            Message = $"{v.ProcedureId} v{v.Version} → {to}";
            _bus.Publish(EventTypes.KnowledgeUpdated, new { procedureId = v.ProcedureId, version = v.Version, status = to });
        }
        catch (Core.Api.BridgeException ex) { Message = ex.Message; }
        await LoadVersions(v.ProcedureId);
    }

    [RelayCommand] private Task Approve() => Transition(KnowledgeStatus.Approved);
    [RelayCommand] private Task Deprecate() => Transition(KnowledgeStatus.Deprecated);
    [RelayCommand] private Task Reject() => Transition(KnowledgeStatus.Rejected);

    [RelayCommand]
    private async Task Rollback()
    {
        var v = SelectedVersion;
        if (v is null) return;
        try
        {
            var created = await _repo.RollbackAsync(v.ProcedureId, v.Version, _operator);
            Message = $"Rolled back: created v{created.Version} from v{v.Version} and approved it.";
        }
        catch (Core.Api.BridgeException ex) { Message = ex.Message; }
        await LoadVersions(v.ProcedureId);
    }

    [RelayCommand]
    private void Diff()
    {
        var v = SelectedVersion;
        if (v is null) return;
        var prev = Versions.Where(x => x.Version < v.Version).OrderByDescending(x => x.Version).FirstOrDefault();
        Detail = prev is null ? "No earlier version to compare." : $"Diff v{prev.Version} → v{v.Version}\n\n" + LineDiff.Unified(prev.Markdown, v.Markdown);
    }

    public async Task ExportAsync(string path)
    {
        await _packs.ExportToFileAsync(path, Path.GetFileNameWithoutExtension(path));
        Message = $"Exported approved procedures to {path}. Packs never contain credentials, policies or browser profiles.";
    }

    public async Task ImportAsync(string path)
    {
        try
        {
            var result = await _packs.ImportAsync(await File.ReadAllTextAsync(path), _operator);
            Message = $"Imported {result.Imported} procedure(s) as untrusted drafts. {string.Join(" ", result.Warnings)}";
        }
        catch (Core.Api.BridgeException ex) { Message = "Import refused: " + ex.Message; }
        await RefreshAsync();
    }
}

public sealed partial class PairingItem(PairingRequest p) : ObservableObject
{
    public PairingRequest Request { get; } = p;
    public string Header => $"'{Request.AgentName}' requests pairing - code {Request.Code}";
    [ObservableProperty] private bool _browserRead = p.RequestedScopes.Contains(AgentScopes.BrowserRead);
    [ObservableProperty] private bool _browserAct = p.RequestedScopes.Contains(AgentScopes.BrowserAct);
    [ObservableProperty] private bool _operatorChat = p.RequestedScopes.Contains(AgentScopes.Operator);
    [ObservableProperty] private bool _knowledgeRead = p.RequestedScopes.Contains(AgentScopes.KnowledgeRead);
    [ObservableProperty] private bool _knowledgePropose = p.RequestedScopes.Contains(AgentScopes.KnowledgePropose);
    [ObservableProperty] private bool _recordingsRead = p.RequestedScopes.Contains(AgentScopes.RecordingsRead);

    public IReadOnlyList<string> Scopes()
    {
        var s = new List<string>();
        if (BrowserRead) s.Add(AgentScopes.BrowserRead);
        if (BrowserAct) s.Add(AgentScopes.BrowserAct);
        if (OperatorChat) s.Add(AgentScopes.Operator);
        if (KnowledgeRead) s.Add(AgentScopes.KnowledgeRead);
        if (KnowledgePropose) s.Add(AgentScopes.KnowledgePropose);
        if (RecordingsRead) s.Add(AgentScopes.RecordingsRead);
        return s;
    }
}

public sealed record AgentRow(AgentIdentity Agent, bool Connected, DateTimeOffset? LastSeen)
{
    public string Name => Agent.Name;
    public string Scopes => string.Join(", ", Agent.Scopes);
    public string Status => Agent.IsRevoked ? "revoked" : Connected ? "connected" : LastSeen is null ? "never connected" : $"idle since {LastSeen.Value.ToLocalTime():t}";
}

public sealed partial class AgentsViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly string _operator;

    public AgentsViewModel(BridgeRuntime rt, IUiDispatcher ui, string operatorIdentity)
    {
        _rt = rt;
        _operator = operatorIdentity;
        rt.Agents.Changed += (_, _) => ui.Post(Refresh);
        Refresh();
    }

    public event EventHandler? PairingArrived;
    public ObservableCollection<PairingItem> Pairings { get; } = [];
    public ObservableCollection<AgentRow> Agents { get; } = [];
    [ObservableProperty] private string? _message;

    public AgentRow? ConnectedAgent => Agents.FirstOrDefault(a => a.Connected);

    public void Refresh()
    {
        var pending = _rt.Agents.PendingPairings;
        var hadCount = Pairings.Count;
        foreach (var gone in Pairings.Where(p => pending.All(x => x.Id != p.Request.Id)).ToList()) Pairings.Remove(gone);
        foreach (var p in pending.Where(p => Pairings.All(x => x.Request.Id != p.Id))) Pairings.Add(new PairingItem(p));
        if (Pairings.Count > hadCount) PairingArrived?.Invoke(this, EventArgs.Empty);
        Agents.Clear();
        foreach (var a in _rt.Agents.Agents.OrderBy(a => a.IsRevoked).ThenBy(a => a.Name))
            Agents.Add(new AgentRow(a, _rt.Agents.IsConnected(a.Id), _rt.Agents.LastSeen(a.Id)));
        OnPropertyChanged(nameof(ConnectedAgent));
    }

    [RelayCommand]
    private void ApprovePairing(PairingItem? p)
    {
        if (p is null) return;
        try
        {
            var agent = _rt.Agents.ApprovePairing(p.Request.Id, p.Scopes(), _operator);
            Message = $"Paired '{agent.Name}' with scopes: {string.Join(", ", agent.Scopes)}. The token is delivered once to the requesting client.";
        }
        catch (InvalidOperationException ex) { Message = ex.Message; }
        Refresh();
    }

    [RelayCommand] private void RejectPairing(PairingItem? p) { if (p is not null) { _rt.Agents.RejectPairing(p.Request.Id, _operator); Refresh(); } }
    [RelayCommand] private void Revoke(AgentRow? a) { if (a is not null) { _rt.Agents.Revoke(a.Agent.Id, _operator); Refresh(); } }
}

public sealed partial class AuditViewModel(SqliteAuditWriter audit, IUiDispatcher ui) : ObservableObject
{
    public ObservableCollection<AuditEvent> Events { get; } = [];
    [ObservableProperty] private string? _message;

    [RelayCommand]
    public async Task Refresh()
    {
        var latest = await audit.ReadLatestAsync(500);
        ui.Post(() =>
        {
            Events.Clear();
            foreach (var e in latest.Reverse()) Events.Add(e);
        });
    }

    [RelayCommand]
    private async Task Verify()
    {
        var (valid, count, problem) = await audit.VerifyChainAsync();
        Message = valid ? $"Hash chain intact ({count} events). Tamper-evident, not tamper-proof against local administrators." : $"CHAIN BROKEN: {problem}";
    }

    public async Task ExportAsync(string jsonlPath)
    {
        await audit.ExportJsonlAsync(jsonlPath);
        var report = Path.ChangeExtension(jsonlPath, ".md");
        await audit.ExportChangeReportAsync(report);
        Message = $"Exported {jsonlPath} and {report} (redacted).";
    }
}
