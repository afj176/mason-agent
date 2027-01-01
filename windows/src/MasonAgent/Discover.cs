using System.Globalization;
using System.Text.RegularExpressions;
using Mason.Code;

namespace Mason;

/// <summary>One result a model's page on Hugging Face holds for a benchmark.</summary>
public sealed record DiscoverScore(string Dataset, string Task, double Value, bool Verified, string Notes)
{
    public string Key => Dataset + "|" + Task;
}
/// <summary>A model on Discover: everything Hugging Face says about it, with its copies grouped (docs/design/discover.md, section 2).
/// How it fits is never kept here: it is worked out each time it is shown.</summary>
public sealed record DiscoverModel
{
    public string Id { get; init; } = "";
    public string Maker => Id.Contains('/') ? Id[..Id.IndexOf('/')] : "";
    public DateTimeOffset? Created { get; init; }
    public string Task { get; init; } = "";
    public string License { get; init; } = "";
    public long Parameters { get; init; }
    public long Downloads { get; init; }
    public double Trending { get; init; }
    public int Builds { get; init; }
    public int FineTunes { get; init; }
    public int AddOns { get; init; }
    public int SpeedHelpers { get; init; }
    /// <summary>The maker's own words, whole sentences from its page.</summary>
    public string Words { get; init; } = "";
    public DiscoverScore[] Scores { get; init; } = [];
    public bool? Tools { get; init; }
    public bool? Thinks { get; init; }
    public bool? Images { get; init; }
    public bool? Audio { get; init; }
    public long? Context { get; init; }
    public string Architecture { get; init; } = "";
    /// <summary>The repository its builds come from (section 3); null when there is no GGUF of it.</summary>
    public HubRepository? Build { get; init; }
    /// <summary>Its builds couldn't be read, which is not the same as having none (docs/design/model-pages.md §2).</summary>
    public bool Unread { get; init; }
    /// <summary>Something else of it couldn't be read. It is asked for again the next time.</summary>
    public bool Missed { get; init; }
    public string BuildMaker => Build is { } b && b.Id.Contains('/') ? b.Id[..b.Id.IndexOf('/')] : "";
}
public sealed record DiscoverMaker(string Name, string Picture);
/// <summary>The day's list as read from Hugging Face.</summary>
public sealed record DiscoverDay(DateTimeOffset At, DiscoverModel[] Models, Dictionary<string, DiscoverMaker> Makers, string CodingKey, string CodingName)
{
    /// <summary>What it was read with: one kept by an earlier version is read again, since it took "couldn't read" for "there is none".</summary>
    public int Facts { get; init; }
    public const int CurrentFacts = 1;
    /// <summary>What belongs together couldn't all be read, so the whole list is read again after an hour.</summary>
    public bool Loose { get; init; }
    public bool Old(DateTimeOffset now) => Facts != CurrentFacts || now - At > (Loose ? TimeSpan.FromHours(1) : DiscoverReader.Fresh) || now < At;
}

/// <summary>What someone asked for in the search box, read into filters (section 7).</summary>
public sealed record DiscoverAsk
{
    public string Name { get; init; } = "";
    /// <summary>An exact repository from a pasted link or owner/name.</summary>
    public string Repository { get; init; } = "";
    public string Maker { get; init; } = "";
    public string Quant { get; init; } = "";
    public double? UnderGb { get; init; }
    public int? Context { get; init; }
    public bool Fits { get; init; }
    public bool Images { get; init; }
    public bool Audio { get; init; }
    public bool Tools { get; init; }
    public bool Thinks { get; init; }
    public bool Coding { get; init; }
    public bool New { get; init; }
    public bool AnyNeed => UnderGb != null || Context != null || Fits || Images || Audio || Tools || Thinks || Coding || New;
    public bool Empty => !AnyNeed && Name.Length == 0 && Repository.Length == 0 && Maker.Length == 0 && Quant.Length == 0;
}
public enum DiscoverOrder { BestMatch, Trending, Newest, MostDownloaded, Smallest }
public enum DiscoverPlace { Graphics, Split, TooBig, NoBuild, NeedsAccess, NeedsEngine, Unread }

/// <summary>How a model sits on this computer now. <see cref="Room"/> is the context it is shown at.</summary>
public sealed record DiscoverFit(DiscoverPlace Place, HubVariant? Variant, int? Room, double NeedGiB)
{
    /// <summary>"In use" or "On this computer" when a file of the model is here, else empty.</summary>
    public string Here { get; init; } = "";
    /// <summary>What the file that is here takes on the disk, with the image reader that is here with it.</summary>
    public long? OnDisk { get; init; }
    /// <summary>The size shown: what is on the disk for a build that is here, else all of the download.</summary>
    public long Bytes => OnDisk ?? Variant?.Bytes ?? 0;
    /// <summary>What it needs is still being worked out, so nothing is said about it yet.</summary>
    public bool Checking { get; init; }
    /// <summary>It fits with no room to spare (the card's "Just fits").</summary>
    public bool Tight { get; init; }
    public bool Wholly => Place == DiscoverPlace.Graphics;
    public bool Enough => Wholly && Room >= ContextSizes.CodingFloor();
    public (string Text, SizeTone Tone) Line => Here.Length > 0 ? (Here + (Here == "In use" && Room is { } used ? ", " + ContextSizes.Label(used) + " context" : ""), SizeTone.Good) : Checking ? ("Checking the fit…", SizeTone.Plain) : Place switch
    {
        DiscoverPlace.Graphics => (ContextSizes.Label(Room ?? 0) + " context", SizeTone.Good),
        DiscoverPlace.Split => ("Slower: part in system memory", SizeTone.Warn),
        DiscoverPlace.TooBig => ("Too big, needs " + NeedGiB.ToString("0", CultureInfo.InvariantCulture) + " GB", SizeTone.Bad),
        DiscoverPlace.NeedsAccess => ("Needs access", SizeTone.Warn),
        DiscoverPlace.NeedsEngine => ("Needs a newer llama.cpp", SizeTone.Warn),
        DiscoverPlace.Unread => ("Couldn’t read its builds", SizeTone.Plain),
        _ => ("No build to run yet", SizeTone.Plain)
    };
    /// <summary>In the room of a row: "256K context", "Slower", "Too big". What is here is said beside it.</summary>
    public (string Text, SizeTone Tone) Word => Place switch
    {
        _ when Checking => ("Checking…", SizeTone.Plain),
        DiscoverPlace.Graphics => (ContextSizes.Label(Room ?? 0) + " context", SizeTone.Plain),
        DiscoverPlace.Split => ("Slower", SizeTone.Warn),
        DiscoverPlace.TooBig => ("Too big", SizeTone.Bad),
        _ => Line
    };
    /// <summary>Another answer than <paramref name="other"/>: another build, another context, or it fits instead of not.</summary>
    public bool Differs(DiscoverFit other) => Place != other.Place || Room != other.Room || Variant?.Name != other.Variant?.Name;
}
/// <summary>One line of the list builds are chosen from (docs/design/model-pages.md §1): the build and its tag, empty for one that is there because it was picked, is here or all are shown.</summary>
public sealed record BuildRow(HubVariant Variant, string Tag)
{
    public const string BestFit = "Best fit", BestNow = "Best fit now", BestAlone = "Best alone";
}
/// <summary>This computer as Discover judges models: the memory there will be once the model in use has made room.
/// <see cref="Room"/> is the reading the card uses.</summary>
public sealed record DiscoverPc(PcMemory Memory, GpuSample? Room = null);
public sealed record DiscoverHit(DiscoverModel Model, DiscoverFit Fit, string Miss = "");

/// <summary>
/// The rules of Discover without a window or the network (docs/design/discover.md). The apps and the terminal on every
/// platform call the same functions; shared/discover/rules.json holds the examples each one's tests run.
/// </summary>
public static partial class Discover
{
    const RegexOptions Any = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    public const double SmallGb = 10;
    public const int LongContext = 262144, NewDays = 30;

    // ---- names (section 2) -------------------------------------------------------------------------------------

    static string Repo(string id) => id[(id.IndexOf('/') + 1)..];
    /// <summary>"Qwen/Qwen4-35B-A3B" is "Qwen4 35B".</summary>
    public static string Title(string id)
    {
        var words = Repo(id).Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries);
        var kept = words.Where((w, i) => i == 0 || !Regex.IsMatch(w, @"^(gguf|it|instruct|hf|bf16|fp?16|fp?32|fp8|a\d+(\.\d+)?b)$", Any)).ToArray();
        return string.Join(' ', kept);
    }
    /// <summary>The names of one list: models that would read the same keep their full names.</summary>
    public static Dictionary<string, string> Titles(IEnumerable<string> ids)
    {
        var all = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var same = all.GroupBy(Title, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.ToDictionary(id => id, id => same.Contains(Title(id)) ? Repo(id).Replace('-', ' ').Replace('_', ' ') : Title(id), StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>"30B", "1.7B", "350M"; empty when Hugging Face doesn't say.</summary>
    public static string Weight(long parameters) => parameters <= 0 ? "" : parameters >= 1_000_000_000
        ? (parameters >= 10_000_000_000 ? Math.Round(parameters / 1e9).ToString("0", CultureInfo.InvariantCulture) : (parameters / 1e9).ToString("0.#", CultureInfo.InvariantCulture)) + "B"
        : Math.Round(parameters / 1e6).ToString("0", CultureInfo.InvariantCulture) + "M";
    /// <summary>"41.2M", "267K", "812".</summary>
    public static string Count(long n) => n >= 1_000_000 ? (n / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + "M" : n >= 1000 ? Math.Round(n / 1e3).ToString("0", CultureInfo.InvariantCulture) + "K" : n.ToString(CultureInfo.InvariantCulture);
    /// <summary>"this week", "this month", "last month", then "March 2026".</summary>
    public static string Age(DateTimeOffset? created, DateTimeOffset now)
    {
        if (created is not { } at) return "";
        if ((now - at).TotalDays < 7) return "this week";
        int months = (now.Year - at.Year) * 12 + now.Month - at.Month;
        return months <= 0 ? "this month" : months == 1 ? "last month" : at.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
    }
    public static bool IsNew(DiscoverModel m, DateTimeOffset now) => m.Created is { } at && (now - at).TotalDays <= NewDays;
    /// <summary>"apache-2.0" is "Apache 2.0", "mit" is "MIT".</summary>
    public static string Licence(string license) => license.Length == 0 || license.StartsWith("Not declared", StringComparison.Ordinal) ? "Not stated" : license.Equals("other", StringComparison.OrdinalIgnoreCase) ? "Its own terms"
        : string.Join(' ', license.Split('-', '_').Select(w => w.Length <= 3 && !w.Any(char.IsDigit) ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..]));

    // ---- grouping (section 2) ----------------------------------------------------------------------------------

    /// <summary>What a repository was made from, as Hugging Face says.</summary>
    public sealed record Parent(string Relation, string[] Models);
    public static string Owner(string id) => id.Contains('/') ? id[..id.IndexOf('/')] : id;
    static bool Named(string id, string[] words) => words.Length > 0 && words.All(w => Repo(id).Contains(w, StringComparison.OrdinalIgnoreCase));
    /// <summary>A repository of builds that names no original stands after the originals when a name was typed.</summary>
    static bool IsBuildName(string id) => Regex.IsMatch(id, "[-_.]gguf$", Any);
    /// <summary>The words name it or whoever made it.</summary>
    static bool Found(string id, string[] words) => words.Length > 0 && words.All(w => id.Contains(w, StringComparison.OrdinalIgnoreCase));
    /// <summary>The model a repository belongs to. <paramref name="parent"/> reads another repository's parent (null when it can't be read).</summary>
    public static async Task<string> Root(string id, Parent? made, Func<string, Task<Parent?>> parent, string[] words)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
        for (int step = 0; step < 6; step++)
        {
            if (made is not { Models: [var up] }) return id;
            bool ownTune = made.Relation == "finetune" && Owner(up).Equals(Owner(id), StringComparison.OrdinalIgnoreCase);
            // The same model saved again in another precision by its maker is no model of its own.
            if (ownTune && !PlainCopy(id, up) || Named(id, words) && !Named(up, words) || Found(id, words) && !Found(up, words) && !PlainCopy(id, up) || !seen.Add(up)) return id;
            made = await parent(up).ConfigureAwait(false); id = up;
        }
        return id;
    }
    public static bool Chats(string task) => task is "" or "text-generation" or "image-text-to-text" or "any-to-any" or "audio-text-to-text" or "video-text-to-text";

    /// <summary>A small model that only makes another one faster: a speed helper, never a model of its own.</summary>
    public static bool Helper(string id, IEnumerable<string> tags) => tags.Any(t => t.Equals("draft-model", StringComparison.OrdinalIgnoreCase))
        || Repo(id).Split('-', '_', '.').Any(w => Regex.IsMatch(w, @"^(draft|drafter|speculator|eagle\d?|dflash\d?|dspark\d?)$", Any));

    // ---- builds (section 3) ------------------------------------------------------------------------------------

    /// <summary>The build's name is the model's name plus only words about size and format.</summary>
    public static bool PlainCopy(string build, string model)
    {
        string name = Repo(build).ToLowerInvariant(), root = Repo(model).ToLowerInvariant(); int at = name.IndexOf(root, StringComparison.Ordinal);
        if (at < 0) return false;
        return (name[..at] + " " + name[(at + root.Length)..]).Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries)
            .All(w => w == Owner(build).ToLowerInvariant() || Regex.IsMatch(w, @"^([a-z0-9]|xs|xl|xxl|nl|ud|gguf|i1|imatrix|imat|(iq|q|tq)\d+|bf16|f16|f32|fp8|qat|unquantized|\d+bit)$", Any));
    }
    /// <summary>The repository to take builds from, of those made from the model, most downloaded first.</summary>
    public static string? BuildOf(string model, IEnumerable<(string Id, bool Gated)> made)
    {
        var all = made.ToArray();
        return (all.FirstOrDefault(b => !b.Gated && PlainCopy(b.Id, model)).Id ?? all.FirstOrDefault(b => !b.Gated).Id) ?? all.FirstOrDefault().Id;
    }
    public static HubVariant[] Runnable(HubRepository? build) => build == null ? [] : ModelsPage.DiscoverRows(build.Variants, true).Select(r => r.Variant).Where(ModelsPage.RunsAlone).OrderBy(v => v.WeightBytes).ToArray();
    /// <summary>Only files that hold the whole model: less than 0.7 bits for each parameter is a helper or an add-on lying beside it.</summary>
    public static HubRepository? Whole(HubRepository? build, long parameters)
    {
        if (build == null || parameters <= 0) return build;
        var kept = build.Variants.Where(v => v.Weights is not { Length: > 0 } w || w.Sum(f => f.Size) * 8 >= parameters * .7).ToArray(); return kept.Length == 0 ? build : build with { Variants = kept };
    }
    /// <summary>A build in a few letters: its quant, or the last part of its file's name ("NVFP4").</summary>
    public static string BuildName(HubVariant v)
    {
        if (QuickSetup.Quant(v.Name) is { Length: > 0 } quant) return quant;
        if (Regex.Match(v.Name, @"(?<![A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])", Any) is { Success: true } full) return full.Value.ToUpperInvariant();
        var file = Regex.Replace(Path.GetFileName(v.Weights is { Length: > 0 } w ? w[0].Path : v.Name), @"(-\d+-of-\d+)?\.gguf.*$", "", Any); return file[(file.LastIndexOf('-') + 1)..];
    }
    /// <summary>"30B", unless the model's name already says it.</summary>
    public static string WeightBeside(DiscoverModel m) => Weight(m.Parameters) is { Length: > 0 } weight && !Title(m.Id).Split(' ').Contains(weight, StringComparer.OrdinalIgnoreCase) ? weight : "";
    static bool FullPrecision(HubVariant v) => Regex.IsMatch(v.Name, @"(?<![A-Z0-9])(BF16|F16|F32)(?![A-Z0-9])", Any);
    /// <summary>Up to five builds from smallest to sharpest around the one that is chosen as best. With <paramref name="alone"/>, another
    /// one that is best with nothing else open, that takes the place of its neighbour.</summary>
    public static (string Label, HubVariant Variant)[] Ladder(HubVariant[] builds, HubVariant best, bool fits, HubVariant? alone = null)
    {
        var sorted = builds.OrderBy(v => v.WeightBytes).ToArray(); int at = Array.FindIndex(sorted, v => v.Name == best.Name);
        if (alone != null && alone.Name != best.Name && at >= 0 && Array.FindIndex(sorted, v => v.Name == alone.Name) is >= 0 and var other)
        {
            var around = new List<(string Label, HubVariant Variant)> { (fits ? BuildRow.BestNow : "Closest fit now", best), (BuildRow.BestAlone, alone) };
            void Add(string label, HubVariant? v) { if (v != null && !around.Any(a => a.Variant.Name == v.Name)) around.Add((label, v)); }
            int low = Math.Min(at, other), high = Math.Max(at, other); var over = sorted[(high + 1)..].Where(v => !FullPrecision(v)).ToArray();
            Add("Smallest", low > 0 ? sorted[0] : null); if (other > at) Add("Smaller", low > 1 ? sorted[low - 1] : null); else if (over.Length > 1) Add("Sharper", over[0]);
            Add("Sharpest", over.LastOrDefault()); return [.. around.OrderBy(a => Array.IndexOf(sorted, a.Variant))];
        }
        if (at < 0) return [(fits ? "Best fit" : "Closest fit", best)];
        var steps = new List<(string, HubVariant)>();
        var below = sorted[..at]; var above = sorted[(at + 1)..].Where(v => v.WeightBytes > best.WeightBytes && !FullPrecision(v)).ToArray();
        if (below.Length > 0) steps.Add(("Smallest", below[0]));
        if (below.Length > 1) steps.Add(("Smaller", below[^1]));
        steps.Add((fits ? "Best fit" : "Closest fit", best));
        if (above.Length > 1) steps.Add(("Sharper", above[0]));
        if (above.Length > 0) steps.Add(("Sharpest", above[^1]));
        return [.. steps];
    }

    /// <summary>The builds to choose from, smallest first: those of the ladder with their tags, and among them the ones <paramref name="also"/>
    /// names (picked, or on this computer); or all of them. Picking one never moves a row.</summary>
    public static BuildRow[] Rows(HubVariant[] builds, HubVariant? best, bool fits, HubVariant? alone, Func<HubVariant, bool> also, bool all)
    {
        var tags = best == null ? [] : Ladder(builds, best, fits, alone); string Tag(HubVariant v) => tags.FirstOrDefault(t => t.Variant.Name == v.Name).Label ?? "";
        return builds.Where(v => all || Tag(v).Length > 0 || also(v)).OrderBy(v => v.WeightBytes).Select(v => new BuildRow(v, Tag(v))).ToArray();
    }
    /// <summary>"From Unsloth. Worked out by your engine, nothing downloaded."</summary>
    public static string HowKnown(string maker, ModelMemoryProfile? known, bool reading) => $"From {maker}. " + (known?.Exact != null ? "Worked out by your engine, nothing downloaded."
        : known != null ? "Worked out from the file on Hugging Face." : reading ? "Reading the file on Hugging Face…" : "Estimated from the file’s size.");
    /// <summary>How many of the models fit: "9 of 24".</summary>
    public static int Fitting(IEnumerable<DiscoverFit> all) => all.Count(f => f.Wholly);
    /// <summary>"9 of today’s 24 models fit right now, 17 with nothing else open."; empty when it is the same number.</summary>
    public static string FittingLine(IEnumerable<DiscoverFit> now, IEnumerable<DiscoverFit> open)
    {
        var all = now.ToArray(); int fit = Fitting(all), alone = Fitting(open); return fit == alone ? "" : $"{fit} of today’s {all.Length} models fit right now, {alone} with nothing else open.";
    }

    // ---- what fits (section 4) ---------------------------------------------------------------------------------

    /// <summary>Room for a long coding session: eight times the coding floor. More context than this never costs sharpness.</summary>
    public static int LongSession() => (int)Math.Min(int.MaxValue, 8L * ContextSizes.CodingFloor());
    static bool Coarse(HubVariant v) => Regex.Match(v.Name, @"(?<![A-Z0-9])[IT]?Q([1-8])(?![0-9])", Any) is { Success: true } q && q.Groups[1].Value[0] < '4';
    /// <summary>The build shown first. Four bits or more beat fewer as long as they leave enough for coding wholly on the
    /// graphics; then room to spare beats just fitting; then the most context up to a long session; then the sharpest. Null when none fits. Full
    /// precision is only taken when there is nothing else.</summary>
    static HubVariant? Best(HubVariant[] builds, Func<HubVariant, DiscoverFit> judge) => builds.Where(v => !ModelsPage.BelowPickFloor(v)).Select(v => (Build: v, Fit: judge(v))).Where(v => v.Fit.Wholly)
        .OrderByDescending(v => !Coarse(v.Build) && v.Fit.Enough).ThenBy(v => v.Fit.Tight).ThenByDescending(v => Math.Min(LongSession(), v.Fit.Room ?? 0)).ThenBy(v => FullPrecision(v.Build)).ThenByDescending(v => v.Build.WeightBytes).Select(v => v.Build).FirstOrDefault();
    /// <summary>How the model's best build sits on this computer. <paramref name="known"/> gives what a build needs from the
    /// header of a file with the same shape; without it the estimate from the size is used.</summary>
    public static DiscoverFit Fit(DiscoverModel m, DiscoverPc pc, string quant = "", Func<string, bool?>? loads = null, string here = "", Func<DiscoverModel, HubVariant, ModelMemoryProfile?>? known = null, double? underGb = null)
    {
        var builds = Runnable(m.Build);
        if (m.Build is not { } repo || builds.Length == 0) return new(m.Unread ? DiscoverPlace.Unread : DiscoverPlace.NoBuild, null, null, 0) { Here = here };
        // A size that was asked for picks among the builds under it; with none, the model comes close and says so.
        if (underGb is { } gb && builds.Where(v => v.Bytes / ModelsPage.GiB <= gb && !ModelsPage.BelowPickFloor(v)).ToArray() is { Length: > 0 } under) builds = under;
        var variant = (quant.Length > 0 ? builds.FirstOrDefault(v => QuickSetup.Quant(v.Name).Equals(quant, StringComparison.OrdinalIgnoreCase)) : null)
            ?? Best(builds, v => Judge(m, v, pc, known)) ?? builds.FirstOrDefault(v => !ModelsPage.BelowPickFloor(v)) ?? builds[0];
        return Fit(m, variant, pc, loads, here, known);
    }
    static DiscoverFit Judge(DiscoverModel m, HubVariant variant, DiscoverPc pc, Func<DiscoverModel, HubVariant, ModelMemoryProfile?>? known)
    {
        if (pc.Room != null && known?.Invoke(m, variant) is { } profile)
        {
            // The very rules of the card, so opening the model never says something else.
            var tiles = ModelsCard.Tiles(profile, ModelsCard.Tuned(profile, new(0, true, new())), pc.Room, _ => null, systemFreeGiB: pc.Room.SystemFreeGiB);
            if (Placed(variant, tiles, null, profile, pc.Room) is { } placed) return placed;
        }
        var option = ModelsPage.Option(m.Build?.Id ?? m.Id, variant, pc.Memory, new ModelDeclaration { TrainContext = m.Context });
        return new(option.Room != null ? DiscoverPlace.Graphics : option.Fit == PcFitKind.GraphicsAndMemory ? DiscoverPlace.Split : DiscoverPlace.TooBig, variant, option.Room, option.NeededGiB);
    }
    public static DiscoverFit Fit(DiscoverModel m, HubVariant variant, DiscoverPc pc, Func<string, bool?>? loads = null, string here = "", Func<DiscoverModel, HubVariant, ModelMemoryProfile?>? known = null)
    {
        // A file on this computer is judged also while the builds on Hugging Face couldn't be read.
        var fit = Judge(m, variant, pc, known);
        if (here.Length == 0 && m.Build is { Gated: true }) fit = fit with { Place = DiscoverPlace.NeedsAccess };
        else if (here.Length == 0 && loads?.Invoke(m.Architecture) == false) fit = fit with { Place = DiscoverPlace.NeedsEngine };
        return fit with { Here = here };
    }
    /// <summary>The same from the sizes on the card; for a file on this computer they are the card's own, with what Mason has seen of it. Null when
    /// they don't say what it needs, or it runs on the processor.</summary>
    public static DiscoverFit? Placed(HubVariant variant, ContextTile[] tiles, ModelRecord? record, ModelMemoryProfile profile, GpuSample room)
    {
        int size = ModelsCard.Best(tiles, record).Tokens; if (tiles.FirstOrDefault(t => t.Tokens == size) is not { NeedGiB: { } need, Processor: false } best) return null;
        return best.Good || best.OverGiB is <= 0 ? new(DiscoverPlace.Graphics, variant, best.Tokens, need) { Tight = !best.Good } : new(best.Verdict == ModelsCard.TooBigForComputer ? DiscoverPlace.TooBig : DiscoverPlace.Split, variant, null, Math.Max(need, ModelsCard.View(profile, room, new(size, true, new())).WholeGiB ?? 0) + profile.HostWeightBytes / ModelsPage.GiB);
    }
    /// <summary>What stands over a fit that is only worked out from the size, as the card would say it; empty where nothing can be said yet.</summary>
    public static string LabelOf(DiscoverFit fit, bool own) => !own ? "Your choice" : fit.Place switch
    {
        DiscoverPlace.Graphics => ModelsCard.LabelText(FitLabel.Best), DiscoverPlace.Split => ModelsCard.LabelText(FitLabel.Suggested), DiscoverPlace.TooBig => ModelsCard.TooBigForComputer, _ => ""
    };
    /// <summary>A model with every build of it that is on this computer, also those its repository doesn't have (any more).</summary>
    public static DiscoverModel WithFiles(DiscoverModel m, IEnumerable<LocalModel> files)
    {
        var own = files.Where(f => f.Format == "GGUF" && f.Launchable).Select(f => Mine(m, f)!).Where(v => m.Build?.Variants.Contains(v) != true).DistinctBy(v => v.Name).ToArray(); if (own.Length == 0) return m;
        // The file that is here stands for a newer one of the same name, whatever folder that is in. Where several builds have one name it can't be told which.
        static string File(HubVariant v) => Path.GetFileName(v.Weights is { Length: > 0 } w ? w[0].Path : v.Name).ToLowerInvariant();
        var repo = m.Build ?? new HubRepository("", "", "", false, []); var newer = repo.Variants.GroupBy(File).Where(g => g.Count() == 1 && own.Any(o => File(o) == g.Key)).Select(g => g.Single()).ToArray();
        return m with { Build = repo with { Variants = [.. repo.Variants.Except(newer), .. own] } };
    }
    /// <summary>A file on this computer is this model: the same name, or the very file of its build.</summary>
    public static bool IsFile(DiscoverModel m, LocalModel file)
    {
        string Flat(string s) => Regex.Replace(s, "(?i)-gguf$", "").Replace('_', '-').ToLowerInvariant();
        return Flat(ModelsPage.Name(file)) == Flat(Repo(m.Id)) || m.Build?.Variants.Any(v => v.Weights is { Length: > 0 } w && Path.GetFileName(w[0].Path).Equals(Path.GetFileName(file.Path), StringComparison.OrdinalIgnoreCase) && w.Sum(f => f.Size) == file.Bytes) == true;
    }
    /// <summary>The build a file on this computer is, so the size and the fit shown are its own and not those of a build that isn't
    /// here. Null when it is not what was asked for.</summary>
    public static HubVariant? Mine(DiscoverModel m, LocalModel file, string quant = "", double? underGb = null)
    {
        string name = Path.GetFileName(file.Path);
        var v = m.Build?.Variants.FirstOrDefault(b => b.Weights is { Length: > 0 } w && Path.GetFileName(w[0].Path).Equals(name, StringComparison.OrdinalIgnoreCase) && w.Sum(f => f.Size) == file.Bytes)
            ?? new HubVariant(name, "GGUF", [new(name, file.Bytes, "", true)], "");
        return quant.Length > 0 && !QuickSetup.Quant(v.Name).Equals(quant, StringComparison.OrdinalIgnoreCase) || underGb is { } gb && file.OnDisk / ModelsPage.GiB > gb ? null : v;
    }
    /// <summary>Which of the files here is meant when no build was named: the first when it <paramref name="runs"/>, else the best fit among
    /// them. Null when none is what was asked for.</summary>
    public static HubVariant? Mine(DiscoverModel m, LocalModel[] files, bool runs, DiscoverPc pc, Func<DiscoverModel, HubVariant, ModelMemoryProfile?>? known = null, string quant = "", double? underGb = null)
    {
        if (runs && files.Length > 0 && Mine(m, files[0], quant, underGb) is { } used) return used;
        var own = files.Select(f => Mine(m, f, quant, underGb)).OfType<HubVariant>().ToArray();
        return own.Length > 1 && m.Build is { } repo && Fit(m with { Build = repo with { Variants = own } }, pc, known: known).Variant is { } best ? best : own.FirstOrDefault();
    }
    public static string[] CanDo(DiscoverModel m) => new[] { m.Tools == true ? "Calls tools" : "", m.Thinks == true ? "Thinks" : "", m.Images == true ? "Reads images" : "", m.Audio == true ? "Hears audio" : "" }.Where(x => x.Length > 0).ToArray();
    /// <summary>"Reads images, thinks and calls tools"; empty when nothing is declared.</summary>
    public static string Sentence(string[] parts)
    {
        if (parts.Length == 0) return "";
        var low = parts.Select((p, i) => i == 0 ? p : char.ToLowerInvariant(p[0]) + p[1..]).ToArray();
        return low.Length == 1 ? low[0] : string.Join(", ", low[..^1]) + " and " + low[^1];
    }

    // ---- scores (section 5) ------------------------------------------------------------------------------------

    /// <summary>The result that counts for one benchmark: checked ones first, then those without extra tools, then the lowest.</summary>
    public static DiscoverScore? Score(DiscoverModel m, string key) => key.Length == 0 ? null : m.Scores.Where(s => s.Key == key)
        .OrderByDescending(s => s.Verified).ThenBy(s => Regex.IsMatch(s.Notes, @"\b(with|using)\b[^.;,]*\btools?\b", Any)).ThenBy(s => s.Value).FirstOrDefault();
    /// <summary>The benchmark most of the models report, of those about code (<paramref name="tags"/>: a benchmark's own tags).</summary>
    public static string CodingKey(IEnumerable<DiscoverModel> models, Func<string, string[]> tags) => models.SelectMany(m => m.Scores.Select(s => s.Key).Distinct())
        .GroupBy(k => k).Where(g => tags(g.Key[..g.Key.IndexOf('|')]).Any(t => t.ToLowerInvariant() is "code" or "coding" or "coding-agents" or "software-engineering"))
        .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).FirstOrDefault() ?? "";
    /// <summary>The coding score first, then one result for each other benchmark, up to <paramref name="most"/>.</summary>
    public static DiscoverScore[] Shown(DiscoverModel m, string coding, int most = 4) => m.Scores.Select(s => s.Key).Distinct().OrderByDescending(k => k == coding).Select(k => Score(m, k)!).DistinctBy(s => s.Dataset).Take(most).ToArray();
    public static string ScoreName(DiscoverScore s, DiscoverDay? day) => day != null && s.Key == day.CodingKey && day.CodingName.Length > 0 ? day.CodingName : Repo(s.Dataset).Replace('_', ' ');
    public static string ScoreText(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    public static string ReportedBy(DiscoverScore[] scores, string maker) => scores.Length == 0 ? "No scores reported yet." : scores.All(s => s.Verified) ? "Checked by Hugging Face." : $"Reported by {maker} for the full-size model.";

    // ---- the maker's words (section 2) ---------------------------------------------------------------------------

    /// <summary>The first real paragraph of a model's page as whole sentences, up to <paramref name="most"/> characters.</summary>
    public static string Words(string page, string id, int most = 240)
    {
        if (page.Length > 200_000) page = page[..200_000];
        page = page.ReplaceLineEndings("\n");
        page = Regex.Replace(page, @"\A\s*---\n[\s\S]*?\n---[ \t]*(\n|\z)", ""); page = Regex.Replace(page, @"<!--[\s\S]*?-->", ""); page = Regex.Replace(page, @"```[\s\S]*?```", "");
        var family = Regex.Match(Repo(id), "^[A-Za-z]+").Value; var found = new List<string>();
        foreach (var block in Regex.Split(page, @"\n[ \t]*\n"))
        {
            var text = block.Trim();
            if (text.Length == 0 || "#>|<![-*+$=".Contains(text[0]) && !Regex.IsMatch(text, @"^(\*\*|\[)[A-Za-z]") || Regex.IsMatch(text, @"^\d+[.)] ")) continue;
            text = Regex.Replace(text, @"!\[[^\]]*\]\([^)]*\)", ""); text = Regex.Replace(text, @"\[([^\]]*)\]\([^)]*\)", "$1"); text = Regex.Replace(text, @"<[^>]{1,400}>", "");
            text = Regex.Replace(text, @"[*`]+", ""); text = Regex.Replace(text, @"\s*\[\d+\]", ""); text = Regex.Replace(text, @"\s+", " ").Trim();
            if (text.Length < 60 || !Regex.IsMatch(text, @"[.!?]( |$)")) continue;
            found.Add(text); if (found.Count == 12) break;
        }
        if (found.Count == 0) return "";
        var chosen = Sentences(found[0]); bool named = false;
        // A sentence that says what the model is beats one that only names it, and that beats an opening about something else.
        foreach (var text in found)
        {
            var parts = Sentences(text); int at = Array.FindIndex(parts, s => family.Length > 0 && s.StartsWith(family, StringComparison.OrdinalIgnoreCase));
            if (at < 0) continue;
            bool says = Regex.IsMatch(parts[at], @" (is|are) (a|an|the|our) ");
            if (says || !named && found.IndexOf(text) < 3) chosen = parts[at..];
            named = true; if (says) break;
        }
        string said = "";
        foreach (var sentence in chosen) { if (said.Length > 0 && said.Length + 1 + sentence.Length > most) break; said += (said.Length > 0 ? " " : "") + sentence; }
        if (said.Length <= most) return said;
        int cut = said.LastIndexOf(' ', most - 1); return said[..(cut > 0 ? cut : most - 1)].TrimEnd(',', ';', ':', ' ') + "…";
    }
    static string[] Sentences(string text) => Regex.Split(text, @"(?<=[.!?]) (?=[A-Z0-9“""(])");

    // ---- search (section 7) ------------------------------------------------------------------------------------

    static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "and", "or", "for", "with", "which", "that", "to", "in", "on", "of", "by", "from", "at", "is", "it", "its", "i", "me", "my", "this", "can", "could", "please", "want", "need", "needs", "find", "show",
        "get", "give", "some", "something", "one", "ones", "model", "models", "llm", "llms", "ai", "best", "good", "great", "top", "nice", "really", "very", "read", "reads", "see", "sees", "call", "calls", "has", "have", "does", "do", "what", "runs", "run",
        "work", "works", "well", "local", "gguf", "build", "builds", "month", "computer", "pc", "mac", "laptop", "machine", "least", "over", "context"
    };
    public static DiscoverAsk Parse(string text)
    {
        text = text.Trim(); if (text.Length > 200) text = text[..200];
        if (Regex.Match(text, @"^(?:https?://)?(?:www\.)?(?:huggingface\.co|hf\.co)/([A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*)", Any) is { Success: true } link) return new() { Repository = link.Groups[1].Value };
        if (Regex.IsMatch(text, @"^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$")) return new() { Repository = text };
        var ask = new DiscoverAsk(); string left = " " + text + " ";
        Match Take(string pattern) { var m = Regex.Match(left, @"(?<![\w.-])(?:" + pattern + @")(?![\w-])", Any); if (m.Success) left = left[..m.Index] + " " + left[(m.Index + m.Length)..]; return m; }
        bool Has(string pattern) { bool any = false; while (Take(pattern).Success) any = true; return any; }
        static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);
        if (Take(@"(?:(?:under|below|less than|smaller than|up to|at most|max|maximum|fits? in|within)\s+|<=?\s*)?(\d{1,4}(?:\.\d+)?)\s*(?:gb|gib|gigs?|gigabytes?)(?:\s+(?:or less|max))?") is { Success: true } size) ask = ask with { UnderGb = Number(size.Groups[1].Value) };
        if (Take(@"(?:at least\s+|over\s+)?(\d{1,4}(?:\.\d+)?)\s*([km])\s+(?:tokens?\s+)?(?:of\s+)?(?:context|window|tokens)(?:\s+(?:window|or more))?") is { Success: true } room)
            ask = ask with { Context = (int)Math.Min(1 << 30, Number(room.Groups[1].Value) * (room.Groups[2].Value.ToLowerInvariant() == "m" ? 1048576 : 1024)) };
        else if (Has(@"(?:long|longer|large|big|huge)\s+(?:context|window)")) ask = ask with { Context = LongContext };
        if (Has(@"small|smaller|smallest|tiny|light|lightweight|little") && ask.UnderGb == null) ask = ask with { UnderGb = SmallGb };
        if (Has(@"(?:fits?|runs?|works?)\s+(?:on\s+|in\s+)?(?:here|(?:this|my)\s+(?:computer|pc|mac|machine|laptop|card|gpu))|fits?")) ask = ask with { Fits = true };
        if (Has(@"images?|pictures?|photos?|screenshots?|vision")) ask = ask with { Images = true };
        if (Has(@"audio|speech|voice|hears?")) ask = ask with { Audio = true };
        if (Has(@"(?:tool|function)[ -]calls?|(?:tool|function)[ -]calling|tools?")) ask = ask with { Tools = true };
        if (Has(@"thinks?|thinking|reasoning|reasons")) ask = ask with { Thinks = true };
        if (Has(@"(?:code|coding|programming)(?:\s+scores?)?")) ask = ask with { Coding = true };
        if (Has(@"new|newest|latest|recent|this month")) ask = ask with { New = true };
        var name = new List<string>();
        foreach (var raw in left.Split([' ', ',', ';', '\t', '“', '”', '"', '?', '!'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = raw.Trim('.', ':', '(', ')', '\'');
            if (word.Length == 0 || Filler.Contains(word)) continue;
            if (QuickSetup.Quant(word) is { Length: > 0 } quant)
            {
                // "gemma-4-26B-Q4_K_M" is a build of gemma-4-26B: what comes before the build's name is the model's.
                ask = ask with { Quant = quant }; var model = Regex.Replace(word, @"[-_.]*(?:(?<![A-Z0-9])UD[-_])?" + Regex.Escape(quant) + "(?![A-Z0-9]).*$", "", Any);
                if (model.Length > 0 && model.Length < word.Length) name.Add(model); continue;
            }
            name.Add(word);
        }
        ask = ask with { Name = string.Join(' ', name) };
        return ask.AnyNeed && ask.Name.Length == 0 && ask.Quant.Length == 0 ? ask with { Fits = true } : ask;
    }
    /// <summary>What was typed, with the filters that were pressed or kept beside it. A link or owner/name is that one model, whatever was kept.</summary>
    public static DiscoverAsk Join(DiscoverAsk typed, DiscoverAsk kept) => typed.Repository.Length > 0 ? typed : typed with
    {
        Maker = typed.Maker.Length > 0 ? typed.Maker : kept.Maker, Quant = typed.Quant.Length > 0 ? typed.Quant : kept.Quant, UnderGb = typed.UnderGb ?? kept.UnderGb, Context = typed.Context ?? kept.Context,
        Fits = typed.Fits || kept.Fits, Images = typed.Images || kept.Images, Audio = typed.Audio || kept.Audio, Tools = typed.Tools || kept.Tools, Thinks = typed.Thinks || kept.Thinks, Coding = typed.Coding || kept.Coding, New = typed.New || kept.New
    };
    /// <summary>The filters as chips, each with the ask that is left when it is removed.</summary>
    public static (string Label, DiscoverAsk Without)[] Chips(DiscoverAsk ask, string makerName = "")
    {
        var chips = new List<(string, DiscoverAsk)>();
        if (ask.Maker.Length > 0) chips.Add(("By " + (makerName.Length > 0 ? makerName : ask.Maker), ask with { Maker = "" }));
        if (ask.Images) chips.Add(("Reads images", ask with { Images = false }));
        if (ask.Audio) chips.Add(("Hears audio", ask with { Audio = false }));
        if (ask.Tools) chips.Add(("Calls tools", ask with { Tools = false }));
        if (ask.Thinks) chips.Add(("Thinks", ask with { Thinks = false }));
        if (ask.Coding) chips.Add(("Coding score", ask with { Coding = false }));
        if (ask.Context is { } room) chips.Add((ContextSizes.Label(room) + " context", ask with { Context = null }));
        if (ask.UnderGb is { } gb) chips.Add(("Under " + gb.ToString("0.#", CultureInfo.InvariantCulture) + " GB", ask with { UnderGb = null }));
        if (ask.New) chips.Add(("New this month", ask with { New = false }));
        if (ask.Quant.Length > 0) chips.Add((ask.Quant, ask with { Quant = "" }));
        if (ask.Fits) chips.Add(("Fits this computer", ask with { Fits = false }));
        return [.. chips];
    }
    /// <summary>The quick filters above the page, with the ask each one starts.</summary>
    public static (string Label, DiscoverAsk Ask)[] Quick =>
    [
        ("Fits this computer", new() { Fits = true }), ("Reads images", new() { Images = true, Fits = true }), ("1M context", new() { Context = 1048576, Fits = true }),
        ("Under 10 GB", new() { UnderGb = SmallGb, Fits = true }), ("New this month", new() { New = true, Fits = true }), ("Coding score", new() { Coding = true, Fits = true })
    ];

    /// <summary>The models of the day's list whose name or maker is what was asked for; the other filters are judged by <see cref="Find"/>.</summary>
    public static DiscoverModel[] OnTheList(IEnumerable<DiscoverModel> day, DiscoverAsk ask)
    {
        var words = ask.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return day.Where(m => words.All(w => (m.Id + " " + Title(m.Id)).Contains(w, StringComparison.OrdinalIgnoreCase))
            // An owner/name typed by hand lists that model; pasted or with Enter it opens.
            && (ask.Repository.Length == 0 || m.Id.StartsWith(ask.Repository, StringComparison.OrdinalIgnoreCase)) && (ask.Maker.Length == 0 || m.Maker.Equals(ask.Maker, StringComparison.OrdinalIgnoreCase))).ToArray();
    }
    /// <summary>What the model misses of what was asked, in words.</summary>
    public static string[] Misses(DiscoverModel m, DiscoverFit fit, DiscoverAsk ask, string codingKey, DateTimeOffset now)
    {
        var misses = new List<string>();
        if (ask.UnderGb is { } gb && fit.Variant != null && fit.Bytes / ModelsPage.GiB > gb) misses.Add(ModelsPage.Size(fit.Bytes) + ", over your " + gb.ToString("0.#", CultureInfo.InvariantCulture) + " GB");
        if (ask.Context is { } room && (m.Context ?? 0) < room) misses.Add(m.Context is > 0 and var most ? "Holds up to " + ContextSizes.Label((int)Math.Min(int.MaxValue, most)) : "Doesn’t say its context");
        if (ask.Images && m.Images != true) misses.Add("Can’t read images");
        if (ask.Audio && m.Audio != true) misses.Add("Can’t hear audio");
        if (ask.Tools && m.Tools != true) misses.Add("Doesn’t say it calls tools");
        if (ask.Thinks && m.Thinks != true) misses.Add("Doesn’t say it thinks");
        if (ask.Coding && Score(m, codingKey) == null) misses.Add("No coding score");
        if (ask.New && !IsNew(m, now)) misses.Add("Released " + (Age(m.Created, now) is { Length: > 0 } age ? age : "earlier"));
        if (ask.Fits && !fit.Wholly && !fit.Checking && fit.Here.Length == 0) misses.Add(fit.Line.Text);
        return [.. misses];
    }
    /// <summary>The matches in order, then the ones that come close.</summary>
    public static (DiscoverHit[] Matches, DiscoverHit[] Close) Find(IEnumerable<(DiscoverModel Model, DiscoverFit Fit)> all, DiscoverAsk ask, DiscoverOrder order, string codingKey, DateTimeOffset now)
    {
        var words = ask.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var judged = Order(all, order, codingKey, words).Select(x => (x.Model, x.Fit, Misses: Misses(x.Model, x.Fit, ask, codingKey, now))).ToArray();
        return (judged.Where(x => x.Misses.Length == 0).Select(x => new DiscoverHit(x.Model, x.Fit)).ToArray(),
            judged.Where(x => x.Misses.Length == 1 || x.Misses.Length > 1 && words.Length > 0).Take(words.Length > 0 ? 12 : 4).Select(x => new DiscoverHit(x.Model, x.Fit, string.Join(". ", x.Misses))).ToArray());
    }
    public static IEnumerable<(DiscoverModel Model, DiscoverFit Fit)> Order(IEnumerable<(DiscoverModel Model, DiscoverFit Fit)> all, DiscoverOrder order, string codingKey, string[] words) => order switch
    {
        DiscoverOrder.Trending => all.OrderByDescending(x => x.Model.Trending).ThenByDescending(x => x.Model.Downloads),
        DiscoverOrder.Newest => all.OrderByDescending(x => x.Model.Created ?? DateTimeOffset.MinValue),
        DiscoverOrder.MostDownloaded => all.OrderByDescending(x => x.Model.Downloads),
        DiscoverOrder.Smallest => all.OrderBy(x => x.Fit.Variant == null ? long.MaxValue : x.Fit.Bytes),
        _ => all.OrderByDescending(x => Found(x.Model.Id, words)).ThenByDescending(x => x.Fit.Wholly).ThenByDescending(x => words.Length == 0 || !IsBuildName(x.Model.Id))
            .ThenByDescending(x => x.Fit.Enough || words.Length > 0 && x.Model.Context < ContextSizes.CodingFloor())
            .ThenByDescending(x => Score(x.Model, codingKey)?.Value ?? -1).ThenByDescending(x => x.Model.Trending).ThenByDescending(x => x.Model.Downloads)
    };
    // ---- the page's sections (section 6) -------------------------------------------------------------------------

    public static DiscoverHit[] Spotlight(IEnumerable<DiscoverHit> day) => day.Where(h => (h.Fit.Enough || h.Fit.Checking) && h.Fit.Here.Length == 0).OrderByDescending(h => h.Model.Trending).Take(5).ToArray();
    public static DiscoverHit[] Trending(IEnumerable<DiscoverHit> day, int most) => day.OrderByDescending(h => h.Model.Trending).Take(most).ToArray();
    public static DiscoverHit[] BestAtCoding(IEnumerable<DiscoverHit> day, string key) => day.Where(h => h.Fit.Wholly && Score(h.Model, key) != null).OrderByDescending(h => Score(h.Model, key)!.Value).Take(5).ToArray();
    public static DiscoverHit[] Small(IEnumerable<DiscoverHit> day) => day.Where(h => h.Fit is { Wholly: true, Variant: not null } && h.Fit.Bytes / ModelsPage.GiB < SmallGb).OrderByDescending(h => h.Model.Trending).Take(4).ToArray();
    public static string[] Makers(DiscoverDay day) => day.Models.GroupBy(m => m.Maker, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Sum(m => m.Trending)).Select(g => g.Key).Take(8).ToArray();
    public static string MakerName(DiscoverDay? day, string maker) => day != null && day.Makers.TryGetValue(maker, out var m) && m.Name.Length > 0 ? m.Name : maker;
    /// <summary>The ticks under the spotlight's fit: its coding score and what it can do.</summary>
    public static string[] Facts(DiscoverHit h, DiscoverDay day, IEnumerable<DiscoverHit> all)
    {
        var facts = new List<string>();
        if (Score(h.Model, day.CodingKey) is { } own) facts.Add(ScoreText(own.Value) + " on " + ScoreName(own, day) + (BestAtCoding(all, day.CodingKey).FirstOrDefault()?.Model.Id == h.Model.Id ? ", the top coding score of today’s models that fit here" : ""));
        if (Sentence(CanDo(h.Model)) is { Length: > 0 } can) facts.Add(can);
        return [.. facts];
    }

    // ---- a model and the title bar (sections 8 to 10) -----------------------------------------------------

    /// <summary>Up to three others that fit and aren't of another class (over four times the size), each with one thing that differs.</summary>
    public static (DiscoverHit Hit, string Differs)[] Alike(DiscoverHit one, IEnumerable<DiscoverHit> day, DiscoverDay list)
    {
        var found = new List<(DiscoverHit, string)>(); double size = one.Fit.Bytes; double own = Score(one.Model, list.CodingKey)?.Value ?? double.MaxValue;
        foreach (var h in day.Where(h => h.Fit.Wholly && h.Model.Id != one.Model.Id).OrderByDescending(h => h.Model.Trending))
        {
            double part = size > 0 ? h.Fit.Bytes / size : 1; if (part > 4) continue;
            string[] all =
            [
                Score(h.Model, list.CodingKey) is { } s && s.Value > own ? "Scores higher on " + ScoreName(s, list) : "",
                one.Fit.Room is { } room && h.Fit.Room > room ? "Longer context, " + ContextSizes.Label(h.Fit.Room.Value) : "",
                one.Model.Images != true && h.Model.Images == true ? "Reads images" : "", part <= .22 ? "A fifth of the size or less" : part <= .55 ? "Half the size or less" : ""
            ];
            // Each suggestion says something the ones before it don't.
            if (all.FirstOrDefault(d => d.Length > 0 && !found.Any(f => f.Item2.Split(',')[0] == d.Split(',')[0])) is { } differs) found.Add((h, differs));
            if (found.Count == 3) break;
        }
        return [.. found];
    }
    /// <summary>The title bar's "New and fits" model: newer, not here, fits wholly at a coding size and scores higher on
    /// code than the one in use. Null when nothing does, or when the one in use has no score to compare.</summary>
    public static DiscoverHit? NewAndFits(IEnumerable<DiscoverHit> day, string codingKey, DiscoverModel? inUse, ICollection<string> putAway, DateTimeOffset now) =>
        inUse == null || Score(inUse, codingKey) is not { } own ? null : day.Where(h => h.Fit.Enough && h.Fit.Here.Length == 0 && IsNew(h.Model, now) && !putAway.Contains(h.Model.Id) && Score(h.Model, codingKey)?.Value > own.Value)
            .OrderByDescending(h => Score(h.Model, codingKey)!.Value).FirstOrDefault();
}
