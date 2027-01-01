using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// The interactive terminal session: type a request, watch tool activity, approve edits and commands, inspect diffs.
/// It drives the same engine, model adapter, approval rules, snapshots and custom commands as the desktop app.
/// All console input is read on the calling thread; the engine runs on the thread pool and hands approvals back through a queue.
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed partial class Interactive : IDisposable
{
    readonly string host;
    /// <summary>Where the current session works: the project, or a background run's worktree once it is continued.</summary>
    CodeWorkspace scope;
    /// <summary>The project this terminal was opened in; background runs and new sessions belong to it.</summary>
    readonly CodeWorkspace projectScope;
    CodeStore store;
    readonly Queue<(CodeApproval Request, TaskCompletionSource<bool> Answer)> approvals = new();
    CodeSession session;
    AiEndpointProfile? profile;
    Guid? pinnedProfile;
    bool needsModelChoice;
    string key = "", context = "", progress = "";
    CancellationTokenSource? run;
    int interrupts;
    readonly Stopwatch warned = new();

    Interactive(string host, CodeWorkspace scope, CodeStore store, CodeSession session) { this.host = host; this.scope = scope; projectScope = scope; this.store = store; this.session = session; Term.Project = scope.Root; }
    /// <summary>Makes another session current; a background run's session works in its worktree.</summary>
    void Switch(CodeSession next) { session = next; scope = Directory.Exists(next.Workspace) ? new CodeWorkspace(next.Workspace) : projectScope; Term.Project = scope.Root; }
    /// <summary>Makes a session of the /resume list current. One that another mason saved goes on in the store it is in, which
    /// only one of them has open at a time (docs/design/review-fixes.md §14).</summary>
    void Switch(CodeTerminalStores.Listed row)
    {
        bool here = row.Root == store.Root; var from = here ? store : CodeTerminalStores.Take(row.Root, host);
        if (from.Find(row.Row.Id) is not { } found)
        {
            var why = from.Unreadable.FirstOrDefault() ?? "That session is gone.";
            if (!here) from.Dispose();
            throw new InvalidOperationException(why);
        }
        using var last = here ? null : store;
        store = from; Switch(found);
    }
    /// <summary>Closes the store the terminal was in last.</summary>
    public void Dispose() => store.Dispose();
    /// <summary>Where the pictures of a run go: in the project, or in Mason's data folder when .mason/out leads out of the project.</summary>
    string? PicturesFolder() { try { return CodePaths.InMason(scope.Root, "out"); } catch (IOException) { return null; } }

    public static string DataHome() => Environment.GetEnvironmentVariable("MASON_DATA_HOME") ??
        (File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.flag")) ? Path.Combine(AppContext.BaseDirectory, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MasonAgent"));

    public const string Usage = """
        mason [--workspace PATH] [--resume [SESSION]] [--endpoint LOOPBACK --model ID]
              [--plan | --review | --edits | --auto | --full-access] [--trust]
          Opens the coding agent in the current folder (or --workspace). Without --endpoint and --model it
          uses the connections saved by Mason Agent. New sessions ask before each edit and command (--review).
          --full-access never asks before edits, commands or sites (saved deny rules still apply).
          The first time in a folder mason asks whether you trust it; --trust answers that beforehand.
        mason chat [--resume] [--endpoint LOOPBACK --model ID]
          Chat with a model, with web, skills and MCP tools. Shares its conversations with Mason Agent's Chat;
          --resume continues the latest one.
        mason discover [TEXT]
          Browse the models that are new on Hugging Face and fit this computer; with TEXT, prints a search
          in plain words, such as: mason discover reads images under 20 GB
        mason theme [blueprint|evergreen|graphite|kiln|retro-neon|tidepool|saffron|rosewood|ultraviolet|light|dark|system]
          Lists the theme families, or chooses one (or light, dark or system) for the CLI and Mason Agent.
        mason --run-due
          Starts every scheduled request that is due as a background task, then exits (for Task Scheduler).
        """;

    public static async Task<int> Start(string[] args)
    {
        if (args is ["--run-due"]) return RunDue();
        Term.Start();
        var values = new Dictionary<string, string>(StringComparer.Ordinal); var flags = new HashSet<string>(StringComparer.Ordinal); bool trust = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Unexpected argument: " + args[i]);
            var name = args[i][2..];
            if (name is "auto" or "edits" or "review" or "read-only" or "plan" or "full-access") { flags.Add(name == "plan" ? "read-only" : name); continue; }
            if (name == "trust") { trust = true; continue; }
            if (name == "resume" && (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))) { values["resume"] = ""; continue; }
            if (name is not ("workspace" or "endpoint" or "model" or "resume") || i + 1 >= args.Length || !values.TryAdd(name, args[++i]))
                throw new ArgumentException("Unknown or repeated option --" + name + ". Run mason --help.");
        }
        if (flags.Count > 1) throw new ArgumentException("Choose one of --plan, --review, --edits, --auto or --full-access.");
        if (values.ContainsKey("endpoint") != values.ContainsKey("model")) throw new ArgumentException("Use --endpoint and --model together.");

        var scope = new CodeWorkspace(values.GetValueOrDefault("workspace") ?? Environment.CurrentDirectory);
        string host = Path.GetFullPath(DataHome());
        if (CodePaths.Contains(scope.Root, host)) throw new ArgumentException("Open a project folder that does not contain Mason's own data folder.");
        CodeTrust.FirstStart(host);
        if (!Enter(host, scope.Root, trust)) return 0;
        // harness-speed §9: the session index lists them; only the session that is opened is read.
        var resumed = values.TryGetValue("resume", out var wanted) ? CodeTerminalStores.Resume(host, scope.Root, wanted) : null;
        var store = resumed?.Store ?? Open(host, scope.Root);
        var session = resumed?.Session ?? Fresh(store, scope.Root);

        using var app = new Interactive(host, scope, store, session);
        if (flags.Count == 1) app.SetPermission(flags.Single() switch { "full-access" => CodePermission.FullAccess, "auto" => CodePermission.Auto, "edits" => CodePermission.WorkspaceEdits, "read-only" => CodePermission.ReadOnly, _ => CodePermission.ReviewEdits });
        if (values.TryGetValue("endpoint", out var endpoint)) app.PinEndpoint(endpoint, values["model"]);
        try { return await app.Loop(resumed != null, resumed?.Note); }
        finally { await app.CloseDownloads(); app.StopAllModels(); CodeLanguageHelper.StopAll(); }
    }

    /// <summary>One store per project. A second terminal in the same project gets its own store because a store has a single writer.</summary>
    static CodeStore Open(string host, string workspace) => CodeTerminalStores.Open(host, workspace);
    /// <summary>Reuses an untouched session instead of leaving an empty one behind on every launch.</summary>
    /// <summary>The project's newest empty session, else a new one. Only sessions with no messages are read to check.</summary>
    static CodeSession Fresh(CodeStore store, string workspace)
    {
        foreach (var row in store.Summaries.Where(s => !s.Talked && s.Workspace.Equals(workspace, StringComparison.OrdinalIgnoreCase)))
            if (store.Find(row.Id) is { Turns.Count: 0, Activities.Count: 0 } empty) return empty;
        var session = store.New(workspace); session.Permission = CodePermission.ReviewEdits; session.Mode = "build"; store.Save(session);
        return session;
    }

    /// <param name="note">What to say about the session it starts with: newer ones that are open elsewhere.</param>
    async Task<int> Loop(bool resumed, string? note = null)
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; if (run is { } active) { try { active.Cancel(); } catch (ObjectDisposedException) { } } else Interlocked.Increment(ref interrupts); };
        if (profile == null) await SelectModel(null, quiet: true);
        Banner(resumed);
        if (note != null) Term.Line("  " + Term.Paint(Term.Dim, note));
        if (profile == null && !needsModelChoice) { if (Term.Interactive) SayUnread(); await FirstRun(); }
        while (true)
        {
            BackgroundNews();
            var input = await ReadInput();
            if (input == null) { Term.Line(); StillRunning(); return 0; }
            if (input.Length == 0) continue;
            try
            {
                if (input[0] == '/' && await Command(input) is { } handled) { if (!handled) { StillRunning(); return 0; } continue; }
                await Send(input);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Term.Line(Term.Paint(Term.Red, "✗ " + error.Message)); }
        }
    }

    void Banner(bool resumed)
    {
        var lines = new List<string>
        {
            Term.Paint(Term.Bold + Term.Accent, "Mason Agent") + Term.Paint(Term.Dim, "  ·  " + scope.Root),
            Term.Paint(Term.Dim, "model ") + (profile?.DisplayName ?? Term.Paint(Term.Yellow, needsModelChoice ? "choose with /model" : "none connected")) + Term.Paint(Term.Dim, "  ·  " + AccessLine() + "  ·  /help for commands"),
        };
        if (resumed) lines.Add(Term.Paint(Term.Dim, "resumed ") + session.Title + Term.Paint(Term.Dim, $"  ·  {session.Turns.Count(t => t.Role == "user")} requests  ·  {session.State}"));
        Term.Line();
        // In a wide colour terminal the app icon sits at the left with the session lines beside its middle.
        var picture = Term.Picture();
        if (picture.Length == 0) foreach (var line in lines) Term.Line("  " + line);
        else
        {
            int first = (picture.Length - lines.Count) / 2;
            for (int row = 0; row < picture.Length; row++)
                Term.Line("  " + picture[row] + (row >= first && row - first < lines.Count ? "   " + lines[row - first] : ""));
        }
        UpdateNotice();
        if (profile == null && !needsModelChoice && !Term.Interactive) NoModelHelp();
    }
    /// <summary>The cached update result as one dim line, then, in the background, old update downloads are cleared and
    /// the result is refreshed for next time. Never blocks or fails the start.</summary>
    void UpdateNotice()
    {
        var cached = CodeUpdates.Load(host);
        if (CodeUpdates.Newer(cached, CodeUpdates.CurrentVersion()) is { } latest) Term.Line("  " + Term.Paint(Term.Dim, "Mason " + latest + " is available: " + cached.Url));
        _ = Task.Run(() => { CodeUpdates.Tidy(host, CodeUpdates.CurrentVersion()); return CodeUpdates.Check(host); });
        RuntimeNotice();
    }
    void NoModelHelp()
    {
        Term.Line();
        Term.Line(Term.Paint(Term.Yellow, "  No local model is answering."));
        SayUnread();
        Term.Line("  /models lists the models on this computer and starts one · /models setup finds and downloads one that fits.");
        Term.Line("  /discover shows what is new and fits this computer.");
        Term.Line("  Or start a model in Mason Agent or your own OpenAI-compatible server on localhost, then type /model.");
    }
    // docs/design/access.md: the CLI shows the same level name as the app's access chip.
    string ModeName() => CodeAccess.Level(session).Name;
    void SetPermission(CodePermission permission)
    {
        CodeAccess.Apply(session, permission); store.Save(session);
    }

    // ---- input -------------------------------------------------------------------------------------------------

    /// <summary>Reads one request. A trailing backslash continues on the next line, and pasted multi-line text arrives as one request.</summary>
    async Task<string?> ReadInput(string? label = null)
    {
        var text = new StringBuilder();
        while (true)
        {
            Term.Line(text.Length == 0 ? ModelStatusLine() ?? "" : "");
            Term.Write(text.Length == 0 ? Term.Paint(Term.Dim, (label ?? AccessLine()) + " ") + Term.Paint(Term.Accent + Term.Bold, "› ") : Term.Paint(Term.Dim, "  … "));
            // Esc Esc on an empty prompt opens /rewind (steps-and-rewind.md §5).
            var start = text.Length == 0 && !PutBack(text) && label == null && Term.Interactive && Term.Ansi ? await FirstKey() : PromptStart.Typed;
            if (start == PromptStart.Rewind) { Term.Line(); return "/rewind"; }
            var line = start == PromptStart.Interrupt ? null : Console.ReadLine();
            if (line == null)
            {
                // Ctrl+C at the prompt ends ReadLine; the handler runs on another thread, so give it a moment to count.
                for (int waited = 0; waited < 400 && Volatile.Read(ref interrupts) == 0 && !Console.IsInputRedirected; waited += 20) await Task.Delay(20);
                if (Interlocked.Exchange(ref interrupts, 0) == 0 || Console.IsInputRedirected) return text.Length > 0 ? text.ToString().Trim() : null;
                // A second Ctrl+C soon after the first leaves; the console can deliver an empty line in between, so this is timed rather than counted.
                if (warned.IsRunning && warned.Elapsed < TimeSpan.FromSeconds(5)) return null;
                warned.Restart();
                Term.Line(); Term.Line(Term.Paint(Term.Dim, "  Press Ctrl+C again or type /exit to leave."));
                text.Clear(); continue;
            }
            if (line.Length > 0) warned.Reset();
            bool more = line.EndsWith('\\');
            text.Append(more ? line[..^1] : line);
            // Lines already waiting in the buffer came from a paste: keep them in this request.
            if (!more && !Console.IsInputRedirected) { await Task.Delay(25); more = Console.KeyAvailable; }
            if (!more) return text.ToString().Trim();
            text.Append('\n');
        }
    }
    static void DrainKeys() { if (Console.IsInputRedirected) return; while (Console.KeyAvailable) Console.ReadKey(true); }

    // ---- models ------------------------------------------------------------------------------------------------

    sealed record Candidate(AiEndpointProfile Profile, bool Alive);
    static readonly HttpClient Probe = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(2) };

    static List<AiEndpointProfile> Saved(string host) =>
        (CodeSavedFile.Read<List<AiEndpointProfile>>(Path.Combine(host, "ai-connections.json"), "The saved connections") ?? []).Where(p => p.ForChat && p.Model.Length > 0 && p.Endpoint.Length > 0).ToList();
    /// <summary>docs/design/review-fixes.md §26: why there are no saved connections although some may be saved.</summary>
    string? savedUnread;
    void SayUnread() { if (savedUnread != null) Term.Line(Term.Paint(Term.Yellow, "  " + savedUnread)); }
    List<AiEndpointProfile> Saved()
    {
        savedUnread = null;
        try { return Saved(host); }
        catch (IOException e) { savedUnread = e.Message; return []; }
    }
    static string Secret(AiEndpointProfile saved)
    {
        if (saved.Secret.Length == 0 || !OperatingSystem.IsWindows()) return "";
        var bytes = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(saved.Secret), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); } finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }
    /// <summary>True when the endpoint answers and lists the model. Only loopback endpoints and servers the user added (/remote) are contacted.</summary>
    static async Task<bool> Serves(AiEndpointProfile candidate, string secret)
    {
        try
        {
            var endpoint = LocalAiClient.ValidateEndpoint(candidate.Endpoint);
            // A server that is down is known at once from the listener table; dialling a closed port waits about 2 s.
            if (!LocalAiClient.Listening(endpoint)) return false;
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, "v1/models"));
            secret = RemoteModelServers.KeyFor(request.RequestUri!, secret); // §15
            if (secret.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            using var response = await Probe.SendAsync(request);
            if (!response.IsSuccessStatusCode) return false;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Array && data.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.Object &&
                    m.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == candidate.Model);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or ArgumentException or System.Security.Cryptography.CryptographicException) { return false; }
    }
    async Task<List<Candidate>> Candidates()
    {
        var saved = Saved();
        // Models this session loaded are connections too, and the one for a file wins over a stale saved entry.
        foreach (var live in Loaded.Reverse()) { saved.RemoveAll(p => p.Id == live.Profile.Id); saved.Insert(0, live.Profile); }
        var alive = await Task.WhenAll(saved.Select(async p => { try { return await Serves(p, Secret(p)); } catch (System.Security.Cryptography.CryptographicException) { return false; } }));
        return saved.Select((p, i) => new Candidate(p, alive[i])).ToList();
    }
    void PinEndpoint(string endpoint, string model)
    {
        profile = new AiEndpointProfile { Name = model, Endpoint = LocalAiClient.ValidateEndpoint(endpoint).AbsoluteUri, Model = model };
        pinnedProfile = profile.Id;
    }

    // Check once per user request, before consuming attachments, writing the turn or starting tools.
    async Task<bool> EnsureModel()
    {
        if (profile == null) return await SelectModel(null);
        if (await Serves(profile, key)) return true;
        if (profile.Id != pinnedProfile && !profile.Remote && key.Length == 0)
        {
            if (await SelectModel(null, quiet: true)) return true;
            if (needsModelChoice) return false;
        }
        Term.Line(Term.Paint(Term.Yellow, "  " + profile.DisplayName + " is not answering at " + profile.Endpoint + ". Start it, or choose another with /model."));
        return false;
    }

    /// <summary>Restore by connection ID. Only an explicit /model command matches by number or name.</summary>
    async Task<bool> SelectModel(string? wanted, bool quiet = false)
    {
        var all = await Candidates();
        needsModelChoice = false;
        Candidate? pick;
        if (wanted is { Length: > 0 })
            pick = int.TryParse(wanted, out var number) && number >= 1 && number <= all.Count ? all[number - 1]
                : all.FirstOrDefault(c => c.Profile.DisplayName.Contains(wanted, StringComparison.OrdinalIgnoreCase) || c.Profile.Model.Contains(wanted, StringComparison.OrdinalIgnoreCase));
        else
        {
            var previous = profile?.Id ?? conversation?.ProfileId ?? session.Model;
            pick = all.FirstOrDefault(c => c.Alive && c.Profile.Id == previous);
            if (pick == null)
            {
                var available = all.Where(c => c.Alive && !c.Profile.Remote && c.Profile.Secret.Length == 0)
                    .DistinctBy(c => c.Profile.Id).ToArray();
                if (available.Length > 1)
                {
                    needsModelChoice = true;
                    Term.Line(Term.Paint(Term.Yellow, "  Several local models are running. Choose one with /model NUMBER."));
                    return false;
                }
                pick = available.SingleOrDefault();
            }
        }
        if (pick == null)
        {
            if (!quiet) { if (wanted is { Length: > 0 }) Term.Line(Term.Paint(Term.Yellow, "  " + (savedUnread ?? "No saved connection matches \"" + wanted + "\"."))); else NoModelHelp(); }
            return false;
        }
        if (!pick.Alive && !quiet) Term.Line(Term.Paint(Term.Yellow, "  " + pick.Profile.DisplayName + " is not answering yet; it will be used once its server is running."));
        if (string.IsNullOrEmpty(wanted) && profile != null)
            Term.Line(Term.Paint(Term.Dim, "  Using " + pick.Profile.DisplayName + " at " + pick.Profile.Endpoint + "."));
        pinnedProfile = string.IsNullOrEmpty(wanted) ? null : pick.Profile.Id;
        profile = pick.Profile; key = Secret(pick.Profile); session.Model = pick.Profile.Id; store.Save(session);
        if (conversation != null && conversation.ProfileId != profile.Id) { conversation.ProfileId = profile.Id; SaveChats(); }
        return true;
    }
    async Task ListModels()
    {
        var all = await Candidates();
        if (all.Count == 0) { NoModelHelp(); return; }
        Term.Line();
        for (int i = 0; i < all.Count; i++)
        {
            var c = all[i]; bool current = profile?.Id == c.Profile.Id;
            Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {(c.Alive ? Term.Paint(Term.Green, "●") : Term.Paint(Term.Dim, "○"))} {(current ? Term.Paint(Term.Bold, c.Profile.DisplayName) : c.Profile.DisplayName)}" +
                Term.Paint(Term.Dim, "  " + c.Profile.Endpoint + (c.Profile.Remote ? "  remote" : "") + (c.Alive ? "" : "  not running") + (current ? "  ← current" : "")));
            // What it declares and how it did here, in one line: "Calls tools · Up to 32K context · completed 3 of 4 runs".
            var (groups, _) = ModelAbilities.Describe(c.Profile);
            var record = ModelRecords.Find(host, ModelAbilities.KeyFor(c.Profile, host));
            var chips = groups.SelectMany(g => g.Chips).Distinct().Take(4).ToArray();
            string history = record is { Jobs.Coding.Runs: > 0 } r ? $"completed {r.Jobs.Coding.Completed} of {r.Jobs.Coding.Runs} runs" : "no runs yet";
            Term.Line(Term.Paint(Term.Dim, "        " + (chips.Length > 0 ? string.Join(" · ", chips) : ModelDeclaration.NotDeclared) + " · " + history));
        }
        SayUnread();
        Term.Line(Term.Paint(Term.Dim, "  Choose with /model NUMBER or /model NAME. /models lists the files on this computer."));
    }

    /// <summary>The model one request works with, from its first step to its review.</summary>
    SessionModel Models() => new(new CodeLocalModel(profile!, key, CodeThinking.ForCode(session), value => context = value, progress: value => progress = value), host, value => progress = value);

    // ---- running a request -------------------------------------------------------------------------------------

    async Task Send(string input, bool resume = false, Func<CodeEngine, Task>? custom = null)
    {
        // design-tools.md §4.7: what was done to this session in Mason Agent (comments, knob keeps, Build it) is here too.
        TakeFromApp();
        if (BackgroundLive(session)) { Term.Line(Term.Paint(Term.Yellow, "  This run is working in the background. /bg open watches it; continue it once it is done.")); return; }
        if (!Enter(host, session.Workspace)) return;
        // asks.md §5: a bare number answers the open question or access request with that answer.
        if (CodeAsks.Pick(session.Ask, input) is { } picked)
        {
            if (picked.Level is { } level)
            {
                CodeAccess.Apply(session, level); store.Save(session);
                Term.Line(Term.Paint(Term.Dim, "  Access: " + CodeAccess.Level(session).Name));
            }
            input = picked.Message;
            Term.Line(Term.Paint(Term.Dim, "  › " + input));
        }
        if (!await EnsureModel()) return;
        AttachMentions(input);
        // harness-like-codex-claude.md §1: no step limit unless one is set with /steps.
        session.ActionLimit = CodeStepLimit.ForRun(DataHome());
        using var cancellation = new CancellationTokenSource(); run = cancellation; progress = "";
        int shown = session.Activities.Count, first = shown, turns = session.Turns.Count;
        Exception? failure = null;
        var model = Models();
        var engine = new CodeEngine(store, model, (request, token) =>
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => answer.TrySetCanceled(token));
            lock (approvals) approvals.Enqueue((request, answer));
            return answer.Task;
        }, () => { }, error => failure = error) { ModelName = NameOf(profile!), ComputerShots = PicturesFolder(), OfferImages = Term.Interactive ? (_, token) => OfferImages(token) : null };
        var clock = Stopwatch.StartNew(); bool stopping = false; int peakPrompt = 0; var runStarted = DateTimeOffset.UtcNow; var runProfile = profile!;
        // The live turn prints as it happens (live-runs.md); the working row stays on the one status line.
        var printer = new LivePrinter(id => { try { return session.Activities.LastOrDefault(a => a.Id == id); } catch (InvalidOperationException) { return null; } }, activity => ShowDetails(session, activity));
        Term.Cursor(false);
        // What the run before said is printed already; this one's words begin with its own live turn.
        session.Live = null;
        // Notes pinned with /comment (or by /review changes) travel with this request, as they do in the app.
        // Continue (harness-speed §8) resumes through the engine; anything else is a new request.
        var work = custom != null ? Task.Run(() => custom(engine)) : resume && CodeEngine.CanContinue(session) ? Task.Run(() => engine.Continue(session, cancellation.Token)) : Task.Run(() => engine.Run(session, input, cancellation.Token, includeReview: (session.ReviewComments.Count > 0 || session.DesignComments.Count > 0) && !input.Trim().Equals("/queue", StringComparison.OrdinalIgnoreCase)));
        try
        {
            while (!work.IsCompleted)
            {
                (CodeApproval Request, TaskCompletionSource<bool> Answer)? waiting = null;
                lock (approvals) if (approvals.Count > 0) waiting = approvals.Dequeue();
                if (waiting is { } ask)
                {
                    Pump(printer, ref shown); Term.Status(""); Term.Cursor(true);
                    ask.Answer.TrySetResult(Approve(ask.Request, cancellation.Token));
                    Term.Cursor(false);
                    continue;
                }
                TaskCompletionSource? looking = null;
                lock (imageAsks) if (imageAsks.Count > 0) looking = imageAsks.Dequeue();
                if (looking != null)
                {
                    Pump(printer, ref shown); Term.Status(""); Term.Cursor(true);
                    await AskForImages(model, engine, cancellation.Token);
                    runProfile = profile!; looking.TrySetResult();
                    Term.Cursor(false);
                    continue;
                }
                // run-fixes.md §2: a line typed during the run is sent at Enter (the model reads it at its next step) and
                // printed at once; Esc clears what is typed, or stops the run when nothing is. A pasted text is one message.
                var keys = Term.Interactive ? Term.Keys() : [];
                for (int at = 0; at < keys.Count; at++)
                {
                    var key = keys[at];
                    if (key.Key == ConsoleKey.Escape) { if (!Typed.Empty) Typed.Clear(); else if (!stopping) cancellation.Cancel(); continue; }
                    if (CodeTypedAhead.IsEnter(key) && at == keys.Count - 1 && !MoreFollows())
                    {
                        var line = Typed.Message;
                        if (line.Length == 0) Typed.Clear();
                        if (line.Length == 0 || stopping) continue;
                        Pump(printer, ref shown); Term.Status("");
                        try { engine.SendWhileRunning(session, line, steer: true); Typed.Clear(); Term.Line("  " + Term.Paint(Term.Accent + Term.Bold, CodeSteer.CliLine(line)) + " " + Term.Paint(Term.Dim, CodeSteer.CliNote)); }
                        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException) { Term.Line(Term.Paint(Term.Yellow, "  " + error.Message)); }
                        continue;
                    }
                    Typed.Add(key);
                }
                if (cancellation.IsCancellationRequested && !stopping) { stopping = true; Pump(printer, ref shown); Term.Line(Term.Paint(Term.Dim, "  Stopping…")); }
                Pump(printer, ref shown);
                if (session.PromptTokens is int seen) peakPrompt = Math.Max(peakPrompt, seen);
                var live = session.Live?.Snapshot();
                // computer-use.md §4.5 (board D): while Mason uses an app the status line says so.
                if (!Typed.Empty) Term.Status(TypedLine("Enter sends"));
                else if (CodeComputer.Current(session.Id) is { } usingApp) Term.Status("  " + Term.Paint(Term.Accent, CodeComputerText.StatusLine(usingApp)));
                else Term.Status((live != null ? printer.Status(live, Doing()) : $"  {Term.Spinner} {Term.Clock(clock.Elapsed.TotalSeconds)}  {Doing()}") + $"{Strip(runStarted)}  ·  Esc to stop");
                await Task.Delay(33);
            }
        }
        finally { run = null; Term.Status(""); Term.Cursor(true); lock (approvals) approvals.Clear(); lock (imageAsks) imageAsks.Clear(); }
        try { await work; } catch (OperationCanceledException) { } catch (Exception error) { failure ??= error; }
        // docs/design/review-fixes.md §18: a message that could not be sent goes back to the prompt. One that is too long stays above.
        if (failure != null && work.IsFaulted && custom == null && !resume && session.Turns.Count == turns)
        {
            Term.Line("  " + Term.Paint(Term.Red, "✗ Not sent"));
            foreach (var line in Wrap(failure.Message, Term.Width - 6)) Term.Line("    " + Term.Paint(Term.Dim, line));
            if (Term.Interactive && input.Length <= CodeEngine.MessageLimit) Typed.Return(input);
            return;
        }
        Pump(printer, ref shown, final: true);
        ModelAbilities.RecordRun(session, runProfile, first, runStarted, peakPrompt, failure?.Message, dataRoot: host);
        Outcome(first, turns, clock.Elapsed, failure, printer);
        // The answer to an open question is typed at the prompt.
        if (session.Ask != null) ComesIntoView(below: true);
        OfferSuggestedNote();
    }

    /// <summary>The live strip on the status line: problems Mason caught, checks passing, speed and context use.</summary>
    string Strip(DateTimeOffset since)
    {
        try
        {
            var parts = CodeRunStrip.Parts(session, ModelAbilities.CaughtSince(session, since).Count());
            return parts.Length == 0 ? "" : "  ·  " + string.Join("  ·  ", parts);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException) { return ""; }   // the engine changed a list while this thread read it
    }

    /// <summary>What the status line says: the model's streamed words, then the running tool, then the engine's own detail.</summary>
    string Doing()
    {
        int room = Math.Max(20, Term.Width - 36);
        var live = session.LiveMessage;
        if (live.Length > 0) { live = live.ReplaceLineEndings(" ").Trim(); return live.Length > room ? "…" + live[^(room - 1)..] : live; }
        try
        {
            if (session.Activities.LastOrDefault(a => a.State == "Running") is { } active) return Term.Clip(HelperDoing(session, active) ?? Label(active) + " " + Subject(active), room);
        }
        catch (InvalidOperationException) { /* The engine appended an activity while this thread was reading the list. */ }
        return Term.Clip(progress.Length > 0 ? progress : session.Detail.Length > 0 && session.State == "Running" ? session.Detail : "Thinking", room);
    }
    static string Label(CodeActivity activity) => activity.Tool.Replace('_', ' ');
    static string Subject(CodeActivity activity)
    {
        var text = CodeVisible.Text(CodeActivityText.Command(activity)).ReplaceLineEndings(" ");
        return text == Label(activity) ? "" : text;
    }

    /// <summary>Prints the live turn; a run without one (an older engine path) prints finished tool calls as before.</summary>
    void Pump(LivePrinter printer, ref int shown, bool final = false)
    {
        if (session.Live is { } live) { printer.Pump(live.Snapshot(), final); shown = session.Activities.Count; }
        else Flush(ref shown);
    }
    /// <summary>What follows a finished row: a command's last output lines, or what a helper did.</summary>
    static void ShowDetails(CodeSession owner, CodeActivity activity)
    {
        if (activity.Tool == "delegate_task") { ShowHelper(owner, activity); return; }
        if (CodeComputer.IsTool(activity.Tool) && ShowComputer(activity)) return;
        bool command = activity.Tool is "run_command" or "run_shell" or "run_workflow";
        if (!command && activity.State != "Failed" || activity.State == "Skipped") return;
        var lines = CodeVisible.Text(CodeActivityText.Result(activity)).ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
        int limit = activity.State == "Failed" ? 10 : 6;
        var output = new List<string>();
        if (lines.Length > limit) output.Add(Term.Paint(Term.Dim, $"    │ … {lines.Length - limit} earlier lines"));
        output.AddRange(lines.TakeLast(limit).Select(line => Term.Paint(Term.Dim, "    │ " + Term.Clip(line, Term.Width - 8))));
        Term.Lines(output);
    }
    /// <summary>computer-use.md §11.4 (board D): one line per action under "Used Paint · n steps", the screenshot's path on
    /// its line, refusals with ✕.</summary>
    static bool ShowComputer(CodeActivity activity)
    {
        if (CodeComputerResult.Read(activity.Result) is not { } result) return false;
        var lines = new List<string>();
        foreach (var step in result.Steps)
        {
            if (step.State == CodeComputerStep.NotRun) { lines.Add(Term.Paint(Term.Dim, "    · " + step.Action + ": " + CodeComputerText.NotRun)); continue; }
            var shot = step.Shot is { Length: > 0 } path ? "  " + Term.Paint(Term.Dim, RelativeShot(path)) : "";
            lines.Add(step.State == CodeComputerStep.Failed ? "    " + Term.Paint(Term.Red, Term.Clip(step.Words, Term.Width - 8)) : "    " + Term.Clip(step.Words, Term.Width - 8) + shot);
        }
        if (result.Shot is { Length: > 0 } last && result.Steps.All(s => s.Shot != last)) lines.Add(Term.Paint(Term.Dim, "    Screenshot  " + RelativeShot(last)));
        Term.Lines(lines);
        return true;
    }
    static string RelativeShot(string path)
    {
        try { var relative = Path.GetRelativePath(Environment.CurrentDirectory, path); return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative.Replace('\\', '/'); }
        catch (ArgumentException) { return path; }
    }
    /// <summary>Prints each finished tool call once, in order. Stops at the first one still running.</summary>
    void Flush(ref int shown)
    {
        while (shown < session.Activities.Count)
        {
            CodeActivity activity;
            try { activity = session.Activities[shown]; } catch (ArgumentOutOfRangeException) { return; }
            if (activity.State is "Pending" or "Running") return;
            shown++;
            Show(session, activity);
        }
    }
    static void Show(CodeSession owner, CodeActivity activity)
    {
        if (SayAboutRun(activity)) return;
        if (activity.Tool is "context_compaction" or CodeCompactionLine.ClearedTool or CodeCompactionLine.ThinkingTool) { if (CodeCompactionLine.For(activity) is { } compacted) Term.Line(Term.Paint(Term.Dim, "  ── " + compacted + " ──")); return; }
        if (activity.Tool == "delegate_task") { ShowHeadline(activity); ShowHelper(owner, activity); return; }
        ShowHeadline(activity);
        bool command = activity.Tool is "run_command" or "run_shell" or "run_workflow";
        if (!command && activity.State != "Failed" || activity.State == "Skipped") return;
        var lines = CodeVisible.Text(CodeActivityText.Result(activity)).ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
        int limit = activity.State == "Failed" ? 10 : 6;
        if (lines.Length > limit) Term.Line(Term.Paint(Term.Dim, $"    │ … {lines.Length - limit} earlier lines"));
        foreach (var line in lines.TakeLast(limit)) Term.Line(Term.Paint(Term.Dim, "    │ " + Term.Clip(line, Term.Width - 8)));
    }
    static void ShowHeadline(CodeActivity activity)
    {
        // A command that ran and exited nonzero reads "Exit N", a result; ✗ is for calls that could not run (harness-speed §6).
        var exit = LivePrinter.NonzeroExit(activity);
        string mark = exit != null ? Term.Paint(Term.Yellow, "•") : activity.State switch { "Completed" => Term.Paint(Term.Green, "✓"), "Failed" => Term.Paint(Term.Red, "✗"), "Denied" => Term.Paint(Term.Yellow, "⊘"), "Skipped" => Term.Paint(Term.Yellow, "↻"), _ => Term.Paint(Term.Dim, "·") };
        string label = Label(activity), subject = Subject(activity);
        string note = exit is { } code ? "  Exit " + code : activity.State switch { "Completed" or "Failed" => "", "Skipped" => "  skipped · repeated", var other => "  " + other.ToLowerInvariant() };
        if (activity.Authorization.Contains("rule", StringComparison.OrdinalIgnoreCase)) note += "  " + activity.Authorization.ToLowerInvariant();
        if (activity.Tool == "delegate_task") { label = "helper"; subject = CodeScenes.Argument(activity, "task")?.ReplaceLineEndings(" ") ?? ""; }
        Term.Line($"  {mark} {Term.Paint(Term.Bold, label)} {Term.Clip(subject, Math.Max(10, Term.Width - label.Length - note.Length - 8))}{Term.Paint(Term.Dim, note)}");
    }

    void Outcome(int firstActivity, int turnsBefore, TimeSpan elapsed, Exception? failure, LivePrinter? printer = null)
    {
        var added = session.Turns.Skip(turnsBefore).ToList();
        // The answer already streamed into scrollback is not printed a second time.
        if (added.LastOrDefault(t => t.Role == "assistant") is { Text.Length: > 0 } answer && printer?.Printed(answer.Text) != true)
        {
            Term.Line();
            foreach (var line in Term.Markdown(answer.Text)) Term.Line("  " + line);
        }
        var request = added.FirstOrDefault(t => t.Role == "user");
        if (request?.Edits.Count > 0)
        {
            Term.Line();
            foreach (var edit in request.Edits.Take(30))
            {
                string counts = "";
                try
                {
                    var rows = CodeProtocol.Diff(edit.Before, edit.AfterHash.Length == 0 ? "" : scope.Read(edit.Path).Content).ToList();
                    counts = Term.Paint(Term.Green, "+" + rows.Count(r => r.Kind == '+')) + " " + Term.Paint(Term.Red, "−" + rows.Count(r => r.Kind == '-'));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { counts = Term.Paint(Term.Dim, "removed or unreadable"); }
                Term.Line($"  {Term.Paint(Term.Accent, edit.Before == null ? "A" : edit.AfterHash.Length == 0 ? "D" : "M")} {edit.Path}  {counts}");
            }
        }
        // design-tools.md §5: each frame the run drew, with its picture saved, since a terminal can't show it.
        if (request != null) DrewLines(request);
        // thread-first.md §4: the same headline as the app's result card.
        if (request != null && session.Mode == "build" && request.Edits.Count > 0)
        {
            var touched = request.Edits.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool keep = CodeChangesSettings.ModeOf(session, host) == CodeChangesSettings.Keep;
            var result = CodeRunResult.ResultFor(false, keep,
                CodeChangeDecisions.Size(session, session.Changes.Where(c => !c.Restored && touched.Contains(c.Path))));
            if (result.Shown) { Term.Line(); Term.Line("  " + Term.Paint(Term.Bold, result.Headline) + Term.Paint(Term.Dim, CodeRunResult.Text(result)[result.Headline.Length..])); }
            Term.Line(Term.Paint(Term.Dim, keep ? "  /diff shows the changes · /undo puts everything from this request back"
                    : "  /diff shows the changes · /keep keeps them · /undo FILE puts one back · /undo puts everything from this request back"));
        }
        Term.Line();
        // One table decides the glyph, colour and words. Red only when something broke; what the model did is amber.
        var ending = session.Ending;
        string state = CodeRunEnding.Look(ending?.Code) is { } look
            ? Term.Paint(look.Tone switch { CodeEndingTone.Success => Term.Green, CodeEndingTone.Warning => Term.Yellow, CodeEndingTone.Accent => Term.Accent, CodeEndingTone.Danger => Term.Red, _ => Term.Dim }, look.Glyph + " " + look.Headline)
            : session.State switch
            {
                "Completed" => Term.Paint(Term.Green, "✓ Completed"), "Stopped" => Term.Paint(Term.Yellow, "■ Stopped"),
                "Failed" => Term.Paint(Term.Red, "✗ Failed"), var other => Term.Paint(Term.Yellow, "● " + other)
            };
        // What Mason did or said by itself is not a tool call.
        var activities = session.Activities.Skip(firstActivity).Where(a => CodeLiveLabels.IsTool(a.Tool)).ToArray();
        var facts = new List<string>();
        if (activities.Length > 0) facts.Add(CodeProtocol.ActivitySummary(activities));
        if (ending?.KeptText is { } kept) facts.Add(kept);
        facts.Add(elapsed.TotalSeconds < 90 ? $"{elapsed.TotalSeconds:0}s" : $"{elapsed.TotalMinutes:0.#} min");
        if (context.Length > 0) facts.Add(context.Split(" · ")[0]);
        Term.Line("  " + state + Term.Paint(Term.Dim, "  ·  " + string.Join("  ·  ", facts)));
        // What Mason caught during this request, per kind: "Mason caught 3: 2 loops stopped, 1 JavaScript error".
        if (CodeRunStrip.CaughtLine(CodeCaught.LatestRequest(session).Select(c => c.Kind)) is { } caughtLine) Term.Line("  " + Term.Paint(Term.Accent, caughtLine));
        string detail = failure?.Message ?? (session.State == "Completed" || added.Any(t => t.Role == "assistant" && t.Text.Contains(session.Detail, StringComparison.Ordinal)) ? "" : session.Detail);
        void Explain(string text) { foreach (var line in Wrap(text, Term.Width - 6)) Term.Line("    " + Term.Paint(Term.Dim, line)); }
        // The model looped: the outcome line already says so; underneath, what happened and that it was the model's doing.
        if (session.RunStatus.Length > 0) Explain(session.RunStatus);
        if (session.Turns.LastOrDefault(t => t.Role == "user")?.CommandSummary is { Length: > 0 } commands) Explain(commands);
        if (ending?.Code == CodeRunEnding.ModelLoop && session.RepeatStop is { } repeat) Explain(repeat.Explanation(ending.Kept > 0));
        else if (detail.Length > 0) Explain(detail);
        if (ending != null && CodeRunEnding.Hint(ending.Code) is { Length: > 0 } hint) Explain(hint);
        if (CodeContinue.HintFor(session) is { } goesOn) Explain(goesOn);
        if (session.PendingInput.Count > 0) Term.Line(Term.Paint(Term.Dim, $"  {session.PendingInput.Count} queued message(s) · /queue resumes them"));
        ShowAsk(session.Ask);
    }

    /// <summary>asks.md §5: the open ask's answers, numbered, the recommended one marked; a number picks it.</summary>
    static void ShowAsk(CodeAsk? ask)
    {
        if (!CodeAsks.HasPanel(ask)) return;
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold, CodeAsks.Title(ask!)) + (ask!.Kind == CodeAsk.AccessKind ? Term.Paint(Term.Dim, "  Now: Plan") : ""));
        foreach (var (number, label, note) in CodeAsks.Lines(ask))
            Term.Line("  " + Term.Paint(Term.Accent, number) + "  " + label + (note.Length > 0 ? Term.Paint(Term.Dim, " · " + note) : ""));
        Term.Line(Term.Paint(Term.Dim, "  Type a number, or answer in your own words."));
    }

    // ---- approvals ---------------------------------------------------------------------------------------------

    /// <summary>computer-use.md board D: Let Mason use Paint? with the reason, the limit and the warning, then
    /// 1. Allow for this session  2. Always allow  3. Deny.</summary>
    bool AskApp(CodeApproval request, string[] choices, CancellationToken cancellation)
    {
        string bar = Term.Paint(Term.Yellow, "  ▌ ");
        Term.Line();
        Term.Line(bar + Term.Paint(Term.Bold, CodeApprovalChoices.Title(request) ?? request.Description));
        foreach (var line in request.Detail.ReplaceLineEndings("\n").Split('\n').Take(6)) Term.Line(bar + Term.Clip(line, Term.Width - 6));
        if (request.Limit is { Length: > 0 } limit) Term.Line(bar + Term.Paint(Term.Dim, limit));
        if (request.Warning is { Length: > 0 } warning) Term.Line(bar + Term.Paint(Term.Yellow, warning));
        if (!Term.Interactive) { Term.Line(bar + "Declined: there is no terminal to ask."); return CodeApprovalChoices.Choose(request, choices.Length - 1, choices.Length); }
        Term.Write("  " + string.Join("  ", choices.Select((c, i) => Term.Paint(Term.Accent, (i + 1) + ".") + " " + c)) + "  › ");
        char picked = Choose("123\x1b", cancellation);
        int index = picked is >= '1' and <= '3' ? picked - '1' : choices.Length - 1;
        Term.Line(picked == '\0' ? "cancelled" : choices[index]);
        return CodeApprovalChoices.Choose(request, index, choices.Length);
    }

    bool Approve(CodeApproval request, CancellationToken cancellation)
    {
        string tool = request.Tool.Replace('_', ' '), bar = Term.Paint(Term.Yellow, "  ▌ ");
        var choices = CodeApprovalChoices.Of(request);
        if (request.Tool == CodeComputer.AccessTool && choices.Length == 3) return AskApp(request, choices, cancellation);
        Term.Line();
        Term.Line(bar + Term.Paint(Term.Bold, choices.Length >= 2 && CodeApprovalChoices.Title(request) is { } title ? title : "Review " + tool));
        ShowRequest(request);
        if (request.Jpeg != null) Term.Line(bar + Term.Paint(Term.Dim, "A screenshot is attached to this request; it can be viewed in the desktop app."));
        if (!Term.Interactive) { Term.Line(bar + "Declined: there is no terminal to ask."); return choices.Length >= 2 ? CodeApprovalChoices.Choose(request, choices.Length - 1, choices.Length) : false; }
        // A question with named choices: the same choices as the app, numbered; Esc keeps the last.
        if (choices.Length >= 2)
        {
            var keys = string.Concat(Enumerable.Range(1, Math.Min(9, choices.Length)).Select(n => (char)('0' + n))) + "\x1b";
            Term.Write("  " + string.Join("   ", choices.Take(9).Select((c, i) => Term.Paint(Term.Accent, (i + 1).ToString()) + " " + c)) + "  › ");
            char picked = Choose(keys, cancellation);
            int index = picked is >= '1' and <= '9' ? picked - '1' : choices.Length - 1;
            Term.Line(picked == '\0' ? "cancelled" : choices[index]);
            return CodeApprovalChoices.Choose(request, index, choices.Length);
        }
        // access.md board C: a command offers once, all commands this session, always, no. Always only when a rule could answer.
        if (CodeSessionAllows.IsCommand(request))
        {
            while (true)
            {
                Term.Line("  " + Term.Paint(Term.Accent, "1") + " Yes   " + Term.Paint(Term.Accent, "2") + " Yes, all commands this session   " +
                          (request.Offer is { } offer ? Term.Paint(Term.Accent, "3") + " Always allow \"" + offer + "\" in this project   " : "") + Term.Paint(Term.Accent, "4") + " No");
                Term.Write("  › ");
                char pick = Choose(request.Offer != null ? "1234yan\x1b" : "124yn\x1b", cancellation);
                if (pick is '\0') { Term.Line("cancelled"); return false; }
                if (pick is '4' or 'n' or '\x1b') { Term.Line(Term.Paint(Term.Yellow, "declined")); return false; }
                if (pick is '1' or 'y') { Term.Line(Term.Paint(Term.Green, "allowed once")); return true; }
                if (pick == '2')
                {
                    CodeSessionAllows.AllowCommands(session.Id);
                    Term.Line(Term.Paint(Term.Green, "allowed"));
                    Term.Line(Term.Paint(Term.Dim, "  " + CodeSessionAllows.Pill + " this session · /access ask-commands to undo"));
                    return true;
                }
                Term.Line("always");
                if (SaveRule(request)) return true;
            }
        }
        while (true)
        {
            Term.Write($"  {Term.Paint(Term.Bold, "Allow?")}  {Term.Paint(Term.Accent, "y")} once   {(request.Offer != null ? Term.Paint(Term.Accent, "a") + " always for this project…   " : "")}{Term.Paint(Term.Accent, "n")} decline  › ");
            char choice = Choose(request.Offer != null ? "yan\x1b" : "yn\x1b", cancellation);
            if (choice is '\0') { Term.Line("cancelled"); return false; }
            if (choice is 'n' or '\x1b') { Term.Line(Term.Paint(Term.Yellow, "declined")); return false; }
            if (choice == 'y') { Term.Line(Term.Paint(Term.Green, "allowed once")); return true; }
            Term.Line("always");
            // A host is kept exactly, never as a prefix: one list per project for commands and the web tools.
            if (request.Tool == "network")
            {
                try { CodeNetworkSettings.Allow(host, CodeApprovalRules.Home(session), request.RuleSubject); Term.Line(Term.Paint(Term.Green, "  Saved: always allow " + request.RuleSubject + " in this project") + Term.Paint(Term.Dim, "  ·  /network lists them")); return true; }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Red, "  " + e.Message)); continue; }
            }
            if (SaveRule(request)) return true;
        }
    }

    // ---- slash commands ----------------------------------------------------------------------------------------

    /// <summary>Returns true when handled, false to exit, and null when the input is a request for the engine (custom command or /queue).</summary>
    async Task<bool?> Command(string input)
    {
        int space = input.IndexOf(' ');
        string name = (space < 0 ? input : input[..space]).ToLowerInvariant(), rest = space < 0 ? "" : input[(space + 1)..].Trim();
        // "/review changes" reads the changes again; a bare /review stays the permission shortcut it has always been.
        if (name == "/review" && rest.Length > 0 && rest.ToLowerInvariant() is "changes" or "session") { await ReviewChanges(); return true; }
        if (name is "/read" or "/review" or "/edits" or "/auto") { rest = name[1..]; name = "/permission"; }
        string verb = rest.Split(' ', 2)[0].ToLowerInvariant(), argument = rest.Contains(' ') ? rest[(rest.IndexOf(' ') + 1)..].Trim() : "";
        switch (name)
        {
            case "/exit" or "/quit": return false;
            case "/help" or "/?": Help(); return true;
            case "/new":
                if (session.Turns.Count > 0 || session.Activities.Count > 0)
                {
                    var previous = session;
                    Switch(Fresh(store, projectScope.Root));
                    // Full access belongs to the session it was given (docs/design/access.md).
                    session.Permission = CodeAccess.IsFull(previous) ? CodePermission.ReviewEdits : previous.Permission;
                    session.Mode = previous.Mode; session.Agent = previous.Agent; session.Model = profile?.Id ?? previous.Model;
                    store.Save(session);
                }
                Term.Line(Term.Paint(Term.Dim, "  New session · " + ModeName()));
                if (rest.Length > 0) await Send(rest);
                return true;
            case "/sessions" or "/resume":
                if (verb == "delete") DeleteSession(argument); else Resume(rest);
                return true;
            case "/model":
                if (rest.Length == 0) { filesListed = false; await ListModels(); }
                // After a /models listing a number means that file; a file that isn't loaded is never loaded from here.
                else if (filesListed && int.TryParse(rest, out var file) && file >= 1 && file <= local.Length)
                {
                    if (LoadedFile(local[file - 1]) is { } loaded) { Use(loaded); Term.Line("  Model: " + Term.Paint(Term.Bold, ModelsPage.Name(loaded.Model))); }
                    else Term.Line(Term.Paint(Term.Yellow, "  " + ModelsPage.Name(local[file - 1]) + " isn't loaded.") + Term.Paint(Term.Dim, $" /models start {file} loads it."));
                }
                else if (await SelectModel(rest)) Term.Line("  Model: " + Term.Paint(Term.Bold, profile!.DisplayName));
                return true;
            case "/models": await ModelsCommand(rest); return true;
            case "/discover": await DiscoverCommand(rest); return true;
            case "/ask": session.Mode = "ask"; store.Save(session); Term.Line(Term.Paint(Term.Dim, "  " + ModeName() + ": " + CodeAccess.Level(session).Detail)); return true;
            case "/build":
                if (session.Permission == CodePermission.ReadOnly) session.Permission = CodePermission.ReviewEdits;
                session.Mode = "build"; store.Save(session); Term.Line(Term.Paint(Term.Dim, "  " + ModeName())); return true;
            case "/permission" or "/permissions":
                if (rest.Length == 0) { Term.Line("  " + ModeName() + Term.Paint(Term.Dim, "  ·  /access plan | ask | edits | auto")); return true; }
                var permission = rest.ToLowerInvariant() switch
                {
                    "read" or "read-only" or "readonly" => CodePermission.ReadOnly, "review" => CodePermission.ReviewEdits, "edits" or "workspace" => CodePermission.WorkspaceEdits, "auto" => CodePermission.Auto, "full" or "full-access" => CodePermission.FullAccess,
                    _ => throw new ArgumentException("Use /access plan, ask, edits or auto.")
                };
                if (permission == CodePermission.FullAccess && !ConfirmFullAccess()) return true;
                SetPermission(permission);
                // The old /permission words set the same levels as /access and answer with the level's own words.
                Term.Line(Term.Paint(Term.Dim, "  " + ModeName() + ": " + CodeAccess.Level(session).Detail));
                if (permission >= CodePermission.Auto && CodeShells.Unavailable(session) is { } reason) Term.Line(Term.Paint(Term.Yellow, "  " + reason));
                return true;
            case "/status": Status(); return true;
            case "/theme":
                Theme(rest);
                return true;
            case "/notes": Notes(rest); return true;
            case "/note": Notes(rest.Trim().Length == 0 ? "" : "add " + rest); return true;
            case "/changes" when rest.Trim().Length == 0 || rest.Trim().Split(' ')[0].ToLowerInvariant() is "ask" or "review" or "keep" or "commit":
                Lines(CodeChangesSettings.Command(rest, session, host)); store.Save(session); return true;
            case "/diff" or "/changes": Diff(rest); return true;
            // agent-loop.md §8, the same command as Linux: a time limit per request.
            case "/timelimit":
                try { Term.Line(Term.Paint(Term.Dim, "  " + CodeLoopSettings.TimeCommand(rest, store.SettingsRoot))); }
                catch (ArgumentException e) { Term.Line(Term.Paint(Term.Dim, "  " + e.Message)); }
                return true;
            case "/files" or "/file": Files(rest); return true;
            case "/keep": Keep(rest.Trim()); return true;
            case "/undo" when rest.Trim().Length > 0: UndoFile(rest.Trim()); return true;
            case "/undo" or "/redo": Rewind(name == "/undo"); return true;
            case "/rewind": RewindTo(rest.Trim()); return true;
            case "/rules": Rules(rest); return true;
            case "/languages" or "/language":
                try
                {
                    if (rest.StartsWith("install", StringComparison.OrdinalIgnoreCase)) Term.Line(Term.Paint(Term.Dim, "  Installing. This can take a few minutes."));
                    foreach (var line in (await CodeLanguageServers.Command(rest, scope, host, CancellationToken.None)).Split('\n')) Term.Line("  " + line.TrimEnd('\r'));
                }
                catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException) { foreach (var line in e.Message.Split('\n')) Term.Line("  " + line.TrimEnd('\r')); }
                return true;
            case "/agent" or "/agents":
                if (verb == "new") NewDefinition(true, argument); else Agent(rest);
                return true;
            case "/commands":
                if (verb == "new") { NewDefinition(false, argument); return true; }
                var commands = CodeCustomization.Commands(host, scope.Root);
                if (commands.Count == 0) Term.Line(Term.Paint(Term.Dim, "  No custom commands. Add Markdown files to .mason/commands."));
                foreach (var c in commands) Term.Line($"  {Term.Paint(Term.Accent, "/" + c.Name)}  {Term.Paint(Term.Dim, c.Description)}");
                return true;
            case "/compact":
                if (verb == "auto") { AutoCompact(argument); return true; }
                if (!await EnsureModel()) return true;
                int had = session.Activities.Count;
                using (var stop = new CancellationTokenSource())
                {
                    run = stop;
                    try
                    {
                        var work = Task.Run(() => new CodeEngine(store, Models(), (_, _) => Task.FromResult(false), () => { }).Compact(session, stop.Token));
                        var clock = Stopwatch.StartNew();
                        while (!work.IsCompleted) { Term.Status($"  Compacting the conversation  ·  {clock.Elapsed.TotalSeconds:0}s"); await Task.Delay(100); }
                        Term.Status(""); await work;
                    }
                    finally { run = null; Term.Status(""); }
                }
                var compacted = session.Activities.Skip(had).Where(a => a.State == "Completed").ToArray();
                foreach (var made in compacted) Show(session, made);
                // Without one the session says why.
                if (compacted.Length == 0) Term.Line(Term.Paint(Term.Dim, "  " + session.Detail));
                return true;
            case "/queue": return null;
            // The same request, from where it stopped (harness-speed §8), through the normal send path.
            case CodeContinue.Command:
                if (!CodeContinue.Offered(session)) { Term.Line(Term.Paint(Term.Dim, "  There is no paused request to continue.")); return true; }
                await Send(CodeContinue.Request, resume: true);
                return true;
            // How many steps a request takes before it pauses, shared with Settings › General in the app. harness-like-codex-claude.md
            // §1: none by default; /steps N sets one, /steps off clears it.
            case "/steps":
                if (rest.Length > 0)
                {
                    int? steps = rest.Trim().Equals("off", StringComparison.OrdinalIgnoreCase) ? null
                        : CodeStepLimit.Parse(rest) is { } number ? number : -1;
                    if (steps == -1) { Term.Line(Term.Paint(Term.Yellow, $"  Give a number from {CodeStepLimit.Min} to {CodeStepLimit.Max}, or off.")); return true; }
                    try { CodeStepLimit.Save(DataHome(), steps); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Red, "  The step limit could not be saved: " + error.Message)); return true; }
                }
                Term.Line(Term.Paint(Term.Dim, "  " + CodeStepLimit.Words(CodeStepLimit.Saved(DataHome()))));
                return true;
            case "/skills": Skills(rest); return true;
            case "/skill":
                if (SkillRequest(rest) is { } skillRequest) await Send(skillRequest);
                return true;
            case "/tools": await Tools(rest); return true;
            case "/access": Access(rest); return true;
            case "/update": return await UpdateCommand(rest);
            case "/network": Network(rest); return true;
            case "/search": await WebSearchCommand(rest); return true;
            case "/mcp": await Mcp(rest); return true;
            case "/remote": Lines(RemoteModelServers.Command(rest, host)); return true; // docs/design/harness-parity.md §15
            case "/policy": Lines(CodeProjectPolicy.Command(rest, host, scope.Root)); return true;
            case "/bundle" or "/bundles": Lines(CodeBundles.Command(rest, host)); return true;
            case "/thinking" or "/reasoning": Thinking(rest); return true;
            case "/fork": Fork(rest); return true;
            case "/export": Export(rest); return true;
            case "/import": Import(rest); return true;
            case "/schedule" or "/schedules": await Schedule(rest); return true;
            case "/generation": Generation(rest); return true;
            case "/roles" or "/role": Term.Line("  Mason uses one model. Pick it with /model."); return true;
            // /task start is the same background start as /bg: its own worktree by default.
            case "/task" or "/tasks" when rest.TrimStart().StartsWith("start ", StringComparison.OrdinalIgnoreCase): await StartBackground(new LocalTasks(host), rest.TrimStart()[6..].Trim()); return true;
            case "/task" or "/tasks": TaskCommand(rest); return true;
            case "/bg" or "/background": await Background(rest); return true;
            case "/experiment" or "/experiments": await Experiment(rest); return true;
            case "/milestone" or "/milestones": await Milestone(rest); return true;
            case "/deliver": await Deliver(rest); return true;
            case "/comment" or "/comments": await Comment(rest); return true;
            case "/design" or "/designs": await Design(rest); return true;
            case "/window" or "/windows": Window(rest); return true;
            case "/computer": Computer(rest); return true;
        }
        if (CodeCustomization.Expand(CodeCustomization.Commands(host, scope.Root), input) != null) return null;
        Term.Line(Term.Paint(Term.Yellow, "  Unknown command " + name + ".") + Term.Paint(Term.Dim, " /help lists them."));
        return true;
    }

    /// <summary>/theme and "mason theme": lists the families, or saves one to appearance.json for the CLI and the app.</summary>
    internal static void Theme(string name)
    {
        name = name.Trim();
        if (name.ToLowerInvariant() is "light" or "dark" or "system" or "auto") { ThemeMode(name); return; }
        if (name.Length > 0)
        {
            if (!ThemeFamilies.TryFind(name, out var family))
            {
                Term.Line(Term.Paint(Term.Red, "  No theme called " + name + ". ") + "Choose one of: " + string.Join(", ", ThemeFamilies.All.Select(f => f.Slug)) + ".");
                return;
            }
            ThemeFamilies.Save(DataHome(), family);
            Term.UseTheme(family);
            Term.Line("  " + Term.Paint(Term.Accent + Term.Bold, "✓") + " Theme set to " + Term.Paint(Term.Accent, family.Name) + Term.Paint(Term.Dim, ". Mason Agent uses it the next time it starts."));
            return;
        }
        Term.Line();
        foreach (var family in ThemeFamilies.All)
        {
            bool current = family == Term.Theme;
            string swatch = Term.Styled ? $"{Term.Mark}[38;2;{(family.Dark.Accent >> 16) & 0xFF};{(family.Dark.Accent >> 8) & 0xFF};{family.Dark.Accent & 0xFF}m■{Term.Reset} {Term.Mark}[38;2;{(family.Light.Accent >> 16) & 0xFF};{(family.Light.Accent >> 8) & 0xFF};{family.Light.Accent & 0xFF}m■{Term.Reset}" : "";
            Term.Line($"  {(current ? Term.Paint(Term.Accent + Term.Bold, "›") : " ")} {swatch} {family.Slug.PadRight(12)}{(current ? Term.Paint(Term.Dim, "current") : "")}");
        }
        Term.Line(Term.Paint(Term.Dim, "  /theme NAME chooses one. It is shared with Mason Agent's Appearance setting."));
    }

    static void Help()
    {
        (string, string)[] rows =
        [
            ("/new [request]", "Start a separate session, optionally with its first request"),
            ("/resume [number]", "List this folder's sessions, or continue one"),
            ("/model [number|name]", "List running and saved connections, or use a loaded or connected model"),
            ("/remote [add URL [KEY] | remove URL]", "Model servers on other computers of your network"),
            ("/models", "The model in use, other loaded models and the files on this computer"),
            ("/models start NUMBER|NAME [SIZE] [cpu]", "Load a model and stop the one in use; a size (64k, 200000, 1m) skips the picker"),
            ("/models start NUMBER --alongside", "Load a model and keep the others; /model switches at once"),
            ("/models stop [NAME]", "Unload the model in use, or the named one"),
            ("/models library [--images] [--page N]", "Six files at a time, or only those that read images"),
            ("/models builds [NUMBER]", "The other builds of the model in use, or of a file, and what fits"),
            ("/models update [NUMBER]", "Get the newer version of a model; only what changed is downloaded"),
            ("/models folders", "List folders and whether the usual places are scanned"),
            ("/models folders add|remove PATH", "Start or stop looking in a folder"),
            ("/models folders common on|off", "Look in the usual places or not"),
            ("/models folders downloads PATH", "Where new downloads go"),
            ("/models picks [smallest] [--page N]", "Suggested downloads for this computer"),
            ("/models setup NUMBER|NAME [SIZE] [cpu|gpu]", "Review settings before loading. Also on start: --kv f16|q8_0|q4_0, --gpu-layers N and --dry-run"),
            ("/discover [TEXT]", "What is new and fits this computer, or a search in plain words: /discover reads images under 20 GB"),
            ("/discover N, N builds", "Details of a result, or every build of it"),
            ("/discover get N [BUILD]", "Download its best fit, or the build you name"),
            ("/models search TEXT", "Search Hugging Face for repositories"),
            ("/models download REPO [BUILD]", "List a repository's builds, or download one"),
            ("/models pause|resume|cancel [NAME]", "Pause a download, resume it from its partial file, or cancel it"),
            ("/thinking auto|off|low|medium|high", "How much the model thinks in this session (/reasoning does the same)"),

            ("/models setup", "Suggest models that fit this computer and download one"),
            ("/models connections [add URL]", "Show local model servers, or save one"),
            ("/models runtime", "Install or update llama.cpp for this computer's GPU"),
            ("/files [text]", "The project's files as a tree, or the ones matching text; @path in a request attaches one"),
            ("/files show PATH|N [line]", "Print a file with line numbers"),
            ("/diff [path]", "Show what this session changed"),
            ("/changes review|keep", "Review changes when done, or keep them automatically"),
            ("/changes commit on|off", "Also commit after each run"),
            ("/timelimit [MINUTES|off]", "Pause a request after this long (no limit by default; waiting for you never counts)"),
            ("/keep [file]", "Keep one changed file, or all of them (nothing is final until you commit)"),
            ("/undo FILE [part N]", "Put one file back as you last had it, or undo one part of it"),
            ("/undo · /redo", "Put back, or reapply, everything the latest request changed"),
            ("/rewind [N] [files|conversation]", "Go back to before one of your messages (Esc Esc on an empty prompt)"),
            ("/compact", "Summarize a long conversation to free context"),
            ("/languages [all|install NAME]", "The language server that checks each language's edits; install one"),
            ("/agent [name|none]", "Use a custom agent from .mason/agents"),
            ("/commands", "Custom commands from .mason/commands (run as /name arguments)"),
            ("/queue", "Resume input queued before a stop"),
            ("/continue", "Continue the last request from where it stopped"),
            ("/steps [N|off]", "Pause each request after N steps (1 to 500); off, the default, means no limit"),
            ("/status", "Session, model, permission and storage"),
            ("/notes · /note TEXT", "Notes Mason reads with every request; add, remove N or clear them"),
            (CodeDesign.Words.CliHelp, "Design frames in design/"),
            ("/theme [name]", "List the theme families, or choose one (shared with Mason Agent)"),
            ("/exit", "Leave (Ctrl+C twice also works)"),
        ];
        rows = [.. rows[..^2], .. RulesHelp, .. HarnessHelp, .. WebSearchHelp, .. WorkflowHelp, ("/theme light|dark|system", "Light or dark, or follow the system (shared with Mason Agent)"), .. rows[^2..]];
        Term.Line();
        foreach (var (command, text) in rows) Term.Line($"  {Term.Paint(Term.Accent, command.PadRight(36))} {Term.Paint(Term.Dim, text)}");
        Term.Line();
        Term.Line(Term.Paint(Term.Dim, "  While Mason works: Esc or Ctrl+C stops the run. End a line with \\ to continue on the next line."));
    }

    void Resume(string rest)
    {
        // Background runs of this project are listed too, and can be continued once they have ended.
        SyncBackground();
        // Listed from the session index; only the one picked is read in full (harness-speed §9).
        var listed = CodeTerminalStores.List(store, host, projectScope.Root, session.Id, out var unreadable); var mine = listed.Select(l => l.Row).ToArray();
        if (rest.Length == 0)
        {
            Term.Line();
            for (int i = 0; i < mine.Length; i++)
            {
                bool current = mine[i].Id == session.Id;
                Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {(current ? Term.Paint(Term.Bold, Term.Clip(mine[i].Title, 60)) : Term.Clip(mine[i].Title, 60))}" +
                    Term.Paint(Term.Dim, $"  ·  {mine[i].State}  ·  {mine[i].Updated.LocalDateTime:g}" + (mine[i].BackgroundTask != null ? (mine[i].BackgroundSettled ? "  ·  background run, in its worktree" : "  ·  running in the background") : "") + (current ? "  ← current" : listed[i].Open ? "  ·  open in another mason" : "")));
            }
            Term.Line(Term.Paint(Term.Dim, "  Continue one with /resume NUMBER."));
            foreach (var line in unreadable) Term.Line(Term.Paint(Term.Yellow, "  " + line));
            return;
        }
        if (!int.TryParse(rest, out var number) || number < 1 || number > mine.Length) throw new ArgumentException("Use a number from the /resume list.");
        Switch(listed[number - 1]);
        Term.Line("  Resumed " + Term.Paint(Term.Bold, session.Title) + Term.Paint(Term.Dim, "  ·  " + ModeName() + (session.Workspace != projectScope.Root ? "  ·  works in " + session.Workspace : "")));
        if (BackgroundLive(session)) Term.Line(Term.Paint(Term.Dim, "  It is still running in the background; send messages once it is done. /bg open watches it."));
        if (session.Turns.LastOrDefault(t => t.Role == "assistant") is { Text.Length: > 0 } last)
        {
            Term.Line();
            foreach (var line in Term.Markdown(last.Text, save: false).Take(12)) Term.Line("  " + Term.Paint(Term.Dim, "│ ") + line);
        }
    }

    void Status()
    {
        void Row(string label, string value) => Term.Line($"  {Term.Paint(Term.Dim, label.PadRight(12))} {value}");
        Term.Line();
        Row("Project", scope.Root);
        Row("Session", session.Title + Term.Paint(Term.Dim, "  " + session.Id.ToString("N")[..8] + " · " + session.State));
        Row("Model", profile == null ? Term.Paint(Term.Yellow, "none connected") : profile.DisplayName + Term.Paint(Term.Dim, "  " + profile.Endpoint));
        Row("Access", ModeName());
        Row("Shell", CodeShells.Name(CodeShells.Effective(session)) + (CodeShells.Unavailable(session) is { } reason ? Term.Paint(Term.Yellow, "  " + reason) : ""));
        Row("Network", session.Network.ToString());
        if (session.Agent is { Length: > 0 } agent) Row("Agent", agent);
        if (context.Length > 0) Row("Context", context);
        Row("Stored in", store.Root);
    }

    void Diff(string filter)
    {
        var changes = session.Changes.Where(c => !c.Restored && (filter.Length == 0 || c.Path.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
        if (changes.Count == 0) { Term.Line(Term.Paint(Term.Dim, filter.Length == 0 ? "  This session has not changed any files." : "  No changed file matches " + filter + ".")); return; }
        int budget = 400;
        foreach (var change in changes)
        {
            var rows = CodeProtocol.Diff(change.Before, change.After).ToList();
            Term.Line();
            Term.Line("  " + Term.Paint(Term.Bold, change.Path) + "  " + Term.Paint(Term.Green, "+" + rows.Count(r => r.Kind == '+')) + " " + Term.Paint(Term.Red, "−" + rows.Count(r => r.Kind == '-')) + (change.Before == null ? Term.Paint(Term.Dim, "  new file") : ""));
            // Keep two lines of context around each change and mark the gaps.
            var keep = new bool[rows.Count];
            for (int i = 0; i < rows.Count; i++) if (rows[i].Kind != ' ') for (int j = Math.Max(0, i - 2); j <= Math.Min(rows.Count - 1, i + 2); j++) keep[j] = true;
            bool gap = false;
            for (int i = 0; i < rows.Count && budget > 0; i++)
            {
                if (!keep[i]) { gap = true; continue; }
                if (gap && i > 0) Term.Line(Term.Paint(Term.Dim, "       ⋯"));
                gap = false; budget--;
                var row = rows[i]; string number = (row.After ?? row.Before)?.ToString() ?? "";
                string text = Term.Clip(row.Text.Replace("\t", "    "), Term.Width - 12);
                Term.Line(Term.Paint(Term.Dim, number.PadLeft(6) + " ") + (row.Kind switch { '+' => Term.Paint(Term.Green, "+ " + text), '-' => Term.Paint(Term.Red, "- " + text), '@' => Term.Paint(Term.Dim, "  " + text), _ => "  " + text }));
            }
            if (budget <= 0) { Term.Line(Term.Paint(Term.Dim, "  … more changes not shown. Use /diff PATH for one file.")); return; }
        }
    }

    void Keep(string path)
    {
        if (path.Length == 0)
        {
            int n = CodeChangeDecisions.KeepAll(store, session);
            Term.Line(Term.Paint(Term.Green, n == 1 ? "  ✓ Kept 1 file." : $"  ✓ Kept {n} files.") + Term.Paint(Term.Dim, "  Nothing is final until you commit."));
            return;
        }
        CodeChangeDecisions.Keep(store, session, path);
        Term.Line(Term.Paint(Term.Green, "  ✓ Kept " + path + ".") + Term.Paint(Term.Dim, "  " + CodeChangeDecisions.Tally(session)));
    }

    /// <summary>/undo FILE puts one file back; /undo FILE part N reverts one part (numbered as /undo FILE parts lists them).</summary>
    void UndoFile(string rest)
    {
        var match = System.Text.RegularExpressions.Regex.Match(rest, @"^(?<path>.+?)\s+(?<verb>parts?)(?:\s+(?<n>\d+))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        string path = match.Success ? match.Groups["path"].Value.Trim() : rest;
        var change = session.Changes.LastOrDefault(c => !c.Restored && c.Path.Equals(path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        if (match.Success && change != null && !match.Groups["n"].Success)
        {
            var hunks = CodeChangeDecisions.Hunks(change);
            Term.Line();
            foreach (var h in hunks) Term.Line($"  {Term.Paint(Term.Accent, (h.Index + 1).ToString().PadLeft(2))}  {h.Title}  " + Term.Paint(Term.Green, "+" + h.NewCount) + " " + Term.Paint(Term.Red, "−" + h.OldCount));
            Term.Line(Term.Paint(Term.Dim, "  Undo one with /undo " + change.Path + " part NUMBER."));
            return;
        }
        try
        {
            string said = match.Success && match.Groups["n"].Success
                ? CodeChangeDecisions.UndoPart(store, session, path, int.Parse(match.Groups["n"].Value) - 1)
                : CodeChangeDecisions.Undo(store, session, path);
            Term.Line(Term.Paint(Term.Green, "  ✓ " + said) + Term.Paint(Term.Dim, "  " + CodeChangeDecisions.Tally(session)));
        }
        catch (IOException conflict) { Term.Line(Term.Paint(Term.Yellow, "  ! " + conflict.Message)); }
    }

    void Rewind(bool undo)
    {
        var turn = undo ? CodeRewind.LatestUndoable(session) : CodeRewind.LatestRedoable(session);
        if (turn == null) { Term.Line(Term.Paint(Term.Dim, undo ? "  Nothing to undo in this session." : "  Nothing to redo.")); return; }
        Term.Line("  " + (undo ? "Undo" : "Redo") + ": " + Term.Paint(Term.Bold, Term.Clip(turn.Text.ReplaceLineEndings(" "), Term.Width - 14)));
        if (undo)
        {
            var plan = CodeRewind.PreviewUndo(store, session, turn);
            if (plan.Length == 0) { Term.Line(Term.Paint(Term.Dim, "  That request changed no files.")); }
            foreach (var change in plan.Take(30))
                Term.Line("    " + (change.Lost || change.Conflict ? Term.Paint(Term.Yellow, "! " + change.Path + (change.Lost ? "  " + SnapshotRestore.VersionGone : "  changed since") + "; will be left alone") : (change.To == null ? Term.Paint(Term.Red, "- ") : change.From == null ? Term.Paint(Term.Green, "+ ") : Term.Paint(Term.Accent, "~ ")) + change.Path));
            if (plan.Length > 30) Term.Line(Term.Paint(Term.Dim, $"    … and {plan.Length - 30} more"));
            if (Term.Interactive)
            {
                Term.Write($"  Put these files back?  {Term.Paint(Term.Accent, "y")} yes   {Term.Paint(Term.Accent, "n")} no  › ");
                if (Choose("yn\x1b", CancellationToken.None) != 'y') { Term.Line("no"); return; }
                Term.Line("yes");
            }
        }
        var result = undo ? CodeRewind.Undo(store, session, turn.Id) : CodeRewind.Redo(store, session, turn.Id);
        Term.Line(Term.Paint(Term.Green, $"  ✓ {result.Restored} restored, {result.Created} created, {result.Deleted} deleted") +
            (result.Conflicts.Length > 0 ? Term.Paint(Term.Yellow, $"  ·  left alone: {string.Join(", ", result.Conflicts.Take(8))}") : "") +
            (result.NotPutBack.Length > 0 ? Term.Paint(Term.Yellow, $"  ·  could not be put back: {result.NotPutBackWords}") : ""));
        if (result.Saved.Length > 0) Term.Line("  " + result.SavedWords);
    }

    void Agent(string rest)
    {
        var agents = CodeCustomization.Agents(host, scope.Root);
        if (rest.Length == 0)
        {
            if (agents.Count == 0) { Term.Line(Term.Paint(Term.Dim, "  No custom agents. Add Markdown files to .mason/agents.")); return; }
            foreach (var a in agents) Term.Line($"  {(a.Name.Equals(session.Agent, StringComparison.OrdinalIgnoreCase) ? Term.Paint(Term.Green, "●") : Term.Paint(Term.Dim, "○"))} {Term.Paint(Term.Accent, a.Name)}  {Term.Paint(Term.Dim, a.Description)}");
            Term.Line(Term.Paint(Term.Dim, "  Choose with /agent NAME, or /agent none."));
            return;
        }
        if (rest.Equals("none", StringComparison.OrdinalIgnoreCase)) { session.Agent = null; store.Save(session); Term.Line(Term.Paint(Term.Dim, "  No agent selected.")); return; }
        var agent = agents.FirstOrDefault(a => a.Name.Equals(rest, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException("No agent named " + rest + ". /agent lists them.");
        session.Agent = agent.Name; if (agent.Mode == "ask") session.Mode = "ask";
        store.Save(session);
        Term.Line("  Agent: " + Term.Paint(Term.Bold, agent.Name) + Term.Paint(Term.Dim, "  ·  " + ModeName()));
    }
}
