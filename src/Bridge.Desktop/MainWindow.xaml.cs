using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Bridge.Browser;
using Bridge.Core.Models;
using Bridge.Desktop.ViewModels;
using Bridge.Desktop.Views;
using CommunityToolkit.Mvvm.Input;

namespace Bridge.Desktop;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;
    private TrayNotifier? _tray;

    // The size to come back to from the taskbar or tray: the window opens maximized, and keeps whatever the operator chose.
    private WindowState _shownState = WindowState.Maximized;

    /// <summary>Un-minimizes to the state the window had before (maximized or normal), never forcing it to normal.</summary>
    public void RestoreFromMinimized()
    {
        if (WindowState == WindowState.Minimized) WindowState = _shownState;
    }

    public MainWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) => { if (WindowState != WindowState.Minimized) _shownState = WindowState; };
        FocusAddressCommand = new RelayCommand(() => { AddressBox.Focus(); AddressBox.SelectAll(); });
        HelpCommand = new RelayCommand<object?>(p => ShowHelp(p is string t && Enum.TryParse<HelpTopic>(t, out var topic) ? topic : HelpTopic.GettingStarted));
        HelpButton.Tag = this; // the Help menu binds to HelpCommand through the button's Tag
        // WebView2 forwards only accelerator keys (e.g. Ctrl+Shift+X) to WPF while the page has focus. Pause is not one,
        // so it is registered as a hotkey - only while this window is active, so other applications keep their Pause key.
        Activated += (_, _) => SetPauseHotKey(true);
        Deactivated += (_, _) => SetPauseHotKey(false);
        SourceInitialized += (_, _) => System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle)?.AddHook(HotKeyHook);
    }

    private const int WmHotKey = 0x0312, PauseHotKeyId = 0xB51D, VkPause = 0x13;
    private bool _pauseRegistered;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void SetPauseHotKey(bool on)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || on == _pauseRegistered) return;
        _pauseRegistered = on ? RegisterHotKey(hwnd, PauseHotKeyId, 0, VkPause) : !UnregisterHotKey(hwnd, PauseHotKeyId) && _pauseRegistered;
    }

    private IntPtr HotKeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey && wParam.ToInt32() == PauseHotKeyId && _vm is not null)
        {
            handled = true;
            if (_vm.Governance.EmergencyStopCommand.CanExecute(null)) _vm.Governance.EmergencyStopCommand.Execute(null);
        }
        return IntPtr.Zero;
    }

    public ICommand FocusAddressCommand { get; }
    public ICommand HelpCommand { get; }

    private HelpWindow? _help;

    /// <summary>Opens Help on a topic; reuses the open window so it can stay beside the app.</summary>
    public void ShowHelp(HelpTopic topic)
    {
        if (_help is null)
        {
            _help = new HelpWindow(_vm?.ApiBaseUrl) { Owner = this };
            _help.Closed += (_, _) => _help = null;
        }
        _help.Show(topic);
    }

    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = HelpButton.ContextMenu!;
        menu.PlacementTarget = HelpButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>Shown in the status bar, e.g. "v1.0.0 · build 3 (07ab2d7)".</summary>
    public string VersionText { get; } = $"v{Bridge.Core.Util.BuildInfo.Current.Version} · build {Bridge.Core.Util.BuildInfo.Current.BuildNumber}" +
        (Bridge.Core.Util.BuildInfo.Current.Commit is { } c ? $" ({c}{(Bridge.Core.Util.BuildInfo.Current.LocalChanges ? "+" : "")})" : "") +
        (Bridge.Core.Util.BridgePaths.IsPortable ? " · portable" : "");

    public void Initialise(MainViewModel vm, PolicyEditorViewModel policies)
    {
        _vm = vm;
        DataContext = vm;
        PoliciesView.DataContext = policies;
        vm.ConfirmPrompt = (title, text) => MessageBox.Show(this, text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        vm.PropertyChanged += OnVmChanged;
        vm.Browser.TabAdded += (_, t) => Dispatcher.Invoke(() => AddTabView(t));
        vm.Browser.TabRemoved += (_, t) => Dispatcher.Invoke(() => BrowserHost.Children.Remove(t.View));
        vm.Browser.ActiveTabChanged += (_, t) => Dispatcher.Invoke(() => ShowTab(t));
        _tray = new TrayNotifier(this, () => { if (vm.Governance.EmergencyStopCommand.CanExecute(null)) vm.Governance.EmergencyStopCommand.Execute(null); })
        {
            NotificationsEnabled = vm.DesktopNotifications,
        };
        Closed += (_, _) => { _tray?.Dispose(); _tray = null; };
        void UpdateTray() => _tray?.SetStatus(vm.Governance.PendingApprovalCount, vm.Chat.Questions.Count);
        vm.Governance.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.Governance.PendingApprovalCount)) UpdateTray(); };
        vm.Chat.Questions.CollectionChanged += (_, _) => UpdateTray();

        void ShowApprovals() { if (!vm.IsPanelVisible) vm.IsPanelVisible = true; SidePanel.SelectedItem = ApprovalsTab; }
        void ShowChat() { if (!vm.IsPanelVisible) vm.IsPanelVisible = true; SidePanel.SelectedItem = ChatTab; }
        void ShowPairing() { if (!vm.IsPanelVisible) vm.IsPanelVisible = true; SidePanel.SelectedItem = DiagnosticsTab; AgentsTab.IsSelected = true; }
        vm.Governance.ApprovalArrived += (_, item) => Dispatcher.BeginInvoke(() =>
        {
            ShowApprovals();
            // Generic text only (agent, risk, profile): Windows keeps notification history, so no page content or values.
            _tray?.Notify("Approval needed",
                $"{item.Request.AgentName} is waiting for your approval ({item.Request.Risk} risk, profile {item.Request.ProfileName}).", ShowApprovals);
            FlashIfInactive();
        });
        vm.Chat.QuestionArrived += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (vm.Governance.PendingApprovalCount == 0) ShowChat();
            _tray?.Notify("Question from an agent", "An agent has asked you a question. Answer it in the Chat tab.", ShowChat);
            FlashIfInactive();
        });
        vm.Agents.PairingArrived += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            ShowPairing();
            _tray?.Notify("Pairing request", "An agent wants to pair. Check its code under Diagnostics > Agents before approving.", ShowPairing);
            FlashIfInactive();
        });
        UpdateChrome();
    }

    private void FlashIfInactive()
    {
        if (IsActive) return;
        RestoreFromMinimized();
        Activate(); // Windows normally refuses focus stealing and flashes the taskbar button instead; that is intended
    }

    private void AddTabView(BrowserTab tab)
    {
        tab.View.Visibility = Visibility.Hidden;
        if (!BrowserHost.Children.Contains(tab.View)) BrowserHost.Children.Add(tab.View);
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private void ShowTab(BrowserTab? tab)
    {
        foreach (var child in BrowserHost.Children.OfType<Microsoft.Web.WebView2.Wpf.WebView2>())
            child.Visibility = tab is not null && child == tab.View ? Visibility.Visible : Visibility.Hidden;
        EmptyHint.Visibility = tab is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.EnvironmentLabel) or nameof(MainViewModel.ProfileConfirmed) or nameof(MainViewModel.Notification)
            or nameof(MainViewModel.NotificationIsWarning) or nameof(MainViewModel.IsPanelVisible) or nameof(MainViewModel.ProfileStatus))
            UpdateChrome();
    }

    private void UpdateChrome()
    {
        if (_vm is null) return;
        // Resource references (not FindResource) so the colours follow a theme switch.
        EnvBadge.SetResourceReference(Border.BackgroundProperty, _vm.EnvironmentLabel switch { "PROD" => "ProdBg", "UAT" => "UatBg", "DEV" => "DevBg", _ => "UnknownBg" });
        ConfirmBar.Visibility = _vm.Runtime.Governance.Profile is not null && !_vm.ProfileConfirmed ? Visibility.Visible : Visibility.Collapsed;
        NotificationBar.Visibility = string.IsNullOrEmpty(_vm.Notification) ? Visibility.Collapsed : Visibility.Visible;
        NotificationBar.SetResourceReference(Border.BackgroundProperty, _vm.NotificationIsWarning ? "WarnBg" : "OkBg");
        NotificationText.SetResourceReference(TextBlock.ForegroundProperty, _vm.NotificationIsWarning ? "WarnFg" : "OkFg");
        if (_vm.IsPanelVisible)
        {
            SidePanel.Visibility = Splitter.Visibility = Visibility.Visible;
            if (PanelColumn.Width.Value < 50) PanelColumn.Width = new GridLength(440);
        }
        else
        {
            SidePanel.Visibility = Splitter.Visibility = Visibility.Collapsed;
            PanelColumn.Width = new GridLength(0);
        }
    }

    private void AddressBox_GotFocus(object sender, KeyboardFocusChangedEventArgs e) { if (_vm is not null) _vm.AddressFocused = true; }
    private void AddressBox_LostFocus(object sender, KeyboardFocusChangedEventArgs e) { if (_vm is not null) _vm.AddressFocused = false; }

    private void ManageProfiles_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        new ProfileManagerWindow(_vm) { Owner = this }.ShowDialog();
    }

    private void Unrestricted_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Runtime.Agents.Agents.All(a => a.IsRevoked))
        {
            MessageBox.Show(this, "No agent is paired. Pair an agent first (bridge pair).", "Unrestricted override", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new UnrestrictedWindow(new UnrestrictedViewModel(_vm.Runtime, _vm.OperatorIdentity, _vm.ActiveTab?.TabId)) { Owner = this };
        if (dlg.ShowDialog() == true) _vm.Governance.Refresh();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_vm is not null && (_vm.Runtime.Dispatcher.Recent(50).Any(a => a.State == ActionState.Executing) || _vm.Runtime.Leases.Active.Count > 0))
        {
            if (MessageBox.Show(this, "An agent action is executing or an unrestricted lease is active. Exit anyway? Leases are revoked and never restored.",
                    "Exit", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnClosing(e);
    }
}
