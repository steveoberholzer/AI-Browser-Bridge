using Bridge.Core.Models;
using Bridge.Recording;

namespace Bridge.UnitTests;

/// <summary>Turning a recording into replay steps.</summary>
public class ReplayPlannerTests
{
    private const string Form = "http://127.0.0.1:5199/form.html";
    private const string Done = "http://127.0.0.1:5199/contacts.html";
    private int _seq;

    private static Core.Models.Recording Rec() => new() { Id = "rec-1", Name = "Create contact", State = RecordingState.Stopped, Gaps = ["incomplete"] };

    private RecordingEvent Ev(string kind, string? url = Form, ElementFingerprint? el = null, string? value = null, bool redacted = false, string? note = null, string? reason = null) =>
        new() { Id = "rev-" + (++_seq), RecordingId = "rec-1", Sequence = _seq, Kind = kind, Url = url, Element = el, Value = value, Redacted = redacted, Note = note, RedactionReason = reason };

    private static ElementFingerprint Field(string label, string? testId = null, string tag = "input", string role = "textbox") =>
        new() { Tag = tag, Role = role, Name = label, Label = label, TestId = testId, Css = "#" + label.Replace(" ", "") };

    private static readonly ElementFingerprint Save = new() { Tag = "button", Role = "button", Name = "Save", TestId = "save-contact", Css = "#save" };

    [Fact]
    public void Steps_open_the_page_fill_select_click_and_wait_for_the_next_page()
    {
        var plan = ReplayPlanner.Plan(Rec(),
        [
            Ev("change", el: Field("First name", "first-name"), value: "Grace"),
            Ev("change", el: Field("Last name"), value: "Hopper"),
            Ev("select", el: Field("Account", tag: "select", role: "combobox"), value: "Contoso"),
            Ev("click", el: Save),
            Ev("submit", el: new ElementFingerprint { Tag = "form" }),
            Ev("click", url: Done, el: new ElementFingerprint { Tag = "a", Role = "link", Name = "Hopper" }),
        ]);

        Assert.Equal(["action"], plan.Steps.Select(s => s.Kind).Distinct());
        Assert.Equal([ActionType.Navigate, ActionType.Fill, ActionType.Fill, ActionType.Select, ActionType.Click, ActionType.Wait, ActionType.Click],
            plan.Steps.Select(s => s.Action!.Type!.Value));
        Assert.Equal(Form, plan.Steps[0].Action!.Url);
        Assert.Equal("first-name", plan.Steps[1].Action!.Target!.TestId);                          // test id first
        Assert.Equal(("textbox", "Last name"), (plan.Steps[2].Action!.Target!.Role, plan.Steps[2].Action!.Target!.Name));
        Assert.Equal(["Contoso"], plan.Steps[3].Action!.Values);
        Assert.Equal("/contacts.html", plan.Steps[5].Action!.Wait!.UrlContains);                    // caused by the click: wait, don't navigate
        Assert.Equal(Enumerable.Range(1, 7), plan.Steps.Select(s => s.Number));
        Assert.Equal(["First name", "Last name", "Account"], plan.Inputs.Select(i => i.Name));
    }

    [Fact]
    public void Inputs_change_the_values_and_unknown_names_are_reported()
    {
        var events = new[] { Ev("change", el: Field("First name"), value: "Grace"), Ev("change", el: Field("Last name"), value: "Hopper") };
        var plan = ReplayPlanner.Plan(Rec(), events, new Dictionary<string, string> { ["last NAME"] = "Byron", ["Surname"] = "x" });

        Assert.Equal("Grace", plan.Steps[1].Action!.Value);
        Assert.Equal("Byron", plan.Steps[2].Action!.Value);
        Assert.Equal("Type \"Byron\" in \"Last name\"", plan.Steps[2].Summary);
        Assert.True(plan.Inputs.Single(i => i.Name == "Last name").Changed);
        Assert.Equal("Hopper", plan.Inputs.Single(i => i.Name == "Last name").Recorded);
        Assert.Equal(["Surname"], plan.UnknownInputs);
    }

    [Fact]
    public void Secrets_sign_in_and_frames_become_operator_steps_and_are_never_filled()
    {
        var plan = ReplayPlanner.Plan(Rec(),
        [
            Ev("change", el: Field("Password") with { InputType = "password" }, redacted: true, reason: "password field"),
            Ev("change", el: Field("Card number") with { Frame = "https://pay.example/frame" }, value: "x"),
            Ev("auth-pause", url: "https://login.example/signin"),
            Ev("click", url: Done, el: Save),
        ]);

        Assert.Equal(["action", "operator", "operator", "operator", "action", "action"], plan.Steps.Select(s => s.Kind));
        Assert.Contains("Password", plan.Steps[1].Summary);
        Assert.Contains("wasn't recorded (password field)", plan.Steps[1].Summary);
        Assert.Contains("frame", plan.Steps[2].Summary);
        Assert.Contains("Sign in yourself", plan.Steps[3].Summary);
        Assert.All(plan.Steps.Where(s => s.Kind == "operator"), s => Assert.Null(s.Action));
        Assert.Equal(ActionType.Navigate, plan.Steps[4].Action!.Type);   // after sign-in the next page is opened, not waited for
        Assert.Empty(plan.Inputs);
    }

    [Fact]
    public void Repeated_changes_keep_the_last_value_and_notes_go_with_the_next_step()
    {
        var plan = ReplayPlanner.Plan(Rec(),
        [
            Ev("annotation", note: "Use the customer's legal name"),
            Ev("change", el: Field("First name"), value: "Gra"),
            Ev("change", el: Field("First name"), value: "Grace"),
            Ev("gap", note: "Recording paused (operator)."),
            Ev("annotation", note: "Recording resumed."),
            Ev("key", el: Field("First name"), value: "Enter"),
            Ev("expected", note: "A confirmation appears"),
        ]);

        Assert.Equal(3, plan.Steps.Count);
        Assert.Equal("Grace", plan.Steps[1].Action!.Value);
        Assert.Equal("Annotation: Use the customer's legal name", plan.Steps[0].Note);
        Assert.Equal(ActionType.Key, plan.Steps[2].Action!.Type);
        Assert.Contains("paused", plan.Steps[2].Note);
        Assert.Contains("Expected: A confirmation appears", plan.Notes);
        Assert.Equal("Grace", plan.Inputs.Single().Recorded);
    }

    [Fact]
    public void A_page_address_that_held_a_secret_is_left_to_the_operator()
    {
        var plan = ReplayPlanner.Plan(Rec(), [Ev("click", url: "http://127.0.0.1:5199/x?token=[REDACTED]", el: Save)]);
        Assert.Equal("operator", plan.Steps[0].Kind);
        Assert.Equal(ActionType.Click, plan.Steps[1].Action!.Type);
    }
}
