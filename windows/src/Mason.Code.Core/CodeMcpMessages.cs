using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>What goes back and forth with an MCP server, whichever way it is reached (docs/design/review-fixes.md §20):
/// replies to Mason's requests, and between them the server's own requests and notifications.</summary>
internal static class CodeMcpMessages
{
    /// <summary>The most one message may hold. A server may send any number of them.</summary>
    internal const int Limit = 1024 * 1024;
    /// <summary>The newest version Mason offers, then the older ones it goes on with when a server answers with one.
    /// 2026-07-28 is not among them: it has no initialize, and servers that speak it still answer the older handshake.</summary>
    internal static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    internal static string Text(string method, object parameters, int? id)
    {
        var message = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters };
        if (id is int number) message["id"] = number;
        return JsonSerializer.Serialize(message);
    }

    /// <summary>The messages in a piece of text: one, or several in an array (2025-03-26). Text that is no message, such as
    /// a line a server printed for people, gives none.</summary>
    internal static List<JsonElement> Read(string text)
    {
        try
        {
            using var parsed = JsonDocument.Parse(text);
            var root = parsed.RootElement;
            if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.Object).Select(m => m.Clone()).ToList();
            return root.ValueKind == JsonValueKind.Object ? [root.Clone()] : [];
        }
        catch (JsonException) { return []; }
    }

    /// <summary>Whether the message answers this request of Mason's. A request of the server's may carry the same number, so
    /// a message with a method never does.</summary>
    internal static bool Answers(JsonElement message, int id) =>
        !message.TryGetProperty("method", out _) && message.TryGetProperty("id", out var given) && given.ValueKind == JsonValueKind.Number && given.TryGetInt32(out var number) && number == id;

    /// <summary>What an answer holds. An error the server answered with is thrown: it is about this one request.</summary>
    internal static JsonElement Result(JsonElement answer, string server)
    {
        if (answer.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) throw new CodeMcpErrorException(server, error);
        return answer.TryGetProperty("result", out var result) ? result : throw new InvalidDataException(server + " sent an answer without a result.");
    }

    /// <summary>What Mason says to a request of the server's own: it is still there (ping), and it offers nothing else.
    /// Null for a notification.</summary>
    internal static string? Reply(JsonElement message)
    {
        if (!message.TryGetProperty("method", out var method) || !message.TryGetProperty("id", out var id) || id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)) return null;
        return method.ValueKind == JsonValueKind.String && method.GetString() == "ping"
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = new { } })
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Mason does not offer this." } });
    }

    /// <summary>Whether a message that was cut at the limit is an answer, from its beginning.</summary>
    internal static bool StartsAnswer(string beginning)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(beginning), isFinalBlock: false, default);
        try
        {
            while (reader.Read())
                if (reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("method")) return false;
                    if (reader.ValueTextEquals("result") || reader.ValueTextEquals("error")) return true;
                }
        }
        catch (JsonException) { return false; }
        return true;
    }

    internal static InvalidDataException TooLarge(string server) => new("The reply from " + server + " is larger than 1 MiB.");

    /// <summary>Agrees on a version with a server that has just been reached. <paramref name="agreed"/> hears it before
    /// anything else is sent.</summary>
    internal static async Task Greet(Func<string, object, int?, Task<JsonElement>> send, Action<string>? agreed = null)
    {
        var offer = Versions[0];
        while (true)
        {
            string said;
            try
            {
                var hello = await send("initialize", new { protocolVersion = offer, capabilities = new { }, clientInfo = new { name = "Mason Agent", version = "2.0" } }, 1);
                said = hello.ValueKind == JsonValueKind.Object && hello.TryGetProperty("protocolVersion", out var version) && version.ValueKind == JsonValueKind.String ? version.GetString()! : "";
            }
            catch (CodeMcpErrorException refused) when (refused.Versions.Where(v => v != offer).ToArray() is { Length: > 0 } others)
            {
                // Some servers refuse instead of answering with the version they know.
                if (offer == Versions[0] && Versions.FirstOrDefault(others.Contains) is { } known) { offer = known; continue; }
                said = string.Join(", ", others);
            }
            if (!Versions.Contains(said)) throw new InvalidDataException("This server speaks a version of MCP that Mason doesn't know" + (said.Length == 0 ? "" : " (" + said + ")") + ".");
            agreed?.Invoke(said);
            await send("notifications/initialized", new { }, null);
            return;
        }
    }
}

/// <summary>A server answered one request with an error. The server goes on.</summary>
internal sealed partial class CodeMcpErrorException(string server, JsonElement error) : InvalidOperationException(Words(server, error))
{
    [GeneratedRegex(@"\b20\d\d-\d\d-\d\d\b")] private static partial Regex Version();
    static string Words(string server, JsonElement error) =>
        Said(error) is { Length: > 0 } message ? server + " answered with an error: " + message : server + " answered with an error.";
    static string Said(JsonElement error) => error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String ? message.GetString()!.Trim()
        : error.ValueKind == JsonValueKind.String ? error.GetString()!.Trim() : "";
    static string About(JsonElement error) => Said(error) is var said && (said.Contains("version", StringComparison.OrdinalIgnoreCase) || said.Contains("protocol", StringComparison.OrdinalIgnoreCase)) ? said : "";
    /// <summary>The versions of MCP the error names: the list it carries, or else what its words about versions say.</summary>
    internal string[] Versions { get; } = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("supported", out var supported) && supported.ValueKind == JsonValueKind.Array
        ? supported.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray()
        : Version().Matches(About(error)).Select(m => m.Value).Distinct().ToArray();
}

/// <summary>Cuts what a server writes into lines. It is given the bytes as they come: a StreamReader that got a full buffer
/// waits for more before it hands any of it over, also when the answer is already complete. A line longer than one message
/// may be is handed over cut at the limit, and the rest of it is passed over.</summary>
internal sealed class CodeMcpLines
{
    /// <summary>The most bytes to read, and to add, at once.</summary>
    internal const int Piece = 8192;
    readonly StringBuilder line = new();
    readonly Decoder decoder = Encoding.UTF8.GetDecoder();
    readonly char[] text = new char[Encoding.UTF8.GetMaxCharCount(Piece)];
    bool begun, cut;
    internal List<(string Text, bool Cut)> Add(ReadOnlySpan<byte> bytes)
    {
        var whole = new List<(string, bool)>();
        int count = decoder.GetChars(bytes, text, flush: false);
        // A mark of the encoding at the very beginning is no text.
        int first = !begun && count > 0 && text[0] == '\uFEFF' ? 1 : 0;
        begun |= count > 0;
        for (int from = first; from < count;)
        {
            int end = Array.IndexOf(text, '\n', from, count - from);
            int length = (end < 0 ? count : end) - from, room = CodeMcpMessages.Limit - line.Length;
            cut |= length > room;
            line.Append(text, from, Math.Min(length, room));
            if (end < 0) break;
            whole.Add(Rest());
            from = end + 1;
        }
        return whole;
    }
    /// <summary>What came after the last line break.</summary>
    internal (string Text, bool Cut) Rest()
    {
        var found = (line.ToString().TrimEnd('\r'), cut);
        line.Clear(); cut = false;
        return found;
    }
}
