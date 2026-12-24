using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>A session that outgrows what its file may hold, nearly always by its screenshots, leaves its oldest pictures out
/// of the file and goes on (docs/design/review-fixes.md §25).
/// Fast run: Mason.CodeChecks --large-session-checks FOLDER.</summary>
static class LargeSessionChecks
{
    const int Limit = 24 * 1024 * 1024;
    const string Gone = "[picture no longer kept]";

    sealed class Model(Func<int, CodeAction> next) : ICodeContextModel, ICodeImageReader
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) => Task.FromResult(next(step++));
        public Task<bool> ReadsImages(CancellationToken ct) => Task.FromResult(true);
        public Task<CodeContextUsage> Measure(IReadOnlyList<CodeMessage> messages, bool digest, CancellationToken ct) => Task.FromResult(new CodeContextUsage(messages.Sum(m => m.Content.Length) / 4, 200_000, 150_000, "stand-in"));
        public Task<CodeDigest> Summarize(IReadOnlyList<CodeMessage> messages, CancellationToken ct) => Task.FromResult(new CodeDigest("They drew an icon."));
    }

    /// <summary>A picture about as large as a screenshot, different for every number.</summary>
    static string Picture(int number)
    {
        var bytes = new byte[180_000]; new Random(number).NextBytes(bytes);
        return "data:image/png;base64," + Convert.ToBase64String(bytes);
    }
    static void Screenshot(CodeSession session, int number)
    {
        session.Messages.Add(new("assistant", JsonSerializer.Serialize(new { version = 1, message = "I look at the screen.", tool = new { name = "computer", arguments = new { action = "screenshot" } } })));
        session.Messages.Add(new("user", JsonSerializer.Serialize(new { tool_result = "computer", activity_id = Guid.NewGuid(), state = "Completed", result = "Screenshot " + number + " taken." })));
        session.Messages.Add(new("user", "The computer screenshot " + number + ".") { Images = [Picture(number)] });
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "large sessions");
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        for (int i = 0; i < 3; i++)
        {
            var shot = new byte[1_500_000]; new Random(i).NextBytes(shot); new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(shot, 0);
            File.WriteAllBytes(Path.Combine(project, "shot" + i + ".png"), shot);
        }
        string folder = Path.Combine(root, "sessions");
        string FileOf(CodeSession session) => Path.Combine(folder, "code-sessions", session.Id.ToString("N") + ".json");
        // Sessions are read as the next start of Mason reads them.
        CodeSession Reopened(Guid id) { using var store = new CodeStore(folder); return store.Find(id) ?? throw new InvalidOperationException(string.Join(" ", store.Unreadable)); }
        static string Said(Action action) { try { action(); return ""; } catch (Exception error) { return error.Message; } }
        static int Kept(CodeSession session) => session.Messages.Count(m => m.Images is { Count: > 0 });

        CodeSession session; Guid summary;
        using (var store = new CodeStore(folder))
        {
            session = store.New(project); session.Title = "Draw a toolbar icon"; session.Permission = CodePermission.WorkspaceEdits; session.Mode = "build";
            session.Messages.Add(new("user", JsonSerializer.Serialize(new { request = "Draw this icon in Paint", references = Array.Empty<object>() })) { Images = [Picture(0)] });
            // One tool result with a picture of its own.
            session.Messages.Add(new("assistant", JsonSerializer.Serialize(new { version = 1, message = "I look at the icon.", tool = new { name = "read_file", arguments = new { path = "icon.png" } } })));
            session.Messages.Add(new("user", JsonSerializer.Serialize(new { tool_result = "read_file", activity_id = Guid.NewGuid(), state = "Completed", result = "An icon of 32 × 32 pixels." })) { Images = [Picture(1000)] });
            for (int i = 1; i <= 20; i++) Screenshot(session, i);
            await CodeContext.Prepare(session, new("system", CodeProtocol.Instructions), new Model(_ => new("", null, default)), () => { }, _ => { }, default, force: true);
            summary = CodeContext.Active(session)!.Id;
            // One made from another conversation, which is not used and must not come into use.
            var stale = JsonSerializer.Deserialize<CodeCheckpoint>(JsonSerializer.Serialize(session.Checkpoints[0]))!; stale.Id = Guid.NewGuid(); stale.SourceHash = new string('A', 64); session.Checkpoints.Add(stale);
            store.Save(session);
            var before = File.ReadAllText(FileOf(session));
            check(!before.Contains(Gone) && Kept(JsonSerializer.Deserialize<CodeSession>(before)!) == 22, "A session that fits its file keeps every picture");

            for (int i = 21; i <= 140; i++) Screenshot(session, i);
            check(Said(() => store.Save(session)) == "" && new FileInfo(FileOf(session)).Length is > Limit * 3L / 4 and <= Limit, "A session with 140 screenshots is saved, in a file that Mason can read again");
            check(Kept(session) == 142 && !session.Messages.Any(m => m.Content.Contains(Gone)), "The session in use keeps its pictures");
            int left = CountOf(File.ReadAllText(FileOf(session)), Gone); bool saved = true, steady = true;
            for (int i = 141; i <= 152; i++) { Screenshot(session, i); saved &= Said(() => store.Save(session)) == ""; steady &= CountOf(File.ReadAllText(FileOf(session)), Gone) == left; }
            check(saved && steady, "It makes room for the next screenshots too, instead of starting over at every save");
            for (int i = 153; i <= 200; i++) { Screenshot(session, i); saved &= Said(() => store.Save(session)) == ""; }
            check(saved && new FileInfo(FileOf(session)).Length <= Limit && CountOf(File.ReadAllText(FileOf(session)), Gone) > left, "And it goes on like that, screenshot after screenshot");

            // Rewound to where the file has no picture left, and still too large for it.
            CodeSession Saved() => JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(FileOf(session)))!;
            int cut = Saved().Messages.FindIndex(m => m.Images is { Count: > 0 }) - 3; var later = session.Messages.Skip(cut).ToList();
            session.Messages.RemoveRange(cut, later.Count); store.Save(session);
            check(Kept(session) > 100 && Kept(Saved()) > 60, "After a rewind it leaves out only what it must (" + Kept(Saved()) + " of " + Kept(session) + " pictures are in the file)");
            session.Messages.AddRange(later); store.Save(session);
        }

        var read = Reopened(session.Id);
        int first = read.Messages.FindIndex(m => m.Images is { Count: > 0 });
        var gone = read.Messages.Take(first).Where((m, i) => session.Messages[i].Images is { Count: > 0 }).ToArray();
        check(read.Messages.Count == session.Messages.Count && first > 0 && read.Messages[^1].Images?[0] == Picture(200) && Kept(read) == read.Messages.Skip(first).Count(m => m.Role == "user" && m.Content.StartsWith("The computer screenshot")),
            "Opened again, the newest pictures are there and every message is");
        check(gone.Length + Kept(read) == 202 && gone.All(m => CountOf(m.Content, Gone) == 1) && gone[^1].Content.StartsWith("The computer screenshot ") && gone[^1].Content.EndsWith(".\n" + Gone) && !read.Messages.Skip(first).Any(m => m.Content.Contains(Gone)),
            "Where a picture is gone the model reads so, once, after what was said about it");
        using (var result = JsonDocument.Parse(read.Messages[2].Content))
            check(result.RootElement.GetProperty("result").GetString() == "An icon of 32 × 32 pixels.\n" + Gone && result.RootElement.GetProperty("tool_result").GetString() == "read_file", "A tool result stays one");
        check(CodeContext.Active(read)?.Id == summary && read.Checkpoints.Count == 2, "The summary that stood for the first messages is still in use, and one that wasn't still isn't");
        check(CodeContext.Ledger(read, read.Messages.Count).Contains("Draw this icon in Paint"), "The request itself can still be read out for the next summary");

        // A run that takes the session past the limit.
        using (var store = new CodeStore(folder))
        {
            var full = store.Find(session.Id)!;
            for (int i = 201; new FileInfo(FileOf(full)).Length < Limit - 900_000; i++) { Screenshot(full, i); store.Save(full); }
            int kept = Kept(full);
            var engine = new CodeEngine(store, new Model(step => step < 3 ? new("I look at the picture.", "read_file", JsonSerializer.SerializeToElement(new { path = "shot" + step + ".png" })) : new("All three look right.", null, default)), (_, _) => Task.FromResult(true), () => { });
            await engine.Run(full, "Compare the three pictures", default);
            check(full.State == "Completed" && full.SaveWarning == null && Kept(full) == kept + 3 && full.Turns[^1].Text == "All three look right.",
                "A run that takes a session past the limit goes on to its end (" + full.State + ", " + (Kept(full) - kept) + " pictures" + (full.SaveWarning is { } warning ? ", " + warning : "") + ")");
            check(new FileInfo(FileOf(full)).Length <= Limit && JsonSerializer.Deserialize<CodeSession>(File.ReadAllText(FileOf(full)))!.Turns[^1].Text == "All three look right.", "And all of it is saved");
        }

        // The whole conversation as a file: it can be imported again.
        using (var store = new CodeStore(folder))
        {
            CodeSession? back = null;
            var exported = CodeSessionTransfer.Export(session, sanitize: false);
            check(Said(() => back = CodeSessionTransfer.Import(store, exported, project)) == "" && back!.Messages.Count == session.Messages.Count && Kept(back) > 0, "The export of such a session can be imported again");
        }

        // Too large by its text alone: said plainly, with the last good file left as it is, and nothing else depends on it.
        using (var store = new CodeStore(folder))
        {
            var wordy = store.New(project); wordy.Title = "A long log"; store.Save(wordy);
            var good = File.ReadAllBytes(FileOf(wordy));
            for (int i = 0; i < 26; i++) wordy.Messages.Add(new("user", new string((char)('a' + i), 1024 * 1024)));
            check(Said(() => store.Save(wordy)) == "This session has grown past 24 MB, so the latest part of it is not saved. Start a new session." && File.ReadAllBytes(FileOf(wordy)).AsSpan().SequenceEqual(good),
                "A session whose text alone is too large says so in plain words, and its last good file stays");
            check(Said(() => store.New(project)) == "" && Said(() => store.ActivateProject(store.ProjectFor(session)!.Id, session.Id)) == "", "A new session and the way to another one don't depend on it");
        }
    }
    static int CountOf(string text, string part) { int count = 0; for (int at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) count++; return count; }
}
