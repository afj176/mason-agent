using System.Globalization;
using System.Text.RegularExpressions;
using Mason.Code;

namespace Mason;

/// <summary>How a model fits this PC: all on the graphics card with room for more than the coding floor, just fits,
/// split between graphics and system memory, too large, or a tiny file (code-search models).</summary>
public enum PcFitKind { OnGraphicsCard, JustFits, GraphicsAndMemory, TooLarge, Tiny, Unknown }

/// <summary>This PC as the Models page sizes models: the graphics card's total memory (one adapter), system memory, names.</summary>
public sealed record PcMemory(double? GpuGiB, double SystemGiB, string GpuName = "", string Backend = "")
{
    public double? FreeGiB { get; init; }
    /// <summary>The graphics chip uses the computer's own memory, so there is no more of it in system memory.</summary>
    public bool Shared { get; init; }
    /// <summary>Use current free graphics memory when available, with a desktop and driver reserve.</summary>
    public double? UsableGiB => GpuGiB is double total && total > 0
        ? Math.Max(0, (FreeGiB ?? total) - Math.Max(.5, total * .06)) : null;
    public double PickBudgetGiB => UsableGiB ?? SystemGiB * .5;
    public static PcMemory From(GpuSample? sample, double systemGiB, string backend = "")
    {
        var gpu = sample is { Error: null, Adapters.Length: 1 } ? sample.Adapters[0] : null;
        // The engine can use no graphics chip: models run in system memory.
        var fresh = sample != null && (DateTimeOffset.Now - sample.At).Duration() <= TimeSpan.FromSeconds(15);
        var free = fresh && gpu?.FreeMiB >= 0 && gpu.FreeMiB <= gpu.TotalMiB ? gpu.FreeMiB / 1024 : null;
        return new(gpu?.TotalMiB is > 0 ? gpu.TotalMiB / 1024 : null, systemGiB, gpu?.Name ?? "", backend) { FreeGiB = free, Shared = gpu?.Shared == true };
    }
}

/// <summary>One row of Picks for this PC: a fitting build and the context used to size it.</summary>
public sealed record PickOption(string Repository, HubVariant Variant, double NeededGiB, PcFitKind Fit, int? Room, bool ToolCalls, bool Thinking)
{
    public string Estimate => $"About {NeededGiB:0.0} GB at {ModelsPage.K(Room ?? ContextSizes.CodingFloor())} context";
    public string Publisher => Repository.Contains('/') ? Repository.Split('/')[0] : "";
    public string Name => Regex.Replace(Repository.Split('/').Last(), "(?i)-GGUF$", "");
    public bool PictureReader => Variant.Files.Any(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase));
    /// <summary>The repository's Hugging Face downloads: used to break ties.</summary>
    public long Downloads { get; init; }
    /// <summary>The user's own record for this family here finished coding runs: it moves up in the ranking.</summary>
    public bool OwnRecord { get; init; }
}

/// <summary>
/// The words and numbers of the Models pages (docs/design/models-page.md) that do not need a window: names and sizes,
/// downloads, ranked picks, the best-fit file, run records and the coding-test row. The card itself is <see cref="ModelsCard"/>.
/// Shared by the app and the mason CLI so both say the same thing.
/// </summary>
public static class ModelsPage
{
    public const double GiB = 1073741824d;
    // ---- names and sizes -------------------------------------------------------------------------------------------

    /// <summary>The model's name from its file, without the quantization and shard suffix: "Qwen4-35B-A3B".</summary>
    public static string Name(LocalModel model)
    {
        var file = Directory.Exists(model.Path) ? Path.GetFileName(model.Path.TrimEnd('\\', '/')) : Path.GetFileNameWithoutExtension(model.Path);
        if (file.Length == 0) file = model.Name;
        file = Regex.Replace(file, @"-\d{5}-of-\d{5}$", "", RegexOptions.IgnoreCase);
        if (ModelLadder.Quant(model) is { } quant) file = Regex.Replace(file, @"[-_. ]*" + Regex.Escape(quant) + @"$", "", RegexOptions.IgnoreCase);
        return file.Trim('-', '_', '.', ' ').Length > 0 ? file.Trim('-', '_', '.', ' ') : model.Name;
    }
    /// <summary>"19.8 GB", "908 MB", "35 MB" (binary units, as Windows shows them).</summary>
    public static string Size(long bytes) => bytes >= 1L << 30 ? (bytes / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        : (bytes / 1048576d).ToString("0", CultureInfo.InvariantCulture) + " MB";
    public static string Gb(double gib) => gib.ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    // ---- downloads (Files and folders, /models) ----------------------------------------------------------------

    /// <summary>The strip's progress words: "3.1 of 7.4 GB · 38 MB/s · 2 min left" while bytes arrive,
    /// "3.1 of 7.4 GB · Paused" when stopped. Same words in the app and the CLI.</summary>
    public static string DownloadLine(long received, long total, string state, double bytesPerSecond)
    {
        string amount = (received / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " of " + (total / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (state == "Downloading" && bytesPerSecond > 0)
            return amount + " · " + Size((long)bytesPerSecond) + "/s · " + Math.Max(1, (int)Math.Ceiling((total - received) / bytesPerSecond / 60)).ToString(CultureInfo.InvariantCulture) + " min left";
        return state == "Downloading" ? amount : amount + " · " + state;
    }
    /// <summary>The header chip: "Downloading Gemma-4-12B · 42%", "Paused Gemma-4-12B · 42%".</summary>
    public static string DownloadChip(string name, string state, double percent) =>
        (state is "Paused" or "Pausing" ? "Paused " : "Downloading ") + name + " · " + percent.ToString("0", CultureInfo.InvariantCulture) + "%";
    /// <summary>The actions beside an unfinished download, in order: Pause or Resume (Retry after a failure), then Cancel.</summary>
    public static string[] DownloadActions(string state) => state switch
    {
        "Ready in library" or "Cancelled" => [],
        "Paused" => ["Resume", "Cancel"],
        "Needs attention" => ["Retry", "Cancel"],
        _ => ["Pause", "Cancel"]
    };
    /// <summary>A model file's place in the download queue: "Downloading", "Paused", "Needs attention", "Waiting to download".
    /// Null when it is not in the queue (or already finished).</summary>
    public static string? QueueCell(ModelDownload? job) => job?.State switch
    {
        "Downloading" or "Verifying files" => "Downloading",
        "Pausing" or "Paused" => "Paused",
        "Needs attention" => "Needs attention",
        "Queued" => "Waiting to download",
        _ => null
    };

    // ---- a repository's files -------------------------------------------------------------------------------

    static readonly Regex Precision = new(@"(?<![A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>Files that are not models of their own: projectors (mmproj-, added by the picture-reader box), multi-token
    /// prediction heads (mtp-) and importance matrices (imatrix).</summary>
    public static bool Companion(string fileName) => fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("mtp-", StringComparison.OrdinalIgnoreCase) || fileName.Contains("imatrix", StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// One row per quant of the repository, at the top level or in a folder, a split file as one
    /// row. Projectors, prediction heads and importance matrices are never rows. With <paramref name="reader"/> each row
    /// that has a projector carries it ("+ vision"); without, the same row is offered without it. Labels are the quant
    /// ("Q4_K_M", "BF16"), keeping the file's "UD-" when two rows would otherwise read the same.
    /// </summary>
    public static (string Label, HubVariant Variant)[] DiscoverRows(IEnumerable<HubVariant> variants, bool reader)
    {
        var rows = new List<HubVariant>();
        foreach (var v in variants.Where(v => v.Format == "GGUF" && v.Files.Length > 0))
        {
            if (Companion(Path.GetFileName(v.Files[0].Path))) continue;
            bool vision = v.Name.EndsWith(" + vision", StringComparison.Ordinal);
            rows.Add(vision && !reader ? v with { Name = v.Name[..^9], Files = v.Files.Where(f => !Companion(Path.GetFileName(f.Path))).ToArray(), Role = AgentRole.Implementer } : v);
        }
        static string Base(HubVariant v) => Regex.Replace(Path.GetFileNameWithoutExtension(v.Files[0].Path), @"-\d{5}-of-\d{5}$", "", RegexOptions.IgnoreCase);
        static string Short(HubVariant v) { var name = Base(v); return QuickSetup.Quant(name) is { Length: > 0 } q ? q : Precision.Match(name) is { Success: true } p ? p.Value.ToUpperInvariant() : name; }
        static string Long(HubVariant v) { var name = Base(v); var ud = Regex.Match(name, @"(?<![A-Z0-9])UD-", RegexOptions.IgnoreCase).Success; return ud ? "UD-" + Short(v) : Short(v); }
        var labels = rows.Select(Short).ToArray();
        return rows.Select((v, i) => (labels.Count(l => l == labels[i]) > 1 ? Long(v) : labels[i], v)).OrderBy(r => r.v.Bytes).ToArray();
    }

    /// <summary>A download can be paused or resumed by name: its repository, its name, or any part of either.</summary>
    public static bool DownloadNamed(string repository, string variant, string query) =>
        query.Length == 0 || repository.Contains(query, StringComparison.OrdinalIgnoreCase) || variant.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>"8K", "32K", "128K", "1M" (<see cref="ContextSizes.Label"/>).</summary>
    public static string K(int tokens) => ContextSizes.Label(tokens);
    // ---- picks -----------------------------------------------------------------------------------------------------

    static readonly System.Text.RegularExpressions.Regex TooSmallQuant = new(@"(?<![A-Z0-9])(IQ[12]_|TQ[12]_|Q[12]_|Q3_K_S(?![A-Z0-9])|IQ3_(XXS|XS|S)(?![A-Z0-9]))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    /// <summary>Picks never go below Q3_K_M / IQ3_M: a model that only fits at IQ1, IQ2, Q2 or a small Q3 is left out.</summary>
    public static bool BelowPickFloor(HubVariant v) => TooSmallQuant.IsMatch(v.Name) || TooSmallQuant.IsMatch(Path.GetFileName(v.Files[0].Path));
    // mtp- files are multi-token prediction heads that ride beside a model, not models of their own.
    /// <summary>A build that runs on its own: GGUF weights of a chat model, not a file that helps another one.</summary>
    public static bool RunsAlone(HubVariant v) => Weights(v);
    static bool Weights(HubVariant v) => v.Bytes > 0 && v.Files.Length > 0 && v.Format == "GGUF" && v.Role is AgentRole.Implementer or AgentRole.Vision && Path.GetFileName(v.Files[0].Path) is var name
        && !Companion(name) && !Regex.IsMatch(v.Files[0].Path, @"(?i)(^|/)mtp/|(^|/)(draft|eagle)|-draft");
    // Catalog estimates have no file header yet. A small chat file still needs a
    // working buffer and context, even if the Library would classify it as Tiny.
    // The context share is a rate, not a size on offer: a gigabyte (or a tenth of the weights) for every CatalogTokens.
    const double CatalogTokens = 16384;
    /// <summary>The rough estimate from a file's size alone: the downloads list uses it before there is a file, and the
    /// card for a file whose header gives no estimate.</summary>
    public static double CatalogNeed(long bytes, int tokens) =>
        bytes * 1.05 / GiB + .5 + Math.Max(1, bytes * .1 / GiB) * tokens / CatalogTokens;

    /// <summary>The largest of the model's sizes (<see cref="ContextSizes.Ladder"/>, from the context its card declares)
    /// whose catalog estimate fits this PC; null when none does.</summary>
    static int? CatalogRoom(long bytes, PcMemory pc, long? cap)
    {
        foreach (int context in ContextSizes.Ladder(cap).Reverse())
            if (CatalogNeed(bytes, context) <= pc.PickBudgetGiB) return context;
        return null;
    }
    /// <summary>A pick is ranked by whether it reaches the coding floor, not by how far past it it goes.</summary>
    static int Reach(int? room) => Math.Min(ContextSizes.CodingFloor(), room ?? 0);

    public static HubVariant? BestFit(IEnumerable<HubVariant> variants, PcMemory pc, long? cap = null) =>
        variants.Where(Weights).Where(v => !BelowPickFloor(v))
            .Select(v => (Variant: v, Room: CatalogRoom(v.Bytes, pc, cap), Quality: Array.IndexOf(QuickSetup.QualityOrder, QuickSetup.Quant(v.Name))))
            .Where(v => v.Room != null).OrderByDescending(v => Reach(v.Room))
            .ThenBy(v => v.Quality < 0 ? int.MaxValue : v.Quality).ThenByDescending(v => v.Variant.Bytes)
            .Select(v => v.Variant).FirstOrDefault();

    public static PickOption Option(string repository, HubVariant variant, PcMemory pc, ModelDeclaration? declared)
    {
        var room = CatalogRoom(variant.Bytes, pc, declared?.TrainContext);
        int floor = ContextSizes.CodingFloor();
        var needed = CatalogNeed(variant.Bytes, room ?? ContextSizes.Ladder(declared?.TrainContext).First());
        var fit = room switch
        {
            { } more when more > floor => PcFitKind.OnGraphicsCard,
            > 0 => PcFitKind.JustFits,
            _ => pc.UsableGiB is double gpu && needed <= gpu + (pc.Shared ? 0 : pc.SystemGiB * .5) ? PcFitKind.GraphicsAndMemory : PcFitKind.TooLarge
        };
        return new(repository, variant, needed, fit, room, declared?.ToolCalls == true, declared?.Thinks == true || declared?.Reasoning.Length > 0);
    }

    // ---- where picks come from: read live from Hugging Face, never a hand-kept list -------------------------------

    /// <summary>Publishers whose GGUF conversions are widely used; their repositories are the pick candidates.</summary>
    public static readonly string[] PickPublishers = ["ggml-org", "unsloth", "bartowski", "Qwen", "lmstudio-community"];
    /// <summary>The Hugging Face list for one publisher: its 100 most-downloaded GGUF repositories.</summary>
    public static string PickQuery(string publisher) => "https://huggingface.co/api/models?author=" + Uri.EscapeDataString(publisher) + "&filter=gguf&sort=downloads&direction=-1&limit=100";
    /// <summary>Picks are read again after a day.</summary>
    public static readonly TimeSpan PicksFresh = TimeSpan.FromHours(24);
    /// <summary>Reserve checks for small chat models before filling the 30 available slots by downloads.</summary>
    public static HubModel[] PickCandidates(IEnumerable<HubModel> found)
    {
        var eligible = found.Where(m => !m.Gated && m.Format == "GGUF" && m.Role is AgentRole.Implementer or AgentRole.Vision
                && (m.Declared?.ToolCalls != null || m.HasChatTemplate || m.Tags.Contains("conversational"))
                && !(m.Declared?.TrainContext is > 0 and var holds && holds < ContextSizes.InstructionTokens()) && ModelDeclaration.Specialty(m.Task, m.Tags) == null
                && !Regex.IsMatch(m.Name, @"(?i)embed|rerank|ocr|^bge-|^mtp-|^eagle|draft"))
            .OrderByDescending(m => m.Downloads).ThenBy(m => m.Id, StringComparer.Ordinal)
            .DistinctBy(m => Regex.Replace(m.Name.ToLowerInvariant(), @"^([^_]+)_(?=\1)|[-_]gguf$", "")).ToArray();
        long Count(HubModel model) => model.Declared?.Parameters ?? model.Parameters;
        return eligible.Where(m => Count(m) is > 0 and <= 1_000_000_000).Take(8)
            .Concat(eligible.Where(m => Count(m) is > 1_000_000_000 and <= 3_000_000_000).Take(8))
            .Concat(eligible).DistinctBy(m => m.Id, StringComparer.OrdinalIgnoreCase).Take(30).ToArray();
    }

    public static PickOption[] Choose(IEnumerable<PickOption> options) => options
        .Where(o => o.Room != null && o.Fit is PcFitKind.OnGraphicsCard or PcFitKind.JustFits)
        .OrderByDescending(o => o.ToolCalls).ThenByDescending(o => Reach(o.Room))
        .ThenByDescending(o => o.OwnRecord).ThenByDescending(o => o.Downloads).ThenBy(o => o.Repository, StringComparer.Ordinal)
        .DistinctBy(o => o.Repository, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>A day's pick candidates as read from Hugging Face; sized to this PC each time they are shown.</summary>
    public sealed record PicksCache(DateTimeOffset At, HubRepository[] Repositories, Dictionary<string, PickFacts> Facts);
    public sealed record PickFacts(long Downloads, bool ToolCalls, bool Thinking, long? TrainContext = null);
    public const string PicksCacheFile = "picks-cache-v2.json";

    /// <summary>
    /// Reads the pick candidates (from <see cref="PicksCacheFile"/> when it is less than a day old, else live from Hugging
    /// Face), sizes each to <paramref name="pc"/> and returns the options with their repositories, for <see cref="Choose"/>.
    /// <paramref name="ownFamily"/> says whether the user's own record finished runs with a repository's family.
    /// </summary>
    public static async Task<List<(PickOption Option, HubRepository Repository)>> Picks(HubClient hub, string dataRoot, PcMemory pc, Func<string, bool> ownFamily, Action<string>? say, CancellationToken ct) =>
        PickOptions(await ReadPicks(hub, dataRoot, say, ct), pc, ownFamily);

    /// <summary>The pick candidates: from <see cref="PicksCacheFile"/> when less than a day old, else read live (and saved).</summary>
    public static async Task<PicksCache?> ReadPicks(HubClient hub, string dataRoot, Action<string>? say, CancellationToken ct, bool force = false)
    {
        var path = Path.Combine(dataRoot, PicksCacheFile);
        PicksCache? cache = null;
        try { if (File.Exists(path)) cache = System.Text.Json.JsonSerializer.Deserialize<PicksCache>(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        if (force || cache == null || DateTimeOffset.UtcNow - cache.At > PicksFresh || cache.Repositories.Length == 0)
        {
            var found = new List<HubModel>();
            foreach (var publisher in PickPublishers)
            {
                say?.Invoke("Reading " + publisher + " on Hugging Face");
                try { found.AddRange(await hub.ByPublisher(publisher, ct)); }
                catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException) { }
            }
            var candidates = PickCandidates(found);
            var repositories = new List<HubRepository>();
            foreach (var m in candidates)
            {
                say?.Invoke("Reading the files of " + m.Id);
                try { var repo = await hub.Inspect(m.Id, ct); if (!repo.Gated) repositories.Add(repo); }
                catch (Exception e) when (e is IOException or HttpRequestException or InvalidDataException) { }
            }
            if (found.Count == 0 && cache != null) repositories = cache.Repositories.ToList();
            else
            {
                cache = new(DateTimeOffset.UtcNow, repositories.ToArray(), candidates.ToDictionary(m => m.Id, m => new PickFacts(m.Downloads, m.Declared?.ToolCalls == true, m.Declared?.Thinks == true || m.Declared?.Reasoning.Length > 0, m.Declared?.TrainContext), StringComparer.OrdinalIgnoreCase));
                try { File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cache)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return cache;
    }

    /// <summary>The candidates sized to this PC now: the same build Discover marks as best fit.</summary>
    public static List<(PickOption Option, HubRepository Repository)> PickOptions(PicksCache? cache, PcMemory pc, Func<string, bool> ownFamily)
    {
        var options = new List<(PickOption, HubRepository)>();
        foreach (var repo in cache?.Repositories ?? [])
        {
            if (repo.Gated || cache!.Facts.GetValueOrDefault(repo.Id) is not { } facts ||
                BestFit(repo.Variants, pc, facts.TrainContext) is not { } variant) continue;
            var declared = new ModelDeclaration { ToolCalls = facts.ToolCalls, Thinks = facts.Thinking, TrainContext = facts.TrainContext };
            options.Add((Option(repo.Id, variant, pc, declared) with { Downloads = facts.Downloads, OwnRecord = ownFamily(repo.Id) }, repo));
        }
        return options;
    }
    /// <summary>"Declares tool calls · thinking".</summary>
    public static string Declares(bool toolCalls, bool thinking) => toolCalls ? "Declares tool calls" + (thinking ? " · thinking" : "") : "Tool calls not declared";

    // ---- records ---------------------------------------------------------------------------------------------------

    /// <summary>"11 of 14 finished" (bad when under half finished) or "not used yet".</summary>
    public static (string Text, bool Bad) Runs(ModelRecord? record) => record is { Jobs.Coding.Runs: > 0 } r
        ? ($"{r.Jobs.Coding.Completed} of {r.Jobs.Coding.Runs} finished", r.Jobs.Coding.Completed * 2 < r.Jobs.Coding.Runs)
        : ("not used yet", false);
    /// <summary>Tool calls in the record: right and wrong summed over every family.</summary>
    public static (int Right, int Wrong) Tools(ModelRecord? record) => record == null ? (0, 0) : (record.Tools.Values.Sum(t => t.Ok), record.Tools.Values.Sum(t => t.Failed));
    /// <summary>The largest context size the model has run at here, or null.</summary>
    public static int? ProvenContext(ModelRecord? record) => record?.Contexts.Where(c => c.Value.Runs > c.Value.RanOutOfRoom).Select(c => int.TryParse(c.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? (int?)Math.Max(t, c.Value.PeakPromptTokens) : null).Max();

    public static string PicksFootnote => $"Mason favors declared tool calls, room for {K(ContextSizes.CodingFloor())} context and models that worked well here. Below {K(ContextSizes.CodingFloor())}, try short questions or small edits. Models without declared tools use Mason’s action format and may miss steps.";
    public const string TestCaption = "The same small task each time: fix a small chores page until Mason's 4 browser scenarios pass. Runs on this PC; nothing leaves it.";

    // ---- the coding test row ---------------------------------------------------------------------------------------

    /// <summary>Finished, Tool calls, Tests and Speed for a test record: ("yes · 3m 10s", "21 right · 1 fixed", "4 of 4 pass", "131 tok/s").</summary>
    public static (string Finished, string Tools, string Tests, string Speed, bool Good) TestRow(TestRecord test)
    {
        if (test.NeedsRetest) return ("Retest needed", "", "", "", false);
        var time = TimeSpan.FromSeconds(Math.Max(0, test.Seconds));
        string took = time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes}m {time.Seconds}s" : $"{time.Seconds}s";
        var tools = new List<string> { test.ToolsRight + " right" };
        if (test.ToolsWrong > 0) tools.Add(test.ToolsWrong + " wrong");
        if (test.ToolsFixed > 0) tools.Add(test.ToolsFixed + " fixed");
        return (test.Finished ? "yes · " + took : "no · " + took, string.Join(" · ", tools), $"{test.Passing} of {test.Of} pass",
            test.TokensPerSecond is > 0 ? test.TokensPerSecond.Value.ToString("0", CultureInfo.InvariantCulture) + " tok/s" : "", test.Finished);
    }
    /// <summary>"Test · ~2 min": from a measured speed when there is one (about 6,000 generated tokens), else from the file
    /// size. Always said with "~".</summary>
    public static string TestButton(long bytes, double? tokensPerSecond)
    {
        double minutes = tokensPerSecond is > 0 ? 6000 / tokensPerSecond.Value / 60 + 1 : Math.Max(2, bytes / GiB / 3 + 1);
        return "Test · ~" + Math.Max(1, (int)Math.Round(minutes)).ToString(CultureInfo.InvariantCulture) + " min";
    }

    // ---- the library ----------------------------------------------------------------------------------------------

    static string Plural(int n, string one) => n.ToString(CultureInfo.InvariantCulture) + " " + one + (n == 1 ? "" : "s");
    /// <summary>"7 models · 96.2 GB".</summary>
    public static string Count(int models, long bytes) => Plural(models, "model") + (models > 0 ? " · " + Size(bytes) : "");
    /// <summary>Under the table: vision files load with a model and are not models of their own. Empty when there are none.</summary>
    public static string VisionFiles(int files, long bytes) => files == 0 ? "" : files == 1 ? "1 vision file loads with its model, " + Size(bytes) + "."
        : Plural(files, "vision file") + " load with their models, " + Size(bytes) + " together.";
    /// <summary>The Files and folders link: "7 models · 96.2 GB in 2 folders".</summary>
    public static string LibraryLine(int models, long bytes, int folders) => models == 0 ? "No models yet" : Count(models, bytes) + " in " + Plural(folders, "folder");
    /// <summary>"Checked just now", "Checked 2 minutes ago", "Checked at 14:05", "Not checked yet".</summary>
    public static string Checked(DateTimeOffset? at, DateTimeOffset now) => at is not { } t ? "Not checked yet" : (now - t).TotalMinutes is var m && m < 1 ? "Checked just now"
        : m < 60 ? "Checked " + Plural((int)m, "minute") + " ago" : $"Checked at {t.ToLocalTime():t}";
}
