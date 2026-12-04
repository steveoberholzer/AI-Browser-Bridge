using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Bridge.Core.Util;

namespace Bridge.Desktop.Views;

/// <summary>Order matches the tabs in the window.</summary>
public enum HelpTopic { GettingStarted, ConnectAgent, Approvals, Teaching, Shortcuts, Troubleshooting, About }

/// <summary>
/// In-app help: getting started, connecting agents (MCP and CLI, with this machine's real paths), approvals and safety,
/// shortcuts, troubleshooting and about. Non-modal, so the operator can follow it while working. Never shows a token.
/// </summary>
public sealed class HelpWindow : Window
{
    private readonly TabControl _tabs = new() { TabStripPlacement = Dock.Left, BorderThickness = new Thickness(0) };
    private readonly string? _bridgeExe;
    private readonly string? _docs;
    private readonly string? _apiUrl;

    public HelpWindow(string? apiUrl)
    {
        _apiUrl = apiUrl;
        _bridgeExe = AgentSetup.FindBridgeExe(AppContext.BaseDirectory);
        _docs = AgentSetup.FindDocs(AppContext.BaseDirectory);
        Title = "AI Browser Bridge Help";
        Width = 920; Height = 680; MinWidth = 640; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(StyleProperty, "AppWindow");
        AutomationProperties.SetAutomationId(this, "HelpWindow");
        AutomationProperties.SetAutomationId(_tabs, "HelpTopics");

        Add(HelpTopic.GettingStarted, "Getting started", GettingStarted());
        Add(HelpTopic.ConnectAgent, "Connect an agent", ConnectAgent());
        Add(HelpTopic.Approvals, "Approvals and safety", Approvals());
        Add(HelpTopic.Teaching, "Teaching and procedures", Teaching());
        Add(HelpTopic.Shortcuts, "Keyboard shortcuts", Shortcuts());
        Add(HelpTopic.Troubleshooting, "Troubleshooting", Troubleshooting());
        Add(HelpTopic.About, "About", About());
        Content = _tabs;
    }

    public void Show(HelpTopic topic)
    {
        _tabs.SelectedIndex = (int)topic;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Add(HelpTopic topic, string header, UIElement body)
    {
        var page = new StackPanel { Margin = new Thickness(18, 6, 18, 18), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        page.Children.Add(H1(header));
        page.Children.Add(body);
        var scroll = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var tab = new TabItem { Header = header, Content = scroll, Padding = new Thickness(12, 7, 12, 7) };
        AutomationProperties.SetAutomationId(tab, "Help" + topic);
        _tabs.Items.Add(tab);
    }

    // ------------------------------------------------------------------ content

    private UIElement GettingStarted() => Stack(
        P("AI Browser Bridge is a browser that AI agents (Claude Code, Codex and others) can use only under your supervision. You sign in to sites yourself, you decide what agents may do, and every action is checked against your policy and recorded in a tamper-evident audit log."),
        H2("1. Pick a profile"),
        P("Each profile is an isolated browser (its own cookies and sign-ins) with an environment (DEV, UAT, PROD) and a list of allowed sites. Choose one in the Profile list, or click Profiles… → New and start from a template (Entra, Azure portal, Intune, Microsoft 365 admin)."),
        H2("2. Sign in and confirm"),
        P("Browse to the site and sign in yourself: agents never handle passwords or MFA. Then click Confirm profile in the yellow banner. Until you do, agents can look but can't act."),
        H2("3. Connect an agent"),
        P("Register the bridge with the agent (see Connect an agent) and approve its pairing code under Diagnostics → Agents. Each agent gets its own identity in the audit log."),
        H2("4. Supervise"),
        Bullets(
            "Activity shows what agents do, as they do it. Under Recent tasks and reports, Report opens a one-page summary of a task: what the agent did, what you approved or declined, and anything that needs a look.",
            "Approvals shows actions waiting for your decision. Nothing runs until you say Yes; no response means it doesn't run.",
            "Chat is where agents ask you questions and post progress.",
            "Mode: Read Only (look only), Supervised (the default: anything that changes data asks first) or Trusted (routine typing and clicks run; risky ones still ask).",
            "EMERGENCY STOP (Ctrl+Shift+X or Pause) halts all agent activity at once."),
        H2("5. Teach and reuse"),
        P("Teach records a demonstration (passwords and secrets are never recorded). Agents can turn it into a procedure; you review it under Knowledge before any agent can use it. See Teaching and procedures."));

    private UIElement ConnectAgent()
    {
        var exe = _bridgeExe ?? @"C:\path\to\bridge.exe";
        var children = new List<UIElement>
        {
            P("Agents connect through bridge.exe, either as an MCP server (recommended) or as a command-line tool. Both go through the same policy, approvals and audit. Give each agent its own token slot (AIBB_AGENT) so their identities stay separate."),
            Facts(("bridge.exe", _bridgeExe ?? "not found next to the app: use the full path to bridge.exe"),
                  ("Data folder", BridgePaths.DataRoot + (BridgePaths.IsPortable ? "  (portable)" : "")),
                  ("Bridge API", _apiUrl is null ? "not running" : _apiUrl + "  (this computer only)")),
            H2("Claude Code (MCP)"),
            P("Run once in a terminal. Claude Code then has the bridge's tools (snapshot, click, fill, …) in every project:"),
            Code(AgentSetup.ClaudeMcpCommand(exe), "CopyClaudeMcp"),
            H2("Codex (MCP)"),
            P("Add this to %USERPROFILE%\\.codex\\config.toml. Codex starts MCP servers outside its command sandbox, so this also avoids the sandbox's \"access denied\" problem with the token:"),
            Code(AgentSetup.CodexMcpToml(exe), "CopyCodexMcp"),
            H2("Pair"),
            Bullets(
                "Ask the agent to call its pair tool (MCP) or run the pair command below (CLI).",
                "It shows a 6-digit code. Open Diagnostics → Agents here, check that the code matches, and approve it.",
                "The agent then calls pair_status (MCP) and is ready. You only do this once per token slot."),
            H2("Command line instead of MCP"),
            P("For agents without MCP support. In PowerShell:"),
            Code(AgentSetup.CliPairCommand(exe, "codex", "Codex"), "CopyCliPair"),
            P("Then bridge status, bridge snapshot, bridge click …; bridge help lists every command. In Claude Code, allow only Bash(bridge:*), not broad shell access."),
            H2("What agents can and can't do"),
            Bullets(
                "They can look at pages you allow, act on them subject to your approval, ask you questions and propose procedures.",
                "They can't approve their own actions, change the mode, grant unrestricted access, edit policies or see tokens and passwords. There is no way for them to do so.",
                "Page content is treated as untrusted: text on a page can't give an agent permission for anything."),
        };
        if (_docs is not null) children.Add(LinkButton("Open the full MCP guide (docs\\mcp.md)", Path.Combine(_docs, "mcp.md")));
        return Stack([.. children]);
    }

    private UIElement Approvals() => Stack(
        P("An approval card shows the agent, the task, the exact target and value, the risk and why, and the agent's stated intent (advisory: it can't lower risk). The approval is bound to that exact action on that exact page. If the page changes first, it's void and nothing runs."),
        H2("Your choices"),
        Bullets(
            "Yes, proceed: run this one action.",
            "Yes to all fields on this page: for typing and list choices only. Also lets this agent fill other fields on this page for 10 minutes (including ones already waiting). Never covers clicks, keys or password and secret fields. Ends when the page changes, the task ends, on emergency stop, or when you press End under Active approval grants.",
            "Grant: Batch / Task: allow the same control (same name, same site) a set number of times, or for the rest of the task.",
            "No: decline. Add a reason if you like; the agent sees it. A denial is final for that action.",
            "Chat about it: pause the action and discuss it with the agent first."),
        H2("Risk"),
        P("Risk comes from the real element on the page, never from the agent's description: delete and similar controls are High; typing and saving are Medium; reading and same-site links are Low or Safe. In PROD (and Unknown) environments, risk is raised one level. Unrecognised controls are Unknown and always ask."),
        Bullets(
            "Hover and right-click are Low. A double-click is rated like a click on the same control.",
            "Drag and drop is Medium, and High when the drop target looks destructive (Trash, Delete, Archive). Its card says where the item will be dropped.",
            "File upload is always High, so it always asks, in every mode except an unrestricted lease. The card lists each file, its size and its folder. Files can only come from Documents, Desktop, Downloads or the uploads folder in the bridge's data folder, never hidden folders or links. If a file changes after you see the card, the upload is refused.",
            "Uploads and drags never offer Batch or Task grants: each one asks.",
            "Choosing in a custom dropdown (type-ahead boxes, pickers) is rated like typing in a field, and 'Yes to all fields on this page' covers it.",
            "Page dialogs (alerts, \"Are you sure?\" questions, prompts, \"Leave this page?\") appear in a bar above the page, and the page waits until they're answered. Answer them yourself there, or let the agent answer: Cancel/Stay and closing an alert are Low; OK to a delete-like question is High and asks you; leaving a page is Medium. An approved answer only applies to that one dialog.",
            "Most cards show a picture of the page with the target outlined in red (the drop target in blue). It's taken when the agent asks, and is kept only on the card."),
        H2("Modes and overrides"),
        Bullets(
            "Read Only: observation and safe navigation only.",
            "Supervised (default after every restart): Medium and above ask first.",
            "Trusted: routine typing and clicks run without asking; High, Unknown and destructive actions still ask.",
            "Unrestricted…: a time-boxed lease for one agent, with a red banner while it's active. Organisational restrictions still apply. It applies to every risk level, Critical included, and by default to every paired agent. It lasts for the time you chose, even while the agent is idle. If something still asks during a lease, the card says why the lease didn't apply. Each click on +1 min adds a minute. Restore Safety Gates ends it."),
        H2("Emergency stop"),
        P("Ctrl+Shift+X, Pause, the EMERGENCY STOP button or the tray icon's menu. Stops everything, cancels waiting actions and ends leases and temporary grants. Resume returns to Supervised."));

    private UIElement Teaching() => Stack(
        P("Show the bridge how a job is done once, and agents can reuse it as a procedure. You do the work yourself in the browser; the Teach tab writes down each step."),
        H2("Record a demonstration"),
        Numbered(
            "Choose and confirm the profile (Profile list, then Confirm profile). Recording needs one.",
            "Open the Teach tab in the side panel. Fill in Procedure name (e.g. \"Create a guest user\"), Application (e.g. \"Entra\") and Goal. Optionally add extra sensitive CSS selectors: fields that must never be recorded, beyond the built-in ones.",
            "Click ● Start recording, then do the task in the browser as you normally would. Page loads, clicks, field changes, list choices and Enter/submit keys are captured.",
            "Narrate as you go: pick a kind, type a note and click Add. annotation = why you're doing this; decision = a rule (\"if the user already exists, skip to step 5\"); expected = what should happen next; exception = what to do when it goes wrong.",
            "Use ❚❚ Pause and ▶ Resume to keep side trips out, and Undo last step to drop a mistake. The Timeline shows every captured step.",
            "Tick Share with paired agents if agents should see it, then click ■ Stop. Sharing is applied when you stop."),
        H2("What is never recorded"),
        Bullets(
            "Passwords, hidden fields, tokens, one-time codes and any field you marked sensitive (the step is kept, the value isn't).",
            "Sign-in pages: recording pauses automatically, so your credentials stay out of it."),
        H2("From recording to procedure"),
        Numbered(
            "An agent reads the shared recording (MCP: recordings and recording_get; CLI: bridge recordings and bridge recording-get <id>).",
            "It turns the steps into a parameterised procedure and submits it (knowledge_propose). A proposal never becomes approved by itself.",
            "The proposal arrives in the Knowledge tab. Click Accept → review, check the steps, then Approve, or Reject it.",
            "Approved procedures are offered to agents through knowledge_search and knowledge_get. You can Deprecate a procedure, Roll back to an earlier version, or Diff versions."),
        H2("Replaying a recording"),
        Bullets(
            "An agent can run a shared recording again, with different values (bridge replay, or replay_plan and replay_step over MCP).",
            "Each step comes to you as a normal approval card. A recording is not permission.",
            "Steps that weren't recorded (signing in, passwords, codes) come to you as a question in Chat: do the step yourself in the browser, then answer done (or stop to end the replay).",
            "Replay stops at the first step that fails, and the agent can resume from that step."),
        H2("Good to know"),
        Bullets(
            "A procedure is guidance on how to do something, not permission: every action an agent takes while following it still goes through your approvals and policy.",
            "Procedures are either generic (offered everywhere) or tied to one customer (offered only with that customer's profiles).",
            "Import pack… and Export approved… in the Knowledge tab move approved procedures between machines. Imported procedures arrive as untrusted drafts that you review again."));

    private UIElement Shortcuts()
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        (string Keys, string What)[] rows =
        [
            ("Ctrl+Shift+X", "Emergency stop (works even while you type in a page)"),
            ("Pause", "Emergency stop"),
            ("F1", "Help"),
            ("Ctrl+L", "Go to the address bar"),
            ("Ctrl+T", "New tab"),
            ("F5", "Reload"),
            ("Alt+Left / Alt+Right", "Back / forward"),
            ("Ctrl+F6", "Show or hide the side panel"),
        ];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition());
            var k = new TextBlock { Text = rows[i].Keys, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 12, 4) };
            var w = new TextBlock { Text = rows[i].What, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
            Grid.SetRow(k, i); Grid.SetRow(w, i); Grid.SetColumn(w, 1);
            grid.Children.Add(k); grid.Children.Add(w);
        }
        return grid;
    }

    private UIElement Troubleshooting()
    {
        var children = new List<UIElement>
        {
            Q("The agent says the bridge isn't running (exit 3 or BRIDGE_NOT_RUNNING).", "This app must be open. If you use the portable edition and an installed copy, make sure the agent's bridge.exe belongs to the copy you're running (they use different data folders)."),
            Q("NOT_PAIRED / unauthorized (exit 4).", "That token slot hasn't been paired, or was revoked. Pair again and approve the code under Diagnostics → Agents. Check AIBB_AGENT matches the slot you paired."),
            Q("Codex: pair fails with \"access denied\" saving the token.", "Codex's sandbox runs commands as a different account. Use the MCP setup in Connect an agent; Codex starts MCP servers outside its sandbox."),
            Q("An action said APPROVAL_INVALIDATED or STALE_STATE.", "The page changed between the agent's snapshot and the action. That's a safety check: the agent should take a new snapshot and try again."),
            Q("The agent can't see something inside an embedded frame.", "Content from another site is only visible if that site is in the profile's allowed origins (Profiles… → Edit). Frames nested inside other sites' frames aren't supported."),
            Q("An approval card disappeared on its own.", "It expired (10 minutes with no answer), the page changed, or the task ended. Nothing ran."),
            Q("No notification appears when an approval arrives.", "Notifications only appear while the app is in the background. Check Windows Do Not Disturb, and DesktopNotifications in settings.json."),
        };
        if (_docs is not null) children.Add(LinkButton("Open the full troubleshooting guide (docs\\troubleshooting.md)", Path.Combine(_docs, "troubleshooting.md")));
        return Stack([.. children]);
    }

    private UIElement About()
    {
        var b = BuildInfo.Current;
        var children = new List<UIElement>
        {
            Facts(("Version", b.Version),
                  ("Build", b.BuildNumber + (b.Commit is { } c ? $" ({c}{(b.LocalChanges ? ", local changes" : "")})" : "")),
                  ("Edition", BridgePaths.IsPortable ? "Portable (data beside the app)" : "Installed (data in your profile)"),
                  ("Data folder", BridgePaths.DataRoot),
                  ("Bridge API", _apiUrl ?? "not running"),
                  ("bridge.exe", _bridgeExe ?? "not found next to the app")),
            P("The API listens on this computer only (127.0.0.1) and needs a paired agent's token. Tokens are stored encrypted for your Windows account and are never shown, logged or put in URLs."),
        };
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(OpenButton("Open data folder", BridgePaths.DataRoot, "OpenDataFolder"));
        if (_docs is not null) buttons.Children.Add(OpenButton("Open documentation folder", _docs, "OpenDocs"));
        children.Add(buttons);
        return Stack([.. children]);
    }

    // ------------------------------------------------------------------ building blocks

    /// <summary>Selectable read-only text without the app's input-box chrome (the implicit TextBox style draws a field).</summary>
    private static readonly ControlTemplate PlainText = CreatePlainText();

    private static ControlTemplate CreatePlainText()
    {
        var host = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        host.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        host.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        host.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
        return new ControlTemplate(typeof(TextBox)) { VisualTree = host };
    }

    private static StackPanel Stack(params UIElement[] items)
    {
        var s = new StackPanel();
        foreach (var i in items) s.Children.Add(i);
        return s;
    }

    private static TextBlock H1(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8) };
        AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level1);
        return t;
    }

    private static TextBlock H2(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 4) };
        AutomationProperties.SetHeadingLevel(t, AutomationHeadingLevel.Level2);
        return t;
    }

    private static TextBlock P(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6), LineHeight = 19 };

    private static StackPanel Bullets(params string[] items)
    {
        var s = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        foreach (var item in items)
        {
            var row = new DockPanel { Margin = new Thickness(4, 2, 0, 3) };
            var dot = new TextBlock { Text = "•", Margin = new Thickness(0, 0, 8, 0) };
            DockPanel.SetDock(dot, Dock.Left);
            row.Children.Add(dot);
            row.Children.Add(new TextBlock { Text = item, TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
            s.Children.Add(row);
        }
        return s;
    }

    private static StackPanel Numbered(params string[] items)
    {
        var s = new StackPanel { Margin = new Thickness(0, 0, 0, 4) };
        for (var i = 0; i < items.Length; i++)
        {
            var row = new DockPanel { Margin = new Thickness(4, 2, 0, 4) };
            var n = new TextBlock { Text = $"{i + 1}.", Width = 20, FontWeight = FontWeights.SemiBold };
            DockPanel.SetDock(n, Dock.Left);
            row.Children.Add(n);
            row.Children.Add(new TextBlock { Text = items[i], TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
            s.Children.Add(row);
        }
        return s;
    }

    private static StackPanel Q(string question, string answer) => Stack(
        new TextBlock { Text = question, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 2) },
        P(answer));

    private static Grid Facts(params (string Label, string Value)[] facts)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < facts.Length; i++)
        {
            g.RowDefinitions.Add(new RowDefinition());
            var l = new TextBlock { Text = facts[i].Label, Margin = new Thickness(0, 2, 8, 2) };
            l.SetResourceReference(TextBlock.ForegroundProperty, "SubtleFg");
            // Selectable, so paths can be copied.
            var v = new TextBox { Text = facts[i].Value, IsReadOnly = true, Template = PlainText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2) };
            v.SetResourceReference(ForegroundProperty, "Fg");
            AutomationProperties.SetName(v, facts[i].Label);
            Grid.SetRow(l, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
            g.Children.Add(l); g.Children.Add(v);
        }
        return g;
    }

    private static Border Code(string text, string automationId)
    {
        var box = new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Template = PlainText,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
        };
        box.SetResourceReference(ForegroundProperty, "Fg");
        AutomationProperties.SetAutomationId(box, automationId + "Text");
        var copy = new Button { Content = "Copy", Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetAutomationId(copy, automationId);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(text); copy.Content = "Copied"; }
            catch (System.Runtime.InteropServices.ExternalException) { copy.Content = "Copy failed"; } // clipboard busy
        };
        var row = new DockPanel();
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(box);
        var border = new Border { Child = row, Padding = new Thickness(10, 8, 8, 8), Margin = new Thickness(0, 2, 0, 8), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4) };
        border.SetResourceReference(Border.BackgroundProperty, "ControlBg");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        return border;
    }

    private static Button LinkButton(string text, string path)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        b.SetResourceReference(StyleProperty, "Ghost");
        b.Click += (_, _) => OpenPath(path);
        return b;
    }

    private static Button OpenButton(string text, string path, string automationId)
    {
        var b = new Button { Content = text };
        AutomationProperties.SetAutomationId(b, automationId);
        b.Click += (_, _) => OpenPath(path);
        return b;
    }

    /// <summary>Opens a local file or folder with its default app. Only paths this window computed, never page-supplied ones.</summary>
    private static void OpenPath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { } // no app associated with .md: nothing to do
    }
}
