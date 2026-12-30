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

    /// <summary>What fits: the card's own words, bar and rules, then the builds to pick from.</summary>
    StackPanel FitBlock(DiscoverModel m, DiscoverFit fit, bool whole)
    {
        var block = Down(whole ? 14 : 12); var room = PcNow().Room; var ladder = Ladder(m); var best = ladder.FirstOrDefault(s => s.Label is "Best fit" or "Closest fit").Variant;
        bool own = fit.Variant?.Name == best?.Name; var profile = fit.Variant is { } v ? Reader().Known(m, v) : null;
        if (fit.Variant == null) { block.Children.Add(Section("No build to run yet", whole ? 24 : 20)); block.Children.Add(Prose("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", 13, ink: Ink.Muted)); return block; }
        if (fit.Place == DiscoverPlace.NeedsEngine) block.Children.Add(Prose("Your llama.cpp doesn’t know this model yet. Update it on the Engine page.", 13, ink: Ink.Warn));
        if (profile == null || ModelsCard.TotalGiB(room) <= 0)
        {
            // Until the file's header is read, only what its size says.
            block.Children.Add(Down(4, Txt(own && fit.Wholly ? "Best fit for this computer" : "Your choice", 13, Ink.Accent, strong: true), Section(fit.Line.Text, whole ? 34 : 26), Txt(m.Build is { Gated: true } && hubToken.Length == 0 ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", 13, Ink.Muted)));
        }
        else
        {
            var tiles = ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, new(0, true, new())), room, _ => null, systemFreeGiB: room!.SystemFreeGiB);
            int tokens = fit.Room ?? ModelsCard.Best(tiles, null).Tokens; var placed = ModelsCard.Place(profile, room, tokens, systemFreeGiB: room.SystemFreeGiB); var setup = placed.Setup; var view = ModelsCard.View(profile, room, setup);
            bool shared = setup.Gpu && ModelsCard.Shared(room), tooBig = placed.TooBig; string chip = ModelsCard.CardName(room); double total = setup.Gpu ? ModelsCard.TotalGiB(room) : room.SystemTotalGiB ?? 0;
            var (needs, free, risk) = ModelsCard.TooBigLines(view.WholeGiB ?? 0, ModelsCard.FreeForModel(room));
            string label = tooBig ? ModelsCard.TooBigForComputer : own ? ModelsCard.LabelText(ModelsCard.LabelOf(tiles.FirstOrDefault(t => t.Tokens == tokens) ?? tiles[0])) : "Your choice";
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
        // Pick a build
        var builds = Discover.Runnable(m.Build); if (builds.Length < 2) return block;
        var steps = ladder.ToList(); if (!steps.Any(s => s.Variant.Name == fit.Variant.Name)) { steps.Add(("Your choice", fit.Variant)); steps = [.. steps.OrderBy(s => s.Variant.Bytes)]; }
        var all5 = Even(DiscoverRoom == 0 ? 2 : steps.Count, 8, steps.Select(s => (FrameworkElement)BuildTile(m, s.Label, s.Variant, s.Variant.Name == fit.Variant.Name, whole)).ToArray());
        var more = Link($"All {builds.Length} builds", () => { }, 12); more.Click += (_, _) => OpenAllBuilds(more, m, builds, fit.Variant.Name);
        block.Children.Add(Down(9, Columns("auto * auto", 12, Heading2("Pick a build"), Right(Txt(whole && DiscoverRoom == 2 ? "Smaller downloads on the left, sharper answers on the right" : "", 12, Ink.Muted)), more), all5));
        return block;
    }
    (string Label, HubVariant Variant)[] Ladder(DiscoverModel m) => FitHere(m, best: true) is { Variant: { } best } fit ? Discover.Ladder(Discover.Runnable(m.Build), best, fit.Wholly) : [];
    void PickBuild(DiscoverModel m, HubVariant v) { discoverPicked[m.Id] = v.Name; ModelsChanged?.Invoke(); }
    Button BuildTile(DiscoverModel m, string label, HubVariant v, bool chosen, bool whole)
    {
        var fit = FitHere(m, v); var (text, tone) = ShortFit(fit); var says = Txt(text, 12, tone is SizeTone.Good or SizeTone.Plain ? Ink.Muted : ToneInk(tone)); says.TextWrapping = TextWrapping.WrapWholeWords;
        var words = Down(3, Txt(label, 13, label == "Best fit" ? Ink.Good : Ink.Text, strong: true), Txt(ModelsPage.Size(v.Bytes), 13, strong: true), says); if (whole) words.Children.Add(Txt(Discover.BuildName(v), 11, Ink.Muted, mono: true));
        var tile = Tile(words, $"{label}. {ModelsPage.Size(v.Bytes)}. {text}. {Discover.BuildName(v)}", () => PickBuild(m, v), new Thickness(11, 9, 8, 10), chosen, Ink.Paper, Ink.Line, 8); tile.VerticalContentAlignment = VerticalAlignment.Top; ToolTipService.SetToolTip(tile, v.Name); return tile;
    }
    /// <summary>A build's fit in the room of a tile: "64K context", "Slower", "Too big".</summary>
    static (string Text, SizeTone Tone) ShortFit(DiscoverFit fit) => fit.Here.Length > 0 ? (fit.Here, SizeTone.Good) : fit.Place switch { DiscoverPlace.Split => ("Slower", SizeTone.Warn), DiscoverPlace.TooBig => ("Too big", SizeTone.Bad), _ => fit.Line };
    void OpenAllBuilds(FrameworkElement anchor, DiscoverModel m, HubVariant[] builds, string chosen)
    {
        var list = Down(2); list.Width = 420; var menu = Menu(new ScrollViewer { Content = list, MaxHeight = Math.Clamp(root.ActualHeight - 260, 200, 520), VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, new Thickness(6), 10, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight);
        foreach (var v in builds)
        {
            var (text, tone) = FitHere(m, v).Line; string quant = Discover.BuildName(v);
            list.Children.Add(RowButton(Columns("110 74 *", 10, Txt(quant, 12, mono: true), Txt(ModelsPage.Size(v.Bytes), 13), Txt(text, 12, ToneInk(tone))), $"{quant}. {ModelsPage.Size(v.Bytes)}. {text}", () => { menu.Hide(); PickBuild(m, v); }, v.Name == chosen, 34, 7, 10));
        }
        menu.ShowAt(anchor);
    }

    // ---- the model's page --------------------------------------------------------------------------------------------------------

    FrameworkElement ModelPage(string id)
    {
        if (ModelOf(id) is not { } m)
        {
            if (!discoverMissing.Contains(id)) return Txt("Reading " + id + " on Hugging Face…", 13, Ink.Muted);
            return Panel(Down(8, Section("Mason couldn’t find that model"), Prose(id + " isn’t on Hugging Face, or it didn’t answer.", 13, ink: Ink.Muted), Across(8, Bold("Try again", () => { ReadModel(id); ModelsChanged?.Invoke(); }, true))), new Thickness(24, 20, 24, 22));
        }
        var day = discoverDay; bool wide = DiscoverRoom == 2; var fit = PickedFit(m); var name = Discover.Title(m.Id);
        var title = Down(4, Display(name, wide ? 32 : 24), Txt(AboutLine(m, true, true), 13, Ink.Muted)); AutomationProperties.SetHeadingLevel(title.Children[0], Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1); if (Abilities(m) is { } can) title.Children.Add(can);
        var buttons = Across(16); if (GetOrUse(m, fit, true, 42) is { } get) { get.MinWidth = 150; buttons.Children.Add(get); }
        var top = wide ? Columns("auto * auto", 20, Logo(m.Maker, 72), title, buttons) : (FrameworkElement)Down(14, Columns("auto *", 16, Logo(m.Maker, 52), title), buttons);

        var here = FitBlock(m, fit, true);
        if (m.Build is { } repo && fit.Variant != null) here.Children.Add(Txt($"From {MakerName(m.BuildMaker)}. {(Reader().Known(m, fit.Variant) != null ? "Worked out from the file on Hugging Face." : "Reading the file on Hugging Face…")}", 12, Ink.Muted));
        var words = Down(10, Section("From " + MakerName(m.Maker)), Prose(m.Words.Length > 0 ? m.Words : "Its page has no description."), Link("Read the full card on Hugging Face", () => OpenHubPage(m.Id), 13));
        var left = Down(16, Panel(here, new Thickness(24, 22, 24, 20)), Panel(words, new Thickness(24, 20, 24, 20)));
        var small = new List<FrameworkElement>(); if (MadeCard(m) is { } made) small.Add(made);
        if (day != null && Discover.Alike(new(m, FitHere(m)), DayHits(), day) is { Length: > 0 } alike) small.Add(AlikeCard(alike));
        var right = Down(16, ScoreCard(m, fit, day)); if (small.Count > 0) right.Children.Add(Even(small.Count, 16, small));
        return Down(22, top, wide ? Top(Columns("6* 5*", 16, left, right)) : Down(16, left, right));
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
    static readonly (string Kind, string One, string Many)[] DiscoverKinds = [("quantized", "build in another size", "builds in other sizes"), ("finetune", "fine-tune", "fine-tunes"), ("adapter", "add-on", "add-ons"), ("drafter", "speed helper", "speed helpers")];
    Border? MadeCard(DiscoverModel m)
    {
        var list = Down(2); int[] counts = [m.Builds, m.FineTunes, m.AddOns, m.SpeedHelpers];
        for (int i = 0; i < counts.Length; i++) if (counts[i] > 0)
        {
            var (kind, one, many) = DiscoverKinds[i]; string what = counts[i] == 1 ? one : many; var words = Prose(what); words.VerticalAlignment = VerticalAlignment.Center;
            list.Children.Add(Row(Columns("auto * auto", 12, Display(counts[i].ToString("N0", System.Globalization.CultureInfo.InvariantCulture), 16), words, Sign("\uE76C", 10, Ink.Muted)), $"{counts[i]:N0} {what}", () => GoTo(new(DiscoverStep.Made, m.Id, kind)), 42));
        }
        return list.Children.Count == 0 ? null : Panel(Down(10, Section("Made from it"), list), new Thickness(22, 20, 22, 16));
    }
    Border AlikeCard((DiscoverHit Hit, string Differs)[] alike)
    {
        var list = Down(2);
        foreach (var (h, differs) in alike) { var name = Discover.Title(h.Model.Id); var words = Prose(differs, 12, 2, Ink.Muted); list.Children.Add(Row(Columns("auto *", 11, Logo(h.Model.Maker, 32), Down(0, Txt(name, 13, strong: true), words)), name + ". " + differs, () => OpenModelOf(h.Model), 54)); }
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
        if (KnownDay() is not { } day || Discover.NewAndFits(DayHits(), day.CodingKey, ModelInUseHere(), Kept.PutAway, DateTimeOffset.UtcNow) is not { } hit) return null;
        void PutAway() => Kept = Kept with { PutAway = [.. Kept.PutAway.Append(hit.Model.Id).TakeLast(200)] };
        var name = Discover.Title(hit.Model.Id); const string why = "Scores higher on code than the one in use";
        var open = RowButton(Columns("auto * auto", 12, Logo(hit.Model.Maker, 38), Down(1, Txt("New and fits: " + name, 13, strong: true), Txt(why, 12, Ink.Muted)), Sign("\uE76C", 10, Ink.Muted)), $"New and fits: {name}. {why}", () => { PutAway(); close(); OpenDiscover(at: new(DiscoverStep.Model, hit.Model.Id)); }, false, 60, 8, 12);
        var away = new Button { Content = Sign("\uE711", 9, Ink.Muted), Style = Token("SubtleButtonStyle"), Padding = new Thickness(8), MinHeight = 0, MinWidth = 0, Margin = new Thickness(0, 0, 6, 0) }; away.Click += (_, _) => { PutAway(); ModelsChanged?.Invoke(); }; Accessible(away, "Don’t show " + name + " again");
        var row = Panel(Columns("* auto", 0, open, away), new Thickness(0), 10, Ink.Line, Ink.Tint); row.Margin = new Thickness(0, 6, 0, 0); return row;
    }
}
