using System.Diagnostics;
using Mason.Code;

/// <summary>docs/design/updates-models.md A: Setup closes the programs that use Mason's files, so an update waits for background
/// runs as well, and the card says so.</summary>
static class UpdateWaitChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "waiting-" + Guid.NewGuid().ToString("N")[..8]); var project = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
        var tasks = new LocalTasks(Path.Combine(home, "data")); using var me = Process.GetCurrentProcess(); long started = me.StartTime.ToUniversalTime().Ticks;
        Guid Add(string state, int pid) { var id = tasks.Register(project, "Tidy", "model", CodePermission.ReviewEdits); tasks.Update(id, new(state, "", pid, started, Session: Guid.NewGuid())); return id; }
        string FileOf(Guid id, string name) => Path.Combine(home, "data", "background-tasks", id.ToString("N"), name);
        check(CodeBackground.AtWork(tasks) == 0, "with no background run there is nothing to wait for");
        var run = Add("Running", me.Id); var asks = Add("Waiting for approval", me.Id); Add("Completed", me.Id); Add("Running", int.MaxValue);
        check(CodeBackground.AtWork(tasks) == 2, "a run that works and one that waits for an OK count; a finished one and one that was cut off don't: " + CodeBackground.AtWork(tasks));
        var terminal = Add("Running", me.Id); var spec = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(FileOf(terminal, "request.json")))!;
        spec["Terminal"] = System.Text.Json.JsonSerializer.SerializeToNode(new TerminalLaunch("ping", [], project)); File.WriteAllText(FileOf(terminal, "request.json"), spec.ToJsonString());
        check(tasks.Spec(terminal).Terminal != null && CodeBackground.AtWork(tasks) == 2, "an open terminal doesn't count: it can stay open for days");
        File.WriteAllText(FileOf(asks, "status.json"), "{");
        check(CodeBackground.AtWork(tasks) == 1, "one that can't be read stops no update");
        tasks.Update(run, tasks.Status(run) with { State = "Completed" }); check(CodeBackground.AtWork(tasks) == 0, "when the last one has ended the update goes on");

        static string Says(bool run = false, bool answer = false, int background = 0, bool waits = false, bool onQuit = false) { var (body, restart) = CodeUpdateWait.Card("2.41.0", run, answer, background, waits, onQuit); return restart + " | " + body; }
        const string now = "Verified. Mason restarts and reopens this session.";
        foreach (var (said, wanted) in new[]
        {
            (Says(), "Restart now | " + now),
            (Says(run: true), "Restart when this run ends | " + now),
            (Says(run: true, waits: true), "Restart when this run ends | Verified. Mason restarts when this run ends and reopens this session."),
            (Says(answer: true, waits: true), "Restart when this answer ends | Verified. Mason restarts when this answer ends and reopens this session."),
            (Says(background: 1), "Restart when it ends | Verified. A background run is working. Mason restarts when it ends and reopens this session."),
            (Says(background: 3, waits: true), "Restart when they end | Verified. 3 background runs are working. Mason restarts when they end and reopens this session."),
            (Says(run: true, background: 1), "Restart when they end | Verified. This run and a background run are working. Mason restarts when they end and reopens this session."),
            (Says(answer: true, background: 2), "Restart when they end | Verified. This answer and 2 background runs are working. Mason restarts when they end and reopens this session."),
            (Says(onQuit: true), "Restart now | Verified. Mason 2.41.0 installs when you quit."),
            (Says(background: 1, onQuit: true), "Restart when it ends | Verified. Mason 2.41.0 installs when you quit, unless a background run still works then."),
        }) check(said == wanted, "the card says: " + said);
        check(CodeUpdateWait.InTheWay(0) == null && CodeUpdateWait.InTheWay(1)!.StartsWith("A background run is working, and the installer would end it."), "/update install says why it waits: " + CodeUpdateWait.InTheWay(1));
    }
}
