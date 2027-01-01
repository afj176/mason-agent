using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>
/// What a model call reports while it streams (live-runs.md): text, reasoning, the moment a tool call's name arrives
/// and the running size of its arguments. Calls come from the stream's thread, never the UI thread.
/// </summary>
public interface ICodeLiveSink
{
    /// <summary>A model call begins. <paramref name="label"/> names a secondary call ("Checking the request"); null for a step.</summary>
    void ModelCallStarted(string purpose, string? label = null);
    void ModelCallEnded(string purpose);
    void Reasoning(string delta);
    void Text(string delta);
    void ToolCallStarted(string name);
    /// <summary>The tool call's arguments so far: its path when known, and the size of its largest text.</summary>
    void ToolArgs(string? path, int characters, int lines);
    /// <summary>design-tools.md §4.1: the text written so far by a write_file call into a design frame, so the frame
    /// fills in while the call streams. Only frames under design/ are reported.</summary>
    void ToolContent(string path, string content) { }
}

/// <summary>The sink for the current run; it flows through async calls into every model call the run makes.</summary>
public static class CodeLive
{
    public static readonly AsyncLocal<ICodeLiveSink?> Sink = new();
}

/// <summary>Steer (run-fixes.md §2): a message the user sent while the run works. It shows at once as the user's bubble with
/// "Mason reads this at its next step" under it; the row ends (the caption goes) once the model was given it.</summary>
public enum CodeLiveKind { Ready, Thinking, Text, Tool, Check, Steer }

/// <summary>One row of a live turn, copied out for the UI or the terminal.</summary>
public sealed record CodeLiveView(int Id, CodeLiveKind Kind, string Label, string Text, double Seconds, bool Done, bool Failed, int? TurnIndex, Guid? Activity)
{
    /// <summary>design-live.md §0: the design frame this row writes ("design/home.html"), for its live thumbnail; else null.</summary>
    public string? Frame { get; init; }
    /// <summary>review-fixes.md §1, §4: what the run says about itself (saved rules that can't be read, what was left out). It
    /// is a muted line, read to its end, as in the thread after the run.</summary>
    public bool Note { get; init; }
    /// <summary>The words on the row: "Thinking · 12s" while live, "Thought for 12s" when done; tool and check labels as they are.</summary>
    public string Caption => Kind switch
    {
        CodeLiveKind.Thinking => CodeReasoning.Header(!Done, Seconds),
        CodeLiveKind.Steer => Done ? "" : CodeSteer.Caption,
        CodeLiveKind.Ready => Done ? "Ready" : "Getting ready · " + CodeLiveTurn.Elapsed(Seconds),
        _ => Done ? Label : Label + " · " + CodeLiveTurn.Elapsed(Seconds)
    };
}

/// <summary>
/// The live turn: an ordered, append-only list of items with stable ids (live-runs.md). Text is never cleared; a tool
/// call or a new model call closes the open text item, which stays. Thread-safe: the stream writes, the UI reads snapshots.
/// </summary>
public sealed class CodeLiveTurn : ICodeLiveSink
{
    sealed class Item
    {
        public int Id; public CodeLiveKind Kind; public string Label = ""; public readonly StringBuilder Text = new();
        public long Started; public long? Ended; public bool Failed; public int? TurnIndex;
        public string Tool = ""; public string? Path; public int Characters, Lines; public CodeActivity? Activity;
    }
    readonly object gate = new();
    readonly List<Item> items = [];
    readonly CodeThinkSplitter think = new();
    int nextId = 1, seenActivities, seenTurns;
    long version;
    static long Now => Stopwatch.GetTimestamp();
    static double Seconds(long from, long to) => (to - from) / (double)Stopwatch.Frequency;

    /// <summary>Starts a live turn for a session whose activities and turns before now belong to earlier requests.</summary>
    public CodeLiveTurn(int activities = 0, int turns = 0, bool ready = true)
    {
        seenActivities = activities; seenTurns = turns; FirstTurn = turns;
        if (ready) lock (gate) Add(CodeLiveKind.Ready, "Getting ready");
    }
    /// <summary>The number of turns before this run: replies at or after it are this live turn's.</summary>
    public int FirstTurn { get; }
    /// <summary>Bumped on every change, so a frame tick can skip a redraw when nothing moved.</summary>
    public long Version { get { lock (gate) return version; } }
    /// <summary>Whole seconds, "12s" or "1m 05s".</summary>
    public static string Elapsed(double seconds) { int s = Math.Max(0, (int)seconds); return s < 60 ? s + "s" : $"{s / 60}m {s % 60:00}s"; }

    Item Add(CodeLiveKind kind, string label, string tool = "")
    {
        var item = new Item { Id = nextId++, Kind = kind, Label = label, Started = Now, Tool = tool };
        items.Add(item); version++; return item;
    }
    Item? Open(CodeLiveKind kind) => items.LastOrDefault(i => i.Kind == kind && i.Ended == null);
    void End(Item? item, bool failed = false) { if (item == null || item.Ended != null) return; item.Ended = Now; item.Failed = failed; version++; }
    void EndReady() => End(Open(CodeLiveKind.Ready));
    void CloseStreaming() { End(Open(CodeLiveKind.Thinking)); End(Open(CodeLiveKind.Text)); }

    public void ModelCallStarted(string purpose, string? label = null)
    {
        lock (gate)
        {
            FlushThink(); CloseStreaming();
            // A tool call the engine never ran (its response was rejected) ends here.
            foreach (var orphan in items.Where(i => i.Kind == CodeLiveKind.Tool && i.Activity == null && i.Ended == null).ToList()) End(orphan, failed: true);
            if (label != null && !items.Any(i => i.Kind == CodeLiveKind.Check && i.Ended == null)) Add(CodeLiveKind.Check, label, "model:" + purpose);
            version++;
        }
    }
    public void ModelCallEnded(string purpose)
    {
        lock (gate)
        {
            FlushThink(); CloseStreaming();
            End(items.LastOrDefault(i => i.Kind == CodeLiveKind.Check && i.Tool == "model:" + purpose && i.Ended == null));
        }
    }
    public void Reasoning(string delta)
    {
        if (delta.Length == 0) return;
        lock (gate) AppendReasoning(delta);
    }
    void AppendReasoning(string delta)
    {
        EndReady();
        var item = Open(CodeLiveKind.Thinking);
        if (item == null) { End(Open(CodeLiveKind.Text)); item = Add(CodeLiveKind.Thinking, "Thinking"); }
        item.Text.Append(delta); version++;
    }
    public void Text(string delta)
    {
        if (delta.Length == 0) return;
        lock (gate)
        {
            foreach (var (reasoning, part) in think.Split(delta))
            {
                if (part.Length == 0) continue;
                if (reasoning) { AppendReasoning(part); continue; }
                EndReady(); End(Open(CodeLiveKind.Thinking));
                var item = Open(CodeLiveKind.Text);
                // Leading blank space never opens a text item of its own.
                if (item == null) { if (string.IsNullOrWhiteSpace(part)) continue; item = Add(CodeLiveKind.Text, ""); part.TrimStart('\r', '\n'); }
                item.Text.Append(item.Text.Length == 0 ? part.TrimStart('\r', '\n') : part); version++;
            }
        }
    }
    void FlushThink() { foreach (var (reasoning, part) in think.Flush()) if (part.Length > 0) { if (reasoning) AppendReasoning(part); else Text(part); } }
    public void ToolCallStarted(string name)
    {
        lock (gate)
        {
            EndReady(); CloseStreaming();
            Add(CodeLiveKind.Tool, CodeLiveLabels.For(name, null, null, 0), name);
        }
    }
    public void ToolArgs(string? path, int characters, int lines)
    {
        lock (gate)
        {
            var item = items.LastOrDefault(i => i.Kind == CodeLiveKind.Tool && i.Activity == null && i.Ended == null);
            if (item == null) return;
            if (path != null) item.Path = path;
            item.Characters = Math.Max(item.Characters, characters); item.Lines = Math.Max(item.Lines, lines);
            var label = CodeLiveLabels.For(item.Tool, item.Path, null, item.Lines);
            if (label != item.Label) { item.Label = label; version++; }
        }
    }

    /// An edit streams a patch, not a full page. Keep the previous render visible during the edit.
    public string? EditingFrame
    {
        get
        {
            lock (gate)
            {
                var item = Open(CodeLiveKind.Tool);
                if (item == null || item.Tool is not ("edit_file" or "apply_edits") ||
                    item.Activity is { State: not ("Pending" or "Running") }) return null;
                return CodeLiveLabels.FramePath(item.Path ?? (item.Activity is { } a ? CodeLiveLabels.PathOf(a) : null));
            }
        }
    }

    /// <summary>Where a design frame's streamed text goes (the engine points it at the session's design state).</summary>
    public Action<string, string>? DesignContent { get; set; }
    public void ToolContent(string path, string content) => DesignContent?.Invoke(path, content);

    /// <summary>A tool call that has no activity (Chat's tools) finished: its row turns ✓ or ✗ with these words.</summary>
    public void ToolFinished(bool failed, string? label = null)
    {
        lock (gate)
        {
            var item = items.LastOrDefault(i => i.Kind == CodeLiveKind.Tool && i.Activity == null && i.Ended == null)
                ?? Add(CodeLiveKind.Tool, label ?? "Tool");
            if (label != null) item.Label = label;
            End(item, failed);
        }
    }
    /// <summary>
    /// Reads what the engine recorded since the last call: each new activity becomes (or links to) a tool or check row,
    /// and each new reply links to the text item it was streamed as. Call on the engine's thread.
    /// </summary>
    public void Sync(IReadOnlyList<CodeActivity> activities, IReadOnlyList<CodeTurn> turns)
    {
        lock (gate)
        {
            for (; seenActivities < activities.Count; seenActivities++)
            {
                var activity = activities[seenActivities];
                if (activity.Tool is "model_response" or "completion_check") continue;
                var streamed = items.LastOrDefault(i => i.Kind == CodeLiveKind.Tool && i.Activity == null && i.Tool == activity.Tool && i.Ended == null);
                EndReady();
                // A secondary model call's row hands over to the activity it belongs to.
                End(items.LastOrDefault(i => i.Kind == CodeLiveKind.Check && i.Activity == null && i.Ended == null && i.Tool.StartsWith("model:", StringComparison.Ordinal)));
                var item = streamed ?? Add(CodeLiveLabels.IsTool(activity.Tool) ? CodeLiveKind.Tool : CodeLiveKind.Check, "", activity.Tool);
                item.Activity = activity;
                item.Label = CodeLiveLabels.For(activity, item.Lines);
                version++;
            }
            // A reply's turn can be added before its words are final, so unlinked replies are matched again on each sync.
            for (int at = seenTurns; at < turns.Count; at++)
            {
                if (turns[at].Role != "assistant" || items.Any(i => i.TurnIndex == at)) continue;
                var words = turns[at].Text.Trim();
                var text = items.LastOrDefault(i => i.Kind == CodeLiveKind.Text && i.TurnIndex == null && i.Text.ToString().Trim() == words);
                if (text != null && words.Length > 0) { text.TurnIndex = at; version++; }
            }
        }
    }
    /// <summary>run-fixes.md §2: a message sent during the run shows at once, as the user's bubble with its caption.</summary>
    public void Steer(string text)
    {
        lock (gate) { var item = Add(CodeLiveKind.Steer, "You"); item.Text.Append(text); }
    }
    /// <summary>The model was given the message: its caption goes.</summary>
    public void SteerGiven(string text)
    {
        lock (gate) End(items.FirstOrDefault(i => i.Kind == CodeLiveKind.Steer && i.Ended == null && i.Text.ToString() == text));
    }
    /// <summary>The message became the next request (the run ended before the model was given it): the thread shows it as
    /// that request, so the live bubble goes.</summary>
    public void SteerTaken(string text)
    {
        lock (gate) { if (items.FirstOrDefault(i => i.Kind == CodeLiveKind.Steer && i.Ended == null && i.Text.ToString() == text) is { } item) { items.Remove(item); version++; } }
    }
    /// <summary>How long the newest thinking lasted, for the finished reply's "Thought for 12s"; null when it did not think.</summary>
    public double? LatestThoughtSeconds()
    {
        lock (gate) return items.LastOrDefault(i => i.Kind == CodeLiveKind.Thinking) is { } t ? Seconds(t.Started, t.Ended ?? Now) : null;
    }
    /// <summary>Design review captures only: moves every row's clock back, as if the turn had been working that long.</summary>
    /// <summary>The id the next row will get, to <see cref="Discard"/> back to.</summary>
    public int Mark { get { lock (gate) return nextId; } }
    /// <summary>harness-parity §2: a dropped reply is thrown away, so the text, thinking and unrun tool rows it streamed
    /// since <paramref name="mark"/> go. Rows linked to an activity stay.</summary>
    public void Discard(int mark)
    {
        lock (gate)
        {
            FlushThink();
            items.RemoveAll(i => i.Id >= mark && i.Activity == null && i.Kind is CodeLiveKind.Text or CodeLiveKind.Thinking or CodeLiveKind.Tool);
            version++;
        }
    }
    List<CodePlanStep> plan = [];
    /// <summary>update_plan's steps as the model last sent them (harness-parity §10).</summary>
    public IReadOnlyList<CodePlanStep> Plan { get { lock (gate) return plan.ToList(); } }
    public void SetPlan(IReadOnlyList<CodePlanStep> steps) { lock (gate) { plan = steps.ToList(); version++; } }
    public void Backdate(double seconds)
    {
        long ticks = (long)(seconds * Stopwatch.Frequency);
        lock (gate) { foreach (var item in items) { item.Started -= ticks; if (item.Ended != null) item.Ended -= ticks; } version++; }
    }
    /// <summary>The run ended: every open row stops its clock.</summary>
    public void Finish()
    {
        lock (gate)
        {
            FlushThink();
            foreach (var item in items) if (item.Ended == null) { item.Ended = Now; item.Failed = item.Activity is { } a ? Failed(a) : item.Kind == CodeLiveKind.Tool && item.Tool is not ("ask_user" or "request_access"); }
            version++;
        }
    }
    static bool Failed(CodeActivity a) => a.State is "Failed" or "Denied" or "Interrupted";
    public IReadOnlyList<CodeLiveView> Snapshot()
    {
        lock (gate)
        {
            long now = Now;
            return items.Select(i =>
            {
                bool done = i.Ended != null, failed = i.Failed;
                // A linked row follows its activity: ✓ or ✗ the moment the engine records the result.
                // Its clock stops the first time it is seen finished, so a finished row does not keep counting.
                if (i.Activity is { } a && !done && a.State is not ("Pending" or "Running")) { i.Ended = now; i.Failed = Failed(a); done = true; failed = i.Failed; version++; }
                double seconds = Seconds(i.Started, i.Ended ?? now);
                string label = i.Activity is { } linked && done ? CodeLiveLabels.Done(linked, i.Label) : i.Label;
                return new CodeLiveView(i.Id, i.Kind, label, i.Kind is CodeLiveKind.Text or CodeLiveKind.Thinking or CodeLiveKind.Steer ? i.Text.ToString() : "", seconds, done, failed, i.TurnIndex, i.Activity?.Id)
                    { Frame = CodeLiveLabels.FrameOf(i.Tool, i.Path ?? (i.Activity is { } act ? CodeLiveLabels.PathOf(act) : null)), Note = i.Tool is CodeTrust.LeftOutTool or CodeApprovalRules.UnreadTool };
            }).ToList();
        }
    }
    /// <summary>The phrase for the one activity line: the phase of the newest live row (Getting ready, Thinking, Writing,
    /// Working, Checking), never a row's label; a tool or check row carries its own words (as on Linux and macOS).</summary>
    public string Phrase()
    {
        lock (gate)
        {
            var open = items.LastOrDefault(i => i.Ended == null && i.Kind != CodeLiveKind.Steer && !(i.Activity is { } a && a.State is not ("Pending" or "Running")));
            string phase = open?.Kind switch
            {
                CodeLiveKind.Ready => "Getting ready",
                CodeLiveKind.Thinking => "Thinking",
                CodeLiveKind.Text => "Writing",
                // A tool row already says what it does and how long; the line under the turn only names the phase.
                CodeLiveKind.Check => "Checking",
                _ => "Working"
            };
            // harness-parity §10: the plan's step in progress is on the run line.
            return CodePlanStep.Current(plan) is { } step ? phase + " · " + step : phase;
        }
    }
}

/// <summary>Moves &lt;think&gt;…&lt;/think&gt; out of answer text, across chunk boundaries.</summary>
public sealed class CodeThinkSplitter
{
    const string Open = "<think>", Close = "</think>";
    bool inside; string held = "";
    public IEnumerable<(bool Reasoning, string Text)> Split(string delta)
    {
        var text = held + delta; held = ""; var output = new List<(bool, string)>(); int at = 0;
        while (at < text.Length)
        {
            string tag = inside ? Close : Open;
            int found = text.IndexOf(tag, at, StringComparison.Ordinal);
            if (found >= 0) { output.Add((inside, text[at..found])); at = found + tag.Length; inside = !inside; continue; }
            // Hold back a tail that could be the start of the tag.
            int keep = 0;
            for (int n = Math.Min(tag.Length - 1, text.Length - at); n > 0; n--) if (tag.StartsWith(text[^n..], StringComparison.Ordinal)) { keep = n; break; }
            output.Add((inside, text[at..^keep])); held = text[^keep..]; if (keep == 0) held = ""; break;
        }
        return output;
    }
    public IEnumerable<(bool Reasoning, string Text)> Flush() { var rest = held; held = ""; return rest.Length == 0 ? [] : [(inside, rest)]; }
    /// <summary>What a whole reply says outside its thinking.</summary>
    public static string Words(string text)
    {
        var splitter = new CodeThinkSplitter();
        return string.Concat(splitter.Split(text).Concat(splitter.Flush()).Where(part => !part.Reasoning).Select(part => part.Text)).Trim();
    }
}

/// <summary>Human labels for live rows: "Writing index.html · 412 lines", "Reading app.js", "Running npm test".</summary>
public static class CodeLiveLabels
{
    public static bool IsTool(string tool) => tool is not ("independent_source_review" or "context_compaction" or CodeCompactionLine.ClearedTool or CodeCompactionLine.ThinkingTool or CodeTrust.LeftOutTool or CodeApprovalRules.UnreadTool or CodeCommitStart.Tool)
        && !tool.StartsWith("workflow_", StringComparison.Ordinal);
    static string Lines(int lines) => lines > 0 ? " · " + lines.ToString("N0") + (lines == 1 ? " line" : " lines") : "";
    /// <summary>design-live.md §0: the design frame a write tool writes, or null.</summary>
    public static string? FrameOf(string tool, string? path)
    {
        if (tool is not ("create_file" or "replace_file" or "write_file")) return null;
        return FramePath(path);
    }
    /// <summary>The design frame a path names, relative to the project ("design/home.html"), or null.</summary>
    public static string? FramePath(string? path)
    {
        if (path is not { Length: > 0 }) return null;
        var p = CodeDesign.Normalize(path);
        int at = p.LastIndexOf("/" + CodeDesign.Folder + "/", StringComparison.OrdinalIgnoreCase);
        // An absolute path into the project's design/ (or /workspace/design/…) still names the frame.
        if (at > 0 && (Path.IsPathRooted(path) || path.StartsWith("/", StringComparison.Ordinal))) p = p[(at + 1)..];
        return CodeDesign.IsFrame(p) ? p : null;
    }
    public static string? PathOf(CodeActivity activity)
    {
        try
        {
            using var json = JsonDocument.Parse(activity.Arguments.Length == 0 ? "{}" : activity.Arguments);
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
    public static string For(string tool, string? path, string? command, int lines)
    {
        string target = path is { Length: > 0 } ? " " + path : "";
        // A frame being written reads "Drawing home.html · 212 lines".
        if (FrameOf(tool, path) is { } frame) return CodeDesign.Words.DrawingLine(Path.GetFileName(frame), lines);
        return tool switch
        {
            "create_file" or "replace_file" or "write_file" => "Writing" + (target.Length > 0 ? target : " a file") + Lines(lines),
            "edit_file" or "apply_edits" or "apply_patch" or "undo_part" => "Editing" + (target.Length > 0 ? target : " a file") + Lines(lines),
            "read_file" or "open_file" => "Reading" + (target.Length > 0 ? target : " a file"),
            "list_files" => "Listing" + (target.Length > 0 && path != "." ? target : " files"),
            "search_text" or "search_files" => "Searching" + (command is { Length: > 0 } ? " for “" + command + "”" : " the project"),
            "find_symbol" => "Looking up" + (command is { Length: > 0 } ? " " + command : target.Length > 0 ? target : " a name"),
            "run_command" or "run_shell" => "Running" + (command is { Length: > 0 } ? " " + command : " a command"),
            "create_directory" => "Creating" + (target.Length > 0 ? target : " a folder"),
            "web_fetch" => "Reading a web page", "web_search" => "Searching the web",
            "independent_source_review" => "Reading the changes",
            "context_compaction" => "Compacting the conversation",
            CodeCompactionLine.ClearedTool => CodeCompactionLine.Cleared,
            CodeCompactionLine.ThinkingTool => CodeCompactionLine.ThinkingCleared,
            CodeTrust.LeftOutTool => CodeTrust.LeftOut,
            CodeCommitStart.Tool => "Committing the run",
            "delegate_task" => "Handing part of the work to a helper",
            "ask_user" => "Asking you",
            "request_access" => "Asking for access",
            "update_plan" => "Updating the plan",
            "computer" => "Using the computer", "app_find" => "Reading an app's controls", "app_act" => "Using an app's control",
            "request_app_access" => "Asking to use an app", "browse_page" or "check_page" => "Trying the page in a browser",
            _ when tool.StartsWith("workflow_", StringComparison.Ordinal) => "Running the project's " + tool[9..].Replace('_', ' ') + " step",
            _ => char.ToUpperInvariant(tool.Replace('_', ' ')[0]) + tool.Replace('_', ' ')[1..] + target
        };
    }
    public static string For(CodeActivity activity, int lines)
    {
        if (activity.Tool == CodeApprovalRules.UnreadTool) return activity.Result;
        string? path = null, command = null;
        try
        {
            using var json = JsonDocument.Parse(activity.Arguments.Length == 0 ? "{}" : activity.Arguments); var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String) path = p.GetString();
                if (root.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String) command = q.GetString();
                else if (root.TryGetProperty("pattern", out var pattern) && pattern.ValueKind == JsonValueKind.String) command = pattern.GetString();
                else if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && activity.Tool == "find_symbol") command = name.GetString();
                if (path == null && root.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String) path = url.GetString();
                if (activity.Tool is "run_command" or "run_shell") command = CodeActivityText.Command(activity);
                if (lines == 0 && root.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String) lines = CountLines(c.GetString() ?? "");
            }
        }
        catch (JsonException) { }
        if (command is { Length: > 60 }) command = command[..59] + "…";
        return For(activity.Tool, path, command, lines);
    }
    /// <summary>A finished row keeps its words; a failed command says so.</summary>
    public static string Done(CodeActivity activity, string label) =>
        // A frame finished: "Drew home.html".
        activity.State == "Completed" && FrameOf(activity.Tool, PathOf(activity)) is { } frame ? CodeDesign.Words.DrewFrame(Path.GetFileName(frame)) :
        activity.Tool is CodeComputer.Tool or CodeComputer.FindTool or CodeComputer.ActTool && CodeComputerResult.Read(activity.Result) is { } used ? CodeComputerText.Used(used.App ?? "the computer", used.Steps.Count(s => s.State != CodeComputerStep.NotRun)) :
        activity.State == "Denied" ? label + " · " + (CodeApprovalRules.Denied(activity) ?? "declined") : activity.State == "Skipped" ? label + " · skipped" : label;
    public static int CountLines(string text) => text.Length == 0 ? 0 : text.Count(c => c == '\n') + (text.EndsWith('\n') ? 0 : 1);
}

/// <summary>Where streamed Markdown can be cut without changing how it renders.</summary>
public static class CodeStreamText
{
    static bool Fence(string line) => line.TrimStart().StartsWith("```", StringComparison.Ordinal);
    static bool TableLine(string line) => line.Contains('|');
    /// <summary>
    /// Block mode (the app): the end of the last closed block, after a blank line, a closed fence or a heading.
    /// Everything before it is frozen; only the rest is re-parsed.
    /// </summary>
    public static int BlockBoundary(string text)
    {
        int boundary = 0, at = 0; bool fence = false;
        while (at < text.Length)
        {
            int end = text.IndexOf('\n', at); if (end < 0) break;
            var line = text[at..end].TrimEnd('\r');
            if (Fence(line)) { fence = !fence; if (!fence) boundary = end + 1; }
            else if (!fence && (line.Trim().Length == 0 || line.TrimStart().StartsWith('#'))) boundary = end + 1;
            at = end + 1;
        }
        return boundary;
    }
    /// <summary>
    /// Line mode (mason): every complete line, except an open code fence or a table still being written, which are held
    /// back from their first line.
    /// </summary>
    public static int LineBoundary(string text)
    {
        int boundary = 0, at = 0, fenceStart = -1, tableStart = -1;
        while (at < text.Length)
        {
            int end = text.IndexOf('\n', at); if (end < 0) break;
            var line = text[at..end].TrimEnd('\r');
            if (Fence(line)) { if (fenceStart < 0) fenceStart = at; else { fenceStart = -1; boundary = end + 1; } }
            else if (fenceStart < 0)
            {
                if (TableLine(line)) { if (tableStart < 0) tableStart = at; }
                else { tableStart = -1; boundary = end + 1; }
            }
            at = end + 1;
        }
        return boundary;
    }
    /// <summary>The open tail holds a table that has not closed yet: it lays out once it closes.</summary>
    public static bool OpenTable(string tail) => tail.Split('\n').Count(l => l.Contains('|')) >= 1 && tail.Split('\n').Any(l => l.Contains("---", StringComparison.Ordinal) && l.Contains('|'));
}

/// <summary>One Markdown list item: its nesting depth, whether it is numbered, the marker to show and its text.</summary>
public sealed record MarkdownListItem(int Depth, bool Ordered, string Marker, string Text);

/// <summary>
/// Markdown lists for the app and mason: bullets (-, *, +) and numbers (1. or 1)), nested by indent, with indented
/// continuation lines and blank lines between items. Numbers are shown as written, so a list cut by streaming keeps
/// its numbering.
/// </summary>
public static class MarkdownList
{
    static readonly System.Text.RegularExpressions.Regex Item = new(@"^([ \t]*)([-*+]|\d{1,9}[.)])(?:[ \t]+(.*))?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly System.Text.RegularExpressions.Regex Rule = new(@"^[ \t]*([-*_])([ \t]*\1){2,}[ \t]*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly string[] Bullets = ["•", "◦", "▪"];
    static bool Fence(string line) => line.TrimStart().StartsWith("```", StringComparison.Ordinal);
    /// <summary>Leading width, a tab counting as four spaces.</summary>
    public static int Indent(string line) { int width = 0; foreach (char c in line) { if (c == ' ') width++; else if (c == '\t') width += 4; else break; } return width; }
    /// <summary>Reads one list line: its indent, the marker as written (-, 1.) and its text. A rule (---, * * *) is not an item.</summary>
    public static bool TryItem(string line, out int indent, out string marker, out string text)
    {
        line = line.TrimEnd('\r'); indent = 0; marker = text = "";
        var match = RichText.First(Item, line);
        if (!match.Success || RichText.First(Rule, line).Success) return false;
        indent = Indent(match.Groups[1].Value); marker = match.Groups[2].Value; text = match.Groups[3].Value.Trim(); return true;
    }
    public static bool IsItem(string line) => TryItem(line, out _, out _, out _);
    /// <summary>The bullet for a depth: •, then ◦, then ▪.</summary>
    public static string Bullet(int depth) => Bullets[depth % Bullets.Length];
    /// <summary>The index just past the list starting at <paramref name="start"/>: items, indented continuation lines, and blank lines followed by another item.</summary>
    public static int End(IReadOnlyList<string> lines, int start)
    {
        int i = start + 1;
        while (i < lines.Count)
        {
            var line = lines[i];
            if (Fence(line)) break;
            if (line.Trim().Length == 0)
            {
                int next = i + 1; while (next < lines.Count && lines[next].Trim().Length == 0) next++;
                if (next < lines.Count && !Fence(lines[next]) && (IsItem(lines[next]) || Indent(lines[next]) >= 2)) { i = next; continue; }
                break;
            }
            if (IsItem(line) || Indent(line) >= 2) { i++; continue; }
            break;
        }
        return i;
    }
    /// <summary>The items of a list block. A line that is not an item continues the item above it.</summary>
    public static List<MarkdownListItem> Items(string text)
    {
        var items = new List<MarkdownListItem>(); var levels = new List<int>();
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.Trim().Length == 0) continue;
            if (!TryItem(raw, out int indent, out var marker, out var body))
            {
                if (items.Count > 0) items[^1] = items[^1] with { Text = (items[^1].Text + " " + raw.Trim()).Trim() };
                else items.Add(new(0, false, "", raw.Trim()));
                continue;
            }
            if (levels.Count == 0 && indent >= 2) levels.Add(0);
            // A level is kept while this item is not left of it; two or more columns further in starts a nested level.
            while (levels.Count > 0 && indent + 1 < levels[^1]) levels.RemoveAt(levels.Count - 1);
            if (levels.Count == 0 || indent >= levels[^1] + 2) levels.Add(indent);
            int depth = Math.Min(levels.Count - 1, 5);
            bool ordered = char.IsDigit(marker[0]);
            items.Add(new(depth, ordered, ordered ? marker[..^1] + "." : Bullet(depth), body));
        }
        return items;
    }
}

/// <summary>
/// Reads JSON as it streams and reports string values by their key path ("message", "tool.name",
/// "tool.arguments.path") as decoded pieces, so the agent's message shows while the model is still writing it.
/// </summary>
public sealed class CodeJsonStringScanner(Action<string, string, bool> onString)
{
    enum Expect { Value, Key, Colon, CommaOrEnd }
    readonly List<(bool Object, string Key)> stack = [];
    Expect expect = Expect.Value;
    bool inString, escape, isKey; string unicode = ""; bool inUnicode;
    readonly StringBuilder key = new(), piece = new();
    string Path => string.Join('.', stack.Where(s => s.Key.Length > 0).Select(s => s.Key));
    public void Feed(string chunk)
    {
        foreach (var c in chunk) Step(c);
        if (inString && !isKey && piece.Length > 0) { onString(Path, piece.ToString(), false); piece.Clear(); }
    }
    void Emit(char c) { if (isKey) key.Append(c); else piece.Append(c); }
    void Step(char c)
    {
        if (inString)
        {
            if (inUnicode)
            {
                unicode += c;
                if (unicode.Length == 4) { inUnicode = false; if (int.TryParse(unicode, System.Globalization.NumberStyles.HexNumber, null, out var code)) Emit((char)code); unicode = ""; }
                return;
            }
            if (escape)
            {
                escape = false;
                switch (c) { case 'n': Emit('\n'); break; case 't': Emit('\t'); break; case 'r': Emit('\r'); break; case 'b': Emit('\b'); break; case 'f': Emit('\f'); break; case 'u': inUnicode = true; unicode = ""; break; default: Emit(c); break; }
                return;
            }
            if (c == '\\') { escape = true; return; }
            if (c == '"')
            {
                inString = false;
                if (isKey) { if (stack.Count > 0) stack[^1] = (true, key.ToString()); key.Clear(); expect = Expect.Colon; }
                else { onString(Path, piece.ToString(), true); piece.Clear(); expect = Expect.CommaOrEnd; }
                return;
            }
            Emit(c); return;
        }
        switch (c)
        {
            case '"': inString = true; isKey = expect == Expect.Key; break;
            case '{': stack.Add((true, "")); expect = Expect.Key; break;
            case '[': stack.Add((false, "")); expect = Expect.Value; break;
            case '}' or ']': if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); expect = Expect.CommaOrEnd; break;
            case ':': expect = Expect.Value; break;
            case ',': if (stack.Count > 0 && stack[^1].Object) { stack[^1] = (true, ""); expect = Expect.Key; } else expect = Expect.Value; break;
            default: if (!char.IsWhiteSpace(c)) expect = Expect.CommaOrEnd; break;
        }
    }
}

/// <summary>
/// Turns a streamed agent action ({"version":2,"message":…,"tools":[{"name":…,"arguments":{…}},…]}, or version 1 with one
/// "tool") into live events: message text as it arrives, each tool row as soon as its name is complete, and the size of
/// what it writes.
/// </summary>
public sealed class CodeActionStream
{
    readonly CodeJsonStringScanner scanner;
    string? path; int characters, lines; bool started;
    public CodeActionStream(ICodeLiveSink sink, bool argumentsOnly = false, string? tool = null)
    {
        if (argumentsOnly && tool != null) { sink.ToolCallStarted(tool); started = true; }
        scanner = new((keyPath, piece, done) =>
        {
            if (!argumentsOnly && keyPath == "message") { sink.Text(piece); return; }
            if (!argumentsOnly && keyPath is "tool.name" or "tools.name")
            {
                // Version 2 may hold several calls: each complete name starts a new row.
                if (done && (!started || keyPath == "tools.name") && piece.Length + nameSoFar.Length > 0) { started = true; path = null; characters = lines = 0; content.Clear(); sink.ToolCallStarted(nameSoFar + piece); }
                else if (!done) nameSoFar += piece;
                if (done) nameSoFar = "";
                return;
            }
            string prefix = argumentsOnly ? "" : keyPath.StartsWith("tools.", StringComparison.Ordinal) ? "tools.arguments." : "tool.arguments.";
            if (!keyPath.StartsWith(prefix, StringComparison.Ordinal) || !started) return;
            var field = keyPath[prefix.Length..];
            // design-live.md §0: content that streams before the path is kept, and shown as soon as the path names a frame.
            if (field == "path") { pathSoFar += piece; if (done) { path = pathSoFar; pathSoFar = ""; sink.ToolArgs(path, characters, lines); if (content.Length > 0 && CodeLiveLabels.FramePath(path) is { } named) sink.ToolContent(named, content.ToString()); } return; }
            characters += piece.Length; foreach (var ch in piece) if (ch == '\n') lines++;
            // A frame written in one call fills in as it streams (design-tools.md §4.1).
            if (field == "content") { content.Append(piece); if (CodeLiveLabels.FramePath(path) is { } frame) sink.ToolContent(frame, content.ToString()); }
            sink.ToolArgs(path, characters, lines + (characters > 0 ? 1 : 0));
        });
    }
    string nameSoFar = "", pathSoFar = "";
    readonly StringBuilder content = new();
    public void Feed(string chunk) => scanner.Feed(chunk);
}
