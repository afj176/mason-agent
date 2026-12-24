using System.Text.Json;
using Mason.Code;

/// <summary>Rewind and fork cut the conversation where the request's messages begin (docs/design/review-fixes.md §15),
/// whatever went with the request or came in between.
/// Fast run: Mason.CodeChecks --request-places-checks FOLDER.</summary>
static class RequestPlacesChecks
{
    sealed class Model(Func<int, CodeAction> next) : ICodeContextModel, ICodeImageReader
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(next(step++));
        public Task<bool> ReadsImages(CancellationToken ct) => Task.FromResult(true);
        // Roomy enough that nothing is shortened unless a check asks for it.
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct) { int tokens = messages.Sum(m => m.Content.Length) / 4; return Task.FromResult(new CodeContextUsage(tokens, 200_000, 200_000 - tokens, "fixture")); }
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) => Task.FromResult(new CodeDigest("They talked about the cart."));
    }
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Done(string message) => new(message, null, default);
    static CodeSession Copy(CodeSession session) => JsonSerializer.Deserialize<CodeSession>(JsonSerializer.Serialize(session))!;

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "request places");
        var workspace = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        File.WriteAllText(Path.Combine(workspace, "cart.py"), "total = 3\n");
        File.WriteAllBytes(Path.Combine(workspace, "shot.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "settings"));

        // Five requests: a plain one, one that names a file, one that reads a picture, one steered while it ran, a plain one.
        var whole = store.New(workspace); whole.Permission = CodePermission.WorkspaceEdits; whole.Mode = "build";
        CodeEngine engine = null!;
        engine = new CodeEngine(store, new Model(step =>
        {
            if (step == 4) engine.SendWhileRunning(whole, "Use tabs, please.", steer: true);
            return step switch { 0 => Done("One."), 1 => Done("Two."), 2 => Tool("read_file", new { path = "shot.png" }), 3 => Done("Three."), 4 => Tool("read_file", new { path = "cart.py" }), 5 => Done("Four."), _ => Done("Five.") };
        }), (_, _) => Task.FromResult(true), () => { });
        string[] requests = ["First question", "Look at @cart.py", "What is in the picture?", "Tidy the cart", "Last question"], expected = ["One.", "Two.", "Three.", "Four.", "Five."];
        foreach (var request in requests)
        {
            if (request.Contains('@')) whole.References.Add("cart.py");
            await engine.Run(whole, request, default);
            whole.References.Clear();
        }
        CodeTurn[] turns = [.. whole.Turns.Where(t => t.Role == "user")];
        // The answers left in the conversation, which is what the model remembers.
        string[] Answers(CodeSession session) => [.. expected.Where(answer => session.Messages.Any(m => m.Role == "assistant" && m.Content.Contains(answer)))];
        check(turns.Select(t => t.Text).SequenceEqual(requests) && Answers(whole).Length == 5 && whole.Messages.Any(m => m.Images is { Count: > 0 }) && whole.Messages.Any(m => m.Content == CodeEngine.SteerLead + "Use tabs, please.") && whole.Messages.Any(m => m.Content.Contains("total = 3")),
            "The conversation holds a file named with @, a picture in a message of its own and a message sent during a run");

        async Task Cuts(CodeSession from, string when)
        {
            for (int i = 0; i < turns.Length; i++)
            {
                var session = Copy(from);
                CodeTurnRewind.Apply(store, session, turns[i].Id, RewindScope.Conversation);
                check(Answers(session).SequenceEqual(expected.Take(i)) && !session.Messages.Any(m => m.Content.Contains(requests[i])) && session.Messages.LastOrDefault()?.Role != "user" && CodeContext.Active(session) is null or { ThroughMessages: > 0 },
                    when + ": rewinding to “" + requests[i] + "” leaves what came before it, whole, and nothing of it");
                var (fork, _) = CodeSessionTransfer.Fork(store, Copy(from), turns[i].Id, false);
                check(Answers(fork).SequenceEqual(expected.Take(i)) && fork.Messages.Count == session.Messages.Count, when + ": a fork before “" + requests[i] + "” holds the same");
            }
            await Task.CompletedTask;
        }
        await Cuts(whole, "Mentions, pictures and steering");
        // A shortened conversation keeps every message in the journal; the summary only stands in for them in the prompt.
        var brief = Copy(whole);
        await CodeContext.Prepare(brief, new("system", CodeProtocol.Instructions), new Model(_ => Done("")), () => { }, _ => { }, default, force: true);
        check(brief.Checkpoints.Count == 1 && CodeContext.Active(brief) != null && brief.Messages.Count == whole.Messages.Count, "The conversation was shortened with a summary, and its messages stay");
        await Cuts(brief, "After shortening");
        // Rewound, gone on with, and rewound again.
        var again = Copy(whole);
        CodeTurnRewind.Apply(store, again, turns[3].Id, RewindScope.Conversation);
        var second = new CodeEngine(store, new Model(_ => Done("Six.")), (_, _) => Task.FromResult(true), () => { });
        await second.Run(again, "Look at @cart.py again", default);
        await second.Run(again, "And now?", default);
        CodeTurnRewind.Apply(store, again, again.Turns.Single(t => t.Text == "Look at @cart.py again").Id, RewindScope.Conversation);
        check(Answers(again).SequenceEqual(expected.Take(3)) && !again.Messages.Any(m => m.Content.Contains("Six.")), "A session that was rewound is cut in the right place again");
        // A session that went on in a worktree has the whole conversation, so its requests keep their places there.
        var worktree = CodeExperiment.Continue(store, Copy(whole), Directory.CreateDirectory(Path.Combine(root, "project-try")).FullName, new(workspace, whole.Id, null, "0"), "try");
        CodeTurnRewind.Apply(store, worktree, worktree.Turns.Single(t => t.Text == requests[2]).Id, RewindScope.Conversation);
        check(Answers(worktree).SequenceEqual(expected.Take(2)), "A session continued in a worktree can be rewound to a request made before it");
        // Requests of an old version have no place: nothing changes and Mason says so.
        var old = Copy(whole);
        old.Turns.Single(t => t.Id == turns[2].Id).MessageIndex = null;
        int messages = old.Messages.Count; string said = "";
        try { CodeTurnRewind.Apply(store, old, turns[2].Id, RewindScope.Conversation); } catch (InvalidOperationException e) { said = e.Message; }
        check(said.StartsWith("The conversation can't be rewound to this message") && old.Messages.Count == messages && old.Turns.Count == whole.Turns.Count && !CodeSessionTransfer.CanFork(old.Turns.Single(t => t.Id == turns[2].Id)),
            "A request saved without its place leaves the conversation as it is, and Mason says so");
    }
}
