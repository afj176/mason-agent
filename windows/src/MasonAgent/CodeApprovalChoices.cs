using Mason.Code;

namespace Mason;

/// <summary>
/// Approvals that offer named choices instead of allow/decline. The app's approval card and the CLI's prompt render the
/// choices in order, the first one accented. (The Windows sandbox question, its only user, was removed on 2026-12-10;
/// the mechanism stays for any later question with choices.)
/// <para>The engine's <see cref="CodeApproval.Choices"/> are the labels, the last one being the "keep it as it is" answer;
/// <see cref="CodeApproval.Chosen"/> is the 0-based pick, set by the surface before the approval returns. The approval returns
/// true for any pick but the last and false for the last or a dismissal.</para>
/// </summary>
public static class CodeApprovalChoices
{
    /// <summary>The choices to show, or empty for an ordinary allow/decline approval.</summary>
    public static string[] Of(CodeApproval request) => request.Choices.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray();
    /// <summary>The heading the engine gave, or null.</summary>
    public static string? Title(CodeApproval request) => request.Title is { Length: > 0 } title ? title : null;
    /// <summary>Records the pick and returns what the approval answers: true for any choice but the last.</summary>
    public static bool Choose(CodeApproval request, int index, int count)
    {
        request.Chosen = index;
        return index >= 0 && index < count - 1;
    }
}
