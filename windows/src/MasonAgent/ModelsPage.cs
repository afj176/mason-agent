using System.Globalization;
using System.Text.RegularExpressions;
using Mason.Code;

namespace Mason;

/// <summary>The job a model does for Mason, as the Models page's Library and Picks name it.</summary>
public enum ModelJob { WritesCode, CodeAndPages, LooksAtPages, SearchesCode, NotForMason, Companion }

/// <summary>How a model fits this PC at a 16k context: all on the graphics card with room for 32k or more, just fits at
/// 16k, split between graphics and system memory, too large, or a tiny file (code-search models).</summary>
public enum PcFitKind { OnGraphicsCard, JustFits, GraphicsAndMemory, TooLarge, Tiny, Unknown }

/// <summary>This PC as the Models page sizes models: the graphics card's total memory (one adapter), system memory, names.</summary>
public sealed record PcMemory(double? GpuGiB, double SystemGiB, string GpuName = "", string Backend = "")
{
    public double? FreeGiB { get; init; }
    /// <summary>Use current free graphics memory when available, with a desktop and driver reserve.</summary>
    public double? UsableGiB => GpuGiB is double total && total > 0
        ? Math.Max(0, (FreeGiB ?? total) - Math.Max(.5, total * .06)) : null;
    public double PickBudgetGiB => UsableGiB ?? SystemGiB * .5;
    public static PcMemory From(GpuSample? sample, double systemGiB, string backend = "")
    {
        var gpu = sample is { Error: null, Adapters.Length: 1 } ? sample.Adapters[0] : null;
        var fresh = sample != null && (DateTimeOffset.Now - sample.At).Duration() <= TimeSpan.FromSeconds(15);
        var free = fresh && gpu?.FreeMiB >= 0 && gpu.FreeMiB <= gpu.TotalMiB ? gpu.FreeMiB / 1024 : null;
        return new(gpu?.TotalMiB is > 0 ? gpu.TotalMiB / 1024 : null, systemGiB, gpu?.Name ?? "", backend) { FreeGiB = free };
    }
}

/// <summary>One row of Picks for this PC: a fitting build and the context used to size it.</summary>
public sealed record PickOption(string Repository, HubVariant Variant, double NeededGiB, PcFitKind Fit, int? Room, bool ToolCalls, bool Thinking)
{
    public string Estimate => $"About {NeededGiB:0.0} GB at {ModelsPage.K(Room ?? ModelsPage.PickContext)} context";
    public string Publisher => Repository.Contains('/') ? Repository.Split('/')[0] : "";
    public string Name => Regex.Replace(Repository.Split('/').Last(), "(?i)-GGUF$", "");
    public bool PictureReader => Variant.Files.Any(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase));
    /// <summary>The repository's Hugging Face downloads: used to break ties.</summary>
    public long Downloads { get; init; }
    /// <summary>The user's own record for this family here finished coding runs: it moves up in the ranking.</summary>
    public bool OwnRecord { get; init; }
}

/// <summary>
/// The words and numbers of the Models page (docs/design/models-page.md) that do not need a window: jobs and their
/// filter counts, fit against this PC, sizes, ranked picks, the best-fit file, run records and the coding-test row.
/// Shared by the app and the mason CLI so both say the same thing.
/// </summary>
public static class ModelsPage
{
    public const double GiB = 1073741824d;
    /// <summary>Picks and fit sentences are sized with this context.</summary>
    public const int PickContext = 16384;
    /// <summary>Context memory per 1,000 tokens for a file whose shape is unknown (a Hugging Face file not yet on this PC).</summary>
    public const double UnknownGiBPerThousand = .08;
    public static string WorkspaceJob(ModelJob job) => job switch
    {
        ModelJob.WritesCode => "Code", ModelJob.CodeAndPages => "Code + vision",
        ModelJob.LooksAtPages => "Vision", ModelJob.SearchesCode => "Code search",
        _ => "Unknown"
    };
    public static readonly string[] JobFilters = ["All", "Writes code", "Looks at pages", "Searches code", "Not for Mason"];
    public static readonly string[] Tabs = ["In use", "Picks for this PC", "Library", "Discover", "Engines"];

    // ---- jobs ------------------------------------------------------------------------------------------------------

    /// <summary>A coding model that declares image input does code and pages; one that reads images but doesn't declare
    /// tool calls looks at pages; a card that names another specialty (OCR, speech) is not for Mason.</summary>
    public static ModelJob Job(LocalModel model, ModelDeclaration? declared, string? specialty) => model.Role switch
    {
        AgentRole.CodeSearch or AgentRole.Reranker => ModelJob.SearchesCode,
        AgentRole.Draft or AgentRole.Adapter or AgentRole.Projector => ModelJob.Companion,
        AgentRole.NotUsed or AgentRole.Unknown => ModelJob.NotForMason,
        _ when specialty != null => ModelJob.NotForMason,
        _ when declared?.ReadsImages == true => declared.ToolCalls == false ? ModelJob.LooksAtPages : ModelJob.CodeAndPages,
        _ => ModelJob.WritesCode
    };
    public static string JobLabel(ModelJob job) => job switch
    {
        ModelJob.WritesCode => "Writes code", ModelJob.CodeAndPages => "Code and pages", ModelJob.LooksAtPages => "Looks at pages",
        ModelJob.SearchesCode => "Searches code", ModelJob.Companion => "Goes with a model", _ => "Not for Mason"
    };
    public static bool Codes(ModelJob job) => job is ModelJob.WritesCode or ModelJob.CodeAndPages;
    public static bool LooksAtPages(ModelJob job) => job is ModelJob.LooksAtPages or ModelJob.CodeAndPages;
    /// <summary>Whether a job is shown under a Library filter (0 All … 4 Not for Mason). Companion files are never rows.</summary>
    public static bool InFilter(ModelJob job, int filter) => job != ModelJob.Companion && filter switch
    {
        1 => Codes(job), 2 => LooksAtPages(job), 3 => job == ModelJob.SearchesCode, 4 => job == ModelJob.NotForMason, _ => true
    };
    /// <summary>The count beside each filter: All, Writes code, Looks at pages, Searches code, Not for Mason.</summary>
    public static int[] Counts(IEnumerable<ModelJob> jobs)
    {
        var list = jobs.ToArray();
        return Enumerable.Range(0, JobFilters.Length).Select(f => list.Count(j => InFilter(j, f))).ToArray();
    }
    /// <summary>"All 6", "Writes code 3".</summary>
    public static string FilterLabel(int filter, int count) => JobFilters[filter] + " " + count.ToString(CultureInfo.InvariantCulture);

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

    // ---- downloads (M4 strip, header chip, /models) ----------------------------------------------------------------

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
    /// <summary>The downloads the header's Downloads button lists: everything not cancelled, with a finished one only for
    /// the minute after it finished (then it lives in the Library).</summary>
    public static ModelDownload[] DownloadsShown(IEnumerable<ModelDownload> jobs, DateTimeOffset now) =>
        jobs.Where(j => j.State != "Cancelled" && (j.State != "Ready in library" || j.Completed is { } done && now - done <= TimeSpan.FromMinutes(1))).ToArray();
    /// <summary>The Downloads button's words when no download is running, the first that applies:
    /// "Downloads · 1 needs attention" / "2 need attention", "Downloads · 1 paused", "Ready · Qwen3-8B-GGUF". Null while one runs (the button shows the progress chip)
    /// or when there is nothing to show.</summary>
    public static string? DownloadsLabel(IReadOnlyCollection<ModelDownload> shown)
    {
        if (shown.Count == 0 || shown.Any(j => j.Active || j.State == "Queued")) return null;
        int paused = shown.Count(j => j.State == "Paused"), failed = shown.Count(j => j.State == "Needs attention");
        // Running first (the chip), then needs attention, then paused, then Ready — the same order on every platform.
        if (failed > 0) return "Downloads · " + failed.ToString(CultureInfo.InvariantCulture) + (failed == 1 ? " needs attention" : " need attention");
        if (paused > 0) return "Downloads · " + paused.ToString(CultureInfo.InvariantCulture) + " paused";
        return shown.LastOrDefault(j => j.State == "Ready in library") is { } ready ? "Ready · " + ready.Name : null;
    }
    /// <summary>Discover's "On this PC" cell for a file in the download queue: "Downloading · 42%", "Paused",
    /// "Needs attention", "Waiting to download". Null when it is not in the queue (or already finished).</summary>
    public static string? QueueCell(ModelDownload? job) => job?.State switch
    {
        "Downloading" or "Verifying files" => "Downloading · " + job.Percent.ToString("0", CultureInfo.InvariantCulture) + "%",
        "Pausing" or "Paused" => "Paused",
        "Needs attention" => "Needs attention",
        "Queued" => "Waiting to download",
        _ => null
    };

    // ---- Discover's file table (M4) -------------------------------------------------------------------------------

    static readonly Regex Precision = new(@"(?<![A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>Files that are not models of their own: projectors (mmproj-, added by the picture-reader box), multi-token
    /// prediction heads (mtp-) and importance matrices (imatrix).</summary>
    public static bool Companion(string fileName) => fileName.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("mtp-", StringComparison.OrdinalIgnoreCase) || fileName.Contains("imatrix", StringComparison.OrdinalIgnoreCase);
    /// <summary>
    /// Discover's file table: one row per quant of the repository, at the top level or in a folder, a split file as one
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
    /// <summary>The picture reader's size (the projector a "+ vision" row adds), or 0 when the repository has none.</summary>
    public static long ReaderSize(IEnumerable<HubVariant> variants) =>
        variants.FirstOrDefault(v => v.Name.EndsWith(" + vision", StringComparison.Ordinal))?.Files.Where(f => Path.GetFileName(f.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase)).Sum(f => f.Size) ?? 0;

    /// <summary>A download can be paused or resumed by name: its repository, its name, or any part of either.</summary>
    public static bool DownloadNamed(string repository, string variant, string query) =>
        query.Length == 0 || repository.Contains(query, StringComparison.OrdinalIgnoreCase) || variant.Contains(query, StringComparison.OrdinalIgnoreCase);

    // ---- thinking (M1 In use select, /thinking) ----------------------------------------------------------------

    /// <summary>The Thinking select's words, in order. "On for planning only" is offered only when the model declares
    /// thinking; without it the select is Off / On.</summary>
    public static ThinkingMode[] ThinkingChoices(bool declaresThinking) => declaresThinking ? [ThinkingMode.Off, ThinkingMode.Planning, ThinkingMode.On] : [ThinkingMode.Off, ThinkingMode.On];
    public static string ThinkingWord(ThinkingMode mode) => mode switch { ThinkingMode.Off => "Off", ThinkingMode.Planning => "On for planning only", _ => "On" };
    public static string ThinkingHint(ThinkingMode mode) => mode switch { ThinkingMode.Off => "Answers straight away", ThinkingMode.Planning => "Faster edits, careful plans", _ => "Thinks before it answers" };
    /// <summary>"8k", "32k", "128k", "1M".</summary>
    public static string K(int tokens) => tokens >= 1_000_000 ? (tokens / 1_048_576d).ToString("0.#", CultureInfo.InvariantCulture) + "M" : (tokens / 1024).ToString(CultureInfo.InvariantCulture) + "k";
    /// <summary>"35B · 3B active" for a mixture of experts, else "35B".</summary>
    public static string Shape(long? parameters, long? active)
    {
        static string B(long p) => p >= 1_000_000_000 ? (p / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + "B" : (p / 1e6).ToString("0", CultureInfo.InvariantCulture) + "M";
        if (parameters is not > 0) return "";
        return active is > 0 && active < parameters ? B(parameters.Value) + ", " + B(active.Value) + " active" : B(parameters.Value);
    }

    // ---- fit on this PC --------------------------------------------------------------------------------------------

    /// <summary>The high memory estimate for a model on this PC at a context: weights, context cache and working memory,
    /// with the same margins as <see cref="ModelMemory.Assess"/>. Null when the file's metadata couldn't be read.</summary>
    public static double? NeededGiB(ModelMemoryProfile? profile, int tokens)
    {
        if (profile == null || profile.WeightBytes <= 0) return null;
        if (profile.Unknown != null) return profile.WeightBytes * 1.12 / GiB + tokens / 1000d * UnknownGiBPerThousand;
        tokens = Math.Min(tokens, Math.Max(64, profile.MaxContext));
        return (profile.WeightBytes * 1.12 + profile.KvBytesPerToken * tokens * 1.15 + (profile.WorkspaceBytes + profile.WorkspacePerToken * tokens) * 1.5) / GiB;
    }
    /// <summary>The estimate for a file Mason has only the size of: the weights with a margin, plus context memory.</summary>
    public static double NeededGiB(long bytes, int tokens) => bytes * 1.04 / GiB + .4 + tokens / 1000d * UnknownGiBPerThousand;

    static readonly int[] Rooms = [8192, 16384, 32768, 65536, 131072, 262144];
    /// <summary>The largest context (8k … 256k, up to the model's own maximum) that still fits all on the graphics card.</summary>
    public static int? Room(Func<int, double?> needed, double? usable, int? max = null)
    {
        if (usable is not > 0) return null;
        int? best = null;
        foreach (var tokens in Rooms.Where(t => max is not > 0 || t <= max))
            if (needed(tokens) is { } need && need <= usable) best = tokens;
        return best;
    }
    /// <summary>All on the graphics card when 32k fits; just fits when only 16k does; graphics + memory when the weights fit
    /// in graphics and half the system memory; else too large. Files under 512 MB are tiny.</summary>
    public static PcFitKind Fit(Func<int, double?> needed, long bytes, PcMemory pc)
    {
        if (bytes > 0 && bytes < 512L << 20) return PcFitKind.Tiny;
        if (needed(PickContext) is not { } at16) return PcFitKind.Unknown;
        if (pc.UsableGiB is { } usable)
        {
            if (needed(32768) is { } at32 && at32 <= usable) return PcFitKind.OnGraphicsCard;
            if (at16 <= usable) return PcFitKind.JustFits;
        }
        return at16 <= (pc.UsableGiB ?? 0) + pc.SystemGiB * .5 ? PcFitKind.GraphicsAndMemory : PcFitKind.TooLarge;
    }
    public static PcFitKind Fit(ModelMemoryProfile? profile, long bytes, PcMemory pc)
    {
        var result = Fit(t => NeededGiB(profile, t), bytes, pc);
        // For installed files use the same 16K context and reserve as the setup assessment.
        // The catalog heuristic above only has a file size and uses 32K to rank downloads.
        if (result == PcFitKind.Tiny || profile is not { Unknown: null, WeightBytes: > 0 } ||
            pc.GpuGiB is not double total || pc.FreeGiB is not double free) return result;
        int tokens = Math.Min(PickContext, profile.MaxContext);
        if (NeededGiB(profile, tokens) + Math.Max(.5, total * .05) <= free) return PcFitKind.OnGraphicsCard;
        double low = (profile.WeightBytes + profile.WorkspaceBytes + tokens * (profile.KvBytesPerToken + profile.WorkspacePerToken)) / GiB;
        return low <= free ? PcFitKind.JustFits : result;
    }
    public static PcFitKind Fit(long bytes, PcMemory pc) => Fit(t => NeededGiB(bytes, t), bytes, pc);

    /// <summary>The one set of words for how a model fits this PC. In use, Picks, Library and Discover all start from it,
    /// so the same model reads the same everywhere: "All on the graphics card", "Just fits", "Graphics + memory" (or
    /// "System memory" with no graphics card reading), "Too large for this PC".</summary>
    public static string FitWords(PcFitKind fit, bool gpu = true) => fit switch
    {
        PcFitKind.OnGraphicsCard or PcFitKind.Tiny => "All on the graphics card",
        PcFitKind.JustFits => "Just fits",
        PcFitKind.GraphicsAndMemory => gpu ? "Graphics + memory" : "System memory",
        PcFitKind.TooLarge => "Too large for this PC",
        _ => "Fit is checked when it loads"
    };
    /// <summary>The dot in front of the words: full when it is all on the card or too large, half when it is close or split.</summary>
    static string FitDot(PcFitKind fit) => fit is PcFitKind.JustFits or PcFitKind.GraphicsAndMemory ? "◐ " : "● ";
    /// <summary>The Library's Fits column: the dot and <see cref="FitWords"/>.</summary>
    public static string FitCell(PcFitKind fit, bool gpu = true) => fit == PcFitKind.Unknown ? "—" : FitDot(fit) + FitWords(fit, gpu);
    /// <summary>The fit sentence under a pick: "All on the graphics card, room for 64k tokens", "Just fits · keep the context
    /// near 16k", "Graphics + memory · slower than all on the graphics card", "Too large for this PC".</summary>
    public static string FitSentence(PcFitKind fit, int? room) => FitWords(fit) + fit switch
    {
        PcFitKind.OnGraphicsCard or PcFitKind.Tiny => room is { } r ? ", room for " + K(r) + " tokens" : "",
        PcFitKind.JustFits => " · keep the context near " + K(room ?? PickContext),
        PcFitKind.GraphicsAndMemory => " · slower than all on the graphics card",
        _ => ""
    };
    /// <summary>A Discover file row: "● All on the graphics card · 16k context · about 130 tok/s", "◐ Just fits · keep
    /// context near 16k", "◐ Graphics + memory · about 40 tok/s", "● Too large for this PC".</summary>
    public static string FileFit(PcFitKind fit, int? room, double? tokensPerSecond)
    {
        if (fit == PcFitKind.Unknown) return FitWords(fit);
        string speed = tokensPerSecond is > 0 ? " · about " + tokensPerSecond.Value.ToString("0", CultureInfo.InvariantCulture) + " tok/s" : "";
        return FitCell(fit) + fit switch
        {
            PcFitKind.OnGraphicsCard or PcFitKind.Tiny => (room is { } r ? " · " + K(r) + " context" : "") + speed,
            PcFitKind.JustFits => " · keep context near " + K(room ?? PickContext),
            PcFitKind.GraphicsAndMemory => speed,
            _ => ""
        };
    }
    /// <summary>A measured speed for a file of about this size on this PC (within a quarter of its size), else null.</summary>
    public static double? SimilarSpeed(long bytes, IEnumerable<(long Bytes, double TokensPerSecond)> measured) =>
        measured.Where(m => m.Bytes > 0 && m.TokensPerSecond > 0 && Math.Abs(m.Bytes - bytes) <= bytes * .25).OrderBy(m => Math.Abs(m.Bytes - bytes)).Select(m => (double?)m.TokensPerSecond).FirstOrDefault();

    // ---- picks -----------------------------------------------------------------------------------------------------

    static readonly System.Text.RegularExpressions.Regex TooSmallQuant = new(@"(?<![A-Z0-9])(IQ[12]_|TQ[12]_|Q[12]_|Q3_K_S(?![A-Z0-9])|IQ3_(XXS|XS|S)(?![A-Z0-9]))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    /// <summary>Picks never go below Q3_K_M / IQ3_M: a model that only fits at IQ1, IQ2, Q2 or a small Q3 is left out.</summary>
    public static bool BelowPickFloor(HubVariant v) => TooSmallQuant.IsMatch(v.Name) || TooSmallQuant.IsMatch(Path.GetFileName(v.Files[0].Path));
    // mtp- files are multi-token prediction heads that ride beside a model, not models of their own.
    static bool Weights(HubVariant v) => v.Bytes > 0 && v.Files.Length > 0 && v.Format == "GGUF" && v.Role is AgentRole.Implementer or AgentRole.Vision && Path.GetFileName(v.Files[0].Path) is var name
        && !Companion(name) && !Regex.IsMatch(v.Files[0].Path, @"(?i)(^|/)mtp/|(^|/)(draft|eagle)|-draft");
    // Catalog estimates have no file header yet. A small chat file still needs a
    // working buffer and context, even if the Library would classify it as Tiny.
    static double CatalogNeed(long bytes, int tokens) =>
        bytes * 1.05 / GiB + .5 + Math.Max(1, bytes * .1 / GiB) * tokens / PickContext;

    static int? CatalogRoom(long bytes, PcMemory pc, long? cap)
    {
        foreach (int context in new[] { 32768, PickContext, 8192, 4096 })
            if ((cap is not > 0 || context <= cap) && CatalogNeed(bytes, context) <= pc.PickBudgetGiB) return context;
        return null;
    }

    public static HubVariant? BestFit(IEnumerable<HubVariant> variants, PcMemory pc, long? cap = null) =>
        variants.Where(Weights).Where(v => !BelowPickFloor(v))
            .Select(v => (Variant: v, Room: CatalogRoom(v.Bytes, pc, cap), Quality: Array.IndexOf(QuickSetup.QualityOrder, QuickSetup.Quant(v.Name))))
            .Where(v => v.Room != null).OrderByDescending(v => Math.Min(PickContext, v.Room!.Value))
            .ThenBy(v => v.Quality < 0 ? int.MaxValue : v.Quality).ThenByDescending(v => v.Variant.Bytes)
            .Select(v => v.Variant).FirstOrDefault();

    public static PickOption Option(string repository, HubVariant variant, PcMemory pc, ModelDeclaration? declared)
    {
        var room = CatalogRoom(variant.Bytes, pc, declared?.TrainContext);
        var needed = CatalogNeed(variant.Bytes, room ?? 4096);
        var fit = room switch
        {
            >= 32768 => PcFitKind.OnGraphicsCard,
            > 0 => PcFitKind.JustFits,
            _ => pc.UsableGiB is double gpu && needed <= gpu + pc.SystemGiB * .5 ? PcFitKind.GraphicsAndMemory : PcFitKind.TooLarge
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
                && m.Declared?.TrainContext is not (> 0 and < 4096) && ModelDeclaration.Specialty(m.Task, m.Tags) == null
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
        .OrderByDescending(o => o.ToolCalls).ThenByDescending(o => Math.Min(PickContext, o.Room!.Value))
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
    /// <summary>The pick's button: "Download and use · 15.3 GB" (the recommended one), "Download · 9.1 GB", or "On this PC · Use".</summary>
    public static string PickButton(PickOption pick, bool recommended, bool onThisPc) =>
        onThisPc ? "On this PC · Use" : (recommended ? "Download and use · " : "Download · ") + Size(pick.Variant.Bytes);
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

    /// <summary>WHAT IT CAN DO: ability, declared, proven, and whether the proven value is good (green).</summary>
    public static (string Ability, string Declared, string Proven, bool Good)[] CanDo(ModelDeclaration? declared, ModelRecord? record, int? maxContext, bool pictureReader)
    {
        var coding = record?.Jobs.Coding; var (right, wrong) = Tools(record);
        string tools = declared?.ToolCalls == true ? "declared" : declared?.ToolCalls == false ? "not declared" : "—";
        string thinking = declared?.Thinks == true || declared?.Reasoning.Length > 0 ? "declared" : "not declared";
        int? max = maxContext ?? (declared?.TrainContext is { } t && t > 0 ? (int)Math.Min(int.MaxValue, t) : null);
        bool images = pictureReader || declared?.ReadsImages == true;
        var proven = ProvenContext(record);
        return
        [
            ("Calls tools", tools, right > 0 ? $"proven · {coding?.Runs ?? 0} runs" : wrong > 0 ? "no successes" : "not yet used", right > 0),
            ("Finishes coding requests", "—", coding is { Runs: > 0 } c ? $"{c.Completed} of {c.Runs}" : "not yet used", coding is { Runs: > 0 } d && d.Completed * 2 >= d.Runs),
            ("Long context", max is { } m ? K(m) + " declared" : "not declared", proven is { } p ? "proven to " + K(p) : "not yet used", proven != null),
            ("Thinking", thinking, "not yet used", false),
            ("Looks at pages", images ? "declared" : "no picture reader", images ? "not yet used" : "Pick a helper", false)
        ];
    }
    public const string CanDoFootnote = "Declared comes from the model file and server. Proven comes from Mason's record of your own runs on this PC.";
    public const string PicksFootnote = "Mason favors declared tool calls, room for 16k context and models that worked well here. Below 16k, try short questions or small edits. Models without declared tools use Mason’s action format and may miss steps.";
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

    // ---- In use ----------------------------------------------------------------------------------------------------

    /// <summary>"WRITES CODE · READY · ANSWERED IN 0.4 S".</summary>
    public static string StateLine(ModelJob job, double? answeredSeconds) =>
        (Codes(job) ? "WRITES CODE" : JobLabel(job).ToUpperInvariant()) + " · READY" + (answeredSeconds is { } s ? " · ANSWERED IN " + s.ToString("0.0", CultureInfo.InvariantCulture) + " S" : "");
    /// <summary>"21.1 of 23.9 GB graphics memory" and the spare or spill line.</summary>
    public static (string Used, string Spare, bool Spills) MemoryLine(double usedGiB, double totalGiB) =>
        ($"{Gb(usedGiB)[..^3]} of {Gb(totalGiB)}", usedGiB <= totalGiB ? $"{Gb(totalGiB - usedGiB)} to spare" : $"Spills {Gb(usedGiB - totalGiB)} to memory", usedGiB > totalGiB);
    /// <summary>The Library line: "6 models on this PC" and "45.1 GB · found in 2 places · checked 1 min ago, nothing new".</summary>
    public static (string Count, string Detail) LibraryLine(int models, long bytes, int places, DateTimeOffset? checkedAt, int added, DateTimeOffset now)
    {
        string when = checkedAt is not { } at ? "not checked yet" : (now - at).TotalMinutes < 1 ? "checked just now" : (now - at).TotalMinutes < 60 ? $"checked {(int)(now - at).TotalMinutes} min ago" : $"checked {at.ToLocalTime():t}";
        string what = checkedAt == null ? "" : added > 0 ? $", {added} new" : ", nothing new";
        return ($"{models} {(models == 1 ? "model" : "models")} on this PC", $"{Size(bytes)} · found in {places} {(places == 1 ? "place" : "places")} · {when}{what}");
    }
}
