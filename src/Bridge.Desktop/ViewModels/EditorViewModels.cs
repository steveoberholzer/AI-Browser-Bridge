using System.Collections.ObjectModel;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Bridge.Desktop.ViewModels;

/// <summary>Create / edit a profile. Environment identity is always chosen explicitly by the operator.</summary>
public sealed partial class ProfileEditViewModel : ObservableObject
{
    public ProfileEditViewModel(BrowserProfile? existing)
    {
        Existing = existing;
        _displayName = existing?.DisplayName ?? "";
        _customer = existing?.Customer ?? "";
        _environment = existing?.Environment ?? EnvironmentKind.Unknown;
        _allowedOrigins = string.Join(System.Environment.NewLine, existing?.AllowedOrigins ?? []);
        _homeUrl = existing?.HomeUrl ?? "about:blank";
    }

    public BrowserProfile? Existing { get; }
    public IReadOnlyList<EnvironmentKind> Environments { get; } = [EnvironmentKind.Dev, EnvironmentKind.Uat, EnvironmentKind.Prod, EnvironmentKind.Unknown];

    /// <summary>Templates are offered only when creating a profile; editing never silently replaces origins.</summary>
    public bool IsNew => Existing is null;
    public IReadOnlyList<ProfileTemplate> Templates => ProfileTemplates.All;
    [ObservableProperty] private ProfileTemplate? _template;

    /// <summary>Fills origins and home page from the template; the name only if still empty. The environment is never set.</summary>
    partial void OnTemplateChanged(ProfileTemplate? value)
    {
        if (value is null) return;
        AllowedOrigins = string.Join(System.Environment.NewLine, value.AllowedOrigins);
        HomeUrl = value.HomeUrl;
        if (string.IsNullOrWhiteSpace(DisplayName) && value.Name != "Blank")
            DisplayName = string.IsNullOrWhiteSpace(Customer) ? value.Name : $"{Customer.Trim()} - {value.Name}";
        Error = null;
    }

    [ObservableProperty] private string _displayName;
    [ObservableProperty] private string _customer;
    [ObservableProperty] private EnvironmentKind _environment;
    [ObservableProperty] private string _allowedOrigins;
    [ObservableProperty] private string _homeUrl;
    [ObservableProperty] private string? _error;

    public BrowserProfile? Build(IClock clock)
    {
        if (string.IsNullOrWhiteSpace(DisplayName)) { Error = "Display name is required."; return null; }
        var origins = new List<string>();
        foreach (var line in AllowedOrigins.Split(['\n', ',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line == "*") { origins.AddRange([AnyOrigin.Https, AnyOrigin.Http]); continue; } // open profile: any website
            var o = line.Contains('*') ? line.TrimEnd('/').ToLowerInvariant() : OriginUtil.GetOrigin(line);
            if (string.IsNullOrEmpty(o) || !(o.StartsWith("http://") || o.StartsWith("https://"))) { Error = $"'{line}' is not an http(s) origin."; return null; }
            origins.Add(o);
        }
        origins = origins.Distinct().ToList();
        var home = string.IsNullOrWhiteSpace(HomeUrl) ? "about:blank" : HomeUrl.Trim();
        if (home != "about:blank" && Browser.WebViewBrowserController.NormaliseUrl(home) is not { } normalised) { Error = "Home URL must be http(s) or about:blank."; return null; }
        else if (home != "about:blank") home = Browser.WebViewBrowserController.NormaliseUrl(home)!;
        return new BrowserProfile
        {
            Id = Existing?.Id ?? Ids.New("profile"), DisplayName = DisplayName.Trim(), Customer = Customer.Trim(), Environment = Environment,
            AllowedOrigins = origins, HomeUrl = home, PolicyId = Existing?.PolicyId, CreatedUtc = Existing?.CreatedUtc ?? clock.UtcNow,
        };
    }
}

/// <summary>Policy editor with preview and a test simulator. Rules are saved only after explicit operator review.</summary>
public sealed partial class PolicyEditorViewModel : ObservableObject
{
    private readonly BridgeRuntime _rt;
    private readonly string _operator;

    public PolicyEditorViewModel(BridgeRuntime rt, string operatorIdentity)
    {
        _rt = rt;
        _operator = operatorIdentity;
        Refresh();
    }

    public ObservableCollection<PolicyRule> Rules { get; } = [];
    public IReadOnlyList<PolicyEffect> Effects { get; } = Enum.GetValues<PolicyEffect>();
    public IReadOnlyList<RiskLevel> Risks { get; } = Enum.GetValues<RiskLevel>();
    public IReadOnlyList<ActionType> ActionTypes { get; } = Enum.GetValues<ActionType>();
    public IReadOnlyList<OperatingMode> Modes { get; } = [OperatingMode.ReadOnly, OperatingMode.Supervised, OperatingMode.Trusted];
    public IReadOnlyList<EnvironmentKind> Environments { get; } = Enum.GetValues<EnvironmentKind>();
    public string HardRestrictionsText =>
        $"Organisational hard restrictions (from org-restrictions.json, read-only here): prohibited origins [{string.Join(", ", _rt.Leases.Restrictions.ProhibitedOriginPatterns)}], " +
        $"prohibited actions [{string.Join(", ", _rt.Leases.Restrictions.ProhibitedActionTypes)}], no raw script/CDP in [{string.Join(", ", _rt.Leases.Restrictions.NoPrivilegedActionsIn)}], " +
        $"unrestricted leases allowed in PROD: {_rt.Leases.Restrictions.AllowUnrestrictedInProd}.";

    // ---- rule form
    [ObservableProperty] private PolicyRule? _selectedRule;
    [ObservableProperty] private string _ruleName = "";
    [ObservableProperty] private PolicyEffect _ruleEffect = PolicyEffect.RequireApproval;
    [ObservableProperty] private string _ruleActionTypes = "";
    [ObservableProperty] private string _ruleOrigin = "";
    [ObservableProperty] private string _ruleTargetName = "";
    [ObservableProperty] private string _ruleUrl = "";
    [ObservableProperty] private string _ruleEnvironments = "";
    [ObservableProperty] private RiskLevel _ruleMaxRisk = RiskLevel.Medium;
    [ObservableProperty] private RiskLevel? _ruleAssignRisk;
    [ObservableProperty] private bool _assignRiskEnabled;
    [ObservableProperty] private string _ruleNotes = "";
    [ObservableProperty] private string _preview = "";
    [ObservableProperty] private bool _reviewed;
    [ObservableProperty] private string? _error;

    // ---- simulator
    [ObservableProperty] private ActionType _simType = ActionType.Click;
    [ObservableProperty] private string _simOrigin = "http://127.0.0.1:5199";
    [ObservableProperty] private string _simUrl = "";
    [ObservableProperty] private string _simTargetName = "Delete record";
    [ObservableProperty] private string _simRole = "button";
    [ObservableProperty] private string _simTag = "button";
    [ObservableProperty] private OperatingMode _simMode = OperatingMode.Supervised;
    [ObservableProperty] private EnvironmentKind _simEnvironment = EnvironmentKind.Dev;
    [ObservableProperty] private bool _simSensitive;
    [ObservableProperty] private string _simResult = "";

    partial void OnSelectedRuleChanged(PolicyRule? value)
    {
        if (value is null) return;
        RuleName = value.Name; RuleEffect = value.Effect; RuleActionTypes = string.Join(",", value.ActionTypes); RuleOrigin = value.OriginPattern ?? "";
        RuleTargetName = value.TargetNamePattern ?? ""; RuleUrl = value.UrlPattern ?? ""; RuleEnvironments = string.Join(",", value.Environments);
        RuleMaxRisk = value.MaxRisk; AssignRiskEnabled = value.AssignRisk is not null; RuleAssignRisk = value.AssignRisk; RuleNotes = value.Notes ?? "";
        Reviewed = false;
        UpdatePreview();
    }

    partial void OnRuleNameChanged(string value) => UpdatePreview();
    partial void OnRuleEffectChanged(PolicyEffect value) => UpdatePreview();
    partial void OnRuleActionTypesChanged(string value) => UpdatePreview();
    partial void OnRuleOriginChanged(string value) => UpdatePreview();
    partial void OnRuleTargetNameChanged(string value) => UpdatePreview();
    partial void OnRuleMaxRiskChanged(RiskLevel value) => UpdatePreview();
    partial void OnAssignRiskEnabledChanged(bool value) => UpdatePreview();

    private PolicyRule? BuildRule(out string? error)
    {
        error = null;
        try
        {
            var types = RuleActionTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => Enum.Parse<ActionType>(t, true)).ToList();
            var envs = RuleEnvironments.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => Enum.Parse<EnvironmentKind>(t, true)).ToList();
            var rule = new PolicyRule
            {
                Id = SelectedRule?.Id ?? Ids.New("rule"), Name = RuleName.Trim(), Effect = RuleEffect, ActionTypes = types,
                OriginPattern = string.IsNullOrWhiteSpace(RuleOrigin) ? null : RuleOrigin.Trim(), TargetNamePattern = string.IsNullOrWhiteSpace(RuleTargetName) ? null : RuleTargetName,
                UrlPattern = string.IsNullOrWhiteSpace(RuleUrl) ? null : RuleUrl, Environments = envs, MaxRisk = RuleMaxRisk,
                AssignRisk = AssignRiskEnabled ? RuleAssignRisk ?? RiskLevel.Medium : null, Notes = RuleNotes, CreatedUtc = _rt.Clock.UtcNow,
            };
            if (string.IsNullOrWhiteSpace(rule.Name)) { error = "Name is required."; return null; }
            RuleSet.Validate(rule);
            return rule;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { error = ex.Message; return null; }
    }

    private void UpdatePreview()
    {
        var rule = BuildRule(out var err);
        if (rule is null) { Preview = err ?? ""; return; }
        Preview =
            $"{rule.Effect.ToString().ToUpperInvariant()} {(rule.ActionTypes.Count == 0 ? "any non-privileged action" : string.Join("/", rule.ActionTypes))}" +
            $" on {rule.OriginPattern ?? "any origin"}" +
            (rule.TargetNamePattern is null ? "" : $" where control name matches /{rule.TargetNamePattern}/") +
            (rule.UrlPattern is null ? "" : $" and URL matches /{rule.UrlPattern}/") +
            (rule.Environments.Count == 0 ? "" : $" in {string.Join(",", rule.Environments)}") +
            (rule.Effect == PolicyEffect.Allow ? $", only up to {rule.MaxRisk} risk (never unknown/prohibited)" : "") +
            (rule.AssignRisk is null ? "" : $"; classifies matching controls as {rule.AssignRisk}") +
            ". Persists across restarts until deleted.";
        Reviewed = false;
    }

    [RelayCommand]
    private void New()
    {
        SelectedRule = null;
        RuleName = ""; RuleEffect = PolicyEffect.RequireApproval; RuleActionTypes = ""; RuleOrigin = ""; RuleTargetName = ""; RuleUrl = "";
        RuleEnvironments = ""; RuleMaxRisk = RiskLevel.Medium; AssignRiskEnabled = false; RuleNotes = ""; Reviewed = false; Error = null;
    }

    [RelayCommand]
    private void Save()
    {
        var rule = BuildRule(out var err);
        if (rule is null) { Error = err; return; }
        if (!Reviewed) { Error = "Tick 'I have reviewed this rule' - persistent rules require explicit review."; return; }
        _rt.Rules.SavePersistent(rule, _operator);
        _ = _rt.Audit.WriteAsync("policy", "policy.saved", operatorIdentity: _operator, details: Preview);
        Error = null;
        Refresh();
    }

    [RelayCommand]
    private void Delete()
    {
        if (SelectedRule is null) return;
        _rt.Rules.DeletePersistent(SelectedRule.Id, _operator);
        _ = _rt.Audit.WriteAsync("policy", "policy.deleted", operatorIdentity: _operator, details: SelectedRule.Name);
        Refresh();
    }

    public void Refresh()
    {
        Rules.Clear();
        foreach (var r in _rt.Rules.All) Rules.Add(r);
    }

    [RelayCommand]
    private void Simulate()
    {
        var profile = (_rt.Governance.Profile ?? new BrowserProfile { Id = "sim", DisplayName = "Simulation" }) with { Environment = SimEnvironment };
        var agent = new AgentIdentity { Id = "simulator", Name = "simulator", TokenHash = "-" };
        var task = new AgentTask { Id = "sim-task", AgentId = agent.Id, Goal = "simulation", State = TaskState.Active };
        var url = string.IsNullOrWhiteSpace(SimUrl) ? null : SimUrl;
        var ctx = new PolicyContext
        {
            Agent = agent, Task = task, Type = SimType, Mode = SimMode, Profile = profile, ProfileConfirmed = true,
            Action = new BrowserActionRequest { Type = SimType, Url = url, Key = SimType == ActionType.Key ? "Enter" : null },
            Tab = new TabInfo { TabId = "sim", ProfileId = profile.Id, Url = SimOrigin, Origin = OriginUtil.GetOrigin(SimOrigin) },
            Element = SimType is ActionType.Click or ActionType.Fill or ActionType.Select
                ? new ElementInfo { Ref = "sim", Tag = SimTag, Role = SimRole, Name = SimTargetName, Sensitive = SimSensitive }
                : null,
            TargetOrigin = SimType == ActionType.Navigate && url is not null ? OriginUtil.GetOrigin(url) : OriginUtil.GetOrigin(SimOrigin),
        };
        var d = _rt.Policy.Evaluate(ctx);
        SimResult = $"Decision: {d.Effect}   Risk: {d.Risk}\nReason: {d.Reason}\n\nEvaluation trail:\n  " + string.Join("\n  ", d.Trail) +
                    "\n\n(Simulation uses a synthetic agent and task; leases for real agents do not apply.)";
    }
}
