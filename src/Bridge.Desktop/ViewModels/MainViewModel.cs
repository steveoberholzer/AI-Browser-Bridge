using System.Collections.ObjectModel;
using Bridge.Api;
using Bridge.Browser;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bridge.Desktop.ViewModels;

public sealed partial class DiagnosticsViewModel : ObservableObject
{
    public ObservableCollection<ConsoleEntry> Console { get; } = [];
    public ObservableCollection<NetworkEntry> Network { get; } = [];
    [ObservableProperty] private string _environmentInfo = "";

    public void Refresh(BrowserTab? tab)
    {
        Console.Clear();
        Network.Clear();
        if (tab is null) return;
        foreach (var c in tab.Console.Snapshot(300).Reverse()) Console.Add(c);
        foreach (var n in tab.Network.Snapshot(500).Reverse()) Network.Add(n);
    }
}

public sealed partial class MainViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly WebViewBrowserController _browser;
    private readonly BridgeApiHost _api;
    private readonly IRecordingService _recordings;
    private readonly AppSettings _settings;
    public bool DesktopNotifications => _settings.DesktopNotifications;
    private readonly IUiDispatcher _ui;
    private bool _switching;

    public MainViewModel(BridgeRuntime rt, WebViewBrowserController browser, BridgeApiHost api, IRecordingService recordings, AppSettings settings,
        GovernanceViewModel governance, ActivityViewModel activity, ChatViewModel chat, TeachingViewModel teaching, KnowledgeViewModel knowledge,
        AgentsViewModel agents, AuditViewModel audit, IUiDispatcher ui, string operatorIdentity)
    {
        _rt = rt; _browser = browser; _api = api; _recordings = recordings; _settings = settings; _ui = ui;
        Governance = governance; Activity = activity; Chat = chat; Teaching = teaching; Knowledge = knowledge; Agents = agents; Audit = audit;
        OperatorIdentity = operatorIdentity;
        _isDark = settings.Theme == "Dark";
        foreach (var p in rt.Profiles.List()) Profiles.Add(p);
        browser.ActiveTabChanged += (_, t) => ui.Post(() => { OnPropertyChanged(nameof(ActiveTab)); Address = t?.Url ?? ""; RefreshStatus(); RefreshDialog(); });
        browser.DialogChanged += (_, t) => ui.Post(RefreshDialog);
        browser.TabStateChanged += (_, t) => ui.Post(() => { if (t == browser.ActiveTab && !AddressFocused) Address = t.Url; RefreshStatus(); });
        rt.Governance.Changed += (_, _) => ui.Post(RefreshStatus);
        rt.Tasks.Changed += (_, _) => ui.Post(RefreshStatus);
        rt.Agents.Changed += (_, _) => ui.Post(RefreshStatus);
        recordings.Changed += (_, _) => ui.Post(RefreshStatus);
        RefreshStatus();
    }

    public string OperatorIdentity { get; }
    public GovernanceViewModel Governance { get; }
    public ActivityViewModel Activity { get; }
    public ChatViewModel Chat { get; }
    public TeachingViewModel Teaching { get; }
    public KnowledgeViewModel Knowledge { get; }
    public AgentsViewModel Agents { get; }
    public AuditViewModel Audit { get; }
    public DiagnosticsViewModel Diagnostics { get; } = new();
    public BridgeRuntime Runtime => _rt;
    public WebViewBrowserController Browser => _browser;
    public ObservableCollection<BrowserTab> Tabs => _browser.Tabs;
    public BrowserTab? ActiveTab => _browser.ActiveTab;

    // ---- page dialog bar (alert / confirm / prompt / leave page on the active tab)
    public PageDialog? ActiveDialog => _browser.ActiveTab?.Dialog;
    public bool HasDialog => ActiveDialog is not null;
    public string DialogHeading => ActiveDialog?.Kind switch
    {
        DialogKinds.Confirm => "This page asks you to confirm:",
        DialogKinds.Prompt => "This page asks for an answer:",
        DialogKinds.BeforeUnload => "This page asks before you leave:",
        _ => "This page says:",
    };
    public string DialogMessage => ActiveDialog?.Message ?? "";
    public bool DialogIsPrompt => ActiveDialog?.Kind == DialogKinds.Prompt;
    public bool DialogCanDismiss => ActiveDialog is { Kind: not DialogKinds.Alert };
    public string DialogAcceptLabel => ActiveDialog?.Kind == DialogKinds.BeforeUnload ? "Leave" : "OK";
    public string DialogDismissLabel => ActiveDialog?.Kind == DialogKinds.BeforeUnload ? "Stay" : "Cancel";
    [ObservableProperty] private string _dialogAnswer = "";

    private void RefreshDialog()
    {
        if (ActiveDialog?.Id != _shownDialogId) { _shownDialogId = ActiveDialog?.Id; DialogAnswer = ActiveDialog?.DefaultText ?? ""; }
        foreach (var p in new[] { nameof(ActiveDialog), nameof(HasDialog), nameof(DialogHeading), nameof(DialogMessage), nameof(DialogIsPrompt),
                     nameof(DialogCanDismiss), nameof(DialogAcceptLabel), nameof(DialogDismissLabel) })
            OnPropertyChanged(p);
    }
    private string? _shownDialogId;

    [RelayCommand] private void AcceptDialog() => AnswerDialog(true);
    [RelayCommand] private void DismissDialog() => AnswerDialog(false);

    private void AnswerDialog(bool accept)
    {
        if (_browser.ActiveTab is not { Dialog: { } d } tab) return;
        if (_browser.OperatorAnswerDialog(tab, accept, accept && d.Kind == DialogKinds.Prompt ? DialogAnswer : null))
            _ = _rt.Audit.WriteAsync("operator", "dialog.answered", operatorIdentity: OperatorIdentity,
                details: $"tab={tab.TabId}; kind={d.Kind}; accepted={accept}; origin={d.Origin}");
        RefreshDialog();
    }
    public ObservableCollection<BrowserProfile> Profiles { get; } = [];

    [ObservableProperty] private BrowserProfile? _selectedProfile;
    [ObservableProperty] private string _address = "";
    [ObservableProperty] private bool _isPanelVisible = true;
    [ObservableProperty] private bool _isDark;
    [ObservableProperty] private string _apiStatus = "API: starting…";
    /// <summary>Loopback API address for Help (null until the API is up).</summary>
    public string? ApiBaseUrl => _api.IsRunning ? _api.BaseUrl : null;
    [ObservableProperty] private string _agentStatus = "Agent: none";
    [ObservableProperty] private string _taskStatus = "Task: none";
    [ObservableProperty] private string _profileStatus = "Profile: none";
    [ObservableProperty] private string _recordingStatus = "Not recording";
    [ObservableProperty] private bool _isRecordingActive;
    [ObservableProperty] private bool _profileConfirmed;
    [ObservableProperty] private string _environmentLabel = "UNKNOWN";
    [ObservableProperty] private string _notification = "";
    [ObservableProperty] private bool _notificationIsWarning;
    public bool AddressFocused { get; set; }

    public event EventHandler? ThemeChanged;
    public Func<string, string, bool>? ConfirmPrompt { get; set; }

    partial void OnIsDarkChanged(bool value)
    {
        _settings.Theme = value ? "Dark" : "Light";
        _settings.Save();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedProfileChanged(BrowserProfile? oldValue, BrowserProfile? newValue)
    {
        if (_switching || newValue is null || newValue.Id == _rt.Governance.Profile?.Id) return;
        if (_browser.Tabs.Count > 0 && ConfirmPrompt?.Invoke("Switch profile",
                $"Switch to '{newValue.DisplayName}' ({newValue.Environment})?\n\nAll tabs of the current profile close, non-global unrestricted leases are revoked, pending approvals are cancelled and the mode returns to Supervised. Cookies are never shared between profiles.") == false)
        {
            _switching = true;
            SelectedProfile = oldValue;
            _switching = false;
            return;
        }
        _ = SwitchProfileAsync(newValue, confirmed: true);
    }

    /// <summary>Switch profile. Selecting in the UI is an operator confirmation; startup selection is not.</summary>
    public async Task SwitchProfileAsync(BrowserProfile profile, bool confirmed)
    {
        _switching = true;
        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == profile.Id) ?? profile;
        _switching = false;
        if (_rt.Governance.Mode == OperatingMode.Trusted) _rt.Governance.SetMode(OperatingMode.Supervised, OperatorIdentity);
        _rt.Governance.SetProfile(profile, confirmed, OperatorIdentity);
        _settings.LastProfileId = profile.Id;
        _settings.Save();
        try { await _browser.SwitchProfileAsync(profile); }
        catch (Exception ex) { Notify("Could not open the profile: " + ex.Message, true); }
        RefreshStatus();
    }

    public void ReloadProfiles(string? selectId = null)
    {
        Profiles.Clear();
        foreach (var p in _rt.Profiles.List()) Profiles.Add(p);
        _switching = true;
        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == (selectId ?? _rt.Governance.Profile?.Id));
        _switching = false;
        // Refresh governance copy if the active profile was edited (e.g. allowed origins changed).
        if (_rt.Governance.Profile is { } active && Profiles.FirstOrDefault(p => p.Id == active.Id) is { } updated && updated != active)
            _rt.Governance.SetProfile(updated, _rt.Governance.ProfileConfirmed, OperatorIdentity);
        RefreshStatus();
    }

    [RelayCommand]
    private void ConfirmProfile()
    {
        _rt.Governance.ConfirmProfile(OperatorIdentity);
        RefreshStatus();
    }

    public void Notify(string message, bool warning)
    {
        Notification = $"{DateTime.Now:HH:mm:ss}  {message}";
        NotificationIsWarning = warning;
    }

    [RelayCommand] private void DismissNotification() => Notification = "";

    public void RefreshStatus()
    {
        ApiStatus = _api.IsRunning ? $"API: {_api.BaseUrl} (loopback only)" : $"API: not running {_api.StartError}";
        var connected = _rt.Agents.Agents.Where(a => !a.IsRevoked && _rt.Agents.IsConnected(a.Id)).Select(a => a.Name).ToList();
        AgentStatus = connected.Count == 0 ? "Agent: none connected" : "Agent: " + string.Join(", ", connected);
        var tasks = _rt.Tasks.Active;
        TaskStatus = tasks.Count == 0 ? "Task: none" : "Task: " + Redactor.Truncate(tasks[^1].Goal, 60) + (tasks.Count > 1 ? $" (+{tasks.Count - 1})" : "");
        var p = _rt.Governance.Profile;
        ProfileConfirmed = _rt.Governance.ProfileConfirmed;
        EnvironmentLabel = p?.Environment.ToString().ToUpperInvariant() ?? "NONE";
        ProfileStatus = p is null ? "Profile: none" : $"Profile: {p.DisplayName} [{EnvironmentLabel}]{(ProfileConfirmed ? "" : " (unconfirmed)")}";
        var rec = _recordings.Active;
        IsRecordingActive = rec is not null;
        RecordingStatus = rec is null ? "Not recording" : rec.State == RecordingState.Recording ? $"● REC {rec.Name}" : $"❚❚ Paused {rec.Name}";
        OnPropertyChanged(nameof(ActiveTab));
    }

    // ------------------------------------------------------------------ browser commands (operator)

    [RelayCommand]
    private void Go()
    {
        if (ActiveTab is null) { _ = NewTab(); return; }
        _browser.NavigateCore(ActiveTab, Address);
    }

    [RelayCommand] private void Back() { if (ActiveTab?.Core?.CanGoBack == true) ActiveTab.Core.GoBack(); }
    [RelayCommand] private void Forward() { if (ActiveTab?.Core?.CanGoForward == true) ActiveTab.Core.GoForward(); }
    [RelayCommand] private void Reload() { if (ActiveTab is { } t) _browser.ReloadTab(t); }
    [RelayCommand] private void StopLoading() => ActiveTab?.Core?.Stop();

    [RelayCommand]
    private async Task NewTab()
    {
        if (_rt.Governance.Profile is null) { Notify("Select a profile first.", true); return; }
        try { await _browser.CreateTabCoreAsync(_rt.Governance.Profile.HomeUrl, activate: true); }
        catch (Exception ex) { Notify(ex.Message, true); }
    }

    [RelayCommand] private void CloseTab(BrowserTab? tab) { if (tab is not null) _browser.CloseTab(tab); }
    [RelayCommand] private void ActivateTab(BrowserTab? tab) { if (tab is not null) _browser.Activate(tab); }
    [RelayCommand] private void TogglePanel() => IsPanelVisible = !IsPanelVisible;
    [RelayCommand] private void ToggleTheme() => IsDark = !IsDark;
    [RelayCommand] private void RefreshDiagnostics() => Diagnostics.Refresh(ActiveTab);

    [RelayCommand]
    private async Task SignOut()
    {
        if (ConfirmPrompt?.Invoke("Sign out", $"Clear cookies, storage and cache for profile '{_rt.Governance.Profile?.DisplayName}'? You will be signed out of every site in this profile.") != true) return;
        await _browser.SignOutAsync();
        Notify("Browsing data cleared for this profile.", false);
    }
}
