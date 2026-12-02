using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;
using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Bridge.Browser;

/// <summary>Operator prompts the browser needs; implemented by the desktop. Defaults must deny.</summary>
public interface IBrowserHostPrompts
{
    Task<bool> ConfirmDownloadAsync(string profileName, string url, string fileName);
    Task<bool> ConfirmPermissionAsync(string origin, string permission);
    void Notify(string message, bool warning);
}

public sealed class BrowserOptions
{
    public bool CaptureResponseHeaders { get; set; }
    public bool BlockMutatingRequestsInReadOnly { get; set; } = true;
    public bool DevToolsEnabledForOperator { get; set; } = true;
    public TimeSpan NavigationTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public int MaxHtmlLength { get; set; } = 500_000;
}

/// <summary>
/// WebView2 implementation of <see cref="IBrowserController"/>. Each profile gets its own user data folder and
/// environment; cookies are never copied between profiles. All engine calls are marshalled to the WPF dispatcher.
/// No remote debugging port is opened: CDP is used in-process through CallDevToolsProtocolMethodAsync.
/// </summary>
public sealed class WebViewBrowserController : IBrowserController
{
    /// <summary>
    /// Decides whether a cross-origin child frame's content is shown to agents (set by the app from the active
    /// profile's allowed origins and org restrictions). Null: cross-origin frames stay hidden (safe default).
    /// Actions on frame elements are additionally checked by policy against the frame's own origin.
    /// </summary>
    public Func<string, bool>? FrameOriginAllowed { get; set; }

    private readonly Dispatcher _ui;
    private readonly IBrowserHostPrompts _prompts;
    private readonly ILogger _log;
    private readonly Func<OperatingMode> _mode;
    private readonly Dictionary<string, CoreWebView2Environment> _environments = [];
    private readonly string _agentScript;
    private BrowserProfile? _profile;
    private bool _recording;
    private bool _readOnlyFilterActive;

    public WebViewBrowserController(Dispatcher ui, IBrowserHostPrompts prompts, Func<OperatingMode> mode, BrowserOptions options, ILogger<WebViewBrowserController> log)
    {
        _ui = ui;
        _prompts = prompts;
        _mode = mode;
        Options = options;
        _log = log;
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Bridge.Browser.Scripts.bridge-agent.js")
                      ?? throw new InvalidOperationException("bridge-agent.js resource missing");
        _agentScript = new StreamReader(s).ReadToEnd();
    }

    public BrowserOptions Options { get; }
    public ObservableCollection<BrowserTab> Tabs { get; } = [];
    public BrowserTab? ActiveTab { get; private set; }
    public BrowserProfile? Profile => _profile;
    public string? ActiveProfileId => _profile?.Id;
    public string? EnvironmentError { get; private set; }

    public event EventHandler<BrowserTab>? TabAdded;
    public event EventHandler<BrowserTab>? TabRemoved;
    public event EventHandler<BrowserTab?>? ActiveTabChanged;
    public event EventHandler<BrowserTab>? TabStateChanged;
    public event EventHandler<string>? TabCrashed;
    public event EventHandler<RawCaptureEvent>? RecorderEvent;
    public event EventHandler<(BrowserTab Tab, string Url, string Title)>? DocumentNavigated;
    /// <summary>A page dialog opened or was answered on this tab (the UI shows it to the operator).</summary>
    public event EventHandler<BrowserTab>? DialogChanged;

    public static string ProfileDataFolder(string profileId) => Path.Combine(BridgePaths.ProfilesRoot, profileId, "webview");
    public static string ProfileDownloadsFolder(string profileId) => Path.Combine(BridgePaths.ProfilesRoot, profileId, "downloads");

    public static string? RuntimeVersion()
    {
        try { return CoreWebView2Environment.GetAvailableBrowserVersionString(BridgePaths.BundledWebView2Runtime); }
        catch (WebView2RuntimeNotFoundException) { return null; }
    }

    // ------------------------------------------------------------------ marshalling

    private Task<T> OnUi<T>(Func<Task<T>> f) => _ui.CheckAccess() ? f() : _ui.InvokeAsync(f).Task.Unwrap();
    private Task OnUi(Func<Task> f) => _ui.CheckAccess() ? f() : _ui.InvokeAsync(f).Task.Unwrap();
    private T OnUiSync<T>(Func<T> f) => _ui.CheckAccess() ? f() : _ui.Invoke(f);

    private BrowserTab RequireTab(string tabId) =>
        Tabs.FirstOrDefault(t => t.TabId == tabId) ?? throw new BridgeException(ErrorCodes.NotFound, $"Tab {tabId} not found.", 404);

    // ------------------------------------------------------------------ profiles

    /// <summary>Switches to a profile: closes all tabs of the previous profile and opens the new profile's home page.</summary>
    public Task SwitchProfileAsync(BrowserProfile profile) => OnUi(async () =>
    {
        foreach (var t in Tabs.ToList()) CloseTabCore(t);
        _profile = profile;
        Directory.CreateDirectory(ProfileDataFolder(profile.Id));
        Directory.CreateDirectory(ProfileDownloadsFolder(profile.Id));
        UserOnlyAcl.ApplyToDirectory(Path.Combine(BridgePaths.ProfilesRoot, profile.Id));
        await CreateTabCoreAsync(profile.HomeUrl, activate: true);
    });

    private async Task<CoreWebView2Environment> EnvironmentFor(BrowserProfile profile)
    {
        if (_environments.TryGetValue(profile.Id, out var env)) return env;
        var options = new CoreWebView2EnvironmentOptions
        {
            // No --remote-debugging-port: CDP is only reachable in-process.
            AdditionalBrowserArguments = "",
            AllowSingleSignOnUsingOSPrimaryAccount = false,
        };
        try
        {
            env = await CoreWebView2Environment.CreateAsync(BridgePaths.BundledWebView2Runtime, ProfileDataFolder(profile.Id), options);
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            EnvironmentError = "Microsoft Edge WebView2 Runtime is not installed.";
            throw new BridgeException(ErrorCodes.BrowserUnavailable, EnvironmentError + " " + ex.Message, 503);
        }
        _environments[profile.Id] = env;
        return env;
    }

    /// <summary>Clears cookies, storage and cache for the active profile (sign out of everything).</summary>
    public Task SignOutAsync() => OnUi(async () =>
    {
        var tab = Tabs.FirstOrDefault(t => t.Core is not null);
        if (tab?.Core is null) return;
        await tab.Core.Profile.ClearBrowsingDataAsync();
        foreach (var t in Tabs.ToList()) t.Core?.Navigate("about:blank");
    });

    /// <summary>Closes tabs and environments for a profile and deletes its browser data folder.</summary>
    public Task DeleteProfileDataAsync(string profileId) => OnUi(async () =>
    {
        if (_profile?.Id == profileId) { foreach (var t in Tabs.ToList()) CloseTabCore(t); _profile = null; }
        if (_environments.Remove(profileId, out var env))
        {
            var exited = new TaskCompletionSource();
            env.BrowserProcessExited += (_, _) => exited.TrySetResult();
            await Task.WhenAny(exited.Task, Task.Delay(5000));
        }
        var root = Path.Combine(BridgePaths.ProfilesRoot, profileId);
        for (var i = 0; i < 10 && Directory.Exists(root); i++)
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { await Task.Delay(500); }
            catch (UnauthorizedAccessException) { await Task.Delay(500); }
        }
    });

    // ------------------------------------------------------------------ tabs

    public IReadOnlyList<TabInfo> GetTabs() => OnUiSync(() => Tabs.Select(t => t.Info).ToList());

    public TabInfo? GetTab(string tabId) => OnUiSync(() => Tabs.FirstOrDefault(t => t.TabId == tabId)?.Info);

    /// <summary>Agent-requested tab (the API's only tab-creation path).</summary>
    public Task<TabInfo> CreateTabAsync(string? url, CancellationToken ct) => OnUi(async () => (await CreateTabCoreAsync(url, activate: true, TabOpeners.Agent)).Info);

    public async Task<BrowserTab> CreateTabCoreAsync(string? url, bool activate, string openedBy = TabOpeners.Operator)
    {
        var profile = _profile ?? throw new BridgeException(ErrorCodes.OutOfScope, "No profile selected.", 409);
        var view = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.White };
        var tab = new BrowserTab(profile.Id, view, openedBy);
        Tabs.Add(tab);
        TabAdded?.Invoke(this, tab);
        if (activate) Activate(tab);
        var env = await EnvironmentFor(profile);
        await view.EnsureCoreWebView2Async(env);
        await InitialiseCore(tab, env);
        if (!string.IsNullOrEmpty(url) && url != "about:blank") NavigateCore(tab, url);
        return tab;
    }

    private async Task InitialiseCore(BrowserTab tab, CoreWebView2Environment env)
    {
        var core = tab.Core!;
        var s = core.Settings;
        s.AreHostObjectsAllowed = false;
        s.IsWebMessageEnabled = true;
        s.AreDevToolsEnabled = Options.DevToolsEnabledForOperator;
        s.IsStatusBarEnabled = true;
        s.IsPasswordAutosaveEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        // Page dialogs (alert, confirm, prompt, leave page) are shown by the bridge, not as native windows: agents can see and
        // answer them through the governed dialog action, and the operator can answer them in the bar above the page.
        s.AreDefaultScriptDialogsEnabled = false;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(_agentScript);

        core.NavigationStarting += (_, e) =>
        {
            if (OriginUtil.IsNonWebScheme(e.Uri) && !e.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) && !e.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true; // file:, ms-settings:, javascript: and other non-web schemes are not opened
                _prompts.Notify($"Blocked navigation to non-web URL {Redactor.RedactUrl(e.Uri)}", true);
                return;
            }
            tab.ResetDiagnosticsForNavigation();
            tab.Update(i => i with { DocumentGeneration = i.DocumentGeneration + 1, IsLoading = true, LastNavigationError = null, Url = e.Uri, Origin = OriginUtil.GetOrigin(e.Uri) });
            TabStateChanged?.Invoke(this, tab);
        };
        core.SourceChanged += (_, e) =>
        {
            var url = core.Source;
            // Same-document navigations (SPA pushState, fragments) also invalidate element references.
            tab.Update(i => i with { Url = url, Origin = OriginUtil.GetOrigin(url), DocumentGeneration = e.IsNewDocument ? i.DocumentGeneration : i.DocumentGeneration + 1 });
            TabStateChanged?.Invoke(this, tab);
        };
        core.DocumentTitleChanged += (_, _) => { tab.Update(i => i with { Title = core.DocumentTitle }); TabStateChanged?.Invoke(this, tab); };
        core.NavigationCompleted += (_, e) =>
        {
            string? error = null;
            if (!e.IsSuccess)
            {
                error = e.WebErrorStatus switch
                {
                    CoreWebView2WebErrorStatus.OperationCanceled => null,
                    CoreWebView2WebErrorStatus.CertificateCommonNameIsIncorrect or CoreWebView2WebErrorStatus.CertificateExpired or
                        CoreWebView2WebErrorStatus.ClientCertificateContainsErrors or CoreWebView2WebErrorStatus.CertificateRevoked or
                        CoreWebView2WebErrorStatus.CertificateIsInvalid => $"TLS certificate error ({e.WebErrorStatus}). The bridge never bypasses certificate errors.",
                    _ when e.HttpStatusCode >= 400 => $"The server returned HTTP {e.HttpStatusCode}.",
                    _ => $"Navigation failed: {e.WebErrorStatus}",
                };
            }
            tab.Update(i => i with { IsLoading = false, LastNavigationError = error, Url = core.Source, Origin = OriginUtil.GetOrigin(core.Source), Title = core.DocumentTitle });
            tab.CompleteNavigation(e);
            TabStateChanged?.Invoke(this, tab);
            if (e.IsSuccess) DocumentNavigated?.Invoke(this, (tab, core.Source, core.DocumentTitle));
            if (error is not null) _prompts.Notify(error, true);
        };
        core.DOMContentLoaded += (_, _) => { if (_recording) _ = SetRecordingInTab(tab, true); };
        core.NewWindowRequested += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                var newTab = await CreateTabCoreAsync(null, activate: true, TabOpeners.Page);
                e.NewWindow = newTab.Core;
                e.Handled = true;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "New window failed");
                e.Handled = true; // never let an unmanaged popup window open
            }
            finally { deferral.Complete(); }
        };
        core.PermissionRequested += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                var allowed = await _prompts.ConfirmPermissionAsync(OriginUtil.GetOrigin(e.Uri), e.PermissionKind.ToString());
                e.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            }
            catch { e.State = CoreWebView2PermissionState.Deny; }
            finally { deferral.Complete(); }
        };
        core.ServerCertificateErrorDetected += (_, e) =>
        {
            e.Action = CoreWebView2ServerCertificateErrorAction.Cancel; // never ignore TLS errors
            _prompts.Notify($"Certificate error for {Redactor.RedactUrl(e.RequestUri)}: {e.ErrorStatus}. The request was cancelled.", true);
        };
        core.DownloadStarting += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                var name = Path.GetFileName(e.ResultFilePath);
                var ok = await _prompts.ConfirmDownloadAsync(_profile?.DisplayName ?? "", Redactor.RedactUrl(e.DownloadOperation.Uri) ?? "", name);
                if (!ok) e.Cancel = true;
                else
                {
                    var dir = ProfileDownloadsFolder(tab.ProfileId);
                    Directory.CreateDirectory(dir);
                    e.ResultFilePath = Path.Combine(dir, name);
                    e.Handled = true;
                }
            }
            catch { e.Cancel = true; }
            finally { deferral.Complete(); }
        };
        core.ProcessFailed += (_, e) =>
        {
            tab.Crashed = true;
            if (tab.Dialog is { } crashedDialog) tab.AnswerDialog(crashedDialog.Id, false, null);
            tab.Update(i => i with { DocumentGeneration = i.DocumentGeneration + 1, IsLoading = false, CrashCount = i.CrashCount + 1, LastNavigationError = $"Browser process failed ({e.ProcessFailedKind}). Pending actions were not replayed; reload manually." });
            tab.CancelNavigationWait();
            TabCrashed?.Invoke(this, tab.TabId);
            TabStateChanged?.Invoke(this, tab);
            _prompts.Notify($"The page in {tab.Title} crashed ({e.ProcessFailedKind}). In-flight agent actions are marked outcome unknown.", true);
        };
        core.ScriptDialogOpening += (_, e) =>
        {
            var deferral = e.GetDeferral();
            var kind = e.Kind switch
            {
                CoreWebView2ScriptDialogKind.Confirm => DialogKinds.Confirm,
                CoreWebView2ScriptDialogKind.Prompt => DialogKinds.Prompt,
                CoreWebView2ScriptDialogKind.Beforeunload => DialogKinds.BeforeUnload,
                _ => DialogKinds.Alert,
            };
            var dialog = new PageDialog
            {
                Id = Ids.New("dlg"), Kind = kind, Origin = OriginUtil.GetOrigin(e.Uri), OpenedUtc = DateTimeOffset.UtcNow,
                Message = kind == DialogKinds.BeforeUnload ? "Leave this page? Changes you made may not be saved." : Redactor.Truncate(Redactor.RedactText(e.Message), 2000) ?? "",
                DefaultText = kind == DialogKinds.Prompt ? Redactor.Truncate(Redactor.RedactText(e.DefaultText), 1000) : null,
            };
            tab.OpenDialog(dialog, (accept, text) =>
            {
                try
                {
                    if (accept)
                    {
                        if (kind == DialogKinds.Prompt && text is not null) e.ResultText = text;
                        e.Accept();
                    }
                }
                catch (Exception ex) { _log.LogDebug(ex, "Answering a page dialog"); }
                finally
                {
                    try { deferral.Complete(); } catch (Exception ex) { _log.LogDebug(ex, "Completing a page dialog"); }
                }
            });
            TabStateChanged?.Invoke(this, tab);
            DialogChanged?.Invoke(this, tab);
        };
        core.WebMessageReceived += (_, e) => OnWebMessage(e.WebMessageAsJson);
        core.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            tab.Frames.Add(frame);
            frame.WebMessageReceived += (_, m) => OnWebMessage(m.WebMessageAsJson);
            frame.DOMContentLoaded += (_, _) => { if (_recording) _ = SafeFrameScript(frame, "window.__aibb && window.__aibb.setRecording(true)"); };
            frame.Destroyed += (_, _) => tab.Frames.Remove(frame);
            // An out-of-process frame's own document is fetched during navigation, before its DevTools session exists,
            // so DevTools never reports it. Record it from the frame's navigation events (deduplicated in BrowserTab).
            var navigations = new Dictionary<ulong, (string Uri, DateTimeOffset At)>();
            frame.NavigationStarting += (_, n) => { if (navigations.Count < 100) navigations[n.NavigationId] = (n.Uri, DateTimeOffset.UtcNow); };
            frame.NavigationCompleted += (_, n) =>
            {
                if (!navigations.Remove(n.NavigationId, out var started)) return;
                tab.OnFrameDocumentLoaded(started.Uri, started.At, n.HttpStatusCode == 0 ? null : n.HttpStatusCode,
                    n.IsSuccess ? null : n.WebErrorStatus.ToString());
            };
        };
        core.WebResourceRequested += (_, e) =>
        {
            if (!_readOnlyFilterActive || _mode() != OperatingMode.ReadOnly) return;
            var method = e.Request.Method.ToUpperInvariant();
            if (method is "GET" or "HEAD" or "OPTIONS") return;
            e.Response = env.CreateWebResourceResponse(null, 403, "Blocked by AI Browser Bridge (Read Only)", "Content-Type: text/plain");
            tab.OnBlockedByBridge(method, e.Request.Uri);
        };
        if (_readOnlyFilterActive) AddReadOnlyFilter(core);

        await EnableDiagnostics(tab);
        tab.Initialised = true;
    }

    private async Task EnableDiagnostics(BrowserTab tab)
    {
        var core = tab.Core!;
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Runtime.enable", "{}");
            await core.CallDevToolsProtocolMethodAsync("Network.enable", "{\"maxTotalBufferSize\":0,\"maxResourceBufferSize\":0}");
            await core.CallDevToolsProtocolMethodAsync("Log.enable", "{}");
        }
        catch (Exception ex) { _log.LogWarning(ex, "CDP diagnostics unavailable"); return; }

        core.GetDevToolsProtocolEventReceiver("Runtime.consoleAPICalled").DevToolsProtocolEventReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var root = doc.RootElement;
                var level = root.GetProperty("type").GetString() ?? "log";
                var text = string.Join(" ", root.GetProperty("args").EnumerateArray().Select(a =>
                    a.TryGetProperty("value", out var v) ? v.ToString() : a.TryGetProperty("description", out var d) ? d.GetString() : a.GetProperty("type").GetString()));
                tab.Console.Add(new ConsoleEntry(DateTimeOffset.UtcNow, level, Redactor.Truncate(Redactor.RedactText(text), 2000), null));
            }
            catch (Exception) { }
        };
        core.GetDevToolsProtocolEventReceiver("Runtime.exceptionThrown").DevToolsProtocolEventReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var d = doc.RootElement.GetProperty("exceptionDetails");
                var text = d.TryGetProperty("exception", out var ex) && ex.TryGetProperty("description", out var desc) ? desc.GetString() : d.GetProperty("text").GetString();
                tab.Console.Add(new ConsoleEntry(DateTimeOffset.UtcNow, "exception", Redactor.Truncate(Redactor.RedactText(text), 2000), d.TryGetProperty("url", out var u) ? Redactor.RedactUrl(u.GetString()) : null));
            }
            catch (Exception) { }
        };
        core.GetDevToolsProtocolEventReceiver("Log.entryAdded").DevToolsProtocolEventReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var entry = doc.RootElement.GetProperty("entry");
                tab.Console.Add(new ConsoleEntry(DateTimeOffset.UtcNow, entry.GetProperty("level").GetString() ?? "info",
                    Redactor.Truncate(Redactor.RedactText(entry.GetProperty("text").GetString()), 2000), entry.TryGetProperty("url", out var u) ? Redactor.RedactUrl(u.GetString()) : null));
            }
            catch (Exception) { }
        };
        core.GetDevToolsProtocolEventReceiver("Network.requestWillBeSent").DevToolsProtocolEventReceived += (_, e) =>
        {
            try { using var doc = JsonDocument.Parse(e.ParameterObjectAsJson); tab.OnRequestWillBeSent(doc.RootElement, e.SessionId); } catch (Exception) { }
        };
        core.GetDevToolsProtocolEventReceiver("Network.responseReceived").DevToolsProtocolEventReceived += (_, e) =>
        {
            try { using var doc = JsonDocument.Parse(e.ParameterObjectAsJson); tab.OnResponseReceived(doc.RootElement, Options.CaptureResponseHeaders, e.SessionId); } catch (Exception) { }
        };
        core.GetDevToolsProtocolEventReceiver("Network.loadingFinished").DevToolsProtocolEventReceived += (_, e) =>
        {
            try { using var doc = JsonDocument.Parse(e.ParameterObjectAsJson); tab.OnLoadingFinished(doc.RootElement, null, session: e.SessionId); } catch (Exception) { }
        };
        core.GetDevToolsProtocolEventReceiver("Network.loadingFailed").DevToolsProtocolEventReceived += (_, e) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(e.ParameterObjectAsJson);
                var r = doc.RootElement;
                tab.OnLoadingFinished(r, r.TryGetProperty("errorText", out var t) ? t.GetString() : "failed", r.TryGetProperty("blockedReason", out JsonElement _), e.SessionId);
            }
            catch (Exception) { }
        };

        // Out-of-process (cross-origin) frames and dedicated workers run in their own DevTools sessions, which the page
        // session does not see. Auto-attach to them (flattened sessions) and enable Network there too; their events
        // arrive through the same receivers with SessionId set.
        const string autoAttach = "{\"autoAttach\":true,\"waitForDebuggerOnStart\":false,\"flatten\":true}";
        core.GetDevToolsProtocolEventReceiver("Target.attachedToTarget").DevToolsProtocolEventReceived += async (_, e) =>
        {
            try
            {
                string? session, type;
                using (var doc = JsonDocument.Parse(e.ParameterObjectAsJson))
                {
                    session = doc.RootElement.GetProperty("sessionId").GetString();
                    type = doc.RootElement.GetProperty("targetInfo").GetProperty("type").GetString();
                }
                if (session is null || type is not ("iframe" or "worker")) return;
                await core.CallDevToolsProtocolMethodForSessionAsync(session, "Network.enable", "{\"maxTotalBufferSize\":0,\"maxResourceBufferSize\":0}");
                if (type == "iframe") await core.CallDevToolsProtocolMethodForSessionAsync(session, "Target.setAutoAttach", autoAttach);
            }
            catch (Exception ex) { _log.LogDebug(ex, "Could not enable network diagnostics for an attached frame/worker"); }
        };
        try { await core.CallDevToolsProtocolMethodAsync("Target.setAutoAttach", autoAttach); }
        catch (Exception ex) { _log.LogWarning(ex, "CDP auto-attach unavailable; cross-origin frame requests will not be listed"); }
    }

    private void OnWebMessage(string json)
    {
        if (!_recording || json.Length > 32_000) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("__aibb", out var tag) || tag.GetString() != "rec") return;
            var raw = JsonSerializer.Deserialize<RawCaptureEvent>(json, BridgeJson.Options);
            if (raw is not null) RecorderEvent?.Invoke(this, raw);
        }
        catch (JsonException) { }
    }

    public void Activate(BrowserTab tab)
    {
        foreach (var t in Tabs) t.Update(i => i with { IsActive = t == tab });
        ActiveTab = tab;
        ActiveTabChanged?.Invoke(this, tab);
    }

    public void CloseTab(BrowserTab tab) => _ui.Invoke(() =>
    {
        var idx = Tabs.IndexOf(tab);
        CloseTabCore(tab);
        if (ActiveTab == tab || ActiveTab is null)
        {
            var next = Tabs.Count == 0 ? null : Tabs[Math.Clamp(idx, 0, Tabs.Count - 1)];
            if (next is not null) Activate(next);
            else { ActiveTab = null; ActiveTabChanged?.Invoke(this, null); }
        }
    });

    private void CloseTabCore(BrowserTab tab)
    {
        tab.CancelNavigationWait();
        if (tab.Dialog is { } open) tab.AnswerDialog(open.Id, false, null);
        tab.BumpGeneration();
        Tabs.Remove(tab);
        TabRemoved?.Invoke(this, tab);
        try { tab.View.Dispose(); } catch (Exception ex) { _log.LogDebug(ex, "Dispose webview"); }
        if (ActiveTab == tab) ActiveTab = null;
    }

    /// <summary>Operator reload; clears the crashed flag so agents can use the tab again.</summary>
    public void ReloadTab(BrowserTab tab)
    {
        tab.Crashed = false;
        tab.Core?.Reload();
    }

    /// <summary>Operator navigation from the address bar (not an agent action).</summary>
    public void NavigateCore(BrowserTab tab, string input)
    {
        var url = NormaliseUrl(input);
        if (url is null) { _prompts.Notify("Not a valid http(s) address.", true); return; }
        tab.Core?.Navigate(url);
    }

    public static string? NormaliseUrl(string input)
    {
        input = input.Trim();
        if (input == "about:blank") return input;
        if (!input.Contains("://")) input = (input.StartsWith("localhost") || input.StartsWith("127.0.0.1") ? "http://" : "https://") + input;
        return Uri.TryCreate(input, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.ToString() : null;
    }

    // ------------------------------------------------------------------ recording

    public Task SetRecordingAsync(bool on) => OnUi(async () =>
    {
        _recording = on;
        foreach (var t in Tabs.Where(t => t.Core is not null)) await SetRecordingInTab(t, on);
    });

    private async Task SetRecordingInTab(BrowserTab tab, bool on)
    {
        var js = $"window.__aibb && window.__aibb.setRecording({(on ? "true" : "false")})";
        try { await tab.Core!.ExecuteScriptAsync(js); } catch (Exception) { }
        foreach (var f in tab.Frames.ToList()) await SafeFrameScript(f, js);
    }

    private static async Task SafeFrameScript(CoreWebView2Frame frame, string js)
    {
        try { await frame.ExecuteScriptAsync(js); } catch (Exception) { }
    }

    // ------------------------------------------------------------------ read-only request blocking

    public Task SetReadOnlyBlockingAsync(bool on) => OnUi(() =>
    {
        on &= Options.BlockMutatingRequestsInReadOnly;
        if (on == _readOnlyFilterActive) return Task.CompletedTask;
        _readOnlyFilterActive = on;
        foreach (var t in Tabs.Where(t => t.Core is not null))
        {
            if (on) AddReadOnlyFilter(t.Core!);
            else t.Core!.RemoveWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        }
        return Task.CompletedTask;
    });

    private static void AddReadOnlyFilter(CoreWebView2 core) =>
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);

    // ------------------------------------------------------------------ script helpers

    private static string J(object? o) => JsonSerializer.Serialize(o, BridgeJson.Options);

    private Task<JsonElement> Agent(BrowserTab tab, string call)
    {
        var core = tab.Core ?? throw new BridgeException(ErrorCodes.BrowserUnavailable, "Tab is not initialised.", 503);
        if (tab.Dialog is { } open) throw DialogErrors.Open(open); // the page is paused: a script call would hang
        return AgentCall(js => core.ExecuteScriptAsync(js), call);
    }

    /// <summary>Calls the page agent inside a child frame (bounded: a frame that is loading may not answer).</summary>
    private static Task<JsonElement> FrameAgent(CoreWebView2Frame frame, string call) =>
        AgentCall(async js =>
        {
            var run = frame.ExecuteScriptAsync(js);
            if (await Task.WhenAny(run, Task.Delay(5000)) != run)
                throw new BridgeException(ErrorCodes.Timeout, "The frame did not respond (it may still be loading).", 504, retryable: true);
            return await run;
        }, call);

    /// <summary>Routes a call for an element ref to the frame the ref belongs to ("f{id}:g..:e..") or the top document.</summary>
    private Task<JsonElement> AgentFor(BrowserTab tab, string? reference, Func<string?, string> call) =>
        FrameSnapshots.TryParseRef(reference, out var frameId, out var inner)
            ? FrameAgent(RequireFrame(tab, frameId), call(inner))
            : Agent(tab, call(reference));

    private static CoreWebView2Frame RequireFrame(BrowserTab tab, uint frameId)
    {
        foreach (var f in tab.Frames.ToList())
        {
            try { if (f.FrameId == frameId) return f; }
            catch (Exception) { /* destroyed frame */ }
        }
        throw new BridgeException(ErrorCodes.StaleElement, "The frame this element belonged to no longer exists. Take a fresh snapshot.", 409);
    }

    /// <summary>Cross-origin child frames whose content agents may use, with their ids.</summary>
    private List<(uint Id, CoreWebView2Frame Frame)> AgentFrames(BrowserTab tab)
    {
        var list = new List<(uint, CoreWebView2Frame)>();
        if (FrameOriginAllowed is null) return list;
        foreach (var f in tab.Frames.ToList())
        {
            try { if (f.IsDestroyed() == 0) list.Add((f.FrameId, f)); }
            catch (Exception) { }
        }
        return list;
    }

    private bool FrameUsable(BrowserTab tab, string? frameUrl) =>
        frameUrl is not null && FrameSnapshots.IsCrossOrigin(tab.Info.Origin, frameUrl) && FrameOriginAllowed?.Invoke(OriginUtil.GetOrigin(frameUrl)) == true;

    private static async Task<JsonElement> AgentCall(Func<string, Task<string>> exec, string call)
    {
        string raw;
        try { raw = await exec($"(() => {{ if (!window.__aibb) return {{ error: 'SCRIPT_ERROR', message: 'Bridge page agent is not available in this document.' }}; return window.__aibb.{call}; }})()"); }
        catch (BridgeException) { throw; }
        catch (Exception ex) { throw new BridgeException(ErrorCodes.ScriptError, "Page script failed: " + ex.Message, 500); }
        var el = JsonDocument.Parse(raw).RootElement.Clone();
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("error", out var err))
        {
            var code = err.GetString() ?? ErrorCodes.ScriptError;
            var status = code switch { ErrorCodes.StaleElement or ErrorCodes.AmbiguousTarget => 409, ErrorCodes.ElementNotFound => 404, ErrorCodes.InvalidRequest => 400, _ => 422 };
            object? details = null;
            if (el.TryGetProperty("candidates", out JsonElement c)) details = c.Clone();
            else if (el.TryGetProperty("options", out JsonElement opts)) details = opts.Clone();
            throw new BridgeException(code, el.TryGetProperty("message", out JsonElement m) ? m.GetString() ?? code : code, status, details: details);
        }
        return el;
    }

    // ------------------------------------------------------------------ reads

    public Task<TabSnapshot> GetSnapshotAsync(string tabId, int maxTextLength, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        var gen = tab.Generation;
        if (tab.Dialog is { } open)
            return new TabSnapshot
            {
                TabId = tabId, DocumentGeneration = gen, Url = Redactor.RedactUrl(tab.Url) ?? "", Origin = tab.Info.Origin, Title = tab.Info.Title, Dialog = open,
                Limitations = ["The page is showing a dialog and is paused until it's answered. Answer it with the dialog action, then take a snapshot."],
                CapturedUtc = DateTimeOffset.UtcNow,
            };
        var el = await Agent(tab, $"snapshot({gen}, {maxTextLength})");
        var elements = el.GetProperty("elements").Deserialize<List<SnapshotElement>>(BridgeJson.Options) ?? [];
        var url = el.GetProperty("url").GetString() ?? tab.Url;
        var top = new TabSnapshot
        {
            TabId = tabId, DocumentGeneration = gen, Url = url, Origin = OriginUtil.GetOrigin(url), Title = el.GetProperty("title").GetString() ?? "",
            Text = el.GetProperty("text").GetString() ?? "", TextTruncated = el.GetProperty("textTruncated").GetBoolean(), Elements = elements,
            Frames = el.GetProperty("frames").Deserialize<List<FrameInfo>>(BridgeJson.Options) ?? [],
            Limitations = el.GetProperty("limitations").Deserialize<List<string>>() ?? [], CapturedUtc = DateTimeOffset.UtcNow,
        };
        // Cross-origin child frames run their own copy of the page agent (injected into every frame).
        var parts = new List<FramePart>();
        foreach (var (id, frame) in AgentFrames(tab))
        {
            try
            {
                var f = await FrameAgent(frame, $"snapshot({gen}, {maxTextLength})");
                parts.Add(new FramePart(id, f.GetProperty("url").GetString() ?? "", f.GetProperty("text").GetString() ?? "",
                    f.GetProperty("elements").Deserialize<List<SnapshotElement>>(BridgeJson.Options) ?? []));
            }
            catch (BridgeException ex) { _log.LogDebug("Frame {Id} snapshot skipped: {Message}", id, ex.Message); }
        }
        var merged = FrameSnapshots.Merge(top, parts, FrameOriginAllowed, maxTextLength);
        return merged with
        {
            Url = Redactor.RedactUrl(merged.Url) ?? "",
            Text = Redactor.RedactText(merged.Text) ?? "",
            Elements = merged.Elements.Select(e => e with { Value = e.Sensitive ? null : Redactor.RedactText(e.Value), Href = Redactor.RedactUrl(e.Href) }).ToList(),
        };
    });

    public Task<string> GetSanitisedHtmlAsync(string tabId, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        var el = await Agent(tab, $"sanitisedHtml({Options.MaxHtmlLength})");
        return Redactor.RedactText(el.GetString()) ?? "";
    });

    public Task<byte[]> CaptureScreenshotAsync(string tabId, ScreenshotClip? clip, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        var core = tab.Core ?? throw new BridgeException(ErrorCodes.BrowserUnavailable, "Tab is not initialised.", 503);
        var args = clip is null
            ? "{\"format\":\"png\"}"
            : J(new { format = "png", clip = new { x = clip.X, y = clip.Y, width = clip.Width, height = clip.Height, scale = 1 } });
        try
        {
            var call = core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", args);
            if (await Task.WhenAny(call, Task.Delay(10_000, ct)) == call)
            {
                using var doc = JsonDocument.Parse(await call);
                return Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString()!);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogDebug(ex, "CDP screenshot failed; using preview"); }
        using var ms = new MemoryStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, ms);
        return ms.ToArray();
    });

    public IReadOnlyList<NetworkEntry> GetNetwork(string tabId, string? filter, int max) => OnUiSync(() =>
    {
        var tab = RequireTab(tabId);
        var all = tab.Network.Snapshot();
        return all.Where(n => filter is null || n.Url.Contains(filter, StringComparison.OrdinalIgnoreCase) || n.Method.Equals(filter, StringComparison.OrdinalIgnoreCase))
            .TakeLast(max).ToList();
    });

    public IReadOnlyList<ConsoleEntry> GetConsole(string tabId, int max) => OnUiSync(() => RequireTab(tabId).Console.Snapshot(max));

    public Task<ElementInfo> ResolveTargetAsync(string tabId, ElementTarget target, long expectedGeneration, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        if (tab.Generation != expectedGeneration)
            throw new BridgeException(ErrorCodes.StaleState, "The page changed while resolving the target.", 409, retryable: true);
        var info = await ResolveIn(tab, target, tab.Generation);
        return info with { CurrentValue = info.Sensitive ? null : Redactor.RedactText(info.CurrentValue), Href = info.Href, FrameUrl = info.FrameUrl };
    });

    /// <summary>
    /// Resolves a target in the top document and in cross-origin frames agents may use. A ref goes straight to its
    /// frame. Other targets are searched everywhere; a match in more than one place is AMBIGUOUS_TARGET (never a guess).
    /// </summary>
    private async Task<ElementInfo> ResolveIn(BrowserTab tab, ElementTarget target, long gen)
    {
        if (FrameSnapshots.TryParseRef(target.Ref, out var frameId, out var inner))
        {
            var fe = await FrameAgent(RequireFrame(tab, frameId), $"resolve({J(target with { Ref = inner })}, {gen})");
            var fi = fe.GetProperty("element").Deserialize<ElementInfo>(BridgeJson.Options)!;
            if (!FrameUsable(tab, fi.FrameUrl))
                throw new BridgeException(ErrorCodes.OriginNotAllowed, "That frame's origin is not available to agents in this profile.", 403);
            return fi with { Ref = FrameSnapshots.Prefix(frameId) + fi.Ref };
        }

        var found = new List<ElementInfo>();
        BridgeException? notFound = null;
        try
        {
            var el = await Agent(tab, $"resolve({J(target)}, {gen})");
            found.Add(el.GetProperty("element").Deserialize<ElementInfo>(BridgeJson.Options)!);
        }
        catch (BridgeException ex) when (ex.Code == ErrorCodes.ElementNotFound) { notFound = ex; }
        if (target.Ref is not null) return found.Count > 0 ? found[0] : throw notFound!;

        foreach (var (id, frame) in AgentFrames(tab))
        {
            try
            {
                var fe = await FrameAgent(frame, $"resolve({J(target with { Index = null })}, {gen})");
                var fi = fe.GetProperty("element").Deserialize<ElementInfo>(BridgeJson.Options)!;
                if (FrameUsable(tab, fi.FrameUrl)) found.Add(fi with { Ref = FrameSnapshots.Prefix(id) + fi.Ref });
            }
            catch (BridgeException ex) when (ex.Code == ErrorCodes.AmbiguousTarget)
            {
                throw new BridgeException(ErrorCodes.AmbiguousTarget, "Several elements in a frame match. Take a snapshot and use a ref (frame refs start with f<id>:).", 409);
            }
            catch (BridgeException) { /* not found or frame busy: nothing from this frame */ }
        }
        if (found.Count == 1) return found[0];
        if (found.Count == 0) throw notFound ?? new BridgeException(ErrorCodes.ElementNotFound, "No element matches the target.", 404);
        throw new BridgeException(ErrorCodes.AmbiguousTarget,
            $"{found.Count} elements match across the page and its frames. Use a ref from a snapshot (frame refs start with f<id>:).", 409,
            details: JsonSerializer.SerializeToElement(found.Select(f => new { f.Ref, f.Role, f.Name, frameUrl = Redactor.RedactUrl(f.FrameUrl) }), BridgeJson.Options));
    }

    // ------------------------------------------------------------------ actions

    public Task<ActionExecutionResult> ExecuteAsync(string tabId, BrowserActionRequest action, ElementInfo? resolved, long expectedGeneration, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        if (tab.Dialog is { } open && action.Type != ActionType.Close)
            return ActionExecutionResult.Fail(ErrorCodes.DialogOpen, DialogErrors.Message(open) + " Nothing was executed.");
        // A click (or key, or navigation) can make the page open a dialog, which pauses the page and can stall the input
        // call itself. Don't wait for it: report the dialog so the agent (or operator) can answer it.
        var dialogOpened = tab.DialogOpened;
        var work = ExecuteCoreAsync(tab, tabId, action, resolved, expectedGeneration, ct);
        if (await Task.WhenAny(work, dialogOpened) == work)
        {
            var done = await work;
            return tab.Dialog is { } after && done.Success ? done with { Data = WithDialog(done.Data, after) } : done;
        }
        _ = work.ContinueWith(t => _log.LogDebug(t.Exception, "Action finished with an error after the page opened a dialog"), TaskContinuationOptions.OnlyOnFaulted);
        var dialog = tab.Dialog!;
        if (ActionTypeInfo.IsNavigation(action.Type!.Value) || dialog.Kind == DialogKinds.BeforeUnload)
        {
            tab.CancelNavigationWait();
            return ActionExecutionResult.Fail(ErrorCodes.DialogOpen,
                $"The page asked \"{Redactor.Truncate(dialog.Message, 200)}\" before leaving, so nothing has changed yet. Answer it with the dialog action: accept to leave, dismiss to stay.");
        }
        return ActionExecutionResult.Ok(WithDialog(null, dialog), tab.Info);
    });

    private static JsonElement WithDialog(JsonElement? data, PageDialog dialog) => JsonSerializer.SerializeToElement(new
    {
        result = data,
        dialog,
        note = "The page opened a dialog and is paused until it's answered. Read its message (untrusted page content) and answer with the dialog action, or leave it for the operator.",
    }, BridgeJson.Options);

    private async Task<ActionExecutionResult> ExecuteCoreAsync(BrowserTab tab, string tabId, BrowserActionRequest action, ElementInfo? resolved, long expectedGeneration, CancellationToken ct)
    {
        if (tab.Crashed && !ActionTypeInfo.IsNavigation(action.Type!.Value) && action.Type != ActionType.Close)
            return ActionExecutionResult.Fail(ErrorCodes.BrowserCrashed, "The tab's browser process crashed; reload it first.");
        var needsSameDocument = resolved is not null || action.ExpectedDocumentGeneration is not null;
        if (needsSameDocument && tab.Generation != expectedGeneration)
            return ActionExecutionResult.Fail(ErrorCodes.StaleState, $"Document generation changed ({expectedGeneration} → {tab.Generation}) before dispatch; nothing was executed.");
        var core = tab.Core ?? throw new BridgeException(ErrorCodes.BrowserUnavailable, "Tab is not initialised.", 503);
        if ((ActionTypeInfo.IsPointer(action.Type!.Value) || action.Type is ActionType.Fill or ActionType.Select or ActionType.Key or ActionType.Scroll) && ActiveTab != tab)
        {
            // Hidden WebView2 views do not receive synthesized input, and the operator should see where the agent acts.
            Activate(tab);
            await Task.Delay(300, ct);
            if (tab.Generation != expectedGeneration && needsSameDocument)
                return ActionExecutionResult.Fail(ErrorCodes.StaleState, "The page changed while bringing the tab to the front; nothing was executed.");
        }
        var gen = tab.Generation;
        ct.ThrowIfCancellationRequested();
        switch (action.Type!.Value)
        {
            case ActionType.Navigate:
                return await NavigateAndWait(tab, () => core.Navigate(action.Url!), ct);
            case ActionType.Back:
                if (!core.CanGoBack) return ActionExecutionResult.Fail(ErrorCodes.InvalidRequest, "No history to go back to.");
                return await NavigateAndWait(tab, core.GoBack, ct, sameDocumentOk: true);
            case ActionType.Forward:
                if (!core.CanGoForward) return ActionExecutionResult.Fail(ErrorCodes.InvalidRequest, "No forward history.");
                return await NavigateAndWait(tab, core.GoForward, ct, sameDocumentOk: true);
            case ActionType.Reload:
                return await NavigateAndWait(tab, core.Reload, ct);
            case ActionType.Close:
                if (Tabs.Count <= 1)
                    return ActionExecutionResult.Fail(ErrorCodes.InvalidRequest, "This is the only open tab, so it stays open. Navigate it instead, or open another tab first.");
                CloseTab(tab);
                return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { closedTabId = tab.TabId, activeTabId = ActiveTab?.TabId }));
            case ActionType.Click:
                return await Click(tab, action, resolved, gen, ct);
            case ActionType.DoubleClick:
                return await Click(tab, action, resolved, gen, ct, clicks: 2);
            case ActionType.RightClick:
                return await Click(tab, action, resolved, gen, ct, button: "right");
            case ActionType.Hover:
                return await Hover(tab, action, resolved!, gen, ct);
            case ActionType.Drag:
                return await Drag(tab, action, resolved!, gen, ct);
            case ActionType.Upload:
                return await Upload(tab, action, resolved!, gen, ct);
            case ActionType.Fill:
                return await Fill(tab, action, resolved!, gen, ct);
            case ActionType.Choose:
                return await Choose(tab, action, resolved!, gen, ct);
            case ActionType.Select:
            {
                var values = action.Values ?? [action.Value!];
                var r = await AgentFor(tab, resolved!.Ref, x => $"select({J(x)}, {gen}, {J(values)})");
                return ActionExecutionResult.Ok(r, tab.Info);
            }
            case ActionType.Key:
                if (resolved is not null) await AgentFor(tab, resolved.Ref, x => $"focus({J(x)}, {gen})");
                await SendKey(core, action.Key!, action.Modifiers);
                await SettleAfterInput(tab, ct);
                return ActionExecutionResult.Ok(null, tab.Info);
            case ActionType.Scroll:
            {
                var r = await AgentFor(tab, resolved?.Ref, x => $"scroll({J(x)}, {gen}, {action.DeltaX ?? 0}, {action.DeltaY ?? 0})");
                return ActionExecutionResult.Ok(r, tab.Info);
            }
            case ActionType.Wait:
                return await Wait(tab, action, ct);
            case ActionType.Screenshot:
            {
                var png = await CaptureScreenshotAsync(tabId, null, ct);
                return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { contentType = "image/png", bytes = png.Length, base64 = Convert.ToBase64String(png) }), tab.Info);
            }
            case ActionType.Inspect:
            {
                var r = await AgentFor(tab, resolved!.Ref, x => $"inspect({J(x)}, {gen})");
                return ActionExecutionResult.Ok(r, tab.Info);
            }
            case ActionType.ExecuteScript:
            {
                // Privileged: only reachable after governance allowed it (lease or explicit rule).
                var raw = await core.ExecuteScriptAsync(action.Script!);
                await SettleAfterInput(tab, ct);
                return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { result = Redactor.Truncate(Redactor.RedactText(raw), 100_000) }), tab.Info);
            }
            case ActionType.Cdp:
            {
                var raw = await core.CallDevToolsProtocolMethodAsync(action.CdpMethod!, action.CdpParams?.GetRawText() ?? "{}");
                return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { result = Redactor.Truncate(Redactor.RedactText(raw), 100_000) }), tab.Info);
            }
            default:
                return ActionExecutionResult.Fail(ErrorCodes.Unsupported, $"Unsupported action {action.Type}.");
        }
    }

    // ------------------------------------------------------------------ dialogs, tables, previews

    public Task<ActionExecutionResult> AnswerDialogAsync(string tabId, string dialogId, bool accept, string? text, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        var kind = tab.Dialog?.Kind;
        if (!tab.AnswerDialog(dialogId, accept, text))
            return ActionExecutionResult.Fail(ErrorCodes.StaleState, "That dialog is no longer open (it was answered or the page moved on). Nothing was done.");
        TabStateChanged?.Invoke(this, tab);
        DialogChanged?.Invoke(this, tab);
        await SettleAfterInput(tab, ct);
        return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { answered = true, kind, accepted = accept }, BridgeJson.Options), tab.Info);
    });

    /// <summary>The operator answered the dialog in the bar above the page. Returns false if it had already gone.</summary>
    public bool OperatorAnswerDialog(BrowserTab tab, bool accept, string? text)
    {
        if (tab.Dialog is not { } open || !tab.AnswerDialog(open.Id, accept, text)) return false;
        TabStateChanged?.Invoke(this, tab);
        DialogChanged?.Invoke(this, tab);
        return true;
    }

    public Task<IReadOnlyList<PageTable>> GetTablesAsync(string tabId, int maxRows, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        var el = await Agent(tab, $"tables({maxRows})");
        var tables = el.GetProperty("tables").Deserialize<List<PageTable>>(BridgeJson.Options) ?? [];
        return (IReadOnlyList<PageTable>)tables.Select(t => t with
        {
            Name = Redactor.RedactText(t.Name),
            Headers = t.Headers.Select(h => Redactor.RedactText(h) ?? "").ToList(),
            Rows = t.Rows.Select(r => (IReadOnlyList<string>)r.Select(c => Redactor.RedactText(c) ?? "").ToList()).ToList(),
            FrameUrl = Redactor.RedactUrl(t.FrameUrl),
        }).ToList();
    });

    /// <summary>
    /// Crops the visible part of the page around the target (and drop target). Uses the viewport as it is: nothing is
    /// scrolled or resized, so the page can't tell. Returns null when the target isn't on screen or can't be captured.
    /// </summary>
    public Task<TargetPreview?> CaptureTargetPreviewAsync(string tabId, ElementInfo target, ElementInfo? destination, CancellationToken ct) => OnUi(async () =>
    {
        var tab = RequireTab(tabId);
        if (tab.Core is not { } core || tab.Dialog is not null || tab.Crashed) return null;
        if (FrameSnapshots.TryParseRef(target.Ref, out _, out _) || FrameSnapshots.TryParseRef(destination?.Ref, out _, out _)) return null;
        var r = await Agent(tab, $"previewRects({J(target.Ref)}, {J(destination?.Ref)}, {tab.Generation})");
        double vw = r.GetProperty("vw").GetDouble(), vh = r.GetProperty("vh").GetDouble();
        double pageX = r.GetProperty("pageX").GetDouble(), pageY = r.GetProperty("pageY").GetDouble();
        var boxes = r.GetProperty("boxes").EnumerateArray()
            .Select(b => (X: b.GetProperty("x").GetDouble(), Y: b.GetProperty("y").GetDouble(), W: b.GetProperty("w").GetDouble(), H: b.GetProperty("h").GetDouble())).ToList();
        if (boxes.Count == 0 || boxes.Any(b => b.W <= 0 || b.H <= 0)) return null;
        const double pad = 80;
        double left = Math.Max(0, boxes.Min(b => b.X) - pad), top = Math.Max(0, boxes.Min(b => b.Y) - pad);
        double right = Math.Min(vw, boxes.Max(b => b.X + b.W) + pad), bottom = Math.Min(vh, boxes.Max(b => b.Y + b.H) + pad);
        if (right - left < 8 || bottom - top < 8) return null; // not on screen
        double width = right - left, height = bottom - top;
        var scale = Math.Min(1.0, Math.Min(900 / width, 500 / height));
        var call = core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
            J(new { format = "png", clip = new { x = pageX + left, y = pageY + top, width, height, scale } }));
        if (await Task.WhenAny(call, Task.Delay(3000, ct)) != call) return null;
        using var doc = JsonDocument.Parse(await call);
        var png = Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString()!);
        if (png.Length < 24) return null;
        int imgW = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
        int imgH = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
        double kx = imgW / width, ky = imgH / height;
        var labels = new[] { "target", "drop here" };
        var outBoxes = boxes.Select((b, i) => new PreviewBox((b.X - left) * kx, (b.Y - top) * ky, b.W * kx, b.H * ky, labels[Math.Min(i, 1)])).ToList();
        return new TargetPreview(png, imgW, imgH, outBoxes);
    });

    private async Task<ActionExecutionResult> NavigateAndWait(BrowserTab tab, Action start, CancellationToken ct, bool sameDocumentOk = false)
    {
        var genBefore = tab.Generation;
        var wait = tab.ExpectNavigation();
        start();
        var timeout = Task.Delay(Options.NavigationTimeout, ct);
        var done = await Task.WhenAny(wait, timeout);
        if (done != wait)
        {
            if (sameDocumentOk && tab.Generation != genBefore) { tab.CancelNavigationWait(); return ActionExecutionResult.Ok(null, tab.Info); }
            ct.ThrowIfCancellationRequested();
            return ActionExecutionResult.Fail(ErrorCodes.Timeout, "Navigation did not complete within the timeout; the page may still be loading.", uncertain: true);
        }
        var e = await wait;
        if (e is null) return ActionExecutionResult.Fail(ErrorCodes.NavigationFailed, "Navigation was superseded or the tab crashed.", uncertain: true);
        if (!e.IsSuccess && e.HttpStatusCode >= 400)
            return ActionExecutionResult.Fail(ErrorCodes.NavigationFailed, $"The page loaded with HTTP {e.HttpStatusCode}.");
        if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            return ActionExecutionResult.Fail(ErrorCodes.NavigationFailed, $"Navigation failed: {e.WebErrorStatus}. Embedded sign-in or conditional access may reject WebView2; the bridge will not bypass it.");
        return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { httpStatus = e.HttpStatusCode }), tab.Info);
    }

    /// <summary>Viewport point at the centre of the element (scrolled into view; refused if something covers it).</summary>
    private async Task<(double X, double Y, string? Error)> PointFor(BrowserTab tab, BrowserActionRequest action, ElementInfo? resolved, long gen, CancellationToken ct, string verb = "clicked")
    {
        if (resolved is null)
        {
            if (action.Target?.IsCoordinate != true) return (0, 0, "No target resolved.");
            return (action.Target.X!.Value, action.Target.Y!.Value, null); // last resort: coordinates
        }
        if (FrameSnapshots.TryParseRef(resolved.Ref, out var frameId, out var inner))
        {
            var point = await FramePoint(tab, RequireFrame(tab, frameId), inner, gen, ct);
            return (point.X, point.Y, point.Error);
        }
        var prep = await Agent(tab, $"prepareClick({J(resolved.Ref)}, {gen})");
        if (prep.GetProperty("obscured").GetBoolean())
            return (0, 0, $"Element is covered by {prep.GetProperty("obscuredBy").GetString()}; nothing was {verb}.");
        return (prep.GetProperty("x").GetDouble(), prep.GetProperty("y").GetDouble(), null);
    }

    private static Task Mouse(CoreWebView2 core, string type, double x, double y, int mods, string button = "none", int clickCount = 0, int buttons = 0) =>
        core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", J(new { type, x, y, modifiers = mods, button, clickCount, buttons }));

    private async Task<ActionExecutionResult> Click(BrowserTab tab, BrowserActionRequest action, ElementInfo? resolved, long gen, CancellationToken ct, int clicks = 1, string button = "left")
    {
        var core = tab.Core!;
        var (x, y, error) = await PointFor(tab, action, resolved, gen, ct);
        if (error is not null) return ActionExecutionResult.Fail(resolved is null ? ErrorCodes.ElementNotFound : ErrorCodes.ElementNotInteractable, error);
        var genBefore = tab.Generation;
        var nav = tab.ExpectNavigation();
        var mods = Modifiers(action.Modifiers);
        var held = button == "right" ? 2 : 1;
        try
        {
            await Mouse(core, "mouseMoved", x, y, mods);
            for (var n = 1; n <= clicks; n++)
            {
                await Mouse(core, "mousePressed", x, y, mods, button, n, held);
                await Mouse(core, "mouseReleased", x, y, mods, button, n);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "CDP click failed; falling back to DOM click");
            if (resolved is null || clicks != 1 || button != "left") return ActionExecutionResult.Fail(ErrorCodes.BrowserUnavailable, "Input dispatch failed.", uncertain: true);
            await AgentFor(tab, resolved.Ref, x => $"domClick({J(x)}, {gen})");
        }
        // A click may start a document load: wait briefly for it to start, then for it to finish (bounded).
        // Same-document changes (SPA pushState, fragments) bump the generation but never raise NavigationCompleted.
        await Task.Delay(250, ct);
        if (tab.IsLoading)
        {
            var finished = await Task.WhenAny(nav, Task.Delay(Options.NavigationTimeout, ct));
            if (finished != nav && tab.IsLoading)
                return ActionExecutionResult.Fail(ErrorCodes.Timeout, "Clicked; the resulting navigation did not finish in time.", uncertain: true);
        }
        else tab.CancelNavigationWait();
        await SettleAfterInput(tab, ct);
        return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { clicked = true, clicks, button, x, y, navigated = tab.Generation != genBefore }), tab.Info);
    }

    private async Task<ActionExecutionResult> Hover(BrowserTab tab, BrowserActionRequest action, ElementInfo resolved, long gen, CancellationToken ct)
    {
        var (x, y, error) = await PointFor(tab, action, resolved, gen, ct, "hovered");
        if (error is not null) return ActionExecutionResult.Fail(ErrorCodes.ElementNotInteractable, error);
        // Approach from just outside so mouseenter/mouseover fire even if the pointer was already nearby.
        await Mouse(tab.Core!, "mouseMoved", Math.Max(0, x - 40), Math.Max(0, y - 40), 0);
        await Mouse(tab.Core!, "mouseMoved", x, y, 0);
        await SettleAfterInput(tab, ct);
        return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { hovered = true, x, y }), tab.Info);
    }

    /// <summary>Real mouse drag (press, move in steps, release): works for HTML5 drag-and-drop and mouse-based drag libraries.</summary>
    private async Task<ActionExecutionResult> Drag(BrowserTab tab, BrowserActionRequest action, ElementInfo resolved, long gen, CancellationToken ct)
    {
        var dest = await ResolveIn(tab, action.Destination!, gen);
        if (FrameSnapshots.TryParseRef(resolved.Ref, out _, out _) || FrameSnapshots.TryParseRef(dest.Ref, out _, out _))
            return ActionExecutionResult.Fail(ErrorCodes.Unsupported, "Drag inside a cross-origin frame isn't supported.");
        var p = await Agent(tab, $"dragPoints({J(resolved.Ref)}, {J(dest.Ref)}, {gen})");
        double x1 = p.GetProperty("x1").GetDouble(), y1 = p.GetProperty("y1").GetDouble(), x2 = p.GetProperty("x2").GetDouble(), y2 = p.GetProperty("y2").GetDouble();
        var core = tab.Core!;
        await Mouse(core, "mouseMoved", x1, y1, 0);
        await Mouse(core, "mousePressed", x1, y1, 0, "left", 1, 1);
        const int steps = 12;
        for (var i = 1; i <= steps; i++)
        {
            await Mouse(core, "mouseMoved", x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps, 0, "left", 0, 1);
            await Task.Delay(25, ct);
        }
        await Task.Delay(100, ct);
        await Mouse(core, "mouseReleased", x2, y2, 0, "left", 1);
        await SettleAfterInput(tab, ct);
        return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { dragged = true, from = new { x = x1, y = y1 }, to = new { x = x2, y = y2 }, dropTarget = dest.Ref }), tab.Info);
    }

    /// <summary>
    /// Clicks the target with Chromium's file chooser intercepted, then hands the chooser the approved files. Works for a
    /// file field and for upload buttons that open a hidden one. No native dialog is shown.
    /// </summary>
    private async Task<ActionExecutionResult> Upload(BrowserTab tab, BrowserActionRequest action, ElementInfo resolved, long gen, CancellationToken ct)
    {
        if (FrameSnapshots.TryParseRef(resolved.Ref, out _, out _))
            return ActionExecutionResult.Fail(ErrorCodes.Unsupported, "Uploading inside a cross-origin frame isn't supported.");
        var files = action.Files!;
        var core = tab.Core!;
        var opened = new TaskCompletionSource<(long Node, string Mode)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = core.GetDevToolsProtocolEventReceiver("Page.fileChooserOpened");
        void OnChooser(object? s, CoreWebView2DevToolsProtocolEventReceivedEventArgs e)
        {
            using var d = JsonDocument.Parse(e.ParameterObjectAsJson);
            var node = d.RootElement.TryGetProperty("backendNodeId", out var b) ? b.GetInt64() : 0;
            var mode = d.RootElement.TryGetProperty("mode", out var m) ? m.GetString() ?? "" : "";
            opened.TrySetResult((node, mode));
        }
        receiver.DevToolsProtocolEventReceived += OnChooser;
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", J(new { enabled = true }));
            var (x, y, error) = await PointFor(tab, action, resolved, gen, ct);
            if (error is not null) return ActionExecutionResult.Fail(ErrorCodes.ElementNotInteractable, error);
            await Mouse(core, "mouseMoved", x, y, 0);
            await Mouse(core, "mousePressed", x, y, 0, "left", 1, 1);
            await Mouse(core, "mouseReleased", x, y, 0, "left", 1);
            if (await Task.WhenAny(opened.Task, Task.Delay(5000, ct)) != opened.Task)
                return ActionExecutionResult.Fail(ErrorCodes.ElementNotInteractable,
                    "Clicking the target didn't open a file chooser, so nothing was uploaded. Target the page's upload button or file field.");
            var (nodeId, mode) = opened.Task.Result;
            if (nodeId == 0) return ActionExecutionResult.Fail(ErrorCodes.Unsupported, "The file chooser didn't identify its file field; nothing was uploaded.");
            if (mode == "selectSingle" && files.Count > 1)
                return ActionExecutionResult.Fail(ErrorCodes.InvalidRequest, $"This field takes one file; {files.Count} were given. Nothing was uploaded.");
            await core.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles", J(new { files, backendNodeId = nodeId }));
            await SettleAfterInput(tab, ct);
            return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { uploaded = files.Count, names = files.Select(Path.GetFileName).ToArray() }), tab.Info);
        }
        finally
        {
            receiver.DevToolsProtocolEventReceived -= OnChooser;
            try { await core.CallDevToolsProtocolMethodAsync("Page.setInterceptFileChooserDialog", J(new { enabled = false })); }
            catch (Exception ex) { _log.LogDebug(ex, "Turning off file chooser interception"); }
        }
    }

    /// <summary>
    /// Top-viewport click point for an element inside a cross-origin child frame: the frame announces itself to the top
    /// document (postMessage with a random nonce), the top document reports where that iframe is, and the frame reports
    /// the element position inside it. Both documents hit-test, so overlays in either one stop the click.
    /// </summary>
    private async Task<(double X, double Y, string? Error)> FramePoint(BrowserTab tab, CoreWebView2Frame frame, string inner, long gen, CancellationToken ct)
    {
        var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var announced = await FrameAgent(frame, $"announce({J(nonce)})");
        if (!announced.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            return (0, 0, "Only frames placed directly in the page can be clicked; this frame is nested inside another frame.");
        JsonElement rect = default;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(50, ct);
            try { rect = await Agent(tab, $"frameRect({J(nonce)}, true)"); break; }
            catch (BridgeException ex) when (ex.Code == ErrorCodes.ElementNotFound && i < 19) { }
        }
        if (!rect.GetProperty("visible").GetBoolean()) return (0, 0, "The frame is not visible.");
        var prep = await FrameAgent(frame, $"prepareClick({J(inner)}, {gen})");
        if (prep.GetProperty("obscured").GetBoolean())
            return (0, 0, $"Element is covered by {prep.GetProperty("obscuredBy").GetString()} inside the frame; nothing was clicked.");
        rect = await Agent(tab, $"frameRect({J(nonce)}, false)"); // after scrolling inside the frame
        var x = rect.GetProperty("x").GetDouble() + prep.GetProperty("x").GetDouble();
        var y = rect.GetProperty("y").GetDouble() + prep.GetProperty("y").GetDouble();
        var hit = await Agent(tab, $"frameHit({J(nonce)}, {x.ToString(System.Globalization.CultureInfo.InvariantCulture)}, {y.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        if (!hit.GetProperty("hit").GetBoolean())
            return (0, 0, $"The frame is covered by {hit.GetProperty("obscuredBy").GetString()} at that point (or the element is outside the frame's visible area); nothing was clicked.");
        return (x, y, null);
    }

    /// <summary>
    /// Custom dropdowns: opens the control with a real click (typing the text to filter when it's a text box), finds the
    /// visible option by its name (exact, then starts-with, then contains; never a guess between different options),
    /// clicks it, and reports what the control shows afterwards. A native select is handled like select.
    /// </summary>
    private async Task<ActionExecutionResult> Choose(BrowserTab tab, BrowserActionRequest action, ElementInfo resolved, long gen, CancellationToken ct)
    {
        if (FrameSnapshots.TryParseRef(resolved.Ref, out _, out _))
            return ActionExecutionResult.Fail(ErrorCodes.Unsupported, "choose inside a cross-origin frame isn't supported; use click on the dropdown, then click the option.");
        var text = action.Value!;
        var core = tab.Core!;
        var info = await Agent(tab, $"chooseInfo({J(resolved.Ref)}, {gen})");
        if (info.GetProperty("native").GetBoolean())
        {
            var r = await Agent(tab, $"select({J(resolved.Ref)}, {gen}, {J(new[] { text })})");
            return ActionExecutionResult.Ok(r, tab.Info);
        }

        async Task<string?> ClickRef(string reference, string verb)
        {
            var prep = await Agent(tab, $"prepareClick({J(reference)}, {gen})");
            if (prep.GetProperty("obscured").GetBoolean()) return $"The {verb} is covered by {prep.GetProperty("obscuredBy").GetString()}; nothing was chosen.";
            double x = prep.GetProperty("x").GetDouble(), y = prep.GetProperty("y").GetDouble();
            await Mouse(core, "mouseMoved", x, y, 0);
            await Mouse(core, "mousePressed", x, y, 0, "left", 1, 1);
            await Mouse(core, "mouseReleased", x, y, 0, "left", 1);
            return null;
        }

        var editable = info.GetProperty("editable").GetBoolean();
        if (editable)
        {
            // Type-ahead box: click to focus (and open), then type the text so the list filters to it.
            if (await ClickRef(resolved.Ref, "dropdown") is { } covered) return ActionExecutionResult.Fail(ErrorCodes.ElementNotInteractable, covered);
            await Agent(tab, $"focusAndClear({J(resolved.Ref)}, {gen})");
            await core.CallDevToolsProtocolMethodAsync("Input.insertText", J(new { text }));
        }
        else if (!info.GetProperty("expanded").GetBoolean())
        {
            if (await ClickRef(resolved.Ref, "dropdown") is { } covered) return ActionExecutionResult.Fail(ErrorCodes.ElementNotInteractable, covered);
        }

        // Lists often open after an animation or a server lookup: look for the option for a few seconds.
        JsonElement found = default;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do
        {
            await Task.Delay(150, ct);
            try { found = await Agent(tab, $"findOption({J(resolved.Ref)}, {gen}, {J(text)})"); }
            catch (BridgeException) { await SendKey(core, "Escape", null); throw; } // ambiguous or disabled: close the list
        } while (!found.GetProperty("found").GetBoolean() && DateTime.UtcNow < deadline);

        if (!found.GetProperty("found").GetBoolean())
        {
            await SendKey(core, "Escape", null); // leave the page as it was: close the list
            var options = found.GetProperty("options").EnumerateArray().Select(o => o.GetString()).ToList();
            return ActionExecutionResult.Fail(ErrorCodes.ElementNotFound, options.Count == 0
                ? "No list of options appeared after opening the dropdown, so nothing was chosen. Take a snapshot: it may need a click on a different part of the control."
                : $"No option matches \"{Redactor.Truncate(text, 80)}\", so nothing was chosen. Visible options: {string.Join(", ", options.Take(20).Select(o => $"\"{Redactor.Truncate(o, 60)}\""))}.");
        }
        var chosen = found.GetProperty("name").GetString() ?? text;
        if (await ClickRef(found.GetProperty("ref").GetString()!, "option") is { } hidden)
        {
            await SendKey(core, "Escape", null);
            return ActionExecutionResult.Fail(ErrorCodes.ElementNotInteractable, hidden);
        }
        await SettleAfterInput(tab, ct);

        // Report what the control shows now. "verified" is false when the page doesn't display the choice where the
        // bridge can see it (for example, chips elsewhere): check with a snapshot before relying on it.
        var after = await Agent(tab, $"chooseInfo({J(resolved.Ref)}, {gen})");
        var shown = after.GetProperty("shown").GetString() ?? "";
        var around = after.GetProperty("around").GetString() ?? "";
        var verified = shown.Contains(chosen, StringComparison.OrdinalIgnoreCase) || around.Contains(chosen, StringComparison.OrdinalIgnoreCase);
        return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new
        {
            chosen = Redactor.RedactText(chosen), verified, shown = Redactor.Truncate(Redactor.RedactText(shown.Length > 0 ? shown : around), 200),
        }, BridgeJson.Options), tab.Info);
    }

    private async Task<ActionExecutionResult> Fill(BrowserTab tab, BrowserActionRequest action, ElementInfo resolved, long gen, CancellationToken ct)
    {
        var core = tab.Core!;
        await AgentFor(tab, resolved.Ref, x => $"focusAndClear({J(x)}, {gen})");
        var value = action.Value ?? "";
        try
        {
            // Native-like input through CDP so frameworks see real input events.
            if (value.Length > 0) await core.CallDevToolsProtocolMethodAsync("Input.insertText", J(new { text = value }));
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "insertText failed; using value setter");
            await AgentFor(tab, resolved.Ref, x => $"setValue({J(x)}, {gen}, {J(value)})");
        }
        var committed = await AgentFor(tab, resolved.Ref, x => $"commit({J(x)}, {gen})");
        if (committed.GetProperty("valueLength").GetInt32() != value.Length)
        {
            // Some controls reformat or reject input: retry once with the native setter, then report what we observed.
            await AgentFor(tab, resolved.Ref, x => $"setValue({J(x)}, {gen}, {J(value)})");
            committed = await AgentFor(tab, resolved.Ref, x => $"commit({J(x)}, {gen})");
        }
        await SettleAfterInput(tab, ct);
        var result = resolved.Sensitive
            ? JsonSerializer.SerializeToElement(new { filled = true, valueLength = committed.GetProperty("valueLength").GetInt32(), note = "sensitive field: value not echoed" })
            : committed;
        return ActionExecutionResult.Ok(result, tab.Info);
    }

    private static int Modifiers(IReadOnlyList<string>? mods)
    {
        var m = 0;
        foreach (var s in mods ?? [])
            m |= s.ToLowerInvariant() switch { "alt" => 1, "control" or "ctrl" => 2, "meta" => 4, "shift" => 8, _ => 0 };
        return m;
    }

    private static readonly Dictionary<string, (string Code, int Vk, string? Text)> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = ("Enter", 13, "\r"), ["Tab"] = ("Tab", 9, null), ["Escape"] = ("Escape", 27, null), ["Esc"] = ("Escape", 27, null),
        ["Backspace"] = ("Backspace", 8, null), ["Delete"] = ("Delete", 46, null), ["ArrowUp"] = ("ArrowUp", 38, null),
        ["ArrowDown"] = ("ArrowDown", 40, null), ["ArrowLeft"] = ("ArrowLeft", 37, null), ["ArrowRight"] = ("ArrowRight", 39, null),
        ["Home"] = ("Home", 36, null), ["End"] = ("End", 35, null), ["PageUp"] = ("PageUp", 33, null), ["PageDown"] = ("PageDown", 34, null),
        ["Space"] = ("Space", 32, " "),
    };

    private static async Task SendKey(CoreWebView2 core, string key, IReadOnlyList<string>? modifiers)
    {
        var mods = Modifiers(modifiers);
        string code; int vk; string? text;
        if (KeyMap.TryGetValue(key, out var k)) (code, vk, text) = k;
        else if (key.Length == 1)
        {
            var ch = key[0];
            code = char.IsLetter(ch) ? "Key" + char.ToUpperInvariant(ch) : char.IsDigit(ch) ? "Digit" + ch : "";
            vk = char.ToUpperInvariant(ch);
            text = (mods & ~8) == 0 ? key : null;
        }
        else throw new BridgeException(ErrorCodes.InvalidRequest, $"Unsupported key '{key}'.");
        var keyName = key.Equals("Space", StringComparison.OrdinalIgnoreCase) ? " " : key.Equals("Esc", StringComparison.OrdinalIgnoreCase) ? "Escape" : key;
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", J(new { type = text is null ? "rawKeyDown" : "keyDown", key = keyName, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, text, unmodifiedText = text, modifiers = mods }));
        await core.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", J(new { type = "keyUp", key = keyName, code, windowsVirtualKeyCode = vk, nativeVirtualKeyCode = vk, modifiers = mods }));
    }

    /// <summary>Lets page reactions run (bounded) so the result reflects post-action state.</summary>
    private static async Task SettleAfterInput(BrowserTab tab, CancellationToken ct)
    {
        await Task.Delay(150, ct);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (tab.IsLoading && DateTime.UtcNow < deadline) await Task.Delay(100, ct);
    }

    private async Task<ActionExecutionResult> Wait(BrowserTab tab, BrowserActionRequest action, CancellationToken ct)
    {
        var w = action.Wait!;
        var timeout = TimeSpan.FromMilliseconds(action.TimeoutMs is > 0 ? action.TimeoutMs.Value : 10_000);
        var deadline = DateTime.UtcNow + timeout;
        string? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var ok = true;
            if (w.State is "load" or "idle") ok &= !tab.IsLoading;
            if (ok && (w.TextContains is not null || w.UrlContains is not null || w.State == "idle"))
            {
                try
                {
                    var s = await Agent(tab, $"waitState({tab.Generation}, {J(w.TextContains)}, {J(w.UrlContains)}, {(w.Gone ? "true" : "false")})");
                    if (w.TextContains is not null) ok &= s.GetProperty("text").GetBoolean();
                    if (w.UrlContains is not null) ok &= s.GetProperty("urlMatch").GetBoolean();
                    if (w.State == "idle") ok &= s.GetProperty("idleMs").GetDouble() >= 500 && s.GetProperty("ready").GetString() == "complete";
                }
                catch (BridgeException ex) { ok = false; last = ex.Message; }
            }
            if (ok && w.Element is not null)
            {
                try
                {
                    var visible = (await ResolveIn(tab, w.Element, tab.Generation)).Visible;
                    ok &= w.Gone ? !visible : visible;
                }
                catch (BridgeException ex) when (ex.Code is ErrorCodes.ElementNotFound or ErrorCodes.StaleElement)
                {
                    ok &= w.Gone;
                    last = ex.Message;
                }
                catch (BridgeException ex) when (ex.Code == ErrorCodes.AmbiguousTarget) { ok &= !w.Gone; }
            }
            if (ok) return ActionExecutionResult.Ok(JsonSerializer.SerializeToElement(new { satisfied = true }), tab.Info);
            await Task.Delay(100, ct);
        }
        return ActionExecutionResult.Fail(ErrorCodes.Timeout, $"Wait condition not met within {timeout.TotalSeconds:0.#}s. {last}");
    }

    public Task StopAllAsync() => OnUi(() =>
    {
        foreach (var t in Tabs)
        {
            try { t.Core?.Stop(); } catch (Exception) { }
            t.CancelNavigationWait();
        }
        return Task.CompletedTask;
    });
}
