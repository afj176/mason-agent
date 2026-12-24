using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §16: questions wait in line, one card at a time, in the order they came. Answering one
/// shows the next, an answer can settle the ones behind it, and Stop answers all of them with no. Three helpers that draw
/// variants side by side ask at the same time here.</summary>
static class QuestionLineChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string text) => new(text, null, default);

    /// <summary>Where the app and the terminal answer. It counts how many questions are open at once.</summary>
    sealed class Card(Func<CodeApproval, int, Task<bool>> answer)
    {
        public readonly List<CodeApproval> Asked = [];
        public int Open, Most;
        public bool Home = true;
        public async Task<bool> Ask(CodeApproval request, CancellationToken ct)
        {
            int number;
            lock (Asked) { Asked.Add(request); number = Asked.Count; Most = Math.Max(Most, ++Open); Home &= Expected == null || SynchronizationContext.Current == Expected; }
            try { return await answer(request, number).WaitAsync(ct); }
            finally { lock (Asked) Open--; }
        }
        public SynchronizationContext? Expected;
        public string[] Files => Asked.Select(a => a.RuleSubject).ToArray();
    }

    /// <summary>Each helper makes one call, after the wait given for its file, then says it is done.</summary>
    sealed class Helpers(Func<string, CodeAction> call, Func<string, int> wait) : ICodeModel
    {
        public async Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            var file = Regex.Match(messages.First(m => m.Role == "user").Content, @"as a new file (\S+?)\.(?:\s|$)").Groups[1].Value;
            if (messages.Any(m => m.Role == "assistant")) return Done("Finished with " + file + ".");
            await Task.Delay(wait(file), ct);
            return call(file);
        }
    }

    /// <summary>One thread that runs what is posted to it, as the app's window does.</summary>
    sealed class Window : SynchronizationContext
    {
        readonly BlockingCollection<(SendOrPostCallback Work, object? State)> posted = [];
        public override void Post(SendOrPostCallback d, object? state) { try { posted.Add((d, state)); } catch (InvalidOperationException) { } }
        public static void Run(Func<Window, Task> main)
        {
            var prior = Current; var window = new Window(); SetSynchronizationContext(window);
            try
            {
                var all = main(window);
                all.ContinueWith(_ => window.posted.CompleteAdding(), TaskScheduler.Default);
                foreach (var (work, state) in window.posted.GetConsumingEnumerable()) work(state);
                all.GetAwaiter().GetResult();
            }
            finally { SetSynchronizationContext(prior); }
        }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "question-line");
        if (Directory.Exists(root)) Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "profile"));
        int count = 0;
        CodeSession Fresh(out string folder)
        {
            folder = Directory.CreateDirectory(Path.Combine(root, "p" + count++)).FullName;
            Directory.CreateDirectory(Path.Combine(folder, "design")); File.WriteAllText(Path.Combine(folder, "design", "home.html"), "<h1>Home</h1>");
            var session = store.New(folder); session.Permission = CodePermission.ReviewEdits; session.Mode = "build"; store.Save(session);
            return session;
        }
        static CodeAction Write(string file) => Tool("write_file", new { path = file, content = "<h1>" + file + "</h1>" });
        static int Arrive(string file) => file.Contains(".v4.") ? 50 : file.Contains(".v2.") ? 200 : 350;
        static bool Drawn(string folder, int variant) => File.Exists(Path.Combine(folder, "design", $"home.v{variant}.html"));

        // One card at a time, in the order the questions came, and every answer reaches the helper that asked.
        var session = Fresh(out var folder);
        var card = new Card(async (request, _) => { await Task.Delay(500); return !request.RuleSubject.Contains(".v2."); });
        await new CodeEngine(store, new Helpers(Write, Arrive), card.Ask, () => { }).Variants(session, "design/home.html", 3, "", default);
        check(card.Most == 1 && card.Asked.Count == 3, $"three helpers that ask at once show one card at a time: {card.Most} open, {card.Asked.Count} asked");
        check(card.Files.SequenceEqual(["design/home.v4.html", "design/home.v2.html", "design/home.v3.html"]), "the cards come in the order the questions came: " + string.Join(", ", card.Files));
        check(Drawn(folder, 4) && Drawn(folder, 3) && !Drawn(folder, 2) && session.State == "Completed", "each answer reaches the helper that asked: two files are written, the declined one is not");
        check(card.Asked.All(a => a.Description.StartsWith("Helper · ") && a.Subject == a.RuleSubject), "the card says that a helper asks, and Always allow would save the file itself: " + card.Asked[0].Description);

        // The same in a window: the cards are made on its thread.
        var windowed = Fresh(out var windowFolder);
        var windowCard = new Card(async (_, _) => { await Task.Delay(200); return true; });
        Window.Run(async window => { windowCard.Expected = window; await new CodeEngine(store, new Helpers(Write, Arrive), windowCard.Ask, () => { }).Variants(windowed, "design/home.html", 3, "", default); });
        check(windowCard is { Most: 1, Asked.Count: 3, Home: true } && Drawn(windowFolder, 2) && Drawn(windowFolder, 3) && Drawn(windowFolder, 4), "in the app the next card comes up on the window's own thread");

        // Stop, with one card open and two questions behind it.
        var stopped = Fresh(out var stoppedFolder);
        using (var stop = new CancellationTokenSource())
        {
            var open = new Card(async (_, _) => { await Task.Delay(700); stop.Cancel(); await Task.Delay(5000); return true; });
            var clock = System.Diagnostics.Stopwatch.StartNew(); bool cancelled = false;
            try { await new CodeEngine(store, new Helpers(Write, Arrive), open.Ask, () => { }).Variants(stopped, "design/home.html", 3, "", stop.Token); } catch (OperationCanceledException) { cancelled = true; }
            check(cancelled && clock.Elapsed < TimeSpan.FromSeconds(4) && open.Asked.Count == 1 && stopped.State == "Stopped" && !Drawn(stoppedFolder, 2) && !Drawn(stoppedFolder, 3) && !Drawn(stoppedFolder, 4),
                $"Stop answers all of them with no: {open.Asked.Count} shown, nothing written");
        }

        // "Always allow" on the first card is a rule for the folder, so the two behind it need no card.
        var ruled = Fresh(out var ruledFolder);
        var always = new Card(async (request, _) =>
        {
            await Task.Delay(500);
            CodeApprovalRules.Add(store.SettingsRoot, ruledFolder, new(request.Tool, request.Offer!, true, DateTimeOffset.UtcNow));
            return true;
        });
        await new CodeEngine(store, new Helpers(Write, Arrive), always.Ask, () => { }).Variants(ruled, "design/home.html", 3, "", default);
        check(always.Asked.Count == 1 && CodeApprovalRules.Load(store.SettingsRoot, ruledFolder).Single().Subject == "design/" && Drawn(ruledFolder, 2) && Drawn(ruledFolder, 3) && Drawn(ruledFolder, 4),
            "a rule saved on the first card answers the ones behind it: " + always.Asked.Count + " asked");

        // "All commands this session" is given for the session the user sees, and holds for its helpers.
        static CodeAction Echo(string file) => Tool("run_command", new { executable = "cmd.exe", arguments = new[] { "/c", "echo " + file } });
        var commands = Fresh(out _);
        var all = new Card(async (_, _) => { await Task.Delay(500); CodeSessionAllows.AllowCommands(commands.Id); return true; });
        await new CodeEngine(store, new Helpers(Echo, Arrive), all.Ask, () => { }).Variants(commands, "design/home.html", 3, "", default);
        check(all.Asked is [{ Tool: "run_command" }], "all commands this session answers the helpers' commands too: " + all.Asked.Count + " asked");
        CodeSessionAllows.Clear(commands.Id);

        // The same command from three helpers, declined once.
        var same = Fresh(out _);
        var no = new Card(async (_, _) => { await Task.Delay(500); return false; });
        await new CodeEngine(store, new Helpers(_ => Echo("same"), Arrive), no.Ask, () => { }).Variants(same, "design/home.html", 3, "", default);
        check(no.Asked.Count == 1, "a command that was declined is not asked about again by the next helper: " + no.Asked.Count + " asked");

        // While a helper's question is open the request isn't working: that never counts toward its time limit.
        var timed = Fresh(out var timedFolder); int step = 0;
        var slow = new Card(async (_, _) => { await Task.Delay(3500); return true; });
        await new CodeEngine(store, new Steps(() => step++ switch
        {
            0 => Tool("delegate_task", new { task = "Write a.txt.", files = new[] { "a.txt" } }),
            1 => Tool("write_file", new { path = "a.txt", content = "a\n" }),
            2 => Done("Wrote a.txt."),
            _ => Done("Done.")
        }), slow.Ask, () => { }) { TimeLimit = TimeSpan.FromSeconds(2) }.Run(timed, "Use a helper for a.txt.", default);
        check(timed.State == "Completed" && File.Exists(Path.Combine(timedFolder, "a.txt")), "a helper's open question does not use up the request's time: " + timed.State + " " + timed.Detail);
    }

    sealed class Steps(Func<CodeAction> next) : ICodeModel
    {
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(next());
    }
}
