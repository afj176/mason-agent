using System.Text.Json;

namespace Mason.Code;

public sealed partial class CodeEngine
{
    /// <summary>The words of a variants request in the thread.</summary>
    public static string VariantsRequest(string frame, int count, string direction) =>
        $"Make {count} variants of {CodeDesign.Normalize(frame)}" + (direction.Trim().Length > 0 ? ": " + direction.Trim() : ".");

    /// <summary>design-tools.md §4.5: the host starts one helper per variant, on the same model, each writing
    /// name.vN.html beside the frame. They are listed in the thread's steps like any helper and their writes reach the
    /// canvas through the design event. Returns the variant files that were written.</summary>
    public async Task<string[]> Variants(CodeSession session, string frame, int count, string direction, CancellationToken ct)
    {
        if (activeSession != null) throw new InvalidOperationException("This engine already has an active session.");
        if (count is < 2 or > 4) throw new ArgumentException("Make 2 to 4 variants.");
        if (session.State is "Running" or "Awaiting review") throw new InvalidOperationException("This session already has an active run.");
        if (session.Mode != "build" || session.Permission == CodePermission.ReadOnly) throw new UnauthorizedAccessException("Variants change files: pick Ask before changes, Edit files or Auto first.");
        frame = CodeDesign.Normalize(frame);
        var scope = new CodeWorkspace(session.Workspace);
        if (!File.Exists(scope.Resolve(frame))) throw new FileNotFoundException(frame + " does not exist.");
        var files = CodeDesign.VariantNames(session.Workspace, frame, count);
        if (files.Length < count) throw new InvalidOperationException("No free variant names are left for " + frame + ".");
        activeSession = session;
        var live = new CodeLiveTurn(session.Activities.Count, session.Turns.Count);
        session.Live = live;
        var priorSink = CodeLive.Sink.Value; CodeLive.Sink.Value = live;
        var design = CodeDesign.Live(session.Id);
        store.BeginRun();
        try
        {
            var before = await Task.Run(() => Snapshot(session));
            var text = VariantsRequest(frame, count, direction);
            var user = new CodeTurn { Text = text, FirstActivity = session.Activities.Count, FirstCaught = session.Caught.Count, MessageIndex = session.Messages.Count, SnapshotBefore = before };
            session.Turns.Add(user);
            session.Messages.Add(new("user", JsonSerializer.Serialize(new { request = text, references = Array.Empty<object>() })));
            session.State = "Running"; session.Detail = CodeDesign.Words.VariantsHeader(frame); session.Ending = null; session.Updated = DateTimeOffset.UtcNow;
            store.Save(session); Changed();
            // Every helper is listed first, in order, then all of them draw at the same time (side by side in the canvas).
            var started = new List<(string File, string Task, CodeActivity Activity)>();
            for (int i = 0; i < files.Length; i++)
            {
                var task = CodeDesign.VariantTask(frame, files[i], i + 1, files.Length, direction);
                var activity = new CodeActivity { Tool = "delegate_task", Arguments = JsonSerializer.Serialize(new { task, files = new[] { files[i] } }), State = "Running", Authorization = "Started by you" };
                session.Activities.Add(activity);
                design.Variant(new(frame, files[i], activity.Id, "drawing"));
                started.Add((files[i], task, activity));
            }
            user.ActivityCount = session.Activities.Count - user.FirstActivity;
            store.Save(session); Changed(); CodeDesign.Raise(session.Workspace, files);
            async Task<string?> Draw((string File, string Task, CodeActivity Activity) one)
            {
                string? done = null;
                try
                {
                    var result = await Helper(scope, session, one.Activity, one.Task, [one.File], "view_design " + one.File, ct);
                    one.Activity.State = "Completed"; one.Activity.Result = result.Content;
                    if (File.Exists(scope.Resolve(one.File))) done = one.File;
                    design.Variant(new(frame, one.File, one.Activity.Id, done != null ? "done" : "failed"));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    one.Activity.State = "Failed"; one.Activity.Result = e.Message;
                    design.Variant(new(frame, one.File, one.Activity.Id, "failed"));
                }
                CodeDesign.Raise(session.Workspace, [one.File]);
                store.Save(session); Changed();
                return done;
            }
            // The helpers share the session: in the app they interleave on its thread like any run; without one (the CLI,
            // checks) they interleave on one exclusive scheduler, so the session is never changed from two threads at once.
            Task<string?>[] runs;
            if (SynchronizationContext.Current != null) runs = started.Select(Draw).ToArray();
            else
            {
                var exclusive = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
                runs = started.Select(one => Task.Factory.StartNew(() => Draw(one), ct, TaskCreationOptions.DenyChildAttach, exclusive).Unwrap()).ToArray();
            }
            var written = (await Task.WhenAll(runs)).OfType<string>().ToList();
            var reply = written.Count == 0 ? "No variant was drawn." : CodeDesign.Words.VariantsHeader(frame) + ": " + string.Join(", ", written.Select(Path.GetFileName)) + ".";
            session.Turns.Add(new CodeTurn { Role = "assistant", Text = reply, FirstActivity = session.Activities.Count });
            session.Messages.Add(new("assistant", reply));
            user.SnapshotAfter = await Task.Run(() => Snapshot(session));
            session.State = "Completed"; session.Detail = reply; session.Updated = DateTimeOffset.UtcNow;
            store.Save(session);
            return written.ToArray();
        }
        catch (OperationCanceledException)
        {
            session.State = "Stopped"; session.Detail = "Stopped"; store.Save(session);
            throw;
        }
        finally
        {
            live.Sync(session.Activities, session.Turns); live.Finish();
            activeSession = null; CodeLive.Sink.Value = priorSink;
            try { store.EndRun(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or AggregateException) { diagnostic?.Invoke(e); }
            Changed();
        }
    }
}
