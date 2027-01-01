using Mason;
using Mason.Code;

/// <summary>
/// The terminal version of the model card: /models list shows each model with the contexts that fit on the GPU, the
/// picker chooses a context size and device with the memory each needs, start shows its stages, and a typed size that
/// is tight or too large asks first. The numbers come from the same ModelMemory code as the app.
/// </summary>
internal sealed partial class Interactive
{
    sealed record Reading(GpuSample? Sample, Dictionary<string, ModelMemoryProfile> Profiles);

    async Task<Reading> ReadMemory(IEnumerable<LocalModel> models) =>
        await Busy("Reading model sizes and GPU memory", async (ct, _) =>
        {
            var settings = Library(); var sample = await EngineDevices.Read(settings.LlamaServer, settings.Python, ct); LeastUsed.Learn(host, sample); var device = sample.Adapters.FirstOrDefault()?.Device ?? "";
            var profiles = await Task.Run(() => { var last = ModelList.Read(Store.Root); return models.Where(m => m.Launchable).DistinctBy(m => m.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(m => m.Path, m => last.MemoryOf(m, ct) with { Exact = m.Format == "GGUF" ? ModelNeeds.For(host, m.Path, settings.LlamaServer, device) : null }, StringComparer.OrdinalIgnoreCase); }, ct);
            return new Reading(sample, profiles);
        });

    /// <summary>The reading for one model that is about to start: the room it loads into, with llama.cpp's own figures for its sizes
    /// where it gives them in a few seconds. The header estimate stands for the rest.</summary>
    async Task<Reading> ReadFor(LocalModel model, bool alongside, int? size)
    {
        var reading = await ReadMemory(Loaded.Select(s => s.Model).Append(model));
        var raw = reading; reading = reading with { Sample = RoomFor(model, raw, alongside) };
        var server = Library().LlamaServer; var profile = reading.Profiles.GetValueOrDefault(model.Path);
        bool cpu = ModelsCard.OnProcessor(profile, reading.Sample); var device = reading.Sample?.Adapters.FirstOrDefault()?.Device ?? "";
        if (profile == null || model.Format != "GGUF" || ModelNeeds.Tool(server) == null || !cpu && device.Length == 0) return reading;
        var record = RecordOf(model); var steps = ModelLadder.Steps(profile);
        var sizes = ContextSizes.Chips(steps, ModelsCard.Best(Tiles(model, reading, record), record).Tokens).Concat(steps).Distinct().Select(t => ("f16", t)).ToList();
        if (size is { } typed) sizes.InsertRange(0, [("f16", typed), ("q8_0", typed)]);
        await Busy("Working out the memory it needs", async (ct, _) =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(TimeSpan.FromSeconds(6));
            try { await ModelNeeds.Measure(host, model.Path, server, device, cpu, sizes, limit.Token); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return true;
        });
        reading.Profiles[model.Path] = profile with { Exact = ModelNeeds.For(host, model.Path, server, device) };
        // Worked out from the reading itself again: a model that leaves gives its memory back once.
        return raw with { Sample = RoomFor(model, raw, alongside) };
    }

    static string ToneColor(FitTone tone) => tone switch { FitTone.Fits => Term.Green, FitTone.Tight => Term.Yellow, FitTone.TooLarge => Term.Red, _ => Term.Dim };
    static string Symbol(FitTone tone) => tone switch { FitTone.Fits => "●", FitTone.Tight => "◐", FitTone.TooLarge => "○", _ => "?" };
    static string Symbol(ModelFit fit) => Symbol(ModelLadder.Tone(fit));
    static string Paint(ModelFit fit, string text) => Term.Paint(ToneColor(ModelLadder.Tone(fit)), text);

    /// <summary>"RTX 4070 · 8.2 of 12.0 GiB free", or why there is no reading.</summary>
    static string MemoryLine(GpuSample? sample)
    {
        if (sample is { Error: null, Adapters.Length: 1 } && sample.Adapters[0] is { FreeMiB: { } free, TotalMiB: { } total } gpu)
            return $"{ModelLadder.Short(gpu.Name)} · {free / 1024:0.0} of {total / 1024:0.0} GiB free";
        if (ModelsCard.Problem(sample, null, ContextSizes.CodingFloor()) is { } problem) return problem.Title;
        return ModelsCard.NoChip(sample) && sample!.SystemFreeGiB is { } system ? $"no graphics chip · {system:0.0} of {sample.SystemTotalGiB:0.0} GiB system memory free" : "no GPU memory reading";
    }

    /// <summary>The GPU fit column: one symbol for each of the sizes the card would show as chips, and a short note.</summary>
    (string Symbols, int Width, string Note) FitColumn(LocalModel model, Reading reading)
    {
        if (ModelVerdict.CantChat(model.Role) is { } reason) return ("─", 1, reason);
        if (!model.Launchable) return ("─", 1, model.Support);
        var profile = reading.Profiles.GetValueOrDefault(model.Path);
        if (!Startable(model)) return ("─", 1, "load it in the desktop app");
        var record = RecordOf(model); var ladder = ModelLadder.Steps(profile);
        var tiles = Tiles(model, reading, record);
        var steps = ContextSizes.Chips(ladder, ModelsCard.Best(tiles, record).Tokens);
        var fits = steps.Select(t => ModelMemory.Assess(profile, reading.Sample, t)).ToArray();
        var shown = steps.Select(t => tiles.First(x => x.Tokens == t)).ToArray();
        if (shown.All(t => ModelsCard.Tone(t) == FitTone.Muted))
            return fits[0].State == ModelFit.Unverified ? (Term.Paint(Term.Dim, "?"), 1, "fit unverified") : (Term.Paint(Term.Dim, "—"), 1, fits[0].State.ToLowerInvariant());
        if (shown.All(t => ModelsCard.Tone(t) == FitTone.TooLarge))
            return (Term.Paint(Term.Red, "✕"), 1, shown.All(t => t.Verdict == ModelsCard.TooBigForComputer) ? ModelsCard.TooBigForComputer.ToLowerInvariant() : fits[0].Estimated ? $"needs {fits[0].LowGiB:0.0}+ GiB · part in system memory" : "weights alone exceed free memory");
        // The symbols and the note read the settled sizes, so a smaller size never looks tighter than a larger one.
        string symbols = string.Concat(shown.Select(t => Term.Paint(ToneColor(ModelsCard.Tone(t)), Symbol(ModelsCard.Tone(t)))));
        string note = ModelsCard.Short(tiles, record).Text; note = char.ToLowerInvariant(note[0]) + note[1..];
        return (symbols, fits.Length, note);
    }

    // ---- step 1: the list --------------------------------------------------------------------------------------

    async Task ListLocal()
    {
        await Scan(); filesListed = true;
        if (local.Length == 0)
        {
            Term.Line(Term.Paint(Term.Dim, "  No model files were found on this computer."));
            Term.Line(Term.Paint(Term.Dim, "  /models setup suggests one that fits and downloads it · /models search TEXT looks on Hugging Face."));
            return;
        }
        var facts = await Facts(Library(), CancellationToken.None);
        var shown = local.Take(40).ToArray();
        var reading = await ReadMemory(shown);
        var columns = shown.Select(m => FitColumn(m, reading)).ToArray();
        // An image reader is shown with its model, not as a row of its own (/models all lists it).
        var companions = shown.Select(m => m.Format == "GGUF" && m.Task == "Chat" && Companion(m)).ToArray();
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold, "On this computer") + Term.Paint(Term.Dim, $" · llama.cpp {facts.BuildLabel} · ") + MemoryLine(reading.Sample));
        Term.Line();
        List<string> Rows(int selected)
        {
            var rows = new List<string> { Term.Paint(Term.Dim, "   #  " + "Model".PadRight(28) + "  " + "Size".PadLeft(9) + "  GPU fit") };
            for (int i = 0; i < shown.Length; i++)
            {
                var model = shown[i]; var (symbols, width, note) = columns[i];
                var live = LoadedFile(model);
                string name = Term.Clip(model.Name, 28).PadRight(28);
                string marker = i == selected ? Term.Paint(Term.Accent + Term.Bold, "›") : " ";
                rows.Add($"{marker}{Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(3))}  {(Startable(model) ? Term.Paint(Term.Bold, name) : name)}  {model.Size.PadLeft(9)}  {symbols}{new string(' ', Math.Max(1, 7 - width))}" +
                         (live != null ? Term.Paint(Term.Green, live.Profile.Id == profile?.Id ? "● in use" : "● loaded") : Term.Paint(Term.Dim, Term.Clip(note, Math.Max(24, Term.Width - 54)))) + (companions[i] ? Term.Paint(Term.Dim, " · reads images") : ""));
            }
            if (local.Length > shown.Length) rows.Add(Term.Paint(Term.Dim, $"       … and {local.Length - shown.Length} more files"));
            rows.Add("");
            rows.Add(Term.Paint(Term.Dim, "  ↑↓ choose  ⏎ open  · or type ") + "/models start 1 " + ModelLadder.Label(ContextSizes.CodingFloor()).ToLowerInvariant() + Term.Paint(Term.Dim, " to skip the picker"));
            return rows;
        }
        bool canChoose = Term.Interactive && Term.Ansi && shown.Length + 8 < SafeHeight();
        if (!canChoose) { foreach (var row in Rows(-1)) Term.Line(row); return; }
        int selected = Math.Max(0, Array.FindIndex(shown, Startable));
        int height = Term.Block(Rows(selected), 0);
        DrainKeys();
        while (true)
        {
            var key = Console.ReadKey(true);
            if (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow)
            {
                selected = Math.Clamp(selected + (key.Key == ConsoleKey.UpArrow ? -1 : 1), 0, shown.Length - 1);
                height = Term.Block(Rows(selected), height); continue;
            }
            Term.Block(Rows(-1), height);
            if (key.Key != ConsoleKey.Enter) return;
            var model = shown[selected];
            if (!Startable(model)) { Term.Line(Term.Paint(Term.Yellow, "  " + model.Name + ": " + columns[selected].Note + ".")); return; }
            if (LoadedFile(model) is { } running) { Use(running); Term.Line("  Model: " + Term.Paint(Term.Bold, ModelsPage.Name(model))); return; }
            var room = reading with { Sample = RoomFor(model, reading) };
            if (Picker(model, room, StartSetup(model, room)) is { } pick) await StartModel(model, pick, room);
            return;
        }
    }
    static bool Companion(LocalModel model) { try { return ModelServing.Projector(model.Path) != null; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } }
    static int SafeHeight() { try { return Console.WindowHeight; } catch (IOException) { return 0; } }

    // ---- step 2: the picker ------------------------------------------------------------------------------------

    /// <summary>Chooses a context size and device, starting from <paramref name="start"/>, whose cache settings are kept.
    /// Without a styled terminal it returns that setup.</summary>
    LaunchPreset? Picker(LocalModel model, Reading reading, LaunchPreset start)
    {
        var profile = reading.Profiles.GetValueOrDefault(model.Path);
        var steps = ModelLadder.Steps(profile);
        var record = RecordOf(model);
        var tiles = Tiles(model, reading, record);
        int best = ModelsCard.Best(tiles, record).Tokens;
        var abilities = AbilityLines(model);
        int at = Array.IndexOf(steps, start.Context); if (at < 0) at = Math.Max(0, Array.FindLastIndex(steps, t => t <= start.Context));
        // A model Mason runs on the processor because no graphics chip can take it is not a choice made by hand.
        bool processor = ModelsCard.OnProcessor(profile, reading.Sample), gpu = start.Gpu, explain = false;
        if (!Term.Interactive || !Term.Ansi) return start;
        var onCard = steps.Select(t => ModelMemory.Assess(profile, reading.Sample, t)).ToArray(); var system = SystemAsCard(reading.Sample);
        var inMemory = steps.Select(t => ModelMemory.Assess(ModelsCard.Tuned(profile, new(t, false)), system, t)).ToArray();
        // Colours and symbols come from the settled sizes: fit never goes backwards.
        var tones = steps.Select(t => tiles.FirstOrDefault(x => x.Tokens == t) is { } tile ? ModelsCard.Tone(tile) : FitTone.Muted).ToArray();
        List<string> Lines()
        {
            string Cell(string text, int i, string color) => i == at ? Term.Paint(Term.Selected, (Term.Styled ? " " + text + " " : "[" + text + "]").PadLeft(8)) : Term.Paint(color, text.PadLeft(8));
            var fits = gpu ? onCard : inMemory; var fit = fits[at];
            // A model with many sizes shows the seven around the one in view.
            int from = Math.Clamp(at - 3, 0, Math.Max(0, steps.Length - 7)), shown = Math.Min(7, steps.Length - from);
            IEnumerable<string> Row<T>(T[] of, Func<T, int, string> cell) => Enumerable.Range(from, shown).Select(i => cell(of[i], i));
            var facts = new[] { ModelLadder.QuantLabel(model), model.Format, model.Architecture, profile is { ContextDeclared: true } ? "max " + ModelLadder.Label(profile.MaxContext) : "", model.Size + " on disk" }.Where(x => !string.IsNullOrEmpty(x));
            var lines = new List<string>
            {
                "", "  " + Term.Paint(Term.Bold, model.Name), Term.Paint(Term.Dim, "  " + string.Join(" · ", facts))
            };
            if (profile?.SqueezedTooFar == true) lines.Add("  " + Term.Paint(Term.Yellow, ModelsCard.SqueezedTooFar));
            lines.AddRange(abilities);
            lines.AddRange(new[]
            {
                "",
                Term.Paint(Term.Dim, "  Context ") + string.Concat(Row(steps, (t, i) => Cell(ModelLadder.Label(t), i, ""))) + (from + shown < steps.Length ? Term.Paint(Term.Dim, "  …") : ""),
                Term.Paint(Term.Dim, "  GiB     ") + string.Concat(Row(fits, (f, i) => Cell(f.LowGiB is { } low ? (f.Estimated ? $"{low:0.0}" : $"{low:0.0}+") : "—", i, gpu ? ToneColor(tones[i]) : Term.Dim))),
                Term.Paint(Term.Dim, "  Fit     ") + string.Concat(Row(tones, (f, i) => i == at ? Term.Paint(Term.Selected, (Term.Styled ? " " + Symbol(f) + " " : "[" + Symbol(f) + "]").PadLeft(8)) : Term.Paint(gpu ? ToneColor(f) : Term.Dim, Symbol(f).PadLeft(8)))),
                Term.Paint(Term.Dim, "  At " + ModelLadder.Label(steps[at]) + "  ") + SizeNote(steps[at], record, fit) + (steps[at] == best ? Term.Paint(Term.Dim, " · " + ModelsCard.Line(tiles.First(t => t.Tokens == best), best, steps, record).Text.ToLowerInvariant()) : ""),
                "", BarLine(fit, gpu ? reading.Sample : system, gpu)
            });
            if (fit.LowGiB.HasValue && (gpu ? reading.Sample : system) is { Error: null, Adapters.Length: 1 }) lines.Add(Term.Paint(Term.Dim, "           other apps  model + cache   margin  spare"));
            if (explain)
            {
                lines.Add("");
                foreach (var part in Wrap("Read from the GGUF header and a fresh driver reading: the weights, the context cache and runtime headroom, with " +
                                          $"{fit.SpareGiB ?? .5:0.0} GiB kept spare. The low end is shown under each size; the margin covers the high end. Other apps can change free memory before Start. " +
                                          (profile?.Unknown ?? profile?.Basis ?? ""), Math.Max(40, Term.Width - 6)))
                    lines.Add(Term.Paint(Term.Dim, "  " + part));
            }
            lines.Add("");
            string Key(string key, string what) => Term.Paint(Term.Accent, key) + Term.Paint(Term.Dim, " " + what);
            lines.Add("  " + string.Join("   ", new[] { Key("←→", "context"), processor ? "" : Key("g", "GPU") + "  " + Key("c", "CPU"), Key("?", "how this is estimated"), Key("⏎", "start"), Key("esc", "back") }.Where(x => x.Length > 0)));
            return lines;
        }
        int height = Term.Block(Lines(), 0);
        DrainKeys();
        while (true)
        {
            var key = Console.ReadKey(true);
            switch (key.Key)
            {
                case ConsoleKey.LeftArrow: at = Math.Max(0, at - 1); break;
                case ConsoleKey.RightArrow: at = Math.Min(steps.Length - 1, at + 1); break;
                // On the graphics card Mason places the size; the processor is a choice made by hand.
                case ConsoleKey.Enter: return gpu || processor ? PlaceFor(model, reading, steps[at], start is { ByHand: false, Cache.Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory).Setup : new LaunchPreset(steps[at], false, new()) { ByHand = true };
                case ConsoleKey.Escape: Term.Line(Term.Paint(Term.Dim, "  Not started.")); return null;
                default:
                    switch (char.ToLowerInvariant(key.KeyChar))
                    {
                        case 'g' when !processor: gpu = true; break;
                        case 'c' when !processor: gpu = false; break;
                        case '?': explain = !explain; break;
                        default: continue;
                    }
                    break;
            }
            height = Term.Block(Lines(), height);
        }
    }

    /// <summary>A 30-cell bar of the GPU's memory: other apps, the model and its cache (low end), the margin to the high end, what stays free and the spare.</summary>
    static string BarLine(ModelFit fit, GpuSample? sample, bool gpu)
    {
        string label = Term.Paint(Term.Dim, gpu ? "  GPU      " : "  CPU      ");
        if (sample is not { Error: null, Adapters.Length: 1 } || sample.Adapters[0] is not { FreeMiB: { } freeMiB, TotalMiB: { } totalMiB } || fit.LowGiB is not { } low)
            return label + Paint(fit, fit.State.ToLowerInvariant());
        double total = totalMiB / 1024, free = freeMiB / 1024, high = fit.HighGiB ?? low, spare = fit.SpareGiB ?? .5;
        int Cell(double gib) => (int)Math.Round(Math.Clamp(gib / total, 0, 1) * 29);
        int other = Cell(total - free), model = Math.Max(other, Cell(total - free + low)), margin = Math.Max(model, Cell(total - free + high));
        var bar = Term.Paint(Term.Dim, new string('█', other)) + Term.Paint(Term.Accent, new string('█', model - other)) + Term.Paint(Term.Yellow, new string('▒', margin - model)) + Term.Paint(Term.Dim, new string('░', 29 - margin) + "│");
        string range = fit.Estimated ? $"{low:0.0}–{high:0.0} of {free:0.0} GiB" : $"{low:0.0}+ of {free:0.0} GiB";
        return label + bar + "  " + Paint(fit, fit.State.ToLowerInvariant()) + Term.Paint(Term.Dim, " · " + range);
    }

    /// <summary>System memory in the shape of a card, for a model on the processor.</summary>
    static GpuSample? SystemAsCard(GpuSample? sample) => sample is { SystemTotalGiB: { } total, SystemFreeGiB: { } free }
        ? new(sample.At, [new("system", "System memory", null, total * 1024, (total - free) * 1024, free * 1024)], [], null, null) : null;

    static IEnumerable<string> Wrap(string text, int width)
    {
        var line = new System.Text.StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) { yield return line.ToString(); line.Clear(); }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) yield return line.ToString();
    }

    // ---- step 4: a typed size that is too big for the card -----------------------------------------------------

    /// <summary>Asks how a typed size that is too big for the card should fit. Returns the setup to load, or null to cancel.
    /// Without a terminal to ask, it loads as Mason placed it.</summary>
    LaunchPreset? ConfirmTyped(LocalModel model, LaunchPreset start, int best, Reading reading)
    {
        var profile = reading.Profiles.GetValueOrDefault(model.Path); bool gguf = model.Format == "GGUF";
        var placed = PlaceFor(model, reading, start.Context, start.Cache is { Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory);
        if (placed.TooBig) { Term.Line("  " + Term.Paint(Term.Yellow, ModelLadder.Label(start.Context) + ": " + ModelsCard.TooBigForMemory + ".")); return placed.Setup; }
        if (!placed.Asks) return start;
        Term.Line("  " + Term.Paint(Term.Yellow, ModelsCard.FitQuestion(start.Context, placed.MoveGiB, ModelsCard.Shared(reading.Sample) ? ModelsCard.CardName(reading.Sample) : "")));
        if (!Term.Interactive) { Term.Line(Term.Paint(Term.Dim, "    " + ModelsCard.PlacementLine(start, ModelsCard.CardName(reading.Sample), placed.SystemGiB, profile?.Blocks ?? 0, shared: ModelsCard.Shared(reading.Sample)).Text)); return start; }
        string Key(string key, string what) => Term.Paint(Term.Accent, key) + " " + what;
        var choices = ModelsCard.FitChoices(placed, profile, reading.Sample, gguf);
        string system = choices[0].Title, pack = "pack the conversation tighter", smaller = "use " + ModelLadder.Label(best) + "";
        bool packs = placed.CanPack, shrinks = best < start.Context, splits = !placed.PackOnly;
        Term.Write("    " + string.Join("   ", new[] { splits ? Key("s", char.ToLowerInvariant(system[0]) + system[1..]) : "", packs ? Key("p", pack) : "", shrinks ? Key("b", smaller) : "", Key("n", "cancel") }.Where(x => x.Length > 0)) + "  " + Term.Paint(Term.Accent, "› "));
        char choice = Choose((splits ? "s" : "") + (packs ? "p" : "") + (shrinks ? "b" : "") + "n\x1b", CancellationToken.None);
        Term.Line(choice switch { 's' => system, 'p' => pack, 'b' => smaller, _ => "cancel" });
        return choice switch
        {
            's' => PlaceFor(model, reading, start.Context, FitChoice.SystemMemory).Setup,
            'p' => PlaceFor(model, reading, start.Context, FitChoice.Pack).Setup,
            'b' => PlaceFor(model, reading, best, FitChoice.SystemMemory).Setup,
            _ => null
        };
    }

    // ---- status ------------------------------------------------------------------------------------------------

    /// <summary>"● Qwen2.5-Coder-7B  16K · GPU · ~7.0 GiB  127.0.0.1:8099  /models stop", while a model this session loaded is in use.</summary>
    string? ModelStatusLine()
    {
        if (InUse is not { } running) return null;
        var setup = SetupOf(running); int more = Loaded.Length - 1;
        string endpoint = running.Profile.Endpoint.Replace("http://", "").TrimEnd('/');
        string device = setup.Gpu ? "GPU" + (running.MemoryGiB is { } gib ? $" · {gib:0.0} GiB" : "") : "CPU";
        return "  " + Term.Paint(Term.Green, "●") + " " + running.Model.Name + Term.Paint(Term.Dim, $"  {ModelLadder.Label(setup.Context)} · {device}  {endpoint}" + (more > 0 ? $"  {more} more loaded" : "") + "  /models stop");
    }
}
