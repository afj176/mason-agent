import Foundation

/// A request Mason starts by itself at set times, as a background run. Schedules live in `schedules.json` in Mason's
/// data folder, never in a project. The app checks them while it is open, and `mason --run-due` starts whatever is due
/// from a terminal or a system timer. A run missed while nothing was checking starts once at the next check, never repeatedly.
public struct Schedule: Codable, Identifiable, Equatable {
    public enum Cadence: String, Codable, CaseIterable { case hourly, daily, weekdays, weekly }

    public var id = UUID()
    public var name: String
    public var workspace: String
    public var prompt: String
    /// The model server to use. When it is not answering at run time, the run is recorded as skipped.
    public var endpoint: ModelEndpoint
    /// Auto: edits apply and commands run sandboxed. Otherwise the run is at Plan. Nothing is ever approved for it.
    public var auto: Bool
    public var cadence: Cadence
    public var hour: Int
    public var minute: Int
    /// 0 is Sunday. Only used by a weekly schedule.
    public var weekday: Int
    public var enabled = true
    /// When the schedule was made or last switched on. Run times are counted from here or from the last run, whichever is later.
    public var created = Date()
    public var lastRun: Date?
    public var lastSession: UUID?
    public var lastOutcome = ""

    public init(name: String, workspace: String, prompt: String, endpoint: ModelEndpoint, auto: Bool, cadence: Cadence, hour: Int, minute: Int, weekday: Int = 1) {
        self.name = name; self.workspace = workspace; self.prompt = prompt; self.endpoint = endpoint; self.auto = auto
        self.cadence = cadence; self.hour = hour; self.minute = minute; self.weekday = weekday
    }

    static let days = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"]

    /// The first run time strictly after `after`, in local time.
    public func next(after: Date, calendar: Calendar = .current) -> Date {
        if cadence == .hourly {
            var parts = calendar.dateComponents([.year, .month, .day, .hour], from: after)
            parts.minute = minute; parts.second = 0
            let thisHour = calendar.date(from: parts) ?? after
            return thisHour > after ? thisHour : (calendar.date(byAdding: .hour, value: 1, to: thisHour) ?? thisHour)
        }
        var candidate = calendar.date(bySettingHour: hour, minute: minute, second: 0, of: calendar.startOfDay(for: after)) ?? after
        for _ in 0..<8 {
            let day = calendar.component(.weekday, from: candidate) - 1
            let fits = cadence == .daily || (cadence == .weekdays && day != 0 && day != 6) || (cadence == .weekly && day == weekday)
            if candidate > after, fits { return candidate }
            candidate = calendar.date(byAdding: .day, value: 1, to: candidate) ?? candidate
        }
        return candidate
    }

    public var summary: String {
        let time = String(format: "%02d:%02d", hour, minute)
        switch cadence {
        case .hourly: return String(format: "Every hour at :%02d", minute)
        case .daily: return "Every day at \(time)"
        case .weekdays: return "Weekdays at \(time)"
        case .weekly: return "Every \(Schedule.days[min(max(weekday, 0), 6)]) at \(time)"
        }
    }
}

public enum Schedules {
    static let limit = 32
    /// What a schedule shows while its project folder is gone, such as one on a drive that isn't connected. It waits for its
    /// next time (docs/design/review-fixes.md §17).
    public static let folderGone = "Project folder not found"
    /// What stands where the list would be when its file is there but can't be read as one.
    static let unreadable = "The list of schedules could not be read: schedules.json."
    static func file(_ home: URL) -> URL { home.appendingPathComponent("schedules.json") }
    static var encoder: JSONEncoder { let e = JSONEncoder(); e.outputFormatting = [.prettyPrinted, .sortedKeys]; e.dateEncodingStrategy = .iso8601; return e }
    static var decoder: JSONDecoder { let d = JSONDecoder(); d.dateDecodingStrategy = .iso8601; return d }

    /// The list. Throws when its file is there but can't be read as one: then nothing may be written over it.
    public static func read(home: URL) throws -> [Schedule] {
        guard FileManager.default.fileExists(atPath: file(home).path) else { return [] }
        guard let data = try? Data(contentsOf: file(home)) else { throw MasonError(unreadable) }
        if data.allSatisfy({ [9, 10, 13, 32].contains($0) }) { return [] }
        guard let all = try? decoder.decode([Schedule].self, from: data) else { throw MasonError(unreadable) }
        return all
    }
    /// The list, and none when it can't be read.
    public static func load(home: URL) -> [Schedule] { (try? read(home: home)) ?? [] }
    /// The list to change. One that can't be read stays as it is: what it holds would be lost.
    private static func toChange(home: URL) throws -> [Schedule] {
        do { return try read(home: home) } catch { throw MasonError(unreadable + " Nothing was changed.") }
    }

    public static func save(_ schedules: [Schedule], home: URL) throws {
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try encoder.encode(schedules).write(to: file(home), options: .atomic)
    }

    /// Whether the schedule's project folder is there now.
    public static func folderThere(_ schedule: Schedule) -> Bool {
        var isFolder: ObjCBool = false
        return FileManager.default.fileExists(atPath: schedule.workspace, isDirectory: &isFolder) && isFolder.boolValue
    }

    /// Changes the list as it is on disk now, while no other Mason does. It is written when `edit` returns true.
    private static func change(home: URL, _ edit: (inout [Schedule]) throws -> Bool) throws {
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        let path = home.appendingPathComponent("schedules.json.lock").path
        let descriptor = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
        guard descriptor >= 0 else { throw MasonError("Cannot write \(path).") }
        // Closing the file gives the lock back. Where files can't be locked this goes on without one.
        defer { close(descriptor) }
        while flock(descriptor, LOCK_EX) != 0, errno == EINTR {}
        var all = try toChange(home: home)
        if try edit(&all) { try save(all, home: home) }
    }

    /// Adds a schedule. Only this one is looked at: another one whose folder is gone is no reason to refuse it.
    static func add(_ schedule: Schedule, home: URL) throws {
        let name = schedule.name.trimmingCharacters(in: .whitespaces), prompt = schedule.prompt.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty, name.count <= 80, !name.contains(" "), !prompt.isEmpty, prompt.count <= 16_000, folderThere(schedule),
              (0..<24).contains(schedule.hour), (0..<60).contains(schedule.minute), (0..<7).contains(schedule.weekday) else {
            throw MasonError("A schedule needs a one-word name, a request of up to 16,000 characters, a time, and an existing project folder.")
        }
        try change(home: home) { all in
            guard all.count < limit else { throw MasonError("Keep up to \(limit) schedules.") }
            guard !all.contains(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("Each schedule needs its own name.") }
            all.append(schedule)
            return true
        }
    }

    /// Enabled schedules whose next run after their last run (or creation) has come.
    public static func due(_ schedules: [Schedule], now: Date = Date(), calendar: Calendar = .current) -> [Schedule] {
        schedules.filter { $0.enabled && $0.next(after: max($0.lastRun ?? $0.created, $0.created), calendar: calendar) <= now }
    }

    /// Starts one schedule now as a background run, through the same path as /bg: in its own worktree when the
    /// project is a Git repository, otherwise in the project folder. It has the schedule's permission: Auto runs edits
    /// and sandboxed commands; otherwise the run is at Plan. Returns the run's id, or nil when it could not start, and the
    /// words for how it went, which are saved too. `launch` replaces starting a worker process in tests.
    /// The run's time is saved before anything starts, so no run happens twice, whatever comes next and whoever else is
    /// checking. With `whenDue` it starts only while it still is due at `now`, and the words are nil when another Mason has
    /// taken it, or it was switched off or removed; without, the user asked for this run.
    @discardableResult
    public static func run(_ schedule: Schedule, home: URL, program: String, whenDue: Bool = false, now: Date = Date(),
                           launch: ((BackgroundTask) throws -> Void)? = nil) async -> (task: String?, outcome: String?) {
        var mine = !whenDue
        do {
            try change(home: home) { all in
                guard let index = all.firstIndex(where: { $0.id == schedule.id }), !whenDue || !due([all[index]], now: now).isEmpty else { return false }
                all[index].lastRun = now; all[index].lastOutcome = "Starting"
                mine = true
                return true
            }
        } catch {
            return (nil, "Not started: its time could not be saved. " + ((error as? MasonError)?.description ?? error.localizedDescription))
        }
        guard mine else { return (nil, nil) }
        var outcome = ""
        var started: String?
        do {
            guard folderThere(schedule) else { throw MasonError(folderGone) }
            let workspace = try Workspace(path: schedule.workspace)
            let isolation: BackgroundTasks.Isolation = BackgroundTasks.isRepository(workspace) ? .worktree : .sameFolder
            let task = try await BackgroundTasks.start(program: program, workspace: workspace, prompt: schedule.prompt, endpoint: schedule.endpoint,
                                                       permission: schedule.auto ? .auto : .readOnly, isolation: isolation, schedule: schedule.name, home: home, launch: launch)
            started = task.id
            outcome = "Started in the background" + (task.branch.map { " on " + $0 } ?? (task.warning.map { ". " + $0 } ?? ""))
        } catch {
            outcome = (error as? MasonError)?.description ?? error.localizedDescription
        }
        // Only this schedule's record changes: the others may have run or been edited meanwhile. When it can't be saved, its
        // time is, so it doesn't start again.
        try? change(home: home) { all in
            guard let index = all.firstIndex(where: { $0.id == schedule.id }) else { return false }
            all[index].lastSession = nil; all[index].lastOutcome = String(outcome.prefix(300))
            return true
        }
        return (started, outcome)
    }

    // MARK: the /schedule command, shared by the command line and the app

    public static let usage = """
        /schedule                                       list schedules
        /schedule add NAME hourly :MM [auto] -- REQUEST
        /schedule add NAME daily|weekdays HH:MM [auto] -- REQUEST
        /schedule add NAME weekly DAY HH:MM [auto] -- REQUEST
        /schedule on|off|remove NAME
        """

    /// Carries out everything except "run", and returns what to tell the user. `workspace` and `endpoint` are where
    /// a new schedule will work and which model it will use.
    public static func command(_ arguments: String, home: URL, workspace: String, endpoint: ModelEndpoint?, now: Date = Date()) throws -> String {
        let parts = arguments.components(separatedBy: " -- ")
        let words = parts[0].split(separator: " ").map(String.init)
        let verb = words.first?.lowercased() ?? "list"
        let schedules = try verb == "list" ? read(home: home) : toChange(home: home)
        func index(_ name: String?) throws -> Int {
            guard let name, let found = schedules.firstIndex(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("No schedule named \(name ?? ""). /schedule lists them.") }
            return found
        }
        switch verb {
        case "list":
            if schedules.isEmpty { return "No schedules. Add one with:\n" + usage }
            let formatter = DateFormatter(); formatter.dateFormat = "EEE d MMM HH:mm"
            return schedules.map { schedule in
                let next = schedule.enabled ? "next " + formatter.string(from: schedule.next(after: max(schedule.lastRun ?? schedule.created, now))) : "off"
                let last = !folderThere(schedule) ? folderGone : schedule.lastRun.map { "last " + formatter.string(from: $0) + (schedule.lastOutcome.isEmpty ? "" : " · " + schedule.lastOutcome) } ?? "not run yet"
                return "\(schedule.name)  ·  \(schedule.summary)  ·  \(schedule.auto ? "Auto" : "Plan")  ·  \(next)\n    \(URL(fileURLWithPath: schedule.workspace).lastPathComponent): \(schedule.prompt.prefix(80))\n    \(last)"
            }.joined(separator: "\n")
        case "add":
            guard parts.count >= 2, words.count >= 4, let cadence = Schedule.Cadence(rawValue: words[2].lowercased()) else { throw MasonError("Use:\n" + usage) }
            guard let endpoint else { throw MasonError("A schedule uses the model that is running now. Start one first.") }
            var rest = Array(words.dropFirst(3))
            var weekday = 1
            if cadence == .weekly {
                guard let day = Schedule.days.firstIndex(where: { $0.lowercased().hasPrefix(rest.first?.lowercased() ?? "?") && (rest.first?.count ?? 0) >= 3 }) else { throw MasonError("Name the day for a weekly schedule, such as Monday.") }
                weekday = day; rest.removeFirst()
            }
            guard let time = rest.first else { throw MasonError("Give the time as HH:MM, or :MM for an hourly schedule.") }
            let pieces = time.split(separator: ":", omittingEmptySubsequences: false).map(String.init)
            let hour = cadence == .hourly ? 0 : Int(pieces.first ?? "") ?? -1
            guard pieces.count == 2, let minute = Int(pieces[1]), (0..<60).contains(minute), (0..<24).contains(hour) else { throw MasonError("Give the time as HH:MM, or :MM for an hourly schedule.") }
            let auto = rest.dropFirst().contains { $0.lowercased() == "auto" }
            let prompt = parts.dropFirst().joined(separator: " -- ").trimmingCharacters(in: .whitespacesAndNewlines)
            var schedule = Schedule(name: words[1], workspace: workspace, prompt: prompt, endpoint: endpoint, auto: auto, cadence: cadence, hour: hour, minute: minute, weekday: weekday)
            schedule.created = now
            try add(schedule, home: home)
            return "Scheduled \(schedule.name): \(schedule.summary.lowercased()), \(auto ? "at Auto (edits and sandboxed commands)" : "at Plan (reads and answers, changes nothing)"), with \(endpoint.model). It starts as a background run while the Mason app is open, or when mason --run-due is run."
        case "on", "off":
            let chosen = schedules[try index(words.dropFirst().first)], on = verb == "on"
            try change(home: home) { all in
                guard let at = all.firstIndex(where: { $0.id == chosen.id }) else { return false }
                all[at].enabled = on
                // Switching on counts from now, so a long-paused schedule does not fire at once for a time long past.
                if on { all[at].created = now }
                return true
            }
            return "\(chosen.name) is \(on ? "on" : "off")."
        case "remove":
            let removed = schedules[try index(words.dropFirst().first)]
            try change(home: home) { all in all.removeAll { $0.id == removed.id }; return true }
            return "Removed \(removed.name)."
        default:
            throw MasonError("Use:\n" + usage)
        }
    }
}
