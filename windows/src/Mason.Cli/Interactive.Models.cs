using System.Diagnostics;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// Models in the terminal session: find the ones on this computer, start one with the installed llama.cpp, search
/// Hugging Face, download a build and install the runtime. It uses the desktop app's library, download queue and
/// serving code, so files, settings and verdicts are the same in both. Models started here run as processes owned by
/// this session (one, or several with --alongside) and stop when the session ends.
/// </summary>
internal sealed partial class Interactive
{
    ModelServing? serving;
    LocalModel[] local = [];
    HubModel[] hubResults = [];
    sealed record LastModel(string Path, bool Gpu, int Context, CachePlan? Cache = null);
    string LastModelFile => Path.Combine(host, "cli", "last-model.json");
    static bool Startable(LocalModel model) => model.Format == "GGUF" && model.Task == "Chat";

    // ---- settings shared with the desktop app ------------------------------------------------------------------

    ModelLibrarySettings Library()
    {
        var saved = ModelLibrarySettings.ReadSaved(Path.Combine(host, "model-library.json"));
        if (saved == null) { var found = RuntimeDiscovery.Find(); saved = new([], found.LlamaServer, found.Python); }
        return saved with { Locations = saved.Locations ?? [], LlamaServer = saved.LlamaServer ?? "", Python = saved.Python ?? "", QuantizedPython = saved.QuantizedPython ?? "" };
    }
    DownloadSettings Downloads()
    {
        try { return Store.Read<DownloadSettings>("model-download-settings.json") ?? new(Path.Combine(host, "Models")); }
        catch (Exception e) when (e is JsonException or IOException) { return new(Path.Combine(host, "Models")); }
    }
    void ModelFolders(string argument)
    {
        var settings = Library();
        if (argument.Length > 0)
        {
            var parts = argument.Split(' ', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[1].Length == 0)
                throw new ArgumentException("Use /models folders [add PATH | remove PATH | downloads PATH | common on|off].");
            var value = parts[1].Trim('"');
            switch (parts[0])
            {
                case "common" when value is "on" or "off":
                    settings = settings with { IncludeCommon = value == "on" };
                    break;
                case "add":
                case "remove":
                    var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                    bool Matches(ModelLocation x) => string.Equals(Path.TrimEndingDirectorySeparator(x.Path), path, StringComparison.OrdinalIgnoreCase);
                    if (parts[0] == "remove")
                    {
                        if (settings.Locations.RemoveAll(Matches) == 0) throw new ArgumentException("That folder isn't on your list. /models folders shows it; common on|off covers the usual places.");
                    }
                    else if (!settings.Locations.Any(Matches))
                    {
                        if (!Directory.Exists(path)) throw new ArgumentException("Choose an existing folder.");
                        if (settings.Locations.Count >= 30) throw new ArgumentException("Keep at most 30 custom folders.");
                        var name = Path.GetFileName(path);
                        settings.Locations.Add(new(name.Length == 0 ? path : name, path, true));
                    }
                    break;
                case "downloads":
                    var folder = Path.GetFullPath(value);
                    if (!Directory.Exists(folder)) throw new ArgumentException("Choose an existing folder.");
                    HubFormat.NoLinks(folder);
                    Store.Write("model-download-settings.json", Downloads() with { Folder = folder });
                    break;
                default: throw new ArgumentException("Use /models folders [add PATH | remove PATH | downloads PATH | common on|off].");
            }
            if (parts[0] != "downloads") Store.Write("model-library.json", settings);
            local = [];
        }
        Term.Line(settings.IncludeCommon ? "Common folders on" : "Common folders off");
        Term.Line("Mason downloads · " + Downloads().Folder);
        foreach (var folder in settings.Locations.Concat(settings.IncludeCommon ? ModelDiscovery.CommonLocations() : []))
            Term.Line(folder.Name + " · " + folder.Path);
    }

    HubClient Hub()
    {
        var settings = Downloads();
        return new HubClient(() => { try { return Store.Unprotect(settings.ProtectedToken); } catch (System.Security.Cryptography.CryptographicException) { return ""; } });
    }
    static async Task<RuntimeFacts> Facts(ModelLibrarySettings settings, CancellationToken ct)
    {
        var build = await LlamaRuntime.Inspect(settings.LlamaServer, ct);
        return new(File.Exists(settings.LlamaServer), build?.Build, build?.Architectures, File.Exists(settings.Python), File.Exists(settings.QuantizedPython), ModelAdapters.TextFamilies);
    }

    /// <summary>Runs work behind a status line. Esc or Ctrl+C cancels it.</summary>
    async Task<T> Busy<T>(string label, Func<CancellationToken, Action<string>, Task<T>> work)
    {
        using var stop = new CancellationTokenSource(); var outer = run; run = stop;
        string detail = label; var clock = Stopwatch.StartNew(); int frame = 0;
        try
        {
            var task = Task.Run(() => work(stop.Token, text => detail = text));
            while (!task.IsCompleted)
            {
                if (Term.Interactive && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape) stop.Cancel();
                Term.Status($"  {"⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"[frame++ / 2 % 10]} {Term.Clip(detail.ReplaceLineEndings(" "), Math.Max(20, Term.Width - 34))}  ·  {clock.Elapsed.TotalSeconds:0}s  ·  Esc to cancel");
                await Task.Delay(80);
            }
            Term.Status("");
            return await task;
        }
        finally { run = outer; Term.Status(""); }
    }
    bool Confirm(string question)
    {
        if (!Term.Interactive) { Term.Line("  " + question + " Not confirmed: there is no terminal to ask."); return false; }
        Term.Write($"  {question}  {Term.Paint(Term.Accent, "y")} yes   {Term.Paint(Term.Accent, "n")} no  › ");
        bool yes = Choose("yn\x1b", CancellationToken.None) == 'y';
        Term.Line(yes ? "yes" : "no");
        return yes;
    }

    // ---- command -----------------------------------------------------------------------------------------------

    async Task ModelsCommand(string rest)
    {
        int space = rest.IndexOf(' ');
        string verb = (space < 0 ? rest : rest[..space]).ToLowerInvariant(), argument = space < 0 ? "" : rest[(space + 1)..].Trim();
        try
        {
            int page = 1; bool images = false;
            if (verb is "library" or "picks" or "tests") (page, images) = ListOptions(verb, ref argument);
            switch (verb)
            {
                case "": showCompanions = false; local = []; await InUseSummary(); await LibraryTable(false, 1); await PanelLines(); break;
                case "list": showCompanions = false; await ListLocal(); break;
                case "picks": await PicksTable(argument == "smallest", page); break;
                case "folders": ModelFolders(argument); break;
                case "library": await LibraryTable(images, page); break;
                case "tests": await TestTable(page); break;
                case "test": await TestCommand(argument); break;
                case "connections": await ConnectionsTable(argument); break;
                case "all": showCompanions = true; await ListLocal(); break;
                case "setup" when argument.Length > 0: await StartNamed(argument, setup: true); break;
                case "start": await StartNamed(argument); break;
                case "stop": StopModel(argument); break;
                case "search": await Search(argument); break;
                case "download": await Download(argument); break;
                case "pause": await PauseDownload(argument); break;
                case "resume": await ResumeDownload(argument); break;
                case "cancel": await CancelDownload(argument); break;
                case "setup": await QuickSetupFlow(); break;
                case "runtime": if (await InstallRuntime(force: true) is { } path) Term.Line(Term.Paint(Term.Green, "  ✓ llama.cpp is ready") + Term.Paint(Term.Dim, "  " + path)); break;
                default: Term.Line(Term.Paint(Term.Yellow, "  Use /models, or /models start, stop, library, folders, picks, tests, test, search, download, pause, resume, cancel, setup, runtime or connections.")); break;
            }
        }
        catch (OperationCanceledException) { Term.Line(Term.Paint(Term.Yellow, "  Cancelled.")); }
    }

    /// <summary>The words after /models library, picks and tests: --page NUMBER (from one), --images, and smallest for picks.</summary>
    internal static (int Page, bool Images) ListOptions(string verb, ref string argument)
    {
        var words = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        int page = 1, flag = words.IndexOf("--page");
        if (flag >= 0)
        {
            if (flag + 1 >= words.Count || !int.TryParse(words[flag + 1], out page) || page < 1) throw new ArgumentException("Use --page NUMBER, starting at 1.");
            words.RemoveRange(flag, 2);
        }
        bool images = verb == "library" && words.Remove("--images");
        argument = string.Join(' ', words);
        if (argument.Length > 0 && !(verb == "picks" && argument == "smallest"))
            throw new ArgumentException(verb switch { "library" => "Use /models library [--images] [--page N].", "picks" => "Use /models picks [smallest] [--page N].", _ => "Use /models tests [--page N]." });
        return (page, images);
    }

    // ---- models on this computer -------------------------------------------------------------------------------

    bool showCompanions;
    async Task Scan()
    {
        var settings = Library();
        var roots = (settings.IncludeCommon ? ModelDiscovery.CommonLocations() : []).Concat(settings.Locations)
            .Append(new ModelLocation("Mason downloads", Downloads().Folder)).Concat(ReadyDownloads())
            .Where(l => Directory.Exists(l.Path)).DistinctBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var inventory = await Busy("Looking for models on this computer", (ct, _) => Task.Run(() => LookAgain(roots, ct), ct));
        // Models this session can start come first; everything else is still listed with what it is for.
        local = inventory.Models.Where(m => showCompanions || m.Role != AgentRole.Projector).OrderBy(m => Startable(m) ? 0 : 1).ThenBy(m => m.Role).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        // Cards for models from the Hugging Face cache (and older downloads) are fetched once and kept (model-cards.json).
        var repos = ModelAbilities.ReposWithoutCards(local.Where(m => m.Task == "Chat"));
        if (repos.Length > 0)
            try { using var http = new HttpClient(); using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8)); await ModelCards.FetchMissing(http, Store.Root, repos, limit.Token); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException) { }
    }
    /// <summary>Checks the folders and keeps the list; files that didn't change since the last check aren't opened again.</summary>
    static ModelInventory LookAgain(ModelLocation[] roots, CancellationToken ct)
    {
        var last = ModelList.Read(Store.Root); var found = ModelDiscovery.Scan(roots, ct, last: last);
        last.Save(Store.Root, found.Models, found.At); return found;
    }
    IEnumerable<ModelLocation> ReadyDownloads()
    {
        try
        {
            var path = Path.Combine(host, "model-downloads.json");
            if (!File.Exists(path)) return [];
            return (JsonSerializer.Deserialize<List<ModelDownload>>(File.ReadAllText(path)) ?? []).Where(j => j.State == "Ready in library").Select(j => new ModelLocation("Downloaded · " + j.Repository, j.Folder)).ToArray();
        }
        catch (Exception e) when (e is JsonException or IOException or ArgumentException) { return []; }
    }

    /// <summary>"/models start NUMBER|NAME [16k|1m] [cpu|gpu] [--alongside]". Without a size the picker opens; a typed size that is too big for the card asks how it should fit.</summary>
    async Task StartNamed(string argument, bool setup = false)
    {
        var words = argument.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        bool? gpu = null; int? context = null;
        bool preview = words.Remove("--dry-run"), alongside = words.Remove("--alongside");
        string? Option(string key)
        {
            int index = words.IndexOf(key);
            if (index < 0) return null;
            if (index + 1 >= words.Count || words[index + 1].StartsWith("--")) throw new ArgumentException("Missing value for " + key);
            string value = words[index + 1];
            words.RemoveRange(index,2);
            return value;
        }
        string? kv = Option("--kv"), layers = Option("--gpu-layers");
        if (words.Contains("--thinking")) throw new ArgumentException("Thinking is set for the session now: /thinking auto, off, low, medium or high.");
        if (words.Any(s => s.StartsWith("--", StringComparison.Ordinal))) throw new ArgumentException("Unknown or repeated model option.");
        foreach (var word in words.Skip(1).ToArray())
        {
            if (word.Equals("cpu", StringComparison.OrdinalIgnoreCase)) { gpu = false; words.Remove(word); }
            else if (word.Equals("gpu", StringComparison.OrdinalIgnoreCase)) { gpu = true; words.Remove(word); }
            else if (ModelLadder.Parse(word) is { } tokens) { context = tokens; words.Remove(word); }
        }
        string wanted = string.Join(' ', words);
        if (wanted.Length == 0) throw new ArgumentException("Use /models start NUMBER or NAME. /models lists them.");
        if (local.Length == 0) await Scan();
        var model = int.TryParse(wanted, out var number) && number >= 1 && number <= local.Length ? local[number - 1]
            : local.FirstOrDefault(m => Startable(m) && m.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("No model on this computer matches \"" + wanted + "\". /models lists them.");
        if (!Startable(model)) throw new ArgumentException(ModelsPage.Name(model) + " can't start here. " + (ModelVerdict.CantChat(model.Role) ?? (model.Launchable ? "Load it in the desktop app." : model.Support)));
        var reading = await ReadFor(model, alongside, context);
        var raw = reading.Profiles.GetValueOrDefault(model.Path); string name = ModelsPage.Name(model); bool gguf = model.Format == "GGUF";
        if (context is { } typedSize) context = ContextSizes.Typed(typedSize, ModelLadder.Declared(raw));
        if (context is { } asked && ModelLadder.Declared(raw) is { } most && asked > most) throw new ArgumentException(ContextSizes.Refused(name, most));
        bool advanced = kv != null || layers != null;
        if (gpu == false && advanced) throw new ArgumentException("GPU cache and layer settings require GPU compute.");
        // Placed by hand (--kv, --gpu-layers or cpu), else by Mason: the size typed, the one that loaded last time, or the best fit.
        bool byHand = advanced || gpu == false;
        var record = RecordOf(model); int best = ModelsCard.Best(Tiles(model, reading, record), record).Tokens;
        var start = StartSetup(model, reading, context, fresh: gpu == true);
        if (byHand) start = new LaunchPreset(context ?? start.Context, gpu != false, CachePlan.Parse(kv, layers, null, raw?.Blocks ?? 0)) { ByHand = true };
        if (gguf && !start.ByHand && ModelsCard.Problem(reading.Sample, raw, start.Context) is { } problem)
            Term.Line("  " + Term.Paint(Term.Yellow, "▲ " + problem.Title + ". " + problem.Text) + (problem.Backend != null ? Term.Paint(Term.Dim, " /models runtime gets it.") : ""));
        if (setup || preview || advanced)
        {
            foreach (var line in ModelsCard.Plan(name, start, best, raw, reading.Sample, record, gguf, HistoryOf(model, start, reading), reading.Sample?.SystemFreeGiB)) Term.Line("  " + line);
            if (start is { Gpu: true, ByHand: true } && raw != null) Term.Line(Term.Paint(Term.Dim, "  " + (start.Cache ?? new()).Explain(raw)));
            if (preview || (setup && !Term.Interactive)) return;
            var stops = Stops(model, alongside);
            if (setup && !Confirm(stops == null ? "Load this setup?" : "Stop " + ModelsPage.Name(stops.Model) + " and load this setup?")) return;
        }
        else if (context == null && gpu == null && Term.Interactive && Term.Ansi)
        {
            if (Picker(model, reading, start) is { } pick) await StartModel(model, pick, reading, alongside);
            return;
        }
        else if (context != null && !start.ByHand)
        {
            if (ConfirmTyped(model, start, best, reading) is not { } confirmed) return;
            start = confirmed;
        }
        await StartModel(model, start, reading, alongside);
    }

    /// <summary>The setup a file starts with: the size typed, else the one that loaded last time, else the best fit for
    /// this computer, placed by Mason for the memory in <paramref name="reading"/> (whose sample is the room the file
    /// loads into). A setup placed by hand is kept unless a size was typed or <paramref name="fresh"/> asks for Mason's own.</summary>
    LaunchPreset StartSetup(LocalModel model, Reading reading, int? typed = null, bool fresh = false)
    {
        var memory = reading.Profiles.GetValueOrDefault(model.Path); var record = RecordOf(model);
        var saved = LaunchPreset.Read(host, model.Path) is { } kept ? ModelsCard.Valid(kept, memory) : null;
        if (typed == null && !fresh && saved is { ByHand: true }) return saved;
        int size = typed ?? saved?.Context ?? ModelsCard.Best(Tiles(model, reading, record), record).Tokens;
        return PlaceFor(model, reading, size, saved is { ByHand: false, Cache.Kv: not "f16" } ? FitChoice.Pack : FitChoice.SystemMemory).Setup;
    }
    /// <summary>The loaded model a start stops: the same file, else the one in use unless it loads alongside.</summary>
    ServedModel? Stops(LocalModel model, bool alongside) =>
        ModelInUse.Replaces(ModelServing.ProfileId(model), profile?.Id, Loaded.Select(s => s.Profile.Id).ToArray(), alongside) is { } id ? Loaded.First(s => s.Profile.Id == id) : null;

    /// <summary>Starts a GGUF model with llama.cpp. It becomes the model in use and stops the one before it, or keeps that one
    /// when it loads alongside. Returns false when it did not start.</summary>
    async Task<bool> StartModel(LocalModel model, LaunchPreset? setup = null, Reading? reading = null, bool alongside = false)
    {
        var settings = Library() with { EmbedGguf = false };
        if (!ModelServing.HasRuntime(model, settings))
        {
            Term.Line(Term.Paint(Term.Yellow, "  llama.cpp is not installed yet; it runs GGUF models."));
            if (await InstallRuntime(force: false) == null) return false;
            settings = Library() with { EmbedGguf = false };
        }
        // Checked before the running model is stopped: a build that can't run this architecture loads nothing.
        try { await ModelServing.CheckArchitecture(model, settings.LlamaServer, CancellationToken.None); }
        catch (ModelLoadException error)
        {
            if (LlamaRuntime.IsManaged(settings.LlamaServer))
            {
                // The picker's "Update and load", as in the app: install the newest llama.cpp for this build, then load.
                var have = (await LlamaRuntime.Inspect(settings.LlamaServer, CancellationToken.None))?.Build;
                Term.Line(Term.Paint(Term.Yellow, "  Needs a newer llama.cpp" + (have is { } b ? " · you have b" + b : "")));
                if (!Confirm("Update llama.cpp and load " + model.Name + "?")) return false;
                LlamaRuntime.SaveLack(host, settings.LlamaServer, model.Path);
                if (await InstallRuntime(force: true) == null) return false;
                settings = Library() with { EmbedGguf = false };
                try { await ModelServing.CheckArchitecture(model, settings.LlamaServer, CancellationToken.None); }
                catch (ModelLoadException still) { Term.Line(Term.Paint(Term.Red, "  ✗ ") + still.Message); return false; }
            }
            else
            {
                Term.Line(Term.Paint(Term.Red, "  ✗ ") + error.Message);
                Term.Line(Term.Paint(Term.Dim, "  Needs a newer llama.cpp than the one at " + Path.GetDirectoryName(settings.LlamaServer) + ": https://github.com/ggml-org/llama.cpp/releases/latest · or run /models runtime for one Mason manages."));
                return false;
            }
        }
        if (reading == null)
        {
            reading = await ReadFor(model, alongside, setup?.Context);
        }
        var start = setup ?? StartSetup(model, reading); var cache = start.Cache ?? new();
        var stops = Stops(model, alongside); var name = ModelsPage.Name(model);
        // Beside a model that still answers the new one only waits its turn; otherwise it is used from the next message.
        bool connected = alongside && InUse == null && profile is { } server && await Serves(server, key);
        bool takesOver = ModelInUse.TakesOver(ModelServing.ProfileId(model), profile?.Id, Loaded.Select(s => s.Profile.Id).ToArray(), alongside, connected);
        serving ??= new ModelServing();
        string scripts = Path.Combine(AppContext.BaseDirectory, "model-runtime");
        Task<ServedModel> Launch(bool device)
        {
            Term.Line();
            Term.Line("  " + Term.Paint(Term.Bold, "Starting " + model.Name) + Term.Paint(Term.Dim, $" · {ModelLadder.Label(start.Context)} · {(device ? "GPU" : "CPU")}" + (stops != null && stops.Model.Path != model.Path ? " · stops " + ModelsPage.Name(stops.Model) : "")));
            return Stages((ct, progress, phase) => serving.Start(model, settings, device, scripts, ct, progress, new ModelLaunchOptions(start.Context) { Cache = cache, ByHand = start.ByHand, Device = device && model.Format == "GGUF" ? reading.Sample?.Adapters.FirstOrDefault()?.Device ?? "" : "" }, phase, stops));
        }
        ServedModel live;
        try
        {
            try { live = await Launch(start.Gpu); }
            catch (ModelGpuUnavailableException error) when (start.Gpu)
            {
                Term.Line(Term.Paint(Term.Yellow, "  " + error.Message));
                if (!Confirm("Start it on the processor instead? Replies will be much slower.")) { UseAnother(stops); return false; }
                live = await Launch(false);
            }
        }
        catch (OperationCanceledException) { UseAnother(stops); throw; }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or TimeoutException or IOException)
        {
            Term.Line(Term.Paint(Term.Red, "  ✗ " + model.Name + " did not start. ") + error.Message);
            UseAnother(stops);
            return false;
        }
        // run-fixes.md §3: a start that stepped down for memory runs at the smaller size and says so.
        if (live.StartNote is { } stepped) Term.Line(Term.Paint(Term.Yellow, "  " + stepped));
        if (live.ReaderNote is { } off)
        {
            Term.Line(Term.Paint(Term.Yellow, "  " + off));
            LlamaNotice? newer = null;
            try { newer = LlamaRuntime.CachedNotice(await LlamaRuntime.CheckDaily(host, settings.LlamaServer, false, CancellationToken.None), settings.LlamaServer); } catch (OperationCanceledException) { }
            Term.Line(Term.Paint(Term.Dim, newer != null ? $"  llama.cpp b{newer.New} is out (you have b{newer.Old}) · /models runtime" : LlamaRuntime.IsManaged(settings.LlamaServer) ? "  Mason looks for a newer llama.cpp every day." : "  https://github.com/ggml-org/llama.cpp/releases"));
        }
        var ran = SetupOf(live);
        LaunchPreset.Save(host, model.Path, ran.Context, ran.Gpu, ran.Gpu ? ran.Cache : null, ran.ByHand);
        if (takesOver)
        {
            Use(live);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LastModelFile)!);
                File.WriteAllText(LastModelFile, JsonSerializer.Serialize(new LastModel(model.Path, ran.Gpu, ran.Context, ran.Gpu ? ran.Cache : null)));
            }
            catch (IOException) { /* Remembering the choice is a convenience; the model is already running. */ }
        }
        Term.Line("  " + Term.Paint(Term.Green, "✓ Ready") + Term.Paint(Term.Dim, " · " + live.Profile.Endpoint.Replace("http://", "").TrimEnd('/') + " · ")
            + (takesOver ? (conversation == null ? "this session now codes with " : "this chat now uses ") + name : name + " is loaded beside " + NameOf(profile!) + ". /model " + name + " uses it") + Term.Paint(Term.Dim, " · stops when you leave mason"));
        if (live.Profile.Checks.LastOrDefault() is { State: not "Passed" } check) Term.Line(Term.Paint(Term.Yellow, "  Its first reply check did not pass: " + check.Detail));
        return true;
    }

    /// <summary>Runs a model start behind the stage line "✓ inspect   ✓ load   ⠹ check   · ready   0:14 · esc cancels", then leaves the final stages on screen.</summary>
    async Task<ServedModel> Stages(Func<CancellationToken, Action<string>, Action<ModelStartupPhase>, Task<ServedModel>> work)
    {
        string[] names = ["inspect", "load", "check", "ready"];
        int stage = 0; using var stop = new CancellationTokenSource(); var outer = run; run = stop;
        var clock = System.Diagnostics.Stopwatch.StartNew(); int frame = 0;
        string Line(bool styled, string? failed = null)
        {
            var parts = names.Select((name, i) =>
                i < stage || stage == 3 && failed == null && i == 3 ? (styled ? Term.Paint(Term.Green, "✓ " + name) : "✓ " + name)
                : i == stage ? (failed != null ? (styled ? Term.Paint(Term.Red, "✗ " + name) : "✗ " + name) : "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"[frame / 2 % 10] + " " + name)
                : "· " + name);
            return "  " + string.Join("   ", parts);
        }
        try
        {
            var task = Task.Run(() => work(stop.Token, _ => { }, phase => stage = (int)phase));
            while (!task.IsCompleted)
            {
                if (Term.Interactive && Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Escape) stop.Cancel();
                frame++;
                Term.Status(Line(false) + $"      {clock.Elapsed:m\\:ss} · esc cancels");
                await Task.Delay(80);
            }
            Term.Status("");
            try { var result = await task; stage = 3; Term.Line(Line(true) + Term.Paint(Term.Dim, $"      {clock.Elapsed:m\\:ss}")); return result; }
            catch (Exception error) { Term.Line(Line(true, error.Message)); throw; }
        }
        finally { run = outer; Term.Status(""); }
    }

    /// <summary>/models stop [NAME or NUMBER]: unloads the model in use, or the named one. Another loaded model is used next, if there is one.</summary>
    void StopModel(string wanted)
    {
        var loaded = Loaded;
        if (loaded.Length == 0) { Term.Line(Term.Paint(Term.Dim, "  This session hasn't loaded a model.")); return; }
        ServedModel? live = InUse;
        if (wanted.Length > 0)
        {
            var matches = int.TryParse(wanted, out var number) && number >= 1 && number <= local.Length ? loaded.Where(s => s.Model.Path.Equals(local[number - 1].Path, StringComparison.OrdinalIgnoreCase)).ToArray()
                : loaded.Where(s => ModelsPage.Name(s.Model).Contains(wanted, StringComparison.OrdinalIgnoreCase) || s.Model.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) throw new ArgumentException("More than one loaded model matches. Use its number from /models.");
            live = matches.FirstOrDefault() ?? throw new ArgumentException("No loaded model matches \"" + wanted + "\". Loaded: " + string.Join(", ", loaded.Select(s => ModelsPage.Name(s.Model))) + ".");
        }
        if (live == null) throw new ArgumentException(NameOf(profile!) + " is a server Mason didn't start. Name a loaded model: " + string.Join(", ", loaded.Select(s => ModelsPage.Name(s.Model))) + ".");
        try { serving!.Stop(live); } catch (InvalidOperationException) { }
        Term.Line(Term.Paint(Term.Dim, "  Stopped " + ModelsPage.Name(live.Model) + "."));
        UseAnother(live);
    }
    /// <summary>After a model stopped: when it was the one in use, another loaded one takes over, or none is in use.</summary>
    void UseAnother(ServedModel? stopped)
    {
        if (stopped == null || profile?.Id != stopped.Profile.Id || InUse != null) return;
        if (Loaded.LastOrDefault() is not { } next) { profile = null; return; }
        Use(next);
        Term.Line(Term.Paint(Term.Dim, "  Now using " + ModelsPage.Name(next.Model) + "."));
    }
    void StopAllModels() { try { serving?.Dispose(); } catch (Exception e) when (e is InvalidOperationException or IOException) { } serving = null; }

    // ---- runtime -----------------------------------------------------------------------------------------------

    /// <summary>Installs the llama.cpp build that matches this computer's GPU after confirmation. Returns llama-server.exe, or null.</summary>
    async Task<string?> InstallRuntime(bool force)
    {
        var settings = Library();
        if (!force && File.Exists(settings.LlamaServer)) return settings.LlamaServer;
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(30) };
        // The build already in use decides the backend; a first install follows the GPU.
        var (backend, release) = await Busy("Finding the current llama.cpp release", async (ct, _) =>
        {
            var sample = await EngineDevices.Read(settings.LlamaServer, settings.Python, ct);
            // A build that can't use the graphics chip there is makes way for one that can.
            int beyond = await LlamaRuntime.Beyond(host, settings.LlamaServer, ct);
            string wanted = File.Exists(settings.LlamaServer) && sample.Engine != EngineGraphics.NoBackend ? LlamaRuntime.BackendKey(settings.LlamaServer) : QuickSetup.Backend(sample);
            var found = await LlamaRuntime.Latest(http, wanted, ct, beyond);
            if (found == null && wanted != "cpu") { wanted = "cpu"; found = await LlamaRuntime.Latest(http, wanted, ct, beyond); }
            return (wanted, found);
        });
        if (release == null) { Term.Line(Term.Paint(Term.Red, "  No llama.cpp release for Windows was found.")); return null; }
        if (force && LlamaRuntime.IsManaged(settings.LlamaServer) && backend == LlamaRuntime.BackendKey(settings.LlamaServer) && await LlamaRuntime.Inspect(settings.LlamaServer, CancellationToken.None) is { Build: { } have } && have >= release.Build)
        {
            Term.Line(Term.Paint(Term.Dim, $"  llama.cpp b{have} is the newest release for {LlamaRuntime.BackendLabel(backend)}."));
            return settings.LlamaServer;
        }
        var assets = release.For(backend);
        if (assets == null) { Term.Line(Term.Paint(Term.Red, "  Release " + release.Tag + " has no Windows x64 build.")); return null; }
        Term.Line($"  llama.cpp {release.Tag} · {LlamaRuntime.BackendLabel(backend)} · {HubFormat.Size(assets.Sum(a => a.Size))}");
        Term.Line(Term.Paint(Term.Dim, "  From the official ggml-org release on GitHub, checked against the release, installed under " + LlamaRuntime.ManagedRoot));
        if (!Confirm("Download and install it?")) return null;
        string installed = await Busy("Installing llama.cpp", (ct, progress) => LlamaRuntime.Install(http, release, backend, progress, ct));
        string server = Path.GetFileName(installed).Equals("llama-server.exe", StringComparison.OrdinalIgnoreCase) ? installed : Path.Combine(installed, "llama-server.exe");
        if (!File.Exists(server)) { Term.Line(Term.Paint(Term.Red, "  The release was installed but llama-server.exe is missing in " + installed)); return null; }
        Store.Write("model-library.json", Library() with { LlamaServer = server });
        return server;
    }

    // ---- Hugging Face ------------------------------------------------------------------------------------------

    async Task Search(string query)
    {
        if (query.Length == 0) throw new ArgumentException("Use /models search TEXT, for example /models search qwen coder.");
        using var hub = Hub();
        var results = await Busy("Searching Hugging Face", (ct, _) => hub.Search(query, "", "", ct));
        // GGUF builds first because this session can run them; nothing is left out, each result says what it is for.
        hubResults = results.OrderBy(m => m.Format == "GGUF" ? 0 : 1).Take(20).ToArray();
        if (hubResults.Length == 0) { Term.Line(Term.Paint(Term.Dim, "  Nothing on Hugging Face matches \"" + query + "\".")); return; }
        var facts = await Facts(Library(), CancellationToken.None);
        Term.Line();
        for (int i = 0; i < hubResults.Length; i++)
        {
            var model = hubResults[i]; var verdict = ModelCompatibility.Assess(model, facts);
            Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {Term.Paint(Term.Bold, Term.Clip(model.Id, 60))}" + Term.Paint(Term.Dim, $"  {model.Format}{(model.Size.Length > 0 ? " · " + model.Size : "")} · {model.Signals}{(model.Gated ? " · access terms" : "")}"));
            Term.Line(Term.Paint(Term.Dim, "      " + Term.Clip(verdict.RoleLabel + " · " + verdict.Summary, Term.Width - 8)));
            // B1b: what its Hugging Face entry declares, before anything is downloaded.
            if (model.Declared?.Chips() is { Length: > 0 } chips) Term.Line(Term.Paint(Term.Dim, "      " + Term.Clip(ModelDeclaration.SourceLabel("hub") + ": " + string.Join(" · ", chips), Term.Width - 8)));
        }
        if (results.Length > hubResults.Length) Term.Line(Term.Paint(Term.Dim, $"      … {results.Length - hubResults.Length} more results. Narrow the search to see them."));
        Term.Line(Term.Paint(Term.Dim, "  See the builds of one with /models download NUMBER."));
    }

    /// <summary>"/models download REPOSITORY" lists its builds; adding a build number or name downloads it.</summary>
    async Task Download(string argument)
    {
        var words = argument.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) throw new ArgumentException("Use /models download NUMBER (from a search) or OWNER/NAME, then choose a build.");
        string id = int.TryParse(words[0], out var number) && number >= 1 && number <= hubResults.Length ? hubResults[number - 1].Id : HubFormat.Repo(words[0]);
        using var hub = Hub();
        var (repository, sample) = await Busy("Reading " + id, async (ct, _) => (await hub.Inspect(id, ct), await EngineDevices.Read(Library().LlamaServer, Library().Python, ct)));
        var pc = PcMemory.From(sample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB);
        double budget = pc.PickBudgetGiB;
        ModelDeclaration? declared = null;
        try
        {
            declared = await hub.Declared(id, CancellationToken.None);
            Term.Line(Term.Paint(Term.Dim, "  " + (declared.Chips() is { Length: > 0 } chips ? ModelDeclaration.SourceLabel("hub") + ": " + string.Join(" · ", chips) : ModelDeclaration.NotDeclared)));
        }
        catch (Exception e) when (e is IOException or HttpRequestException or System.Text.Json.JsonException or OperationCanceledException) { }
        var variants = repository.Variants;
        if (variants.Length == 0) { Term.Line(Term.Paint(Term.Yellow, "  " + id + " has no downloadable model files.")); return; }
        var best = ModelsPage.BestFit(variants, pc, declared?.TrainContext);
        if (words.Length < 2)
        {
            // The header of the suggested build rates every build: the context costs the same for all of them.
            HubHeader? header = null;
            if ((best ?? variants.FirstOrDefault(ModelsPage.RunsAlone)) is { Weights.Length: > 0 } sampled)
                try { header = await Busy("Reading " + sampled.Name, (ct, _) => hub.Header(id, repository.Revision, sampled, ct)); }
                catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or OperationCanceledException) { }
            Term.Line();
            Term.Line("  " + Term.Paint(Term.Bold, repository.Id) + Term.Paint(Term.Dim, $"  license {(repository.License.Length > 0 ? repository.License : "not stated")}{(repository.Gated ? " · access terms apply" : "")} · {budget:0.0} GiB of memory available for a model"));
            for (int i = 0; i < variants.Length && i < 40; i++)
            {
                var v = variants[i];
                var estimate = ModelsPage.Option(id, v, pc, declared);
                (string Text, bool Good)? rated = header != null && ModelsPage.RunsAlone(v) ? ModelsCard.Rate(header.Profile(v), sample) : null;
                string fit = rated is { } known ? Term.Paint(known.Good ? Term.Green : Term.Yellow, known.Text) : v.Format == "GGUF" && !ModelsPage.RunsAlone(v) ? Term.Paint(Term.Dim, "helps another model") : v.Format != "GGUF" ? Term.Paint(Term.Dim, "runs in the desktop app") : estimate.Room != null
                    ? Term.Paint(estimate.Fit == PcFitKind.OnGraphicsCard ? Term.Green : Term.Yellow, estimate.Estimate)
                    : Term.Paint(Term.Yellow, "Above suggested budget");
                Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {Term.Clip(v.Name, 46).PadRight(46)} {Term.Paint(Term.Dim, (HubFormat.Size(v.Bytes) + (v.Quality.Length > 0 ? " · " + v.Quality : "")).PadRight(40))} {fit}{(v == best ? Term.Paint(Term.Accent, "  ← suggested") : "")}");
            }
            Term.Line(Term.Paint(Term.Dim, $"  Download one with /models download {repository.Id} NUMBER."));
            return;
        }
        var variant = int.TryParse(words[1], out var pick) && pick >= 1 && pick <= variants.Length ? variants[pick - 1]
            : variants.Where(v => v.Name.Contains(words[1], StringComparison.OrdinalIgnoreCase)).OrderByDescending(ModelsPage.RunsAlone).FirstOrDefault() ?? throw new ArgumentException("No build of " + id + " matches \"" + words[1] + "\".");
        await DownloadVariant(hub, repository, variant);
    }

    /// <summary>Downloads one build through the shared download queue, then offers to start it.</summary>
    async Task<bool> DownloadVariant(HubClient hub, HubRepository repository, HubVariant variant)
    {
        string folder = Downloads().Folder;
        Term.Line($"  {Term.Paint(Term.Bold, repository.Id)} · {variant.Name} · {HubFormat.Size(variant.Bytes)} · license {(repository.License.Length > 0 ? repository.License : "not stated")}");
        Term.Line(Term.Paint(Term.Dim, "  From huggingface.co, each file verified against its published hash, saved under " + folder));
        // run-fixes.md §4: a vision build brings its projector (F16, else BF16, else F32) beside the weights.
        bool reader = variant.Role == AgentRole.Vision;
        if (reader && variant.Files.LastOrDefault(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase)) is { } readerFile)
            Term.Line(Term.Paint(Term.Dim, "  With its picture reader, " + Path.GetFileName(readerFile.Path) + " · " + HubFormat.Size(readerFile.Size) + ", so it can look at pages and pictures"));
        if (repository.Gated) Term.Line(Term.Paint(Term.Yellow, "  This repository has access terms. Accept them on its model page and add a read token in the desktop app if the download is refused."));
        if (!Confirm("Download it?")) return false;
        // The session's queue (Interactive.Downloads.cs): Esc pauses, Enter leaves it going in the background, and a
        // paused download resumes from its partial file with /models resume, here or after mason restarts.
        if (DownloadQueue() is not { } queue) return false;
        var job = queue.Enqueue(repository, variant, folder);
        if (job.State is "Paused" or "Needs attention") queue.Resume(job.Id);
        if (!await Finish(await FollowDownload(queue, job.Id))) return false;
        if (reader) Term.Line(Term.Paint(Term.Green, "  ✓ Picture reader downloaded"));
        job = queue.Snapshot().First(j => j.Id == job.Id);
        var inventory = await Task.Run(() => ModelDiscovery.Scan([new ModelLocation("Downloaded · " + job.Repository, job.Folder)], CancellationToken.None));
        local = [];
        var ready = inventory.Models.FirstOrDefault(Startable);
        if (ready == null) { Term.Line(Term.Paint(Term.Dim, "  It is in the library. /models shows what it is for.")); return true; }
        return !Confirm("Start it now?") || await StartModel(ready);
    }

    /// <summary>Suggests coding models that fit this computer's memory, then downloads and starts the chosen one.</summary>
    async Task QuickSetupFlow()
    {
        using var hub = Hub();
        var sample = await EngineDevices.Read(Library().LlamaServer, Library().Python, CancellationToken.None);
        var pc = PcMemory.From(sample, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / ModelsPage.GiB);
        var options = await Busy("Finding models for this PC", (ct, progress) => ModelsPage.Picks(hub, host, pc, _ => false, progress, ct));
        var picks = ModelsPage.Choose(options.Select(item => item.Option).Where(pick => QuickSetup.Suggestible(pick.Repository)));
        Term.Line($"  {pc.GpuName}" + Term.Paint(Term.Dim, $"  ·  {pc.PickBudgetGiB:0.0} GiB available for a model"));
        if (picks.Length == 0) { Term.Line(Term.Paint(Term.Yellow, "  No fitting model found. Try /models search.")); return; }
        for (int i = 0; i < picks.Length; i++)
        {
            var pick = picks[i];
            Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {Term.Paint(Term.Bold, pick.Repository)} · {pick.Variant.Name} · {HubFormat.Size(pick.Variant.Bytes)}");
            Term.Line(Term.Paint(Term.Dim, "      " + pick.Estimate + " · " + ModelsPage.Declares(pick.ToolCalls, pick.Thinking)));
        }
        Term.Line(Term.Paint(Term.Dim, ModelsPage.PicksFootnote));
        if (!Term.Interactive) return;
        Term.Write("  Download which? Type a number, or press Enter to skip: ");
        var answer = Console.ReadLine()?.Trim();
        if (!int.TryParse(answer, out var number) || number < 1 || number > picks.Length) return;
        var choice = picks[number - 1];
        await DownloadVariant(hub, options.First(o => o.Option == choice).Repository, choice.Variant);
    }

    // ---- updates -----------------------------------------------------------------------------------------------

    /// <summary>Startup line when the llama.cpp Mason manages has a newer release (from runtime-check.json), then a
    /// refresh in the background for next time. Never blocks the start.</summary>
    void RuntimeNotice()
    {
        string server;
        try { server = Library().LlamaServer; } catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return; }
        if (LlamaRuntime.CachedNotice(LlamaRuntime.LoadCheck(host), server) is { } notice)
            Term.Line("  " + Term.Paint(Term.Dim, $"llama.cpp b{notice.New} is out (you have b{notice.Old}) · /models runtime"));
        _ = Task.Run(async () => { try { await LlamaRuntime.CheckDaily(host, server, false, CancellationToken.None); } catch (Exception) { } });
    }

    /// <summary>/update, /update on|off, and /update install: download, verify and run the Windows installer. The
    /// installer runs once this session has ended, so the session ends here and mason is started again after.</summary>
    async Task<bool> UpdateCommand(string rest)
    {
        if (!rest.Trim().Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            Lines(await CodeUpdates.Command(rest, host, CodeUpdates.CurrentVersion(), canInstall: true));
            return true;
        }
        var current = CodeUpdates.CurrentVersion();
        var state = await Busy("Checking GitHub for the latest Mason", (ct, _) => CodeUpdates.Check(host, force: true, cancellation: ct));
        if (!state.Enabled) { Term.Line(Term.Paint(Term.Yellow, "  Update checks are off. /update on switches them back on.")); return true; }
        if (CodeUpdates.Newer(state, current) is not { } latest)
        {
            Term.Line(state.Latest == null ? "  Could not reach GitHub to check for updates. This is Mason " + current + "." : "  Mason " + current + " is the latest release.");
            return true;
        }
        var program = AppContext.BaseDirectory;
        if (CodeUpdates.Portable(program) || CodeUpdates.Portable(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(program)) ?? program))
        {
            Term.Line($"  This is a portable copy, so it has no installer. Mason {latest} is on its release page: {state.Url}");
            return true;
        }
        if (CodeUpdates.SetupAsset(state) is not { } setup) { Term.Line(Term.Paint(Term.Yellow, $"  Mason {latest} has no Windows installer yet. Its release page: {state.Url}")); return true; }
        if (Mutex.TryOpenExisting(@"Local\MasonAgent.Desktop.App", out var open)) { open.Dispose(); Term.Line(Term.Paint(Term.Yellow, "  Mason Agent is open. Close it first (or update from its sidebar card), then run /update install again.")); return true; }
        Term.Line($"  Mason {latest} · {setup.Name} · {setup.Size / 1048576d:0} MB" + Term.Paint(Term.Dim, " · from github.com/" + CodeUpdates.Repository + ", checked against the release"));
        if (!Confirm("Download and install it? This session ends while it installs.")) return true;
        string path;
        try
        {
            path = await Busy("Downloading Mason " + latest, (ct, progress) => CodeUpdates.DownloadInstaller(host, (done, total) => progress($"Downloading {latest} · {done / 1048576d:0} of {total / 1048576d:0} MB"), ct));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or HttpRequestException or InvalidOperationException or UnauthorizedAccessException)
        {
            Term.Line(Term.Paint(Term.Red, "  ✗ Couldn't update. ") + error.Message + Term.Paint(Term.Dim, "  Download page: " + state.Url));
            return true;
        }
        Term.Line(Term.Paint(Term.Green, "  ✓ Verified") + Term.Paint(Term.Dim, " · matches the release"));
        try { StopAllModels(); CodeUpdates.StartInstaller(host, path, Environment.ProcessId, relaunch: null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Term.Line(Term.Paint(Term.Red, "  ✗ Couldn't start the installer. ") + error.Message + Term.Paint(Term.Dim, "  It is saved at " + path));
            return true;
        }
        Term.Line($"  Installing Mason {latest} now. Start mason again in a minute.");
        return false;
    }

    // ---- first run ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Runs when nothing is answering at startup, so plain "mason" needs no options: restart the model used last time,
    /// otherwise offer the coding models on this computer, otherwise offer to find and download one.
    /// </summary>
    async Task FirstRun()
    {
        if (!Term.Interactive) return; // the banner already said how to get a model
        try
        {
            LastModel? last = null;
            try { if (File.Exists(LastModelFile)) last = JsonSerializer.Deserialize<LastModel>(File.ReadAllText(LastModelFile)); }
            catch (Exception e) when (e is JsonException or IOException) { }
            if (last != null && File.Exists(last.Path))
            {
                var again = (await Task.Run(() => ModelDiscovery.Scan([new ModelLocation("Last used", Path.GetDirectoryName(last.Path)!)], CancellationToken.None))).Models
                    .FirstOrDefault(m => m.Path.Equals(last.Path, StringComparison.OrdinalIgnoreCase));
                if (again != null && Startable(again))
                {
                    Term.Line(Term.Paint(Term.Dim, "  No model is running, so Mason is starting the one you used last."));
                    if (await StartModel(again, new(last.Context, last.Gpu, last.Cache))) return;
                }
            }
            await Scan();
            var choices = local.Where(Startable).Take(12).ToArray();
            Term.Line();
            if (choices.Length == 0)
            {
                Term.Line("  No model is running and no model Mason can run was found on this computer.");
                if (Confirm("Find one that fits this computer and download it?")) await QuickSetupFlow();
                else Term.Line(Term.Paint(Term.Dim, "  Later: /models setup, /models search TEXT, or start your own server and type /model."));
                return;
            }
            Term.Line("  No model is running. Models on this computer:");
            for (int i = 0; i < choices.Length; i++) Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {Term.Paint(Term.Bold, Term.Clip(choices[i].Name, 60))}" + Term.Paint(Term.Dim, $"  {choices[i].Size}"));
            Term.Write("  Start which? Type a number, or press Enter to skip: ");
            var answer = Console.ReadLine()?.Trim();
            if (int.TryParse(answer, out var number) && number >= 1 && number <= choices.Length) { var chosen = choices[number - 1]; var reading = await ReadMemory([chosen]); if (Picker(chosen, reading, StartSetup(chosen, reading)) is { } pick) await StartModel(chosen, pick, reading); }
            else Term.Line(Term.Paint(Term.Dim, "  Later: /models lists them · /models setup suggests a download · /model switches to a running server."));
        }
        catch (OperationCanceledException) { Term.Line(Term.Paint(Term.Yellow, "  Cancelled.") + Term.Paint(Term.Dim, " /models continues when you are ready.")); }
        catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            Term.Line(Term.Paint(Term.Red, "  ✗ " + error.Message));
        }
    }
}
