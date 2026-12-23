using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// An open ask the session waits on (docs/design/asks.md): a question from ask_user, with its short answers when the model
/// gave them, or an access request from request_access. It is saved with the session and cleared by the next message.
/// </summary>
public sealed class CodeAsk
{
    public const string QuestionKind = "question", AccessKind = "access";
    /// <summary><see cref="QuestionKind"/> or <see cref="AccessKind"/>.</summary>
    public string Kind { get; set; } = QuestionKind;
    /// <summary>The question, or for access the reason the model gave.</summary>
    public string Text { get; set; } = "";
    /// <summary>The short answers (none for a question asked in words only).</summary>
    public string[] Options { get; set; } = [];
    /// <summary>The 1-based recommended answer, or 0 for none.</summary>
    public int Recommended { get; set; }
}

/// <summary>One line of the answers panel: the answer, its muted note, and the message it sends.</summary>
public sealed record CodeAskAnswer(string Label, string Note, string Message, CodePermission? Level);

public static class CodeAsks
{
    public const int OptionLimit = 80, ReasonLimit = 300, TitleLimit = 90;
    public const string AccessTitle = "Let Mason change files?", StayMessage = "Stay in Plan: describe it instead, without changing files.";
    public const string OwnWords = "Or answer in your own words…";
    /// <summary>What ask_user and request_access get in `mason exec` and in background or scheduled runs, where nobody is
    /// watching (docs/design/agent-loop.md §12). The run carries on; the same words on every platform.</summary>
    public const string NobodyToAsk = "No one can answer during this run; decide yourself and say what you assumed.";
    /// <summary>What ask_user and request_access return when someone is there to answer. The call gets a result like any
    /// other, so the model reads its question and the user's next message as one exchange (the words macOS uses).</summary>
    public const string Asked = "Asked the user. The request stops here; their reply will come as the next message.";
    public const string AccessAsked = "Asked the user for more access. The request stops here; their choice will come as the next message.";
    /// <summary>Sessions saved by earlier versions hold a plain note after the question in place of a result. It is read
    /// as that call's result, so an old session continues the same way as a new one.</summary>
    public static bool IsEarlierNote(string? tool, string content) => tool is "ask_user" or "request_access" &&
        (content.StartsWith("The agent requested user input: ", StringComparison.Ordinal) || content.StartsWith("The agent asked the user for more access: ", StringComparison.Ordinal));

    public const string AskDescription = "Ask the user one question when you cannot continue without their answer (a choice only they can make, or a missing fact). " +
        "Give 2–4 short answers in options when the choice has clear answers; mark the one you suggest with recommended. " +
        "The request stops and their reply continues it. Do not use it for things you can find out yourself.";
    public const string AccessDescription = "The access level is Plan, so you cannot change files or run commands. When the request needs that, call this with a short reason. " +
        "The request stops; the user picks a level and their choice continues it.";

    /// <summary>What a call asks the user, or null for every other call. One the reply stopped inside of asks nothing.</summary>
    public static CodeAsk? Of(CodeAction action) => action.Unfinished ? null : action.Tool switch
    {
        "ask_user" => ReadQuestion(action.Arguments),
        "request_access" => ReadAccess(action.Arguments),
        _ => null
    };

    /// <summary>Reads ask_user's arguments: question, and optional options (2–4 short answers) and recommended (1-based).</summary>
    public static CodeAsk ReadQuestion(JsonElement arguments)
    {
        string Raw() => arguments.ValueKind == JsonValueKind.Undefined ? "" : arguments.GetRawText();
        if (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Any(p => p.Name is not ("question" or "options" or "recommended")) ||
            !arguments.TryGetProperty("question", out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } question || string.IsNullOrWhiteSpace(question))
            // Never refused for its length (docs/design/agent-loop.md §6); a long question is shortened for display only.
            throw new CodeResponseException("ask_user requires one nonblank question.", Raw());
        var options = new List<string>();
        if (arguments.TryGetProperty("options", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array) throw new CodeResponseException("ask_user options must be a list of 2–4 short answers.", Raw());
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString()!.Trim() is not { Length: > 0 } answer)
                    throw new CodeResponseException("Each ask_user option must be a nonblank answer.", Raw());
                if (options.Contains(answer, StringComparer.OrdinalIgnoreCase)) throw new CodeResponseException("ask_user options must all be different.", Raw());
                options.Add(answer);
            }
            if (options.Count is not (0 or >= 2 and <= 4)) throw new CodeResponseException("ask_user options must be 2–4 short answers, or left out.", Raw());
        }
        int recommended = 0;
        if (arguments.TryGetProperty("recommended", out var pick) && pick.ValueKind != JsonValueKind.Null)
        {
            if (pick.ValueKind != JsonValueKind.Number || !pick.TryGetInt32(out recommended) || recommended < 1 || recommended > options.Count)
                throw new CodeResponseException("ask_user recommended must be the number of one of its options, counting from 1.", Raw());
        }
        return new CodeAsk { Kind = CodeAsk.QuestionKind, Text = question.Trim(), Options = options.ToArray(), Recommended = recommended };
    }

    /// <summary>Reads request_access's one argument, reason.</summary>
    public static CodeAsk ReadAccess(JsonElement arguments)
    {
        if (arguments.ValueKind == JsonValueKind.Object && arguments.EnumerateObject().Count() == 1 &&
            arguments.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString()!.Trim() is { Length: > 0 } reason)
            return new CodeAsk { Kind = CodeAsk.AccessKind, Text = reason };
        throw new CodeResponseException("request_access requires one nonblank reason.",
            arguments.ValueKind == JsonValueKind.Undefined ? "" : arguments.GetRawText());
    }

    /// <summary>Whether the message box shows the answers panel for this ask.</summary>
    public static bool HasPanel(CodeAsk? ask) => ask != null && (ask.Kind == CodeAsk.AccessKind || ask.Options.Length > 0);

    /// <summary>The panel's title: the question when it is short, else "Mason is asking".</summary>
    public static string Title(CodeAsk ask) =>
        ask.Kind == CodeAsk.AccessKind ? AccessTitle : ask.Text.Length <= TitleLimit && !ask.Text.Contains('\n') ? ask.Text : "Mason is asking";

    /// <summary>The panel's rows, in order. The highlighted row starts on the recommended one, else the first.</summary>
    public static CodeAskAnswer[] Answers(CodeAsk ask) => ask.Kind == CodeAsk.AccessKind
        ?
        [
            Level(CodePermission.WorkspaceEdits, "recommended · still asks before commands"),
            Level(CodePermission.ReviewEdits, "you OK each one"),
            Level(CodePermission.Auto, "edits without asking · commands still ask"),
            new("Stay in Plan", "describe it instead", StayMessage, null),
        ]
        : ask.Options.Select((o, i) => new CodeAskAnswer(o, i + 1 == ask.Recommended ? "recommended" : "", o, null)).ToArray();

    static CodeAskAnswer Level(CodePermission level, string note)
    {
        var name = CodeAccess.Change(level).Name;
        return new(name, note, "Access is now " + name + ". Go ahead.", level);
    }

    public static int Highlighted(CodeAsk ask) => ask.Kind == CodeAsk.AccessKind ? 0 : Math.Max(0, ask.Recommended - 1);

    /// <summary>The hint at the right of the own-words field: "1–3 or Enter", plus "· sets the access chip" for access.</summary>
    public static string Hint(CodeAsk ask) => "1–" + Answers(ask).Length + " or Enter" + (ask.Kind == CodeAsk.AccessKind ? " · sets the access chip" : "");

    /// <summary>Picks an answer: sets the access level when it is one (the caller saves) and returns the message to send.</summary>
    public static string Choose(CodeSession session, CodeAskAnswer answer)
    {
        if (answer.Level is { } level) CodeAccess.Apply(session, level);
        return answer.Message;
    }

    /// <summary>The CLI's text for an open ask: the numbered answers, the recommended one marked.</summary>
    public static IEnumerable<(string Number, string Label, string Note)> Lines(CodeAsk ask) =>
        Answers(ask).Select((a, i) => ((i + 1).ToString(), a.Label, a.Note));

    /// <summary>A reply to an open ask: a bare number picks that answer; anything else is sent as typed.</summary>
    public static CodeAskAnswer? Pick(CodeAsk? ask, string reply)
    {
        if (!HasPanel(ask)) return null;
        var answers = Answers(ask!);
        return int.TryParse(reply.Trim(), out var n) && n >= 1 && n <= answers.Length ? answers[n - 1] : null;
    }
}
