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
    /// <summary>This computer right now, and with nothing else open when that would give back enough to speak of (docs/design/model-pages.md §5).</summary>
    DiscoverPc discoverPc = new(new PcMemory(null, 0)); DiscoverPc? discoverOpen; Reading discoverReading = new(null, []); RuntimeFacts discoverFacts = RuntimeFacts.None; bool discoverToken;
    readonly ConcurrentDictionary<(string Id, string Build, double Under, bool Alone), DiscoverFit> discoverFits = new();
    /// <summary>The models of the day's list that are here while it is read for the first time, and how many there will be.</summary>
    (DiscoverModel[] Models, int Total)? discoverArriving;
    readonly ConcurrentDictionary<string, DiscoverModel> discoverOpened = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The models of the last list, for /discover NUMBER.</summary>
    DiscoverModel[] discoverListed = [];

    DiscoverReader Reader() => discoverReader ??= new(discoverHub = Hub(), host);

    // ---- text that came from the internet ------------------------------------------------------------------------------

    /// <summary>Someone else's words without anything a terminal would act on.</summary>
    static string Plain(string text) => string.Concat(text.EnumerateRunes().Where(r => Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).Select(r => r.ToString()));
    static int Columns(Rune r) => Rune.GetUnicodeCategory(r) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format ? 0
        : r.Value is >= 0x1100 and <= 0x115F or >= 0x2E80 and <= 0xA4CF or >= 0xAC00 and <= 0xD7A3 or >= 0xF900 and <= 0xFAFF or >= 0xFE30 and <= 0xFE6F or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    static string Bare(string styled) => Regex.Replace(styled, Term.Mark + "\\[[0-9;]*m", "");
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
        var reading = await ReadMemory(local.Concat(Loaded.Select(s => s.Model)));
        discoverFacts = await Facts(Library(), CancellationToken.None); discoverToken = Downloads().ProtectedToken is { Length: > 0 }; SetRooms(reading);
    }
    void SetRooms(Reading reading)
    {
        var loaded = Loaded; HeldMemory[] all = [.. loaded.Select(s => Held(s, reading))], stay = [.. loaded.Where(s => s.Id != InUse?.Id).Select(s => Held(s, reading))]; var server = Library().LlamaServer;
        DiscoverPc Pc(GpuSample? room) => new(PcMemory.From(room ?? reading.Sample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, LlamaRuntime.BackendKey(server)), room);
        discoverReading = reading; discoverPc = Pc(ModelsCard.Room(reading.Sample, all, stay)); discoverOpen = LeastUsed.Room(host, reading.Sample, all, stay) is { } open ? Pc(open) : null;
        Reader().Engine = FitEngine.Of(server, discoverPc.Room); discoverFits.Clear();
    }
    /// <summary>The same reading, taken again: reading Hugging Face takes a while, and one that is old is no longer judged by.</summary>
    static DiscoverPc New(DiscoverPc pc) => pc.Room == null ? pc : pc with { Room = pc.Room with { At = DateTimeOffset.Now } };
    static string Trouble(Exception e) => e is HubBusyException ? e.Message : "Hugging Face didn’t answer.";
    static bool Hubs(Exception e) => e is IOException or HttpRequestException or InvalidDataException or System.Text.Json.JsonException;
    bool DayIsOld => discoverDay == null || discoverDay.Old(DateTimeOffset.UtcNow);
    static string ArrivingLine(int here, int total) => $"Reading today’s list, {here} of {total} models";
    /// <summary>The day's list: from this computer when it is fresh, else read again. The old one stays when that fails, and only
    /// what couldn't be read is asked for again.</summary>
    async Task ReadDiscoverDay()
    {
        discoverDay ??= Reader().Saved(); discoverProblem = "";
        try
        {
            if (DayIsOld) discoverDay = await Busy("Reading today’s list on Hugging Face", (ct, say) => Reader().Day(ct, (models, total) => say(ArrivingLine(models.Length, total))));
            else if (discoverDay!.Models.Any(m => m.Missed)) discoverDay = await Busy("Reading what was missing", (ct, _) => Reader().Mend(discoverDay, ct));
        }
        catch (Exception e) when (Hubs(e)) { discoverProblem = Trouble(e); }
        discoverFits.Clear();
    }
    /// <summary>The builds whose weights are read: those that would be shown first, or with <paramref name="every"/> all of them.</summary>
    Func<DiscoverModel, IEnumerable<HubVariant>> BuildsToRead(bool every)
    {
        var rooms = new[] { discoverPc, discoverOpen }.OfType<DiscoverPc>().ToArray(); var known = Reader().Known;
        return m => every ? Discover.Runnable(m.Build) : rooms.Select(pc => Discover.Fit(m, New(pc), known: known).Variant).OfType<HubVariant>().DistinctBy(v => v.Name);
    }
    /// <summary>Works out what models need. On a slow line it ends after a minute: what is known by then is shown, the rest next time.</summary>
    async Task LearnFits(IEnumerable<DiscoverModel> models, int most, bool every = false)
    {
        var wanted = models.ToArray(); var builds = BuildsToRead(every); var files = every ? FilesToMeasure(wanted) : []; const string label = "Working out what fits";
        await Busy(label, async (ct, say) =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(60));
            void Far() { int left = wanted.Count(Reader().Checking); say(wanted.Length > 1 && left > 0 ? $"{label}, {wanted.Length - left} of {wanted.Length} models" : label); }
            try { await Reader().Learn(wanted, most, Far, limit.Token, builds, TimeSpan.FromSeconds(40)); await MeasureFiles(files, limit.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return true;
        });
        FilesMeasured(files); discoverFits.Clear();
    }
    /// <summary>The builds of a model that was opened and are here: the engine is asked about them as about the others, so the list doesn't set an
    /// exact figure beside a guess.</summary>
    (LocalModel File, ModelMemoryProfile Profile, string Device, bool Cpu)[] FilesToMeasure(IEnumerable<DiscoverModel> models)
    {
        if (ModelNeeds.Tool(Library().LlamaServer) == null) return [];
        return [.. models.SelectMany(FilesHere).Where(f => f.Format == "GGUF").DistinctBy(f => f.Path).Select(f => discoverReading.Profiles.GetValueOrDefault(f.Path) is { } own && RoomFor(f, discoverReading) is { } room
            ? (f, own, room.Adapters.FirstOrDefault()?.Device ?? "", ModelsCard.OnProcessor(own, room)) : (f, null!, "", false)).Where(x => x.Item2 != null && (x.Item4 || x.Item3.Length > 0))];
    }
    async Task MeasureFiles((LocalModel File, ModelMemoryProfile Profile, string Device, bool Cpu)[] files, CancellationToken ct)
    {
        foreach (var (file, profile, device, cpu) in files) await ModelNeeds.Measure(host, file.Path, Library().LlamaServer, device, cpu, ModelNeeds.FewSizes(profile).Select(t => ("f16", t)), ct);
    }
    void FilesMeasured((LocalModel File, ModelMemoryProfile Profile, string Device, bool Cpu)[] files)
    {
        foreach (var (file, profile, device, _) in files) discoverReading.Profiles[file.Path] = profile with { Exact = ModelNeeds.For(host, file.Path, Library().LlamaServer, device) };
    }

    LocalModel? FileOf(HubVariant v) => v.Weights is { Length: > 0 } w ? local.FirstOrDefault(f => Path.GetFileName(f.Path).Equals(Path.GetFileName(w[0].Path), StringComparison.OrdinalIgnoreCase) && f.Bytes == w.Sum(x => x.Size)) : null;
    /// <summary>The model with the builds of it that are here among its own, also those its repository doesn't have (any more).</summary>
    DiscoverModel WithFilesHere(DiscoverModel m) => m.Unread ? m : Discover.WithFiles(m, FilesHere(m));
    IEnumerable<LocalModel> FilesHere(DiscoverModel m) => local.Where(f => Discover.IsFile(m, f)).OrderByDescending(f => LoadedFile(f) != null);
    LocalModel? FileHere(DiscoverModel m) => FilesHere(m).FirstOrDefault();
    /// <summary>How a model does here: the build that was named, else the one on this computer, else (or with <paramref name="best"/>) the best fit;
    /// right now, or with <paramref name="alone"/> with nothing else open.</summary>
    DiscoverFit FitHere(DiscoverModel m, HubVariant? build = null, DiscoverAsk? ask = null, bool best = false, bool alone = false)
    {
        alone &= discoverOpen != null; var pc = New(alone ? discoverOpen! : discoverPc);
        var key = (m.Id + "@" + m.Build?.Id + (m.Unread ? "?" : "") + (best ? "|best" : ""), build?.Name ?? ask?.Quant ?? "", ask?.UnderGb ?? 0, alone);
        if (discoverFits.TryGetValue(key, out var known)) return known;
        bool? Loads(string architecture) => architecture.Length == 0 ? null : discoverFacts.Loads(architecture);
        var judged = m.Build is { Gated: true } gated && discoverToken ? m with { Build = gated with { Gated = false } } : m;
        // The file that is here and was asked for; without one, the best build, which may be here too.
        if (!best && build == null) { var files = FilesHere(m).ToArray(); build = Discover.Mine(m, files, files.Length > 0 && LoadedFile(files[0]) != null, pc, Reader().Known, ask?.Quant ?? "", ask?.UnderGb); }
        build ??= Discover.Fit(judged, pc, ask?.Quant ?? "", Loads, "", Reader().Known, ask?.UnderGb).Variant;
        if (build == null) return discoverFits[key] = Discover.Fit(judged, pc, known: Reader().Known);
        var file = FileOf(build); var live = file == null ? null : LoadedFile(file);
        string here = file == null ? "" : live != null && live.Id == InUse?.Id ? "In use" : "On this computer";
        var fit = Discover.Fit(judged, build, pc, Loads, here, Reader().Known);
        // A file that is here is judged as the card does, from the file itself and what Mason has seen of it.
        if (file != null && discoverReading.Profiles.GetValueOrDefault(file.Path) is { } own && (alone ? OpenRoomFor(file, discoverReading) : RoomFor(file, discoverReading)) is { } room)
        {
            room = room with { At = DateTimeOffset.Now }; var record = RecordOf(file);
            if (Discover.Placed(build, Tiles(file, discoverReading with { Sample = room }, record), record, own, room) is { } placed) fit = placed with { Here = here };
        }
        if (file != null) fit = fit with { OnDisk = file.OnDisk };
        if (here == "In use" && live != null) fit = fit with { Room = SetupOf(live).Context };
        // Until it is worked out nothing is said; what was only estimated could be another answer.
        if (here.Length == 0 && fit.Place is DiscoverPlace.Graphics or DiscoverPlace.Split or DiscoverPlace.TooBig && (Reader().Checking(m) || discoverArriving != null && Reader().Known(m, build) == null)) fit = fit with { Checking = true };
        return discoverFits[key] = fit;
    }
    /// <summary>A build's answer with nothing else open, when it is another one than right now.</summary>
    DiscoverFit? OpenFit(DiscoverModel m, HubVariant? build = null, bool best = false)
    {
        if (discoverOpen == null) return null; var now = FitHere(m, build, best: best); var open = FitHere(m, build, best: best, alone: true); return now.Checking || open.Checking || !open.Differs(now) ? null : open;
    }
    DiscoverHit[] DayHits(bool alone = false) => discoverDay?.Models.Select(m => new DiscoverHit(m, FitHere(m, alone: alone))).ToArray() ?? [];
    bool DayDiffers => discoverOpen != null && discoverDay?.Models.Any(m => OpenFit(m) != null) == true;
    /// <summary>"9 of today’s 24 models fit right now, 17 with nothing else open."</summary>
    string CountLine => discoverOpen == null || discoverDay == null || discoverDay.Models.Any(m => FitHere(m).Checking) ? "" : Discover.FittingLine(DayHits().Select(h => h.Fit), DayHits(true).Select(h => h.Fit));
    /// <summary>What is said where the answer is another one with nothing else open: what other apps hold, and how many of the day's models fit.</summary>
    string[] AloneLines() => new[] { AppsNow, CountLine }.Where(l => l.Length > 0).ToArray();
    string AppsNow => discoverOpen is { Room: { } open } ? LeastUsed.AppsLine(discoverPc.Room, open) : "";
    string MakerName(string maker) => Plain(Reader().MakerOf(maker)?.Name is { Length: > 0 } name ? name : Discover.MakerName(discoverDay, maker));
    /// <summary>What matches on the day's list; what Hugging Face <paramref name="found"/> besides; and what comes close.</summary>
    (DiscoverHit[] Today, DiscoverHit[] More, DiscoverHit[] Close) SearchHits(DiscoverAsk ask, DiscoverOrder order, DiscoverModel[]? found)
    {
        var today = Discover.OnTheList(discoverDay?.Models ?? [], ask); var more = (found ?? []).Where(m => !today.Any(t => t.Id.Equals(m.Id, StringComparison.OrdinalIgnoreCase)));
        (DiscoverHit[] Matches, DiscoverHit[] Close) In(IEnumerable<DiscoverModel> models) => Discover.Find(models.Select(m => (m, FitHere(m, null, ask))), ask, order, discoverDay?.CodingKey ?? "", DateTimeOffset.UtcNow);
        var (own, near) = In(today); var (others, near2) = In(more); return (own, others, [.. near.Concat(near2).Take(ask.Name.Length > 0 ? 12 : 4)]);
    }

    // ---- words and lines ---------------------------------------------------------------------------------------------------

    static string ToneInk(SizeTone tone) => tone switch { SizeTone.Good => Term.Green, SizeTone.Warn => Term.Yellow, SizeTone.Bad => Term.Red, _ => Term.Dim };
    /// <summary>A model's fit in the width of a list: "256K", "slower", "in use", "too big".</summary>
    static string FitWord(DiscoverFit fit) => Term.Paint(ToneInk(fit.Line.Tone), fit.Here == "In use" ? "in use" : fit.Here.Length > 0 ? "downloaded" : ShortWord(fit));
    static string ShortWord(DiscoverFit fit) => fit.Checking ? "checking…" : fit.Place switch
    {
        DiscoverPlace.Graphics => ContextSizes.Label(fit.Room ?? 0), DiscoverPlace.Split => "slower", DiscoverPlace.TooBig => "too big", DiscoverPlace.NeedsAccess => "needs access",
        DiscoverPlace.NeedsEngine => "needs update", DiscoverPlace.Unread => "couldn’t read", _ => "no build yet"
    };
    static string LowerFirst(string text) => text.Length == 0 ? "" : char.ToLowerInvariant(text[0]) + text[1..];
    static string SizeWord(DiscoverFit fit) => fit.Variant != null ? ModelsPage.Size(fit.Bytes) : "";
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

    /// <summary>"best fit", or "best fit now" when it is another one with nothing else open; empty for a build that isn't.</summary>
    string BestWord(DiscoverModel m, DiscoverFit fit) => !fit.Wholly || FitHere(m, best: true).Variant?.Name != fit.Variant?.Name ? "" : LowerFirst(OpenFit(m, best: true) is { } open && open.Variant?.Name != fit.Variant?.Name ? BuildRow.BestNow : BuildRow.BestFit);
    /// <summary>What other apps hold and what would fit without them, where that is another answer: for the best fit another build may be it.</summary>
    IEnumerable<string> AloneLines(DiscoverModel m, DiscoverFit fit)
    {
        if (fit.Variant is not { } v || discoverOpen?.Room is not { } room || (FitHere(m, best: true).Variant?.Name == v.Name ? OpenFit(m, best: true) : OpenFit(m, v)) is not { Variant: { } other } open) yield break;
        yield return LeastUsed.AppsLine(discoverPc.Room, room); yield return "With nothing else open: " + (other.Name == v.Name ? "" : Plain(Discover.BuildName(other)) + ", ") + LowerFirst(open.Word.Text);
    }
    /// <summary>How a build sits here, with the numbers and words of the model card.</summary>
    /// <param name="alone">Say what would fit with nothing else open too; not where a column does.</param>
    List<string> FitLines(DiscoverModel m, DiscoverFit fit, int width, bool alone, string again)
    {
        var lines = new List<string>(); void Say(string text, SizeTone tone) { foreach (var line in Wrap(text, width)) lines.Add(tone == SizeTone.Good || tone == SizeTone.Plain ? Dim(line) : Term.Paint(ToneInk(tone), line)); }
        string best = BestWord(m, fit), mark = best.Length > 0 ? "   " + Term.Paint(Term.Green, best) : "";
        if (fit.Place == DiscoverPlace.Unread) { const string couldnt = "Mason couldn’t read the builds.", why = "Hugging Face didn’t answer."; if (width > 62) lines.Add(Term.Paint(Term.Yellow, couldnt) + " " + Dim(why)); else { Say(couldnt, SizeTone.Warn); Say(why, SizeTone.Plain); } lines.Add(again); return lines; }
        if (fit.Checking) { lines.Add(Dim(Term.Spinner + " Checking the fit…")); return lines; }
        if (fit.Variant is not { } v) { lines.Add(Term.Paint(Term.Bold, "No build to run yet")); Say("Nobody has made a GGUF build of this model that Mason can run. Check again in a few days.", SizeTone.Plain); return lines; }
        if (fit.Place == DiscoverPlace.NeedsEngine) Say("Your llama.cpp doesn’t know this model yet. /models runtime updates it.", SizeTone.Warn);
        var room = discoverPc.Room; var profile = Reader().Known(m, v);
        if (profile == null || ModelsCard.TotalGiB(room) <= 0)
        {
            lines.Add(Term.Paint(Term.Bold, fit.Line.Text) + mark);
            Say(m.Build is { Gated: true } && !discoverToken ? "The maker asks you to accept its terms first." : "Worked out from the file’s size. Mason checks when it loads.", SizeTone.Plain); Alone(); return lines;
        }
        room = room! with { At = DateTimeOffset.Now }; var tiles = ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, new(0, true, new())), room, _ => null, systemFreeGiB: room.SystemFreeGiB);
        int tokens = fit.Room ?? ModelsCard.Best(tiles, null).Tokens; var placed = ModelsCard.Place(profile, room, tokens, systemFreeGiB: room.SystemFreeGiB); var setup = placed.Setup; var view = ModelsCard.View(profile, room, setup);
        bool shared = setup.Gpu && ModelsCard.Shared(room); double total = setup.Gpu ? ModelsCard.TotalGiB(room) : room.SystemTotalGiB ?? 0;
        if (placed.TooBig)
        {
            var (needs, free, risk) = ModelsCard.TooBigLines(view.WholeGiB ?? 0, ModelsCard.FreeForModel(room));
            lines.Add(Term.Paint(Term.Bold, needs) + "   " + Term.Paint(Term.Red, "too big")); Say(free, SizeTone.Warn); Say(risk, SizeTone.Warn); Alone(); return lines;
        }
        lines.Add(Term.Paint(Term.Bold, ContextSizes.Label(tokens) + " context") + (fit.Wholly ? mark : "   " + Term.Paint(Term.Yellow, "slower")));
        if (view.NeedGiB is { } need && total > 0)
        {
            var (weights, context) = ModelsCard.Shares(shared ? profile : ModelsCard.Tuned(profile, setup), shared && ModelsCard.Shown(view.SystemGiB) && view.WholeGiB is { } all ? all : need, tokens, shared);
            lines.Add(Bar(Math.Min(40, width), ((setup.Gpu ? ModelsCard.AppsGiB(room) : ModelsCard.SystemUsedGiB(room)) / total, Term.Dim), (weights / total, Term.Accent), (context / total, Term.Cyan)));
        }
        if (profile.SqueezedTooFar) Say(ModelsCard.SqueezedTooFar, SizeTone.Warn);
        var place = ModelsCard.PlacementLine(setup, ModelsCard.CardName(room), view.SystemGiB, profile.Blocks, view.Known, false, shared, placed.PackOnly, ModelsCard.NoGraphics(room)); Say(place.Text, place.Tone);
        var memory = ModelsCard.MemoryLine(setup, view.NeedGiB, total, view.FreeGiB, view.AtLeast, shared, ModelsCard.InAll(view)); Say(memory.Text, memory.Tone);
        Alone(); return lines;
        void Alone() { if (alone) foreach (var text in AloneLines(m, fit)) Say(text, SizeTone.Plain); }
    }
    /// <summary>A file of the model is here, but what else there is couldn't be read.</summary>
    static IEnumerable<string> OthersUnread(DiscoverModel m, DiscoverFit fit, int width, string again) => !m.Unread || fit.Variant == null ? [] :
        [.. fit.Here.Length > 0 ? new[] { Term.Paint(Term.Green, fit.Here) } : [], "", .. Wrap("Mason couldn’t read the other builds. Hugging Face didn’t answer.", width).Select(l => Term.Paint(Term.Yellow, l)), again];
    string AbilityLine(DiscoverModel m) => string.Join("  ", Discover.CanDo(m).Select(c => Term.Paint(Term.Green, "✓") + " " + LowerFirst(c)));
    /// <summary>The builds to choose from, smallest first: name, size, what fits and a tag. <c>Two</c> has a column for right now and one
    /// for nothing else open, where some row differs and there is room for both.</summary>
    sealed record Builds(bool Two, string Heads, BuildRow[] Rows, string[] Lines) { public IEnumerable<string> Print => Heads.Length > 0 ? Lines.Prepend(Heads) : Lines; }
    Builds BuildTable(DiscoverModel m, string marked, bool all, int width, DiscoverAsk? ask = null)
    {
        var builds = Discover.Runnable(m.Build); var best = FitHere(m, null, ask, best: true); var alone = discoverOpen == null ? null : FitHere(m, null, ask, best: true, alone: true).Variant;
        BuildRow[] Rows(HubVariant? open) => Discover.Rows(builds, best.Variant, best.Wholly, open, v => v.Name == marked || FileOf(v) != null, all);
        var rows = Rows(alone); bool differs = discoverOpen != null && rows.Any(r => OpenFit(m, r.Variant) != null); if (!differs) rows = Rows(null); if (rows.Length == 0) return new(false, "", [], []);
        const string nowHead = "right now", openHead = "nothing else open";
        var cells = rows.Select(r =>
        {
            var now = FitHere(m, r.Variant); var open = differs ? FitHere(m, r.Variant, alone: true) : now; string tag = LowerFirst(r.Tag), here = LowerFirst(now.Here);
            string Tagged() => (tag.Length == 0 ? "" : Term.Paint(r.Tag == BuildRow.BestAlone ? Term.Accent : r.Tag.StartsWith("Best", StringComparison.Ordinal) || r.Tag.StartsWith("Closest", StringComparison.Ordinal) ? Term.Bold : Term.Dim, tag)) + (here.Length == 0 ? "" : (tag.Length > 0 ? Dim(", ") : "") + Term.Paint(Term.Green, here));
            return (Name: Cut(Plain(Discover.BuildName(r.Variant)), 16), Size: ModelsPage.Size(now.Bytes), Now: now, Open: open, Tag: Tagged(), Marked: r.Variant.Name == marked);
        }).ToArray();
        string Word(DiscoverFit fit, bool tight) => tight ? ShortWord(fit) : fit.Place == DiscoverPlace.NeedsEngine ? ShortWord(fit) : LowerFirst(fit.Word.Text);
        int name = cells.Max(c => Columns(c.Name)), size = cells.Max(c => Columns(c.Size)), tags = cells.Max(c => Columns(c.Tag));
        int Wide(bool two, bool tight) => 2 + name + size + (tight ? 4 : 7) + Now(two, tight) + (two ? 2 + Open(tight) : 0) + tags;
        int Now(bool two, bool tight) => Math.Max(two ? nowHead.Length : 0, cells.Max(c => Columns(Word(c.Now, tight)))); int Open(bool tight) => Math.Max(openHead.Length, cells.Max(c => Columns(Word(c.Open, tight))));
        // Two columns only where they have the room; else the line under the fit says it.
        bool two = differs && Wide(true, true) <= width, tight = Wide(two, false) > width; string Gap(int wide) => new(' ', tight ? 1 : wide); int first = Now(two, tight), second = Open(tight);
        static string Ink(DiscoverFit fit, bool now) => fit.Checking ? Term.Dim : fit.Place switch { DiscoverPlace.Graphics => now ? Term.Green : "", DiscoverPlace.Split or DiscoverPlace.NeedsAccess or DiscoverPlace.NeedsEngine => Term.Yellow, DiscoverPlace.TooBig => Term.Red, _ => Term.Dim };
        string Line((string Name, string Size, DiscoverFit Now, DiscoverFit Open, string Tag, bool Marked) c) => (c.Marked ? Term.Paint(Term.Accent, "› ") : "  ") + Fill(Term.Paint(c.Marked ? Term.Bold : "", c.Name), name) + Gap(2) + Right(c.Size, size) + Gap(3)
            + Fill(Term.Paint(Ink(c.Now, true), Word(c.Now, tight)), first) + "  " + (two ? Fill(Term.Paint(Ink(c.Open, false), Word(c.Open, tight)), second) + "  " : "") + c.Tag;
        return new(two, two ? new string(' ', 2 + name + size) + Gap(2) + Gap(3) + Dim(Fill(nowHead, first) + "  " + openHead) : "", rows, [.. cells.Select(c => Fill(Line(c), Math.Min(width, Columns(Line(c)))).TrimEnd())]);
    }
    string[] ScoreLines(DiscoverModel m)
    {
        var scores = Discover.Shown(m, discoverDay?.CodingKey ?? "");
        return [.. scores.Select(s => Fill(Cut(Plain(Discover.ScoreName(s, discoverDay)), 26), 28) + Term.Paint(Term.Bold, Discover.ScoreText(s.Value))), Dim(Discover.ReportedBy(scores, MakerName(m.Maker)))];
    }
    static string MadeLine(DiscoverModel m) => string.Join(", ", new[] { (m.Builds, "build"), (m.FineTunes, "fine-tune"), (m.AddOns, "add-on"), (m.SpeedHelpers, "speed helper") }.Where(x => x.Item1 > 0).Select(x => $"{x.Item1.ToString("N0", CultureInfo.InvariantCulture)} {x.Item2}{(x.Item1 == 1 ? "" : "s")}"));

    // ---- the command ---------------------------------------------------------------------------------------------------------

    /// <summary>/discover, /discover TEXT, /discover N [builds] and /discover get N [BUILD].</summary>
    async Task DiscoverCommand(string rest)
    {
        rest = rest.Trim(); var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries); static bool Which(string word) => int.TryParse(word, out _) || word.Contains('/');
        try
        {
            if (words.Length is 2 or 3 && words[0].Equals("get", StringComparison.OrdinalIgnoreCase) && Which(words[1])) { await DiscoverGet(words[1], words.Length > 2 ? words[2] : ""); return; }
            await ReadDiscoverPc(); bool every = words.Length == 2 && words[1].Equals("builds", StringComparison.OrdinalIgnoreCase) && Which(words[0]); string named = every ? words[0] : rest;
            if (int.TryParse(named, out _)) { discoverDay ??= Reader().Saved(); if (await Listed(named) is { } one) PrintDetails(one, every); return; }
            await ReadDiscoverDay(); var ask = Discover.Parse(named);
            if (rest.Length == 0) { if (discoverDay is { } day) await LearnFits(day.Models.OrderByDescending(m => m.Trending), DiscoverReader.DayModels); PrintDay(); }
            else if (ask.Repository is { Length: > 0 } id) { if (await Listed(id) is { } one) PrintDetails(one, every); }
            else await PrintSearch(ask, rest);
        }
        catch (OperationCanceledException) { Term.Line(Term.Paint(Term.Yellow, "  Cancelled.")); }
    }
    /// <summary>The command that tries again, as it is typed here or in a shell.</summary>
    string AgainLine(string what) => Term.Paint(Term.Accent, (discoverPrints ? "mason discover " : "/discover ") + what) + Dim(" tries again");
    /// <summary>What was missing of a model is read again; what is known of it stays when that fails.</summary>
    /// <param name="asked">What was asked for: also a repository of builds, which is then the one to read again.</param>
    async Task<DiscoverModel> Whole(DiscoverModel m, string asked)
    {
        if (!m.Missed) return m;
        try
        {
            if (await Busy("Reading the builds on Hugging Face", (ct, _) => Reader().Model(asked, ct)) is not { } read || read.Unread && !m.Unread) return m;
            if (discoverDay is { } day && read.Id.Equals(asked, StringComparison.OrdinalIgnoreCase)) discoverDay = Reader().With(day, [read]);
            discoverListed = [.. discoverListed.Select(x => x.Id.Equals(m.Id, StringComparison.OrdinalIgnoreCase) ? read : x)]; discoverFits.Clear(); return read;
        }
        catch (Exception e) when (Hubs(e)) { return m; }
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
            try { m = discoverOpened.GetValueOrDefault(word) ?? discoverDay?.Models.FirstOrDefault(x => x.Id.Equals(word, StringComparison.OrdinalIgnoreCase)) ?? await Busy("Reading " + word, (ct, _) => Reader().Model(word, ct)); }
            catch (Exception e) when (Hubs(e)) { Term.Line(); Term.Line("  " + Term.Paint(Term.Yellow, Trouble(e))); Term.Line("  " + AgainLine(word)); return null; }
            if (m == null) { Term.Line(Term.Paint(Term.Yellow, "  Mason couldn’t find that model. ") + Dim(word + " isn’t on Hugging Face.")); return null; }
        }
        m = await Whole(m, int.TryParse(word, out _) ? m.Id : word); if (!int.TryParse(word, out _) && !m.Missed) discoverOpened[word] = m;
        await LearnFits([m], 1, true); return m;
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
        Term.Line("  " + Term.Paint(Term.Bold, "Discover") + "   " + Dim(DayDiffers ? ModelsCard.FreeLine(discoverPc.Room) : PcLine)); if (discoverProblem.Length > 0) Term.Line("  " + Term.Paint(Term.Yellow, $"From {day.At.ToLocalTime():d MMM}. {discoverProblem}"));
        foreach (var (title, rows) in DaySections(all, day))
        {
            Term.Line(); Term.Line("      " + Heading(title));
            foreach (var (h, size, word) in rows)
            {
                int at = listed.FindIndex(m => m.Id == h.Model.Id); if (at < 0) { at = listed.Count; listed.Add(h.Model); }
                Term.Line("  " + Term.Paint(Term.Accent, Right((at + 1).ToString(CultureInfo.InvariantCulture), 2)) + "  " + Fill(Cut(titles[h.Model.Id], name), name) + "  " + Dim(Right(size, 8)) + "  " + word);
            }
        }
        if (CountLine is { Length: > 0 } count) { Term.Line(); foreach (var line in AloneLines()) Term.Line("  " + Dim(line)); }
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

    /// <summary>What matches on today's list is there at once; what Hugging Face has besides comes under it (docs/design/model-pages.md §3).</summary>
    async Task PrintSearch(DiscoverAsk ask, string typed)
    {
        var listed = new List<DiscoverModel>(); int name = Math.Clamp(Term.Width - 48, 20, 34); const string moreHead = "More on Hugging Face"; bool space = false;
        void Rows(string title, DiscoverHit[] hits, int most, Func<DiscoverHit, string> says)
        {
            var titles = Discover.Titles(hits.Select(h => h.Model.Id)); if (space) Term.Line(); Term.Line("  " + Term.Paint(Term.Bold, title));
            foreach (var h in hits.Take(most)) { listed.Add(h.Model); Term.Line("  " + Term.Paint(Term.Accent, Right(listed.Count.ToString(CultureInfo.InvariantCulture), 2)) + "  " + Fill(Term.Paint(Term.Bold, Cut(titles[h.Model.Id], name)), name) + "  " + says(h)); }
            if (hits.Length > most) Term.Line(Dim($"      {hits.Length - most} more match. Add a word to narrow them.")); discoverListed = [.. listed]; space = true;
        }
        static string Sized(DiscoverHit h) => Right(SizeWord(h.Fit), 8) + "  " + Term.Paint(ToneInk(h.Fit.Line.Tone), LowerFirst(h.Fit.Line.Text));
        var (today, _, close) = SearchHits(ask, DiscoverOrder.BestMatch, null); if (today.Length + close.Length > 0) { await LearnFits(today.Concat(close).Select(h => h.Model), 6); (today, _, _) = SearchHits(ask, DiscoverOrder.BestMatch, null); }
        Term.Line(); if (Discover.Chips(ask, MakerName(ask.Maker)).Any()) { Term.Line("  " + Dim(AskLine(ask))); Term.Line(); }
        if (today.Length > 0) Rows("On today’s list", today, 10, Sized);
        // The heading stands while it is asked, and goes again when there is nothing under it.
        bool stands = Term.Ansi; int tall = space ? 2 : 1; if (stands) { if (space) Term.Line(); Term.Line("  " + Term.Paint(Term.Bold, moreHead)); } void Lift() { if (stands) Term.Block([], tall); stands = false; }
        DiscoverModel[] found; DiscoverHit[] more;
        try
        {
            found = await Busy("Searching…", async (ct, _) =>
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(60));
                try { return await Reader().Search(ask, discoverDay, limit.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("slow"); }
            });
            (_, more, close) = SearchHits(ask, DiscoverOrder.BestMatch, found); if (more.Length + close.Length > 0) { await LearnFits(more.Concat(close).Select(h => h.Model), 6); (_, more, close) = SearchHits(ask, DiscoverOrder.BestMatch, found); }
        }
        catch (Exception e) when (Hubs(e))
        {
            Lift(); if (space) Term.Line(); Term.Line("  " + Term.Paint(Term.Yellow, e.Message == "slow" ? "Hugging Face took too long to answer." : Trouble(e)) + Dim(today.Length > 0 ? " There may be more than today’s list has." : " Mason couldn’t look any further than today’s list."));
            Term.Line("  " + AgainLine(typed)); return;
        }
        Lift(); if (more.Length > 0) Rows(moreHead, more, 10, Sized);
        if (close.Length > 0) { if (today.Length + more.Length == 0) Term.Line(Dim("  Nothing matches all of that. These come close.")); Rows("Close to what you asked", close, 4, h => Dim(Cut(h.Miss, Math.Max(10, Term.Width - name - 8)))); }
        else if (today.Length + more.Length == 0)
        {
            bool called = ask.Name.Length > 0; Term.Line("  " + Term.Paint(Term.Bold, called ? $"No model is called “{Plain(ask.Name)}”." : "No model has all of that."));
            Term.Line(Dim(called ? "  Mason searched today’s list and all of Hugging Face." : "  Mason looked at today’s list and what is trending on Hugging Face.")); return;
        }
        Hints("", "/discover");
    }
    void PrintDetails(DiscoverModel m, bool every)
    {
        m = WithFilesHere(m); int width = Math.Min(92, Term.Width - 4); Term.Line(); var fit = FitHere(m); int at = Array.FindIndex(discoverListed, x => x.Id == m.Id); string which = at < 0 || discoverPrints ? m.Id : (at + 1).ToString(CultureInfo.InvariantCulture);
        string command = discoverPrints ? "mason discover " : "/discover "; var builds = Discover.Runnable(m.Build); var table = BuildTable(m, fit.Variant?.Name ?? "", every, width);
        Term.Line("  " + Term.Paint(Term.Bold, Discover.Title(m.Id)) + "  " + Dim(AboutLine(m, licence: true)));
        if (!every)
        {
            if (m.Words.Length > 0) { Term.Line(); foreach (var line in Wrap(Plain(m.Words), width)) Term.Line("  " + line); }
            if (AbilityLine(m) is { Length: > 0 } can) { Term.Line(); Term.Line("  " + can); }
        }
        if (!every || builds.Length == 0) { Term.Line(); foreach (var line in FitLines(m, fit, width, false, AgainLine(which)).Concat(OthersUnread(m, fit, width, AgainLine(which)))) Term.Line("  " + line); }
        if (builds.Length > 0)
        {
            Term.Line(); if (!table.Two) Term.Line("  " + Term.Paint(Term.Bold, "Builds")); foreach (var line in table.Print) Term.Line("  " + line); string from = MakerName(m.BuildMaker);
            if (table.Rows.Length < builds.Length) { string many = "    " + Dim($"{builds.Length} in all, from {from}. "), lists = Term.Paint(Term.Accent, command + which + " builds") + Dim(" lists every one."); if (Columns(many + lists) < Term.Width) Term.Line(many + lists); else { Term.Line(many.TrimEnd()); Term.Line("    " + lists); } }
            else if (m.Build is { Id.Length: > 0 }) Term.Line("    " + Dim(Discover.HowKnown(from, Reader().Known(m, fit.Variant ?? builds[0]), false)));
            if (table.Two) { Term.Line(); foreach (var line in AloneLines()) Term.Line("  " + Dim(line)); }
        }
        if (!every)
        {
            Term.Line(); Term.Line("  " + Heading("How it scores")); foreach (var line in ScoreLines(m)) Term.Line("  " + line);
            if (MadeLine(m) is { Length: > 0 } made) { Term.Line(); Term.Line("  " + Heading("Made from it")); Term.Line("  " + made); }
            if (discoverDay is { } day && Discover.Alike(new(m, fit), DayHits(), day) is { Length: > 0 } alike) { Term.Line(); Term.Line("  " + Heading("If you like this")); foreach (var (h, differs) in alike) Term.Line("  " + Fill(Cut(Discover.Title(h.Model.Id), 28), 30) + Dim(differs)); }
            Term.Line(); Term.Line("  " + Dim("https://huggingface.co/" + m.Id));
        }
        if (fit.Variant is not { } shown) return;
        // One way to get what is marked, and one to get another: the choice stays open also when a build is here.
        string get = discoverPrints ? "mason discover get " : "/discover get "; var hints = new List<string>(); int row = Array.FindIndex(table.Rows, r => r.Variant.Name == shown.Name);
        if (fit.Here.Length == 0) hints.Add(Term.Paint(Term.Accent, get + which) + Dim(fit.Wholly ? " gets the best fit" : " gets the closest fit")); else if (fit.Here != "In use" && !discoverPrints && FileOf(shown) is { } file) hints.Add(Term.Paint(Term.Accent, "/models start " + (Array.IndexOf(local, file) + 1)) + Dim(" loads it"));
        if (table.Rows.Skip(row + 1).Concat(table.Rows.Take(Math.Max(0, row)).Reverse()).FirstOrDefault(r => FileOf(r.Variant) == null) is { } other) hints.Add(Term.Paint(Term.Accent, get + which + " " + Plain(Discover.BuildName(other.Variant)).ToLowerInvariant()) + Dim(" gets another"));
        if (hints.Count == 0) return;
        Term.Line(); if (Columns(string.Join("   ", hints)) <= Term.Width - 4) Term.Line("  " + string.Join("   ", hints)); else foreach (var hint in hints) Term.Line("  " + hint);
    }

    // ---- getting one ---------------------------------------------------------------------------------------------------------

    /// <summary>Puts a build in the download queue. The words say what happened; the id is null when nothing is downloading.</summary>
    (string Text, bool Good, Guid? Job) GetBuild(DiscoverModel m, HubVariant? chosen, bool quiet)
    {
        string name = Discover.Title(m.Id); var fit = FitHere(m, chosen); var file = chosen != null ? FileOf(chosen) : fit.Variant is { } own && FileOf(own) is { } exact ? exact : FileHere(m);
        if (file != null) return ($"{name} {Plain(BuildOf(file))} is on this computer. " + (discoverPrints ? "Mason loads it with " : "") + $"/models start {Array.IndexOf(local, file) + 1}" + (discoverPrints ? "." : " loads it."), true, null);
        if (m.Unread) return ("Mason couldn’t read the builds of " + name + ". Hugging Face didn’t answer.", false, null);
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
    static string JobBar(ModelDownload j, int width) => Bar(width, (j.Percent / 100, Term.Accent)) + "  " + Dim($"{j.Percent.ToString("0", CultureInfo.InvariantCulture)}%, {DownloadProgress(j)}");
    async Task DiscoverGet(string which, string build)
    {
        await ReadDiscoverPc(); if (await Listed(which) is not { } m) return; HubVariant? chosen = null;
        if (build.Length > 0)
        {
            var builds = Discover.Runnable(m.Build); bool Same(string a) => a.Equals(build, StringComparison.OrdinalIgnoreCase);
            chosen = builds.FirstOrDefault(v => Same(Discover.BuildName(v))) ?? BuildTable(m, "", false, 200).Rows.FirstOrDefault(r => Same(r.Tag))?.Variant ?? builds.FirstOrDefault(v => v.Name.Contains(build, StringComparison.OrdinalIgnoreCase));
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
