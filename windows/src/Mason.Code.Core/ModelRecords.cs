using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mason.Code;

public sealed class CodingJobRecord { public int Runs { get; set; } public int Completed { get; set; } public int NeedsVerification { get; set; } public int Stopped { get; set; } public int Failed { get; set; } }
public sealed class VisualJobRecord { public int Looks { get; set; } public int Yes { get; set; } public int No { get; set; } public int Unsure { get; set; } }
public sealed class ComputerUseJobRecord { public int Steps { get; set; } public int Worked { get; set; } }
/// <summary>H1: helpers the model ran with delegate_task, and how many finished their task.</summary>
public sealed class HelperJobRecord { public int Runs { get; set; } public int Done { get; set; } }
public sealed class ModelJobRecords
{
    public CodingJobRecord Coding { get; set; } = new();
    public VisualJobRecord Visual { get; set; } = new();
    public ComputerUseJobRecord ComputerUse { get; set; } = new();
    public HelperJobRecord Helper { get; set; } = new();
    /// <summary>Mason's coding test (shared/model-test): the latest result and how many runs, or null when never tested.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TestRecord? Test { get; set; }
}
public sealed class ToolRecord { public int Ok { get; set; } public int Failed { get; set; } }
public sealed class ContextRecord
{
    public int Starts { get; set; }
    public int StartFailures { get; set; }
    public string LastStartError { get; set; } = "";
    public double? MemoryGiB { get; set; }
    public int Runs { get; set; }
    public int PeakPromptTokens { get; set; }
    public int Compactions { get; set; }
    public int RanOutOfRoom { get; set; }
}
/// <summary>Mason's coding test (shared/model-test): how many times it ran and the latest result. The same JSON shape on
/// every platform: {"runs","finished","seconds","toolsRight","toolsWrong","toolsFixed","passing","of","tokensPerSecond","at"}.</summary>
public sealed class TestRecord
{
    public int Runs { get; set; }
    public bool Finished { get; set; }
    public double Seconds { get; set; }
    public int ToolsRight { get; set; }
    public int ToolsWrong { get; set; }
    public int ToolsFixed { get; set; }
    public int Passing { get; set; }
    public int Of { get; set; } = 4;
    public double? TokensPerSecond { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}
public sealed class ModelRecord
{
    public string Name { get; set; } = "";
    public ModelJobRecords Jobs { get; set; } = new();
    public Dictionary<string, ToolRecord> Tools { get; set; } = [];
    public Dictionary<string, int> Caught { get; set; } = [];
    public Dictionary<string, ContextRecord> Contexts { get; set; } = [];
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
    [JsonIgnore] public bool Empty => Jobs.Coding.Runs == 0 && Jobs.Visual.Looks == 0 && Jobs.ComputerUse.Steps == 0 && Jobs.Test == null;
    public ContextRecord? At(int tokens) => Contexts.GetValueOrDefault(tokens.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
/// <summary>One row of the image-model chooser. Local means a library file that "Use" starts first.</summary>
public sealed record ImageChoice(string Name, string Key, string Record, bool Local, int Index);

public sealed class ModelRecordFile
{
    public int Version { get; set; } = 1;
    public Dictionary<string, ModelRecord> Models { get; set; } = [];
}

/// <summary>What one run adds to a model's record. Built from the session's activities by <see cref="ModelRecords.FromRun"/>.</summary>
public sealed record ModelRunDelta
{
    public string Outcome { get; init; } = "";   // completed, needsVerification, stopped, failed, or "" (not a coding run)
    public Dictionary<string, (int Ok, int Failed)> Tools { get; init; } = [];
    public Dictionary<string, int> Caught { get; init; } = [];
    public int VisualLooks { get; init; }
    public int VisualYes { get; init; }
    public int VisualNo { get; init; }
    public int VisualUnsure { get; init; }
    public int ComputerSteps { get; init; }
    public int ComputerWorked { get; init; }
    public int HelperRuns { get; init; }
    public int HelperDone { get; init; }
    public int? ContextTokens { get; init; }
    public int PeakPromptTokens { get; init; }
    public int Compactions { get; init; }
    public bool RanOutOfRoom { get; init; }
}

/// <summary>Mason's own record of how each model did here: runs, tools, problems caught and each context size it ran
/// at. Persisted in model-records.json in the data home, the same shape on every platform. Writes re-read the file
/// under a lock file and replace it atomically, so the app and the CLI can both update it.</summary>
public static class ModelRecords
{
    public const string FileName = "model-records.json";
    public const int AgentMinimumContext = 16384, SuggestedContext = 131072;
    static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DictionaryKeyPolicy = null, WriteIndented = true };
    static readonly object Gate = new();

    // ---- keys ------------------------------------------------------------------------------------------------------

    /// <summary>Lowercased GGUF file name for a local model, or "endpoint|model id" for a connection.</summary>
    public static string Key(string? localPath, string endpoint, string modelId) =>
        !string.IsNullOrWhiteSpace(localPath) ? Path.GetFileName(localPath.TrimEnd('\\', '/')).ToLowerInvariant() : endpoint.Trim().TrimEnd('/').ToLowerInvariant() + "|" + modelId;

    /// <summary>The key for a saved connection: a model Mason started has a launch recipe (model-launches/ID.json) that
    /// names its file; anything else is keyed by endpoint and model id.</summary>
    public static string KeyForConnection(string dataRoot, Guid profileId, string endpoint, string modelId) => Key(LaunchedFile(dataRoot, profileId), endpoint, modelId);

    /// <summary>The model file a managed connection serves, from its launch recipe, or null.</summary>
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

    internal static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temp, text); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    /// <summary>Runs <paramref name="work"/> while holding NAME.lock in the data home, retrying for up to five seconds
    /// while another process (the app or the CLI) holds it.</summary>
    internal static void WithFileLock(string dataRoot, string name, Action work)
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
                var file = Load(dataRoot);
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
        "search_text" or "search_files" or "search_next" or "navigate_code" or "semantic_search" or "repository_map" or "inspect_symbol" => "search",
        "create_file" or "write_file" or "create_directory" or "edit_file" or "apply_edits" or "apply_patch" or "replace_file" => "edit",
        "run_command" or "run_shell" or "run_workflow" or "start_job" or "stop_job" or "start_terminal" or "terminal_input" or "terminal_stop" => "command",
        "open_preview" or "verify_acceptance" or "check_page" => "page",
        "computer_use" or "desktop_observe" or "desktop_visual" or "desktop_act" => "desktop",
        "web_fetch" or "web_search" or "read_documentation" => "web",
        "ask_user" or "request_access" or "suggest_note" or "update_plan" or "delegate_readonly" or "delegate_task" or "mcp_tools" or "mcp_call" or "enable_tools" or "finish" => "other",
        _ => null
    };

    /// <summary>The outcome bucket for an ending code (see <see cref="CodeRunEnding"/>).</summary>
    public static string Outcome(string? endingCode, string state) => (endingCode ?? CodeRunEnding.FromState(state)) switch
    {
        CodeRunEnding.Done => "completed",
        CodeRunEnding.Unverified => "needsVerification",
        // A loop or stuck model was stopped by Mason with its work kept: stopped, not a failure of the run.
        CodeRunEnding.Stopped or CodeRunEnding.StepLimit or CodeRunEnding.TimeLimit or CodeRunEnding.ModelDropped or CodeRunEnding.Question or CodeRunEnding.ModelLoop or CodeRunEnding.ModelStuck => "stopped",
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
        int looks = 0, yes = 0, no = 0, unsure = 0, steps = 0, worked = 0, compactions = 0;
        foreach (var a in activities)
        {
            if (a.Tool == "context_compaction" && a.State == "Completed") compactions++;
            // A look counts only when a judge gave a verdict; "no model that reads images" is not a look.
            if (a.Tool == "visual_check" && a.State is "Completed" or "Failed")
                switch (Verdict(a))
                {
                    case "yes": looks++; yes++; break;
                    case "no": looks++; no++; break;
                    case "unsure": looks++; unsure++; break;
                }
            if (a.Tool is "computer_use" or "desktop_act" && a.State is "Completed" or "Failed") { steps++; if (a.State == "Completed") worked++; }
            if (Family(a.Tool) is not { } family || a.State is not ("Completed" or "Failed")) continue;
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
            Tools = tools, Caught = caught, VisualLooks = looks, VisualYes = yes, VisualNo = no, VisualUnsure = unsure, ComputerSteps = steps, ComputerWorked = worked,
            ContextTokens = session.ContextTokens is > 0 ? session.ContextTokens : null,
            PeakPromptTokens = Math.Max(peakPromptTokens ?? 0, session.PromptTokens ?? 0), Compactions = compactions,
            RanOutOfRoom = RanOutOfRoom(compactions, failure ?? session.Detail)
        };
    }
    static string Verdict(CodeActivity a)
    {
        foreach (var text in new[] { a.Result, a.Arguments })
        {
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{')) continue;
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("verdict", out var v) && v.ValueKind == JsonValueKind.String) return v.GetString()!.ToLowerInvariant();
            }
            catch (JsonException) { }
        }
        return "";
    }

    /// <summary>Adds a run to a record. Visual and computer-use counts go to <paramref name="visual"/> when a separate
    /// visual model did that work, else to the coding model's record.</summary>
    public static void Apply(ModelRecord record, ModelRunDelta run, bool includeVisual = true, bool includeCoding = true)
    {
        if (includeCoding)
        {
            var coding = record.Jobs.Coding;
            if (run.Outcome.Length > 0)
            {
                coding.Runs++;
                switch (run.Outcome)
                {
                    case "completed": coding.Completed++; break;
                    case "needsVerification": coding.NeedsVerification++; break;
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
            record.Jobs.Helper.Runs += run.HelperRuns; record.Jobs.Helper.Done += run.HelperDone;
            if (run.ContextTokens is { } tokens && run.Outcome.Length > 0)
            {
                var key = tokens.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!record.Contexts.TryGetValue(key, out var context)) record.Contexts[key] = context = new();
                context.Runs++; context.PeakPromptTokens = Math.Max(context.PeakPromptTokens, run.PeakPromptTokens);
                context.Compactions += run.Compactions; if (run.RanOutOfRoom) context.RanOutOfRoom++;
            }
        }
        if (includeVisual)
        {
            var visual = record.Jobs.Visual;
            visual.Looks += run.VisualLooks; visual.Yes += run.VisualYes; visual.No += run.VisualNo; visual.Unsure += run.VisualUnsure;
            record.Jobs.ComputerUse.Steps += run.ComputerSteps; record.Jobs.ComputerUse.Worked += run.ComputerWorked;
        }
    }

    /// <summary>Called by every host (app, CLI, CLI exec and tasks) at the end of each run. Never throws: a record that
    /// cannot be written is not a reason to fail the run.</summary>
    public static void Update(string dataRoot, string key, string name, ModelRunDelta run, string? visualKey = null, string visualName = "")
    {
        try
        {
            bool separate = visualKey != null && visualKey != key;
            Change(dataRoot, key, name, record => Apply(record, run, includeVisual: !separate));
            if (separate && (run.VisualLooks > 0 || run.ComputerSteps > 0)) Change(dataRoot, visualKey!, visualName, record => Apply(record, run, includeCoding: false));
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

    /// <summary>Records one coding-test result: the run count goes up by one and the other fields become this run's.</summary>
    public static ModelRecord RecordTest(string dataRoot, string key, string name, TestRecord result) =>
        Change(dataRoot, key, name, record =>
        {
            int runs = (record.Jobs.Test?.Runs ?? 0) + 1;
            record.Jobs.Test = new()
            {
                Runs = runs, Finished = result.Finished, Seconds = Math.Round(result.Seconds, 1), ToolsRight = result.ToolsRight, ToolsWrong = result.ToolsWrong,
                ToolsFixed = result.ToolsFixed, Passing = result.Passing, Of = result.Of, TokensPerSecond = result.TokensPerSecond is { } t ? Math.Round(t, 1) : null, At = result.At
            };
        });

    // ---- words shown for a record ---------------------------------------------------------------------------------

    public const string NotTried = "Declared · not tried yet", NotDeclared = "Not declared", ActionFormat = "Works through Mason's action format";
    public const string EmptyRecord = "No runs yet. This fills in as you use the model.";

    /// <summary>B2: the jobs a model can take and their state. Once a job has any record, "not tried yet" never shows again.</summary>
    public static (string Job, string State, bool Can)[] Jobs(ModelDeclaration? declared, ModelRecord? record)
    {
        var coding = record?.Jobs.Coding; var visual = record?.Jobs.Visual; var computer = record?.Jobs.ComputerUse;
        bool images = declared?.ReadsImages == true;
        string Coding() => coding is { Runs: > 0 } c ? $"Completed {c.Completed} of {c.Runs} {(c.Runs == 1 ? "run" : "runs")}" : declared?.ToolCalls == true ? NotTried : ActionFormat;
        string Visual() => visual is { Looks: > 0 } v ? $"Looked at {v.Looks} {(v.Looks == 1 ? "page" : "pages")}" : images ? NotTried : NotDeclared;
        string Computer() => computer is { Steps: > 0 } s ? $"{s.Worked} of {s.Steps} steps worked" : images ? NotTried : NotDeclared;
        (string, string, bool)[] jobs = [("Coding agent", Coding(), true), ("Visual checks", Visual(), images || visual is { Looks: > 0 }), ("Computer use", Computer(), images || computer is { Steps: > 0 })];
        // H1: helpers appear once the model has run one, with its record.
        return record?.Jobs.Helper is { Runs: > 0 } h ? [.. jobs, ("Helpers", $"Finished {h.Done} of {h.Runs} helper {(h.Runs == 1 ? "task" : "tasks")}", true)] : jobs;
    }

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
    /// <summary>B6: a model's record for one job ("visual" or "computerUse"), or "not tried for this yet".</summary>
    public static string JobRecord(ModelRecord? record, string job) => job == "computerUse"
        ? record is { Jobs.ComputerUse.Steps: > 0 } c ? $"{c.Jobs.ComputerUse.Worked} of {c.Jobs.ComputerUse.Steps} steps worked" : "not tried for this yet"
        : record is { Jobs.Visual.Looks: > 0 } v ? $"Looked at {v.Jobs.Visual.Looks} {(v.Jobs.Visual.Looks == 1 ? "page" : "pages")}" : "not tried for this yet";

    /// <summary>B6: every model the user has that declares image input, saved connections and local library models
    /// alike, one row per record key (a connection to a local file is the same model, and is listed once, as the
    /// connection, since it is ready to use). <see cref="ImageChoice.Index"/> points back into the candidates.</summary>
    public static ImageChoice[] ImageChoices(IReadOnlyList<(string Name, string Key, bool ReadsImages, bool Local)> candidates, IReadOnlyDictionary<string, ModelRecord> records, string job) =>
        candidates.Select((c, i) => (c, i)).Where(x => x.c.ReadsImages).OrderBy(x => x.c.Local ? 1 : 0).DistinctBy(x => x.c.Key)
            .Select(x => new ImageChoice(x.c.Name, x.c.Key, JobRecord(records.GetValueOrDefault(x.c.Key), job), x.c.Local, x.i)).ToArray();

    public static string RecordTitle(ModelRecord? record) => record is { Jobs.Coding.Runs: > 0 and var n } ? $"Track record here · from your last {n} {(n == 1 ? "run" : "runs")}" : "Track record here";
}

/// <summary>B5: which context size to suggest and what to say under each size. Agent minimum 16K; 128K (harness-speed §4) suggested when
/// it fits, else the largest size of at least 16K that fits. A size the model already ran at shows what happened there.</summary>
public static class ContextAdvice
{
    public const string TooSmall = "too small for the agent", MeasuredWhenStarted = "memory measured when started";

    /// <summary>A size below 16K is usable only when the record shows a run there that did not run out of room.</summary>
    public static bool Usable(int tokens, ModelRecord? record) =>
        tokens >= ModelRecords.AgentMinimumContext || record?.At(tokens) is { Runs: > 0 } r && r.RanOutOfRoom < r.Runs;

    /// <summary>The size to suggest. <paramref name="fits"/> says whether a size fits in free memory (null: unknown).
    /// A recorded start at a size counts as fitting; a recorded failure to start as not fitting.</summary>
    public static (int? Tokens, bool Known) Suggest(IReadOnlyList<int> sizes, Func<int, bool?> fits, ModelRecord? record = null)
    {
        bool? Fits(int t)
        {
            if (record?.At(t) is { } r)
            {
                if (r.Runs > 0 && r.RanOutOfRoom < r.Runs || r.Starts > r.StartFailures) return true;
                if (r.Starts > 0 && r.StartFailures == r.Starts) return false;
            }
            return fits(t);
        }
        var usable = sizes.Where(t => Usable(t, record) && t <= ModelRecords.SuggestedContext).OrderByDescending(t => t).ToArray();
        if (usable.Contains(ModelRecords.SuggestedContext) && Fits(ModelRecords.SuggestedContext) == true) return (ModelRecords.SuggestedContext, true);
        foreach (var t in usable) if (Fits(t) == true) return (t, true);
        // Nothing is known to fit: suggest the smallest size the agent can use and let the start measure it.
        var floor = usable.Where(t => Fits(t) != false).OrderBy(t => t).FirstOrDefault();
        return floor > 0 ? (floor, false) : (null, false);
    }

    /// <summary>What a size shows, in order of preference: the record, "too small for the agent" below 16K, a real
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
        var plan = session.Turns.LastOrDefault(t => t.Role == "user" && t.Acceptance != null)?.Acceptance;
        if (plan is { Checks.Count: > 0 } && plan.Results.Count > 0) parts.Add($"{plan.Results.Count(r => r.Passed)} of {plan.Checks.Count} checks pass");
        if (TokensPerSecond(session) is { } speed) parts.Add($"{speed:0.0} tok/s");
        if (context && session.PromptTokens is int used && session.ContextTokens is int window && window > 0) parts.Add($"{ModelDeclaration.Tokens(used)} / {ModelDeclaration.Tokens(window)}");
        return parts.ToArray();
    }
    /// <summary>The checks headline. While the run is going, checks that have not run yet are planned, not missed;
    /// "not run" is said only after the run ended without running them.</summary>
    public static string ChecksHeadline(int planned, int ran, int passed, bool running)
    {
        string Checks(int n) => n + (n == 1 ? " check" : " checks");
        if (ran == 0 && planned > 0) return running ? Checks(planned) + " planned · run when the work is done" : Checks(planned) + " not run · the request stopped before checking";
        return $"{passed} of {planned} checks passed" + (running && ran < planned ? $" · {planned - ran} still to run" : "");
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
            CodeCaught.EscapedWrite => s("escaped write refused", "escaped writes refused"),
            CodeCaught.PathFix => s("path corrected", "paths corrected"),
            CodeCaught.StaleEdit => s("re-read of a changed file", "re-reads of changed files"),
            CodeCaught.CheckFailed => s("failed check handed back", "failed checks handed back"),
            CodeCaught.VisualNo => s("visual check said no", "visual checks said no"),
            CodeCaught.Regression => s("breaking change blocked", "breaking changes blocked"),
            CodeCaught.TypeNote => s("type error report", "type error reports"),
            CodeCaught.RecoveredCall => s("tool call recovered", "tool calls recovered"),
            CodeCaught.Compaction => s("context compaction", "context compactions"),
            _ => kind.Replace('_', ' ')
        };
    }
    /// <summary>The generation speed of the last reply, read from what the server reported; null when it did not.</summary>
    public static double? TokensPerSecond(CodeSession session)
    {
        var summary = session.Turns.LastOrDefault(t => t.PerformanceSummary.Length > 0)?.PerformanceSummary ?? "";
        var match = System.Text.RegularExpressions.Regex.Match(summary, @"(\d+(?:\.\d+)?) tok/s");
        return match.Success && double.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
