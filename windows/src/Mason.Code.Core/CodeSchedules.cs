using System.Text.Json;

namespace Mason.Code;

public enum ScheduleCadence { Hourly, Daily, Weekdays, Weekly }

/// <summary>A request Mason starts on its own as a background task. Stored in the profile, never in the project.</summary>
public sealed record CodeSchedule(Guid Id, string Name, string Workspace, string Prompt, Guid Connection, bool Auto,
    ScheduleCadence Cadence, TimeOnly At, DayOfWeek Day = DayOfWeek.Monday, bool Enabled = true)
{
    public DateTimeOffset? LastRun { get; init; }
    public Guid? LastTask { get; init; }
    public string LastOutcome { get; init; } = "";

    /// <summary>The first run time strictly after <paramref name="after"/>, in local time.</summary>
    public DateTimeOffset Next(DateTimeOffset after)
    {
        var local = after.ToLocalTime();
        if (Cadence == ScheduleCadence.Hourly)
        {
            var hour = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, At.Minute, 0, local.Offset);
            return hour > local ? hour : hour.AddHours(1);
        }
        var candidate = new DateTimeOffset(local.Date + At.ToTimeSpan(), local.Offset);
        for (int i = 0; i < 8; i++, candidate = candidate.AddDays(1))
        {
            if (candidate <= local) continue;
            if (Cadence == ScheduleCadence.Weekdays && candidate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            if (Cadence == ScheduleCadence.Weekly && candidate.DayOfWeek != Day) continue;
            return candidate;
        }
        return candidate;
    }

    public string Describe() => Cadence switch
    {
        ScheduleCadence.Hourly => $"Every hour at :{At.Minute:00}",
        ScheduleCadence.Daily => $"Every day at {At:HH:mm}",
        ScheduleCadence.Weekdays => $"Weekdays at {At:HH:mm}",
        _ => $"Every {Day} at {At:HH:mm}",
    };
}

/// <summary>Schedules live in the profile's schedules.json. The desktop checks them while it runs, and mason --run-due when it
/// is run; a run missed while nothing was checking starts once at the next check, never repeatedly. The rules are in
/// docs/design/review-fixes.md §17.</summary>
public static class CodeSchedules
{
    const int MaxSchedules = 32;
    /// <summary>What a schedule shows while its project folder is gone, such as one on a drive that isn't connected.</summary>
    public const string FolderGone = "Project folder not found";
    /// <summary>What stands where the list would be when its file is there but can't be read as one.</summary>
    public const string Unreadable = "The list of schedules could not be read: schedules.json.";
    static string Location(string root) => Path.Combine(root, "schedules.json");

    /// <summary>The list. An <see cref="IOException"/> with <see cref="Unreadable"/> when its file is there but can't be read as
    /// one: then nothing may be written over it.</summary>
    public static List<CodeSchedule> Read(string root)
    {
        var path = Location(root);
        if (!File.Exists(path)) return [];
        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return [];
            if (JsonSerializer.Deserialize<List<CodeSchedule>>(text) is { } all && all.All(s => s is { Name: not null, Workspace: not null, Prompt: not null })) return all;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        throw new IOException(Unreadable);
    }
    /// <summary>The list, and none when it can't be read.</summary>
    public static List<CodeSchedule> Load(string root) { try { return Read(root); } catch (IOException) { return []; } }
    /// <summary>The list to change. One that can't be read stays as it is: what it holds would be lost.</summary>
    static List<CodeSchedule> ToChange(string root) { try { return Read(root); } catch (IOException) { throw new IOException(Unreadable + " Nothing was changed."); } }

    public static void Save(string root, IReadOnlyList<CodeSchedule> schedules) =>
        ModelRecords.WriteAtomic(Location(root), JsonSerializer.Serialize(schedules, new JsonSerializerOptions { WriteIndented = true }));
    /// <summary>Changes the list as it is on disk now, while no other Mason does. It is written when <paramref name="change"/>
    /// returns true.</summary>
    static void Change(string root, Func<List<CodeSchedule>, bool> change) =>
        ModelRecords.WithFileLock(root, "schedules.json", () => { var all = ToChange(root); if (change(all)) Save(root, all); });
    static void Change(string root, Guid id, Func<CodeSchedule, CodeSchedule> change) =>
        Change(root, all => { int i = all.FindIndex(s => s.Id == id); if (i >= 0) all[i] = change(all[i]); return i >= 0; });

    /// <summary>Adds a schedule. Only this one is looked at: another one whose folder is gone is no reason to refuse it.</summary>
    public static void Add(string root, CodeSchedule schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule.Name) || schedule.Name.Length > 80 || string.IsNullOrWhiteSpace(schedule.Prompt) || schedule.Prompt.Length > 16_000 || !Directory.Exists(schedule.Workspace))
            throw new ArgumentException("A schedule needs a name, a request of up to 16,000 characters and an existing project folder.");
        Change(root, all =>
        {
            if (all.Count >= MaxSchedules) throw new InvalidOperationException("Keep up to " + MaxSchedules + " schedules.");
            all.Add(schedule); return true;
        });
    }
    /// <summary>Switching on counts from now, so a long-paused schedule does not fire at once for a time long past.</summary>
    public static void Switch(string root, Guid id, bool on, DateTimeOffset now) => Change(root, id, s => on ? s with { Enabled = true, LastRun = now } : s with { Enabled = false });
    public static void Remove(string root, Guid id) => Change(root, all => all.RemoveAll(s => s.Id == id) > 0);

    /// <summary>The schedules a project's settings show, and whether each one's folder is there: the project's own, and those
    /// whose folder is gone, which have no settings page of their own.</summary>
    public static List<(CodeSchedule Schedule, bool Here)> Shown(string root, string workspace) =>
        Read(root).Select(s => (Schedule: s, Here: Directory.Exists(s.Workspace))).Where(s => !s.Here || s.Schedule.Workspace.Equals(workspace, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Enabled schedules whose next run after their last run (or creation) is due.</summary>
    public static IEnumerable<CodeSchedule> Due(IEnumerable<CodeSchedule> schedules, DateTimeOffset now, DateTimeOffset firstSeen) =>
        schedules.Where(s => s.Enabled && s.Next(s.LastRun ?? firstSeen) <= now);

    /// <summary>Starts one scheduled request as a background task and records how that went. Its time is saved before anything
    /// starts, so no run happens twice, whatever comes next and whoever else is checking.
    /// <paramref name="bind"/> resolves the saved connection; an exception from it skips the run with its message.
    /// <paramref name="dueSince"/> is given for a run that is due (<see cref="Due"/>'s firstSeen): it starts only while it still
    /// is, and the outcome is empty when another Mason has taken it or it was switched off or removed. Without it, the user
    /// asked for this run.</summary>
    public static (string Outcome, Guid? Task) Start(string root, CodeSchedule schedule, string program, Func<CodeSchedule, TaskModelConnection> bind, DateTimeOffset? at = null, DateTimeOffset? dueSince = null)
    {
        var now = at ?? DateTimeOffset.Now; bool taken = dueSince == null;
        try
        {
            Change(root, all =>
            {
                int i = all.FindIndex(s => s.Id == schedule.Id);
                if (i < 0 || dueSince is { } since && !Due([all[i]], now, since).Any()) return false;
                all[i] = all[i] with { LastRun = now, LastOutcome = "starting" }; return taken = true;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ("skipped: its time could not be saved. " + e.Message, null); }
        if (!taken) return ("", null);
        string outcome; Guid? task = null;
        if (!Directory.Exists(schedule.Workspace)) outcome = FolderGone;
        else try
        {
            var main = bind(schedule);
            var permission = schedule.Auto ? CodePermission.Auto : CodePermission.ReadOnly;
            // B6: the same path as any background run: its own worktree when it can edit, with the schedule's permission.
            // A read-only run changes nothing, so it reads the project folder itself.
            var place = CodeBackground.Prepare(schedule.Workspace, root, schedule.Prompt, sameFolder: permission == CodePermission.ReadOnly, CancellationToken.None).GetAwaiter().GetResult();
            task = new LocalTasks(root).Start(program, place.Workspace, schedule.Prompt, main.Endpoint, main.Model, permission, main.Lifetime,
                models: new TaskModelOptions(main, CodeThinking.Auto), place: place, schedule: schedule.Name, connection: schedule.Connection);
            outcome = "started";
        }
        catch (Exception e) when (e is not OutOfMemoryException) { outcome = "skipped: " + e.Message; }
        try { Change(root, schedule.Id, s => s with { LastTask = task ?? s.LastTask, LastOutcome = outcome }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Its time is saved, so it doesn't start again. */ }
        return (outcome, task);
    }

    /// <summary>Starts every schedule that is due now ("mason --run-due"), each on its own. A missed run starts once, not
    /// repeatedly.</summary>
    public static IReadOnlyList<(string Name, string Outcome)> RunDue(string root, string program, Func<CodeSchedule, TaskModelConnection> bind, DateTimeOffset now) =>
        Due(Read(root), now, now).ToArray().Select(s => (s.Name, Start(root, s, program, bind, now, now).Outcome)).Where(s => s.Outcome.Length > 0).ToArray();

    public const string Usage =
        "/schedule                                       list schedules\n" +
        "/schedule add NAME hourly :MM [auto] -- REQUEST\n" +
        "/schedule add NAME daily|weekdays HH:MM [auto] -- REQUEST\n" +
        "/schedule add NAME weekly DAY HH:MM [auto] -- REQUEST\n" +
        "/schedule on|off|remove NAME";

    /// <summary>The CLI's /schedule: list, add, on, off and remove, with the same wording on every platform.
    /// <paramref name="connection"/> is the saved connection the session uses; a new schedule runs with it.</summary>
    public static string Command(string arguments, string root, string workspace, (Guid Id, string Model)? connection, DateTimeOffset now)
    {
        int separator = arguments.IndexOf(" -- ", StringComparison.Ordinal);
        string head = separator < 0 ? arguments : arguments[..separator], prompt = separator < 0 ? "" : arguments[(separator + 4)..].Trim();
        var words = head.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = words.Length == 0 ? "list" : words[0].ToLowerInvariant();
        var all = verb == "list" ? Read(root) : ToChange(root);
        int Index(int word)
        {
            var wanted = word < words.Length ? words[word] : "";
            var i = all.FindIndex(s => s.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            return i >= 0 ? i : throw new ArgumentException("No schedule named " + wanted + ". /schedule lists them.");
        }
        if (verb == "list")
        {
            if (all.Count == 0) return "No schedules. Add one with:\n" + Usage;
            return string.Join("\n", all.Select(s =>
            {
                var next = s.Enabled ? "next " + s.Next(s.LastRun is { } last && last > now ? last : now).ToLocalTime().ToString("g") : "off";
                var ran = !Directory.Exists(s.Workspace) ? FolderGone : s.LastOutcome.Length > 0 && s.LastRun is { } at ? "last " + at.ToLocalTime().ToString("g") + " · " + s.LastOutcome : "not run yet";
                return s.Name + "  ·  " + s.Describe() + "  ·  " + (s.Auto ? "Auto" : "Plan") + "  ·  " + next + "\n    " +
                    Path.GetFileName(s.Workspace.TrimEnd('\\', '/')) + ": " + (s.Prompt.Length > 80 ? s.Prompt[..80] : s.Prompt).ReplaceLineEndings(" ") + "\n    " + ran;
            }));
        }
        if (verb == "add")
        {
            if (separator < 0 || words.Length < 4 || prompt.Length == 0) throw new ArgumentException("Use:\n" + Usage);
            if (!Enum.TryParse<ScheduleCadence>(words[2], true, out var cadence) || !Enum.IsDefined(cadence)) throw new ArgumentException("Use:\n" + Usage);
            if (connection is not { } used) throw new ArgumentException("A schedule uses the model this session uses. Choose one with /model first.");
            int at = 3; var day = DayOfWeek.Monday;
            if (cadence == ScheduleCadence.Weekly)
            {
                var given = words[at].ToLowerInvariant();
                var found = Enum.GetValues<DayOfWeek>().Where(d => given.Length >= 3 && d.ToString().StartsWith(given, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (found.Length != 1) throw new ArgumentException("Name the day for a weekly schedule, such as Monday.");
                day = found[0]; at++;
            }
            var time = at < words.Length ? words[at] : "";
            int colon = time.IndexOf(':');
            static int Number(string digits) => digits.Length is >= 1 and <= 2 && digits.All(char.IsAsciiDigit) ? int.Parse(digits) : -1;
            int hour = colon < 0 ? -1 : cadence == ScheduleCadence.Hourly ? 0 : Number(time[..colon]), minute = colon < 0 ? -1 : Number(time[(colon + 1)..]);
            if (hour is < 0 or > 23 || minute is < 0 or > 59) throw new ArgumentException("Give the time as HH:MM, or :MM for an hourly schedule.");
            bool auto = words.Skip(at + 1).Any(w => w.Equals("auto", StringComparison.OrdinalIgnoreCase));
            if (all.Any(s => s.Name.Equals(words[1], StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("A schedule named " + words[1] + " already exists.");
            // Counting from now, as the app does, so a new schedule never fires at once for a time already past.
            var schedule = new CodeSchedule(Guid.NewGuid(), words[1], workspace, prompt, used.Id, auto, cadence, new TimeOnly(hour, minute), day) { LastRun = now };
            Add(root, schedule);
            return "Scheduled " + schedule.Name + ": " + schedule.Describe().ToLowerInvariant() + ", " + (auto ? "in Auto (edits files; commands need a saved rule)" : "at Plan (reads and answers, changes nothing)") + ", with " + used.Model +
                ". It runs while the Mason app is open, or when mason --run-due is run.";
        }
        if (verb is "on" or "off")
        {
            int i = Index(1);
            Switch(root, all[i].Id, verb == "on", now);
            return all[i].Name + " is " + verb + ".";
        }
        if (verb == "remove")
        {
            int i = Index(1);
            Remove(root, all[i].Id);
            return "Removed " + all[i].Name + ".";
        }
        throw new ArgumentException("Use:\n" + Usage);
    }
}
