using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>The environment variables a server program gets (docs/design/review-fixes.md §20). ${NAME} and ${NAME:-default}
/// stay as written in a registration and are read from Mason's own environment when the server is used, so a key that
/// lives in the environment is never copied. Values are kept in mcp-servers.json, as headers are.</summary>
public static partial class CodeMcpEnvironment
{
    /// <summary>A line break in a value, in a form that takes one variable a line.</summary>
    const char LineBreak = '␤';
    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)(:-([^}]*))?\}")] private static partial Regex Reference();
    /// <summary>Where a reference is read; checks replace it.</summary>
    public static Func<string, string?> Lookup { get; set; } = Environment.GetEnvironmentVariable;

    /// <summary>The variables a text names as ${NAME}, each once.</summary>
    public static string[] References(string text) => Reference().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>The text with its references filled in. An empty variable counts as missing when there is a default.</summary>
    internal static string Resolve(string text, string server) => Reference().Replace(text, m =>
        Lookup(m.Groups[1].Value) is { } value && (value.Length > 0 || !m.Groups[2].Success) ? value
        : m.Groups[2].Success ? m.Groups[3].Value
        : throw new InvalidDataException(server + " needs the environment variable " + m.Groups[1].Value + ", which isn't set."));

    /// <summary>The registration with every reference filled in, for connecting only: it is never shown or saved.</summary>
    internal static McpRegistration Resolved(McpRegistration server)
    {
        string Fill(string text) => Resolve(text, server.Name);
        Dictionary<string, string>? All(Dictionary<string, string>? values) => values?.ToDictionary(v => v.Key, v => Fill(v.Value), values.Comparer);
        return server with { Endpoint = Fill(server.Endpoint ?? ""), Executable = server.Executable == null ? null : Fill(server.Executable), Arguments = server.Arguments?.Select(Fill).ToArray(), Headers = All(server.Headers), Env = All(server.Env) };
    }

    /// <summary>Variables as the forms take them: one NAME=value a line. Null when there are none. Text that still says what
    /// <paramref name="existing"/> has keeps its values to the letter, spaces at their ends included.</summary>
    public static Dictionary<string, string>? Parse(string text, McpRegistration? existing = null)
    {
        if (existing != null && text.ReplaceLineEndings("\n") == Format(existing)) return existing.Env;
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\r', '\n').Select(l => l.Trim()).Where(l => l.Length > 0)) Add(variables, line);
        return variables.Count == 0 ? null : variables;
    }
    /// <summary>Takes one NAME=value into the variables.</summary>
    public static void Add(Dictionary<string, string> variables, string line)
    {
        int equals = line.IndexOf('=');
        if (equals <= 0) throw new InvalidDataException("Write each variable as NAME=value.");
        variables[line[..equals].Trim()] = line[(equals + 1)..].Trim().Replace(LineBreak, '\n');
    }
    public static string Format(McpRegistration? server) => string.Join("\n", (server?.Env ?? []).Select(v => v.Key + "=" + v.Value.ReplaceLineEndings("\n").Replace('\n', LineBreak)));

    internal static void Validate(McpRegistration server)
    {
        foreach (var (name, value) in server.Env ?? [])
        {
            if (name.Length == 0 || name.Any(c => c <= ' ' || c is '=' or '\x7f')) throw new InvalidDataException("\"" + name + "\" is not a name for an environment variable.");
            if (value == null || value.Contains('\0') || value.Length > 32000) throw new InvalidDataException("The value of " + name + " can't be used in an environment variable.");
        }
        if (server.Env is { Count: > 64 }) throw new InvalidDataException(server.Name + " has more than 64 environment variables.");
    }

    /// <summary>What tells two registrations apart by their variables, as written; empty without any, so approvals saved
    /// before servers had variables still hold.</summary>
    internal static string Key(McpRegistration server) => string.Concat((server.Env ?? []).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => "\x1e" + v.Key + "=" + v.Value));
}
