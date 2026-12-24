using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mason;
using Mason.Code;
using static ScriptedModelServer;

/// <summary>Where a value ends in a call written as &lt;function=…&gt;&lt;parameter=…&gt; (docs/design/review-fixes.md §11): the file
/// being written may hold the same tags. shared/tests/parameter-ends.json holds the cases every platform runs.</summary>
static class ParameterEndChecks
{
    static readonly HashSet<string> Tools = ["read_file", "write_file", "edit_file", "search_files", "run_command"];

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "parameter-ends"); Directory.CreateDirectory(root);
        string? folder = AppContext.BaseDirectory;
        while (folder != null && !File.Exists(Path.Combine(folder, "shared", "tests", "parameter-ends.json"))) folder = Path.GetDirectoryName(folder);
        using var shared = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder ?? throw new FileNotFoundException("shared/tests/parameter-ends.json"), "shared", "tests", "parameter-ends.json")));
        string[] Each(string list) => [.. shared.RootElement.GetProperty(list).EnumerateArray().Select(one => one.GetString()!)];
        string[] texts = Each("texts"), calls = Each("calls"), whole = Each("whole"), loose = Each("loose"), cut = Each("cut");
        check(texts.Length > 0 && calls.Length > 0 && whole.Length > 0 && loose.Length > 0 && cut.Length > 0, "the cases every platform runs are there");

        var qwen = ToolCallRecovery.Markers("{% if tool_calls %}<tool_call>\n{{ call | tojson }}\n</tool_call>{% endif %}");
        var offered = CodeSchema.NativeTools(Tools);
        IReadOnlyList<AiToolCall> Read(string reply, bool lengthLimit = false) => ToolCallRecovery.RecoverAll(reply, Tools, qwen, lengthLimit, offered).Calls;
        static bool Given(AiToolCall call, string tool, JsonObject arguments) => call.Name == tool && !call.Cut && JsonNode.DeepEquals(JsonNode.Parse(call.Arguments), arguments);
        bool Wrote(string reply, string content)
        {
            var read = Read(reply);
            return read.Count == (reply.Contains("b.txt") ? 2 : 1) && Given(read[0], "write_file", new() { ["path"] = "notes.md", ["content"] = content }) && (read.Count == 1 || Given(read[1], "read_file", new() { ["path"] = "b.txt" }));
        }
        static string Shown(string text) => text.ReplaceLineEndings(" ");

        using var store = new CodeStore(Path.Combine(root, "profile"));
        int runs = 0;
        foreach (var text in texts)
        {
            var replies = calls.SelectMany(call => whole.Select(reply => reply.Replace("{call}", call).Replace("{text}", text))).ToArray();
            check(replies.All(reply => Wrote(reply, text)), "a file that holds the tags of a call is written whole: " + Shown(text));
            check(cut.All(reply => Read(reply.Replace("{text}", text), true) is [{ Name: "write_file", Cut: true }]), "half of it isn't written, and what stands in it isn't run: " + Shown(text));
            var project = Path.Combine(root, "run-" + ++runs); Directory.CreateDirectory(project);
            var session = store.New(project); session.Permission = CodePermission.WorkspaceEdits;
            await new CodeEngine(store, new ScriptedModelServer(Words(replies[1]), Words("Done.")) { Template = "<tool_call>{{ call }}</tool_call>" }.Coder(), (_, _) => Task.FromResult(true), () => { }).Run(session, "Write the notes.", default);
            var file = Path.Combine(project, "notes.md");
            check(session.State == "Completed" && File.Exists(file) && File.ReadAllText(file) == text, "a run writes it whole: " + Shown(text));
        }
        // Models also leave out the end of a call, or write a sentence between two values.
        foreach (var reply in loose) check(Wrote(reply, "Hello."), "a call that leaves out its end, or has words between its values, is read: " + Shown(reply));

        // A long reply full of the tags is read in one pass.
        string[] starts = ["<tool_call><function=read_file>", "<tool_call><function=read_file><parameter=path>"], parts = ["</parameter> then ", "<parameter=path></parameter> then "];
        string[] full = [.. starts.SelectMany(start => parts.Select(part => start + string.Concat(Enumerable.Repeat(part, (200_000 - start.Length) / part.Length))))];
        var clock = Stopwatch.StartNew();
        for (int time = 0; time < 5; time++) foreach (var reply in full) { Read(reply); Read(reply, true); }
        check(clock.Elapsed.TotalSeconds < 5, $"{full.Length} replies of 200,000 characters, full of tags, are read ten times in {clock.ElapsedMilliseconds:N0} ms");
    }
}
