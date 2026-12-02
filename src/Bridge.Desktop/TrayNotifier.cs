using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Bridge.Desktop;

/// <summary>
/// Notification-area icon: shows pending work in its tooltip, offers Show and Emergency stop, and raises a Windows
/// notification (plus a flashing taskbar button) when something needs the operator while the window isn't in front.
/// Notification text is deliberately generic (agent, risk, profile): no page content or field values, because
/// Windows keeps notifications in its history.
/// </summary>
internal sealed class TrayNotifier : IDisposable
{
    private readonly Window _window;
    private readonly Forms.NotifyIcon _icon;
    private Action? _onBalloonClick;

    public TrayNotifier(Window window, Action emergencyStop)
    {
        _window = window;
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show AI Browser Bridge", null, (_, _) => ShowWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        var stop = menu.Items.Add("Emergency stop", null, (_, _) => window.Dispatcher.BeginInvoke(emergencyStop));
        stop.ForeColor = System.Drawing.Color.FromArgb(0xC4, 0x22, 0x2B);
        stop.Font = new System.Drawing.Font(stop.Font, System.Drawing.FontStyle.Bold);

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "AI Browser Bridge",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
        _icon.BalloonTipClicked += (_, _) => window.Dispatcher.BeginInvoke(() => { ShowWindow(); _onBalloonClick?.Invoke(); });
    }

    public bool NotificationsEnabled { get; set; } = true;

    public void SetStatus(int pendingApprovals, int openQuestions)
    {
        var text = "AI Browser Bridge";
        if (pendingApprovals > 0) text += $" - {pendingApprovals} approval{(pendingApprovals == 1 ? "" : "s")} waiting";
        if (openQuestions > 0) text += $" - {openQuestions} question{(openQuestions == 1 ? "" : "s")}";
        _icon.Text = text.Length > 63 ? text[..63] : text; // NotifyIcon limit
    }

    /// <summary>Notifies only when the window isn't the foreground window (the operator is looking elsewhere).</summary>
    public void Notify(string title, string text, Action? onClick = null)
    {
        if (_window.IsActive) return;
        Flash();
        if (!NotificationsEnabled) return;
        _onBalloonClick = onClick;
        _icon.ShowBalloonTip(10_000, title, text, Forms.ToolTipIcon.Info);
    }

    private void ShowWindow()
    {
        if (_window is MainWindow main) main.RestoreFromMinimized();
        else if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Show();
        _window.Activate();
    }

    private void Flash()
    {
        var hwnd = new WindowInteropHelper(_window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var info = new FlashInfo { cbSize = (uint)Marshal.SizeOf<FlashInfo>(), hwnd = hwnd, dwFlags = FlashwAll | FlashwTimerNoFg, uCount = uint.MaxValue };
        FlashWindowEx(ref info);
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        using var stream = info.Stream;
        return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    private const uint FlashwAll = 3, FlashwTimerNoFg = 12;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}
