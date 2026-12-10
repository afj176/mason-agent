using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// One step of the plan the model keeps with update_plan (docs/design/harness-parity.md §10), the same schema as Linux and
/// macOS: {step, status} with status pending, in_progress or completed. The session keeps the latest list, so it survives
/// compaction and Continue; the app shows it on the run line and `mason` prints it.
/// </summary>
public sealed record CodePlanStep(string Step, string Status)
{
    public const string Tool = "update_plan";
    public static readonly string[] Statuses = ["pending", "in_progress", "completed"];
    public const string Description = "Keep a short plan of the request's steps and their status. Send the whole list each time; at most one step is in_progress. The user sees it live.";
    /// <summary>[ ] pending, [~] in progress, [x] completed, as Linux and macOS show it.</summary>
    public string Mark => Status == "completed" ? "[x]" : Status == "in_progress" ? "[~]" : "[ ]";
    public static string Text(IEnumerable<CodePlanStep> steps) => string.Join("\n", steps.Select(s => s.Mark + " " + s.Step));
    /// <summary>The step in progress, or null.</summary>
    public static string? Current(IEnumerable<CodePlanStep>? steps) => steps?.FirstOrDefault(s => s.Status == "in_progress")?.Step;

    /// <summary>The steps from update_plan's arguments. "done" and "in progress" are read as completed and in_progress.</summary>
    public static List<CodePlanStep> Parse(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Array || plan.GetArrayLength() is < 1 or > 30)
            throw new ArgumentException("update_plan needs plan: 1 to 30 steps, each {step, status}.");
        foreach (var field in arguments.EnumerateObject())
            if (field.Name is not ("plan" or "explanation")) throw new ArgumentException("update_plan takes plan and an optional explanation.");
        var steps = new List<CodePlanStep>();
        foreach (var item in plan.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("step", out var text) || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()))
                throw new ArgumentException("Each plan step needs step (text) and status.");
            var status = item.TryGetProperty("status", out var given) && given.ValueKind == JsonValueKind.String ? given.GetString()!.Trim().ToLowerInvariant() : "pending";
            if (status is "in progress" or "in-progress") status = "in_progress";
            if (status == "done") status = "completed";
            if (!Statuses.Contains(status)) throw new ArgumentException("A step's status is pending, in_progress or completed.");
            var step = text.GetString()!.Trim();
            steps.Add(new(step.Length > 200 ? step[..200] : step, status));
        }
        if (steps.Count(s => s.Status == "in_progress") > 1) throw new ArgumentException("At most one step is in_progress at a time.");
        return steps;
    }
}
