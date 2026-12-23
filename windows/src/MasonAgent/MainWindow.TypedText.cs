using Mason.Code;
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

    /// <summary>Puts an earlier message, a suggestion or the start of a command into a message box; what is typed there stays.</summary>
    static void PutInBox(TextBox box, string words, IEnumerable<string>? offered = null)
    {
        var (text, caret) = CodeTypedText.Put(Typed(box), words, offered);
        box.Text = text; box.Focus(FocusState.Programmatic); box.SelectionStart = Math.Min(caret, box.Text.Length);
    }

    /// <summary>The name in a form's box; an empty one is refused.</summary>
    static string NameIn(TextBox box) => box.Text.Trim() is { Length: > 0 } name ? name : throw new ArgumentException("Enter a name.");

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
        line.Visibility = Visibility.Collapsed; line.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        return line;
    }

    /// <summary>A dialog with values to fill in. It closes once <paramref name="save"/> has taken them. A refused value keeps it
    /// open with everything that was typed, and the reason under the form.</summary>
    /// <param name="height">The most room the form takes; a longer one scrolls. 0 for a short one.</param>
    async Task<bool> Form(string title, UIElement content, string button, Func<Task> save, double height = 0)
    {
        if (dialogOpen) return false;
        dialogOpen = true;
        try
        {
            var reason = ReasonLine();
            var body = height > 0 ? new ScrollViewer { Content = content, MaxHeight = height } : content;
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = title, Content = Stack(body, reason), PrimaryButtonText = button, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
            bool saving = false;
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                if (saving) { args.Cancel = true; return; }
                var wait = args.GetDeferral(); saving = true;
                try { await save(); }
                catch (Exception e) { args.Cancel = true; ShowReason(reason, e.Message); }
                finally { saving = false; wait.Complete(); }
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { dialogOpen = false; }
    }

    Task<bool> Form(string title, UIElement content, string button, Action save, double height = 0) => Form(title, content, button, () => { save(); return Task.CompletedTask; }, height);

    static void ShowReason(TextBlock line, string reason)
    {
        if (line.Text == reason) return;
        line.Text = reason; line.Visibility = reason.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (reason.Length > 0) FrameworkElementAutomationPeer.FromElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
