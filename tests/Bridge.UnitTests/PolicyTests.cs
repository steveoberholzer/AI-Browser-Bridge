using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using Bridge.Tests.Shared;

namespace Bridge.UnitTests;

public class PolicyTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;
    private readonly AgentTask _task;

    public PolicyTests()
    {
        (_agent, _) = _t.PairAgent();
        _task = _t.Runtime.Tasks.Begin(_agent, "unit test", _t.Profile.Id, null, null);
    }

    public void Dispose() => _t.Dispose();

    private PolicyContext Ctx(ActionType type, ElementInfo? el = null, string? url = null, OperatingMode? mode = null, bool stopped = false,
        AgentTask? task = null, bool noTask = false, BrowserProfile? profile = null, bool confirmed = true, string? origin = null) => new()
    {
        Agent = _agent, Task = noTask ? null : task ?? _task, Type = type,
        Action = new BrowserActionRequest { Type = type, Url = url, Key = type == ActionType.Key ? "Enter" : null },
        Profile = profile ?? _t.Profile, ProfileConfirmed = confirmed, Tab = _t.Browser.GetTab("tab-1"), Element = el,
        TargetOrigin = origin ?? (url is not null ? OriginUtil.GetOrigin(url) : "http://127.0.0.1:5199"), Mode = mode ?? OperatingMode.Supervised,
        EmergencyStopped = stopped,
    };

    private static ElementInfo Button(string name) => new() { Ref = "g1:e1", Tag = "button", Role = "button", Name = name };

    [Fact]
    public void Closing_a_tab_is_low_risk_only_when_an_agent_or_the_page_opened_it()
    {
        var operatorTab = Ctx(ActionType.Close);
        var d = _t.Runtime.Policy.Evaluate(operatorTab);
        Assert.Equal(RiskLevel.Medium, d.Risk);
        Assert.Equal(PolicyEffect.RequireApproval, d.Effect);

        foreach (var opener in new[] { TabOpeners.Agent, TabOpeners.Page })
        {
            var agentTab = operatorTab with { Tab = operatorTab.Tab! with { OpenedBy = opener } };
            Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(agentTab).Effect);
            Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(agentTab with { Mode = OperatingMode.ReadOnly }).Effect);
        }
        Assert.Equal(PolicyEffect.Deny, _t.Runtime.Policy.Evaluate(operatorTab with { Mode = OperatingMode.ReadOnly }).Effect);
        Assert.Equal(PolicyEffect.Deny, _t.Runtime.Policy.Evaluate(operatorTab with { Tab = operatorTab.Tab! with { OpenedBy = TabOpeners.Agent }, Task = null }).Effect);
    }

    [Fact]
    public void Emergency_stop_beats_everything_including_leases()
    {
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = _agent, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Screenshot, stopped: true));
        Assert.Equal(PolicyEffect.Deny, d.Effect);
        Assert.Equal(ErrorCodes.EmergencyStop, d.ErrorCode);
    }

    [Fact]
    public void Hard_restriction_beats_unrestricted_lease()
    {
        _t.Runtime.Leases.Restrictions = new HardRestrictions { ProhibitedActionTypes = [ActionType.Cdp] };
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = _agent, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Cdp));
        Assert.Equal(ErrorCodes.HardRestriction, d.ErrorCode);
    }

    [Fact]
    public void Lease_allows_privileged_script_but_not_out_of_scope_origin()
    {
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = _agent, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(Ctx(ActionType.ExecuteScript)).Effect);
        var outside = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Navigate, url: "https://evil.example/"));
        Assert.Equal(ErrorCodes.OriginNotAllowed, outside.ErrorCode); // scope check precedes lease
    }

    [Fact]
    public void Lease_for_other_agent_does_not_apply()
    {
        var (other, _) = _t.PairAgent("other");
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = other, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.ExecuteScript));
        Assert.Equal(ErrorCodes.PrivilegedCapability, d.ErrorCode);
    }

    [Fact]
    public void Explicit_deny_beats_allow_rule()
    {
        _t.Runtime.Rules.SavePersistent(new PolicyRule { Id = "allow-save", Name = "allow save", Effect = PolicyEffect.Allow, TargetNamePattern = "^Save$", MaxRisk = RiskLevel.Medium }, "op");
        _t.Runtime.Rules.SavePersistent(new PolicyRule { Id = "deny-save", Name = "deny save", Effect = PolicyEffect.Deny, TargetNamePattern = "Save" }, "op");
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Save")));
        Assert.Equal(PolicyEffect.Deny, d.Effect);
        Assert.Equal("deny-save", d.MatchedRuleId);
    }

    [Fact]
    public void Allow_rule_permits_medium_but_never_unknown()
    {
        _t.Runtime.Rules.SavePersistent(new PolicyRule { Id = "allow-any", Name = "allow clicks", Effect = PolicyEffect.Allow, ActionTypes = [ActionType.Click], MaxRisk = RiskLevel.Medium }, "op");
        Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Save"))).Effect);
        var unknown = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, new ElementInfo { Ref = "x", Tag = "div", Role = "button", Name = "Frobnicate" }));
        Assert.Equal(RiskLevel.Unknown, unknown.Risk);
        Assert.Equal(PolicyEffect.RequireApproval, unknown.Effect);
    }

    [Fact]
    public void Allow_rule_without_explicit_type_cannot_allow_script()
    {
        _t.Runtime.Rules.SavePersistent(new PolicyRule { Id = "broad", Name = "broad", Effect = PolicyEffect.Allow, MaxRisk = RiskLevel.Critical - 1 }, "op");
        Assert.Equal(ErrorCodes.PrivilegedCapability, _t.Runtime.Policy.Evaluate(Ctx(ActionType.ExecuteScript)).ErrorCode);
    }

    [Fact]
    public void Unknown_risk_requires_approval_and_supervised_is_default()
    {
        Assert.Equal(OperatingMode.Supervised, _t.Runtime.Governance.Mode);
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, null));
        Assert.Equal(RiskLevel.Unknown, d.Risk);
        Assert.Equal(PolicyEffect.RequireApproval, d.Effect);
    }

    [Theory]
    [InlineData("Delete record", RiskLevel.High)]
    [InlineData("Remove user", RiskLevel.High)]
    [InlineData("Deploy to production", RiskLevel.High)]
    [InlineData("Save", RiskLevel.Medium)]
    [InlineData("Frobnicate", RiskLevel.Unknown)]
    public void Click_risk_uses_resolved_element_name(string name, RiskLevel expected)
    {
        var (risk, _) = RiskClassifier.Classify(Ctx(ActionType.Click, Button(name)));
        Assert.Equal(expected, risk);
    }

    [Fact]
    public void Page_risk_hint_can_raise_but_not_lower()
    {
        var lowered = Button("Delete record") with { RiskHint = "safe" };
        Assert.Equal(RiskLevel.High, RiskClassifier.Classify(Ctx(ActionType.Click, lowered)).Item1);
        var raised = new ElementInfo { Ref = "x", Tag = "a", Href = "http://127.0.0.1:5199/x", Name = "Open", RiskHint = "critical" };
        Assert.Equal(RiskLevel.Critical, RiskClassifier.Classify(Ctx(ActionType.Click, raised)).Item1);
    }

    [Fact]
    public void Get_navigation_to_action_like_url_is_high_risk()
    {
        var (risk, reason) = RiskClassifier.Classify(Ctx(ActionType.Navigate, url: "http://127.0.0.1:5199/contacts/delete?id=3"));
        Assert.Equal(RiskLevel.High, risk);
        Assert.Contains("GET", reason);
    }

    [Fact]
    public void Production_raises_medium_to_high()
    {
        var prod = _t.Profile with { Environment = EnvironmentKind.Prod };
        Assert.Equal(RiskLevel.High, RiskClassifier.Classify(Ctx(ActionType.Click, Button("Save"), profile: prod)).Item1);
        Assert.Equal(RiskLevel.Critical, RiskClassifier.Classify(Ctx(ActionType.Click, Button("Delete"), profile: prod)).Item1);
    }

    [Fact]
    public void Read_only_allows_observation_and_safe_navigation_only()
    {
        Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Screenshot, mode: OperatingMode.ReadOnly)).Effect);
        Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Navigate, url: "http://127.0.0.1:5199/contacts.html", mode: OperatingMode.ReadOnly)).Effect);
        var fill = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Fill, Button("x") with { Tag = "input" }, mode: OperatingMode.ReadOnly));
        Assert.Equal(ErrorCodes.ModeDenied, fill.ErrorCode);
    }

    [Fact]
    public void Trusted_allows_medium_but_gates_destructive()
    {
        Assert.Equal(PolicyEffect.Allow, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Save"), mode: OperatingMode.Trusted)).Effect);
        Assert.Equal(PolicyEffect.RequireApproval, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Delete record"), mode: OperatingMode.Trusted)).Effect);
    }

    [Fact]
    public void Mutating_actions_require_an_active_task_owned_by_the_agent()
    {
        Assert.Equal(ErrorCodes.TaskRequired, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Save"), noTask: true)).ErrorCode);
        var (other, _) = _t.PairAgent("other");
        var otherTask = _t.Runtime.Tasks.Begin(other, "theirs", _t.Profile.Id, null, null);
        Assert.Equal(ErrorCodes.OutOfScope, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Save"), task: otherTask)).ErrorCode);
    }

    [Fact]
    public void Unconfirmed_profile_blocks_everything()
    {
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Screenshot, confirmed: false));
        Assert.Equal(ErrorCodes.ProfileNotConfirmed, d.ErrorCode);
    }

    [Fact]
    public void Non_web_schemes_are_prohibited()
    {
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Navigate, url: "file:///C:/Windows/win.ini", origin: "file:"));
        Assert.Equal(PolicyEffect.Deny, d.Effect);
        Assert.Equal(RiskLevel.Prohibited, d.Risk);
    }

    [Fact]
    public void Open_profile_lets_agents_navigate_anywhere_but_org_restrictions_still_apply()
    {
        var open = _t.Profile with { AllowedOrigins = [AnyOrigin.Https, AnyOrigin.Http] }; // same id: the test tab belongs to it
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Navigate, url: "https://www.example.org/docs", profile: open));
        Assert.Equal(PolicyEffect.Allow, d.Effect);
        Assert.Equal(PolicyEffect.Deny, _t.Runtime.Policy.Evaluate(Ctx(ActionType.Navigate, url: "file:///c:/windows/win.ini", profile: open)).Effect);
        _t.Runtime.Leases.Restrictions = new HardRestrictions { ProhibitedOriginPatterns = ["https://*.bank.example"] };
        var blocked = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Navigate, url: "https://www.bank.example/", profile: open));
        Assert.Equal(ErrorCodes.HardRestriction, blocked.ErrorCode);
    }

    [Fact]
    public void Evaluation_trail_records_the_documented_order()
    {
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, Button("Save")));
        var steps = d.Trail.Select(s => s[0]).Where(char.IsDigit).ToList();
        Assert.Equal(steps.OrderBy(x => x).ToList(), steps);
        Assert.StartsWith("1", d.Trail[0]);
    }

    [Fact]
    public void Operator_classification_rule_assigns_risk_for_known_controls()
    {
        _t.Runtime.Rules.SavePersistent(new PolicyRule { Id = "classify", Name = "Frobnicate is low", Effect = PolicyEffect.RequireApproval, TargetNamePattern = "^Frobnicate$", AssignRisk = RiskLevel.Low }, "op");
        var d = _t.Runtime.Policy.Evaluate(Ctx(ActionType.Click, new ElementInfo { Ref = "x", Tag = "div", Role = "button", Name = "Frobnicate" }));
        Assert.Equal(RiskLevel.Low, d.Risk);
        Assert.Equal(PolicyEffect.RequireApproval, d.Effect); // RequireApproval effect still forces a prompt
    }
}

public class LeaseTests : IDisposable
{
    private readonly TestRuntime _t = new();
    public void Dispose() => _t.Dispose();

    [Fact]
    public void Lease_expires_on_monotonic_clock_even_if_wall_clock_moves_back()
    {
        var (agent, _) = _t.PairAgent();
        var lease = _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true, Duration = TimeSpan.FromMinutes(15) }, "op");
        Assert.True(_t.Runtime.Leases.IsValid(lease));
        _t.Clock.Advance(TimeSpan.FromMinutes(14));
        _t.Clock.SetWallClock(_t.Clock.UtcNow - TimeSpan.FromHours(5)); // wall clock rollback must not extend lease
        Assert.True(_t.Runtime.Leases.IsValid(lease));
        _t.Clock.Advance(TimeSpan.FromMinutes(1.01));
        Assert.False(_t.Runtime.Leases.IsValid(lease));
        Assert.Empty(_t.Runtime.Leases.Active);
    }

    [Fact]
    public void Grant_requires_acknowledgement_and_typed_confirmation_for_prod_or_global()
    {
        var (agent, _) = _t.PairAgent();
        Assert.Throws<InvalidOperationException>(() => _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id] }, "op"));
        Assert.Throws<InvalidOperationException>(() => _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, Global = true, Acknowledged = true }, "op"));
        var ok = _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, Global = true, Acknowledged = true, TypedConfirmation = "UNRESTRICTED" }, "op");
        Assert.True(ok.Global);
        var prod = _t.Profile with { Id = "prod", Environment = EnvironmentKind.Prod };
        _t.Profiles.Save(prod);
        Assert.Throws<InvalidOperationException>(() => _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = ["prod"], Acknowledged = true }, "op"));
    }

    [Fact]
    public void Task_lease_revoked_when_task_completes_and_agent_revocation_revokes()
    {
        var (agent, _) = _t.PairAgent();
        var task = _t.Runtime.Tasks.Begin(agent, "x", _t.Profile.Id, null, null);
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true, DurationKind = LeaseDuration.Task, TaskId = task.Id }, "op");
        Assert.Single(_t.Runtime.Leases.Active);
        _t.Runtime.Tasks.Complete(agent, task.Id, "done");
        Assert.Empty(_t.Runtime.Leases.Active);

        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true, DurationKind = LeaseDuration.Session }, "op");
        _t.Runtime.Agents.Revoke(agent.Id, "op");
        Assert.Empty(_t.Runtime.Leases.Active);
    }

    [Fact]
    public void Idle_agent_keeps_its_lease_for_the_full_duration()
    {
        // The CLI is stateless: an agent thinking, or waiting while the operator is away from the RDP session,
        // makes no calls for minutes. That must not end a lease the operator granted for 15 minutes.
        var (agent, token) = _t.PairAgent();
        _t.Runtime.Agents.Authenticate(token);
        var lease = _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true, Duration = TimeSpan.FromMinutes(15) }, "op");
        _t.Clock.Advance(TimeSpan.FromMinutes(10));
        _t.Runtime.Tick();
        Assert.False(_t.Runtime.Agents.IsConnected(agent.Id));
        Assert.True(_t.Runtime.Leases.IsValid(lease));
        _t.Runtime.Agents.Authenticate(token); // comes back
        Assert.True(_t.Runtime.Leases.IsValid(lease));
        _t.Clock.Advance(TimeSpan.FromMinutes(5.01));
        Assert.False(_t.Runtime.Leases.IsValid(lease));
    }

    [Fact]
    public void Extend_adds_time_to_timed_leases_only()
    {
        var (agent, _) = _t.PairAgent();
        var timed = _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true, Duration = TimeSpan.FromMinutes(15) }, "op");
        var session = _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true, DurationKind = LeaseDuration.Session }, "op");
        _t.Clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(1, _t.Runtime.Leases.Extend(_ => true, TimeSpan.FromMinutes(1), "op"));
        Assert.Equal(1, _t.Runtime.Leases.Extend(_ => true, TimeSpan.FromMinutes(1), "op"));
        Assert.Equal(TimeSpan.FromMinutes(3), _t.Runtime.Leases.Remaining(timed));
        Assert.Null(session.ExpiresAtMonotonic);
        Assert.Throws<ArgumentOutOfRangeException>(() => _t.Runtime.Leases.Extend(_ => true, TimeSpan.FromMinutes(-5), "op"));
        _t.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.False(_t.Runtime.Leases.IsValid(timed));
        Assert.Equal(0, _t.Runtime.Leases.Extend(l => l.Id == timed.Id, TimeSpan.FromMinutes(1), "op")); // an ended lease can't be revived
    }

    [Fact]
    public void Open_profile_allows_any_web_origin_and_the_lease_covers_it()
    {
        var (agent, _) = _t.PairAgent();
        var open = _t.Profile with { AllowedOrigins = [AnyOrigin.Https, AnyOrigin.Http] }; // same id: the test tab belongs to it
        _t.Profiles.Save(open);
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [open.Id], Acknowledged = true }, "op");
        foreach (var origin in new[] { "https://www.example.org", "http://intranet:8080", "https://a.b.c.contoso.com" })
            Assert.NotNull(_t.Runtime.Leases.FindCovering(agent.Id, open.Id, "tab-1", origin, null, out _));
    }

    [Fact]
    public void Lease_honours_every_risk_level_including_critical()
    {
        // Unknown environment: risks are raised, and the operator's lease must still win.
        using var t = new TestRuntime(EnvironmentKind.Unknown);
        var (agent, _) = t.PairAgent();
        var task = t.Runtime.Tasks.Begin(agent, "label everything", t.Profile.Id, null, null);
        t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [t.Profile.Id], Acknowledged = true, TypedConfirmation = "UNRESTRICTED" }, "op");
        PolicyContext C(ActionType type, ElementInfo? el = null, string? origin = "http://127.0.0.1:5199") => new()
        {
            Agent = agent, Task = task, Type = type, Action = new BrowserActionRequest { Type = type, Script = type == ActionType.ExecuteScript ? "1" : null },
            Profile = t.Profile, ProfileConfirmed = true, Tab = t.Browser.GetTab("tab-1"), Element = el, TargetOrigin = origin, Mode = OperatingMode.Supervised,
        };
        var critical = new[]
        {
            C(ActionType.ExecuteScript),
            C(ActionType.Click, new ElementInfo { Ref = "x", Tag = "button", Role = "button", Name = "Delete label" }),
            C(ActionType.Click, new ElementInfo { Ref = "x", Tag = "div", Role = "generic", Name = "weird control" }), // Unknown risk
            C(ActionType.Fill, new ElementInfo { Ref = "x", Tag = "input", Name = "Label" }),
            C(ActionType.Click, new ElementInfo { Ref = "x", Tag = "button", Name = "Apply label" }, origin: "about:"), // page without a web origin
            C(ActionType.Click, new ElementInfo { Ref = "x", Tag = "button", Name = "Apply label" }, origin: null),
        };
        foreach (var ctx in critical)
        {
            var d = t.Runtime.Policy.Evaluate(ctx);
            Assert.True(d.Effect == PolicyEffect.Allow, $"{ctx.Type} {ctx.Element?.Name} @ {ctx.TargetOrigin}: {d.Effect} {d.Reason}");
            Assert.NotNull(d.LeaseId);
        }
        Assert.Contains(t.Runtime.Policy.Evaluate(critical[0]).Risk, new[] { RiskLevel.Critical });
        // Org restrictions and non-web schemes still win over a lease.
        Assert.Equal(PolicyEffect.Deny, t.Runtime.Policy.Evaluate(C(ActionType.Navigate) with { Action = new BrowserActionRequest { Type = ActionType.Navigate, Url = "file:///c:/x" }, TargetOrigin = "file:" }).Effect);
    }

    [Fact]
    public void All_agents_lease_covers_every_paired_agent_and_global_covers_later_profiles()
    {
        var (a, _) = _t.PairAgent("claude-cli");
        var (b, _) = _t.PairAgent("claude-mcp");
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = a, AllAgents = true, Global = true, Acknowledged = true, TypedConfirmation = "UNRESTRICTED" }, "op");
        Assert.NotNull(_t.Runtime.Leases.FindCovering(a.Id, _t.Profile.Id, "tab-1", "http://127.0.0.1:5199", null, out _));
        Assert.NotNull(_t.Runtime.Leases.FindCovering(b.Id, _t.Profile.Id, "tab-1", "http://127.0.0.1:5199", null, out _));
        Assert.NotNull(_t.Runtime.Leases.FindCovering(b.Id, "profile-created-later", "tab-9", "https://x.example", null, out _));
        // A revoked agent is still refused: policy step 1 comes before the lease.
        _t.Runtime.Agents.Revoke(b.Id, "op");
        Assert.Single(_t.Runtime.Leases.Active); // revoking one agent doesn't end an all-agents lease
    }

    [Fact]
    public void A_prompt_during_a_lease_says_why_the_lease_did_not_apply()
    {
        var (other, _) = _t.PairAgent("codex");
        var (me, _) = _t.PairAgent("claude");
        var task = _t.Runtime.Tasks.Begin(me, "x", _t.Profile.Id, null, null);
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = other, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        var d = _t.Runtime.Policy.Evaluate(new PolicyContext
        {
            Agent = me, Task = task, Type = ActionType.Click, Action = new BrowserActionRequest { Type = ActionType.Click },
            Profile = _t.Profile, ProfileConfirmed = true, Tab = _t.Browser.GetTab("tab-1"), TargetOrigin = "http://127.0.0.1:5199",
            Element = new ElementInfo { Ref = "x", Tag = "button", Name = "Delete" }, Mode = OperatingMode.Supervised,
        });
        Assert.Equal(PolicyEffect.RequireApproval, d.Effect);
        Assert.Contains("granted to agent 'codex'", d.Reason);
    }

    [Fact]
    public void Profile_switch_revokes_non_global_leases_and_resets_trusted()
    {
        var (agent, _) = _t.PairAgent();
        _t.Runtime.Governance.SetMode(OperatingMode.Trusted, "op");
        _t.Runtime.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = [_t.Profile.Id], Acknowledged = true }, "op");
        var other = _t.Profile with { Id = "other" };
        _t.Profiles.Save(other);
        _t.Runtime.Governance.SetProfile(other, true, "op");
        Assert.Empty(_t.Runtime.Leases.Active);
        Assert.Equal(OperatingMode.Supervised, _t.Runtime.Governance.Mode);
    }

    [Fact]
    public void Unrestricted_cannot_be_set_as_a_mode()
    {
        Assert.Throws<InvalidOperationException>(() => _t.Runtime.Governance.SetMode(OperatingMode.Unrestricted, "op"));
    }

    [Fact]
    public void Agent_reconnection_resets_trusted_to_supervised()
    {
        var (agent, token) = _t.PairAgent();
        _t.Runtime.Agents.Authenticate(token);
        _t.Runtime.Governance.SetMode(OperatingMode.Trusted, "op");
        _t.Clock.Advance(TimeSpan.FromMinutes(5));
        _t.Runtime.Agents.Authenticate(token); // reconnect after idle window
        Assert.Equal(OperatingMode.Supervised, _t.Runtime.Governance.Mode);
    }
}
