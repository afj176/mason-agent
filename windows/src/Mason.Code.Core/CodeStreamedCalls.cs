using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// The tool calls of one streamed reply, put together from their pieces (docs/design/review-fixes.md §7). Most servers
/// number the calls. Some give every call the same number or none at all, some a new id with every piece, some no id, and
/// all of that can still be read.
/// </summary>
public sealed class CodeStreamedCalls
{
    /// <summary>The most calls of one reply that run.</summary>
    public const int Most = 32;

    sealed class Call { public int? Number; public string Id = "", Name = ""; public readonly StringBuilder Arguments = new(); }
    readonly List<Call> calls = [];
    Call? watched; CodeReplyRepeats repeats = new(written: true);

    /// <summary>How many characters the arguments of all calls have so far.</summary>
    public int Arguments { get; private set; }
    /// <summary>What is being written goes round in circles (docs/design/repeating-replies.md §1): the arguments of one call,
    /// or the same call again and again.</summary>
    public bool Repeats { get; private set; }

    /// <summary>Takes one piece. Returns the name of the call when it is new, and the arguments the piece brought.</summary>
    public (string? Name, string Arguments) Add(JsonElement piece)
    {
        if (piece.ValueKind != JsonValueKind.Object) return (null, "");
        int? number = piece.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out int given) ? given : null;
        string id = Text(piece, "id"), name = "", arguments = "";
        if (piece.TryGetProperty("function", out var function) && function.ValueKind == JsonValueKind.Object)
        {
            name = Text(function, "name");
            // Some servers send the arguments as an object instead of its text.
            arguments = function.TryGetProperty("arguments", out var written) && written.ValueKind == JsonValueKind.Object ? written.GetRawText() : Text(function, "arguments");
        }
        var call = number == null ? calls.LastOrDefault() : calls.LastOrDefault(c => c.Number == number);
        if (call == null || !Continues(call)) { Finished(); calls.Add(call = new() { Number = number }); }
        bool begins = call.Name.Length == 0 && name.Length > 0;
        if (call.Id.Length == 0) call.Id = id;
        if (name != call.Name) call.Name += name;
        call.Arguments.Append(arguments); Arguments += arguments.Length;
        if (call != watched) { watched = call; repeats = new(written: true); }
        Repeats |= repeats.Add(arguments);
        return (begins ? name : null, arguments);

        // A piece without a name carries on with the call, whatever id it has. A name begins a new one, unless it is said
        // again with every piece or comes in pieces itself.
        bool Continues(Call known)
        {
            if (name.Length == 0 || known.Name.Length == 0) return true;
            if (id.Length > 0 && known.Id.Length > 0) return id == known.Id;
            if (number == null || name != known.Name && known.Arguments.Length > 0) return false;
            // Both whole: the same tool twice.
            return !arguments.AsSpan().TrimStart().StartsWith('{') || !CodeWrittenJson.Parses(known.Arguments.ToString());
        }
    }

    /// <summary>Nothing more comes for the last call: another one begins, or the reply is over.</summary>
    public void Finished()
    {
        if (calls.LastOrDefault() is not { Name.Length: > 0 } last) return;
        Repeats |= calls.Count(c => c.Name == last.Name && c.Arguments.Equals(last.Arguments)) >= CodeReplyRepeats.SameCalls;
    }

    /// <summary>The calls of the whole reply: those with a name, up to the most that run. One without an id gets one.
    /// Last: nothing came after it, so a reply that was cut off stopped inside it.</summary>
    public IReadOnlyList<(string Id, string Name, string Arguments, bool Last)> Read() =>
        calls.Where(c => !string.IsNullOrWhiteSpace(c.Name)).Take(Most).Select((c, i) =>
            (string.IsNullOrWhiteSpace(c.Id) || c.Id.Length > 128 ? "call_" + (i + 1) : c.Id, c.Name.Length > 64 ? c.Name[..64] : c.Name, c.Arguments.ToString(), c == calls[^1])).ToArray();

    static string Text(JsonElement value, string field) => value.TryGetProperty(field, out var found) && found.ValueKind == JsonValueKind.String ? found.GetString()! : "";
}
