using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Mason;

/// <summary>
/// What a llama-server build can be told at a start, from its own help: Mason never passes an option the build doesn't list
/// (docs/design/faster-replies.md §4). The help is read once for each build.
/// </summary>
/// <param name="CacheRam">How much memory saved prompts may take (<see cref="SavedPrompts"/>).</param>
/// <param name="GuessAhead">Guessing from the conversation.</param>
/// <param name="Predicts">Guessing with the model's own prediction layers.</param>
/// <param name="ExpertsOut">Keeping the experts of some layers in system memory.</param>
public sealed record EngineOptions(bool CacheRam, bool GuessAhead, bool Predicts, bool ExpertsOut)
{
    public const string Guesses = "--spec-type", Experts = "--n-cpu-moe", Conversation = "ngram-mod", Layers = "draft-mtp";
    /// <summary>What llama-server reads when an option isn't given: a choice of the user's own, so Mason makes none.</summary>
    const string GuessVariable = "LLAMA_ARG_SPEC_TYPE", ExpertVariable = "LLAMA_ARG_N_CPU_MOE";
    /// <summary>Every current build has them all, so one that wasn't asked yet counts as one of them.</summary>
    public static readonly EngineOptions Current = new(true, true, true, true), None = new(false, false, false, false);
    static readonly ConcurrentDictionary<string, EngineOptions> known = new(StringComparer.OrdinalIgnoreCase);

    public static EngineOptions Parse(string help)
    {
        // The kinds are one word after the option: "none,draft-mtp,ngram-mod", or "[none|ngram-mod]" in older builds.
        var kinds = Regex.Match(help, Regex.Escape(Guesses) + @"\s+\[?([\w,|-]+)").Groups[1].Value.Split(',', '|');
        return new(help.Contains(SavedPrompts.Option, StringComparison.Ordinal), kinds.Contains(Conversation), kinds.Contains(Layers), Regex.IsMatch(help, Regex.Escape(Experts) + @"(?![\w-])"));
    }

    /// <summary>What this build lists. A build that doesn't answer has none, and is asked again the next time.</summary>
    public static async Task<EngineOptions> Ask(string server, CancellationToken ct)
    {
        var build = EngineDevices.Key(server);
        if (build.Length == 0) return None;
        if (known.TryGetValue(build, out var options)) return options.Allowed();
        var (exit, help) = await EngineTool.Run(server, ["--help"], EngineDevices.Libraries(server), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        options = Parse(help);
        if (options != None || exit == 0) known[build] = options;
        return options.Allowed();
    }
    /// <summary>What is known about a build without asking it.</summary>
    public static EngineOptions Of(string server) => (known.TryGetValue(EngineDevices.Key(server), out var options) ? options : Current).Allowed();
    EngineOptions Allowed()
    {
        bool guesses = !Set(GuessVariable);
        return this with { GuessAhead = GuessAhead && guesses, Predicts = Predicts && guesses, ExpertsOut = ExpertsOut && !Set(ExpertVariable) };
    }
    static bool Set(string variable) => Environment.GetEnvironmentVariable(variable) is { Length: > 0 };

    /// <summary>The arguments for the ways of guessing that are on; none when there are none, which is what the engine does unasked.</summary>
    public static string[] Guessing(bool conversation, bool layers) =>
        !conversation && !layers ? [] : [Guesses, string.Join(',', new[] { conversation ? Conversation : "", layers ? Layers : "" }.Where(k => k.Length > 0))];
}
