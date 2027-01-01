using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// The Models page in the terminal (docs/design/models-page.md, "Terminal"): /models shows the model in use, the other
/// loaded ones and the files on this computer; /models library, picks, tests and connections print the page's lists with
/// the same words; /thinking sets how much the model thinks in this session.
/// </summary>
internal sealed partial class Interactive
{
    /// <summary>One file with what it declares, how it fits with the setup it would load with, and why it can't run here (null when it can).</summary>
    sealed record FileRow(LocalModel Model, ModelDeclaration? Declared, string? Specialty, ModelRecord? Record, bool? Reads, LaunchPreset Setup, ContextTile[] Tiles, string? Cant);
    /// <summary>The last listing was of files, so /model NUMBER means a file; otherwise it means a connection of /model.</summary>
    bool filesListed;

    // ---- loaded models and the one in use ----------------------------------------------------------------------

    /// <summary>The models this session loaded and still runs.</summary>
    ServedModel[] Loaded => serving?.Running.Where(s => s.Owner.IsRunning).ToArray() ?? [];
    /// <summary>The model in use when this session loaded it; null when it is a connected server or there is none.</summary>
    ServedModel? InUse => profile is { } used ? Loaded.FirstOrDefault(s => s.Profile.Id == used.Id) : null;
    ServedModel? LoadedFile(LocalModel model) => Loaded.FirstOrDefault(s => s.Model.Path.Equals(model.Path, StringComparison.OrdinalIgnoreCase));
    string NameOf(AiEndpointProfile used) => Loaded.FirstOrDefault(s => s.Profile.Id == used.Id) is { } live ? ModelsPage.Name(live.Model) : used.DisplayName;

    /// <summary>Uses a model this session loaded, from the next message on.</summary>
    void Use(ServedModel live)
    {
        profile = live.Profile; key = ""; pinnedProfile = null; needsModelChoice = false;
        session.Model = live.Profile.Id; store.Save(session);
        if (conversation != null) { conversation.ProfileId = live.Profile.Id; SaveChats(); }
    }

    static LaunchPreset SetupOf(ServedModel live) => new(live.Options?.ContextTokens ?? new ModelLaunchOptions().ContextTokens, live.OnGpu, live.Options?.Cache ?? new()) { ByHand = live.Options?.ByHand ?? false };
    ModelMemoryProfile? Tuned(LocalModel model, LaunchPreset setup, Reading reading) => ModelsCard.Tuned(reading.Profiles.GetValueOrDefault(model.Path), setup, HistoryOf(model, setup, reading));
    FitHistory? HistoryOf(LocalModel model, LaunchPreset setup, Reading reading) =>
        setup.Gpu ? FitHistory.Open(host, model, Library().LlamaServer, FitHistory.Device(reading.Sample), setup.Cache ?? new()) : null;
    /// <summary>The graphics memory a loaded model holds: measured while it loaded, else the estimate for its setup.</summary>
    double HeldGiB(ServedModel live, Reading reading) => (live.OnGpu ? live.MemoryGiB : null)
        ?? ModelMemory.Assess(Tuned(live.Model, SetupOf(live), reading), null, SetupOf(live).Context).LowGiB ?? 0;
    HeldMemory Held(ServedModel live, Reading reading) => new(HeldGiB(live, reading), live.Options?.Device ?? "", !live.OnGpu);
    /// <summary>The graphics reading as it will be when a model loads: the models that stay and other apps keep theirs.</summary>
    GpuSample? RoomFor(LocalModel model, Reading reading, bool alongside = false)
    {
        var (sample, loaded, stays) = Around(model, reading, alongside); return ModelsCard.Room(sample, loaded, stays, reading.Profiles.GetValueOrDefault(model.Path));
    }
    /// <summary>The same with nothing else open (docs/design/model-pages.md §5); null when that gives back too little to speak of.</summary>
    GpuSample? OpenRoomFor(LocalModel model, Reading reading)
    {
        var (sample, loaded, stays) = Around(model, reading, false); return LeastUsed.Room(host, sample, loaded, stays, reading.Profiles.GetValueOrDefault(model.Path));
    }
    (GpuSample? Sample, HeldMemory[] Loaded, HeldMemory[] Stays) Around(LocalModel model, Reading reading, bool alongside)
    {
        var loaded = Loaded; var leaves = LoadedFile(model) ?? (alongside ? null : InUse);
        return (model.Format == "GGUF" ? reading.Sample : EngineDevices.ForTransformers(reading.Sample), [.. loaded.Select(s => Held(s, reading))], [.. loaded.Where(s => s.Id != leaves?.Id).Select(s => Held(s, reading))]);
    }
    /// <summary>The file's sizes, each as it would sit wholly on the graphics card. The reading's sample is the room it loads into.</summary>
    ContextTile[] Tiles(LocalModel model, Reading reading, ModelRecord? record, params int[] also)
    {
        var whole = new LaunchPreset(0, true, new()); var tuned = Tuned(model, whole, reading); var history = HistoryOf(model, whole, reading);
        return ModelsCard.Tiles(reading.Profiles.GetValueOrDefault(model.Path), tuned, reading.Sample, t => ModelsCard.Past(record, history, whole, t), model.Format == "GGUF", history, reading.Sample?.SystemFreeGiB, also);
    }
    /// <summary>Where Mason puts a size of this file in the room the reading's sample describes.</summary>
    Placement PlaceFor(LocalModel model, Reading reading, int tokens, FitChoice choice) =>
        ModelsCard.Place(reading.Profiles.GetValueOrDefault(model.Path), reading.Sample, tokens, choice, model.Format == "GGUF", HistoryOf(model, new(tokens, true, new()), reading), reading.Sample?.SystemFreeGiB,
            ModelsCard.Past(RecordOf(model), HistoryOf(model, new(tokens, true, new()), reading), new(tokens, true, new()), tokens) == true);

    async Task<(FileRow[] Rows, Reading Reading)> FileRows()
    {
        if (local.Length == 0) await Scan();
        var reading = await ReadMemory(local);
        var settings = Library(); var facts = await Facts(settings, CancellationToken.None); bool managed = LlamaRuntime.IsManaged(settings.LlamaServer); var lacks = LlamaRuntime.Lacks(host, settings.LlamaServer);
        var rows = await Task.Run(() => local.Select(m =>
        {
            var about = m.Launchable ? ModelAbilities.Describe(m) : default;
            var record = RecordOf(m); var memory = reading.Profiles.GetValueOrDefault(m.Path);
            var room = reading with { Sample = RoomFor(m, reading) };
            string? cant = !m.Launchable ? ModelCompatibility.Assess(m, facts) is { Reason.Length: > 0 } verdict ? verdict.Reason : m.Support
                : !Startable(m) ? "Load it in the desktop app." : ModelCompatibility.Pick(m, facts, settings.LlamaServer, managed) is { CanPick: false } pick ? pick.Text : null;
            ContextTile[] tiles = m.Launchable ? Tiles(m, room, record) : [];
            var setup = LoadedFile(m) is { } live ? SetupOf(live) : StartSetup(m, room);
            bool off = LoadedFile(m)?.ReaderNote != null || lacks.Contains(m.Path); var declared = off ? ModelsCard.WithoutReader(about.Merged) : about.Merged;
            return new FileRow(m, declared, about.Specialty, record, ModelsCard.ReadsImages(declared, memory?.ReaderSees == true && !off), setup, tiles, cant);
        }).ToArray());
        return (rows, reading);
    }
    static string Cell(string text, int width) => Term.Clip(text, width).PadRight(width);

    // ---- /models -----------------------------------------------------------------------------------------------

    /// <summary>/models: the model in use, then the other loaded ones.</summary>
    async Task InUseSummary()
    {
        NewerInPlace(); var (rows, reading) = await FileRows(); await LookForNewer();
        Term.Line();
        if (InUse is { } live && rows.FirstOrDefault(r => r.Model.Path.Equals(live.Model.Path, StringComparison.OrdinalIgnoreCase)) is { } row)
        {
            var setup = SetupOf(live); var name = ModelsPage.Name(live.Model);
            var memory = reading.Profiles.GetValueOrDefault(live.Model.Path); var room = RoomFor(live.Model, reading); var view = ModelsCard.View(memory, room, setup, HistoryOf(live.Model, setup, reading));
            Term.Line("  " + Term.Paint(Term.Green, "● " + ModelsCard.StateLine(ModelCardState.InUse, name)) + "  " + Term.Paint(Term.Bold, name)
                + Term.Paint(Term.Dim, "  " + string.Join(" · ", new[] { ModelLadder.QuantLabel(live.Model), ModelsPage.Size(live.Model.OnDisk), ModelLadder.Label(setup.Context) + " context" }.Where(x => !string.IsNullOrEmpty(x)))));
            Term.Line("  " + string.Join(Term.Paint(Term.Dim, " · "), ModelsCard.Abilities(row.Declared, row.Specialty, memory?.ReaderSees == true && live.ReaderNote == null).Select(a => a.Can ? a.Text : Term.Paint(Term.Yellow, a.Text))));
            // Squeezed too far: that line stands alone, in the warning colour.
            var coding = ModelsCard.CodingLine(setup.Context, row.Record, memory); if (memory?.SqueezedTooFar == true) Term.Line("  " + Term.Paint(Term.Yellow, coding.Text));
            double held = HeldGiB(live, reading), total = live.OnGpu ? ModelsCard.TotalGiB(room) : room?.SystemTotalGiB ?? 0; bool shared = live.OnGpu && ModelsCard.Shared(room); var chip = ModelsCard.CardName(room);
            Term.Line(Term.Paint(Term.Dim, "  " + string.Join(" · ", new[] { memory?.SqueezedTooFar == true ? "" : coding.Text, ModelsCard.PlacementLine(setup, chip, view.SystemGiB, memory?.Blocks ?? 0, view.Known, shared: shared, noGraphics: ModelsCard.NoGraphics(room)).Text,
                ModelsCard.MemoryLine(setup, live.OnGpu && held > 0 ? held : view.NeedGiB, total, double.MaxValue, view.AtLeast, shared, ModelsCard.InAll(view)).Text }.Where(x => x.Length > 0))));
            if (total > 0 && live.OnGpu)
            {
                var (model, window) = ModelsCard.Shares(Tuned(live.Model, setup, reading), held, setup.Context);
                var others = Loaded.Where(s => s.Id != live.Id).Select(s => (ModelsPage.Name(s.Model), HeldGiB(s, reading))).ToArray();
                if (ModelsCard.Sentence(new(total, ModelsCard.AppsGiB(room), model, window, others), null, view.SystemGiB, shared ? chip : "") is { Length: > 0 } says) Term.Line(Term.Paint(Term.Dim, "  " + says));
            }
            if (NewerLine(live.Model) is { } newer) Term.Line("  " + newer);
            // What it could hold, said only where that is another answer.
            if (OpenRoomFor(live.Model, reading) is { } open)
            {
                var alone = Tiles(live.Model, reading with { Sample = open }, row.Record); int best = ModelsCard.Best(alone, row.Record).Tokens, now = ModelsCard.Best(row.Tiles, row.Record).Tokens;
                if (alone.FirstOrDefault(t => t.Tokens == best)?.Sits == true && (best != now || row.Tiles.FirstOrDefault(t => t.Tokens == now)?.Sits != true)) Term.Line(Dim("  With nothing else open: ") + ModelLadder.Label(best) + " context");
            }
        }
        else if (profile is { } connected) Term.Line("  " + Term.Paint(Term.Green, "● In use") + "  " + Term.Paint(Term.Bold, connected.DisplayName) + Term.Paint(Term.Dim, "  connected at " + connected.Endpoint));
        else
        {
            Term.Line("  " + Term.Paint(Term.Bold, "No model is loaded"));
            var best = rows.Where(r => r.Cant == null && ModelsCard.ForCode(r.Model, r.Declared, r.Specialty) && r.Tiles.Any(t => t.Good)).OrderByDescending(r => r.Record?.Jobs.Coding.Completed ?? 0).ThenByDescending(r => r.Model.Bytes).FirstOrDefault();
            Term.Line(Term.Paint(Term.Dim, best != null ? $"  {ModelsPage.Name(best.Model)} is on this computer. {ModelsCard.Short(best.Tiles, best.Record).Text}. /models start {Array.IndexOf(local, best.Model) + 1} loads it." : "  /models picks finds one that fits this computer."));
        }
        foreach (var other in Loaded.Where(s => s.Profile.Id != profile?.Id))
            Term.Line("  " + Term.Paint(Term.Green, "○ Loaded") + "  " + ModelsPage.Name(other.Model) + Term.Paint(Term.Dim, $"  {ModelLadder.Label(SetupOf(other).Context)} · /model {Array.FindIndex(local, m => m.Path.Equals(other.Model.Path, StringComparison.OrdinalIgnoreCase)) + 1} uses it"));
        DownloadsSection();
    }

    /// <summary>/models builds [NUMBER]: the builds of the model in use, or of a file, with what fits (docs/design/model-pages.md §6).</summary>
    async Task BuildsCommand(string which)
    {
        await ReadDiscoverPc(); var file = InUse?.Model;
        if (which.Length > 0) file = int.TryParse(which, out int n) && n >= 1 && n <= local.Length ? local[n - 1] : throw new ArgumentException("Use /models builds, or /models builds NUMBER from /models library.");
        if (file == null) { Term.Line("  " + (profile is { } connected ? connected.DisplayName + " is a connected server, so Mason doesn’t know its builds." : "No model is loaded.") + Dim(" /models builds NUMBER shows those of a file.")); return; }
        if (file.Format != "GGUF") { Term.Line("  " + ModelsPage.Name(file) + Dim(" has no other builds. It is a Transformers folder.")); return; }
        discoverDay ??= Reader().Saved(); var repository = ModelLadder.Repository(file); string problem = "";
        DiscoverModel? Family() => discoverOpened.Values.Concat(discoverDay?.Models ?? []).FirstOrDefault(m => !m.Unread && (repository != null ? m.Build is { } build && build.Id.Equals(repository, StringComparison.OrdinalIgnoreCase) : Discover.IsFile(m, file)));
        if (Family() == null && repository != null)
            try
            {
                if (await Busy("Reading the builds on Hugging Face", (ct, _) => Reader().Model(repository, ct)) is not { } read) problem = repository + " isn’t on Hugging Face any more.";
                else { discoverOpened[repository] = read; if (read.Unread) problem = "Hugging Face didn’t answer."; }
            }
            catch (Exception e) when (Hubs(e)) { problem = Trouble(e); }
        var family = Family(); var files = local.Where(f => f.Format == "GGUF" && f.Launchable && (f.Path == file.Path || ModelsPage.Name(f).Equals(ModelsPage.Name(file), StringComparison.OrdinalIgnoreCase) || family != null && Discover.IsFile(family, f))).ToArray();
        var model = Discover.WithFiles(family ?? new DiscoverModel { Id = ModelsPage.Name(file), Architecture = file.Architecture, Parameters = file.Parameters ?? 0 }, files);
        if (family != null) await LearnFits([family], 1, true);
        var builds = Discover.Runnable(model.Build); var mine = builds.FirstOrDefault(v => FileOf(v)?.Path == file.Path); var table = BuildTable(model, mine?.Name ?? "", true, Term.Width - 4);
        Term.Line(); Term.Line("  " + Term.Paint(Term.Bold, ModelsPage.Name(file)) + Dim("   " + ModelsCard.BuildsHere(builds.Count(v => FileOf(v) != null), family != null ? builds.Length : null))); Term.Line();
        foreach (var line in table.Print) Term.Line("  " + line);
        if (family?.Build is { } repo && builds.Length > 0) Term.Line("    " + Dim(Discover.HowKnown(MakerName(family.BuildMaker), Reader().Known(family, mine ?? builds[0]), false)));
        if (table.Two && AppsNow is { Length: > 0 } apps) Term.Line("  " + Dim(apps));
        if (problem.Length > 0) { Term.Line(); Term.Line("  " + Term.Paint(Term.Yellow, "Mason couldn’t read the other builds. ") + Dim(problem)); if (!problem.Contains("any more")) Term.Line("  " + Term.Paint(Term.Accent, "/models builds" + (which.Length > 0 ? " " + which : "")) + Dim(" tries again")); }
        var hints = new List<string>(); if (NewerLine(file) is { } newer) hints.Add(newer);
        if (files.FirstOrDefault(f => f.Path != InUse?.Model.Path && Startable(f)) is { } other) hints.Add(Term.Paint(Term.Accent, $"/models start {Array.IndexOf(local, other) + 1}") + Dim((InUse != null ? " switches to " : " loads ") + Plain(BuildOf(other))));
        if (family?.Build is { Id.Length: > 0 } get && table.Rows.FirstOrDefault(r => r.Tag is BuildRow.BestFit or BuildRow.BestNow && FileOf(r.Variant) == null) is { } best) hints.Add(Term.Paint(Term.Accent, $"/discover get {get.Id} {Plain(Discover.BuildName(best.Variant)).ToLowerInvariant()}") + Dim(" gets the best fit"));
        else if (family?.Build is { Id.Length: > 0 } any && table.Rows.FirstOrDefault(r => FileOf(r.Variant) == null) is { } next) hints.Add(Term.Paint(Term.Accent, $"/discover get {any.Id} {Plain(Discover.BuildName(next.Variant)).ToLowerInvariant()}") + Dim(" gets another"));
        if (hints.Count > 0) { Term.Line(); foreach (var hint in hints) Term.Line("  " + hint); }
    }
    static string BuildOf(LocalModel m) => Discover.BuildName(new HubVariant(Path.GetFileName(m.Path), "GGUF", [new(Path.GetFileName(m.Path), m.Bytes, "", true)], ""));

    /// <summary>The Files and Engine panels in two lines; a disk that is nearly full or an unused graphics chip is said in amber.</summary>
    async Task PanelLines()
    {
        var (rows, reading) = await FileRows(); var shown = rows.Where(r => r.Model.Role != AgentRole.Projector).ToArray(); var server = Library().LlamaServer;
        void Say(string text, string warn, string command)
        {
            int room = Math.Max(1, 58 - text.Length - (warn.Length > 0 ? warn.Length + 3 : 0));
            Term.Line("  " + text + (warn.Length > 0 ? " · " + Term.Paint(Term.Yellow, warn) : "") + new string(' ', room) + Term.Paint(Term.Dim, command));
        }
        var disk = ModelPanels.DiskOf(Downloads().Folder, SavedDownloads(), shown.Where(r => r.Model.Launchable && r.Cant == null).Select(r => r.Model.OnDisk));
        string files = "Files · " + (shown.Length == 0 ? "No models yet" : ModelsPage.Count(shown.Length, LocalModel.Together(shown.Select(r => r.Model))));
        Term.Line(); Say(disk.Low || disk.Foot.Length == 0 ? files : files + " · " + disk.Foot, disk.Title, "/models library");
        bool installed = File.Exists(server); var have = installed ? await LlamaRuntime.Inspect(server, CancellationToken.None) : null; var check = LlamaRuntime.LoadCheck(host);
        var notice = LlamaRuntime.Notice(have, check); var problem = installed ? ModelsCard.Problem(reading.Sample, null, Mason.Code.ContextSizes.CodingFloor()) : null;
        bool current = notice == null && LlamaRuntime.IsManaged(server) && check.Build is { } latest && have?.Build >= latest && check.Backend == LlamaRuntime.BackendKey(server);
        Say("Engine · " + ModelPanels.EngineLine(installed, have?.Build, have?.Backend, problem == null ? notice?.New : null, problem == null && current), problem?.Title ?? "", "/models runtime");
    }

    static IEnumerable<T> ModelPage<T>(T[] items, int page, int size)
    {
        int pages = Math.Max(1, (items.Length + size - 1) / size);
        if (page > pages) throw new ArgumentException($"Choose a page from 1 to {pages}.");
        if (pages > 1) Term.Line(Term.Paint(Term.Dim, $"  Page {page} of {pages} · --page NUMBER"));
        return items.Skip((page - 1) * size).Take(size);
    }

    /// <summary>/models library [--images]: every file, six at a time. One Mason can't run stays listed and says why.</summary>
    async Task LibraryTable(bool images, int page)
    {
        var (rows, _) = await FileRows(); await LookForNewer();
        filesListed = true;
        // An image reader belongs to the model beside it, so it is counted here and listed by /models all.
        var shown = rows.Where(r => r.Model.Role != AgentRole.Projector).ToArray();
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold, "On this computer") + Term.Paint(Term.Dim, "  " + ModelsPage.Count(shown.Length, LocalModel.Together(shown.Select(r => r.Model))) + (images ? $" · {shown.Count(r => r.Reads == true)} read images" : "")));
        if (shown.Length == 0) { Term.Line(Term.Paint(Term.Dim, "  No model files yet. /models picks suggests one that fits · /models folders add PATH looks in another folder.")); return; }
        Term.Line(Term.Paint(Term.Dim, "     " + Cell("MODEL", 48) + Cell("READS IMAGES", 14) + Cell("CONTEXT THAT FITS", 23) + Cell("SPEED", 15) + "SIZE"));
        foreach (var r in ModelPage(shown.Where(r => !images || r.Reads == true).ToArray(), page, 6))
        {
            string mark = LoadedFile(r.Model) is { } live ? live.Profile.Id == profile?.Id ? "In use" : "Loaded" : "";
            string name = Term.Clip((ModelsPage.Name(r.Model) + " " + ModelLadder.QuantLabel(r.Model)).Trim(), mark.Length > 0 ? 39 : 47);
            string cell = name + (mark.Length > 0 ? "  " + Term.Paint(Term.Green, mark) : "") + new string(' ', 48 - name.Length - (mark.Length > 0 ? mark.Length + 2 : 0));
            string number = $"  {Array.IndexOf(local, r.Model) + 1,2} ";
            if (!r.Model.Launchable) { Term.Line(number + cell + Term.Paint(Term.Yellow, Term.Clip(r.Cant ?? "", 51).PadRight(52)) + ModelsPage.Size(r.Model.OnDisk)); continue; }
            var fit = ModelsCard.Short(r.Tiles, r.Record);
            Term.Line(number + cell + Cell(ModelsCard.ImagesCell(r.Reads), 14) + Term.Paint(fit.Good ? Term.Green : Term.Yellow, Cell(fit.Text, 23)) + Term.Paint(Term.Dim, Cell(ModelRecords.SpeedCell(r.Record), 15)) + ModelsPage.Size(r.Model.OnDisk));
            if (r.Cant != null) Term.Line("       " + Term.Paint(Term.Yellow, r.Cant));
            if (NewerLine(r.Model) is { } newer) Term.Line("       " + newer);
        }
        Term.Line(Term.Paint(Term.Dim, "  /models start NUMBER loads one and stops the one in use · add --alongside to keep both · /help lists the rest"));
    }

    /// <summary>/models picks: suggested downloads that fit this computer, five at a time.</summary>
    async Task PicksTable(bool smallest, int page)
    {
        var (rows, reading) = await FileRows();
        var pc = PcMemory.From(reading.Sample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, LlamaRuntime.BackendKey(Library().LlamaServer));
        using var hub = Hub();
        bool Own(string id) => rows.Any(r => r.Record is { Jobs.Coding.Completed: > 0 } && id.Split('/').Last().StartsWith(ModelsPage.Name(r.Model).Split('-')[0], StringComparison.OrdinalIgnoreCase));
        var options = (await Busy("Finding models that fit this PC…", (ct, say) => ModelsPage.Picks(hub, host, pc, Own, say, ct))).Select(o => o.Option).ToList();
        var ranked = ModelsPage.Choose(options);
        Term.Line();
        Term.Line(Term.Paint(Term.Dim, "  THIS PC  ") + (pc.GpuName.Length > 0 ? pc.GpuName : "System memory") + Term.Paint(Term.Dim, $" · about {pc.PickBudgetGiB:0.0} GB available for a model"));
        if (ranked.Length == 0) Term.Line(Term.Paint(Term.Yellow, "  No fitting model found. Try /models search TEXT."));
        foreach (var pick in ModelPage(smallest ? ranked.OrderBy(p => p.Variant.Bytes).ToArray() : ranked, page, 5))
        {
            Term.Line();
            if (pick == ranked[0]) Term.Line("  " + Term.Paint(Term.Accent, "TOP PICK"));
            Term.Line("  " + Term.Paint(Term.Bold, pick.Name) + Term.Paint(Term.Dim, $"  {pick.Publisher} · {QuickSetup.Quant(pick.Variant.Name)} · {ModelsPage.Size(pick.Variant.Bytes)}"));
            Term.Line("  " + Term.Paint(pick.Fit == PcFitKind.OnGraphicsCard ? Term.Green : Term.Yellow, pick.Estimate) + Term.Paint(Term.Dim, " · " + ModelsPage.Declares(pick.ToolCalls, pick.Thinking) + (pick.PictureReader ? " · reads images" : "")));
            Term.Line(Term.Paint(Term.Dim, $"  /models download {pick.Repository} {pick.Variant.Name}"));
        }
        Term.Line();
        Term.Line(Term.Paint(Term.Dim, "  " + ModelsPage.PicksFootnote));
    }

    // ---- thinking ----------------------------------------------------------------------------------------------

    /// <summary>/thinking and /reasoning: how much the model thinks in this session (or chat). It never reloads the model.</summary>
    void Thinking(string rest)
    {
        bool code = conversation == null;
        string now = CodeThinking.Normalize(code ? session.Reasoning : conversation!.Generation.Reasoning), words = string.Join("|", CodeThinking.Choices);
        if (rest.Trim().Length > 0)
        {
            if (!CodeThinking.Valid(rest)) throw new ArgumentException("Use /thinking " + words + ".");
            now = CodeThinking.Normalize(rest);
            if (code) { session.Reasoning = now; store.Save(session); } else { conversation!.Generation.Reasoning = CodeThinking.ForChat(now); SaveChats(); }
        }
        bool quiet = profile is { } used && ModelAbilities.Describe(used).Merged is { } declared && !ModelsCard.Thinks(declared);
        Term.Line("  Thinking: " + Term.Paint(Term.Bold, CodeThinking.Label(now)) + Term.Paint(Term.Dim, " · " + CodeThinking.Hint(now, code) + (rest.Trim().Length > 0 ? "" : " · /thinking " + words)));
        if (quiet) Term.Line(Term.Paint(Term.Dim, "  " + NameOf(profile!) + " doesn't say it thinks, so this may change nothing until you switch model."));
    }

    // ---- when the model can't read images ----------------------------------------------------------------------

    /// <summary>Requests waiting for an answer about images. The engine asks on its thread; the console answers on this one.</summary>
    readonly Queue<TaskCompletionSource> imageAsks = new();
    Task OfferImages(CancellationToken token)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        token.Register(() => done.TrySetCanceled(token));
        lock (imageAsks) imageAsks.Enqueue(done);
        return done.Task;
    }
    /// <summary>The app's card in words: keep going without looking, or switch to a model that reads images and carry on.</summary>
    async Task AskForImages(SessionModel model, CodeEngine engine, CancellationToken token)
    {
        if (profile is not { } asked) return;
        try
        {
            var (rows, _) = await FileRows();
            static int Fits(FileRow r) => r.Tiles.LastOrDefault(t => t.Good)?.Tokens ?? 0;
            var other = ModelsCard.Seeing(rows.Where(r => r.Cant == null || LoadedFile(r.Model) != null).Select(r => (r, r.Reads, LoadedFile(r.Model) != null, Fits(r), r.Model.Bytes)));
            Term.Line();
            Term.Line("  " + Term.Paint(Term.Bold, ModelsCard.CantSeeTitle(NameOf(asked))));
            Term.Line("  " + ModelsCard.CantSee(other == null ? null : ModelsPage.Name(other.Model), other == null || Fits(other) == 0 ? null : ModelLadder.Label(Fits(other)))
                + (other == null ? Term.Paint(Term.Dim, " /models search vision finds one.") : ""));
            Term.Write("  " + Term.Paint(Term.Accent, "k") + " keep going without" + (other != null ? "   " + Term.Paint(Term.Accent, "s") + " switch model" : "") + "  " + Term.Paint(Term.Accent, "› "));
            bool change = Choose(other != null ? "ks\x1b" : "k\x1b", token) == 's';
            Term.Line(change ? "switch model" : "keep going without");
            if (!change) return;
            if (LoadedFile(other!.Model) is { } live) Use(live); else await StartModel(other.Model, other.Setup);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Red, "  ✗ " + error.Message)); }
        finally
        {
            profile ??= asked;
            if (profile.Id != asked.Id) { model.SwitchTo(profile, key); engine.ModelName = NameOf(profile); }
        }
    }

    // ---- connections -------------------------------------------------------------------------------------------

    /// <summary>/models connections [add URL [MODEL]]: servers found on this PC's usual ports and the saved connections; add
    /// saves a server with its model, which /model and the desktop app's Connections editor then list too.</summary>
    async Task ConnectionsTable(string argument)
    {
        if (argument.StartsWith("add", StringComparison.OrdinalIgnoreCase))
        {
            var words = argument[3..].Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length == 0) throw new ArgumentException("Use /models connections add http://127.0.0.1:PORT/ [MODEL]");
            var endpoint = LocalAiClient.ValidateEndpoint(words[0]).AbsoluteUri;
            await AddConnection(endpoint, words.Length > 1 ? words[1] : null);
            return;
        }
        using var client = new LocalAiClient();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var found = await Busy("Looking for model servers on this PC…", (ct, _) => client.Detect(ct));
        double seconds = clock.Elapsed.TotalSeconds;
        List<AiEndpointProfile> saved; string? unread = null;
        try { saved = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch (IOException e) { saved = []; unread = e.Message; }
        Term.Line();
        if (unread != null) Term.Line(Term.Paint(Term.Yellow, "  " + unread));
        foreach (var s in found)
            Term.Line("  " + Cell(s.Name, 22) + Cell(new Uri(s.Endpoint).Authority + " · " + (s.Models.Length == 1 ? s.Models[0] : $"{s.Models.Length} models"), 48) + Term.Paint(Term.Green, $"● Answered in {seconds:0.0} s"));
        foreach (var p in saved.Where(p => p.ManagedCapability == null && !found.Any(f => p.Endpoint.StartsWith(f.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))))
            Term.Line("  " + Cell(p.DisplayName, 22) + Cell((Uri.TryCreate(p.Endpoint, UriKind.Absolute, out var u) ? u.Authority : p.Endpoint) + (p.Model.Length > 0 ? " · " + p.Model : ""), 48) + Term.Paint(Term.Dim, "○ Saved"));
        if (found.Length == 0 && saved.Count == 0 && unread == null) Term.Line(Term.Paint(Term.Dim, "  No other model servers found on this PC."));
    }
    /// <summary>A connection is a server and one of its models: the one named, else the first the server lists.</summary>
    async Task AddConnection(string endpoint, string? model)
    {
        string[] others = [];
        if (model == null)
        {
            using var client = new LocalAiClient();
            var asked = await Busy("Asking " + new Uri(endpoint).Authority + " for its models…", (ct, _) => client.Check(new() { Endpoint = endpoint }, AiCapability.Models, "", ct));
            if (asked.Models is not { Length: > 0 } models)
                throw new InvalidOperationException((asked.State == "Unreachable" ? "Nothing answered at " + endpoint + "." : asked.State == "Passed" ? endpoint + " lists no model." : asked.Detail) +
                    " Nothing was saved. With its model's name it can be saved without asking the server: /models connections add " + endpoint + " MODEL");
            (model, others) = (models[0], models[1..]);
        }
        var list = Store.ToChange<List<AiEndpointProfile>>("ai-connections.json") ?? [];
        var here = list.Where(p => p.Endpoint.TrimEnd('/').Equals(endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)).ToArray();
        if (here.Any(p => p.Model == model)) Term.Line(Term.Paint(Term.Dim, "  Already saved: " + model + " at " + endpoint));
        else
        {
            // One that was saved without a model gets it.
            if (here.FirstOrDefault(p => p.Model.Length == 0) is { } bare) list[list.IndexOf(bare)] = bare with { Name = model, Model = model };
            else list.Add(new() { Name = model, Endpoint = endpoint, Model = model });
            Store.Write("ai-connections.json", list);
            Term.Line(Term.Paint(Term.Green, "  ✓ Saved ") + model + Term.Paint(Term.Dim, " at " + endpoint + " · choose it with /model"));
        }
        if (others.Length > 0) Term.Line(Term.Paint(Term.Dim, "  " + Term.Clip("The server also has " + string.Join(", ", others), 100) + "\n  /models connections add " + endpoint + " MODEL saves one of them."));
    }
}
