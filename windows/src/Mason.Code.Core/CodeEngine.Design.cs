using System.Text.Json;

namespace Mason.Code;

public sealed partial class CodeEngine
{
    // design-live.md §1, §2: what this request was already given (one initial look and one follow-up after a repair, Compare once).
    readonly Dictionary<string, long> designLookAsked = new(StringComparer.OrdinalIgnoreCase);
    bool designCompared;
    Guid designRequest;

    /// <summary>A run wrote a file under design/: a frame's last look is out of date, and it gets a version (who: Mason,
    /// the request as its title).</summary>
    static void DesignWritten(CodeSession session, CodeWorkspace scope, string path, string content)
    {
        var owner = session.HelperParent ?? session;
        var frame = CodeDesign.Normalize(path);
        if (!CodeDesign.IsFrame(frame, CodeDesign.FolderOf(scope.Root) ?? CodeDesign.Folder)) return;
        CodeDesign.Live(owner.Id).Wrote(frame);
        DesignVersions.Save(scope.Root, frame, content, "mason", owner.Turns.LastOrDefault(t => t.Role == "user")?.Text ?? "");
    }

    /// <summary>Before a run ends: the frames this request wrote and the model has not looked at since (§1), then for Build
    /// it, Compare's differences (§2). A new edit after the requested inspection earns one bounded recheck.</summary>
    async Task<string?> DesignFinish(CodeSession session, CodeWorkspace scope, CancellationToken ct)
    {
        if (session.HelperParent != null || session.Mode != "build" || session.Permission == CodePermission.ReadOnly) return null;
        if (session.Turns.LastOrDefault(t => t.Role == "user") is not { } request) return null;
        if (request.Id != designRequest) { designRequest = request.Id; designLookAsked.Clear(); designCompared = false; }
        var folder = CodeDesign.FolderOf(scope.Root) ?? CodeDesign.Folder;
        var live = CodeDesign.Live(session.Id);
        var written = request.Edits.Select(e => CodeDesign.Normalize(e.Path)).Where(p => CodeDesign.IsFrame(p, folder) && File.Exists(Path.Combine(scope.Root, p))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var due = live.NotLooked(written).Where(f => !designLookAsked.TryGetValue(f, out var at) || live.Check(f)?.Viewed > at).ToArray();
        if (due.Length > 0)
        {
            foreach (var f in due)
                designLookAsked[f] = designLookAsked.ContainsKey(f) ? long.MaxValue : live.Check(f)?.Viewed ?? 0;
            return CodeDesign.Words.LookFirst(due);
        }
        if (!designCompared && CodeDesign.BuiltFrame(request.Text) is { } frame && request.Edits.Any(e => !CodeDesign.InDesign(e.Path)))
        {
            designCompared = true;
            var page = request.Edits.Select(e => CodeDesign.Normalize(e.Path)).FirstOrDefault(p => !CodeDesign.InDesign(p) && CodeWebsite.IsPage(p));
            try
            {
                session.Detail = "Comparing " + Path.GetFileName(frame) + " with the built page"; Changed();
                var result = await CodeDesignRender.Compare(scope.Root, frame, page, ct);
                live.Compare = result; CodeDesign.RaiseLive(scope.Root);
                if (result.Diffs.Count > 0) return result.Check();
            }
            // The comparison is Mason's own look at the page: without one, the run ends as it would have.
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            { diagnostic?.Invoke(e); }
        }
        return null;
    }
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
            Guid? before;
            (userSaves, before) = await Task.Run(() => CodeUserSaves.Start(store.SettingsRoot, session.Workspace, () => Snapshot(session)));
            ownVersions = null;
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
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    one.Activity.State = "Failed"; one.Activity.Result = CodeToolFailure.Words(e);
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
            user.SnapshotAfter = await Task.Run(() => Snapshot(session, user.SnapshotBefore));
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
            activeSession = null; CodeLive.Sink.Value = priorSink; userSaves = null;
            try { store.EndRun(session); }
            finally { Changed(); }
        }
    }
}
