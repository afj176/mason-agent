using Mason.Code;

/// <summary>docs/design/review-fixes.md §5 and §16: a question belongs to the session that asked, and each session's questions
/// come up one at a time.</summary>
static class SessionQuestionChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        long clock = 1000; int changes = 0;
        var line = new CodeSessionQuestions(() => clock); line.Changed += () => changes++;
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        List<string> shown = []; Dictionary<string, TaskCompletionSource<bool>> cards = [];
        // A card as the app puts it up: it is answered by a button, or with no by Stop.
        Task<bool> Ask(Guid session, string name, CancellationToken stop = default) => line.Ask(session, async () =>
        {
            var card = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (shown) { shown.Add(name); cards[name] = card; }
            using (stop.Register(() => card.TrySetResult(false))) return await card.Task;
        }, stop);
        string Shown() { lock (shown) return string.Join(" ", shown); }
        async Task<bool> Until(Func<bool> done) { for (int i = 0; i < 200 && !done(); i++) await Task.Delay(10); return done(); }
        static async Task<string> Outcome(Task<bool> asked) { try { return await asked.WaitAsync(TimeSpan.FromSeconds(5)) ? "yes" : "no"; } catch (OperationCanceledException) { return "stopped"; } }

        line.Open(first);
        check(!line.Waits(first) && !line.Counts(first), "a session that asked nothing waits for nothing");
        var a = Ask(first, "a");
        bool up = await Until(() => Shown() == "a");
        check(up && line.Waits(first) && !line.Waits(second), "only the session that asked is marked");
        check(!line.Counts(first), "a question that has just come up can't be answered yet, so a double click never answers it");
        clock += CodeSessionQuestions.GlanceMilliseconds;
        check(line.Counts(first), "a moment later it can");
        line.Open(second); clock += 5000;
        check(line.Waits(first) && !line.Counts(first) && !line.Counts(second), "with another session open nothing answers it, and it goes on waiting");
        line.Open(first);
        bool early = line.Counts(first); clock += CodeSessionQuestions.GlanceMilliseconds;
        check(!early && line.Counts(first) && Shown() == "a", "opening its session shows the same question, and it can be answered after a moment");
        line.Open(first);
        check(line.Counts(first), "opening the session that is open already changes nothing");

        var b = Ask(first, "b"); var c = Ask(first, "c"); await Task.Delay(50);
        check(Shown() == "a", "helpers that ask at the same time wait in line");
        var other = Ask(second, "other");
        check(await Until(() => Shown() == "a other") && line.Waits(second), "a question of another session does not wait for this one's");
        int before = changes; cards["a"].SetResult(true);
        check(await Outcome(a) == "yes" && await Until(() => Shown() == "a other b") && line.Waits(first) && changes > before, "an answer brings up the next one, in the order they came");
        check(!line.Counts(first), "and that one too has to be on screen for a moment");
        cards["b"].SetResult(false);
        check(await Outcome(b) == "no" && await Until(() => Shown() == "a other b c"), "a no is only for the question it was given to");
        cards["c"].SetResult(true); before = changes;
        check(await Outcome(c) == "yes" && !line.Waits(first) && line.Waits(second), "after the last answer the session is not marked any more");
        cards["other"].SetResult(true); await Outcome(other);
        check(!line.Waits(second) && changes > before, "and the list hears of it");

        shown.Clear(); using (var stop = new CancellationTokenSource())
        {
            var tasks = new[] { Ask(first, "1", stop.Token), Ask(first, "2", stop.Token), Ask(first, "3", stop.Token) };
            await Until(() => Shown() == "1"); stop.Cancel();
            var outcomes = new List<string>(); foreach (var task in tasks) outcomes.Add(await Outcome(task));
            check(outcomes is ["no", "stopped", "stopped"] && Shown() == "1" && !line.Waits(first), "Stop answers the one on screen and those behind it, and none of them comes up");
        }
        shown.Clear(); using (var stop = new CancellationTokenSource())
        {
            var one = Ask(first, "1"); var two = Ask(first, "2", stop.Token); var three = Ask(first, "3");
            await Until(() => Shown() == "1"); stop.Cancel();
            bool left = await Outcome(two) == "stopped" && line.Waits(first) && Shown() == "1"; cards["1"].SetResult(true);
            bool next = await Until(() => Shown() == "1 3"); cards["3"].SetResult(true);
            check(left && next && await Outcome(one) == "yes" && await Outcome(three) == "yes", "a helper that is stopped leaves the line, and the others keep their places");
        }
        shown.Clear();
        var broken = line.Ask<bool>(first, () => throw new InvalidOperationException("no card"), default); var follows = Ask(first, "follows");
        bool failed = false; try { await broken; } catch (InvalidOperationException) { failed = true; }
        bool goesOn = await Until(() => Shown() == "follows"); if (goesOn) cards["follows"].SetResult(true);
        check(failed && goesOn && await Outcome(follows) == "yes" && !line.Waits(first), "a card that can't be shown does not hold up those behind it");
        bool refused = false; try { await Ask(first, "late", new CancellationToken(true)); } catch (OperationCanceledException) { refused = true; }
        check(refused && !line.Waits(first) && !Shown().Contains("late"), "a run that is stopped already asks nothing");
    }
}
