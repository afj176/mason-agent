using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Mason;

/// <summary>What people type: read with its line breaks, and kept when a value is refused
/// (docs/design/review-fixes.md §25).</summary>
public sealed partial class MainWindow
{
    /// <summary>What a box holds, with \n between its lines. WinUI's TextBox gives \r, which Markdown, line splitting and
    /// other programs don't take for a new line. Places in the text stay the same.</summary>
    static string Typed(TextBox box) => box.Text.ReplaceLineEndings("\n");

    /// <summary>What Enter does in a box of several lines, given whether Ctrl and Shift are down; null leaves it a new line. The
    /// box takes the key for a new line before KeyDown is raised, so it is caught on its way down.</summary>
    static void OnEnter(TextBox box, Func<bool, bool, Task?> pressed)
    {
        static bool Down(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        box.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != VirtualKey.Enter || e.Handled || pressed(Down(VirtualKey.Control), Down(VirtualKey.Shift)) is not { } work) return;
            e.Handled = true; await work;
        };
    }

    /// <summary>The line under a box or a form that says why its value was not taken. It takes no room while it is empty.</summary>
    static TextBlock ReasonLine()
    {
        var line = Muted("", 12);
        line.Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        line.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        return line;
    }

    static void ShowReason(TextBlock line, string reason)
    {
        if (line.Text == reason) return;
        line.Text = reason; line.Visibility = reason.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (reason.Length > 0) FrameworkElementAutomationPeer.FromElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
