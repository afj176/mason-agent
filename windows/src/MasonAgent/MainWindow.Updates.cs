using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Mason;

/// <summary>
/// Update notices: an InfoBar under the title bar when a newer Mason release is out, and the Check for updates switch in
/// Settings › General. The check itself (once a day, in the background, silent on failure) is CodeUpdates, shared with the CLI.
/// </summary>
public sealed partial class MainWindow
{
    readonly InfoBar updateBar = new() { IsOpen = false, IsClosable = true, Severity = InfoBarSeverity.Informational, Margin = new Thickness(12, 0, 12, 6) };
    string? updateShown;

    /// <summary>A stack with 2 px between title and subtitle.</summary>
    static StackPanel Stack2(params UIElement[] items) { var p = new StackPanel { Spacing = 2 }; foreach (var i in items) p.Children.Add(i); return p; }

    /// <summary>Adds the notice under the title bar, shows the cached result at once, then checks in the background.</summary>
    void StartUpdateNotice(int row)
    {
        AutomationProperties.SetName(updateBar, "Update available");
        var whatsNew = new HyperlinkButton { Content = "What's new" };
        whatsNew.Click += async (_, _) =>
        {
            var url = CodeUpdates.Load(Store.Root).Url;
            if (url != null && Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps) await Windows.System.Launcher.LaunchUriAsync(link);
        };
        updateBar.ActionButton = whatsNew;
        updateBar.CloseButtonClick += (_, _) =>
        {
            if (updateShown != null) try { CodeUpdates.Dismiss(Store.Root, updateShown); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
        Grid.SetRow(updateBar, row); root.Children.Add(updateBar);
        ShowUpdateNotice();
        _ = CheckForUpdates();
    }

    async Task CheckForUpdates()
    {
        try { await Task.Run(() => CodeUpdates.Check(Store.Root)); } catch (Exception) { return; }
        DispatcherQueue.TryEnqueue(ShowUpdateNotice);
    }

    /// <summary>Shows or hides the notice from update-check.json: newer than this build, checks on, not dismissed.</summary>
    void ShowUpdateNotice()
    {
        var latest = CodeUpdates.Notice(CodeUpdates.Load(Store.Root), CodeUpdates.CurrentVersion());
        updateShown = latest;
        if (latest == null) { updateBar.IsOpen = false; return; }
        updateBar.Message = "Mason " + latest + " is available.";
        updateBar.IsOpen = true;
    }

    /// <summary>Settings › General: Check for updates, shared with the CLI's /update on and /update off.</summary>
    FrameworkElement GeneralSettings()
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = "General", Style = Token("MasonBodyStrong"), Margin = new Thickness(0, 8, 0, 0) });
        var check = new ToggleSwitch { Header = "Check for updates", IsOn = CodeUpdates.Load(Store.Root).Enabled };
        check.Toggled += async (_, _) =>
        {
            try
            {
                CodeUpdates.SetEnabled(Store.Root, check.IsOn);
                if (check.IsOn) await CheckForUpdates(); else updateBar.IsOpen = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Notice("The setting could not be saved", error.Message); }
        };
        var note = Muted(CodeUpdates.SettingNote, 12); note.TextWrapping = TextWrapping.Wrap; note.MaxWidth = 300;
        panel.Children.Add(check); panel.Children.Add(note);
        return panel;
    }
}
