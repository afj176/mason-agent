import Foundation
import MasonCore
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

// The interactive mason session for macOS. It needs no options: it finds a running model, restarts the one
// used last, offers the coding models on this computer, or suggests a download that fits.

final class Box<T>: @unchecked Sendable {
    private let lock = NSLock()
    private var stored: T
    init(_ value: T) { stored = value }
    var value: T {
        get { lock.lock(); defer { lock.unlock() }; return stored }
        set { lock.lock(); stored = newValue; lock.unlock() }
    }
}

/// What the engine reports while a request runs, handed from its task to the terminal loop. The run itself is drawn
/// by the live screen; this keeps what the loop acts on: approvals, follow-ups and what Mason caught.
final class RunFeed: @unchecked Sendable {
    private let lock = NSLock()
    /// What the run asks, one at a time (docs/design/review-fixes.md §16).
    let questions: QuestionLine
    let screen: LiveScreen
    var done = false

    init(session: UUID, started: Date = Date()) { questions = QuestionLine(session: session); screen = LiveScreen(started: started) }

    func push(_ event: AgentEvent) {
        if case .leftOut = event, !Term.interactive { CLI.sayLeftOut(); return }
        screen.push(event)
        lock.lock(); defer { lock.unlock() }
        switch event {
        case .followUp(_, let text): started.append(text)
        case .caught(let entry): caught.append(entry)
        default: break
        }
    }
    /// What Mason caught so far in this request, for the status line and the feed.
    var caught: [Caught] = []
    func takeCaught() -> [Caught] { lock.lock(); defer { fresh = caught.count; lock.unlock() }; return Array(caught.dropFirst(fresh)) }
    private var fresh = 0
    var caughtCount: Int { lock.lock(); defer { lock.unlock() }; return caught.count }
    /// Follow-ups that have begun since the last look, so the terminal can say so.
    var started: [String] = []
    func takeStarted() -> [String] { lock.lock(); defer { started = []; lock.unlock() }; return started }
    /// The run needs a picture its model can't read; answered with the model to go on with, or nil.
    private var switching: (ImageNeed, CheckedContinuation<ChatModel?, Never>)?
    func switchForImages(_ need: ImageNeed, _ continuation: CheckedContinuation<ChatModel?, Never>) { lock.lock(); switching = (need, continuation); lock.unlock() }
    func takeSwitch() -> (ImageNeed, CheckedContinuation<ChatModel?, Never>)? { lock.lock(); defer { switching = nil; lock.unlock() }; return switching }
}

final class CLI: ModelSelection {
    let store: SessionStore
    let workspace: Workspace
    var session: Session
    var endpoint: ModelEndpoint?
    var home: URL { store.folder.deletingLastPathComponent() }
    var endpointName = ""
    /// The models this session loaded and must stop. Requests go to the one in use.
    var loaded = LoadedModels<ModelServer>()
    /// The model in use, when this session loaded it.
    var server: ModelServer? { loaded.at(endpoint) }
    /// A key typed while the model list waited for a choice; it starts the next request.
    var typeAhead = ""
    /// --max-steps N: a step limit for this session's requests, over the saved Step limit.
    var maxSteps: Int?
    var listed: [LocalModel] = []
    var found: [HubModel] = []
    let current = Box<Task<Void, Never>?>(nil)
    var pinned = false
    var needsModelChoice = false
    /// `See it live: /design open NAME` is printed once, after the first frame (design-live.md §0).
    var seeItLiveShown = false
    let lastInterrupt = Box<Date>(.distantPast)
    /// The session /design open handed to Mason Agent.
    var handedOff: UUID?
    /// False while Mason Agent works in that session: a command that runs then leaves it as it is, and saves nothing.
    var ours = true
    /// The files the last "/files TEXT" listed, for "/files show N".
    var fileMatches: [String] = []
    /// What /discover read and listed (DiscoverCLI.swift).
    lazy var discover = DiscoverShelf(home: home)
    /// The download /discover get started; it goes on while you work.
    var getting: BackgroundDownload?

    init(store: SessionStore, workspace: Workspace, session: Session) { self.store = store; self.workspace = workspace; self.session = session }

    static let usage = """
        mason [--workspace PATH] [--resume] [--endpoint URL --model ID] [--plan | --review | --edits | --auto | --full-access] [--max-steps N]
              [--trust]
          Opens an interactive session in the current folder. No options are needed: mason uses a model that is
          already running, restarts the one you used last, or helps you choose or download one.
          The first time in a folder mason asks whether you trust it; --trust answers that beforehand.
          New sessions start at Ask before changes (--review). --plan starts at Plan (--read-only also works), --edits at Edit files, --auto at Auto.
          --full-access starts at Full access: any command and any site without asking (the flag is the consent).
          There is no step limit unless you set one: --max-steps N (1 to 500) for this session, or /steps N.
        mason --run-due
          Starts the scheduled requests that are due as background runs, and exits. For launchd or cron; the app does this itself while open.
        mason chat [--resume]
          A conversation with the running model, shared with the app's Chat. It can read the web, your skills and your
          MCP servers, asking first; it cannot read your files or run commands. --resume continues the latest chat.
        mason discover [TEXT]
          Browse the models that are new on Hugging Face and fit this computer; with TEXT, prints a search
          in plain words, such as: mason discover reads images under 20 GB
        mason discover OWNER/NAME · get OWNER/NAME [BUILD]
          Prints one model, or downloads it.
        mason theme [blueprint|evergreen|graphite|kiln|retro-neon|tidepool|saffron|rosewood|ultraviolet|light|dark|system]
          Lists the theme families, or chooses one or the light/dark mode for the CLI and Mason Agent.
        """

    static func main() async -> Int32 {
        BrokenPipe.handle()
        var values: [String: String] = [:]; var flags = Set<String>()
        let arguments = Array(CommandLine.arguments.dropFirst())
        if arguments.first == "chat" { return await ChatCLI.run(Array(arguments.dropFirst())) }
        if arguments.first == "discover", !arguments.contains("--help"), !arguments.contains("-h") { return await startDiscover(Array(arguments.dropFirst())) }
        if arguments.contains("--version") { print("mason \(MasonVersion.current)"); return 0 }
        if arguments.contains("--help") || arguments.contains("-h") { print(usage); print(ScriptOperations.usage); return 0 }
        if arguments.first == "theme" { theme(arguments.dropFirst().joined(separator: " ")); return 0 }
        // Before anything is added: the projects Mason knows now are the ones trusted without asking.
        Trust.firstStart()
        // A script operation prints JSON Lines and exits; everything else opens the interactive session.
        if let first = arguments.first, ScriptOperations.names.contains(first) {
            return await ScriptOperations.run(arguments) { print($0); if fflush(stdout) != 0, errno == EPIPE { BrokenPipe.end() } }
        }
        var index = 0
        while index < arguments.count {
            let name = arguments[index]; index += 1
            switch name {
            case "--auto", "--edits", "--review", "--read-only", "--resume", "--run-due", "--full-access", "--trust": flags.insert(String(name.dropFirst(2)))
            case "--plan": flags.insert("read-only")
            case "--workspace", "--endpoint", "--model", "--max-steps":
                guard index < arguments.count else { Term.complain("\(name) needs a value."); return 1 }
                values[String(name.dropFirst(2))] = arguments[index]; index += 1
            default: Term.complain("Unknown option \(name). Run mason --help."); return 1
            }
        }
        do {
            if flags.contains("run-due") {
                // For a system timer (launchd, cron): run whatever is due, say what happened, and leave.
                // Each due schedule starts as a background run, which keeps going after this command returns.
                let home = DataHome.url
                var any = false
                for schedule in Schedules.due(try Schedules.read(home: home)) {
                    guard let outcome = await Schedules.run(schedule, home: home, program: ScriptOperations.ownProgram, whenDue: true).outcome else { continue }  // the app has this one
                    print(Visible.text("\(schedule.name) in \(schedule.workspace): \(outcome)"))
                    any = true
                }
                if !any { print("No schedule is due.") }
                return 0
            }
            guard (values["endpoint"] == nil) == (values["model"] == nil) else { throw MasonError("Use --endpoint and --model together.") }
            let workspace = try Workspace(path: values["workspace"] ?? FileManager.default.currentDirectoryPath)
            guard enter(workspace.root.path, home: DataHome.url, yes: flags.contains("trust")) else { return 0 }
            // The index is read first; only the session in use is read from its file (harness-speed.md §9).
            let store = try SessionStore(lazily: true)
            // One that no other program has open: the session used last with --resume, or one still waiting for its first
            // request.
            let resume = flags.contains("resume")
            var skipped: [String] = []
            var session: Session
            if let free = store.openNewest(in: workspace.root.path, used: resume, skipped: &skipped) { session = free }
            else if resume { throw MasonError(skipped.isEmpty ? "No saved session to resume in this folder." + (store.unreadableWords.map { "\n" + $0 } ?? "") : SessionLock.elsewhereWords) }
            else {
                session = try store.create(workspace: workspace.root.path)
                ChangesDefaults.load().apply(to: &session)
                try store.save(session)
            }
            let cli = CLI(store: store, workspace: workspace, session: session)
            if let given = values["max-steps"] { cli.maxSteps = try Agent.maxSteps(given) }
            // --full-access needs no warning: the flag is the consent (docs/design/access.md).
            if let chosen = ["full-access": AccessLevel.full, "auto": .auto, "edits": .edits, "review": .ask, "read-only": .plan].first(where: { flags.contains($0.key) })?.value { cli.setLevel(chosen) }
            if let url = values["endpoint"], let model = values["model"] {
                // A server on the local network is added by naming it here, and marked remote (harness-parity §15).
                let checked = try Connections.explicitlyAdded(url)
                // Remembered, so the next plain "mason" and the app use the same server while it is running.
                cli.use(ModelEndpoint(url: checked.absoluteString, model: model), name: model, pinned: true)
            }
            await cli.loop(resumed: resume, note: resume ? SessionLock.skippedWords(skipped) : nil)
            store.leave()
            await cli.stopGetting()
            cli.loaded.stopAll()
            await Mcp.stopAll()
            await KeptLanguageServers.stop()
            return 0
        } catch {
            Term.complain((error as? MasonError)?.description ?? error.localizedDescription)
            return 1
        }
    }

    // MARK: session loop

    /// The access level's name: `Ask before changes`.
    var modeName: String { Access.level(session).name }
    /// The status line's access words: `Ask before changes · Internet asks · Tools 9`.
    var accessLine: String {
        Access.label(session, home: home) + (SessionAllow.commands(session.id) ? " · " + SessionAllow.pill : "")
            + " · Tools \(ToolRows.count(ToolRows.rows(session, workspace: workspace, home: home)))"
    }
    func setLevel(_ level: AccessLevel) { AccessLevel.apply(level, to: &session); try? store.save(session) }

    /// The first time Full access is picked on this computer, the warning as a y/N question (board C). Confirming saves
    /// `full-access-confirmed`; anything else keeps the level as it was.
    func confirmsFullAccess() -> Bool {
        if AccessLevel.of(session) == .full || AccessLevel.fullAccessConfirmed(home: home) { return true }
        Term.line()
        Term.line("  " + Term.paint(Term.yellow + Term.bold, AccessLevel.fullWarningTitle))
        Term.line("  " + AccessLevel.fullWarningText)
        for bullet in AccessLevel.fullWarningBullets { Term.line(Term.paint(Term.dim, "  · " + bullet)) }
        guard Term.interactive else { Term.line(Term.paint(Term.yellow, "  Kept " + Access.level(session).name + ": there is no terminal to ask.")); return false }
        Term.write("  " + AccessLevel.fullWarningConfirm + "? [y/N] › ")
        let answer = readLine()?.trimmingCharacters(in: .whitespaces).lowercased() ?? ""
        guard answer == "y" || answer == "yes" else { Term.line(Term.paint(Term.dim, "  Kept " + Access.level(session).name + ".")); return false }
        AccessLevel.confirmFullAccess(home: home)
        return true
    }

    /// `note` is what to say about the session it starts with: newer ones that are open elsewhere.
    func loop(resumed: Bool, note: String? = nil) async {
        watchInterrupts()
        if endpoint == nil { await resolveModel(startup: true) }
        banner(resumed: resumed)
        if let note { Term.line(Term.paint(Term.dim, "  " + note)) }
        // A newer release the last check found; the cache is refreshed in the background, at most once a day.
        if let release = UpdateCheck.available(UpdateCheck.load(home: home)) { Term.line(Term.paint(Term.dim, "  " + UpdateCheck.cliLine(release))) }
        // A newer llama.cpp for the build Mason manages, from the last daily check.
        if let runtime = LlamaRuntime.find(), let release = RuntimeCheck.notice(RuntimeCheck.load(home: home), runtime: runtime), let current = LlamaRuntime.build(at: runtime) {
            Term.line(Term.paint(Term.dim, "  " + RuntimeCheck.cliLine(release, current: current)))
        }
        let updateHome = home
        Task.detached {
            await UpdateCheck.refresh(home: updateHome)
            await RuntimeCheck.refresh(home: updateHome)
        }
        if endpoint == nil && !needsModelChoice { await firstRun() }
        // A resumed session still waiting on an ask shows its answers again.
        if resumed { showAsk() }
        // A design system proposal read from the project still waits for review (design-live.md §4).
        if let card = DesignProposal.reviewCard(workspace, session: session) {
            Term.line(Term.paint(Term.dim, "  " + card.headline + " · " + card.line + " · /design review"))
        }
        while true {
            // The session this terminal went on from is free for another mason, and so is one that Mason Agent goes on
            // with too while nothing is done here.
            let shared = handedOff == session.id
            store.leave(except: shared ? [] : [session.id])
            if !shared { _ = store.take(session.id) }
            guard let input = readRequest() else { Term.line(); return }
            if input.isEmpty { continue }
            do {
                ours = takeBack()
                guard ours || SessionLock.leavesAlone(input) else { throw MasonError(SessionLock.elsewhereWords) }
                // Esc Esc on an empty prompt (then Enter) opens /rewind (docs/design/steps-and-rewind.md §5).
                if input.count >= 2, input.allSatisfy({ $0 == "\u{1B}" }) { _ = try await command("/rewind") }
                else if input.hasPrefix("/") { if try await command(input) == false { return } }
                else { await send(answer(input)) }
            } catch is CancellationError { Term.line(Term.paint(Term.yellow, "  Cancelled.")) }
            catch { Term.line(Term.paint(Term.red, "✗ " + ((error as? MasonError)?.description ?? error.localizedDescription))) }
        }
    }

    /// After /design open the session goes on in Mason Agent too. Before anything is done with it here, what was done
    /// there is read and said (design-tools.md §4.7). False while Mason Agent works in it.
    func takeBack() -> Bool {
        guard handedOff == session.id else { return true }
        // The app leaves it within a second of the last thing done there.
        for _ in 0..<15 where !store.take(session.id) { usleep(100_000) }
        guard store.has(session.id) || store.take(session.id) else { return false }
        if let latest = try? store.open(session.id) {
            for turn in latest.turns.dropFirst(session.turns.count) {
                Term.line(Term.paint(Term.dim, "  In Mason Agent: ") + Term.clip(turn.request.replacingOccurrences(of: "\n", with: " "), max(20, Term.width - 20)))
            }
            session = latest
        }
        return true
    }

    /// The session lines; in a wide colour terminal the app icon sits at the left with the lines beside its middle.
    func banner(resumed: Bool) {
        var lines = [
            Term.paint(Term.bold + Term.accent, "Mason Agent") + Term.paint(Term.dim, "  ·  " + workspace.root.path),
            Term.paint(Term.dim, "model ") + (endpoint == nil ? Term.paint(Term.yellow, needsModelChoice ? "choose with /model" : "none running") : endpointName + (endpoint?.isRemote == true ? Term.paint(Term.dim, " · remote") : "")) + Term.paint(Term.dim, "  ·  \(accessLine)  ·  /help for commands"),
        ]
        if resumed { lines.append(Term.paint(Term.dim, "resumed ") + session.title + Term.paint(Term.dim, "  ·  \(session.turns.count) requests  ·  \(session.state)")) }
        // A project's .mcp.json is offered for import, never used by itself (harness-parity §11).
        let importable = Mcp.importable(workspace.root, home: home)
        if !importable.isEmpty { lines.append(Term.paint(Term.dim, "This project's .mcp.json lists " + importable.map(\.name).joined(separator: ", ") + ". /mcp import adds them.")) }
        Term.line()
        let picture = Term.picture()
        if picture.isEmpty { for line in lines { Term.line("  " + line) }; return }
        let first = (picture.count - lines.count) / 2
        for (row, art) in picture.enumerated() {
            Term.line("  " + art + (row >= first && row - first < lines.count ? "   " + lines[row - first] : ""))
        }
    }

    /// /theme and "mason theme": lists the families, or saves one to appearance.json for the CLI and the app.
    /// The terminal colour of an ending's tone.
    static func toneColor(_ tone: RunEnding.Tone) -> String {
        switch tone {
        case .success: return Term.green
        case .warning: return Term.yellow
        case .accent: return Term.accent
        case .neutral: return Term.dim
        case .danger: return Term.red
        }
    }

    /// The result card as text (docs/design/asks.md §3): the headline with the files at the right, then what to type.
    static func resultCard(_ card: RunCard) {
        Term.line("  " + Term.paint(Term.bold + Term.green, card.headline) + Term.paint(Term.dim, "  ·  " + card.filesText))
        let actions = card.actions.filter { $0 != .openPreview }.map { action -> String in
            switch action {
            case .seeChanges, .reviewChanges: return "/diff"
            case .undoRun: return "/undo"
            case .keepAll: return "/keep all"
            case .undoAll: return "/undo all"
            case .commit: return "/deliver"
            case .openPreview: return ""
            }
        }
        var seen = Set<String>()
        let unique = actions.filter { seen.insert($0).inserted }
        if !unique.isEmpty { Term.line(Term.paint(Term.dim, "  " + unique.joined(separator: " · "))) }
    }

    static func theme(_ name: String) {
        let name = name.trimmingCharacters(in: .whitespaces)
        if let mode = AppearanceMode.named(name) {
            do { try AppearanceMode.save(mode) } catch {
                Term.line(Term.paint(Term.red, "  The mode could not be saved: ") + ((error as? MasonError)?.description ?? error.localizedDescription))
                return
            }
            Term.line("  " + Term.paint(Term.accent + Term.bold, "✓") + " Mode set to " + Term.paint(Term.accent, mode.word)
                      + Term.paint(Term.dim, ". Mason Agent uses it the next time it starts."))
            return
        }
        if !name.isEmpty {
            guard let family = ThemeFamilies.named(name) else {
                Term.line(Term.paint(Term.red, "  No theme called \(name). ") + "Choose one of: " + ThemeFamilies.all.map(\.slug).joined(separator: ", ") + ".")
                return
            }
            do { try ThemeFamilies.save(family, home: DataHome.url) } catch {
                Term.line(Term.paint(Term.red, "  The theme could not be saved: ") + error.localizedDescription)
                return
            }
            Term.useTheme(family)
            Term.line("  " + Term.paint(Term.accent + Term.bold, "✓") + " Theme set to " + Term.paint(Term.accent, family.name)
                      + Term.paint(Term.dim, ". Mason Agent uses it the next time it starts."))
            return
        }
        Term.line()
        for family in ThemeFamilies.all {
            let current = family == Term.theme
            let swatch = Term.styled ? Term.paint(Term.colour(family.dark.accent), "■") + " " + Term.paint(Term.colour(family.light.accent), "■") : ""
            let marker = current ? Term.paint(Term.accent + Term.bold, "›") : " "
            Term.line("  \(marker) \(swatch) \(family.slug.padding(toLength: 12, withPad: " ", startingAt: 0))" + (current ? Term.paint(Term.dim, "current") : ""))
        }
        Term.line(Term.paint(Term.dim, "  Mode: \(AppearanceMode.saved().word)"))
        Term.line(Term.paint(Term.dim, "  /theme NAME chooses one; /theme light|dark|system sets the mode. Both are shared with Mason Agent."))
    }

    /// Ctrl+C stops a run; at the prompt, a second Ctrl+C within five seconds leaves.
    func watchInterrupts() {
        signal(SIGINT, SIG_IGN)
        let source = DispatchSource.makeSignalSource(signal: SIGINT, queue: .global())
        source.setEventHandler { [self] in
            if Term.fullScreen { Term.restore(); loaded.stopAll(); exit(0) }
            if let running = current.value { running.cancel(); return }
            if Date().timeIntervalSince(lastInterrupt.value) < 5 { Term.raw(false); loaded.stopAll(); print(); exit(0) }
            lastInterrupt.value = Date()
            Term.line(); Term.line(Term.paint(Term.dim, "  Press Ctrl+C again or type /exit to leave."))
            Term.write(prompt)
        }
        source.resume()
        interruptSource = source
        // Closing the terminal window or a kill request still restores the terminal and stops the model this session started.
        for number in [SIGHUP, SIGTERM, SIGQUIT] {
            signal(number, SIG_IGN)
            let ending = DispatchSource.makeSignalSource(signal: number, queue: .global())
            ending.setEventHandler { [self] in Term.restore(); loaded.stopAll(); exit(0) }
            ending.resume()
            endingSources.append(ending)
        }
    }
    var interruptSource: DispatchSourceSignal?
    var endingSources: [DispatchSourceSignal] = []
    var prompt: String { Term.paint(Term.dim, accessLine + " ") + Term.paint(Term.accent + Term.bold, "› ") }

    /// One request. A trailing backslash continues on the next line.
    func readRequest() -> String? {
        var text = ""
        while true {
            Term.line()
            if text.isEmpty { showBackgroundNotices() }
            if text.isEmpty, let footer = modelStatusLine() { Term.line(footer) }
            if text.isEmpty, !session.turns.isEmpty, case let strip = LiveStrip.parts(session), !strip.isEmpty { Term.line("  " + Term.paint(Term.dim, strip.joined(separator: " · "))) }
            let seed = text.isEmpty ? typeAhead : ""
            typeAhead = ""
            Term.write((text.isEmpty ? prompt : Term.paint(Term.dim, "  … ")) + seed)
            guard let read = readLine() else { return text.isEmpty ? (seed.isEmpty ? nil : seed) : text }
            let line = seed + read
            if line.hasSuffix("\\") { text += line.dropLast() + "\n"; continue }
            return (text + line).trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }

    // MARK: background runs

    /// A background run has the access level this session has; a run started at Plan only reads.
    var backgroundPermission: Permission { session.askOnly ? .readOnly : session.permission }
    /// What the background runs said since the last prompt: "Background: Fix the form is done".
    let backgroundNotices = Box<[String]>([])
    lazy var backgroundWatch = BackgroundWatch { [backgroundNotices] _, title, body in backgroundNotices.value.append(title + "  ·  " + body) }

    /// Before each prompt: the runs of this project that became Done or need an OK.
    func showBackgroundNotices() {
        backgroundWatch.poll(BackgroundTasks.all(workspace: workspace, home: home))
        let said = backgroundNotices.value
        backgroundNotices.value = []
        for line in said { Term.line("  " + Term.paint(Term.accent, "◆ ") + Term.clip(line, max(20, Term.width - 12)) + Term.paint(Term.dim, "  ·  /bg")) }
    }

    /// /bg: starts a run in its own worktree, lists runs and acts on one by number. It asks before making a folder a
    /// Git repository, before applying files, and before discarding a run.
    func background(_ rest: String) async throws {
        // Its numbers keep meaning the runs as they are listed now, also after a question.
        let runs = BackgroundTasks.all(workspace: workspace, home: home)
        var command = try BackgroundCommand.read(rest, of: runs.count)
        func ask(_ question: String) -> String {
            Term.write("  " + question + "  › ")
            return (readLine() ?? "").trimmingCharacters(in: .whitespaces).lowercased()
        }
        func say(_ text: String) { for row in text.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + row) } }
        func run(_ command: BackgroundCommand) async throws -> String {
            try await BackgroundTasks.carryOut(command, on: runs, workspace: workspace, endpoint: endpoint, permission: backgroundPermission, program: ScriptOperations.ownProgram, home: home)
        }
        if command.doubtful {
            guard confirm(command.unknown + " Start it as a request?") else { say(Term.paint(Term.dim, BackgroundCommand.notStarted)); return }
            command.doubtful = false
        }
        if command.starts {
            guard CLI.enter(workspace.root.path, home: home), await resolveModel() else { return }
        }
        if command.verb == .start, !BackgroundTasks.isRepository(workspace) {
            say(BackgroundTasks.notGitQuestion)
            guard Term.interactive else { say("/bg init REQUEST makes it one; /bg here REQUEST runs in this folder."); return }
            let answer = ask(Term.paint(Term.accent, "y") + " make it one (git init and a first commit of everything here)   " + Term.paint(Term.accent, "h") + " run in this folder   " + Term.paint(Term.dim, "Enter cancels"))
            if answer == "y" || answer == "yes" { command.verb = .initialise }
            else if answer == "h" || answer == "here" { command.verb = .here }
            else { say("Not started."); return }
        }
        if command.verb == .apply, command.files.isEmpty, Term.interactive {
            let listing = try await run(command)
            say(listing)
            guard listing.contains("Apply all with") else { return }
            let answer = ask("Apply which files? " + Term.paint(Term.dim, "Enter for all, numbers like 1 3, n to cancel"))
            if answer == "n" || answer == "no" { say("Nothing applied."); return }
            command.files = answer.isEmpty ? ["all"] : BackgroundCommand.files(answer)
        }
        if command.verb == .discard, !command.confirmed, Term.interactive {
            // Each run is asked about by itself. One that can't be discarded says why, and the next one follows.
            for number in command.runs {
                command.runs = [number]; command.confirmed = false
                do {
                    say(try await run(command))
                    let answer = ask(Term.paint(Term.accent, "y") + " discard   " + Term.paint(Term.dim, "Enter keeps it"))
                    guard answer == "y" || answer == "yes" else { say("Kept."); continue }
                    command.confirmed = true
                    say(try await run(command))
                } catch { Term.line(Term.paint(Term.red, "✗ " + ((error as? MasonError)?.description ?? error.localizedDescription))) }
            }
            return
        }
        say(try await run(command))
    }

    // MARK: running a request

    func send(_ input: String, variants: (frame: String, count: Int)? = nil) async {
        guard CLI.enter(workspace.root.path, home: home) else { return }
        guard await resolveModel() else { return }
        guard let endpoint, let model = try? OpenAIClient(endpoint) else {
            Term.line(Term.paint(Term.yellow, "  " + ModelWords.noModelTitle + ".") + Term.paint(Term.dim, " " + ModelWords.noModel))
            Term.line(Term.paint(Term.dim, "  /models lists the ones on this computer; /models setup finds one to download; /discover shows what is new."))
            return
        }
        // Files named with @path go with the request (FileMentions.attach); the request itself is unchanged.
        if input.contains("@"), let listing = try? workspace.files() {
            for path in FileMentions.attach(&session, request: input, files: listing.paths) { Term.line(Term.paint(Term.dim, "  Attached @" + path)) }
            try? store.save(session)
        }
        let started = Date()
        let feed = RunFeed(session: session.id, started: started), box = Box(session)
        feed.screen.root = workspace.root
        // Continue goes on with the paused request's own turn, so its answer, result card and files still print.
        let resumed = Agent.isContinue(input) && Agent.continuable(session)
        let firstActivity = session.activities.count, turnsBefore = session.turns.count - (resumed ? 1 : 0)
        feed.screen.describe = { [unowned self] activity, item in self.rowLines(activity, lines: item.lines) }
        let agent = Agent(store: store, model: model, approve: feed.questions.approve, emit: feed.push)
        agent.choose = feed.questions.choose
        if Term.interactive { agent.switchForImages = { need in await withCheckedContinuation { feed.switchForImages(need, $0) } } }
        // No step limit unless one is set: Step limit in Settings, /steps N, or --max-steps N.
        if let maxSteps { agent.stepLimit = maxSteps }
        // Computer use (board D): the status line says which app Mason is using; screenshots go to .mason/out.
        let using = Box<String?>(nil)
        agent.computerPresence = { using.value = $0 }
        agent.shotFolder = workspace.root.appendingPathComponent(".mason/out")
        let task = Task {
            var working = box.value
            // Variants are helpers the host starts on the same model, one per variant (design-tools.md §4.5).
            if let variants { await agent.designVariants(&working, frame: variants.frame, count: variants.count, direction: "") }
            else { await agent.run(&working, request: input) }
            box.value = working; feed.done = true
        }
        current.value = task
        Term.line()
        Term.raw(true)
        Term.cursor(false)
        var stopping = false
        // What the user types while Mason works: Enter queues it for after this request; a leading ! steers instead.
        var typed: [UInt8] = []
        while !feed.done {
            let usingApp = using.value.map { [ComputerWords.statusLine($0)] } ?? []
            feed.screen.tick(extras: usingApp + (feed.caughtCount > 0 ? ["Mason caught \(feed.caughtCount)", "Esc to stop · type to queue"] : ["Esc to stop · type to queue"]),
                             draft: String(decoding: typed, as: UTF8.self))
            for entry in feed.takeCaught() { showCaught(entry) }
            for text in feed.takeStarted() { Term.line(); Term.line(Term.paint(Term.accent, "  ▸ ") + Term.clip(text.replacingOccurrences(of: "\n", with: " "), max(20, Term.width - 8))) }
            if let question = feed.questions.current {
                Term.setStatus(""); Term.cursor(true)
                // Esc over an app Mason uses ends the request, and its question with it.
                let waits = { feed.questions.current?.id == question.id }
                switch question.kind {
                case .approval(let request): feed.questions.resolve(question.id, approve(request, while: waits) ? .yes : .no)
                case .choice(let request): feed.questions.resolve(question.id, choose(request, while: waits).map { .picked($0) } ?? .no)
                case .images: feed.questions.resolve(question.id, .no)
                }
                Term.cursor(false)
                continue
            }
            if let (need, answer) = feed.takeSwitch() {
                Term.setStatus(""); Term.cursor(true)
                let chosen = await modelForImages(need)
                // Loading takes the interrupt and the keys for itself; both go back to the request.
                current.value = task; Term.raw(true); Term.cursor(false)
                answer.resume(returning: chosen)
                continue
            }
            // A tenth of a second for a key; input that is not a terminal is not read while the run goes.
            guard Term.interactive else { usleep(50_000); continue }
            if let key = Term.key() {
                if key == 3 || (key == 27 && Term.wasEscapeAlone()) { task.cancel() }
                else if key == 13 || key == 10 {
                    let line = String(decoding: typed, as: UTF8.self).trimmingCharacters(in: .whitespaces)
                    typed = []
                    if !line.isEmpty {
                        let steer = line.hasPrefix("!")
                        let text = steer ? String(line.dropFirst()) : line
                        do {
                            try agent.sendWhileRunning(text, steer: steer)
                            // A steer prints at once as the user's line, with when Mason reads it (run-fixes.md §2).
                            if steer { Term.line("  › " + Term.clip(text.trimmingCharacters(in: .whitespaces), max(20, Term.width - 40)) + " " + Term.paint(Term.dim, "(" + Agent.steerWaiting + ")")) }
                            else { Term.line(Term.paint(Term.dim, "  ＋ queued: ") + Term.clip(text.trimmingCharacters(in: .whitespaces), max(20, Term.width - 18))) }
                        } catch { Term.line(Term.paint(Term.yellow, "  " + ((error as? MasonError)?.description ?? error.localizedDescription))) }
                    }
                } else if key == 127 || key == 8 {
                    // Remove one whole character, which may be several bytes.
                    while let last = typed.popLast(), last & 0xC0 == 0x80 {}
                } else if key >= 32 { typed.append(key) }
            }
            if task.isCancelled, !stopping { stopping = true; Term.line(Term.paint(Term.dim, "  Stopping…")) }
        }
        await task.value
        feed.questions.close()
        current.value = nil
        feed.screen.finish()
        Term.raw(false)
        for entry in feed.takeCaught() { showCaught(entry) }
        session = box.value
        let drew = await drawnFrames(turnsBefore: turnsBefore)
        outcome(firstActivity: firstActivity, turnsBefore: turnsBefore, seconds: Date().timeIntervalSince(started), answerShown: feed.screen.answered, drew: drew)
        offerSuggestedNote(turnsBefore: turnsBefore)
    }

    /// /notes: the project's notes, newest first, each with its file and age.
    func listNotes() {
        let notes = ProjectNotes.newest(home: home, workspace: workspace.root.path)
        Term.line()
        if notes.isEmpty { Term.line(Term.paint(Term.dim, "  No notes for this project. /note TEXT adds one.")); return }
        Term.line("  " + Term.paint(Term.bold, ProjectNotes.title))
        for (index, note) in notes.enumerated() {
            let stale = !ProjectNotes.current(note, in: workspace)
            Term.line("  " + Term.paint(Term.dim, String(index + 1).leftPad(2)) + "  " + (stale ? Term.paint(Term.dim, note.text) : note.text))
            Term.line("      " + Term.paint(stale ? Term.yellow : Term.dim, ProjectNotes.meta(note, in: workspace)))
        }
        Term.line(Term.paint(Term.dim, "  " + ProjectNotes.hint))
    }

    /// After the answer: a note the model suggested in this request. y remembers it, n dismisses it, Enter skips.
    func offerSuggestedNote(turnsBefore: Int) {
        guard let suggestion = session.suggestedNote, session.turns.dropFirst(turnsBefore).contains(where: { $0.id == suggestion.turn }) else { return }
        let full = ProjectNotes.load(home: home, workspace: workspace.root.path).count >= ProjectNotes.limit
        Term.line()
        Term.line("  " + Term.paint(Term.accent + Term.bold, "Remember this for next time?"))
        Term.line("  “" + suggestion.text + "”")
        if full { Term.line(Term.paint(Term.dim, "  \(ProjectNotes.limit) of \(ProjectNotes.limit). Remove one to add another.")) }
        guard Term.interactive else { return }
        Term.write("  " + (full ? "" : Term.paint(Term.accent, "y") + " remember   ") + Term.paint(Term.accent, "n") + " dismiss   " + Term.paint(Term.dim, "Enter skips") + "  › ")
        let answer = readLine()?.trimmingCharacters(in: .whitespaces).lowercased() ?? ""
        do {
            if !full, answer == "y" || answer == "yes" {
                try ProjectNotes.add(suggestion.text, workspace: workspace, home: home)
                Term.line(Term.paint(Term.green, "  ✓ Remembered") + Term.paint(Term.dim, "  ·  /notes lists them"))
            } else if answer == "n" || answer == "no" {
                try ProjectNotes.dismiss(suggestion.text, workspace: workspace.root.path, home: home)
                Term.line(Term.paint(Term.dim, "  Dismissed. Mason will not suggest it again."))
            } else { return }
            session.suggestedNote = nil
            try store.save(session)
        } catch { Term.line(Term.paint(Term.red, "  " + ((error as? MasonError)?.description ?? error.localizedDescription))) }
    }

    /// A "Mason caught" line: what Mason caught and set right, in the accent colour.
    func showCaught(_ entry: Caught) {
        Term.line("  " + Term.paint(Term.accent, "◈ " + CaughtKinds.label(entry.kind)) + Term.paint(Term.dim, "  " + Term.clip(entry.detail.replacingOccurrences(of: "\n", with: " "), max(10, Term.width - 40))))
    }

    func show(_ activity: Activity) { for line in rowLines(activity) { Term.line(line) } }

    /// A finished call as the terminal prints it: its mark and words, and for a command or a failure the end of what
    /// it said. `lines` is how long a written file was, when the model's call said.
    func rowLines(_ activity: Activity, lines written: Int = 0) -> [String] {
        var out: [String] = []
        let mark: String
        switch activity.state {
        case .completed: mark = Term.paint(Term.green, "✓")
        case .failed: mark = Term.paint(Term.red, "✗")
        case .denied: mark = Term.paint(Term.yellow, "⊘")
        case .running: mark = Term.paint(Term.dim, "·")
        case .skipped: mark = Term.paint(Term.yellow, "↻")
        }
        // Computer use: "Used Paint · 3 steps", then one line per action, with where its screenshot was saved.
        if let steps = activity.computer, !steps.isEmpty {
            let app = activity.app ?? "the computer"
            out.append("  \(mark) " + Term.paint(Term.accent, ComputerWords.used(app, steps: steps.count)))
            for step in steps.suffix(16) {
                let shot = step.shot.map { path -> String in
                    let root = workspace.root.path + "/"
                    return "  " + (path.hasPrefix(root) ? String(path.dropFirst(root.count)) : path)
                } ?? ""
                out.append(Term.paint(step.ok ? Term.dim : Term.yellow, "      " + Term.clip(step.line, max(20, Term.width - 10 - shot.count))) + Term.paint(Term.dim, shot))
            }
            return out
        }
        if activity.tool == "delegate_task", let trace = activity.helper {
            out.append("  \(mark) " + Term.paint(Term.accent, Term.clip(HelperWords.line(trace), max(20, Term.width - 6))))
            out.append(Term.paint(Term.dim, "      " + Term.clip(HelperWords.subtitle(trace), max(20, Term.width - 8))))
            for row in trace.steps.suffix(12) {
                out.append(Term.paint(row.state == .completed ? Term.dim : Term.yellow, "      · " + Term.clip(HelperWords.row(row), max(20, Term.width - 10))))
            }
            for kind in trace.caught { out.append("      " + Term.paint(Term.accent, "◈ " + CaughtKinds.label(kind))) }
            for check in trace.checks { out.append("      " + Term.paint(check.passed ? Term.green : Term.red, (check.passed ? "✓ " : "✗ ") + Term.clip(check.what, max(20, Term.width - 12)))) }
            out.append(Term.paint(Term.dim, "    " + Term.clip(HelperWords.closing(trace), max(20, Term.width - 6))))
            return out
        }
        // The same words the row had while it ran, now with how it ended.
        let note = activity.state == .denied ? "  declined" : activity.state == .skipped ? "  skipped · repeated" : activity.allowedBy.map { "  " + $0 } ?? ""
        let subject = Visible.text(activity.subject).components(separatedBy: .newlines).joined(separator: " ")
        // A finished frame reads `Drew home.html` (design-live.md §0).
        let words = LiveWords.finished(activity.tool, subject: subject, state: activity.state) ?? LiveWords.tool(activity.tool, subject: subject, lines: written)
        out.append("  " + mark + " " + Term.clip(words, max(10, Term.width - 8 - note.count)) + Term.paint(Term.dim, note))
        guard activity.state != .skipped, ["run_shell", "run_command"].contains(activity.tool) || activity.state == .failed else { return out }
        let lines = Visible.lines(activity.result).filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
        let limit = activity.state == .failed ? 10 : 6
        if lines.count > limit { out.append(Term.paint(Term.dim, "    │ … \(lines.count - limit) earlier lines")) }
        for line in lines.suffix(limit) { out.append(Term.paint(Term.dim, "    │ " + Term.clip(line, Term.width - 8))) }
        return out
    }

    func outcome(firstActivity: Int, turnsBefore: Int, seconds: TimeInterval, answerShown: Bool = false, drew: [(frame: DesignFrame, picture: String?)] = []) {
        let turn = session.turns.count > turnsBefore ? session.turns.last : nil
        // The answer streamed into the output as it was written; only an answer that did not is printed here.
        if !answerShown, let answer = turn?.answer, !answer.isEmpty {
            Term.line()
            for line in Term.reply(answer, root: workspace.root) { Term.line("  " + line) }
        }
        // Frames the run drew, each with its rendered picture, since a terminal cannot show it (design-tools.md §5).
        if !drew.isEmpty {
            Term.line()
            for item in drew { Term.line("  " + DesignWords.drewLine(item.frame, picture: item.picture)) }
            if drew.contains(where: { $0.picture == nil }), BrowserCheck.findBrowser() == nil { Term.line(Term.paint(Term.dim, "  " + DesignRender.noBrowser)) }
            // Once, after the first frame (design-live.md §0).
            if !seeItLiveShown, let first = drew.first {
                seeItLiveShown = true
                Term.line(Term.paint(Term.dim, "  " + DesignWords.seeItLive(first.frame.name)))
            }
        }
        // A reply's finished ```svg blocks are saved as pictures, since a terminal cannot draw them (design-tools.md §4.1).
        for line in savedReplyPictures(turn) { Term.line("  " + line) }
        // The run's result card in words (docs/design/asks.md §3), only when files changed; after frames, only when
        // the run also changed other files.
        if let turn, let card = RunCard.build(turn: turn, mode: session.changes), drew.isEmpty || DesignCard.otherChanges(turn, state: DesignState.load(workspace, home: home)) {
            Term.line()
            Term.line(Term.paint(Term.dim, "  " + WorkLine.text(turn: turn, activities: Array(session.activities.dropFirst(firstActivity)))))
            CLI.resultCard(card)
        }
        if let changes = turn?.changes, !changes.isEmpty {
            Term.line()
            for change in changes.prefix(30) {
                let mark = Term.paint(Term.accent, change.deleted ? "D" : change.created ? "A" : "M")
                let source = change.byCommand == true ? Term.paint(Term.dim, "  by a command") : ""
                if change.isOpaque { Term.line("  \(mark) \(Visible.line(change.path))  \(Term.paint(Term.dim, "binary or large file"))\(source)"); continue }
                let counts = Diff.counts(before: change.before, after: change.deleted ? "" : change.after)
                Term.line("  \(mark) \(Visible.line(change.path))  \(Term.paint(Term.green, "+\(counts.added)")) \(Term.paint(Term.red, "−\(counts.removed)"))\(source)")
            }
            Term.line(Term.paint(Term.dim, session.changes == .review ? "  /diff shows the changes · /keep FILE|all · /undo FILE|all · /undo puts the whole run back" : "  /diff shows the changes · /undo puts the whole run back"))
        }
        Term.line()
        // How the request ended, from the one table of endings. A session saved before endings existed shows its state.
        let style = session.ending.flatMap { RunEnding.style($0.code) }
        let state: String
        if let style {
            state = Term.paint(CLI.toneColor(style.tone), style.glyph + " " + style.headline)
        } else {
            switch session.state {
            case "Completed": state = Term.paint(Term.green, "✓ Completed")
            case "Stopped": state = Term.paint(Term.yellow, "■ Stopped")
            case "Failed": state = Term.paint(Term.red, "✗ Failed")
            default: state = Term.paint(Term.yellow, "● " + session.state)
            }
        }
        // A call Mason skipped because the model repeated it is not a tool call that ran, nor a failed one.
        let recent = session.activities.dropFirst(firstActivity)
        let skipped = recent.filter { $0.state == .skipped }.count, steps = recent.count - skipped
        var facts = ["\(steps) tool call\(steps == 1 ? "" : "s")"]
        if skipped > 0 { facts.append("\(skipped) repeat\(skipped == 1 ? "" : "s") skipped") }
        if let ended = session.ending, style != nil, ended.code != "done", ended.kept > 0 { facts.append(RunEnding.keptText(ended.kept)) }
        facts.append(seconds < 90 ? "\(Int(seconds))s" : String(format: "%.1f min", seconds / 60))
        let strip = LiveStrip.parts(session, caught: 0)
        if !strip.isEmpty { facts += strip } else if let tokens = LiveStrip.shownTokens(session) { facts.append("\(tokens) tokens of context") }
        if let waiting = session.pendingInput, !waiting.isEmpty { facts.append("\(waiting.count) queued, /queue runs them") }
        Term.line("  " + state + Term.paint(Term.dim, "  ·  " + facts.joined(separator: "  ·  ")))
        showAsk()
        // What Mason caught and set right in this request: "Mason caught 3: 2 loops stopped, 1 JavaScript error".
        if let caught = CaughtKinds.summary(turn?.caught ?? []) { Term.line("  " + Term.paint(Term.accent, "◈ " + caught)) }
        guard let ending = session.ending, style != nil else {
            if !session.detail.isEmpty { Term.line("  " + Term.paint(Term.dim, session.detail)) }
            return
        }
        // Under the outcome, what happened and what to do next, by ending: dim, wrapped, indented.
        func say(_ text: String) {
            guard !text.isEmpty else { return }
            for line in Term.wrap(text, max(30, Term.width - 6)) { Term.line("    " + Term.paint(Term.dim, line)) }
        }
        switch ending.code {
        case "model_loop":
            // The model looped, not Mason: said calmly, never as a failure.
            say(session.repeatStop?.explanation(kept: ending.kept > 0) ?? session.detail)
            say(RunEnding.hint(ending.code) ?? "")
        case "model_stuck", "step_limit", "time_limit", "model_dropped", "empty_reply", "model_unavailable":
            say(session.detail)
            say(RunEnding.hint(ending.code) ?? "")
        case "failed", "blocked":
            say(session.detail)
        default: break
        }
    }

    /// The answers of the ask the request stopped on (docs/design/asks.md §5): `  1  Edit files · recommended · …`.
    /// A number at the next prompt picks one.
    func showAsk() {
        guard let ask = session.ask, Asks.showsPanel(ask) else { return }
        Term.line()
        if ask.kind == .access { Term.line("  " + Term.paint(Term.bold, Asks.accessTitle) + Term.paint(Term.dim, "  ·  " + Asks.accessNow)) }
        for line in Asks.lines(ask) {
            Term.line("  " + Term.paint(Term.accent, line.number.leftPad(2)) + "  " + line.title + Term.paint(Term.dim, line.note))
        }
        Term.line(Term.paint(Term.dim, "  A number picks that answer" + (ask.kind == .access ? " (1–3 set the access level)" : "") + "; anything else is sent as typed."))
    }

    /// A reply to the open ask: a number picks that answer, and for an access ask 1–3 set the level as /access does.
    func answer(_ input: String) -> String {
        guard let ask = session.ask, let reply = Asks.reply(input, to: ask) else { return input }
        if let level = reply.level {
            setLevel(level)
            Term.line(Term.paint(Term.dim, "  " + level.name + ": " + level.detail))
            if level == .auto, !Shell.sandboxAvailable { Term.line(Term.paint(Term.yellow, "  " + Access.advancedNoteNoSandbox)) }
        }
        return reply.message
    }

    // MARK: approvals

    /// Called in raw mode. y allows once, a saves a rule for this project, n or Esc declines. A command ask numbers
    /// its four choices (board B): 1 Yes, 2 Yes, all commands this session, 3 Always allow "…" in this project, 4 No.
    func approve(_ request: ApprovalRequest, while waits: () -> Bool) -> Bool {
        let tool = request.tool.replacingOccurrences(of: "_", with: " "), bar = Term.paint(Term.yellow, "  ▌ ")
        Term.line()
        Term.line(bar + Term.paint(Term.bold, "Review " + tool))
        // The command as the model wrote it, wrapped, up to eight lines; then the shell and the folder
        // (small-model-harness.md §4).
        let width = max(20, Term.width - 6)
        var shown: [String] = []
        for line in request.title.split(separator: "\n", omittingEmptySubsequences: false) {
            var rest = Substring(line)
            repeat { shown.append(String(rest.prefix(width))); rest = rest.dropFirst(width) } while !rest.isEmpty
        }
        for line in shown.prefix(8) { Term.line(bar + line) }
        if shown.count > 8 { Term.line(bar + Term.paint(Term.dim, "… \(shown.count - 8) more lines")) }
        if !request.place.isEmpty { Term.line(bar + Term.paint(Term.dim, Term.clip(request.place, width))) }
        let detail = request.detail.split(separator: "\n", omittingEmptySubsequences: false)
        for line in detail.prefix(40) {
            Term.line(bar + Term.paint(line.hasPrefix("+") ? Term.green : line.hasPrefix("-") ? Term.red : Term.dim, Term.clip(String(line), Term.width - 6)))
        }
        if detail.count > 40 { Term.line(bar + Term.paint(Term.dim, "… \(detail.count - 40) more lines")) }
        guard Term.interactive else { Term.line(bar + "Declined: there is no terminal to ask."); return false }
        let command = SessionAllow.isCommand(request.tool)
        while true {
            if command {
                let suggested = Term.clip(ApprovalRules.suggestion(tool: request.tool, subject: request.subject), 40)
                Term.line("  " + [("1", "Yes"), ("2", SessionAllow.cliChoice), ("3", "Always allow \"\(suggested)\" in this project"), ("4", "No")]
                    .map { Term.paint(Term.accent, $0.0) + ". " + $0.1 }.joined(separator: "   "))
                Term.write("  \(Term.paint(Term.bold, "Allow?"))  › ")
            } else {
                Term.write("  \(Term.paint(Term.bold, "Allow?"))  \(Term.paint(Term.accent, "y")) once   \(Term.paint(Term.accent, "a")) always for this project…   \(Term.paint(Term.accent, "n")) decline  › ")
            }
            Term.drainKeys()
            var choice: Character = " "
            // A command ask also takes its numbers: 1 is y, 2 all commands this session, 3 is a, 4 is n.
            let keys: [Character: Character] = command ? ["1": "y", "2": "s", "3": "a", "4": "n"] : [:]
            while choice == " " {
                if current.value?.isCancelled == true || !waits() { Term.line("cancelled"); return false }
                guard let key = Term.key() else { continue }
                if key == 3 || key == 27 { choice = "n" } else if let scalar = Unicode.Scalar(UInt32(key)) {
                    let typed = Character(Character(scalar).lowercased())
                    if let mapped = keys[typed] { choice = mapped } else if "yan".contains(typed) { choice = typed }
                }
            }
            if choice == "n" { Term.line(Term.paint(Term.yellow, "declined")); return false }
            if choice == "y" { Term.line(Term.paint(Term.green, "allowed once")); return true }
            if choice == "s" {
                SessionAllow.allowCommands(session.id)
                Term.line(Term.paint(Term.green, "allowed for this session") + Term.paint(Term.dim, "  ·  /access ask-commands asks again"))
                return true
            }
            Term.line("always")
            let suggested = ApprovalRules.suggestion(tool: request.tool, subject: request.subject)
            Term.raw(false)
            Term.write("  Allow \(tool) when it starts with [\(Term.paint(Term.cyan, suggested))] (Enter keeps it, a single - cancels): ")
            let typed = readLine()?.trimmingCharacters(in: .whitespaces)
            Term.raw(true)
            guard let typed, typed != "-" else { continue }
            var rules = ApprovalRules(workspace: session.workspace)
            do {
                try rules.add(tool: request.tool, prefix: typed.isEmpty ? suggested : typed)
                Term.line(Term.paint(Term.green, "  Saved: always allow \(tool) · \(typed.isEmpty ? suggested : typed)") + Term.paint(Term.dim, "  ·  /rules lists and revokes"))
                return true
            } catch { Term.line(Term.paint(Term.red, "  " + ((error as? MasonError)?.description ?? error.localizedDescription))) }
        }
    }

    /// A question with named answers, such as "This needs the internet": the choices are numbered and a number (or
    /// Esc for the last, which keeps things as they are) picks one.
    func choose(_ request: ApprovalRequest, while waits: () -> Bool = { true }) -> Int? {
        let bar = Term.paint(Term.yellow, "  ▌ ")
        Term.line()
        for (index, line) in request.title.split(separator: "\n").prefix(6).enumerated() {
            Term.line(bar + (index == 0 ? Term.paint(Term.bold, String(line)) : Term.clip(String(line), Term.width - 6)))
        }
        for line in request.detail.split(separator: "\n").prefix(12) {
            // The app ask's warning is amber (board D).
            let warning = request.tool == "request_app_access" && ComputerWords.warnings.contains(String(line))
            Term.line(bar + Term.paint(warning ? Term.yellow : Term.dim, Term.clip(String(line), Term.width - 6)))
        }
        guard Term.interactive, !request.choices.isEmpty else { Term.line(bar + "Kept blocked: there is no terminal to ask."); return nil }
        if request.tool == "request_app_access" {
            // Board D: "1. Allow for this session  2. Always allow  3. Deny".
            Term.write("  " + request.choices.enumerated().map { Term.paint(Term.accent, "\($0.offset + 1).") + " " + $0.element }.joined(separator: "  ") + "  › ")
        } else {
            Term.write("  " + request.choices.enumerated().map { Term.paint(Term.accent, "\($0.offset + 1)") + " " + $0.element }.joined(separator: "   ") + "  › ")
        }
        Term.drainKeys()
        while true {
            if current.value?.isCancelled == true || !waits() { Term.line("cancelled"); return nil }
            guard let key = Term.key() else { continue }
            if key == 3 || key == 27 { Term.line(request.choices.last ?? ""); return request.choices.count - 1 }
            if key >= 49, Int(key) - 49 < request.choices.count {
                let picked = Int(key) - 49
                Term.line(request.choices[picked])
                return picked
            }
        }
    }

    /// Opens a file in $VISUAL or $EDITOR, when one is set, and waits for it to close.
    func openInEditor(_ path: String) {
        let environment = ProcessInfo.processInfo.environment
        guard Term.interactive, let editor = [environment["VISUAL"], environment["EDITOR"]].compactMap({ $0?.trimmingCharacters(in: .whitespaces) }).first(where: { !$0.isEmpty }) else { return }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        // The editor setting may carry its own arguments ("code -w"); the path goes in as one argument.
        process.arguments = ["-c", editor + " \"$1\"", "mason-editor", path]
        do { try process.run(); process.waitUntilExit() }
        catch { Term.line(Term.paint(Term.yellow, "  \(editor) could not be started: ") + error.localizedDescription) }
    }

    func confirm(_ question: String) -> Bool {
        guard Term.interactive else { Term.line("  \(question) Not confirmed: there is no terminal to ask."); return false }
        Term.write("  \(question)  \(Term.paint(Term.accent, "y")) yes   \(Term.paint(Term.accent, "n")) no  › ")
        let answer = readLine()?.trimmingCharacters(in: .whitespaces).lowercased() ?? ""
        return answer == "y" || answer == "yes"
    }

    /// Runs async work behind a status line. Esc or Ctrl+C cancels it.
    func busy<T>(_ label: String, stop: String = "Esc to cancel", _ work: @escaping (@escaping (String) -> Void) async throws -> T) async throws -> T {
        let detail = Box(label), result = Box<Result<T, Error>?>(nil), started = Date()
        let task = Task { do { result.value = .success(try await work { detail.value = $0.isEmpty ? label : $0 }) } catch { result.value = .failure(error) } }
        current.value = task
        Term.raw(true)
        var frame = 0
        while result.value == nil {
            // Without a terminal there are no keys, and a pipe that stays open would hold the work up.
            if isatty(0) == 0 { try? await Task.sleep(nanoseconds: 100_000_000) }
            else if let key = Term.key(), key == 3 || (key == 27 && Term.wasEscapeAlone()) { task.cancel() }
            frame += 1
            Term.setStatus("  \(Array("⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏")[frame % 10]) \(Term.clip(detail.value, max(20, Term.width - 34)))  ·  \(Int(Date().timeIntervalSince(started)))s  ·  \(stop)")
        }
        current.value = nil
        Term.setStatus(""); Term.raw(false)
        return try result.value!.get()
    }

    // MARK: commands

    /// Returns false to leave.
    func command(_ input: String) async throws -> Bool {
        let parts = input.split(separator: " ", maxSplits: 1).map(String.init)
        var name = parts[0].lowercased(), rest = parts.count > 1 ? parts[1].trimmingCharacters(in: .whitespaces) : ""
        // "/review changes" asks the model to review; a bare "/review" is the old word for Ask before changes.
        let reviewChanges = name == "/review" && rest.lowercased().hasPrefix("changes")
        if reviewChanges { rest = String(rest.dropFirst(7)).trimmingCharacters(in: .whitespaces) }
        if !reviewChanges, ["/read", "/review", "/edits", "/auto"].contains(name) { rest = String(name.dropFirst()); name = "/permission" }
        let makesNew = rest.split(separator: " ").first?.lowercased() == "new"
        switch name {
        case "/exit", "/quit": return false
        case "/help", "/?": help()
        case "/theme": CLI.theme(rest)
        case "/new":
            if !session.turns.isEmpty || !ours {
                let previous = session
                session = try store.create(workspace: workspace.root.path, permission: previous.permission)
                session.askOnly = previous.askOnly; try store.save(session)
            }
            Term.line(Term.paint(Term.dim, "  New session · \(accessLine)"))
            if !rest.isEmpty { await send(rest) }
        case "/resume", "/sessions":
            // Background runs' sessions were saved by their workers: read them, and list them under this project.
            let runs = BackgroundTasks.all(workspace: workspace, home: home)
            for run in runs { if let id = run.status.session.flatMap(UUID.init(uuidString:)) { store.reload(id) } }
            let mine = store.summaries.filter { $0.listedProject == workspace.root.path }.filter { $0.turns > 0 || $0.id == session.id }.prefix(20).map { $0 }
            let words = rest.split(separator: " ").map(String.init)
            if words.first?.lowercased() == "delete" {
                guard words.count == 2, let number = Int(words[1]), number >= 1, number <= mine.count else { throw MasonError("Use /sessions delete NUMBER. /sessions lists them.") }
                let doomed = mine[number - 1]
                guard Term.interactive else { Term.line("  Delete session \(number), \(doomed.title)? Not confirmed: there is no terminal to ask."); break }
                Term.write("  Delete session \(number), \(doomed.title)? y/n ")
                let answer = readLine()?.trimmingCharacters(in: .whitespaces).lowercased() ?? ""
                guard answer == "y" || answer == "yes" else { Term.line(Term.paint(Term.dim, "  Kept.")); break }
                try store.delete(doomed.id)
                Term.line(Term.paint(Term.dim, "  Deleted \(doomed.title)."))
                if doomed.id == session.id {
                    // The session in use is gone: carry on in a fresh one with the same permission.
                    let previous = session
                    session = try store.create(workspace: workspace.root.path, permission: previous.permission)
                    session.askOnly = previous.askOnly; try store.save(session)
                    Term.line(Term.paint(Term.dim, "  New session · \(accessLine)"))
                }
            } else if let number = Int(rest), number >= 1, number <= mine.count {
                if let id = mine[number - 1].background, let run = runs.first(where: { $0.task.id == id }), run.status.active {
                    throw MasonError("That background run is still working. /bg open shows what it has done; continue it when it is done.")
                }
                guard let opened = try store.open(mine[number - 1].id) else { throw MasonError(store.unreadableWords ?? "That session is gone.") }
                session = opened
                Term.line("  Resumed " + Term.paint(Term.bold, session.title) + Term.paint(Term.dim, "  ·  \(accessLine)"))
            } else {
                Term.line()
                for (index, item) in mine.enumerated() {
                    Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(item.id == session.id ? Term.paint(Term.bold, Term.clip(item.title, 60)) : Term.clip(item.title, 60))" + Term.paint(Term.dim, "  ·  \(item.state)" + (item.id == session.id ? "  ← current" : item.background == nil && store.elsewhere(item.id) ? "  ·  open in another mason" : "")))
                }
                Term.line(Term.paint(Term.dim, "  Continue one with /resume NUMBER; delete one with /sessions delete NUMBER."))
                if let words = store.unreadableWords { Term.line(Term.paint(Term.yellow, "  " + words)) }
            }
        case "/continue":
            // A request paused at its step or time limit goes on with a fresh budget (harness-speed.md §8).
            if Agent.continuable(session) { await send("/continue") }
            else { Term.line(Term.paint(Term.dim, "  Nothing to continue: the last request was not paused at its step or time limit.")) }
        case "/steps":
            // No step limit by default; Esc stops a request (harness-like-codex-claude.md §1).
            if rest.isEmpty {
                Term.line(Term.paint(Term.dim, "  " + Agent.stepLimitWords(maxSteps ?? Agent.savedStepLimit()) + ". /steps N sets one (\(Agent.stepRange.lowerBound) to \(Agent.stepRange.upperBound)); /steps off removes it. With a limit, /continue goes on after it."))
            } else if rest.lowercased() == "off" {
                Agent.saveStepLimit(nil); maxSteps = nil
                Term.line(Term.paint(Term.dim, "  " + Agent.stepLimitWords(nil) + "."))
            } else if let number = Int(rest), Agent.stepRange.contains(number) {
                Agent.saveStepLimit(number); maxSteps = nil
                Term.line(Term.paint(Term.dim, "  " + Agent.stepLimitWords(number) + ". Requests now pause after \(number) steps."))
            } else { Term.line(Term.paint(Term.yellow, "  Give a number from \(Agent.stepRange.lowerBound) to \(Agent.stepRange.upperBound), or off.")) }
        case "/time":
            // No time limit by default; time waiting for you never counts (agent-loop.md §8).
            if rest.isEmpty {
                Term.line(Term.paint(Term.dim, "  " + Agent.timeLimitWords(Agent.savedTimeLimit()) + ". /time MINUTES sets one (\(Agent.timeRange.lowerBound) to \(Agent.timeRange.upperBound)); /time off removes it. Time waiting for you never counts."))
            } else if rest.lowercased() == "off" {
                Agent.saveTimeLimit(minutes: nil)
                Term.line(Term.paint(Term.dim, "  No time limit."))
            } else if let minutes = Int(rest), Agent.timeRange.contains(minutes) {
                Agent.saveTimeLimit(minutes: minutes)
                Term.line(Term.paint(Term.dim, "  " + Agent.timeLimitWords(Agent.savedTimeLimit()) + ", not counting time waiting for you."))
            } else { Term.line(Term.paint(Term.yellow, "  Give minutes from \(Agent.timeRange.lowerBound) to \(Agent.timeRange.upperBound), or off.")) }
        case "/ask":
            // Plan: the old /ask.
            setLevel(.plan)
            Term.line(Term.paint(Term.dim, "  " + AccessLevel.plan.name + ": " + AccessLevel.plan.detail))
        case "/build":
            // Leaves Plan for the level the session had, or Ask before changes.
            session.askOnly = false
            if session.permission == .readOnly { session.permission = .reviewEdits }
            try store.save(session); Term.line(Term.paint(Term.dim, "  " + modeName + ": " + Access.level(session).detail))
        case "/permission", "/permissions":
            // The older words for the access levels; /access plan|ask|edits|auto is the same.
            let choices: [String: AccessLevel] = ["read": .plan, "read-only": .plan, "review": .ask, "edits": .edits, "auto": .auto, "full": .full]
            guard !rest.isEmpty else { Term.line("  " + modeName + Term.paint(Term.dim, "  ·  /access plan | ask | edits | auto | full")); break }
            guard let level = choices[rest.lowercased()] ?? AccessLevel.named(rest) else { throw MasonError("Use /access plan, ask, edits, auto or full.") }
            if level == .full, !confirmsFullAccess() { break }
            setLevel(level)
            Term.line(Term.paint(Term.dim, "  " + level.name + ": " + level.detail))
            if level == .auto, !Shell.sandboxAvailable { Term.line(Term.paint(Term.yellow, "  " + Access.advancedNoteNoSandbox)) }
        case "/status": status()
        case "/changes" where ["ask", "review", "keep"].contains(rest.lowercased()):
            // The "Review changes when done" switch (docs/design/access.md); the old word ask sets Ask before changes.
            ChangesMode.apply(ChangesMode(rawValue: rest.lowercased()) ?? .review, to: &session)
            try store.save(session)
            if rest.lowercased() == "ask" { Term.line(Term.paint(Term.dim, "  " + modeName + ": " + Access.level(session).detail)) }
            else { Term.line(Term.paint(Term.dim, "  " + ChangesMode.switchTitle + ": " + (session.reviewsWhenDone(ChangesDefaults.load(home: home)) ? "on. " + ChangesMode.switchOnDetail : "off. " + ChangesMode.switchOffDetail))) }
        case "/changes" where rest.lowercased().hasPrefix("commit"):
            let word = rest.lowercased().split(separator: " ").dropFirst().first.map(String.init) ?? ""
            guard ["on", "off"].contains(word) else { throw MasonError("Use /changes commit on or /changes commit off.") }
            session.commitAfterRun = word == "on" ? true : nil
            try store.save(session)
            Term.line(Term.paint(Term.dim, word == "on" ? "  Also commit after each run: on. Each run's changes are committed when it ends." : "  Also commit after each run: off."))
        case "/changes" where rest.isEmpty:
            Term.line("  " + ChangesMode.switchTitle + ": " + Term.paint(Term.bold, session.reviewsWhenDone(ChangesDefaults.load(home: home)) ? "on" : "off") + Term.paint(Term.dim, "  ·  " + ChangesMode.commitTitle.lowercased() + " " + (session.commitAfterRun == true ? "on" : "off")))
            Term.line(Term.paint(Term.dim, "  /changes review | keep  ·  /changes commit on | off  ·  /diff shows the changes"))
            showKeeping()
        case "/diff", "/changes": diff(rest)
        case "/files": try files(rest)
        case "/keep":
            // Keep(file) / KeepAll(): the change is decided; nothing on disk changes.
            let outcome = rest.isEmpty || rest.lowercased() == "all" ? try Keeping.keepAll(&session, store: store) : try Keeping.keep(&session, path: try changedPath(rest), store: store)
            Term.line(Term.paint(Term.green, "  ✓ ") + outcome.message)
        case "/undo" where !rest.isEmpty && rest.lowercased() != "run":
            // Undo(file), Undo all, or UndoPart(file, part) with a part number from /diff.
            let words = rest.split(separator: " ").map(String.init)
            let outcome: Keeping.Outcome
            if rest.lowercased() == "all" { outcome = try Keeping.undoAll(&session, store: store) }
            else if words.count >= 2, let number = Int(words[words.count - 1]) {
                let path = try changedPath(words.dropLast().joined(separator: " "))
                guard let file = Keeping.files(session, workspace: workspace).first(where: { $0.path == path }), !file.opaque else { throw MasonError("\(path) has no parts to undo. Use /undo \(path).") }
                let parts = Keeping.hunks(before: file.before, current: file.current ?? "")
                guard number >= 1, number <= parts.count else { throw MasonError("\(path) has \(parts.count) part\(parts.count == 1 ? "" : "s"). /diff \(path) numbers them.") }
                outcome = try Keeping.undoPart(&session, path: path, hunk: parts[number - 1], store: store)
            } else { outcome = try Keeping.undo(&session, path: try changedPath(rest), store: store) }
            Term.line((outcome.conflicts.isEmpty ? Term.paint(Term.green, "  ✓ ") : Term.paint(Term.yellow, "  · ")) + outcome.message)
        case "/undo", "/redo":
            guard let result = try Agent.undoLatest(&session, store: store, redo: name == "/redo") else { Term.line(Term.paint(Term.dim, name == "/undo" ? "  Nothing to undo in this session." : "  Nothing to redo.")); break }
            let count = result.restored.count, verb = name == "/undo" ? "put back" : "reapplied"
            var said = Term.paint(Term.green, "  ✓ \(count) \(count == 1 ? "file" : "files") \(verb)")
            if !result.skipped.isEmpty { said += Term.paint(Term.yellow, "  ·  changed since, left alone: " + result.skipped.joined(separator: ", ")) }
            if !result.left.isEmpty { said += Term.paint(Term.yellow, "  ·  could not be put back: " + NotPutBack.list(result.left)) }
            Term.line(said)
        case "/rules":
            var rules = ApprovalRules(workspace: session.workspace)
            if rest.lowercased().hasPrefix("revoke"), let number = Int(rest.dropFirst(6).trimmingCharacters(in: .whitespaces)), number >= 1, number <= rules.rules.count {
                let removed = rules.rules[number - 1]; try rules.remove(at: number - 1)
                Term.line(Term.paint(Term.dim, "  Revoked: \(removed.tool.replacingOccurrences(of: "_", with: " ")) · \(removed.prefix)"))
            } else if rules.rules.isEmpty { Term.line(Term.paint(Term.dim, "  No saved rules. Choose \"a\" on an approval to save one for this project.")) }
            else {
                for (index, rule) in rules.rules.enumerated() { Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(rule.deny == true ? Term.paint(Term.red, "deny ") : Term.paint(Term.green, "allow"))  \(rule.tool.replacingOccurrences(of: "_", with: " "))  \(Term.paint(Term.cyan, rule.prefix))") }
                Term.line(Term.paint(Term.dim, "  Remove one with /rules revoke NUMBER. Rules never widen the sandbox."))
            }
        case "/compact" where rest.lowercased() == "auto" || rest.lowercased().hasPrefix("auto "):
            let said = try Compaction.autoText(String(rest.dropFirst(4)).trimmingCharacters(in: .whitespaces), current: session.compactsAutomatically)
            if said.on != session.compactsAutomatically { session.automaticCompaction = said.on; try store.save(session) }
            Term.line("  " + said.text)
        case "/compact":
            guard session.messages.count > 2 else { Term.line(Term.paint(Term.dim, "  There is nothing to compact yet.")); break }
            guard await resolveModel() else { break }
            guard let endpoint, let model = try? OpenAIClient(endpoint) else { throw MasonError("Compaction needs a running model. /models lists the ones on this computer.") }
            Term.line(Term.paint(Term.dim, "  Compacting the conversation… the original messages are kept."))
            let before = session.messages.count
            var working = session
            guard try await Compaction.compact(&working, model: model, keep: 0) else { Term.line(Term.paint(Term.dim, "  There is nothing to compact yet.")); break }
            session = working; try store.save(session)
            Term.line(Term.paint(Term.green, "  ✓ \(before - 1) messages replaced by a summary") + Term.paint(Term.dim, "  ·  it travels with your next request"))
        case "/thinking", "/reasoning": try await thinkingCommand(rest)
        case "/agent" where makesNew, "/agents" where makesNew, "/commands" where makesNew:
            let words = rest.split(separator: " ").map(String.init)
            guard words.count == 2 else { throw MasonError("Use \(name == "/commands" ? "/commands" : "/agent") new NAME.") }
            let file = try Customization.create(words[1], command: name == "/commands", workspace: workspace)
            Term.line("  Made " + file.path)
            openInEditor(file.path)
        case "/agent", "/agents":
            let agents = Customization.agents(home: home, workspace: session.workspace)
            if rest.isEmpty {
                if agents.isEmpty { Term.line(Term.paint(Term.dim, "  No custom agents. Add a Markdown file to .mason/agents (or .claude/agents) in this project.")); break }
                Term.line()
                for agent in agents {
                    let current = agent.name.lowercased() == session.agent?.lowercased()
                    Term.line("  \(Term.paint(current ? Term.bold : Term.accent, agent.name.padding(toLength: 20, withPad: " ", startingAt: 0))) \(Term.paint(Term.dim, Term.clip(agent.description, max(20, Term.width - 40))))" + (current ? Term.paint(Term.dim, "  ← current") : ""))
                }
                Term.line(Term.paint(Term.dim, "  Use one with /agent NAME · /agent none goes back to the default."))
            } else if ["none", "default", "off"].contains(rest.lowercased()) {
                session.agent = nil; try store.save(session); Term.line(Term.paint(Term.dim, "  Default agent."))
            } else {
                guard let agent = agents.first(where: { $0.name.lowercased() == rest.lowercased() }) else { throw MasonError("No agent named \(rest). /agent lists them.") }
                session.agent = agent.name; try store.save(session)
                Term.line("  Agent: " + Term.paint(Term.bold, agent.name) + Term.paint(Term.dim, "  ·  \(agent.source)"))
            }
        case "/commands":
            let commands = Customization.commands(home: home, workspace: session.workspace)
            if commands.isEmpty { Term.line(Term.paint(Term.dim, "  No custom commands. Add a Markdown file to .mason/commands (or .claude/commands) in this project.")); break }
            Term.line()
            for command in commands { Term.line("  \(Term.paint(Term.accent, ("/" + command.name).padding(toLength: 22, withPad: " ", startingAt: 0))) \(Term.paint(Term.dim, Term.clip(command.description, max(20, Term.width - 30))))") }
            Term.line(Term.paint(Term.dim, "  Run one by typing it, with any arguments after the name."))
        case "/queue":
            let waiting = session.pendingInput ?? []
            if waiting.isEmpty { Term.line(Term.paint(Term.dim, "  Nothing is queued. While Mason works, type a message and press Enter to queue it, or start it with ! to steer.")) }
            else { await send("/queue") }
        case "/schedule", "/schedules":
            if rest.lowercased().hasPrefix("run ") {
                let name = rest.dropFirst(4).trimmingCharacters(in: .whitespaces)
                guard let found = try Schedules.read(home: home).first(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("No schedule named \(name). /schedule lists them.") }
                let (task, outcome) = await Schedules.run(found, home: home, program: ScriptOperations.ownProgram)
                Term.line("  " + (outcome ?? "") + (task == nil ? "" : Term.paint(Term.dim, "  ·  /bg follows it")))
            } else {
                for line in try Schedules.command(rest, home: home, workspace: workspace.root.path, endpoint: endpoint).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            }
        case "/experiment", "/experiments":
            for line in try await Experiments.command(rest, workspace: workspace).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/bundle", "/bundles":
            for line in try Bundles.command(rest).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/skills":
            let said = try Skills.command(rest, workspace: workspace, home: home)
            for line in said.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            if rest.lowercased().hasPrefix("new "), said.hasPrefix("Made ") { openInEditor(String(said.dropFirst(5))) }
        case "/skill":
            let words = rest.split(separator: " ", maxSplits: 1).map(String.init)
            guard let name = words.first else { throw MasonError("Use /skill NAME [request]. /skills lists them.") }
            var request = words.count > 1 ? words[1].trimmingCharacters(in: .whitespaces) : ""
            _ = try Skills.request(name, request: "", workspace: workspace, home: home)
            if request.isEmpty {
                guard Term.interactive else { throw MasonError("Use /skill NAME REQUEST.") }
                Term.write("  What should Mason do with the skill \(name)? › ")
                request = readLine()?.trimmingCharacters(in: .whitespaces) ?? ""
                guard !request.isEmpty else { break }
            }
            await send(try Skills.request(name, request: request, workspace: workspace, home: home))
        case "/access":
            if case .level(.full) = Access.parse(rest), !confirmsFullAccess() { break }
            let said = Access.command(rest, session: &session, home: home)
            if ours { try store.save(session) }
            for line in said.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            if case .level(.auto) = Access.parse(rest), !Shell.sandboxAvailable { Term.line(Term.paint(Term.yellow, "  " + Access.advancedNoteNoSandbox)) }
        case "/tools":
            // "/tools add KIND" runs the existing command for that kind.
            if case .add(let command, let more) = ToolRows.parse(rest) { return try await self.command(command + " " + more) }
            for line in try ToolRows.command(rest, session: session, workspace: workspace, home: home).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            // Computer use and page checks by looking need a model that reads images.
            if case .set(let name, true) = ToolRows.parse(rest), ["browser", "computer", "browser preview", "computer use"].contains(name.lowercased()) { await adviseImages() }
        case "/update":
            // /update install shows its download as one line that keeps changing.
            let said = await UpdateCheck.command(rest, home: home, executable: Bundle.main.executableURL) { step in
                if Term.tty { Term.redrawLine("  " + Term.paint(Term.dim, step)) } else { Term.line("  " + step) }
            }
            if Term.tty, rest.trimmingCharacters(in: .whitespaces).lowercased() == "install" { Term.finishLine("") }
            for line in said.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/languages", "/language":
            if rest.hasPrefix("install") { Term.line("  Installing. This can take a few minutes.") }
            for line in try await LanguageServers.command(rest, workspace: workspace).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/notes", "/note":
            let arguments = ProjectNotes.arguments(name, rest)
            if arguments.isEmpty { listNotes(); break }
            if arguments.lowercased() == "clear" {
                let count = ProjectNotes.load(home: home, workspace: workspace.root.path).count
                if count == 0 { Term.line(Term.paint(Term.dim, "  This project has no notes.")); break }
                guard Term.interactive else { Term.line("  Clear all \(count) notes? Not confirmed: there is no terminal to ask."); break }
                Term.write("  Clear all \(count) notes? [y/N] ")
                let answer = readLine()?.trimmingCharacters(in: .whitespaces).lowercased() ?? ""
                guard answer == "y" || answer == "yes" else { Term.line(Term.paint(Term.dim, "  Kept.")); break }
            }
            for line in try ProjectNotes.command(arguments, workspace: workspace, home: home).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/generation":
            let defaults = rest.isEmpty ? await Generation.defaults(for: endpoint, path: server?.modelPath) : Generation.Defaults()
            for line in try Generation.command(rest, endpoint: endpoint, defaults: defaults).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/policy":
            for line in try Policies.command(rest, workspace: workspace).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/search":
            try await searchCommand(rest)
        case "/network":
            for line in try NetworkSettings.sessionCommand(rest, session: &session).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            if ours { try store.save(session) }
        case "/sandbox":
            for line in try SandboxSettings.command(rest, workspace: session.listedProject, home: home).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/roles", "/role": Term.line("  " + ModelsWords.oneModel)
        case "/task", "/tasks":
            if rest.split(separator: " ").first?.lowercased() == "start" {
                guard CLI.enter(workspace.root.path, home: home), await resolveModel() else { break }
            }
            for line in try await BackgroundTasks.taskCommand(rest, workspace: workspace, endpoint: endpoint, permission: backgroundPermission, program: ScriptOperations.ownProgram, home: home).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/bg":
            try await background(rest)
        case "/deliver":
            let said = try await Delivery.command(rest, workspace: workspace)
            for line in said.text.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            if let request = said.request { await send(request) }
        case "/design": try await design(rest)
        case "/comment", "/comments":
            if rest.lowercased() == "send" {
                if (session.comments ?? []).isEmpty { Term.line(Term.paint(Term.dim, "  No comments are waiting.")) } else { await send(" ") }
            } else {
                for line in try Review.command(rest, workspace: workspace, session: &session).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
                if ours { try store.save(session) }
            }
        case "/milestone", "/milestones":
            // A check can run a workflow, so it shows progress and can be stopped.
            var changed = session
            let text: String
            if rest.lowercased().hasPrefix("check") {
                let before = session, folder = workspace, data = home
                let outcome: (String, Session) = try await busy("Checking the milestone") { _ in
                    var copy = before
                    let said = try await Milestones.command(rest, workspace: folder, session: &copy, home: data)
                    return (said, copy)
                }
                text = outcome.0; changed = outcome.1
            } else {
                text = try await Milestones.command(rest, workspace: workspace, session: &changed, home: home)
            }
            session = changed
            for line in text.split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
            if ours { try store.save(session) }
        case "/review":
            guard await resolveModel() else { break }
            guard let endpoint, let model = try? OpenAIClient(endpoint) else { throw MasonError("No model is running. /models lists the ones on this computer.") }
            let current = session, folder = workspace
            let found = try await busy("Reviewing what this session changed") { _ in try await Review.findings(current, workspace: folder, model: model) }
            session.comments = Array(((session.comments ?? []) + found.comments).prefix(Review.limit))
            if session.comments?.isEmpty == true { session.comments = nil }
            try store.save(session)
            for line in Review.summary(found).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/rewind":
            try rewind(rest)
        case "/fork":
            let words = rest.split(separator: " ").map(String.init)
            guard let number = words.first.flatMap({ Int($0) }) else {
                for (index, turn) in session.turns.enumerated() { Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.clip(turn.request.replacingOccurrences(of: "\n", with: " "), max(20, Term.width - 8)))") }
                for line in SessionTransfer.help.split(separator: "\n") { Term.line(Term.paint(Term.dim, "  " + line)) }
                break
            }
            let made = try SessionTransfer.fork(&session, store: store, turn: number - 1, restoreFiles: words.dropFirst().first?.lowercased() == "files")
            session = made.session
            Term.line("  " + session.detail)
            Term.line(Term.paint(Term.dim, "  The request was: ") + made.request)
        case "/export":
            guard let (name, sanitized) = SessionTransfer.exportWords(rest) else { throw MasonError("Use /export FILE, or /export FILE sanitized.") }
            let file = URL(fileURLWithPath: (name as NSString).expandingTildeInPath, relativeTo: URL(fileURLWithPath: FileManager.default.currentDirectoryPath)).standardizedFileURL
            try SessionTransfer.export(session, sanitize: sanitized).write(to: file, options: .atomic)
            Term.line("  Saved \(sanitized ? "a sanitized copy of " : "")this session to \(file.path)")
            Term.line(Term.paint(Term.dim, "  " + (sanitized ? SanitizedCopy.sanitized : SanitizedCopy.whole)))
        case "/import":
            guard !rest.isEmpty else { throw MasonError("Use /import FILE.") }
            let file = URL(fileURLWithPath: (rest as NSString).expandingTildeInPath, relativeTo: URL(fileURLWithPath: FileManager.default.currentDirectoryPath))
            guard let data = try? Data(contentsOf: file) else { throw MasonError("\(file.path) could not be read.") }
            session = try SessionTransfer.importSession(data, store: store, workspace: workspace.root.path)
            Term.line("  " + session.detail + Term.paint(Term.dim, "  ·  \(session.turns.count) requests"))
        case "/window", "/windows":
            Term.line("  Use /computer.")
        case "/computer":
            for line in try ComputerCommand.run(rest, home: home, session: session.id).split(separator: "\n", omittingEmptySubsequences: false) { Term.line("  " + line) }
        case "/mcp": try await mcp(rest)
        case "/model": try await chooseModel(rest)
        case "/models": try await models(rest)
        case "/discover": try await discoverCommand(rest)
        default:
            // A custom command from the project or the data folder runs as a request.
            if Customization.expand(Customization.commands(home: home, workspace: session.workspace), input) != nil { await send(input) }
            else { Term.line(Term.paint(Term.yellow, "  Unknown command \(name).") + Term.paint(Term.dim, " /help lists them; /commands lists your own.")) }
        }
        return true
    }

    /// /rewind (docs/design/steps-and-rewind.md §5): a list of your messages; arrow keys pick, Enter rewinds files and
    /// conversation, f files only, c conversation only, Esc cancels. Not on a terminal: /rewind N [files|conversation|both].
    /// The request goes back on the prompt line.
    func rewind(_ rest: String) throws {
        guard !session.turns.isEmpty else { Term.line(Term.paint(Term.dim, "  Nothing to rewind in this session.")); return }
        let words = rest.split(separator: " ").map(String.init)
        var number = words.first.flatMap { Int($0) }
        var choice = RewindChoice.parse(words.dropFirst().first ?? "")
        if words.first != nil, number == nil { throw MasonError("Use /rewind, or /rewind NUMBER [files|conversation|both].") }
        if number != nil, choice == nil { throw MasonError("Rewind files, conversation or both.") }
        let rows = Rewind.list(session, width: Term.width)
        if number == nil {
            let width = String(rows.count).count
            let requestWidth = max(10, min(rows.map(\.request.count).max() ?? 10, Term.width - 22))
            func text(_ row: (number: Int, request: String, files: String), _ chosen: Bool) -> String {
                let request = row.request.padding(toLength: requestWidth, withPad: " ", startingAt: 0)
                let line = (chosen ? "› " : "  ") + String(row.number).leftPad(width) + "  " + request + "  " + row.files
                return chosen ? Term.paint(Term.selected, line) : line
            }
            guard Term.interactive else {
                for row in rows { Term.line("  " + text(row, false)) }
                Term.line(Term.paint(Term.dim, "  /rewind NUMBER [files|conversation|both]"))
                return
            }
            var at = rows.count - 1
            for (index, row) in rows.enumerated() { Term.line("  " + text(row, index == at)) }
            Term.line(Term.paint(Term.dim, "  Enter: files and conversation · f: files · c: conversation"))
            Term.raw(true)
            defer { Term.raw(false) }
            loop: while true {
                let key = Term.readKey()
                switch key {
                case .up, .down:
                    let before = at
                    at = key == .up ? max(0, at - 1) : min(rows.count - 1, at + 1)
                    Term.rewrite(up: rows.count - before + 1, "  " + text(rows[before], false))
                    Term.rewrite(up: rows.count - at + 1, "  " + text(rows[at], true))
                case .enter: choice = .both; break loop
                case .character(let typed) where "fFcCbB".contains(typed): choice = RewindChoice.parse(String(typed)); break loop
                case .escape, .interrupt: Term.raw(false); Term.line(Term.paint(Term.dim, "  Not rewound.")); return
                default: continue
                }
            }
            number = rows[at].number
        }
        guard let number, let choice, let plan = Rewind.plan(session, turn: number - 1) else { throw MasonError("Give the number of one of your messages (1–\(rows.count)).") }
        let result = try Rewind.apply(&session, turn: plan.turn, choice: choice, store: store)
        Term.line(Term.paint(Term.green, "  ✓ ") + Rewind.summary(result, choice: choice))
        // The request goes back on the prompt line, ready to change and send again.
        if choice != .files { typeAhead = result.request.replacingOccurrences(of: "\n", with: " ") }
    }

    /// /search, with the test search shown as a busy line that Esc cancels.
    func searchCommand(_ rest: String) async throws {
        try await SearchCLI.run(rest, home: home) { label, work in try await self.busy(label) { _ in await work() } }
    }

    func help() {
        let rows: [(String, String)] = [
            ("/new [request]", "Start a separate session, optionally with its first request"),
            ("/resume [number]", "List this folder's sessions, or continue one"),
            ("/sessions delete NUMBER", "Delete a session from this folder, after you confirm"),
            ("/access", "What Mason may do in this session: the level, internet and the command shell"),
            ("/access plan|ask|edits|auto", "Plan, Ask before changes, Edit files, or Auto in the sandbox (look still means plan)"),
            ("/access full", "Full access: any command and any site without asking (warns once on this computer)"),
            ("/access ask-commands", "Ask before commands again after \"Yes, all commands this session\""),
            ("/access internet off|web|all", "Internet: off, web tools ask, or web tools and commands both ask"),
            ("/diff [path]", "Show what this session changed"),
            ("/files [text]", "The project's files as a tree, or the ones matching text; @path in a request attaches one"),
            ("/files show PATH|N [line]", "Print a file with line numbers"),
            ("/undo · /redo", "Put back, or reapply, everything the latest request changed"),
            ("/rewind [N] [files|conversation|both]", "Go back to before one of your messages (Esc Esc then Enter on an empty prompt)"),
            ("/changes review|keep", "Review changes when done (on), or keep them automatically (off)"),
            ("/changes commit on|off", "Also commit after each run"),
            ("/keep FILE|all", "Keep a changed file, or every file still to decide. Nothing is final until you commit"),
            ("/undo FILE [PART] · /undo all", "Put one file back as it was before this session, one part of it (numbered by /diff), or every file"),
            ("/compact", "Replace the conversation so far with a summary to free context"),
            ("/compact auto on|off", "Compact automatically when the context fills up, or never"),
            ("/queue", "Run the messages you queued, after a stop or a failure"),
            ("/continue", "Go on with a request paused at its step or time limit, with a fresh budget"),
            ("/steps [N|off]", "A step limit for a request (1 to 500); none by default"),
            ("/time [MINUTES|off]", "A time limit for a request; none by default, and waiting for you never counts"),
            ("/thinking auto|off|low|medium|high", "How much the model thinks in this session; Auto thinks to plan and skips it on small steps. /reasoning does the same"),
            ("/agent [name|none]", "List your custom agents, or use one for this session"),
            ("/agent new NAME", "Make .mason/agents/NAME.md and open it"),
            ("/commands", "List your custom slash commands"),
            ("/commands new NAME", "Make .mason/commands/NAME.md and open it"),
            ("/comment PATH:LINE NOTE", "Pin a note to a line, sent with your next request (see /comment help)"),
            ("/design", "The frames in design/ with their sizes; " + DesignWords.helpRow.replacingOccurrences(of: "/design · ", with: "")),
            ("/milestone", "A saved plan: milestones, the files each covers and how each is checked"),
            ("/bundle", "Install a folder of skills and documentation for every project to use (see /bundle help)"),
            ("/skills", "Every skill: on, off or hidden, where it comes from and what it is for"),
            ("/skills show NAME", "Print a skill's path and its SKILL.md"),
            ("/skills new NAME [description]", "Make a skill in .mason/skills"),
            ("/skills on|off NAME", "Switch a skill on or off for this project"),
            ("/skill NAME [request]", "Run a request that follows a skill"),
            ("/tools", "What Mason can use in this project: built-in tools, skills and connectors"),
            ("/tools on|off NAME", "Switch a row on or off, by its short id or name"),
            ("/tools add [skill|connector|extension|language]", "Add a skill, a connector (MCP), an extension or language support"),
            ("/languages", "The languages in this project and the language server that checks each; install one (see /languages help)"),
            ("/notes", "Notes for this project. Mason reads every note, up to 12, with each request (see /notes help)"),
            ("/note TEXT", "Keep a note for this project, the same as /notes add TEXT"),
            ("/generation", "Temperature, top P and the like, kept for the model in use (see /generation help)"),
            ("/policy", "This project's limits: tools switched off, the workflows that may run, and whether its hooks run (see /policy help)"),
            ("/network", "Internet for commands in Auto and for web_fetch/web_search: ask before each host, or off"),
            ("/search", "Where web_search sends searches: DuckDuckGo, SearXNG, Brave Search or Tavily"),
            ("/search use duckduckgo|searxng ADDRESS|brave|tavily", "Choose the search provider; Brave and Tavily ask for the key without showing it"),
            ("/search test [query]", "Run one search with the chosen provider and say what it found"),
            ("/sandbox", "Folders outside the project this project's commands may write, hidden paths, passed variables, local servers (see /sandbox help)"),
            ("/bg REQUEST", "Run a request in the background, in its own copy of the project (a worktree); you review and apply its changes when it's done"),
            ("/bg", "The background runs of this project; allow, deny, open, apply, discard or stop one by its number (see /bg help)"),
            ("/task", "The same background runs by id, for scripts and habits (see /task help)"),
            ("/deliver", "Build one commit from the hunks you choose and open a draft pull request; bring CI results back (see /deliver help)"),
            ("/experiment", "Try something in a copy of the project in its own worktree, then apply the hunks you want (see /experiment help)"),
            ("/review changes", "Have the model read what this session changed and pin what it finds as comments"),
            ("/fork NUMBER [files]", "A new session from before an earlier request; \"files\" also puts the project back"),
            ("/export FILE [sanitized] · /import FILE", "Save this session as a file, or add an exported one to this project"),
            ("/computer [on|off]", "Let Mason use apps on this computer; lists the always-allowed and denied apps"),
            ("/computer forget|deny NAME", "Take an app off the lists, or never ask about it again"),
            ("/schedule", "List scheduled requests; add, switch, remove or run one (see /schedule help)"),
            ("/mcp", "List your MCP servers and the tools Mason may call"),
            ("/mcp add NAME URL|PROGRAM [ARGS]", "Register a server on this computer, then choose its tools"),
            ("/mcp add NAME --env X=VALUE PROGRAM", "Give the program an environment variable; ${X} is read when it starts"),
            ("/mcp allow NAME TOOL…|all", "Choose which of a server's tools Mason may call"),
            ("/mcp tools NAME · on|off|remove NAME", "See what a server offers; switch it on or off; remove it"),
            ("/rules [revoke NUMBER]", "Saved always-allow rules for this project"),
            ("/model [NUMBER|NAME]", "List the loaded and connected models, or use one"),
            ("/models", "The model in use, other loaded models and the files on this computer"),
            ("/models folders", "List folders or use add PATH, remove PATH, downloads PATH, common on|off"),
            ("/models library [--images] [--page N]", "Every file here: whether it reads images, the context that fits, its speed here and size"),
            ("/models picks [smallest] [--page N]", "Models ranked for this Mac"),
            ("/models connections", "Model servers running on this computer; /models connections add URL adds one"),
            ("/models list", "List the models on this computer and choose one to start"),
            ("/models info NUMBER · all", "What a model declares and its track record here; list companion files too"),
            ("/models setup NUMBER|NAME [16k] [cpu|gpu]", "Review settings before loading. Also on start: --kv f16|q8_0|q4_0, --gpu-layers N and --dry-run"),
            ("/models start NUMBER|NAME [SIZE] [cpu]", "Load a model and stop the one in use; without a size such as 16k or 1m, choose one in the picker"),
            ("/models start NUMBER|NAME --alongside", "Load a model and keep the others"),
            ("/models stop [NAME]", "Unload the model in use, or the named one"),
            ("/models start FOLDER", "Serve a folder of Transformers weights through Python (PyTorch)"),
            ("/models check NUMBER|FOLDER · python [PATH]", "Check a Transformers folder; choose the Python that serves them"),
            ("/discover [TEXT]", "What is new and fits this computer, or a search in plain words: /discover reads images under 20 GB"),
            ("/discover N, get N [BUILD]", "Details of a result, or download it"),
            ("/models search TEXT", "Search Hugging Face for repositories"),
            ("/models download REPO [BUILD]", "List a repository's builds, or download one; Esc pauses it"),
            ("/models pause [NAME]", "List paused downloads; Esc pauses the one running"),
            ("/models resume [NAME]", "Continue a paused download from where it stopped"),
            ("/models cancel [NAME]", "Delete a paused download"),
            ("/models setup", "Suggest coding models that fit this Mac and download one"),
            ("/models runtime", "Install or update llama.cpp; /models runtime PATH uses your own"),
            ("/status", "Session, model, access level and storage"),
            ("/update [install|on|off]", "Check for a newer Mason release now, install it, or switch the daily check on or off"),
            ("/theme [name]", "List the theme families, or choose one (shared with Mason Agent)"),
            ("/theme light|dark|system", "Choose the light or dark mode, or follow the system (shared with Mason Agent)"),
            ("/exit", "Leave (Ctrl+C twice also works)"),
        ]
        Term.line()
        for (command, text) in rows { Term.line("  \(Term.paint(Term.accent, command.padding(toLength: max(36, command.count), withPad: " ", startingAt: 0))) \(Term.paint(Term.dim, text))") }
        Term.line()
        Term.line(Term.paint(Term.dim, "  While Mason works: Esc or Ctrl+C stops the run. Type a message and press Enter to queue it for afterwards,"))
        Term.line(Term.paint(Term.dim, "  or start it with ! to interrupt and steer. End a line with \\ to continue on the next line."))
    }

    /// MCP servers are registered in Mason's data folder, for every project, and can only do what is allowed here.
    func mcp(_ rest: String) async throws {
        let words = McpEnvironment.words(rest)
        var servers = try Mcp.all(home: home)
        func index(_ name: String?) throws -> Int {
            guard let name, let found = servers.firstIndex(where: { $0.name.lowercased() == name.lowercased() }) else { throw MasonError("No MCP server named \(name ?? "").  /mcp lists them.") }
            return found
        }
        func showOffered(_ server: McpServer) async {
            do {
                let offered = try await Mcp.discover(server)
                if offered.isEmpty { Term.line(Term.paint(Term.dim, "  \(server.name) offers no tools.")); return }
                for tool in offered {
                    let allowed = server.tools.contains(tool.name)
                    Term.line("    \(allowed ? Term.paint(Term.green, "✓") : Term.paint(Term.dim, "·")) \(Term.paint(allowed ? Term.bold : Term.reset, tool.name.padding(toLength: 22, withPad: " ", startingAt: 0))) \(Term.paint(Term.dim, Term.clip(tool.description, max(20, Term.width - 34))))")
                }
                Term.line(Term.paint(Term.dim, "  ✓ marks what Mason may call. Change it with /mcp allow \(server.name) TOOL… or /mcp allow \(server.name) all."))
            } catch { Term.line(Term.paint(Term.yellow, "  \(server.name) did not answer: ") + ((error as? MasonError)?.description ?? error.localizedDescription)) }
        }
        switch words.first?.lowercased() {
        case nil, "list":
            if servers.isEmpty {
                Term.line(Term.paint(Term.dim, "  No MCP servers. Add one with /mcp add NAME http://127.0.0.1:PORT/mcp, or /mcp add NAME [--env NAME=VALUE] PROGRAM [ARGS]."))
                return
            }
            Term.line()
            for server in servers {
                Term.line("  \(Term.paint(server.enabled ? Term.accent : Term.dim, server.name.padding(toLength: 16, withPad: " ", startingAt: 0))) \(Term.clip(server.transport, max(20, Term.width - 44)))" + Term.paint(Term.dim, (server.enabled ? "" : "  off") + (McpOAuth.signedIn(server, home: home) ? "  signed in" : "") + (server.timeoutSeconds.map { "  \(Int($0)) s limit" } ?? "")))
                Term.line(Term.paint(Term.dim, "    " + (server.tools.isEmpty ? "no tools allowed yet" : "may call: " + server.tools.joined(separator: ", "))))
                if let names = McpEnvironment.names(server) { Term.line(Term.paint(Term.dim, "    environment: " + names)) }
            }
            Term.line(Term.paint(Term.dim, "  Every call asks first unless a saved rule allows it. /mcp tools NAME shows what a server offers; /mcp login NAME signs in to one that asks."))
        case "add":
            let server = try McpEnvironment.typed(Array(words.dropFirst()))
            guard !servers.contains(where: { $0.name.lowercased() == server.name.lowercased() }) else { throw MasonError("An MCP server named \(server.name) is already registered.") }
            try Mcp.validate(server)
            servers.append(server); try Mcp.save(servers, home: home)
            Term.line("  Registered " + Term.paint(Term.bold, server.name) + Term.paint(Term.dim, "  ·  \(server.transport)  ·  no tools allowed yet"))
            await showOffered(server)
        case "tools":
            await showOffered(servers[try index(words.dropFirst().first)])
        case "allow":
            let at = try index(words.dropFirst().first)
            let wanted = Array(words.dropFirst(2))
            guard !wanted.isEmpty else { throw MasonError("Name the tools to allow, or use all (or none).") }
            if wanted == ["all"] { servers[at].tools = try await Mcp.discover(servers[at]).map(\.name) }
            else if wanted == ["none"] { servers[at].tools = [] }
            else {
                let offered = Set(try await Mcp.discover(servers[at]).map(\.name))
                if let unknown = wanted.first(where: { !offered.contains($0) }) { throw MasonError("\(servers[at].name) does not offer a tool named \(unknown).") }
                servers[at].tools = wanted
            }
            try Mcp.save(servers, home: home)
            Term.line("  \(servers[at].name) may call: " + (servers[at].tools.isEmpty ? Term.paint(Term.dim, "nothing") : servers[at].tools.joined(separator: ", ")))
        case "on", "off":
            let at = try index(words.dropFirst().first)
            servers[at].enabled = words[0].lowercased() == "on"
            try Mcp.save(servers, home: home)
            Term.line(Term.paint(Term.dim, "  \(servers[at].name) is \(servers[at].enabled ? "on" : "off")."))
        case "remove":
            let removed = servers.remove(at: try index(words.dropFirst().first))
            try Mcp.save(servers, home: home)
            Term.line(Term.paint(Term.dim, "  Removed \(removed.name)."))
        case "import":
            // The servers this project's .mcp.json lists, registered with no tools allowed yet.
            for line in try Mcp.importProject(workspace.root, home: home).components(separatedBy: "\n") { Term.line("  " + line) }
        case "login":
            let server = servers[try index(words.dropFirst().first)]
            Term.line(Term.paint(Term.dim, "  Signing in to \(server.name) in your browser…"))
            try await McpOAuth.login(server, home: home) { url in
                Term.line(Term.paint(Term.dim, "  If no browser opened, go to: ") + url.absoluteString)
                let opener = Process()
                opener.executableURL = URL(fileURLWithPath: FileManager.default.isExecutableFile(atPath: "/usr/bin/open") ? "/usr/bin/open" : "/usr/bin/xdg-open")
                opener.arguments = [url.absoluteString]
                try? opener.run()
            }
            Term.line("  Signed in to " + Term.paint(Term.bold, server.name) + ".")
        case "logout":
            let server = servers[try index(words.dropFirst().first)]
            McpOAuth.signOut(server, home: home)
            Term.line(Term.paint(Term.dim, "  Signed out of \(server.name)."))
        default:
            throw MasonError("Use /mcp, /mcp add, /mcp tools, /mcp allow, /mcp on, /mcp off, /mcp remove, /mcp import, /mcp login or /mcp logout.")
        }
    }

    func status() {
        func row(_ label: String, _ value: String) { Term.line("  \(Term.paint(Term.dim, label.padding(toLength: 12, withPad: " ", startingAt: 0))) \(value)") }
        Term.line()
        row("Project", workspace.root.path)
        row("Session", session.title + Term.paint(Term.dim, "  \(session.id.uuidString.prefix(8)) · \(session.state)"))
        row("Model", endpoint.map { endpointName + Term.paint(Term.dim, ($0.isRemote ? "  remote · " : "  ") + $0.url) } ?? Term.paint(Term.yellow, "none running"))
        row("Access", accessLine)
        row("Shell", Shell.path + (Shell.sandboxAvailable ? Term.paint(Term.dim, "  ·  sandbox available for Auto") : Term.paint(Term.yellow, "  ·  no sandbox: Auto refuses commands")))
        if let agent = session.agent { row("Agent", agent) }
        if let reasoning = session.reasoning { row("Reasoning", reasoning) }
        if let tokens = LiveStrip.shownTokens(session) { row("Context", "\(tokens) tokens in the last request") }
        if let compactions = session.compactions { row("Compacted", "\(compactions) time\(compactions == 1 ? "" : "s"); \(session.archived?.count ?? 0) messages archived") }
        row("Stored in", store.folder.path)
    }

    /// /files: the project as a tree; /files TEXT: numbered matches; /files show PATH|N [LINE]: a file with line numbers.
    func files(_ rest: String) throws {
        let listing = try workspace.files()
        let marks = FileMentions.marks(session)
        let words = rest.split(separator: " ").map(String.init)
        if words.first?.lowercased() == "show" {
            guard words.count >= 2 else { throw MasonError("Use /files show PATH or /files show N [LINE].") }
            var line = 1
            var named = Array(words.dropFirst())
            if named.count >= 2, let given = Int(named[named.count - 1]) { line = max(1, given); named.removeLast() }
            let target = named.joined(separator: " ")
            let path: String
            if let number = Int(target) {
                guard number >= 1, number <= fileMatches.count else {
                    throw MasonError(fileMatches.isEmpty ? "List files with /files TEXT first, then show one by its number." : "Choose a number from 1 to \(fileMatches.count).")
                }
                path = fileMatches[number - 1]
            } else {
                let cleaned = target.replacingOccurrences(of: "\\", with: "/").trimmingCharacters(in: CharacterSet(charactersIn: "\"@"))
                path = listing.paths.first { $0 == cleaned } ?? listing.paths.first { $0.lowercased() == cleaned.lowercased() } ?? cleaned
            }
            showFile(path, from: line)
            return
        }
        if !rest.isEmpty {
            fileMatches = FileMentions.suggest(rest, files: listing.paths, limit: 20)
            guard !fileMatches.isEmpty else { Term.line(Term.paint(Term.dim, "  No file matches \(rest).")); return }
            Term.line()
            for (index, path) in fileMatches.enumerated() {
                let mark = marks[path].map { Term.paint(Term.yellow, $0) + " " } ?? ""
                Term.line(String(index + 1).leftPad(3) + "  " + mark + Visible.line(path))
            }
            return
        }
        let rows = FileMentions.tree(listing.paths, marks: marks)
        Term.line()
        let count = listing.paths.count
        Term.line(Term.paint(Term.dim, "\(count)\(listing.truncated ? "+" : "") file\(count == 1 ? "" : "s") in \(workspace.root.lastPathComponent)"))
        for row in rows.prefix(200) {
            let indent = String(repeating: "  ", count: row.depth + 1)
            let name = Visible.line(row.name)
            if row.folder { Term.line(indent + Term.paint(Term.dim, name)) }
            else { Term.line(indent + (row.mark.isEmpty ? "" : Term.paint(Term.yellow, row.mark) + " ") + name) }
        }
        if rows.count > 200 { Term.line(Term.paint(Term.dim, "  … \(rows.count - 200) more. /files TEXT finds a file.")) }
    }

    /// 200 lines of a project file from a line on, numbered.
    func showFile(_ path: String, from start: Int) {
        let text: String
        do { text = try workspace.read(path) } catch {
            Term.line(Term.paint(Term.yellow, "  " + ((error as? MasonError)?.description ?? error.localizedDescription))); return
        }
        if text.contains("\u{0}") { Term.line(Term.paint(Term.yellow, "  \(path) is a binary file.")); return }
        var lines = text.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n")
        if lines.count > 1, lines.last == "" { lines.removeLast() }
        guard start <= lines.count else { Term.line(Term.paint(Term.dim, "  \(path) has \(lines.count) line\(lines.count == 1 ? "" : "s").")); return }
        let end = min(lines.count, start + 199)
        Term.line()
        Term.line("  " + Term.paint(Term.bold, path))
        for number in start...end {
            Term.line(Term.paint(Term.dim, String(number).leftPad(5)) + "  " + lines[number - 1].replacingOccurrences(of: "\t", with: "    "))
        }
        if end < lines.count { Term.line(Term.paint(Term.dim, "  … lines \(start)–\(end) of \(lines.count). /files show \(path) \(end + 1) for more.")) }
    }

    /// The changed file a /keep or /undo names: its path, or the one changed file whose path ends with the name.
    func changedPath(_ name: String) throws -> String {
        let files = Keeping.files(session, workspace: workspace).map(\.path)
        let wanted = name.trimmingCharacters(in: .whitespaces)
        if files.contains(wanted) { return wanted }
        let matching = files.filter { $0.hasSuffix("/" + wanted) || ($0 as NSString).lastPathComponent == wanted }
        guard matching.count == 1 else { throw MasonError(matching.isEmpty ? "This session did not change \(wanted). /changes lists what it changed." : "\(wanted) matches more than one changed file: " + matching.joined(separator: ", ")) }
        return matching[0]
    }

    /// The session's changed files with what you decided: kept, undone or still to decide.
    func showKeeping() {
        let files = Keeping.files(session, workspace: workspace)
        guard !files.isEmpty else { Term.line(Term.paint(Term.dim, "  This session has not changed any files.")); return }
        Term.line()
        for file in files {
            let mark = file.state == .kept ? Term.paint(Term.green, "✓") : file.state == .undone ? Term.paint(Term.red, "↺") : Term.paint(Term.dim, "•")
            let counts = file.state == .undone ? Term.paint(Term.dim, "undone") : file.state == .kept ? Term.paint(Term.dim, "kept") : Term.paint(Term.green, "+\(file.added)") + " " + Term.paint(Term.red, "−\(file.removed)")
            Term.line("  \(mark) \(Visible.line(file.path))  " + counts)
        }
        Term.line(Term.paint(Term.dim, "  " + Keeping.tally(files)))
    }

    func diff(_ filter: String) {
        var merged: [String: FileChange] = [:]; var order: [String] = []
        for turn in session.turns where !turn.undone {
            for change in turn.changes where filter.isEmpty || change.path.localizedCaseInsensitiveContains(filter) {
                if var existing = merged[change.path] { existing.after = change.after; existing.afterBlob = change.afterBlob; existing.afterMissing = change.afterMissing; merged[change.path] = existing } else { merged[change.path] = change; order.append(change.path) }
            }
        }
        guard !order.isEmpty else { Term.line(Term.paint(Term.dim, filter.isEmpty ? "  This session has not changed any files." : "  No changed file matches \(filter).")); return }
        var budget = 400
        for path in order {
            guard let change = merged[path] else { continue }
            if change.isOpaque {
                Term.line(); Term.line("  " + Term.paint(Term.bold, Visible.line(path)) + Term.paint(Term.dim, "  binary or large file, \(change.deleted ? "deleted" : change.created ? "created" : "changed")")); continue
            }
            let rows = Diff.lines(before: change.before, after: change.deleted ? "" : change.after)
            Term.line()
            Term.line("  " + Term.paint(Term.bold, Visible.line(path)) + "  " + Term.paint(Term.green, "+\(rows.filter { $0.kind == .added }.count)") + " " + Term.paint(Term.red, "−\(rows.filter { $0.kind == .removed }.count)") + (change.deleted ? Term.paint(Term.dim, "  deleted") : change.created ? Term.paint(Term.dim, "  new file") : "") + (change.byCommand == true ? Term.paint(Term.dim, "  by a command") : ""))
            // Two lines of context around each change, with gaps marked.
            var keep = [Bool](repeating: false, count: rows.count)
            for (index, row) in rows.enumerated() where row.kind != .same { for near in max(0, index - 2)...min(rows.count - 1, index + 2) { keep[near] = true } }
            var gap = false
            for (index, row) in rows.enumerated() where budget > 0 {
                if !keep[index] { gap = true; continue }
                if gap, index > 0 { Term.line(Term.paint(Term.dim, "       ⋯")) }
                gap = false; budget -= 1
                let text = Term.clip(row.text.replacingOccurrences(of: "\t", with: "    "), Term.width - 12)
                let number = Term.paint(Term.dim, String(row.number).leftPad(6) + " ")
                switch row.kind {
                case .added: Term.line(number + Term.paint(Term.green, "+ " + text))
                case .removed: Term.line(number + Term.paint(Term.red, "- " + text))
                case .same: Term.line(number + "  " + text)
                }
            }
            // The parts of the file as it is now, numbered for /undo FILE PART.
            if let file = Keeping.files(session, workspace: workspace).first(where: { $0.path == path }), file.state != .undone, let current = file.current {
                let parts = Keeping.hunks(before: file.before, current: current)
                if parts.count > 1 { Term.line(Term.paint(Term.dim, "  parts: " + parts.map { "\($0.index + 1) \($0.label)" }.joined(separator: "  ·  ") + "  ·  /undo \(path) PART")) }
            }
            if budget <= 0 { Term.line(Term.paint(Term.dim, "  … more changes not shown. Use /diff PATH for one file.")); return }
        }
    }

    // MARK: models

    /// /models runtime: install the newest llama.cpp (and offer to reload a running model on it); /models runtime PATH
    /// uses your own llama-server; /models runtime mason goes back to Mason's.
    func runtimeCommand(_ argument: String) async throws {
        if ["mason", "default"].contains(argument.lowercased()) {
            try LlamaRuntime.choose(nil)
            Term.line(Term.paint(Term.green, "  ✓ ") + "Using Mason's llama.cpp" + Term.paint(Term.dim, "  " + (LlamaRuntime.find() ?? "not installed yet · /models runtime installs it")))
            return
        }
        if !argument.isEmpty {
            try LlamaRuntime.choose(argument)
            Term.line(Term.paint(Term.green, "  ✓ ") + "Using your llama-server" + Term.paint(Term.dim, "  \(LlamaRuntime.find() ?? argument) · /models runtime mason goes back to Mason's"))
            return
        }
        let before = server
        let oldRuntime = LlamaRuntime.find()
        guard let path = try await installRuntime(force: true) else { return }
        Term.line(Term.paint(Term.green, "  ✓ llama.cpp is ready") + Term.paint(Term.dim, "  " + path))
        if Preferences.load().llamaServer != nil { Term.line(Term.paint(Term.dim, "  Your chosen llama-server stays in use. /models runtime mason switches to this build.")); return }
        // A model running on the old build is reloaded only when asked; the old build stays until the new one has served a reply.
        guard path != oldRuntime, let running = before, running.isRunning, !running.model.transformers, let tag = LlamaRuntime.build(at: path) else { return }
        guard confirm(RuntimeCheck.reloadQuestion(running.model.name, tag: tag)) else { Term.line(Term.paint(Term.dim, "  \(running.model.name) keeps running on the old build until you start it again.")); return }
        if try await start(running.model, context: running.context, cpuOnly: running.cpuOnly, cache: running.cache) == false, let oldRuntime {
            Term.line(Term.paint(Term.dim, "  The old build is still installed. /models runtime \(oldRuntime) uses it."))
        }
    }

    /// /model: the models this session loaded, then the ones other servers on this computer serve.
    func chooseModel(_ rest: String) async throws {
        loaded.dropStopped()
        let answering = try await busy("Looking for running model servers") { _ in await LocalServers.detect() }
        let own = loaded.servers.map { (name: $0.model.name, place: "loaded · " + ModelMemory.label($0.context), endpoint: $0.endpoint) }
        let others = answering.filter { item in !own.contains { $0.endpoint == item.endpoint } }.map { (name: $0.endpoint.model, place: $0.name + " · " + $0.endpoint.url, endpoint: $0.endpoint) }
        let models = own + others
        guard !models.isEmpty else {
            Term.line(Term.paint(Term.dim, "  No model is running on this Mac. /models lists the models here and starts one."))
            return
        }
        if !rest.isEmpty {
            let index = try pickModel(rest, names: models.map(\.name)), chosen = models[index]
            if index < own.count { use(chosen.endpoint, name: chosen.name) }
            else { use(chosen.endpoint, name: chosen.name + " (\(chosen.place.components(separatedBy: " · ")[0]))", pinned: true) }
            Term.line("  Model: " + Term.paint(Term.bold, endpointName)); return
        }
        Term.line()
        for (index, item) in models.enumerated() {
            let inUse = item.endpoint == endpoint
            Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.paint(Term.green, "●")) \(inUse ? Term.paint(Term.bold, item.name) : item.name)" + Term.paint(Term.dim, "  \(item.place)" + (inUse ? "  ← in use" : "")))
        }
        Term.line(Term.paint(Term.dim, "  Choose with /model NUMBER or NAME."))
    }

    func models(_ rest: String) async throws {
        let parts = rest.split(separator: " ", maxSplits: 1).map(String.init)
        let verb = parts.first?.lowercased() ?? ""
        var argument = parts.count > 1 ? parts[1].trimmingCharacters(in: .whitespaces) : ""
        var page = 1, images = false
        if ["library", "picks"].contains(verb) {
            let words = argument.split(separator: " ")
            if let flag = words.firstIndex(of: "--page") {
                guard flag + 2 == words.count, let number = Int(words[flag + 1]), number > 0 else {
                    throw MasonError("Use --page NUMBER after the filter.")
                }
                page = number
                argument = words[..<flag].joined(separator: " ")
            }
            if verb == "library" {
                let rest = argument.split(separator: " ").map(String.init)
                images = rest.contains("--images")
                guard rest.allSatisfy({ $0 == "--images" }) else { throw MasonError("Use /models library [--images] [--page NUMBER].") }
            }
            if verb == "picks", !["", "smallest"].contains(argument) { throw MasonError("Use /models picks [smallest] [--page NUMBER].") }
        }
        switch verb {
        case "":
            try await modelsSummary()
            try await modelsLibrary(images: false, page: 1)
            modelsFoot()
        case "list": try await listModels()
        case "all": try await listModels(companions: true)
        case "folders":
            let fields = argument.split(separator: " ", maxSplits: 1)
            if let action = fields.first {
                let value = fields.count == 2 ? String(fields[1]).trimmingCharacters(in: .whitespaces) : ""
                try LibraryPlaces.change(String(action), value, home: home)
                listed = []
            }
            Term.line(LibraryPlaces.load(home: home).includeCommon ? "Common folders on" : "Common folders off")
            for folder in ModelLibrary.commonFolders() { Term.line(folder.name + " · " + folder.url.path) }
        case "library": try await modelsLibrary(images: images, page: page)
        case "picks": try await modelsPicks(smallest: argument == "smallest", page: page)
        case "connections": try await modelsConnections(argument)
        case "record", "info":
            if listed.isEmpty { listed = ModelLibrary.look().filter { $0.role != .projector } }
            guard let number = Int(argument), number >= 1, number <= listed.count else { throw MasonError("Use /models \(verb) NUMBER. /models lists them.") }
            describe(listed[number - 1])
        case "setup" where !argument.isEmpty: try await startNamed(argument, setup: true)
        case "start": try await startNamed(argument)
        case "stop":
            try unload(argument)
        case "python":
            var preferences = Preferences.load()
            if !argument.isEmpty {
                let path = (argument as NSString).expandingTildeInPath
                guard FileManager.default.isExecutableFile(atPath: path) else { throw MasonError("\(path) is not a program.") }
                preferences.python = path; preferences.save()
            }
            Term.line(Term.paint(Term.dim, "  Transformers models run with ") + (TransformersRuntime.python() ?? Term.paint(Term.yellow, "no python3 found")) + Term.paint(Term.dim, "  ·  it needs PyTorch and Transformers installed"))
        case "check":
            if listed.isEmpty { listed = ModelLibrary.look() }
            let model: LocalModel
            if let number = Int(argument), number >= 1, number <= listed.count { model = listed[number - 1] } else { model = try TransformersRuntime.model(at: argument) }
            guard model.transformers else { throw MasonError("\(model.name) is a GGUF file; /models check is for Transformers folders.") }
            let said = try await busy("Checking \(model.name)") { _ in try await TransformersRuntime.check(model) }
            Term.line(Term.paint(Term.green, "  ✓ ") + said)
        case "search": try await search(argument)
        case "download": try await download(argument)
        case "pause": modelsPaused(argument)
        case "resume": try await modelsResume(argument)
        case "cancel": try modelsCancelDownload(argument)
        case "setup": try await setup()
        case "runtime": try await runtimeCommand(argument)
        default: Term.line(Term.paint(Term.yellow, "  Use /models, /models library, picks, connections, list, all, info, start, stop, search, download, pause, resume, cancel, setup or runtime."))
        }
    }

    // MARK: models: list, picker, start

    /// The line shown above the prompt while a model this session started is running.
    func modelStatusLine() -> String? {
        guard let running = server, running.isRunning else { return nil }
        var facts = ModelMemory.label(running.context) + " · " + running.setup.device + " · " + ModelsWords.gb(running.use.bytes)
        if loaded.servers.count > 1 { facts += " · \(loaded.servers.count) loaded, /model switches" }
        return "  " + Term.paint(Term.green, "●") + " " + Term.paint(Term.bold, running.model.name) + "  " + Term.paint(Term.dim, facts) + "  "
            + Term.paint(Term.dim, hostAndPort(running.endpoint.url)) + "  " + Term.paint(Term.dim, "/models stop")
    }

    func hostAndPort(_ url: String) -> String {
        guard let parsed = URL(string: url), let host = parsed.host else { return url }
        return parsed.port.map { "\(host):\($0)" } ?? host
    }

    /// The fit colour for a state; muted for anything that is not a judgement.
    func tone(_ state: FitState?) -> String {
        switch state {
        case .likelyFits?: return Term.green
        case .tight?: return Term.yellow
        case .tooLarge?: return Term.red
        default: return Term.dim
        }
    }

    func listModels(companions: Bool = false) async throws {
        let found = try await busy("Looking for models on this computer") { progress -> (models: [LocalModel], profiles: [ModelMemoryProfile], build: String?, declared: [String: DeclaredAbilities]) in
            // A vision companion file is shown with its model ("+ companion file"); /models all lists it on its own too.
            let models = ModelLibrary.look().filter { companions || $0.role != .projector }
            progress("Reading model metadata")
            let profiles = models.prefix(40).map { $0.role == .projector ? ModelMemoryProfile(weightBytes: Double($0.bytes), kvBytesPerToken: 0, workspaceBytes: 0, maxContext: 4096) : ModelMemory.read($0) }
            let home = DataHome.url
            await HubCards.refresh(models, home: home)
            let declared = Dictionary(models.prefix(40).map { ($0.path, ModelAbilities.fromFile($0, home: home)) }, uniquingKeysWith: { first, _ in first })
            return (models, profiles, LlamaRuntime.find().flatMap { LlamaRuntime.build(at: $0) }, declared)
        }
        listed = found.models
        guard !listed.isEmpty else {
            Term.line(Term.paint(Term.dim, "  No model files were found on this Mac."))
            Term.line(Term.paint(Term.dim, "  /models setup suggests one that fits and downloads it · /models search TEXT looks on Hugging Face."))
            return
        }
        let memory = MemoryReading.now(), shown = Array(listed.prefix(40))
        let runtime = LlamaRuntime.find() == nil ? "llama.cpp not installed" : "llama.cpp " + (found.build ?? "installed")
        Term.line()
        Term.line("  " + Term.paint(Term.bold, "On this computer") + Term.paint(Term.dim, " · \(runtime) · \(memory.label) · ") + ModelMemory.one(memory.freeGiB)
                  + Term.paint(Term.dim, " of \(ModelMemory.one(memory.ceilingGiB)) GiB free"))
        Term.line()
        let nameWidth = min(40, max(5, shown.map(\.name.count).max() ?? 5))
        Term.line(Term.paint(Term.dim, "   #  " + "Model".padding(toLength: nameWidth, withPad: " ", startingAt: 0) + "Size".leftPad(9) + "  " + "Reads images".padding(toLength: 14, withPad: " ", startingAt: 0) + "Fit"))
        // Each row in plain text and in colour, the same width, so a chosen row can be drawn highlighted in place.
        var plain: [String] = [], styled: [String] = []
        for (index, model) in shown.enumerated() {
            let running = loaded.file(model.path)?.isRunning == true
            let summary = running ? FitSummary(marks: [("●", .likelyFits)], note: "running here") : ModelMemory.summary(found.profiles[index], memory: memory, role: model.role)
            let number = String(index + 1).leftPad(4), name = Term.clip(model.name, nameWidth).padding(toLength: nameWidth, withPad: " ", startingAt: 0)
            let size = model.size.leftPad(9), use = Term.clip(AbilityMarks.images(model, declared: found.declared[model.path]), 13).padding(toLength: 14, withPad: " ", startingAt: 0)
            let gap = String(repeating: " ", count: max(2, 7 - summary.marks.count))
            let lead = number + "  " + name + size + "  " + use
            let note = Term.clip(summary.note, max(8, Term.width - 1 - lead.count - summary.marks.count - gap.count))
            plain.append(lead + summary.symbols + gap + note)
            let shownName: String = model.startable ? Term.paint(Term.bold, name) : name
            let symbols: String = summary.marks.map { Term.paint(tone($0.state), $0.symbol) }.joined()
            var row: String = Term.paint(Term.dim, number) + "  " + shownName + size
            row += "  " + use + symbols + gap + Term.paint(Term.dim, note)
            styled.append(row)
        }
        styled.forEach { Term.line($0) }
        var below = 0
        if listed.count > 40 { Term.line(Term.paint(Term.dim, "      … and \(listed.count - 40) more files")); below += 1 }
        Term.line(); below += 1
        // Choosing with the arrow keys redraws rows in place, so it needs a terminal tall enough to show them all.
        let choosing = Term.interactive && Term.tty && shown.count + below + 6 < Term.height
        if choosing {
            Term.line(Term.paint(Term.dim, "  ↑↓ choose  ⏎ open  · or type ") + "/models start 1 16k" + Term.paint(Term.dim, " to skip the picker"))
        } else {
            Term.line(Term.paint(Term.dim, "  Start one with ") + "/models start NUMBER" + Term.paint(Term.dim, ", adding a size such as 16k or cpu to skip the picker."))
        }
        Term.line(Term.paint(Term.dim, "  /models info NUMBER shows what a model declares and its track record here" + (companions ? "." : " · /models all shows companion files.")))
        below += 1
        guard choosing else { return }
        Term.raw(true)
        var chosen: Int?
        func up(_ row: Int) -> Int { shown.count - row + below }
        func draw(_ row: Int, highlighted: Bool) { Term.rewrite(up: up(row), highlighted ? Term.paint(Term.selected, plain[row]) : styled[row]) }
        var open = false
        loop: while true {
            switch Term.readKey() {
            case .down:
                if let row = chosen { draw(row, highlighted: false) }
                chosen = chosen.map { min(shown.count - 1, $0 + 1) } ?? 0
                draw(chosen!, highlighted: true)
            case .up:
                if let row = chosen { draw(row, highlighted: false) }
                chosen = chosen.map { max(0, $0 - 1) } ?? shown.count - 1
                draw(chosen!, highlighted: true)
            case .enter: open = chosen != nil; break loop
            case .character(let character): typeAhead = String(character); break loop
            default: break loop
            }
        }
        if let row = chosen { draw(row, highlighted: false) }
        Term.raw(false)
        if open, let row = chosen { try await choose(shown[row], context: nil, cpu: nil) }
    }

    func startNamed(_ argument: String, setup: Bool = false) async throws {
        var words = argument.split(separator: " ").map(String.init), cpu: Bool?, context: Int?, typedSize: String?
        func option(_ key: String) throws -> String? {
            guard let index = words.firstIndex(of: key) else { return nil }
            guard index + 1 < words.count, !words[index+1].hasPrefix("--") else { throw MasonError("Missing value for \(key).") }
            let value = words[index+1]
            words.removeSubrange(index...index+1)
            return value
        }
        let kv = try option("--kv"), layers = try option("--gpu-layers")
        let advanced = kv != nil || layers != nil
        let preview = words.contains("--dry-run")
        if let index = words.firstIndex(of: "--dry-run") { words.remove(at: index) }
        let alongside = words.contains("--alongside")
        if let index = words.firstIndex(of: "--alongside") { words.remove(at: index) }
        guard !words.contains(where: { $0.hasPrefix("--") }) else { throw MasonError("Unknown or repeated model option.") }
        for word in words.dropFirst() {
            if word.lowercased() == "cpu" { cpu = true; words.removeAll { $0 == word } }
            else if word.lowercased() == "gpu" { cpu = false; words.removeAll { $0 == word } }
            else if let tokens = ModelMemory.parseContext(word), tokens >= ContextSizes.smallest { context = tokens; typedSize = word; words.removeAll { $0 == word } }
        }
        let wanted = words.joined(separator: " ")
        guard !wanted.isEmpty else { throw MasonError("Use /models start NUMBER or NAME. /models lists them.") }
        if listed.isEmpty { listed = ModelLibrary.look() }
        let model: LocalModel
        if let number = Int(wanted), number >= 1, number <= listed.count { model = listed[number - 1] }
        else if wanted.hasPrefix("/") || wanted.hasPrefix("~") { model = try TransformersRuntime.model(at: wanted) }
        else if let match = listed.first(where: { $0.startable && $0.name.localizedCaseInsensitiveContains(wanted) }) { model = match }
        else { throw MasonError("No model on this computer matches \"\(wanted)\". /models lists them.") }
        // Any size up to what the model declares; more than that is refused ("NAME holds up to 1M.").
        if let typedSize, model.startable {
            switch ContextSizes.custom(typedSize, name: model.name, profile: ModelMemory.read(model)) {
            case .size(let tokens): context = tokens
            case .unreadable(let why), .tooBig(let why): throw MasonError(why)
            }
        }
        if setup || preview || advanced {
            guard model.startable else { throw MasonError(model.verdict) }
            // On an Intel Mac the engine runs on the processor whatever is asked, so there is nothing to place.
            let intel = MacMemory.read().processor
            if intel, advanced { throw MasonError("On this Mac models run on the processor, so there are no cache or layer settings.") }
            if intel { cpu = nil }
            var raw = ModelMemory.read(model)
            let saved = Preferences.load().modelSetups?[model.path].flatMap { $0.context >= 64 && (!raw.contextDeclared || $0.context <= raw.maxContext) ? $0 : nil }
            if advanced && (model.transformers || cpu == true) { throw MasonError("Cache and layer settings require GPU compute and GGUF.") }
            if advanced { cpu = false }
            // The person's own choice of the processor is kept; one Mason made is placed again.
            let processor = !intel && (cpu ?? (context == nil && saved?.cpu == true && saved?.byHand == true))
            let memory = room(for: model, alongside: alongside, processor: processor)
            let plan = processor || intel ? CachePlan() : advanced ? CachePlan(kv: kv ?? "f16", layers: layers.map { Int($0) ?? 0 } ?? -1) : saved?.cache ?? CachePlan()
            guard plan.valid(raw.blocks), layers == nil || plan.layers > 0 else { throw MasonError("Use --kv f16, q8_0 or q4_0 and --gpu-layers between 1 and the model's block count.") }
            let runtime = LlamaRuntime.find()
            // The engine works out the size asked for in under a second. Without its tool the estimate stays.
            if !model.transformers, let runtime, let tokens = context ?? saved?.context, ModelNeeds.tool(beside: runtime) != nil {
                let name = processor || intel ? ModelNeeds.processorName : plan.kv, home = self.home
                if plan.layers <= 0, raw.needs[name]?[tokens] == nil {
                    _ = try await busy("Working out the memory \(model.name) needs") { _ in await ModelNeeds.measure(model, runtime: runtime, name: name, tokens: tokens, home: home) }
                    raw = ModelMemory.read(model, runtime: runtime, home: home)
                }
            }
            var profile = processor ? raw.onProcessor : plan.configured(raw)
            profile.observations = FitObservation.read(FitObservation.file(model, runtime: runtime, cpu: processor, cache: plan, home: home))
            let record = ModelRecords.record(ModelRecords.key(file: model.path), home: home)
            let suggested = ContextAdvice.recommend(profile, memory: memory, record: record)
            let size = context ?? saved?.context ?? suggested.context
            Term.line("  \(model.name)  \(size) tokens  \(processor || intel ? "CPU" : "Metal")")
            let fit = ContextAdvice.assess(size, profile: profile, memory: memory, record: record)
            let card = ModelMemory.card(fit, step: size, architecture: profile.architecture, cpu: processor, running: false)
            if !processor && !intel && !model.transformers {
                Term.line("  " + plan.detail(profile))
                if let verified = FitObservation.evidence(profile, size) { Term.line("  " + verified) }
                if fit.state == .tight { Term.line("  Possible with limited headroom.") }
            }
            Term.line("  " + card.title + "  " + card.detail + "  " + memory.deviceLabel)
            Term.line("  " + suggested.text)
            if !processor, fit.state == .tooLarge, let choice = ModelCard.fitChoice(size, profile: raw, memory: memory, cache: plan, packs: !model.transformers) { Term.line("  " + choice) }
            if preview || (setup && !Term.interactive) { return }
            if setup && !confirm(server == nil || alongside ? "Load this setup?" : "Stop the running model and load this setup?") { return }
            guard let answer = processor ? (size, true) : askAboutFit(profile, memory: memory, context: size, record: record) else { return }
            _ = try await start(model, context: answer.0, cpuOnly: answer.1, cache: plan, alongside: alongside)
            return
        }
        // Loaded already, and nothing about it is to change: it is only picked.
        if context == nil, cpu == nil, let running = loaded.file(model.path), running.isRunning {
            use(running.endpoint, name: model.name)
            Term.line("  Model: " + Term.paint(Term.bold, endpointName)); return
        }
        try await choose(model, context: context, cpu: cpu, alongside: alongside)
    }

    /// Step 2 or 4 of the flow: the picker when no size was typed, or a question when the typed size is tight or too large.
    func choose(_ model: LocalModel, context: Int?, cpu: Bool?, alongside: Bool = false) async throws {
        guard model.startable else { throw MasonError("\(model.name) cannot be started here: \(model.verdict)") }
        let raw = try await busy("Reading \(model.name)") { _ in ModelMemory.read(model) }
        // On an Intel Mac the engine runs on the processor whatever is asked.
        let intel = MacMemory.read().processor, cpu = intel ? nil : cpu
        let memory = room(for: model, alongside: alongside), preferences = Preferences.load()
        let last = preferences.modelSetups?[model.path] == nil ? nil : CardSetup.chosen(for: model, profile: raw, memory: memory, preferences: preferences, home: home)
        let cache = intel || cpu == true ? CachePlan() : last?.cache ?? CachePlan(), profile = cache.configured(raw)
        if let context {
            guard let answer = cpu == true ? (context, true) : askAboutFit(profile, memory: memory, context: context, record: ModelRecords.record(ModelRecords.key(file: model.path), home: home)) else { return }
            _ = try await start(model, context: answer.0, cpuOnly: answer.1, cache: cache, alongside: alongside)
            return
        }
        guard let picked = pick(model, profile: profile, memory: memory, cpu: cpu ?? last?.cpu, last: last?.context) else { Term.line(Term.paint(Term.dim, "  Not started.")); return }
        _ = try await start(model, context: picked.context, cpuOnly: picked.cpu, cache: cache, alongside: alongside)
    }

    /// The memory a model would have once the one in use has stopped, or beside it: what macOS lets the graphics use of
    /// it, or on the processor all of it.
    func room(for model: LocalModel, alongside: Bool, processor: Bool = false) -> MemoryReading {
        let memory = CardMemory.now(loaded: loaded.servers.map(\.use))
        return (processor ? memory.system : memory).reading(stopping: [model.path] + (alongside ? [] : [server?.modelPath].compactMap { $0 }))
    }

    /// For a typed size: nothing to ask when it fits, just fits or cannot be judged (ContextAdvice.assess). Too large
    /// asks whether to start anyway, use the best fit or the CPU, or cancel. nil means do not start.
    func askAboutFit(_ profile: ModelMemoryProfile, memory: MemoryReading, context: Int, record: ModelRecord?) -> (Int, Bool)? {
        let fit = ContextAdvice.assess(context, profile: profile, memory: memory, record: record)
        guard fit.state == .tooLarge else { return (context, false) }
        let suggestion = ContextAdvice.recommend(profile, memory: memory, record: record)
        let gpuStep = suggestion.gpu && suggestion.context < context ? suggestion.context : nil
        let name = ModelMemory.label(context), free = ModelMemory.one(fit.freeGiB ?? 0), spare = ModelMemory.one(fit.spareGiB ?? 0)
        let title = "✕ Too large at \(name)"
        let needed = fit.lowGiB.flatMap { low in fit.highGiB.map { "\(ModelMemory.one(low))–\(ModelMemory.one($0)) GiB needed" } } ?? "\(ModelMemory.one(fit.weightsGiB))+ GiB for the weights alone"
        Term.line("  " + Term.paint(tone(fit.state), title) + Term.paint(Term.dim, " · \(needed), \(free) GiB free, \(spare) kept spare"))
        guard Term.interactive else { Term.line(Term.paint(Term.dim, "  Not started: there is no terminal to ask.")); return nil }
        let other = gpuStep.map { Term.paint(Term.accent, "s") + " use \(ModelMemory.label($0)) instead   " } ?? (memory.processor ? "" : Term.paint(Term.accent, "c") + " use CPU   ")
        let options = "    " + Term.paint(Term.accent, "y") + " start anyway   " + other + Term.paint(Term.accent, "n") + " cancel  " + Term.paint(Term.accent, "›") + " "
        Term.write(options)
        Term.raw(true)
        defer { Term.raw(false) }
        while true {
            switch Term.readKey() {
            case .character("y"), .character("Y"): Term.finishLine(options + "y"); return (context, false)
            case .character("s"), .character("S"): if let step = gpuStep { Term.finishLine(options + "s"); return (step, false) }
            case .character("c"), .character("C"): if gpuStep == nil, !memory.processor { Term.finishLine(options + "c"); return (context, true) }
            case .character("n"), .character("N"), .escape, .interrupt: Term.finishLine(options + "n"); return nil
            default: break
            }
        }
    }

    /// The context picker. Not a terminal: it prints once and takes the suggestion without asking.
    func pick(_ model: LocalModel, profile: ModelMemoryProfile, memory: MemoryReading, cpu startOnCpu: Bool?, last: Int? = nil) -> (context: Int, cpu: Bool)? {
        let steps = ModelMemory.ladder(profile)
        let record = ModelRecords.record(ModelRecords.key(file: model.path), home: home)
        let suggestion = ContextAdvice.recommend(profile, memory: memory, record: record)
        // The best fit when it is enough for coding (ContextSizes.bestFit).
        let agentSize = ContextAdvice.suggest(steps, profile: profile, memory: memory, record: record)
        var index = steps.lastIndex(where: { $0 <= (last ?? agentSize ?? suggestion.context) }) ?? 0
        let about = modelLines(model)
        var cpu = startOnCpu ?? false, explained = false
        func lines() -> [String] {
            let fits = steps.map { ContextAdvice.assess($0, profile: profile, memory: memory, record: record) }
            var facts = [profile.sizeLabel, ModelPrecision.label(model), model.format, profile.architecture].filter { !$0.isEmpty }
            if profile.contextDeclared { facts.append("max " + ModelMemory.label(profile.maxContext)) }
            facts.append("\(model.size) on disk")
            func cell(_ text: String, _ style: String, selected: Bool, width: Int = 7) -> String {
                if !selected { return Term.paint(style, text.leftPad(width)) + String(repeating: " ", count: 8 - width) }
                let pad = String(repeating: " ", count: max(0, width - text.count - 1))
                return pad + (Term.styled ? Term.paint(Term.selected, " " + text + " ") : "[" + text + "]") + String(repeating: " ", count: max(0, 7 - width))
            }
            // Six sizes fit on the row: the ones around the chosen size. The arrows reach every size the model has.
            let from = max(0, min(index - 3, steps.count - 6)), shown = Array(from..<min(steps.count, from + 6))
            let context = shown.map { cell(ModelMemory.label(steps[$0]), "", selected: $0 == index) }.joined()
            let gib = shown.map { at -> String in
                let text = ModelMemory.stepMemory(fits[at]).replacingOccurrences(of: " GiB", with: "")
                return cell(text, cpu ? Term.dim : tone(fits[at].state), selected: at == index)
            }.joined()
            let marks = shown.map { at -> String in
                let symbol: String
                switch fits[at].state {
                case .likelyFits: symbol = "●"
                case .tight: symbol = "◐"
                case .tooLarge: symbol = "○"
                default: symbol = "?"
                }
                return cell(symbol, cpu ? Term.dim : tone(fits[at].state), selected: at == index && Term.styled, width: 6)
            }.joined()
            var out = ["  " + Term.paint(Term.bold, model.name), Term.paint(Term.dim, "  " + facts.joined(separator: " · "))] + (ModelPrecision.of(model)?.warning.map { ["  " + Term.paint(Term.yellow, $0)] } ?? []) + about + ["",
                       "  " + Term.paint(Term.dim, "Context ") + context, "  " + Term.paint(Term.dim, "GiB     ") + gib, "  " + Term.paint(Term.dim, "Fit     ") + marks,
                       "  " + Term.paint(Term.dim, "Here    ") + (steps[index] == agentSize ? Term.paint(Term.accent, "suggested · ") : "") + ContextAdvice.note(steps[index], profile: profile, memory: memory, record: record), ""]
            let fit = fits[index]
            if cpu {
                out += ["  " + Term.paint(Term.dim, "CPU      ") + "runs from system RAM · not checked here", ""]
            } else {
                let total = max(memory.ceilingGiB, 0.001), free = memory.freeGiB
                func cells(_ value: Double) -> Int { max(0, Int((value / total * 30).rounded())) }
                let other = min(29, cells(total - free))
                let used = min(29 - other, cells(fit.lowGiB ?? fit.weightsGiB))
                let margin = min(29 - other - used, cells((fit.highGiB ?? 0) - (fit.lowGiB ?? 0)))
                let rest = 29 - other - used - margin
                let bar = Term.paint(Term.dim, String(repeating: "█", count: other)) + Term.paint(Term.accent, String(repeating: "█", count: used))
                    + Term.paint(Term.yellow, String(repeating: "▒", count: margin)) + Term.paint(Term.dim, String(repeating: "░", count: rest) + "│")
                let amount = fit.lowGiB.flatMap { low in fit.highGiB.map { "\(ModelMemory.one(low))–\(ModelMemory.one($0)) of \(ModelMemory.one(free)) GiB" } }
                    ?? "weights \(ModelMemory.one(fit.weightsGiB)) of \(ModelMemory.one(free)) GiB"
                out += ["  " + Term.paint(Term.dim, memory.processor ? "CPU      " : "GPU      ") + bar + "  " + Term.paint(tone(fit.state) + Term.bold, fit.state.inline) + Term.paint(Term.dim, " · " + amount),
                        Term.paint(Term.dim, "           other apps  model + cache   margin  spare")]
            }
            // An Intel Mac has nothing to switch between.
            let places = memory.processor ? "" : Term.paint(Term.accent, "g") + Term.paint(Term.dim, " GPU  ") + Term.paint(Term.accent, "c") + Term.paint(Term.dim, " CPU   ")
            out += ["", "  " + Term.paint(Term.accent, "←→") + Term.paint(Term.dim, " context   ") + places + Term.paint(Term.accent, "?") + Term.paint(Term.dim, " how this is estimated   ")
                    + Term.paint(Term.accent, "⏎") + Term.paint(Term.dim, " start   ") + Term.paint(Term.accent, "esc") + Term.paint(Term.dim, " back")]
            if explained { out += [""] + Term.wrap(ModelMemory.explanation(profile, processor: memory.processor), max(30, Term.width - 6)).map { "  " + Term.paint(Term.dim, $0) } }
            return out
        }
        Term.line()
        guard Term.interactive, Term.tty, !steps.isEmpty else {
            lines().forEach { Term.line($0) }
            Term.line(Term.paint(Term.dim, "  " + suggestion.text))
            return (suggestion.context, cpu)
        }
        Term.raw(true)
        defer { Term.raw(false) }
        var drawn = lines()
        Term.redraw(drawn, previous: 0)
        while true {
            switch Term.readKey() {
            case .left: index = max(0, index - 1)
            case .right: index = min(steps.count - 1, index + 1)
            case .character("g"), .character("G"): cpu = false
            case .character("c"), .character("C"): cpu = !memory.processor
            case .character("?"): explained = true
            case .enter: return (steps[index], cpu)
            case .escape, .interrupt, .character("q"): return nil
            default: continue
            }
            let next = lines()
            Term.redraw(next, previous: drawn.count)
            drawn = next
        }
    }

    /// What a model declares and its track record here, as lines.
    func modelLines(_ model: LocalModel) -> [String] {
        let key = ModelRecords.key(file: model.path)
        let server = ModelAbilities.cached(key, home: home).flatMap { $0.source == "file" ? nil : $0 }, file = ModelAbilities.fromFile(model, home: home)
        let record = ModelRecords.record(key, home: home)
        var lines: [String] = [""]
        for group in ModelAbilities.groups(server: server, file: file) {
            lines.append("  " + Term.paint(Term.dim, group.source + ": ") + group.chips.joined(separator: " · "))
        }
        if let why = model.cannotRun { lines.append("  " + Term.paint(Term.yellow, why)) }
        lines.append("  " + Term.paint(Term.dim, TrackRecord.title(record)))
        for row in TrackRecord.rows(record) {
            let bar = row.fraction.map { String(repeating: "█", count: Int(($0 * 12).rounded())) + String(repeating: "░", count: 12 - Int(($0 * 12).rounded())) } ?? String(repeating: " ", count: 12)
            lines.append("    " + row.label.padding(toLength: 22, withPad: " ", startingAt: 0) + Term.paint(Term.accent, bar) + "  " + Term.paint(Term.dim, row.text))
        }
        return lines
    }

    /// /models info NUMBER: what the model declares, its record and each context size.
    func describe(_ model: LocalModel) {
        Term.line()
        Term.line("  " + Term.paint(Term.bold, model.name) + Term.paint(Term.dim, " · \(model.size)"))
        modelLines(model).forEach { Term.line($0) }
        guard model.startable else { return }
        let profile = ModelMemory.read(model), memory = MemoryReading.now()
        let record = ModelRecords.record(ModelRecords.key(file: model.path), home: home)
        Term.line()
        for row in ContextAdvice.rows(ModelMemory.ladder(profile), profile: profile, memory: memory, record: record) {
            Term.line("  " + ModelMemory.label(row.tokens).leftPad(6) + "  " + (row.suggested ? Term.paint(Term.accent, "suggested · ") : "") + Term.paint(row.tooSmall ? Term.dim : "", row.note))
        }
    }

    /// Switching on a tool that looks at pages or windows says so when the model can't read images.
    func adviseImages() async {
        guard let endpoint, let client = try? OpenAIClient(endpoint) else { return }
        let reads: Bool
        if let running = server { reads = ModelAbilities.readsImages(running.model, home: home) } else { reads = await ModelAbilities.declared(for: client, home: home)?.vision == true }
        guard let problem = ImageWords.problem(model: server?.model.displayName ?? endpointName, readsImages: reads) else { return }
        Term.line("  " + Term.paint(Term.yellow, problem))
        Term.line(Term.paint(Term.dim, "  /models library --images lists the ones here that can."))
    }

    /// The "can't read images" question (docs/design/models-page.md): the model to go on with, or nil to keep going without.
    func modelForImages(_ need: ImageNeed) async -> ChatModel? {
        let files = ModelLibrary.look(), memory = CardMemory.now(loaded: loaded.servers.map(\.use))
        let best = ImageCandidate.best(ImageCandidate.find(files, inUse: server?.modelPath, memory: memory, home: home))
        let card = ImageCard(model: server?.model.displayName ?? endpointName, need: need, suggestion: best)
        guard let best, let model = files.first(where: { $0.path == best.path }) else {
            Term.line("  " + Term.paint(Term.yellow, card.title))
            Term.line(Term.paint(Term.dim, "  " + card.text + " /models library --images lists them all."))
            return nil
        }
        guard choose(card.question) == 0 else { return nil }
        if let running = loaded.file(best.path), running.isRunning { use(running.endpoint, name: model.name) }
        else {
            let setup = CardSetup.chosen(for: model, profile: ModelMemory.read(model), memory: room(for: model, alongside: false), preferences: Preferences.load(), home: home)
            let before = server.map { ($0.model, $0.setup) }
            if (try? await start(model, context: setup.context, cpuOnly: setup.cpu, cache: setup.cache)) != true, let (old, was) = before {
                // It did not start. When the model the request was using made room for it, that one comes back.
                guard server?.isRunning != true, (try? await start(old, context: was.context, cpuOnly: was.cpu, cache: was.cache)) == true else { return nil }
            }
        }
        return endpoint.flatMap { try? OpenAIClient($0) }
    }

    /// The stage line of step 3: done stages ticked, the current one spinning (or crossed out when it failed).
    func stageLine(_ stage: ModelStartStage, frame: Int, seconds: Int, failed: Bool, finished: Bool) -> String {
        let all = ModelStartStage.allCases, at = all.firstIndex(of: stage) ?? 0
        var plain: [String] = [], styled: [String] = []
        for (index, step) in all.enumerated() {
            let name = step.rawValue
            if (finished && !failed) || index < at { plain.append("✓ " + name); styled.append(Term.paint(Term.green, "✓ " + name)) }
            else if index == at {
                let mark = failed ? "✗" : String(Array("⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏")[frame % 10])
                plain.append(mark + " " + name); styled.append(Term.paint(failed ? Term.red : Term.accent, mark + " " + name))
            } else { plain.append("· " + name); styled.append(Term.paint(Term.dim, "· " + name)) }
        }
        let clock = String(format: "%d:%02d", seconds / 60, seconds % 60) + (finished ? "" : " · esc cancels")
        let left = "  " + plain.joined(separator: "   ")
        let gap = String(repeating: " ", count: max(2, Term.width - 1 - left.count - clock.count))
        return "  " + styled.joined(separator: "   ") + gap + Term.paint(Term.dim, clock)
    }

    func endStage(_ line: String) { if Term.tty { Term.finishLine(line) } else { Term.line(line) } }

    /// Step 3: starts a model with llama.cpp (or Python for Transformers folders) behind a stage line, and makes it this session's model.
    func start(_ model: LocalModel, context: Int? = nil, cpuOnly: Bool = false, cache: CachePlan = CachePlan(), alongside: Bool = false) async throws -> Bool {
        // Transformers weights run through Python, not llama.cpp.
        var runtime = model.transformers ? "" : LlamaRuntime.find()
        if runtime == nil {
            Term.line(Term.paint(Term.yellow, "  llama.cpp is not installed yet; it runs GGUF models."))
            runtime = try await installRuntime(force: false)
        }
        // A build too old for the model's architecture: Mason's own can be updated first; the user's own cannot.
        if let found = runtime, !model.transformers {
            switch RuntimeGate.check(model, runtime: found) {
            case .selectable: break
            case .needsRuntime(let text):
                Term.line(Term.paint(Term.yellow, "  \(model.name): \(text)"))
                Term.line(Term.paint(Term.dim, "  \(RuntimeGate.updateAndLoad): install the newest llama.cpp, then start it."))
                RuntimeCheck.saveLack(model.path, runtime: found)
                guard let installed = try await installRuntime(force: true) else { return false }
                runtime = installed
                if case .selectable = RuntimeGate.check(model, runtime: installed) {} else {
                    Term.line(Term.paint(Term.red, "  ✗ ") + RuntimeGate.cannotRun(GgufArchitecture.architecture(at: model.path) ?? model.name))
                    return false
                }
            case .ownRuntimeTooOld(let text):
                Term.line(Term.paint(Term.yellow, "  \(model.name): \(text)"))
                Term.line(Term.paint(Term.dim, "  \(RuntimeGate.releasePage): \(LlamaRuntime.releasesPage.absoluteString) · /models runtime mason uses Mason's own"))
                return false
            }
        }
        guard let runtime else { return false }
        let takesOver = loaded.takesOver(model.path, inUse: endpoint, alongside: alongside)
        loaded.makeRoom(for: model.path, inUse: endpoint, alongside: alongside)
        let tokens = context ?? MemoryFit.defaultContext(model, cpuOnly: cpuOnly)
        Term.line("  " + Term.paint(Term.bold, "Starting \(model.name)") + Term.paint(Term.dim, " · \(ModelMemory.label(tokens)) · \(cpuOnly || MacMemory.read().processor ? "CPU" : "GPU")"))
        let stage = Box(ModelStartStage.inspect), result = Box<Result<ModelServer, Error>?>(nil), began = Date()
        let task = Task {
            do { result.value = .success(try await ModelServer.start(model, runtime: runtime, context: tokens, cpuOnly: cpuOnly, cache: cache, stage: { stage.value = $0 }, progress: { _ in })) }
            catch { result.value = .failure(error) }
        }
        current.value = task
        Term.raw(true)
        var frame = 0
        while result.value == nil {
            if let key = Term.key(), key == 3 || (key == 27 && Term.wasEscapeAlone()) { task.cancel() }
            frame += 1
            if Term.tty { Term.redrawLine(stageLine(stage.value, frame: frame, seconds: Int(Date().timeIntervalSince(began)), failed: false, finished: false)) }
        }
        current.value = nil
        let seconds = Int(Date().timeIntervalSince(began))
        switch result.value! {
        case .success(let started):
            endStage(stageLine(.ready, frame: frame, seconds: seconds, failed: false, finished: true))
            Term.raw(false)
            loaded.add(started)
            if takesOver { use(started.endpoint, name: model.name) }
            var preferences = Preferences.load()
            if takesOver { preferences.lastModelPath = model.path; preferences.lastContext = started.context; preferences.lastCpuOnly = started.cpuOnly; preferences.lastCache = started.cache }
            preferences.remember(model.path, context: started.context, cpu: started.cpuOnly, cache: started.cache, byHand: started.cpuOnly); preferences.save()
            Term.line("  " + Term.paint(Term.green, "✓ Ready") + Term.paint(Term.dim, " · \(hostAndPort(started.endpoint.url)) · ") + (takesOver ? "this session now uses \(model.name)" : "loaded beside \(endpointName) · /model switches to it"))
            // A start that ran out of memory and went again smaller says so (run-fixes.md §3).
            if let said = started.startNote { Term.line(Term.paint(Term.yellow, "  " + said)) }
            if let off = started.readerNote {
                Term.line(Term.paint(Term.yellow, "  " + off))
                let checked = try await busy("Looking for a newer llama.cpp") { _ in await RuntimeCheck.refresh() }
                if let newer = RuntimeCheck.notice(checked, runtime: runtime) {
                    Term.line(Term.paint(Term.dim, "  " + RuntimeCheck.cliLine(newer, current: LlamaRuntime.build(at: runtime) ?? "an older build")))
                } else {
                    Term.line(Term.paint(Term.dim, LlamaRuntime.isManaged(runtime) ? "  Mason looks for a newer llama.cpp every day." : "  " + LlamaRuntime.releasesPage.absoluteString))
                }
            }
            return true
        case .failure(let error):
            endStage(stageLine(stage.value, frame: frame, seconds: seconds, failed: true, finished: true))
            Term.raw(false)
            if error is CancellationError { throw error }
            Term.line(Term.paint(Term.red, "  ✗ \(model.name) did not start. ") + ((error as? MasonError)?.description ?? error.localizedDescription))
            if let tooOld = error as? RuntimeTooOld {
                Term.line(Term.paint(Term.dim, tooOld.managed ? "  /models runtime installs the newest llama.cpp." : "  \(RuntimeGate.releasePage): \(LlamaRuntime.releasesPage.absoluteString)"))
            }
            return false
        }
    }

    func installRuntime(force: Bool) async throws -> String? {
        if !force, let existing = LlamaRuntime.find() { return existing }
        let beyond = RuntimeCheck.beyond(runtime: LlamaRuntime.find())
        let release = try await busy("Finding the current llama.cpp release") { _ in try await RuntimeCheck.checkNow() }
        try LlamaRuntime.requireNewer(release, than: beyond)
        if let path = LlamaRuntime.installed(for: release) {
            Term.line("  llama.cpp is up to date.")
            return path
        }
        Term.line("  llama.cpp \(release.tag) · \(release.asset) · \(ByteText.size(release.size))")
        Term.line(Term.paint(Term.dim, "  From the official ggml-org release on GitHub\(release.sha256 == nil ? "" : ", checked against the release"), installed under \(LlamaRuntime.managedFolder.path)"))
        guard confirm("Download and install it?") else { return nil }
        return try await busy("Installing llama.cpp") { progress in try await LlamaRuntime.install(release, progress: progress) }
    }

    func search(_ query: String) async throws {
        guard !query.isEmpty else { throw MasonError("Use /models search TEXT, for example /models search qwen coder.") }
        let results = try await busy("Searching Hugging Face") { _ in try await Hub.search(query) }
        found = Array(results.prefix(20))
        guard !found.isEmpty else { Term.line(Term.paint(Term.dim, "  Nothing on Hugging Face matches \"\(query)\".")); return }
        Term.line()
        for (index, model) in found.enumerated() {
            Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.paint(Term.bold, Term.clip(model.id, 60)))" + Term.paint(Term.dim, "  \(model.downloads) downloads\(model.gated ? " · access terms" : "")"))
            Term.line(Term.paint(Term.dim, "      " + model.verdict))
            if let declared = model.declared {
                let group = ModelAbilities.hubGroup(declared)
                Term.line(Term.paint(Term.dim, "      \(group.source): ") + group.chips.joined(separator: " · "))
            }
        }
        if results.count > found.count { Term.line(Term.paint(Term.dim, "      … \(results.count - found.count) more results. Narrow the search to see them.")) }
        Term.line(Term.paint(Term.dim, "  See the builds of one with /models download NUMBER."))
    }

    func download(_ argument: String) async throws {
        let words = argument.split(separator: " ", maxSplits: 1).map(String.init)
        guard let first = words.first else { throw MasonError("Use /models download NUMBER (from a search) or OWNER/NAME, then choose a build.") }
        let id: String
        if let number = Int(first), number >= 1, number <= found.count { id = found[number - 1].id } else { id = first }
        let repository = try await busy("Reading \(id)") { _ in try await Hub.inspect(id) }
        guard !repository.builds.isEmpty else { Term.line(Term.paint(Term.yellow, "  \(id) has no single-file GGUF builds to download.")); return }
        guard words.count > 1 else {
            let budget = MemoryFit.budgetBytes
            let cap = repository.declared?.contextTrain
            let extra = repository.projectorForDownload?.bytes ?? 0
            let best = PickSizing.bestFit(repository.builds, graphics: budget, maxContext: cap, extraBytes: extra)
            Term.line()
            Term.line("  " + Term.paint(Term.bold, repository.id) + Term.paint(Term.dim, "  license \(repository.license.isEmpty ? "not stated" : repository.license)\(repository.gated ? " · access terms apply" : "") · \(ByteText.size(budget)) of memory available for a model"))
            if let declared = repository.declared {
                let group = ModelAbilities.hubGroup(declared)
                Term.line("  " + Term.paint(Term.dim, group.source + ": ") + group.chips.joined(separator: " · "))
            }
            // The header of the suggested build rates every build: the context costs the same for all of them.
            var read: HubFile?
            if let suggested = best ?? repository.builds.first(where: { !$0.isProjector && !$0.helpsAnother }) {
                read = try await busy(HubCardWords.reading) { _ in
                    do { return try await HubFile.read(suggested, in: repository) } catch is CancellationError { throw CancellationError() } catch { return nil }
                }
                if read == nil { Term.line(Term.paint(Term.dim, "  " + HubCardWords.failed)) }
            }
            let reading = MemoryReading.now()
            func rated(_ build: HubBuild) -> String {
                if build.isProjector { return Term.paint(Term.dim, "vision companion file") }
                if build.helpsAnother { return Term.paint(Term.dim, "helps another model") }
                guard let read, !read.profile.isUnknown else {
                    let estimate = PickSizing.fit(weights: build.bytes + extra, graphics: budget, memory: Int64(ProcessInfo.processInfo.physicalMemory), maxContext: cap)
                    return Term.paint(estimate.green ? Term.green : Term.yellow, PickSizing.fileCell(estimate))
                }
                let fit = ContextFit.of(read.profile(for: build), memory: reading)
                return Term.paint(fit.tone == .fits ? Term.green : Term.yellow, fit.text)
            }
            for (index, build) in repository.builds.prefix(40).enumerated() {
                let fit = rated(build)
                Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.clip(build.file, 46).padding(toLength: 46, withPad: " ", startingAt: 0)) \(Term.paint(Term.dim, ByteText.size(build.bytes).padding(toLength: 12, withPad: " ", startingAt: 0))) \(fit)\(build == best ? Term.paint(Term.accent, "  ← suggested") : "")")
            }
            Term.line(Term.paint(Term.dim, "  Download one with /models download \(repository.id) NUMBER."))
            return
        }
        let build: HubBuild
        if let number = Int(words[1]), number >= 1, number <= repository.builds.count { build = repository.builds[number - 1] }
        else if let match = repository.builds.first(where: { $0.file.localizedCaseInsensitiveContains(words[1]) }) { build = match }
        else { throw MasonError("No build of \(id) matches \"\(words[1])\".") }
        _ = try await fetch(build, from: repository)
    }

    /// Downloads one build after confirmation, then offers to start it.
    func fetch(_ build: HubBuild, from repository: HubRepository) async throws -> Bool {
        Term.line("  \(Term.paint(Term.bold, repository.id)) · \(build.file) · \(ByteText.size(build.bytes)) · license \(repository.license.isEmpty ? "not stated" : repository.license)")
        Term.line(Term.paint(Term.dim, "  From huggingface.co, checked against the published file, saved under \(ModelLibrary.downloadFolder.path)"))
        if repository.gated { Term.line(Term.paint(Term.yellow, "  This repository has access terms. If the download is refused, accept them at https://huggingface.co/\(repository.id) and download the file there.")) }
        if !build.isProjector, let projector = repository.projectorForDownload {
            Term.line(Term.paint(Term.dim, "  With its picture reader, \(projector.file) · \(ByteText.size(projector.bytes)), so it can look at pages and pictures"))
        }
        guard confirm("Download it?") else { return false }
        // Esc pauses: the bytes stay for /models resume, also after mason restarts.
        guard let file = try await runDownload(build, from: repository) else { return false }
        Term.line(Term.paint(Term.green, "  ✓ Downloaded and verified") + Term.paint(Term.dim, "  " + file.path))
        // A repository tagged image-text-to-text brings its projector along, so the model reads pictures (run-fixes.md §4).
        if !build.isProjector, let projector = repository.projectorForDownload,
           !FileManager.default.fileExists(atPath: PartialDownloads.target(projector.file, repository: repository.id).path),
           let saved = try await runDownload(projector, from: repository) {
            Term.line(Term.paint(Term.green, "  ✓ Picture reader downloaded") + Term.paint(Term.dim, "  " + saved.path))
        }
        listed = []
        let model = LocalModel(name: file.deletingPathExtension().lastPathComponent, path: file.path, bytes: build.bytes, source: "Mason downloads")
        guard model.startable, confirm("Start it now?") else { return true }
        return try await start(model)
    }

    func setup() async throws {
        let candidates = try await busy("Finding models for this Mac") { progress in await ModelPicks.read(progress: progress) }
        let budget = MemoryFit.budgetBytes
        let picks = ModelPicks.choose(candidates, graphics: budget, memory: Int64(ProcessInfo.processInfo.physicalMemory))
        Term.line("  " + Term.paint(Term.dim, "\(ModelsWords.gb(budget)) available for a model"))
        guard !picks.isEmpty else { Term.line(Term.paint(Term.yellow, "  " + ModelPicks.emptyMessage(candidates))); return }
        for (index, pick) in picks.enumerated() {
            Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.paint(Term.bold, pick.name)) · \(pick.detail)")
            Term.line(Term.paint(Term.dim, "      About \(ModelsWords.gb(pick.estimatedBytes)) at \(ModelsWords.k(pick.context)) context · \(pick.declares)"))
        }
        Term.line(Term.paint(Term.dim, ModelsWords.picksFootnote))
        guard Term.interactive else { return }
        Term.write("  Download which? Type a number, or press Enter to skip: ")
        guard let number = Int(readLine()?.trimmingCharacters(in: .whitespaces) ?? ""), number >= 1, number <= picks.count else { return }
        let choice = picks[number - 1]
        if let candidate = candidates.first(where: { $0.id == choice.repository }) {
            _ = try await fetch(choice.build, from: candidate.repository)
        }
    }

    /// Runs when nothing is answering at startup: restart the model used last, else offer the coding models here, else offer a download.
    func firstRun() async {
        guard Term.interactive else {
            Term.line(Term.paint(Term.yellow, "  No model is running.") + Term.paint(Term.dim, " /models lists the models on this computer; /models setup finds one to download."))
            return
        }
        do {
            let preferences = Preferences.load()
            if let path = preferences.lastModelPath, FileManager.default.fileExists(atPath: path), LlamaRuntime.find() != nil {
                let size = ((try? FileManager.default.attributesOfItem(atPath: URL(fileURLWithPath: path).resolvingSymlinksInPath().path))?[.size] as? NSNumber)?.int64Value ?? 0
                let model = LocalModel(name: URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent, path: path, bytes: size, source: "Last used")
                if model.startable {
                    Term.line(Term.paint(Term.dim, "  Nothing is answering yet, so Mason is starting the model you used last."))
                    Term.line(Term.paint(Term.dim, "  " + ModelWords.picked(model.name, why: ModelWords.pickRecent)))
                    // The settings remembered for it, placed again: the graphics unless the person chose the processor.
                    let setup = CardSetup.chosen(for: model, profile: ModelMemory.read(model), memory: room(for: model, alongside: false), preferences: preferences, home: home)
                    if try await start(model, context: setup.context, cpuOnly: setup.cpu, cache: setup.cache) { return }
                }
            }
            listed = try await busy("Looking for models on this computer") { _ in ModelLibrary.look() }
            let choices = Array(listed.filter(\.startable).prefix(12))
            Term.line()
            guard !choices.isEmpty else {
                Term.line("  Nothing is answering and no model was found on this Mac.")
                if confirm("Find one that fits this Mac and download it?") { try await setup() }
                else { Term.line(Term.paint(Term.dim, "  Later: /models setup, /discover for what is new and fits, or start your own server and type /model.")) }
                return
            }
            Term.line("  Nothing is answering yet. Models on this Mac:")
            for (index, model) in choices.enumerated() { Term.line("  \(Term.paint(Term.dim, String(index + 1).leftPad(2)))  \(Term.paint(Term.bold, Term.clip(model.name, 60)))" + Term.paint(Term.dim, "  \(model.size)")) }
            Term.write("  Start which? Type a number, or press Enter to skip: ")
            if let number = Int(readLine()?.trimmingCharacters(in: .whitespaces) ?? ""), number >= 1, number <= choices.count { _ = try await start(choices[number - 1]) }
            else { Term.line(Term.paint(Term.dim, "  Later: /models lists them · /models setup suggests a download · /model switches to a running server.")) }
        } catch is CancellationError { Term.line(Term.paint(Term.yellow, "  Cancelled.") + Term.paint(Term.dim, " /models continues when you are ready.")) }
        catch { Term.line(Term.paint(Term.red, "  ✗ " + ((error as? MasonError)?.description ?? error.localizedDescription))) }
    }
}

extension String {
    func leftPad(_ width: Int) -> String { count >= width ? self : String(repeating: " ", count: width - count) + self }
}

exit(await CLI.main())
