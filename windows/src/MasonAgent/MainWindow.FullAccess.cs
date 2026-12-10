using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

public sealed partial class MainWindow
{
    /// <summary>
    /// Full access's one-time warning (docs/design/access.md, board A). True when it was confirmed before on this computer
    /// or the user confirms now; Cancel keeps the level as it was.
    /// </summary>
    async Task<bool> ConfirmFullAccess(string settingsRoot)
    {
        if (CodeFullAccess.Confirmed(settingsRoot)) return true;
        var points = new StackPanel { Spacing = 4 };
        foreach (var point in CodeFullAccess.Points)
            points.Children.Add(new TextBlock { Text = "•  " + point, TextWrapping = TextWrapping.Wrap, Style = Token("MasonCaptionSecondary"), FontSize = 13 });
        var content = new StackPanel { Spacing = 14, MaxWidth = 420 };
        content.Children.Add(new TextBlock { Text = CodeFullAccess.Text, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(points);
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme, Title = CodeFullAccess.Title, Content = content,
            PrimaryButtonText = CodeFullAccess.Confirm, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        // The confirm button is amber, like the chip it turns on.
        dialog.PrimaryButtonStyle = Token("MasonCautionButton");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        CodeFullAccess.SetConfirmed(settingsRoot);
        return true;
    }
}
