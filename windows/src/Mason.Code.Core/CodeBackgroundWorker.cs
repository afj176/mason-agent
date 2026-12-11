namespace Mason.Code;

/// <summary>The detached worker's side of a background run: its status file (state, step, Mason caught, checks, GPU
/// wait), approvals by decision files, and the journal session it runs. The CLI's task-worker uses it with the real
/// model; the checks use it with a scripted one.</summary>
public sealed class BackgroundWorker(LocalTasks tasks, Guid task)
{
    readonly object gate = new();
    public LocalTaskStatus State { get; private set; } = tasks.Status(task);
    int firstTurn, emitted;
    CodeSession? session;

    void Write(Func<LocalTaskStatus, LocalTaskStatus> change, string? eventType = null, object? detail = null)
    {
        lock (gate)
        {
            var next = change(State);
            if (next == State && eventType == null) return;
            State = next;
            try { tasks.Update(task, State); } catch (IOException) { }
            if (eventType != null) try { tasks.Event(task, eventType, detail ?? new { }); } catch (IOException) { }
        }
    }

    /// <summary>Sets the raw state and its detail (and the approval waiting, if any).</summary>
    public void Phase(string phase, string detail, TaskDecision? decision = null) =>
        Write(s => s with { State = phase, Detail = detail, Decision = decision }, phase, new { detail, request = decision?.Id });

    /// <summary>B7: the run waits for its GPU turn (true) or has it (false).</summary>
    public void GpuWaiting(bool waiting) => Write(s => s with { GpuWait = waiting });

    /// <summary>B7: the model is not answering; the run waits for it instead of starting or stopping one.</summary>
    public void WaitingFor(string? model) => Write(s => s with { WaitingFor = model, Detail = model == null ? s.Detail : "Waiting for " + model + " to be free" });

    /// <summary>Approval through the user: "Needs your OK" until a decision file arrives from the app or /bg allow.</summary>
    public async Task<bool> Approve(CodeApproval approval, CancellationToken token)
    {
        var decision = new TaskDecision(Guid.NewGuid(), approval);
        Phase("Waiting for approval", approval.Description, decision);
        var said = await tasks.AwaitAnswer(task, decision.Id, token);
        bool answer = said.Allow;
        // A question with choices: the choice made in the app or with /bg allow N CHOICE. A bare allow without a choice
        // picks the last choice, which keeps things as they are.
        if (approval.Choices.Count > 0)
        {
            approval.Chosen = said.Chosen >= 0 && said.Chosen < approval.Choices.Count ? said.Chosen : approval.Choices.Count - 1;
            answer = approval.Chosen < approval.Choices.Count - 1;
        }
        Phase("Running", approval.Choices.Count > 0 ? approval.Choices[approval.Chosen] : answer ? "Approved once" : "Declined");
        return answer;
    }

    /// <summary>B3: the run's session in the worker's journal, titled "Background: …" and listed under its project.</summary>
    public CodeSession Begin(CodeStore store, LocalTaskSpec spec)
    {
        var made = store.New(spec.Workspace);
        made.Permission = spec.Permission; made.Mode = spec.Permission == CodePermission.ReadOnly ? "ask" : "build";
        made.Title = spec.Name; made.Experiment = spec.Origin; made.ListedUnder = spec.Home; made.BackgroundTask = task; made.Model = spec.Connection;
        store.Save(made);
        session = made; firstTurn = made.Turns.Count; emitted = made.Activities.Count;
        Write(s => s with { Session = made.Id });
        Phase("Running", "Model " + spec.Model);
        return made;
    }

    /// <summary>Called whenever the engine changes the session: step, Mason caught, checks and finished tool calls.</summary>
    public void Progress()
    {
        if (session is not { } current) return;
        LocalTaskStatus next;
        try { next = CodeBackground.Progress(State, current, firstTurn); } catch (InvalidOperationException) { return; }
        Write(_ => next);
        while (emitted < current.Activities.Count && current.Activities[emitted].State is not ("Pending" or "Running"))
        {
            var a = current.Activities[emitted++];
            try { tasks.Event(task, "tool.result", new { a.Id, a.Tool, a.State, result = a.Result[..Math.Min(800, a.Result.Length)] }); } catch (IOException) { }
        }
    }

    /// <summary>Runs the request and leaves the status at its ending: Done, Stopped or Failed with the run ending code.</summary>
    public async Task Run(CodeStore store, ICodeModel model, string prompt, CancellationToken stop, string modelName = "")
    {
        var current = session ?? throw new InvalidOperationException("Begin the run first.");
        try
        {
            // harness-like-codex-claude.md §1: no step limit unless the user set one (a session saved earlier may carry the old 200).
            current.ActionLimit = CodeStepLimit.ForRun(store.SettingsRoot);
            await new CodeEngine(store, model, Approve, Progress) { ModelName = modelName, Unattended = true }.Run(current, prompt, stop);
            Progress();
            Write(s => s with { GpuWait = false, WaitingFor = null, Ending = stop.IsCancellationRequested ? CodeRunEnding.Stopped : current.Ending?.Code });
            Phase(stop.IsCancellationRequested ? "Stopped" : current.State, current.Detail);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Write(s => s with { GpuWait = false, WaitingFor = null, Ending = CodeRunEnding.Stopped });
            Phase("Stopped", "Task cancelled.");
        }
    }

    /// <summary>The run failed outside the engine (the model could not be reached, the journal could not open).</summary>
    public void Fail(string message)
    {
        Write(s => s with { GpuWait = false, WaitingFor = null, Ending = CodeRunEnding.Failed });
        Phase("Failed", message);
    }
}
