using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mason.Code;

namespace Mason;

/// <summary>Discover on the Models page (docs/design/discover.md, sections 6 and 7): the page of the day and the search.</summary>
public sealed partial class MainWindow
{
    TextBox? discoverBox; FrameworkElement? discoverSearchHead; bool discoverTyping = true; DispatcherTimer? discoverWait;
    double DiscoverWidth => modelsScroll is { ActualWidth: > 0 } s ? Math.Min(1116, s.ActualWidth - s.Padding.Left - s.Padding.Right) : 1116;
    /// <summary>How much fits side by side: 2 is the whole layout, 1 a narrower window, 0 one column.</summary>
    int DiscoverRoom => DiscoverWidth >= 900 ? 2 : DiscoverWidth >= 600 ? 1 : 0;

    // ---- the head ---------------------------------------------------------------------------------------------------------

    /// <summary>"Models", the two tabs and the computer's graphics.</summary>
    FrameworkElement ModelsTabs(bool discover)
    {
        var title = Txt("Models", 22, strong: true); title.FontFamily = DisplayFont; title.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        AutomationProperties.SetHeadingLevel(title, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        Button Tab(string name, bool on, Action open)
        {
            var tab = new Button { Content = Txt(name, 13, on ? Ink.Text : Ink.Muted, strong: true), Height = 30, MinHeight = 30, Padding = new Thickness(17, 0, 17, 0), CornerRadius = new CornerRadius(6), Style = Token("SubtleButtonStyle") };
            tab.Click += (_, _) => open(); Accessible(tab, name); AutomationProperties.SetItemStatus(tab, on ? "Selected" : "");
            return on ? Painted(tab, (b, dark) => { b.Background = InkBrush(Ink.Paper, dark); b.BorderBrush = InkBrush(Ink.Line, dark); b.BorderThickness = new Thickness(1); }) : tab;
        }
        var tabs = Painted(new Border { Child = Across(2, Tab("In use", !discover, () => OpenModels(ModelsView.Card)), Tab("Discover", discover, () => OpenDiscover())), Padding = new Thickness(3), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) },
            (b, dark) => { b.Background = InkBrush(Ink.Card, dark); b.BorderBrush = InkBrush(Ink.Line, dark); });
        modelsChip = Txt(GraphicsLine(), 13, Ink.Muted); var chip = Across(8, Sign("\uE950", 15, Ink.Muted), modelsChip); chip.Visibility = modelsChip.Text.Length > 0 && DiscoverRoom > 0 ? Visibility.Visible : Visibility.Collapsed;
        return Columns("auto auto * auto", 20, title, tabs, new Grid(), chip);
    }
    TextBlock? modelsChip;
    string GraphicsLine() => ModelsCard.CardName(gpuSample) is { Length: > 0 } name ? name + (ModelsCard.TotalGiB(gpuSample) is > 0 and var total ? $", {total:0} GB {(ModelsCard.Shared(gpuSample) ? "shared" : "graphics")} memory" : "") : "";
    void FreshenHead()
    {
        if (modelsChip == null) return; var line = GraphicsLine(); if (modelsChip.Text != line) modelsChip.Text = line;
        if (modelsChip.Parent is FrameworkElement chip) chip.Visibility = line.Length > 0 && DiscoverRoom > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    FrameworkElement DiscoverHead()
    {
        if (discoverAt.Step is DiscoverStep.Home or DiscoverStep.Search) return discoverSearchHead ??= Down(18, ModelsTabs(true), SearchBox());
        string back = discoverBack.TryPeek(out var last) ? last.Spot.Step switch
        {
            DiscoverStep.Model => ModelOf(last.Spot.Id) is { } m ? Discover.Title(m.Id) : "Discover", DiscoverStep.Compare => "Compare", DiscoverStep.Made => MadeTitle(last.Spot.Kind), _ => "Discover"
        } : "Discover";
        var link = new HyperlinkButton { Content = Across(8, Sign("\uE76B", 11, Ink.Accent), Txt(back, 13, Ink.Accent, strong: true)), Padding = new Thickness(6, 3, 8, 3), Margin = new Thickness(-6, 0, 0, 0), MinHeight = 0 };
        link.Click += (_, _) => GoBack(); Accessible(link, "Back to " + back); return link;
    }
    FrameworkElement SearchBox()
    {
        var box = discoverBox = new TextBox { PlaceholderText = "Search, or say what you need: “small, reads images, under 10 GB”", Height = 48, MinHeight = 48, FontSize = 14, CornerRadius = new CornerRadius(10), Padding = new Thickness(48, 13, 90, 0) };
        // Windows' own box turns grey when it is typed in; this one keeps the theme's colour.
        var typing = new SolidColorBrush(); box.Resources["TextControlBackgroundFocused"] = typing;
        Painted(box, (b, dark) => { b.BorderBrush = InkBrush(Ink.Line, dark); if (InkBrush(Ink.Card, dark) is SolidColorBrush card) typing.Color = card.Color; }); Accessible(box, "Search models, or say what you need");
        var glass = Sign("\uE721", 15, Ink.Muted); glass.HorizontalAlignment = HorizontalAlignment.Left; glass.Margin = new Thickness(18, 0, 0, 0); glass.IsHitTestVisible = false;
        var hint = Panel(Txt("Ctrl F", 11, Ink.Muted), new Thickness(7, 2, 7, 3), 5); hint.HorizontalAlignment = HorizontalAlignment.Right; hint.VerticalAlignment = VerticalAlignment.Center; hint.Margin = new Thickness(0, 0, 16, 0); hint.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(hint.Child, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        box.GotFocus += (_, _) => hint.Visibility = Visibility.Collapsed; box.LostFocus += (_, _) => hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        // The day's list answers while typing; Hugging Face is asked after a pause or with Enter.
        var wait = discoverWait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        wait.Tick += (_, _) => { wait.Stop(); if (discoverAt.Step == DiscoverStep.Search && discoverFound == null && !discoverAsk.Empty) { AskHub(); ModelsChanged?.Invoke(); } };
        var before = 0;
        box.TextChanged += (_, _) =>
        {
            // Several letters at once are a paste: a pasted link opens its model.
            bool pasted = box.Text.Length > before + 1; before = box.Text.Length; if (!discoverTyping) return;
            wait.Stop(); if (pasted && Discover.Parse(box.Text).Repository.Length > 0) { StartSearch(true); return; }
            StartSearch(false); if (box.Text.Trim().Length > 1) wait.Start();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { wait.Stop(); StartSearch(true); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Escape && box.Text.Length > 0) { box.Text = ""; e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Down && Controls(modelsBody).FirstOrDefault(c => AutomationProperties.GetItemStatus(c) == "Selected") is { } row) { row.Focus(FocusState.Keyboard); e.Handled = true; }
        };
        var search = new Grid(); search.Children.Add(box); search.Children.Add(glass); search.Children.Add(hint); return search;
    }
    /// <summary>Puts words in the box without starting a search. TextChanged comes later, so the flag waits for it.</summary>
    void SetSearchText(string text)
    {
        if (discoverBox == null) DiscoverHead(); if (discoverBox!.Text == text) return;
        discoverTyping = false; discoverBox.Text = text; discoverWait?.Stop(); DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => discoverTyping = true);
    }
    void FocusDiscoverSearch()
    {
        if (modelsView is ModelsView.Connections) return;
        if (modelsView != ModelsView.Discover) OpenDiscover();
        if (discoverAt.Step is not (DiscoverStep.Home or DiscoverStep.Search)) { discoverBack.Clear(); Enter(discoverAsk.Empty ? new(DiscoverStep.Home) : new(DiscoverStep.Search), 0); }
        modelsScroll?.ChangeView(null, 0, null); discoverBox?.Focus(FocusState.Programmatic); discoverBox?.SelectAll();
    }

    FrameworkElement DiscoverPage()
    {
        FreshenHead();
        return discoverAt.Step switch { DiscoverStep.Search => SearchPage(), DiscoverStep.Model => ModelPage(discoverAt.Id), DiscoverStep.Compare => ComparePage(discoverAt.Ids ?? []), DiscoverStep.Made => MadePage(discoverAt), _ => DayPage() };
    }

    // ---- small parts -------------------------------------------------------------------------------------------------------

    TextBlock Display(string text, double size) { var t = Txt(text, size, strong: true); t.FontFamily = DisplayFont; t.FontWeight = Microsoft.UI.Text.FontWeights.Bold; return t; }
    TextBlock Section(string text, double size = 17) { var t = Display(text, size); AutomationProperties.SetHeadingLevel(t, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2); return t; }
    /// <summary>Words that wrap, up to so many lines, in the page's text colour.</summary>
    TextBlock Prose(string text, double size = 13, int lines = 0, Ink ink = Ink.Text) { var t = Wrapped(text, size, ink); t.MaxLines = lines; if (lines > 0) t.TextTrimming = TextTrimming.WordEllipsis; t.VerticalAlignment = VerticalAlignment.Top; return t; }
    Border Logo(string maker, double size)
    {
        var picture = MakerPicture(maker); var name = MakerName(maker); var logo = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(Math.Round(size * .19)), VerticalAlignment = VerticalAlignment.Center };
        if (picture != null) { var image = new Image { Source = picture, Stretch = Stretch.UniformToFill }; Accessible(image, name); logo.Child = image; logo.Background = new SolidColorBrush(Microsoft.UI.Colors.White); return logo; }
        var letter = Display(name.Length > 0 ? name[..1].ToUpperInvariant() : "?", size * .44); letter.HorizontalAlignment = HorizontalAlignment.Center; AutomationProperties.SetAccessibilityView(letter, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw); logo.Child = letter;
        return Painted(logo, (b, dark) => b.Background = InkBrush(Ink.Track, dark));
    }
    StackPanel FitLine(DiscoverFit fit, double size = 12) => Across(8, Spot(fit.Line.Tone == SizeTone.Plain ? Ink.Bar : ToneInk(fit.Line.Tone), 7), Txt(fit.Line.Text, size, ToneInk(fit.Line.Tone), strong: true));
    /// <summary>A surface that is a button.</summary>
    Button Tile(UIElement content, string name, Action click, Thickness padding, bool chosen = false, Ink fill = Ink.Card, Ink line = Ink.Line, double radius = 12)
    {
        var tile = new Button { Content = content, Padding = padding, CornerRadius = new CornerRadius(radius), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        tile.Click += (_, _) => click(); Accessible(tile, name); AutomationProperties.SetItemStatus(tile, chosen ? "Selected" : "");
        return Painted(tile, (b, dark) => { b.Background = chosen ? InkBrush(Ink.Tint, dark) : InkBrush(fill, dark); b.BorderBrush = InkBrush(chosen ? Ink.Accent : line, dark); });
    }
    /// <summary>A row of a list on a card: no surface of its own until the pointer is on it.</summary>
    Button Row(UIElement content, string name, Action click, double height) { var row = RowButton(content, name, click, false, height, 8, 10); row.Margin = new Thickness(-10, 0, -10, 0); return row; }
    Button RoundChip(UIElement content, string name, Action click, bool on = false)
    {
        var chip = new Button { Content = content, Height = 32, MinHeight = 32, Padding = new Thickness(13, 0, 13, 0), CornerRadius = new CornerRadius(16) };
        chip.Click += (_, _) => click(); Accessible(chip, name);
        return Painted(chip, (b, dark) => { b.Background = InkBrush(on ? Ink.Tint : Ink.Paper, dark); b.BorderBrush = InkBrush(on ? Ink.Accent : Ink.Line, dark); });
    }
    /// <summary>Equal columns, as many in a row as <paramref name="across"/>.</summary>
    static Grid Even(int across, double spacing, IReadOnlyList<FrameworkElement> items)
    {
        var grid = new Grid { ColumnSpacing = spacing, RowSpacing = spacing }; across = Math.Max(1, across);
        for (int i = 0; i < across; i++) grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < items.Count; i++) { if (i % across == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto }); Grid.SetColumn(items[i], i % across); Grid.SetRow(items[i], i / across); grid.Children.Add(items[i]); }
        return grid;
    }
    Button Bold(string text, Action click, bool main = false, double height = 34, string glyph = "")
    {
        var button = Act(text, click, main, height); button.FontSize = 13; button.Padding = new Thickness(16, 0, 16, 0); button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (glyph.Length > 0) button.Content = Across(9, new FontIcon { Glyph = glyph, FontSize = 13 }, new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        return button;
    }
    /// <summary>The one button that gets a model, or opens it when it is here. Null when there is nothing to get.</summary>
    Button? GetOrUse(DiscoverModel m, DiscoverFit fit, bool main, double height = 34)
    {
        string name = Discover.Title(m.Id);
        if (fit.Here.Length > 0 && (fit.Variant is { } own && OnThisPc(own, ListedFiles()) is { } exact ? exact : FileHere(m)) is { } file)
        {
            var use = Bold(fit.Here == "In use" ? "Open it" : "Use this model", () => { cardPath = file.Path; OpenModels(ModelsView.Card); }, main, height); Accessible(use, use.Content + ". " + name); return use;
        }
        if (m.Build is not { } repo || fit.Variant is not { } v) return null;
        if (fit.Place == DiscoverPlace.NeedsAccess) { var access = Bold("Needs access", () => _ = HubCredentials(), main, height); Accessible(access, "Needs access. " + name); return access; }
        var job = JobFor(repo.Id, v); string text = job == null ? "Get, " + ModelsPage.Size(v.Bytes) : job.State == "Ready in library" ? "On this computer" : ModelsPage.QueueCell(job) ?? "Downloading";
        var get = Bold(text, async () => { if (modelDownloads == null) await Notice("Download", downloadsProblem ?? "Downloads aren’t available."); else GetModel(repo, v); }, main && job == null, height, job == null ? "\uE896" : "");
        get.IsEnabled = job == null; Accessible(get, text + ". " + name); return get;
    }
    string AboutLine(DiscoverModel m, bool licence = false, bool released = false)
    {
        string age = Discover.Age(m.Created, DateTimeOffset.UtcNow);
        return string.Join(", ", new[] { MakerName(m.Maker), Discover.WeightBeside(m), age.Length == 0 ? "" : released ? "released " + age : age, licence ? Discover.Licence(m.License) : "" }.Where(x => x.Length > 0));
    }
    static string Made(DiscoverModel m, bool tunes) => string.Join(", ", new[] { m.Builds > 0 ? $"{m.Builds:N0} {(m.Builds == 1 ? "build" : "builds")}" : "", tunes && m.FineTunes > 0 ? $"{m.FineTunes:N0} {(m.FineTunes == 1 ? "fine-tune" : "fine-tunes")}" : "" }.Where(x => x.Length > 0));
    void OpenModelOf(DiscoverModel m) => GoTo(new(DiscoverStep.Model, m.Id));
    void CompareWith(DiscoverModel m)
    {
        var other = ModelInUseHere() is { } used && used.Id != m.Id ? used : DayHits().Where(h => h.Fit.Wholly && h.Model.Id != m.Id).OrderByDescending(h => h.Model.Trending).Select(h => h.Model).FirstOrDefault();
        GoTo(new(DiscoverStep.Compare, Ids: other == null ? [m.Id] : [m.Id, other.Id]));
    }

    // ---- the page of the day -------------------------------------------------------------------------------------------------

    FrameworkElement DayPage()
    {
        var page = Down(22); var quick = new WrapRow { Spacing = 8, LineSpacing = 8 };
        foreach (var (label, ask) in Discover.Quick) quick.Children.Add(RoundChip(Txt(label, 13), label, () => { discoverKeep = ask; SetSearchText(""); StartSearch(true); }));
        page.Children.Add(quick); quick.Margin = new Thickness(0, -6, 0, 0);
        if (discoverDay is not { } day)
        {
            if (discoverProblem.Length > 0 && !discoverReading)
            {
                var again = Bold("Try again", () => ReadDay(true), true); var files = Bold("Files and folders", () => OpenModels(ModelsView.Files));
                page.Children.Add(Panel(Down(8, Section(discoverProblem), Prose("Discover reads what is new from Hugging Face. Your own models still work.", 13, ink: Ink.Muted), Across(8, again, files)), new Thickness(24, 20, 24, 22)));
            }
            else page.Children.Add(Waiting());
            return page;
        }
        if (discoverProblem.Length > 0) page.Children.Insert(1, Across(12, Txt($"From {day.At.ToLocalTime():d MMM}. {discoverProblem}", 12, Ink.Warn), Link("Try again", () => ReadDay(true))));
        var all = DayHits(); var titles = Discover.Titles(all.Select(h => h.Model.Id)); string Name(DiscoverHit h) => titles[h.Model.Id];
        var spotlight = Discover.Spotlight(all); if (spotlight.Length > 0) page.Children.Add(Spotlight(spotlight, all, day, Name));

        var trending = Discover.Trending(all, 4);
        if (trending.Length > 0)
        {
            var more = Link("See all", () => { discoverKeep = new(); SetSearchText(""); ShowAllTrending(); }, 13); more.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; Accessible(more, "See all trending models");
            page.Children.Add(Down(10, Columns("auto * auto", 12, Section("Trending this week"), Txt(DiscoverRoom == 0 ? "" : "One card per model. Copies and builds are grouped inside.", 13, Ink.Muted), more),
                Even(DiscoverRoom == 2 ? 4 : DiscoverRoom == 1 ? 2 : 1, 14, trending.Select(h => (FrameworkElement)TrendCard(h, Name(h))).ToArray())));
        }
        var coding = Discover.BestAtCoding(all, day.CodingKey); var small = Discover.Small(all); var pair = new List<FrameworkElement>();
        if (coding.Length > 0) pair.Add(CodingCard(coding, day, Name)); if (small.Length > 0) pair.Add(SmallCard(small, Name));
        if (pair.Count == 2 && DiscoverRoom == 2) { var both = Columns("3* 2*", 14, pair[0], pair[1]); foreach (FrameworkElement f in both.Children) f.VerticalAlignment = VerticalAlignment.Stretch; page.Children.Add(both); }
        else foreach (var card in pair) page.Children.Add(card);

        var makers = new WrapRow { Spacing = 10, LineSpacing = 8 };
        foreach (var maker in Discover.Makers(day)) makers.Children.Add(RoundChip(Across(9, Logo(maker, 20), Txt(MakerName(maker), 13)), "Models by " + MakerName(maker), () => { discoverKeep = new() { Maker = maker }; SetSearchText(""); StartSearch(true); }));
        if (makers.Children.Count > 0) page.Children.Add(DiscoverRoom == 2 ? Columns("auto *", 26, Section("By maker", 14), makers) : Down(10, Section("By maker", 14), makers));
        return page;
    }
    /// <summary>Every model of the day, most trending first, in the search's list.</summary>
    void ShowAllTrending()
    {
        discoverAsk = new(); discoverOrder = DiscoverOrder.Trending; discoverFound = discoverDay?.Models ?? []; discoverChosen = ""; discoverSearchProblem = "";
        discoverBack.Clear(); discoverBack.Push((new(DiscoverStep.Home), modelsScroll?.VerticalOffset ?? 0)); Enter(new(DiscoverStep.Search), 0);
    }
    /// <summary>The page's shape while the first list is read.</summary>
    FrameworkElement Waiting()
    {
        Border Quiet(double height) => Painted(new Border { Height = height, CornerRadius = new CornerRadius(12), Opacity = .55 }, (b, dark) => b.Background = InkBrush(Ink.Card, dark));
        var said = Txt("Reading what’s new on Hugging Face…", 13, Ink.Muted); AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        return Down(16, said, Quiet(320), Even(DiscoverRoom == 2 ? 4 : DiscoverRoom + 1, 14, Enumerable.Range(0, 4).Select(_ => (FrameworkElement)Quiet(180)).ToArray()), Quiet(280));
    }
    Border Spotlight(DiscoverHit[] shown, DiscoverHit[] all, DiscoverDay day, Func<DiscoverHit, string> name)
    {
        discoverSpotlight = Math.Clamp(discoverSpotlight, 0, shown.Length - 1); var h = shown[discoverSpotlight]; var m = h.Model; bool wide = DiscoverRoom == 2;
        var about = Down(2, Display(name(h), wide ? 30 : 24), Txt(AboutLine(m, released: true), 13, Ink.Muted)); AutomationProperties.SetHeadingLevel(about.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        var facts = Down(7); foreach (var fact in Discover.Facts(h, day, all)) facts.Children.Add(Columns("auto *", 11, Sign("\uE73E", 13, Ink.Good), Prose(fact)));
        var buttons = new WrapRow { Spacing = 10, LineSpacing = 8 }; if (GetOrUse(m, h.Fit, true, 36) is { } get) buttons.Children.Add(get);
        buttons.Children.Add(Bold("See details", () => OpenModelOf(m), height: 36)); buttons.Children.Add(Bold("Compare", () => CompareWith(m), height: 36));
        var words = Down(15, Txt("Trending now, and it fits", 13, Ink.Accent, strong: true), Columns("auto *", 15, Logo(m.Maker, wide ? 52 : 44), about)); if (m.Words.Length > 0) { var said = Prose(m.Words, 14, 3); said.MaxWidth = 580; said.HorizontalAlignment = HorizontalAlignment.Left; words.Children.Add(said); }
        words.Children.Add(facts); words.Children.Add(buttons);
        var dots = Across(3); dots.HorizontalAlignment = HorizontalAlignment.Center;
        for (int i = 0; i < shown.Length && shown.Length > 1; i++)
        {
            int at = i; bool on = i == discoverSpotlight; var dot = new Button { Content = Painted(new Border { Width = on ? 18 : 7, Height = 7, CornerRadius = new CornerRadius(3.5) }, (b, dark) => b.Background = InkBrush(on ? Ink.Accent : Ink.Bar, dark)), Style = Token("SubtleButtonStyle"), Padding = new Thickness(5, 8, 5, 8), MinHeight = 0, MinWidth = 0 };
            dot.Click += (_, _) => { discoverSpotlight = at; ModelsChanged?.Invoke(); }; Accessible(dot, $"{name(shown[i])}, {i + 1} of {shown.Length}"); AutomationProperties.SetItemStatus(dot, on ? "Selected" : ""); dots.Children.Add(dot);
        }
        if (!wide) { words.Children.Add(dots); dots.HorizontalAlignment = HorizontalAlignment.Left; return Panel(words, new Thickness(24, 20, 24, 18)); }
        // The words' room holds the longest of them, so the dots never move the page.
        var right = new Grid { Width = 300 }; var bear = Pose(PoseChooseModel, 280, "choosing a model"); bear.VerticalAlignment = VerticalAlignment.Center; bear.Margin = new Thickness(0, 0, 0, 26); right.Children.Add(bear); dots.VerticalAlignment = VerticalAlignment.Bottom; right.Children.Add(dots);
        var layout = Columns("* auto", 24, words, right); right.VerticalAlignment = VerticalAlignment.Stretch; layout.MinHeight = 292; return Panel(layout, new Thickness(28, 26, 28, 20));
    }
    Button TrendCard(DiscoverHit h, string name)
    {
        var m = h.Model; string age = Discover.Age(m.Created, DateTimeOffset.UtcNow); var title = Down(1, Txt(name, 14, strong: true), Txt(MakerName(m.Maker) + (age.Length > 0 ? ", " + age : ""), 12, Ink.Muted)); ToolTipService.SetToolTip(title, name);
        var words = Prose(m.Words, 13, 3); words.Margin = new Thickness(0, 12, 0, 14); string made = Made(m, false);
        var content = new Grid(); foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) content.RowDefinitions.Add(new() { Height = height });
        var foot = Down(9, FitLine(h.Fit), Txt(Discover.Count(m.Downloads) + " downloads" + (made.Length > 0 ? ", " + made : ""), 12, Ink.Muted)); var top = Columns("auto *", 11, Logo(m.Maker, 38), title);
        Grid.SetRow(words, 1); Grid.SetRow(foot, 2); content.Children.Add(top); content.Children.Add(words); content.Children.Add(foot);
        return Tile(content, $"{name} by {MakerName(m.Maker)}. {h.Fit.Line.Text}", () => OpenModelOf(m), new Thickness(16, 15, 16, 15));
    }
    Border CodingCard(DiscoverHit[] hits, DiscoverDay day, Func<DiscoverHit, string> name)
    {
        string score = Discover.ScoreName(Discover.Score(hits[0].Model, day.CodingKey)!, day); double most = hits.Max(h => Discover.Score(h.Model, day.CodingKey)!.Value) is > 1 and <= 100 ? 100 : hits.Max(h => Discover.Score(h.Model, day.CodingKey)!.Value);
        var list = Down(0); bool wide = DiscoverRoom > 0;
        foreach (var h in hits)
        {
            double own = Discover.Score(h.Model, day.CodingKey)!.Value; var number = Txt(Discover.ScoreText(own), 13, strong: true); number.HorizontalAlignment = HorizontalAlignment.Right; var fit = Right(Txt(h.Fit.Room is { } room ? ContextSizes.Label(room) + " context" : "", 12, Ink.Muted));
            var row = wide ? Columns("auto 5* 8* 40 90", 12, Logo(h.Model.Maker, 28), Txt(name(h), 13, strong: true), Meter(own / most, Ink.Accent, 11), number, fit) : Columns("auto * auto", 12, Logo(h.Model.Maker, 28), Txt(name(h), 13, strong: true), number);
            list.Children.Add(Row(row, $"{name(h)}. {score} {Discover.ScoreText(own)}. {h.Fit.Line.Text}", () => OpenModelOf(h.Model), 40));
        }
        return Panel(Down(12, Columns("* auto", 12, Section("Best at coding that fits here"), Txt(score + " score", 12, Ink.Muted)), list, Prose("Scores come from each maker, for the full-size model. Smaller builds can score lower. Run Mason’s coding test to see your own.", 12, ink: Ink.Muted)), new Thickness(22, 19, 22, 18));
    }
    Border SmallCard(DiscoverHit[] hits, Func<DiscoverHit, string> name)
    {
        var list = Down(4);
        foreach (var h in hits)
        {
            string can = Discover.Sentence(Discover.CanDo(h.Model)); var words = Down(1, Txt(name(h), 13, strong: true), Txt(can.Length > 0 ? can : AboutLine(h.Model), 12, Ink.Muted));
            list.Children.Add(Row(Columns("auto * auto", 12, Logo(h.Model.Maker, 36), words, Txt(ModelsPage.Size(h.Fit.Variant!.Bytes), 13, Ink.Muted)), $"{name(h)}. {ModelsPage.Size(h.Fit.Variant.Bytes)}. {can}", () => OpenModelOf(h.Model), 54));
        }
        return Panel(Down(12, Section("Small and quick"), list), new Thickness(22, 19, 22, 16));
    }

    // ---- search ---------------------------------------------------------------------------------------------------------------

    static readonly (DiscoverOrder Order, string Name, string Hint)[] DiscoverOrders =
    [
        (DiscoverOrder.BestMatch, "Best match", "Fits here first, then the coding score"), (DiscoverOrder.Trending, "Trending", "What people look at this week"), (DiscoverOrder.Newest, "Newest", "Latest release first"),
        (DiscoverOrder.MostDownloaded, "Most downloaded", "Over the last month"), (DiscoverOrder.Smallest, "Smallest", "Smallest download first")
    ];
    FrameworkElement SearchPage()
    {
        var page = Down(20); var now = DateTimeOffset.UtcNow; var (matches, close) = SearchHits(); bool asking = discoverSearch != null || discoverWait?.IsEnabled == true;
        // What Mason read, and the order
        var read = new WrapRow { Spacing = 8, LineSpacing = 8 }; var chips = Discover.Chips(discoverAsk, MakerName(discoverAsk.Maker));
        if (chips.Length > 0) { var said = Txt("Mason read that as", 13, Ink.Muted); said.Height = 32; said.Padding = new Thickness(0, 7, 0, 0); read.Children.Add(said); }
        foreach (var (label, without) in chips)
            read.Children.Add(RoundChip(Across(8, Txt(label, 13, strong: true), Sign("\uE711", 9, Ink.Muted)), "Remove " + label, () => { discoverKeep = without with { Name = "" }; SetSearchText(without.Name); StartSearch(true); }, true));
        var order = DiscoverOrders.First(o => o.Order == discoverOrder); var sort = RoundChip(Across(8, Txt(order.Name, 13), Sign("\uE70D", 10, Ink.Muted)), "Sorted by " + order.Name, () => { });
        sort.Click += (_, _) => OptionMenu(DiscoverOrders.Select(o => (o.Name, o.Hint)).ToArray(), Array.IndexOf(DiscoverOrders, order), at => { discoverOrder = DiscoverOrders[at].Order; discoverChosen = ""; ModelsChanged?.Invoke(); }, 270).ShowAt(sort);
        var top = Top(Columns("* auto", 12, read, Across(8, Txt(DiscoverRoom == 0 ? "" : "Sorted by", 13, Ink.Muted), sort))); top.Margin = new Thickness(0, -6, 0, 0); page.Children.Add(top);
        if (discoverSearchProblem.Length > 0) page.Children.Add(Across(12, Txt(discoverSearchProblem + (matches.Length + close.Length > 0 ? " These are from today’s list." : ""), 13, Ink.Warn), Link("Try again", () => { discoverSearchProblem = ""; AskHub(); ModelsChanged?.Invoke(); }, 13)));

        var titles = Discover.Titles(matches.Concat(close).Select(h => h.Model.Id)); bool preview = DiscoverRoom == 2 && matches.Length + close.Length > 0;
        var chosen = matches.Concat(close).FirstOrDefault(h => h.Model.Id == discoverChosen) ?? matches.FirstOrDefault() ?? close.FirstOrDefault();
        var list = Down(4); var heading = Across(10, Txt(matches.Length == 1 ? "1 model" : matches.Length + " models", 13, strong: true), Txt(asking ? "Looking on Hugging Face…" : "copies grouped under each one", 13, Ink.Muted)); heading.Margin = new Thickness(14, 0, 0, 4);
        AutomationProperties.SetLiveSetting(heading.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite); list.Children.Add(heading);
        if (matches.Length == 0 && !asking) list.Children.Add(Padded(Prose(close.Length > 0 ? "Nothing matches all of that. These come close." : "Nothing on Hugging Face matches that. Try fewer words, or remove a filter.", 13, ink: Ink.Muted), 14, 6));
        foreach (var h in matches) list.Children.Add(ResultRow(h, titles[h.Model.Id], preview && h.Model.Id == chosen?.Model.Id, preview));
        if (close.Length > 0)
        {
            var line = Painted(new Border { Height = 1, Margin = new Thickness(0, 8, 0, 6) }, (b, dark) => b.Background = InkBrush(Ink.Line, dark)); list.Children.Add(line);
            list.Children.Add(Padded(Txt("Close to what you asked", 13, Ink.Muted, strong: true), 14, 4));
            foreach (var h in close) list.Children.Add(ResultRow(h, titles[h.Model.Id], preview && h.Model.Id == chosen?.Model.Id, preview));
        }
        page.Children.Add(preview && chosen != null ? Top(Columns("* 500", 22, list, Preview(chosen, titles[chosen.Model.Id], matches, now))) : list);
        return page;
    }
    Button ResultRow(DiscoverHit h, string name, bool chosen, bool preview)
    {
        var m = h.Model; string words = m.Words.Length > 0 ? m.Words : Discover.Sentence(Discover.CanDo(m)); var line = Txt(words, 13);
        var about = Down(2, Columns("auto *", 9, Txt(name, 14, strong: true), Txt(MakerName(m.Maker), 12, Ink.Muted)), line, Txt(Made(m, true), 12, Ink.Muted));
        ((FrameworkElement)((Grid)about.Children[0]).Children[0]).MaxWidth = Math.Max(120, (preview ? DiscoverWidth - 522 : DiscoverWidth) - 300);
        var fit = h.Miss.Length > 0 ? Across(8, Spot(Ink.Warn, 7), Txt(h.Miss, 12, Ink.Warn, strong: true)) : FitLine(h.Fit); fit.HorizontalAlignment = HorizontalAlignment.Right; if (h.Miss.Length > 0) { ((FrameworkElement)fit.Children[1]).MaxWidth = 200; ToolTipService.SetToolTip(fit, h.Miss); }
        var right = Down(3, Right(Txt(h.Fit.Variant is { } v ? ModelsPage.Size(v.Bytes) : "", 13, strong: true)), fit); right.VerticalAlignment = VerticalAlignment.Top;
        var row = Tile(Columns("auto * auto", 13, Logo(m.Maker, 40), about, right), $"{name} by {MakerName(m.Maker)}. {(h.Miss.Length > 0 ? h.Miss : h.Fit.Line.Text)}. {words}", () => { if (preview && !chosen) { discoverChosen = m.Id; ModelsChanged?.Invoke(); } else OpenModelOf(m); }, new Thickness(14, 11, 14, 11), chosen, Ink.Paper, Ink.Paper);
        foreach (FrameworkElement cell in ((Grid)row.Content).Children) cell.VerticalAlignment = VerticalAlignment.Top;
        return row;
    }
    Border Preview(DiscoverHit h, string name, DiscoverHit[] matches, DateTimeOffset now)
    {
        var m = h.Model; var body = Down(16); var title = Down(2, Display(name, 20), Txt(AboutLine(m with { Created = null }, true), 13, Ink.Muted)); ToolTipService.SetToolTip(title, name);
        var fit = PickedFit(m, discoverAsk); var get = GetOrUse(m, fit, true, 36);
        body.Children.Add(get == null ? Columns("auto *", 13, Logo(m.Maker, 46), title) : Columns("auto * auto", 13, Logo(m.Maker, 46), title, get));
        if (m.Words.Length > 0) body.Children.Add(Prose(m.Words, 13, 4)); if (Abilities(m) is { } can) body.Children.Add(can);
        body.Children.Add(Painted(new Border { Height = 1 }, (b, dark) => b.Background = InkBrush(Ink.Line, dark)));
        body.Children.Add(FitBlock(m, fit, false));
        if (matches.Length > 0 && matches[0].Model.Id == m.Id && Discover.WhyFirst(h, matches, discoverAsk, discoverOrder, discoverDay, now) is { Length: > 0 } why) body.Children.Add(Down(4, Heading2("Why it’s first"), Prose(why)));
        else if (h.Miss.Length > 0) body.Children.Add(Down(4, Heading2("Why it’s only close"), Prose(h.Miss + ".")));
        var buttons = new WrapRow { Spacing = 10, LineSpacing = 8 }; buttons.Children.Add(Bold("See details", () => OpenModelOf(m), height: 36));
        var used = ModelInUseHere(); buttons.Children.Add(Bold(used != null && used.Id != m.Id ? "Compare with " + Discover.Title(used.Id) : "Compare", () => CompareWith(m), height: 36)); body.Children.Add(buttons);
        return Panel(body, new Thickness(22, 21, 22, 21));
    }
}
