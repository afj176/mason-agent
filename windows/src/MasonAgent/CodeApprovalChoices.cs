using Mason.Code;

namespace Mason;

/// <summary>
/// Approvals that offer named choices instead of allow/decline, such as the sandbox question (docs/design/harness-speed.md
/// §6): "This needs the internet" with Run outside the sandbox · Allow internet for this project · Keep blocked. A sandbox
/// block that is not about the network offers two: Run outside the sandbox · Keep blocked. The app's approval card and the
/// CLI's prompt render the choices in order, the first one accented.
/// <para>The engine's <see cref="CodeApproval.Choices"/> are the labels, the last one being the "keep it as it is" answer;
/// <see cref="CodeApproval.Chosen"/> is the 0-based pick, set by the surface before the approval returns. The approval returns
/// true for any pick but the last and false for the last or a dismissal.</para>
/// </summary>
public static class CodeApprovalChoices
{
    /// <summary>The choices to show, or empty for an ordinary allow/decline approval.</summary>
    public static string[] Of(CodeApproval request) => request.Choices.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray();
    /// <summary>The heading the engine gave ("This needs the internet", "This was blocked by the sandbox"), or null.</summary>
    public static string? Title(CodeApproval request) => request.Title is { Length: > 0 } title ? title : null;
    /// <summary>Records the pick and returns what the approval answers: true for any choice but the last.</summary>
    public static bool Choose(CodeApproval request, int index, int count)
    {
        request.Chosen = index;
        return index >= 0 && index < count - 1;
    }
}
