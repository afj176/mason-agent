namespace Mason.Code;

/// <summary>harness-speed §9: the language check of an edit runs beside the model's next step instead of before the edit's
/// result goes back. What it finds goes with the next tool result, or, when the model answers instead, back to it once
/// as "Mason checked your last edits:" before the request finishes (as on macOS).</summary>
public sealed partial class CodeEngine
{
    /// <summary>Off to run each check before the edit's result goes back, as before (tests of a single result).</summary>
    public static bool ChecksAlongside { get; set; } = true;

    /// <summary>A language check started beside the model's next step.</summary>
    sealed record PendingCheck(string Path, Guid Activity, string? Server, CancellationTokenSource Stop, Task<string?> Work);
    readonly List<PendingCheck> pendingChecks = [];
    readonly object checksLock = new();

    /// <summary>Starts a check; a newer edit of the same file makes an older check's answer stale, so that one is dropped.</summary>
    void StartCheck(string path, Guid activity, string? server, Func<CancellationToken, Task<string?>> work, CancellationToken ct)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = Task.Run(() => work(stop.Token), stop.Token);
        lock (checksLock)
        {
            foreach (var earlier in pendingChecks.Where(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray())
            { earlier.Stop.Cancel(); pendingChecks.Remove(earlier); }
            pendingChecks.Add(new(path, activity, server, stop, task));
        }
    }

    List<PendingCheck> TakeChecks() { lock (checksLock) { var taken = pendingChecks.ToList(); pendingChecks.Clear(); return taken; } }

    static void DropChecks(List<PendingCheck> checks, IEnumerable<string> paths)
    {
        foreach (var path in paths)
            foreach (var stale in checks.Where(c => c.Path.Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray())
            { stale.Stop.Cancel(); stale.Stop.Dispose(); checks.Remove(stale); }
    }

    void CancelChecks() { foreach (var check in TakeChecks()) { check.Stop.Cancel(); check.Stop.Dispose(); } }

    /// <summary>Waits for checks started earlier and returns their notes, each on a line of its own; empty when they found
    /// nothing. A server that could not check is said once in a request.</summary>
    async Task<string> CollectChecks(CodeSession session, CodeRunServices services, List<PendingCheck> checks, CancellationToken ct)
    {
        var notes = new System.Text.StringBuilder();
        foreach (var check in checks)
        {
            string? said;
            try { said = await check.Work.WaitAsync(ct); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            catch (Exception e) when (check.Server != null && e is InvalidOperationException or IOException or ArgumentException)
            {
                if (services.Languages.Told.Add(check.Server)) notes.Append("\n[" + check.Server + " could not check this edit: " + e.Message + "]");
                continue;
            }
            finally { check.Stop.Dispose(); }
            if (said == null) continue;
            if (said.Contains(" after this edit.", StringComparison.Ordinal)) Catch(session, CodeCaught.TypeNote, check.Activity, said.Split('\n')[0]);
            notes.Append('\n').Append(said);
        }
        return notes.ToString();
    }

    /// <summary>How many checks are still out.</summary>
    internal int ChecksOut { get { lock (checksLock) return pendingChecks.Count; } }
}
