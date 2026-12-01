using Bridge.Core.Api;
using Bridge.Core.Models;
using Bridge.Governance;
using Bridge.Tests.Shared;

namespace Bridge.UnitTests;

public class DispatcherTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;
    private readonly AgentTask _task;
    private ActionDispatcher D => _t.Runtime.Dispatcher;

    public DispatcherTests()
    {
        (_agent, _) = _t.PairAgent();
        _task = _t.Runtime.Tasks.Begin(_agent, "dispatcher test", _t.Profile.Id, null, null);
    }

    public void Dispose() => _t.Dispose();

    private BrowserActionRequest Click(string name, string? key = null) => new()
    {
        Type = ActionType.Click, TabId = "tab-1", TaskId = _task.Id, Target = new ElementTarget { Name = name }, IdempotencyKey = key,
    };

    private Task<ActionRecord> Submit(BrowserActionRequest r) => D.SubmitAsync(_agent, r, "corr-test", CancellationToken.None);

    [Fact]
    public async Task Safe_read_executes_without_approval()
    {
        var r = await Submit(new BrowserActionRequest { Type = ActionType.Screenshot, TabId = "tab-1" });
        Assert.Equal(ActionState.Succeeded, r.State);
    }

    [Fact]
    public async Task Delete_is_held_for_approval_then_executes_once_approved()
    {
        var r = await Submit(Click("Delete record"));
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        Assert.Empty(_t.Browser.Executed);
        Assert.True(_t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions()));
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
        Assert.Single(_t.Browser.Executed);
    }

    [Fact]
    public async Task Denied_approval_never_executes()
    {
        var r = await Submit(Click("Delete record"));
        _t.Runtime.Approvals.Deny(r.ApprovalId!, "op", "not today");
        Assert.Equal(ActionState.Denied, r.State);
        Assert.Equal(ErrorCodes.ApprovalDenied, r.ErrorCode);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Approval_expires_without_response_and_cannot_be_approved_later()
    {
        var r = await Submit(Click("Delete record"));
        _t.Clock.Advance(D.Settings.ApprovalTimeout + TimeSpan.FromSeconds(1));
        Assert.False(_t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions()));
        Assert.Equal(ActionState.Expired, r.State);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Approval_is_invalidated_when_page_changes_before_dispatch()
    {
        var r = await Submit(Click("Delete record"));
        _t.Browser.SimulateNavigation("tab-1");
        _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions());
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Failed, r.State);
        Assert.Equal(ErrorCodes.ApprovalInvalidated, r.ErrorCode);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Pending_approval_is_cancelled_as_soon_as_the_document_changes()
    {
        var r = await Submit(Click("Delete record"));
        _t.Browser.SimulateNavigation("tab-1");
        var gen = _t.Browser.GetTab("tab-1")!.DocumentGeneration;
        Assert.Equal(1, D.OnDocumentChanged("tab-1", gen));
        Assert.Equal(ActionState.Cancelled, r.State);
        Assert.False(_t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions()));
        Assert.Equal(0, D.OnDocumentChanged("tab-1", gen));
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Approval_is_invalidated_when_profile_switches()
    {
        var r = await Submit(Click("Delete record"));
        var other = _t.Profile with { Id = "p2" };
        _t.Profiles.Save(other);
        _t.Runtime.Governance.SetProfile(other, true, "op");
        Assert.Equal(ActionState.Cancelled, r.State);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Changed_proposal_requires_fresh_approval()
    {
        var first = await Submit(Click("Delete record") with { Intent = "delete A" });
        var changed = await Submit(Click("Delete record") with { Intent = "delete A", Target = new ElementTarget { Name = "Delete record", Index = 0 } });
        Assert.NotEqual(first.ApprovalId, changed.ApprovalId);
        Assert.Equal(ActionState.AwaitingApproval, changed.State);
        _t.Runtime.Approvals.Approve(first.ApprovalId!, "op", new ApprovalDecisionOptions());
        await D.WaitForExecutionAsync(first.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.AwaitingApproval, changed.State); // approving one does not approve the other
        Assert.Single(_t.Browser.Executed);
    }

    [Fact]
    public async Task Idempotent_resubmission_returns_same_action_and_executes_once()
    {
        var a = await Submit(Click("Save", "k-1"));
        var b = await Submit(Click("Save", "k-1"));
        Assert.Same(a, b);
        _t.Runtime.Approvals.Approve(a.ApprovalId!, "op", new ApprovalDecisionOptions());
        await D.WaitForExecutionAsync(a.Id, TimeSpan.FromSeconds(5));
        var c = await Submit(Click("Save", "k-1"));
        Assert.Same(a, c);
        Assert.Single(_t.Browser.Executed);
    }

    [Fact]
    public async Task Idempotency_key_reuse_with_different_payload_conflicts()
    {
        await Submit(Click("Save", "k-2"));
        var ex = await Assert.ThrowsAsync<BridgeException>(() => Submit(Click("Delete record", "k-2")));
        Assert.Equal(ErrorCodes.IdempotencyConflict, ex.Code);
    }

    [Fact]
    public async Task Parallel_submissions_with_same_key_execute_once()
    {
        var req = new BrowserActionRequest { Type = ActionType.Scroll, TabId = "tab-1", DeltaY = 100, IdempotencyKey = "par" };
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => Submit(req))));
        Assert.Single(results.Select(r => r.Id).Distinct());
        Assert.Single(_t.Browser.Executed);
    }

    [Fact]
    public async Task Stale_expected_generation_is_rejected_with_409_code()
    {
        var ex = await Assert.ThrowsAsync<BridgeException>(() => Submit(Click("Save") with { ExpectedDocumentGeneration = 99 }));
        Assert.Equal(ErrorCodes.StaleState, ex.Code);
        Assert.Equal(409, ex.HttpStatus);
    }

    [Fact]
    public async Task Stale_element_reference_is_rejected()
    {
        _t.Browser.SimulateNavigation("tab-1");
        var ex = await Assert.ThrowsAsync<BridgeException>(() => Submit(new BrowserActionRequest { Type = ActionType.Click, TabId = "tab-1", TaskId = _task.Id, Target = new ElementTarget { Ref = "g1:e1" } }));
        Assert.Equal(ErrorCodes.StaleElement, ex.Code);
    }

    [Fact]
    public async Task Audit_failure_fails_closed_for_mutations_but_not_observation()
    {
        _t.Audit.Fail = true;
        var nav = await Submit(new BrowserActionRequest { Type = ActionType.Navigate, TabId = "tab-1", TaskId = _task.Id, Url = "http://127.0.0.1:5199/contacts.html" });
        Assert.Equal(ActionState.Failed, nav.State);
        Assert.Equal(ErrorCodes.AuditUnavailable, nav.ErrorCode);
        var shot = await Submit(new BrowserActionRequest { Type = ActionType.Screenshot, TabId = "tab-1" });
        Assert.Equal(ActionState.Succeeded, shot.State);
        Assert.DoesNotContain(_t.Browser.Executed, e => e.Action.Type == ActionType.Navigate);
    }

    [Fact]
    public async Task Emergency_stop_cancels_pending_approvals_and_rejects_new_actions()
    {
        var pending = await Submit(Click("Delete record"));
        await D.EmergencyStopAsync("op");
        Assert.Equal(ActionState.Cancelled, pending.State);
        var after = await Submit(new BrowserActionRequest { Type = ActionType.Screenshot, TabId = "tab-1" });
        Assert.Equal(ActionState.Denied, after.State);
        Assert.Equal(ErrorCodes.EmergencyStop, after.ErrorCode);
        Assert.False(_t.Runtime.Approvals.Approve(pending.ApprovalId!, "op", new ApprovalDecisionOptions()));
        D.Resume("op");
        Assert.Equal(OperatingMode.Supervised, _t.Runtime.Governance.Mode);
    }

    [Fact]
    public async Task Emergency_stop_marks_in_flight_mutation_outcome_unknown()
    {
        _t.Browser.ExecutionGate = new TaskCompletionSource();
        var nav = Submit(new BrowserActionRequest { Type = ActionType.Navigate, TabId = "tab-1", TaskId = _task.Id, Url = "http://127.0.0.1:5199/contacts.html" });
        await _t.Browser.ExecutionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await D.EmergencyStopAsync("op");
        var r = D.Recent(10).First(a => a.Request.Type == ActionType.Navigate);
        Assert.Equal(ActionState.OutcomeUnknown, r.State);
        _t.Browser.ExecutionGate.TrySetResult();
        await nav;
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.OutcomeUnknown, r.State); // never silently upgraded to success
    }

    [Fact]
    public async Task Stop_racing_with_approval_never_dispatches_after_stop()
    {
        for (var i = 0; i < 25; i++)
        {
            if (_t.Runtime.Governance.EmergencyStopped) D.Resume("op");
            var r = await Submit(Click("Delete record") with { Intent = $"race {i}" });
            var countBefore = _t.Browser.Executed.Count;
            var approve = Task.Run(() => _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions()));
            var stop = Task.Run(() => D.EmergencyStopAsync("op"));
            await Task.WhenAll(approve, stop);
            await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
            var executed = _t.Browser.Executed.Count > countBefore;
            // Either it ran entirely before the stop (Succeeded / OutcomeUnknown) or never ran.
            if (executed) Assert.Contains(r.State, new[] { ActionState.Succeeded, ActionState.OutcomeUnknown });
            else Assert.Contains(r.State, new[] { ActionState.Cancelled, ActionState.Denied });
        }
    }

    [Fact]
    public async Task Batch_grant_is_bounded_by_count_and_exact_target()
    {
        var first = await Submit(Click("Save") with { Intent = "1" });
        _t.Runtime.Approvals.Approve(first.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Batch, BatchCount = 2 });
        await D.WaitForExecutionAsync(first.Id, TimeSpan.FromSeconds(5));
        var second = await Submit(Click("Save") with { Intent = "2" });
        var third = await Submit(Click("Save") with { Intent = "3" });
        var fourth = await Submit(Click("Save") with { Intent = "4" });
        Assert.Equal(ActionState.Succeeded, second.State);
        Assert.Equal(ActionState.Succeeded, third.State);
        Assert.Equal(ActionState.AwaitingApproval, fourth.State); // count exhausted
        var other = await Submit(Click("Delete record"));
        Assert.Equal(ActionState.AwaitingApproval, other.State); // no implicit widening to other controls
    }

    private BrowserActionRequest Fill(string label, string value) => new()
    {
        Type = ActionType.Fill, TabId = "tab-1", TaskId = _task.Id, Target = new ElementTarget { Label = label }, Value = value, Intent = label + value,
    };

    private async Task<ActionRecord> ApprovePage(ActionRecord r)
    {
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        Assert.True(_t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Page }));
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
        return r;
    }

    [Fact]
    public async Task Page_grant_covers_other_fields_on_the_page_but_not_secrets_or_clicks()
    {
        await ApprovePage(await Submit(Fill("Last name", "Hopper")));
        var other = await Submit(Fill("First name", "Grace"));
        Assert.Equal(ActionState.Succeeded, other.State); // another field, no prompt
        var secret = await Submit(Fill("Password", "hunter2"));
        Assert.Equal(ActionState.AwaitingApproval, secret.State); // credential fields are never covered
        var click = await Submit(Click("Save"));
        Assert.Equal(ActionState.AwaitingApproval, click.State); // clicks are never covered
    }

    [Fact]
    public async Task Page_grant_ends_when_the_page_changes()
    {
        await ApprovePage(await Submit(Fill("Last name", "Hopper")));
        _t.Browser.SimulateNavigation("tab-1");
        var after = await Submit(Fill("First name", "Grace"));
        Assert.Equal(ActionState.AwaitingApproval, after.State);
    }

    [Fact]
    public async Task Page_grant_ends_on_emergency_stop_and_expiry()
    {
        await ApprovePage(await Submit(Fill("Last name", "A")));
        await D.EmergencyStopAsync("op");
        D.Resume("op");
        Assert.Empty(_t.Runtime.Rules.Ephemeral);
        Assert.Equal(ActionState.AwaitingApproval, (await Submit(Fill("First name", "B"))).State);

        var task2 = _t.Runtime.Tasks.Begin(_agent, "second", _t.Profile.Id, null, null);
        var first = await Submit(Fill("Last name", "C") with { TaskId = task2.Id });
        await ApprovePage(first);
        _t.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(ActionState.AwaitingApproval, (await Submit(Fill("First name", "D") with { TaskId = task2.Id })).State);
    }

    [Fact]
    public async Task Page_grant_also_approves_matching_requests_already_waiting()
    {
        var first = await Submit(Fill("Last name", "Hopper"));
        var queued = await Submit(Fill("First name", "Grace"));
        var queuedSecret = await Submit(Fill("Password", "hunter2"));
        var queuedClick = await Submit(Click("Save"));
        Assert.Equal(ActionState.AwaitingApproval, queued.State);
        await ApprovePage(first);
        await D.WaitForExecutionAsync(queued.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, queued.State);
        Assert.Equal(ActionState.AwaitingApproval, queuedSecret.State);
        Assert.Equal(ActionState.AwaitingApproval, queuedClick.State);
    }

    [Fact]
    public void Page_grant_is_only_offered_for_non_sensitive_fill_and_select()
    {
        Assert.True(ActionDispatcher.CanGrantPage(ActionType.Fill, RiskLevel.Medium, sensitive: false));
        Assert.True(ActionDispatcher.CanGrantPage(ActionType.Select, RiskLevel.High, sensitive: false));
        Assert.False(ActionDispatcher.CanGrantPage(ActionType.Fill, RiskLevel.High, sensitive: true));
        Assert.False(ActionDispatcher.CanGrantPage(ActionType.Click, RiskLevel.Medium, sensitive: false));
        Assert.False(ActionDispatcher.CanGrantPage(ActionType.Fill, RiskLevel.Unknown, sensitive: false));
    }

    [Fact]
    public async Task Page_grant_on_a_click_approval_is_ignored()
    {
        var r = await Submit(Click("Save"));
        _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Page });
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Empty(_t.Runtime.Rules.Ephemeral);
        Assert.Equal(ActionState.AwaitingApproval, (await Submit(Fill("Last name", "x"))).State);
    }

    [Fact]
    public async Task Script_is_denied_in_supervised_and_no_alternate_route_exists()
    {
        var r = await Submit(new BrowserActionRequest { Type = ActionType.ExecuteScript, TabId = "tab-1", TaskId = _task.Id, Script = "document.title" });
        Assert.Equal(ActionState.Denied, r.State);
        Assert.Equal(ErrorCodes.PrivilegedCapability, r.ErrorCode);
        var cdp = await Submit(new BrowserActionRequest { Type = ActionType.Cdp, TabId = "tab-1", TaskId = _task.Id, CdpMethod = "Runtime.evaluate" });
        Assert.Equal(ActionState.Denied, cdp.State);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Discussion_does_not_execute_the_action()
    {
        var r = await Submit(Click("Delete record"));
        _t.Runtime.Approvals.StartDiscussion(r.ApprovalId!, "op");
        D.MarkDiscussing(r.Id);
        _t.Runtime.Operator.PostFromOperator("Why?", MessageKind.ApprovalDiscussion, _agent.Id, r.Id, r.Id);
        Assert.Equal(ActionState.Discussing, r.State);
        Assert.Empty(_t.Browser.Executed);
        Assert.True(_t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions()));
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
    }

    [Fact]
    public async Task Typed_confirmation_required_for_critical_delete_in_prod()
    {
        var prod = _t.Profile with { Id = "prod", Environment = EnvironmentKind.Prod };
        _t.Profiles.Save(prod);
        _t.Runtime.Governance.SetProfile(prod, true, "op");
        _t.Browser.ActiveProfileId = "prod";
        var task = _t.Runtime.Tasks.Begin(_agent, "prod", "prod", null, null);
        var r = await Submit(Click("Delete record") with { TaskId = task.Id });
        var approval = _t.Runtime.Approvals.Get(r.ApprovalId!)!;
        Assert.Equal(RiskLevel.Critical, approval.Risk);
        Assert.True(approval.RequireTypedConfirmation);
        Assert.Throws<InvalidOperationException>(() => _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions()));
        Assert.True(_t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions { TypedConfirmation = "DELETE" }));
    }

    [Fact]
    public async Task Unrestricted_lease_lets_agent_delete_and_run_script_then_revocation_restores_gates()
    {
        var lease = _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = _agent, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        var del = await Submit(Click("Delete record"));
        Assert.Equal(ActionState.Succeeded, del.State);
        var js = await Submit(new BrowserActionRequest { Type = ActionType.ExecuteScript, TabId = "tab-1", TaskId = _task.Id, Script = "1+1" });
        Assert.Equal(ActionState.Succeeded, js.State);
        _t.Runtime.Leases.Revoke(l => l.Id == lease.Id, "restore", "op");
        var again = await Submit(Click("Delete record") with { Intent = "again" });
        Assert.Equal(ActionState.AwaitingApproval, again.State);
    }

    [Fact]
    public async Task Validation_rejects_fields_not_belonging_to_the_type()
    {
        var ex = await Assert.ThrowsAsync<BridgeException>(() => Submit(Click("Save") with { Script = "alert(1)" }));
        Assert.Equal(ErrorCodes.InvalidRequest, ex.Code);
        await Assert.ThrowsAsync<BridgeException>(() => Submit(new BrowserActionRequest { Type = ActionType.Navigate, TabId = "tab-1" }));
        await Assert.ThrowsAsync<BridgeException>(() => Submit(new BrowserActionRequest { TabId = "tab-1" }));
    }
}
