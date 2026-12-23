using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>docs/design/harness-parity.md §14: what `mason exec` shares with interactive mason — the model it uses when
/// --endpoint and --model are left out, the prompt from an argument or stdin, and the checks on -i and --output-schema.</summary>
internal sealed partial class Interactive
{
    public const string ExecUsage = """
        mason exec [PROMPT | --prompt TEXT | stdin] [--workspace PATH] [--endpoint URL --model ID] [--plan | --edits | --auto]
                   [--output-schema FILE] [-o FILE] [-i IMAGE]... [--profile PATH] [--resume SESSION_ID] [--max-steps N]
                   [--reasoning auto|off|low|medium|high] [--trust]
          exec runs at Plan (it only reads) unless you pass --edits (it edits files; commands are declined) or --auto, which
          runs it at Auto: it edits files, and runs the commands this project's saved rules allow. Nothing is ever asked: an
          approval it would need is reported and declined. Without --endpoint and --model it uses the model interactive mason uses: the first saved
          connection that is answering. The prompt is the first plain argument, --prompt, --prompt-file PATH, or stdin.
          --output-schema FILE asks for a final answer that is JSON following the schema; -o FILE writes the final message to
          a file; -i attaches an image. Each exec keeps its own journal, or the one in --profile.
          exec has no step limit unless Step limit is set; --max-steps N (1 to 500) sets one for this run.
          In a folder you don't trust yet, exec leaves out the project's workflows, hooks and imports, and says so on stderr
          and as leftOut in run.checks. Open the folder in mason once, or add --trust.
        """;

    public static string ExecReasoning(IReadOnlyDictionary<string, string> values)
    {
        var level = values.GetValueOrDefault("reasoning", CodeThinking.Auto);
        return CodeThinking.Valid(level) ? CodeThinking.Normalize(level) : throw new ArgumentException("Choose auto, off, low, medium or high for --reasoning.");
    }

    /// <summary>harness-like-codex-claude.md §1: --max-steps N for this run, else the saved step limit, else none.</summary>
    public static int? ExecSteps(IReadOnlyDictionary<string, string> values, string host) =>
        values.TryGetValue("max-steps", out var given)
            ? CodeStepLimit.Parse(given) ?? throw new ArgumentException($"--max-steps takes a number from {CodeStepLimit.Min} to {CodeStepLimit.Max}.")
            : CodeStepLimit.ForRun(host);

    /// <summary>The connection interactive mason would pick for a new session: the first saved one that is answering, with its key.</summary>
    public static async Task<(AiEndpointProfile Profile, string Key)?> ExecModel(string host)
    {
        var path = Path.Combine(host, "ai-connections.json");
        List<AiEndpointProfile> saved;
        try { saved = File.Exists(path) ? (JsonSerializer.Deserialize<List<AiEndpointProfile>>(File.ReadAllText(path)) ?? []).Where(p => p.ForChat && p.Model.Length > 0 && p.Endpoint.Length > 0).ToList() : []; }
        catch (Exception e) when (e is JsonException or IOException) { saved = []; }
        foreach (var candidate in saved)
        {
            string secret;
            try { secret = Secret(candidate); } catch (System.Security.Cryptography.CryptographicException) { continue; }
            if (await Serves(candidate, secret)) return (candidate, secret);
        }
        return null;
    }

    /// <summary>The prompt: --prompt-file, --prompt, the first plain argument, or stdin (also when the argument is "-").</summary>
    public static string ExecPrompt(IReadOnlyDictionary<string, string> values, string? positional, Func<string>? stdin = null)
    {
        string prompt = "";
        if (values.TryGetValue("prompt-file", out var file)) prompt = File.ReadAllText(file);
        else if (values.TryGetValue("prompt", out var given)) prompt = given;
        else if (positional is { } typed && typed != "-") prompt = typed;
        else if (positional == "-" || Console.IsInputRedirected) prompt = (stdin ?? (() => Console.In.ReadToEnd()))();
        if (string.IsNullOrWhiteSpace(prompt)) throw new ArgumentException("Give a prompt: mason exec \"what to do\", --prompt, --prompt-file or stdin.");
        return prompt;
    }

    /// <summary>The images given with -i: each must be an image Mason can read.</summary>
    public static string[] ExecImages(IEnumerable<string> images) => images.Select(image =>
    {
        var full = Path.GetFullPath(image);
        if (!File.Exists(full) || Path.GetExtension(full).ToLowerInvariant() is not (".png" or ".jpg" or ".jpeg" or ".gif" or ".webp"))
            throw new ArgumentException(image + " is not an image Mason can read (png, jpg, gif or webp).");
        return full;
    }).ToArray();

    /// <summary>The schema from --output-schema, and the words added to the prompt.</summary>
    public static (JsonElement Schema, string Request) ExecSchema(string file, string prompt)
    {
        JsonElement schema;
        try { using var document = JsonDocument.Parse(File.ReadAllText(file)); schema = document.RootElement.Clone(); }
        catch (Exception e) when (e is JsonException or IOException) { throw new ArgumentException("The output schema is not a JSON object."); }
        if (schema.ValueKind != JsonValueKind.Object) throw new ArgumentException("The output schema is not a JSON object.");
        return (schema, prompt + "\n\nEnd with a final answer that is only a JSON value following this JSON Schema, with no other text:\n" + JsonSerializer.Serialize(schema, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Whether an answer follows the schema: the JSON value, or the problems.</summary>
    public static (JsonElement? Output, List<string> Problems) ExecJudge(string answer, JsonElement schema)
    {
        var output = CodeJsonSchema.ParseAnswer(answer);
        return output is { } value ? (value, CodeJsonSchema.Problems(value, schema)) : (null, ["the final answer is not JSON"]);
    }
}
