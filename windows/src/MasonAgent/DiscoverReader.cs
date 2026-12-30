using System.Text.Json;
using System.Text.RegularExpressions;
using Mason.Code;

namespace Mason;

/// <summary>Hugging Face asked Mason to slow down, and for how long when it said so.</summary>
public sealed class HubBusyException(string message, TimeSpan? wait = null) : IOException(message) { public TimeSpan? Wait => wait; }
/// <summary>Hugging Face answered that something isn't there, or isn't open to this person.</summary>
public sealed class HubMissingException(string message) : IOException(message);

/// <summary>
/// Reads Discover from Hugging Face (docs/design/discover.md, section 12): the day's list, a search, one model, what was
/// made from it and the makers' pictures. One reader for the whole app; the rules it follows are in <see cref="Discover"/>.
/// </summary>
public sealed class DiscoverReader(HubClient hub, string dataRoot)
{
    public const string CacheFile = "discover-cache.json", SearchFile = "discover-searches.json", PictureFolder = "discover-makers";
    public const int DayModels = 24, DayRequests = 200;
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(24), SearchFresh = TimeSpan.FromHours(1);
    public const int SearchesKept = 12;
    const string Fields = "expand[]=pipeline_tag&expand[]=tags&expand[]=trendingScore&expand[]=baseModels&expand[]=downloads&expand[]=gated";
    const string Whole = Fields + "&expand[]=createdAt&expand[]=childrenModelCount&expand[]=evalResults&expand[]=safetensors&expand[]=cardData";

    /// <summary>An entry of the Hub as Discover needs it.</summary>
    sealed record Entry(string Id, string Task, string[] Tags, double Trending, long Downloads, bool Gated, Discover.Parent? Made, JsonElement Json);
    readonly SemaphoreSlim few = new(6);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    readonly SharedAsk<(Entry? Entry, Budget Used)> asking = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DiscoverModel> models = new(StringComparer.OrdinalIgnoreCase);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, DiscoverMaker> makers = new(StringComparer.OrdinalIgnoreCase);

    // ---- asking --------------------------------------------------------------------------------------------------

    /// <summary>Counts the requests of one reading; past its limit, or once Hugging Face says to slow down, nothing more is asked.</summary>
    sealed class Budget(int most) { int used; public volatile bool Stopped, Missed; public bool Take() => !Stopped && Interlocked.Increment(ref used) <= most; }
    async Task<JsonElement?> Ask(string path, Budget budget, CancellationToken ct)
    {
        if (!budget.Take()) return null;
        await few.WaitAsync(ct).ConfigureAwait(false);
        try { return await hub.Api(path, ct).ConfigureAwait(false); }
        catch (HubBusyException) { budget.Stopped = true; return null; }
        catch (Exception e) when (e is IOException and not HubBusyException or JsonException) { budget.Missed |= e is not HubMissingException; return null; }
        finally { few.Release(); }
    }
    static string Text(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static double Number(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    static Entry? Read(JsonElement m)
    {
        var id = Text(m, "id"); if (!HubFormat.IsRepo(id)) return null;
        Discover.Parent? made = null;
        if (m.TryGetProperty("baseModels", out var b) && b.ValueKind == JsonValueKind.Object && b.TryGetProperty("models", out var up) && up.ValueKind == JsonValueKind.Array)
            made = new(Text(b, "relation"), up.EnumerateArray().Select(x => Text(x, "id")).Where(HubFormat.IsRepo).ToArray()); // it can be any text
        var tags = m.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray() : [];
        bool gated = m.TryGetProperty("gated", out var g) && g.ValueKind is JsonValueKind.True or JsonValueKind.String;
        return new(id, Text(m, "pipeline_tag"), tags, Number(m, "trendingScore"), (long)Number(m, "downloads"), gated, made, m);
    }
    async Task<Entry[]> List(string query, Budget budget, CancellationToken ct) =>
        await Ask("models?direction=-1&" + query, budget, ct).ConfigureAwait(false) is { ValueKind: JsonValueKind.Array } found ? found.EnumerateArray().Select(Read).OfType<Entry>().ToArray() : [];
    /// <summary>One repository, asked for once while Mason is open; one that couldn't be read is asked for again. The day's
    /// list and a search that want it at the same time share the request, and stopping one of them leaves the other its answer.</summary>
    async Task<Entry?> One(string id, Budget budget, CancellationToken ct)
    {
        if (entries.TryGetValue(id, out var known)) return known;
        var (entry, used) = await asking.Get(id, Fetch, ct).ConfigureAwait(false);
        budget.Stopped |= used.Stopped; budget.Missed |= used.Missed;
        return entry == null ? null : entries.GetOrAdd(id, entry);
        async Task<(Entry?, Budget)> Fetch(CancellationToken all)
        {
            var one = new Budget(1); if (!budget.Take()) { one.Missed = true; return (null, one); }
            return (await Ask("models/" + HubFormat.Repo(id) + "?" + Whole, one, all).ConfigureAwait(false) is { ValueKind: JsonValueKind.Object } m ? Read(m) : null, one);
        }
    }

    // ---- models --------------------------------------------------------------------------------------------------

    /// <summary>Groups repositories under their models: the model's id and the trending score of everything under it.</summary>
    async Task<(string Id, double Trending)[]> Group(Entry[] found, string[] words, Budget budget, CancellationToken ct)
    {
        var roots = await Task.WhenAll(found.Where(e => Discover.Chats(e.Task) && !Discover.Helper(e.Id, e.Tags)).Select(async e =>
            (Id: await Discover.Root(e.Id, e.Made, async id => (await One(id, budget, ct).ConfigureAwait(false))?.Made, words).ConfigureAwait(false), e.Trending))).ConfigureAwait(false);
        // The model's own score counts too; it is added when the model is read.
        return roots.GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase).Select(g => (g.Key, g.Sum(r => r.Trending) - found.Where(e => e.Id.Equals(g.Key, StringComparison.OrdinalIgnoreCase)).Sum(e => e.Trending))).ToArray();
    }
    /// <summary>Everything Discover shows about a model. Null when Hugging Face doesn't have it.</summary>
    async Task<DiscoverModel?> Fill(string id, double trending, Budget budget, CancellationToken ct)
    {
        if (models.TryGetValue(id, out var known)) return known with { Trending = Math.Max(known.Trending, trending) };
        var asked = One(id, budget, ct);
        var made = List("limit=20&sort=downloads&filter=gguf&filter=" + Uri.EscapeDataString("base_model:quantized:" + id) + "&expand[]=downloads&expand[]=gated&expand[]=tags&expand[]=pipeline_tag&expand[]=gguf", budget, ct);
        var page = Page(id, budget, ct);
        if (await asked.ConfigureAwait(false) is not { } entry) return null;
        var copies = await made.ConfigureAwait(false);
        var own = entry.Tags.Contains("gguf", StringComparer.OrdinalIgnoreCase);
        var from = Discover.BuildOf(id, copies.Select(c => (c.Id, c.Gated))) ?? (own ? id : null);
        HubRepository? build = null;
        if (from != null && budget.Take() && budget.Take())
        {
            await few.WaitAsync(ct).ConfigureAwait(false);
            try { build = await hub.Inspect(from, ct).ConfigureAwait(false); build = build with { Variants = build.Variants.Where(v => v.Format == "GGUF").ToArray() }; }
            catch (HubBusyException) { budget.Stopped = true; }
            // One model whose files can't be read, or not in time, leaves the others as they are.
            catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException or JsonException or KeyNotFoundException) { }
            finally { few.Release(); }
        }
        var file = copies.FirstOrDefault(c => c.Id == from) is { } copy ? ModelDeclaration.FromHub(copy.Json) : null;
        var told = ModelDeclaration.FromHub(entry.Json);
        var children = entry.Json.TryGetProperty("childrenModelCount", out var c) ? c : default; var card = entry.Json.TryGetProperty("cardData", out var d) ? d : default;
        bool reader = build?.Variants.Any(v => v.Files.Any(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase))) == true;
        var model = new DiscoverModel
        {
            Id = entry.Id, Task = entry.Task, Trending = trending + entry.Trending, Downloads = entry.Downloads + copies.Where(c => !c.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)).Sum(c => c.Downloads), License = Text(card, "license"),
            Created = DateTimeOffset.TryParse(Text(entry.Json, "createdAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null,
            Parameters = told.Parameters ?? file?.Parameters ?? 0, Builds = (int)Number(children, "quantized"), FineTunes = (int)Number(children, "finetune"), AddOns = (int)Number(children, "adapter"), SpeedHelpers = (int)Number(children, "drafter"),
            Words = Discover.Words(await page.ConfigureAwait(false), entry.Id), Scores = Scores(entry.Json), Tools = file?.ToolCalls ?? told.ToolCalls, Thinks = file?.Thinks ?? told.Thinks,
            // Files with no image reader can't read images here, whatever the maker's page says.
            Images = build == null ? told.Vision : reader && told.Vision != false ? true : false, Audio = told.Audio, Context = file?.TrainContext ?? told.TrainContext, Architecture = file?.Architecture ?? "", Build = Discover.Whole(build, told.Parameters ?? file?.Parameters ?? 0)
        };
        if (!budget.Stopped && !budget.Missed && (build != null || from == null)) models[entry.Id] = model;
        return model;
    }
    static DiscoverScore[] Scores(JsonElement m)
    {
        if (!m.TryGetProperty("evalResults", out var all) || all.ValueKind != JsonValueKind.Array) return [];
        var scores = new List<DiscoverScore>();
        foreach (var r in all.EnumerateArray().Take(300))
        {
            if (!r.TryGetProperty("data", out var d) || !d.TryGetProperty("dataset", out var set) || !d.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number || Text(set, "id").Length == 0) continue;
            var notes = Text(d, "notes");
            scores.Add(new(Text(set, "id"), Text(set, "task_id"), v.GetDouble(), r.TryGetProperty("verified", out var ok) && ok.ValueKind == JsonValueKind.True, notes.Length > 300 ? notes[..300] : notes));
        }
        return [.. scores];
    }
    async Task<string> Page(string id, Budget budget, CancellationToken ct)
    {
        await few.WaitAsync(ct).ConfigureAwait(false);
        try { return await hub.PageText(id, ct).ConfigureAwait(false); }
        catch (IOException e) { budget.Missed |= e is not HubMissingException; return ""; }
        finally { few.Release(); }
    }
    async Task<DiscoverModel[]> FillAll(IEnumerable<(string Id, double Trending)> ids, Budget budget, CancellationToken ct) =>
        (await Task.WhenAll(ids.Select(x => Fill(x.Id, x.Trending, budget, ct))).ConfigureAwait(false)).OfType<DiscoverModel>().DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    // ---- the day's list -----------------------------------------------------------------------------------------

    /// <summary>The list as it was last read, whatever its age. Never asks Hugging Face.</summary>
    public DiscoverDay? Saved()
    {
        try
        {
            var path = Path.Combine(dataRoot, CacheFile); if (!File.Exists(path)) return null;
            var day = JsonSerializer.Deserialize<DiscoverDay>(File.ReadAllText(path));
            if (day is not { Models: not null, Makers: not null } || day.Models.Any(m => m?.Id == null || m.Scores == null)) return null;
            foreach (var (id, maker) in day.Makers) makers.TryAdd(id, maker);
            return day with { Makers = new(day.Makers, StringComparer.OrdinalIgnoreCase) };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return null; }
    }
    /// <summary>Reads the day's list and keeps it. Throws when Hugging Face doesn't answer at all.</summary>
    public async Task<DiscoverDay> Day(CancellationToken ct)
    {
        var budget = new Budget(DayRequests);
        var found = await List("limit=100&sort=trendingScore&filter=gguf&" + Fields, budget, ct).ConfigureAwait(false);
        if (found.Length == 0) throw budget.Stopped ? new HubBusyException("Hugging Face asked Mason to wait a few minutes.") : new IOException("Hugging Face didn’t answer.");
        var groups = (await Group(found, [], budget, ct).ConfigureAwait(false)).OrderByDescending(g => g.Trending).Take(DayModels);
        var list = await FillAll(groups, budget, ct).ConfigureAwait(false);
        if (list.Length == 0) throw new IOException("Hugging Face didn’t answer.");
        // Only benchmarks two models share can be the day's coding score, so only their pages are read.
        var sets = list.SelectMany(m => m.Scores.Select(s => s.Dataset).Distinct()).GroupBy(s => s).Where(g => g.Count() > 1).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).Take(12).ToArray();
        var about = (await Task.WhenAll(sets.Select(async s => (Id: s, Json: Regex.IsMatch(s, @"^[\w.-]+/[\w.-]+$") ? await Ask("datasets/" + s, budget, ct).ConfigureAwait(false) : null))).ConfigureAwait(false)).Where(s => s.Json != null).ToDictionary(s => s.Id, s => s.Json!.Value);
        string key = Discover.CodingKey(list, id => about.TryGetValue(id, out var j) && j.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.ToString()).ToArray() : []), name = "";
        if (key.Length > 0 && about.TryGetValue(key[..key.IndexOf('|')], out var page)) name = page.TryGetProperty("cardData", out var card) && Text(card, "pretty_name") is { Length: > 0 and < 40 } pretty ? pretty : "";
        await Task.WhenAll(list.SelectMany(m => new[] { m.Maker, m.BuildMaker }).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(m => Maker(m, budget, ct))).ConfigureAwait(false);
        var day = new DiscoverDay(DateTimeOffset.UtcNow, list, new(makers, StringComparer.OrdinalIgnoreCase), key, name);
        try { ModelRecords.WriteAtomic(Path.Combine(dataRoot, CacheFile), JsonSerializer.Serialize(day)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return day;
    }

    // ---- search and one model -------------------------------------------------------------------------------------

    /// <summary>What one search found: the answer without the day's list, which is added when it is shown.</summary>
    sealed record KeptSearch(string Asked, DateTimeOffset At, DiscoverModel[] Models, Dictionary<string, DiscoverMaker> Makers);
    /// <summary>What Hugging Face is asked for. The other filters are judged here, so searches that differ only in those share an answer.</summary>
    static string AskedFor(DiscoverAsk a) => (a.Repository.Length > 0 ? "repository " + a.Repository : a.Name.Length > 0 || a.Maker.Length > 0 ? "name " + a.Name + "|" + a.Maker
        : "kind " + (a.Audio ? "audio" : a.Images ? "images" : "") + "|" + a.UnderGb?.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToLowerInvariant();
    KeptSearch[] KeptSearches()
    {
        try { var path = Path.Combine(dataRoot, SearchFile); return File.Exists(path) ? (JsonSerializer.Deserialize<KeptSearch[]>(File.ReadAllText(path)) ?? []).Where(s => s is { Asked: not null, Models: not null, Makers: not null } && s.Models.All(m => m is { Id: not null, Scores: not null })).ToArray() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return []; }
    }
    void Keep(KeptSearch found)
    {
        try { ModelRecords.WithFileLock(dataRoot, SearchFile, () => ModelRecords.WriteAtomic(Path.Combine(dataRoot, SearchFile), JsonSerializer.Serialize(KeptSearches().Where(s => s.Asked != found.Asked).Prepend(found).Take(SearchesKept)))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The models to judge for an ask. A search from the last hour is answered from this computer, and an older one
    /// when Hugging Face doesn't answer.</summary>
    public async Task<DiscoverModel[]> Search(DiscoverAsk ask, DiscoverDay? day, CancellationToken ct)
    {
        string asked = AskedFor(ask); var kept = await Task.Run(() => KeptSearches().FirstOrDefault(s => s.Asked == asked), ct).ConfigureAwait(false);
        var age = kept == null ? TimeSpan.MaxValue : DateTimeOffset.UtcNow - kept.At;
        // Without a name the answer leaves out what the day's list had, so it goes with that list.
        bool ofTheDay = ask.Repository.Length == 0 && ask.Name.Length == 0 && ask.Maker.Length == 0;
        if (kept != null && age >= TimeSpan.Zero && age < SearchFresh && !(ofTheDay && day?.At > kept.At)) return Answer(kept);
        try { return await AskHub(ask, day, asked, ct).ConfigureAwait(false); }
        catch (IOException) when (kept != null) { return Answer(kept); }
        DiscoverModel[] Answer(KeptSearch from)
        {
            foreach (var m in from.Models) models.TryAdd(m.Id, m); foreach (var (id, maker) in from.Makers) makers.TryAdd(id, maker);
            return [.. (ofTheDay ? day?.Models ?? [] : []).Concat(from.Models).DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase)];
        }
    }
    /// <summary>With a name, what Hugging Face finds; without, the day's list and what is trending of that kind.</summary>
    async Task<DiscoverModel[]> AskHub(DiscoverAsk ask, DiscoverDay? day, string asked, CancellationToken ct)
    {
        var budget = new Budget(120);
        if (ask.Repository.Length > 0) { if (await Model(ask.Repository, budget, ct).ConfigureAwait(false) is not { } exact) return []; KeepWhole([exact], 1); return [exact]; }
        string words = ask.Name; var parts = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string query = "&" + Fields + (words.Length > 0 ? "&search=" + Uri.EscapeDataString(words) : "");
        Entry[] found;
        if (ask.Maker.Length > 0) found = await List("limit=40&sort=trendingScore&author=" + Uri.EscapeDataString(ask.Maker) + query, budget, ct).ConfigureAwait(false);
        else if (words.Length > 0)
        {
            // What people get most, and what is new: a model from this week has few downloads yet.
            var both = await Task.WhenAll(List("limit=50&sort=downloads&filter=gguf" + query, budget, ct), List("limit=20&sort=trendingScore&filter=gguf" + query, budget, ct)).ConfigureAwait(false);
            found = both[0].Take(8).Concat(both[1].Take(8)).Concat(both[0].Skip(8)).Concat(both[1].Skip(8)).DistinctBy(e => e.Id).ToArray();
        }
        else
        {
            string kind = ask.Audio ? "&pipeline_tag=any-to-any" : ask.Images ? "&pipeline_tag=image-text-to-text" : "";
            // About two billion parameters to a gigabyte at the smaller sizes; the real files are judged afterwards.
            string size = ask.UnderGb is { } gb ? "&num_parameters=" + Uri.EscapeDataString("max:" + Math.Max(1, (int)Math.Ceiling(gb * 2)) + "B") : "";
            found = await List("limit=60&sort=trendingScore&filter=gguf" + kind + size + query, budget, ct).ConfigureAwait(false);
        }
        if (found.Length == 0 && (words.Length > 0 || ask.Maker.Length > 0 || day == null))
        {
            if (budget.Stopped) throw new HubBusyException("Hugging Face asked Mason to wait a few minutes.");
            if (await Ask("models?limit=1", budget, ct).ConfigureAwait(false) == null) throw new IOException("Hugging Face didn’t answer.");
        }
        var listed = words.Length == 0 && ask.Maker.Length == 0 ? day?.Models ?? [] : [];
        foreach (var m in day?.Models ?? []) models.TryAdd(m.Id, m);
        // The search's own order holds: a group stands where its first repository does.
        var groups = (await Group(found, parts, budget, ct).ConfigureAwait(false)).Where(g => !listed.Any(m => m.Id.Equals(g.Id, StringComparison.OrdinalIgnoreCase))).Take(words.Length > 0 || ask.Maker.Length > 0 ? 14 : 8).ToArray();
        var filled = await FillAll(groups, budget, ct).ConfigureAwait(false);
        await Task.WhenAll(filled.Select(m => m.Maker).Distinct(StringComparer.OrdinalIgnoreCase).Select(m => Maker(m, budget, ct))).ConfigureAwait(false);
        if (found.Length > 0) KeepWhole(filled, groups.Length); return [.. listed, .. filled];

        // Only a whole answer is kept: one with something missing is asked for again.
        void KeepWhole(DiscoverModel[] all, int wanted)
        {
            if (all.Length < wanted || budget.Stopped || budget.Missed || !all.All(m => models.ContainsKey(m.Id))) return;
            Keep(new(asked, DateTimeOffset.UtcNow, all, all.SelectMany(m => new[] { m.Maker, m.BuildMaker }).Distinct(StringComparer.OrdinalIgnoreCase).Where(makers.ContainsKey).ToDictionary(m => m, m => makers[m])));
        }
    }
    /// <summary>One model by its repository. A build's name gives the model it was made from.</summary>
    public Task<DiscoverModel?> Model(string id, CancellationToken ct) => Model(id, new Budget(30), ct);
    async Task<DiscoverModel?> Model(string id, Budget budget, CancellationToken ct)
    {
        if (await One(HubFormat.Repo(id), budget, ct).ConfigureAwait(false) is not { } entry) return null;
        // Only from a build to what it is a build of: a fine-tune that was asked for stays itself.
        for (int step = 0; step < 6 && entry.Made is { Relation: "quantized", Models: [var up] } && !up.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) && await One(up, budget, ct).ConfigureAwait(false) is { } above; step++) entry = above;
        string root = entry.Id;
        var model = await Fill(root, 0, budget, ct).ConfigureAwait(false);
        if (model != null) await Maker(model.Maker, budget, ct).ConfigureAwait(false);
        return model;
    }
    /// <summary>The files of one repository of builds.</summary>
    public async Task<HubRepository> Build(string id, CancellationToken ct) { var build = await hub.Inspect(id, ct).ConfigureAwait(false); return build with { Variants = build.Variants.Where(v => v.Format == "GGUF").ToArray() }; }
    /// <summary>What was made from a model: "quantized", "finetune", "adapter" or "drafter", most downloaded first.</summary>
    public async Task<(string Id, long Downloads, bool Gguf)[]> MadeFrom(string id, string kind, CancellationToken ct) =>
        (await List("limit=60&sort=downloads&expand[]=downloads&expand[]=tags&filter=" + Uri.EscapeDataString("base_model:" + kind + ":" + HubFormat.Repo(id)), new Budget(2), ct).ConfigureAwait(false)).Select(e => (e.Id, e.Downloads, e.Tags.Contains("gguf"))).ToArray();

    // ---- what models need ------------------------------------------------------------------------------------------

    /// <summary>Models of one architecture, parameter count and declared context have the same layers, so what one file's
    /// header says about memory holds for all of them: most fine-tunes cost no reading at all.</summary>
    public const string ShapesFile = "discover-shapes.json"; const int KeptShapes = 400;
    sealed record Shape(double Bytes, ModelMemoryProfile Profile);
    System.Collections.Concurrent.ConcurrentDictionary<string, Shape>? shapes; readonly object shapeGate = new();
    static string ShapeOf(DiscoverModel m) => m.Architecture.Length == 0 || m.Parameters <= 0 ? "" : m.Architecture + "|" + m.Parameters + "|" + m.Context;
    System.Collections.Concurrent.ConcurrentDictionary<string, Shape> Shapes()
    {
        lock (shapeGate)
        {
            if (shapes != null) return shapes;
            Dictionary<string, Shape>? kept = null;
            try { var path = Path.Combine(dataRoot, ShapesFile); if (File.Exists(path)) kept = JsonSerializer.Deserialize<Dictionary<string, Shape>>(File.ReadAllText(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
            // One kept before its numbers were counted is read again.
            return shapes = new((kept ?? []).Where(s => s.Value is { Bytes: > 0, Profile: { } p } && (p.Numbers > 0 || p.LayerBytes is not { Length: > 0 })), StringComparer.Ordinal);
        }
    }
    /// <summary>What a build needs, when a header of its shape was read; null leaves the estimate from its size.</summary>
    public ModelMemoryProfile? Known(DiscoverModel m, HubVariant variant) => ShapeOf(m) is { Length: > 0 } key && Shapes().TryGetValue(key, out var shape) ? HubHeader.Scale(shape.Profile, shape.Bytes, variant) : null;
    /// <summary>Reads the headers of the shapes not known yet, in the order given and at most <paramref name="most"/>, three
    /// at a time. <paramref name="changed"/> is called after each.</summary>
    public async Task Learn(IEnumerable<DiscoverModel> wanted, int most, Action? changed, CancellationToken ct)
    {
        var unknown = wanted.Where(m => m.Build is { Gated: false } && ShapeOf(m).Length > 0 && !Shapes().ContainsKey(ShapeOf(m))).DistinctBy(ShapeOf).Take(most).ToArray(); if (unknown.Length == 0) return;
        using var three = new SemaphoreSlim(3);
        await Task.WhenAll(unknown.Select(async m =>
        {
            if (Discover.Runnable(m.Build) is not [var smallest, ..]) return;
            await three.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var header = await hub.Header(m.Build!.Id, m.Build.Revision, smallest, ct).ConfigureAwait(false);
                Shapes()[ShapeOf(m)] = new(header.Bytes, ModelMemory.FromHeader(header.File, header.Tensors, header.Bytes)); changed?.Invoke();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or NotSupportedException) { }
            finally { three.Release(); }
        })).ConfigureAwait(false);
        lock (shapeGate)
        {
            try { ModelRecords.WriteAtomic(Path.Combine(dataRoot, ShapesFile), JsonSerializer.Serialize(Shapes().TakeLast(KeptShapes).ToDictionary(s => s.Key, s => s.Value))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }

    // ---- makers -------------------------------------------------------------------------------------------------

    public DiscoverMaker? MakerOf(string id) => makers.GetValueOrDefault(id);
    async Task Maker(string id, Budget budget, CancellationToken ct)
    {
        if (makers.ContainsKey(id) || !Regex.IsMatch(id, @"^[\w.-]+$")) return;
        var about = await Ask("organizations/" + id + "/overview", budget, ct).ConfigureAwait(false) ?? await Ask("users/" + id + "/overview", budget, ct).ConfigureAwait(false);
        if (about is { } a) makers[id] = new(Text(a, "fullname") is { Length: > 0 and < 60 } name ? Regex.Replace(name, @",? (Inc|Ltd|LLC|GmbH)\.?$", "") : id, Text(a, "avatarUrl"));
    }
    /// <summary>A maker's picture as a file on this computer; null when there is none or it can't be read.</summary>
    public async Task<string?> Picture(string maker, CancellationToken ct)
    {
        if (makers.GetValueOrDefault(maker)?.Picture is not { Length: > 0 } from || !Regex.IsMatch(maker, @"^[\w-][\w.-]{0,95}$") || !Uri.TryCreate(from, UriKind.Absolute, out var url)) return null;
        var path = Path.Combine(dataRoot, PictureFolder, maker.ToLowerInvariant() + ".img");
        try
        {
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(30)) return path;
            using var response = await hub.Send(url, 0, ct).ConfigureAwait(false); if (response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true) return null;
            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false); using var kept = new MemoryStream(); var part = new byte[16384]; int read;
            while ((read = await body.ReadAsync(part, ct).ConfigureAwait(false)) > 0) { if (kept.Length + read > 1 << 20) return null; kept.Write(part, 0, read); }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); var fresh = path + "." + Guid.NewGuid().ToString("N"); await File.WriteAllBytesAsync(fresh, kept.ToArray(), ct).ConfigureAwait(false); File.Move(fresh, path, true); return path;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException) { return File.Exists(path) ? path : null; }
    }
}
