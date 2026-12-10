using System.Text.Json;

namespace Mason.Code;

/// <summary>small-model-harness.md §6: a compaction is one muted line in the thread, "Context compacted · 26K → 14K",
/// not a "Mason caught" entry.</summary>
public static class CodeCompactionLine
{
    public const string Label = "Context compacted";

    /// <summary>The line for a finished compaction activity, or null for any other activity.</summary>
    public static string? For(CodeActivity activity)
    {
        if (activity.Tool != "context_compaction" || activity.State != "Completed") return null;
        try
        {
            using var json = JsonDocument.Parse(activity.Result.Length == 0 ? "{}" : activity.Result);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("BeforeTokens", out var before) && root.TryGetProperty("AfterTokens", out var after)
                && before.TryGetInt64(out long b) && after.TryGetInt64(out long a) && b > 0 && a > 0)
                return Label + " · " + ModelDeclaration.Tokens(b).ToLowerInvariant() + " → " + ModelDeclaration.Tokens(a).ToLowerInvariant();
        }
        catch (JsonException) { }
        return Label;
    }
}
