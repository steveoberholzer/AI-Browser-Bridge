using System.IO;
using System.Windows;
using System.Windows.Threading;
using Bridge.Api;
using Bridge.Audit;
using Bridge.Browser;
using Bridge.Core.Models;
using Bridge.Core.Contracts;
using Bridge.Core.Util;
using Bridge.Desktop.ViewModels;
using Bridge.Desktop.Views;
using Bridge.Governance;
using Bridge.Knowledge;
using Bridge.Operator;
using Bridge.Recording;
using Microsoft.Extensions.Logging;

namespace Bridge.Desktop;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private BridgeApiHost? _api;
    private BridgeRuntime? _runtime;
    private DispatcherTimer? _timer;
    private ILoggerFactory? _logs;
    private SqliteAuditWriter? _audit;

    public static string OperatorIdentity { get; } = $"operator:{Environment.UserName}";

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            _logs?.CreateLogger("App").LogError(ex.Exception, "Unhandled UI exception");
            MessageBox.Show("An unexpected error occurred: " + ex.Exception.Message, "AI Browser Bridge", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        _singleInstance = new Mutex(true, $@"Local\AiBrowserBridge-{Environment.UserName}-{Ids.Sha256Hex(BridgePaths.DataRoot)[..12]}", out var first);
        if (!first)
        {
            MessageBox.Show("AI Browser Bridge is already running for this user and data folder.", "AI Browser Bridge", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }

        if (WebViewBrowserController.RuntimeVersion() is null)
        {
            MessageBox.Show("The Microsoft Edge WebView2 Runtime is not installed.\n\nInstall the Evergreen WebView2 Runtime from Microsoft and start AI Browser Bridge again. " +
                            "For a portable copy you can instead put a Fixed Version WebView2 runtime in the \"webview2\" folder next to AiBrowserBridge.exe. " +
                            "The bridge does not install system components itself.", "AI Browser Bridge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(3);
            return;
        }

        var settings = AppSettings.Load();
        Directory.CreateDirectory(BridgePaths.DataRoot);
        UserOnlyAcl.ApplyToDirectory(BridgePaths.DataRoot);
        _logs = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(new FileLoggerProvider(BridgePaths.Logs, LogLevel.Information, settings.LogRetentionDays)));
        var log = _logs.CreateLogger("App");
        log.LogInformation("Starting AI Browser Bridge {Version}; WebView2 {Runtime}; data {DataRoot}{Portable}", BuildInfo.Current.Display,
            WebViewBrowserController.RuntimeVersion(), BridgePaths.DataRoot, BridgePaths.IsPortable ? " (portable)" : "");
        ApplyTheme(settings.Theme);
        // Dark title bars follow the theme for every window, including ones opened later.
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
            WindowTheming.Apply((Window)s, settings.Theme == "Dark")));

        _splash = new SplashWindow(BuildInfo.Current);
        _splash.Show();
        var splashShown = DateTime.UtcNow;
        try
        {
            await ComposeAsync(settings, log, splashShown);
        }
        catch (Exception ex)
        {
            CloseSplash();
            log.LogCritical(ex, "Startup failed");
            MessageBox.Show("AI Browser Bridge could not start: " + ex.Message, "AI Browser Bridge", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private SplashWindow? _splash;

    /// <summary>Shows a start-up step on the splash and lets it paint before the (synchronous) step runs.</summary>
    private async Task SplashStatusAsync(string text)
    {
        if (_splash is null) return;
        _splash.SetStatus(text);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private void CloseSplash()
    {
        _splash?.Close();
        _splash = null;
    }

    private async Task ComposeAsync(AppSettings settings, ILogger log, DateTime splashShown)
    {
        await SplashStatusAsync("Opening local databases…");
        IClockHolder.Clock = new SystemClock();
        var clock = IClockHolder.Clock;
        var db = new BridgeDatabase(BridgePaths.KnowledgeDb);
        UserOnlyAcl.ApplyToFile(BridgePaths.KnowledgeDb);
        _audit = new SqliteAuditWriter(BridgePaths.AuditDb, clock);
        UserOnlyAcl.ApplyToFile(BridgePaths.AuditDb);
        Directory.CreateDirectory(BridgePaths.Uploads); // files agents may upload from (besides Documents, Desktop, Downloads)
        var events = new EventBus(clock);
        var profiles = new SqliteProfileStore(db);
        var knowledge = new SqliteKnowledgeRepository(db, clock);
        var operatorChannel = new OperatorChannel(new SqliteMessageStore(db), events, clock);
        var recordings = new RecordingService(new SqliteRecordingStore(db), clock, _audit);
        var packs = new KnowledgePackService(knowledge, clock);

        await SplashStatusAsync("Preparing the browser…");
        var main = new MainWindow();
        var ui = new WpfDispatcher(Dispatcher);
        var prompts = new DesktopPrompts(main);
        BridgeRuntime? runtimeRef = null;
        var browser = new WebViewBrowserController(Dispatcher, prompts, () => runtimeRef?.Governance.Mode ?? OperatingMode.Supervised,
            new BrowserOptions { CaptureResponseHeaders = settings.CaptureResponseHeaders }, _logs!.CreateLogger<WebViewBrowserController>());

        _runtime = runtimeRef = new BridgeRuntime(browser, clock, events, _audit, profiles, new SqliteAgentStore(db), new SqliteTaskStore(db), new SqliteActionStore(db),
            new SqlitePolicyStore(db, clock), operatorChannel, new GovernanceSettings(), _logs!);
        var rt = _runtime;
        rt.Leases.Restrictions = OrgRestrictions.Load(log);
        // Cross-origin frame content is visible to agents only for origins the active profile allows (and org restrictions don't prohibit).
        browser.FrameOriginAllowed = origin =>
        {
            var profile = rt.Governance.Profile;
            if (profile is null || OriginUtil.InList(origin, rt.Leases.Restrictions.ProhibitedOriginPatterns)) return false;
            return profile.AllowedOrigins.Count == 0 || OriginUtil.InList(origin, profile.AllowedOrigins);
        };

        // Cross-component wiring
        browser.RecorderEvent += (_, raw) =>
        {
            try { recordings.Capture(raw); }
            catch (Exception ex) { log.LogWarning(ex, "Recorder capture failed"); }
        };
        browser.TabCrashed += (_, tabId) => rt.Dispatcher.OnTabCrashed(tabId);
        browser.TabStateChanged += (_, tab) => rt.Dispatcher.OnDocumentChanged(tab.TabId, tab.Generation);
        rt.Governance.Changed += (_, _) => _ = browser.SetReadOnlyBlockingAsync(rt.Governance.Mode == OperatingMode.ReadOnly);

        await _audit.WriteAsync("system", "app.started", operatorIdentity: OperatorIdentity,
            details: $"mode={rt.Governance.Mode}; leases are never restored across restart");

        // API host (loopback only)
        _api = new BridgeApiHost(new BridgeApiServices(rt.Dispatcher, rt.Agents, rt.Tasks, rt.Governance, rt.Leases, rt.Approvals, browser, rt.Operator,
            recordings, knowledge, events, clock), new BridgeApiOptions { Port = settings.ApiPort }, _logs!);

        var governance = new GovernanceViewModel(rt, ui, OperatorIdentity);
        var activity = new ActivityViewModel(rt, ui, OperatorIdentity, new SessionReports(new SessionReportStore(db), rt, _audit, OperatorIdentity));
        var chat = new ChatViewModel(rt, ui, OperatorIdentity);
        var teaching = new TeachingViewModel(recordings, () => rt.Governance.ProfileConfirmed ? rt.Governance.Profile : null, browser.SetRecordingAsync, ui);
        var knowledgeVm = new KnowledgeViewModel(knowledge, packs, events, OperatorIdentity, ui);
        var agents = new AgentsViewModel(rt, ui, OperatorIdentity);
        var auditVm = new AuditViewModel(_audit, ui);
        var vm = new MainViewModel(rt, browser, _api, recordings, settings, governance, activity, chat, teaching, knowledgeVm, agents, auditVm, ui, OperatorIdentity);
        vm.ThemeChanged += (_, _) => ApplyTheme(settings.Theme);
        vm.Diagnostics.EnvironmentInfo =
            $"AI Browser Bridge {BuildInfo.Current.Display}\nWebView2 runtime {WebViewBrowserController.RuntimeVersion()}{(BridgePaths.BundledWebView2Runtime is null ? "" : " (bundled)")}\n.NET {Environment.Version}\n" +
            $"Data folder {BridgePaths.DataRoot}{(BridgePaths.IsPortable ? " (portable mode)" : "")}\nOrg restrictions file {OrgRestrictions.FilePath} ({(File.Exists(OrgRestrictions.FilePath) ? "present" : "absent: defaults")})";
        prompts.Notifier = vm.Notify;
        var lastState = RecordingState.Stopped;
        recordings.Changed += (_, _) =>
        {
            var state = recordings.Active?.State ?? RecordingState.Stopped;
            if (state == RecordingState.Paused && lastState == RecordingState.Recording)
                ui.Post(() => vm.Notify("Recording paused. Steps taken while paused (including any automatic pause at a sign-in page) are not captured; credentials are never recorded.", false));
            lastState = state;
        };

        main.Initialise(vm, new PolicyEditorViewModel(rt, OperatorIdentity));
        await SplashStatusAsync("Starting the local agent API…");
        try { await _api.StartAsync(); }
        catch (Exception ex) { log.LogError(ex, "API failed to start"); vm.Notify("Agent API could not start: " + ex.Message, true); }

        // Keep the splash up long enough to be read (it would otherwise flash), then hand over to the main window.
        var shownFor = DateTime.UtcNow - splashShown;
        if (shownFor < TimeSpan.FromMilliseconds(1200)) await Task.Delay(TimeSpan.FromMilliseconds(1200) - shownFor);
        MainWindow = main;
        main.Show();
        CloseSplash();
        vm.RefreshStatus();

        // First run: create a local test-site profile so the demo works without configuration (DEV, loopback only).
        if (profiles.List().Count == 0)
        {
            profiles.Save(new BrowserProfile
            {
                Id = Ids.New("profile"), DisplayName = "Local Test Site", Customer = "Internal", Environment = EnvironmentKind.Dev,
                AllowedOrigins = ["http://127.0.0.1:5199", "http://localhost:5199"], HomeUrl = "http://127.0.0.1:5199/", CreatedUtc = clock.UtcNow,
            });
            vm.ReloadProfiles();
        }
        var startProfile = profiles.List().FirstOrDefault(p => p.Id == settings.LastProfileId) ?? profiles.List().FirstOrDefault();
        // Startup never confirms the profile: the operator confirms before agents can act (safe mode on launch / crash recovery).
        if (startProfile is not null) await vm.SwitchProfileAsync(startProfile, confirmed: false);

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            try { rt.Tick(); governance.Tick(); }
            catch (Exception ex) { log.LogWarning(ex, "Housekeeping tick failed"); }
        };
        _timer.Start();
    }

    public void ApplyTheme(string theme)
    {
        var dicts = Resources.MergedDictionaries;
        var uri = new Uri($"Themes/{(theme == "Dark" ? "Dark" : "Light")}.xaml", UriKind.Relative);
        dicts[0] = new ResourceDictionary { Source = uri };
        foreach (Window w in Windows) WindowTheming.Apply(w, theme == "Dark");
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _timer?.Stop();
        try
        {
            if (_runtime is not null)
            {
                _runtime.Leases.RevokeAll("application exit", "system");
                if (_audit is not null)
                    await _audit.WriteAsync("system", "app.exited", operatorIdentity: OperatorIdentity);
            }
            if (_api is not null) await _api.DisposeAsync();
            _runtime?.Dispose();
        }
        catch (Exception) { }
        _logs?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}

/// <summary>Holds the process clock (single instance; tests construct their own).</summary>
internal static class IClockHolder
{
    public static Core.Contracts.IClock Clock { get; set; } = new SystemClock();
}

/// <summary>Operator prompts for browser-initiated requests; they default to "No".</summary>
public sealed class DesktopPrompts(Window owner) : IBrowserHostPrompts
{
    public Action<string, bool>? Notifier { get; set; }

    public Task<bool> ConfirmDownloadAsync(string profileName, string url, string fileName) =>
        Views.OperatorPromptWindow.AskAsync(owner, "Download",
            $"A page wants to download a file.\n\nFile: {fileName}\nFrom: {url}\nProfile: {profileName}\n\nSave it to this profile's downloads folder? (Agents cannot answer this prompt.)",
            "Save file", "Don't save");

    public Task<bool> ConfirmPermissionAsync(string origin, string permission) =>
        Views.OperatorPromptWindow.AskAsync(owner, "Site permission",
            $"{origin} requests permission: {permission}.\n\nAllow it for this page? (Agents cannot answer this prompt.)",
            "Allow", "Block");

    public void Notify(string message, bool warning)
    {
        if (owner.Dispatcher.CheckAccess()) Notifier?.Invoke(message, warning);
        else owner.Dispatcher.BeginInvoke(() => Notifier?.Invoke(message, warning));
    }
}
