using System.Runtime.InteropServices;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25 and §26: one dialog at a time, and what fails in a timer, in the window's queue or
/// in one part of a page never ends the app and never keeps the rest from showing.</summary>
static class WindowGuardChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        // ---- one place for every dialog
        var place = new CodeDialogPlace(); var open = new TaskCompletionSource<int>(); int shown = 0;
        var first = place.Show(() => { shown++; return open.Task; });
        check(place.Taken && !first.IsCompleted, "a dialog takes the place");
        var second = await place.Show(() => { shown++; return Task.FromResult(7); });
        check(second == null && shown == 1 && place.Taken, "another one is not tried while it is open, and says that nobody was asked");
        open.SetResult(3);
        check(await first == 3 && !place.Taken, "its answer comes back, and the place is free again");
        check(await place.Show<int>(() => throw new COMException("Only a single ContentDialog can be open at any time.")) == null && !place.Taken, "one that can't open because of a dialog it doesn't know of says the same");
        check(await place.Show<int>(async () => { await Task.Yield(); throw new InvalidOperationException("gone"); }) == null && !place.Taken, "so does one whose window is gone");
        bool out_ = false; try { await place.Show<int>(() => throw new ArgumentException("a fault of ours")); } catch (ArgumentException) { out_ = true; }
        check(out_ && !place.Taken, "any other failure comes out, and the place is free");

        // ---- ticks and queued work
        var written = new List<Exception>(); var guard = new CodeCallGuard(written.Add); int runs = 0;
        void Tick() { runs++; if (runs > 1) throw new IOException("the file is damaged"); }
        for (int i = 0; i < 100; i++) guard.Run(Tick);
        check(runs == 100 && written.Count == 1 && written[0].Message == "the file is damaged", "a tick that fails a hundred times is called a hundred times and written down once");
        void Other() => throw new IOException("the file is damaged");
        void Another() => throw new InvalidOperationException("something else");
        guard.Run(Other); guard.Run(Another);
        check(written.Count == 3, "the same failure somewhere else, and another one here, are written down too");
        void Cancelled() => throw new OperationCanceledException();
        guard.Run(Cancelled);
        await guard.Run(async () => { await Task.Yield(); throw new TaskCanceledException(); });
        check(written.Count == 3, "work that was cancelled is no failure");
        async Task Later() { await Task.Yield(); throw new COMException("closed"); }
        await guard.Run(Later); await guard.Run(Later);
        check(written.Count == 4 && written[^1].Message == "closed", "work that goes on later is guarded to its end");
        var folder = Path.Combine(root, "guard-" + Guid.NewGuid().ToString("N")[..8]); var log = new CodeCallGuard(e => CodeCrashLog.Add(folder, e, "2.39.0", DateTimeOffset.Now));
        for (int i = 0; i < 20; i++) log.Run(Other);
        check(File.ReadAllLines(Path.Combine(folder, CodeCrashLog.File)).Count(l => l.StartsWith("== ")) == 1, "crash.txt has it once");

        // ---- the parts of a page
        var drawn = new List<string>(); written.Clear();
        var said = guard.Draw(() => drawn.Add("title"), () => throw new IOException("The saved notes could not be read."), () => drawn.Add("thread"), () => throw new UnauthorizedAccessException("Access is denied."), () => drawn.Add("files"));
        check(string.Join(" ", drawn) == "title thread files" && said == "The saved notes could not be read." && written.Count == 0, "a file one part can't read keeps no other from showing, and the page says which");
        void Broken() { object? nothing = null; _ = nothing!.ToString(); }
        said = guard.Draw(Broken, () => drawn.Add("again"));
        check(drawn[^1] == "again" && said == CodeCallGuard.Undrawn && written is [NullReferenceException], "a fault of ours is written down and said in plain words");
        check(guard.Draw(() => { }, () => throw new OperationCanceledException()) == null, "a page that is drawn whole says nothing");

        // ---- notes that can't be read (they stood between a click on a session and its thread)
        var home = Directory.CreateDirectory(Path.Combine(folder, "home")).FullName; var project = Directory.CreateDirectory(Path.Combine(folder, "project")).FullName;
        for (int i = 0; i < CodeNotes.Limit - 1; i++) CodeNotes.Add(home, new CodeWorkspace(project), "Note number " + i + " of this project.");
        check(!CodeNotes.Full(home, project), "one place is left for a note");
        CodeNotes.Add(home, new CodeWorkspace(project), "The last note of this project."); check(CodeNotes.Full(home, project), "no place is left");
        var file = Directory.GetFiles(Path.Combine(home, "project-notes")).Single(); File.WriteAllText(file, "[{");
        check(!CodeNotes.Full(home, project), "damaged notes are not full, and nothing is thrown");
        said = guard.Draw(() => CodeNotes.Load(home, project));
        check(said != null && said.StartsWith("The saved notes could not be read") && said.Contains(file), "their part of the page names the file");
    }
}
