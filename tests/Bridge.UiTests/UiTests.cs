using System.IO;
using System.Net;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using Bridge.AgentCli;
using Bridge.Browser;
using Bridge.Audit;
using Bridge.Core.Api;
using Bridge.Core.Models;
using Bridge.Desktop;
using Bridge.Desktop.ViewModels;
using Bridge.Governance;
using Bridge.Knowledge;
using Bridge.Operator;
using Bridge.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bridge.UiTests;

/// <summary>Operator-surface behaviour through the same view models the WPF window binds to.</summary>
public class ApprovalUiTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;
    private readonly AgentTask _task;
    private readonly GovernanceViewModel _gov;
    private readonly InlineDispatcher _ui = new();

    public ApprovalUiTests()
    {
        (_agent, _) = _t.PairAgent("ui-agent");
        _task = _t.Runtime.Tasks.Begin(_agent, "ui test", _t.Profile.Id, null, null);
        _gov = new GovernanceViewModel(_t.Runtime, _ui, "operator-ui");
    }

    public void Dispose() => _t.Dispose();

    private Task<ActionRecord> SubmitDelete() => _t.Runtime.Dispatcher.SubmitAsync(_agent, new BrowserActionRequest
    {
        Type = ActionType.Click, TabId = "tab-1", TaskId = _task.Id, Target = new ElementTarget { Name = "Delete record" }, Intent = "remove the test record",
    }, "corr", CancellationToken.None);

    [Fact]
    public async Task Approval_card_appears_with_context_and_Yes_executes()
    {
        ApprovalItemViewModel? arrived = null;
        _gov.ApprovalArrived += (_, a) => arrived = a;
        var r = await SubmitDelete();
        var card = Assert.Single(_gov.Approvals);
        Assert.Same(card, arrived);
        Assert.Equal(1, _gov.PendingApprovalCount);
        Assert.Contains("ui-agent", card.Header);
        Assert.Contains("Delete record", card.Target);
        Assert.True(card.IsHighRisk);
        Assert.Contains("untrusted", card.Rationale);
        Assert.StartsWith("Expires in", card.ExpiresIn);

        card.YesCommand.Execute(null);
        await _t.Runtime.Dispatcher.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
        Assert.Empty(_gov.Approvals);
        Assert.Single(_t.Browser.Executed);
    }

    [Fact]
    public async Task No_denies_with_reason_and_nothing_executes()
    {
        var r = await SubmitDelete();
        var card = Assert.Single(_gov.Approvals);
        card.DenyReason = "wrong record";
        card.NoCommand.Execute(null);
        Assert.Equal(ActionState.Denied, r.State);
        Assert.Contains("wrong record", r.ErrorMessage);
        Assert.Empty(_gov.Approvals);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Chat_about_it_pauses_the_action_and_back_to_decision_resumes()
    {
        var r = await SubmitDelete();
        var card = Assert.Single(_gov.Approvals);
        card.ChatCommand.Execute(null);
        Assert.True(card.IsDiscussing);
        Assert.Equal(ActionState.Discussing, r.State);
        card.ChatText = "Why this record?";
        card.SendChatCommand.Execute(null);
        Assert.Contains(_t.Runtime.Operator.Messages(_agent.Id, null), m => m.Text == "Why this record?" && m.ActionId == r.Id);
        Assert.Empty(_t.Browser.Executed);
        card.BackToDecisionCommand.Execute(null);
        Assert.False(card.IsDiscussing);
        Assert.Equal(ActionState.AwaitingApproval, r.State);
    }

    [Fact]
    public async Task Cancelling_from_activity_removes_the_card()
    {
        var activity = new ActivityViewModel(_t.Runtime, _ui, "operator-ui");
        var r = await SubmitDelete();
        var row = activity.Items.First(i => i.Id == r.Id);
        activity.CancelActionCommand.Execute(row);
        Assert.Equal(ActionState.Cancelled, r.State);
        Assert.Empty(_gov.Approvals);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Unanswered_approval_expires_and_shows_expired()
    {
        var r = await SubmitDelete();
        var card = Assert.Single(_gov.Approvals);
        _t.Clock.Advance(_t.Runtime.Dispatcher.Settings.ApprovalTimeout + TimeSpan.FromSeconds(1));
        card.Tick();
        Assert.Equal("Expired", card.ExpiresIn);
        _t.Runtime.Tick();
        Assert.Equal(ActionState.Expired, r.State);
        Assert.Empty(_gov.Approvals);
        card.YesCommand.Execute(null);
        Assert.NotNull(card.Error);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Critical_destructive_action_requires_typed_confirmation_in_prod()
    {
        using var prod = new TestRuntime(EnvironmentKind.Prod);
        var (agent, _) = prod.PairAgent();
        var task = prod.Runtime.Tasks.Begin(agent, "prod", prod.Profile.Id, null, null);
        var gov = new GovernanceViewModel(prod.Runtime, _ui, "op");
        var r = await prod.Runtime.Dispatcher.SubmitAsync(agent, new BrowserActionRequest
        {
            Type = ActionType.Click, TabId = "tab-1", TaskId = task.Id, Target = new ElementTarget { Name = "Delete record" },
        }, "c", CancellationToken.None);
        var card = Assert.Single(gov.Approvals);
        Assert.True(card.RequiresTypedConfirmation);
        card.YesCommand.Execute(null);
        Assert.NotNull(card.Error);
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        card.TypedConfirmation = card.Request.TypedConfirmationText;
        card.YesCommand.Execute(null);
        await prod.Runtime.Dispatcher.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
    }

    [Fact]
    public async Task Emergency_stop_command_sets_banner_and_rejects_new_actions_until_resume()
    {
        await _gov.EmergencyStopCommand.ExecuteAsync(null);
        Assert.True(_gov.IsEmergencyStopped);
        var r = await SubmitDelete();
        Assert.Equal(ErrorCodes.EmergencyStop, r.ErrorCode);
        _gov.ResumeCommand.Execute(null);
        Assert.False(_gov.IsEmergencyStopped);
        Assert.Equal(OperatingMode.Supervised, _gov.SelectedMode);
    }

    [Fact]
    public void Mode_selector_cannot_select_unrestricted()
    {
        Assert.DoesNotContain(OperatingMode.Unrestricted, _gov.SelectableModes);
        _gov.SelectedMode = OperatingMode.Trusted;
        Assert.Equal(OperatingMode.Trusted, _t.Runtime.Governance.Mode);
    }
}

public class UnrestrictedUiTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;

    public UnrestrictedUiTests() => (_agent, _) = _t.PairAgent("lease-agent");
    public void Dispose() => _t.Dispose();

    [Fact]
    public void Lease_cannot_be_granted_without_acknowledging_the_warning()
    {
        var vm = new UnrestrictedViewModel(_t.Runtime, "op", "tab-1");
        Assert.Contains("WITHOUT further prompts", vm.Warning);
        Assert.False(vm.CanGrant);
        Assert.Null(vm.Grant());
        Assert.Empty(_t.Runtime.Leases.Active);
        vm.Acknowledged = true;
        Assert.False(vm.RequiresTypedConfirmation); // DEV, single profile
        Assert.True(vm.CanGrant);
        Assert.NotNull(vm.Grant());
        Assert.Single(_t.Runtime.Leases.Active);
    }

    [Fact]
    public void Global_lease_requires_typed_confirmation()
    {
        var vm = new UnrestrictedViewModel(_t.Runtime, "op", null) { Acknowledged = true, Global = true };
        Assert.True(vm.RequiresTypedConfirmation);
        Assert.False(vm.CanGrant);
        vm.TypedConfirmation = "unrestricted";
        Assert.False(vm.CanGrant); // exact, case-sensitive
        vm.TypedConfirmation = LeaseService.TypedConfirmationPhrase;
        Assert.True(vm.CanGrant);
    }

    [Fact]
    public void Red_banner_and_countdown_show_while_lease_is_active_and_restore_clears_them()
    {
        var gov = new GovernanceViewModel(_t.Runtime, new InlineDispatcher(), "op");
        var vm = new UnrestrictedViewModel(_t.Runtime, "op", "tab-1") { Acknowledged = true };
        vm.Grant();
        gov.Refresh();
        Assert.True(gov.IsUnrestrictedActive);
        Assert.Same(UnrestrictedViewModel.AllAgentsOption, vm.SelectedAgent); // default: every paired agent
        Assert.Contains("all paired agents", gov.UnrestrictedBannerText);
        Assert.Contains("expires in 15:00", gov.LeaseCountdown);
        _t.Clock.Advance(TimeSpan.FromMinutes(5));
        gov.Tick();
        Assert.Contains("expires in 10:00", gov.LeaseCountdown);
        gov.RestoreSafetyGatesCommand.Execute(null);
        Assert.False(gov.IsUnrestrictedActive);
        Assert.Empty(_t.Runtime.Leases.Active);
    }

    [Fact]
    public void Plus_one_minute_button_adds_a_minute_per_click()
    {
        var gov = new GovernanceViewModel(_t.Runtime, new InlineDispatcher(), "op");
        new UnrestrictedViewModel(_t.Runtime, "op", null) { Acknowledged = true }.Grant();
        gov.Refresh();
        Assert.True(gov.HasTimedLease);
        _t.Clock.Advance(TimeSpan.FromMinutes(14));
        for (var i = 0; i < 5; i++) gov.ExtendLeasesCommand.Execute(null);
        Assert.Contains("expires in 6:00", gov.LeaseCountdown);
        _t.Clock.Advance(TimeSpan.FromMinutes(5.9));
        _t.Runtime.Tick();
        gov.Refresh();
        Assert.True(gov.IsUnrestrictedActive);
    }

    [Fact]
    public void Countdown_shows_hours_for_long_leases()
    {
        Assert.Equal("1:05:00", GovernanceViewModel.FormatRemaining(TimeSpan.FromMinutes(65)));
        Assert.Equal("9:07", GovernanceViewModel.FormatRemaining(TimeSpan.FromSeconds(547)));
    }

    [Fact]
    public void Lease_expires_on_the_clock_and_banner_disappears()
    {
        var gov = new GovernanceViewModel(_t.Runtime, new InlineDispatcher(), "op");
        new UnrestrictedViewModel(_t.Runtime, "op", null) { Acknowledged = true }.Grant();
        gov.Refresh();
        Assert.True(gov.IsUnrestrictedActive);
        _t.Clock.Advance(TimeSpan.FromMinutes(16));
        _t.Runtime.Tick();
        gov.Refresh();
        Assert.False(gov.IsUnrestrictedActive);
    }
}

public class RestartUiTests
{
    [Fact]
    public void Restart_returns_to_supervised_unconfirmed_with_no_leases()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aibb-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var clock = new Core.Util.ManualClock(DateTimeOffset.UtcNow);
        try
        {
            BridgeRuntime Start(out SqliteAuditWriter audit)
            {
                var db = new BridgeDatabase(Path.Combine(dir, "bridge.db"));
                audit = new SqliteAuditWriter(Path.Combine(dir, "audit.db"), clock);
                var events = new Core.Util.EventBus(clock);
                return new BridgeRuntime(new FakeBrowserController(), clock, events, audit, new SqliteProfileStore(db), new SqliteAgentStore(db), new SqliteTaskStore(db),
                    new SqliteActionStore(db), new SqlitePolicyStore(db, clock), new OperatorChannel(new SqliteMessageStore(db), events, clock), new GovernanceSettings(),
                    NullLoggerFactory.Instance);
            }

            var rt1 = Start(out var audit1);
            var profile = new BrowserProfile { Id = "p1", DisplayName = "P1", Environment = EnvironmentKind.Dev, AllowedOrigins = ["http://127.0.0.1:5199"] };
            rt1.Profiles.Save(profile);
            rt1.Governance.SetProfile(profile, true, "op");
            rt1.Governance.SetMode(OperatingMode.Trusted, "op");
            var secret = Core.Util.Ids.RandomToken();
            var pr = rt1.Agents.RequestPairing("a", AgentScopes.All, Core.Util.Ids.Sha256Hex(secret));
            var agent = rt1.Agents.ApprovePairing(pr.Id, AgentScopes.All, "op");
            rt1.Leases.Grant(new LeaseGrantRequest { Agent = agent, ProfileIds = ["p1"], DurationKind = LeaseDuration.UntilRevoked, Acknowledged = true }, "op");
            Assert.Single(rt1.Leases.Active);
            rt1.Dispose();
            audit1.Dispose();

            var rt2 = Start(out var audit2);
            Assert.Equal(OperatingMode.Supervised, rt2.Governance.Mode);
            Assert.Null(rt2.Governance.Profile); // the desktop re-selects the last profile unconfirmed
            Assert.Empty(rt2.Leases.Active);
            Assert.Contains(rt2.Agents.Agents, a => a.Id == agent.Id); // pairing survives; leases do not
            rt2.Dispose();
            audit2.Dispose();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}

/// <summary>Loads the real WPF window to verify the emergency-stop keyboard shortcut is wired.</summary>
public class WindowTests
{
    private static void OnSta(Action a)
    {
        Exception? error = null;
        var t = new Thread(() => { try { a(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) throw new Exception("STA test failed", error);
    }

    [Fact]
    public void Emergency_stop_has_keyboard_shortcuts_bound_to_the_stop_command()
    {
        OnSta(() =>
        {
            if (Application.Current is null) { var app = new App(); app.InitializeComponent(); }
            var w = new MainWindow();
            var bindings = w.InputBindings.OfType<KeyBinding>().ToList();
            var ctrlShiftX = bindings.Single(b => b.Key == Key.X && b.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
            var pause = bindings.Single(b => b.Key == Key.Pause);
            foreach (var b in new[] { ctrlShiftX, pause })
            {
                var binding = System.Windows.Data.BindingOperations.GetBinding(b, InputBinding.CommandProperty);
                Assert.Equal("Governance.EmergencyStopCommand", binding.Path.Path);
            }
            w.Close();
        });
    }
}

public class NetworkLogTests
{
    private static System.Text.Json.JsonElement Json(string s) => System.Text.Json.JsonDocument.Parse(s).RootElement.Clone();

    [Fact]
    public void Request_blocked_in_read_only_is_logged_once_whether_or_not_devtools_reports_it()
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                Bridge.Browser.BrowserTab.BlockedMergeWindow = TimeSpan.FromMilliseconds(200);
                var tab = new Bridge.Browser.BrowserTab("p", new Microsoft.Web.WebView2.Wpf.WebView2());

                // 1. DevTools also reports the request: one merged entry, flagged blocked.
                tab.OnBlockedByBridge("POST", "http://127.0.0.1:5199/api/autosave");
                tab.OnRequestWillBeSent(Json("""{"requestId":"r1","timestamp":1.0,"type":"Fetch","request":{"method":"POST","url":"http://127.0.0.1:5199/api/autosave"}}"""));
                tab.OnLoadingFinished(Json("""{"requestId":"r1","timestamp":1.01}"""), "net::ERR_FAILED");
                Thread.Sleep(400);
                var merged = Assert.Single(tab.Network.Snapshot());
                Assert.True(merged.Blocked);
                Assert.Equal(403, merged.Status);
                Assert.Equal("Fetch", merged.ResourceType);

                // 2. DevTools never reports it (e.g. out-of-process frame): the bridge's own entry is still written.
                tab.OnBlockedByBridge("PUT", "http://localhost:5199/api/autosave");
                Thread.Sleep(400);
                var all = tab.Network.Snapshot();
                Assert.Equal(2, all.Count);
                Assert.True(all.Single(e => e.Method == "PUT").Blocked);

                // 3. Frame documents: added when DevTools did not report them (out-of-process frame), never duplicated.
                var start = DateTimeOffset.UtcNow;
                tab.OnFrameDocumentLoaded("http://localhost:5199/frame-inner.html", start, 200, null);
                tab.OnRequestWillBeSent(Json("""{"requestId":"r9","timestamp":3.0,"type":"Document","request":{"method":"GET","url":"http://127.0.0.1:5199/frame-inner.html"}}"""));
                tab.OnLoadingFinished(Json("""{"requestId":"r9","timestamp":3.1}"""), null);
                tab.OnFrameDocumentLoaded("http://127.0.0.1:5199/frame-inner.html", start, 200, null);
                tab.OnFrameDocumentLoaded("about:blank", start, null, null);
                Thread.Sleep(400);
                Assert.Single(tab.Network.Snapshot(), e => e.Url == "http://localhost:5199/frame-inner.html" && e.Status == 200);
                Assert.Single(tab.Network.Snapshot(), e => e.Url == "http://127.0.0.1:5199/frame-inner.html");
                Assert.Equal(4, tab.Network.Snapshot().Count);

                // 4. Ordinary requests are not marked.
                tab.OnRequestWillBeSent(Json("""{"requestId":"r2","timestamp":2.0,"request":{"method":"GET","url":"http://127.0.0.1:5199/"}}"""));
                tab.OnResponseReceived(Json("""{"requestId":"r2","response":{"status":200}}"""), false);
                tab.OnLoadingFinished(Json("""{"requestId":"r2","timestamp":2.1}"""), null);
                Assert.False(tab.Network.Snapshot().Single(e => e.Url == "http://127.0.0.1:5199/").Blocked);
            }
            catch (Exception ex) { error = ex; }
            finally { Bridge.Browser.BrowserTab.BlockedMergeWindow = TimeSpan.FromSeconds(3); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) throw new Exception("STA test failed", error);
    }
}

public class OperatorPromptTests
{
    [Fact]
    public void Browser_prompts_default_to_no_and_closing_counts_as_no()
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try
            {
                var w = new Bridge.Desktop.Views.OperatorPromptWindow(null, "Download", "Save?", "Save file", "Don't save");
                w.Show();
                var buttons = ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)w.Content).Children[1]).Children.OfType<System.Windows.Controls.Button>().ToList();
                var deny = buttons.Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "PromptDeny");
                var allow = buttons.Single(b => System.Windows.Automation.AutomationProperties.GetAutomationId(b) == "PromptAllow");
                Assert.True(deny.IsDefault && deny.IsCancel);          // Enter and Esc both decline
                Assert.False(allow.IsDefault || allow.IsCancel);
                w.Close();
                Assert.True(w.Result.IsCompleted);
                Assert.False(w.Result.Result);

                var w2 = new Bridge.Desktop.Views.OperatorPromptWindow(null, "Site permission", "Allow?", "Allow", "Block");
                w2.Show();
                allow = ((System.Windows.Controls.StackPanel)((System.Windows.Controls.StackPanel)w2.Content).Children[1]).Children.OfType<System.Windows.Controls.Button>().First();
                allow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.True(w2.Result.Result);
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) throw new Exception("STA test failed", error);
    }
}

[Collection("process environment")]
public class OrgRestrictionTests
{
    [Fact]
    public void Restrictions_file_at_documented_location_is_applied_and_a_corrupt_file_fails_closed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aibb-org-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AIBB_DATA_DIR", dir);
        try
        {
            Assert.Equal(Path.Combine(dir, "settings", "org-restrictions.json"), OrgRestrictions.FilePath);
            Assert.True(OrgRestrictions.Load(NullLogger.Instance).AllowUnrestrictedInProd); // no file = defaults

            Directory.CreateDirectory(Path.GetDirectoryName(OrgRestrictions.FilePath)!);
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(root.FullName, "AiBrowserBridge.sln"))) root = root.Parent!;
            File.Copy(Path.Combine(root.FullName, "samples", "policies", "org-restrictions.example.json"), OrgRestrictions.FilePath);
            var r = OrgRestrictions.Load(NullLogger.Instance);
            Assert.False(r.AllowUnrestrictedInProd);
            Assert.Contains("https://payroll.example.com", r.ProhibitedOriginPatterns);

            File.WriteAllText(OrgRestrictions.FilePath, "{ not json");
            var strict = OrgRestrictions.Load(NullLogger.Instance);
            Assert.False(strict.AllowUnrestrictedInProd);
            Assert.Contains(ActionType.ExecuteScript, strict.ProhibitedActionTypes);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AIBB_DATA_DIR", null);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}

[Collection("process environment")]
public class CliTests
{
    [Fact]
    public void Cli_and_app_resolve_the_same_data_folder_including_portable_mode()
    {
        // bridge.exe has its own copy of the resolver (linked source); if they diverged, a portable CLI would talk to the wrong app.
        Assert.Equal(Bridge.Core.Util.BridgePaths.DataRoot, TokenStore.DataRoot);
        var app = Path.Combine(Path.GetTempPath(), "aibb-cli-portable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(app);
        try
        {
            File.WriteAllText(Path.Combine(app, Bridge.Core.Util.BridgePaths.PortableMarkerFile), "");
            Assert.Equal(Path.Combine(app, "data"), Bridge.Core.Util.BridgePaths.ResolveDataRoot(null, app));
        }
        finally { Directory.Delete(app, true); }
    }

    [Fact]
    public void Arguments_parse_options_flags_and_positionals()
    {
        var a = new Args(["https://x", "--role", "button", "--name=Save", "--gone", "--index", "2"]);
        Assert.Equal("https://x", a.Positional(0));
        Assert.Equal("button", a.Opt("role"));
        Assert.Equal("Save", a.Opt("name"));
        Assert.True(a.Flag("gone"));
        Assert.Equal(2, a.Int("index"));
        Assert.Throws<UsageException>(() => new Args(["--index", "x"]).Int("index"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "completed", null, Program.Exit.Ok)]
    [InlineData(HttpStatusCode.Accepted, "pendingApproval", null, Program.Exit.Pending)]
    [InlineData(HttpStatusCode.Forbidden, "denied", "APPROVAL_DENIED", Program.Exit.Denied)]
    [InlineData(HttpStatusCode.Conflict, "failed", "STALE_STATE", Program.Exit.Stale)]
    [InlineData(HttpStatusCode.Unauthorized, "failed", "UNAUTHORIZED", Program.Exit.Unauthorized)]
    [InlineData(HttpStatusCode.GatewayTimeout, "failed", "TIMEOUT", Program.Exit.Timeout)]
    [InlineData(HttpStatusCode.UnprocessableEntity, "failed", "SCRIPT_ERROR", Program.Exit.Failed)]
    [InlineData(HttpStatusCode.OK, "cancelled", "CANCELLED", Program.Exit.Cancelled)]
    [InlineData(HttpStatusCode.OK, "failed", "ELEMENT_NOT_INTERACTABLE", Program.Exit.Failed)] // polled result of a failed action
    [InlineData(HttpStatusCode.OK, "failed", "APPROVAL_INVALIDATED", Program.Exit.Failed)]
    [InlineData(HttpStatusCode.OK, "failed", "STALE_ELEMENT", Program.Exit.Stale)]
    [InlineData(HttpStatusCode.OK, "failed", "TIMEOUT", Program.Exit.Timeout)]
    public void Exit_codes_reflect_envelope_status(HttpStatusCode code, string status, string? error, int expected)
    {
        var body = new JsonObject { ["status"] = status };
        if (error is not null) body["error"] = new JsonObject { ["code"] = error };
        Assert.Equal(expected, Cli.ExitFor(code, body));
    }

    [Fact]
    public void Token_store_round_trips_with_dpapi_and_never_stores_plaintext()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aibb-cli-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("AIBB_DATA_DIR", dir);
        Environment.SetEnvironmentVariable("AIBB_AGENT", "unit");
        try
        {
            TokenStore.Save("aibb_secret_value_123");
            Assert.Equal("aibb_secret_value_123", TokenStore.Load());
            Assert.DoesNotContain("aibb_secret_value_123", File.ReadAllText(TokenStore.FilePath));
            Assert.True(TokenStore.Delete());
            Assert.Null(TokenStore.Load());
        }
        finally
        {
            Environment.SetEnvironmentVariable("AIBB_DATA_DIR", null);
            Environment.SetEnvironmentVariable("AIBB_AGENT", null);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}

public class FrameSnapshotTests
{
    private static TabSnapshot Top() => new()
    {
        TabId = "tab-1", DocumentGeneration = 3, Url = "https://portal.contoso.com/", Origin = "https://portal.contoso.com", Text = "Top text",
        Elements = [new SnapshotElement { Ref = "g3:e1", Tag = "button", Name = "Top" }],
        Frames =
        [
            new FrameInfo { Path = "blade", Url = "https://ext.contoso.net/blade", CrossOrigin = true, Supported = false },
            new FrameInfo { Path = "ad", Url = "https://ads.example/x", CrossOrigin = true, Supported = false },
        ],
        Limitations = [FrameSnapshots.OldCrossOriginLimitation],
    };

    [Fact]
    public void Frame_refs_round_trip_and_reject_lookalikes()
    {
        Assert.True(FrameSnapshots.TryParseRef("f42:g3:e7", out var id, out var inner));
        Assert.Equal(42u, id);
        Assert.Equal("g3:e7", inner);
        Assert.False(FrameSnapshots.TryParseRef("g3:e7", out _, out _));
        Assert.False(FrameSnapshots.TryParseRef("f42:g3:e7;alert(1)", out _, out _));
        Assert.False(FrameSnapshots.TryParseRef("fx:g3:e7", out _, out _));
        Assert.False(FrameSnapshots.TryParseRef(null, out _, out _));
    }

    [Fact]
    public void Allowed_cross_origin_frames_are_merged_and_others_hidden()
    {
        var parts = new List<FramePart>
        {
            new(7, "https://ext.contoso.net/blade", "Blade text", [new SnapshotElement { Ref = "g3:e1", Tag = "input", Label = "User name" }]),
            new(8, "https://ads.example/x", "Buy now", [new SnapshotElement { Ref = "g3:e1", Tag = "a", Name = "Buy" }]),
            new(9, "https://portal.contoso.com/same", "Same origin", [new SnapshotElement { Ref = "g3:e5", Tag = "a" }]),
            new(10, "about:blank", "", []),
        };
        var merged = FrameSnapshots.Merge(Top(), parts, o => o == "https://ext.contoso.net", 10_000);

        Assert.Contains(merged.Elements, e => e.Ref == "f7:g3:e1" && e.Frame == "f7" && e.Label == "User name");
        Assert.DoesNotContain(merged.Elements, e => e.Ref.StartsWith("f8:") || e.Ref.StartsWith("f9:") || e.Ref.StartsWith("f10:"));
        Assert.Contains("Blade text", merged.Text);
        Assert.DoesNotContain("Buy now", merged.Text);
        Assert.True(merged.Frames.Single(f => f.Path == "blade").Supported);
        Assert.False(merged.Frames.Single(f => f.Path == "ad").Supported);
        Assert.False(merged.Frames.Single(f => f.Path == "f8").Supported);
        Assert.DoesNotContain(FrameSnapshots.OldCrossOriginLimitation, merged.Limitations);
        Assert.Contains(merged.Limitations, l => l.Contains("https://ads.example") && l.Contains("hidden"));
    }

    [Fact]
    public void Without_an_origin_rule_every_cross_origin_frame_stays_hidden_and_text_budget_holds()
    {
        var parts = new List<FramePart> { new(7, "https://ext.contoso.net/blade", "Blade text", [new SnapshotElement { Ref = "g3:e1", Tag = "input" }]) };
        var hiddenAll = FrameSnapshots.Merge(Top(), parts, null, 10_000);
        Assert.Single(hiddenAll.Elements);
        Assert.DoesNotContain("Blade text", hiddenAll.Text);

        var big = new List<FramePart> { new(7, "https://ext.contoso.net/blade", new string('x', 5000), []) };
        var bounded = FrameSnapshots.Merge(Top(), big, _ => true, 1000);
        Assert.True(bounded.Text.Length <= 1000);
        Assert.True(bounded.TextTruncated);
    }
}
