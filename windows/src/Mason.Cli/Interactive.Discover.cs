using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mason;
using Mason.Code;

/// <summary>
/// Discover in the terminal (docs/design/discover.md, section 11): /discover prints the day's lists, a search, one model
/// or a comparison, and <c>mason discover</c> opens them full screen (Interactive.DiscoverScreen.cs). Both read the same
/// list, search and rules as the app; downloads go through the session's own queue.
/// </summary>
internal sealed partial class Interactive
{
    HubClient? discoverHub; DiscoverReader? discoverReader; DiscoverDay? discoverDay; string discoverProblem = "";
    DiscoverPc discoverPc = new(new PcMemory(null, 0)); RuntimeFacts discoverFacts = RuntimeFacts.None; bool discoverToken;
    readonly ConcurrentDictionary<(string Id, string Build, double Under), DiscoverFit> discoverFits = new();
    readonly ConcurrentDictionary<string, DiscoverModel> discoverOpened = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The models of the last list, for /discover NUMBER.</summary>
    DiscoverModel[] discoverListed = [];

    DiscoverReader Reader() => discoverReader ??= new(discoverHub = Hub(), host);

    // ---- text that came from the internet ------------------------------------------------------------------------------

    /// <summary>Someone else's words without anything a terminal would act on.</summary>
    static string Plain(string text) => string.Concat(text.EnumerateRunes().Where(r => Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).Select(r => r.ToString()));
    static int Columns(Rune r) => Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format ? 0
        : r.Value is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    static string Bare(string styled) => Regex.Replace(styled, "\x1b\\[[0-9;]*m", "");
    static int Columns(string styled) => Bare(styled).EnumerateRunes().Sum(Columns);
    /// <summary>Plain text cut to a width in terminal columns.</summary>
    static string Cut(string text, int width)
    {
        if (Columns(text) <= width) return text;
        var cut = new StringBuilder(); int used = 0;
        foreach (var r in text.EnumerateRunes()) { int next = Columns(r); if (used + next > width - 1) break; cut.Append(r); used += next; }
        return width < 1 ? "" : cut + "…";
    }
    /// <summary>Text, styled or not, filled to a width. Text that is too long loses its colour with its end.</summary>
    static string Fill(string styled, int width)
    {
        if (Columns(styled) > width) styled = Cut(Bare(styled), width);
        return styled + new string(' ', Math.Max(0, width - Columns(styled)));
    }
    static string Right(string text, int width) => new string(' ', Math.Max(0, width - Columns(text))) + text;
    static string Dim(string text) => Term.Paint(Term.Dim, text);
    static string Heading(string text) => Term.Paint(Term.Accent + Term.Bold, text);

    // ---- what is known ---------------------------------------------------------------------------------------------------

    /// <summary>Reads this computer: the graphics memory with the model in use out of the way, the files here and what llama.cpp loads.</summary>
    async Task ReadDiscoverPc()
    {
        if (local.Length == 0) await Scan();
        var loaded = Loaded; var reading = await ReadMemory(loaded.Select(s => s.Model));
        discoverFacts = await Facts(Library(), CancellationToken.None); discoverToken = Downloads().ProtectedToken is { Length: > 0 };
        var room = ModelsCard.Room(reading.Sample, loaded.Select(s => Held(s, reading)).ToArray(), loaded.Where(s => s.Id != InUse?.Id).Select(s => Held(s, reading)).ToArray());
        discoverPc = new(PcMemory.From(room ?? reading.Sample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, LlamaRuntime.BackendKey(Library().LlamaServer)), room);
        discoverFits.Clear();
    }
    static string Trouble(Exception e) => e is HubBusyException ? e.Message : "Hugging Face didn’t answer.";
    static bool Hubs(Exception e) => e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException;
    bool DayIsOld => discoverDay == null || DateTimeOffset.UtcNow - discoverDay.At > DiscoverReader.Fresh;
    /// <summary>The day's list: from this computer when it is fresh, else read again. The old one stays when that fails.</summary>
    async Task ReadDiscoverDay()
    {
        discoverDay ??= Reader().Saved(); discoverProblem = "";
        try
        {
            if (DayIsOld) discoverDay = await Busy("Reading what’s new on Hugging Face", (ct, _) => Reader().Day(ct));
            await Busy("Working out what fits", async (ct, _) => { await Reader().Learn(discoverDay!.Models.OrderByDescending(m => m.Trending), DiscoverReader.DayModels, null, ct); return true; });
        }
        catch (Exception e) when (Hubs(e)) { discoverProblem = Trouble(e); }
        discoverFits.Clear();
    }

    LocalModel? FileOf(HubVariant v) => v.Weights is { Length: > 0 } w ? local.FirstOrDefault(f => Path.GetFileName(f.Path).Equals(Path.GetFileName(w[0].Path), StringComparison.OrdinalIgnoreCase) && f.Bytes == w.Sum(x => x.Size)) : null;
    IEnumerable<LocalModel> FilesHere(DiscoverModel m) => local.Where(f => Discover.IsFile(m, f)).OrderByDescending(f => LoadedFile(f) != null);
    LocalModel? FileHere(DiscoverModel m) => FilesHere(m).FirstOrDefault();
    /// <summary>How a model does here: the build that was named, else the one on this computer, else (or with <paramref name="best"/>) the best fit.</summary>
    DiscoverFit FitHere(DiscoverModel m, HubVariant? build = null, DiscoverAsk? ask = null, bool best = false)
    {
        var key = (m.Id + "@" + m.Build?.Id + (best ? "|best" : ""), build?.Name ?? ask?.Quant ?? "", ask?.UnderGb ?? 0);
        if (discoverFits.TryGetValue(key, out var known)) return known;
        bool? Loads(string architecture) => architecture.Length == 0 ? null : discoverFacts.Loads(architecture);
        var judged = m.Build is { Gated: true } gated && discoverToken ? m with { Build = gated with { Gated = false } } : m;
        // The file that is here and was asked for; without one, the best build, which may be here too.
        if (!best) build ??= FilesHere(m).Select(f => Discover.Mine(m, f, ask?.Quant ?? "", ask?.UnderGb)).FirstOrDefault(v => v != null);
        build ??= Discover.Fit(judged, discoverPc, ask?.Quant ?? "", Loads, "", Reader().Known, ask?.UnderGb).Variant;
        if (build == null) return discoverFits[key] = Discover.Fit(judged, discoverPc, known: Reader().Known);
        var file = FileOf(build); var live = file == null ? null : LoadedFile(file);
        string here = file == null ? "" : live != null && live.Id == InUse?.Id ? "In use" : "On this computer";
        var fit = Discover.Fit(judged, build, discoverPc, Loads, here, Reader().Known);
        if (here == "In use" && live != null) fit = fit with { Room = SetupOf(live).Context };
        return discoverFits[key] = fit;
    }
    DiscoverHit[] DayHits() => discoverDay?.Models.Select(m => new DiscoverHit(m, FitHere(m))).ToArray() ?? [];
    string MakerName(string maker) => Plain(Reader().MakerOf(maker)?.Name is { Length: > 0 } name ? name : Discover.MakerName(discoverDay, maker));
    /// <summary>The results in order. Until Hugging Face has answered (<paramref name="found"/> null) they come from the day's list.</summary>
    (DiscoverHit[] Matches, DiscoverHit[] Close) DiscoverHits(DiscoverAsk ask, DiscoverOrder order, DiscoverModel[]? found)
    {
        var all = found ?? discoverDay?.Models ?? []; var words = ask.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (found == null) all = all.Where(m => words.All(w => (m.Id + " " + Discover.Title(m.Id)).Contains(w, StringComparison.OrdinalIgnoreCase))).ToArray();
        return Discover.Find(all.Select(m => (m, FitHere(m, null, ask))), ask, order, discoverDay?.CodingKey ?? "", DateTimeOffset.UtcNow);
    }

    // ---- words and lines ---------------------------------------------------------------------------------------------------

    static string ToneInk(SizeTone tone) => tone switch { SizeTone.Good => Term.Green, SizeTone.Warn => Term.Yellow, SizeTone.Bad => Term.Red, _ => Term.Dim };
    /// <summary>A model's fit in the width of a list: "256K", "slower", "in use", "too big".</summary>
    static string FitWord(DiscoverFit fit) => Term.Paint(ToneInk(fit.Line.Tone), fit.Here == "In use" ? "in use" : fit.Here.Length > 0 ? "downloaded" : fit.Place switch
    {
        DiscoverPlace.Graphics => ContextSizes.Label(fit.Room ?? 0), DiscoverPlace.Split => "slower", DiscoverPlace.TooBig => "too big", DiscoverPlace.NeedsAccess => "needs access",
        DiscoverPlace.NeedsEngine => "needs update", _ => "no build yet"
    });
    static string LowerFirst(string text) => text.Length == 0 ? "" : char.ToLowerInvariant(text[0]) + text[1..];
    static string SizeWord(DiscoverFit fit) => fit.Variant is { } v ? ModelsPage.Size(v.Bytes) : "";
    string AboutLine(DiscoverModel m, bool licence = false) => string.Join(", ", new[] { MakerName(m.Maker), Discover.WeightBeside(m), Discover.Age(m.Created, DateTimeOffset.UtcNow), licence ? Plain(Discover.Licence(m.License)) : "" }.Where(x => x.Length > 0));
    /// <summary>"Reads images and calls tools. DeepSWE 74.1 from Meta."</summary>
    string ResultLine(DiscoverModel m)
    {
        string can = Discover.Sentence(Discover.CanDo(m)); if (can.Length > 0) can += ". ";
        if (Discover.Score(m, discoverDay?.CodingKey ?? "") is { } s) can += Plain(Discover.ScoreName(s, discoverDay)) + " " + Discover.ScoreText(s.Value) + (s.Verified ? ", checked by Hugging Face." : " from " + MakerName(m.Maker) + ".");
        return can.Length > 0 ? can.TrimEnd() : Plain(m.Words);
    }
    string AskLine(DiscoverAsk ask)
    {
        var parts = new List<string>(); if (ask.Name.Length > 0) parts.Add("“" + Plain(ask.Name) + "”");
        parts.AddRange(Discover.Chips(ask, MakerName(ask.Maker)).Select(c => parts.Count > 0 && c.Label != ask.Quant ? LowerFirst(c.Label) : c.Label));
        for (int i = 1; i < parts.Count; i++) if (parts[i] != ask.Quant) parts[i] = LowerFirst(parts[i]);
        return string.Join(", ", parts);
    }
    static string Bar(int width, params (double Part, string Ink)[] parts)
    {
        var bar = new StringBuilder(); double sum = 0; int at = 0;
        foreach (var (part, ink) in parts) { sum += part; int to = Math.Clamp((int)Math.Round(sum * width), at, width); bar.Append(Term.Paint(ink, new string('━', to - at))); at = to; }
        return bar + Dim(new string('─', width - at));
    }

    bool IsBest(DiscoverModel m, DiscoverFit fit) => FitHere(m, best: true).Variant?.Name == fit.Variant?.Name;
    /// <summary>How a build sits here, with the numbers and words of the model card.</summary>
    List<string> FitLines(DiscoverModel m, DiscoverFit fit, bool own, int width)
    {
        var lines = new List<string>(); void Say(string text, SizeTone tone) { foreach (var line in Wrap(text, width)) lines.Add(tone == SizeTone.Good || tone == SizeTone.Plain ? Dim(line) : Term.Paint(ToneInk(tone), line)); }
        if (fit.Variant is not { } v) { lines.Add(Term.Paint(Term.Bold, "No build to run yet")); Say("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", SizeTone.Plain); return lines; }
        if (fit.Place == DiscoverPlace.NeedsEngine) Say("Your llama.cpp doesn’t know this model yet. /models runtime updates it.", SizeTone.Warn);
        var room = discoverPc.Room; var profile = Reader().Known(m, v);
        if (profile == null || ModelsCard.TotalGiB(room) <= 0)
        {
            lines.Add(Term.Paint(Term.Bold, fit.Line.Text) + (own && fit.Wholly ? "   " + Term.Paint(Term.Green, "best fit") : ""));
            Say(m.Build is { Gated: true } && !discoverToken ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", SizeTone.Plain); return lines;
        }
        var tiles = ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, new(0, true, new())), room, _ => null, systemFreeGiB: room!.SystemFreeGiB);
        int tokens = fit.Room ?? ModelsCard.Best(tiles, null).Tokens; var placed = ModelsCard.Place(profile, room, tokens, systemFreeGiB: room.SystemFreeGiB); var setup = placed.Setup; var view = ModelsCard.View(profile, room, setup);
        bool shared = setup.Gpu && ModelsCard.Shared(room); double total = setup.Gpu ? ModelsCard.TotalGiB(room) : room.SystemTotalGiB ?? 0;
        if (placed.TooBig)
        {
            var (needs, free, risk) = ModelsCard.TooBigLines(view.WholeGiB ?? 0, ModelsCard.FreeForModel(room));
            lines.Add(Term.Paint(Term.Bold, needs) + "   " + Term.Paint(Term.Red, "too big")); Say(free, SizeTone.Warn); Say(risk, SizeTone.Warn); return lines;
        }
        lines.Add(Term.Paint(Term.Bold, ContextSizes.Label(tokens) + " context") + "   " + (own && fit.Wholly ? Term.Paint(Term.Green, "best fit") : fit.Wholly ? "" : Term.Paint(Term.Yellow, "slower")));
        if (view.NeedGiB is { } need && total > 0)
        {
            var (weights, context) = ModelsCard.Shares(shared ? profile : ModelsCard.Tuned(profile, setup), shared && ModelsCard.Shown(view.SystemGiB) && view.WholeGiB is { } all ? all : need, tokens, shared);
            lines.Add(Bar(Math.Min(40, width), ((setup.Gpu ? ModelsCard.AppsGiB(room) : ModelsCard.SystemUsedGiB(room)) / total, Term.Dim), (weights / total, Term.Accent), (context / total, Term.Cyan)));
        }
        var place = ModelsCard.PlacementLine(setup, ModelsCard.CardName(room), view.SystemGiB, profile.Blocks, view.Known, false, shared, placed.PackOnly, ModelsCard.NoGraphics(room)); Say(place.Text, place.Tone);
        var memory = ModelsCard.MemoryLine(setup, view.NeedGiB, total, view.FreeGiB, view.AtLeast, shared, ModelsCard.InAll(view)); Say(memory.Text, memory.Tone);
        return lines;
    }
    string AbilityLine(DiscoverModel m) => string.Join("  ", Discover.CanDo(m).Select(c => Term.Paint(Term.Green, "✓") + " " + LowerFirst(c)));
    (string Label, HubVariant Variant)[] Ladder(DiscoverModel m, DiscoverAsk? ask = null) => FitHere(m, null, ask, best: true) is { Variant: { } best } fit ? WithMine(m, Discover.Ladder(Discover.Runnable(m.Build), best, fit.Wholly)) : [];
    /// <summary>The build that is on this computer is always among those shown.</summary>
    (string Label, HubVariant Variant)[] WithMine(DiscoverModel m, (string Label, HubVariant Variant)[] steps) =>
        FitHere(m) is { Here.Length: > 0, Variant: { } mine } && steps.All(s => s.Variant.Name != mine.Name) ? [.. steps.Append(("Your choice", mine)).OrderBy(s => s.Item2.Bytes)] : steps;
    string BuildLine(DiscoverModel m, HubVariant v, string label, bool chosen, bool names)
    {
        var ink = label == "Best fit" ? Term.Green : "";
        return (chosen ? Term.Paint(Term.Accent, "› ") : "  ") + Term.Paint(ink, Right(ModelsPage.Size(v.Bytes), 8)) + "  " + Fill(FitWord(FitHere(m, v)), 12) + "  " + (names ? Fill(Dim(Cut(Plain(Discover.BuildName(v)), 10)), 12) : "") + Term.Paint(ink, LowerFirst(label));
    }
    string[] ScoreLines(DiscoverModel m)
    {
        var scores = Discover.Shown(m, discoverDay?.CodingKey ?? "");
        return [.. scores.Select(s => Fill(Cut(Plain(Discover.ScoreName(s, discoverDay)), 26), 28) + Term.Paint(Term.Bold, Discover.ScoreText(s.Value))), Dim(Discover.ReportedBy(scores, MakerName(m.Maker)))];
    }
    static string MadeLine(DiscoverModel m) => string.Join(", ", new[] { (m.Builds, "build"), (m.FineTunes, "fine-tune"), (m.AddOns, "add-on"), (m.SpeedHelpers, "speed helper") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1.ToString("N0", CultureInfo.InvariantCulture)} {x.Item2}{(x.Item1 == 1 ? "" : "s")}"));

    // ---- the command ---------------------------------------------------------------------------------------------------------

    /// <summary>/discover, /discover TEXT, /discover N, /discover get N [BUILD] and /discover compare N N [N].</summary>
    async Task DiscoverCommand(string rest)
    {
        rest = rest.Trim(); var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        try
        {
            if (words.Length is 2 or 3 && words[0].Equals("get", StringComparison.OrdinalIgnoreCase) && (int.TryParse(words[1], out _) || words[1].Contains('/'))) { await DiscoverGet(words[1], words.Length > 2 ? words[2] : ""); return; }
            if (words.Length > 0 && words[0].Equals("compare", StringComparison.OrdinalIgnoreCase))
            {
                if (words.Length is < 3 or > 4) throw new ArgumentException("Use /discover compare NUMBER NUMBER, with up to three.");
                await ReadDiscoverPc(); if (discoverDay == null) await ReadDiscoverDay(); var models = new List<DiscoverModel>(); foreach (var word in words[1..]) if (await Listed(word) is { } m && models.All(x => x.Id != m.Id)) models.Add(m);
                if (models.Count > 1) PrintCompare(models); else Term.Line(Term.Paint(Term.Yellow, "  Name two different models to compare.")); return;
            }
            await ReadDiscoverPc();
            if (words.Length == 1 && int.TryParse(words[0], out _)) { if (await Listed(words[0]) is { } one) PrintDetails(one); return; }
            await ReadDiscoverDay();
            if (rest.Length == 0) PrintDay();
            else if (Discover.Parse(rest) is { Repository: { Length: > 0 } id }) { if (await Listed(id) is { } one) PrintDetails(one); }
            else await PrintSearch(Discover.Parse(rest));
        }
        catch (OperationCanceledException) { Term.Line(Term.Paint(Term.Yellow, "  Cancelled.")); }
    }
    /// <summary>The model a number of the last list or an OWNER/NAME means, with its builds' needs read.</summary>
    async Task<DiscoverModel?> Listed(string word)
    {
        DiscoverModel? m;
        if (int.TryParse(word, out int n))
        {
            if (discoverListed.Length == 0) throw new ArgumentException("List some first with /discover, or search with /discover TEXT.");
            m = n >= 1 && n <= discoverListed.Length ? discoverListed[n - 1] : throw new ArgumentException($"The last list has 1 to {discoverListed.Length}.");
        }
        else
        {
            try { m = discoverOpened.GetValueOrDefault(word) ?? await Busy("Reading " + word, (ct, _) => Reader().Model(word, ct)); } catch (Exception e) when (Hubs(e)) { m = null; if (e is HubBusyException) { Term.Line(Term.Paint(Term.Yellow, "  " + e.Message)); return null; } }
            if (m == null) { Term.Line(Term.Paint(Term.Yellow, "  Mason couldn’t find that model. ") + Dim(word + " isn’t on Hugging Face, or it didn’t answer.")); return null; }
            discoverOpened[word] = m;
        }
        await Busy("Working out what fits", async (ct, _) => { await Reader().Learn([m], 1, null, ct); return true; }); discoverFits.Clear(); return m;
    }

    string PcLine => ModelsCard.CardName(discoverPc.Room) is { Length: > 0 } card ? card + (discoverPc.Memory.GpuGiB is { } gb ? $", {Math.Round(gb).ToString("0", CultureInfo.InvariantCulture)} GB" : "")
        : discoverPc.Memory.SystemGiB > 0 ? $"{Math.Round(discoverPc.Memory.SystemGiB).ToString("0", CultureInfo.InvariantCulture)} GB of memory" : "";
    /// <summary>The day's sections with what each says beside a model's name.</summary>
    (string Title, (DiscoverHit Hit, string Size, string Word)[] Rows)[] DaySections(DiscoverHit[] all, DiscoverDay day)
    {
        (DiscoverHit, string, string) Sized(DiscoverHit h) => (h, SizeWord(h.Fit), FitWord(h.Fit));
        return new[]
        {
            ("Trending this week", Discover.Trending(all, 5).Select(Sized).ToArray()),
            ("Best at coding that fits", Discover.BestAtCoding(all, day.CodingKey).Select(h => Discover.Score(h.Model, day.CodingKey)! is var s ? (h, Discover.ScoreText(s.Value), Dim(Plain(Discover.ScoreName(s, day)))) : default).ToArray()),
            ("Small and quick", Discover.Small(all).Select(Sized).ToArray())
        }.Where(s => s.Item2.Length > 0).ToArray();
    }
    void PrintDay()
    {
        Term.Line();
        if (discoverDay is not { } day)
        {
            Term.Line("  " + Term.Paint(Term.Yellow, discoverProblem.Length > 0 ? discoverProblem : "There is no list yet.")); Term.Line(Dim("  Discover reads what is new from Hugging Face. Your own models still work: /models")); return;
        }
        var all = DayHits(); var titles = Discover.Titles(all.Select(h => h.Model.Id)); var listed = new List<DiscoverModel>(); int name = Math.Clamp(Term.Width - 40, 20, 34);
        Term.Line("  " + Term.Paint(Term.Bold, "Discover") + "   " + Dim(PcLine)); if (discoverProblem.Length > 0) Term.Line("  " + Term.Paint(Term.Yellow, $"From {day.At.ToLocalTime():d MMM}. {discoverProblem}"));
        foreach (var (title, rows) in DaySections(all, day))
        {
            Term.Line(); Term.Line("      " + Heading(title));
            foreach (var (h, size, word) in rows)
            {
                int at = listed.FindIndex(m => m.Id == h.Model.Id); if (at < 0) { at = listed.Count; listed.Add(h.Model); }
                Term.Line("  " + Term.Paint(Term.Accent, Right((at + 1).ToString(CultureInfo.InvariantCulture), 2)) + "  " + Fill(Cut(titles[h.Model.Id], name), name) + "  " + Dim(Right(size, 8)) + "  " + word);
            }
        }
        discoverListed = [.. listed]; Hints("search in plain words", "/discover reads images under 20 GB");
    }
    void Hints(string what, string example)
    {
        if (discoverListed.Length == 0) return;
        Term.Line();
        Term.Line(discoverPrints ? "  " + Term.Paint(Term.Accent, "mason discover " + discoverListed[0].Id) + Dim(" details")
            : "  " + Term.Paint(Term.Accent, "/discover 1") + Dim(" details   ") + Term.Paint(Term.Accent, "/discover get 1") + Dim(" download   ") + (what.Length > 0 ? Term.Paint(Term.Accent, example) + Dim(" " + what) : Term.Paint(Term.Accent, example)));
    }
    /// <summary>mason discover printed for a pipe or a small window: its hints name shell commands.</summary>
    bool discoverPrints;

    async Task PrintSearch(DiscoverAsk ask)
    {
        DiscoverModel[]? found = null; string problem = "";
        try
        {
            found = await Busy("Looking on Hugging Face", async (ct, _) =>
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(60));
                try { return await Reader().Search(ask, discoverDay, limit.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("slow"); }
            });
            var first = DiscoverHits(ask, DiscoverOrder.BestMatch, found);
            await Busy("Working out what fits", async (ct, _) => { await Reader().Learn(first.Matches.Concat(first.Close).Select(h => h.Model), 6, null, ct); return true; }); discoverFits.Clear();
        }
        catch (Exception e) when (Hubs(e)) { problem = e.Message == "slow" ? "Hugging Face took too long to answer." : Trouble(e); }
        var (matches, close) = DiscoverHits(ask, DiscoverOrder.BestMatch, found); int most = matches.Length; if (most > 10) matches = matches[..10]; if (close.Length > 4) close = close[..4];
        var all = matches.Concat(close).ToArray(); var titles = Discover.Titles(all.Select(h => h.Model.Id)); discoverListed = all.Select(h => h.Model).ToArray();
        int name = Math.Clamp(all.Select(h => Columns(titles[h.Model.Id])).DefaultIfEmpty(20).Max(), 18, Math.Max(20, Term.Width - 64)), maker = Math.Clamp(all.Select(h => Columns(MakerName(h.Model.Maker))).DefaultIfEmpty(8).Max(), 8, 20);
        Term.Line(); Term.Line("  " + Dim(AskLine(ask))); if (problem.Length > 0) Term.Line("  " + Term.Paint(Term.Yellow, problem + (all.Length > 0 ? " These are from today’s list." : "")));
        if (matches.Length == 0 && problem.Length == 0) Term.Line("  " + (close.Length > 0 ? "Nothing matches all of that. These come close." : "Nothing on Hugging Face matches that. Try fewer words."));
        for (int i = 0; i < matches.Length; i++)
        {
            var h = matches[i]; Term.Line();
            Term.Line("  " + Term.Paint(Term.Accent + Term.Bold, Right((i + 1).ToString(CultureInfo.InvariantCulture), 2)) + "  " + Term.Paint(Term.Bold, Fill(Cut(titles[h.Model.Id], name), name)) + "  " + Fill(Dim(Cut(MakerName(h.Model.Maker), maker)), maker) + "  " + Right(SizeWord(h.Fit), 8) + "   " + Term.Paint(ToneInk(h.Fit.Line.Tone), LowerFirst(h.Fit.Line.Text)));
            Term.Line("      " + Dim(Cut(ResultLine(h.Model), Term.Width - 8)));
        }
        if (most > matches.Length) { Term.Line(); Term.Line(Dim($"  {most - matches.Length} more match. Add a word to narrow them.")); }
        if (close.Length > 0) Term.Line();
        for (int i = 0; i < close.Length; i++) Term.Line((i == 0 ? "  Close: " : "         ") + Term.Paint(Term.Accent, Right((matches.Length + i + 1).ToString(CultureInfo.InvariantCulture), 2)) + "  " + titles[close[i].Model.Id] + Dim("  " + Cut(close[i].Miss, Math.Max(10, Term.Width - 16 - Columns(titles[close[i].Model.Id])))));
        Hints("", all.Length > 2 ? "/discover compare 1 3" : all.Length == 2 ? "/discover compare 1 2" : "/discover");
    }
    void PrintDetails(DiscoverModel m)
    {
        int width = Math.Min(92, Term.Width - 4); Term.Line(); var fit = FitHere(m);
        Term.Line("  " + Term.Paint(Term.Bold, Discover.Title(m.Id)) + "   " + Dim(AboutLine(m, licence: true)));
        if (m.Words.Length > 0) { Term.Line(); foreach (var line in Wrap(Plain(m.Words), width)) Term.Line("  " + line); }
        if (AbilityLine(m) is { Length: > 0 } can) { Term.Line(); Term.Line("  " + can); }
        Term.Line(); foreach (var line in FitLines(m, fit, IsBest(m, fit), width)) Term.Line("  " + line); if (fit.Here.Length > 0) Term.Line("  " + Term.Paint(Term.Green, fit.Here));
        var steps = Ladder(m);
        if (steps.Length > 0) { Term.Line(); Term.Line("  " + Heading("Builds")); foreach (var (label, v) in steps) Term.Line("  " + BuildLine(m, v, label, false, true)); if (Discover.Runnable(m.Build).Length is var many && many > steps.Length) Term.Line("  " + Dim($"  {many} in all, from {MakerName(m.BuildMaker)}")); }
        Term.Line(); Term.Line("  " + Heading("How it scores")); foreach (var line in ScoreLines(m)) Term.Line("  " + line);
        if (MadeLine(m) is { Length: > 0 } made) { Term.Line(); Term.Line("  " + Heading("Made from it")); Term.Line("  " + made); }
        if (discoverDay is { } day && Discover.Alike(new(m, fit), DayHits(), day) is { Length: > 0 } alike) { Term.Line(); Term.Line("  " + Heading("If you like this")); foreach (var (h, differs) in alike) Term.Line("  " + Fill(Cut(Discover.Title(h.Model.Id), 28), 30) + Dim(differs)); }
        Term.Line(); Term.Line("  " + Dim("https://huggingface.co/" + m.Id));
        if (!discoverPrints && fit.Here.Length == 0 && fit.Variant is { } best)
        {
            int at = Array.FindIndex(discoverListed, x => x.Id == m.Id); string which = at < 0 ? m.Id : (at + 1).ToString(CultureInfo.InvariantCulture);
            Term.Line("  " + Term.Paint(Term.Accent, "/discover get " + which) + Dim(" downloads the best build, ") + Term.Paint(Term.Accent, "/discover get " + which + " " + Plain(Discover.BuildName(steps.Length > 0 ? steps[^1].Variant : best)).ToLowerInvariant()) + Dim(" picks one"));
        }
    }
    string TestedHere(DiscoverModel m) => FileHere(m) is { } f && RecordOf(f)?.Jobs.Test is { } t ? ModelsPage.TestRow(t) is var r && r.Tests.Length > 0 ? r.Tests : r.Finished : "";
    List<string> CompareLines(IReadOnlyList<DiscoverModel> models, int width)
    {
        var hits = models.Select(m => new DiscoverHit(m, FitHere(m))).ToArray(); var titles = Discover.Titles(models.Select(m => m.Id)); int each = Math.Min(34, (width - 18) / Math.Max(1, hits.Length));
        var lines = new List<string> { new string(' ', 18) + string.Concat(hits.Select(h => Fill(Term.Paint(Term.Bold, Cut(titles[h.Model.Id], each - 2)), each))), new string(' ', 18) + string.Concat(hits.Select(h => Fill(Dim(Cut(MakerName(h.Model.Maker) + (h.Fit.Variant != null ? ", " + SizeWord(h.Fit) : ""), each - 2)), each))), "" };
        foreach (var row in Discover.Compare(hits, discoverDay, TestedHere))
            lines.Add(Fill(Dim(Cut(Plain(row.Name), 16)), 18) + string.Concat(row.Cells.Select((c, i) => Fill(Term.Paint(i == row.Best ? Term.Green + Term.Bold : "", Cut(Plain(c), each - 2)), each))));
        return lines;
    }
    void PrintCompare(IReadOnlyList<DiscoverModel> models) { Term.Line(); foreach (var line in CompareLines(models, Term.Width - 4)) Term.Line(("  " + line).TrimEnd()); }

    // ---- getting one ---------------------------------------------------------------------------------------------------------

    /// <summary>Puts a build in the download queue. The words say what happened; the id is null when nothing is downloading.</summary>
    (string Text, bool Good, Guid? Job) GetBuild(DiscoverModel m, HubVariant? chosen, bool quiet)
    {
        string name = Discover.Title(m.Id); var fit = FitHere(m, chosen); var file = chosen != null ? FileOf(chosen) : fit.Variant is { } own && FileOf(own) is { } exact ? exact : FileHere(m);
        if (file != null) return ($"{name} is on this computer. /models start {ModelsPage.Name(file)} loads it.", true, null);
        if (m.Build is not { } repo || fit.Variant is not { } v) return ("Nobody has made a build of " + name + " that Mason can run yet.", false, null);
        if (fit.Place == DiscoverPlace.NeedsAccess) return ($"{name} needs access. Accept its terms at https://huggingface.co/{repo.Id} and add a read token in the desktop app.", false, null);
        if (DownloadQueue(quiet) is not { } queue) return (quiet ? "Mason Agent is open and has the downloads. Get it there, or close the app first." : "", false, null);
        try
        {
            var job = queue.Enqueue(repo, v, Downloads().Folder); if (job.State is "Paused" or "Needs attention") queue.Resume(job.Id);
            return job.State == "Ready in library" ? (name + " is on this computer.", true, null) : ($"Getting {name}, {ModelsPage.Size(v.Bytes)}.", true, job.Id);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException) { return ("The download couldn’t start. " + e.Message, false, null); }
    }
    static string JobBar(ModelDownload j, int width) => Bar(width, (j.Percent / 100, Term.Accent)) + "  " + Dim($"{j.Percent.ToString("0", CultureInfo.InvariantCulture)}%, {ModelsPage.DownloadLine(j.Received, j.Total, j.State, j.BytesPerSecond)}");
    async Task DiscoverGet(string which, string build)
    {
        await ReadDiscoverPc(); if (await Listed(which) is not { } m) return; HubVariant? chosen = null;
        if (build.Length > 0)
        {
            var builds = Discover.Runnable(m.Build); bool Same(string a) => a.Equals(build, StringComparison.OrdinalIgnoreCase);
            chosen = builds.FirstOrDefault(v => Same(Discover.BuildName(v))) ?? Ladder(m).FirstOrDefault(s => Same(s.Label)).Variant ?? builds.FirstOrDefault(v => v.Name.Contains(build, StringComparison.OrdinalIgnoreCase));
            if (chosen == null) { Term.Line(Term.Paint(Term.Yellow, $"  {Discover.Title(m.Id)} has no build called {build}. ") + Dim("It has " + string.Join(", ", builds.Select(v => Plain(Discover.BuildName(v))).Distinct().Take(12)))); return; }
        }
        var (text, good, id) = GetBuild(m, chosen, false); if (text.Length == 0) return;
        if (id is not { } job || downloadQueue is not { } queue) { Term.Line("  " + (good ? text : Term.Paint(Term.Yellow, text))); return; }
        if (discoverPrints) { Term.Line("  " + Term.Paint(Term.Bold, text)); await Finish(await FollowDownload(queue, job)); return; }
        Term.Line("  " + Term.Paint(Term.Bold, text) + Dim(" Keep working, Mason says when it’s ready."));
        if (queue.Snapshot().FirstOrDefault(j => j.Id == job) is { Received: > 0 } going) Term.Line("  " + JobBar(going, 40));
        Term.Line(Dim("  /models shows how far it is and pauses it."));
        if (discoverWatched.TryAdd(job, true)) _ = Task.Run(() => SayWhenReady(queue, job, Discover.Title(m.Id)));
    }
    readonly ConcurrentDictionary<Guid, bool> discoverWatched = new();
    /// <summary>Says once, above the prompt, that a download is ready or needs attention.</summary>
    async Task SayWhenReady(ModelDownloads queue, Guid id, string name)
    {
        while (downloadQueue == queue)
        {
            await Task.Delay(500); if (queue.Snapshot().FirstOrDefault(j => j.Id == id) is not { } job) break;
            if (job.State == "Ready in library") { local = []; Term.Line("  " + Term.Paint(Term.Green, "✓ " + name + " is ready.") + Dim($" /models start {job.Name}")); break; }
            if (job.State == "Needs attention") { Term.Line("  " + Term.Paint(Term.Yellow, "The download of " + name + " stopped. ") + Dim($"{job.Detail} /models resume {job.Name} tries again.")); break; }
            if (job.State is "Cancelled" or "Paused") break;
        }
        discoverWatched.TryRemove(id, out _);
    }

    // ---- mason discover ------------------------------------------------------------------------------------------------------

    /// <summary>mason discover [TEXT]: the full-screen browser, or printed lists for text, a pipe or a small window.</summary>
    public static async Task<int> StartDiscover(string[] args)
    {
        Term.Start(); string data = Path.GetFullPath(DataHome()), text = string.Join(' ', args).Trim();
        if (args.Any(a => a.StartsWith("--", StringComparison.Ordinal))) throw new ArgumentException("Use mason discover, or mason discover TEXT.");
        var place = Directory.CreateDirectory(Path.Combine(data, "cli", "discover")).FullName; using var store = Open(data, place);
        var app = new Interactive(data, new CodeWorkspace(place), store, Fresh(store, place));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; if (app.run is { } active) try { active.Cancel(); } catch (ObjectDisposedException) { } };
        try
        {
            bool screen = text.Length == 0 && Term.Interactive && Term.Ansi && Console.WindowWidth >= 80 && Console.WindowHeight >= 20;
            if (screen) { await app.ReadDiscoverPc(); await app.DiscoverScreen(); }
            else { app.discoverPrints = true; await app.DiscoverCommand(text); if (app.discoverListed.Length == 0 && text.Length == 0 || app.SavedDownloads().Any(j => j.State == "Needs attention") && text.StartsWith("get ", StringComparison.OrdinalIgnoreCase)) return 1; }
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        finally { await app.CloseDownloads(); app.discoverHub?.Dispose(); }
    }
}
