using System.Text.Json;
using Bridge.Core.Models;
using Bridge.Core.Util;
using System.ComponentModel;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Bridge.Browser;

/// <summary>
/// One browser tab: a WebView2 control plus tracked state (generation, URL, origin, title, loading) and bounded
/// diagnostic buffers. All members touching <see cref="View"/> must run on the WPF dispatcher thread.
/// </summary>
public sealed class BrowserTab : INotifyPropertyChanged
{
    private static int _counter;
    private volatile TabInfo _info;
    private TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs?>? _navigation;
    private readonly Dictionary<string, (DateTimeOffset Start, double StartTs, string Method, string Url, string? Type)> _pending = [];

    public BrowserTab(string profileId, WebView2 view, string openedBy = TabOpeners.Operator)
    {
        TabId = $"tab-{Interlocked.Increment(ref _counter)}";
        ProfileId = profileId;
        View = view;
        _info = new TabInfo { TabId = TabId, ProfileId = profileId, Url = "about:blank", Origin = "about:", OpenedBy = openedBy };
    }

    public string TabId { get; }
    public string ProfileId { get; }
    public WebView2 View { get; }
    public CoreWebView2? Core => View.CoreWebView2;
    public bool Initialised { get; internal set; }
    public bool Crashed { get; internal set; }
    public RingBuffer<ConsoleEntry> Console { get; } = new(500);
    public RingBuffer<NetworkEntry> Network { get; } = new(1000);
    public List<CoreWebView2Frame> Frames { get; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public TabInfo Info => _info;
    public long Generation => _info.DocumentGeneration;
    public string Url => _info.Url;
    public string Title => string.IsNullOrEmpty(_info.Title) ? (_info.Url == "about:blank" ? "New tab" : _info.Url) : _info.Title;
    public bool IsLoading => _info.IsLoading;
    public bool IsActive => _info.IsActive;
    public string? LastError => _info.LastNavigationError;

    internal void Update(Func<TabInfo, TabInfo> change)
    {
        _info = change(_info);
        PropertyChanged?.Invoke(this, new(nameof(Info)));
        PropertyChanged?.Invoke(this, new(nameof(Title)));
        PropertyChanged?.Invoke(this, new(nameof(Url)));
        PropertyChanged?.Invoke(this, new(nameof(IsLoading)));
        PropertyChanged?.Invoke(this, new(nameof(IsActive)));
        PropertyChanged?.Invoke(this, new(nameof(LastError)));
    }

    internal void BumpGeneration() => Update(i => i with { DocumentGeneration = i.DocumentGeneration + 1 });

    // ---- page dialogs (alert / confirm / prompt / leave page). The page is paused until one is answered.
    private TaskCompletionSource _dialogOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<bool, string?>? _answerDialog;

    public PageDialog? Dialog => _info.Dialog;

    /// <summary>Completes when a dialog opens (already complete while one is open).</summary>
    internal Task DialogOpened => _dialogOpened.Task;

    internal void OpenDialog(PageDialog dialog, Action<bool, string?> answer)
    {
        _answerDialog = answer;
        Update(i => i with { Dialog = dialog });
        PropertyChanged?.Invoke(this, new(nameof(Dialog)));
        _dialogOpened.TrySetResult();
    }

    /// <summary>Answers the open dialog if it is still the one with this id. UI thread only.</summary>
    internal bool AnswerDialog(string dialogId, bool accept, string? text)
    {
        if (_info.Dialog?.Id != dialogId || _answerDialog is null) return false;
        var answer = _answerDialog;
        _answerDialog = null;
        _dialogOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Update(i => i with { Dialog = null });
        PropertyChanged?.Invoke(this, new(nameof(Dialog)));
        answer(accept, text);
        return true;
    }

    internal Task<CoreWebView2NavigationCompletedEventArgs?> ExpectNavigation()
    {
        _navigation?.TrySetResult(null);
        _navigation = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs?>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _navigation.Task;
    }

    internal bool NavigationPending => _navigation is { Task.IsCompleted: false };

    internal void CompleteNavigation(CoreWebView2NavigationCompletedEventArgs e) => _navigation?.TrySetResult(e);

    internal void CancelNavigationWait() => _navigation?.TrySetResult(null);

    // ---- CDP diagnostics (metadata only) ----
    // Request ids are only unique within a DevTools session; frames and workers have their own sessions.
    private static string Key(JsonElement p, string? session) =>
        string.IsNullOrEmpty(session) ? p.GetProperty("requestId").GetString()! : session + "/" + p.GetProperty("requestId").GetString();

    internal void OnRequestWillBeSent(JsonElement p, string? session = null)
    {
        var id = Key(p, session);
        var req = p.GetProperty("request");
        lock (_pending)
        {
            if (_pending.Count > 2000) _pending.Clear();
            _pending[id] = (DateTimeOffset.UtcNow, p.TryGetProperty("timestamp", out var ts) ? ts.GetDouble() : 0, req.GetProperty("method").GetString() ?? "",
                req.GetProperty("url").GetString() ?? "", p.TryGetProperty("type", out var t) ? t.GetString() : null);
        }
    }

    private readonly Dictionary<string, (int Status, IReadOnlyDictionary<string, string>? Headers)> _responses = [];

    internal void OnResponseReceived(JsonElement p, bool captureHeaders, string? session = null)
    {
        var id = Key(p, session);
        var res = p.GetProperty("response");
        IReadOnlyDictionary<string, string>? headers = null;
        if (captureHeaders && res.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object)
            headers = Redactor.RedactHeaders(h.EnumerateObject().Select(x => new KeyValuePair<string, string>(x.Name, x.Value.ToString())));
        lock (_pending) _responses[id] = (res.TryGetProperty("status", out var s) ? s.GetInt32() : 0, headers);
    }

    // Requests the bridge blocked (Read Only). DevTools reports most of them too (as a plain 403), so a marker is merged
    // into that entry; if DevTools never reports it (e.g. out-of-process frames), the marker is written on its own.
    private readonly List<(DateTimeOffset At, string Method, string Url)> _blocked = [];
    internal static TimeSpan BlockedMergeWindow { get; set; } = TimeSpan.FromSeconds(3);
    private const string BlockedReason = "Blocked: mutating HTTP method in Read Only mode";

    internal void OnBlockedByBridge(string method, string url)
    {
        var marker = (DateTimeOffset.UtcNow, method, url);
        lock (_pending) _blocked.Add(marker);
        _ = Task.Delay(BlockedMergeWindow).ContinueWith(_ =>
        {
            bool unmerged;
            lock (_pending) unmerged = _blocked.Remove(marker);
            if (unmerged)
                Network.Add(new NetworkEntry { StartedUtc = marker.Item1, Method = method, Url = Redactor.RedactUrl(url) ?? "", Status = 403, Blocked = true, Error = BlockedReason });
        }, TaskScheduler.Default);
    }

    /// <summary>A frame finished loading its document. Added only if DevTools did not already report it (in-process frames).</summary>
    internal void OnFrameDocumentLoaded(string url, DateTimeOffset started, int? status, string? error)
    {
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return; // about:blank, data:, etc.
        var redacted = Redactor.RedactUrl(url) ?? "";
        _ = Task.Delay(BlockedMergeWindow).ContinueWith(_ =>
        {
            var seen = Network.Snapshot().Any(e => e.Method == "GET" && e.Url == redacted && e.StartedUtc >= started.AddSeconds(-2));
            if (!seen)
                Network.Add(new NetworkEntry { StartedUtc = started, Method = "GET", Url = redacted, Status = status, ResourceType = "Document", Error = error });
        }, TaskScheduler.Default);
    }

    internal void OnLoadingFinished(JsonElement p, string? error, bool blocked = false, string? session = null)
    {
        var id = Key(p, session);
        (DateTimeOffset Start, double StartTs, string Method, string Url, string? Type) req;
        (int Status, IReadOnlyDictionary<string, string>? Headers) res = default;
        lock (_pending)
        {
            if (!_pending.Remove(id, out req)) return;
            _responses.Remove(id, out res);
            var mark = _blocked.FindIndex(m => m.Method == req.Method && m.Url == req.Url);
            if (mark >= 0)
            {
                _blocked.RemoveAt(mark);
                blocked = true;
                error = BlockedReason;
                if (res.Status == 0) res = (403, res.Headers);
            }
        }
        var end = p.TryGetProperty("timestamp", out var ts) ? ts.GetDouble() : 0;
        Network.Add(new NetworkEntry
        {
            StartedUtc = req.Start, Method = req.Method, Url = Redactor.RedactUrl(req.Url) ?? "", Status = res.Status == 0 ? null : res.Status,
            ResourceType = req.Type, DurationMs = end > 0 && req.StartTs > 0 ? Math.Round((end - req.StartTs) * 1000, 1) : null,
            Error = error, Blocked = blocked, ResponseHeaders = res.Headers,
        });
    }

    internal void ResetDiagnosticsForNavigation()
    {
        lock (_pending) { _pending.Clear(); _responses.Clear(); }
    }
}
