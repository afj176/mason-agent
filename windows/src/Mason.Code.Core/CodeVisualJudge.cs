namespace Mason.Code;

/// <summary>What a model that looked at a page said. Verdict is yes, no or unsure.</summary>
public sealed record CodeVisualVerdict(string Verdict, string Reason, string Missing);

/// <summary>A model that can look at a rendered page and say whether it matches the request (A8 visual judgement).</summary>
public interface ICodeVisualJudge
{
    /// <summary>The model that would look: the visual role model when one is set and reads images, otherwise the coding
    /// model when its server declares image input; null when no model reads images.</summary>
    Task<string?> VisualJudge(CancellationToken ct);
    Task<CodeVisualVerdict> JudgePage(string request, IReadOnlyList<string> unverified, DesktopFrame frame, CancellationToken ct);
}

public static class CodeVisualCheck
{
    public const string Tool = "visual_check";
    public const string NoJudge = "No model that reads images is set, so the page was not looked at.";
    public const string System = "You check a web page against a request. Reply with JSON only.";
    /// <summary>The text that goes with the picture.</summary>
    public static string Prompt(string request, IReadOnlyList<string> unverified) =>
        "Request:\n" + request.Trim() + "\n\nRequirements still marked unverified:\n" + (unverified.Count == 0 ? "(none)" : string.Join("\n", unverified.Select(u => "- " + u))) +
        "\n\nThe picture is the page at 1280 px wide. Does the page match the request? Reply {\"verdict\":\"yes|no|unsure\",\"reason\":\"at most 300 characters\",\"missing\":\"at most 300 characters\"}.";
    /// <summary>The words the coding model hears when the judge says no.</summary>
    public static string HandBack(CodeVisualVerdict verdict) =>
        "A model that looked at the page says it does not match yet: " + verdict.Reason.Trim() + " Missing: " + (verdict.Missing.Trim().Length == 0 ? "not stated" : verdict.Missing.Trim());
    public static CodeVisualVerdict Normalize(CodeVisualVerdict? verdict)
    {
        if (verdict == null) throw new InvalidDataException("The visual check returned nothing.");
        var v = (verdict.Verdict ?? "").Trim().ToLowerInvariant();
        if (v is not ("yes" or "no" or "unsure")) throw new InvalidDataException("The visual check returned an unknown verdict.");
        static string Clip(string? s) => (s ?? "").Trim() is var t && t.Length > 300 ? t[..300] : (s ?? "").Trim();
        return new(v, Clip(verdict.Reason), Clip(verdict.Missing));
    }
}
