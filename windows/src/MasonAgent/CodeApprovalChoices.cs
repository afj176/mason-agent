using Mason.Code;

namespace Mason;

/// <summary>
/// Approvals that offer named choices instead of allow/decline, such as the sandbox question (docs/design/harness-speed.md
/// §6): "This needs the internet" with Run outside the sandbox · Allow internet for this project · Keep blocked. The app's
/// approval card and the CLI's prompt render the choices in order, the first one accented.
/// <para>Engine shape read here (additive on <see cref="CodeApproval"/>):
/// <c>string? Title { get; init; }</c> the heading; <c>IReadOnlyList&lt;string&gt; Choices { get; init; }</c> the labels, the
/// last one being the "keep it as it is" answer; <c>int Chosen { get; set; }</c> the 0-based pick, set by the surface before
/// the approval returns. The approval returns true for any pick but the last and false for the last or a dismissal, so an
/// engine reading only the bool still gets "run it" or "keep blocked".</para>
/// The properties are looked up by name until the engine change lands; once it has, these become direct property reads.
/// </summary>
public static class CodeApprovalChoices
{
    static readonly System.Reflection.PropertyInfo? ChoicesProperty = typeof(CodeApproval).GetProperty("Choices"), TitleProperty = typeof(CodeApproval).GetProperty("Title"), ChosenProperty = typeof(CodeApproval).GetProperty("Chosen");
    /// <summary>The choices to show, or empty for an ordinary allow/decline approval.</summary>
    public static string[] Of(CodeApproval request) => ChoicesProperty?.GetValue(request) is IEnumerable<string> choices ? choices.Where(c => !string.IsNullOrWhiteSpace(c)).ToArray() : [];
    /// <summary>The heading the engine gave ("This needs the internet", "This was blocked by the sandbox"), or null.</summary>
    public static string? Title(CodeApproval request) => TitleProperty?.GetValue(request) as string is { Length: > 0 } title ? title : null;
    /// <summary>Records the pick and returns what the approval answers: true for any choice but the last.</summary>
    public static bool Choose(CodeApproval request, int index, int count)
    {
        if (ChosenProperty is { CanWrite: true } chosen && chosen.PropertyType == typeof(int)) chosen.SetValue(request, index);
        return index >= 0 && index < count - 1;
    }
}
