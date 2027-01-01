using System.Text.Json;

namespace Mason.Code;

/// <summary>small-model-harness.md §6: a compaction is one muted line in the thread, "Context compacted · 26K → 14K",
/// not a "Mason caught" entry. run-fixes.md §3: clearing old tool results alone is its own line. review-fixes.md §4: so is
/// what was left out of a run in a folder that isn't trusted, §1 saved rules that can't be read, and §7 a summary that did
/// not come.</summary>
public static class CodeCompactionLine
{
    public const string Label = "Context compacted";
    /// <summary>The activity and the line when clearing old tool results made enough room, with no summary call.</summary>
    public const string ClearedTool = "context_cleared", Cleared = "Cleared old tool results to make room";
    /// <summary>The line when leaving out the oldest thinking was enough (agent-loop.md §16).</summary>
    public const string ThinkingTool = "thinking_cleared", ThinkingCleared = "Cleared old thinking to make room";
    /// <summary>The line when no summary came and the run went on with the whole conversation.</summary>
    public const string NotShortened = "No summary came from the model, so nothing was shortened";

    /// <summary>The line for a finished compaction or clearing activity, or null for any other activity.</summary>
    public static string? For(CodeActivity activity)
    {
        if (activity.Tool == CodeTrust.LeftOutTool) return CodeTrust.LeftOut;
        if (activity.Tool == CodeApprovalRules.UnreadTool) return activity.Result;
        if (activity.Tool == ClearedTool) return activity.State == "Completed" ? Cleared : null;
        if (activity.Tool == ThinkingTool) return activity.State == "Completed" ? ThinkingCleared : null;
        if (activity.Tool == "context_compaction" && activity.State == "Skipped") return NotShortened;
        if (activity.Tool != "context_compaction" || activity.State != "Completed") return null;
        try
        {
            using var json = JsonDocument.Parse(activity.Result.Length == 0 ? "{}" : activity.Result);
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("BeforeTokens", out var before) && root.TryGetProperty("AfterTokens", out var after)
                // BeforeTokens is null when the prompt was not measured first, and TryGetInt64 throws on anything but a number.
                && before.ValueKind == JsonValueKind.Number && after.ValueKind == JsonValueKind.Number
                && before.TryGetInt64(out long b) && after.TryGetInt64(out long a) && b > 0 && a > 0)
                return Label + " · " + ModelDeclaration.Tokens(b).ToLowerInvariant() + " → " + ModelDeclaration.Tokens(a).ToLowerInvariant();
        }
        catch (JsonException) { }
        return Label;
    }
}
