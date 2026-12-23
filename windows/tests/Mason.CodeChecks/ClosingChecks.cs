using System.Diagnostics;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25, Window: closing during a run asks, and closing ends the program.</summary>
static class ClosingChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        // A window with a run that needs a moment to stop, and what happened to it, in order.
        List<string> done = []; bool running = false; TaskCompletionSource<bool>? question = null; int asked = 0; Task? run = null; int stopping = 80; Func<Task> release = () => { done.Add("release"); return Task.CompletedTask; };
        CodeClosing Window() { done = []; asked = 0; question = null; run = null; return new(() => running, () => { asked++; question = new(); return question.Task; }, () => { done.Add("stop"); run = End(); }, () => !running, () => release(), () => done.Add("close")); }
        async Task End() { if (!running) return; await Task.Delay(stopping); if (stopping > 5000) return; done.Add("saved"); running = false; }
        string Order() => string.Join(" ", done);
        static async Task<double> Seconds(Task task) { var clock = Stopwatch.StartNew(); await task; return clock.Elapsed.TotalSeconds; }

        var idle = Window(); var took = await Seconds(idle.Request());
        check(asked == 0 && Order() == "stop release close" && took < 0.3, $"with nothing running Mason closes at once, without a question ({took:0.00} s)");

        running = true; var busy = Window(); var first = busy.Request();
        check(asked == 1 && done.Count == 0 && !busy.Begun, "closing during a run asks first, and the run goes on meanwhile");
        await busy.Request(); check(asked == 1 && done.Count == 0, "closing again while the question is there does not ask a second time");
        question!.SetResult(false); await first;
        check(running && done.Count == 0 && !busy.Begun, "“Keep working” leaves everything as it is");
        first = busy.Request(); check(asked == 2, "and the next close asks again");
        question!.SetResult(true); await first;
        check(Order() == "stop saved release close" && busy.Begun, "“Stop and close” stops the run, waits until it is saved, then closes");
        await busy.Request(); await busy.Request(quiet: true); check(Order() == "stop saved release close", "Mason closes once");

        running = true; stopping = 60000; var stuck = Window(); first = stuck.Request(patience: TimeSpan.FromMilliseconds(300)); question!.SetResult(true); took = await Seconds(first);
        check(Order() == "stop release close" && took is > 0.2 and < 3, $"a run that does not stop doesn't keep the window ({took:0.0} s)");

        running = true; stopping = 80; var ending = Window(); await ending.Request(quiet: true);
        check(asked == 0 && Order() == "stop saved release close", "Windows shutting down is not held up by a question; the run is still saved");
        running = true; var both = Window(); first = both.Request(); await both.Request(quiet: true);
        check(asked == 1 && Order() == "stop saved release close", "nor by one that is already there");
        question!.SetResult(true); await first; check(Order() == "stop saved release close", "and its answer afterwards changes nothing");

        running = true; var going = Window(); first = going.Request(); question!.SetResult(true); await going.Request(quiet: true);
        check(Order() == "stop saved release close", "when Mason is closing already, Windows waits until the run is saved"); await first;

        running = false; release = () => throw new IOException("busy"); var failing = Window(); await failing.Request(); check(Order() == "stop close", "a server that can't be stopped doesn't keep the window");
        release = () => Task.Delay(60000); var slow = Window(); took = await Seconds(slow.Request(patience: TimeSpan.FromMilliseconds(300))); check(Order() == "stop close" && took < 3, "nor does a download that doesn't let go");
    }
}
