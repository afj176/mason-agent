using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

public sealed class CodingJobRecord { public int Runs { get; set; } public int Completed { get; set; } public int Stopped { get; set; } public int Failed { get; set; } }
public sealed class ComputerUseJobRecord { public int Steps { get; set; } public int Worked { get; set; } }
/// <summary>H1: helpers the model ran with delegate_task, and how many finished their task.</summary>
public sealed class HelperJobRecord { public int Runs { get; set; } public int Done { get; set; } }
public sealed class ModelJobRecords
{
    public CodingJobRecord Coding { get; set; } = new();
    public ComputerUseJobRecord ComputerUse { get; set; } = new();
    public HelperJobRecord Helper { get; set; } = new();
}
public sealed class ToolRecord { public int Ok { get; set; } public int Failed { get; set; } }
/// <summary>harness-like-codex-claude.md §2: how many runs had a built-in skill added, and how many of those completed.</summary>
public sealed class SkillRecord { public int Runs { get; set; } public int Completed { get; set; } }
public sealed class ContextRecord
{
    public int Starts { get; set; }
    public int StartFailures { get; set; }
    public string LastStartError { get; set; } = "";
    public double? MemoryGiB { get; set; }
    public int Runs { get; set; }
    public int PeakPromptTokens { get; set; }
    public int Compactions { get; set; }
    /// <summary>run-fixes.md §3: times clearing old tool results made enough room with no summary (counted apart from
    /// <see cref="Compactions"/>, which are summary compactions).</summary>
    public int Cleared { get; set; }
    public int RanOutOfRoom { get; set; }
}
/// <summary>How fast the model answers on this computer: the generation speed its server last reported, from a run or
/// from Test speed. The same JSON shape on every platform: {"tokensPerSecond","at"}.</summary>
public sealed class SpeedRecord
{
    public double TokensPerSecond { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}
public sealed class ModelRecord
{
    public string Name { get; set; } = "";
    public ModelJobRecords Jobs { get; set; } = new();
    public Dictionary<string, ToolRecord> Tools { get; set; } = [];
    public Dictionary<string, int> Caught { get; set; } = [];
    /// <summary>Built-in skills added to this model's runs, by name (harness-like-codex-claude.md §2).</summary>
    public Dictionary<string, SkillRecord> Skills { get; set; } = [];
    public Dictionary<string, ContextRecord> Contexts { get; set; } = [];
    /// <summary>The speed measured here, or null when the model has not answered here yet.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SpeedRecord? Speed { get; set; }
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    [JsonIgnore] public bool Empty => Jobs.Coding.Runs == 0 && Jobs.ComputerUse.Steps == 0 && Speed == null;
    public ContextRecord? At(int tokens) => Contexts.GetValueOrDefault(tokens.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
public sealed class ModelRecordFile
{
    public int Version { get; set; } = 1;
    public Dictionary<string, ModelRecord> Models { get; set; } = [];
}

/// <summary>What one run adds to a model's record. Built from the session's activities by <see cref="ModelRecords.FromRun"/>.</summary>
public sealed record ModelRunDelta
{
    public string Outcome { get; init; } = "";   // completed, stopped, failed, or "" (not a coding run)
    public Dictionary<string, (int Ok, int Failed)> Tools { get; init; } = [];
    public Dictionary<string, int> Caught { get; init; } = [];
    public int ComputerSteps { get; init; }
    public int ComputerWorked { get; init; }
    public int HelperRuns { get; init; }
    public int HelperDone { get; init; }
    public int? ContextTokens { get; init; }
    public int PeakPromptTokens { get; init; }
    public int Compactions { get; init; }
    public int Cleared { get; init; }
    public bool RanOutOfRoom { get; init; }
    /// <summary>The built-in skills Mason added to the run's requests.</summary>
    public string[] BuiltInSkills { get; init; } = [];
    /// <summary>The generation speed of the run's last reply, when the server reported it.</summary>
    public double? TokensPerSecond { get; init; }
}

/// <summary>Mason's own record of how each model did here: runs, tools, problems caught and each context size it ran
/// at. Persisted in model-records.json in the data home, the same shape on every platform. Writes re-read the file
/// under a lock file and replace it atomically, so the app and the CLI can both update it.</summary>
public static class ModelRecords
{
    public const string FileName = "model-records.json";
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DictionaryKeyPolicy = null, WriteIndented = true };
    static readonly object Gate = new();

    // ---- keys ------------------------------------------------------------------------------------------------------

    /// <summary>Lowercased GGUF file name for a local model, or "endpoint|model id" for a connection.</summary>
    public static string Key(string? localPath, string endpoint, string modelId) =>
        !string.IsNullOrWhiteSpace(localPath) ? Path.GetFileName(localPath.TrimEnd('\\', '/')).ToLowerInvariant() : endpoint.Trim().TrimEnd('/').ToLowerInvariant() + "|" + modelId;

    /// <summary>The key for a saved connection: a model Mason started has its file saved (model-launches/ID.json) that
    /// names its file; anything else is keyed by endpoint and model id.</summary>
    public static string KeyForConnection(string dataRoot, Guid profileId, string endpoint, string modelId) => Key(LaunchedFile(dataRoot, profileId), endpoint, modelId);

    /// <summary>Keeps which file a connection serves, so its runs are recorded with the model wherever they happen.</summary>
    public static void SaveLaunch(string dataRoot, Guid profileId, string modelPath)
    {
        try
        {
            var path = Path.Combine(dataRoot, "model-launches", profileId.ToString("N") + ".json"); var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(new { Model = new { Path = modelPath } })); File.Move(temporary, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>The model file a managed connection serves, or null.</summary>
    public static string? LaunchedFile(string dataRoot, Guid profileId)
    {
        try
        {
            var recipe = Path.Combine(dataRoot, "model-launches", profileId.ToString("N") + ".json");
            if (!File.Exists(recipe)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(recipe));
            return doc.RootElement.TryGetProperty("Model", out var model) && model.TryGetProperty("Path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // ---- reading and writing ---------------------------------------------------------------------------------------

    public static ModelRecordFile Load(string dataRoot)
    {
        try
        {
            var path = Path.Combine(dataRoot, FileName);
            if (!File.Exists(path)) return new();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<ModelRecordFile>(stream, Options) ?? new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public static ModelRecord? Find(string dataRoot, string key) => Load(dataRoot).Models.GetValueOrDefault(key);
    public static string Serialize(ModelRecordFile file) => JsonSerializer.Serialize(file, Options);

    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, text); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    /// <summary>Runs <paramref name="work"/> while holding NAME.lock in the data home, retrying for up to five seconds
    /// while another process (the app or the CLI) holds it.</summary>
    public static void WithFileLock(string dataRoot, string name, Action work)
    {
        Directory.CreateDirectory(dataRoot);
        var lockPath = Path.Combine(dataRoot, name + ".lock");
        var until = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            FileStream? held = null;
            try { held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < until) { Thread.Sleep(40); continue; }
            using (held) { work(); return; }
        }
    }
    /// <summary>Re-reads the file, applies <paramref name="change"/> to one model's record and replaces the file.</summary>
    public static ModelRecord Change(string dataRoot, string key, string name, Action<ModelRecord> change)
    {
        ModelRecord? result = null;
        lock (Gate)
            WithFileLock(dataRoot, FileName, () =>
            {
                var file = CodeSavedFile.ReadOrPutAside<ModelRecordFile>(Path.Combine(dataRoot, FileName), Options) ?? new();
                if (!file.Models.TryGetValue(key, out var record)) file.Models[key] = record = new() { Name = name };
                if (name.Length > 0) record.Name = name;
                change(record); record.Updated = DateTimeOffset.UtcNow; result = record;
                WriteAtomic(Path.Combine(dataRoot, FileName), Serialize(file));
            });
        return result!;
    }

    // ---- what a run adds -------------------------------------------------------------------------------------------

    /// <summary>The tool family a tool belongs to: read, search, edit, command, page, desktop, web or other. Null for
    /// Mason's own steps (model responses, checks it ran itself, compaction), which are not the model's tool calls.</summary>
    public static string? Family(string tool) => tool switch
    {
        "list_files" or "read_file" or "read_lines" or "open_file" or "read_skill" or "git_status" or "mcp_read" or "mcp_resources" or "poll_job" or "terminal_status" => "read",
        "search_text" or "search_files" or "search_next" or "navigate_code" or "semantic_search" or "repository_map" or "inspect_symbol" or "find_symbol" => "search",
        "create_file" or "write_file" or "create_directory" or "edit_file" or "apply_edits" or "apply_patch" or "replace_file" => "edit",
        "run_command" or "run_shell" or "run_workflow" or "start_job" or "stop_job" or "start_terminal" or "terminal_input" or "terminal_stop" => "command",
        "open_preview" or "check_page" or "browse_page" => "page",
        "computer_use" or "computer" or "app_find" or "app_act" or "request_app_access" => "desktop",
        "web_fetch" or "web_search" or "read_documentation" => "web",
        "ask_user" or "request_access" or "suggest_note" or "update_plan" or "delegate_readonly" or "delegate_task" or "mcp_tools" or "mcp_call" or "enable_tools" or "finish" => "other",
        _ => null
    };

    /// <summary>The outcome bucket for an ending code (see <see cref="CodeRunEnding"/>).</summary>
    public static string Outcome(string? endingCode, string state) => (endingCode ?? CodeRunEnding.FromState(state)) switch
    {
        CodeRunEnding.Done => "completed",
        // A loop or stuck model was stopped by Mason with its work kept: stopped, not a failure of the run.
        CodeRunEnding.Stopped or CodeRunEnding.StepLimit or CodeRunEnding.TimeLimit or CodeRunEnding.ModelDropped or CodeRunEnding.EmptyReply or CodeRunEnding.Question or CodeRunEnding.ModelLoop or CodeRunEnding.ModelStuck => "stopped",
        _ => "failed"
    };

    /// <summary>A run "ran out of room" when compaction happened more than three times or the context-full stop fired.</summary>
    public static bool RanOutOfRoom(int compactions, string? failure) =>
        compactions > 3 || failure?.Contains("context is full", StringComparison.OrdinalIgnoreCase) == true || failure?.Contains("context window is full", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>What the run that started at activity <paramref name="firstActivity"/> adds. <paramref name="caughtKinds"/>
    /// are the "Mason caught" ledger kinds recorded during the run.</summary>
    public static ModelRunDelta FromRun(CodeSession session, int firstActivity, int? peakPromptTokens = null, IEnumerable<string>? caughtKinds = null, string? failure = null)
    {
        var mine = session.Activities.Skip(Math.Max(0, firstActivity)).ToArray();
        // A helper's steps are the same model's work: its tool calls count toward the model's tool families.
        var ids = mine.Where(a => a.Tool == "delegate_task").Select(a => a.Id).ToHashSet();
        var helpers = session.Helpers.Where(h => ids.Contains(h.ActivityId)).ToArray();
        var activities = mine.Concat(helpers.SelectMany(h => h.Activities)).ToArray();
        var tools = new Dictionary<string, (int Ok, int Failed)>();
        int steps = 0, worked = 0, compactions = 0, cleared = 0;
        foreach (var a in activities)
        {
            if (a.Tool == "context_compaction" && a.State == "Completed") compactions++;
            if (a.Tool == CodeCompactionLine.ClearedTool && a.State == "Completed") cleared++;
            if ((a.Tool == "computer_use" || a.Tool == "browse_page" && CodeScenes.Argument(a, "task") != null) && a.State is "Completed" or "Failed") { steps++; if (a.State == "Completed") worked++; }
            // computer-use.md §8: each action of a computer call counts (worked or failed).
            if (a.Tool is "computer" or "app_act") { var (good, bad) = CodeComputer.Count(a); steps += good + bad; worked += good; }
            // browse_page with a task is the older computer-use form (the model drives the page); with steps it is a page check.
            if ((a.Tool == "browse_page" && CodeScenes.Argument(a, "task") != null ? "desktop" : Family(a.Tool)) is not { } family || a.State is not ("Completed" or "Failed")) continue;
            var (ok, failed) = tools.GetValueOrDefault(family);
            tools[family] = a.State == "Completed" ? (ok + 1, failed) : (ok, failed + 1);
        }
        failure ??= session.State == "Failed" ? session.Detail : null;
        var caught = new Dictionary<string, int>();
        foreach (var kind in caughtKinds ?? []) caught[kind] = caught.GetValueOrDefault(kind) + 1;
        bool ran = session.Turns.Count > 0;
        return new()
        {
            Outcome = ran ? Outcome(session.Ending?.Code, session.State) : "",
            HelperRuns = helpers.Count(h => h.Report != null), HelperDone = helpers.Count(h => h.Report?.Done == true),
            Tools = tools, Caught = caught, ComputerSteps = steps, ComputerWorked = worked,
            ContextTokens = session.ContextTokens is > 0 ? session.ContextTokens : null,
            PeakPromptTokens = Math.Max(peakPromptTokens ?? 0, session.PromptTokens ?? 0), Compactions = compactions, Cleared = cleared,
            RanOutOfRoom = RanOutOfRoom(compactions, failure ?? session.Detail),
            BuiltInSkills = session.Turns.Where(t => t.Role == "user" && t.FirstActivity >= firstActivity).SelectMany(t => t.BuiltInSkills ?? []).Distinct(StringComparer.Ordinal).ToArray(),
            TokensPerSecond = ran ? CodeRunStrip.RunSpeed(session, firstActivity) : null
        };
    }
    /// <summary>Adds a run to the record of the model that did it.</summary>
    public static void Apply(ModelRecord record, ModelRunDelta run)
    {
        var coding = record.Jobs.Coding;
        if (run.Outcome.Length > 0)
        {
            coding.Runs++;
            switch (run.Outcome)
            {
                case "completed": coding.Completed++; break;
                case "stopped": coding.Stopped++; break;
                default: coding.Failed++; break;
            }
        }
        foreach (var (family, (ok, failed)) in run.Tools)
        {
            if (!record.Tools.TryGetValue(family, out var tool)) record.Tools[family] = tool = new();
            tool.Ok += ok; tool.Failed += failed;
        }
        foreach (var (kind, count) in run.Caught) record.Caught[kind] = record.Caught.GetValueOrDefault(kind) + count;
        if (run.Outcome.Length > 0)
            foreach (var name in run.BuiltInSkills)
            {
                if (!record.Skills.TryGetValue(name, out var skill)) record.Skills[name] = skill = new();
                skill.Runs++; if (run.Outcome == "completed") skill.Completed++;
            }
        record.Jobs.Helper.Runs += run.HelperRuns; record.Jobs.Helper.Done += run.HelperDone;
        if (run.ContextTokens is { } tokens && run.Outcome.Length > 0)
        {
            var key = tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!record.Contexts.TryGetValue(key, out var context)) record.Contexts[key] = context = new();
            context.Runs++; context.PeakPromptTokens = Math.Max(context.PeakPromptTokens, run.PeakPromptTokens);
            context.Compactions += run.Compactions; context.Cleared += run.Cleared; if (run.RanOutOfRoom) context.RanOutOfRoom++;
        }
        record.Jobs.ComputerUse.Steps += run.ComputerSteps; record.Jobs.ComputerUse.Worked += run.ComputerWorked;
        if (Measured(run.TokensPerSecond) is { } speed) record.Speed = speed;
    }
    /// <summary>A speed worth keeping: a real number above zero, to one decimal.</summary>
    static SpeedRecord? Measured(double? tokensPerSecond) => tokensPerSecond is > 0 and < 100_000 and var speed ? new() { TokensPerSecond = Math.Round(speed, 1) } : null;

    /// <summary>Called by every host (app, CLI, CLI exec and tasks) at the end of each run. Never throws: a record that
    /// cannot be written is not a reason to fail the run.</summary>
    public static void Update(string dataRoot, string key, string name, ModelRunDelta run)
    {
        try
        {
            Change(dataRoot, key, name, record => Apply(record, run));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }

    /// <summary>Called when a server start ends: counts the start or the failure for that context size, with the memory
    /// measured after load (null when the platform cannot read it).</summary>
    public static void RecordStart(string dataRoot, string key, string name, int contextTokens, bool started, string error = "", double? memoryGiB = null)
    {
        try
        {
            Change(dataRoot, key, name, record =>
            {
                var size = contextTokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!record.Contexts.TryGetValue(size, out var context)) record.Contexts[size] = context = new();
                context.Starts++;
                if (!started) { context.StartFailures++; context.LastStartError = error.Length > 300 ? error[..300] : error; }
                else if (memoryGiB is > 0) context.MemoryGiB = Math.Round(memoryGiB.Value, 1);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }

    /// <summary>Called when Test speed measured the model. Never throws.</summary>
    public static void RecordSpeed(string dataRoot, string key, string name, double? tokensPerSecond)
    {
        if (Measured(tokensPerSecond) is not { } speed) return;
        try { Change(dataRoot, key, name, record => record.Speed = speed); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }

    // ---- words shown for a record ---------------------------------------------------------------------------------

    public const string EmptyRecord = "No runs yet. This fills in as you use the model.";

    /// <summary>B4: one row per bar. Part is null for a tool never used ("none yet", no bar).</summary>
    public static (string Label, double? Part, string Text)[] Bars(ModelRecord record)
    {
        (string, double?, string) Ratio(string label, int ok, int total) => total == 0 ? (label, null, "none yet") : (label, ok / (double)total, $"{ok} of {total}");
        ToolRecord Tool(string family) => record.Tools.GetValueOrDefault(family) ?? new();
        var edit = Tool("edit"); var command = Tool("command"); var page = Tool("page");
        int runs = record.Jobs.Coding.Runs, caught = record.Caught.Values.Sum();
        return
        [
            Ratio("Edits applied", edit.Ok, edit.Ok + edit.Failed),
            Ratio("Commands passed", command.Ok, command.Ok + command.Failed),
            Ratio("Page checks passed", page.Ok, page.Ok + page.Failed),
            Ratio("Computer use steps", record.Jobs.ComputerUse.Worked, record.Jobs.ComputerUse.Steps),
            runs == 0 ? ("Mason caught per run", null, "none yet") : ("Mason caught per run", Math.Min(1, caught / (double)runs / 5), $"{caught / (double)runs:0.#}")
        ];
    }
    /// <summary>"131 tok/s", or "8.4 tok/s" under ten.</summary>
    public static string Speed(double tokensPerSecond) => tokensPerSecond.ToString(tokensPerSecond >= 9.95 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + " tok/s";
    /// <summary>The Speed cell of a list of models: what was measured here, or that nothing was yet.</summary>
    public static string SpeedCell(ModelRecord? record) => record?.Speed is { TokensPerSecond: > 0 } speed ? Speed(speed.TokensPerSecond) : NotMeasured;
    public const string NotMeasured = "Not measured";
    /// <summary>What follows the state of the model in use on its card: " · testing speed" while Test speed runs, else the
    /// speed kept on its record (" · 131 tok/s"). Empty when it was never measured.</summary>
    public static string SpeedMark(bool testing, ModelRecord? record) => testing ? " · testing speed" : record?.Speed is { TokensPerSecond: > 0 } speed ? " · " + Speed(speed.TokensPerSecond) : "";
    /// <summary>Test speed's request, the same on every platform, so a speed means the same thing wherever it was measured.</summary>
    public const string SpeedPrompt = "Write three short sentences about building a web page.";
    public const int SpeedTokens = 160;
    public const string SpeedUnsaid = "It answered, but didn’t say how fast.", SpeedFailed = "The speed test didn’t finish.";
    /// <summary>Discover's "On your computer" line for a model whose file is here: "11 of 14 runs finished, 131 tok/s." or
    /// "Not used yet."</summary>
    public static string Here(ModelRecord? record)
    {
        var parts = new List<string>();
        if (record is { Jobs.Coding.Runs: > 0 and var runs }) parts.Add($"{record.Jobs.Coding.Completed} of {runs} {(runs == 1 ? "run" : "runs")} finished");
        if (record?.Speed is { TokensPerSecond: > 0 } speed) parts.Add(Speed(speed.TokensPerSecond));
        return parts.Count == 0 ? "Not used yet." : string.Join(", ", parts) + ".";
    }
    public static string RecordTitle(ModelRecord? record) => record is { Jobs.Coding.Runs: > 0 and var n } ? $"Track record here · from your last {n} {(n == 1 ? "run" : "runs")}" : "Track record here";
}

/// <summary>What the terminal says under each context size. Which size is suggested, and what is enough for coding, are
/// <see cref="ContextSizes"/>'s rules.</summary>
public static class ContextAdvice
{
    public const string TooSmall = "short chats only", MeasuredWhenStarted = "memory measured when started";

    /// <summary>Whether a size is enough for coding sessions (<see cref="ContextSizes.Enough(int, ModelRecord?)"/>).</summary>
    public static bool Usable(int tokens, ModelRecord? record) => ContextSizes.Enough(tokens, record);

    /// <summary>What a size shows, in order of preference: the record, "short chats only" below the coding floor, a real
    /// per-size estimate, else "memory measured when started".</summary>
    public static string Note(int tokens, ModelRecord? record, string? estimate)
    {
        if (Recorded(record?.At(tokens)) is { } recorded) return recorded;
        if (!Usable(tokens, record)) return TooSmall;
        return string.IsNullOrWhiteSpace(estimate) ? MeasuredWhenStarted : estimate;
    }
    /// <summary>"worked in 3 runs · peak 21.4K · 18.0 GiB measured", "ran out of room in 1 run", "didn't start: …", or null.</summary>
    public static string? Recorded(ContextRecord? r)
    {
        if (r == null) return null;
        string Runs(int n) => n + (n == 1 ? " run" : " runs");
        string memory = r.MemoryGiB is > 0 ? $" · {r.MemoryGiB:0.0} GiB measured" : "";
        if (r.Runs > 0)
        {
            int worked = r.Runs - r.RanOutOfRoom;
            var parts = new List<string>();
            if (worked > 0) parts.Add($"worked in {Runs(worked)}" + (r.PeakPromptTokens > 0 ? $" · peak {r.PeakPromptTokens / 1000d:0.0}K" : "") + memory);
            if (r.RanOutOfRoom > 0) parts.Add($"ran out of room in {Runs(r.RanOutOfRoom)}" + (worked == 0 ? memory : ""));
            return string.Join(" · ", parts);
        }
        if (r.Starts > 0 && r.StartFailures == r.Starts) return "didn't start: " + (r.LastStartError.Length > 0 ? r.LastStartError : "no error was reported");
        if (r.Starts > r.StartFailures) return "started · not run yet" + memory;
        return null;
    }
}

/// <summary>C2: the live strip beside the context counter and on the CLI status line: "Mason caught N", "X of Y checks
/// pass" (when a plan exists), tokens per second (only when the server reported it) and "used / window".</summary>
public static class CodeRunStrip
{
    public static string[] Parts(CodeSession session, int caught, bool context = true)
    {
        var parts = new List<string>();
        if (caught > 0) parts.Add($"Mason caught {caught}");
        if (TokensPerSecond(session) is { } speed) parts.Add($"{speed:0.0} tok/s");
        if (context && session.PromptTokens is int used && session.ContextTokens is int window && window > 0) parts.Add($"{ModelDeclaration.Tokens(used)} / {ContextSizes.Label(window)}");
        return parts.ToArray();
    }
    /// <summary>"Mason caught 3: 2 loops stopped, 1 JavaScript error", or null when nothing was caught.</summary>
    public static string? CaughtLine(IEnumerable<string> kinds)
    {
        var breakdown = CodeCaught.Breakdown(kinds.Select(k => new CodeCaught(k, null, default, ""))).ToArray();
        if (breakdown.Length == 0) return null;
        return $"Mason caught {breakdown.Sum(b => b.Count)}: " + string.Join(", ", breakdown.Select(b => Phrase(b.Kind, b.Count)));
    }
    /// <summary>A counted phrase for one kind: "2 loops stopped", "1 JavaScript error".</summary>
    public static string Phrase(string kind, int n)
    {
        string s(string one, string many) => n == 1 ? one : many;
        return n + " " + kind switch
        {
            CodeCaught.Format => s("malformed reply fixed", "malformed replies fixed"),
            CodeCaught.EarlyFinish => s("early finish rejected", "early finishes rejected"),
            CodeCaught.ScriptError => s("JavaScript error", "JavaScript errors"),
            CodeCaught.Loop => s("loop stopped", "loops stopped"),
            CodeCaught.LoopWarned => s("loop warned", "loops warned"),
            CodeCaught.EscapedWrite => s("escaped write refused", "escaped writes refused"),
            CodeCaught.PathFix => s("path corrected", "paths corrected"),
            CodeCaught.StaleEdit => s("re-read of a changed file", "re-reads of changed files"),
            CodeCaught.CheckFailed => s("failed check handed back", "failed checks handed back"),
            CodeCaught.TypeNote => s("type error report", "type error reports"),
            CodeCaught.RecoveredCall => s("tool call recovered", "tool calls recovered"),
            CodeCaught.Compaction => s("context compaction", "context compactions"),
            _ => kind.Replace('_', ' ')
        };
    }
    /// <summary>The speed of the last reply, as the conversation shows it; null when there is none.</summary>
    public static double? TokensPerSecond(CodeSession session) =>
        Speed(session.Turns.LastOrDefault(t => t.PerformanceSummary.Length > 0)?.PerformanceSummary, "");
    /// <summary>The speed a run puts on its model's record: what the server itself timed for the last reply of the request
    /// that began at <paramref name="firstActivity"/>. Null when the server gave none: an average over the whole request
    /// is not a writing speed, and an earlier request may have been another model's.</summary>
    public static double? RunSpeed(CodeSession session, int firstActivity)
    {
        int asked = session.Turns.FindLastIndex(t => t.Role == "user" && t.FirstActivity >= firstActivity);
        return asked < 0 ? null : Speed(session.Turns.Skip(asked + 1).LastOrDefault(t => t.PerformanceSummary.Contains(Timed, StringComparison.Ordinal))?.PerformanceSummary, Timed);
    }
    /// <summary>What a reply's figures say when the server timed the writing itself.</summary>
    const string Timed = " generation";
    /// <summary>The number in front of "tok/s" (and <paramref name="after"/>), whichever decimal mark the figures were written with.</summary>
    static double? Speed(string? figures, string after)
    {
        var match = System.Text.RegularExpressions.Regex.Match(figures ?? "", @"(\d+(?:[.,]\d+)?) tok/s" + System.Text.RegularExpressions.Regex.Escape(after));
        return match.Success && double.TryParse(match.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
