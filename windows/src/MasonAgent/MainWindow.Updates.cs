using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>
/// "A new Mason is out": the update card at the foot of the sidebar and Settings › General. The daily check (silent on
/// failure) is CodeUpdates, shared with the CLI. Update downloads the installer from the pinned GitHub release and
/// checks its SHA-256; Restart now stops owned models, hands over to a relauncher that runs Setup silently once Mason
/// has exited, and opens Mason again through Explorer. A copy that came as a ZIP: Update opens the release page.
/// </summary>
public sealed partial class MainWindow
{
    enum UpdateStage { None, Available, Downloading, Ready, Failed }
    UpdateStage updateStage;
    string? updateVersion, updateNotes;
    string updateReason = "";
    long updateDone, updateTotal;
    CancellationTokenSource? updateDownload;
    /// <summary>A download started by "Install updates automatically": the card stays closed until it is Ready.</summary>
    bool updateQuiet;
    /// <summary>"restart" or "quit": run the installer when the window closes, reopening Mason for "restart".</summary>
    string? installOnClose;
    bool restartWhenIdle;
    Border? updateCard;
    StackPanel? updateCardBody;
    readonly DispatcherTimer updateIdle = new() { Interval = TimeSpan.FromSeconds(1) };
    /// <summary>Asks every hour whether a day has gone by since the last check, for a Mason that stays open.</summary>
    readonly DispatcherTimer updateAgain = new() { Interval = TimeSpan.FromHours(1) };
    // Set only by review captures, so the card can be drawn in each state without a real release.
    bool updatePreview;

    /// <summary>A stack with 2 px between title and subtitle.</summary>
    static StackPanel Stack2(params UIElement[] items) { var p = new StackPanel { Spacing = 2 }; foreach (var i in items) p.Children.Add(i); return p; }

    static bool ZipCopy { get; } = CodeUpdates.ZipCopy(AppContext.BaseDirectory);

    /// <summary>
    /// The update card (shared contract with the window shell, which places it at the sidebar foot above Add project and
    /// Settings). 236 px, sidebar-tinted, hairline, 10 px radius and padding; it hides itself when there is nothing to
    /// say. The first call starts the checks.
    /// </summary>
    public FrameworkElement UpdateCard()
    {
        if (updateCard != null) return updateCard;
        updateCardBody = new StackPanel { Spacing = 8 };
        updateCard = new Border { Width = 236, Padding = new Thickness(10), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = updateCardBody, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(updateCard, "Mason update");
        AutomationProperties.SetLiveSetting(updateCard, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        void Tint()
        {
            bool dark = root.ActualTheme == ElementTheme.Dark;
            if (BrandHighContrast) { updateCard.ClearValue(Border.BackgroundProperty); updateCard.BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"]; return; }
            updateCard.Background = new SolidColorBrush(ThemePalette.Pane(dark));
            updateCard.BorderBrush = new SolidColorBrush(ThemePalette.Line(dark));
        }
        root.ActualThemeChanged += (_, _) => { Tint(); RenderUpdateCard(); };
        Tint();
        updateIdle.Tick += (_, _) => WindowWork.Run(() =>
        {
            if (updateStage != UpdateStage.Ready) { updateIdle.Stop(); return; }
            if (restartWhenIdle && !WorkGoingOn && backgroundAtWork == 0) { updateIdle.Stop(); _ = RestartToUpdate(); return; }
            if (updateSaid != UpdateSays()) RenderUpdateCard();
        });
        updateAgain.Tick += async (_, _) =>
        {
            // An update on its way stays the one that was chosen; the next start looks for a newer one.
            bool busy = WorkGoingOn || updateDownload != null || installOnClose != null;
            try { if (await Task.Run(() => CodeUpdates.CheckAgain(Store.Root, busy))) ShowUpdateNotice(); } catch (Exception) { }
        };
        updateAgain.Start();
        Closed += (_, _) => { updateIdle.Stop(); updateAgain.Stop(); updateDownload?.Cancel(); if (installOnClose != null) LaunchInstaller(installOnClose == "restart"); };
        extraCaptures.Add(("update-available", () => PreviewUpdate(UpdateStage.Available)));
        extraCaptures.Add(("update-downloading", () => PreviewUpdate(UpdateStage.Downloading)));
        extraCaptures.Add(("update-ready", () => PreviewUpdate(UpdateStage.Ready)));
        extraCaptures.Add(("update-failed", () => PreviewUpdate(UpdateStage.Failed)));
        // What an installed or passed-by release left under updates goes now (the same tidy macOS does at start).
        _ = Task.Run(() => CodeUpdates.Tidy(Store.Root, CodeUpdates.CurrentVersion()));
        ShowUpdateNotice();
        _ = CheckForUpdates();
        return updateCard;
    }

    async Task CheckForUpdates(bool force = false)
    {
        try { await Task.Run(() => CodeUpdates.Check(Store.Root, force)); } catch (Exception) { return; }
        DispatcherQueue.Later(ShowUpdateNotice);
    }

    /// <summary>Works out the card's state from update-check.json: newer than this build, checks on, not dismissed;
    /// Ready when its installer is already downloaded and verified. With automatic installs on, a download starts.</summary>
    void ShowUpdateNotice()
    {
        if (updateCard == null || updatePreview) return;
        if (updateStage is UpdateStage.Downloading) return;
        var state = CodeUpdates.Load(Store.Root);
        var latest = CodeUpdates.Notice(state, CodeUpdates.CurrentVersion());
        if (latest == null) { updateStage = UpdateStage.None; RenderUpdateCard(); return; }
        if (updateStage == UpdateStage.Failed && updateVersion == latest) { RenderUpdateCard(); return; }
        updateVersion = latest; updateNotes = state.Notes;
        updateStage = !ZipCopy && CodeUpdates.ReadyInstaller(state) != null ? UpdateStage.Ready : UpdateStage.Available;
        RenderUpdateCard();
        if (updateStage == UpdateStage.Available && state.AutoInstall && !ZipCopy && CodeUpdates.SetupAsset(state) != null) _ = DownloadUpdate(quiet: true);
    }

    async Task DownloadUpdate(bool quiet)
    {
        if (updateDownload != null) return;
        using var cancel = new CancellationTokenSource(); updateDownload = cancel;
        updateQuiet = quiet; updateStage = UpdateStage.Downloading; updateDone = 0; updateTotal = CodeUpdates.SetupAsset(CodeUpdates.Load(Store.Root))?.Size ?? 0;
        RenderUpdateCard();
        try
        {
            await Task.Run(() => CodeUpdates.DownloadInstaller(Store.Root, (done, total) => DispatcherQueue.Later(() => { updateDone = done; updateTotal = total; RenderUpdateCard(); }), cancel.Token));
            updateStage = UpdateStage.Ready;
        }
        catch (OperationCanceledException) { updateStage = UpdateStage.Available; }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or UnauthorizedAccessException)
        {
            updateStage = UpdateStage.Failed; updateReason = error.Message;
        }
        finally { updateDownload = null; updateQuiet = false; RenderUpdateCard(); }
    }

    async Task OpenReleasePage()
    {
        var url = CodeUpdates.Load(Store.Root).Url ?? CodeUpdates.ReleasePages + "latest";
        if (Uri.TryCreate(url, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps && link.Host == "github.com") await Windows.System.Launcher.LaunchUriAsync(link);
    }

    /// <summary>What Ready says now, by what works in the window and in the background; shown again when it changes.</summary>
    (string Body, string Restart) UpdateSays() => CodeUpdateWait.Card(updateVersion ?? "", runningSession?.Invoke() != null, answeredChat?.Invoke() != null, updatePreview ? 0 : backgroundAtWork, restartWhenIdle, installOnClose == "quit");
    (string Body, string Restart) updateSaid;

    /// <summary>Restart now: check the installer once more, then close; the window's Closed event starts the relauncher.</summary>
    Task RestartToUpdate() => WindowWork.Run(async () =>
    {
        if (updatePreview) return;
        // A background run that has just started is waited for as well.
        try { backgroundAtWork = await Task.Run(() => CodeBackground.AtWork(new LocalTasks(Store.Root))); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (WorkGoingOn || backgroundAtWork > 0) { restartWhenIdle = true; updateIdle.Start(); RenderUpdateCard(); return; }
        restartWhenIdle = false;
        var state = CodeUpdates.Load(Store.Root);
        if (CodeUpdates.ReadyInstaller(state) is not { } path || CodeUpdates.SetupAsset(state) is not { } asset || !CodeUpdates.Verify(path, asset))
        {
            updateStage = UpdateStage.Failed; updateReason = "The downloaded installer changed on disk, so it wasn't run. Try again to download it fresh.";
            RenderUpdateCard(); return;
        }
        installOnClose = "restart";
        _ = closing.Request();
    });

    /// <summary>Stops models Mason owns and starts the relauncher, which waits for this process to exit.</summary>
    void LaunchInstaller(bool reopen)
    {
        try
        {
            var state = CodeUpdates.Load(Store.Root);
            if (CodeUpdates.ReadyInstaller(state) is not { } path || CodeUpdates.SetupAsset(state) is not { } asset || !CodeUpdates.Verify(path, asset)) return;
            // "When I quit": Setup would end a background run that still works. The update stays ready for the next time.
            if (!reopen && CodeBackground.AtWork(new LocalTasks(Store.Root)) > 0) return;
            try { modelServing.Dispose(); } catch (Exception e) when (e is InvalidOperationException or IOException) { }
            CodeUpdates.StartInstaller(Store.Root, path, Environment.ProcessId, reopen ? Path.Combine(AppContext.BaseDirectory, "MasonAgent.exe") : null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    void PreviewUpdate(UpdateStage stage)
    {
        UpdateCard();
        updatePreview = true; updateStage = stage; updateVersion = "2.14.0"; updateNotes = "Thread-first layout, keep automatically, faster reviews.";
        updateDone = 38L << 20; updateTotal = 61L << 20; updateReason = "The download didn't match the published file, so it was discarded.";
        RenderUpdateCard();
    }

    void RenderUpdateCard()
    {
        if (updateCard == null || updateCardBody == null) return;
        bool show = updateStage switch { UpdateStage.None => false, UpdateStage.Downloading => !updateQuiet, _ => true };
        updateCard.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        updateCardBody.Children.Clear();
        if (!show) return;
        bool dark = root.ActualTheme == ElementTheme.Dark;
        TextBlock Title(string text) => new() { Text = text, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        TextBlock Body(string text) { var t = Muted(text, 12); t.FontSize = 12; t.TextWrapping = TextWrapping.Wrap; t.LineHeight = 17; return t; }
        Button Accent(string text, RoutedEventHandler click) { var b = Button(text, click, true); b.Height = 28; b.MinHeight = 28; b.Padding = new Thickness(10, 0, 10, 0); b.FontSize = 12; b.CornerRadius = new CornerRadius(6); return b; }
        Button Plain(string text, RoutedEventHandler click)
        {
            var b = Button(text, click); b.Height = 28; b.MinHeight = 28; b.Padding = new Thickness(8, 0, 8, 0); b.FontSize = 12; b.CornerRadius = new CornerRadius(6);
            b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderThickness = new Thickness(0);
            if (!BrandHighContrast) b.Foreground = new SolidColorBrush(ThemePalette.Muted(dark));
            return b;
        }
        HyperlinkButton Link(string text, RoutedEventHandler click) { var l = new HyperlinkButton { Content = text, FontSize = 12, Height = 28, MinHeight = 28, Padding = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center }; l.Click += click; return l; }
        StackPanel Actions(params UIElement[] items) { var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 }; foreach (var i in items) p.Children.Add(i); return p; }
        var v = updateVersion ?? "";
        switch (updateStage)
        {
            case UpdateStage.Available:
            {
                updateCardBody.Children.Add(Title($"Mason {v} is out"));
                if (!string.IsNullOrWhiteSpace(updateNotes)) updateCardBody.Children.Add(Body(updateNotes));
                var row = new Grid(); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                if (ZipCopy && !updatePreview) updateCardBody.Children.Add(Body("This copy came as a ZIP. Get the new ZIP from the release page and copy its files over this one."));
                var update = Accent("Update", async (_, _) => { if (updatePreview) return; if (ZipCopy) await OpenReleasePage(); else await DownloadUpdate(quiet: false); });
                if (ZipCopy) ToolTipService.SetToolTip(update, "Opens the release page. This copy is in " + AppContext.BaseDirectory);
                row.Children.Add(Actions(update, Link("What's new", async (_, _) => await OpenReleasePage())));
                var later = Plain("Later", (_, _) =>
                {
                    if (updatePreview || updateVersion == null) return;
                    try { CodeUpdates.Dismiss(Store.Root, updateVersion); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    updateStage = UpdateStage.None; RenderUpdateCard();
                });
                AutomationProperties.SetName(later, "Later · hide Mason " + v);
                Grid.SetColumn(later, 1); row.Children.Add(later);
                updateCardBody.Children.Add(row);
                break;
            }
            case UpdateStage.Downloading:
            {
                updateCardBody.Children.Add(Title($"Downloading {v}"));
                var bar = new ProgressBar { Height = 4, MinHeight = 4, Minimum = 0, Maximum = Math.Max(1, updateTotal), Value = Math.Min(updateDone, Math.Max(1, updateTotal)), CornerRadius = new CornerRadius(2), IsIndeterminate = updateTotal <= 0 };
                AutomationProperties.SetName(bar, "Download progress");
                updateCardBody.Children.Add(BrandControl(bar));
                var row = new Grid(); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var amount = Body($"{updateDone / 1048576d:0} of {updateTotal / 1048576d:0} MB"); amount.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(amount);
                var cancel = Link("Cancel", (_, _) => updateDownload?.Cancel()); cancel.Padding = new Thickness(6, 0, 0, 0);
                Grid.SetColumn(cancel, 1); row.Children.Add(cancel);
                updateCardBody.Children.Add(row);
                break;
            }
            case UpdateStage.Ready:
            {
                updateCardBody.Children.Add(Title("Ready to install"));
                updateSaid = UpdateSays(); updateCardBody.Children.Add(Body(updateSaid.Body));
                var restart = Accent(updateSaid.Restart, (_, _) => _ = RestartToUpdate());
                restart.IsEnabled = !restartWhenIdle;
                var quit = Plain("When I quit", (_, _) => { if (updatePreview) return; installOnClose = "quit"; restartWhenIdle = false; RenderUpdateCard(); });
                updateCardBody.Children.Add(installOnClose == "quit" ? Actions(restart) : Actions(restart, quit));
                if (!updatePreview) updateIdle.Start();
                break;
            }
            case UpdateStage.Failed:
            {
                updateCardBody.Children.Add(Title("Couldn't update"));
                updateCardBody.Children.Add(Body(updateReason));
                var retry = Button("Try again", async (_, _) => { if (updatePreview) return; updateStage = UpdateStage.Available; await DownloadUpdate(quiet: false); });
                retry.Height = 28; retry.MinHeight = 28; retry.Padding = new Thickness(10, 0, 10, 0); retry.FontSize = 12; retry.CornerRadius = new CornerRadius(6);
                updateCardBody.Children.Add(Actions(retry, Link("Download page", async (_, _) => await OpenReleasePage())));
                break;
            }
        }
    }

    Action? refreshUpdates;
    /// <summary>Settings › General: Check for updates and Install updates automatically, shared with the CLI's /update.</summary>
    FrameworkElement GeneralSettings()
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = "General", Style = Token("MasonBodyStrong"), Margin = new Thickness(0, 8, 0, 0) });
        var saved = CodeUpdates.Load(Store.Root);
        var unread = new StackPanel();
        var check = new ToggleSwitch { Header = "Check for updates" };
        var automatic = new ToggleSwitch { Header = "Install updates automatically" };
        ToolTipService.SetToolTip(automatic, ZipCopy ? "This copy came as a ZIP, so it has no installer; the card opens the release page instead." : "Downloads a new release on its own and shows Ready to install when it is verified.");
        void ShowUpdates()
        {
            var problem = CodeUpdates.Problem(Store.Root); saved = CodeUpdates.Load(Store.Root);
            unread.Children.Clear(); if (problem != null) unread.Children.Add(UnreadSettings(problem));
            check.Visibility = automatic.Visibility = problem == null ? Visibility.Visible : Visibility.Collapsed;
            check.IsOn = saved.Enabled; automatic.IsOn = saved.AutoInstall; automatic.IsEnabled = saved.Enabled;
        }
        async Task<bool> SaveUpdates(Action change)
        {
            try { change(); ShowUpdates(); return true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowUpdates(); await Notice("The setting could not be saved", error.Message); return false; }
        }
        // Only the user's own change differs from what is saved.
        check.Toggled += async (_, _) =>
        {
            if (check.IsOn == saved.Enabled || !await SaveUpdates(() => CodeUpdates.SetEnabled(Store.Root, check.IsOn))) return;
            if (saved.Enabled) await CheckForUpdates(); else { updateDownload?.Cancel(); updateStage = UpdateStage.None; RenderUpdateCard(); }
        };
        automatic.Toggled += async (_, _) =>
        {
            if (automatic.IsOn != saved.AutoInstall && await SaveUpdates(() => CodeUpdates.SetAutoInstall(Store.Root, automatic.IsOn)) && saved.AutoInstall) ShowUpdateNotice();
        };
        refreshUpdates = ShowUpdates; ShowUpdates();
        var note = Muted(CodeUpdates.SettingNote, 12); note.TextWrapping = TextWrapping.Wrap; note.MaxWidth = 300;
        panel.Children.Add(unread); panel.Children.Add(check); panel.Children.Add(automatic); panel.Children.Add(note);
        // How many model steps one request takes before it pauses, shared with the CLI's /steps. harness-like-codex-claude.md §1:
        // empty shows No limit, the default; a number from 1 to 500 sets one.
        var steps = new NumberBox
        {
            Header = "Step limit", Minimum = CodeStepLimit.Min, Maximum = CodeStepLimit.Max, SmallChange = 10, LargeChange = 50,
            Value = CodeStepLimit.Saved(Store.Root) ?? double.NaN, PlaceholderText = CodeStepLimit.NoLimit,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 160, Margin = new Thickness(0, 8, 0, 0),
        };
        AutomationProperties.SetName(steps, "Step limit");
        steps.ValueChanged += async (_, e) =>
        {
            int? chosen = null;
            if (!double.IsNaN(e.NewValue))
            {
                chosen = (int)Math.Clamp(Math.Round(e.NewValue), CodeStepLimit.Min, CodeStepLimit.Max);
                if (chosen != e.NewValue) { steps.Value = chosen.Value; return; }
            }
            try { CodeStepLimit.Save(Store.Root, chosen); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { await Notice("The setting could not be saved", error.Message); }
        };
        var stepsNote = Muted(CodeStepLimit.Note, 12); stepsNote.TextWrapping = TextWrapping.Wrap; stepsNote.MaxWidth = 300;
        panel.Children.Add(steps); panel.Children.Add(stepsNote);
        return panel;
    }
}
