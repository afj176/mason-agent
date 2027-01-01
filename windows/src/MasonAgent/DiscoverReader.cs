using System.Text.Json;
using System.Text.RegularExpressions;
using Mason.Code;

namespace Mason;

/// <summary>Hugging Face asked Mason to slow down, and for how long when it said so.</summary>
public sealed class HubBusyException(string message, TimeSpan? wait = null) : IOException(message) { public TimeSpan? Wait => wait; }
/// <summary>Hugging Face answered that something isn't there, or isn't open to this person.</summary>
public sealed class HubMissingException(string message) : IOException(message);

/// <summary>The engine Discover asks what models need: where its server is, the device models go on, and whether they run on the processor.</summary>
public sealed record FitEngine(string Server, string Device, bool Cpu)
{
    /// <summary>From the reading the pages use; null without an engine, or while nothing says yet where models run.</summary>
    public static FitEngine? Of(string server, GpuSample? room) => server.Length == 0 || room is not { Error: null } || room.Engine == EngineGraphics.Unasked ? null
        : ModelsCard.NoChip(room) ? new(server, "", true) : room.Adapters is [{ Device.Length: > 0 } on] ? new(server, on.Device, false) : null;
}

/// <summary>
/// Reads Discover from Hugging Face (docs/design/discover.md, section 12): the day's list, a search, one model, what was
/// made from it and the makers' pictures. One reader for the whole app; the rules it follows are in <see cref="Discover"/>.
/// </summary>
public sealed class DiscoverReader(HubClient hub, string dataRoot)
{
    public const string CacheFile = "discover-cache.json", SearchFile = "discover-searches.json", PictureFolder = "discover-makers";
    public const int DayModels = 24, DayRequests = 240;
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

    /// <summary>Counts the requests of one reading; past its limit, or once Hugging Face says to slow down, nothing more is asked.
    /// <see cref="Missed"/>: something got no answer, so what was read is not all there is.</summary>
    sealed class Budget(int most, Budget? all = null)
    {
        int used; volatile bool stopped, missed;
        public bool Stopped => all?.Stopped ?? stopped;
        public bool Missed => missed;
        public void Stop() { if (all != null) all.Stop(); stopped = missed = true; }
        public void Miss() { missed = true; all?.Miss(); }
        public bool Take() { if (all?.Take() ?? !stopped && Interlocked.Increment(ref used) <= most) return true; Miss(); return false; }
        /// <summary>For one model of the reading: it counts with the others, and knows what it missed itself.</summary>
        public Budget Part() => new(0, this);
    }
    /// <summary>How long Mason waits before it asks once more for something that got no answer, and up to which wait that is worth it.</summary>
    public TimeSpan Again { get; init; } = TimeSpan.FromSeconds(1);
    static readonly TimeSpan Patient = TimeSpan.FromSeconds(20);
    /// <summary>One request, and a second one when the first got no answer. Null when there is none: <see cref="Budget.Missed"/> tells
    /// that from "Hugging Face doesn't have it".</summary>
    async Task<T?> Try<T>(Func<Task<T>> ask, int costs, Budget budget, CancellationToken ct) where T : class
    {
        for (bool second = false; ; second = true)
        {
            if (budget.Stopped) { budget.Miss(); return null; }
            for (int i = 0; i < costs; i++) if (!budget.Take()) return null;
            await few.WaitAsync(ct).ConfigureAwait(false); var watch = System.Diagnostics.Stopwatch.StartNew();
            try { return await ask().ConfigureAwait(false); }
            catch (HubBusyException) { budget.Stop(); return null; }
            // What it has can't be used, or isn't there: that is an answer.
            catch (Exception e) when (e is HubMissingException or InvalidDataException or KeyNotFoundException) { return null; }
            catch (Exception e) when (e is IOException or HttpRequestException or JsonException) { if (second || watch.Elapsed > Patient) { budget.Miss(); return null; } }
            finally { few.Release(); }
            await Task.Delay(Again, ct).ConfigureAwait(false);
        }
    }
    sealed record Answer(JsonElement Json);
    async Task<JsonElement?> Ask(string path, Budget budget, CancellationToken ct) => (await Try(async () => new Answer(await hub.Api(path, ct).ConfigureAwait(false)), 1, budget, ct).ConfigureAwait(false))?.Json;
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
        if (used.Stopped) budget.Stop(); if (used.Missed) budget.Miss();
        return entry == null ? null : entries.GetOrAdd(id, entry);
        async Task<(Entry?, Budget)> Fetch(CancellationToken all)
        {
            var one = new Budget(2); if (!budget.Take()) { one.Miss(); return (null, one); }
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
    /// <summary>Everything Discover shows about a model. Null when Hugging Face doesn't have it. One that got no answer is there with
    /// what is known of it: <see cref="DiscoverModel.Unread"/>.</summary>
    async Task<DiscoverModel?> Fill(string id, double trending, Budget whole, CancellationToken ct)
    {
        if (models.TryGetValue(id, out var known)) return known with { Trending = Math.Max(known.Trending, trending) };
        var budget = whole.Part(); var about = whole.Part(); var builds = whole.Part(); var asked = One(id, about, ct);
        var made = List("limit=20&sort=downloads&filter=gguf&filter=" + Uri.EscapeDataString("base_model:quantized:" + id) + "&expand[]=downloads&expand[]=gated&expand[]=tags&expand[]=pipeline_tag&expand[]=gguf", builds, ct);
        var page = Page(id, budget, ct);
        if (await asked.ConfigureAwait(false) is not { } entry) return about.Missed ? new DiscoverModel { Id = id, Trending = trending, Unread = true, Missed = true } : null;
        var copies = await made.ConfigureAwait(false);
        var own = entry.Tags.Contains("gguf", StringComparer.OrdinalIgnoreCase);
        var from = Discover.BuildOf(id, copies.Select(c => (c.Id, c.Gated))) ?? (own ? id : null);
        // One model whose files can't be read, or not in time, leaves the others as they are.
        HubRepository? build = from == null ? null : await Try(() => hub.Inspect(from, ct), 2, builds, ct).ConfigureAwait(false);
        if (build != null) build = build with { Variants = build.Variants.Where(v => v.Format == "GGUF").ToArray() };
        var file = copies.FirstOrDefault(c => c.Id == from) is { } copy ? ModelDeclaration.FromHub(copy.Json) : null;
        var told = ModelDeclaration.FromHub(entry.Json);
        var children = entry.Json.TryGetProperty("childrenModelCount", out var c) ? c : default; var card = entry.Json.TryGetProperty("cardData", out var d) ? d : default;
        bool reader = build?.Variants.Any(v => v.Files.Any(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase))) == true;
        string words = Discover.Words(await page.ConfigureAwait(false), entry.Id);
        var model = new DiscoverModel
        {
            Unread = builds.Missed && build == null, Missed = budget.Missed || builds.Missed,
            Id = entry.Id, Task = entry.Task, Trending = trending + entry.Trending, Downloads = entry.Downloads + copies.Where(c => !c.Id.Equals(entry.Id, StringComparison.OrdinalIgnoreCase)).Sum(c => c.Downloads), License = Text(card, "license"),
            Created = DateTimeOffset.TryParse(Text(entry.Json, "createdAt"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null,
            Parameters = told.Parameters ?? file?.Parameters ?? 0, Builds = (int)Number(children, "quantized"), FineTunes = (int)Number(children, "finetune"), AddOns = (int)Number(children, "adapter"), SpeedHelpers = (int)Number(children, "drafter"),
            Words = words, Scores = Scores(entry.Json), Tools = file?.ToolCalls ?? told.ToolCalls, Thinks = file?.Thinks ?? told.Thinks,
            // Files with no image reader can't read images here, whatever the maker's page says.
            Images = build == null ? told.Vision : reader && told.Vision != false ? true : false, Audio = told.Audio, Context = file?.TrainContext ?? told.TrainContext, Architecture = file?.Architecture ?? "", Build = Discover.Whole(build, told.Parameters ?? file?.Parameters ?? 0)
        };
        if (!model.Missed) models[entry.Id] = model;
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
    async Task<string> Page(string id, Budget budget, CancellationToken ct) => await Try(() => hub.PageText(id, ct), 0, budget, ct).ConfigureAwait(false) ?? "";
    async Task<DiscoverModel[]> FillAll(IEnumerable<(string Id, double Trending)> ids, Budget budget, CancellationToken ct, Func<DiscoverModel, Task>? arrived = null) =>
        (await Task.WhenAll(ids.Select(async x =>
        {
            var model = await Fill(x.Id, x.Trending, budget, ct).ConfigureAwait(false); if (model != null && arrived != null) await arrived(model).ConfigureAwait(false); return model;
        })).ConfigureAwait(false)).OfType<DiscoverModel>().DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToArray();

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
    /// <param name="arrived">Called with the models read so far, most trending first, and how many there will be.</param>
    public async Task<DiscoverDay> Day(CancellationToken ct, Action<DiscoverModel[], int>? arrived = null)
    {
        var budget = new Budget(DayRequests);
        var found = await List("limit=100&sort=trendingScore&filter=gguf&" + Fields, budget, ct).ConfigureAwait(false);
        if (found.Length == 0) throw budget.Stopped ? new HubBusyException("Hugging Face asked Mason to wait a few minutes.") : new IOException("Hugging Face didn’t answer.");
        var grouping = budget.Part(); var groups = (await Group(found, [], grouping, ct).ConfigureAwait(false)).OrderByDescending(g => g.Trending).Take(DayModels).ToArray();
        var here = new List<DiscoverModel>(); arrived?.Invoke([], groups.Length);
        var list = await FillAll(groups, budget, ct, arrived == null ? null : async model =>
        {
            await Maker(model.Maker, budget, ct).ConfigureAwait(false); DiscoverModel[] now;
            lock (here) { here.Add(model); now = [.. here.OrderByDescending(m => m.Trending)]; }
            arrived(now, groups.Length);
        }).ConfigureAwait(false);
        if (list.All(m => m.Unread)) throw budget.Stopped ? new HubBusyException("Hugging Face asked Mason to wait a few minutes.") : new IOException("Hugging Face didn’t answer.");
        // Only benchmarks two models share can be the day's coding score, so only their pages are read.
        var sets = list.SelectMany(m => m.Scores.Select(s => s.Dataset).Distinct()).GroupBy(s => s).Where(g => g.Count() > 1).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).Take(12).ToArray();
        var about = (await Task.WhenAll(sets.Select(async s => (Id: s, Json: Regex.IsMatch(s, @"^[\w.-]+/[\w.-]+$") ? await Ask("datasets/" + s, budget, ct).ConfigureAwait(false) : null))).ConfigureAwait(false)).Where(s => s.Json != null).ToDictionary(s => s.Id, s => s.Json!.Value);
        string key = Discover.CodingKey(list, id => about.TryGetValue(id, out var j) && j.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array ? t.EnumerateArray().Select(x => x.ToString()).ToArray() : []), name = "";
        if (key.Length > 0 && about.TryGetValue(key[..key.IndexOf('|')], out var page)) name = page.TryGetProperty("cardData", out var card) && Text(card, "pretty_name") is { Length: > 0 and < 40 } pretty ? pretty : "";
        await Task.WhenAll(list.SelectMany(m => new[] { m.Maker, m.BuildMaker }).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(m => Maker(m, budget, ct))).ConfigureAwait(false);
        return Kept(new(DateTimeOffset.UtcNow, list, new(makers, StringComparer.OrdinalIgnoreCase), key, name) { Facts = DiscoverDay.CurrentFacts, Loose = grouping.Missed });
    }
    DiscoverDay Kept(DiscoverDay day)
    {
        try { ModelRecords.WriteAtomic(Path.Combine(dataRoot, CacheFile), JsonSerializer.Serialize(day)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return day;
    }
    /// <summary>Asks again for the models something of was missing, and only for those. The same list when none of them answered.</summary>
    public async Task<DiscoverDay> Mend(DiscoverDay day, CancellationToken ct)
    {
        var budget = new Budget(80); var missed = day.Models.Where(m => m.Missed).ToArray(); if (missed.Length == 0) return day;
        var read = await FillAll(missed.Select(m => (m.Id, m.Trending)), budget, ct).ConfigureAwait(false);
        await Task.WhenAll(read.Select(m => Maker(m.Maker, budget, ct))).ConfigureAwait(false); return With(day, read);
    }
    /// <summary>The list with models that were read again. What is worse than what it had is left out.</summary>
    public DiscoverDay With(DiscoverDay day, IEnumerable<DiscoverModel> newer)
    {
        var better = newer.Where(n => day.Models.Any(m => m.Id.Equals(n.Id, StringComparison.OrdinalIgnoreCase) && m.Missed && (!n.Missed || m.Unread && !n.Unread))).ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        return better.Count == 0 ? day : Kept(day with { Makers = new(makers, StringComparer.OrdinalIgnoreCase), Models = [.. day.Models.Select(m => better.TryGetValue(m.Id, out var n) ? n with { Trending = m.Trending } : m)] });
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
        if (ask.Repository.Length > 0) { if (await Model(ask.Repository, budget, ct).ConfigureAwait(false) is { } exact) { KeepWhole([exact], 1); return [exact]; } Answered(); }
        // An OWNER/NAME that isn't there may be the start of one that is: Hugging Face finds those by the same words.
        string words = ask.Repository.Length > 0 ? ask.Repository : ask.Name; var parts = words[(words.IndexOf('/') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
        // "There is none" is only said of an answer.
        if (found.Length == 0) Answered();
        var listed = words.Length == 0 && ask.Maker.Length == 0 ? day?.Models ?? [] : [];
        if (day is { Facts: DiscoverDay.CurrentFacts }) foreach (var m in day.Models) if (!m.Missed) models.TryAdd(m.Id, m);
        // The search's own order holds: a group stands where its first repository does.
        var groups = (await Group(found, parts, budget, ct).ConfigureAwait(false)).Where(g => !listed.Any(m => m.Id.Equals(g.Id, StringComparison.OrdinalIgnoreCase))).Take(words.Length > 0 || ask.Maker.Length > 0 ? 14 : 8).ToArray();
        var filled = await FillAll(groups, budget, ct).ConfigureAwait(false);
        await Task.WhenAll(filled.Select(m => m.Maker).Distinct(StringComparer.OrdinalIgnoreCase).Select(m => Maker(m, budget, ct))).ConfigureAwait(false);
        if (found.Length > 0) KeepWhole(filled, groups.Length); return [.. listed, .. filled];

        void Answered() { if (budget.Stopped) throw new HubBusyException("Hugging Face asked Mason to wait a few minutes."); if (budget.Missed) throw new IOException("Hugging Face didn’t answer."); }
        // Only a whole answer is kept: one with something missing is asked for again.
        void KeepWhole(DiscoverModel[] all, int wanted)
        {
            if (all.Length < wanted || budget.Missed || !all.All(m => models.ContainsKey(m.Id))) return;
            Keep(new(asked, DateTimeOffset.UtcNow, all, all.SelectMany(m => new[] { m.Maker, m.BuildMaker }).Distinct(StringComparer.OrdinalIgnoreCase).Where(makers.ContainsKey).ToDictionary(m => m, m => makers[m])));
        }
    }
    /// <summary>One model by its repository. A build's name gives the model it was made from. Null when Hugging Face doesn't have it;
    /// throws when it doesn't answer.</summary>
    public async Task<DiscoverModel?> Model(string id, CancellationToken ct)
    {
        var budget = new Budget(30); var model = await Model(id, budget, ct).ConfigureAwait(false);
        return model == null && budget.Missed ? throw (budget.Stopped ? new HubBusyException("Hugging Face asked Mason to wait a few minutes.") : new IOException("Hugging Face didn’t answer.")) : model;
    }
    async Task<DiscoverModel?> Model(string id, Budget budget, CancellationToken ct)
    {
        if (await One(HubFormat.Repo(id), budget, ct).ConfigureAwait(false) is not { } entry) return null; var asked = entry;
        // Only from a build to what it is a build of: a fine-tune that was asked for stays itself.
        for (int step = 0; step < 6 && entry.Made is { Relation: "quantized", Models: [var up] } && !up.Equals(entry.Id, StringComparison.OrdinalIgnoreCase) && await One(up, budget, ct).ConfigureAwait(false) is { } above; step++) entry = above;
        string root = entry.Id;
        var model = await Fill(root, 0, budget, ct).ConfigureAwait(false);
        if (model != null) await Maker(model.Maker, budget, ct).ConfigureAwait(false);
        // A repository of builds that was asked for shows its own, not those most people get.
        if (model is { Unread: false } && !asked.Id.Equals(root, StringComparison.OrdinalIgnoreCase) && asked.Tags.Contains("gguf") && !asked.Id.Equals(model.Build?.Id, StringComparison.OrdinalIgnoreCase))
        {
            try { if (await Build(asked.Id, ct).ConfigureAwait(false) is var own && Discover.Runnable(own).Length > 0) { await Maker(Discover.Owner(own.Id), budget, ct).ConfigureAwait(false); model = model with { Build = Discover.Whole(own, model.Parameters) }; } }
            // What it has can't be used, or isn't there: the model's own builds stay.
            catch (Exception e) when (e is HubMissingException or InvalidDataException) { }
            catch (Exception e) when (e is IOException or HttpRequestException or JsonException) { model = model with { Build = null, Unread = true, Missed = true }; }
        }
        return model;
    }
    /// <summary>The files of one repository of builds.</summary>
    public async Task<HubRepository> Build(string id, CancellationToken ct) { var build = await hub.Inspect(id, ct).ConfigureAwait(false); return build with { Variants = build.Variants.Where(v => v.Format == "GGUF").ToArray() }; }
    /// <summary>What was made from a model: "quantized", "finetune", "adapter" or "drafter", most downloaded first. Throws when Hugging Face
    /// doesn't answer.</summary>
    public async Task<(string Id, long Downloads, bool Gguf)[]> MadeFrom(string id, string kind, CancellationToken ct)
    {
        var budget = new Budget(2); var found = await List("limit=60&sort=downloads&expand[]=downloads&expand[]=tags&filter=" + Uri.EscapeDataString("base_model:" + kind + ":" + HubFormat.Repo(id)), budget, ct).ConfigureAwait(false);
        if (budget.Missed) throw budget.Stopped ? new HubBusyException("Hugging Face asked Mason to wait a few minutes.") : new IOException("Hugging Face didn’t answer.");
        return found.Select(e => (e.Id, e.Downloads, e.Tags.Contains("gguf"))).ToArray();
    }

    // ---- what models need ------------------------------------------------------------------------------------------

    /// <summary>Models of one architecture, parameter count and declared context have the same layers, so what one file's
    /// header says about memory holds for all of them: most fine-tunes cost no reading at all.</summary>
    public const string ShapesFile = "discover-shapes.json"; const int KeptShapes = 400, KeptBuilds = 60;
    static readonly TimeSpan ShapeFresh = TimeSpan.FromDays(30);
    /// <summary>One header: the size of its build, what that says, where its list of tensors is and what it weighs, and the weights
    /// of the other builds whose own lists were read, by the hash of their first file.</summary>
    sealed record Shape(double Bytes, ModelMemoryProfile Profile)
    {
        public DateTimeOffset At { get; init; }
        public GgufPlace? Place { get; init; }
        public BuildWeights? Own { get; init; }
        public System.Collections.Concurrent.ConcurrentDictionary<string, BuildWeights> Builds { get; init; } = new();
    }
    System.Collections.Concurrent.ConcurrentDictionary<string, Shape>? shapes; readonly object shapeGate = new();
    /// <summary>What is being read now, and what the engine or Hugging Face had no use for since Mason was started.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> checking = new(StringComparer.Ordinal); readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> refused = new(StringComparer.Ordinal);
    readonly SharedAsk<bool> learning = new(StringComparer.Ordinal);
    static string ShapeOf(DiscoverModel m) => m.Architecture.Length == 0 || m.Parameters <= 0 ? "" : m.Architecture + "|" + m.Parameters + "|" + m.Context;
    static string FileOf(HubVariant v) => v.Weights is [{ Hash.Length: > 0 } first, ..] ? first.Hash : "";
    System.Collections.Concurrent.ConcurrentDictionary<string, Shape> Shapes()
    {
        lock (shapeGate)
        {
            if (shapes != null) return shapes;
            Dictionary<string, Shape>? kept = null;
            try { var path = Path.Combine(dataRoot, ShapesFile); if (File.Exists(path)) kept = JsonSerializer.Deserialize<Dictionary<string, Shape>>(File.ReadAllText(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
            // One kept by an earlier version is read again: it says less.
            return shapes = new((kept ?? []).Where(s => s.Value is { Bytes: > 0, Profile.Facts: ModelMemoryProfile.CurrentFacts, Builds: not null }), StringComparer.Ordinal);
        }
    }
    void KeepShapes()
    {
        lock (shapeGate)
        {
            try { ModelRecords.WriteAtomic(Path.Combine(dataRoot, ShapesFile), JsonSerializer.Serialize(Shapes().OrderByDescending(s => s.Value.At).Take(KeptShapes).ToDictionary(s => s.Key, s => s.Value))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
    }

    /// <summary>The engine that is asked what a model needs, and where models run with it (docs/design/model-pages.md §4). Set by
    /// whoever reads the graphics chips; without one the header's own estimate stays.</summary>
    public FitEngine? Engine { get; set; }
    string? NeedsKey(string shape, double bytes) => Engine is { } e ? ModelNeeds.HubKey(shape, bytes, e.Cpu ? "" : e.Device) : null;

    /// <summary>What a build needs, when a header of its shape was read; null leaves the estimate from its size. With
    /// <see cref="ModelMemoryProfile.Exact"/> the engine itself worked it out.</summary>
    public ModelMemoryProfile? Known(DiscoverModel m, HubVariant variant)
    {
        if (ShapeOf(m) is not { Length: > 0 } key || !Shapes().TryGetValue(key, out var shape)) return null;
        var from = shape.Profile; var profile = HubHeader.Scale(from, shape.Bytes, variant); const double MiB = 1048576;
        if (shape.Builds.TryGetValue(FileOf(variant), out var weights)) profile = weights.On(profile);
        return NeedsKey(key, shape.Bytes) is { } name && ModelNeeds.Of(dataRoot, name) is { } figures
            ? profile with { Exact = figures.Moved((profile.WeightBytes - from.WeightBytes) / MiB, (profile.HostWeightBytes - from.HostWeightBytes) / MiB, (profile.TiedBytes - from.TiedBytes) / MiB) } : profile;
    }
    /// <summary>What fits is still being worked out for this model, so nothing is said about it yet.</summary>
    public bool Checking(DiscoverModel m) => m.Build != null && ShapeOf(m) is { Length: > 0 } key && !Shapes().ContainsKey(key) && checking.ContainsKey(key);
    /// <summary>The engine can still say more about it: it wasn't asked, or long ago.</summary>
    bool Wanting(string key)
    {
        if (!Shapes().TryGetValue(key, out var shape)) return true;
        return !refused.ContainsKey(key) && (DateTimeOffset.UtcNow - shape.At > ShapeFresh || Engine is { } e && ModelNeeds.Tool(e.Server) != null && ModelNeeds.Of(dataRoot, NeedsKey(key, shape.Bytes)!) == null);
    }

    /// <summary>Works out what models need: one header for each shape that isn't known, which the engine is asked about too,
    /// three at a time in the order given; then the lists of tensors of the builds that <paramref name="builds"/> names.</summary>
    /// <param name="most">The most headers to read.</param>
    /// <param name="changed">Called whenever more is known.</param>
    /// <param name="longest">After this long no further header is begun: on a slow line the rest waits for the next time.</param>
    public async Task Learn(IEnumerable<DiscoverModel> wanted, int most, Action? changed, CancellationToken ct, Func<DiscoverModel, IEnumerable<HubVariant>>? builds = null, TimeSpan? longest = null)
    {
        var all = wanted.Where(m => m.Build is { Gated: false } && ShapeOf(m).Length > 0 && Discover.Runnable(m.Build).Length > 0).ToArray();
        var unknown = all.Where(m => Wanting(ShapeOf(m))).DistinctBy(ShapeOf).Take(most).ToArray(); var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var m in unknown) checking.AddOrUpdate(ShapeOf(m), 1, (_, n) => n + 1);
        if (unknown.Length > 0) changed?.Invoke();
        void Done(DiscoverModel m) { var key = ShapeOf(m); if (checking.AddOrUpdate(key, 0, (_, n) => n - 1) <= 0) checking.TryRemove(key, out _); }
        using var three = new SemaphoreSlim(3); bool learned = false;
        try { await Headers().ConfigureAwait(false); await Weights().ConfigureAwait(false); }
        // What was read stays known also when the rest is no longer waited for.
        finally { if (learned) KeepShapes(); }
        Task Headers() => Task.WhenAll(unknown.Select(async m =>
        {
            try
            {
                await three.WaitAsync(ct).ConfigureAwait(false);
                try { if (longest is not { } limit || watch.Elapsed < limit) learned |= await learning.Get(ShapeOf(m), all => Header(m, changed, all), ct).ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or InvalidDataException or HttpRequestException or NotSupportedException) { }
                finally { three.Release(); }
            }
            finally { Done(m); changed?.Invoke(); }
        }));
        Task Weights() => builds == null ? Task.CompletedTask : Task.WhenAll(all.Select(async m =>
        {
            // A build's own weights can make another one the best, which is then read too.
            for (int round = 0; round < 3; round++)
            {
                if (!Shapes().TryGetValue(ShapeOf(m), out var shape) || shape is not { Place: { } place, Own: not null }) return;
                var unread = builds(m).Where(v => FileOf(v) is { Length: > 0 } file && !shape.Builds.ContainsKey(file) && !refused.ContainsKey(file)).ToArray(); if (unread.Length == 0) return;
                foreach (var four in unread.Chunk(4))
                    await Task.WhenAll(four.Select(async v =>
                    {
                        await three.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var file = FileOf(v); var list = await hub.Tensors(m.Build!.Id, m.Build.Revision, v, place, ct).ConfigureAwait(false);
                            if (BuildWeights.Of(list, shape.Profile) is not { } weights) { refused[file] = true; return; }
                            if (shape.Builds.Count >= KeptBuilds) shape.Builds.Clear(); shape.Builds[file] = weights; learned = true;
                        }
                        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or HubMissingException) { refused[FileOf(v)] = true; }
                        catch (Exception e) when (e is IOException or HttpRequestException) { }
                        finally { three.Release(); }
                    })).ConfigureAwait(false);
                changed?.Invoke();
            }
        }));
    }
    /// <summary>Reads the header of the smallest build and has the engine work out its sizes from it, with nothing downloaded.</summary>
    async Task<bool> Header(DiscoverModel m, Action? changed, CancellationToken ct)
    {
        string key = ShapeOf(m); var smallest = Discover.Runnable(m.Build)[0]; var engine = Engine is { } e && ModelNeeds.Tool(e.Server) != null ? e : null;
        using var copies = engine == null ? null : FitCheck.Open(dataRoot);
        var header = await hub.Header(m.Build!.Id, m.Build.Revision, smallest, ct, copies).ConfigureAwait(false);
        var profile = ModelMemory.FromHeader(header.File, header.Tensors, header.Bytes); Shapes().TryGetValue(key, out var before);
        // The weights are told apart also for a model whose context Mason can't work out from its header: the engine can.
        var own = BuildWeights.Of(header.Tensors, profile); if (own != null && profile.Unknown != null) profile = own.On(profile);
        var shape = new Shape(header.Bytes, profile) { At = DateTimeOffset.UtcNow, Place = header.File.Place, Own = own, Builds = before?.Builds ?? new() };
        if (shape.Own != null && FileOf(smallest) is { Length: > 0 } file) shape.Builds[file] = shape.Own;
        if (engine != null && header.Copied && copies != null)
        {
            var name = ModelNeeds.HubKey(key, header.Bytes, engine.Cpu ? "" : engine.Device); if (before != null) ModelNeeds.Forget(dataRoot, name);
            await ModelNeeds.Measure(dataRoot, name, copies.Model, engine.Server, engine.Device, engine.Cpu, ModelNeeds.FewSizes(profile).Select(s => ("f16", s)), null, ct).ConfigureAwait(false);
            if (ModelNeeds.Of(dataRoot, name) == null) refused[key] = true;
        }
        else if (engine != null) refused[key] = true;
        Shapes()[key] = shape; return true;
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
