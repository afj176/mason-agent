using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

public sealed partial class MainWindow
{
    /// <summary>
    /// Whether the user trusts a folder (docs/design/review-fixes.md §4): asked once, before Mason opens or works in it. On
    /// Cancel nothing was opened and nothing changed.
    /// </summary>
    async Task<bool> TrustFolder(string folder)
    {
        // A folder that isn't there has nothing to trust: what it is for says that it is missing.
        if (CodeTrust.Trusted(Store.Root, folder) || !Directory.Exists(folder)) return true;
        // A folder given on the command line is asked about once the window is there.
        if (root.XamlRoot == null)
        {
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            RoutedEventHandler loaded = (_, _) => shown.TrySetResult();
            root.Loaded += loaded; await shown.Task; root.Loaded -= loaded;
        }
        if (dialogOpen) return false;
        string? note; dialogOpen = true;
        try
        {
            // A background run's copy is trusted with its project, so the project is what the user is asked about.
            var asked = CodeTrust.ProjectOf(Store.Root, folder);
            if (await TrustDialog(asked).ShowAsync() != ContentDialogResult.Primary) return false;
            note = CodeTrust.Trust(Store.Root, asked);
        }
        finally { dialogOpen = false; }
        if (note != null) await Notice("Trusted folders", note);
        return true;
    }

    ContentDialog TrustDialog(string folder)
    {
        var content = new StackPanel { Spacing = 14, MaxWidth = 420 };
        content.Children.Add(new TextBlock { Text = CodeVisible.Line(folder), TextWrapping = TextWrapping.Wrap, Style = Token("MasonBodyStrong") });
        content.Children.Add(new TextBlock { Text = CodeTrust.Text, TextWrapping = TextWrapping.Wrap });
        return new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = CodeTrust.Title, Content = content,
            PrimaryButtonText = CodeTrust.Accept, CloseButtonText = CodeTrust.Cancel, DefaultButton = ContentDialogButton.Close,
        };
    }

    ContentDialog? trustShown;
    /// <summary>The dialog for review captures. A dialog is not part of the window's render, so it is drawn on its own.</summary>
    async void CaptureTrust(string folder)
    {
        try
        {
            // The one drawn before this, in the other theme, closes first: only one dialog can be open.
            if (trustShown != null) { trustShown.Hide(); await Task.Delay(300); }
            var dialog = trustShown = TrustDialog(folder);
            dialog.Opened += (_, _) => { if (Part(dialog, "BackgroundElement") is { } surface) captureFlyout = (surface, null!); };
            await dialog.ShowAsync();
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        static FrameworkElement? Part(DependencyObject parent, string name)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (VisualTreeHelper.GetChild(parent, i) is { } child && (child as FrameworkElement is { } element && element.Name == name ? element : Part(child, name)) is { } found) return found;
            return null;
        }
    }
}
