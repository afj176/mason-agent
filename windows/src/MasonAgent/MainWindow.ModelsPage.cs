using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Mason.Code;

namespace Mason;

/// <summary>
/// The Models page (docs/design/models-page.md): one card for the chosen model with the size in view, the buttons, one
/// memory bar, the other sizes and, when a size is too big, how it should fit; and the Files and Engine panels. It shows the shared state of
/// MainWindow.ModelLibrary.cs and is drawn again when <see cref="ModelsChanged"/> says something moved.
/// </summary>
public sealed partial class MainWindow
{
    enum ModelsView { Card, Discover, Files, Engine, Connections }
    ModelsView modelsView;
    /// <summary>The model chosen on the card; null follows the one in use.</summary>
    string? cardPath;
    FrameworkElement? modelsPage, connectionsEditor;
    readonly ContentControl modelsHead = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false }, modelsBody = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    readonly ContentControl modelsWhole = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch, IsTabStop = false };
    ScrollViewer? modelsScroll; FrameworkElement? modelsTop;
    string modelsSeen = "", modelsPlace = ""; bool modelsQueued;
    /// <summary>With nothing else open the card would say something else.</summary>
    bool cardDiffers;
    string? testingSpeed;
    readonly Dictionary<string, ImageSource> cardPoses = [];

    FrameworkElement BuildModelsPage(FrameworkElement connections)
    {
        connectionsEditor = connections;
        modelsTop = BuildModelsTabs(); var column = Down(18, modelsTop, modelsHead, modelsBody);
        modelsScroll = new ScrollViewer { Content = column, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        (int, bool, bool, bool)? room = null; modelsScroll.SizeChanged += (_, _) => { FitModels(); var now = (DiscoverRoom, BuildsNarrow, PanelsStacked, ToolsUnder); if (room != now) { room = now; ModelsChanged?.Invoke(); } };
        var page = new Grid(); page.Children.Add(modelsScroll); page.Children.Add(modelsWhole);
        modelsPage = page;
        AutomationProperties.SetName(page, "Models");
        page.KeyboardAccelerators.Add(Shortcut(Windows.System.VirtualKey.F, Windows.System.VirtualKeyModifiers.Control, FocusDiscoverSearch)); page.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        // Several changes in a row (a load ending, a new reading) make one redraw.
        ModelsChanged += () =>
        {
            if (modelsQueued) return; modelsQueued = true;
            if (!DispatcherQueue.Later(() => { modelsQueued = false; ShowModels(); refreshPicker?.Invoke(); })) modelsQueued = false;
        };
        modelServing.StateChanged += () => DispatcherQueue.Later(() => ModelsChanged?.Invoke());
        modelInUse.Changed += () => { cardPath = null; };
        root.ActualThemeChanged += (_, _) => { modelsSeen = ""; ShowModels(); };
        selectResources = index => OpenModels(index == 2 ? ModelsView.Connections : ModelsView.Card, false);
        OpenModels(ModelsView.Card, false);
        return page;
    }

    /// <summary>Opens one of the Models pages.</summary>
    void OpenModels(ModelsView view, bool navigate = true)
    {
        if (view != modelsView || !modelsOpened)
        {
            modelsOpened = true; modelsView = view; modelsSeen = ""; SetHead();
            modelsScroll?.ChangeView(null, 0, null, true);
        }
        DownloadsReady(); if (view == ModelsView.Discover) ReadDay();
        bool whole = view == ModelsView.Connections;
        if (modelsScroll != null)
        {
            modelsScroll.Visibility = whole ? Visibility.Collapsed : Visibility.Visible;
            modelsScroll.Padding = new Thickness(24, 22, 24, 22);
            FitModels();
        }
        modelsWhole.Visibility = whole ? Visibility.Visible : Visibility.Collapsed;
        if (whole && modelsWhole.Content == null && connectionsEditor != null)
        {
            var frame = Vertical(Crumb("Connections", ("Engine", ModelsView.Engine)), connectionsEditor); frame.Padding = new Thickness(32, 22, 32, 22);
            modelsWhole.Content = frame;
        }
        if (navigate && currentRoute != "Models and connections") ShowPage("Models and connections");
        ShowModels();
    }

    bool modelsOpened;
    /// <summary>The tabs stay on every page but the ones deeper in Discover, which show the way back instead.</summary>
    void SetHead()
    {
        bool discover = modelsView == ModelsView.Discover, deeper = discover && discoverAt.Step is not (DiscoverStep.Home or DiscoverStep.Search);
        if (modelsTop != null) modelsTop.Visibility = deeper ? Visibility.Collapsed : Visibility.Visible;
        modelsHead.Content = discover ? DiscoverHead() : null; modelsHead.Visibility = discover ? Visibility.Visible : Visibility.Collapsed;
        tabsShown = null; FreshenHead();
    }
    /// <summary>The pages are a centred column of up to 1116 px, and the card and Engine use 880 px of it, so the tabs stay where they are.</summary>
    void FitModels()
    {
        if (modelsScroll is not { ActualWidth: > 0 } scroll) return;
        ((FrameworkElement)scroll.Content).Width = DiscoverWidth;
        modelsBody.MaxWidth = modelsView is ModelsView.Card or ModelsView.Engine ? 880 : double.PositiveInfinity;
    }

    /// <summary>"‹ Models / Engine / Connections".</summary>
    FrameworkElement Crumb(string title, params (string Name, ModelsView View)[] between)
    {
        TextBlock Part(string text, Ink ink) { var t = Txt(text, 20, ink, strong: true); t.FontFamily = DisplayFont; t.FontWeight = Microsoft.UI.Text.FontWeights.Bold; return t; }
        var row = Across(8);
        void Back(string name, ModelsView view, bool arrow)
        {
            var link = new HyperlinkButton { Content = arrow ? Across(6, Sign("", 11, Ink.Muted), Part(name, Ink.Muted)) : Part(name, Ink.Muted), Padding = new Thickness(4, 2, 4, 2), Margin = new Thickness(-4, 0, 0, 0) };
            link.Click += (_, _) => OpenModels(view); Accessible(link, "Back to " + name);
            row.Children.Add(link); row.Children.Add(Part("/", Ink.Faint));
        }
        Back("Models", ModelsView.Card, true);
        foreach (var (name, view) in between) Back(name, view, false);
        row.Children.Add(Part(title, Ink.Text));
        return row;
    }

    /// <summary>Draws the open Models page when what it shows has changed. Holds still while one of its menus is open.</summary>
    void ShowModels()
    {
        if (modelsPage == null || openMenus > 0 || modelsView == ModelsView.Connections || currentRoute != "Models and connections") return;
        if (!libraryReadable) ReadLibrarySettings(); // the file may be right again
        var next = modelsView switch { ModelsView.Files => FilesPage(), ModelsView.Engine => EnginePage(), ModelsView.Discover => DiscoverPage(), _ => CardPage() };
        FreshenHead(); MeasureFiles();
        var seen = modelsView + Seen(next);
        if (seen == modelsSeen) return;
        // A redraw keeps the keyboard where it was.
        var held = root.XamlRoot != null && FocusManager.GetFocusedElement(root.XamlRoot) is Control c && Inside(c, modelsBody) ? c : null; string? focused = held == null ? null : AutomationProperties.GetName(held);
        // A download moves these pages every second: only the parts that changed are swapped.
        var place = modelsView + "|" + (modelsView == ModelsView.Card ? CardModel()?.Path : modelsView == ModelsView.Discover ? discoverAt.Step + discoverAt.Id + DiscoverRoom : filesFolder);
        bool settled = modelsSeen.Length > 0 && place == modelsPlace && (modelsView is ModelsView.Card ? SettleCard(modelsBody.Content as UIElement, next) : Settle(modelsBody.Content as UIElement, next));
        modelsSeen = seen; modelsPlace = place; if (!settled) modelsBody.Content = next;
        if (focused != null && !(settled && Inside(held!, modelsBody))) DispatcherQueue.Later(() =>
        {
            var controls = Controls(settled ? modelsBody : next).ToArray();
            (controls.FirstOrDefault(x => AutomationProperties.GetName(x) == focused) ?? controls.FirstOrDefault())?.Focus(FocusState.Programmatic);
        });
    }
    /// <summary>The card changes as a whole, or not at all; the panels under it, the last child, move in place.</summary>
    static bool SettleCard(UIElement? old, UIElement next)
    {
        if (old is not StackPanel x || next is not StackPanel y || x.Children.Count != y.Children.Count) return false;
        var parts = y.Children.ToArray();
        for (int i = 0; i < parts.Length; i++)
            if (i == parts.Length - 1 ? !Settle(x.Children[i], parts[i]) : Seen(x.Children[i]) != Seen(parts[i])) { y.Children.Remove(parts[i]); x.Children[i] = parts[i]; }
        return true;
    }
    static bool Inside(DependencyObject element, DependencyObject parent)
    {
        for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at)) if (at == parent) return true;
        return false;
    }
    static IEnumerable<Control> Controls(DependencyObject under)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(under); i++)
        {
            var child = VisualTreeHelper.GetChild(under, i);
            if (child is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase { IsEnabled: true } or TextBox or ToggleSwitch) yield return (Control)child;
            else foreach (var deeper in Controls(child)) yield return deeper;
        }
    }

    // ---- the card ---------------------------------------------------------------------------------------------------

    /// <summary>The model on the card: the chosen one, the one in use, the one used last, or the best one to start with.</summary>
    LocalModel? CardModel()
    {
        var files = ListedFiles();
        if (HubCardModel(files) is { } listed) return listed;
        if (files.FirstOrDefault(m => m.Path.Equals(cardPath, StringComparison.OrdinalIgnoreCase)) is { } chosen) return chosen;
        if (modelServing.Starting is { } starting && ModelInUseNow() == null) return starting.Model;
        if (ModelInUseNow() is { } live) return live.Model;
        if (FileOf(CurrentModel()) is { } last) return last;
        return files.Where(m => CantRun(m) == null).OrderByDescending(m => ModelsCard.ForCode(m, Described(m)?.Merged, Described(m)?.Specialty)).ThenByDescending(RoomOf).ThenByDescending(m => m.Bytes).FirstOrDefault() ?? files.FirstOrDefault();
    }

    FrameworkElement CardPage()
    {
        var page = Down(14);
        var model = CardModel(); page.Children.Add(model != null ? Card(model) : NoModelCard());
        page.Children.Add(ModelPanelsRow(model));
        return page;
    }
    FrameworkElement NoModelCard()
    {
        bool looking = modelScan != null;
        var get = Act("Find a model", () => { }, true, 30); get.FontSize = 13; get.Click += (_, _) => OpenDiscover();
        var add = Act("Add folder", () => _ = AddModelFolder(), false, 30); add.FontSize = 13;
        var words = Down(6, Txt(looking ? "Looking for models" : "No models yet", 24, strong: true), Wrapped(looking ? "Mason is checking your folders." : "Get one from Hugging Face, or add the folder your models are in.", 13), Across(8, get, add));
        ((TextBlock)words.Children[0]).FontFamily = DisplayFont; words.Children[2].Visibility = looking ? Visibility.Collapsed : Visibility.Visible; ((FrameworkElement)words.Children[2]).Margin = new Thickness(0, 8, 0, 0);
        return Panel(Columns("* auto", 20, words, Pose(PoseChooseModel, 124, "choosing a model")), new Thickness(24, 20, 24, 20));
    }
    Image Pose(string pose, double width, string meaning)
    {
        if (!cardPoses.TryGetValue(pose, out var source)) cardPoses[pose] = source = PoseSource(pose, 160);
        var image = new Image { Source = source, Width = width, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
        Accessible(image, "Mason Agent: " + meaning); return image;
    }

    Border Card(LocalModel m)
    {
        var name = ModelsPage.Name(m);
        var live = LoadedModel(m); var now = ModelInUseNow(); var current = CurrentModel();
        // A connected server in use counts as "in use" in the words, but loading a model doesn't stop it.
        var others = now != null ? ModelsPage.Name(now.Model) : current is { ManagedCapability: null } ? NameOf(current) : "";
        bool loading = loadingModel != null && m.Path.Equals(loadingModel, StringComparison.OrdinalIgnoreCase);
        var setup = SetupFor(m); bool changed = live != null && !ModelsCard.Same(setup, SetupOf(live));
        var state = ModelsCard.State(loading, live != null, live != null && live.Id == now?.Id, now != null, changed);
        // Another build of this very model is in use: the two are told apart by the build, and one takes the other's place.
        bool same = now != null && now.Model.Path != m.Path && SameModel(now.Model, m, FamilyOf(m)); if (same) others = BuildNameOf(now!.Model); string sibling = same && !loading && live == null ? others : ""; cardDiffers = false;
        var reason = live == null && !loading ? CantRun(m) : null;

        var card = Down(20);
        var hub = HubOf(m);
        card.Children.Add(CardTop(m, name, state, others, reason, sibling));
        if (hub is { Profile: null } && reason == null) { card.Children.Add(HubWaiting(hub)); return Panel(card, new Thickness(24, 20, 24, 20)); }
        if (reason != null)
        {
            var actions = Across(8); actions.HorizontalAlignment = HorizontalAlignment.Right;
            if (hub != null) { var get = HubGet(hub, false); get.Width = 200; actions.Children.Add(get); }
            else if (m.Launchable && ModelPickState(m).Kind == ModelPickKind.NeedsRuntime) { var update = Act("Update llama.cpp and load", () => _ = LoadModel(m), true, 30); update.FontSize = 13; actions.Children.Add(update); }
            card.Children.Add(Columns("* auto", 16, Wrapped(reason, 13), actions));
            return Panel(card, new Thickness(24, 20, 24, 20));
        }

        var profile = ProfileOf(m); var record = RecordOf(m); bool gguf = m.Format == "GGUF";
        var tiles = Tiles(m, setup.Context); var sizes = ModelLadder.Steps(profile);
        int best = ModelsCard.Best(tiles.Where(t => sizes.Contains(t.Tokens)).ToArray(), record).Tokens;
        var chosen = tiles.First(t => t.Tokens == setup.Context);
        var room = RoomFor(m);
        // The same sizes with nothing else open, said only where they give another answer.
        var openTiles = OpenRoomFor(m) is { } openRoom ? TilesIn(m, openRoom, setup.Context) : []; string apps2 = openTiles.Length > 0 ? LeastUsed.AppsLine(room, OpenRoomFor(m)) : "";
        bool Freed(ContextTile t) => !t.Good && t.OverGiB is > 0 && openTiles.FirstOrDefault(o => o.Tokens == t.Tokens)?.Good == true;
        int openBest = openTiles.Length == 0 ? 0 : ModelsCard.Best(openTiles.Where(t => sizes.Contains(t.Tokens)).ToArray(), record).Tokens; bool differs = openTiles.FirstOrDefault(t => t.Tokens == openBest)?.Sits == true && (openBest != best || tiles.FirstOrDefault(t => t.Tokens == best)?.Sits == false); cardDiffers = differs || tiles.Any(Freed);
        (string Text, SizeTone Tone) LineOf(ContextTile t) => Freed(t) && t.Tokens != best ? (ModelsCard.FitsAlone, SizeTone.Plain) : ModelsCard.Line(t, best, sizes, record);
        var stays = Staying(m).Where(s => s.OnGpu == setup.Gpu || ModelsCard.Shared(room)).Select(s => (ModelsPage.Name(s.Model), HeldGiB(s))).Where(s => s.Item2 > 0).ToArray();
        // The memory it goes in: the graphics chip's, or the system's for a model on the processor.
        // The setup in view, as it sits with the memory there is now.
        var tuned = TunedProfile(m, setup, room); var view = ModelsCard.View(profile, room, setup, HistoryOf(m, setup, room));
        bool shared = setup.Gpu && ModelsCard.Shared(room); string chipName = ModelsCard.CardName(room);
        double total = setup.Gpu ? ModelsCard.TotalGiB(room) : room?.SystemTotalGiB ?? 0;
        double apps = setup.Gpu ? ModelsCard.AppsGiB(room) : Math.Max(0, ModelsCard.SystemUsedGiB(room) - stays.Sum(s => s.Item2));
        double? need = view.NeedGiB; double system = view.SystemGiB;
        var placed = setup.ByHand ? null : PlaceFor(m, setup.Context, AnswerFor(m, setup));

        // The size in view, with the buttons on the right
        bool tooBig = placed?.TooBig == true && (live == null || changed);
        var problem = gguf && live == null && setup is { ByHand: false } ? ModelsCard.Problem(gpuSample, profile, setup.Context) : null;
        if (problem != null) card.Children.Add(EngineProblem(problem));
        string called = tooBig ? ModelsCard.TooBigForComputer : setup.Context == best && !setup.ByHand && sibling.Length == 0 ? ModelsCard.LabelText(ModelsCard.LabelOf(tiles.First(t => t.Tokens == best))) : "Your choice";
        var label = Txt(differs ? ModelsCard.When(called, false) : called, 12, tooBig ? Ink.Bad : Ink.Accent, strong: true);
        var (headlineText, freeLine, riskLine) = ModelsCard.TooBigLines(view.WholeGiB ?? 0, ModelsCard.FreeForModel(room));
        var headline = Txt(tooBig ? headlineText : ModelLadder.Label(setup.Context) + " context", 36, strong: true); headline.FontFamily = DisplayFont; headline.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        AutomationProperties.SetHeadingLevel(headline, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        var lines = tooBig ? Down(6, SizeLine((freeLine, SizeTone.Warn)), SizeLine((riskLine, SizeTone.Warn)))
            : Down(6, SizeLine(ModelsCard.CodingLine(setup.Context, record, profile)), SizeLine(ModelsCard.PlacementLine(setup, chipName, system, profile?.Blocks ?? 0, view.Known, false, shared, placed?.PackOnly == true, ModelsCard.NoGraphics(room))),
                SizeLine(ModelsCard.MemoryLine(setup, need, total, view.FreeGiB, view.AtLeast, shared, ModelsCard.InAll(view))));
        lines.Margin = new Thickness(0, 4, 0, 0);
        var buttons = Down(8); buttons.Width = 200; buttons.VerticalAlignment = VerticalAlignment.Bottom;
        bool busy = modelLoad != null || live != null && unloading.Contains(live.Id);
        if (loading) { var wait = Act("Loading…", () => { }, true, 34); wait.IsEnabled = false; buttons.Children.Add(Wide(wait)); }
        if (hub != null) buttons.Children.Add(HubGet(hub, !tooBig));
        foreach (var (text, main) in hub != null ? sibling.Length > 0 ? ModelsCard.SwitchButtons(sibling, BuildNameOf(m)).Where(b => !b.Main) : [] : sibling.Length > 0 ? ModelsCard.SwitchButtons(sibling, BuildNameOf(m)) : ModelsCard.Buttons(state, setup.Context, changed).OrderByDescending(b => b.Main))
        {
            // A size that is likely to fail, or a problem to solve first, doesn't get the accent.
            var button = Wide(Act(tooBig && text == "Load model" ? "Load anyway" : text, () => Press(m, live, setup, text), main && !tooBig && problem == null, 34));
            button.IsEnabled = text == "Cancel" || text.StartsWith("Keep ", StringComparison.Ordinal) || !busy && !(text == "Test speed" && testingSpeed != null);
            buttons.Children.Add(button);
        }
        var inView = Columns("* auto", 28, Down(10, label, headline, lines), buttons);
        ((FrameworkElement)inView.Children[0]).VerticalAlignment = VerticalAlignment.Top;
        card.Children.Add(inView);

        // One memory bar, and a sentence only when there is something to say
        if (total <= 0) card.Children.Add(Plain(setup.Gpu ? "Mason can’t read this PC’s graphics memory. It checks when the model loads." : "Mason checks this PC’s memory when the model loads."));
        else if (need is not { } needs) card.Children.Add(Plain("The file doesn’t say what it needs. Mason checks when it loads."));
        else
        {
            // One memory takes all of it when the chip shares the computer's, and nothing takes a size that is too big.
            if ((tooBig || shared && ModelsCard.Shown(system)) && view.WholeGiB is { } whole) needs = whole;
            var (weights, context) = ModelsCard.Shares(tooBig || shared ? profile : tuned, needs, setup.Context, shared);
            var use = (setup.Gpu ? new MemoryUse(total, apps, weights, context, stays) : new MemoryUse(total, apps, weights, context, stays, needs)) with { AtLeast = view.AtLeast };
            var bar = Down(8, MemoryBar(use, name, chosen.Label));
            (string, double)? beside = state == ModelCardState.OtherInUse && setup.Gpu && now is { OnGpu: true } ? (others, HeldGiB(now)) : null;
            if (sibling.Length == 0 && !differs && ModelsCard.Sentence(use, beside, tooBig ? 0 : system, shared ? chipName : "") is { Length: > 0 } says) bar.Children.Add(Plain(says));
            if (differs) bar.Children.Add(OpenLines(apps2, ModelLadder.Label(openBest) + " context"));
            if (sibling.Length > 0) bar.Children.Add(Plain(ModelsCard.KeepsRunning(sibling, BuildNameOf(m), hub == null)));
            card.Children.Add(bar);
        }

        // The context sizes
        var row = new Grid { ColumnSpacing = 10 };
        foreach (int size in ContextSizes.Chips(sizes, best, setup.Context))
        {
            var tile = tiles.First(t => t.Tokens == size);
            var chip = Chip(tile, LineOf(tile), size == setup.Context, loading, () => Resize(m, size));
            Grid.SetColumn(chip, row.ColumnDefinitions.Count); row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); row.Children.Add(chip);
        }
        var other = Down(8, Columns("* auto", 12, Heading2("Context size"), Txt(ModelsCard.FloorLine(), 12, Ink.Muted)), row);
        if (sizes.Length > row.Children.Count)
        {
            var all = StrongLink("All " + sizes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + " context sizes", () => { });
            all.Click += (_, _) => OpenAllSizes(all, m, Tiles(m), LineOf, setup.Context); all.IsEnabled = !loading;
            var custom = StrongLink("Custom size", () => { });
            custom.Click += (_, _) => OpenCustomSize(custom, m, name); custom.IsEnabled = !loading;
            var links = Across(20, all, custom); links.Margin = new Thickness(0, 2, 0, 0); other.Children.Add(links);
        }
        card.Children.Add(other);
        if (hub == null) MeasureNeeds(m, ContextSizes.Chips(sizes, best, setup.Context), sizes, setup.Context);

        // How should it fit? Only when the size in view is too big for graphics memory.
        if (placed is { Asks: true })
        {
            var ask = Down(8, Heading2(ModelsCard.FitQuestion(setup.Context, placed.MoveGiB, shared ? chipName : "")));
            foreach (var (choice, title, hint) in ModelsCard.FitChoices(placed, profile, room, gguf))
                ask.Children.Add(FitOption(title, hint, choice == placed.Choice, loading, () => { fitAnswers[m.Path] = choice; Draft(m, PlaceFor(m, setup.Context, choice).Setup); }));
            card.Children.Add(ask);
        }

        card.Children.Add(Txt(hub != null ? ModelsCard.NotDownloaded : ModelsCard.Remembers(name), 12, Ink.Muted));
        if (modelNote is { } note && note.Path.Equals(m.Path, StringComparison.OrdinalIgnoreCase)) { var said = Wrapped(note.Text, 12, Ink.Warn); said.IsTextSelectionEnabled = true; card.Children.Add(said); }
        if (live?.ReaderNote is { } off) card.Children.Add(ReaderLine(off));
        return Panel(card, new Thickness(24, 20, 24, 20));
    }
    /// <summary>"Images are off: …", with the newer engine that may read them when there is one.</summary>
    Border ReaderLine(string note)
    {
        var newer = llamaNotice; bool own = !LlamaRuntime.IsManaged(librarySettings.LlamaServer);
        var words = Wrapped(note + (newer != null ? $" llama.cpp b{newer.New} is out." : ""), 13, Ink.Text);
        var button = newer != null ? Act("Update llama.cpp", () => _ = InstallLatestLlama(true), height: 30)
            : own ? Act("Release page", () => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("https://github.com/ggml-org/llama.cpp/releases")), height: 30) : null;
        if (button != null) button.IsEnabled = engineWork == null && modelLoad == null;
        return TintBox(button == null ? words : Columns("* auto", 16, words, button), Ink.Warn, new Thickness(16, 10, 16, 10), 10, note);
    }
    /// <summary>The engine can't use the graphics chip that is there: what is wrong, and the button that fixes it.</summary>
    Border EngineProblem(EngineNotice notice)
    {
        var words = Down(2, Txt(notice.Title, 13, strong: true), Wrapped(notice.Text, 12));
        var fix = Act(notice.Button, () => FixEngine(notice), true, 32);
        fix.IsEnabled = engineWork == null; fix.VerticalAlignment = VerticalAlignment.Center;
        var mark = Sign("\uE7BA", 14, Ink.Warn); mark.VerticalAlignment = VerticalAlignment.Center;
        var panel = new Border { Child = Columns("auto * auto", 12, mark, words, fix), Padding = new Thickness(14, 12, 14, 12), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
        AutomationProperties.SetLiveSetting(words.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        return Painted(panel, (b, dark) => { b.BorderBrush = Faded(.45); b.Background = Faded(.09); Brush Faded(double by) => new SolidColorBrush(((SolidColorBrush)InkBrush(Ink.Warn, dark)).Color) { Opacity = by }; });
    }
    TextBlock Heading2(string text) => Txt(text, 13, strong: true);
    TextBlock Plain(string text) { var line = Txt(text, 12, Ink.Muted); line.TextWrapping = TextWrapping.WrapWholeWords; line.TextTrimming = TextTrimming.None; return line; }
    static Button Wide(Button button) { button.HorizontalAlignment = HorizontalAlignment.Stretch; button.FontSize = 13; return button; }
    /// <summary>One of the three lines under the size: a green tick, an amber mark or a plain dot, then the words.</summary>
    StackPanel SizeLine((string Text, SizeTone Tone) line)
    {
        FrameworkElement mark = line.Tone switch { SizeTone.Good => Sign("", 12, Ink.Good), SizeTone.Warn => Sign("", 12, Ink.Warn), SizeTone.Bad => Sign("", 12, Ink.Bad), _ => Spot(Ink.Bar, 6) };
        mark.Width = 14;
        return Across(10, mark, Txt(line.Text, 13));
    }
    /// <summary>Puts another size in view, placed by Mason with the answer already given for this file.</summary>
    void Resize(LocalModel m, int tokens) => Draft(m, PlaceFor(m, tokens, AnswerFor(m, SetupFor(m))).Setup);

    /// <summary>Keeps a change made on the card until it is loaded.</summary>
    void Draft(LocalModel m, LaunchPreset setup)
    {
        if (LoadedModel(m) is { } live && ModelsCard.Same(setup, SetupOf(live))) setupDrafts.Remove(m.Path); else setupDrafts[m.Path] = setup;
        cardPath = m.Path; ModelsChanged?.Invoke();
    }
    async void Press(LocalModel m, ServedModel? live, LaunchPreset setup, string label)
    {
        cardPath = m.Path;
        if (label == "Cancel") CancelModelLoad();
        // Back to the build in use: the card follows it again.
        else if (label.StartsWith("Keep ", StringComparison.Ordinal)) { cardPath = null; hubCard = null; ModelsChanged?.Invoke(); }
        else if (label == "Unload" && live != null) await UnloadModel(live);
        else if (label == "Use this model" && live != null) UseModel(live.Profile.Id);
        else if (label == "Test speed" && live != null) await TestSpeed(live);
        else await LoadModel(m, setup, alongside: label == "Load alongside" || live != null && live.Id != ModelInUseNow()?.Id);
    }

    // ---- the builds of the model on the card (docs/design/model-pages.md §1) ------------------------------------------

    /// <summary>The model a file or repository belongs to, with that repository's builds, once they were read. Every page has the same one.</summary>
    DiscoverModel? FamilyOf(string repository) => discoverOpened.Values.Concat(KnownDay()?.Models ?? []).Concat(discoverFound ?? []).FirstOrDefault(m => !m.Unread && m.Build is { } build && build.Id.Equals(repository, StringComparison.OrdinalIgnoreCase));
    DiscoverModel? FamilyOf(LocalModel m)
    {
        if (HubOf(m) is { } hub) return FamilyOf(hub.Repository.Id) ?? new DiscoverModel { Id = hub.Listed.Id, Architecture = hub.Listed.Architecture, Parameters = hub.Listed.Parameters, Build = hub.Repository };
        if (RepositoryOf(m) is { } repository) return FamilyOf(repository);
        return discoverOpened.Values.Concat(KnownDay()?.Models ?? []).Concat(discoverFound ?? []).FirstOrDefault(x => !x.Unread && Discover.IsFile(x, m));
    }
    static string? RepositoryOf(LocalModel m) => ModelLadder.Repository(m);
    /// <summary>The files here that are the same model: by name, or as a build of its repository.</summary>
    LocalModel[] SiblingsOf(LocalModel m, DiscoverModel? family) => ListedFiles().Where(f => f.Format == "GGUF" && f.Launchable && (f.Path == m.Path || SameModel(f, m, family))).ToArray();
    static bool SameModel(LocalModel a, LocalModel b, DiscoverModel? family) => a.Format == "GGUF" && b.Format == "GGUF" && (ModelsPage.Name(a).Equals(ModelsPage.Name(b), StringComparison.OrdinalIgnoreCase) || family != null && Discover.IsFile(family, a) && Discover.IsFile(family, b));
    string BuildNameOf(LocalModel m) => HubOf(m) is { } hub ? Discover.BuildName(hub.Variant) : Discover.BuildName(new HubVariant(Path.GetFileName(m.Path), "GGUF", [new(Path.GetFileName(m.Path), m.Bytes, "", true)], ""));
    /// <summary>The model of the list: its repository's builds and what is here, or only what is here.</summary>
    DiscoverModel BuildsOf(LocalModel m, out bool whole)
    {
        var family = FamilyOf(m); whole = family != null; var files = SiblingsOf(m, family);
        return Discover.WithFiles(family ?? new DiscoverModel { Id = ModelsPage.Name(m), Architecture = m.Architecture, Parameters = m.Parameters ?? 0 }, files);
    }
    /// <summary>"Build  Q4_K_M  17.2 GB ⌄" and how many of its builds are here.</summary>
    StackPanel BuildButton(LocalModel m)
    {
        string name = BuildNameOf(m), size = ModelsPage.Size(m.OnDisk); var model = BuildsOf(m, out bool whole); var files = ListedFiles();
        var button = new Button { Content = Across(10, Txt("Build", 13, Ink.Muted), Txt(name, 13, strong: true, mono: true), Txt(size, 13), Sign("\uE70D", 10, Ink.Muted)), Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(-10, 0, 0, 0), CornerRadius = new CornerRadius(8) };
        button.Click += (_, _) => OpenBuilds(button, m); Accessible(button, $"Choose a build. {name}, {size}");
        var builds = Discover.Runnable(model.Build); var here = Txt(ModelsCard.BuildsHere(builds.Count(v => OnThisPc(v, files) != null), whole ? builds.Length : null), 13, Ink.Muted);
        return Across(14, button, here);
    }
    void OpenBuilds(Button anchor, LocalModel m)
    {
        var repository = HubOf(m)?.Repository.Id ?? RepositoryOf(m); if (repository != null && FamilyOf(m) == null) ReadModel(repository); else if (FamilyOf(m) is { } known) _ = LearnShapes([known], 1, discoverClosing.Token, true);
        var list = Down(8); var scroll = new ScrollViewer { Content = list, MaxHeight = Math.Clamp(root.ActualHeight - 330, 240, 620), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var hint = Txt("Bigger files give sharper answers", 13, Ink.Muted); var head = Columns("* auto", 12, Section("Choose a build"), hint); head.Margin = new Thickness(12, 0, 12, 0); var foot = new ContentControl { IsTabStop = false, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(12, 0, 12, 0) };
        var body = Down(10, head, scroll, Painted(new Border { Height = 1 }, (b, dark) => b.Background = InkBrush(Ink.Line, dark)), foot); body.Width = 588; var menu = Menu(body, new Thickness(10, 16, 10, 14), 12); string seen = ""; var chosen = BuildNameOf(m);
        void Rows()
        {
            var model = BuildsOf(m, out bool whole); var files = ListedFiles(); var hub = HubOf(m); var next = Down(8);
            var now = Discover.Runnable(model.Build).FirstOrDefault(v => hub != null ? v.Name == hub.Variant.Name : OnThisPc(v, [m]) != null);
            next.Children.Add(BuildList(model, now, true, 36, v => { menu.Hide(); PickOnCard(m, model, v); }, BuildsIn.Card));
            if (!whole && repository != null) next.Children.Add(ReadingModel(repository) ? BuildsReading(repository, 34) : discoverMissing.Contains(repository) ? Padded(Txt(repository + " isn’t on Hugging Face any more.", 13, Ink.Muted), 13, 4) : discoverFailed.Contains(repository) ? BuildsUnread(repository, false) : new Grid());
            var see = Link(whole ? "See it in Discover" : "Find it in Discover", () => { menu.Hide(); SeeInDiscover(m, model, whole); }, 13); see.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var last = Columns("* auto", 12, Txt(ModelInUseNow() != null ? "Picking one doesn’t stop the model that is running." : "Picking one doesn’t load it yet.", 13, Ink.Muted), see);
            var shown = Seen(next) + Seen(last); if (shown == seen) return; seen = shown; list.Children.Clear(); foreach (var part in next.Children.ToArray()) { next.Children.Remove(part); list.Children.Add(part); }
            foot.Content = last;
        }
        menu.Opened += (_, _) => { refreshPicker = Rows; Painted(anchor, (b, dark) => b.BorderBrush = InkBrush(Ink.Accent, dark)); Controls(list).FirstOrDefault(c => AutomationProperties.GetItemStatus(c) == "Selected")?.Focus(FocusState.Programmatic); };
        menu.Closed += (_, _) => { refreshPicker = null; modelsSeen = ""; ModelsChanged?.Invoke(); };
        Rows(); menu.ShowAt(anchor);
    }
    /// <summary>Puts a build on the card: its file, or what Hugging Face has of it. Nothing that runs is stopped.</summary>
    void PickOnCard(LocalModel m, DiscoverModel model, HubVariant v)
    {
        if (OnThisPc(v, ListedFiles()) is { } here) { cardPath = here.Path; hubCard = null; ModelsChanged?.Invoke(); return; }
        if (model.Build is not { Id.Length: > 0 } repo) return;
        OpenHub(HubOf(m) is { } hub && hub.Repository.Id == repo.Id ? hub.Listed : new HubModel(repo.Id, repo.PipelineTag, repo.Tags, model.Downloads, "") { Architecture = model.Architecture, Parameters = model.Parameters }, repo, v);
    }
    void SeeInDiscover(LocalModel m, DiscoverModel model, bool whole)
    {
        if (!whole) { OpenDiscover(ModelsPage.Name(m).Replace('-', ' ')); return; }
        // The page has the builds that were in the list here.
        if (FamilyOf(m) is { } family && ModelOf(model.Id)?.Build?.Id != family.Build?.Id) { discoverOpened[model.Id] = family; discoverFits.Clear(); }
        discoverPicked[model.Id] = Discover.Runnable(model.Build).FirstOrDefault(v => HubOf(m) is { } hub ? v.Name == hub.Variant.Name : OnThisPc(v, [m]) != null)?.Name ?? ""; OpenDiscover(at: new(DiscoverStep.Model, model.Id));
    }

    Grid CardTop(LocalModel m, string name, ModelCardState state, string others, string? reason, string sibling)
    {
        var mark = state switch { ModelCardState.Loading => Ink.Accent, ModelCardState.InUse or ModelCardState.Changed => Ink.Good, _ => Ink.Faint };
        if (sibling.Length > 0) mark = Ink.Good;
        string line = sibling.Length > 0 ? ModelsCard.BuildInUse(sibling) : HubOf(m) is { } hub ? "On Hugging Face · " + hub.Listed.Publisher : reason != null ? "Can’t run here" : ModelsCard.StateLine(state, others);
        if (state == ModelCardState.Loading && modelServing.Starting?.Percent is { } percent) line += $" · {percent}%";
        if (state is ModelCardState.InUse or ModelCardState.Changed) line += ModelRecords.SpeedMark(testingSpeed == m.Path, RecordOf(m));
        var told = Txt(line, 12, mark, strong: true); AutomationProperties.SetLiveSetting(told, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);

        var title = Txt(name, 24, strong: true); title.FontFamily = DisplayFont; title.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        var pick = new Button { Content = Columns("auto auto", 10, title, Sign("", 12, Ink.Muted)), Padding = new Thickness(10, 1, 12, 3), Margin = new Thickness(-10, 0, 0, 0), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Left };
        pick.Click += (_, _) => OpenPicker(pick); Accessible(pick, "Choose a model. " + name);

        var left = Down(6, told, pick, m.Format == "GGUF" ? BuildButton(m) : Txt(m.Format + " · " + ModelsPage.Size(m.OnDisk), 12, Ink.Muted, mono: true));
        if (NewerLine(m) is { } newer) { newer.Margin = new Thickness(0, 3, 0, 0); left.Children.Add(newer); }
        var can = Across(16); can.Margin = new Thickness(0, 5, 0, 0);
        if (m.Launchable && Described(m) is { } about)
        {
            foreach (var (yes, text) in ModelsCard.Abilities(ReaderOff(m) ? ModelsCard.WithoutReader(about.Merged) : about.Merged, about.Specialty, ProfileOf(m)?.ReaderSees == true && !ReaderOff(m)))
                can.Children.Add(Across(6, Sign(yes ? "" : "", yes ? 12 : 10, yes ? Ink.Good : Ink.Warn), Txt(text, 13, Ink.Muted)));
            if (ReadsImages(m) == false && ListedFiles().Any(x => ReadsImages(x) == true)) { var link = Link("Show ones that can", () => { }, 13); link.Click += (_, _) => OpenPicker(pick, imagesOnly: true); can.Children.Add(link); }
        }
        else if (m.Launchable && HubOf(m) == null) can.Children.Add(Txt("Reading the file…", 13, Ink.Faint));
        if (can.Children.Count > 0) left.Children.Add(can);
        left.VerticalAlignment = VerticalAlignment.Center;
        var bear = state switch
        {
            ModelCardState.Loading => Pose(PoseLoadingModel, 124, "loading the model"),
            ModelCardState.InUse or ModelCardState.Changed => Pose("running", 132, "running a model"),
            _ => Pose(PoseChooseModel, 124, "choosing a model")
        };
        return Columns("* auto", 20, left, bear);
    }

    /// <summary>One of the other sizes: the size and one line.</summary>
    Button Chip(ContextTile tile, (string Text, SizeTone Tone) line, bool chosen, bool loading, Action pick)
    {
        // The second line wraps when it has to: no chip line is cut off.
        var second = Txt(line.Text, 12, ToneInk(line.Tone)); second.TextWrapping = TextWrapping.WrapWholeWords; second.TextTrimming = TextTrimming.None;
        var content = Down(1, Txt(tile.Label, 14, strong: true), second);
        var button = new Button { Content = content, Padding = new Thickness(12, 9, 12, 9), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = !loading };
        button.VerticalAlignment = VerticalAlignment.Stretch; button.VerticalContentAlignment = VerticalAlignment.Top;
        button.Click += (_, _) => pick();
        Accessible(button, $"{tile.Label} context. {line.Text}{(tile.Need.Length > 0 ? ". Needs " + tile.Need : "")}");
        AutomationProperties.SetItemStatus(button, chosen ? "Selected" : "");
        return Painted(button, (b, dark) => { b.Background = chosen ? InkBrush(Ink.Tint, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderBrush = InkBrush(chosen ? Ink.Accent : Ink.Line, dark); });
    }
    static T Right<T>(T element) where T : FrameworkElement { element.HorizontalAlignment = HorizontalAlignment.Right; return element; }

    /// <summary>All N sizes: every size the model offers with its memory and the same line as a chip.</summary>
    void OpenAllSizes(FrameworkElement anchor, LocalModel m, ContextTile[] tiles, Func<ContextTile, (string Text, SizeTone Tone)> line, int chosen)
    {
        var list = Down(2); list.Width = 400;
        var scroll = new ScrollViewer { Content = list, MaxHeight = Math.Clamp(root.ActualHeight - 260, 200, 560), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var menu = Menu(scroll, new Thickness(6), 10);
        foreach (var tile in tiles)
        {
            var (text, tone) = line(tile);
            var cells = Columns("64 78 *", 10, Txt(tile.Label, 13, strong: true), Txt(tile.Need, 12, Ink.Muted), Txt(text, 12, ToneInk(tone)));
            list.Children.Add(RowButton(cells, $"{tile.Label} context. {(tile.Need.Length > 0 ? "Needs " + tile.Need + ". " : "")}{text}", () => { menu.Hide(); Resize(m, tile.Tokens); }, tile.Tokens == chosen, 36, 7, 10));
        }
        menu.ShowAt(anchor);
    }

    /// <summary>Custom size: a box that takes 48k, 200000 or 1m. A size above what the model declares is refused.</summary>
    void OpenCustomSize(FrameworkElement anchor, LocalModel m, string name)
    {
        var box = new TextBox { PlaceholderText = "48k, 200000 or 1m", Height = 32, MinHeight = 32, FontSize = 13, CornerRadius = new CornerRadius(6), Width = 190 };
        Painted(box, (b, dark) => b.BorderBrush = InkBrush(Ink.Line, dark)); Accessible(box, "Custom size");
        var said = Wrapped("", 12, Ink.Warn); said.Visibility = Visibility.Collapsed; said.MaxWidth = 270;
        AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Flyout? menu = null;
        void Use()
        {
            var (tokens, refusal) = ContextSizes.Custom(box.Text, ModelLadder.Declared(ProfileOf(m)), name);
            if (tokens is not { } size) { said.Text = refusal ?? ""; said.Visibility = Visibility.Visible; return; }
            menu?.Hide(); Resize(m, size);
        }
        var use = Act("Use this size", Use, true, 32);
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Use(); e.Handled = true; } };
        var body = Down(8, Txt("Custom size", 13, strong: true), Across(8, box, use), said);
        menu = Menu(body, new Thickness(14, 12, 14, 12), 10);
        menu.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        menu.ShowAt(anchor);
    }

    /// <summary>One answer to "How should it fit?": a round mark, the answer and what it means.</summary>
    Button FitOption(string title, string hint, bool chosen, bool loading, Action pick)
    {
        var mark = Painted(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 14, Height = 14, Margin = new Thickness(0, 3, 0, 0), VerticalAlignment = VerticalAlignment.Top },
            (e, dark) => { e.StrokeThickness = chosen ? 4 : 2; e.Stroke = InkBrush(chosen ? Ink.Accent : Ink.Muted, dark); });
        var content = Top(Columns("auto *", 12, mark, Down(1, Txt(title, 13, strong: true), Wrapped(hint, 12))));
        var button = new Button { Content = content, Padding = new Thickness(14, 11, 14, 11), CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = !loading };
        button.Click += (_, _) => { if (!chosen) pick(); };
        Accessible(button, title + ". " + hint);
        AutomationProperties.SetItemStatus(button, chosen ? "Selected" : "");
        return Painted(button, (b, dark) => { b.Background = chosen ? InkBrush(Ink.Tint, dark) : new SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderBrush = InkBrush(chosen ? Ink.Accent : Ink.Line, dark); });
    }

    /// <summary>One slim bar: other apps, the model, its context, then other loaded models, on the whole graphics card (or
    /// on all that is needed, when it is too big).</summary>
    Grid MemoryBar(MemoryUse use, string name, string context)
    {
        double capacity = Math.Max(use.Total, use.Total - use.Free);
        var bar = new Grid { Height = 10, CornerRadius = new CornerRadius(5) };
        void Part(double gib, string label, Ink fill)
        {
            if (!ModelsCard.Shown(gib)) return;
            var piece = Painted(new Border(), (b, dark) => b.Background = InkBrush(fill, dark)); ToolTipService.SetToolTip(piece, label + " · " + ModelsPage.Gb(gib));
            Grid.SetColumn(piece, bar.ColumnDefinitions.Count); bar.ColumnDefinitions.Add(new() { Width = new GridLength(gib / capacity, GridUnitType.Star) }); bar.Children.Add(piece);
        }
        Part(use.Apps, "Other apps", Ink.Apps);
        // The model in the accent colour and its context in a dimmer one, loaded or not: both stand clear of the track.
        Part(use.Model, name, Ink.Accent);
        Part(use.Context, context + " context", Ink.ContextInUse);
        foreach (var (other, gib) in use.Others) Part(gib, other, Ink.Other);
        if (use.Free > 0) bar.ColumnDefinitions.Add(new() { Width = new GridLength(use.Free / capacity, GridUnitType.Star) });
        Painted(bar, (b, dark) => b.Background = InkBrush(Ink.Track, dark));
        Accessible(bar, use.SystemGiB != null ? "How the system memory is used" : "How the graphics memory is used");
        return bar;
    }

    async Task TestSpeed(ServedModel live)
    {
        testingSpeed = live.Model.Path; modelNote = null; ModelsChanged?.Invoke();
        try
        {
            using var request = modelServing.Hold(live.Profile.Id);
            using var client = new LocalAiClient(); using var ct = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await client.StreamChat(live.Profile, aiSessionKeys.GetValueOrDefault(live.Profile.Id, ""), [new AiMessage("user", ModelRecords.SpeedPrompt)], ModelRecords.SpeedTokens, _ => { }, ct.Token);
            if (result.GenerationTokensPerSecond is not > 0) modelNote = (live.Model.Path, ModelRecords.SpeedUnsaid);
            else
            {
                // Kept with the model's record, so the card, Files and the terminal all show the same number.
                string root = Store.Root, key = ModelAbilities.KeyFor(live.Model), name = ModelsPage.Name(live.Model); double speed = result.GenerationTokensPerSecond.Value;
                var records = await Task.Run(() => { ModelRecords.RecordSpeed(root, key, name, speed); return ModelRecords.Load(root).Models; });
                if (loadedPreview == null) modelRecords = new(records, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException or IOException) { modelNote = (live.Model.Path, ModelRecords.SpeedFailed); }
        finally { testingSpeed = null; ModelsChanged?.Invoke(); }
    }

    // ---- model rows, shared by the card's list and the title bar's ---------------------------------------------------

    /// <summary>Name, quant, "In use" or "Loaded", and the context that fits (or why the file can't run).</summary>
    Button ModelRow(LocalModel m, double height, double radius, bool size, bool selected, Action pick)
    {
        var name = ModelsPage.Name(m); var live = LoadedModel(m); bool used = live != null && live.Id == ModelInUseNow()?.Id; var cant = live == null ? CantRun(m) : null;
        var words = Across(8, Txt(name, 13, strong: true), Txt(ModelLadder.QuantLabel(m) ?? m.Format, 12, Ink.Muted, mono: true));
        if (live != null) words.Children.Add(Txt(used ? "In use" : "Loaded", 12, used ? Ink.Good : Ink.Muted));
        UIElement fit; string says;
        if (cant != null) { says = cant; var why = Txt(cant, 12, Ink.Warn); why.MaxWidth = 250; ToolTipService.SetToolTip(why, cant); fit = why; }
        else
        {
            var (text, good) = FitOf(m); says = text;
            var dot = Across(8, Spot(good ? Ink.Good : text.StartsWith("Checked", StringComparison.Ordinal) ? Ink.Bar : Ink.Warn, 7), Txt(text, 13, Ink.Muted)); dot.Width = size ? 122 : 106; fit = dot;
        }
        var content = size ? Columns("* auto 62", 8, words, fit, Right(Txt(ModelsPage.Size(m.OnDisk), 13, Ink.Muted))) : Columns("* auto", 8, words, fit);
        return RowButton(content, $"{name} {ModelLadder.QuantLabel(m)}. {(used ? "In use. " : live != null ? "Loaded. " : "")}{says}", pick, selected, height, radius);
    }

    // ---- the card's model list ---------------------------------------------------------------------------------------

    Action? refreshPicker;
    void OpenPicker(FrameworkElement anchor, bool imagesOnly = false) => OpenPicker(anchor, imagesOnly, "");
    void OpenPicker(FrameworkElement anchor, bool imagesOnly, string typed)
    {
        var box = new TextBox { PlaceholderText = "Filter, or search Hugging Face", Height = 32, MinHeight = 32, FontSize = 13, CornerRadius = new CornerRadius(6), Padding = new Thickness(35, 5, 8, 0), Margin = new Thickness(6, 0, 6, 0), Text = typed };
        Painted(box, (b, dark) => b.BorderBrush = InkBrush(Ink.Line, dark)); Accessible(box, "Filter, or search Hugging Face");
        var glass = Sign("", 12, Ink.Muted); glass.HorizontalAlignment = HorizontalAlignment.Left; glass.Margin = new Thickness(19, 0, 0, 0); glass.IsHitTestVisible = false;
        var search = new Grid(); search.Children.Add(box); search.Children.Add(glass);
        var list = Down(2);
        var scroll = new ScrollViewer { Content = list, MaxHeight = Math.Clamp(root.ActualHeight - 330, 240, 560), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var foot = Txt("One model runs at a time. Picking one doesn’t load it yet.", 12, Ink.Faint); foot.Margin = new Thickness(12, 4, 12, 4);
        var body = Down(8, search, scroll, foot); body.Width = 582;
        var menu = Menu(body, new Thickness(8, 12, 8, 12), 12);
        var chosen = CardModel()?.Path; string seen = "";
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        void Rows()
        {
            var next = Down(2); string query = box.Text.Trim();
            if (imagesOnly) next.Children.Add(Padded(Columns("* auto", 8, Txt("Showing models that read images", 12, Ink.Muted), Link("Show all", () => { imagesOnly = false; seen = ""; Rows(); })), 12, 4));
            var all = ListedFiles().Where(m => !imagesOnly || ReadsImages(m) == true).ToArray();
            var rows = all.Where(m => Matches(m, query)).ToArray();
            foreach (var m in rows)
                next.Children.Add(ModelRow(m, 46, 8, true, m.Path == chosen, () => { cardPath = m.Path; menu.Hide(); OpenModels(ModelsView.Card); }));
            if (rows.Length == 0) next.Children.Add(Padded(Txt(all.Length == 0 && query.Length == 0 ? "No models on this PC yet. Type a name to search Hugging Face." : "Nothing on this PC matches that.", 13, Ink.Muted), 12, 10));
            if (query.Length > 0) { AddHubRows(next, menu); next.Children.Add(Padded(Link("See all in Discover", () => { menu.Hide(); OpenDiscover(query); }, 13), 12, 8)); }
            var now = Seen(next); if (now == seen) return;
            seen = now; list.Children.Clear();
            foreach (var row in next.Children.ToArray()) { next.Children.Remove(row); list.Children.Add(row); }
        }
        box.TextChanged += (_, _) => { wait.Stop(); if (box.Text.Trim().Length > 1) wait.Start(); else ClearHubSearch(); Rows(); };
        wait.Tick += (_, _) => WindowWork.Run(() => { wait.Stop(); _ = SearchHub(box.Text.Trim()); });
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { wait.Stop(); _ = SearchHub(box.Text.Trim()); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Down) { Controls(list).FirstOrDefault()?.Focus(FocusState.Keyboard); e.Handled = true; }
        };
        menu.Opened += (_, _) => { refreshPicker = Rows; box.Focus(FocusState.Programmatic); };
        menu.Closed += (_, _) => { refreshPicker = null; wait.Stop(); ClearHubSearch(); };
        if (hubPreview == null) ClearHubSearch();
        Rows(); menu.ShowAt(anchor);
    }
    static bool Matches(LocalModel m, string query) => query.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word => (ModelsPage.Name(m) + " " + ModelLadder.QuantLabel(m) + " " + m.Path).Contains(word, StringComparison.OrdinalIgnoreCase));
    static Border Padded(UIElement child, double side, double top) => new() { Child = child, Padding = new Thickness(side, top, side, top) };

    // ---- Hugging Face, in the same list ------------------------------------------------------------------------------

    sealed record HubRow(HubModel Model, HubRepository? Repository, HubVariant? Variant, string Fit, string Why, bool Good);
    HubRow[]? hubRows; string hubQuery = "", hubProblem = ""; CancellationTokenSource? hubSearch;
    /// <summary>Design review only: stand-in Hugging Face results.</summary>
    HubRow[]? hubPreview;
    void ClearHubSearch() { hubSearch?.Cancel(); hubSearch = null; hubRows = null; hubQuery = hubProblem = ""; }

    void AddHubRows(StackPanel list, Flyout menu)
    {
        list.Children.Add(Padded(Txt("On Hugging Face", 12, Ink.Muted, strong: true), 12, 8));
        var rows = hubPreview ?? hubRows;
        if (downloadsProblem != null) { list.Children.Add(Padded(Wrapped(downloadsProblem, 12), 12, 4)); return; }
        if (hubProblem.Length > 0) { list.Children.Add(Padded(Wrapped(hubProblem, 12), 12, 4)); return; }
        if (rows == null) { list.Children.Add(Padded(Txt("Searching…", 13, Ink.Muted), 12, 6)); return; }
        if (rows.Length == 0) { list.Children.Add(Padded(Txt("Nothing there matches that.", 13, Ink.Muted), 12, 6)); return; }
        foreach (var r in rows)
        {
            var name = System.Text.RegularExpressions.Regex.Replace(r.Model.Name, "(?i)-GGUF$", "");
            var words = Down(1, Across(8, Txt(name, 13, strong: true), Txt(r.Variant == null ? "" : QuickSetup.Quant(r.Variant.Name) is { Length: > 0 } q ? q : r.Variant.Name, 12, Ink.Muted, mono: true), Txt(r.Model.Publisher, 12, Ink.Faint)),
                Across(6, Txt(r.Fit, 12, r.Good ? Ink.Good : Ink.Warn), Txt(r.Why.Length > 0 ? "· " + r.Why : "", 12, Ink.Muted)));
            var job = r.Variant == null ? null : JobFor(r.Model.Id, r.Variant);
            string label = r.Variant == null ? r.Repository?.Gated == true || r.Model.Gated ? "Needs access" : "" : GetLabel(r.Variant, job);
            var get = Act(label, () => { if (label == "Needs access") { menu.Hide(); _ = HubCredentials(); } else if (r.Repository != null && r.Variant != null) GetModel(r.Repository, r.Variant); });
            get.IsEnabled = label == "Needs access" || job == null && r.Variant != null; get.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed; Accessible(get, label + ". " + name);
            // The row opens the model on the card; Get downloads it straight away.
            UIElement about = r is { Repository: { } repository, Variant: { } variant } ? RowButton(words, "See " + name + ". " + r.Fit, () => { menu.Hide(); OpenHub(r.Model, repository, variant); }, false, 46, 8, 12) : Padded(words, 12, 0);
            list.Children.Add(new Border { Child = Columns("* auto", 10, about, get), Padding = new Thickness(0, 0, 12, 0), Height = 50 });
        }
    }
    /// <summary>Searches Hugging Face and picks, for each result, the file that fits this PC best. A quant in the text ("q5_k_m") asks for that file.</summary>
    async Task SearchHub(string query)
    {
        if (!DownloadsReady() || modelHub == null || query.Length < 2 || query == hubQuery && hubProblem.Length == 0) return;
        hubSearch?.Cancel(); var ct = new CancellationTokenSource(TimeSpan.FromSeconds(60)); hubSearch = ct; hubQuery = query; hubRows = null; hubProblem = ""; refreshPicker?.Invoke();
        try
        {
            var quant = QuickSetup.Quant(query);
            var words = quant.Length == 0 ? query : string.Join(' ', query.Split(' ').Where(w => QuickSetup.Quant(w).Length == 0));
            var found = (await modelHub.Search(words.Length > 0 ? words : query, "", "GGUF", ct.Token)).Where(m => m.Role is AgentRole.Implementer or AgentRole.Vision).Take(8).ToArray();
            var pc = PcMemory.From(gpuSample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, llamaBuild?.Backend ?? "");
            var rows = await Task.WhenAll(found.Select(async m =>
            {
                try
                {
                    var repo = await modelHub.Inspect(m.Id, ct.Token);
                    var files = ModelsPage.DiscoverRows(repo.Variants, true).Select(r => r.Variant).ToArray();
                    var variant = files.FirstOrDefault(v => quant.Length > 0 && QuickSetup.Quant(v.Name) == quant) ?? ModelsPage.BestFit(files, pc, m.Declared?.TrainContext) ?? files.FirstOrDefault(v => !ModelsPage.BelowPickFloor(v)) ?? files.FirstOrDefault();
                    return HubResult(m, repo, variant, pc);
                }
                catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException) { return new HubRow(m, null, null, "Its files couldn’t be read", "", false); }
            }));
            if (hubSearch != ct) return;
            hubRows = rows;
        }
        catch (OperationCanceledException) when (hubSearch != ct) { return; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidDataException) { hubProblem = "Hugging Face didn’t answer. Check your connection and try again."; hubQuery = ""; }
        refreshPicker?.Invoke();
    }
    HubRow HubResult(HubModel m, HubRepository repo, HubVariant? variant, PcMemory pc)
    {
        if (repo.Gated && hubToken.Length == 0) return new(m, repo, null, "Asks you to accept its terms first", "", false);
        if (variant == null) return new(m, repo, null, "Has no file Mason can run", "", false);
        var option = ModelsPage.Option(m.Id, variant, pc, m.Declared);
        if (runtimeFacts.Loads(m.Architecture) == false) return new(m, repo, variant, "Needs a newer llama.cpp", "", false);
        var why = new List<string>();
        if (m.Declared?.ToolCalls == true) why.Add("calls tools"); if (ModelsCard.Thinks(m.Declared)) why.Add("thinks"); if (option.PictureReader || m.Declared?.ReadsImages == true) why.Add("reads images");
        string does = string.Join(", ", why); if (does.Length > 0) does = char.ToUpperInvariant(does[0]) + does[1..];
        return new(m, repo, variant, option.Room is { } room ? "Up to " + ModelLadder.Label(room) : "Too big for this PC", does, option.Room != null);
    }
    async void GetModel(HubRepository repo, HubVariant variant)
    {
        if (modelDownloads == null) return;
        try { modelDownloads.Enqueue(repo, variant, downloadSettings.Folder); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { await Notice("Download", e.Message); }
        ModelsChanged?.Invoke();
    }
}
