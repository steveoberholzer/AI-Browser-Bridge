using System.Text.RegularExpressions;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Recording;

/// <summary>
/// Teach-by-demonstration capture. Raw events from the page are untrusted and are sanitised here, before
/// persistence. Password, MFA, token, payment and operator-designated sensitive fields are never stored;
/// capture of values pauses automatically on authentication pages.
/// </summary>
public sealed partial class RecordingService(IRecordingStore store, IClock clock, IAuditWriter audit) : IRecordingService
{
    private readonly object _gate = new();
    private Core.Models.Recording? _active;
    private int _sequence;
    private readonly Stack<string> _undoable = new();
    private bool _autoPaused;

    public static readonly HashSet<string> CaptureKinds = ["navigate", "click", "change", "select", "submit", "key"];
    public static readonly HashSet<string> AnnotationKinds = ["annotation", "decision", "expected", "exception"];

    public event EventHandler? Changed;

    private string? _lastSignature;
    private DateTimeOffset _lastCaptureUtc;

    public Core.Models.Recording? Active { get { lock (_gate) return _active; } }

    public Core.Models.Recording Start(string name, string application, string goal, BrowserProfile profile, IReadOnlyList<string>? sensitiveSelectors = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Procedure name is required.");
        lock (_gate)
        {
            if (_active is not null) throw new InvalidOperationException("A recording is already active.");
            _active = new Core.Models.Recording
            {
                Id = Ids.New("rec"), Name = name.Trim(), Application = application.Trim(), Goal = Redactor.RedactText(goal.Trim()) ?? "",
                Environment = profile.Environment, ProfileId = profile.Id, Customer = profile.Customer, State = RecordingState.Recording,
                StartedUtc = clock.UtcNow, SensitiveSelectors = sensitiveSelectors?.ToList() ?? [],
            };
            _sequence = 0;
            _undoable.Clear();
            _autoPaused = false;
        }
        store.SaveRecordingAsync(_active).GetAwaiter().GetResult();
        _ = audit.WriteAsync("recording", "recording.started", profileId: profile.Id, details: $"{_active.Id}: {_active.Name}");
        Changed?.Invoke(this, EventArgs.Empty);
        return _active;
    }

    public void Pause(string reason = "operator")
    {
        Core.Models.Recording? r;
        lock (_gate)
        {
            r = _active;
            if (r is null || r.State != RecordingState.Recording) return;
            r.State = RecordingState.Paused;
        }
        AppendInternal("gap", note: $"Recording paused ({reason}). Steps performed while paused are not captured.");
        store.SaveRecordingAsync(r).GetAwaiter().GetResult();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Resume()
    {
        Core.Models.Recording? r;
        lock (_gate)
        {
            r = _active;
            if (r is null || r.State != RecordingState.Paused) return;
            r.State = RecordingState.Recording;
            _autoPaused = false;
        }
        AppendInternal("annotation", note: "Recording resumed.");
        store.SaveRecordingAsync(r).GetAwaiter().GetResult();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Stop(bool availableToAgents)
    {
        Core.Models.Recording r;
        lock (_gate)
        {
            if (_active is null) return;
            r = _active;
            r.State = RecordingState.Stopped;
            r.StoppedUtc = clock.UtcNow;
            r.AvailableToAgents = availableToAgents;
            r.Gaps.Add("Recordings can be incomplete: cross-origin frames, closed shadow roots, canvas/plugin UI and server-side effects are not observed.");
            _active = null;
        }
        store.SaveRecordingAsync(r).GetAwaiter().GetResult();
        _ = audit.WriteAsync("recording", "recording.stopped", profileId: r.ProfileId, details: $"{r.Id}: events={_sequence}; agentVisible={availableToAgents}");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Sanitises and stores an untrusted capture event. Returns null when dropped.</summary>
    public RecordingEvent? Capture(RawCaptureEvent raw)
    {
        Core.Models.Recording? r;
        lock (_gate) r = _active;
        if (r is null) return null;
        var kind = raw.Kind?.ToLowerInvariant();
        if (kind is null || !CaptureKinds.Contains(kind)) return null;

        // Authentication pages: pause value capture automatically and record a gap.
        if (raw.AuthContext || IsAuthUrl(raw.Url))
        {
            bool newlyPaused;
            lock (_gate)
            {
                newlyPaused = r.State == RecordingState.Recording;
                if (newlyPaused) { r.State = RecordingState.Paused; _autoPaused = true; }
            }
            if (newlyPaused)
            {
                AppendInternal("auth-pause", url: raw.Url, note: "Authentication detected: recording paused. Credentials and MFA are never captured.");
                store.SaveRecordingAsync(r).GetAwaiter().GetResult();
                Changed?.Invoke(this, EventArgs.Empty);
            }
            return null;
        }
        lock (_gate)
        {
            if (r.State == RecordingState.Paused && _autoPaused && kind == "navigate")
            {
                r.State = RecordingState.Recording;
                _autoPaused = false;
            }
            else if (r.State != RecordingState.Recording) return null;
        }

        var element = raw.Element is null ? null : SanitiseFingerprint(raw.Element);
        var (value, redacted, reason) = SanitiseValue(raw, element, r.SensitiveSelectors);
        // Pages and input methods often fire the same change twice (input commit + blur); keep one step.
        var signature = $"{kind}|{element?.Css}|{element?.Name}|{value}|{redacted}";
        lock (_gate)
        {
            if (signature == _lastSignature && clock.UtcNow - _lastCaptureUtc < TimeSpan.FromSeconds(3)) return null;
            _lastSignature = signature;
            _lastCaptureUtc = clock.UtcNow;
        }
        return AppendInternal(kind, url: raw.Url, title: raw.Title, element: element, value: value, redacted: redacted, redactionReason: reason);
    }

    private static ElementFingerprint SanitiseFingerprint(ElementFingerprint e) => e with
    {
        Tag = Redactor.Truncate(e.Tag, 30), Role = Redactor.Truncate(e.Role, 40), Name = Redactor.RedactText(Redactor.Truncate(e.Name, 200)),
        Label = Redactor.RedactText(Redactor.Truncate(e.Label, 200)), TestId = Redactor.Truncate(e.TestId, 100), Css = Redactor.Truncate(e.Css, 300),
        InputType = Redactor.Truncate(e.InputType, 30), Frame = Redactor.RedactUrl(e.Frame),
    };

    public static (string? Value, bool Redacted, string? Reason) SanitiseValue(RawCaptureEvent raw, ElementFingerprint? el, IReadOnlyList<string> sensitiveSelectors)
    {
        if (raw.Value is null) return (null, false, null);
        if (raw.SensitiveHint) return (null, true, raw.SensitiveReason ?? "sensitive field");
        if (el is not null)
        {
            if (el.InputType is "password" or "hidden") return (null, true, $"{el.InputType} field");
            if (Redactor.IsSensitiveName(el.Name) || Redactor.IsSensitiveName(el.Label) || Redactor.IsSensitiveName(el.TestId))
                return (null, true, "field name suggests a secret, credential, MFA or payment value");
            if (el.Css is { } css && sensitiveSelectors.Any(s => css.Contains(s, StringComparison.OrdinalIgnoreCase)))
                return (null, true, "operator-designated sensitive area");
        }
        if (OneTimeCode().IsMatch(raw.Value)) return (null, true, "looks like a one-time code");
        var cleaned = Redactor.RedactText(Redactor.Truncate(raw.Value, 500));
        return cleaned != Redactor.Truncate(raw.Value, 500) ? (cleaned, true, "secret pattern removed") : (cleaned, false, null);
    }

    [GeneratedRegex(@"^\s*\d{6,8}\s*$")]
    private static partial Regex OneTimeCode();

    public static bool IsAuthUrl(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var host = u.Host.ToLowerInvariant();
        var path = u.AbsolutePath.ToLowerInvariant();
        return host.StartsWith("login.") || host.StartsWith("auth.") || host.StartsWith("sso.") || host.Contains("accounts.") ||
               host is "login.microsoftonline.com" or "login.live.com" ||
               path.Contains("/login") || path.Contains("/signin") || path.Contains("/sign-in") || path.Contains("/oauth") ||
               path.Contains("/saml") || path.Contains("/mfa") || path.Contains("/authorize");
    }

    public RecordingEvent Annotate(string kind, string note)
    {
        kind = kind.ToLowerInvariant();
        if (!AnnotationKinds.Contains(kind)) throw new ArgumentException($"Annotation kind must be one of {string.Join(", ", AnnotationKinds)}.");
        lock (_gate) if (_active is null) throw new InvalidOperationException("No active recording.");
        return AppendInternal(kind, note: Redactor.RedactText(note));
    }

    public bool UndoLast()
    {
        string? id;
        lock (_gate)
        {
            if (_active is null || _undoable.Count == 0) return false;
            id = _undoable.Pop();
        }
        store.DeleteEventAsync(id).GetAwaiter().GetResult();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private RecordingEvent AppendInternal(string kind, string? url = null, string? title = null, ElementFingerprint? element = null, string? value = null,
        bool redacted = false, string? redactionReason = null, string? note = null)
    {
        Core.Models.Recording r;
        int seq;
        lock (_gate)
        {
            r = _active ?? throw new InvalidOperationException("No active recording.");
            seq = ++_sequence;
        }
        var e = new RecordingEvent
        {
            Id = Ids.New("rev"), RecordingId = r.Id, Sequence = seq, Kind = kind, Url = Redactor.RedactUrl(url), Title = Redactor.RedactText(Redactor.Truncate(title, 200)),
            Element = element, Value = value, Redacted = redacted, RedactionReason = redactionReason, Note = Redactor.Truncate(note, 2000), TimestampUtc = clock.UtcNow,
        };
        store.AppendEventAsync(e).GetAwaiter().GetResult();
        lock (_gate) _undoable.Push(e.Id);
        Changed?.Invoke(this, EventArgs.Empty);
        return e;
    }

    public async Task<IReadOnlyList<Core.Models.Recording>> ListAsync(bool agentVisibleOnly, CancellationToken ct = default)
    {
        var all = await store.ListRecordingsAsync(ct).ConfigureAwait(false);
        return agentVisibleOnly ? all.Where(r => r.AvailableToAgents && r.State == RecordingState.Stopped).ToList() : all;
    }

    public Task<Core.Models.Recording?> GetAsync(string id, CancellationToken ct = default) => store.GetRecordingAsync(id, ct);

    public Task<IReadOnlyList<RecordingEvent>> GetEventsAsync(string id, CancellationToken ct = default) => store.GetEventsAsync(id, ct);

    public async Task<ReplayPlan?> PlanReplayAsync(string id, IReadOnlyDictionary<string, string>? inputs, CancellationToken ct = default)
    {
        var r = await store.GetRecordingAsync(id, ct).ConfigureAwait(false);
        if (r is null || !r.AvailableToAgents || r.State != RecordingState.Stopped) return null;
        var events = await store.GetEventsAsync(id, ct).ConfigureAwait(false);
        return ReplayPlanner.Plan(r, events, inputs);
    }
}
