using System.ComponentModel;
using System.Diagnostics;
using Mason.Code;

/// <summary>A background run that was cut off, by a restart for example: Windows gives its process id to another program, which
/// may be one of the system's that Mason can't ask about.</summary>
static class StaleRunChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        int foreign = 0, other = 0;
        foreach (var process in Process.GetProcesses()) using (process)
        {
            try { if (!process.HasExited && process.Id != Environment.ProcessId) other = process.Id; }
            catch (Win32Exception) { foreign = process.Id; }
            catch (InvalidOperationException) { }
        }
        var home = Path.Combine(root, "stale-" + Guid.NewGuid().ToString("N")[..8]); var project = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
        foreach (var (id, whose) in new[] { (foreign == 0 ? other : foreign, foreign == 0 ? "another program" : "a program of the system's"), (other, "a program that started later"), (int.MaxValue, "no program") })
        {
            var tasks = new LocalTasks(Path.Combine(home, "of-" + id)); var run = tasks.Register(project, "Tidy", "model", CodePermission.ReviewEdits);
            tasks.Update(run, new("Running", "Working", id, DateTime.UtcNow.AddDays(-1).Ticks, Session: Guid.NewGuid()));
            using var store = new CodeStore(Path.Combine(home, "of-" + id));
            string said; try { said = tasks.Status(run).State; CodeBackground.ReadUpdates(store, tasks); new CodeBackground.Watcher(tasks, (_, _) => { }).Poll(); if (!tasks.All(project).Any()) said += ", not listed"; } catch (Exception e) { said = e.GetType().Name; }
            check(said == "Interrupted", "a run whose process id " + whose + " has now was interrupted, and the other runs are read (" + said + ")");
        }
    }
}
