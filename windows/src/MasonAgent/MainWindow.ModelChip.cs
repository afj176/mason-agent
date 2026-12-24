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
    /// <summary>small-model-harness.md §7: whether <paramref name="profile"/> can answer now, and for a stopped model Mason
    /// runs, the library file to load it from (the same file always has the same connection id).</summary>
    (CodeModelGate Gate, LocalModel? Model) ModelGateFor(AiEndpointProfile? profile)
    {
        bool running = profile != null && Loaded().Any(s => s.Profile.Id == profile.Id);
        var gate = CodeModelGates.Of(profile != null, profile?.ManagedCapability != null, running, modelLoad != null);
        return (gate, gate == CodeModelGate.Stopped ? FileOf(profile) : null);
    }

    /// <summary>The line above a message box while its message waits for the model (updates-models.md board 5): the sentence,
    /// then Cancel, which gives the message back and stops the load.</summary>
    Border HoldLine(Action giveBack)
    {
        var text = new TextBlock { Text = "Your message will send when the model is ready.", Style = Token("MasonCaptionSecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var cancel = new Button { Content = "Cancel", Style = Token("MasonToolButton"), VerticalAlignment = VerticalAlignment.Center };
        cancel.Click += (_, _) => { giveBack(); CancelModelLoad(); };
        AutomationProperties.SetName(cancel, "Cancel the waiting message");
        var ring = new ProgressRing { Width = 12, Height = 12, IsActive = true, VerticalAlignment = VerticalAlignment.Center };
        var box = ThemedBorder("Padding='12,10,12,10' CornerRadius='12' BorderThickness='1' Visibility='Collapsed' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}'");
        box.Child = Columns("auto * auto", 8, ring, text, cancel);
        return box;
    }

    /// <summary>The line above a message box while nothing can answer: "No model is running." with Load and Open Models,
    /// or "Choose a model to start." with Open Models. <c>Show</c> hides it when the gate allows sending.</summary>
    (Border Box, Action<CodeModelGate, LocalModel?> Show) ModelGateLine()
    {
        var text = new TextBlock { Style = Token("MasonCaptionSecondary"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        LocalModel? shown = null;
        var load = Button("", async (_, _) => { if (shown is { } model) await PickModel(model); }, true);
        var open = Button(CodeModelWords.OpenModels, (_, _) => Navigate("Models"));
        var row = Columns("* auto auto", 8, text, load, open);
        var box = ThemedBorder("Padding='12,10,12,10' CornerRadius='12' BorderThickness='1' Visibility='Collapsed' Background='{ThemeResource CardBackgroundFillColorDefaultBrush}' BorderBrush='{ThemeResource CardStrokeColorDefaultBrush}'");
        box.Child = row;
        return (box, (gate, model) =>
        {
            shown = model;
            box.Visibility = CodeModelGates.CanSend(gate) ? Visibility.Collapsed : Visibility.Visible;
            if (CodeModelGates.CanSend(gate)) return;
            text.Text = gate == CodeModelGate.None ? CodeModelWords.ChooseToStart : CodeModelWords.NotRunning;
            load.Visibility = model != null ? Visibility.Visible : Visibility.Collapsed;
            if (model != null) { load.Content = CodeModelWords.Load(ModelsPage.Name(model)); AutomationProperties.SetName(load, CodeModelWords.Load(ModelsPage.Name(model))); }
            // With nothing to load here, Open Models is the way forward, so it takes the accent.
            open.Style = Token(model != null ? "MasonToolButton" : "AccentButtonStyle");
        });
    }

    /// <summary>The message box's Thinking button and its menu (docs/design/models-page.md, Thinking). <c>Show</c> redraws it
    /// and hides it for a model that doesn't declare thinking.</summary>
    (Button Button, Action<bool> Show) ThinkingButton(Func<string> read, Action<string> choose, bool code)
    {
        var button = new Button { Height = 28, MinHeight = 28, Padding = new Thickness(10, 0, 10, 0), CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var label = Txt("", 13, Ink.Muted);
        button.Content = Across(8, label, Sign("\uE70D", 9, Ink.Muted));
        void Show(bool thinks)
        {
            button.Visibility = thinks ? Visibility.Visible : Visibility.Collapsed;
            label.Text = "Thinking: " + CodeThinking.Label(read());
            AutomationProperties.SetName(button, label.Text);
        }
        button.Click += (_, _) => OpenThinking(button, read, i => { choose(i); Show(true); }, code);
        return (button, Show);
    }
    void OpenThinking(Button button, Func<string> read, Action<string> choose, bool code) =>
        OptionMenu(CodeThinking.Choices.Select(c => (CodeThinking.Label(c), CodeThinking.Hint(c, code))).ToArray(), Array.IndexOf(CodeThinking.Choices, CodeThinking.Normalize(read())),
            i => choose(CodeThinking.Choices[i]), 318, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.TopEdgeAlignedLeft).ShowAt(button);
    /// <summary>Whether the model in use declares that it thinks, from its file, its server or its card.</summary>
    bool ModelThinks() => CurrentModel() is { } profile && ModelsCard.Thinks(FileOf(profile) is { } file ? Described(file)?.Merged : ModelAbilities.Describe(profile).Merged);
    bool ModelSees(AiEndpointProfile profile) => (FileOf(profile) is { } file ? ReadsImages(file) : ModelAbilities.ReadsImages(profile)) == true;

    /// <summary>"NAME can't read images" in a code thread (docs/design/models-page.md): a model here that can, and the
    /// context it fits; then Keep going without, and Switch model, which loads it as the one in use.</summary>
    Border ImagesCard(AiEndpointProfile asked, Action keepGoing)
    {
        if (modelLoad != null && loadingModel is { } path)
        {
            var name = libraryFiles.FirstOrDefault(m => m.Path == path) is { } loading ? ModelsPage.Name(loading) : "the model";
            return Panel(Columns("auto * auto", 16, Pose(PoseLoadingModel, 64, "loading the model"), Down(3, Txt("Loading " + name, 14, strong: true), Txt("This request carries on when it’s ready.", 13, Ink.Muted)), Act("Cancel", CancelModelLoad, height: 30)), new Thickness(18, 14, 18, 14), 12);
        }
        int Fits(LocalModel m) => RoomOf(m);
        var other = ModelsCard.Seeing(ListedFiles().Where(m => LoadedModel(m) != null || CantRun(m) == null).Select(m => (m, ReadsImages(m), LoadedModel(m) != null, Fits(m), m.Bytes)));
        var fits = other == null || Fits(other) == 0 ? null : ModelLadder.Label(Fits(other));
        var words = Down(3, Txt(ModelsCard.CantSeeTitle(NameOf(asked)), 14, strong: true), Wrapped(ModelsCard.CantSee(other == null ? null : ModelsPage.Name(other), fits), 13));
        if (other != null && modelNote is { } note && note.Path == other.Path) words.Children.Add(Wrapped(note.Text, 12, Ink.Warn));
        return Panel(Columns("* auto auto", 16, words, Act("Keep going without", keepGoing, height: 30),
            other == null ? Act("Open Models", () => OpenModels(ModelsView.Card), true, 30) : Act("Switch model", () => _ = PickModel(other), true, 30)), new Thickness(18, 16, 18, 16), 12);
    }
    LlamaNotice? llamaNotice;
    // Review captures draw each chip state without a real model.
    (ChipState State, string Text)? chipPreview;

    /// <summary>False while a model Mason starts is loading or warming up. The composer holds a message sent meanwhile
    /// ("Your message will send when the model is ready.") and sends it when this turns true.</summary>
    public bool ModelReady => modelLoad == null;
    /// <summary>Raised on the UI thread when <see cref="ModelReady"/> changes.</summary>
    public event Action? ModelReadyChanged;
    /// <summary>Whether the last load ended with a model that answers. When it did not, the messages held for it go back to
    /// their boxes (docs/design/review-fixes.md §18).</summary>
    bool modelLoaded;
    /// <summary>The composer's Cancel while a model loads: stops the load at once.</summary>
    public void CancelModelLoad() { modelServing.CancelStarting(); modelLoad?.Cancel(); }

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
        var server = librarySettings.LlamaServer;
        return ModelCompatibility.Pick(model, runtimeFacts, server, LlamaRuntime.IsManaged(server));
    }

    /// <summary>
    /// The model Mason is serving rides in the title bar, so it stays in view on every page. It is a live
    /// observation of the model in use, and opens the list to change it (docs/design/models-page.md, Title bar).
    /// </summary>
    void BuildTitleModel()
    {
        AutomationProperties.SetName(titleModel, "Model");
        titleModel.MinHeight = 26; titleModel.Height = 26; titleModel.Padding = new Thickness(10, 0, 10, 0); titleModel.CornerRadius = new CornerRadius(6);
        titleModel.Click += (_, _) =>
        {
            if (chipPreview == null && modelServing.LastFailure is { } failure && modelServing.Starting == null && Loaded().Length == 0 && CurrentModel() is null or { ManagedCapability: not null }) ShowLoadFailure(failure);
            else OpenTitleList();
        };
        root.ActualThemeChanged += (_, _) => { titleModelShown = ""; UpdateTitleModel(); };
        modelServing.StateChanged += () => DispatcherQueue.Later(UpdateTitleModel);
        ModelsChanged += UpdateTitleModel;
        titleModelTimer.Tick += (_, _) => WindowWork.Run(UpdateTitleModel);
        titleModelTimer.Start();
        Closed += (_, _) => titleModelTimer.Stop();
        foreach (var (name, state, text) in new[] { ("chip-loading", ChipState.Loading, "Loading Qwen3-Coder-30B · 62%"), ("chip-warming", ChipState.WarmingUp, "Warming up Qwen3-Coder-30B"), ("chip-ready", ChipState.Ready, "Qwen3-Coder-30B · local"), ("chip-failed", ChipState.Failed, "Couldn't load Qwen3-Coder-30B") })
            extraCaptures.Add((name, () => { chipPreview = (state, text); titleModelShown = ""; UpdateTitleModel(); }));
        UpdateTitleModel();
    }

    (ChipState State, string Text, string Tip) ChipNow()
    {
        if (chipPreview is { } preview) return (preview.State, preview.Text, preview.Text);
        string Name(LocalModel m) => ModelsPage.Name(m);
        if (modelServing.Starting is { } start)
            return start.Phase == ModelStartupPhase.Checking
                ? (ChipState.WarmingUp, "Warming up " + Name(start.Model), "The server is up; its first test reply is on its way.")
                : (ChipState.Loading, "Loading " + Name(start.Model) + (start.Percent is { } p ? $" · {p}%" : ""), "Reading the weights into memory.");
        int more = Loaded().Length;
        if (ModelInUseNow() is { } live) return (ChipState.Ready, Name(live.Model) + " · local", more > 1 ? $"In use. {more - 1} more loaded." : "In use.");
        if (CurrentModel() is { ManagedCapability: null } connected) return (ChipState.Ready, connected.DisplayName, "In use, at " + connected.Endpoint);
        if (modelServing.LastFailure is { } failure) return (ChipState.Failed, "Couldn't load " + Name(failure.Model), failure.Reason);
        return (ChipState.Idle, "No model running", "Choose a model.");
    }

    void UpdateTitleModel()
    {
        var (state, text, tip) = ChipNow();
        // Loading needs quick updates for its percent; otherwise a slow look is enough.
        titleModelTimer.Interval = state is ChipState.Loading or ChipState.WarmingUp ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(2);
        bool ready = chipPreview != null || ModelReady;
        if (ready != modelReadyShown) { modelReadyShown = ready; ModelReadyChanged?.Invoke(); }
        string key = state + "|" + text + "|" + tip + "|" + root.ActualTheme;
        if (key == titleModelShown) return;
        titleModelShown = key;
        bool dark = root.ActualTheme == ElementTheme.Dark, contrast = BrandHighContrast;
        var dot = new Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center };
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
        else { var down = Glyph("\uE70D", 9); if (!contrast) down.Foreground = Solid(ThemePalette.Muted(dark)); down.Margin = new Thickness(3, 1, 0, 0); content.Children.Add(down); }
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
            _ => text + ". Choose a model"
        });
        Fluent.Appear(content, 4);
    }

    /// <summary>"Why?": the reason in plain words, the log, and the next step (Update llama.cpp for an architecture this
    /// build can't run).</summary>
    void ShowLoadFailure(ModelStartFailure failure)
    {
        var panel = new StackPanel { Spacing = 8, MaxWidth = 360 };
        panel.Children.Add(new TextBlock { Text = "Couldn't load " + ModelsPage.Name(failure.Model), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var reason = Muted(failure.Reason, 12); reason.FontSize = 12; reason.TextWrapping = TextWrapping.Wrap; reason.IsTextSelectionEnabled = true;
        panel.Children.Add(reason);
        if (failure.Log != null) { var log = Muted("Log: " + failure.Log, 12); log.FontSize = 11; log.TextWrapping = TextWrapping.Wrap; log.IsTextSelectionEnabled = true; panel.Children.Add(log); }
        var flyout = new Flyout { Content = panel, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Button Small(string text, RoutedEventHandler click, bool accent = false) { var b = Button(text, click, accent); b.Height = 28; b.MinHeight = 28; b.Padding = new Thickness(10, 0, 10, 0); b.FontSize = 12; return b; }
        if (failure.Architecture != null && LlamaRuntime.IsManaged(librarySettings.LlamaServer))
            actions.Children.Add(Small("Update and load", async (_, _) => { flyout.Hide(); modelServing.ClearFailure(); await LoadModel(failure.Model); }, true));
        else if (failure.Architecture != null)
            actions.Children.Add(Small("Release page", async (_, _) => { flyout.Hide(); await Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/ggml-org/llama.cpp/releases/latest")); }));
        actions.Children.Add(Small("Open Models", (_, _) => { flyout.Hide(); Navigate("Models"); }));
        actions.Children.Add(Small("Dismiss", (_, _) => { flyout.Hide(); modelServing.ClearFailure(); }));
        panel.Children.Add(actions);
        flyout.ShowAt(titleModel);
    }

    /// <summary>The list under the title bar's model button: every model that can run here, then the models of connected
    /// servers. Picking one loads it and stops the one in use; a loaded or connected one switches at once.</summary>
    void OpenTitleList()
    {
        var rows = Down(2); var list = new ScrollViewer { Content = rows, MaxHeight = Math.Clamp(root.ActualHeight - 190, 220, 620), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var heading = Txt("Model", 15, strong: true); heading.FontFamily = DisplayFont; heading.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        var foot = Txt("", 12, Ink.Muted); Flyout? menu = null;
        var all = Link("Open Models", () => { menu!.Hide(); OpenModels(ModelsView.Card); }, 13);
        var line = Painted(new Border { Height = 1, Margin = new Thickness(0, 6, 0, 0) }, (b, dark) => b.Background = InkBrush(Ink.Line, dark));
        var news = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false }; string newsSeen = "";
        var find = Link("Discover models", () => { menu!.Hide(); OpenDiscover(); }, 13);
        var body = Down(4, Padded(Columns("* auto", 8, heading, Txt("Chat and code both use this one", 12, Ink.Faint)), 12, 4), list, news, line, Padded(foot, 12, 4), Padded(Columns("* auto", 8, find, all), 12, 4)); find.HorizontalAlignment = HorizontalAlignment.Left; body.Width = 422;
        menu = Menu(body, new Thickness(8, 8, 8, 6), 12, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom);
        string seen = "";
        void Show()
        {
            var next = Down(2); var current = CurrentModel();
            var files = ListedFiles().Where(m => LoadedModel(m) != null || CantRun(m) == null).ToArray();
            foreach (var m in files)
            {
                bool used = ModelInUseNow() is { } now && now.Model.Path == m.Path;
                next.Children.Add(ModelRow(m, 42, 7, false, used, () => { menu.Hide(); if (!used) _ = PickModel(m); }));
            }
            if (files.Length == 0) next.Children.Add(Padded(Wrapped(modelScan != null ? "Looking for models…" : "No models on this PC yet. Open Models to get one.", 13), 12, 8));
            var connected = SavedConnections(out var unread).Where(p => p.ForChat && p.Model.Length > 0).ToArray();
            if (unread != null) next.Children.Add(Padded(Wrapped(unread, 13, Ink.Warn), 12, 8));
            if (connected.Length > 0) next.Children.Add(Padded(Txt("Connected", 12, Ink.Muted, strong: true), 12, 6));
            foreach (var p in connected)
            {
                bool used = current?.Id == p.Id;
                var words = Across(8, Txt(p.DisplayName, 13, strong: true)); if (used) words.Children.Add(Txt("In use", 12, Ink.Good));
                next.Children.Add(RowButton(Columns("* auto", 8, words, Txt(Uri.TryCreate(p.Endpoint, UriKind.Absolute, out var at) ? at.Authority : "", 12, Ink.Muted)), p.DisplayName + (used ? ". In use" : ". Connected"), () => { menu.Hide(); UseModel(p.Id); }, used, 42, 7));
            }
            foot.Text = Loaded().Length > 1 ? "Loaded models switch instantly." : Loaded().Length == 1 ? "Picking one loads it and stops the other." : "Picking one loads it.";
            var hint = NewRow(() => menu!.Hide()); var says = hint == null ? "" : Seen(hint); if (says != newsSeen) { newsSeen = says; news.Content = hint; }
            var shown = Seen(next); if (shown == seen) return;
            seen = shown; rows.Children.Clear();
            foreach (var row in next.Children.ToArray()) { next.Children.Remove(row); rows.Children.Add(row); }
        }
        // The fits use a fresh reading of the graphics card.
        menu.Opened += (_, _) => { ModelsChanged += Show; _ = RefreshGpu(); Controls(rows).FirstOrDefault(c => AutomationProperties.GetItemStatus(c) == "Selected")?.Focus(FocusState.Programmatic); };
        menu.Closed += (_, _) => ModelsChanged -= Show;
        Show(); menu.ShowAt(titleModel);
    }
}
