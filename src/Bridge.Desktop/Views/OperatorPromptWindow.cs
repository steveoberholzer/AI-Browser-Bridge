using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Bridge.Desktop.Views;

/// <summary>
/// Operator-only yes/no prompt for browser-initiated requests (downloads, site permissions).
/// Modeless (no nested message loop inside WebView2 callbacks), defaults to "No": Enter, Esc and closing the window all decline.
/// "Allow" needs a deliberate click (or Alt+A). Agents have no API to answer it.
/// </summary>
public sealed class OperatorPromptWindow : Window
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<bool> Result => _result.Task;

    public OperatorPromptWindow(Window? owner, string title, string message, string allowText, string denyText)
    {
        Title = title;
        if (owner is { IsLoaded: true }) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        AutomationProperties.SetAutomationId(this, "OperatorPrompt");

        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, Margin = new Thickness(0, 0, 0, 14) };
        AutomationProperties.SetAutomationId(text, "PromptMessage");
        var allow = new Button { Content = "_" + allowText, MinWidth = 110, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
        AutomationProperties.SetAutomationId(allow, "PromptAllow");
        var deny = new Button { Content = denyText, MinWidth = 110, IsDefault = true, IsCancel = true, Padding = new Thickness(10, 4, 10, 4) };
        AutomationProperties.SetAutomationId(deny, "PromptDeny");
        allow.Click += (_, _) => Finish(true);
        deny.Click += (_, _) => Finish(false);
        Closed += (_, _) => _result.TrySetResult(false);
        Loaded += (_, _) => { deny.Focus(); Keyboard.Focus(deny); };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(allow);
        buttons.Children.Add(deny);
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(text);
        root.Children.Add(buttons);
        Content = root;
        SetResourceReference(StyleProperty, "AppWindow");
    }

    private void Finish(bool allowed)
    {
        _result.TrySetResult(allowed);
        Close();
    }

    /// <summary>Shows the prompt on the owner's dispatcher and completes when the operator answers (or closes it).</summary>
    public static Task<bool> AskAsync(Window owner, string title, string message, string allowText, string denyText)
    {
        return owner.Dispatcher.Invoke(() =>
        {
            var w = new OperatorPromptWindow(owner, title, message, allowText, denyText);
            w.Show();
            w.Activate();
            return w.Result;
        });
    }
}
