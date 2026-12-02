using Bridge.Core.Api;
using Bridge.Core.Models;
using Bridge.Governance;
using Bridge.Tests.Shared;

namespace Bridge.UnitTests;

/// <summary>choose (custom dropdowns): rated and granted like fill/select.</summary>
public class ChooseTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;
    private readonly AgentTask _task;
    private ActionDispatcher D => _t.Runtime.Dispatcher;

    public ChooseTests()
    {
        (_agent, _) = _t.PairAgent();
        _task = _t.Runtime.Tasks.Begin(_agent, "choose test", _t.Profile.Id, null, null);
    }

    public void Dispose() => _t.Dispose();

    private Task<ActionRecord> Choose(string target, string value, string type = "choose") =>
        D.SubmitAsync(_agent, new BrowserActionRequest
        {
            Type = type == "fill" ? ActionType.Fill : ActionType.Choose, TabId = "tab-1", TaskId = _task.Id,
            Target = new ElementTarget { Name = target }, Value = value, IdempotencyKey = Guid.NewGuid().ToString("N"),
        }, "corr", CancellationToken.None);

    [Fact]
    public async Task Choose_is_medium_risk_asks_in_supervised_and_runs_in_trusted()
    {
        var r = await Choose("Last name", "Smith");
        Assert.Equal((RiskLevel.Medium, ActionState.AwaitingApproval), (r.Risk, r.State));
        var card = _t.Runtime.Approvals.Get(r.ApprovalId!)!;
        Assert.StartsWith("Choose \"Smith\" in", card.ActionSummary);
        Assert.Equal("Smith", card.ProposedValue);
        D.Cancel(_agent, r.Id, "test");

        _t.Runtime.Governance.SetMode(OperatingMode.Trusted, "op");
        var trusted = await Choose("Last name", "Smith");
        await D.WaitForExecutionAsync(trusted.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, trusted.State);
    }

    [Fact]
    public async Task Choose_on_a_secret_field_is_high_and_read_only_refuses_it()
    {
        Assert.Equal(RiskLevel.High, (await Choose("Password", "x")).Risk);
        _t.Runtime.Governance.SetMode(OperatingMode.ReadOnly, "op");
        Assert.Equal(ActionState.Denied, (await Choose("Last name", "Smith")).State);
    }

    [Fact]
    public async Task The_page_grant_for_form_fields_also_covers_choose()
    {
        var fill = await Choose("Last name", "Smith", "fill");
        Assert.True(ActionDispatcher.CanGrantPage(ActionType.Choose, RiskLevel.Medium, sensitive: false));
        _t.Runtime.Approvals.Approve(fill.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Page });
        await D.WaitForExecutionAsync(fill.Id, TimeSpan.FromSeconds(5));
        var choose = await Choose("First name", "Ada");
        await D.WaitForExecutionAsync(choose.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, choose.State);
    }

    [Fact]
    public void Validator_requires_an_element_target_and_the_option_text()
    {
        Assert.Throws<BridgeException>(() => ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Choose, Target = new ElementTarget { Name = "Country" } }));
        Assert.Throws<BridgeException>(() => ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Choose, Target = new ElementTarget { X = 1, Y = 2 }, Value = "NZ" }));
        Assert.Throws<BridgeException>(() => ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Choose, Target = new ElementTarget { Name = "Country" }, Value = "NZ", Values = ["NZ"] }));
        ActionValidator.Validate(new BrowserActionRequest { Type = ActionType.Choose, Target = new ElementTarget { Name = "Country" }, Value = "New Zealand" });
    }
}
