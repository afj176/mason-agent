using System.Collections.Concurrent;

namespace Mason.Code;

/// <summary>What the user answered during one run (docs/design/review-fixes.md §8). A "no" holds for that host, for exactly
/// that command and for exactly that edit: a model that asks again hears it, and the user is not asked twice. Any message
/// from the user, or an answer to a question, clears it. A run's helpers use the same memory.</summary>
internal sealed class CodeRunAnswers
{
    readonly ConcurrentDictionary<string, bool> answers = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, bool> declined = new(StringComparer.Ordinal);

    // A question with named answers, or without a subject, is asked every time.
    static string? Key(CodeApproval request) =>
        request.Choices.Count > 0 || request.RuleSubject.Length == 0 ? null : request.Tool + "\n" + request.RuleSubject + "\n" + request.Exact;

    /// <summary>The answer this exact question already has, or null when the user has to be asked.</summary>
    public bool? Given(CodeApproval request) => Key(request) is { } key && answers.TryGetValue(key, out bool known) ? known : null;
    public void Keep(CodeApproval request, bool answer) { if (Key(request) is { } key) answers[key] = answer; }

    /// <summary>The user said no to this very call.</summary>
    public void Decline(CodeAction action) => declined[CodeEngine.OperationKey(action)] = true;
    public bool Declined(CodeAction action) => !declined.IsEmpty && declined.ContainsKey(CodeEngine.OperationKey(action));

    public void Clear() { answers.Clear(); declined.Clear(); }
}
