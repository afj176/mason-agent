using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// The Models page in the terminal (docs/design/models-page.md "CLI"): /models shows the In use summary; /models picks,
/// /models library [job], /models test [name] and /models connections print the page's tables with the same words.
/// </summary>
internal sealed partial class Interactive
{
    sealed record PageRow(LocalModel Model, ModelJob Job, ModelDeclaration? Declared, string? Specialty, ModelRecord? Record, PcFitKind Fit, int? Room);

    async Task<(PageRow[] Rows, PcMemory Pc)> PageRows()
    {
        if (local.Length == 0) await Scan();
        var reading = await ReadMemory(local);
        var settings = Library();
        var pc = PcMemory.From(reading.Sample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB, LlamaRuntime.BackendKey(settings.LlamaServer));
        var rows = await Task.Run(() => local.Select(m =>
        {
            var about = m.Task == "Chat" && m.Launchable ? ModelAbilities.Describe(m) : default;
            var profile = reading.Profiles.GetValueOrDefault(m.Path);
            double? Need(int t) => ModelsPage.NeededGiB(profile, t) ?? ModelsPage.NeededGiB(m.Bytes, t);
            return new PageRow(m, ModelsPage.Job(m, about.Merged, about.Specialty), about.Merged, about.Specialty, RecordOf(m), profile == null ? ModelsPage.Fit(Need, m.Bytes, pc) : ModelsPage.Fit(profile, m.Bytes, pc), ModelsPage.Room(Need, pc.UsableGiB, profile?.MaxContext));
        }).ToArray());
        return (rows, pc);
    }
    static string Cell(string text, int width) => Term.Clip(text, width).PadRight(width);

    /// <summary>/models: the In use summary.</summary>
    async Task InUseSummary()
    {
        var (rows, pc) = await PageRows();
        Term.Line();
        var loaded = served is { } s && s.Owner.IsRunning ? rows.FirstOrDefault(r => r.Model.Path.Equals(s.Model.Path, StringComparison.OrdinalIgnoreCase)) : null;
        if (loaded == null)
        {
            Term.Line("  " + Term.Paint(Term.Bold, "No model is loaded"));
            var best = rows.Where(r => ModelsPage.Codes(r.Job) && Startable(r.Model) && r.Fit != PcFitKind.TooLarge).OrderByDescending(r => r.Record?.Jobs.Coding.Completed ?? 0).ThenByDescending(r => r.Model.Bytes).FirstOrDefault();
            Term.Line(Term.Paint(Term.Dim, best != null ? $"  {ModelsPage.Name(best.Model)} is on this PC. {ModelsPage.FitSentence(best.Fit, best.Room)}. /models start {Array.IndexOf(local, best.Model) + 1} loads it." : "  Nothing on this PC is ready to write code yet. /models picks finds one."));
        }
        else
        {
            var m = loaded.Model;
            Term.Line("  " + Term.Paint(Term.Green, "● " + ModelsPage.StateLine(loaded.Job, null)));
            Term.Line("  " + Term.Paint(Term.Bold, ModelsPage.Name(m)) + Term.Paint(Term.Dim, "  " + string.Join(" · ", new[] { ModelLadder.QuantLabel(m), ModelLadder.Repository(m)?.Split('/')[0], m.Architecture, ModelsPage.Size(m.Bytes) }.Where(x => !string.IsNullOrEmpty(x)))));
            if (ModelLadder.PrecisionWarning(m) is { } lowPrecision) Term.Line("  " + Term.Paint(Term.Yellow, lowPrecision));
            if ((await ReadMemory([m])).Sample is { Error: null, Adapters: [{ TotalMiB: > 0, UsedMiB: { } used } gpu, ..] })
            {
                var (usedText, spare, spills) = ModelsPage.MemoryLine(used / 1024, gpu.TotalMiB!.Value / 1024);
                Term.Line("  " + usedText + " graphics memory · " + Term.Paint(spills ? Term.Yellow : Term.Green, spare));
            }
            var thinking = served?.Options?.Mode ?? ThinkingMode.On;
            Term.Line("  Thinking: " + Term.Paint(Term.Bold, ModelsPage.ThinkingWord(thinking)) + Term.Paint(Term.Dim, " · " + ModelsPage.ThinkingHint(thinking) + " · /thinking " + string.Join(" | ", ModelsPage.ThinkingChoices(DeclaresThinking(loaded.Declared)).Select(ModelThinking.Key))));
            Term.Line();
            Term.Line(Term.Paint(Term.Dim, "  WHAT IT CAN DO".PadRight(30) + "DECLARED".PadRight(16) + "PROVEN"));
            foreach (var (ability, declared, proven, good) in ModelsPage.CanDo(loaded.Declared, loaded.Record, null, ModelServing.Projector(m.Path) != null))
                Term.Line("  " + Cell(ability, 28) + Term.Paint(Term.Dim, Cell(declared, 16)) + Term.Paint(good ? Term.Green : Term.Dim, proven));
            Term.Line(Term.Paint(Term.Dim, "  " + ModelsPage.CanDoFootnote));
        }
        Term.Line();
        Term.Line(Term.Paint(Term.Dim, "  JOBS"));
        string Pick(Func<PageRow, bool> job) => rows.Where(job).OrderByDescending(r => r.Record?.Jobs.Coding.Completed ?? 0).ThenByDescending(r => r.Model.Bytes).Select(r => ModelsPage.Name(r.Model)).FirstOrDefault() ?? "None";
        Term.Line("  " + Cell("Writes code", 18) + (loaded != null ? ModelsPage.Name(loaded.Model) + Term.Paint(Term.Green, "  ● Ready") : Pick(r => ModelsPage.Codes(r.Job)) + Term.Paint(Term.Dim, "  ○ Not loaded")));
        Term.Line("  " + Cell("Looks at pages", 18) + Pick(r => ModelsPage.LooksAtPages(r.Job)));
        Term.Line("  " + Cell("Searches code", 18) + Pick(r => r.Job == ModelJob.SearchesCode) + (CodeSemanticIndex.Available ? Term.Paint(Term.Green, "  ● Ready") : Term.Paint(Term.Dim, "  ○ Optional")));
        DownloadsSection();
        Term.Line(Term.Paint(Term.Dim, "  /models library · picks · test · runtime · connections"));
    }

    static bool DeclaresThinking(ModelDeclaration? declared) => declared?.Thinks == true || declared?.Reasoning.Length > 0;

    /// <summary>/thinking [off|on|planning]: the In use Thinking select for this session's model (or the last one it
    /// started), with the same words. Saved per model in model-thinking.json, shared with the app; a running model
    /// reloads to apply it. "planning" is offered only when the model declares thinking.</summary>
    async Task ThinkingCommand(string rest)
    {
        var running = served is { } s && s.Owner.IsRunning ? s : null;
        string? path = running?.Model.Path;
        if (path == null)
            try { if (File.Exists(LastModelFile)) path = JsonSerializer.Deserialize<LastModel>(File.ReadAllText(LastModelFile))?.Path; }
            catch (Exception e) when (e is JsonException or IOException) { }
        if (path == null) { Term.Line(Term.Paint(Term.Yellow, "  No model yet. /models start NUMBER loads one; /thinking then sets how it thinks.")); return; }
        var (rows, _) = await PageRows();
        var row = rows.FirstOrDefault(r => r.Model.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        string name = row != null ? ModelsPage.Name(row.Model) : Path.GetFileNameWithoutExtension(path);
        var current = running?.Options?.Mode ?? ModelThinking.Read(host, path);
        var choices = ModelsPage.ThinkingChoices(DeclaresThinking(row?.Declared) || current == ThinkingMode.Planning);
        if (rest.Trim().Length == 0)
        {
            Term.Line("  Thinking: " + Term.Paint(Term.Bold, ModelsPage.ThinkingWord(current)) + Term.Paint(Term.Dim, " · " + ModelsPage.ThinkingHint(current) + " · " + name + " · /thinking " + string.Join(" | ", choices.Select(ModelThinking.Key))));
            return;
        }
        var wanted = ModelThinking.Parse(rest) ?? throw new ArgumentException("Use /thinking off, on or planning.");
        if (!choices.Contains(wanted)) throw new ArgumentException(name + " doesn't declare thinking, so it can't think for planning only. Use /thinking off or on.");
        ModelThinking.Save(host, path, wanted);
        Term.Line("  Thinking: " + Term.Paint(Term.Bold, ModelsPage.ThinkingWord(wanted)) + Term.Paint(Term.Dim, " · " + ModelsPage.ThinkingHint(wanted) + " · " + name));
        if (running != null && wanted != current)
        {
            if (Confirm("Reload " + name + " with it now?")) await StartModel(running.Model, servedGpu, servedTokens);
            else Term.Line(Term.Paint(Term.Dim, "  It applies the next time " + name + " loads."));
        }
        else if (running == null) Term.Line(Term.Paint(Term.Dim, "  It applies the next time " + name + " loads."));
    }

    static IEnumerable<T> ModelPage<T>(T[] items, int page, int size)
    {
        int pages = Math.Max(1, (items.Length + size - 1) / size);
        if (page > pages) throw new ArgumentException($"Choose a page from 1 to {pages}.");
        if (pages > 1) Term.Line(Term.Paint(Term.Dim, $"  Page {page} of {pages} · --page NUMBER"));
        return items.Skip((page - 1) * size).Take(size);
    }

    /// <summary>/models library [job]: the Library table, filtered by job (code, pages, search, other).</summary>
    async Task LibraryTable(string job, int page)
    {
        int filter = job.ToLowerInvariant() switch { "" or "all" => 0, "code" or "writes" or "coding" => 1, "pages" or "vision" or "looks" => 2, "search" or "searches" => 3, "other" or "not" => 4, _ => throw new ArgumentException("Use /models library, or with code, pages, search or other.") };
        var (rows, pc) = await PageRows();
        var shown = rows.Where(r => r.Job != ModelJob.Companion).ToArray();
        var counts = ModelsPage.Counts(shown.Select(r => r.Job));
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold, ModelsPage.LibraryLine(shown.Length, shown.Sum(r => r.Model.Bytes), shown.Select(r => r.Model.Source).Distinct().Count(), null, 0, DateTimeOffset.Now).Count)
            + Term.Paint(Term.Dim, "  " + string.Join(" · ", ModelsPage.JobFilters.Select((_, i) => ModelsPage.FilterLabel(i, counts[i])))));
        Term.Line(Term.Paint(Term.Dim, "    " + Cell("MODEL", 52) + Cell("JOB", 16) + Cell("FITS", 28) + Cell("YOUR RUNS", 20) + "SIZE"));
        foreach (var r in ModelPage(shown.Where(r => ModelsPage.InFilter(r.Job, filter)).ToArray(), page, 6))
        {
            var (runs, bad) = ModelsPage.Runs(r.Record);
            string fits = r.Job == ModelJob.NotForMason ? "—" : ModelsPage.FitCell(r.Fit, pc.GpuGiB != null);
            Term.Line($"  {Array.IndexOf(local, r.Model) + 1,2} " + Cell(ModelsPage.Name(r.Model) + " " + (ModelLadder.QuantLabel(r.Model) ?? ""), 52) + Cell(ModelsPage.WorkspaceJob(r.Job), 16)
                + Term.Paint(r.Fit is PcFitKind.OnGraphicsCard or PcFitKind.Tiny ? Term.Green : r.Fit == PcFitKind.TooLarge ? Term.Red : Term.Yellow, Cell(fits, 28)) + Term.Paint(bad ? Term.Red : Term.Dim, Cell(r.Job == ModelJob.NotForMason ? "—" : runs, 20)) + ModelsPage.Size(r.Model.Bytes));
        }
        Term.Line(Term.Paint(Term.Dim, "  /models start NUMBER · /models test NUMBER · /models tests"));
    }

    /// <summary>/models picks: ranked picks sized to this PC.</summary>
    async Task PicksTable(bool smallest, int page)
    {
        var (rows, pc) = await PageRows();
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
            Term.Line("  " + Term.Paint(pick.Fit == PcFitKind.OnGraphicsCard ? Term.Green : Term.Yellow, pick.Estimate) + Term.Paint(Term.Dim, " · " + ModelsPage.Declares(pick.ToolCalls, pick.Thinking) + (pick.PictureReader ? " · picture reader" : "")));
            Term.Line(Term.Paint(Term.Dim, $"  /models download {pick.Repository} {pick.Variant.Name}"));
        }
        Term.Line();
        Term.Line(Term.Paint(Term.Dim, "  " + ModelsPage.PicksFootnote));
    }

    void TestTable(PageRow[] rows, int page)
    {
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold, "How your models do on Mason's coding test"));
        Term.Line(Term.Paint(Term.Dim, "  " + ModelsPage.TestCaption));
        Term.Line(Term.Paint(Term.Dim, "    " + Cell("MODEL", 40) + Cell("FINISHED", 16) + Cell("TOOL CALLS", 24) + Cell("SCENARIOS", 14) + "SPEED"));
        foreach (var r in ModelPage(rows.Where(r => Startable(r.Model) && ModelsPage.Codes(r.Job)).ToArray(), page, 6))
        {
            string name = $"  {Array.IndexOf(local, r.Model) + 1,2} " + Cell(ModelsPage.Name(r.Model) + " " + (ModelLadder.Quant(r.Model) ?? ""), 40);
            if (r.Record?.Jobs.Test is not { } t) { Term.Line(name + Term.Paint(Term.Dim, Cell("not tested", 16)) + Term.Paint(Term.Dim, "/models test " + (Array.IndexOf(local, r.Model) + 1) + " · " + ModelsPage.TestButton(r.Model.Bytes, null)[7..])); continue; }
            var (finished, tools, tests, speed, good) = ModelsPage.TestRow(t);
            Term.Line(name + Term.Paint(good ? Term.Green : Term.Red, Cell(finished, 16)) + Cell(tools, 24) + Cell(tests, 14) + Term.Paint(Term.Dim, speed));
            if (t.FailedScenarios is { Length: > 0 }) Term.Line("       Failed · " + string.Join(", ", t.FailedScenarios));
        }
    }

    /// <summary>/models test [name]: runs Mason's coding test with a model (the loaded one when no name is given) and records it.</summary>
    async Task TestCommand(string argument)
    {
        if (local.Length == 0) await Scan();
        LocalModel? model = served?.Model;
        if (int.TryParse(argument, out int n)) model = n >= 1 && n <= local.Length ? local[n - 1] : null;
        else if (argument.Length > 0)
        {
            var matches = local.Where(m => Startable(m) && m.Name.Contains(argument, StringComparison.OrdinalIgnoreCase)).ToArray();
            var exact = matches.Where(m => m.Name.Equals(argument, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (exact.Length > 0) matches = exact;
            if (matches.Length > 1) throw new ArgumentException("Multiple matches. Use /models test NUMBER from /models library.");
            model = matches.FirstOrDefault();
        }
        if (model == null) throw new ArgumentException(argument.Length == 0 ? "Load a model first, or name one: /models test NUMBER or NAME." : "No model on this computer matches \"" + argument + "\".");
        if (!Startable(model) || !(await PageRows()).Rows.Any(r => r.Model.Path.Equals(model.Path, StringComparison.OrdinalIgnoreCase) && ModelsPage.Codes(r.Job)))
            throw new ArgumentException("Choose a local coding model from /models library code.");
        if (served?.Model.Path.Equals(model.Path, StringComparison.OrdinalIgnoreCase) != true && !await StartModel(model)) return;
        var chosen = served!.Profile;
        Term.Line(Term.Paint(Term.Dim, "  " + ModelsPage.TestCaption));
        var result = await Busy("Copying the sample project", (ct, say) => ModelCodingTest.Run(new CodeLocalModel(chosen, key, "default", _ => { }), host, ModelAbilities.KeyFor(model), ModelsPage.Name(model), say, ct));
        var (finished, tools, tests, speed, good) = ModelsPage.TestRow(result);
        Term.Line("  " + Term.Paint(Term.Bold, ModelsPage.Name(model)) + "  " + Term.Paint(good ? Term.Green : Term.Red, finished) + " · " + tools + " · " + tests + (speed.Length > 0 ? " · " + speed : ""));
        if (result.FailedScenarios.Length > 0) Term.Line("  Failed · " + string.Join(", ", result.FailedScenarios));
        Term.Line(Term.Paint(Term.Dim, $"  Recorded in model-records.json · run {result.Runs}."));
    }

    /// <summary>/models connections [add URL]: servers found on this PC's usual ports and the saved connections; add saves
    /// a loopback server the desktop app's Connections editor then lists too.</summary>
    async Task ConnectionsTable(string argument)
    {
        if (argument.StartsWith("add", StringComparison.OrdinalIgnoreCase))
        {
            var url = argument[3..].Trim();
            if (url.Length == 0) throw new ArgumentException("Use /models connections add http://127.0.0.1:PORT/");
            var endpoint = LocalAiClient.ValidateEndpoint(url).AbsoluteUri;
            List<AiEndpointProfile> list; try { list = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { list = []; }
            if (list.Any(p => p.Endpoint.TrimEnd('/').Equals(endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))) { Term.Line(Term.Paint(Term.Dim, "  Already saved: " + endpoint)); return; }
            Store.Write("ai-connections.json", list.Append(new AiEndpointProfile { Name = new Uri(endpoint).Authority, Endpoint = endpoint }).ToList());
            Term.Line(Term.Paint(Term.Green, "  ✓ Saved ") + endpoint + Term.Paint(Term.Dim, " · choose its model with /model"));
            return;
        }
        using var client = new LocalAiClient();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var found = await Busy("Looking for model servers on this PC…", (ct, _) => client.Detect(ct));
        double seconds = clock.Elapsed.TotalSeconds;
        List<AiEndpointProfile> saved; try { saved = Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []; } catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { saved = []; }
        Term.Line();
        foreach (var s in found)
            Term.Line("  " + Cell(s.Name, 22) + Cell(new Uri(s.Endpoint).Authority + " · " + (s.Models.Length == 1 ? s.Models[0] : $"{s.Models.Length} models"), 48) + Term.Paint(Term.Green, $"● Answered in {seconds:0.0} s"));
        foreach (var p in saved.Where(p => p.ManagedCapability == null && !found.Any(f => p.Endpoint.StartsWith(f.Endpoint.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))))
            Term.Line("  " + Cell(p.DisplayName, 22) + Cell((Uri.TryCreate(p.Endpoint, UriKind.Absolute, out var u) ? u.Authority : p.Endpoint) + (p.Model.Length > 0 ? " · " + p.Model : ""), 48) + Term.Paint(Term.Dim, "○ Saved"));
        if (found.Length == 0 && saved.Count == 0) Term.Line(Term.Paint(Term.Dim, "  No other model servers found on this PC."));
    }
}
