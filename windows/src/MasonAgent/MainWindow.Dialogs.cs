using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
namespace Mason;

public sealed partial class MainWindow
{
    readonly CodeDialogPlace dialogPlace = new();
    bool dialogOpen => dialogPlace.Taken;

    /// <summary>The one way to show a dialog. Null when another one is open, so nobody was asked.</summary>
    Task<ContentDialogResult?> ShowDialog(ContentDialog dialog) => dialogPlace.Show(() => dialog.ShowAsync().AsTask());

    void SayWhatWasNotCopied() => Copied.Refused = words => _ = Notice("Copy", words);

    async Task<bool> OfferModelCpuRetry(string detail) => await ShowDialog(new ContentDialog
    {
        XamlRoot = root.XamlRoot,
        RequestedTheme = root.RequestedTheme,
        Title = "The engine can’t use your graphics card",
        Content = WithPose(PoseAttention, new ScrollViewer
        {
            MaxHeight = 340,
            Content = new TextBlock
            {
                Text = "Start it on the processor instead? Replies will be much slower.\n\n" + detail,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            }
        }),
        PrimaryButtonText = "Start on the processor",
        CloseButtonText = "Cancel",
        DefaultButton = ContentDialogButton.Close
    }) == ContentDialogResult.Primary;

    // Notices about the machine or its setup ask the user to act ("needs attention"); the rest report something that broke.
    static readonly string[] AttentionNotices = ["Runtime", "Runtime setup", "llama.cpp", "Quantized runtime", "Hugging Face access", "Model folder", "Model locations", "Download storage", "Quick setup", "AI request active", DeleteSessionTitle, RemoveProjectTitle];
    const string DeleteSessionTitle = "Delete session", RemoveProjectTitle = "Remove project from Mason";

    /// <summary>A dialog body with a 64 px pose at its left.</summary>
    static FrameworkElement WithPose(string pose, FrameworkElement body, string? meaning = null)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var art = MascotImage(pose, 64, meaning ?? (pose == PoseAttention ? "needs your attention" : "something went wrong"));
        art.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(art);
        Grid.SetColumn(body, 1); grid.Children.Add(body);
        return grid;
    }

    async Task Notice(string title, string message)
    {
        if (await ShowDialog(new ContentDialog { XamlRoot = root.XamlRoot, Title = title, Content = WithPose(AttentionNotices.Contains(title) ? PoseAttention : PoseFailed, new ScrollViewer { Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }, MaxHeight = 500 }), CloseButtonText = "Close", RequestedTheme = root.RequestedTheme }) == null) status.Text = message;
    }
}







