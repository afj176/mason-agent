using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Mason.Code;

namespace Mason;

/// <summary>One model on Discover and what was made from it (docs/design/discover.md, sections 8 and 9).</summary>
public sealed partial class MainWindow
{
    /// <summary>The fit of the build that was picked for a model, or of the one Mason chose.</summary>
    DiscoverFit PickedFit(DiscoverModel m, DiscoverAsk? ask = null) => discoverPicked.TryGetValue(m.Id, out var name) && m.Build?.Variants.FirstOrDefault(v => v.Name == name) is { } picked ? FitHere(m, picked) : FitHere(m, null, ask);
    FrameworkElement? Abilities(DiscoverModel m)
    {
        var can = Discover.CanDo(m); if (can.Length == 0) return null; var row = new WrapRow { Spacing = 16, LineSpacing = 4 };
        foreach (var text in can) row.Children.Add(Across(7, Sign("\uE73E", 12, Ink.Good), Txt(text, 13, Ink.Muted))); return row;
    }

    // ---- choosing a build (docs/design/model-pages.md, section 1) ----------------------------------------------------

    /// <summary>A quiet bar in the place of words that are still being read.</summary>
    Border Quiet(double width, double height = 12, double radius = 6) => Painted(new Border { Width = width, Height = height, CornerRadius = new CornerRadius(radius), HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center }, (b, dark) => b.Background = InkBrush(Ink.Track, dark));
    ProgressRing Busy(double size = 14) => new() { Width = size, Height = size, MinWidth = 0, MinHeight = 0, IsActive = true, VerticalAlignment = VerticalAlignment.Center };
    /// <summary>The hollow ring that marks everything about "nothing else open".</summary>
    Microsoft.UI.Xaml.Shapes.Ellipse Ring(double size = 9) => Painted(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = size, Height = size, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center }, (e, dark) => e.Stroke = InkBrush(Ink.Accent, dark));
    Grid RoundMark(bool on)
    {
        var mark = new Grid { Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center };
        mark.Children.Add(Painted(new Microsoft.UI.Xaml.Shapes.Ellipse { StrokeThickness = 1 }, (e, dark) => { e.Stroke = InkBrush(on ? Ink.Accent : Ink.Muted, dark); e.Fill = InkBrush(on ? Ink.Card : Ink.Segment, dark); }));
        if (on) mark.Children.Add(Painted(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 9, Height = 9 }, (e, dark) => e.Fill = InkBrush(Ink.Accent, dark)));
        return mark;
    }
    const string OneFit = "18 90 78 60 * auto", TwoFits = "18 74 100 62 84 *", NarrowFit = "18 74 100 56 *";
    /// <param name="narrow">What is here stands where the tag would, for lack of a place at the end. So it does with two columns.</param>
    Button BuildLine(BuildRow row, DiscoverFit fit, DiscoverFit? open, bool chosen, double height, Action pick, bool narrow)
    {
        string name = Discover.BuildName(row.Variant), size = ModelsPage.Size(fit.Bytes), tag = row.Tag.Length > 0 || open == null && !narrow ? row.Tag : fit.Here;
        TextBlock Word(DiscoverFit f) => Txt(f.Word.Text, 13, f.Word.Tone is SizeTone.Plain or SizeTone.Good ? f.Checking ? Ink.Muted : Ink.Text : ToneInk(f.Word.Tone));
        FrameworkElement[] parts = [RoundMark(chosen), Txt(name, 13, strong: true, mono: true), Txt(tag, 12, tag is BuildRow.BestFit or BuildRow.BestNow || tag == fit.Here && tag.Length > 0 ? Ink.Good : tag == BuildRow.BestAlone ? Ink.Accent : Ink.Muted, strong: true),
            Right(Txt(size, 13)), Word(fit)]; if (!narrow) parts = [.. parts, open == null ? Txt(fit.Here, 13, Ink.Good) : Word(open)];
        var content = Columns(narrow ? NarrowFit : open == null ? OneFit : TwoFits, narrow ? 10 : open == null ? 14 : 12, parts);
        var line = new Button { Content = content, Height = height, MinHeight = height, Padding = new Thickness(12, 0, 12, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
        line.Click += (_, _) => pick(); ToolTipService.SetToolTip(line, row.Variant.Name); AutomationProperties.SetItemStatus(line, chosen ? "Selected" : "");
        Accessible(line, string.Join(". ", new[] { name, row.Tag, size, fit.Word.Text, open == null ? "" : "With nothing else open: " + open.Word.Text, fit.Here }.Where(x => x.Length > 0)));
        return Painted(line, (b, dark) => { b.Background = chosen ? InkBrush(Ink.Tint, dark) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); b.BorderBrush = chosen ? InkBrush(Ink.Accent, dark) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); });
    }
    /// <summary>The builds of a model, the same list on its page, beside the search and on the card. <paramref name="onlyNow"/>: the card is
    /// about loading now.</summary>
    StackPanel BuildList(DiscoverModel m, HubVariant? chosen, bool all, double height, Action<HubVariant> pick, BuildsIn place)
    {
        var builds = Discover.Runnable(m.Build); var files = ListedFiles(); bool narrow = place == BuildsIn.Narrow, shown = narrow && Alone; var now = FitHere(m, best: true, alone: shown); var open = place != BuildsIn.Page || PcOpen() == null ? null : FitHere(m, best: true, alone: true);
        BuildRow[] Rows(HubVariant? alone) => Discover.Rows(builds, now.Variant, now.Wholly, alone, v => v.Name == chosen?.Name || OnThisPc(v, files) != null, all);
        var rows = Rows(open?.Variant); bool two = open != null && rows.Any(r => FitHere(m, r.Variant, alone: false).Differs(FitHere(m, r.Variant, alone: true))); if (!two) rows = Rows(null);
        var list = Down(height > 40 ? 0 : 2);
        if (two)
        {
            var heads = Columns(TwoFits, 12, new Grid(), new Grid(), new Grid(), new Grid(), Txt("Right now", 12, Ink.Muted), Across(7, Ring(), Txt("Nothing else open", 12, Ink.Muted))); heads.Margin = new Thickness(13, 0, 13, 0); heads.Height = 22; list.Children.Add(heads);
        }
        foreach (var row in rows) list.Children.Add(BuildLine(row, FitHere(m, row.Variant, alone: shown), two ? FitHere(m, row.Variant, alone: true) : null, row.Variant.Name == chosen?.Name, height, () => pick(row.Variant), narrow));
        return list;
    }
    void PickBuild(DiscoverModel m, HubVariant v) { discoverPicked[m.Id] = v.Name; ModelsChanged?.Invoke(); }

    /// <summary>The five quiet rows while the builds are read, and what is said when they couldn't be.</summary>
    StackPanel BuildsReading(string id, double height)
    {
        var list = Down(0); foreach (var (name, i) in new double[] { 66, 72, 50, 60, 44 }.Select((w, i) => (w, i))) { var row = Columns(OneFit, 14, Quiet(17, 17, 5), Quiet(name), Quiet(52), Quiet(54), Quiet(96), new Grid()); row.Height = height; row.Margin = new Thickness(13, 0, 13, 0); list.Children.Add(row); }
        var said = Txt("Reading the builds on Hugging Face." + (ReadingSlowly(id) ? " This is slower than usual, Mason keeps going." : ""), 13, Ink.Muted); AutomationProperties.SetLiveSetting(said, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var foot = Across(11, Busy(), said); foot.Margin = new Thickness(13, 10, 13, 4); list.Children.Add(foot); return list;
    }
    StackPanel BuildsUnread(string id, bool page = true)
    {
        var again = Bold("Try again", () => ReadModel(id), true, glyph: "\uE72C"); Accessible(again, "Try to read the builds again");
        var box = Notice2("Mason couldn’t read the builds", "Hugging Face didn’t answer. There are probably builds, Mason just hasn’t seen them yet.", again, Ink.Paper);
        return page ? Down(14, box, Txt("Mason also tries again by itself the next time you open this page.", 12, Ink.Muted)) : Down(14, box);
    }
    /// <summary>What went wrong, in the page's own colours: an amber mark, two lines and the button that helps.</summary>
    Border Notice2(string title, string text, FrameworkElement act, Ink fill)
    {
        var words = Down(2, Txt(title, 13, strong: true), Prose(text, 13, ink: Ink.Muted)); words.VerticalAlignment = VerticalAlignment.Center; AutomationProperties.SetLiveSetting(words.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var box = Panel(Columns("auto * auto", 14, Sign("\uE7BA", 17, Ink.Warn), words, act), new Thickness(18, 15, 18, 16), 12, Ink.Line, fill); box.Tag = title; return box;
    }
    /// <param name="id">What the page was opened with: also a repository of builds, which is then the one to read again.</param>
    Border BuildsCard(DiscoverModel m, DiscoverFit fit, string id)
    {
        var hint = Txt(DiscoverRoom == 0 ? "" : "Bigger files give sharper answers", 13, Ink.Muted); var body = Down(12, Columns("* auto", 12, Section("Choose a build"), hint));
        if (m.Unread) { body.Children.Add(ReadingModel(id) ? BuildsReading(id, 44) : BuildsUnread(id)); return Panel(body, ReadingModel(id) ? new Thickness(14, 20, 14, 14) : new Thickness(24, 20, 24, 20)); }
        if (fit.Variant == null) return Panel(Down(8, Section("No build to run yet"), Prose("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", 13, ink: Ink.Muted)), new Thickness(24, 20, 24, 20));
        bool all = discoverAllBuilds.Contains(m.Id); var list = BuildList(m, fit.Variant, all, 44, v => PickBuild(m, v), BuildsNarrow ? BuildsIn.Narrow : BuildsIn.Page); int count = Discover.Runnable(m.Build).Length, shown = list.Children.OfType<Button>().Count();
        var known = Reader().Known(m, fit.Variant); var from = Txt(m.Build is { Id.Length: 0 } ? "" : Discover.HowKnown(MakerName(m.BuildMaker), known, fit.Checking), 12, Ink.Muted);
        var more = shown < count || all && count > 5 ? StrongLink(all ? "Show fewer" : $"Show all {count} builds", () => { if (!discoverAllBuilds.Remove(m.Id)) discoverAllBuilds.Add(m.Id); ModelsChanged?.Invoke(); }) : null;
        if (DiscoverRoom == 0) from.TextWrapping = TextWrapping.WrapWholeWords; else from.HorizontalAlignment = HorizontalAlignment.Right;
        FrameworkElement foot = more == null ? from : DiscoverRoom == 0 ? Down(8, more, from) : Columns("auto *", 16, more, from); foot.Margin = new Thickness(12, 2, 0, 0); if (more != null) more.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(list); body.Children.Add(foot); return Panel(body, new Thickness(14, 20, 14, 16));
    }

    // ---- how the chosen build does here --------------------------------------------------------------------------------

    /// <summary>What fits: the card's own words, bar and rules, then what it would be in the other of the two rooms.</summary>
    StackPanel FitWords(DiscoverModel m, DiscoverFit fit, bool whole)
    {
        var block = Down(whole ? 14 : 10); var best = FitHere(m, best: true); bool own = fit.Variant?.Name == best.Variant?.Name; var profile = fit.Variant is { } v ? Reader().Known(m, v) : null;
        var other = OtherFit(m, own ? null : fit.Variant, own); string Called(string label) => other == null ? label : ModelsCard.When(label, Alone); var room = PcShown().Room;
        if (fit.Checking) { block.Children.Add(FitReading(whole)); return block; }
        if (fit.Place == DiscoverPlace.NeedsEngine) block.Children.Add(Prose("Your llama.cpp doesn’t know this model yet. Update it on the Engine page.", 13, ink: Ink.Warn));
        if (profile == null || ModelsCard.TotalGiB(room) <= 0)
            // Until the file's header is read, only what its size says.
        {
            var sized = Down(4); if (Discover.LabelOf(fit, own) is { Length: > 0 } says) sized.Children.Add(Txt(own ? Called(says) : says, 13, own && fit.Place == DiscoverPlace.TooBig ? Ink.Bad : Ink.Accent, strong: true));
            foreach (var part in new FrameworkElement[] { Section(fit.Line.Text, whole ? 34 : 26), Prose(m.Build is { Gated: true } && hubToken.Length == 0 ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", 13, ink: Ink.Muted) }) sized.Children.Add(part);
            block.Children.Add(sized);
        }
        else
        {
            var tiles = ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, new(0, true, new())), room, _ => null, systemFreeGiB: room!.SystemFreeGiB);
            int tokens = fit.Room ?? ModelsCard.Best(tiles, null).Tokens; var placed = ModelsCard.Place(profile, room, tokens, systemFreeGiB: room.SystemFreeGiB); var setup = placed.Setup; var view = ModelsCard.View(profile, room, setup);
            bool shared = setup.Gpu && ModelsCard.Shared(room), tooBig = placed.TooBig; string chip = ModelsCard.CardName(room); double total = setup.Gpu ? ModelsCard.TotalGiB(room) : room.SystemTotalGiB ?? 0;
            var (needs, free, risk) = ModelsCard.TooBigLines(view.WholeGiB ?? 0, ModelsCard.FreeForModel(room));
            string label = tooBig ? Called(ModelsCard.TooBigForComputer) : own ? Called(ModelsCard.LabelText(ModelsCard.LabelOf(tiles.FirstOrDefault(t => t.Tokens == tokens) ?? tiles[0]))) : "Your choice";
            var head = Down(whole ? 4 : 2, Txt(label, 13, tooBig ? Ink.Bad : Ink.Accent, strong: true), Section(tooBig ? needs : ContextSizes.Label(tokens) + " context", whole ? 38 : 28));
            var placement = ModelsCard.PlacementLine(setup, chip, view.SystemGiB, profile.Blocks, view.Known, false, shared, placed.PackOnly, ModelsCard.NoGraphics(room)); var memory = ModelsCard.MemoryLine(setup, view.NeedGiB, total, view.FreeGiB, view.AtLeast, shared, ModelsCard.InAll(view));
            if (tooBig) head.Children.Add(Down(6, SizeLine((free, SizeTone.Warn)), SizeLine((risk, SizeTone.Warn))));
            else if (whole) { var lines = Down(6, SizeLine(ModelsCard.CodingLine(tokens, null, profile)), SizeLine(placement), SizeLine(memory)); lines.Margin = new Thickness(0, 6, 0, 0); head.Children.Add(lines); }
            else
            {
                if (profile.SqueezedTooFar) head.Children.Add(SizeLine((ModelsCard.SqueezedTooFar, SizeTone.Warn)));
                head.Children.Add(Prose(placement.Text + ". " + memory.Text, 13));
            }
            block.Children.Add(head);
            if (view.NeedGiB is { } need && total > 0)
            {
                if ((tooBig || shared && ModelsCard.Shown(view.SystemGiB)) && view.WholeGiB is { } all) need = all;
                var (weights, context) = ModelsCard.Shares(tooBig || shared ? profile : ModelsCard.Tuned(profile, setup), need, tokens, shared); double apps = setup.Gpu ? ModelsCard.AppsGiB(room) : ModelsCard.SystemUsedGiB(room);
                block.Children.Add(MemoryBar((setup.Gpu ? new MemoryUse(total, apps, weights, context, []) : new MemoryUse(total, apps, weights, context, [], need)) with { AtLeast = view.AtLeast }, Discover.Title(m.Id), ContextSizes.Label(tokens)));
            }
        }
        if (other != null) block.Children.Add(OtherLines(other, other.Variant?.Name == fit.Variant?.Name));
        return block;
    }
    /// <summary>"Other apps are using 8.2 GB of graphics memory." and "With nothing else open: NVFP4, 256K context".</summary>
    StackPanel OtherLines(DiscoverFit other, bool sameBuild)
    {
        string answer = (sameBuild || other.Variant == null ? "" : Discover.BuildName(other.Variant) + ", ") + other.Word.Text;
        return Alone ? Down(5, Txt("Right now: " + answer, 13, Ink.Muted)) : OpenLines(LeastUsed.AppsLine(PcNow().Room, PcOpen()?.Room), answer);
    }
    StackPanel OpenLines(string apps, string answer) => Down(5, Txt(apps, 12, Ink.Muted), Across(9, Ring(), Txt("With nothing else open:", 13, Ink.Muted), Txt(answer, 13, strong: true)));
    StackPanel FitReading(bool whole) => Down(whole ? 13 : 10, Txt("Working out the fit", 13, Ink.Muted, strong: true), Quiet(220, whole ? 34 : 26, 7), Down(10, Quiet(278), Quiet(314), Quiet(296)), Quiet(double.NaN, 10, 5));
    Border FitCard(DiscoverModel m, DiscoverFit fit, string id)
    {
        var body = Down(14);
        if (m.Unread && ReadingModel(id)) { var wait = Wide(Bold("Get", () => { }, false, 38)); wait.IsEnabled = false; body.Children.Add(FitReading(true)); body.Children.Add(wait); }
        else if (m.Unread) body.Children.Add(Down(5, Txt("Fit for this computer", 13, Ink.Muted, strong: true), Section("Not known yet", 30), Prose("Mason works this out as soon as it has read the builds.", 13, ink: Ink.Muted)));
        else
        {
            body.Children.Add(FitWords(m, fit, true)); if (GetPart(m, fit, 38) is { } get) body.Children.Add(get);
            if (fit.Variant != null && FitHere(m, best: true).Variant is { } best && best.Name != fit.Variant.Name) { var back = StrongLink("Back to the best fit", () => { if (FitHere(ModelOf(m.Id) ?? m, best: true).Variant is { } now) PickBuild(m, now); }); back.HorizontalAlignment = HorizontalAlignment.Left; body.Children.Add(back); }
        }
        return Panel(body, new Thickness(24, 22, 24, 22));
    }
    /// <summary>The one wide button for the build in view; while it downloads, how far it is and what can be done about it.</summary>
    FrameworkElement? GetPart(DiscoverModel m, DiscoverFit fit, double height)
    {
        if (m.Build is { } repo && fit is { Variant: { } v, Here.Length: 0 } && JobFor(repo.Id, v) is { Terminal: false } job)
        {
            bool stopped = job.State == "Needs attention"; var acts = Across(8);
            foreach (var action in ModelsPage.DownloadActions(job.State)) { var act = Bold(action, () => DownloadAction(job.Id, action), false, 32); Accessible(act, action + " " + Discover.BuildName(v)); acts.Children.Add(act); }
            var words = Down(8, Columns("* auto", 12, Txt((stopped ? "Stopped: " : "") + Discover.BuildName(v), 13, strong: true), Txt(ModelPanels.Progress(job), 12, stopped ? Ink.Warn : Ink.Muted)), Meter(job.Percent / 100, stopped ? Ink.Warn : Ink.Accent, 6));
            if (ModelPanels.Says(job) is { Length: > 0 } says) words.Children.Add(Wrapped(says, 12, stopped ? Ink.Warn : Ink.Muted)); words.Children.Add(acts); return new Border { Tag = job.Id, Child = words };
        }
        if (GetOrUse(m, fit, true, height, true) is not { } get) return null;
        // The build that is here can have a newer version.
        return fit is { Here.Length: > 0, Variant: { } own } && OnThisPc(own, ListedFiles()) is { } file && NewerLine(file) is { } newer ? Down(12, newer, Wide(get)) : Wide(get);
    }

    // ---- the model's page --------------------------------------------------------------------------------------------------------

    FrameworkElement ModelPage(string id)
    {
        bool reading = ReadingModel(id);
        if (ModelOf(id) == null && discoverMissing.Contains(id))
            return Panel(Down(8, Section("Mason couldn’t find that model"), Prose(id + " isn’t on Hugging Face.", 13, ink: Ink.Muted), Across(8, Bold("Try again", () => ReadModel(id), true))), new Thickness(24, 20, 24, 22));
        // The page has its shape from the start: a model that isn't read yet has its name and maker, and quiet parts for the rest.
        var m = WithFilesHere(ModelOf(id) ?? new DiscoverModel { Id = id, Unread = true, Missed = true }); bool known = m.Architecture.Length > 0 || m.Downloads > 0 || !m.Missed;
        var day = discoverDay; bool wide = DiscoverRoom == 2; var fit = PickedFit(m); var name = Discover.Title(m.Id);
        var title = Down(4, Display(name, wide ? 32 : 24), Txt(known ? AboutLine(m, true, true) : MakerName(m.Maker), 13, Ink.Muted)); AutomationProperties.SetHeadingLevel(title.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1); if (Abilities(m) is { } can) title.Children.Add(can);
        var top = Columns("auto *", wide ? 20 : 16, Logo(m.Maker, wide ? 72 : 52), title);

        var builds = BuildsCard(m, fit, id); var result = m.Unread || fit.Variant != null ? FitCard(m, fit, id) : null; Border? words = null;
        if (m.Words.Length > 0 || !m.Missed) words = Panel(Down(10, Section("From " + MakerName(m.Maker)), Prose(m.Words.Length > 0 ? m.Words : "Its page has no description."), StrongLink("Read the full card on Hugging Face", () => OpenHubPage(m.Id))), new Thickness(24, 20, 24, 20));
        else if (reading) words = Panel(Down(12, Section("From " + MakerName(m.Maker)), Quiet(double.NaN), Quiet(double.NaN), Quiet(240)), new Thickness(24, 20, 24, 24));
        var scores = known ? ScoreCard(m, fit, day) : null; var small = new List<FrameworkElement>(); if (MadeCard(m) is { } made) small.Add(made);
        if (known && day != null && Discover.Alike(new(m, FitHere(m)), DayHits(), day) is { Length: > 0 } alike) small.Add(AlikeCard(alike));
        else if (known && m.Unread && reading && day != null) small.Add(QuietAlike());
        var under = small.Count > 0 ? Even(small.Count, 16, small) : null;
        StackPanel Side(params FrameworkElement?[] parts) => Down(16, parts.OfType<UIElement>().ToArray());
        return Down(24, top, wide ? Top(Columns("6* 5*", 16, Side(builds, words), Side(result, scores, under))) : Side(builds, result, words, scores, under));
    }
    async void OpenHubPage(string id) { if (System.Text.RegularExpressions.Regex.IsMatch(id, @"^[\w.-]+/[\w.-]+$")) await Windows.System.Launcher.LaunchUriAsync(new Uri("https://huggingface.co/" + id)); }

    Border ScoreCard(DiscoverModel m, DiscoverFit fit, DiscoverDay? day)
    {
        var body = Down(13, Section("How it scores")); var scores = Discover.Shown(m, day?.CodingKey ?? "");
        foreach (var s in scores)
        {
            var line = Columns("7* 10* 44", 12, Txt(Discover.ScoreName(s, day), 13, strong: true), Meter(s.Value / Math.Max(100, s.Value), Ink.Accent, 11), Right(Txt(Discover.ScoreText(s.Value), 13, strong: true)));
            ToolTipService.SetToolTip(line, Discover.ScoreName(s, day) + (s.Notes.Length > 0 ? ". " + s.Notes : "")); body.Children.Add(line);
        }
        body.Children.Add(Txt(Discover.ReportedBy(scores, MakerName(m.Maker)), 12, Ink.Muted));
        // What it has done here, under a line, once its file is on this computer.
        if (fit.Variant is { } v && OnThisPc(v, ListedFiles()) is { } file)
        {
            body.Children.Add(Painted(new Border { Height = 1 }, (b, dark) => b.Background = InkBrush(Ink.Line, dark)));
            body.Children.Add(Down(2, Heading2("On your computer"), Prose(ModelRecords.Here(RecordOf(file)), 13, ink: Ink.Muted)));
        }
        return Panel(body, new Thickness(24, 20, 24, 20));
    }
    static readonly (string Kind, string One, string Many)[] DiscoverKinds = [("quantized", "other build", "other builds"), ("finetune", "fine-tune", "fine-tunes"), ("adapter", "add-on", "add-ons"), ("drafter", "speed helper", "speed helpers")];
    Border? MadeCard(DiscoverModel m)
    {
        var list = Down(0); int[] counts = [m.Builds, m.FineTunes, m.AddOns, m.SpeedHelpers]; string Number(int n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        // The words stand under each other, whatever the numbers are.
        int width = Math.Max(32, counts.Max(n => Number(n).Sum(c => c == ',' ? 5 : 11)));
        for (int i = 0; i < counts.Length; i++) if (counts[i] > 0)
        {
            var (kind, one, many) = DiscoverKinds[i]; string what = counts[i] == 1 ? one : many; var words = Prose(what); words.VerticalAlignment = VerticalAlignment.Center;
            list.Children.Add(Row(Columns(width + " * auto", 12, Display(Number(counts[i]), 16), words, Sign("\uE76C", 10, Ink.Muted)), $"{counts[i]:N0} {what}", () => GoTo(new(DiscoverStep.Made, m.Id, kind)), 37));
        }
        return list.Children.Count == 0 ? null : Panel(Down(10, Section("Made from it"), list), new Thickness(22, 20, 22, 16));
    }
    /// <summary>Its place while the builds are read: what is like a model depends on how it fits.</summary>
    Border QuietAlike() => Panel(Down(10, Section("If you like this"), Down(0, Enumerable.Range(0, 3).Select(_ => { var row = Columns("auto *", 11, Quiet(32, 32, 7), Down(7, Quiet(92), Quiet(120, 10, 5))); row.Height = 49; return (UIElement)row; }).ToArray())), new Thickness(22, 20, 22, 16));
    Border AlikeCard((DiscoverHit Hit, string Differs)[] alike)
    {
        var list = Down(0);
        foreach (var (h, differs) in alike) { var name = Discover.Title(h.Model.Id); var words = Prose(differs, 12, 2, Ink.Muted); list.Children.Add(Row(Columns("auto *", 11, Logo(h.Model.Maker, 32), Down(0, Txt(name, 13, strong: true), words)), name + ". " + differs, () => OpenModelOf(h.Model), 49)); }
        return Panel(Down(10, Section("If you like this"), list), new Thickness(22, 20, 22, 16));
    }

    static string MadeTitle(string kind) => kind switch { "quantized" => "Builds", "finetune" => "Fine-tunes", "adapter" => "Add-ons", _ => "Speed helpers" };
    FrameworkElement MadePage(DiscoverSpot at)
    {
        var name = Discover.Title(at.Id); var page = Down(16, Display($"{MadeTitle(at.Kind)} of {name}", 24)); AutomationProperties.SetHeadingLevel(page.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        page.Children.Add(Txt(at.Kind switch { "quantized" => "The same model packed smaller. Open one to pick its files.", "finetune" => "The same model trained further by others.", "adapter" => "Small files that change how the model answers. They open on Hugging Face.", _ => "Small models that help this one answer faster. They open on Hugging Face." }, 13, Ink.Muted));
        if (discoverMade == null) { page.Children.Add(Txt("Reading the list on Hugging Face…", 13, Ink.Muted)); return page; }
        if (discoverMade.Length == 0) { page.Children.Add(Across(12, Txt(discoverMadeProblem, 13, Ink.Warn), Link("Try again", () => { ReadMade(at); ModelsChanged?.Invoke(); }, 13))); return page; }
        var list = Down(0);
        foreach (var made in discoverMade)
        {
            string repo = made.Id[(made.Id.IndexOf('/') + 1)..], owner = made.Id[..made.Id.IndexOf('/')]; bool outside = at.Kind is "adapter" or "drafter" || at.Kind == "quantized" && !made.Gguf;
            var row = Row(Columns("* 180 130 auto", 14, Txt(repo.Replace('-', ' ').Replace('_', ' '), 13, strong: true), Txt(MakerName(owner), 13, Ink.Muted), Right(Txt(Discover.Count(made.Downloads) + " downloads", 12, Ink.Muted)), Sign(outside ? "\uE8A7" : "\uE76C", 11, Ink.Muted)),
                $"{repo} by {MakerName(owner)}. {Discover.Count(made.Downloads)} downloads{(outside ? ". Opens Hugging Face" : "")}", () => { if (outside) OpenHubPage(made.Id); else if (at.Kind == "quantized") OpenBuild(at.Id, made.Id); else GoTo(new(DiscoverStep.Model, made.Id)); }, 44);
            row.Margin = new Thickness(0); list.Children.Add(row);
        }
        page.Children.Add(Panel(list, new Thickness(8))); return page;
    }

    // ---- the title bar's row (section 10) -------------------------------------------------------------------------------------------

    /// <summary>"New and fits", from the list read before. Null when no model has earned it.</summary>
    Border? NewRow(Action close)
    {
        if (KnownDay() is not { } day || Discover.NewAndFits(day.Models.Select(m => new DiscoverHit(m, FitHere(m, alone: false))), day.CodingKey, ModelInUseHere(), Kept.PutAway, DateTimeOffset.UtcNow) is not { } hit) return null;
        void PutAway() => Kept = Kept with { PutAway = [.. Kept.PutAway.Append(hit.Model.Id).TakeLast(200)] };
        var name = Discover.Title(hit.Model.Id); const string why = "Scores higher on code than the one in use";
        var open = RowButton(Columns("auto * auto", 12, Logo(hit.Model.Maker, 38), Down(1, Txt("New and fits: " + name, 13, strong: true), Txt(why, 12, Ink.Muted)), Sign("\uE76C", 10, Ink.Muted)), $"New and fits: {name}. {why}", () => { PutAway(); close(); OpenDiscover(at: new(DiscoverStep.Model, hit.Model.Id)); }, false, 60, 8, 12);
        var away = new Button { Content = Sign("\uE711", 9, Ink.Muted), Style = Token("SubtleButtonStyle"), Padding = new Thickness(8), MinHeight = 0, MinWidth = 0, Margin = new Thickness(0, 0, 6, 0) }; away.Click += (_, _) => { PutAway(); ModelsChanged?.Invoke(); }; Accessible(away, "Don’t show " + name + " again");
        var row = Panel(Columns("* auto", 0, open, away), new Thickness(0), 10, Ink.Line, Ink.Tint); row.Margin = new Thickness(0, 6, 0, 0); return row;
    }
}
