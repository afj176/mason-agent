import Foundation
import MasonCore
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

// Discover in the terminal (docs/design/discover.md, section 11, and model-pages.md, section 6): /discover prints the day's
// lists, a search or one model, and `mason discover` opens them full screen. The words and the screen come from MasonCore's
// DiscoverTerminal.swift and DiscoverBrowser.swift, the reading from the same DiscoverReader as the app.

/// What this session read of Discover.
final class DiscoverShelf {
    let home: URL
    let reader: DiscoverReader
    let lines: DiscoverLines
    /// The models of the last list, for /discover NUMBER.
    var listed: [DiscoverModel] = []
    /// Models that were asked for by name.
    var opened: [String: DiscoverModel] = [:]

    init(home: URL) {
        let reader = DiscoverReader(home: home), updates = ModelUpdates(home: home)
        reader.filesArrived = { updates.learnAgain($0) }
        self.home = home; self.reader = reader
        lines = DiscoverLines { reader.makerName($0) }
        guard Term.styled else { return }
        lines.ink.accent = Term.accent; lines.ink.bold = Term.bold; lines.ink.dim = Term.dim; lines.ink.green = Term.green; lines.ink.red = Term.red
        lines.ink.yellow = Term.yellow; lines.ink.cyan = Term.cyan; lines.ink.selected = Term.selected; lines.ink.reset = Term.reset
    }
}

/// A download that goes on while you work. Stopping it keeps its bytes for /models resume.
final class BackgroundDownload: @unchecked Sendable {
    enum End { case ready(URL), stopped(String), paused }
    let name: String
    let build: HubBuild
    let repository: HubRepository
    private let lock = NSLock()
    private var ended: End?
    private let meter: DownloadMeter
    private var task: Task<Void, Never>?
    /// It takes the place of an earlier version that is here.
    let coming: ComingUpdate?

    init(_ name: String, _ build: HubBuild, from repository: HubRepository, done: @escaping (End) -> Void = { _ in }) {
        self.name = name; self.build = build; self.repository = repository
        // The picture reader comes along, as with every download.
        let files = [repository.projectorForDownload, build].compactMap { $0 }
        let begun = Result { try ModelSwap.replacing(build, reader: repository.projectorForDownload, of: repository).map { try ModelSwap.begin($0, of: repository) } }
        coming = (try? begun.get()) ?? nil
        // What was here already doesn't count toward the speed.
        meter = DownloadMeter(received: coming?.received ?? files.reduce(0) { $0 + PartialDownloads.received($1, repository: repository.id) }, total: coming?.total ?? files.reduce(0) { $0 + $1.bytes })
        task = Task { [self] in
            var end: End
            do {
                var before: Int64 = 0, file: URL?
                if let coming = try begun.get() { file = try await ModelSwap.run(coming, note: { self.meter.say($0) }) { self.meter.moved(to: $0, of: $1) } }
                for one in coming == nil ? files : [] {
                    let offset = before
                    file = try await Hub.download(one, from: repository, note: { self.meter.say($0) }) { done, _ in self.meter.moved(to: offset + done) }
                    before += one.bytes
                }
                end = file.map { .ready($0) } ?? .stopped("")
            } catch is CancellationError { end = .paused }
            catch { end = .stopped(DiscoverText.plain((error as? MasonError)?.description ?? error.localizedDescription)) }
            finish(end)
            done(end)
        }
    }
    private func finish(_ end: End) { lock.lock(); ended = end; lock.unlock() }
    var end: End? { lock.lock(); defer { lock.unlock() }; return ended }
    var isRunning: Bool { end == nil }
    var progress: DiscoverDownload { DiscoverDownload(name: name, received: meter.received, total: meter.total, bytesPerSecond: meter.bytesPerSecond, note: meter.note) }
    func matches(_ text: String) -> Bool { name.localizedCaseInsensitiveContains(text) || build.file.localizedCaseInsensitiveContains(text) || repository.id.localizedCaseInsensitiveContains(text) }
    /// Stops it and waits until its bytes are kept.
    func stop() async { task?.cancel(); await task?.value }
    func cancel() { task?.cancel() }
}

extension CLI {
    // MARK: what is known

    /// Reads this Mac: its memory with the model in use out of the way, the files here and what llama.cpp loads.
    func readDiscoverMac() async {
        let shelf = discover
        LeastUsed.learn(home: shelf.home)
        let memory = CardMemory.now(loaded: loaded.servers.map(\.use))
        let read = await Task.detached { (files: ModelLibrary.look(), loads: DiscoverHere.loads(runtime: LlamaRuntime.find()), graphics: Gpu.read().adapters.first?.name ?? "") }.value
        shelf.lines.graphics = read.graphics
        shelf.lines.running = { [weak self] path in self?.loaded.file(path)?.setup }
        shelf.lines.memory = memory
        shelf.lines.here = discoverHere(memory, files: read.files, loads: read.loads)
    }
    /// This Mac as Discover judges by it, right now and, where that gives back enough to speak of, with nothing else open.
    private func discoverHere(_ memory: CardMemory, files: [LocalModel], loads: ((String) -> Bool?)?) -> DiscoverHere {
        let used = server, inUse = used?.modelPath, reader = discover.reader, home = discover.home
        let stopping = [inUse].compactMap { $0 }, open = LeastUsed.open(memory, stopping: stopping, home: home)
        var here = DiscoverHere(memory: memory.reading(stopping: stopping), files: files, inUse: inUse, context: used?.setup.context, loads: loads, known: reader.known)
        here.open = open?.reading(stopping: stopping)
        here.checking = reader.checking
        here.own = { file in
            let paths = [file.path, inUse].compactMap { $0 }, record = ModelRecords.record(ModelRecords.key(file: file.path), home: home)
            return DiscoverOwn(profile: ModelMemory.read(file), record: record, memory: memory.reading(stopping: paths), open: open?.reading(stopping: paths))
        }
        return here
    }
    /// What other programs hold changes while the browser is open. A reading that hardly moved changes nothing.
    private func followMemory(_ browser: DiscoverBrowser) {
        LeastUsed.learn(home: discover.home)
        let shown = browser.lines.memory, here = browser.lines.here
        let next = CardMemory.steady(shown, CardMemory.now(loaded: loaded.servers.map(\.use)))
        if next != shown { browser.remember(next, discoverHere(next, files: here.files, loads: here.loads)) }
    }

    static func discoverTrouble(_ error: Error) -> String { error is HubBusy ? DiscoverWords.busy : DiscoverWords.silent }
    private static func isOld(_ day: DiscoverDay?) -> Bool { day?.old(Date()) ?? true }
    private static func byTrend(_ day: DiscoverDay) -> [DiscoverModel] { day.models.sorted { $0.trending > $1.trending } }

    /// Works out what models need, for the builds that are shown first or for every one. On a slow line it ends after a minute:
    /// what is known by then is shown, the rest the next time.
    func learnDiscover(_ models: [DiscoverModel], most: Int, every: Bool = false) async throws {
        let reader = discover.reader, here = discover.lines.here
        try await busy(DiscoverWords.workingOut(0, of: 1)) { progress in
            let far: () -> Void = { progress(DiscoverWords.workingOut(models.filter(reader.checking).count, of: models.count)) }
            do {
                try await CLI.within(seconds: 60) {
                    await reader.learn(models, most: most, builds: { here.toRead($0, every: every) }, longest: 40, changed: far)
                    if every { _ = await CLI.measureFiles(of: models, here) }
                }
            } catch is DiscoverSlow {}
            try Task.checkCancellation()
        }
        discover.lines.forget()
    }
    /// The builds of a model that was opened and are here: the engine is asked about them as about the others, so the list
    /// doesn't set an exact figure beside a guess. True when there are new figures.
    static func measureFiles(of models: [DiscoverModel], _ here: DiscoverHere) async -> Bool {
        guard let runtime = LlamaRuntime.find() else { return false }
        var new = false
        for file in here.files where file.startable && !file.transformers && models.contains(where: { Discover.isFile($0, file) }) {
            if Task.isCancelled { break }
            new = await ModelNeeds.measureFew(file, profile: ModelMemory.read(file), runtime: runtime) != nil || new
        }
        return new
    }
    /// The day's list: from this Mac when it is fresh, else read again. The old one stays when that fails, and only what
    /// couldn't be read is asked for again.
    private func readDiscoverDay() async throws {
        let lines = discover.lines, reader = discover.reader
        if lines.day == nil { lines.day = reader.saved() }
        lines.problem = ""
        do {
            if CLI.isOld(lines.day) {
                lines.day = try await busy(DiscoverWords.readingList) { progress in
                    try await reader.day { models, total in progress(DiscoverWords.arriving(models.count, total)) }
                }
            } else if let day = lines.day, day.models.contains(where: \.missed) {
                lines.day = try await busy("Reading what was missing") { _ in try await reader.mend(day) }
            }
        } catch {
            if CLI.wasCancelled(error) { throw CancellationError() }
            lines.problem = CLI.discoverTrouble(error)
        }
    }
    /// What was missing of a model is read again; what is known of it stays when that fails.
    /// `asked` is also a repository of builds, which is then the one to read again.
    private func wholeModel(_ m: DiscoverModel, asked: String) async throws -> DiscoverModel {
        guard m.missed else { return m }
        let shelf = discover, reader = shelf.reader
        do {
            guard let read = try await busy("Reading the builds on Hugging Face", { _ in try await reader.model(asked) }), !read.unread || m.unread else { return m }
            if let day = shelf.lines.day, read.id.caseInsensitiveCompare(asked) == .orderedSame { shelf.lines.day = reader.with(day, [read]) }
            shelf.listed = shelf.listed.map { $0.id.caseInsensitiveCompare(m.id) == .orderedSame ? read : $0 }
            shelf.lines.forget()
            return read
        } catch {
            if CLI.wasCancelled(error) { throw CancellationError() }
            return m
        }
    }
    static func wasCancelled(_ error: Error) -> Bool { error is CancellationError || (error as? URLError)?.code == .cancelled }

    /// The model a number of the last list or an OWNER/NAME means, with its builds' needs read; nil says why on the screen.
    private func discovered(_ word: String) async throws -> DiscoverModel? {
        let shelf = discover, reader = shelf.reader
        var model: DiscoverModel?
        if let number = Int(word) {
            guard !shelf.listed.isEmpty else { throw MasonError(DiscoverCommand.nothingListed) }
            guard (1...shelf.listed.count).contains(number) else { throw MasonError("The last list has 1 to \(shelf.listed.count).") }
            model = shelf.listed[number - 1]
        } else {
            model = shelf.opened[word.lowercased()] ?? (shelf.listed + (shelf.lines.day?.models ?? [])).first { $0.id.lowercased() == word.lowercased() }
            if model == nil {
                do { model = try await busy("Reading " + DiscoverText.plain(word)) { _ in try await reader.model(word) } }
                catch {
                    if CLI.wasCancelled(error) { throw CancellationError() }
                    Term.line()
                    Term.line("  " + Term.paint(Term.yellow, CLI.discoverTrouble(error)))
                    Term.line("  " + shelf.lines.againLine(word))
                    return nil
                }
            }
        }
        guard let known = model else {
            Term.line(Term.paint(Term.yellow, "  " + DiscoverWords.missing + ". ") + Term.paint(Term.dim, DiscoverText.plain(word) + " isn’t on Hugging Face."))
            return nil
        }
        let read = try await wholeModel(known, asked: Int(word) == nil ? word : known.id)
        if Int(word) == nil, !read.missed { shelf.opened[word.lowercased()] = read }
        try await learnDiscover([read], most: 1, every: true)
        return read
    }

    // MARK: /discover

    /// /discover, /discover TEXT, /discover N [builds] and /discover get N [BUILD].
    func discoverCommand(_ rest: String, waits: Bool = !Term.interactive) async throws { _ = try await runDiscover(DiscoverCommand.parse(rest), typed: rest, waits: waits) }

    /// For mason discover and /discover in a chat: a session that is never saved, because Discover only needs what the
    /// models commands use.
    static func forDiscover() throws -> CLI {
        let store = try SessionStore(lazily: true)
        let folder = store.folder.deletingLastPathComponent().appendingPathComponent("cli/discover")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        return CLI(store: store, workspace: try Workspace(path: folder.path), session: Session(workspace: folder.path))
    }

    /// False when there was nothing to show. `waits` keeps a download in the foreground until it is done.
    private func runDiscover(_ command: DiscoverCommand, typed: String, waits: Bool) async throws -> Bool {
        let shelf = discover, lines = shelf.lines, reader = shelf.reader
        await readDiscoverMac()
        switch command {
        case .day:
            try await readDiscoverDay()
            if let day = lines.day { try await learnDiscover(CLI.byTrend(day), most: DiscoverReader.dayModels) }
            let printed = lines.printDay(width: Term.width)
            printLines(printed.lines); shelf.listed = printed.listed
            return lines.day != nil
        case .search(let ask):
            try await readDiscoverDay()
            try await searchDiscover(ask, typed: typed.trimmingCharacters(in: .whitespaces))
            return true
        case .details(let word), .builds(let word):
            if lines.day == nil { lines.day = reader.saved() }
            guard let model = try await discovered(word) else { return false }
            var every = false
            if case .builds = command { every = true }
            printLines(lines.printDetails(model, listed: shelf.listed, every: every, width: Term.width))
            return true
        case .get(let word, let name):
            if lines.day == nil { lines.day = reader.saved() }
            guard let model = try await discovered(word) else { return false }
            return try await getDiscovered(model, name, waits: waits)
        }
    }

    func printLines(_ printed: [String]) { for line in printed { Term.line(line) } }

    /// What matches on the day's list is there at once; what Hugging Face has besides comes under it.
    private func searchDiscover(_ ask: DiscoverAsk, typed: String) async throws {
        let shelf = discover, lines = shelf.lines, reader = shelf.reader, day = lines.day, width = Term.width
        var search = DiscoverSearch(), listed: [DiscoverModel] = []
        search.start(ask)
        let first = lines.hits(search), near = (first.today + first.close).map(\.model)
        if !near.isEmpty { try await learnDiscover(near, most: 6) }
        printLines(lines.searchHead(ask))
        printLines(lines.searchToday(lines.hits(search), listed: &listed, width: width))
        shelf.listed = listed
        // The heading stands while it is asked, and goes again when there is nothing under it.
        let above = (listed.isEmpty ? [] : [""]) + ["  " + Term.paint(Term.bold, DiscoverWords.more)]
        do {
            search.found = try await busy(DiscoverWords.searching, above: above) { _ in try await CLI.within(seconds: 60) { try await reader.search(ask, day: day) } }
            let hits = lines.hits(search), rest = (hits.more + hits.close).map(\.model)
            if !rest.isEmpty { try await learnDiscover(rest, most: 6) }
        } catch is DiscoverSlow { search.problem = DiscoverWords.slow }
        catch { if CLI.wasCancelled(error) { throw CancellationError() }; search.problem = CLI.discoverTrouble(error) }
        printLines(lines.searchRest(search, lines.hits(search), typed: typed, listed: &listed, width: width))
        shelf.listed = listed
    }

    private func getDiscovered(_ m: DiscoverModel, _ named: String, waits: Bool) async throws -> Bool {
        let lines = discover.lines, name = DiscoverText.plain(Discover.title(m.id))
        var chosen: HubBuild?
        if !named.isEmpty, !Discover.runnable(m.build).isEmpty {
            chosen = lines.build(m, named: named)
            if chosen == nil { Term.line("  " + lines.noBuild(m, named: named)); return false }
        }
        if let refused = lines.refused(m, chosen) { Term.line("  " + (refused.good ? refused.text : Term.paint(Term.yellow, refused.text))); return refused.good }
        guard let repository = m.build, let build = chosen ?? lines.fit(m).build else { return false }
        if let going = getting, going.isRunning { throw MasonError(CLI.oneAtATime(going.name)) }
        let newer = ModelSwap.replacing(build, reader: repository.projectorForDownload, of: repository)
        let said = "  " + Term.paint(Term.bold, newer.map { "Getting the newer version of \(name), \(ModelsWords.gb($0.fetch))." } ?? "Getting \(name), \(ModelsWords.gb(m.bytes(build))).")
        guard waits else {
            Term.line(said + Term.paint(Term.dim, " Keep working, Mason says when it’s ready."))
            Term.line(Term.paint(Term.dim, "  /models shows how far it is, /models pause pauses it."))
            getting = BackgroundDownload(name, build, from: repository) { [weak self] end in self?.sayEnded(name, end) }
            return true
        }
        Term.line(said)
        let going = BackgroundDownload(name, build, from: repository)
        let end: BackgroundDownload.End? = try? await busy("Getting " + name, stop: "Esc to pause") { progress in
            while going.isRunning {
                do { try await Task.sleep(nanoseconds: 200_000_000) } catch { await going.stop(); break }
                let now = going.progress
                progress("Getting \(name) · \(Int(now.fraction * 100))% · " + now.line)
            }
            return going.end ?? .paused
        }
        for line in CLI.ended(name, end ?? .paused, going) { Term.line(line) }
        listed = []
        if case .ready? = end { return true }
        return false
    }
    static func oneAtATime(_ name: String) -> String { "\(name) is still downloading, and one download runs at a time." }

    /// What the end of a download says.
    private static func ended(_ name: String, _ end: BackgroundDownload.End, _ going: BackgroundDownload?) -> [String] {
        switch end {
        case .ready(let file): return ["  " + Term.paint(Term.green, "✓ \(name) is ready.") + Term.paint(Term.dim, " /models start " + DiscoverText.plain(file.deletingPathExtension().lastPathComponent))]
        case .stopped(let why): return ["  " + Term.paint(Term.yellow, "The download of \(name) stopped. ") + Term.paint(Term.dim, why + " /models resume tries again.")]
        case .paused:
            let now = going?.progress
            return ["  " + Term.paint(Term.yellow, now.map { PartialDownloads.pausedLine(received: $0.received, total: $0.total) } ?? "Paused") + Term.paint(Term.dim, " · /models resume continues it · /models cancel deletes it")]
        }
    }
    /// Says once, above the prompt, that a download is ready or stopped.
    private func sayEnded(_ name: String, _ end: BackgroundDownload.End) {
        if case .paused = end { return }
        listed = []
        let waiting = current.value == nil
        if waiting { Term.line() }
        for line in CLI.ended(name, end, nil) { Term.line(line) }
        if waiting { Term.write(prompt) }
    }
    /// /models pause while a download goes on in the background.
    func stopGettingNow(_ going: BackgroundDownload) {
        going.cancel()
        for line in CLI.ended(going.name, .paused, going) { Term.line(line) }
    }
    /// Leaving: a download that is running stops, and continues with /models resume.
    func stopGetting() async {
        guard let going = getting, going.isRunning else { return }
        await going.stop()
        if case .paused? = going.end { for line in CLI.ended(going.name, .paused, going) { Term.line(line) } }
    }

    struct DiscoverSlow: Error {}
    /// The answer, or DiscoverSlow once the time is up.
    static func within<T: Sendable>(seconds: Double, _ work: @escaping @Sendable () async throws -> T) async throws -> T {
        try await withThrowingTaskGroup(of: T.self) { group in
            group.addTask { try await work() }
            group.addTask { try await Task.sleep(nanoseconds: UInt64(seconds * 1e9)); throw DiscoverSlow() }
            defer { group.cancelAll() }
            return try await group.next()!
        }
    }

    // MARK: mason discover

    /// mason discover [TEXT]: the full-screen browser, or printed lists for text, a pipe or a small window.
    static func startDiscover(_ arguments: [String]) async -> Int32 {
        do {
            if arguments.contains(where: { $0.hasPrefix("--") }) { throw MasonError("Use mason discover, mason discover TEXT, or mason discover get OWNER/NAME.") }
            let typed = arguments.joined(separator: " "), command = try DiscoverCommand.parse(typed)
            let cli = try CLI.forDiscover()
            cli.discover.lines.outside = true
            cli.watchInterrupts()
            let window = Term.window, terminal = Term.interactive && ProcessInfo.processInfo.environment["TERM"] != "dumb"
            if command == .day, terminal, window.width >= DiscoverBrowser.leastWidth, window.height >= DiscoverBrowser.leastHeight {
                await cli.browseDiscover()
                return 0
            }
            return try await cli.runDiscover(command, typed: typed, waits: true) ? 0 : 1
        } catch is CancellationError { Term.line(Term.paint(Term.yellow, "  Cancelled.")); return 0 }
        catch {
            Term.complain((error as? MasonError)?.description ?? error.localizedDescription)
            return 1
        }
    }

    /// The full-screen browser. One loop draws and reads keys; what is read from Hugging Face arrives in an inbox the loop
    /// looks at, so nothing else touches the browser.
    private func browseDiscover() async {
        let shelf = discover, reader = shelf.reader, lines = shelf.lines, browser = DiscoverBrowser(lines: lines), inbox = Inbox()
        Term.enterFullScreen()
        defer { Term.restore() }
        Term.screen(["", "  " + Term.paint(Term.bold, "Discover")])
        await readDiscoverMac()

        var tasks: [Task<Void, Never>] = [], asking: Task<Void, Never>?
        func later(_ work: @escaping () async -> Void) { tasks.append(Task { await work() }) }
        browser.work.readDay = {
            if lines.day == nil { lines.day = reader.saved() }
            let before = lines.day, old = CLI.isOld(before)
            guard old || before?.models.contains(where: \.missed) == true else { inbox.put { browser.dayRead(nil) }; return }
            later {
                do {
                    let day: DiscoverDay
                    if let before, !old { day = try await reader.mend(before) }
                    // An earlier list stays until the new one is whole; without one, models show as they arrive.
                    else { day = try await reader.day { models, total in inbox.put { browser.dayArriving(models, of: total) } } }
                    inbox.put { browser.dayRead(day) }
                }
                catch { let why = CLI.discoverTrouble(error); inbox.put { browser.dayRead(nil, problem: why) } }
            }
        }
        browser.work.learn = { models, most, every in
            let here = lines.here
            later {
                await reader.learn(models, most: most, builds: { here.toRead($0, every: every) }, longest: every ? nil : 60) { inbox.put { lines.forget() } }
                if every, await CLI.measureFiles(of: models, here) { inbox.put { lines.forget() } }
            }
        }
        browser.work.keep = { reader.with($0, [$1]) }
        browser.work.stopSearch = { asking?.cancel() }
        browser.work.search = { ask in
            asking?.cancel()
            let day = lines.day
            asking = Task {
                do { let found = try await CLI.within(seconds: 60) { try await reader.search(ask, day: day) }; if !Task.isCancelled { inbox.put { browser.found(found, for: ask) } } }
                catch {
                    guard !Task.isCancelled else { return }
                    let why = error is DiscoverSlow ? DiscoverWords.slow : CLI.discoverTrouble(error)
                    inbox.put { browser.found(nil, problem: why, for: ask) }
                }
            }
        }
        browser.work.readModel = { id in
            later {
                do { let model = try await reader.model(id); inbox.put { browser.modelRead(id, model) } }
                catch { if !CLI.wasCancelled(error) { inbox.put { browser.modelRead(id, nil, answered: false) } } }
            }
        }
        browser.work.open = { url in if !CLI.openPage(url) { browser.note = url.absoluteString } }
        browser.work.get = { [unowned self] model, build in
            if let refused = lines.refused(model, build) { return refused.text }
            if let going = getting, going.isRunning { return CLI.oneAtATime(going.name) }
            guard let repository = model.build, let build = build ?? lines.fit(model).build else { return "" }
            getting = BackgroundDownload(DiscoverText.plain(Discover.title(model.id)), build, from: repository)
            return ""
        }
        browser.start()

        var bytes: [UInt8] = [], drawn: [String] = [], frame = 0, looked = Date()
        while !browser.quit {
            for work in inbox.take() { work() }
            browser.tick()
            if Date().timeIntervalSince(looked) >= 4 { looked = Date(); followMemory(browser) }
            if let going = getting {
                browser.download = going.isRunning ? going.progress : nil
                if let end = going.end {
                    getting = nil
                    switch end {
                    case .ready(let file):
                        browser.note = "\(going.name) is ready. Start it with mason, /models start \(DiscoverText.plain(file.deletingPathExtension().lastPathComponent))."
                        await readDiscoverMac()
                    case .stopped(let why): browser.note = "The download of \(going.name) stopped. \(why) Press g to try again."
                    case .paused: break
                    }
                }
            }
            let window = Term.window, page = browser.draw(width: window.width, height: window.height, frame: frame)
            if page != drawn { drawn = page; Term.screen(page) }
            // Waits up to a tenth of a second for a key, which is also the spinner's pace.
            guard let typed = Term.typed() else { break }
            frame += 1
            bytes += typed
            for key in DiscoverKey.read(&bytes, last: typed.isEmpty) { browser.press(key) }
        }
        Term.restore()
        asking?.cancel(); tasks.forEach { $0.cancel() }
        await stopGetting()
    }

    /// Work for the loop, from any task.
    private final class Inbox: @unchecked Sendable {
        private let lock = NSLock()
        private var waiting: [() -> Void] = []
        func put(_ work: @escaping () -> Void) { lock.lock(); waiting.append(work); lock.unlock() }
        func take() -> [() -> Void] { lock.lock(); defer { waiting = []; lock.unlock() }; return waiting }
    }

    /// Opens a page in the browser; false when that isn't possible.
    private static func openPage(_ url: URL) -> Bool {
        let program = Process()
        #if canImport(Darwin)
        program.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        #else
        program.executableURL = URL(fileURLWithPath: "/usr/bin/xdg-open")
        #endif
        program.arguments = [url.absoluteString]
        program.standardOutput = FileHandle.nullDevice; program.standardError = FileHandle.nullDevice
        return (try? program.run()) != nil
    }
}
