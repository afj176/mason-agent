using System.Globalization;
using System.Text.Json;

namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §25 Terminal: what was typed after /bg. A command's word followed by nothing but
/// runs' numbers is that command; with anything else after it, it is a request. So "stop 2" stops run 2, and "stop the
/// flicker in the header" is work for a new run.</summary>
/// <param name="Numbers">The runs it is about, as /bg numbers them. For "pick": the run and then the choice.</param>
/// <param name="Doubtful">A single word that is no command, alone or with a run's number ("status", "cancel 1"). It is
/// started only after asking.</param>
public sealed record BackgroundCommand(string Verb, int[] Numbers, string Request = "", bool SameFolder = false, bool Doubtful = false)
{
    public const string Start = "start";

    /// <param name="runs">How many runs /bg lists.</param>
    public static BackgroundCommand Read(string typed, int runs)
    {
        typed = typed.Trim();
        var words = typed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return new("list", []);
        string verb = words[0].ToLowerInvariant();
        var rest = words[1..];
        if (rest.Length == 0 && verb is "list" or "help" or "--help") return new(verb.TrimStart('-'), []);
        if (verb == "--same-folder")
            return rest.Length > 0 ? new(Start, [], typed[words[0].Length..].Trim(), SameFolder: true) : throw new ArgumentException("Write the request after --same-folder.");
        if (verb.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException(words[0] + " is not an option of /bg.\n" + CodeBackground.Usage);

        var numbers = Numbered(rest);
        if (verb is not ("allow" or "deny" or "pick" or "open" or "apply" or "discard" or "stop"))
            return new(Start, [], typed, Doubtful: verb.All(char.IsAsciiLetter) && (rest.Length == 0 || numbers is { Length: > 0 } && numbers.All(n => n >= 1 && n <= runs)));
        if (rest.Any(word => word.Any(char.IsLetter) && !Between(word) && word.ToLowerInvariant() is not ("all" or "yes"))) return new(Start, [], typed);

        if (runs == 0) throw new ArgumentException("No background runs in this project. /bg REQUEST starts one.");
        if (verb == "pick")
            return numbers is [var asking, >= 1] ? new(verb, [Known(asking), numbers[1]]) : throw new ArgumentException("Write the run and then the choice, for example /bg pick 1 2.");
        if (numbers is not { Length: > 0 }) throw new ArgumentException("Choose a run by its number, for example /bg " + verb + " 1. /bg lists them.");
        if (numbers.Length > 1 && verb is "open" or "apply" && numbers.Distinct().Count() > 1) throw new ArgumentException("One run at a time: /bg " + verb + " " + numbers[0] + ".");
        return new(verb, numbers.Select(Known).Distinct().ToArray());

        int Known(int n) => n >= 1 && n <= runs ? n : throw new ArgumentException("Choose a run from 1 to " + runs + ". /bg lists them.");
    }

    /// <summary>The numbers in "1 2", "1, 2", "#1 and #2" or "run 2"; null when something else is among them.</summary>
    static int[]? Numbered(IEnumerable<string> words)
    {
        var found = new List<int>();
        foreach (var word in words.SelectMany(w => w.Split(',', StringSplitOptions.RemoveEmptyEntries)).Where(w => !Between(w)))
        {
            if (!int.TryParse(word.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            found.Add(n);
        }
        return found.ToArray();
    }

    static bool Between(string word) => word.ToLowerInvariant() is "and" or "&" or "run" or "runs";
}

public static partial class CodeBackground
{
    /// <summary>What answers a waiting run: yes or no, or the choices of its question, each as it is typed.</summary>
    public static string HowToAnswer(int number, LocalTaskStatus status) => status.Decision is { Approval.Choices: { Count: > 0 } choices }
        ? string.Join(" · ", choices.Select((choice, i) => $"/bg pick {number} {i + 1} ({choice})")) : $"/bg allow {number} or /bg deny {number}";

    /// <summary>/bg allow 1 2 and /bg deny 1 2: answers each of these runs and returns what to say about each. An OK does
    /// not say which choice, so when one of them asks a question with choices nothing is answered and the choices are named.</summary>
    public static string[] Answer(LocalTasks tasks, IReadOnlyList<Guid> runs, IReadOnlyList<int> numbers, bool allow)
    {
        static TaskDecision? Waiting(LocalTaskStatus status) => status.Active ? status.Decision : null;
        var asked = numbers.Select(n => (Number: n, Id: runs[n - 1], Question: Waiting(tasks.Status(runs[n - 1])))).ToArray();
        if (allow && asked.FirstOrDefault(r => r.Question is { Approval.Choices.Count: > 0 }) is { Question: { } open } choose)
            Answer(tasks, choose.Id, open, true, null, "/bg pick " + choose.Number);
        bool any = false;
        var said = asked.Select(run =>
        {
            if (run.Question is { } question)
                try
                {
                    var answer = Answer(tasks, run.Id, question, allow, null, "");
                    any = true;
                    return (asked.Length > 1 ? "Run " + run.Number + " · " : "") + answer + ": " + question.Approval.Description.ReplaceLineEndings(" ");
                }
                // Answered in the app, or ended, since it was read above.
                catch (Exception e) when (e is InvalidOperationException or IOException) { }
            return "Run " + run.Number + " is not waiting for an OK.";
        }).ToArray();
        return any ? said : throw new ArgumentException(string.Join("\n", said));
    }

    /// <summary>/bg pick 1 2: the second choice of the question run 1 asks.</summary>
    public static string Pick(LocalTasks tasks, IReadOnlyList<Guid> runs, int number, int choice)
    {
        var id = runs[number - 1]; var status = tasks.Status(id);
        if (status.Decision is not { } question || !status.Active) throw new ArgumentException("Run " + number + " is not waiting for an OK.");
        if (question.Approval.Choices.Count == 0) throw new ArgumentException("Run " + number + " asks for a yes or no: /bg allow " + number + " or /bg deny " + number + ".");
        return Answer(tasks, id, question, true, choice.ToString(CultureInfo.InvariantCulture), "/bg pick " + number) + ": " + question.Approval.Description.ReplaceLineEndings(" ");
    }
}
