import Foundation
import MasonCore

// /models as the Models page draws it (docs/design/models-page.md): the In use summary, picks for this Mac, the
// library by job, the coding test and the connections, in the page's own words.
extension CLI {
    /// /models: the model in use, its state, the memory line, what it can do, and the jobs.
    func modelsSummary() async throws {
        let models = try await busy("Looking for models on this computer") { _ in ModelLibrary.scan() }
        listed = models.filter { $0.role != .projector }
        Term.line()
        guard let endpoint else {
            Term.line("  " + Term.paint(Term.bold, ModelsWords.noModel))
            Term.line(Term.paint(Term.dim, "  /models picks suggests one for this Mac · /models library lists the ones here · /models start NUMBER loads one"))
            return
        }
        let file = server?.model
        let name = file?.name ?? endpointName
        let key = file.map { ModelRecords.key(file: $0.path) } ?? ModelRecords.key(endpoint: endpoint)
        let record = ModelRecords.record(key, home: home)
        Term.line(Term.paint(Term.green, "  ● ") + Term.paint(Term.dim, ModelsWords.stateLine(answered: nil)))
        Term.line("  " + Term.paint(Term.bold, name) + Term.paint(Term.dim, file.map { "  " + [ModelPrecision.label($0), $0.repository.map { String($0.split(separator: "/").first ?? "") } ?? ""].filter { !$0.isEmpty }.joined(separator: " · ") } ?? "  " + hostAndPort(endpoint.url)))
        if let warning = file.flatMap({ ModelPrecision.of($0)?.warning }) { Term.line("  " + Term.paint(Term.yellow, warning)) }
        if let file, let running = server {
            let profile = ModelMemory.read(file)
            let total = MemoryFit.budgetBytes
            let measured = record?.contexts[String(running.context)]?.memoryGiB.map { Int64($0 * 1_073_741_824) }
            let estimated = ModelMemory.assess(profile, memory: MemoryReading.unified(), context: running.context).highGiB.map { Int64($0 * 1_073_741_824) }
            if let used = measured ?? estimated {
                let spare = ModelsWords.spare(usedBytes: used, totalBytes: total)
                Term.line(Term.paint(Term.dim, "  " + ModelsWords.memoryLine(usedBytes: used, totalBytes: total) + " · ") + Term.paint(spare.spills ? Term.yellow : Term.green, spare.text))
            }
            // Thinking only for a model that declares it, as on the In use card.
            let thinks = ModelAbilities.cached(key, home: home)?.reasoning == true || ModelAbilities.fromFile(file, home: home).reasoning == true
            Term.line(Term.paint(Term.dim, "  Context window " + ModelsWords.tokens(running.context) + " · On the graphics card " + (serverCpu ? "None" : "All layers")
                                 + (thinks ? " · Thinking " + ModelThinking.saved(file: file.path, home: home).words : "")))
        }
        if let speed = ModelsWords.lastRun(tokensPerSecond: session.tokensPerSecond, firstToken: nil) { Term.line(Term.paint(Term.dim, "  " + speed)) }
        Term.line()
        let declared = file.map { ModelAbilities.fromFile($0, home: home) }
        let server = ModelAbilities.cached(key, home: home)
        let rows = AbilityTable.rows(declared: server ?? declared, readsImages: ModelAbilities.readsImages(server: server, file: declared), record: record)
        Term.line(Term.paint(Term.dim, "  " + ModelsWords.whatItCanDo))
        for row in rows {
            Term.line("  " + row.ability.padding(toLength: 26, withPad: " ", startingAt: 0) + Term.paint(Term.dim, row.declared.padding(toLength: 20, withPad: " ", startingAt: 0)) + (row.offersHelper ? Term.paint(Term.dim, "/roles visual URL MODEL") : row.proven))
        }
        Term.line(Term.paint(Term.dim, "  " + ModelsWords.abilitiesFootnote))
        Term.line()
        Term.line(Term.paint(Term.bold, "  Jobs"))
        let roles = Roles.load(home: home)
        let embeddings = EmbeddingSettings.load(home: home)
        let jobs: [(String, String, String)] = [
            ("Writes code", name, "● Ready"),
            ("Looks at pages", roles.visual.map { $0.model } ?? (rows[4].offersHelper ? "None" : name), roles.visual == nil && rows[4].offersHelper ? "○ Optional" : "● Ready"),
            ("Searches code", embeddings?.model ?? "None", embeddings == nil ? "○ Optional" : "● Ready"),
            ("Drafts ahead", "None", "○ Optional"),
        ]
        for job in jobs {
            Term.line("  " + job.0.padding(toLength: 16, withPad: " ", startingAt: 0) + Term.clip(job.1, 44).padding(toLength: 46, withPad: " ", startingAt: 0) + Term.paint(job.2.hasPrefix("●") ? Term.green : Term.dim, job.2))
        }
        Term.line(Term.paint(Term.dim, "  /models library · /models picks · /models test · /models connections · /models runtime"))
    }

    /// /models library [job]: every model here with its job, fit, your runs and size.
    private func modelPage<T>(_ items: [T], _ page: Int, _ size: Int) throws -> ArraySlice<T> {
        let pages = max(1, (items.count + size - 1) / size)
        guard (1...pages).contains(page) else { throw MasonError("Choose a page from 1 to \(pages).") }
        if pages > 1 { Term.line(Term.paint(Term.dim, "  Page \(page) of \(pages) · --page NUMBER")) }
        return items.dropFirst((page - 1) * size).prefix(size)
    }

    func modelsLibrary(_ word: String, page: Int) async throws {
        guard let filter = LibraryFilter(word: word) else { throw MasonError("Use /models library, or with a job: code, pages, search or other.") }
        let found = try await busy("Looking for models on this computer") { progress -> [(LocalModel, LibraryJob, DeclaredAbilities, FitState?)] in
            let home = self.home
            let memory = MemoryReading.unified()
            return ModelLibrary.scan().compactMap { model in
                let declared = ModelAbilities.fromFile(model, home: home)
                guard let job = LibraryJobs.job(model, declared: declared) else { return nil }
                let fit = job == .notForMason ? nil : (model.startable ? ModelMemory.assess(ModelMemory.read(model), memory: memory, context: 16384).state : FitState.likelyFits)
                return (model, job, declared, fit)
            }
        }
        let jobs = found.map(\.1)
        let counts = LibraryJobs.counts(jobs)
        let total = found.reduce(Int64(0)) { $0 + $1.0.bytes }
        Term.line()
        let places = LibraryPlace.group(found.map(\.0))
        Term.line("  " + Term.paint(Term.bold, ModelsWords.libraryCount(found.count)) + Term.paint(Term.dim, " · " + ModelsWords.gb(total) + " · found in \(places.count) place\(places.count == 1 ? "" : "s")"))
        for place in places { Term.line(Term.paint(Term.dim, "  \(place.name) · \(place.line)")) }
        Term.line(Term.paint(Term.dim, "  " + LibraryFilter.allCases.map { "\($0.rawValue) \(counts[$0] ?? 0)" }.joined(separator: " · ")))
        Term.line()
        let shown = found.filter { $0.1.counts(under: filter) }
        listed = shown.map(\.0)
        Term.line(Term.paint(Term.dim, "   #  " + "MODEL".padding(toLength: 40, withPad: " ", startingAt: 0) + "JOB".padding(toLength: 16, withPad: " ", startingAt: 0) + "FITS".padding(toLength: 22, withPad: " ", startingAt: 0) + "YOUR RUNS".padding(toLength: 20, withPad: " ", startingAt: 0) + "SIZE"))
        let visible = try modelPage(shown, page, 6)
        for index in visible.indices {
            let row = visible[index]
            let (model, job, _, fit) = row
            let runs = LibraryJobs.runs(ModelRecords.record(ModelRecords.key(file: model.path), home: home))
            let pick = model.startable && !model.transformers ? RuntimeGate.check(model, runtime: LlamaRuntime.find()) : .selectable
            Term.line(Term.paint(Term.dim, String(index + 1).leftPad(4)) + "  " + Term.paint(Term.bold, Term.clip(model.name, 38).padding(toLength: 40, withPad: " ", startingAt: 0))
                + job.workspaceLabel.padding(toLength: 16, withPad: " ", startingAt: 0)
                      + Term.paint(fit == .likelyFits ? Term.green : fit == .tight ? Term.yellow : fit == .tooLarge ? Term.red : Term.dim, (LibraryJobs.fits(fit) ?? "—").padding(toLength: 22, withPad: " ", startingAt: 0))
                      + Term.paint(runs.poor ? Term.red : Term.dim, runs.text.padding(toLength: 20, withPad: " ", startingAt: 0)) + ModelsWords.gb(model.bytes))
            if let why = pick.text { Term.line(Term.paint(Term.yellow, "        " + why)) }
            if model.role == .draft { Term.line(Term.paint(Term.dim, "        " + model.verdict)) }
        }
        if shown.isEmpty { Term.line(Term.paint(Term.dim, "  No models here have that job. /models picks suggests one.")) }
        Term.line(Term.paint(Term.dim, "  /models start NUMBER loads one · /models info NUMBER shows what it declares and its record"))
    }

    /// /models picks: models ranked to this Mac, then how your models do on the coding test.
    func modelsPicks(smallest: Bool, page: Int) async throws {
        let graphics = MemoryFit.budgetBytes, memory = Int64(ProcessInfo.processInfo.physicalMemory)
        let candidates = try await busy("Reading Mason's picks on Hugging Face") { progress in await ModelPicks.read(progress: progress) }
        let local = ModelLibrary.scan()
        let families = ModelPicks.familyRecords(local, records: ModelRecords.load().models)
        let picks = ModelPicks.choose(candidates, graphics: graphics, memory: memory, families: families)
        Term.line()
        Term.line(Term.paint(Term.dim, "  THIS MAC · ") + "Unified memory · \(ModelsWords.gb(memory)) · \(LlamaRuntime.backend)" + Term.paint(Term.dim, " · available for a model about \(ModelsWords.gb(graphics))"))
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
        listed = local.filter { $0.startable && LibraryJobs.job($0, declared: ModelAbilities.fromFile($0, home: home))?.writesCode == true }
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
            if listed.isEmpty { listed = ModelLibrary.scan().filter { $0.role != .projector } }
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
        guard let file = wanted, file.startable, LibraryJobs.job(file, declared: ModelAbilities.fromFile(file, home: home))?.writesCode == true else {
            throw MasonError("Choose a local coding model from /models library code.")
        }
        if !name.isEmpty && (server?.model.path != file.path || server?.isRunning != true || server?.endpoint.url != endpoint?.url) {
            guard try await start(file) else { return }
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
