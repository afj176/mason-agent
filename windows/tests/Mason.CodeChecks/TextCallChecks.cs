using System.Text.Json;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>docs/design/review-fixes.md §11: a tool call written as text. What stands between quotes is never changed, and
/// an answer that only mentions the words that mark a call is an answer.</summary>
static class TextCallChecks
{
    static readonly HashSet<string> Tools = ["read_file", "write_file", "edit_file", "search_files", "run_command"];
    static string Json(object value) => JsonSerializer.Serialize(value, CodeProtocol.ModelJson);

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "text-calls"); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        var qwen = ToolCallRecovery.Markers("{% if tool_calls %}<tool_call>\n{{ call | tojson }}\n</tool_call>{% endif %}");
        static JsonElement Arguments(AiToolCall call) { using var parsed = JsonDocument.Parse(call.Arguments); return parsed.RootElement.Clone(); }

        // ── what stands between quotes ───────────────────────────────────────────────────────
        string[] texts = ["a{2,}b[^,]{0,}", "if (x) { y(1, 2, ); }", "[1, ]\n{\"a\": 1, }", "say \"hi\", } and \\{1,}\\ é ü 😀", "</tool_call> ``` <function=read_file>"];
        foreach (var text in texts)
        {
            string call = Json(new { name = "edit_file", arguments = new { path = "a.js", old_text = text, new_text = text + text } });
            foreach (var (how, written) in new[] { ("as it is", call), ("with a comma too many", call[..^2] + ",}}"), ("without its last bracket", call[..^1]) })
                foreach (var (where, reply) in new[] { ("between markers", "<tool_call>\n" + written + "\n</tool_call>"), ("in a code block", "```json\n" + written + "\n```") })
                {
                    var (calls, problem, _) = ToolCallRecovery.RecoverAll(reply, Tools, qwen);
                    check(calls is [{ Name: "edit_file", Cut: false } one] && problem == null && Arguments(one).GetProperty("old_text").GetString() == text && Arguments(one).GetProperty("new_text").GetString() == text + text,
                        $"the text of an edit written {where}, {how}, arrives unchanged: {text.ReplaceLineEndings(" ")}");
                }
        }

        // ── a parameter that takes text ──────────────────────────────────────────────────────
        static string Block(string tool, params (string Name, string Value)[] parameters) => "<function=" + tool + ">\n" + string.Concat(parameters.Select(p => "<parameter=" + p.Name + ">\n" + p.Value + "\n</parameter>\n")) + "</function>";
        var offered = CodeSchema.NativeTools(Tools);
        foreach (var content in new[] { "{\n  \"name\": \"shop\",\n  \"private\": true\n}", "[1, 2]", "10", "true", "null", "\"10\"", " 10 ", "\nfirst\n\nlast\n\n" })
            foreach (var (where, reply) in new[] { ("between markers", "<tool_call>\n" + Block("write_file", ("path", "package.json"), ("content", content)) + "\n</tool_call>"), ("without markers", Block("write_file", ("path", "package.json"), ("content", content))) })
                check(ToolCallRecovery.RecoverAll(reply, Tools, qwen, definitions: offered).Calls is [{ Name: "write_file" } one] && Arguments(one).GetProperty("content") is { ValueKind: JsonValueKind.String } text && text.GetString() == content,
                    $"what a file holds is text, written {where}: {content.ReplaceLineEndings("⏎")}");
        var part = ToolCallRecovery.RecoverAll(Block("read_file", ("path", "2026"), ("limit", "40")), Tools, qwen, definitions: offered).Calls;
        check(part is [var partial] && Arguments(partial).GetRawText() == "{\"path\":\"2026\",\"limit\":40}", "a parameter that takes a number gets one: " + part[0].Arguments);

        // ── every format that is read ────────────────────────────────────────────────────────
        var deepseek = ToolCallRecovery.Markers("<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>{{ name }}<｜tool▁call▁end｜><｜tool▁calls▁end｜>");
        var mistral = ToolCallRecovery.Markers("{{ '[TOOL_CALLS]' + calls|tojson }}");
        var lfm = ToolCallRecovery.Markers("<|tool_call_start|>{{ calls }}<|tool_call_end|>");
        var llama = ToolCallRecovery.Markers("{{- '<|python_tag|>' + tool_call.name }}");
        string read = "{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}", arguments = "{\"path\":\"a.txt\"}";
        foreach (var (format, reply, markers) in new (string, string, IReadOnlyList<CallMarkers>)[]
        {
            ("Qwen and Hermes", "I'll read it.\n<tool_call>\n" + read + "\n</tool_call>", qwen),
            ("Qwen without the closing marker", "<tool_call>\n" + read, qwen),
            ("Qwen with a code fence between the markers", "<tool_call>\n```json\n" + read + "\n```\n</tool_call>", qwen),
            ("Qwen 3 Coder", "<tool_call>\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>\n</tool_call>", qwen),
            ("Qwen 3 Coder without markers", "Reading.\n<function=read_file>\n<parameter=path>\na.txt\n</parameter>\n</function>", []),
            ("GLM 4", "<tool_call>read_file\n" + arguments + "\n</tool_call>", qwen),
            ("a name before its arguments", "<tool_call>read_file " + arguments + "</tool_call>", qwen),
            ("Mistral", "[TOOL_CALLS][" + read + "]", mistral),
            ("Mistral with the older name", "[TOOL_CALLS] [{\"name\": \"read_file\", \"arguments\": {\"path\": \"a.txt\"}}]", mistral),
            ("DeepSeek", "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>read_file\n```json\n" + arguments + "\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>", deepseek),
            ("LFM", "<|tool_call_start|>[" + read + "]<|tool_call_end|>", lfm),
            ("Llama", "<|python_tag|>" + read, llama),
            ("Llama with parameters", "<|python_tag|>{\"name\":\"read_file\",\"parameters\":" + arguments + "}", llama),
            ("the OpenAI shape", "<tool_call>{\"type\":\"function\",\"function\":" + read + "}</tool_call>", qwen),
            ("arguments as text", "<tool_call>" + Json(new { name = "read_file", arguments }) + "</tool_call>", qwen),
            ("a code block", "First I look at the file.\n```json\n" + read + "\n```\nThen I explain it.", []),
            ("a list in a code block", "```tool_code\n[" + read + "]\n```", []),
            ("the whole reply", read, []),
            ("the whole reply, one bracket short", "\n" + read[..^1] + "\n", []),
        })
        {
            var (calls, problem, _) = ToolCallRecovery.RecoverAll(reply, Tools, markers);
            check(calls is [{ Name: "read_file", Cut: false } one] && problem == null && Arguments(one).GetProperty("path").GetString() == "a.txt", "a call is read in the format of " + format);
        }
        var (two, _, before) = ToolCallRecovery.RecoverAll("Both files.\n<tool_call>" + read + "</tool_call>\n<tool_call>" + read.Replace("a.txt", "b.txt") + "</tool_call>", Tools, qwen);
        check(two.Count == 2 && before == "Both files.", "several calls are read in order, and the words before them are kept");
        foreach (var words in new[] { "", "First the file." })
            check(ToolCallRecovery.RecoverAll(words + "<｜tool▁calls▁begin｜><｜tool▁call▁begin｜>function<｜tool▁sep｜>read_file\n```json\n" + arguments + "\n```<｜tool▁call▁end｜><｜tool▁calls▁end｜>", Tools, deepseek) is { Calls.Count: 1 } marked && marked.Before == words,
                "the marks around a call are not the words before it: \"" + words + "\"");

        // ── mentions ─────────────────────────────────────────────────────────────────────────
        string[] answers =
        [
            "Qwen marks a call with <tool_call> and </tool_call>.",
            "The parser looks for `<tool_call>`, then for a name.",
            "The markers are:\n\n- `<tool_call>` before the call\n- `</tool_call>` after it\n\nread_file is one of the tools it can name.",
            "Use <tool_call> read_file when you want the text of a file.",
            "A call looks like this:\n\n```xml\n<tool_call>\n{\"name\": \"get_weather\", \"arguments\": {\"city\": \"Berlin\"}}\n</tool_call>\n```\n\nThe model writes the part between the markers.",
            "A call looks like this:\n\n```\n<tool_call>\n{\"name\": ..., \"arguments\": ...}\n</tool_call>\n```\n\nBoth fields are required.",
            "Templates with <function=…> put each value in <parameter=…> tags.",
            "I left the <tool_call>",
            "The setting is `{\"name\": \"read_file\"}` in the list of tools.",
        ];
        foreach (var answer in answers)
            check(ToolCallRecovery.RecoverAll(answer, Tools, qwen) is { Calls.Count: 0, Problem: null } said && said.Before == answer, "an answer that mentions the marks of a call is an answer: " + answer.ReplaceLineEndings(" "));
        foreach (var bad in new[] { "<tool_call>{\"name\":\"format_disk\",\"arguments\":{}}</tool_call>", "<tool_call>\n{read a.txt}\n</tool_call>", "<tool_call>read_file a.txt</tool_call>\n<tool_call>{\"name\":\"read_file\",\"arguments\":[]}</tool_call>" })
            check(ToolCallRecovery.RecoverAll(bad, Tools, qwen) is { Calls.Count: 0, Problem: { } problem } && problem.StartsWith(ToolCallRecovery.UnreadablePrefix, StringComparison.Ordinal), "a call that cannot be read still goes back to the model: " + bad.ReplaceLineEndings(" "));

        // ── a whole run ──────────────────────────────────────────────────────────────────────
        int runs = 0;
        foreach (var answer in answers.Take(3))
        {
            var folder = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(folder);
            var session = store.New(folder); session.Permission = CodePermission.WorkspaceEdits;
            var server = new ScriptedModelServer(Words(answer)) { Template = "<tool_call>{{ call }}</tool_call>" };
            await new CodeEngine(store, server.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(session, "How do models mark a call?", default);
            check(session.State == "Completed" && server.Chats.Count == 1 && session.Turns.Last().Text == answer, "the answer is shown, with no second request: " + answer.ReplaceLineEndings(" "));
        }
        var regex = Path.Combine(root, "regex"); Directory.CreateDirectory(regex); File.WriteAllText(Path.Combine(regex, "split.js"), "const parts = /x+/;\n");
        var edited = store.New(regex); edited.Permission = CodePermission.WorkspaceEdits;
        await new CodeEngine(store, new ScriptedModelServer(
            Words("<tool_call>\n{\"name\":\"read_file\",\"arguments\":{\"path\":\"split.js\"}}\n</tool_call>"),
            Words("<tool_call>\n{\"name\":\"edit_file\",\"arguments\":{\"path\":\"split.js\",\"old_text\":\"/x+/\",\"new_text\":\"/[^,]{2,}/\",}}\n</tool_call>"), Words("Done.")) { Template = "<tool_call>{{ call }}</tool_call>" }.Coder(),
            (_, _) => Task.FromResult(true), () => { }).Run(edited, "Match two or more characters.", default);
        check(edited.State == "Completed" && File.ReadAllText(Path.Combine(regex, "split.js")) == "const parts = /[^,]{2,}/;\n", "a pattern such as [^,]{2,} is saved as the model wrote it");
        var shop = Path.Combine(root, "shop"); Directory.CreateDirectory(shop); File.WriteAllText(Path.Combine(shop, "limits.js"), "const most = 10;\n");
        var saved = store.New(shop); saved.Permission = CodePermission.WorkspaceEdits; string package = "{\"name\":\"shop\",\"version\":\"1.0.0\"}";
        await new CodeEngine(store, new ScriptedModelServer(
            Words(Block("write_file", ("path", "package.json"), ("content", package))), Words(Block("read_file", ("path", "limits.js"))),
            Words(Block("edit_file", ("path", "limits.js"), ("old_text", "10"), ("new_text", "20"))), Words("Done.")).Coder(),
            (_, _) => Task.FromResult(true), () => { }).Run(saved, "Add a package.json and raise the limit.", default);
        check(saved.State == "Completed" && File.Exists(Path.Combine(shop, "package.json")) && File.ReadAllText(Path.Combine(shop, "package.json")) == package && File.ReadAllText(Path.Combine(shop, "limits.js")) == "const most = 20;\n",
            "a package.json is written, and 10 becomes 20: " + saved.Detail + " " + string.Join(" / ", saved.Activities.Select(a => a.Tool + " " + a.State + " " + a.Result.ReplaceLineEndings(" "))));
    }
}
