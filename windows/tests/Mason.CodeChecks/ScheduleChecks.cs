using Mason.Code;

/// <summary>Every schedule stands on its own: its time is saved before it runs, one whose project folder is gone waits for its
/// next time, and any of them can be switched off (docs/design/review-fixes.md §17).
/// Fast run: Mason.CodeChecks --schedule-checks FOLDER.</summary>
static class ScheduleChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "schedules");
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        string profile = Folder("profile"), shop = Folder("shop"), away = Folder("away"), blog = Folder("blog"), moved = Path.Combine(root, "away for now");
        // A program that ends at once stands in for the worker.
        var program = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        static string Said(Action action) { try { action(); return ""; } catch (Exception error) { return error.Message; } }
        CodeSchedule Named(string name) => CodeSchedules.Load(profile).Single(s => s.Name == name);

        var today = DateTime.Today.AddHours(12).AddMinutes(20); var now = new DateTimeOffset(today, TimeZoneInfo.Local.GetUtcOffset(today));
        CodeSchedule Hourly(string name, string workspace) => new(Guid.NewGuid(), name, workspace, "Look around", Guid.NewGuid(), false, ScheduleCadence.Hourly, new TimeOnly(0, 15)) { LastRun = now.AddHours(-3) };
        CodeSchedules.Save(profile, [Hourly("tidy", shop), Hourly("report", away), Hourly("tests", blog)]);
        Directory.Move(away, moved);

        var starts = new List<string>(); bool saved = true;
        IReadOnlyList<(string Name, string Outcome)> At(DateTimeOffset time) => CodeSchedules.RunDue(profile, program, due =>
        {
            lock (starts) starts.Add(due.Name);
            saved &= Named(due.Name).LastRun == time;
            return new TaskModelConnection("http://127.0.0.1:1/", "stand-in", "", null);
        }, time);
        var ran = At(now);
        check(ran.SequenceEqual([("tidy", "started"), ("report", "Project folder not found"), ("tests", "started")]) && starts.SequenceEqual(["tidy", "tests"]), "A schedule whose project folder is gone holds up no other one");
        check(saved, "A run's time is saved before the run starts");
        check(At(now.AddMinutes(1)).Count == 0 && At(now.AddMinutes(30)).Count == 0 && starts.Count == 2, "None of them starts again before its next time");
        check(new LocalTasks(profile).Everything().Count() == 2 && Named("tidy").LastTask != null && Named("report").LastTask == null, "Two background runs were started, and the schedules know them");

        // What the lists say.
        string list = CodeSchedules.Command("", profile, shop, null, now);
        var lines = list.Split('\n').Select(l => l.Trim()).ToArray(); int at = Array.FindIndex(lines, l => l.StartsWith("report  ·"));
        check(lines[at].Contains("next ") && lines[at + 2] == "Project folder not found" && lines[Array.FindIndex(lines, l => l.StartsWith("tidy  ·")) + 2].EndsWith("· started"), "/schedule says that the folder is gone, and when the next time is");
        check(CodeSchedules.Shown(profile, shop).Select(s => (s.Schedule.Name, s.Here)).SequenceEqual([("tidy", true), ("report", false)]), "A project's settings show its own schedules and the ones whose folder is gone");

        // Every one can still be changed.
        string said = Said(() =>
        {
            check(CodeSchedules.Command("off tidy", profile, shop, null, now) == "tidy is off." && !Named("tidy").Enabled && CodeSchedules.Command("off report", profile, shop, null, now) == "report is off." && !Named("report").Enabled, "Any schedule can be switched off");
            CodeSchedules.Command("on tidy", profile, shop, null, now); CodeSchedules.Command("on report", profile, shop, null, now);
            CodeSchedules.Command("add extra daily 09:00 -- Read the news", profile, shop, (Guid.NewGuid(), "stand-in"), now);
            check(CodeSchedules.Command("remove extra", profile, shop, null, now) == "Removed extra." && CodeSchedules.Load(profile).Count == 3 && Named("tidy").Enabled && Named("report").Enabled, "One can be added, switched on and removed");
        });
        check(said == "", "While another one's folder is gone " + said);
        check(Said(() => CodeSchedules.Add(profile, Hourly("nowhere", away))).Contains("existing project folder") && CodeSchedules.Load(profile).Count == 3, "A new one still needs a folder that is there");

        // The drive is back: it runs at its next time, not at once.
        Directory.Move(moved, away); starts.Clear();
        check(At(now.AddMinutes(31)).Count == 0 && CodeSchedules.Command("", profile, shop, null, now).Contains("· Project folder not found"), "Once the folder is back, the schedule waits for its next time");
        check(At(now.AddHours(1)).All(r => r.Outcome == "started") && starts.Order().SequenceEqual(["report", "tests", "tidy"]), "And runs then");

        // The app and mason --run-due check in the same minute.
        // One that waited too long for its turn, on a busy computer, says that instead.
        starts.Clear(); var told = new List<string>(); var together = now.AddHours(2);
        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ => { foreach (var (name, outcome) in At(together)) lock (told) told.Add(name + " " + outcome); });
        check(starts.Order().SequenceEqual(["report", "tests", "tidy"]) && told.Count(o => o.EndsWith(" started")) == 3 && told.All(o => o.EndsWith(" started") || o.Contains("skipped: its time could not be saved")) && CodeSchedules.Load(profile).All(s => s.LastOutcome == "started"),
            "Eight that check at the same time start each schedule once, and only the one that did says so: " + string.Join(", ", told));

        // Seen as due, and switched off or removed before it could start.
        starts.Clear(); var later = now.AddHours(3); var due = CodeSchedules.Due(CodeSchedules.Load(profile), later, later).ToArray();
        CodeSchedules.Switch(profile, Named("tidy").Id, false, later); CodeSchedules.Remove(profile, Named("tests").Id);
        var outcomes = due.Select(s => CodeSchedules.Start(profile, s, program, _ => throw new InvalidOperationException("started all the same"), later, later).Outcome).ToArray();
        check(due.Length == 3 && outcomes.SequenceEqual(["", "skipped: started all the same", ""]) && !Named("tidy").Enabled && CodeSchedules.Load(profile).Count == 2, "One that was switched off or removed meanwhile doesn't start, and stays that way");
        // The user asks for one that isn't due.
        check(CodeSchedules.Start(profile, Named("tidy"), program, _ => throw new InvalidOperationException("no model"), later).Outcome == "skipped: no model" && Named("tidy") is { Enabled: false, LastOutcome: "skipped: no model" }, "Run now runs one that is off");

        // A time that can't be saved: better no run than one every minute.
        starts.Clear(); var file = Path.Combine(profile, "schedules.json"); File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            ran = At(now.AddHours(4));
            check(ran.Count == 1 && ran[0].Outcome.StartsWith("skipped: its time could not be saved") && starts.Count == 0, "When its time can't be saved a run doesn't start, and says why");
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }

        // A list that can't be read is never written over: what it holds would be lost.
        var good = File.ReadAllText(file); const string words = "The list of schedules could not be read: schedules.json.";
        string Told(string command) { try { return CodeSchedules.Command(command, profile, shop, (Guid.NewGuid(), "stand-in"), now); } catch (Exception error) { return error.Message; } }
        foreach (var bad in (string[])[good[..(good.Length / 2)], "{}", "[{\"Id\":5}]"])
        {
            File.WriteAllText(file, bad);
            check(Told("") == words && Said(() => CodeSchedules.Shown(profile, shop)) == words && CodeSchedules.Load(profile).Count == 0 &&
                new[] { "add more hourly :15 -- Look around", "on tidy", "off tidy", "remove tidy" }.All(change => Told(change) == words + " Nothing was changed.") && File.ReadAllText(file) == bad, "A list that can't be read is named and stays as it is: " + bad[..Math.Min(20, bad.Length)].ReplaceLineEndings(" "));
        }
        File.WriteAllText(file, "\r\n");
        check(Told("").StartsWith("No schedules.") && Told("add more hourly :15 -- Look around").StartsWith("Scheduled more"), "An empty file is an empty list");
        File.WriteAllText(file, good);
        check(Told("off tidy") == "tidy is off.", "Put right again, the list is back");
    }
}
