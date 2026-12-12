using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Mason.Code;

namespace Mason;

/// <summary>
/// The title-bar model chip and the model contracts the window shell uses. A model counts as loaded only after a real
/// reply (ModelServing): while it loads the chip says Loading (with the log's percent when it has one), then Warming
/// up, then the model's name with a green dot; a failed load reads "Couldn't load" with "Why?". The shell positions
/// <c>titleModel</c>, holds a message sent while <see cref="ModelReady"/> is false, and asks <see cref="ModelPickState"/>
/// for each row of its picker.
/// </summary>
public sealed partial class MainWindow
{
    enum ChipState { Idle, Loading, WarmingUp, Ready, Failed }
    bool modelReadyShown = true;
    /// <summary>The Models page found or forgot model files: the "Load …" button above a message box may now know its file.</summary>
    event Action? ModelLibraryChanged;

    AiEndpointProfile[] RunningChatModels(bool coding, Guid? selected = null) => modelServing.Running
        .Where(s => s.Owner.IsRunning && s.Model.Task == "Chat" && (s.Profile.Id == selected || !coding || canWriteCode(s.Model)))
        .Select(s => s.Profile).ToArray();

    ComposerModels ComposerChoices(bool coding, Guid? selected = null) =>
        new(Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? [], RunningChatModels(coding, selected));

    /// <summary>small-model-harness.md §7: whether <paramref name="profile"/> can answer now, and for a stopped model Mason
    /// runs, the library file to load it from (the same file always has the same connection id).</summary>
    (CodeModelGate Gate, LocalModel? Model) ModelGateFor(AiEndpointProfile? profile)
    {
        bool running = profile != null && modelServing.Running.Any(s => s.Owner.IsRunning && s.Profile.Id == profile.Id);
        var gate = CodeModelGates.Of(profile != null, profile?.ManagedCapability != null, running, modelServing.Starting != null);
        LocalModel? model = null;
        if (gate == CodeModelGate.Stopped)
            try { model = libraryModels?.Invoke().FirstOrDefault(m => ModelServing.ProfileId(m) == profile!.Id); }
            catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { }
        return (gate, model);
    }

    /// <summary>The line above a message box while nothing can answer: "No model is running." with Load and Open Models,
    /// or "Choose a model to start." with Open Models. <c>Show</c> hides it when the gate allows sending.</summary>
    (Border Box, Action<CodeModelGate, LocalModel?> Show) ModelGateLine(ComboBox profiles, bool coding)
    {
        var text = new TextBlock { Style = Token("MasonCaptionSecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        LocalModel? shown = null;
        var load = Button("", async (_, _) =>
        {
            if (shown is { } model && startLibraryModel != null) await startLibraryModel(model);
            else Navigate("Models");
        }, true);
        var open = Button(CodeModelWords.OpenModels, (_, _) => Navigate("Models"));
        open.Style = Token("MasonToolButton");
        void Pick(Guid id)
        {
            if (!profiles.IsEnabled || !RunningChatModels(coding).Any(p => p.Id == id)) return;
            if (profiles.Items.OfType<ChatModelChoice>().FirstOrDefault(c => c.Id == id) is { } choice)
                profiles.SelectedItem = choice;
        }
        var use = Button("Use running model", (sender, _) =>
        {
            var running = RunningChatModels(coding);
            if (running.Length == 1) { Pick(running[0].Id); return; }
            var menu = new MenuFlyout();
            foreach (var profile in running)
            {
                var item = new MenuFlyoutItem { Text = profile.DisplayName };
                item.Click += (_, _) => Pick(profile.Id);
                menu.Items.Add(item);
            }
            if (menu.Items.Count > 0) menu.ShowAt((Button)sender);
        }, true);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(text);
        foreach (var button in new[] { use, load, open })
        {
            Grid.SetColumn(button, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(button);
        }
        var box = ThemedBorder("Padding='12,10,12,10' CornerRadius='12' BorderThickness='1' Visibility='Collapsed' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}'");
        box.Child = row;
        return (box, (gate, model) =>
        {
            shown = model;
            box.Visibility = CodeModelGates.CanSend(gate) ? Visibility.Collapsed : Visibility.Visible;
            if (CodeModelGates.CanSend(gate)) return;
            bool available = RunningChatModels(coding).Length > 0;
            use.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            text.Text = gate == CodeModelGate.None
                ? (available ? "Choose a running model." : CodeModelWords.ChooseToStart)
                : (modelServing.Running.Any(s => s.Owner.IsRunning) ? "The selected model is stopped." : CodeModelWords.NotRunning);
            load.Visibility = model != null ? Visibility.Visible : Visibility.Collapsed;
            if (model != null)
            {
                load.Content = available ? "Load selected" : CodeModelWords.Load(ModelLibraryCard.FriendlyName(model.Name));
                load.Style = Token(available ? "MasonToolButton" : "AccentButtonStyle");
                AutomationProperties.SetName(load, CodeModelWords.Load(model.Name));
            }
            // With nothing to load here, Open Models is the way forward, so it takes the accent.
            open.Style = Token(available || model != null ? "MasonToolButton" : "AccentButtonStyle");
        });
    }
    LlamaNotice? llamaNotice;
    // Filled by the Models page: install the newest llama.cpp for the build in use (asking to reload a running model
    // when askReload) and report whether it worked.
    Func<bool, Task<bool>>? installLatestLlama;
    // Review captures draw each chip state without a real model.
    (ChipState State, string Text)? chipPreview;

    /// <summary>False while a model Mason starts is loading or warming up. The composer holds a message sent meanwhile
    /// ("Your message will send when the model is ready.") and sends it when this turns true.</summary>
    public bool ModelReady => modelServing.Starting == null;
    /// <summary>Raised on the UI thread when <see cref="ModelReady"/> changes.</summary>
    public event Action? ModelReadyChanged;
    /// <summary>The composer's Cancel while a model loads: stops the load at once.</summary>
    public void CancelModelLoad() { modelServing.CancelStarting(); aiOperation?.Cancel(); }

    /// <summary>True while the llama.cpp Mason manages has a newer release; the shell draws a 6 px dot on its Models row.</summary>
    public bool RuntimeUpdateAvailable => llamaNotice != null;
    /// <summary>Raised on the UI thread when <see cref="RuntimeUpdateAvailable"/> may have changed.</summary>
    public event Action? RuntimeNoticeChanged;

    void SetLlamaNotice(LlamaNotice? notice)
    {
        if (notice == llamaNotice) return;
        llamaNotice = notice;
        RuntimeNoticeChanged?.Invoke();
    }

    /// <summary>Whether the model picker may load <paramref name="model"/>: selectable, or held back with
    /// "Needs a newer llama.cpp · you have b…" (a build Mason manages) or "…than the one at &lt;folder&gt;" (the user's own).</summary>
    public ModelPick ModelPickState(LocalModel model)
    {
        var server = CurrentLlamaServer();
        return ModelCompatibility.Pick(model, runtimeFacts, server, LlamaRuntime.IsManaged(server));
    }

    /// <summary>The picker's "Update and load": installs the newest llama.cpp for the build in use, then loads the model.</summary>
    public async Task UpdateRuntimeAndLoad(LocalModel model)
    {
        if (installLatestLlama == null || startLibraryModel == null) { Navigate("Models"); selectModelView?.Invoke(2); return; }
        if (!await installLatestLlama(false)) return;
        await startLibraryModel(model);
    }

    static string CurrentLlamaServer()
    {
        try { return ModelLibrarySettings.ReadSaved(System.IO.Path.Combine(Store.Root, "model-library.json"))?.LlamaServer ?? RuntimeDiscovery.Find().LlamaServer; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException) { return ""; }
    }

    /// <summary>
    /// The model Mason is serving rides in the title bar, so it stays in view on every page. It is a live
    /// observation of the managed servers, and a way to the Models page where they are started and stopped.
    /// </summary>
    void BuildTitleModel()
    {
        AutomationProperties.SetName(titleModel, "Running models");
        titleModel.MinHeight = 26; titleModel.Height = 26; titleModel.Padding = new Thickness(10, 0, 10, 0); titleModel.CornerRadius = new CornerRadius(6);
        titleModel.Click += (_, _) =>
        {
            if (chipPreview == null && modelServing.LastFailure is { } failure && modelServing.Starting == null && !modelServing.Running.Any(s => s.Owner.IsRunning)) ShowLoadFailure(failure);
            else Navigate("Models");
        };
        root.ActualThemeChanged += (_, _) => { titleModelShown = ""; UpdateTitleModel(); };
        modelServing.StateChanged += () => DispatcherQueue.TryEnqueue(UpdateTitleModel);
        titleModelTimer.Tick += (_, _) => UpdateTitleModel();
        titleModelTimer.Start();
        Closed += (_, _) => titleModelTimer.Stop();
        foreach (var (name, state, text) in new[] { ("chip-loading", ChipState.Loading, "Loading Qwen3-Coder-30B · 62%"), ("chip-warming", ChipState.WarmingUp, "Warming up Qwen3-Coder-30B"), ("chip-ready", ChipState.Ready, "Qwen3-Coder-30B · local"), ("chip-failed", ChipState.Failed, "Couldn't load Qwen3-Coder-30B") })
            extraCaptures.Add((name, () => { chipPreview = (state, text); titleModelShown = ""; UpdateTitleModel(); }));
        UpdateTitleModel();
    }

    (ChipState State, string Text, string Tip) ChipNow()
    {
        if (chipPreview is { } preview) return (preview.State, preview.Text, preview.Text);
        string Name(LocalModel m) => ModelLibraryCard.FriendlyName(m.Name);
        if (modelServing.Starting is { } start)
            return start.Phase == ModelStartupPhase.Checking
                ? (ChipState.WarmingUp, "Warming up " + Name(start.Model), "The server is up; its first test reply is on its way.")
                : (ChipState.Loading, "Loading " + Name(start.Model) + (start.Percent is { } p ? $" · {p}%" : ""), "Reading the weights into memory. Select to open Models.");
        var live = modelServing.Running.Where(s => s.Owner.IsRunning).ToArray();
        if (live.Length == 1) return (ChipState.Ready, Name(live[0].Model) + " · local", live[0].Profile.DisplayName + " · " + live[0].Profile.Endpoint + "\nAnswered its test reply. Select to open Models.");
        if (live.Length > 1) return (ChipState.Ready, $"{live.Length} models · local", string.Join("\n", live.Select(s => s.Profile.DisplayName + " · " + s.Profile.Endpoint)) + "\nSelect to open Models.");
        if (modelServing.LastFailure is { } failure) return (ChipState.Failed, "Couldn't load " + Name(failure.Model), failure.Reason);
        return (ChipState.Idle, "No model running", "No managed model is running. Select to open Models.");
    }

    Guid[] liveChatServers = [];
    void UpdateTitleModel()
    {
        var (state, text, tip) = ChipNow();
        // Loading needs quick updates for its percent; otherwise a slow look is enough.
        titleModelTimer.Interval = state is ChipState.Loading or ChipState.WarmingUp ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(2);
        bool ready = chipPreview != null || ModelReady;
        // Compare server instances, not names. A reload can change the port without changing the chip.
        if (ready && chipPreview == null)
        {
            var live = modelServing.Running.Where(s => s.Model.Task == "Chat" && s.Owner.IsRunning).Select(s => s.Id).ToArray();
            if (!liveChatServers.SequenceEqual(live))
            {
                liveChatServers = live;
                if (currentRoute == "Code") refreshCodeProfiles?.Invoke();
                if (currentRoute == "Chat") refreshNativeChatProfiles?.Invoke();
            }
        }
        if (ready != modelReadyShown) { modelReadyShown = ready; ModelReadyChanged?.Invoke(); }
        string key = state + "|" + text + "|" + tip + "|" + root.ActualTheme;
        if (key == titleModelShown) return;
        titleModelShown = key;
        bool dark = root.ActualTheme == ElementTheme.Dark, contrast = BrandHighContrast;
        var dot = new Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
        Brush Solid(Color c) => new SolidColorBrush(c);
        switch (state)
        {
            case ChipState.Loading: dot.Stroke = contrast ? (Brush)Application.Current.Resources["SystemColorHighlightColorBrush"] : Solid(ThemePalette.Accent(dark)); dot.StrokeThickness = 1.5; break;
            case ChipState.WarmingUp: dot.Fill = contrast ? (Brush)Application.Current.Resources["SystemColorHighlightColorBrush"] : Solid(ThemePalette.Caution(dark)); break;
            case ChipState.Ready: dot.Fill = contrast ? (Brush)Application.Current.Resources["SystemColorHighlightColorBrush"] : Solid(ThemePalette.Success(dark)); break;
            case ChipState.Failed: dot.Fill = contrast ? (Brush)Application.Current.Resources["SystemColorHighlightColorBrush"] : Solid(ThemePalette.Critical(dark)); break;
            default: dot.Fill = contrast ? (Brush)Application.Current.Resources["SystemColorGrayTextColorBrush"] : Solid(ThemePalette.Muted(dark)); dot.Opacity = .6; break;
        }
        var label = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.NoWrap, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (!contrast) label.Foreground = Solid(state == ChipState.Failed ? ThemePalette.Critical(dark) : state == ChipState.Ready ? ThemePalette.Ink(dark) : ThemePalette.Muted(dark));
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(dot); content.Children.Add(label);
        if (state == ChipState.Failed)
        {
            var why = new TextBlock { Text = "Why?", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
            if (!contrast) why.Foreground = Solid(ThemePalette.Accent(dark));
            content.Children.Add(why);
        }
        if (contrast) { titleModel.ClearValue(Control.BackgroundProperty); titleModel.ClearValue(Control.BorderBrushProperty); }
        else
        {
            titleModel.Background = state == ChipState.Failed ? Solid(ThemePalette.C(dark ? 0x3A1E1Au : 0xFBEDEAu)) : new SolidColorBrush(dark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(150, 255, 255, 255));
            titleModel.BorderBrush = Solid(state == ChipState.Failed ? ThemePalette.AccentAlpha(dark, 0) : BrandLine(dark));
            titleModel.BorderThickness = new Thickness(state == ChipState.Failed ? 0 : 1);
        }
        titleModel.Content = content;
        ToolTipService.SetToolTip(titleModel, tip);
        AutomationProperties.SetName(titleModel, state switch
        {
            ChipState.Failed => text + ". Select for why",
            ChipState.Idle => "No model running. Open Models",
            _ => text + ". Open Models"
        });
        Fluent.Appear(content, 4);
    }

    /// <summary>"Why?": the reason in plain words, the log, and the next step (Update llama.cpp for an architecture this
    /// build can't run).</summary>
    void ShowLoadFailure(ModelStartFailure failure)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 360 };
        panel.Children.Add(new TextBlock { Text = "Couldn't load " + ModelLibraryCard.FriendlyName(failure.Model.Name), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var reason = Muted(failure.Reason, 12); reason.FontSize = 12; reason.TextWrapping = TextWrapping.Wrap; reason.IsTextSelectionEnabled = true;
        panel.Children.Add(reason);
        if (failure.Log != null) { var log = Muted("Log: " + failure.Log, 12); log.FontSize = 11; log.TextWrapping = TextWrapping.Wrap; log.IsTextSelectionEnabled = true; panel.Children.Add(log); }
        var flyout = new Flyout { Content = panel, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Button Small(string text, RoutedEventHandler click, bool accent = false) { var b = Button(text, click, accent); b.Height = 28; b.MinHeight = 28; b.Padding = new Thickness(10, 0, 10, 0); b.FontSize = 12; return b; }
        if (failure.Architecture != null && LlamaRuntime.IsManaged(CurrentLlamaServer()))
            actions.Children.Add(Small("Update and load", async (_, _) => { flyout.Hide(); modelServing.ClearFailure(); await UpdateRuntimeAndLoad(failure.Model); }, true));
        else if (failure.Architecture != null)
            actions.Children.Add(Small("Release page", async (_, _) => { flyout.Hide(); await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/ggml-org/llama.cpp/releases/latest")); }));
        actions.Children.Add(Small("Open Models", (_, _) => { flyout.Hide(); Navigate("Models"); }));
        actions.Children.Add(Small("Dismiss", (_, _) => { flyout.Hide(); modelServing.ClearFailure(); }));
        panel.Children.Add(actions);
        flyout.ShowAt(titleModel);
    }
}
