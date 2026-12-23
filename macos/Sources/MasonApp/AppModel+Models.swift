import AppKit
import Foundation
import MasonCore

// Updates, llama.cpp notices and models that are ready for real (docs/design/updates-models.md). The shell reads
// `UpdateCard`, `runtimeUpdate`, `modelChip`, `modelReady`, `pickState(_:)` and `updateRuntimeAndLoad(_:)`.

/// A load that failed: the chip's Why? shows the reason; a model too new for llama.cpp offers Update and load.
struct ModelFailure: Equatable {
    let model: LocalModel?
    let name: String
    let reason: String
    /// Set when llama.cpp did not know the model's architecture.
    let tooOld: RuntimeTooOld?
    static func == (a: ModelFailure, b: ModelFailure) -> Bool { a.model == b.model && a.name == b.name && a.reason == b.reason }
}

/// A message sent while the model loads, sent when it is ready.
struct HeldMessage: Equatable {
    let text: String
    /// True for the Chat page, false for a session.
    let chat: Bool
    let conversation: UUID?
}

/// After a llama.cpp install with a model running on the old build.
struct ReloadAsk: Equatable {
    let model: LocalModel
    let setup: CardSetup
    let tag: String
    let newRuntime: String
    let oldRuntime: String
    var question: String { RuntimeCheck.reloadQuestion(model.displayName, tag: tag) }
}

/// The running request needs to look at something the model in use can't see (docs/design/models-page.md).
struct ImageAsk {
    let card: ImageCard
    let answer: CheckedContinuation<ChatModel?, Never>
    /// True while the model to switch to loads.
    var loading = false
}

extension AppModel {
    // MARK: the model chip

    /// The title-bar model chip: Loading, Warming up, Ready or Failed.
    var modelChip: ModelChipState {
        if let path = startingPath, !startingAlongside {
            let name = localModels.first { $0.path == path }?.displayName ?? URL(fileURLWithPath: path).deletingPathExtension().lastPathComponent
            return startStage == .warmUp ? .warmingUp(model: name) : .loading(model: name, percent: loadPercent)
        }
        if let adopting { return .warmingUp(model: adopting.model) }
        if let modelFailure { return .failed(model: modelFailure.name, reason: modelFailure.reason) }
        guard let endpoint else { return .none }
        if let server { return .ready(model: server.model.displayName, source: "local") }
        let found = servers.first { $0.endpoint == endpoint }
        let source = found.map { $0.name == "Mason" ? "local" : $0.name } ?? "local"
        return .ready(model: endpoint.model, source: source)
    }

    /// The name of the model in use, as the title bar says it.
    var modelName: String { server?.model.displayName ?? endpoint?.model ?? "" }

    /// The model in use changed: what it declares decides whether the Thinking button shows, and the lists follow.
    func modelChanged() {
        refreshRows()
        guard let current = endpoint, let client = try? OpenAIClient(current) else { modelThinks = false; return }
        let home = dataHome
        Task {
            let thinks = await ModelAbilities.thinks(client, home: home)
            if endpoint == current { modelThinks = thinks }
        }
    }

    // MARK: when the model can't read images

    /// Asks in the thread what the request should do, and gives it the model to go on with; nil keeps going without.
    func askAboutImages(_ need: ImageNeed) async -> ChatModel? {
        let files = localModels, home = dataHome, inUse = server?.modelPath, memory = CardMemory.now(loaded: loaded.servers.map(\.use))
        let best = await Task.detached { ImageCandidate.best(ImageCandidate.find(files, inUse: inUse, memory: memory, home: home)) }.value
        guard running, !Task.isCancelled else { return nil }
        let card = ImageCard(model: modelName, need: need, suggestion: best)
        NSApp.requestUserAttention(.informationalRequest)
        notify("Mason needs your answer", card.title)
        return await withCheckedContinuation { imageAsk = ImageAsk(card: card, answer: $0) }
    }

    /// The card's answer. Switching loads the suggested model in place of the one in use, and the request goes on with it.
    func answerImages(switching: Bool) {
        guard let ask = imageAsk, !ask.loading else { return }
        guard switching else { endImageAsk(nil); return }
        guard let wanted = ask.card.suggestion, let item = localModels.first(where: { $0.path == wanted.path }) else {
            // Nothing to suggest: the page shows what is here and on Hugging Face. The card waits, and the request goes
            // on by itself once a model that reads images is in use.
            modelsPage.showImageModels()
            pane = .models
            return
        }
        if loaded.file(item.path)?.isRunning == true { pick(item); return }
        guard modelBusy == nil else { notice = "Wait for the model work in progress to finish, then switch."; return }
        let before = server.map { (model: $0.model, setup: $0.setup) }
        imageAsk?.loading = true
        start(item, waiting: true)
        Task {
            await modelTask?.value
            // It did not start, and the model the request was using made room for it: that one comes back.
            if server == nil, let before, imageAsk != nil {
                start(before.model, setup: before.setup, waiting: true)
                await modelTask?.value
            }
            endImageAsk(server.flatMap { try? OpenAIClient($0.endpoint) })
        }
    }

    /// A model that reads images came into use while the card waits: the request goes on with it.
    func goOnWithImages() {
        guard let ask = imageAsk, !ask.loading, let current = endpoint, let client = try? OpenAIClient(current) else { return }
        let file = server?.model, home = dataHome
        Task {
            let reads: Bool
            if let file { reads = await Task.detached { ModelAbilities.readsImages(file, home: home) }.value }
            else { reads = await ModelAbilities.declared(for: client, home: home)?.vision == true }
            if reads, endpoint == current { endImageAsk(client) }
        }
    }

    func endImageAsk(_ chosen: ChatModel?) {
        guard let ask = imageAsk else { return }
        imageAsk = nil
        ask.answer.resume(returning: chosen)
    }

    // MARK: thinking

    /// The Thinking button: kept with the session, or with the chat. It never reloads the model.
    func setThinking(_ level: ThinkingLevel, chat: Bool) {
        if chat { setChatThinking(level); return }
        guard var current = session else { return }
        current.reasoning = level.saved
        save(current)
    }

    /// `/thinking LEVEL` typed in the request box; alone it says the level.
    func thinkingCommand(_ rest: String) {
        let now = ThinkingLevel(saved: session?.reasoning)
        guard !rest.isEmpty else { notice = "\(now.chip). \(now.hint(code: true)). Use /thinking " + ThinkingLevel.choices + "."; return }
        guard let level = ThinkingLevel(typed: rest) else { notice = "Use /thinking " + ThinkingLevel.choices + "."; return }
        setThinking(level, chat: false)
        notice = "\(level.chip). \(level.hint(code: true))." + (modelThinks || endpoint == nil ? "" : " \(modelName) doesn't say it thinks, so this may change nothing.")
    }

    /// True when a model has answered a real reply and is in use; a message sent otherwise waits (while loading) or
    /// says no model is running.
    var modelReady: Bool { if case .ready = modelChip { return true }; return false }

    /// `/model` typed in the request box opens the Models page; with a name it picks that model.
    func modelCommand(_ rest: String) {
        guard !rest.isEmpty else { pane = .models; return }
        let files = localModels.filter { memoryProfiles[$0.path] != nil && $0.name.localizedCaseInsensitiveContains(rest) }
        let found = files.first { $0.name.caseInsensitiveCompare(rest) == .orderedSame || $0.displayName.caseInsensitiveCompare(rest) == .orderedSame } ?? (files.count == 1 ? files.first : nil)
        if let found { pick(found); return }
        if let other = connectedModels.first(where: { $0.endpoint.model.localizedCaseInsensitiveContains(rest) }) { use(other.endpoint, name: other.endpoint.model); return }
        modelsPage.show(.card)
        modelsPage.query = rest
        modelsPage.picking = true
        pane = .models
    }

    /// Models served by a connected server (LM Studio, Ollama and others), without the ones Mason loaded.
    var connectedModels: [(name: String, endpoint: ModelEndpoint)] {
        servers.filter { server in loaded.at(server.endpoint) == nil && LocalModel.nonChatRole(server.endpoint.model) == nil }
    }

    // MARK: no model, no send (small-model-harness.md §7)

    /// Whether the composers in Coding and Chat may send, and the line above them when they may not.
    var composerGate: ComposerGate {
        let chip = modelChip
        // Preferences are read only when no model is in use, so a run that streams never reads the disk for this.
        if chip.isLoading { return .loading }
        if endpoint != nil { return .ready }
        let preferences = Preferences.load()
        let names = Dictionary(localModels.filter { memoryProfiles[$0.path] != nil }.map { ($0.path, $0.displayName) }, uniquingKeysWith: { first, _ in first })
        return ComposerGate.decide(chip: chip, endpointInUse: false, scanned: modelsPage.lastScan != nil,
                                   lastEndpoint: preferences.lastEndpoint, lastModelPath: preferences.lastModelPath,
                                   failedPath: modelFailure?.model?.path, names: names)
    }

    /// Load <model> on the composer's line: starts it as Models does, with the settings it last ran with.
    func loadGatedModel() {
        guard case .stopped(_, let path) = composerGate, let item = localModels.first(where: { $0.path == path }) else { return }
        start(item)
    }

    /// Every few seconds: with no model in use and the composer stopped, looks for a server started elsewhere (the
    /// command line); with one of Mason's servers in use, checks it still listens. Either change scans again.
    func watchModelServers() async {
        guard !modelWatchBusy, startingPath == nil, adopting == nil, modelBusy == nil else { return }
        modelWatchBusy = true
        defer { modelWatchBusy = false }
        if let current = endpoint {
            guard ModelServer.isOwn(current), let port = URL(string: current.url)?.port else { return }
            let up = await Task.detached { PortCheck.listening(port) }.value
            if !up || loaded.servers.contains(where: { !$0.isRunning }) { await refreshModels() }
        } else if composerGate.blocksSend {
            let found = await LocalServers.detect()
            if !found.isEmpty { await refreshModels() }
        }
    }

    /// Clears a failed load from the chip.
    func dismissModelFailure() { modelFailure = nil }

    func loadFailed(_ model: LocalModel, _ error: Error) {
        modelFailure = ModelFailure(model: model, name: model.displayName, reason: describe(error), tooOld: error as? RuntimeTooOld)
        cancelHeldMessage()
    }

    // MARK: held messages

    func hold(_ text: String, chat: Bool) {
        guard !text.isEmpty else { return }
        heldMessage = HeldMessage(text: text, chat: chat, conversation: chat ? chatSelection : selection)
        if chat { chatDraft = "" } else { draft = "" }
    }

    /// Sends the held message now that the model is ready.
    func sendHeld() {
        guard let held = heldMessage else { return }
        heldMessage = nil
        if held.chat {
            if let id = held.conversation { chatSelection = id }
            chatDraft = held.text
            sendChat()
        } else {
            if let id = held.conversation { selection = id }
            draft = held.text
            send()
        }
    }

    /// The composer's Cancel: the held message goes back into the box, unsent.
    func cancelHeldMessage() {
        guard let held = heldMessage else { return }
        heldMessage = nil
        if held.chat { if chatDraft.isEmpty { chatDraft = held.text } } else if draft.isEmpty { draft = held.text }
    }

    // MARK: picking a model

    /// Whether a model can be picked: selectable, or why not (Needs a newer llama.cpp…).
    func pickState(_ model: LocalModel) -> ModelPickState {
        guard model.startable, !model.transformers else { return .selectable }
        return pickStates[model.path] ?? .selectable
    }

    /// Update and load: installs the newest llama.cpp, then loads the model on it. With the user's own llama-server
    /// there is nothing Mason can update, so its release page opens.
    func updateRuntimeAndLoad(_ model: LocalModel) {
        if case .ownRuntimeTooOld = pickState(model) { NSWorkspace.shared.open(LlamaRuntime.releasesPage); return }
        if let failure = modelFailure, failure.tooOld?.managed == false { NSWorkspace.shared.open(LlamaRuntime.releasesPage); return }
        modelFailure = nil
        // The stable release may be no newer than the build that is too old for it.
        if let runtimePath { RuntimeCheck.saveLack(model.path, home: dataHome, runtime: runtimePath) }
        installRuntime(then: model)
    }

    // MARK: llama.cpp

    /// The llama.cpp notice from the last check, for the runtime in use.
    func refreshRuntimeNotice() {
        let checked = RuntimeCheck.load(home: dataHome)
        runtimeStatus = RuntimeCheck.status(checked, runtime: runtimePath)
        modelsPage.engineChecked = checked.checkedAt
        modelsPage.ownRuntime = Preferences.load().llamaServer != nil
    }

    func checkRuntime() {
        guard modelBusy == nil else { return }
        modelBusy = "Checking for llama.cpp updates…"
        modelTask = Task {
            defer { modelBusy = nil }
            do {
                _ = try await RuntimeCheck.checkNow(home: dataHome)
                refreshRuntimeNotice()
                if runtimeStatus == .unknown { notice = "Mason couldn't determine the installed llama.cpp build." }
            } catch is CancellationError {
            } catch { notice = "Could not check for llama.cpp updates. \(describe(error))" }
        }
    }

    /// Reload: starts the running model again on the new build; if that fails it goes back to the old one.
    func reloadOnNewRuntime() {
        guard let ask = reloadAsk else { return }
        reloadAsk = nil
        start(ask.model, setup: ask.setup, runtime: ask.newRuntime, fallback: ask.oldRuntime)
    }

    /// Settings on the Models page: use a llama-server of your own instead of Mason's.
    func chooseOwnRuntime() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true; panel.canChooseDirectories = false; panel.allowsMultipleSelection = false
        panel.prompt = "Use"
        panel.message = "Choose the llama-server program Mason should use."
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do { try LlamaRuntime.choose(url.path) } catch { notice = describe(error); return }
        runtimePath = LlamaRuntime.find()
        Task { await refreshModels() }
    }

    /// Goes back to the llama.cpp Mason installs.
    func useMasonRuntime() {
        try? LlamaRuntime.choose(nil)
        runtimePath = LlamaRuntime.find()
        Task { await refreshModels() }
    }

    // MARK: Mason updates

    /// At start: reopens the session an update restart left, tidies old downloads, shows what the last checks found,
    /// then checks in the background when due, and again every hour while the app is open (each check asks GitHub at
    /// most once a day). Failures are silent.
    func startUpdateCheck() {
        let home = dataHome
        if let id = AppUpdate.sessionToReopen(home: home), sessions.contains(where: { $0.id == id }) { selection = id }
        AppUpdate.prune(home: home)
        refreshUpdateNotice()
        refreshRuntimeNotice()
        guard !updateLoopStarted else { checkNow(); return }
        updateLoopStarted = true
        checkNow()
        Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 3_600_000_000_000)
                self?.checkNow()
            }
        }
    }

    private func checkNow() {
        let home = dataHome
        guard UpdateCheck.load(home: home).enabled else { return }
        // The checks are not tied to the main actor, so the requests and the file work happen off it.
        Task { [weak self] in
            _ = await UpdateCheck.refresh(home: home)
            _ = await RuntimeCheck.refresh(home: home)
            self?.refreshUpdateNotice()
            self?.refreshRuntimeNotice()
        }
    }

    /// Reads the cache again, after /update or the settings changed it, and moves the card to match. A download in
    /// progress, a verified one and a failure keep their state.
    func refreshUpdateNotice() {
        let cache = UpdateCheck.load(home: dataHome)
        updateChecks = cache.enabled
        autoInstallUpdates = cache.autoInstall
        let release = UpdateCheck.notice(cache)
        updateRelease = release
        switch updateCard {
        case .downloading, .ready: return
        case .failed(let version, _) where release?.version == version: return
        default: break
        }
        guard let release else { updateCard = .hidden; return }
        // Install updates automatically: the download starts on its own and the card opens on Ready.
        if cache.autoInstall { startUpdateDownload(automatic: true); return }
        updateCard = .available(release)
    }

    /// Update: downloads and verifies the release in the background.
    func startUpdateDownload(automatic: Bool = false) {
        guard let release = updateRelease ?? UpdateCheck.available(UpdateCheck.load(home: dataHome)), updateTask == nil else { return }
        // The running app; outside an app bundle (a development build) the installer package is used.
        let home = dataHome, app: URL? = Bundle.main.bundleURL.pathExtension == "app" ? Bundle.main.bundleURL : nil
        if !automatic { updateCard = .downloading(version: release.version, done: 0, total: 0) }
        updateTask = Task { [weak self] in
            do {
                let prepared = try await AppUpdate.prepare(release, home: home, app: app) { done, total in
                    Task { @MainActor in
                        guard let self, !automatic, case .downloading = self.updateCard else { return }
                        self.updateCard = .downloading(version: release.version, done: done, total: total)
                    }
                }
                self?.preparedUpdate = prepared
                self?.updateCard = .ready(version: release.version)
            } catch is CancellationError {
                self?.updateCard = .available(release)
            } catch {
                self?.updateCard = .failed(version: release.version, reason: AppUpdate.reason(error))
            }
            self?.updateTask = nil
        }
    }

    /// Cancel while downloading.
    func cancelUpdateDownload() {
        updateTask?.cancel()
    }

    /// Later: hides the card for this version.
    func dismissUpdate() {
        if let release = updateRelease { UpdateCheck.dismiss(release.version, home: dataHome) }
        updateRelease = nil
        updateCard = .hidden
    }

    /// The release page (What's new, Download page).
    func openUpdatePage() {
        let version: String?
        switch updateCard {
        case .available(let release): if let url = URL(string: release.url) { NSWorkspace.shared.open(url) }; return
        case .downloading(let v, _, _), .ready(let v), .failed(let v, _): version = v
        case .hidden: version = updateRelease?.version
        }
        if let url = URL(string: version.map(UpdateCheck.page) ?? UpdateCheck.releasesPage) { NSWorkspace.shared.open(url) }
    }

    /// True while a request, a chat answer or a review is working: the model it started with stays until it ends, and
    /// Restart now waits for it.
    var runWorking: Bool { running || chatRunning || reviewing }

    /// Restart now: stops the models this app started, puts the update in place and reopens Mason on this session.
    /// While a run is working it waits for the run to end.
    func restartForUpdate() {
        guard preparedUpdate != nil else { return }
        if runWorking {
            guard !restartPending else { return }
            restartPending = true
            Task { [weak self] in
                while let self, self.runWorking, self.restartPending { try? await Task.sleep(nanoseconds: 500_000_000) }
                guard let self, self.restartPending else { return }
                self.restartPending = false
                self.restartForUpdate()
            }
            return
        }
        guard let prepared = preparedUpdate else { return }
        AppUpdate.rememberSession(selection, home: dataHome)
        loaded.stopAll()
        do {
            try AppUpdate.installNow(prepared, waitFor: ProcessInfo.processInfo.processIdentifier, relaunch: true, home: dataHome)
        } catch {
            updateCard = .failed(version: prepared.version, reason: AppUpdate.reason(error))
            return
        }
        NSApp.terminate(nil)
    }

    /// When I quit: the update goes in place as Mason quits, without reopening it.
    func installUpdateWhenQuitting() {
        guard preparedUpdate != nil else { return }
        installOnQuit = true
        guard quitObserver == nil else { return }
        quitObserver = NotificationCenter.default.addObserver(forName: NSApplication.willTerminateNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.installOnQuit, let prepared = self.preparedUpdate else { return }
                try? AppUpdate.installNow(prepared, waitFor: ProcessInfo.processInfo.processIdentifier, relaunch: false, home: self.dataHome)
            }
        }
    }

    /// Settings, General: Check for updates. Off makes no request; on checks when one is due.
    func setUpdateChecks(_ on: Bool) {
        UpdateCheck.setEnabled(on, home: dataHome)
        refreshUpdateNotice()
        if on { startUpdateCheck() }
    }

    /// Settings, General: Install updates automatically.
    func setAutoInstallUpdates(_ on: Bool) {
        UpdateCheck.setAutoInstall(on, home: dataHome)
        refreshUpdateNotice()
    }
}
