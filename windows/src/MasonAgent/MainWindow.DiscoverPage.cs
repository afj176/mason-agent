using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Mason.Code;

namespace Mason;

/// <summary>Discover on the Models page (docs/design/discover.md, sections 6 and 7): the page of the day and the search.</summary>
public sealed partial class MainWindow
{
    TextBox? discoverBox; ProgressRing? discoverBusy; FrameworkElement? discoverSearchHead; bool discoverTyping = true; DispatcherTimer? discoverWait;
    double DiscoverWidth => modelsScroll is { ActualWidth: > 0 } s ? Math.Min(1116, s.ActualWidth - s.Padding.Left - s.Padding.Right) : 1116;
    /// <summary>How much fits side by side: 2 is the whole layout, 1 a narrower window, 0 one column.</summary>
    int DiscoverRoom => DiscoverWidth >= 900 ? 2 : DiscoverWidth >= 600 ? 1 : 0;
    /// <summary>The builds on a model's page have no room for two columns: those need all of a wide page's left half, or a page that is one below the other.</summary>
    bool BuildsNarrow => DiscoverRoom == 0 || DiscoverRoom == 2 && DiscoverWidth < 1094;
    /// <summary>Where a list of builds stands. Page: with a second column for nothing else open where it says something different. Narrow,
    /// beside the search or on a narrow page: there is no room for two, so one, for what Discover shows. Card: that is about right now.</summary>
    enum BuildsIn { Page, Narrow, Card }

    // ---- the head ---------------------------------------------------------------------------------------------------------

    FrameworkElement DiscoverHead()
    {
        if (discoverAt.Step is DiscoverStep.Home or DiscoverStep.Search) return discoverSearchHead ??= SearchBox();
        string back = discoverBack.TryPeek(out var last) ? last.Spot.Step switch
        {
            DiscoverStep.Model => ModelOf(last.Spot.Id) is { } m ? Discover.Title(m.Id) : "Discover", DiscoverStep.Made => MadeTitle(last.Spot.Kind), _ => "Discover"
        } : "Discover";
        var link = new HyperlinkButton { Content = Across(8, Sign("\uE76B", 11, Ink.Accent), Txt(back, 13, Ink.Accent, strong: true)), Padding = new Thickness(6, 3, 8, 3), Margin = new Thickness(-6, 0, 0, 0), MinHeight = 0 };
        link.Click += (_, _) => GoBack(); Accessible(link, "Back to " + back); return link;
    }
    FrameworkElement SearchBox()
    {
        var box = discoverBox = new TextBox { PlaceholderText = "Search, or say what you need: “small, reads images, under 10 GB”", Height = 48, MinHeight = 48, FontSize = 14, CornerRadius = new CornerRadius(10), Padding = new Thickness(48, 13, 96, 0) };
        // Windows' own box turns grey when it is typed in; this one keeps the theme's colour.
        var typing = new SolidColorBrush(); box.Resources["TextControlBackgroundFocused"] = typing;
        Painted(box, (b, dark) => { b.BorderBrush = InkBrush(Ink.Line, dark); if (InkBrush(Ink.Card, dark) is SolidColorBrush card) typing.Color = card.Color; }); Accessible(box, "Search models, or say what you need");
        var glass = Sign("\uE721", 15, Ink.Muted); glass.HorizontalAlignment = HorizontalAlignment.Left; glass.Margin = new Thickness(18, 0, 0, 0); glass.IsHitTestVisible = false;
        var hint = Panel(Txt("Ctrl F", 11, Ink.Muted), new Thickness(7, 2, 7, 3), 5); hint.HorizontalAlignment = HorizontalAlignment.Right; hint.VerticalAlignment = VerticalAlignment.Center; hint.Margin = new Thickness(0, 0, 16, 0); hint.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(hint.Child, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        // While there is something in it: that Hugging Face is being asked, and a way to clear it.
        var ring = discoverBusy = Busy(); ring.Visibility = Visibility.Collapsed; var clear = new Button { Content = Sign("\uE711", 11, Ink.Muted), Style = Token("SubtleButtonStyle"), Width = 32, Height = 32, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(6) }; Accessible(clear, "Clear the search");
        clear.Click += (_, _) => { box.Text = ""; box.Focus(FocusState.Programmatic); }; var ends = Across(12, ring, clear); ends.HorizontalAlignment = HorizontalAlignment.Right; ends.Margin = new Thickness(0, 0, 9, 0);
        void Ends() { clear.Visibility = box.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed; hint.Visibility = box.Text.Length == 0 && box.FocusState == FocusState.Unfocused ? Visibility.Visible : Visibility.Collapsed; }
        box.GotFocus += (_, _) => hint.Visibility = Visibility.Collapsed; box.LostFocus += (_, _) => Ends(); box.TextChanged += (_, _) => Ends(); Ends();
        // The day's list answers while typing; Hugging Face is asked after a pause or with Enter.
        var wait = discoverWait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        wait.Tick += (_, _) => WindowWork.Run(() => { wait.Stop(); if (discoverAt.Step == DiscoverStep.Search && discoverFound == null && !discoverAsk.Empty) { AskHub(); ModelsChanged?.Invoke(); } });
        var before = 0;
        box.TextChanged += (_, _) =>
        {
            // Several letters at once are a paste: a pasted link opens its model.
            bool pasted = box.Text.Length > before + 1; before = box.Text.Length; if (!discoverTyping) return;
            wait.Stop(); if (pasted && Discover.Parse(box.Text).Repository.Length > 0) { StartSearch(true); return; }
            StartSearch(false);
            // Cleared, with a filter that stays, is a search too. One letter is one only when nothing on today's list has it.
            if (!discoverAsk.Empty && (box.Text.Trim().Length != 1 || SearchHits().Today.Length == 0)) wait.Start();
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { wait.Stop(); StartSearch(true); e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Escape && box.Text.Length > 0) { box.Text = ""; e.Handled = true; }
            if (e.Key == Windows.System.VirtualKey.Down && Controls(modelsBody).FirstOrDefault(c => AutomationProperties.GetItemStatus(c) == "Selected") is { } row) { row.Focus(FocusState.Keyboard); e.Handled = true; }
        };
        var search = new Grid(); search.Children.Add(box); search.Children.Add(glass); search.Children.Add(hint); search.Children.Add(ends); return search;
    }
    /// <summary>Puts words in the box without starting a search. TextChanged comes later, so the flag waits for it.</summary>
    void SetSearchText(string text)
    {
        if (discoverBox == null) DiscoverHead(); if (discoverBox!.Text == text) return;
        discoverTyping = false; discoverBox.Text = text; discoverWait?.Stop(); DispatcherQueue.Later(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => discoverTyping = true);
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
        FreshenHead(); if (discoverBusy != null) discoverBusy.Visibility = discoverAt.Step == DiscoverStep.Search && Searching ? Visibility.Visible : Visibility.Collapsed;
        return discoverAt.Step switch { DiscoverStep.Search => SearchPage(), DiscoverStep.Model => ModelPage(discoverAt.Id), DiscoverStep.Made => MadePage(discoverAt), _ => DayPage() };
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
    StackPanel FitLine(DiscoverFit fit, double size = 12, string build = "") => Across(8, Spot(fit.Line.Tone == SizeTone.Plain ? Ink.Bar : ToneInk(fit.Line.Tone), 7), Txt(build + fit.Line.Text, size, ToneInk(fit.Line.Tone), strong: true));
    /// <summary>How a model fits, in a card or a row. While Discover shows nothing else open, one that only fits then has the ring and what it is right now.</summary>
    StackPanel FitLine(DiscoverHit h, double size = 12, bool build = false)
    {
        string Named(DiscoverFit f) => build && f is { Wholly: true, Here.Length: 0, Checking: false, Variant: { } v } ? Discover.BuildName(v) + ", " : "";
        if (!Alone || h.Fit.Here.Length > 0 || !h.Fit.Wholly || OtherFit(h.Model) is not { } now) return FitLine(h.Fit, size, Named(h.Fit));
        return Across(8, Ring(8), Txt(Named(h.Fit) + h.Fit.Word.Text, size, strong: true), Txt(Named(now) + now.Word.Text.Replace(" context", "", StringComparison.Ordinal) + " right now", size, Ink.Muted));
    }
    /// <summary>A surface that is a button.</summary>
    Button Tile(UIElement content, string name, Action click, Thickness padding, bool chosen = false, Ink fill = Ink.Card, Ink line = Ink.Line, double radius = 12)
    {
        var tile = new Button { Content = content, Padding = padding, CornerRadius = new CornerRadius(radius), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        tile.Click += (_, _) => click(); Accessible(tile, name); AutomationProperties.SetItemStatus(tile, chosen ? "Selected" : "");
        return Painted(tile, (b, dark) => { b.Background = chosen ? InkBrush(Ink.Tint, dark) : InkBrush(fill, dark); b.BorderBrush = InkBrush(chosen ? Ink.Accent : line, dark); });
    }
    /// <summary>A row of a list on a card: no surface of its own until the pointer is on it.</summary>
    Button Row(UIElement content, string name, Action click, double height) { var row = RowButton(content, name, click, false, height, 8, 10); row.Margin = new Thickness(-10, 0, -10, 0); return row; }
    Button RoundChip(UIElement content, string name, Action click, bool on = false, object? about = null)
    {
        var chip = new Button { Tag = about, Content = content, Height = 32, MinHeight = 32, Padding = new Thickness(13, 0, 13, 0), CornerRadius = new CornerRadius(16) };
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
    /// <summary>The one button that gets a model, or opens it when it is here. Null when there is nothing to get. <paramref name="named"/>:
    /// beside the builds it says which one it gets.</summary>
    Button? GetOrUse(DiscoverModel m, DiscoverFit fit, bool main, double height = 34, bool named = false)
    {
        string name = Discover.Title(m.Id);
        if (fit.Here.Length > 0 && (fit.Variant is { } own && OnThisPc(own, ListedFiles()) is { } exact ? exact : FileHere(m)) is { } file)
        {
            var use = Bold(fit.Here == "In use" ? "Open it" : "Use this model", () => { cardPath = file.Path; OpenModels(ModelsView.Card); }, main, height); Accessible(use, use.Content + ". " + name); return use;
        }
        if (m.Build is not { } repo || fit.Variant is not { } v) return null;
        if (fit.Place == DiscoverPlace.NeedsAccess) { var access = Bold("Needs access", () => _ = HubCredentials(), main, height); Accessible(access, "Needs access. " + name); return access; }
        var job = JobFor(repo.Id, v); string build = Discover.BuildName(v), text = job == null ? (named ? $"Get {build}, " : "Get, ") + ModelsPage.Size(v.Bytes) : job.State == "Ready in library" ? "On this computer" : ModelsPage.QueueCell(job) ?? "Downloading";
        var get = Bold(text, async () => { if (!DownloadsReady()) await Notice("Download", downloadsProblem ?? "Downloads aren’t available."); else GetModel(repo, v); }, main && job == null, height, job == null ? "\uE896" : "");
        get.IsEnabled = job == null; Accessible(get, $"{text}. {name} {build}"); return get;
    }
    string AboutLine(DiscoverModel m, bool licence = false, bool released = false)
    {
        string age = Discover.Age(m.Created, DateTimeOffset.UtcNow);
        return string.Join(", ", new[] { MakerName(m.Maker), Discover.WeightBeside(m), age.Length == 0 ? "" : released ? "released " + age : age, licence ? Discover.Licence(m.License) : "" }.Where(x => x.Length > 0));
    }
    static string Made(DiscoverModel m, bool tunes) => string.Join(", ", new[] { m.Builds > 0 ? $"{m.Builds:N0} {(m.Builds == 1 ? "build" : "builds")}" : "", tunes && m.FineTunes > 0 ? $"{m.FineTunes:N0} {(m.FineTunes == 1 ? "fine-tune" : "fine-tunes")}" : "" }.Where(x => x.Length > 0));
    void OpenModelOf(DiscoverModel m) => GoTo(new(DiscoverStep.Model, m.Id));

    // ---- the page of the day -------------------------------------------------------------------------------------------------

    FrameworkElement DayPage()
    {
        var page = Down(22); var quick = new WrapRow { Spacing = 8, LineSpacing = 8 };
        foreach (var (label, ask) in Discover.Quick) quick.Children.Add(RoundChip(Txt(label, 13), label, () => { discoverKeep = ask; SetSearchText(""); StartSearch(true); }));
        page.Children.Add(quick); quick.Margin = new Thickness(0, -6, 0, 0); if (AloneLine() is { } alone) page.Children.Add(alone);
        if (discoverDay == null && discoverArriving is { Models.Length: > 0 } coming) return Arriving(page, coming.Models, coming.Total);
        if (discoverDay is not { } day)
        {
            if (discoverProblem.Length > 0 && !discoverReading)
            {
                var again = Bold("Try again", () => ReadDay(true), true); var files = Bold("Files", () => OpenModels(ModelsView.Files));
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
            page.Children.Add(TrendRow("One card per model. Copies and builds are grouped inside.", more, trending.Select(h => (FrameworkElement)TrendCard(h, Name(h))).ToArray()));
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
    StackPanel TrendRow(string says, UIElement right, FrameworkElement[] cards) => Down(10, Columns("auto * auto", 12, Section("Trending this week"), Txt(DiscoverRoom == 0 ? "" : says, 13, Ink.Muted), right), Even(DiscoverRoom == 2 ? 4 : DiscoverRoom == 1 ? 2 : 1, 14, cards));
    /// <summary>What everything here is about while Discover shows nothing else open, and the way back.</summary>
    Grid? AloneLine()
    {
        if (!Alone) return null; var back = Link("Show right now", () => { discoverAlone = false; ModelsChanged?.Invoke(); }, 13); back.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        string apps = LeastUsed.AppsLine(PcNow().Room, PcOpen()?.Room);
        return Columns("auto auto * auto", 9, Ring(), Txt("Showing what fits with nothing else open.", 13, strong: true), Txt(DiscoverRoom == 0 ? "" : apps.TrimEnd('.') + " right now.", 13, Ink.Muted), back);
    }
    /// <summary>The first list of the day while it is read: the models that are there, and quiet cards for those that aren't yet.</summary>
    StackPanel Arriving(StackPanel page, DiscoverModel[] models, int total)
    {
        var said = Txt($"Reading today’s list, {models.Length} of {total} models", 13, Ink.Muted); AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        page.Children.Add(Columns("auto auto *", 13, Busy(), said, Meter(total > 0 ? models.Length / (double)total : 0, Ink.Accent, 4)));
        var day = new DiscoverDay(DateTimeOffset.UtcNow, models, [], "", ""); var all = models.Select(HitOf).ToArray(); var titles = Discover.Titles(all.Select(h => h.Model.Id)); string Name(DiscoverHit h) => titles[h.Model.Id];
        // The order may still change until all are there, so the spotlight stays on its model.
        var spotlight = Discover.Spotlight(all); page.Children.Add(spotlight.Length > 0 ? Spotlight(spotlight, all, day, Name) : QuietSpotlight());
        var cards = Discover.Trending(all, 4).Select(h => (FrameworkElement)TrendCard(h, Name(h))).ToList(); while (cards.Count < Math.Min(4, total)) cards.Add(QuietCard());
        page.Children.Add(TrendRow("One card per model. Copies and builds are grouped inside.", new Grid(), [.. cards])); return page;
    }
    Border QuietCard() => Panel(Down(14, Columns("auto *", 11, Quiet(38, 38, 8), Down(8, Quiet(110), Quiet(74, 10, 5))), Down(8, Quiet(double.NaN), Quiet(double.NaN), Quiet(140)), Down(12, Quiet(86), Quiet(130, 10, 5))), new Thickness(16, 16, 16, 18));
    Border QuietSpotlight() => Panel(Down(16, Quiet(170), Columns("auto *", 15, Quiet(52, 52, 10), Down(10, Quiet(280, 24, 7), Quiet(160))), Down(9, Quiet(520), Quiet(420)), Quiet(240), Across(10, Quiet(134, 36, 6), Quiet(104, 36, 6))), new Thickness(28, 26, 28, 28));
    /// <summary>Every model of the day, most trending first, in the search's list.</summary>
    void ShowAllTrending()
    {
        discoverSearch?.Cancel(); discoverSearch = null; discoverAsk = new(); discoverOrder = DiscoverOrder.Trending; discoverFound = []; discoverChosen = ""; discoverSearchProblem = "";
        discoverBack.Clear(); discoverBack.Push((new(DiscoverStep.Home), modelsScroll?.VerticalOffset ?? 0)); Enter(new(DiscoverStep.Search), 0);
    }
    /// <summary>The page's shape until the first model is there.</summary>
    FrameworkElement Waiting()
    {
        var said = Txt("Reading today’s list on Hugging Face", 13, Ink.Muted); AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        return Down(22, Columns("auto auto *", 13, Busy(), said, Meter(0, Ink.Accent, 4)), QuietSpotlight(), TrendRow("One card per model. Copies and builds are grouped inside.", new Grid(), Enumerable.Range(0, 4).Select(_ => (FrameworkElement)QuietCard()).ToArray()));
    }
    Border Spotlight(DiscoverHit[] shown, DiscoverHit[] all, DiscoverDay day, Func<DiscoverHit, string> name)
    {
        int at0 = Math.Max(0, Array.FindIndex(shown, x => x.Model.Id == discoverSpotlight)); var h = shown[at0]; var m = h.Model; discoverSpotlight = m.Id; bool wide = DiscoverRoom == 2;
        var about = Down(2, Display(name(h), wide ? 30 : 24), Txt(AboutLine(m, released: true), 13, Ink.Muted)); AutomationProperties.SetHeadingLevel(about.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level2);
        var facts = Down(7, h.Fit.Checking ? Across(10, Busy(), Txt("Checking how it fits this computer…", 13, Ink.Muted)) : FitLine(h, 13, true)); foreach (var fact in Discover.Facts(h, day, all)) facts.Children.Add(Columns("auto *", 11, Sign("\uE73E", 13, Ink.Good), Prose(fact)));
        var buttons = new WrapRow { Spacing = 10, LineSpacing = 8 }; if (GetOrUse(m, h.Fit, true, 36) is { } get) buttons.Children.Add(get);
        buttons.Children.Add(Bold("See details", () => OpenModelOf(m), height: 36));
        var words = Down(15, Txt("Trending now, and it fits", 13, Ink.Accent, strong: true), Columns("auto *", 15, Logo(m.Maker, wide ? 52 : 44), about)); if (m.Words.Length > 0) { var said = Prose(m.Words, 14, 3); said.MaxWidth = 580; said.HorizontalAlignment = HorizontalAlignment.Left; words.Children.Add(said); }
        words.Children.Add(facts); words.Children.Add(buttons);
        var dots = Across(3); dots.HorizontalAlignment = HorizontalAlignment.Center;
        for (int i = 0; i < shown.Length && shown.Length > 1; i++)
        {
            int at = i; bool on = i == at0; var dot = new Button { Content = Painted(new Border { Width = on ? 18 : 7, Height = 7, CornerRadius = new CornerRadius(3.5) }, (b, dark) => b.Background = InkBrush(on ? Ink.Accent : Ink.Bar, dark)), Style = Token("SubtleButtonStyle"), Padding = new Thickness(5, 8, 5, 8), MinHeight = 0, MinWidth = 0 };
            dot.Click += (_, _) => { discoverSpotlight = shown[at].Model.Id; ModelsChanged?.Invoke(); }; Accessible(dot, $"{name(shown[i])}, {i + 1} of {shown.Length}"); AutomationProperties.SetItemStatus(dot, on ? "Selected" : ""); dots.Children.Add(dot);
        }
        string acts = m.Id + "|" + h.Fit.Variant?.Name;
        if (!wide) { words.Children.Add(dots); dots.HorizontalAlignment = HorizontalAlignment.Left; var narrow = Panel(words, new Thickness(24, 20, 24, 18)); narrow.Tag = acts; return narrow; }
        // The words' room holds the longest of them, so the dots never move the page.
        var right = new Grid { Width = 300 }; var bear = Pose(PoseChooseModel, 280, "choosing a model"); bear.VerticalAlignment = VerticalAlignment.Center; bear.Margin = new Thickness(0, 0, 0, 26); right.Children.Add(bear); dots.VerticalAlignment = VerticalAlignment.Bottom; right.Children.Add(dots);
        var layout = Columns("* auto", 24, words, right); right.VerticalAlignment = VerticalAlignment.Stretch; layout.MinHeight = 292; var box = Panel(layout, new Thickness(28, 26, 28, 20)); box.Tag = acts; return box;
    }
    Button TrendCard(DiscoverHit h, string name)
    {
        var m = h.Model; string age = Discover.Age(m.Created, DateTimeOffset.UtcNow); var title = Down(1, Txt(name, 14, strong: true), Txt(MakerName(m.Maker) + (age.Length > 0 ? ", " + age : ""), 12, Ink.Muted)); ToolTipService.SetToolTip(title, name);
        var words = Prose(m.Words, 13, 3); words.Margin = new Thickness(0, 12, 0, 14); string made = Made(m, false);
        var content = new Grid(); foreach (var height in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto }) content.RowDefinitions.Add(new() { Height = height });
        var foot = Down(9, FitLine(h), Txt(Discover.Count(m.Downloads) + " downloads" + (made.Length > 0 ? ", " + made : ""), 12, Ink.Muted)); var top = Columns("auto *", 11, Logo(m.Maker, 38), title);
        Grid.SetRow(words, 1); Grid.SetRow(foot, 2); content.Children.Add(top); content.Children.Add(words); content.Children.Add(foot);
        var card = Tile(content, $"{name} by {MakerName(m.Maker)}. {h.Fit.Line.Text}", () => OpenModelOf(m), new Thickness(16, 15, 16, 15)); card.Tag = m.Id; return card;
    }
    Border CodingCard(DiscoverHit[] hits, DiscoverDay day, Func<DiscoverHit, string> name)
    {
        string score = Discover.ScoreName(Discover.Score(hits[0].Model, day.CodingKey)!, day); double most = hits.Max(h => Discover.Score(h.Model, day.CodingKey)!.Value) is > 1 and <= 100 ? 100 : hits.Max(h => Discover.Score(h.Model, day.CodingKey)!.Value);
        var list = Down(0); bool wide = DiscoverRoom > 0;
        foreach (var h in hits)
        {
            double own = Discover.Score(h.Model, day.CodingKey)!.Value; var number = Txt(Discover.ScoreText(own), 13, strong: true); number.HorizontalAlignment = HorizontalAlignment.Right; var fit = Right(Txt(h.Fit.Checking ? h.Fit.Word.Text : h.Fit.Room is { } room ? ContextSizes.Label(room) + " context" : "", 12, Ink.Muted));
            var row = wide ? Columns("auto 5* 8* 40 90", 12, Logo(h.Model.Maker, 28), Txt(name(h), 13, strong: true), Meter(own / most, Ink.Accent, 11), number, fit) : Columns("auto * auto", 12, Logo(h.Model.Maker, 28), Txt(name(h), 13, strong: true), number);
            list.Children.Add(Row(row, $"{name(h)}. {score} {Discover.ScoreText(own)}. {h.Fit.Line.Text}", () => OpenModelOf(h.Model), 40));
        }
        return Panel(Down(12, Columns("* auto", 12, Section("Best at coding that fits here"), Txt(score + " score", 12, Ink.Muted)), list, Prose("Scores come from each maker, for the full-size model. Smaller builds can score lower.", 12, ink: Ink.Muted)), new Thickness(22, 19, 22, 18));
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
        var page = Down(20); var now = DateTimeOffset.UtcNow; var (today, more, close) = SearchHits(); bool asking = Searching, failed = !asking && discoverSearchProblem.Length > 0, listing = discoverAsk.Empty;
        // What Mason read, and the order
        var read = new WrapRow { Spacing = 8, LineSpacing = 8 }; var chips = Discover.Chips(discoverAsk, MakerName(discoverAsk.Maker));
        foreach (var (label, without) in chips)
            read.Children.Add(RoundChip(Across(8, Txt(label, 13, strong: true), Sign("\uE711", 9, Ink.Muted)), "Remove " + label, () => Without(without), true, without));
        var order = DiscoverOrders.First(o => o.Order == discoverOrder); var sort = RoundChip(Across(8, Txt(order.Name, 13, strong: true), Sign("\uE70D", 10, Ink.Muted)), "Sorted by " + order.Name, () => { });
        sort.Click += (_, _) => OptionMenu(DiscoverOrders.Select(o => (o.Name, o.Hint)).ToArray(), Array.IndexOf(DiscoverOrders, order), at => { discoverOrder = DiscoverOrders[at].Order; discoverChosen = ""; ModelsChanged?.Invoke(); }, 270).ShowAt(sort);
        var top = Top(Columns("* auto", 12, read, Across(8, Txt(DiscoverRoom == 0 ? "" : "Sorted by", 13, Ink.Muted), sort))); top.Margin = new Thickness(0, -6, 0, 0); page.Children.Add(top); if (AloneLine() is { } alone) page.Children.Add(alone);
        if (today.Length + more.Length + close.Length == 0 && !asking && !failed) { NothingFound(page, chips); return page; }

        DiscoverHit[] all = [.. today, .. more, .. close]; var titles = Discover.Titles(all.Select(h => h.Model.Id)); bool preview = DiscoverRoom == 2 && all.Length > 0;
        var chosen = all.FirstOrDefault(h => h.Model.Id == discoverChosen) ?? all.FirstOrDefault(); var list = Down(4);
        void Rows(DiscoverHit[] hits) { foreach (var h in hits) list.Children.Add(ResultRow(h, titles[h.Model.Id], preview && h.Model.Id == chosen?.Model.Id, preview)); }
        void Head(string text, UIElement says) { var head = Across(10, Txt(text, 13, strong: true), says); head.Margin = new Thickness(14, list.Children.Count == 0 ? 0 : 20, 0, 6); list.Children.Add(head); }
        TextBlock Count(int n) { var says = Txt(n == 1 ? "1 model" : n + " models", 13, Ink.Muted); AutomationProperties.SetLiveSetting(says, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite); return says; }
        if (today.Length > 0) { Head("On today’s list", Count(today.Length)); Rows(today); }
        // Hugging Face's answer comes under it: nothing above moves.
        if (asking) { Head("More on Hugging Face", Across(9, Busy(12), Txt("Searching…", 13, Ink.Muted))); foreach (var (a, b, c) in new[] { (147, 380, 120), (120, 346, 120), (164, 363, 120) }) list.Children.Add(Padded(Columns("auto * auto", 13, Quiet(40, 40, 8), Down(9, Quiet(a), Quiet(b, 11, 5), Quiet(c, 10, 5)), Quiet(64)), 14, 12)); }
        else if (failed)
        {
            Head("More on Hugging Face", new Grid()); var again = Bold("Try again", () => { discoverSearchProblem = ""; AskHub(); ModelsChanged?.Invoke(); }, false, 32, "\uE72C"); Accessible(again, "Search Hugging Face again");
            list.Children.Add(Notice2(discoverSearchProblem.TrimEnd('.'), today.Length > 0 ? "There may be more models with this name. The ones above are from today’s list." : "Mason couldn’t look any further than today’s list.", again, Ink.Card));
        }
        else if (more.Length > 0) { Head("More on Hugging Face", Count(more.Length)); Rows(more); }
        if (close.Length > 0 && !asking)
        {
            if (today.Length + more.Length == 0 && !failed) list.Children.Add(Padded(Prose("Nothing matches all of that. These come close.", 13, ink: Ink.Muted), 14, 6));
            Head("Close to what you asked", new Grid()); Rows(close);
        }
        if (preview && chosen != null) LearnPreview(chosen.Model);
        page.Children.Add(preview && chosen != null ? Top(Columns("* 500", 20, list, Preview(chosen, titles[chosen.Model.Id]))) : list);
        return page;
    }
    void Without(DiscoverAsk ask) { discoverKeep = ask with { Name = "", Repository = "" }; SetSearchText(ask.Name); StartSearch(true); }
    /// <summary>The builds of the model beside the list, once it has stood there for a moment: typing goes past many.</summary>
    async void LearnPreview(DiscoverModel m)
    {
        if (discoverPreviewed == m.Id) return; discoverPreviewed = m.Id; await Task.Delay(800);
        if (discoverPreviewed == m.Id && discoverAt.Step == DiscoverStep.Search && !m.Unread) await LearnShapes([m], 1, discoverClosing.Token, true);
    }
    string discoverPreviewed = "";
    /// <summary>Only said after an answer (docs/design/model-pages.md §3), with ways on.</summary>
    void NothingFound(StackPanel page, (string Label, DiscoverAsk Without)[] chips)
    {
        bool name = discoverAsk.Name.Length > 0 || discoverAsk.Repository.Length > 0; string asked = discoverAsk.Repository.Length > 0 ? discoverAsk.Repository : discoverAsk.Name;
        var acts = new WrapRow { Spacing = 10, LineSpacing = 8 }; acts.Children.Add(Bold("Clear the search", () => { discoverKeep = new(); SetSearchText(""); StartSearch(true); }, height: 32));
        if (name && chips.Length == 1) { var without = Bold($"Search without “{chips[0].Label}”", () => Without(chips[0].Without), height: 32); without.Tag = chips[0].Without; acts.Children.Add(without); }
        else if (name && chips.Length > 1) acts.Children.Add(Bold("Search without the filters", () => Without(new() { Name = discoverAsk.Name }), height: 32));
        var words = Down(8, Section(name ? $"No model is called “{asked}”" : "No model has all of that", 20), Prose(name ? "Mason searched today’s list and all of Hugging Face. Check the spelling, or search with fewer words." : "Mason looked at today’s list and what is trending on Hugging Face.", 13, ink: Ink.Muted), acts);
        AutomationProperties.SetLiveSetting(words.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite); acts.Margin = new Thickness(0, 6, 0, 0); words.VerticalAlignment = VerticalAlignment.Center;
        page.Children.Add(Panel(DiscoverRoom == 0 ? words : Columns("auto *", 28, Pose(PoseReading, 148, "looking for it"), words), new Thickness(28, 26, 28, 26)));
        if (KnownDay() is not { } day) return; var trending = Discover.Trending(DayHits(), 4); var titles = Discover.Titles(day.Models.Select(m => m.Id));
        if (trending.Length > 0) page.Children.Add(TrendRow("While you’re here", new Grid(), trending.Select(h => (FrameworkElement)TrendCard(h, titles[h.Model.Id])).ToArray()));
    }
    Button ResultRow(DiscoverHit h, string name, bool chosen, bool preview)
    {
        var m = h.Model; string words = m.Words.Length > 0 ? m.Words : Discover.Sentence(Discover.CanDo(m)); var line = Txt(words, 13);
        var about = Down(2, Columns("auto *", 9, Txt(name, 14, strong: true), Txt(MakerName(m.Maker), 12, Ink.Muted)), line, Txt(Made(m, true), 12, Ink.Muted));
        ((FrameworkElement)((Grid)about.Children[0]).Children[0]).MaxWidth = Math.Max(120, (preview ? DiscoverWidth - 522 : DiscoverWidth) - 300);
        var fit = h.Miss.Length > 0 ? Across(8, Spot(Ink.Warn, 7), Txt(h.Miss, 12, Ink.Warn, strong: true)) : FitLine(h); fit.HorizontalAlignment = HorizontalAlignment.Right; if (h.Miss.Length > 0) { ((FrameworkElement)fit.Children[1]).MaxWidth = 200; ToolTipService.SetToolTip(fit, h.Miss); }
        var right = Down(3, Right(Txt(h.Fit.Variant is { } v ? ModelsPage.Size(v.Bytes) : "", 13, strong: true)), fit); right.VerticalAlignment = VerticalAlignment.Top;
        var row = Tile(Columns("auto * auto", 13, Logo(m.Maker, 40), about, right), $"{name} by {MakerName(m.Maker)}. {(h.Miss.Length > 0 ? h.Miss : h.Fit.Line.Text)}. {words}", () => { if (preview && !chosen) { discoverChosen = m.Id; ModelsChanged?.Invoke(); } else OpenModelOf(m); }, new Thickness(14, 11, 14, 11), chosen, Ink.Paper, Ink.Paper);
        foreach (FrameworkElement cell in ((Grid)row.Content).Children) cell.VerticalAlignment = VerticalAlignment.Top;
        row.Tag = m.Id; return row;
    }
    Border Preview(DiscoverHit h, string name)
    {
        var m = WithFilesHere(h.Model); var body = Down(16); var title = Down(2, Display(name, 20), Txt(AboutLine(m with { Created = null }, true), 13, Ink.Muted)); ToolTipService.SetToolTip(title, name); var fit = PickedFit(m, discoverAsk);
        body.Children.Add(Columns("auto *", 13, Logo(m.Maker, 46), title)); if (Abilities(m) is { } can) body.Children.Add(can);
        body.Children.Add(Painted(new Border { Height = 1 }, (b, dark) => b.Background = InkBrush(Ink.Line, dark)));
        var buttons = new WrapRow { Spacing = 10, LineSpacing = 8 }; var see = Bold("See details", () => OpenModelOf(m), height: 36);
        if (m.Unread) body.Children.Add(ReadingModel(m.Id) ? BuildsReading(m.Id, 34) : BuildsUnread(m.Id));
        else if (fit.Variant == null) body.Children.Add(Down(4, Section("No build to run yet"), Prose("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", 13, ink: Ink.Muted)));
        else
        {
            int count = Discover.Runnable(m.Build).Length; var all = StrongLink($"All {count} builds", () => { discoverAllBuilds.Add(m.Id); OpenModelOf(m); }); all.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            var list = BuildList(m, fit.Variant, false, 34, v => PickBuild(m, v), BuildsIn.Narrow); list.Margin = new Thickness(-12, 0, -12, 0);
            body.Children.Add(FitWords(m, fit, false)); body.Children.Add(Down(8, Columns("* auto", 12, Heading2("Choose a build"), all), list));
            if (GetPart(m, fit, 36) is { } get) { if (get is Button one) { one.HorizontalAlignment = HorizontalAlignment.Left; buttons.Children.Add(one); } else body.Children.Add(get); }
        }
        if (h.Miss.Length > 0) body.Children.Add(Down(4, Heading2("Why it’s only close"), Prose(h.Miss + ".")));
        buttons.Children.Add(see); body.Children.Add(buttons); var box = Panel(body, new Thickness(24, 20, 24, 20)); box.Tag = m.Id; return box;
    }
}
