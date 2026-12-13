using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

public sealed partial class MainWindow
{
    /// <summary>Every file a model occupies on disk: split GGUF parts, or the Transformers folder.</summary>
    static string[] ModelFiles(LocalModel model)
    {
        if (Directory.Exists(model.Path)) return [model.Path];
        var split = Regex.Match(Path.GetFileName(model.Path), @"^(?<stem>.+)-00001-of-(?<count>\d{5})\.gguf$", RegexOptions.IgnoreCase);
        if (!split.Success) return [model.Path];
        int count = int.Parse(split.Groups["count"].Value);
        return Enumerable.Range(1, count).Select(i => Path.Combine(Path.GetDirectoryName(model.Path) ?? "", $"{split.Groups["stem"].Value}-{i:00000}-of-{split.Groups["count"].Value}.gguf")).Where(File.Exists).ToArray();
    }

    async Task<bool> ConfirmRecycle(string name, string size)
    {
        if (dialogOpen) return false;
        dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                RequestedTheme = root.RequestedTheme,
                Title = "Move " + name + " to the Recycle Bin?",
                Content = new TextBlock { Text = size + " will be freed. Mason stops listing it. You can restore it from the Recycle Bin.", TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Move to Recycle Bin",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { dialogOpen = false; }
    }
}
