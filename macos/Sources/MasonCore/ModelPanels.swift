import Foundation

// What the Files and Engine tabs and panels say (docs/design/models-page.md, Files and Engine up front). The app and the
// command line call the same functions; shared/models/panels.json holds the examples every platform's tests run.

/// One download as the tabs and the disk notice count it.
public struct DownloadJob: Equatable {
    public var state: DownloadJobState
    public var received: Int64
    public var total: Int64
    public init(_ state: DownloadJobState, received: Int64, total: Int64) { self.state = state; self.received = received; self.total = total }

    /// It runs or waits its turn, so its bytes are on their way.
    public var coming: Bool {
        switch state {
        case .running, .queued: return true
        case .paused, .attention, .finished: return false
        }
    }
    /// The bytes on their way over all of them.
    public static func coming(_ jobs: [DownloadJob]) -> Int64 { jobs.filter(\.coming).reduce(Int64(0)) { $0 + max(0, $1.total - $1.received) } }
}

public enum ModelPanels {
    // MARK: news on the tabs

    /// One short word beside a tab's name; empty when there is no news.
    public struct News: Equatable {
        public var text: String
        public var warn: Bool
        public init(_ text: String = "", warn: Bool = false) { self.text = text; self.warn = warn }
        /// Only an update has a dot.
        public var dot: Bool { text == ModelPanels.update }
    }
    public static let update = "Update"

    /// "Stopped", "52%" over everything that is coming, or "Paused".
    public static func filesTab(_ jobs: [DownloadJob]) -> News {
        if jobs.contains(where: { $0.state == .attention }) { return News("Stopped", warn: true) }
        let coming = jobs.filter(\.coming)
        if !coming.isEmpty {
            let total = coming.reduce(0.0) { $0 + Double($1.total) }, received = coming.reduce(0.0) { $0 + Double($1.received) }
            // It says 100% only by going away.
            return News("\(total > 0 ? min(99, max(0, Int(bounded: received * 100 / total + 1e-9))) : 0)%")
        }
        return News(jobs.contains { $0.state == .paused } ? "Paused" : "")
    }

    /// "Fix", "Working…", "Set up" or "Update".
    public static func engineTab(installed: Bool, problem: Bool, working: Bool, update: Bool) -> News {
        problem ? News("Fix", warn: true) : News(working ? "Working…" : !installed ? "Set up" : update ? ModelPanels.update : "")
    }

    // MARK: the Files panel

    /// What the disk has left: the line under the panel, and a notice when it is too little for the download or for
    /// another model like the ones here.
    public struct Disk: Equatable {
        public var foot = ""
        public var title = ""
        public var text = ""
        public var low: Bool { !title.isEmpty }
    }

    /// `models` are the sizes of the models that run here. Nothing is said when the disk can't be read.
    public static func disk(free: Int64?, coming: Int64, models: [Int64]) -> Disk {
        guard let free else { return Disk() }
        let left = free - coming, on = " on this disk"
        if left < 0 {
            return Disk(foot: ModelsWords.gb(free) + " free" + on, title: "Not enough room\(on) for this download", text: "It needs \(ModelsWords.gb(-left)) more.")
        }
        let sizes = models.sorted()
        var said = Disk(foot: ModelsWords.gb(left) + " free" + on + (coming > 0 ? " when this is done" : ""))
        if !sizes.isEmpty, left < sizes[(sizes.count - 1) / 2] {
            said.title = ModelsWords.gb(left) + " left" + on
            said.text = "Most of your models are bigger than that."
        }
        return said
    }

    /// The models offered beside the one on the card: the most context that fits first, then the larger file.
    public static func others(_ rows: [ModelRow], card: String?, most: Int = 2) -> [ModelRow] {
        Array(rows.filter { $0.runnable && $0.path != card }
            .sorted { ($0.fit.tokens, $0.bytes, $1.path) > ($1.fit.tokens, $1.bytes, $0.path) }.prefix(most))
    }

    // MARK: in the terminal

    /// One of the two lines `/models` ends with; `end` is amber when it warns.
    public struct Foot: Equatable {
        public var name: String
        public var line: String
        public var end: String
        public var warn: Bool
        public var command: String
        /// "Files · 3 models · 53.8 GB · 18.7 GB free on this disk".
        public var text: String { [name, line, end].filter { !$0.isEmpty }.joined(separator: " · ") }
    }
    public static func foot(_ folders: [LibraryFolder], disk: Disk, engine: EngineFacts) -> [Foot] {
        [Foot(name: "Files", line: LibraryFolder.headline(folders, looked: true), end: disk.low ? disk.title : disk.foot, warn: disk.low, command: "/models library"),
         Foot(name: "Engine", line: engine.line, end: engine.problem?.title ?? engine.standing, warn: engine.problem != nil, command: "/models runtime")]
    }
}

// MARK: the engine

/// The engine can't use the graphics chip that is there (model-fit.md, section 2): the card's words, which the terminal
/// uses too, and shorter ones for the panel.
public struct EngineProblem: Equatable {
    public var title: String
    public var text: String
    public var button: String
    /// The name of the chip: "Apple M4 Max".
    public var chip: String
    public init(title: String, text: String, button: String, chip: String) { self.title = title; self.text = text; self.button = button; self.chip = chip }

    public static let checkAgain = "Check again"
    public var short: (title: String, text: String, button: String) {
        ("Not using your \(chip)", "Models run on the processor.", button == EngineProblem.checkAgain ? button : "Fix it")
    }
}

/// An install in progress: "Downloading llama.cpp b13368" and how far it is, when that is known.
public struct EngineWork: Equatable, Sendable {
    public var title: String
    public var fraction: Double?
    public init(_ title: String, fraction: Double? = nil) { self.title = title; self.fraction = fraction }
    public static let finding = EngineWork("Finding the current llama.cpp release")
    public static let modelsKeepWorking = "Your models keep working"
}

/// Where llama.cpp stands, and what the tab, the panel and the terminal say about it.
public struct EngineFacts: Equatable {
    public enum State: Equatable { case working, slow, installing, none }
    public enum Notice: Equatable { case problem(EngineProblem), work(EngineWork), setUp, update(String) }

    public var installed: Bool
    public var build: String?
    /// It is the newest one.
    public var current: Bool
    /// The tag of a newer one.
    public var update: String?
    public var work: EngineWork?
    public var problem: EngineProblem?
    public init(installed: Bool, build: String?, current: Bool = false, update: String? = nil, work: EngineWork? = nil, problem: EngineProblem? = nil) {
        self.installed = installed; self.build = build; self.current = current; self.update = update; self.work = work; self.problem = problem
    }

    public var news: ModelPanels.News { ModelPanels.engineTab(installed: installed, problem: problem != nil, working: work != nil, update: update != nil) }
    /// What stands at the right of the panel's head. An install can always be cancelled.
    public var state: State { work != nil ? .installing : problem != nil ? .slow : installed ? .working : .none }
    /// At most one, the first that is true.
    public var notice: Notice? {
        if let problem { return .problem(problem) }
        if let work { return .work(work) }
        if !installed { return .setUp }
        return update.map { .update($0) }
    }

    /// "b13034 · Metal".
    public var version: String { [build, LlamaRuntime.backend].compactMap { $0 }.joined(separator: " · ") }
    /// "b13368 is out", "up to date" or nothing.
    public var standing: String { !installed ? "" : update.map { "\($0) is out" } ?? (current ? "up to date" : "") }
    /// "llama.cpp b13034 · Metal".
    public var line: String { installed ? "llama.cpp" + (build == nil ? " · " : " ") + version : EngineWords.notSetUp }
    /// The llama.cpp row, left out when the notice already names it.
    public var row: String? {
        switch notice {
        case .work, .setUp, .update: return nil
        case .problem, nil: return installed ? [version, standing].filter { !$0.isEmpty }.joined(separator: " · ") : nil
        }
    }
}

/// The engine's own words, on its panel and its tab.
public enum EngineWords {
    public static let notSetUp = "llama.cpp isn’t set up", runs = "It runs GGUF files."

    /// "Apple M4 Max, in use", or "Processor only" on a Mac whose engine has no graphics support.
    public static func graphics(_ name: String, processor: Bool, engine: EngineFacts) -> String {
        if processor || engine.problem != nil { return "Processor only" }
        return (name.isEmpty ? LlamaRuntime.backend : name) + (engine.installed ? ", in use" : "")
    }

    /// "Checked today", "Checked yesterday", "Checked 3 days ago"; empty when nothing was checked.
    public static func checked(_ at: Date?, now: Date = Date(), calendar: Calendar = .current) -> String {
        guard let at else { return "" }
        let days = calendar.dateComponents([.day], from: calendar.startOfDay(for: at), to: calendar.startOfDay(for: now)).day ?? 0
        return days <= 0 ? "Checked today" : days == 1 ? "Checked yesterday" : "Checked \(days) days ago"
    }
}
