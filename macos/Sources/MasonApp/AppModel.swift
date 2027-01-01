import UserNotifications
import Foundation
import SwiftUI
import MasonCore

/// A question a chat is waiting on, shown as a card in the chat: Once, Always or No.
struct ChatPendingApproval: Identifiable {
    let id = UUID()
    /// The chat that asks: only there is it shown and answered.
    let chat: UUID
    /// Since when its card is on screen.
    var since = Date()
    let request: ApprovalRequest
    let answer: CheckedContinuation<ChatApproval, Never>
}

struct DownloadState: Equatable {
    var received: Int64
    var total: Int64
    var bytesPerSecond: Double?
    /// Why nothing arrives right now: "Connection lost. Trying again in 8 seconds."
    var note: String?
    var fraction: Double { total > 0 ? Double(received) / Double(total) : 0 }
    var detail: String { ModelsWords.downloadLine(done: received, total: total, bytesPerSecond: bytesPerSecond) }
    /// Without the speed, for the panel.
    var brief: String { ModelsWords.downloadLine(done: received, total: total, bytesPerSecond: bytesPerSecond, speed: false) }
}

/// Everything the windows show. All changes happen on the main actor; the engine runs in tasks and reports back here.
@MainActor
final class AppModel: ObservableObject {
    @Published var sessions: [Session] = []
    /// Another session shows nothing of the last one's in Preview, so no reply block reads "Showing in Preview".
    @Published var selection: UUID? { didSet { if selection != oldValue { previewItem = nil; questions?.opened(); lookAtSession() } } }
    /// What is typed in every session's and every chat's message box; `draft` and `chatDraft` are the open ones
    /// (Messages.swift).
    @Published var drafts = Drafts() { didSet { draftsChanged() } }
    var draftsSaving: Task<Void, Never>?
    /// The ask whose answers panel the user closed with ✕ (see askKey), so the message box shows instead.
    @Published var closedAsk: String?
    /// The session or chat "Delete …?" asks about (Deleting.swift).
    @Published var deleteAsk: DeleteAsk?
    /// "Trust this folder?" while it shows (AppModel+Trust.swift). The other two hold what it is for and the answer until
    /// it has closed.
    @Published var trustAsk: TrustAsk?
    var trustOpen: TrustAsk?
    var trustGiven = false
    /// Sending with no model to run: the "Choose a model first" alert, which leads to Models.
    @Published var noModelShown = false
    /// What the side panel shows: changes (the default), website (Preview), files, plan or commit. A value saved while
    /// the Moments panel existed opens on Changes (docs/design/steps-and-rewind.md §1).
    @Published var panel = SidePanelChoice.migrate(UserDefaults.standard.string(forKey: "panel")) {
        didSet { UserDefaults.standard.set(panel, forKey: "panel") }
    }
    /// ⋯ › Show full step details: every step under "Worked …" opens with its full output. Per app, kept.
    @Published var fullStepDetails = UserDefaults.standard.bool(forKey: "fullStepDetails") {
        didSet { UserDefaults.standard.set(fullStepDetails, forKey: "fullStepDetails") }
    }
    /// The Changes panel's filter; nil follows the session (This run after a run that changed files).
    @Published var changesFilter: ChangesFilter?
    /// The request "Rewind to here" asks about, while its dialog is open.
    @Published var rewinding: Turn?
    /// What Preview shows from the conversation (a chart, table, diagram, picture), or nil for the project's page.
    @Published var previewItem: PreviewItem?
    /// Beside a chat there is no side panel: Open shows the item in a sheet.
    @Published var previewSheet = false
    /// The file being read in the Files panel, and the line the model pointed at.
    @Published var fileShown: String?
    @Published var fileLine = 1
    /// Set by ⌘P: the Files panel puts focus in its filter box (selecting what is in it) and clears this.
    @Published var focusFilesFilter = false
    /// A page the model asked to show; the Website panel opens it and clears this.
    @Published var pageShown: String?
    /// The Website panel's web view, kept so its page stays loaded while another panel is shown.
    lazy var website = WebsiteState()
    @Published var running = false
    /// The session the running request belongs to. Another session (a background run's, say) can be open meanwhile.
    @Published var runningSession: UUID?
    /// True when the session in view is the one whose request is running.
    var runningHere: Bool { running && runningSession == selection }
    /// The title of the session whose request is running, while one is.
    var runningTitle: String? { running ? sessions.first { $0.id == runningSession }?.title : nil }
    /// The running request's live turn. Not published: a token redraws the live tail only, never the window.
    let live = LiveRun()
    @Published var liveActivities: [Activity] = []
    /// What Mason caught during the running request, as it happens.
    @Published var liveCaught: [Caught] = []
    /// What the running request asks, and the question being asked now, whatever session is open. Cards and keys read
    /// `question`, which is the open session's alone; the code is in Questions.swift.
    var questions: QuestionLine?
    @Published var asking: QuestionLine.Question?
    /// The first-time Full access warning is open (docs/design/access.md, board A).
    @Published var fullAccessAsk = false
    var retrySessionID: UUID?
    func retrySessionSave() {
        guard let id = retrySessionID, let current = sessions.first(where: { $0.id == id }), let store else { return }
        do {
            try store.saveShown(current)
            retrySessionID = nil
            notice = nil
        } catch { notice = "The session could not be saved: " + describe(error) }
    }

    @Published var notice: String? { didSet { if notice == nil { retrySessionID = nil } } }
    /// The latest error turned into words, so a notice that reports it shows the check-failed pose.
    private(set) var lastError: String?
    /// When files were last put back (undo, redo or a fork that restores them); the status shows "restored" for 30 seconds.
    @Published var restoredAt: Date?
    /// The search box over sessions, projects, files, commands and chats, and what it has to choose from.
    @Published var paletteShown = false
    var paletteItems: [PaletteItem] = []

    /// Which part of the window is showing.
    @Published var pane: Pane = .code {
        // Chats mason chat saved since are picked up when the Chat page is shown.
        didSet {
            if pane == .chat, oldValue != .chat { reloadChats() }
            if pane != oldValue { previewItem = nil; previewSheet = false; questions?.opened(); chatOpened() }
        }
    }
    /// The observer that reloads chats when Mason becomes the active app.
    private var activeObserver: NSObjectProtocol?
    private var terminateObserver: NSObjectProtocol?
    /// Whether the side panel (Changes, Preview, Files) is open beside the thread. Closed by default.
    @Published var showChanges = false {
        // Closed while a request draws: the Design tab does not open again for that request (design-live.md §0).
        didSet { if oldValue, !showChanges { design.panelClosed(running: runningHere) } }
    }
    /// The sidebar folded to its 52 point rail by the user. It also folds while the side panel is open.
    @Published var railFolded = false
    /// The file shown in the Changes panel.
    @Published var reviewPath: String?
    /// Bumped when files are kept or undone, so the Changes panel reads the files again.
    @Published var reviewRevision = 0
    @Published var chats: [ChatConversation] = []
    @Published var chatSelection: UUID? { didSet { if chatSelection != oldValue { previewItem = nil; previewSheet = false; chatOpened() } } }
    @Published var chatRunning = false
    /// The chat whose answer is being written. Another chat can be open meanwhile.
    @Published var runningChat: UUID?
    /// True when the chat in view is the one being answered.
    var chatRunningHere: Bool { chatRunning && runningChat == chatSelection }
    var runningChatTitle: String? { chatRunning ? chats.first { $0.id == runningChat }?.title : nil }
    /// The reply being written, as a live turn of its own.
    let chatLive = LiveRun()
    /// The question the answer being written is waiting on.
    @Published var chatApproval: ChatPendingApproval?
    /// The engine working on the current request, so a follow-up can be handed to it.
    private var activeAgent: Agent?
    /// Follow-ups sent during the current request that have not started yet.
    @Published var waitingFollowUps = 0
    /// Steering messages shown in the thread at once, until the model has been given them (run-fixes.md §2).
    @Published var waitingSteers = WaitingSteers()
    /// The milestone whose check is running.
    @Published var milestoneBusy: UUID?
    /// True while the model is reading what the session changed.
    @Published var reviewing = false
    /// The Notes tray over the end of the transcript: whether it is open, its field and the file a new note is about.
    @Published var notesOpen = false
    @Published var noteField = ""
    @Published var noteSource: String?
    /// The notes of the project in view, newest first, and those whose file changed since.
    @Published var projectNotes: [ProjectNote] = []
    @Published var staleNotes: Set<UUID> = []
    /// Why they can't be read.
    @Published var unreadNotes: String?
    /// What Undo in the tray puts back, while it shows.
    @Published var notesUndo: NotesUndo?
    /// True while the tray asks whether to clear every note.
    @Published var notesConfirmClear = false
    private var chatStore: ChatStore?
    private var chatTask: Task<Void, Never>?

    /// The one model in use, for chat and code alike. Every screen reads this.
    @Published var endpoint: ModelEndpoint? { didSet { if endpoint != oldValue { modelChanged() } } }
    @Published var endpointName = ""
    @Published var servers: [(name: String, endpoint: ModelEndpoint)] = []
    /// The models Mason loaded: usually one, more with Load alongside. They all stop when the app quits.
    @Published var loaded = LoadedModels<ModelServer>()
    /// The one in use, when Mason loaded it; nil for a connected server's model.
    var server: ModelServer? { loaded.at(endpoint) }
    /// True when the model in use declares that it thinks, which shows the Thinking button.
    @Published var modelThinks = false
    /// True while the model the request switches to for an image loads.
    @Published var imageModelLoading = false
    @Published var localModels: [LocalModel] = []
    /// Memory metadata for each startable model, read on every scan, for the Ladder panel.
    @Published var memoryProfiles: [String: ModelMemoryProfile] = [:]
    /// What each model file declares, worked out off the main thread when the models are scanned.
    @Published var fileDeclarations: [String: DeclaredAbilities] = [:]
    /// The model being started and how far it has got.
    @Published var startingPath: String?
    /// True while it loads beside the model in use, which goes on answering meanwhile.
    @Published var startingAlongside = false
    @Published var startStage: ModelStartStage?
    @Published var modelBusy: String?
    @Published var download: DownloadState?
    @Published var runtimePath: String? = LlamaRuntime.find()
    /// The Models page's own state (the card, its lists, downloads); the code is in ModelsPageState.swift.
    let modelsPage = ModelsPage()
    /// Discover's state: the day's list, the search and the models that were opened; the code is in DiscoverState.swift.
    let discover = DiscoverState()

    // Updates, llama.cpp notices and model readiness; the code is in AppModel+Models.swift.
    /// The update card at the foot of the sidebar.
    @Published var updateCard: UpdateCardState = .hidden
    /// A newer llama.cpp for the build Mason manages; the shell draws a dot on its Models row while this is set.
    @Published var runtimeStatus: RuntimeCheck.Status = .unknown
    var runtimeUpdate: LlamaRuntime.Release? { runtimeStatus.available }
    /// Whether each model file can be loaded with the llama.cpp in use, worked out when the models are scanned.
    @Published var pickStates: [String: ModelPickState] = [:]
    /// The last load that failed, for the chip's Why? and the Models page.
    @Published var modelFailure: ModelFailure?
    /// A running server found at start-up that is being checked (health and warm-up) before it is used.
    @Published var adopting: ModelEndpoint?
    /// Which running server may be taken over by itself, and the check of one that is.
    var takeover = ServerTakeover()
    var takeoverCheck: Task<Bool, Never>?
    /// The load percent from the server log, when it says.
    @Published var loadPercent: Int?
    /// Messages sent while the model loads; each is sent in its own session or chat when the model is ready.
    @Published var held = HeldMessages() { didSet { draftsChanged() } }
    /// After installing llama.cpp with a model running: Reload <model> on b<new>?
    @Published var reloadAsk: ReloadAsk?
    /// Settings, General: Install updates automatically.
    @Published var autoInstallUpdates = false
    /// Set while Restart now waits for a run to end.
    @Published var restartPending = false
    /// The downloaded update that waits for Restart now, or for Mason to quit.
    @Published var waitingUpdate = AppUpdate.Waiting()
    var updateTask: Task<Void, Never>?
    var updateLoopStarted = false
    var quitObserver: NSObjectProtocol?

    /// The Settings tab in view, so "Project settings" can open Settings on the Project tab.
    @Published var settingsTab = "general"
    /// A newer release the update check found, for the banner at the top of the window; nil hides it.
    @Published var updateRelease: UpdateCheck.Release?
    /// Settings, General: Check for updates. Shared with the command line through update-check.json.
    @Published var updateChecks = true
    /// The Add tools dialog, the section it shows, and a counter the Tools chips reload on when it closes.
    @Published var addToolsShown = false
    @Published var addToolsSection = "skills"
    @Published var toolsRevision = 0

    var store: SessionStore?
    /// The sessions this window has open, so another mason can have the rest (docs/design/review-fixes.md §14).
    var openSessions: OpenSessions?
    /// The session files that can't be read, in words for the end of the sidebar's list. Nil when all can.
    @Published var unreadableSessions: String?
    /// The same for the chats, for the end of theirs.
    @Published var unreadableChats: String?
    var chatsFolder: URL? { chatStore?.folder }
    /// What to say while the session in view is open in another mason, or its background run is going: it shows here for
    /// reading. Nil when it is open here.
    @Published var elsewhere: String?
    /// design/ of the shown session's project: the Design tab, the cards and the chip read it (design-tools.md).
    let design = DesignModel()
    /// Build it is running: when it ends with changes, Preview opens on the built page.
    var designBuilding = false
    /// Start a design filled the message box: the next request is marked as design work while it still reads
    /// `Design …`, and the box shows the placeholder after `Design ` (run-fixes.md §6).
    @Published var designStarting = false
    /// Bumped to put the cursor in the message box.
    @Published var focusComposer = 0
    var handOffObserver: NSObjectProtocol?
    private var runTask: Task<Void, Never>?
    var modelTask: Task<Void, Never>?

    init() {
        // Before anything is added: the projects Mason knows now are the ones trusted without asking.
        Trust.firstStart()
        learnFromDiscover()
        do {
            // The index opens the window at once with the newest session; the rest are read off the main actor
            // (harness-speed.md §9). Sessions changed meanwhile win over what the background read returns.
            let opened = try SessionStore(lazily: true)
            store = opened
            openSessions = OpenSessions(opened)
            // One that can't be read leaves the list, so the next one is tried.
            while let newest = opened.summaries.first {
                guard let shown = opened.session(newest.id) else { continue }
                sessions = [shown]
                selection = shown.id
                break
            }
            Task { @MainActor [weak self] in
                let all: [Session] = await Task.detached(priority: .userInitiated) { () -> [Session] in opened.sessions }.value
                guard let self else { return }
                let current = Dictionary(self.sessions.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
                let read = Set(all.map(\.id))
                self.sessions = self.sessions.filter { !read.contains($0.id) } + all.map { current[$0.id] ?? $0 }
                self.unreadableSessions = opened.unreadableWords
                if self.selection == nil { self.selection = self.sessions.first?.id }
            }
        } catch {
            notice = "Mason could not open its data folder: \(describe(error))"
        }
        if let opened = try? ChatStore() {
            chatStore = opened
            chats = opened.conversations
            unreadableChats = opened.unreadableWords
            chatSelection = chats.first?.id
        }
        // What was typed and not sent, without the boxes of sessions and chats that were deleted elsewhere since.
        drafts = Drafts.load(home: dataHome)
        if let store, chatStore != nil {
            drafts.keep(only: Set(store.summaries.map { Drafts.Box.session($0.id) } + chats.map { Drafts.Box.chat($0.id) }))
        }
        activeObserver = NotificationCenter.default.addObserver(forName: NSApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in
                self?.reloadChats()
                self?.readRepaired()
            }
        }
        // The models Mason loaded stop with the app, loaded alongside or not, and so do the sandboxed language servers
        // kept between requests, as the command line stops them.
        terminateObserver = NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.keepDrafts()
                self?.loaded.stopAll()
                self?.store?.leave()
            }
            let stopped = DispatchSemaphore(value: 0)
            Task.detached { await KeptLanguageServers.stop(); stopped.signal() }
            _ = stopped.wait(timeout: .now() + 2)
        }
        Task { await refreshModels(startLastIfNeeded: true) }
        startUpdateCheck()
        // Scheduled requests are checked shortly after launch and then every minute while the app is open.
        scheduleTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in Task { @MainActor in await self?.runDueSchedules() } }
        Task { try? await Task.sleep(nanoseconds: 8_000_000_000); await runDueSchedules() }
        // Background runs are other processes: their states and sessions are read again every second.
        if Bundle.main.bundleIdentifier != nil {
            notificationRouter.open = { [weak self] id in Task { @MainActor in self?.openBackground(id) } }
            UNUserNotificationCenter.current().delegate = notificationRouter
        }
        modelWatchTimer = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in Task { @MainActor in await self?.watchModelServers() } }
        lookAtSession()
        refreshBackground()
        backgroundTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
            Task { @MainActor in
                self?.lookAtSession()
                self?.refreshBackground()
            }
        }
        // `mason`'s /design open: --open-session FILE --design FRAME at launch, or a notification while running.
        listenForHandOff()
    }

    /// Reads again what couldn't be read: the files may have been put right in another program (docs/design/review-fixes.md §26).
    func readRepaired() {
        if unreadNotes != nil { reloadNotes() }
        if modelsPage.unreadPlaces != nil { lookAgain() }
        if modelsPage.unreadConnections != nil { readConnections() }
    }

    // MARK: background runs

    /// The background runs of every project, newest first, as last read.
    @Published var backgroundRuns: [(task: MasonCore.BackgroundTask, status: TaskStatus)] = []
    /// A request waiting for the answer to "make this folder a Git repository?", while that question shows.
    @Published var backgroundAsk: String?
    /// Whether that question shows.
    @Published var backgroundAsking = false
    /// The run whose Done card is open in the main window.
    @Published var backgroundCard: String?
    private var backgroundTimer: Timer?
    private let notificationRouter = NotificationRouter()
    private lazy var backgroundWatch = BackgroundWatch { [weak self] id, title, body in
        Task { @MainActor in self?.notify(title, body, background: id) }
    }

    /// Run in the background: the request goes to a background run in its own copy of the project, and the request box
    /// is free again. A folder that is not a Git repository is asked about once: make it one, or run in the folder.
    func sendBackground(_ given: String? = nil, isolation: BackgroundTasks.Isolation? = nil, initialise: Bool = false) {
        // The answer to the Git question carries the request it was asked about.
        let answered = isolation != nil || initialise
        let text = (given ?? (answered ? backgroundAsk : nil) ?? draft).trimmingCharacters(in: .whitespacesAndNewlines)
        guard let current = session, !text.isEmpty, !text.hasPrefix("/"), let workspace = try? Workspace(path: current.listedProject) else { return }
        guard trusts(current.workspace, then: { $0.sendBackground(text, isolation: isolation, initialise: initialise) },
                     kept: { if given != nil { $0.drafts.putBack(text, in: .session(current.id)) } }) else { return }
        guard let endpoint else { noModelShown = true; return }
        if isolation == nil, !initialise, !BackgroundTasks.isRepository(workspace) { backgroundAsk = text; backgroundAsking = true; return }
        backgroundAsk = nil; backgroundAsking = false
        if draft.trimmingCharacters(in: .whitespacesAndNewlines) == text { draft = "" }
        let permission: Permission = current.askOnly ? .readOnly : current.permission
        let program = masonProgram, home = dataHome
        Task {
            do {
                if initialise { try await BackgroundTasks.initialise(workspace) }
                let task = try await BackgroundTasks.start(program: program, workspace: workspace, prompt: text, endpoint: endpoint, permission: permission,
                                                           isolation: initialise ? .worktree : (isolation ?? .worktree), home: home)
                notice = BackgroundTasks.startedWords(task) + "\n\nIts session is in the sidebar, and Settings, Project lists it under Background."
                refreshBackground()
            } catch {
                notice = describe(error)
                drafts.putBack(text, in: .session(current.id))
            }
        }
    }

    /// Reads the background runs again: says when one is done or needs an OK, and shows each run's session as it
    /// goes, so it can be opened and watched like any other.
    func refreshBackground() {
        guard let store, !backgroundReading else { return }
        backgroundReading = true
        let home = dataHome, folder = store.folder
        // The files are read off the main thread; the window changes only when something did.
        Task.detached(priority: .utility) { [weak self] in
            let runs = BackgroundTasks.all(home: home)
            var written: [UUID: Date] = [:]
            for run in runs {
                guard let text = run.status.session, let id = UUID(uuidString: text) else { continue }
                let file = folder.appendingPathComponent(id.uuidString + ".json")
                if let date = (try? FileManager.default.attributesOfItem(atPath: file.path))?[.modificationDate] as? Date { written[id] = date }
            }
            await self?.applyBackground(runs, written: written)
        }
    }

    private func applyBackground(_ runs: [(task: MasonCore.BackgroundTask, status: TaskStatus)], written: [UUID: Date]) {
        backgroundReading = false
        guard let store else { return }
        backgroundWatch.poll(runs)
        if runs.map(\.task) != backgroundRuns.map(\.task) || runs.map(\.status) != backgroundRuns.map(\.status) { backgroundRuns = runs }
        for run in runs {
            guard let text = run.status.session, let id = UUID(uuidString: text) else { continue }
            let known = sessions.first { $0.id == id }
            let unsettled = known.map { ["Running", "Awaiting review", "Interrupted", "Ready"].contains($0.state) } ?? true
            guard run.status.active || unsettled else { continue }
            // Read the file only when the worker wrote it since the last look. The session in view is followed by
            // `lookAtSession`.
            guard let date = written[id], known == nil || backgroundSeen[id] != date, known == nil || id != selection else { continue }
            backgroundSeen[id] = date
            if let fresh = store.reload(id) { replace(fresh) }
        }
    }
    /// Whether a read of the background runs is under way, so a slow disk does not stack them up.
    private var backgroundReading = false
    /// When each background run's session file was last read.
    private var backgroundSeen: [UUID: Date] = [:]

    /// The background run behind a session, when the session is one.
    func backgroundRun(of session: Session) -> (task: MasonCore.BackgroundTask, status: TaskStatus)? {
        guard let id = session.background else { return nil }
        return backgroundRuns.first { $0.task.id == id }
    }

    /// From a notification or a list: a finished run opens its Done card; one still working opens its session.
    func openBackground(_ id: String) {
        NSApp.activate(ignoringOtherApps: true)
        guard let run = backgroundRuns.first(where: { $0.task.id == id }) ?? BackgroundTasks.all(home: dataHome).first(where: { $0.task.id == id }) else { return }
        if BackgroundTasks.pill(run.status) == "Done" { backgroundCard = id; return }
        openBackgroundSession(run.task.id)
    }

    /// Shows a background run's session in the main window.
    func openBackgroundSession(_ id: String) {
        guard let run = backgroundRuns.first(where: { $0.task.id == id }), let text = run.status.session, let session = UUID(uuidString: text) else { return }
        if let fresh = store?.reload(session) { replace(fresh) }
        pane = .code
        selection = session
    }

    // MARK: schedules and notifications

    private var scheduleTimer: Timer?
    /// Looks every few seconds for a model started or stopped outside the app, so the composer's line follows it.
    private var modelWatchTimer: Timer?
    var modelWatchBusy = false
    private var schedulesRunning = false
    @Published var scheduleStatus = ""

    /// Runs every schedule that is due, one after another, each as its own unattended session.
    func runDueSchedules(only name: String? = nil) async {
        guard let store, !schedulesRunning else { return }
        let home = store.folder.deletingLastPathComponent()
        let all = Schedules.load(home: home)
        let chosen = name.map { wanted in all.filter { $0.name.lowercased() == wanted.lowercased() } } ?? Schedules.due(all)
        guard !chosen.isEmpty else { return }
        schedulesRunning = true
        for schedule in chosen {
            // A due schedule starts a background run, through the same path as Run in the background.
            scheduleStatus = "Starting the schedule \(schedule.name)"
            guard let outcome = await Schedules.run(schedule, home: home, program: masonProgram, whenDue: name == nil).outcome else { continue }  // mason --run-due has this one
            notify("Scheduled: \(schedule.name)", outcome)
        }
        refreshBackground()
        scheduleStatus = ""
        schedulesRunning = false
    }

    /// "/schedule ..." typed in the request box: list, add, switch or remove a schedule, or run one now.
    func scheduleCommand(_ arguments: String) {
        guard let store else { return }
        let home = store.folder.deletingLastPathComponent()
        if arguments.lowercased().hasPrefix("run ") {
            let name = arguments.dropFirst(4).trimmingCharacters(in: .whitespaces)
            do {
                guard try Schedules.read(home: home).contains(where: { $0.name.lowercased() == name.lowercased() }) else { notice = "No schedule named \(name)."; return }
            } catch { notice = describe(error); return }
            notice = "Starting \(name) now as a background run. Its session appears in the sidebar, and Settings, Project lists it under Background."
            Task { await runDueSchedules(only: name) }
            return
        }
        do { notice = try Schedules.command(arguments, home: home, workspace: session?.workspace ?? NSHomeDirectory(), endpoint: endpoint) }
        catch { notice = describe(error) }
    }

    /// A system notification, shown only while Mason is in the background, except for a background run's, which shows
    /// either way and opens its Done card. It needs the app bundle and the user's permission.
    func notify(_ title: String, _ body: String, background: String? = nil) {
        guard background != nil || !NSApp.isActive, Bundle.main.bundleIdentifier != nil else { return }
        let center = UNUserNotificationCenter.current()
        center.requestAuthorization(options: [.alert, .sound]) { granted, _ in
            guard granted else { return }
            let content = UNMutableNotificationContent()
            content.title = title
            content.body = body.count > 180 ? String(body.prefix(180)) + "…" : body
            if let background { content.userInfo = ["background": background] }
            center.add(UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil))
        }
    }

    // MARK: chat

    var chat: ChatConversation? { chats.first { $0.id == chatSelection } }

    /// Reads the chats folder again, so a chat mason chat started or continued shows here. The selected chat shows its
    /// version on disk. Nothing is reloaded while a reply is being written, so a running reply is never replaced.
    func reloadChats() {
        guard let chatStore, !chatRunning else { return }
        do { try chatStore.reload() } catch { return }
        chats = chatStore.conversations
        unreadableChats = chatStore.unreadableWords
        if let selected = chatSelection, !chats.contains(where: { $0.id == selected }) { chatSelection = chats.first?.id }
    }

    func newChat() {
        guard let chatStore else { return }
        pane = .chat
        // Reuse an untouched chat rather than collecting empty ones.
        if let empty = chats.first(where: { $0.messages.count <= 1 }) { chatSelection = empty.id; return }
        do { let created = try chatStore.create(); chats = chatStore.conversations; chatSelection = created.id } catch { notice = describe(error) }
    }

    func deleteChat(_ chat: ChatConversation) {
        guard mayDelete(chat) else { return }
        chatStore?.delete(chat.id)
        drafts.forget(.chat(chat.id)); held.forget(.chat(chat.id))
        chats.removeAll { $0.id == chat.id }
        if chatSelection == chat.id { chatSelection = chats.first?.id }
    }

    /// Sets the selected chat's output limit (0 for none) and pinned reference.
    func configureChat(maxTokens: Int, reference: String) {
        guard var current = chat, let chatStore, !chatRunningHere else { return }
        do {
            try Chat.configure(&current, maxTokens: maxTokens, reference: reference)
            try chatStore.save(current)
            chats = chatStore.conversations
        } catch { notice = describe(error) }
    }

    /// The Thinking button in a chat.
    func setChatThinking(_ level: ThinkingLevel) {
        guard var current = chat, let chatStore, !chatRunningHere else { return }
        current.reasoning = level.saved
        do {
            try chatStore.save(current)
            chats = chatStore.conversations
        } catch { notice = describe(error) }
    }

    /// Whether the selected chat summarizes a long conversation by itself when the context fills up.
    func setChatAutomaticCompaction(_ on: Bool) {
        guard var current = chat, let chatStore, !chatRunningHere else { return }
        current.automaticCompaction = on
        do {
            try chatStore.save(current)
            chats = chatStore.conversations
        } catch { notice = describe(error) }
    }

    func attachToChat() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true; panel.canChooseDirectories = false; panel.allowsMultipleSelection = true
        panel.prompt = "Attach"
        panel.message = "Choose text files to send with your message."
        guard panel.runModal() == .OK else { return }
        for url in panel.urls where chatAttachments.count < ChatAttachment.maxPerMessage {
            do {
                let file = try ChatAttachment(file: url)
                if !chatAttachments.contains(where: { $0.name == file.name }) { chatAttachments.append(file) }
            } catch { notice = describe(error) }
        }
    }

    func sendChat() {
        let text = chatDraft.trimmingCharacters(in: .whitespacesAndNewlines), files = chatAttachments
        guard let current = chat, !text.isEmpty || !files.isEmpty else { return }
        // One chat is answered at a time, as one request runs at a time.
        guard !chatRunning else {
            if !chatRunningHere { notice = "An answer is being written in \(runningChatTitle ?? "another chat"). Wait for it to finish, or stop it there." }
            return
        }
        // No model to answer: the line above the box says so and the draft stays (small-model-harness.md §7).
        if composerGate.blocksSend { return }
        if modelChip.isLoading { held.hold(HeldMessages.Message(text, files: files, in: .chat(current.id))) }
        else if !beginChat(text, files: files, in: current.id) { return }
        chatDraft = ""; chatAttachments = []
    }

    /// Sends a message in a chat, open or not. False when it did not start.
    func beginChat(_ text: String, files: [ChatAttachment], in id: UUID) -> Bool {
        guard !chatRunning, let chatStore, let current = chats.first(where: { $0.id == id }) else { return false }
        guard let endpoint, let client = try? OpenAIClient(endpoint) else {
            noModelShown = true
            return false
        }
        chatRunning = true; runningChat = id
        chatLive.begin()
        // Your message shows at once; the reply streams in under it (docs/design/live-runs.md).
        if let index = chats.firstIndex(where: { $0.id == current.id }) {
            let shown = Chat.compose(text, attachments: files)
            if chats[index].messages.last?.role == "user" { chats[index].messages[chats[index].messages.count - 1].content += "\n\n" + shown }
            else { chats[index].messages.append(ChatMessage(role: "user", content: shown)) }
        }
        // Tools ask here: each question shows as a card in the chat, and each step joins the answer as it happens.
        let tools = ChatTools(home: chatStore.folder.deletingLastPathComponent(), approve: { [weak self] request in
            await withCheckedContinuation { continuation in
                Task { @MainActor in
                    guard let self else { continuation.resume(returning: .no); return }
                    self.chatApproval = ChatPendingApproval(chat: id, request: request, answer: continuation)
                    NSApp.requestUserAttention(.informationalRequest)
                }
            }
        })
        chatTask = Task {
            var working = current
            do {
                // Straight into the live turn's inbox: no hop to the main actor per token.
                let live = chatLive
                try await Chat.stream(&working, text: text, attachments: files, model: client, store: chatStore, tools: tools, onEvent: { live.push($0) })
            } catch is CancellationError {
            } catch {
                if !Task.isCancelled { notice = describe(error) }
            }
            if let pending = chatApproval { chatApproval = nil; pending.answer.resume(returning: .no) }
            // The store has the conversation as far as it got: with the answer, or with the question alone.
            chats = chatStore.conversations
            // A message it did not take, such as one that is too long, goes back to the box.
            if !Chat.took(before: current, after: chats.first { $0.id == id }) { drafts.putBack(text, files: files, in: .chat(id)) }
            chatLive.end()
            chatRunning = false; runningChat = nil
            settleModels()
            sendHeld()
        }
        return true
    }

    func stopChat() {
        chatTask?.cancel()
        if let pending = chatApproval { chatApproval = nil; pending.answer.resume(returning: .no) }
    }

    /// The question the open chat is waiting on. Another chat shows and answers nothing of it.
    var chatQuestion: ChatPendingApproval? { chatApproval.flatMap { $0.chat == chatSelection ? $0 : nil } }

    /// Answers the question a chat is waiting on, once it has been on screen for a moment.
    func answerChat(_ pending: ChatPendingApproval, _ answer: ChatApproval) {
        guard let asked = chatApproval, asked.id == pending.id, Date().timeIntervalSince(asked.since) >= QuestionLine.glance, !keyHeldDown else { return }
        chatApproval = nil
        asked.answer.resume(returning: answer)
    }

    /// A chat was brought into view: its card is on screen only from now.
    private func chatOpened() { if chatApproval != nil { chatApproval?.since = Date() } }

    /// Whether the running model can be offered tools in Chat.
    var chatCanCallTools: Bool {
        guard let endpoint, let client = try? OpenAIClient(endpoint) else { return true }
        return Chat.canCallTools(client)
    }

    /// Turns the web, skills or MCP servers on or off for the selected chat; the choice is saved with it.
    func setChatTools(_ kind: String, _ on: Bool) {
        guard var current = chat, let chatStore, !chatRunningHere else { return }
        do {
            try Chat.setTools(&current, kind: kind, on: on)
            try chatStore.save(current)
            chats = chatStore.conversations
        } catch { notice = describe(error) }
    }

    /// ⌘Return and ⌘. act on whichever pane is showing.
    func sendCurrent() { if pane == .chat { sendChat() } else { send() } }
    func stopCurrent() { if pane == .chat { stopChat() } else { stop() } }
    var stopTitle: String {
        if pane == .chat { return chatRunning && !chatRunningHere ? "Stop " + (runningChatTitle ?? "the running answer") : "Stop" }
        return running && !runningHere ? "Stop " + (runningTitle ?? "the running request") : "Stop"
    }

    func describe(_ error: Error) -> String {
        let words = (error as? MasonError)?.description ?? error.localizedDescription
        lastError = words
        return words
    }

    // MARK: sessions

    var session: Session? { sessions.first { $0.id == selection } }
    /// Projects in the session list. A background run's session sits under the project its worktree was made from.
    var projects: [String] {
        var seen = Set<String>()
        return sessions.map(\.listedProject).filter { seen.insert($0).inserted }
    }
    func sessions(in project: String) -> [Session] { sessions.filter { $0.listedProject == project } }

    func replace(_ session: Session) {
        if let index = sessions.firstIndex(where: { $0.id == session.id }) { sessions[index] = session } else { sessions.insert(session, at: 0) }
    }
    func save(_ session: Session) {
        replace(session)
        do { try store?.saveShown(session) } catch { notice = "The session could not be saved: \(describe(error))" }
    }

    // MARK: one program per session (docs/design/review-fixes.md §14)

    /// Opens the session in view and leaves the others: when another one is shown, and every second. One that is open in
    /// another mason, such as a background run's, is followed as it goes and opened here once it is free.
    func lookAtSession() {
        guard let openSessions else { return }
        let view = openSessions.show(selection, running: running ? runningSession : nil)
        if let changed = view.changed { replace(changed) }
        let working = view.elsewhere && session.flatMap(backgroundRun(of:))?.status.active == true
        let words = !view.elsewhere ? nil : working ? AppModel.stillWorking : SessionLock.readingWords
        if elsewhere != words { elsewhere = words }
    }
    static let stillWorking = "This background run is still working. Watch it here, or stop it in Settings, Project, Background."

    /// Opens a session to change it, with what another mason did in it meanwhile. False while that one has it open.
    func opens(_ id: UUID) -> Bool {
        var changed: Session?
        guard let openSessions, openSessions.claim(id, changed: &changed) else { return false }
        if let changed { replace(changed) }
        return true
    }

    /// The same, said in a notice when it can't be.
    func claim(_ id: UUID) -> Bool {
        if opens(id) { return true }
        notice = SessionLock.readingWords
        return false
    }

    /// The session in view, to be changed: every path that saves it starts here. Nil, with a notice, while another mason
    /// has it open.
    func editable() -> Session? {
        guard let id = selection, claim(id) else { return nil }
        return session
    }

    func openFolder() {
        if let folder = chooseFolder() { newSession(in: folder) }
    }

    func chooseFolder() -> String? {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true; panel.canChooseFiles = false; panel.allowsMultipleSelection = false
        panel.prompt = "Open Project"
        panel.message = "Choose the project folder Mason should work in."
        return panel.runModal() == .OK ? panel.url?.path : nil
    }

    func newSession(in folder: String? = nil) {
        guard let store else { return }
        guard let path = folder ?? session?.listedProject else { openFolder(); return }
        guard trusts(path, then: { $0.newSession(in: path) }) else { return }
        do {
            let workspace = try Workspace(path: path)
            // Reuse an untouched session rather than collecting empty ones; one that another mason has open, or used
            // meanwhile, is left to it.
            let empty = sessions.filter { $0.workspace == workspace.root.path && $0.turns.isEmpty && $0.background == nil }.map(\.id)
            if let free = empty.first(where: { id in opens(id) && sessions.first { $0.id == id }?.turns.isEmpty == true }) { selection = free; pane = .code; return }
            // A new session starts at Ask before changes (docs/design/access.md).
            var created = try store.create(workspace: workspace.root.path, permission: .reviewEdits)
            // Review changes when done and Also commit after each run: the defaults from Settings.
            ChangesDefaults.load(home: store.folder.deletingLastPathComponent()).apply(to: &created)
            try store.save(created)
            replace(created); selection = created.id
            pane = .code
        } catch { notice = describe(error) }
    }

    func delete(_ session: Session) {
        guard mayDelete(session) else { return }
        do { try store?.delete(session.id) } catch { notice = "This session is open in another Mason. Close it there before you delete it."; return }
        drafts.forget(.session(session.id)); held.forget(.session(session.id))
        sessions.removeAll { $0.id == session.id }
        if selection == session.id { selection = sessions.first?.id }
        // With its last session a project leaves the list, and Mason asks again when it comes back.
        if store?.summaries.contains(where: { $0.listedProject == session.listedProject }) == false { Trust.forget(session.listedProject, home: dataHome) }
    }

    /// The access chip's level: Plan, Ask before changes, Edit files, Auto or Full access (docs/design/access.md). The
    /// first time Full access is picked on this Mac, the warning asks first; Cancel keeps the level as it was.
    func setLevel(_ level: AccessLevel) {
        guard let shown = session, !running, AccessLevel.of(shown) != level else { return }
        if level == .full, !AccessLevel.fullAccessConfirmed(home: dataHome) { fullAccessAsk = true; return }
        guard var current = editable() else { return }
        AccessLevel.apply(level, to: &current)
        save(current)
    }

    /// "Turn on full access" in the warning: remembered for this Mac, then the level is set.
    func confirmFullAccess() {
        fullAccessAsk = false
        AccessLevel.confirmFullAccess(home: dataHome)
        setLevel(.full)
    }

    /// Whether "Allow all commands this session" is on for a session. It lives in memory only (board B).
    func commandsAllowed(_ session: Session) -> Bool { SessionAllow.commands(session.id) }

    /// The pill's ✕: commands ask again.
    func askBeforeCommands(_ session: Session) {
        objectWillChange.send()
        SessionAllow.clear(session.id)
    }

    /// Shift+Tab in the message box: the next level.
    func nextLevel() {
        guard let current = session, !running else { return }
        setLevel(AccessLevel.of(current).next)
    }

    // MARK: running a request

    func send() {
        // While a request runs, Send queues the message for afterwards.
        if running {
            // Another session is open: the running request is not this one's, so nothing is queued to it.
            guard runningSession == selection else {
                notice = "A request is running in \(sessions.first { $0.id == runningSession }?.title ?? "another session"). Wait for it to finish, or stop it there."
                return
            }
            followUp(steer: false); return
        }
        // Whether the folder is trusted comes first, so what is in the box stays there as it is.
        if !draft.isEmpty || design.startShown, let current = session, !trusts(current.workspace, then: { $0.send() }) { return }
        // Start a design's panel: its choices go with what is typed as the request (design-live.md §6).
        if design.startShown, !draft.hasPrefix("/") {
            draft = DesignStart.request(design.startChoices, describe: draft.trimmingCharacters(in: .whitespacesAndNewlines))
            designStarting = true
            design.startShown = false
        }
        let text = draft.trimmingCharacters(in: .whitespacesAndNewlines)
        // Opened first, so what another mason did in the session is part of it.
        if let id = selection { _ = opens(id) }
        // Comments pinned to lines are a request of their own, with or without typed text.
        guard let current = session, let store, !text.isEmpty || !(current.comments ?? []).isEmpty || !current.designState.marks.isEmpty else { return }
        // Two commands act on the session itself. Any other /name is a custom command, which the engine expands.
        if text.lowercased() == "/compact" { draft = ""; compact(); return }
        if text.lowercased() == "/mcp" { draft = ""; showMcpServers(); return }
        if text.lowercased() == "/schedule" || text.lowercased().hasPrefix("/schedule ") || text.lowercased() == "/schedules" {
            draft = ""; scheduleCommand(text.split(separator: " ", maxSplits: 1).dropFirst().first.map(String.init) ?? ""); return
        }
        // Commands that act on the project or on Mason itself, shared with the command line. What they say is shown as a notice.
        let word = text.split(separator: " ", maxSplits: 1).first.map { $0.lowercased() } ?? ""
        // "/note" or "/notes" alone opens the Notes tray; "/notes clear" opens it asking first.
        if word == "/note" || word == "/notes" {
            let arguments = ProjectNotes.arguments(word, String(text.dropFirst(word.count)))
            if arguments.isEmpty || arguments.lowercased() == "clear" {
                draft = ""
                openNotes(confirmClear: !arguments.isEmpty)
                return
            }
        }
        // /design: the same command as the command line's, shown in the Design tab (design-tools.md §5).
        if word == "/design" {
            draft = ""
            designCommand(String(text.dropFirst(word.count)).trimmingCharacters(in: .whitespaces), in: current)
            return
        }
        if ["/experiment", "/experiments", "/deliver", "/task", "/tasks", "/bg", "/roles", "/role", "/thinking", "/reasoning", "/model", "/models", "/policy", "/network", "/sandbox", "/bundle", "/bundles", "/languages", "/language", "/generation", "/notes", "/note", "/skills", "/tools", "/access", "/update"].contains(word) {
            draft = ""
            hostCommand(word, String(text.dropFirst(word.count)).trimmingCharacters(in: .whitespaces), in: current)
            return
        }
        if text.lowercased() == "/agent" || text.lowercased().hasPrefix("/agent ") { draft = ""; chooseAgent(String(text.dropFirst(6)).trimmingCharacters(in: .whitespaces)); return }
        // "/skill NAME REQUEST" runs the request with the skill's instructions in front of it.
        if word == "/skill" {
            let words = text.split(separator: " ", maxSplits: 2).map(String.init)
            guard words.count == 3, let workspace = try? Workspace(path: current.workspace) else {
                notice = "Use /skill NAME REQUEST. Settings, Agents lists the skills."
                return
            }
            do { draft = try Skills.request(words[1], request: words[2], workspace: workspace, home: store.folder.deletingLastPathComponent()) }
            catch { notice = describe(error); return }
            send()
            return
        }
        // Start a design marked this request as design work while it still reads `Design …` (run-fixes.md §6).
        let drawing = designStarting && DesignWords.stillDesign(text)
        guard submit(text, design: drawing ? DesignAsk(drawing: true) : nil) else { return }
        draft = ""; designStarting = false
    }

    /// Sends these words as a request of the open session: now, or once a model is ready. What is typed in the box stays.
    /// False when nothing was sent.
    @discardableResult
    func submit(_ text: String, design ask: DesignAsk? = nil) -> Bool {
        guard !running, let id = selection, let current = session, trusts(current.workspace, then: { $0.submit(text, design: ask) }), sendable(id) else { return false }
        // While a model loads, the message waits and is sent when the model is ready.
        if composerGate.blocksSend { return false }
        if modelChip.isLoading { held.hold(HeldMessages.Message(text, design: ask, in: .session(id))); return true }
        return begin(text, in: id, design: ask)
    }

    /// Whether a request can start in a session, which opens it. A background run's session belongs to its worker while
    /// the run works, and one that is open in another mason to that one; a notice says so.
    private func sendable(_ id: UUID) -> Bool {
        guard sessions.first(where: { $0.id == id }).flatMap(backgroundRun(of:))?.status.active != true else { notice = AppModel.stillWorking; return false }
        return claim(id)
    }

    /// Starts a request in a session, open or not: a held message goes out wherever the user is meanwhile. `ask` is what
    /// the Design tab wants besides the words. False when it did not start.
    func begin(_ text: String, in id: UUID, design ask: DesignAsk? = nil) -> Bool {
        guard !running, let store, sendable(id), let current = sessions.first(where: { $0.id == id }),
              !text.isEmpty || !(current.comments ?? []).isEmpty || !current.designState.marks.isEmpty else { return false }
        guard let endpoint, let model = try? OpenAIClient(endpoint) else {
            noModelShown = true
            return false
        }
        // The project's design state is watched from the start, so a first frame in a project with no design/ shows live.
        if id == selection { design.use(current.workspace) }
        if design.workspace == current.workspace {
            design.beginRequest()
            if let variants = ask?.variants { design.variantsOf = variants.frame }
        }
        designBuilding = ask?.building == true
        // Marks drawn on a frame go with the message, described by element, with a picture (design-live.md §7).
        let (sent, markPictures) = designMarksSent(text, in: current)
        running = true; runningSession = id; liveActivities = []; liveCaught = []
        let started = Date()
        live.begin(started: started)
        // Sending a request closes the Notes tray.
        if id == selection { closeNotes() }
        // Show the request at once; the engine's copy replaces it when the run ends.
        var shown = current
        var asked = Turn(request: Review.request(sent, comments: current.comments ?? []), firstActivity: current.activities.count)
        asked.started = started
        // The comments went with the request: the chip goes, and design pins stay until the run ends (design-tools.md §4.7).
        let answering = DesignState.comments(current)
        asked.answering = answering.isEmpty ? nil : answering
        shown.comments = nil
        // Continue goes on with the paused request rather than showing a new one.
        if !(Agent.isContinue(text) && Agent.continuable(current)) { shown.turns.append(asked) }
        shown.state = "Running"; shown.ending = nil; shown.repeatStop = nil; shown.ask = nil
        replace(shown)
        // From here what the run does and what the user changes in the session go together.
        store.runStarts(shown)
        // Everything it asks waits in one line: its own questions, its helpers' and its commands' connections'.
        let questions = QuestionLine(session: current.id, changed: { [weak self] in Task { @MainActor in self?.questionsChanged() } })
        self.questions = questions
        runTask = Task {
            let agent = Agent(store: store, model: model, approve: questions.approve, emit: { [weak self, live = self.live] event in
                // The stream goes straight to the live turn, flushed once per frame; only what changes the window hops
                // to the main actor.
                live.push(event)
                // A frame being written draws from its text so far (design-tools.md §9.2).
                // Its first bytes open the Design tab, once per request (design-live.md §0).
                if case .toolArgs(_, _, let lines, let subject?, let text?) = event {
                    Task { @MainActor in
                        guard let self, self.design.workspace == current.workspace else { return }
                        if self.design.drafted(subject, text, lines: lines) { self.designDrawing() }
                    }
                }
                if !event.streamsOnly { Task { @MainActor in self?.receive(event) } }
            })
            agent.choose = questions.choose
            // The first time the request needs to look at something the model can't see, the thread asks what to do.
            agent.switchForImages = { [weak self] need in await self?.askAboutImages(need) }
            // Computer use shows "Mason is using {App} · Esc to stop" at the top of the screen while it works.
            agent.computerPresence = { app in Task { @MainActor in ComputerStrip.shared.show(app) } }
            // The model may show the user a file at a line, or one of the project's pages.
            agent.present = { [weak self] kind, path, line in
                Task { @MainActor in
                    guard let self, self.runningHere else { return }
                    if kind == "page" { self.pageShown = path; self.panel = "website" } else { self.fileLine = line; self.fileShown = path; self.panel = "files" }
                }
            }
            self.activeAgent = agent
            var working = current
            if ask?.drawing == true { working.designNext = true }
            if !markPictures.isEmpty { working.pendingImages = (working.pendingImages ?? []) + markPictures }
            // Variants are helpers the host starts on the same model, one per variant (design-tools.md §4.4).
            if let variants = ask?.variants {
                await agent.designVariants(&working, frame: variants.frame, count: variants.count, direction: variants.direction)
            } else {
                await agent.run(&working, request: sent)
                // A request that couldn't begin is not in the session, so its text goes back to the box.
                if let unsent = Agent.unsent(text, before: current, after: working) { self.drafts.putBack(unsent, in: .session(id)) }
            }
            self.activeAgent = nil
            self.finish(working)
        }
        return true
    }

    /// Sends what is in the request box to the running request: queued for afterwards, or steering it now.
    func followUp(steer: Bool) {
        let text = draft.trimmingCharacters(in: .whitespacesAndNewlines)
        guard running, runningSession == selection, !text.isEmpty, approval == nil else { return }
        // While a choice card (the sandbox question) is up, the request waits for it: answer it first.
        guard choice == nil else { notice = "Answer the question above first, then send your message."; return }
        guard let activeAgent else { notice = "This request cannot take a follow-up. Wait for it to finish, or stop it."; return }
        do {
            try activeAgent.sendWhileRunning(text, steer: steer)
            draft = ""
            waitingFollowUps += 1
            // A steer shows in the thread at once, under the request, with `Mason reads this at its next step`.
            if steer { waitingSteers.sent(text) }
            closeNotes()
        } catch { notice = describe(error) }
    }

    /// Runs the follow-ups a stopped or failed request left waiting.
    func runQueued() {
        guard !running, session?.pendingInput?.isEmpty == false, editable() != nil else { return }
        submit("/queue")
    }

    private func receive(_ event: AgentEvent) {
        switch event {
        case .activityStarted(let activity):
            liveActivities.append(activity)
        case .activityFinished(let activity):
            if let index = liveActivities.firstIndex(where: { $0.id == activity.id }) { liveActivities[index] = activity }
            frameWritten(activity)
        case .followUp(let state, let text):
            // The previous request is finished: show it as it ended, and the follow-up as the request now running.
            var shown = store?.runFollows(state) ?? state
            var next = Turn(request: text, firstActivity: state.activities.count)
            next.started = Date()
            shown.turns.append(next)
            shown.state = "Running"; shown.ending = nil; shown.repeatStop = nil; shown.ask = nil
            replace(shown)
            live.end(); live.begin(started: next.started ?? Date())
            liveActivities = []; liveCaught = []
            waitingFollowUps = max(0, waitingFollowUps - 1)
            // A steer the run ended before reading became this request: its caption goes.
            waitingSteers.given(text)
        case .steered(let text):
            // A steering message went in before the model's next call; it no longer waits. It stays in the thread as
            // the request's steering bubble.
            waitingFollowUps = max(0, waitingFollowUps - 1)
            if waitingSteers.given(text), let id = runningSession, var shown = sessions.first(where: { $0.id == id }), let last = shown.turns.indices.last {
                shown.turns[last].steering = (shown.turns[last].steering ?? []) + [text]
                replace(shown)
            }
        case .caught(let entry): liveCaught.append(entry)
        case .helper(let activity):
            // The helper's card follows it step by step.
            if let index = liveActivities.firstIndex(where: { $0.id == activity.id }) { liveActivities[index] = activity }
        case .designChecks(let checks, let tick):
            guard let id = runningSession, var shown = sessions.first(where: { $0.id == id }) else { return }
            var design = shown.designState
            design.checks = checks
            design.tick = tick
            shown.designState = design
            replace(shown)
        case .progress(let turn):
            // A saved step: the files changed so far, for the counts the window shows. Only a change redraws.
            guard let id = runningSession, var shown = sessions.first(where: { $0.id == id }), let last = shown.turns.indices.last,
                  shown.turns[last].changes != turn.changes else { return }
            shown.turns[last].changes = turn.changes; shown.turns[last].design = turn.design
            replace(shown)
        default: break
        }
    }

    private func finish(_ ended: Session) {
        // With what the user changed in the session meanwhile.
        let result = store?.runEnded(ended) ?? ended
        questions?.close(); questions = nil; asking = nil; imageModelLoading = false
        // A run that ends on a question shows its answers panel at once, even when an earlier panel with the same
        // words was closed.
        if result.ask != nil { closedAsk = nil }
        replace(result)
        do { try store?.flush(result.id) }
        catch {
            retrySessionID = result.id
            notice = "The session could not be saved: " + describe(error)
        }
        notify(result.title, result.state + (result.detail.isEmpty ? "" : ": " + result.detail))
        live.end()
        running = false; liveActivities = []; liveCaught = []
        waitingFollowUps = 0
        waitingSteers.ended()
        runTask = nil
        settleModels()
        // The request may have changed a file a note is about.
        reloadNotes()
        designRunFinished(result)
        sendHeld()
    }

    /// Stops the running request: everything it asks is answered with no, and so is what it would ask on its way out.
    func stop() {
        runTask?.cancel()
        questions?.close()
        imageModelLoading = false
        questionsChanged()
    }

    /// Answers a question with named answers; nil keeps things as they are.
    func choose(_ pending: PendingChoice, _ index: Int?) {
        guard answers(pending.id) else { return }
        questions?.resolve(pending.id, index.map { .picked($0) } ?? .no)
        questionsChanged()
    }

    /// Goes on with a paused request from where it stopped: at a limit, with a fresh budget (harness-speed.md §8), when the
    /// model server dropped, or when the model sent no answer.
    func continueRequest() {
        guard !running, let current = editable(), Agent.continuable(current) else { return }
        submit("/continue")
    }

    func answer(_ pending: PendingApproval, allow: Bool, allCommands: Bool = false) {
        guard answers(pending.id) else { return }
        // "Allow all commands this session": for the session whose request asked.
        if allow, allCommands {
            objectWillChange.send()
            SessionAllow.allowCommands(pending.session)
        }
        questions?.resolve(pending.id, allow ? .yes : .no)
        questionsChanged()
    }

    /// "Always allow": saves the rule for the project of the session that asked (docs/design/review-fixes.md §1 and §5),
    /// then answers. Returns why the text can't be a rule; then the question stays.
    func alwaysAllow(_ pending: PendingApproval, _ typed: String) -> String? {
        guard answers(pending.id) else { return nil }
        if let current = sessions.first(where: { $0.id == pending.session }) {
            do {
                var rules = ApprovalRules(workspace: current.listedProject)
                try rules.add(ApprovalRules.make(pending.request, typed: typed, project: current.workspace))
            } catch { return describe(error) }
        }
        answer(pending, allow: true)
        return nil
    }

    /// Replaces the conversation so far with a summary from the model. The original messages stay in the session.
    func compact() {
        guard let store, !running, let current = editable() else { return }
        guard current.messages.count > 2 else { notice = "There is nothing to compact yet."; return }
        guard let endpoint, let client = try? OpenAIClient(endpoint) else { notice = "Compaction needs a running model. Open Models to start one."; return }
        running = true; runningSession = current.id; liveActivities = []
        live.begin(status: LiveWords.checkingPhase)
        live.push(.check(LiveWords.compacting))
        store.runStarts(current)
        runTask = Task {
            var working = current
            do {
                if try await Compaction.compact(&working, model: client, keep: 0) {
                    working = store.runEnded(working)
                    try store.save(working)
                    replace(working)
                    notice = "The conversation was replaced by a summary, which goes with your next request. The original messages are kept."
                } else { notice = "There is nothing to compact yet." }
            } catch { notice = Compaction.stopped(error) ?? describe(error) }
            _ = store.runEnded(current)
            live.end()
            running = false
            settleModels()
            sendHeld()
        }
    }

    /// Whether the selected session summarizes a long conversation by itself when the context fills up.
    func setAutomaticCompaction(_ on: Bool) {
        guard store != nil, !running, var current = editable() else { return }
        current.automaticCompaction = on
        save(current)
        notice = on ? "Automatic compaction on: a long conversation is summarized when the context fills up."
            : "Automatic compaction off: the full history is sent until you compact it."
    }

    /// "/agent" lists the project's custom agents, "/agent NAME" uses one, "/agent none" goes back to the default.
    func chooseAgent(_ name: String) {
        guard let store, !running, var current = name.isEmpty ? session : editable() else { return }
        let agents = Customization.agents(home: store.folder.deletingLastPathComponent(), workspace: current.workspace)
        if name.isEmpty {
            notice = agents.isEmpty ? "No custom agents. Add a Markdown file to .mason/agents (or .claude/agents) in this project."
                : "Agents: " + agents.map(\.name).joined(separator: ", ") + ". Type /agent NAME to use one, or /agent none for the default." + (current.agent.map { " Current: \($0)." } ?? "")
            return
        }
        if ["none", "default", "off"].contains(name.lowercased()) { current.agent = nil }
        else if let agent = agents.first(where: { $0.name.lowercased() == name.lowercased() }) { current.agent = agent.name }
        else { notice = "No agent named \(name)."; return }
        save(current)
        notice = current.agent.map { "Agent: \($0)." } ?? "Default agent."
    }

    /// MCP servers are registered for every project in Mason's data folder; the mason command manages them.
    func showMcpServers() {
        guard let store else { return }
        let servers = Mcp.enabled(home: store.folder.deletingLastPathComponent())
        guard !servers.isEmpty else {
            notice = "No MCP servers are registered. In a terminal, run mason and type /mcp add NAME http://127.0.0.1:PORT/mcp (or a program and its arguments)."
            return
        }
        let lines = servers.map { server -> String in
            let tools = server.tools.isEmpty ? "no tools allowed yet" : server.tools.joined(separator: ", ")
            let names = McpEnvironment.names(server).map { "\n  environment: \($0)" } ?? ""
            return "\(server.name): \(tools)\(names)"
        }
        notice = lines.joined(separator: "\n") + "\n\nEvery call asks first. Manage servers with /mcp in the mason command."
    }

    func undo(redo: Bool = false) {
        guard let store, !running, var current = editable() else { return }
        do {
            guard let result = try Agent.undoLatest(&current, store: store, redo: redo) else { notice = redo ? "Nothing to redo." : "Nothing to undo in this session."; return }
            replace(current)
            restoredAt = Date()
            let count = result.restored.count, verb = redo ? "reapplied" : "put back"
            var said = "\(count) \(count == 1 ? "file" : "files") \(verb)."
            if !result.saved.isEmpty { said += " " + Keeping.savedWords(result.saved) }
            if !result.skipped.isEmpty { said += " Changed since and left alone: \(result.skipped.joined(separator: ", "))." }
            if !result.left.isEmpty { said += " " + NotPutBack.words(result.left) }
            notice = said
        } catch { notice = describe(error) }
    }

    // MARK: models

    /// Makes a running model the one in use, and sends what waited for it. The models Mason loaded stay as they are.
    func use(_ endpoint: ModelEndpoint, name: String) {
        endTakeover()
        takeover.accept(endpoint)
        if let own = loaded.at(endpoint) { loaded.keep(own.modelPath) }
        self.endpoint = endpoint; endpointName = name
        var preferences = Preferences.load(); preferences.lastEndpoint = endpoint; try? preferences.save()
        goOnWithImages()
        sendHeld()
    }

    /// Finds running servers and local files. On launch, with nothing answering, it restarts the model used last.
    func refreshModels(startLastIfNeeded: Bool = false) async {
        // The models from last time are there at once; the check below decides what stays.
        if modelsPage.lastScan == nil, localModels.isEmpty {
            let kept = await Task.detached { () -> (at: Date, models: [LocalModel], profiles: [String: ModelMemoryProfile])? in
                guard let last = ModelLibrary.last(), !last.models.isEmpty else { return nil }
                return (last.at, last.models, Dictionary(last.models.filter(\.startable).map { ($0.path, ModelMemory.read($0)) }, uniquingKeysWith: { first, _ in first }))
            }.value
            if let kept, modelsPage.lastScan == nil, localModels.isEmpty {
                localModels = kept.models; memoryProfiles = kept.profiles; modelsPage.lastScan = kept.at
                readFolders(); refreshRows()
            }
        }
        var found = await LocalServers.detect()
        // The endpoint used last may be on a port the scan does not cover (a server the user started themselves).
        if let last = Preferences.load().lastEndpoint, !found.contains(where: { $0.endpoint == last }), !ModelServer.isStopping(last),
           let listed = await OpenAIClient.models(at: last.url, key: last.key), listed.contains(last.model) {
            found.insert((name: "Local server", endpoint: last), at: 0)
        }
        // A loaded model that went away by itself leaves the list; another loaded one takes over.
        if !loaded.dropStopped().isEmpty, let current = endpoint, ModelServer.isOwn(current), server == nil { useNextLoaded() }
        let files = await Task.detached { ModelLibrary.look() }.value
        let profiles = await Task.detached {
            Dictionary(files.filter(\.startable).map { ($0.path, ModelMemory.read($0)) }, uniquingKeysWith: { first, _ in first })
        }.value
        servers = found; localModels = files; memoryProfiles = profiles; runtimePath = LlamaRuntime.find()
        noteScan()
        // Cards of models in the Hugging Face cache are fetched once, so they show what they are for.
        let home = dataHome
        // Headers (with their chat templates) and cards are read off the main thread, never while drawing the window.
        Task.detached {
            func declared() -> [String: DeclaredAbilities] {
                Dictionary(files.map { ($0.path, ModelAbilities.fromFile($0, home: home)) }, uniquingKeysWith: { first, _ in first })
            }
            let first = declared()
            await MainActor.run { self.fileDeclarations = first; self.refreshRows() }
            await HubCards.refresh(files, home: home)
            let carded = declared()
            await MainActor.run { if carded != self.fileDeclarations { self.fileDeclarations = carded; self.refreshRows() } }
        }
        // Whether the llama.cpp in use can load each model file, read off the main thread.
        let runtime = runtimePath
        Task.detached {
            let states = Dictionary(files.filter { $0.startable && !$0.transformers }.map { ($0.path, RuntimeGate.check($0, runtime: runtime)) }, uniquingKeysWith: { first, _ in first })
            await MainActor.run { self.pickStates = states }
        }
        refreshRuntimeNotice()
        if server?.isRunning == true { return }
        if let current = endpoint, found.contains(where: { $0.endpoint == current }) { return }
        // A model being started here is not adopted half-loaded, and one adoption runs at a time.
        guard startingPath == nil, adopting == nil else { return }
        let last = Preferences.load().lastEndpoint
        if let candidate = takeover.candidate(in: found, last: last) {
            // A server found running counts as ready only once /health is ok.
            adopting = candidate.endpoint
            let check = Task { await ServerTakeover.ready(candidate.endpoint) }
            takeoverCheck = check
            let ready = await check.value
            // Cancelled, or another model was chosen meanwhile.
            guard adopting == candidate.endpoint else { return }
            adopting = nil; takeoverCheck = nil
            if ready {
                if endpoint == nil { use(candidate.endpoint, name: candidate.endpoint == last ? candidate.endpoint.model : "\(candidate.endpoint.model) (\(candidate.name))") }
                return
            }
        }
        endpoint = nil; endpointName = ""
        let saved = Preferences.load()
        if startLastIfNeeded, let path = saved.lastModelPath, let model = files.first(where: { $0.path == path && $0.startable }), runtimePath != nil {
            // With the settings remembered for it, placed again.
            start(model)
        }
        // Nothing is ready and nothing loads: a message that waited for that server goes back to its box.
        if !modelChip.isLoading { giveBackHeld() }
    }

    /// Loads a model with these settings, or the ones remembered for it. It counts as loaded only after a real reply
    /// (ModelServer.start); until then the chip says Loading or Warming up and a message sent meanwhile is held. Every
    /// load checks the model's architecture against the llama.cpp build first, before the model in use is stopped.
    /// The model in use stops unless the new one goes `alongside` it; one that a request is still running on stops
    /// when that request ends. `runtime` overrides the llama.cpp in use; `fallback` is the build to go back to when the
    /// load fails (a reload on a new build). `waiting` is true when the running request waits for this very load.
    func start(_ model: LocalModel, setup chosen: CardSetup? = nil, alongside: Bool = false, waiting: Bool = false, runtime build: String? = nil, fallback: String? = nil) {
        guard modelBusy == nil else { return }
        guard model.startable else { notice = model.cannotRun ?? model.verdict; return }
        // The build in use is gone: the terminal installed another one, and removed this one when that had answered.
        if let path = runtimePath, !FileManager.default.isExecutableFile(atPath: path) { runtimePath = LlamaRuntime.find() }
        // Transformers weights run through Python, not llama.cpp.
        guard let runtime = model.transformers ? "" : (build ?? runtimePath) else { notice = "Install llama.cpp first; it runs GGUF models."; return }
        let busy = waiting ? chatRunning : runWorking
        if busy, loaded.file(model.path) != nil { notice = "Wait for the request to finish, or stop it, before loading \(model.displayName) again."; return }
        endTakeover()
        let setup = chosen ?? rememberedSetup(model, alongside: alongside)
        modelBusy = "Starting \(model.displayName)…"
        modelFailure = nil; loadPercent = nil
        startingPath = model.path; startStage = .inspect
        let takesOver = loaded.takesOver(model.path, inUse: endpoint, alongside: alongside)
        startingAlongside = !takesOver
        modelTask = Task {
            let done = { @MainActor in
                self.startingPath = nil; self.startStage = nil; self.loadPercent = nil; self.modelBusy = nil; self.startingAlongside = false
            }
            if !model.transformers {
                let gate = await Task.detached { RuntimeGate.check(model, runtime: runtime) }.value
                if gate != .selectable {
                    let architecture = await Task.detached { GgufArchitecture.architecture(at: model.path) }.value ?? model.name
                    done()
                    self.loadFailed(model, RuntimeTooOld(architecture: architecture, managed: LlamaRuntime.isManaged(runtime)))
                    return
                }
            }
            // Cancelled before anything was stopped: the model in use stays.
            if Task.isCancelled { done(); self.giveBackHeld(); return }
            let before = self.server?.modelPath
            self.loaded.makeRoom(for: model.path, inUse: self.endpoint, alongside: alongside, busy: busy)
            if before != nil, self.server == nil { self.endpoint = nil; self.endpointName = "" }
            self.refreshRows()
            do {
                let started = try await ModelServer.start(model, runtime: runtime, context: setup.context, cpuOnly: setup.cpu, cache: setup.cache,
                                                          stage: { [weak self] stage in Task { @MainActor in self?.startStage = stage } }) { [weak self] line in
                    Task { @MainActor in
                        guard let self, !line.isEmpty else { return }
                        self.modelBusy = "Starting \(model.displayName)… \(line.suffix(90))"
                        if let percent = ModelReadiness.percent(line) { self.loadPercent = percent }
                    }
                }
                self.loaded.add(started)
                self.modelsPage.loaded(model.path, setup: started.setup)
                // What worked is remembered for the model; the model in use is the one the next launch starts.
                var preferences = Preferences.load()
                if takesOver {
                    preferences.lastModelPath = model.path; preferences.lastContext = started.context
                    preferences.lastCpuOnly = started.cpuOnly; preferences.lastCache = started.cache
                }
                preferences.remember(model.path, context: started.context, cpu: started.cpuOnly, cache: started.cache, byHand: started.cpuOnly)
                try? preferences.save()
                done()
                if takesOver { self.use(started.endpoint, name: model.displayName) }
                // A start that ran out of memory and went again smaller says so (run-fixes.md §3).
                if let said = started.startNote { self.notice = said }
                // Without its picture reader: a newer llama.cpp is looked for now, past the stable release.
                if let off = started.readerNote {
                    self.notice = off
                    let home = self.dataHome
                    Task { [weak self] in _ = await RuntimeCheck.refresh(home: home); self?.refreshRuntimeNotice() }
                }
            } catch is CancellationError {
                done()
                if let before { self.loaded.keep(before) }
                self.giveBackHeld()
            } catch {
                done()
                if let before { self.loaded.keep(before) }
                self.loadFailed(model, error)
                // A reload on a new llama.cpp that failed goes back to the build that was working.
                if let fallback, fallback != runtime {
                    self.notice = "\(model.displayName) did not load on the new llama.cpp, so it was started again on the build it ran on. \(self.describe(error))"
                    self.start(model, setup: setup, alongside: alongside, runtime: fallback)
                    return
                }
            }
            self.refreshRows()
            Task { await self.refreshModels() }
        }
    }

    /// Picks a model, in the title bar or on the page: a loaded one is used at once, another is loaded in its place.
    func pick(_ model: LocalModel) {
        modelsPage.selected = nil
        modelsPage.hubPick = nil
        if let running = loaded.file(model.path), running.isRunning {
            use(running.endpoint, name: model.displayName)
            refreshRows()
        } else { start(model) }
    }

    /// Unloads a model Mason loaded. When it was the one in use, another loaded model takes over.
    func unload(_ path: String) {
        guard let going = loaded.file(path) else { return }
        guard !runWorking else { notice = "Wait for the request to finish, or stop it, before unloading \(going.model.displayName)."; return }
        let wasInUse = going.endpoint == endpoint
        loaded.stop(path)
        if wasInUse { useNextLoaded() }
        refreshRows()
        Task { await refreshModels() }
    }

    func useNextLoaded() {
        if let next = loaded.next { use(next.endpoint, name: next.model.displayName) } else { endpoint = nil; endpointName = "" }
    }

    /// No request is running any more: the models that were replaced meanwhile stop.
    func settleModels() {
        guard !runWorking else { return }
        let before = loaded.paths
        loaded.settle()
        if loaded.paths != before { refreshRows() }
    }

    /// Cancel: the load stops, and so does the check of a server that was found running. That one is not taken over by
    /// itself again; the messages held for it go back to their boxes.
    func cancelModelWork() {
        modelTask?.cancel()
        guard let adopting else { return }
        takeover.decline(adopting)
        endTakeover()
        giveBackHeld()
    }

    /// Ends the check of a server that was found running.
    func endTakeover() {
        takeoverCheck?.cancel()
        takeoverCheck = nil; adopting = nil
    }

    /// Moves a model's files to the Trash (never a permanent delete) and scans again. A loaded model is left alone.
    func trash(_ item: LocalModel) {
        guard loaded.file(item.path) == nil, modelBusy == nil else { return }
        endUpdate(of: item)
        do {
            for url in item.trashItems { try FileManager.default.trashItem(at: url, resultingItemURL: nil) }
            notice = "Moved \(item.name) to the Trash."
        } catch { notice = "\(item.name) was not moved to the Trash. \(describe(error))" }
        Task { await refreshModels() }
    }

    /// Installs the newest llama.cpp if needed (the old build stays until the new one has served a reply), then loads
    /// `model` on it when given. With a model running on the old build, it asks `Reload <model> on b<new>?` instead of
    /// reloading by itself.
    func installRuntime(then model: LocalModel? = nil) {
        guard modelBusy == nil else { return }
        modelsPage.engineWork = .finding
        modelBusy = "Finding the current llama.cpp release…"
        let old = runtimePath
        modelTask = Task {
            do {
                let beyond = RuntimeCheck.beyond(home: dataHome, runtime: old)
                let release = try await RuntimeCheck.checkNow(home: dataHome)
                try LlamaRuntime.requireNewer(release, than: beyond)
                let path = try await LlamaRuntime.install(release, progress: { [weak self] text in Task { @MainActor in self?.modelBusy = text } }, work: { [weak self] step in
                    Task { @MainActor in if self?.modelsPage.engineWork != nil { self?.modelsPage.engineWork = step } }
                })
                // A llama-server the user chose stays in use; otherwise the new build is the one Mason uses now.
                self.runtimePath = LlamaRuntime.find()
                self.refreshRuntimeNotice()
                self.modelsPage.engineWork = nil
                self.modelBusy = nil
                if old == path {
                    self.notice = "llama.cpp is up to date." + (model == nil ? "" : " This build still cannot load that model.")
                    return
                }
                if let model {
                    self.start(model, runtime: path)
                    return
                }
                if let running = self.server, running.isRunning, !running.model.transformers, let old, old != path, self.runtimePath == path {
                    self.reloadAsk = ReloadAsk(model: running.model, setup: running.setup, tag: release.tag, newRuntime: path, oldRuntime: old)
                }
                await self.refreshModels()
                return
            } catch is CancellationError {
            } catch { self.notice = "llama.cpp was not installed. \(self.describe(error))" }
            self.modelsPage.engineWork = nil
            self.modelBusy = nil
        }
    }

    // MARK: command line tool

    /// Where the mason tool inside the app bundle lives.
    var bundledTool: URL? { Bundle.main.url(forResource: "mason", withExtension: nil, subdirectory: "bin") }

    /// Links mason into /usr/local/bin after the system's administrator prompt, so it works in any terminal.
    func installCommandLineTool() {
        guard let tool = bundledTool else { notice = "This copy of Mason Agent does not include the mason tool."; return }
        let quoted = tool.path.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
        let script = "do shell script \"mkdir -p /usr/local/bin && ln -sf \\\"\(quoted)\\\" /usr/local/bin/mason\" with administrator privileges"
        var failure: NSDictionary?
        NSAppleScript(source: script)?.executeAndReturnError(&failure)
        if let failure {
            let message = failure[NSAppleScript.errorMessage] as? String ?? "The link was not created."
            if (failure[NSAppleScript.errorNumber] as? Int) != -128 { notice = "mason was not installed. \(message)" }
        } else {
            notice = "mason is installed. Open a new Terminal window, go to a project folder and type mason."
        }
    }
}

/// Routes notifications: a background run's shows even while Mason is in front, and clicking it opens the run.
final class NotificationRouter: NSObject, UNUserNotificationCenterDelegate {
    var open: ((String) -> Void)?

    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler(notification.request.content.userInfo["background"] != nil ? [.banner, .list] : [])
    }

    func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse,
                                withCompletionHandler completionHandler: @escaping () -> Void) {
        if let id = response.notification.request.content.userInfo["background"] as? String { open?(id) }
        completionHandler()
    }
}
