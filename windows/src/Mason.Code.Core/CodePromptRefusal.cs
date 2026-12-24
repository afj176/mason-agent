using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>What a model server said when it turned a prompt down as longer than its context, as far as it named the sizes
/// (docs/design/review-fixes.md §9). Mason shortens the conversation with them and asks once more.</summary>
/// <param name="Prompt">The tokens the server counted.</param>
/// <param name="Window">The tokens its context holds.</param>
public sealed record CodePromptRefusal(int? Prompt, int? Window)
{
    /// <summary>How an error that came inside a reply already begun starts.</summary>
    public const string Reported = "The model server reported: ";

    /// <summary>Reads such an answer; null for any other error. llama.cpp names both sizes, most others say them in words.</summary>
    public static CodePromptRefusal? Of(Exception error)
    {
        // Most servers answer with an error of HTTP; some start the reply and say it there.
        var answer = error switch
        {
            CodeModelHttpException { StatusCode: { } status } http when (int)status >= 400 && (int)status != 429 => http.Answer.Length > 0 ? http.Answer : http.Message,
            InvalidDataException when error.Message.StartsWith(Reported, StringComparison.Ordinal) => error.Message,
            _ => ""
        };
        var said = answer.ToLowerInvariant();
        bool Says(params string[] words) => words.Any(w => said.Contains(w, StringComparison.Ordinal));
        if (!Says("context", "maximum model length", "maximum allowed length", "max_seq_len") ||
            !Says("exceed", "maximum", "overflow", "too long", "too large", "longer than", "greater than", "length of only")) return null;

        int? prompt = null, window = null;
        try
        {
            using var json = JsonDocument.Parse(answer); var fields = json.RootElement;
            if (fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty("error", out var inner) && inner.ValueKind == JsonValueKind.Object) fields = inner;
            prompt = Field(fields, "n_prompt_tokens"); window = Field(fields, "n_ctx");
        }
        catch (JsonException) { /* an answer in words */ }
        window ??= Size(Regex.Match(said, "(?:context (?:size|length|window)|model length|allowed length|max_seq_len)[^0-9]{0,40}([0-9][0-9,]{0,14})", RegexOptions.CultureInvariant));
        if (window < 256) window = null;
        // The prompt is the largest number of tokens the server names beside its context's.
        if (prompt == null && window != null)
            prompt = Regex.Matches(said, "([0-9][0-9,]{0,14}) (?:input |prompt )?tokens", RegexOptions.CultureInvariant).Select(Size).Where(size => size > window).Max();
        return new(prompt, window);
    }
    static int? Field(JsonElement fields, string name) =>
        fields.ValueKind == JsonValueKind.Object && fields.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int size) && size > 0 ? size : null;
    /// <summary>A size as servers write it: "65536" or "65,536".</summary>
    static int? Size(Match match) => match.Success && int.TryParse(match.Groups[1].Value.Replace(",", ""), NumberStyles.None, CultureInfo.InvariantCulture, out int size) ? size : null;
}
