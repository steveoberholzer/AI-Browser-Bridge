using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Bridge.Desktop;

/// <summary>Makes the native title bar match the app theme (Windows 10 20H1+ / Windows 11; ignored elsewhere).</summary>
internal static class WindowTheming
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var value = dark ? 1 : 0;
        try { _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)); }
        catch (Exception) { /* older Windows: keep the default title bar */ }
        // The title bar repaints on the next activation change; nudge it so a live theme switch shows immediately.
        if (window.IsActive && window.WindowStyle != WindowStyle.None)
        {
            var w = window.Width;
            if (!double.IsNaN(w) && window.WindowState == WindowState.Normal) { window.Width = w + 1; window.Width = w; }
        }
    }
}
