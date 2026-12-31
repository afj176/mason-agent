using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Mason.Code;

namespace Mason;

/// <summary>
/// Files and Engine up front (docs/design/models-page.md): the Models page's four tabs with their news, and the two live
/// panels under the card. The words come from <see cref="ModelPanels"/>.
/// </summary>
public sealed partial class MainWindow
{
    // ---- the tabs ---------------------------------------------------------------------------------------------------

    sealed record ModelsTab(ModelsView View, string Name, Button Button, TextBlock Title, TextBlock News, FrameworkElement Dot);
    ModelsTab[] modelsTabs = []; readonly ContentControl modelsTools = new() { IsTabStop = false, VerticalAlignment = VerticalAlignment.Center };
    TextBlock? modelsChip; ModelsView? tabsShown; bool? tabsNarrow; (bool Button, bool Alone) chipShown;

    /// <summary>"Models", the four tabs and, on the right, the computer's graphics or the page's own tools. Built once: moving
    /// between pages and news only repaint it.</summary>
    FrameworkElement BuildModelsTabs()
    {
        var title = Txt("Models", 22, strong: true); title.FontFamily = DisplayFont; title.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        ModelsTab Tab(string name, ModelsView view, Action open)
        {
            var words = new TextBlock { Text = name, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var news = new TextBlock { FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }; var dot = Spot(Ink.Accent, 7);
            var button = new Button { Content = Across(7, words, dot, news), Height = 30, MinHeight = 30, Padding = new Thickness(15, 0, 15, 0), CornerRadius = new CornerRadius(6), Style = Token("SubtleButtonStyle") };
            button.Click += (_, _) => open(); return new(view, name, button, words, news, dot);
        }
        modelsTabs = [Tab("In use", ModelsView.Card, () => OpenModels(ModelsView.Card)), Tab("Discover", ModelsView.Discover, () => OpenDiscover()), Tab("Files", ModelsView.Files, () => OpenModels(ModelsView.Files)), Tab("Engine", ModelsView.Engine, () => OpenModels(ModelsView.Engine))];
        var tabs = Painted(new Border { Child = Across(2, modelsTabs.Select(t => (UIElement)t.Button).ToArray()), Padding = new Thickness(3), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) },
            (b, dark) => { b.Background = InkBrush(Ink.Card, dark); b.BorderBrush = InkBrush(Ink.Line, dark); });
        return Columns("auto auto * auto", 20, title, tabs, new Grid(), modelsTools);
    }
    /// <summary>What stands on the right of the tabs: the graphics and, when other apps change the answer, how much of it is free
    /// (docs/design/model-pages.md §5). On Discover it opens what fits then.</summary>
    bool AnswerDiffers => modelsView switch { ModelsView.Card => cardDiffers, ModelsView.Discover => Alone || DayDiffers || discoverAt.Step == DiscoverStep.Search && discoverFound?.Any(m => OtherFit(m) != null) == true, _ => false };
    string GraphicsLine() => AnswerDiffers ? Alone && modelsView == ModelsView.Discover ? "Nothing else open, " + ModelsCard.FreeOnly(PcOpen()?.Room) : ModelsCard.FreeLine(modelsView == ModelsView.Card && CardModel() is { } on ? RoomFor(on) : PcNow().Room) : WholeLine();
    void OpenWhatFits(Button anchor)
    {
        if (PcOpen() is not { } open) return; var now = PcNow(); var models = KnownDay()?.Models ?? []; Flyout? menu = null;
        Button Choice(string title, DiscoverPc pc, bool alone)
        {
            int fits = Discover.Fitting(models.Select(m => FitHere(m, alone: alone))); var count = Down(0, Right(Section($"{fits} of {models.Length}")), Right(Txt(models.Length == 1 ? "model fits" : "models fit", 13, Ink.Muted))); string free = ModelsCard.FreeOnly(pc.Room, true);
            var row = new Button { Content = Columns("auto * auto", 12, RoundMark(Alone == alone), Down(1, Txt(title, 14, strong: true), Txt(free, 13, Ink.Muted)), count), Padding = new Thickness(13, 11, 13, 12), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            row.Click += (_, _) => { discoverAlone = alone; menu?.Hide(); modelsSeen = ""; ModelsChanged?.Invoke(); }; Accessible(row, $"{title}. {free}. {fits} of {models.Length} models fit"); AutomationProperties.SetItemStatus(row, Alone == alone ? "Selected" : "");
            return Painted(row, (b, dark) => { b.Background = Alone == alone ? InkBrush(Ink.Tint, dark) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderBrush = InkBrush(Alone == alone ? Ink.Accent : Ink.Line, dark); });
        }
        StackPanel Used(string name, double apps, double total) => Down(6, Columns("* auto", 12, Txt(name, 13), Txt($"other apps use {apps.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} of {ModelsPage.Gb(total)}", 13, Ink.Muted)), Meter(total > 0 ? Math.Clamp(apps / total, 0, 1) : 0, Ink.Apps, 8));
        var body = Down(12, Section("Show what fits", 16), Down(8, Choice("Right now", now, false), Choice("With nothing else open", open, true))); body.Width = 392; var room = now.Room;
        foreach (var (name, apps, total) in ModelsCard.AppsHold(room)) body.Children.Add(Used(name, apps, total));
        body.Children.Add(Wrapped("“Nothing else open” is the least your other apps have used since Mason was installed, so Windows itself is still counted.", 13));
        menu = Menu(body, new Thickness(18, 17, 18, 17), 12, FlyoutPlacementMode.BottomEdgeAlignedRight);
        menu.Opened += (_, _) => Painted(anchor, (b, dark) => b.BorderBrush = InkBrush(Ink.Accent, dark)); menu.Closed += (_, _) => { tabsShown = null; FreshenHead(); }; menu.ShowAt(anchor);
    }
    string WholeLine() => ModelsCard.CardName(gpuSample) is { Length: > 0 } name ? name + (ModelsCard.TotalGiB(gpuSample) is > 0 and var total ? $", {total:0} GB {(ModelsCard.Shared(gpuSample) ? "shared" : "graphics")} memory" : "") : "";
    /// <summary>The Files tools need room beside the tabs; without it they stand under them.</summary>
    bool ToolsUnder => DiscoverWidth < 900;
    bool PanelsStacked => DiscoverWidth < 700;

    /// <summary>Brings the tabs up to date: the page in view, the news and what stands on the right.</summary>
    void FreshenHead()
    {
        if (modelsTabs.Length == 0) return; bool dark = PageDark;
        foreach (var tab in modelsTabs)
        {
            bool on = tab.View == modelsView; var news = tab.View switch { ModelsView.Files => ModelPanels.FilesTab(Queue()), ModelsView.Engine => EngineNews(), _ => default }; string says = news.Text ?? "";
            tab.Title.Foreground = InkBrush(on ? Ink.Text : Ink.Muted, dark); tab.News.Foreground = InkBrush(news.Warn ? Ink.Warn : Ink.Accent, dark);
            if (tab.News.Text != says) tab.News.Text = says;
            tab.News.Visibility = says.Length > 0 ? Visibility.Visible : Visibility.Collapsed; tab.Dot.Visibility = news.Dot ? Visibility.Visible : Visibility.Collapsed;
            if (on) { tab.Button.Background = InkBrush(Ink.Paper, dark); tab.Button.BorderBrush = InkBrush(Ink.Line, dark); tab.Button.BorderThickness = new Thickness(1); }
            else { tab.Button.ClearValue(Control.BackgroundProperty); tab.Button.ClearValue(Control.BorderBrushProperty); tab.Button.ClearValue(Control.BorderThicknessProperty); }
            Accessible(tab.Button, says.Length > 0 ? tab.Name + ", " + says : tab.Name); AutomationProperties.SetItemStatus(tab.Button, on ? "Selected" : "");
        }
        var chip = modelsView == ModelsView.Discover ? (AnswerDiffers, Alone) : default;
        if (tabsShown != modelsView || tabsNarrow != ToolsUnder || chipShown != chip)
        {
            tabsShown = modelsView; tabsNarrow = ToolsUnder; chipShown = chip; modelsChip = null; modelsTools.Content = null;
            if (modelsView == ModelsView.Files) { modelsHead.Content = ToolsUnder ? FilesTools() : null; if (!ToolsUnder) modelsTools.Content = FilesTools(); modelsHead.Visibility = ToolsUnder ? Visibility.Visible : Visibility.Collapsed; }
            else if (chip.Item1)
            {
                modelsChip = Txt("", 13); var open = new Button { Content = Across(9, chip.Item2 ? Ring() : Sign("\uE950", 15, Ink.Text), modelsChip, Sign("\uE70D", 9, Ink.Muted)), Height = 34, MinHeight = 34, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
                open.Click += (_, _) => OpenWhatFits(open); modelsTools.Content = Painted(open, (b, paint) => b.BorderBrush = InkBrush(Ink.Line, paint));
            }
            else { modelsChip = Txt("", 13, Ink.Muted); modelsTools.Content = Across(8, Sign("\uE950", 15, Ink.Muted), modelsChip); }
        }
        if (modelsChip == null) return; var line = GraphicsLine(); if (modelsChip.Text != line) modelsChip.Text = line; if (modelsTools.Content is Button named) Accessible(named, line + ". Show what fits");
        modelsTools.Visibility = line.Length > 0 && DiscoverWidth >= 860 ? Visibility.Visible : Visibility.Collapsed;
    }
    bool LlamaInstalled => File.Exists(librarySettings.LlamaServer);
    EngineNotice? GraphicsProblem() => LlamaInstalled ? ModelsCard.Problem(gpuSample, null, ContextSizes.CodingFloor()) : null;
    ModelPanels.News EngineNews() => ModelPanels.EngineTab(LlamaInstalled, GraphicsProblem() != null, engineWork != null, llamaNotice != null);

    // ---- the panels -------------------------------------------------------------------------------------------------

    FrameworkElement ModelPanelsRow(LocalModel? onCard)
    {
        var files = FilesPanel(onCard); var engine = EnginePanel();
        if (PanelsStacked) return Down(12, files, engine);
        var row = Columns("* *", 14, files, engine); foreach (var panel in row.Children.OfType<FrameworkElement>()) panel.VerticalAlignment = VerticalAlignment.Stretch;
        return row;
    }
    /// <summary>A panel: its head, what is in it, and a last line that stays at the bottom when the panel beside it is taller.</summary>
    Border LivePanel(FrameworkElement head, IEnumerable<FrameworkElement> parts, FrameworkElement? foot)
    {
        var grid = new Grid { RowSpacing = 14 }; grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) }); grid.Children.Add(Down(14, [head, .. parts]));
        if (foot != null)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var line = Painted(new Border { Child = foot, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0) }, (b, dark) => b.BorderBrush = InkBrush(Ink.Line, dark)); Grid.SetRow(line, 1); grid.Children.Add(line);
        }
        return Panel(grid, new Thickness(18, 16, 18, 14));
    }
    Grid PanelHead(string glyph, string name, string line, FrameworkElement? right)
    {
        var title = Txt(name, 15, strong: true); title.FontFamily = DisplayFont; title.FontWeight = Microsoft.UI.Text.FontWeights.Bold; AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        return Columns("auto * auto", 13, Sign(glyph, 16, Ink.Text), Down(0, title, Txt(line, 12, Ink.Muted)), right ?? new Grid());
    }
    /// <summary>A notice in a panel: amber for a problem, the accent for something new.</summary>
    Border PanelNotice(string title, UIElement under, UIElement action, bool warn)
    {
        var words = Down(1, Txt(title, 13, strong: true), under); var row = warn ? Columns("auto * auto", 12, Sign("\uE7BA", 14, Ink.Warn), words, action) : Columns("* auto", 12, words, action);
        return TintBox(row, warn ? Ink.Warn : Ink.Accent, new Thickness(12, 9, 12, 9), 8, title);
    }
    /// <summary>A box tinted with a colour. <paramref name="about"/> names what its buttons act on (see Settle).</summary>
    Border TintBox(UIElement child, Ink ink, Thickness padding, double radius, string about) =>
        Painted(new Border { Child = child, Padding = padding, CornerRadius = new CornerRadius(radius), BorderThickness = new Thickness(1), Tag = about }, (b, dark) =>
        {
            if (BrandHighContrast) { b.Background = InkBrush(Ink.Card, dark); b.BorderBrush = InkBrush(ink, dark); return; }
            var tone = InkColor(ink, dark); b.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(tone) { Opacity = .45 }; b.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(tone) { Opacity = .09 };
        });
    /// <summary>Review captures draw a disk of their own.</summary>
    (long Free, string Drive)? spacePreview;
    ModelPanels.Disk DiskNow(LocalModel[] runs) => ModelPanels.DiskOf(spacePreview ?? SpaceHere(), Queue(), runs.Select(m => m.OnDisk));
    (string Folder, DateTime At, (long Free, string Drive)? Space) spaceSeen = ("", default, null); bool spaceAsked;
    /// <summary>What the downloads' disk has left. A network folder is asked beside the window, because a computer that is
    /// away takes its time to say so; until there is an answer nothing is said.</summary>
    (long Free, string Drive)? SpaceHere()
    {
        string folder = downloadSettings.Folder; if (!DiskSpace.Remote(folder)) return ModelPanels.Space(folder);
        if (!spaceAsked && (spaceSeen.Folder != folder || DateTime.UtcNow - spaceSeen.At > TimeSpan.FromSeconds(10))) Ask();
        return spaceSeen.Folder == folder ? spaceSeen.Space : null;
        async void Ask()
        {
            spaceAsked = true; var known = spaceSeen;
            try { spaceSeen = (folder, DateTime.UtcNow, await Task.Run(() => ModelPanels.Space(folder))); } finally { spaceAsked = false; }
            if (spaceSeen.Folder != known.Folder || spaceSeen.Space != known.Space) ModelsChanged?.Invoke();
        }
    }

    Border FilesPanel(LocalModel? onCard)
    {
        var all = ListedFiles(); var runs = all.Where(m => m.Launchable && CantRun(m) == null).ToArray(); var parts = new List<FrameworkElement>();
        var add = Act("Add folder", () => _ = AddModelFolder()); add.FontSize = 13; add.Content = Across(7, Sign("\uE710", 11, Ink.Text), Txt("Add folder", 13));
        bool looking = all.Length == 0 && modelScan != null;
        var head = PanelHead("\uE8B7", "Files", looking ? "Looking for models…" : all.Length == 0 ? "No models yet" : ModelsPage.Count(all.Length, LocalModel.Together(all)), add);
        var queue = Queue(); if (ModelPanels.First(queue) is { } job) parts.Add(PanelDownload(job, queue.Count(j => !j.Terminal) - 1));
        var disk = DiskNow(runs);
        if (disk.Low) parts.Add(PanelNotice(disk.Title, Txt(disk.Text, 12, Ink.Muted), Act("Free up space", () => OpenModels(ModelsView.Files)), true));
        else if (all.Length == 0 && !looking)
        {
            var find = Act("Find a model", () => OpenDiscover(), true, 30); find.FontSize = 13;
            parts.Add(Columns("* auto", 14, Wrapped("Get one that fits this computer, or add a folder you already have.", 13), find));
        }
        else
        {
            var rows = Down(4); foreach (var m in ModelPanels.Others(runs.Where(m => m.Path != onCard?.Path), RoomOf, m => m.OnDisk)) rows.Children.Add(PanelModel(m));
            if (rows.Children.Count > 0) parts.Add(rows);
        }
        return LivePanel(head, parts, Columns("* auto", 12, Txt(disk.Foot, 12, Ink.Muted), Link("All files and folders", () => OpenModels(ModelsView.Files), 13)));
    }
    Border PanelModel(LocalModel m)
    {
        var (fit, good) = FitOf(m); var name = ModelsPage.Name(m); var title = Txt(name, 13, strong: true); ToolTipService.SetToolTip(title, name + " " + ModelLadder.QuantLabel(m));
        var choose = Act("Choose", () => { cardPath = m.Path; hubCard = null; modelsScroll?.ChangeView(null, 0, null); ModelsChanged?.Invoke(); }, false, 26); Accessible(choose, "Choose " + name + " " + ModelLadder.QuantLabel(m));
        return new Border { Tag = m.Path, Height = 40, Child = Columns("* auto auto", 12, Down(0, title, Across(6, Spot(good ? Ink.Good : fit.StartsWith("Checked", StringComparison.Ordinal) ? Ink.Bar : Ink.Warn), Txt(fit, 12, Ink.Muted))), Txt(ModelsPage.Size(m.OnDisk), 12, Ink.Muted), choose) };
    }
    Border PanelDownload(ModelDownload job, int more)
    {
        bool stopped = job.State == "Needs attention"; var name = System.Text.RegularExpressions.Regex.Replace(job.Name, "(?i)-GGUF$", "");
        var words = Down(7, Columns("* auto", 12, Txt(name, 13, strong: true), Txt(stopped ? "Stopped" : ModelPanels.Progress(job), 12, stopped ? Ink.Warn : Ink.Muted)), Meter(job.Percent / 100, stopped ? Ink.Warn : Ink.Accent, 5));
        if (ModelPanels.Says(job) is { Length: > 0 } says) words.Children.Add(Wrapped(says, 12, stopped ? Ink.Warn : Ink.Muted));
        if (more > 0) words.Children.Add(Txt($"and {more} more", 12, Ink.Muted));
        var again = ModelsPage.DownloadActions(job.State).FirstOrDefault(a => a is "Resume" or "Retry");
        var act = again == null ? null : Act(again, () => DownloadAction(job.Id, again), false, 26); if (act != null) Accessible(act, again + " " + name);
        return new Border { Tag = job.Id, Child = act == null ? words : Columns("* auto", 12, words, act) };
    }
    void DownloadAction(Guid id, string action)
    {
        if (modelDownloads == null) return;
        try { if (action is "Resume" or "Retry") modelDownloads.Resume(id); else modelDownloads.Pause(id, action == "Cancel"); }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { status.Text = e.Message; }
        ModelsChanged?.Invoke();
    }

    Border EnginePanel()
    {
        bool installed = LlamaInstalled, busy = engineWork != null; var problem = GraphicsProblem(); var parts = new List<FrameworkElement>();
        Grid Link2(string text, string link, Action open) => Columns("auto auto", 10, Txt(text, 12, Ink.Muted), Link(link, open));
        FrameworkElement? state = busy ? Act("Cancel", () => engineCancel?.Cancel()) : problem != null ? Across(7, Spot(Ink.Warn, 7), Txt("Slow", 12, Ink.Warn)) : installed ? Across(7, Spot(Ink.Good, 7), Txt("Working", 12, Ink.Good)) : null;
        bool named = true; var build = ModelPanels.Build(llamaBuild?.Build, llamaBuild?.Backend);
        if (problem != null)
        {
            // The card says it in full; there is room for the short of it here.
            var (title, text, button) = ModelPanels.Slow(ModelsCard.CardName(gpuSample) is { Length: > 0 } card ? card : gpuSample?.Listed.FirstOrDefault() is { Length: > 0 } listed ? EngineDevices.ShortName(listed) : "graphics card", problem);
            var fix = Act(button, () => FixEngine(problem), true); fix.IsEnabled = !busy; parts.Add(PanelNotice(title, Txt(text, 12, Ink.Muted), fix, true)); named = false;
        }
        else if (busy) parts.Add(enginePart is { } part ? Down(8, Columns("* auto", 12, Txt(engineTitle, 13, strong: true), Txt("Your models keep working", 12, Ink.Muted)), Meter(part, Ink.Accent, 5)) : Wrapped(engineWork!, 13, Ink.Text));
        else if (!installed) parts.Add(PanelNotice("llama.cpp isn’t set up", Txt("It runs GGUF files.", 12, Ink.Muted), Act("Set up", () => _ = InstallLatestLlama(true), true), false));
        else if (llamaNotice is { } n) parts.Add(PanelNotice($"llama.cpp b{n.New} is out", Link2(build.Length > 0 ? "You have " + build : "", "Release notes", () => _ = Windows.System.Launcher.LaunchUriAsync(n.Page)), Act("Update", () => _ = InstallLatestLlama(true), true), false));
        else named = false;
        var rows = Down(0);
        void Fact(string name, string says, string? link = null, Action? open = null)
        {
            var row = open == null ? Columns("auto *", 12, Txt(name), Right(Txt(says, 12, Ink.Muted))) : Columns("auto * auto", 12, Txt(name), Right(Txt(says, 12, Ink.Muted)), Link(link!, open));
            if (open != null) Accessible((DependencyObject)row.Children[2], link + ". " + name); row.Height = 30; rows.Children.Add(row);
        }
        if (!named && installed) Fact("llama.cpp", string.Join(" · ", new[] { build, llamaCurrent ? "up to date" : "" }.Where(s => s.Length > 0)));
        if (gpuSample != null) Fact("Graphics", problem != null || ModelsCard.CardName(gpuSample).Length == 0 ? "Processor only" : ModelsCard.CardName(gpuSample) + ", in use");
        if (File.Exists(librarySettings.Python)) Fact("Transformers", "Ready"); else Fact("Transformers", "Not set up", "Set up", () => OpenModels(ModelsView.Engine));
        // Asked once, when the panel is first shown; only this computer is asked.
        if (serversFound == null && !serversLooking && loadedPreview == null) DispatcherQueue.Later(() => _ = DetectServers());
        if (serversFound is { Length: > 0 } found) Fact("Other servers on this PC", string.Join(", ", found.Select(f => f.Server.Name).Distinct()));
        else if (serversLooking) Fact("Other servers on this PC", "Looking…");
        else Fact("Other servers on this PC", "None found", "Look again", () => { serversFound = null; _ = DetectServers(); });
        parts.Add(rows);
        return LivePanel(PanelHead("\uE950", "Engine", "What runs your models", state), parts, Columns("* auto", 12, Txt(installed ? ModelPanels.EngineChecked(llamaChecked, DateTimeOffset.Now) : "", 12, Ink.Muted), Link("Engines, connections and log", () => OpenModels(ModelsView.Engine), 13)));
    }
    void FixEngine(EngineNotice notice)
    {
        if (notice.Backend is { } backend) _ = InstallLatestLlama(true, backend); else { EngineDevices.Forget(); _ = RefreshGpu(); }
    }
}
