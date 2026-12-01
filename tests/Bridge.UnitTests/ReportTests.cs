using Bridge.Core.Models;
using Bridge.Knowledge;
using Bridge.Tests.Shared;

namespace Bridge.UnitTests;

public class ReportTests : IDisposable
{
    private readonly TestRuntime _t = new();

    public void Dispose() => _t.Dispose();

    [Fact]
    public async Task Report_shows_what_ran_what_the_operator_decided_and_encodes_agent_text()
    {
        var (agent, _) = _t.PairAgent("Codex");
        var task = _t.Runtime.Tasks.Begin(agent, "Add <b>four</b> contacts", _t.Profile.Id, null, null);
        var d = _t.Runtime.Dispatcher;
        Task<ActionRecord> Submit(BrowserActionRequest r) => d.SubmitAsync(agent, r with { TabId = "tab-1", TaskId = task.Id }, "corr", CancellationToken.None);
        BrowserActionRequest Click(string intent) => new()
        {
            Type = ActionType.Click, Target = new ElementTarget { Name = "Delete record" }, Intent = intent, IdempotencyKey = Guid.NewGuid().ToString("N"),
        };

        var nav = await Submit(new BrowserActionRequest { Type = ActionType.Navigate, Url = "http://127.0.0.1:5199/contacts.html" });
        Assert.Equal(ActionState.Succeeded, nav.State);
        var approved = await Submit(Click("<script>alert(1)</script> remove the duplicate"));
        _t.Runtime.Approvals.Approve(approved.ApprovalId!, "operator-test", new ApprovalDecisionOptions());
        await d.WaitForExecutionAsync(approved.Id, TimeSpan.FromSeconds(5));
        var declined = await Submit(Click("remove another"));
        _t.Runtime.Approvals.Deny(declined.ApprovalId!, "operator-test", "keep that one");
        var q = _t.Runtime.Operator.Ask(agent, "Which customer?", MessageKind.Question, task.Id, null, ["Contoso", "Fabrikam"], null);
        _t.Runtime.Operator.Answer(q.Id, "Contoso", "operator-test");
        _t.Runtime.Tasks.Complete(agent, task.Id, "Added four contacts & removed one duplicate.");

        var data = new SessionReportStore(_t.Db).Load(task.Id, _t.Runtime.Agents.Agents, _t.Profiles.List(), _t.Clock.UtcNow, "operator-test")!;
        data = data with { AuditCheck = await _t.AuditStore.VerifyChainAsync() };

        Assert.Equal("Codex", data.AgentName);
        Assert.Equal(3, data.Actions.Count);
        var decisions = data.Actions.Select(a => SessionReport.Decide(a, a.ApprovalId is { } id ? data.Approvals[id] : null)).ToList();
        Assert.Equal([ReportDecision.AllowedByMode, ReportDecision.ApprovedByYou, ReportDecision.DeclinedByYou], decisions);
        Assert.Single(data.Questions);

        var html = SessionReport.RenderHtml(data, TimeZoneInfo.Utc);
        Assert.Contains("Add &lt;b&gt;four&lt;/b&gt; contacts", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("<b>four", html);
        Assert.Contains("You approved", html);
        Assert.Contains("You declined", html);
        Assert.Contains("keep that one", html);
        Assert.Contains("You answered: Contoso", html);
        Assert.Contains("Added four contacts &amp; removed one duplicate.", html);
        Assert.Contains("Written by the agent", html);
        Assert.Equal(1, html.Split("removed one duplicate").Length - 1); // summary shown once, not repeated as a message
        Assert.Contains("Audit log verified", html);
        Assert.Contains("Contoso", html);
        Assert.Contains("Nothing: no failed actions", html);
    }

    [Fact]
    public void Decisions_recognise_grants_leases_and_policy_blocks()
    {
        ActionRecord A(string? reason, ActionState state = ActionState.Succeeded) => new()
        {
            Id = "a", AgentId = "ag", AgentName = "x", ActionHash = "h", CorrelationId = "c", PolicyReason = reason, State = state,
            Request = new BrowserActionRequest { Type = ActionType.Fill },
        };
        Assert.Equal(ReportDecision.UnderYourGrant, SessionReport.Decide(A("Allowed by rule 'Form fields on this page (approval ap-1)' (typing)"), null));
        Assert.Equal(ReportDecision.UnderYourGrant, SessionReport.Decide(A("Allowed by rule 'Batch grant from approval ap-2' (typing)"), null));
        Assert.Equal(ReportDecision.AllowedByRule, SessionReport.Decide(A("Allowed by rule 'Fixture fields' (typing)"), null));
        Assert.Equal(ReportDecision.AllowedByLease, SessionReport.Decide(A("Unrestricted lease lease-1 (typing)"), null));
        Assert.Equal(ReportDecision.BlockedByPolicy, SessionReport.Decide(A("Read Only mode permits observation only", ActionState.Denied), null));
        Assert.Equal("Outcome unknown: check the page", SessionReport.Result(A(null, ActionState.OutcomeUnknown)));
    }
}
