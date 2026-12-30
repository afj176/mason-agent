using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;

/// <summary>
/// mason chat: a conversation, not the coding agent. It uses the same conversation store as the app's Chat, so a chat
/// started in either place continues in the other, and the same tools: the web, skills and MCP, each switchable per
/// conversation. Chat is not tied to a project, so it never gets file, shell or code tools.
/// </summary>
internal sealed partial class Interactive
{
    ChatLibrary? chats;
    ChatConversation? conversation;
    readonly Queue<(ChatApprovalRequest Request, TaskCompletionSource<ChatApprovalAnswer> Answer)> chatApprovals = new();

    static readonly (string, string)[] ChatHelp =
    [
        ("/new", "Start a new conversation"),
        ("/resume [number]", "List recent chats, or continue one"),
        ("/attach FILE", "Attach a file to your next message (text, Markdown, CSV, JSON, HTML, code, DOCX)"),
        ("/thinking auto|off|low|medium|high", "How much the model thinks before answering (/reasoning does the same)"),

        ("/tools", "This chat's tools: web, skills and MCP, each on or off"),
        ("/tools on|off web|skills|mcp", "Switch one on or off for this chat"),
        ("/discover [TEXT]", "Models that are new and fit this computer, or a search in plain words"),
        ("/model [number|name]", "List running and saved connections, or switch model"),
        ("/update [install|on|off]", "Check for a newer Mason release now, install it, or switch the daily check on or off"),
        ("/search [use PROVIDER|test]", "Where web_search sends searches: DuckDuckGo, SearXNG, Brave Search or Tavily"),
        ("/help", "This list"),
        ("/exit", "Leave (Ctrl+C twice also works)"),
    ];

    public static async Task<int> StartChat(string[] args)
    {
        Term.Start();
        var values = new Dictionary<string, string>(StringComparer.Ordinal); bool resume = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--resume") { resume = true; continue; }
            var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
            if (name is not ("endpoint" or "model") || i + 1 >= args.Length || !values.TryAdd(name, args[++i]))
                throw new ArgumentException("Unknown or repeated option " + args[i] + ". Run mason --help.");
        }
        if (values.ContainsKey("endpoint") != values.ContainsKey("model")) throw new ArgumentException("Use --endpoint and --model together.");
        string host = Path.GetFullPath(DataHome());
        // Chat has no project. The engine's store still remembers which model the chat used last.
        var place = Directory.CreateDirectory(Path.Combine(host, "cli", "chat")).FullName;
        ChatLibrary library;
        try { library = new ChatLibrary(host); }
        catch (IOException)
        {
            Console.Error.WriteLine("The chat history is busy. Try mason chat again in a moment.");
            return 1;
        }
        using (library)
        {
            using var store = Open(host, place);
            var session = (store.Summaries.FirstOrDefault(s => s.Workspace.Equals(place, StringComparison.OrdinalIgnoreCase)) is { } row ? store.Find(row.Id) : null) ?? store.New(place);
            var app = new Interactive(host, new CodeWorkspace(place), store, session) { chats = library };
            if (values.TryGetValue("endpoint", out var endpoint)) app.PinEndpoint(endpoint, values["model"]);
            try { return await app.ChatLoop(resume); }
            finally { app.StopAllModels(); }
        }
    }

    async Task<int> ChatLoop(bool resume)
    {
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; if (run is { } active) { try { active.Cancel(); } catch (ObjectDisposedException) { } } else Interlocked.Increment(ref interrupts); };
        var library = chats!;
        if (resume)
        {
            conversation = library.State.Conversations.Where(c => c.Turns.Count > 0).OrderByDescending(c => c.Updated).FirstOrDefault();
            if (conversation == null) Term.Line(Term.Paint(Term.Dim, "  There is no earlier chat to continue; starting a new one."));
        }
        if (conversation == null) conversation = ChatLibrary.Own();
        else library.State.Selected = conversation.Id;
        if (profile == null) await SelectModel(null, quiet: true);
        Term.Line();
        Term.Line("  " + Term.Paint(Term.Bold + Term.Accent, "Mason Chat") + Term.Paint(Term.Dim, "  ·  model ") + (profile?.DisplayName ?? Term.Paint(Term.Yellow, needsModelChoice ? "choose with /model" : "none connected")) + Term.Paint(Term.Dim, "  ·  /help for commands"));
        UpdateNotice();
        NameUnread(library);
        if (resume && conversation.Turns.Count > 0) ShowRecent(conversation);
        if (profile == null && !needsModelChoice) NoModelHelp();
        while (true)
        {
            var input = await ReadInput("chat");
            if (input == null) { Term.Line(); return 0; }
            if (input.Length == 0) continue;
            try
            {
                if (input[0] == '/') { if (!await ChatCommand(input)) return 0; continue; }
                await ChatSend(input);
            }
            catch (Exception error) when (error is not OutOfMemoryException) { Term.Line(Term.Paint(Term.Red, "✗ " + error.Message)); }
        }
    }

    /// <summary>The chats that can't be read are left out, and named where chats are listed (docs/design/review-fixes.md §25).</summary>
    static void NameUnread(ChatLibrary library) { if (library.UnreadNotice.Length > 0) Term.Line(Term.Paint(Term.Yellow, "  " + library.UnreadNotice)); }

    void SaveChats()
    {
        try { chats!.Save(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Yellow, "  History was not saved: " + e.Message)); }
    }

    static void ShowRecent(ChatConversation chat)
    {
        Term.Line(Term.Paint(Term.Dim, "  Continuing ") + chat.Title);
        foreach (var turn in chat.Turns.TakeLast(4))
        {
            Term.Line();
            Term.Line("  " + Term.Paint(Term.Bold, turn.Role == "user" ? "You" : turn.Model.Length > 0 ? turn.Model : "Assistant"));
            foreach (var line in Term.Markdown(turn.Text, save: false).Take(12)) Term.Line("  " + Term.Paint(Term.Dim, "│ ") + line);
        }
    }

    async Task<bool> ChatCommand(string input)
    {
        int space = input.IndexOf(' ');
        string name = (space < 0 ? input : input[..space]).ToLowerInvariant(), rest = space < 0 ? "" : input[(space + 1)..].Trim();
        var library = chats!; var chat = conversation!;
        switch (name)
        {
            case "/exit" or "/quit": return false;
            case "/help" or "/?":
                Term.Line();
                foreach (var (command, text) in ChatHelp) Term.Line($"  {Term.Paint(Term.Accent, command.PadRight(40))} {Term.Paint(Term.Dim, text)}");
                Term.Line(); Term.Line(Term.Paint(Term.Dim, "  While Mason answers: Esc or Ctrl+C stops it. Approvals take one key: y once, a always, n no."));
                return true;
            case "/new":
                conversation = ChatLibrary.Own(profile?.Id);
                Term.Line(Term.Paint(Term.Dim, "  New conversation."));
                return true;
            case "/resume":
            {
                library.Refresh();
                var recent = library.State.Conversations.Where(c => c.Turns.Count > 0).OrderByDescending(c => c.Updated).Take(20).ToList();
                if (recent.Count == 0) { Term.Line(Term.Paint(Term.Dim, "  There are no earlier chats yet.")); NameUnread(library); return true; }
                if (rest.Length == 0)
                {
                    Term.Line();
                    for (int i = 0; i < recent.Count; i++)
                        Term.Line($"  {Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2))}  {(recent[i] == chat ? Term.Paint(Term.Bold, Term.Clip(recent[i].Title, 60)) : Term.Clip(recent[i].Title, 60))}" +
                            Term.Paint(Term.Dim, $"  ·  {recent[i].Turns.Count(t => t.Role == "user")} messages  ·  {recent[i].Updated.LocalDateTime:g}" + (recent[i] == chat ? "  ← current" : "")));
                    NameUnread(library);
                    if (!Term.Interactive) { Term.Line(Term.Paint(Term.Dim, "  Continue one with /resume NUMBER.")); return true; }
                    Term.Write("  Number to continue (Enter keeps this one): ");
                    rest = Console.ReadLine()?.Trim() ?? "";
                    if (rest.Length == 0) return true;
                }
                if (!int.TryParse(rest, out var number) || number < 1 || number > recent.Count) throw new ArgumentException("Use a number from the /resume list.");
                conversation = recent[number - 1]; library.State.Selected = conversation.Id; SaveChats();
                ShowRecent(conversation);
                return true;
            }
            case "/attach":
            {
                if (rest.Length == 0) throw new ArgumentException("Use /attach FILE.");
                if (chat.DraftAttachments.Count >= 6) throw new ArgumentException("Attach up to six files per message.");
                var attachment = library.Import(Path.GetFullPath(rest.Trim('"')));
                chat.DraftAttachments.Add(attachment); SaveChats();
                Term.Line(Term.Paint(Term.Dim, "  Attached " + attachment.Label + ". It goes with your next message."));
                return true;
            }
            case "/thinking" or "/reasoning": Thinking(rest); return true;
            case "/update": return await UpdateCommand(rest);
            case "/search": await WebSearchCommand(rest); return true;
            case "/tools":
            {
                var words = rest.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length == 2 && words[0] is "on" or "off" && words[1] is "web" or "skills" or "mcp")
                {
                    bool on = words[0] == "on";
                    if (words[1] == "web") chat.Tools.Web = on; else if (words[1] == "skills") chat.Tools.Skills = on; else chat.Tools.Mcp = on;
                    SaveChats();
                }
                else if (words.Length != 0) throw new ArgumentException("Use /tools, or /tools on|off web|skills|mcp.");
                ShowChatTools(chat);
                return true;
            }
            case "/model":
                if (rest.Length == 0) await ListModels();
                else if (await SelectModel(rest)) Term.Line("  Model: " + Term.Paint(Term.Bold, profile!.DisplayName));
                return true;
            case "/models": await ModelsCommand(rest); return true;
            case "/discover": await DiscoverCommand(rest); return true;
        }
        Term.Line(Term.Paint(Term.Yellow, "  Unknown command " + name + ".") + Term.Paint(Term.Dim, " /help lists them."));
        return true;
    }

    void ShowChatTools(ChatConversation chat)
    {
        string State(bool on) => on ? Term.Paint(Term.Green, "on ") : Term.Paint(Term.Yellow, "off");
        bool internet = ChatTools.InternetOn(host);
        int skills = CodeSkills.Computer(host).Count, servers = CodeMcpRegistry.Active(host).Count(s => s.Tools.Length > 0);
        Term.Line("  " + "web".PadRight(8) + State(chat.Tools.Web) + Term.Paint(Term.Dim, "  web_fetch and web_search; every new host asks" + (internet ? "" : CodeNetworkSettings.ComputerProblem(host) is { } unread ? " · " + unread + " It counts as off." : " · the computer's internet setting is off (/network computer ask in mason)")));
        Term.Line("  " + "skills".PadRight(8) + State(chat.Tools.Skills) + Term.Paint(Term.Dim, "  read_skill · " + skills + " skill" + (skills == 1 ? "" : "s") + " from bundles and " + Path.Combine(host, "skills")));
        Term.Line("  " + "mcp".PadRight(8) + State(chat.Tools.Mcp) + Term.Paint(Term.Dim, "  " + servers + " MCP server" + (servers == 1 ? "" : "s") + " with allowed tools; every call asks"));
        Term.Line(Term.Paint(Term.Dim, "  Tools are offered only to a llama.cpp connection; otherwise: " + ChatTools.Unsupported));
    }

    async Task ChatSend(string input)
    {
        var library = chats!; var chat = conversation!;
        if (!await EnsureModel()) return;
        using var cancellation = new CancellationTokenSource(); run = cancellation;
        using var client = new LocalAiClient();
        var attached = chat.DraftAttachments.ToList();
        var content = ChatRequests.UserContent(input, attached);
        var options = JsonSerializer.Deserialize<ChatGenerationOptions>(JsonSerializer.Serialize(chat.Generation))!;
        // The live turn (live-runs.md): "Getting ready" while the model is checked and the conversation measured, then
        // thinking, text that streams into scrollback line by line, and tool rows as they start and finish.
        var live = new CodeLiveTurn();
        var printer = new LivePrinter();
        var clock = Stopwatch.StartNew(); bool stopping = false;
        Term.Cursor(false);
        ChatServerInfo server; ChatPreparedRequest prepared; string note = "";
        try
        {
            var preparing = Task.Run(async () =>
            {
                var found = await client.ChatServer(profile!, key, cancellation.Token);
                options.Reasoning = found.Reasoning ? CodeThinking.ForChat(options.Reasoning) : "default";

                return (found, await ChatCompactor.Prepare(client, profile!, key, chat, content, chat.Turns.Count, options, found, host, value => note = value, cancellation.Token));
            });
            while (!preparing.IsCompleted)
            {
                if (EscapePressed()) cancellation.Cancel();
                Term.Status(!Typed.Empty ? TypedLine(Later) : printer.Status(live.Snapshot(), "Getting ready") + (note.Length > 0 ? "  ·  " + note : ""));
                await Task.Delay(33);
            }
            (server, prepared) = await preparing;
        }
        catch { Term.Status(""); Term.Cursor(true); run = null; throw; }
        library.Keep(chat);
        void Take(ChatPreparedRequest request)
        {
            note = ""; chat.CompactionStatus = request.Notice;
            if (request.Summary is { } summary) { chat.Compactions.Add(summary); SaveChats(); }
            if (request.Notice.Length > 0) Term.Line(Term.Paint(Term.Dim, "  " + request.Notice));
        }
        Take(prepared);
        if (!ChatTools.Supported(server) && ChatTools.Offered(host, chat.Tools).Length > 0) Term.Line(Term.Paint(Term.Dim, "  " + ChatTools.Unsupported + " This message is sent without tools."));
        var user = new ChatTurn { Text = input, RequestText = content, Attachments = attached };
        var answer = new ChatTurn { Role = "assistant", State = "Streaming", Model = profile!.DisplayName, BudgetSummary = prepared.Plan.Summary };
        chat.Turns.Add(user); chat.Turns.Add(answer); chat.Updated = DateTimeOffset.UtcNow; chat.ProfileId = profile.Id;
        if (chat.Title == "New conversation") chat.Title = ChatConversation.TitleFrom(input);
        chat.DraftAttachments.Clear(); SaveChats();

        // Text from every round is kept: a preamble before a tool call stays in the answer.
        var text = new StringBuilder(); var reasoning = new StringBuilder(); var steps = new Queue<ChatToolStep>(); var starts = new Queue<int>();
        var tools = new ChatTools.Session(host, (request, token) =>
        {
            var reply = new TaskCompletionSource<ChatApprovalAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => reply.TrySetCanceled(token));
            lock (chatApprovals) chatApprovals.Enqueue((request, reply));
            return reply.Task;
        });
        // A prompt the server finds too long is prepared once more. The loop below takes it over: it alone saves and prints.
        TaskCompletionSource? again = null;
        async Task<ChatPreparedRequest> Shorter(CodePromptRefusal? refusal, IReadOnlyList<AiMessage> added)
        {
            var next = await prepared.Shorter!(refusal, added, cancellation.Token); var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (text) { prepared = next; again = taken; }
            await taken.Task.WaitAsync(cancellation.Token); return next;
        }
        var (first, plan) = (prepared.Messages, prepared.Plan);
        var work = Task.Run(() => ChatTools.Run(client, profile, key, first, plan.Output, chat.MaxTokens, options, server, chat.Tools, tools,
            step => { lock (text) { step.At = starts.Count > 0 ? starts.Dequeue() : text.Length; steps.Enqueue(step); } live.ToolFinished(step.Failed, step.Label); },
            chunk => { lock (text) text.Append(chunk); live.Text(chunk); }, chunk => { lock (reasoning) reasoning.Append(chunk); live.Reasoning(chunk); },
            () => { }, cancellation.Token,
            name => { lock (text) starts.Enqueue(text.Length); live.ToolCallStarted(name); }, Shorter));
        try
        {
            while (!work.IsCompleted)
            {
                (ChatApprovalRequest Request, TaskCompletionSource<ChatApprovalAnswer> Answer)? waiting = null;
                lock (chatApprovals) if (chatApprovals.Count > 0) waiting = chatApprovals.Dequeue();
                if (waiting is { } ask) { printer.Pump(live.Snapshot()); Term.Status(""); Term.Cursor(true); ask.Answer.TrySetResult(ChatApprove(ask.Request, cancellation.Token)); Term.Cursor(false); continue; }
                if (EscapePressed() && !stopping) cancellation.Cancel();
                if (cancellation.IsCancellationRequested && !stopping) { stopping = true; Term.Status(""); Term.Line(Term.Paint(Term.Dim, "  Stopping…")); }
                var snapshot = live.Snapshot();
                printer.Pump(snapshot);
                TaskCompletionSource? shortened; lock (text) (shortened, again) = (again, null);
                if (shortened != null) { Term.Status(""); Take(prepared); shortened.SetResult(); }
                Term.Status(!Typed.Empty ? TypedLine(Later) : printer.Status(snapshot, "Waiting for the model") + (note.Length > 0 ? "  ·  " + note : "  ·  Esc to stop"));
                await Task.Delay(33);
            }
        }
        finally { run = null; Term.Status(""); Term.Cursor(true); lock (chatApprovals) chatApprovals.Clear(); }
        try
        {
            var result = await work;
            var feedback = ChatCompletionFeedback.From(result, prepared.Plan); answer.BudgetSummary = prepared.Plan.Summary;
            answer.State = feedback.State; answer.StatusDetail = feedback.Detail; answer.PerformanceSummary = result.PerformanceSummary;
        }
        catch (CodeReplyRepeatsException loop) { loop.Trim(text, reasoning); answer.State = CodeReplyRepeatsException.State; answer.StatusDetail = loop.Message; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            answer.State = error is OperationCanceledException ? "Cancelled" : error is ChatNoFinalAnswerException ? "No final answer" : "Failed";
            answer.StatusDetail = error is OperationCanceledException ? "Stopped before the answer finished." : error.Message;
        }
        live.Finish(); printer.Pump(live.Snapshot(), final: true);
        lock (text) { answer.Text = text.ToString(); answer.Steps.AddRange(steps); }
        lock (reasoning) answer.Reasoning = reasoning.ToString();
        if (live.Snapshot().FirstOrDefault(i => i.Kind == CodeLiveKind.Thinking) is { } thought) answer.ThoughtSeconds = Math.Round(thought.Seconds, 1);
        chat.Updated = DateTimeOffset.UtcNow; SaveChats();
        Term.Line();
        var mark = answer.State == "Complete" ? Term.Paint(Term.Green, "✓") : Term.Paint(Term.Yellow, "●");
        Term.Line("  " + mark + " " + Term.Paint(Term.Dim, answer.State + (answer.PerformanceSummary.Length > 0 ? "  ·  " + answer.PerformanceSummary : "") + $"  ·  {clock.Elapsed.TotalSeconds:0}s"));
        if (answer.StatusDetail.Length > 0) foreach (var line in Wrap(answer.StatusDetail, Term.Width - 6)) Term.Line("    " + Term.Paint(Term.Dim, line));
    }

    /// <summary>One key: y once, a always, n no.</summary>
    static ChatApprovalAnswer ChatApprove(ChatApprovalRequest request, CancellationToken cancellation)
    {
        string bar = Term.Paint(Term.Yellow, "  ▌ ");
        Term.Line();
        Term.Line(bar + Term.Paint(Term.Bold, request.Title));
        foreach (var line in CodeVisible.Wrap(request.Detail, Math.Max(20, Term.Width - 6))) Term.Line(bar + Term.Paint(Term.Dim, line));
        if (!Term.Interactive) { Term.Line(bar + "Declined: there is no terminal to ask."); return ChatApprovalAnswer.No; }
        string always = request.Kind == "host" ? "always (Chat)" : "always";
        Term.Write($"  {Term.Paint(Term.Bold, "Allow?")}  {Term.Paint(Term.Accent, "y")} once   {Term.Paint(Term.Accent, "a")} {always}   {Term.Paint(Term.Accent, "n")} no  › ");
        char choice = Choose("yan\x1b", cancellation);
        switch (choice)
        {
            case 'y': Term.Line(Term.Paint(Term.Green, "allowed once")); return ChatApprovalAnswer.Once;
            case 'a': Term.Line(Term.Paint(Term.Green, "always allowed")); return ChatApprovalAnswer.Always;
            case '\0': Term.Line("cancelled"); return ChatApprovalAnswer.No;
            default: Term.Line(Term.Paint(Term.Yellow, "declined")); return ChatApprovalAnswer.No;
        }
    }
}
