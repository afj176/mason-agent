using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason;

/// <summary>What llama.cpp says a model takes at one size, in MiB: on the device, and beside it in system memory.</summary>
public sealed record ModelNeed(double Model, double Context, double Compute, double Host = 0);

/// <summary>The measured sizes of one model with one engine and device.</summary>
public sealed class ModelNeedTable(IReadOnlyDictionary<string, ModelNeed> figures)
{
    public static string Name(string kv, bool cpu, int tokens) => (cpu ? "cpu" : kv) + "|" + tokens.ToString(CultureInfo.InvariantCulture);
    /// <summary>The figure at a size, or on the straight line between the measured sizes around it; null outside them.</summary>
    public ModelNeed? At(string kv, bool cpu, int tokens)
    {
        if (figures.TryGetValue(Name(kv, cpu, tokens), out var exact)) return exact;
        (int Tokens, ModelNeed Need)? below = null, above = null; string prefix = Name(kv, cpu, 0)[..^1];
        foreach (var (name, need) in figures)
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !int.TryParse(name.AsSpan(prefix.Length), out int at)) continue;
            if (at < tokens && (below is not { } b || at > b.Tokens)) below = (at, need);
            if (at > tokens && (above is not { } a || at < a.Tokens)) above = (at, need);
        }
        if (below is not { } low || above is not { } high) return null;
        double share = (double)(tokens - low.Tokens) / (high.Tokens - low.Tokens); double Mix(double x, double y) => x + (y - x) * share;
        return new(Mix(low.Need.Model, high.Need.Model), Mix(low.Need.Context, high.Need.Context), Mix(low.Need.Compute, high.Need.Compute), Mix(low.Need.Host, high.Need.Host));
    }
    /// <summary>What llama.cpp keeps in system memory beside the device: the same memory when the chip shares it.</summary>
    public double HostBytes(CachePlan plan, bool cpu, int tokens) => cpu ? 0 : ((At(plan.Kv, false, tokens) ?? At("f16", false, tokens))?.Host ?? 0) * 1048576;
    /// <summary>The bytes a setup takes where it runs. A packed conversation or a part of the layers that was not measured
    /// itself is worked out from the measured parts of the whole model.</summary>
    public double? Bytes(CachePlan plan, bool cpu, int tokens, int blocks, double weights = -1)
    {
        const double MiB = 1048576;
        if (cpu) return At("f16", true, tokens) is { } host ? (host.Model + host.Context + host.Compute) * MiB
            : At("f16", false, tokens) is { } moved ? (moved.Model + moved.Context + moved.Compute + moved.Host) * MiB : null;
        double packed = 1;
        if (At(plan.Kv, false, tokens) is not { } need)
        {
            if (plan.Kv == "f16" || At("f16", false, tokens) is not { } plain) return null;
            need = plain; packed = plan.ContextScale;
        }
        double share = plan.Layers > 0 && blocks > 0 ? Math.Min(1, (double)plan.Layers / blocks) : 1;
        return (need.Model * (weights >= 0 ? weights : share) + need.Context * packed * share + need.Compute) * MiB;
    }
}

/// <summary>
/// Exact memory needs (docs/design/model-fit.md, section 3): llama-fit-params, beside llama-server, works them out in under
/// a second without loading weights. One runs at a time, in the background; figures are kept in model-needs.json by file,
/// engine and backend. Without the tool the estimate from the file's header stays.
/// </summary>
public static class ModelNeeds
{
    public const string FileName = "model-needs.json";
    sealed class Kept { public DateTimeOffset At { get; set; } public Dictionary<string, ModelNeed> Figures { get; set; } = []; }
    static readonly object gate = new();
    static readonly SemaphoreSlim running = new(1, 1);
    static readonly HashSet<string> asked = [];
    static Dictionary<string, Kept>? kept; static string? keptRoot;
    /// <summary>Raised on a background thread when new figures arrived.</summary>
    public static event Action? Changed;

    public static string? Tool(string server) => Path.GetDirectoryName(server) is { Length: > 0 } folder && Path.Combine(folder, "llama-fit-params.exe") is var tool && File.Exists(tool) ? tool : null;

    static string? Key(string model, string server, string device)
    {
        if (Mason.Code.ModelFileDeclarations.Version(model) is not { } file || Mason.Code.ModelFileDeclarations.Version(server) is not { } engine) return null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"1|{file}|{engine}|{Backend(device)}|{ModelMemory.BatchTokens}|{ModelMemory.MicroBatchTokens(true)}")))[..32];
    }
    static string Backend(string device) => new EngineDevice(device.Split(',')[0], "", 0, 0).Backend;

    /// <summary>What is known about a model with this engine and device; null when nothing is.</summary>
    public static ModelNeedTable? For(string home, string model, string server, string device)
    {
        if (server.Length == 0 || Key(model, server, device) is not { } key) return null;
        lock (gate) return Load(home).GetValueOrDefault(key) is { Figures.Count: > 0 } known ? new(new Dictionary<string, ModelNeed>(known.Figures)) : null;
    }
    static Dictionary<string, Kept> Load(string home)
    {
        if (kept != null && keptRoot == home) return kept;
        keptRoot = home;
        try { var file = Path.Combine(home, FileName); kept = File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, Kept>>(File.ReadAllText(file)) ?? [] : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { kept = []; }
        return kept;
    }

    /// <summary>Measures the sizes that are not known yet, in the order given. A size that failed is not tried again until
    /// Mason restarts.</summary>
    public static async Task Measure(string home, string model, string server, string device, bool cpu, IEnumerable<(string Kv, int Tokens)> sizes, CancellationToken ct)
    {
        if (Tool(server) is not { } tool || Key(model, server, device) is not { } key) return;
        foreach (var (kv, tokens) in sizes)
        {
            var name = ModelNeedTable.Name(kv, cpu, tokens);
            lock (gate) if (Load(home).GetValueOrDefault(key)?.Figures.ContainsKey(name) == true || !asked.Add(key + name)) continue;
            try { await running.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { lock (gate) asked.Remove(key + name); throw; }
            try
            {
                var (exit, text) = await EngineTool.Run(tool, Arguments(model, device, kv, cpu, tokens), EngineDevices.Libraries(server), TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if (exit != 0 || Parse(text, cpu) is not { } need) continue;
                lock (gate)
                {
                    var all = Load(home); if (!all.TryGetValue(key, out var mine)) all[key] = mine = new();
                    mine.At = DateTimeOffset.UtcNow; mine.Figures[name] = need;
                    foreach (var old in all.OrderByDescending(x => x.Value.At).Skip(200).Select(x => x.Key).ToArray()) all.Remove(old);
                    try { Mason.Code.ModelRecords.WriteAtomic(Path.Combine(home, FileName), JsonSerializer.Serialize(all)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (OperationCanceledException) { lock (gate) asked.Remove(key + name); throw; }
            finally { running.Release(); }
            Changed?.Invoke();
        }
    }
    /// <summary>The memory arguments <see cref="ModelServing.Arguments"/> starts the model with.</summary>
    public static string[] Arguments(string model, string device, string kv, bool cpu, int tokens)
    {
        string first = device.Split(',')[0];
        return ["-m", model, "-c", tokens.ToString(CultureInfo.InvariantCulture), "--parallel", "1", "--device", cpu || first.Length == 0 ? "none" : first, "--split-mode", "none", "-ngl", cpu ? "0" : "999",
            "-b", ModelMemory.BatchTokens.ToString(CultureInfo.InvariantCulture), "-ub", ModelMemory.MicroBatchTokens(!cpu).ToString(CultureInfo.InvariantCulture), .. cpu ? [] : new CachePlan(kv).Arguments, "--fit-print", "on"];
    }
    /// <summary>"CUDA0 16332 835 1575" and "Host 469 0 126": MiB of model, context and compute on each device. Null when
    /// no line says what the place asked for takes.</summary>
    public static ModelNeed? Parse(string text, bool cpu)
    {
        double model = 0, context = 0, compute = 0, host = 0; bool found = false;
        foreach (Match line in Regex.Matches(text, @"^(?<device>[A-Za-z_]+\d*) (?<model>\d+) (?<context>\d+) (?<compute>\d+)\s*$", RegexOptions.Multiline))
        {
            double N(string part) => double.Parse(line.Groups[part].Value, CultureInfo.InvariantCulture);
            if (line.Groups["device"].Value.Equals("Host", StringComparison.OrdinalIgnoreCase) != cpu) { host += N("model") + N("context") + N("compute"); continue; }
            model += N("model"); context += N("context"); compute += N("compute"); found = true;
        }
        return found && model > 0 ? new(model, context, compute, host) : null;
    }
}
