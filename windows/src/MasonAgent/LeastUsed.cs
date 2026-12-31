using System.Text.Json;

namespace Mason;

/// <summary>The least that other programs have held: on each graphics chip in MiB, and of system memory in GiB.</summary>
public sealed record LeastUse(IReadOnlyDictionary<string, double> Devices, double? SystemGiB)
{
    public static string Key(GpuReading d) => d.Id + "|" + d.Name + "|" + (d.TotalMiB ?? 0).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
    public double? On(GpuReading d) => Devices.TryGetValue(Key(d), out var least) ? least : null;
}

/// <summary>
/// What this computer has with nothing else open (docs/design/model-pages.md §5): not a guess, but the least that other
/// programs have held since Mason was installed. Learned from the readings the pages use, kept in least-used.json, and
/// shared by the app and the terminal.
/// </summary>
public static class LeastUsed
{
    public const string FileName = "least-used.json";
    /// <summary>With less than this to give back there is nothing to say.</summary>
    public const double WorthMiB = 512, WorthSystemGiB = 2;
    public sealed class Kept { public Dictionary<string, double> Devices { get; set; } = []; public double? System { get; set; } }
    static readonly object gate = new(); static Kept? kept; static string? keptHome; static DateTime keptAt; static readonly Dictionary<string, double> before = [];

    static Kept Load(string home)
    {
        // The app and a terminal may learn at the same time: what the other one wrote is read again.
        var path = Path.Combine(home, FileName);
        try
        {
            var at = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue; if (kept != null && keptHome == home && keptAt == at) return kept;
            if (keptHome != home) before.Clear(); keptHome = home; keptAt = at;
            return kept = at != DateTime.MinValue && JsonSerializer.Deserialize<Kept>(File.ReadAllText(path)) is { Devices: not null } read ? read : new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return kept = new(); }
    }
    /// <summary>The least after one more value. It counts once it was seen twice in a row (the larger of the two), so one odd
    /// reading changes nothing.</summary>
    public static double? Next(double? least, double? before, double now) => before is not { } last || !double.IsFinite(now) || now < 0 ? least : Math.Min(least ?? double.MaxValue, Math.Max(last, now));
    /// <summary>Learns from a reading. What Mason's own models hold is still in it, which can only make it larger, never the least.</summary>
    public static void Learn(string home, GpuSample? sample)
    {
        if (sample is not { Error: null }) return;
        lock (gate)
        {
            var all = Load(home); bool lower = false;
            double? After(string name, double? least, double now)
            {
                var next = Next(least, before.TryGetValue(name, out var last) ? last : null, now); before[name] = now; lower |= next != least; return next;
            }
            foreach (var d in sample.Devices.Length > 0 ? sample.Devices : sample.Adapters)
                if (d is { TotalMiB: > 0, UsedMiB: { } used } && After(LeastUse.Key(d), all.Devices.TryGetValue(LeastUse.Key(d), out var known) ? known : null, used) is { } least) all.Devices[LeastUse.Key(d)] = least;
            if (sample is { SystemTotalGiB: > 0 and var total, SystemFreeGiB: { } free }) all.System = After("", all.System, total - free);
            if (!lower) return;
            try { var path = Path.Combine(home, FileName); Mason.Code.ModelRecords.WriteAtomic(path, JsonSerializer.Serialize(all)); keptAt = File.GetLastWriteTimeUtc(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
    public static LeastUse Read(string home)
    {
        lock (gate) { var all = Load(home); return new(new Dictionary<string, double>(all.Devices), all.System); }
    }
    /// <summary>What other programs would give back: graphics memory in MiB and system memory in GiB, from two rooms of <see cref="ModelsCard.Room"/>.</summary>
    public static (double GraphicsMiB, double SystemGiB) Gain(GpuSample? now, GpuSample? open) =>
        (Math.Max(0, (open is { Adapters: [{ FreeMiB: { } a }] } ? a : 0) - (now is { Adapters: [{ FreeMiB: { } b }] } ? b : 0)), Math.Max(0, (open?.SystemFreeGiB ?? 0) - (now?.SystemFreeGiB ?? 0)));
    /// <summary>The room with nothing else open; null when that would give back too little to speak of.</summary>
    public static GpuSample? Room(string home, GpuSample? sample, IReadOnlyList<HeldMemory> loaded, IReadOnlyList<HeldMemory> stays, ModelMemoryProfile? profile = null)
    {
        if (sample is not { Error: null }) return null;
        var open = ModelsCard.Room(sample, loaded, stays, profile, Read(home)); var gain = Gain(ModelsCard.Room(sample, loaded, stays, profile), open);
        return gain.GraphicsMiB >= WorthMiB || gain.SystemGiB >= WorthSystemGiB ? open : null;
    }
    /// <summary>What to say about other apps now: of the memory the difference is in.</summary>
    public static string AppsLine(GpuSample? now, GpuSample? open)
    {
        var chip = now is { Error: null, Adapters: [{ } one] } ? one : null; double apps = (chip?.AppsMiB ?? 0) / 1024;
        if (chip is { Shared: true }) return $"Other apps are using {ModelsPage.Gb(apps)} of this computer’s memory.";
        if (chip != null && ModelsCard.Shown(apps) && Gain(now, open).GraphicsMiB >= WorthMiB) return $"Other apps are using {ModelsPage.Gb(apps)} of graphics memory.";
        return $"Other apps are using {ModelsPage.Gb(now?.SystemAppsGiB ?? ModelsCard.SystemUsedGiB(now))} of system memory.";
    }
}
