using Bridge.Core.Api;
using Bridge.Core.Models;
using Bridge.Governance;
using Bridge.Tests.Shared;

namespace Bridge.UnitTests;

/// <summary>Hover, double-click, right-click, drag and upload: risk, approvals, and the upload file safeguards.</summary>
public class PointerActionTests : IDisposable
{
    private readonly TestRuntime _t = new();
    private readonly AgentIdentity _agent;
    private readonly AgentTask _task;
    private readonly string _uploads;
    private ActionDispatcher D => _t.Runtime.Dispatcher;

    public PointerActionTests()
    {
        (_agent, _) = _t.PairAgent();
        _task = _t.Runtime.Tasks.Begin(_agent, "pointer test", _t.Profile.Id, null, null);
        _uploads = Directory.CreateDirectory(Path.Combine(_t.Dir, "allowed")).FullName;
        D.Settings.UploadRoots = [_uploads];
    }

    public void Dispose() => _t.Dispose();

    private Task<ActionRecord> Submit(ActionType type, string target, ElementTarget? destination = null, IReadOnlyList<string>? files = null) =>
        D.SubmitAsync(_agent, new BrowserActionRequest
        {
            Type = type, TabId = "tab-1", TaskId = _task.Id, Target = new ElementTarget { Name = target }, Destination = destination, Files = files,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
        }, "corr", CancellationToken.None);

    private string File(string name, string content)
    {
        var p = Path.Combine(_uploads, name);
        System.IO.File.WriteAllText(p, content);
        return p;
    }

    [Fact]
    public async Task Hover_and_right_click_are_low_risk_and_hover_is_allowed_in_read_only()
    {
        var hover = await Submit(ActionType.Hover, "Save");
        Assert.Equal((RiskLevel.Low, ActionState.Succeeded), (hover.Risk, hover.State));
        var right = await Submit(ActionType.RightClick, "Delete record");
        Assert.Equal((RiskLevel.Low, ActionState.Succeeded), (right.Risk, right.State));

        _t.Runtime.Governance.SetMode(OperatingMode.ReadOnly, "op");
        Assert.Equal(ActionState.Succeeded, (await Submit(ActionType.Hover, "Save")).State);
        Assert.Equal(ActionState.Denied, (await Submit(ActionType.RightClick, "Save")).State);
    }

    [Fact]
    public async Task Double_click_is_rated_like_a_click_on_the_same_control()
    {
        var r = await Submit(ActionType.DoubleClick, "Delete record");
        Assert.Equal(RiskLevel.High, r.Risk);
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        Assert.Empty(_t.Browser.Executed);
    }

    [Fact]
    public async Task Drag_is_medium_risk_high_onto_a_destructive_target_and_never_widened_by_a_grant()
    {
        var toDone = await Submit(ActionType.Drag, "Task A", new ElementTarget { Name = "Done column", Role = "region" });
        Assert.Equal(RiskLevel.Medium, toDone.Risk);
        Assert.Equal("Done column", toDone.ResolvedDestination?.Name);
        var toTrash = await Submit(ActionType.Drag, "Task A", new ElementTarget { Name = "Trash", Role = "region" });
        Assert.Equal(RiskLevel.High, toTrash.Risk);

        // A task-wide grant on the first drag must not let a later drag (to the Trash) through.
        Assert.True(_t.Runtime.Approvals.Approve(toDone.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Task }));
        await D.WaitForExecutionAsync(toDone.Id, TimeSpan.FromSeconds(5));
        var again = await Submit(ActionType.Drag, "Task A", new ElementTarget { Name = "Done column", Role = "region" });
        Assert.Equal(ActionState.AwaitingApproval, again.State);
    }

    [Fact]
    public async Task Upload_always_needs_approval_even_in_trusted_mode_and_is_never_widened()
    {
        _t.Runtime.Governance.SetMode(OperatingMode.Trusted, "op");
        var f = File("report.txt", "quarterly numbers");
        var r = await Submit(ActionType.Upload, "Attach files", files: [f]);
        Assert.Equal(RiskLevel.High, r.Risk);
        Assert.Equal(ActionState.AwaitingApproval, r.State);
        Assert.Equal("report.txt", Assert.Single(r.UploadManifest!).Name);

        _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions { Scope = ApprovalGrantScope.Task });
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Succeeded, r.State);
        var second = await Submit(ActionType.Upload, "Attach files", files: [File("other.txt", "something else")]);
        Assert.Equal(ActionState.AwaitingApproval, second.State); // the task grant didn't carry over
    }

    [Fact]
    public async Task Upload_is_refused_when_a_file_changes_after_it_was_proposed()
    {
        var f = File("contract.txt", "version 1");
        var r = await Submit(ActionType.Upload, "Attach files", files: [f]);
        System.IO.File.WriteAllText(f, "version 2, swapped in after the operator saw the card");
        _t.Runtime.Approvals.Approve(r.ApprovalId!, "op", new ApprovalDecisionOptions());
        await D.WaitForExecutionAsync(r.Id, TimeSpan.FromSeconds(5));
        Assert.Equal(ActionState.Failed, r.State);
        Assert.Equal(ErrorCodes.ApprovalInvalidated, r.ErrorCode);
        Assert.DoesNotContain(_t.Browser.Executed, e => e.Action.Type == ActionType.Upload);
    }

    [Fact]
    public void Upload_files_outside_allowed_folders_hidden_or_missing_are_refused()
    {
        var ok = File("fine.txt", "ok");
        Assert.Single(UploadFiles.Inspect([ok], [_uploads]));

        var outside = Path.Combine(_t.Dir, "secret.txt");
        System.IO.File.WriteAllText(outside, "nope");
        Assert.Equal(ErrorCodes.OutOfScope, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([outside], [_uploads])).Code);
        // ".." can't climb out of an allowed folder.
        Assert.Equal(ErrorCodes.OutOfScope, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([Path.Combine(_uploads, "..", "secret.txt")], [_uploads])).Code);

        var dot = Directory.CreateDirectory(Path.Combine(_uploads, ".ssh")).FullName;
        System.IO.File.WriteAllText(Path.Combine(dot, "id_rsa"), "key");
        Assert.Equal(ErrorCodes.OutOfScope, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([Path.Combine(dot, "id_rsa")], [_uploads])).Code);

        var hidden = File("hidden.txt", "h");
        System.IO.File.SetAttributes(hidden, FileAttributes.Hidden);
        Assert.Equal(ErrorCodes.OutOfScope, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([hidden], [_uploads])).Code);

        Assert.Equal(ErrorCodes.NotFound, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([Path.Combine(_uploads, "missing.txt")], [_uploads])).Code);
        Assert.Equal(ErrorCodes.InvalidRequest, Assert.Throws<BridgeException>(() => UploadFiles.Inspect(["relative.txt"], [_uploads])).Code);
        Assert.Equal(ErrorCodes.InvalidRequest, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([@"\\server\share\a.txt"], [_uploads])).Code);
        Assert.Equal(ErrorCodes.InvalidRequest, Assert.Throws<BridgeException>(() => UploadFiles.Inspect([ok, ok], [_uploads])).Code);
    }

    [Fact]
    public void Validator_requires_element_targets_for_drag_and_upload()
    {
        static void Check(BrowserActionRequest r) => ActionValidator.Validate(r);
        var coords = new ElementTarget { X = 10, Y = 10 };
        Assert.Throws<BridgeException>(() => Check(new() { Type = ActionType.Drag, Target = new ElementTarget { Name = "a" } }));
        Assert.Throws<BridgeException>(() => Check(new() { Type = ActionType.Drag, Target = new ElementTarget { Name = "a" }, Destination = coords }));
        Assert.Throws<BridgeException>(() => Check(new() { Type = ActionType.Upload, Target = new ElementTarget { Name = "a" } }));
        Assert.Throws<BridgeException>(() => Check(new() { Type = ActionType.Upload, Target = coords, Files = ["C:\\a.txt"] }));
        Assert.Throws<BridgeException>(() => Check(new() { Type = ActionType.Hover, Target = new ElementTarget { Name = "a" }, Files = ["C:\\a.txt"] }));
        Check(new() { Type = ActionType.Drag, Target = new ElementTarget { Name = "a" }, Destination = new ElementTarget { Name = "b" } });
    }

    [Fact]
    public void Destination_and_files_are_part_of_the_approved_action_hash()
    {
        var a = new BrowserActionRequest { Type = ActionType.Drag, Target = new ElementTarget { Name = "a" }, Destination = new ElementTarget { Name = "Done" } };
        Assert.NotEqual(Bridge.Core.Util.ActionHasher.Hash(a), Bridge.Core.Util.ActionHasher.Hash(a with { Destination = new ElementTarget { Name = "Trash" } }));
        var u = new BrowserActionRequest { Type = ActionType.Upload, Target = new ElementTarget { Name = "a" }, Files = ["C:\\x.txt"] };
        Assert.NotEqual(Bridge.Core.Util.ActionHasher.Hash(u), Bridge.Core.Util.ActionHasher.Hash(u with { Files = ["C:\\y.txt"] }));
    }
}
