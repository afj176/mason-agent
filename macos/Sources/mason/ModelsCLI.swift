import Foundation
import MasonCore

// /models as the Models page says it (docs/design/models-page.md): the model in use, the files on this computer,
// suggested downloads, the coding test and the connections, in the page's own words.
extension CLI {
    /// /models: the model in use with its memory and settings, then the other loaded ones.
    func modelsSummary() async throws {
        loaded.dropStopped()
        Term.line()
        if let going = getting, going.isRunning { Term.line("  Getting " + going.name + "  " + discover.lines.progress(going.progress, 24) + Term.paint(Term.dim, "  ·  /models pause")); Term.line() }
        guard let endpoint else {
            Term.line("  " + Term.paint(Term.bold, ModelsWords.noModel))
            Term.line(Term.paint(Term.dim, "  /models start NUMBER loads one · /models picks suggests downloads for this Mac"))
            return
        }
        if let running = server {
            let file = running.model
            let card = ModelCard(name: file.displayName, path: file.path, setup: running.setup, running: running.setup, inUse: (file.displayName, file.path),
                                 memory: CardMemory.now(loaded: loaded.servers.map(\.use)), profile: ModelMemory.read(file),
                                 record: ModelRecords.record(ModelRecords.key(file: file.path), home: home),
                                 graphics: Gpu.read().adapters.first?.name ?? "", packs: !file.transformers)
            let facts = [ModelPrecision.label(file), ModelsWords.gb(file.bytes), "In use"].filter { !$0.isEmpty }.joined(separator: " · ")
            Term.line("  " + Term.paint(Term.green, "● ") + Term.paint(Term.bold, card.name) + Term.paint(Term.dim, "  " + facts))
            if let warning = ModelPrecision.of(file)?.warning { Term.line("  " + Term.paint(Term.yellow, warning)) }
            let marks = AbilityMarks.of(ModelAbilities.fromFile(file, home: home))
            Term.line("  " + marks.map { Term.paint($0.has ? Term.green : Term.dim, $0.has ? "✓ " : "✕ ") + $0.text }.joined(separator: "   "))
            // The size in view as the Models page says it: the size, then coding, placement and memory.
            let view = card.sizeView
            Term.line(Term.paint(Term.dim, "  " + ([view.headline] + view.lines.map(\.text)).joined(separator: " · ")))
            if let note = card.barNote { Term.line(Term.paint(Term.dim, "  " + note)) }
        } else {
            Term.line("  " + Term.paint(Term.green, "● ") + Term.paint(Term.bold, endpointName) + Term.paint(Term.dim, "  Connected · " + hostAndPort(endpoint.url)))
        }
        if let speed = session.tokensPerSecond, speed > 0 { Term.line(Term.paint(Term.dim, "  Last run \(ModelsWords.speed(speed))")) }
        for other in loaded.servers where other.endpoint != endpoint {
            Term.line("  " + Term.paint(Term.dim, "● ") + other.model.displayName + Term.paint(Term.dim, "  Loaded · \(ModelMemory.label(other.context)) · \(ModelsWords.gb(other.use.bytes)) · /model switches to it"))
        }
    }

    /// /models stop [NAME]: the model in use, or the named one. Another loaded model takes over when there is one.
    func unload(_ name: String) throws {
        loaded.dropStopped()
        guard !loaded.servers.isEmpty else { Term.line(Term.paint(Term.dim, "  This session has not loaded a model.")); return }
        let chosen: ModelServer
        if name.isEmpty {
            guard let server else { throw MasonError("\(endpointName) was not loaded here. Use /models stop NAME: " + loaded.servers.map(\.model.name).joined(separator: ", ") + ".") }
            chosen = server
        } else { chosen = loaded.servers[try pickModel(name, names: loaded.servers.map(\.model.name))] }
        let inUse = chosen.endpoint == endpoint
        loaded.stop(chosen.modelPath)
        Term.line(Term.paint(Term.dim, "  Unloaded \(chosen.model.name)."))
        guard inUse else { return }
        if let next = loaded.next { use(next.endpoint, name: next.model.name); Term.line("  Model: " + Term.paint(Term.bold, endpointName)) }
        else { endpoint = nil; endpointName = "" }
    }

    private func modelPage<T>(_ items: [T], _ page: Int, _ size: Int) throws -> ArraySlice<T> {
        let pages = max(1, (items.count + size - 1) / size)
        guard (1...pages).contains(page) else { throw MasonError("Choose a page from 1 to \(pages).") }
        if pages > 1 { Term.line(Term.paint(Term.dim, "  Page \(page) of \(pages) · --page NUMBER")) }
        return items.dropFirst((page - 1) * size).prefix(size)
    }

    /// /models library [--images]: every file here, what it can do and how much context fits.
    func modelsLibrary(images: Bool, page: Int) async throws {
        let memory = CardMemory.now(loaded: loaded.servers.map(\.use)), inUse = server?.modelPath
        let found = try await busy("Looking for models on this computer") { _ -> [(model: LocalModel, images: String, fit: ContextFit)] in
            let home = self.home
            return ModelLibrary.look().map { model in
                let fit = model.cannotRun == nil ? ContextFit.of(ModelMemory.read(model), memory: memory.reading(stopping: [model.path, inUse].compactMap { $0 })) : ContextFit.none
                return (model, AbilityMarks.images(model, declared: ModelAbilities.fromFile(model, home: home)), fit)
            }
        }
        Term.line()
        let folders = LibraryFolder.list(found.map(\.model), places: .load(home: home))
        Term.line("  " + Term.paint(Term.bold, "Files") + Term.paint(Term.dim, " · " + LibraryFolder.summary(folders)))
        for folder in folders.dropFirst() where folder.count > 0 { Term.line(Term.paint(Term.dim, "  \(folder.name) · \(folder.line)")) }
        Term.line()
        let shown = images ? found.filter { $0.images == "Yes" && $0.model.startable } : found
        listed = shown.map(\.model)
        if shown.isEmpty {
            Term.line(Term.paint(Term.dim, images ? "  None of the models here reads images. /models search vision looks on Hugging Face." : "  No model files were found on this Mac. /models picks suggests downloads."))
            return
        }
        func column(_ text: String, _ width: Int) -> String { Term.clip(text, width - 1).padding(toLength: width, withPad: " ", startingAt: 0) }
        Term.line(Term.paint(Term.dim, "   #  " + column("Model", 40) + column("Reads images", 14) + column("Context that fits", 19) + column("Coding test", 14) + "Size"))
        let records = ModelRecords.load(home: home).models, runtime = LlamaRuntime.find()
        let visible = try modelPage(shown, page, 6)
        for index in visible.indices {
            let row = visible[index], model = row.model
            let tone = row.fit.tone == .fits && !row.fit.tight ? Term.green : row.fit.tone == .unknown ? Term.dim : Term.yellow
            let state = model.path == inUse ? "  In use" : loaded.file(model.path) == nil ? "" : "  Loaded"
            let test = CodingTestWords.cell(model, record: records[ModelRecords.key(file: model.path)])
            let name = Term.paint(Term.dim, String(index + 1).leftPad(4)) + "  " + Term.paint(Term.bold, column(model.name, 40))
            Term.line(name + column(row.images, 14) + Term.paint(tone, column(row.fit.text, 19)) + Term.paint(Term.dim, column(test, 14)) + ModelsWords.gb(model.bytes) + Term.paint(Term.green, state))
            if let why = model.cannotRun { Term.line(Term.paint(Term.dim, "        " + why)) }
            else if !model.transformers, let why = RuntimeGate.check(model, runtime: runtime).text { Term.line(Term.paint(Term.yellow, "        " + why)) }
        }
        Term.line(Term.paint(Term.dim, "  /models start NUMBER loads one · add --alongside to keep the one in use · /models info NUMBER says more"))
    }

    /// The end of /models: where Files and Engine stand, as the panels on the Models page say it, and the command for each.
    func modelsFoot() {
        let runtime = LlamaRuntime.find(), status = RuntimeCheck.status(RuntimeCheck.load(home: home), runtime: runtime)
        let engine = EngineFacts(installed: runtime != nil, build: runtime.flatMap { LlamaRuntime.build(at: $0) }, current: status == .current,
                                 update: Preferences.load().llamaServer == nil ? status.available?.tag : nil)
        let coming = getting.flatMap { $0.isRunning ? $0.progress : nil }.map { [DownloadJob(.running(fraction: $0.fraction), received: $0.received, total: $0.total)] } ?? []
        let runs = listed.filter { $0.role != .projector && $0.cannotRun == nil }
        let disk = ModelPanels.disk(free: ModelLibrary.freeSpace(ModelLibrary.downloadFolder), coming: DownloadJob.coming(coming), models: runs.map(\.bytes))
        let feet = ModelPanels.foot(LibraryFolder.list(listed, places: .load(home: home)), disk: disk, engine: engine)
        let wide = feet.map(\.text.count).max() ?? 0
        Term.line()
        for foot in feet {
            let end = foot.end.isEmpty ? "" : Term.paint(Term.dim, " · ") + Term.paint(foot.warn ? Term.yellow : Term.dim, foot.end)
            Term.line("  " + Term.paint(Term.bold, foot.name) + Term.paint(Term.dim, " · " + foot.line) + end + String(repeating: " ", count: wide - foot.text.count + 4) + Term.paint(Term.dim, foot.command))
        }
    }

    /// /models picks: models ranked to this Mac, then how your models do on the coding test.
    func modelsPicks(smallest: Bool, page: Int) async throws {
        let graphics = MemoryFit.budgetBytes, memory = Int64(ProcessInfo.processInfo.physicalMemory)
        let candidates = try await busy("Reading Mason's picks on Hugging Face") { progress in await ModelPicks.read(progress: progress) }
        let local = ModelLibrary.look()
        let families = ModelPicks.familyRecords(local, records: ModelRecords.load().models)
        let picks = ModelPicks.choose(candidates, graphics: graphics, memory: memory, families: families)
        Term.line()
        Term.line(Term.paint(Term.dim, "  THIS MAC · ") + "\(MacMemory.read().processor ? MemoryReading.system : MemoryReading.shared) · \(ModelsWords.gb(memory)) · \(LlamaRuntime.backend)" + Term.paint(Term.dim, " · available for a model about \(ModelsWords.gb(graphics))"))
        Term.line()
        if picks.isEmpty { Term.line(Term.paint(Term.yellow, "  " + ModelPicks.emptyMessage(candidates) + " /models search TEXT looks on Hugging Face.")) }
        let displayed = smallest ? picks.sorted { $0.bytes < $1.bytes } : picks
        for pick in try modelPage(displayed, page, 5) {
            let onThisPC = local.contains { $0.path.hasSuffix("/" + URL(fileURLWithPath: pick.build.file).lastPathComponent) }
            Term.line("  " + Term.paint(Term.bold, pick.name) + Term.paint(Term.dim, "  " + pick.detail) + (pick == picks.first ? " · TOP PICK" : ""))
            Term.line(Term.paint(pick.fit.green ? Term.green : Term.yellow, "  About \(ModelsWords.gb(pick.estimatedBytes)) at \(ModelsWords.k(pick.context)) context · " + pick.declares + (pick.projector != nil ? " · Picture reader included" : "")))
            Term.line(Term.paint(Term.dim, onThisPC ? "  On this Mac · /models library" : "  /models download \(pick.repository) " + URL(fileURLWithPath: pick.build.file).lastPathComponent))
            Term.line()
        }
        Term.line(Term.paint(Term.dim, "  " + ModelsWords.picksFootnote))
        Term.line()
    }

    /// How your models do on Mason's coding test.
    func printTestTable(_ local: [LocalModel], page: Int) throws {
        Term.line("  " + Term.paint(Term.bold, ModelsWords.testTitle))
        Term.line(Term.paint(Term.dim, "  " + ModelsWords.testNote))
        Term.line(Term.paint(Term.dim, "  " + "MODEL".padding(toLength: 40, withPad: " ", startingAt: 0) + "FINISHED".padding(toLength: 16, withPad: " ", startingAt: 0) + "TOOL CALLS".padding(toLength: 24, withPad: " ", startingAt: 0) + "TESTS".padding(toLength: 14, withPad: " ", startingAt: 0) + "SPEED"))
        let records = ModelRecords.load(home: home).models
        let measured = local.compactMap { model in records[ModelRecords.key(file: model.path)]?.jobs.test.map { (bytes: model.bytes, seconds: $0.seconds) } }
        listed = local.filter(\.startable)
        let visible = try modelPage(listed, page, 6)
        for i in visible.indices {
            let model = visible[i]
            let name = Term.clip("\(i + 1)  \(model.name)", 38).padding(toLength: 40, withPad: " ", startingAt: 0)
            if let test = records[ModelRecords.key(file: model.path)]?.jobs.test {
                Term.line("  " + name + Term.paint(test.finished ? Term.green : Term.yellow, ModelTest.finished(test).padding(toLength: 16, withPad: " ", startingAt: 0))
                          + ModelTest.tools(test).padding(toLength: 24, withPad: " ", startingAt: 0) + ModelTest.tests(test).padding(toLength: 14, withPad: " ", startingAt: 0) + ModelTest.speed(test))
                if !test.failedScenarios.isEmpty { Term.line("      Failed · " + test.failedScenarios.joined(separator: ", ")) }
            } else {
                Term.line("  " + name + Term.paint(Term.dim, ModelsWords.notTested.padding(toLength: 54, withPad: " ", startingAt: 0)) + ModelTest.testButton(bytes: model.bytes, measured: measured) + Term.paint(Term.dim, ": /models test " + String(i + 1)))
            }
        }
    }

    /// /models test [name]: runs Mason's coding test on the model in use, or loads the named one first.
    func modelsTest(_ name: String) async throws {
        var wanted = server?.model
        if !name.isEmpty {
            if listed.isEmpty { listed = ModelLibrary.look().filter { $0.role != .projector } }
            if let n = Int(name) {
                wanted = n >= 1 && n <= listed.count ? listed[n - 1] : nil
            } else {
                let matches = listed.filter { $0.startable && $0.name.localizedCaseInsensitiveContains(name) }
                let exact = matches.filter { $0.name.caseInsensitiveCompare(name) == .orderedSame }
                let choices = exact.isEmpty ? matches : exact
                guard choices.count <= 1 else { throw MasonError("Multiple matches. Use /models test NUMBER from /models library.") }
                wanted = choices.first
            }
        }
        guard let file = wanted, file.startable else {
            throw MasonError("Choose a model Mason can run from /models library.")
        }
        if server?.modelPath != file.path || server?.isRunning != true {
            if let running = loaded.file(file.path), running.isRunning { use(running.endpoint, name: file.name) }
            else { guard try await start(file) else { return } }
        }
        guard let server, server.isRunning, server.model.path == file.path, let endpoint, endpoint.url == server.endpoint.url,
              !endpoint.isRemote, let client = try? OpenAIClient(server.endpoint) else { throw MasonError("Load a local model with /models start NUMBER first.") }
        let key = ModelRecords.key(file: file.path)
        let shown = file.name
        Term.line("  " + Term.paint(Term.bold, "Mason's coding test · \(shown)") + Term.paint(Term.dim, " · the chores project, 4 checks, in a temp folder"))
        let home = self.home
        let test = try await busy("Running the coding test") { progress in
            try await ModelTest.run(model: client, key: key, name: shown, home: home) { step in progress(step.text) }
        }
        Term.line("  " + Term.paint(test.finished ? Term.green : Term.yellow, (test.finished ? "✓ " : "✗ ") + "Finished " + ModelTest.finished(test))
                  + Term.paint(Term.dim, " · tool calls " + ModelTest.tools(test) + " · " + ModelTest.tests(test) + " · " + ModelTest.speed(test)))
        if !test.failedScenarios.isEmpty { Term.line("  Failed · " + test.failedScenarios.joined(separator: ", ")) }
        Term.line(Term.paint(Term.dim, "  Saved on this model's record. /models tests compares your models."))
    }

    /// /models connections: servers already running on this computer, and the ones you added.
    func modelsConnections(_ argument: String) async throws {
        if argument.lowercased().hasPrefix("add ") {
            try Connections.add(String(argument.dropFirst(4)), home: home)
            Term.line(Term.paint(Term.green, "  ✓ ") + "Added. Only this computer can be reached.")
        }
        let rows = try await busy("Asking the servers on this computer") { _ in await ConnectionRow.read(added: Connections.load(home: self.home)) }
        Term.line()
        Term.line("  " + Term.paint(Term.bold, "Connections") + Term.paint(Term.dim, " · Model servers already running on this PC. Mason finds the common ones; only this computer can be reached."))
        for row in rows {
            Term.line("  " + row.name.padding(toLength: 12, withPad: " ", startingAt: 0) + Term.paint(Term.dim, Term.clip(row.line, 50).padding(toLength: 52, withPad: " ", startingAt: 0))
                      + Term.paint(row.answered == nil ? Term.dim : Term.green, row.state))
        }
        Term.line(Term.paint(Term.dim, "  /models connections add http://127.0.0.1:PORT adds one · /model lists the models they serve"))
    }
}
