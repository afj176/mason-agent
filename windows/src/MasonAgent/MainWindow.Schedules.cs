using Mason.Code;
using Microsoft.UI.Xaml;

namespace Mason;

/// <summary>G7: runs due schedules as background tasks while Mason is open. A missed run starts once, not repeatedly.</summary>
public sealed partial class MainWindow
{
    readonly DispatcherTimer scheduleTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly DateTimeOffset scheduleSeen = DateTimeOffset.Now;

    void StartScheduler()
    {
        scheduleTimer.Tick += (_, _) => WindowWork.Run(RunDueSchedules);
        scheduleTimer.Start();
        Closed += (_, _) => scheduleTimer.Stop();
    }

    void RunDueSchedules()
    {
        List<CodeSchedule> all;
        try { all = CodeSchedules.Load(Store.Root); } catch (Exception) { return; }
        foreach (var due in CodeSchedules.Due(all, DateTimeOffset.Now, scheduleSeen).ToArray()) _ = RunSchedule(due, scheduleSeen);
    }

    /// <summary>B6: starts one scheduled request as a background run (its own worktree) with its saved connection and permission.
    /// <paramref name="dueSince"/>: see <see cref="CodeSchedules.Start"/>; null when the user asked for the run.</summary>
    async Task RunSchedule(CodeSchedule schedule, DateTimeOffset? dueSince = null)
    {
        // The connection is resolved here, on the UI thread; making the worktree runs off it.
        TaskModelConnection Bind(CodeSchedule due)
        {
            var profile = (Store.Read<List<AiEndpointProfile>>("ai-connections.json") ?? []).SingleOrDefault(p => p.Id == due.Connection)
                ?? throw new InvalidOperationException("its model connection was removed");
            var live = modelServing.Running.FirstOrDefault(s => s.Profile.Id == profile.Id && s.Owner.IsRunning);
            if (live == null && profile.ManagedCapability != null) throw new InvalidOperationException("its managed model is not running");
            var key = aiSessionKeys.TryGetValue(profile.Id, out var sessionKey) ? (string.IsNullOrEmpty(sessionKey) ? "" : Store.Protect(sessionKey)) : profile.Secret;
            return new TaskModelConnection(LocalAiClient.ValidateEndpoint((live?.Profile ?? profile).Endpoint).AbsoluteUri, profile.Model, key, live?.Owner.Lifetime);
        }
        TaskModelConnection? bound = null; string? skipped = null;
        try { bound = Bind(schedule); } catch (Exception e) when (e is not OutOfMemoryException) { skipped = e.Message; }
        var (outcome, _) = await Task.Run(() => CodeSchedules.Start(Store.Root, schedule, Path.Combine(AppContext.BaseDirectory, "mason.exe"), _ => bound ?? throw new InvalidOperationException(skipped ?? "its model connection was removed"), dueSince: dueSince));
        if (outcome.Length == 0) return; // mason --run-due has this one
        const string lead = "skipped: ";
        status.Text = outcome == "started" ? "Scheduled run started · " + schedule.Name : "Scheduled run “" + schedule.Name + "” skipped · " + (outcome.StartsWith(lead) ? outcome[lead.Length..] : outcome);
    }
}
