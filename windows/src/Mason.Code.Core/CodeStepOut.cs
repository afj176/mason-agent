using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mason.Code;

/// <summary>
/// Stepping out of the Auto sandbox for one command, the way Codex asks to run a command with escalated permissions.
/// run_command and run_shell take two optional fields together: outside_sandbox (true) and reason. In Auto the user is
/// asked first; if they allow it, that one command runs with their account, network and environment, like a reviewed
/// command at the other access levels. A saved project rule for the command answers the same way it does there. Outside
/// Auto every command is already reviewed and runs outside the sandbox, so the fields change nothing.
/// </summary>
public static class CodeStepOut
{
    public const int ReasonLimit = 300;
    public const string Title = "Run outside the sandbox?";

    /// <summary>Added to a sandboxed command's failure, so the model knows the way out exists and when to use it.</summary>
    public const string Hint = "This ran inside the Auto sandbox: commands have no internet unless the session's internet setting asks, " +
        "and only some programs are admitted. If the sandbox caused this failure (a package restore or download, a compiler or tool the sandbox refused, " +
        "a COM or registry error), run the same command again with outside_sandbox true and a short reason; the user is asked first. " +
        "Do not use it for failures in the project's own code.";

    /// <summary>What the tool guide says about the two fields.</summary>
    public const string Fields = " In Auto, add outside_sandbox: true with a short reason to ask the user to run this one command outside the sandbox, " +
        "only when the sandbox reported that it blocked a step the request needs (a package restore, a write outside the project). Leave both out otherwise.";

    /// <summary>Whether the two fields ask to step out. They must come together, with a nonblank reason; a reason is never refused
    /// for its length (agent-loop.md §6).</summary>
    public static bool Wanted(JsonElement arguments, CodePermission permission)
    {
        if (!arguments.TryGetProperty("outside_sandbox", out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException("outside_sandbox must be true or false, together with reason.");
        if (!arguments.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.String)
            throw new ArgumentException("reason must be a short sentence, together with outside_sandbox.");
        bool wanted = flag.ValueKind == JsonValueKind.True;
        if (wanted && string.IsNullOrWhiteSpace(reason.GetString()))
            throw new ArgumentException("outside_sandbox needs a nonblank reason saying what the sandbox blocks.");
        return wanted && permission == CodePermission.Auto;
    }

    /// <summary>The approval's detail: the model's reason, then what allowing it means.</summary>
    public static string Detail(string reason, string directory, TimeSpan? limit = null) =>
        "Why: " + reason.Trim() + "\n\nWorking directory: " + directory +
        "\n\nThis one command runs outside the Auto sandbox, with your Windows account, internet and environment, like a reviewed command. " +
        "Later commands go back into the sandbox. Deadline: " + Deadline(limit ?? TimeSpan.FromSeconds(CodeCommand.DefaultTimeoutSeconds)) + ". Interactive input is unavailable.";

    /// <summary>A command's real time limit in words, for its approval (agent-loop.md §14).</summary>
    public static string Deadline(TimeSpan limit) =>
        limit.TotalSeconds >= 60 && limit.TotalSeconds % 60 == 0 ? $"{(int)limit.TotalMinutes} minute{(limit.TotalMinutes == 1 ? "" : "s")}" : $"{(int)Math.Round(limit.TotalSeconds)} seconds";

    /// <summary>The activity's receipt after the user's answer, so the step says it ran outside the sandbox.</summary>
    public static string Receipt(string authorization) => "Outside the sandbox · " + authorization;

    /// <summary>The command result with the hint added as its own field, so the JSON stays valid.</summary>
    public static string WithHint(string result)
    {
        try
        {
            if (JsonNode.Parse(result) is JsonObject node) { node["sandbox"] = Hint; return node.ToJsonString(); }
        }
        catch (JsonException) { }
        return result + "\n" + Hint;
    }
}
