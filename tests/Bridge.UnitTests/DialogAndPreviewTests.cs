using Bridge.Core.Api;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using Bridge.Tests.Shared;

namespace Bridge.UnitTests;

/// <summary>Page dialogs (alert / confirm / prompt / leave page) as governed actions, and the approval card's preview.</summary>
public class DialogAndPreviewTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;
    private readonly AgentTask _task;
    private ActionDispatcher D => _t.Runtime.Dispatcher;

    public DialogAndPreviewTests()
    {
        (_agent, _) = _t.PairAgent();
        _task = _t.Runtime.Tasks.Begin(_agent, "dialog test", _t.Profile.Id, null, null);
    }

    public void Dispose() => _t.Dispose();

    private Task<ActionRecord> Answer(bool accept, string? text = null) =>
        D.SubmitAsync(_agent, new BrowserActionRequest
        {
            Type = ActionType.Dialog, TabId = "tab-1", TaskId = _task.Id, Accept = accept, Value = text, IdempotencyKey = Guid.NewGuid().ToString("N"),
        }, "corr", CancellationToken.None);

    private Task<ActionRecord> Click(string name) =>
        D.SubmitAsync(_agent, new BrowserActionRequest { Type = ActionType.Click, TabId = "tab-1", TaskId = _task.Id, Target = new ElementTarget { Name = name } },
            "corr", CancellationToken.None);

    [Fact]
    public async Task While_a_dialog_is_open_other_actions_are_refused_and_nothing_runs()
    {
        _t.Browser.OpenDialog("tab-1", DialogKinds.Alert, "Session expires soon");
        var ex = await Assert.ThrowsAsync<BridgeException>(() => Click("Save"));
        Assert.Equal(ErrorCodes.DialogOpen, ex.Code);
        Assert.Equal(409, ex.HttpStatus);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Dismissing_and_closing_an_alert_are_low_risk_and_allowed_in_read_only()
    {
        _t.Runtime.Governance.SetMode(OperatingMode.ReadOnly, "op");
        _t.Browser.OpenDialog("tab-1", DialogKinds.Confirm, "Delete everything?");
        var dismiss = await Answer(false);
        await D.WaitForExecutionAsync(dismiss.Id, TimeSpan.FromSeconds(5));
        Assert.Equal((RiskLevel.Low, ActionState.Succeeded), (dismiss.Risk, dismiss.State));

        _t.Browser.OpenDialog("tab-1", DialogKinds.Alert, "Saved.");
        var ok = await Answer(true);
        await D.WaitForExecutionAsync(ok.Id, TimeSpan.FromSeconds(5));
        Assert.Equal((RiskLevel.Low, ActionState.Succeeded), (ok.Risk, ok.State));
        Assert.Equal(2, _t.Browser.DialogAnswers.Count);
    }

    [Fact]
    public async Task Confirming_a_destructive_question_is_high_risk_and_waits_for_the_operator()
    {
        _t.Runtime.Governance.SetMode(OperatingMode.Trusted, "op");
        var d = _t.Browser.OpenDialog("tab-1", DialogKinds.Confirm, "Delete the draft \"Quarterly plan\" permanently?");
        var r = await Answer(true);
        Assert.Equal(RiskLevel.High, r.Risk);
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        Assert.Empty(_t.Browser.DialogAnswers);
        var card = _t.Runtime.Approvals.Get(r.ApprovalId!)!;
        Assert.Contains("Delete the draft", card.ActionSummary);
        Assert.Equal("OK", card.ProposedValue);

        _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions());
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
        Assert.Contains(_t.Browser.DialogAnswers, a => a.DialogId == d.Id && a.Accept);
    }

    [Fact]
    public async Task Other_confirms_are_medium_leaving_a_page_is_medium_and_trusted_mode_allows_them()
    {
        _t.Browser.OpenDialog("tab-1", DialogKinds.BeforeUnload, "Leave this page?");
        var leave = await Answer(true);
        Assert.Equal((RiskLevel.Medium, ActionState.AwaitingApproval), (leave.Risk, leave.State));
        D.Cancel(_agent, leave.Id, "test");

        _t.Runtime.Governance.SetMode(OperatingMode.Trusted, "op");
        _t.Browser.OpenDialog("tab-1", DialogKinds.Prompt, "New name for the draft:", "Quarterly plan");
        var rename = await Answer(true, "Q3 plan");
        await D.WaitForExecutionAsync(rename.Id, TimeSpan.FromSeconds(5));
        Assert.Equal((RiskLevel.Medium, ActionState.Succeeded), (rename.Risk, rename.State));
        Assert.Contains(_t.Browser.DialogAnswers, a => a.Accept && a.Text == "Q3 plan");
    }

    [Fact]
    public async Task An_approved_answer_never_applies_to_a_different_dialog()
    {
        _t.Browser.OpenDialog("tab-1", DialogKinds.Confirm, "Archive this project?");
        var r = await Answer(true);
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        // The operator answers it themselves, and the page then asks something else.
        _t.Browser.Tab("tab-1").Dialog = null;
        _t.Browser.OpenDialog("tab-1", DialogKinds.Confirm, "Delete all projects?");
        _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions());
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Failed, r.State);
        Assert.Equal(ErrorCodes.ApprovalInvalidated, r.ErrorCode);
        Assert.Empty(_t.Browser.DialogAnswers);
    }

    [Fact]
    public async Task Dialog_answers_are_never_widened_by_a_task_grant()
    {
        _t.Browser.OpenDialog("tab-1", DialogKinds.Confirm, "Publish the page?");
        var first = await Answer(true);
        _t.Runtime.Approvals.Approve(first.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Task });
        await D.WaitForExecutionAsync(first.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, first.State);
        _t.Browser.OpenDialog("tab-1", DialogKinds.Confirm, "Publish the page?");
        Assert.Equal(ActionState.AwaitingApproval, (await Answer(true)).State);
    }

    [Fact]
    public async Task Answering_with_no_dialog_open_is_not_found_and_the_validator_checks_fields()
    {
        Assert.Equal(ErrorCodes.NotFound, (await Assert.ThrowsAsync<BridgeException>(() => Answer(true))).Code);
        Assert.Throws<BridgeException>(() => ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Dialog }));
        Assert.Throws<BridgeException>(() => ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Dialog, Accept = false, Value = "x" }));
        Assert.Throws<BridgeException>(() => ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Dialog, Accept = true, Target = new ElementTarget { Name = "OK" } }));
        ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Dialog, Accept = true, Value = "answer" });
        var a = new BrowserActionRequest { Type = ActionType.Dialog, Accept = true };
        Assert.NotEqual(ActionHasher.Hash(a), ActionHasher.Hash(a with { Accept = false }));
    }

    [Fact]
    public async Task Approval_cards_get_a_preview_that_is_never_stored_or_sent()
    {
        var r = await Click("Delete record");
        var card = _t.Runtime.Approvals.Get(r.ApprovalId!)!;
        for (var i = 0; i < 50 && card.Preview is null; i++) await Task.Delay(20);
        Assert.NotNull(card.Preview);
        Assert.Equal("Delete record", Assert.Single(card.Preview!.Boxes).Label);
        Assert.DoesNotContain("Preview", BridgeJson.Serialize(card));
        Assert.DoesNotContain("iVBO", BridgeJson.Serialize(card)); // no PNG bytes in the stored JSON
    }
}
