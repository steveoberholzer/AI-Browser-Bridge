using System.Text.RegularExpressions;
using Bridge.Core.Api;
using Bridge.Core.Models;

namespace Bridge.Governance;

/// <summary>Strict per-type schema validation for agent actions. Unexpected fields are rejected.</summary>
public static partial class ActionValidator
{
    [GeneratedRegex(@"^[A-Z][A-Za-z]+\.[a-zA-Z]+$")]
    private static partial Regex CdpMethodRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]{1,24}$")]
    private static partial Regex KeyRegex();

    private static readonly HashSet<string> AllowedModifiers = new(StringComparer.OrdinalIgnoreCase) { "Shift", "Control", "Ctrl", "Alt", "Meta" };

    public const int MaxValueLength = 100_000;
    public const int MaxScriptLength = 64 * 1024;

    public static void Validate(BrowserActionRequest r)
    {
        if (r.Type is null) Fail("'type' is required.");
        var t = r.Type!.Value;
        var allowed = t switch
        {
            ActionType.Navigate => new[] { "url" },
            ActionType.Back or ActionType.Forward or ActionType.Reload or ActionType.Close => [],
            ActionType.Click or ActionType.DoubleClick or ActionType.RightClick => ["target", "modifiers"],
            ActionType.Hover => ["target"],
            ActionType.Drag => ["target", "destination"],
            ActionType.Upload => ["target", "files"],
            ActionType.Dialog => ["accept", "value"],
            ActionType.Choose => ["target", "value"],
            ActionType.Fill => ["target", "value"],
            ActionType.Select => ["target", "value", "values"],
            ActionType.Key => ["key", "modifiers", "target"],
            ActionType.Scroll => ["deltaX", "deltaY", "target"],
            ActionType.Wait => ["wait"],
            ActionType.Screenshot => ["target"],
            ActionType.Inspect => ["target"],
            ActionType.ExecuteScript => ["script"],
            ActionType.Cdp => ["cdpMethod", "cdpParams"],
            _ => [],
        };
        var present = new Dictionary<string, bool>
        {
            ["url"] = r.Url is not null, ["target"] = r.Target is not null, ["value"] = r.Value is not null, ["values"] = r.Values is not null,
            ["key"] = r.Key is not null, ["modifiers"] = r.Modifiers is not null, ["deltaX"] = r.DeltaX is not null, ["deltaY"] = r.DeltaY is not null,
            ["destination"] = r.Destination is not null, ["files"] = r.Files is not null, ["accept"] = r.Accept is not null,
            ["wait"] = r.Wait is not null, ["script"] = r.Script is not null, ["cdpMethod"] = r.CdpMethod is not null, ["cdpParams"] = r.CdpParams is not null,
        };
        var unexpected = present.Where(kv => kv.Value && !allowed.Contains(kv.Key)).Select(kv => kv.Key).ToList();
        if (unexpected.Count > 0) Fail($"Field(s) not valid for '{t}': {string.Join(", ", unexpected)}.");

        if (r.IdempotencyKey is { Length: > 128 }) Fail("idempotencyKey must be at most 128 characters.");
        if (r.Intent is { Length: > 1000 }) Fail("intent must be at most 1000 characters.");
        if (r.TaskId is { Length: > 100 } || r.TabId is { Length: > 100 }) Fail("taskId/tabId too long.");
        if (r.TimeoutMs is < 0 or > 120_000) Fail("timeoutMs must be between 0 and 120000.");

        switch (t)
        {
            case ActionType.Navigate:
                if (string.IsNullOrWhiteSpace(r.Url) || r.Url.Length > 4096) Fail("'url' is required (max 4096 chars).");
                if (r.Url != "about:blank" && !Uri.TryCreate(r.Url, UriKind.Absolute, out _)) Fail("'url' must be an absolute URL.");
                break;
            case ActionType.Click:
            case ActionType.Inspect:
            case ActionType.DoubleClick:
            case ActionType.RightClick:
            case ActionType.Hover:
                RequireTarget(r);
                break;
            case ActionType.Drag:
                RequireTarget(r);
                if (r.Target!.IsCoordinate) Fail("drag needs an element target (a ref, role+name, label...), not coordinates.");
                if (r.Destination is null || r.Destination.IsEmpty || r.Destination.IsCoordinate) Fail("'destination' (the element to drop on) is required for drag, and can't be coordinates.");
                break;
            case ActionType.Upload:
                RequireTarget(r);
                if (r.Target!.IsCoordinate) Fail("upload needs an element target (the upload button or file field), not coordinates.");
                if (r.Files is null || r.Files.Count == 0) Fail("'files' is required for upload.");
                if (r.Files!.Count > UploadFiles.MaxFiles) Fail($"At most {UploadFiles.MaxFiles} files per upload.");
                if (r.Files.Any(f => string.IsNullOrWhiteSpace(f) || f.Length > 1024)) Fail("Each file must be a path of at most 1024 characters.");
                break;
            case ActionType.Choose:
                RequireTarget(r);
                if (r.Target!.IsCoordinate) Fail("choose needs an element target (the dropdown), not coordinates.");
                if (string.IsNullOrWhiteSpace(r.Value) || r.Value.Length > 500) Fail("'value' (the option's text) is required for choose (max 500 chars).");
                break;
            case ActionType.Dialog:
                if (r.Accept is null) Fail("'accept' is required for dialog: true for OK / Leave, false for Cancel / Stay.");
                if (r.Value is not null && r.Accept != true) Fail("'value' (a prompt's answer) only goes with accept: true.");
                if (r.Value is { Length: > 10_000 }) Fail("'value' exceeds 10000 characters.");
                break;
            case ActionType.Fill:
                RequireTarget(r);
                if (r.Value is null) Fail("'value' is required for fill.");
                if (r.Value!.Length > MaxValueLength) Fail($"'value' exceeds {MaxValueLength} characters.");
                break;
            case ActionType.Select:
                RequireTarget(r);
                if (r.Value is null && (r.Values is null || r.Values.Count == 0)) Fail("'value' or 'values' is required for select.");
                break;
            case ActionType.Key:
                if (r.Key is null || !KeyRegex().IsMatch(r.Key)) Fail("'key' must be a key name such as Enter, Tab, Escape, ArrowDown or a single character.");
                break;
            case ActionType.Scroll:
                if (r.Target is null && r.DeltaX is null && r.DeltaY is null) Fail("scroll needs 'deltaY'/'deltaX' or a 'target' to scroll into view.");
                break;
            case ActionType.Wait:
                var w = r.Wait!;
                if (w is null || (w.Element is null && w.TextContains is null && w.UrlContains is null && w.State is null))
                    Fail("'wait' needs at least one of element, textContains, urlContains or state.");
                if (w!.State is not null and not ("load" or "idle")) Fail("wait.state must be 'load' or 'idle'.");
                break;
            case ActionType.ExecuteScript:
                if (string.IsNullOrWhiteSpace(r.Script) || r.Script.Length > MaxScriptLength) Fail($"'script' is required (max {MaxScriptLength} chars).");
                break;
            case ActionType.Cdp:
                if (r.CdpMethod is null || !CdpMethodRegex().IsMatch(r.CdpMethod)) Fail("'cdpMethod' must look like Domain.method.");
                if (r.CdpParams is { } p && p.ValueKind is not (System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Undefined))
                    Fail("'cdpParams' must be a JSON object.");
                break;
        }
        if (r.Modifiers is not null && r.Modifiers.Any(m => !AllowedModifiers.Contains(m))) Fail("modifiers may contain Shift, Control, Alt, Meta.");
        if (r.Target is { } target) ValidateTarget(target);
        if (r.Wait?.Element is { } we) ValidateTarget(we);
    }

    private static void RequireTarget(BrowserActionRequest r)
    {
        if (r.Target is null || r.Target.IsEmpty) Fail("'target' is required (ref, role/name, label, testId, css, text, or x/y).");
    }

    private static void ValidateTarget(ElementTarget t)
    {
        foreach (var s in new[] { t.Ref, t.Role, t.Name, t.Label, t.TestId, t.Css, t.Text })
            if (s is { Length: > 1000 }) Fail("Locator values must be at most 1000 characters.");
        if ((t.X is null) != (t.Y is null)) Fail("Coordinate targets need both x and y.");
        if (t.Index is < 0 or > 1000) Fail("target.index out of range.");
    }

    private static void Fail(string message) => throw new BridgeException(ErrorCodes.InvalidRequest, message, 400);
}
