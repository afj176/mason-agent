using System.Collections.Concurrent;
using System.Globalization;

namespace Mason;

/// <summary>
/// llama-server keeps the prompts it has read in the computer's memory, so going back to one doesn't read it again. Unasked
/// it takes up to 8 GB for them, which nobody sees. Mason gives it a share of the memory there is, and no more than the
/// model leaves: they are optional, the model comes first (docs/design/review-fixes.md §21).
/// </summary>
public static class SavedPrompts
{
    public const string Option = "--cache-ram";
    /// <summary>What llama-server reads when the option isn't given: an amount of the user's own, so Mason names none.</summary>
    const string Variable = "LLAMA_ARG_CACHE_RAM";
    const int Step = 256, Most = 8192;
    static readonly ConcurrentDictionary<string, bool> known = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An eighth of the computer's memory in MiB, in steps of 256, at most 8 GB.</summary>
    public static int LimitMiB(double memoryGiB) => Math.Clamp((int)Math.Round(memoryGiB * 1024 / 8 / Step, MidpointRounding.AwayFromZero) * Step, Step, Most);
    /// <summary>What a start gets: what is left beside the model, at most that limit and at least one step. The limit when
    /// <paramref name="leftGiB"/> isn't known.</summary>
    public static int AmountMiB(double memoryGiB, double? leftGiB)
    {
        int limit = LimitMiB(memoryGiB);
        return leftGiB is { } left ? (int)Math.Clamp(Math.Floor(left * 1024 / Step) * Step, Step, limit) : limit;
    }

    /// <summary>Whether this build has the option, from its own help. It is asked once; a build that doesn't answer starts without it.</summary>
    static async Task<bool> Knows(string server, CancellationToken ct)
    {
        var build = EngineDevices.Key(server);
        if (build.Length == 0) return false;
        if (known.TryGetValue(build, out var knows)) return knows;
        var (exit, help) = await EngineTool.Run(server, ["--help"], EngineDevices.Libraries(server), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        knows = help.Contains(Option, StringComparison.Ordinal);
        if (knows || exit == 0) known[build] = knows;
        return knows;
    }

    /// <summary>Whether a start says how much: not to a build that doesn't know the option, nor when the user set an amount.</summary>
    public static async Task<bool> Limited(string server, CancellationToken ct) =>
        Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } && await Knows(server, ct).ConfigureAwait(false);
    /// <summary>What such a start gets, with what is free now beside the model's own share of system memory (null: not known).</summary>
    public static string[] Arguments(double? shareGiB)
    {
        var (total, free) = SystemMemory.Read();
        return [Option, AmountMiB(total, free - shareGiB).ToString(CultureInfo.InvariantCulture)];
    }

    /// <summary>The GiB they may take beside a model in system or shared memory. An engine that wasn't asked yet counts as one
    /// that has the option, as every current one does.</summary>
    public static double RoomGiB(string server, double memoryGiB) =>
        known.TryGetValue(EngineDevices.Key(server), out var knows) && !knows ? 0
            : int.TryParse(Environment.GetEnvironmentVariable(Variable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var own) && own >= 0 ? own / 1024d
            : LimitMiB(memoryGiB) / 1024d;
}
