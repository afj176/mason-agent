namespace Mason.Code;

/// <summary>What a model that looked at a page said. Verdict is yes, no or unsure.</summary>
public sealed record CodeVisualVerdict(string Verdict, string Reason, string Missing);

/// <summary>A model that can look at a picture of a page and answer a question about it.</summary>
public interface ICodeVisualJudge
{
    /// <summary>The model in use when its server declares image input, or null when it can't read images.</summary>
    Task<string?> VisualJudge(CancellationToken ct);
    Task<CodeVisualVerdict> JudgePage(string request, DesktopFrame frame, CancellationToken ct);
}

public static class CodeVisualCheck
{
    public const string System = "You check a web page against a request. Reply with JSON only.";
    /// <summary>The text that goes with the picture.</summary>
    public static string Prompt(string request) =>
        "Request:\n" + request.Trim() +
        "\n\nThe picture is the page at 1280 px wide. Does the page match the request? Reply {\"verdict\":\"yes|no|unsure\",\"reason\":\"at most 300 characters\",\"missing\":\"at most 300 characters\"}.";
    public static CodeVisualVerdict Normalize(CodeVisualVerdict? verdict)
    {
        if (verdict == null) throw new InvalidDataException("The visual check returned nothing.");
        var v = (verdict.Verdict ?? "").Trim().ToLowerInvariant();
        if (v is not ("yes" or "no" or "unsure")) throw new InvalidDataException("The visual check returned an unknown verdict.");
        static string Clip(string? s) => (s ?? "").Trim() is var t && t.Length > 300 ? t[..300] : (s ?? "").Trim();
        return new(v, Clip(verdict.Reason), Clip(verdict.Missing));
    }
}
