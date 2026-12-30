import Foundation

// The models Mason has loaded (docs/design/models-page.md, "The model in use"). Usually one; Load alongside keeps
// more. The app and the command line each own one list, and the one whose address is in use is the model in use.

/// A model server this app or command line started and must stop.
public protocol OwnedServer: AnyObject {
    var modelPath: String { get }
    var endpoint: ModelEndpoint { get }
    var isRunning: Bool { get }
    func stop()
}

extension ModelServer: OwnedServer {
    public var modelPath: String { model.path }
    /// The settings it was started with, as the Models page compares them.
    public var setup: CardSetup { CardSetup(context: context, cpu: cpuOnly, cache: cache) }
    /// The memory it takes: measured when it loaded, else estimated from its file.
    public var use: LoadedUse {
        func estimated() -> Int64 {
            var profile = cache.configured(ModelMemory.read(model))
            if predicts { profile = profile.predicting(processor: cpuOnly || MacMemory.read().processor) }
            let fit = ModelMemory.assess(profile, memory: nil, context: context)
            return Int64(bounded: (fit.lowGiB ?? fit.weightsGiB) * ModelMemory.gib)
        }
        return LoadedUse(path: model.path, name: model.displayName, bytes: measuredBytes ?? estimated())
    }
}

public struct LoadedModels<Server: OwnedServer> {
    public private(set) var servers: [Server] = []
    /// Replaced while a request was still running on them; they stop when the request ends.
    private var retiring: Set<String> = []
    public init() {}

    public func at(_ endpoint: ModelEndpoint?) -> Server? { endpoint.flatMap { wanted in servers.first { $0.endpoint == wanted } } }
    public func file(_ path: String) -> Server? { servers.first { $0.modelPath == path } }
    public var paths: [String] { servers.map(\.modelPath) }

    /// Whether a model becomes the one in use once it has loaded: always, except when it goes alongside the one in use.
    /// Ask before `makeRoom`, which stops the running copy of a model that is loaded again.
    public func takesOver(_ path: String, inUse: ModelEndpoint?, alongside: Bool) -> Bool {
        !alongside || inUse == nil || at(inUse)?.modelPath == path
    }

    /// Gets ready to load a file: a running copy of it always stops first, and so does the model in use unless the new
    /// one goes alongside. A model a request is still running on is kept until `settle`.
    public mutating func makeRoom(for path: String, inUse: ModelEndpoint?, alongside: Bool = false, busy: Bool = false) {
        stop(path)
        guard !alongside, let current = at(inUse) else { return }
        if busy { retiring.insert(current.modelPath) } else { stop(current.modelPath) }
    }

    public mutating func add(_ server: Server) {
        servers.removeAll { $0 === server }
        servers.append(server)
        retiring.remove(server.modelPath)
    }

    /// Picked again: it is kept, even when it was about to stop.
    public mutating func keep(_ path: String) { retiring.remove(path) }

    public mutating func stop(_ path: String) {
        for server in servers where server.modelPath == path { server.stop() }
        servers.removeAll { $0.modelPath == path }
        retiring.remove(path)
    }

    /// No request is running any more: the models that were replaced meanwhile stop.
    public mutating func settle() { for path in retiring { stop(path) } }

    /// Drops the ones that stopped by themselves and returns them.
    @discardableResult public mutating func dropStopped() -> [Server] {
        let gone = servers.filter { !$0.isRunning }
        servers.removeAll { !$0.isRunning }
        for server in gone { retiring.remove(server.modelPath) }
        return gone
    }

    /// The model to use once the one in use is unloaded: the one loaded last.
    public var next: Server? { servers.last { !retiring.contains($0.modelPath) } }

    public mutating func stopAll() {
        for server in servers { server.stop() }
        servers = []; retiring = []
    }
}

// MARK: when the model can't read images

/// What code needs to look at when it first needs a picture.
public enum ImageNeed: String, Equatable {
    case page, window, picture
}

/// A model on this computer that reads images, as the card may offer it.
public struct ImageCandidate: Equatable {
    public var name: String
    public var path: String
    /// The context it would load with, and whether that fits.
    public var context: Int
    public var fits: Bool
    public var loaded: Bool
    public init(name: String, path: String, context: Int, fits: Bool, loaded: Bool) {
        self.name = name; self.path = path; self.context = context; self.fits = fits; self.loaded = loaded
    }

    /// The files that read images, with the context each would load with. Reads file headers, so it runs off the main thread.
    public static func find(_ models: [LocalModel], inUse: String?, memory: CardMemory, home: URL = DataHome.url) -> [ImageCandidate] {
        let preferences = Preferences.load()
        return models.filter { $0.startable && $0.path != inUse && ModelAbilities.readsImages($0, home: home) }.map { model in
            let loaded = memory.loaded.contains { $0.path == model.path }
            let reading = memory.reading(stopping: [model.path, inUse].compactMap { $0 })
            let profile = ModelMemory.read(model)
            let setup = CardSetup.chosen(for: model, profile: profile, memory: reading, preferences: preferences, home: home)
            let state = ModelMemory.assess(setup.cache.configured(profile), memory: reading, context: setup.context).state
            return ImageCandidate(name: model.displayName, path: model.path, context: setup.context, fits: state == .likelyFits || state == .tight, loaded: loaded)
        }
    }

    /// The one to offer: a loaded one first, then the one that fits with the most context.
    public static func best(_ candidates: [ImageCandidate]) -> ImageCandidate? {
        candidates.filter { $0.loaded || $0.fits }.max { a, b in
            (a.loaded ? 1 : 0, a.context, b.name) < (b.loaded ? 1 : 0, b.context, a.name)
        }
    }
}

/// The card in the thread, and the same question in the command line.
public struct ImageCard: Equatable {
    public static let keepGoing = "Keep going without", switchModel = "Switch model", openModels = "Open Models"
    public var title: String
    public var text: String
    public var suggestion: ImageCandidate?

    public init(model: String, need: ImageNeed, suggestion: ImageCandidate?) {
        title = "\(model) can't read images"
        let blocked = "So it can't look at the \(need.rawValue)."
        self.suggestion = suggestion
        guard let suggestion else { text = blocked + " None of your models that fit reads images."; return }
        text = blocked + " \(suggestion.name) can, " + (suggestion.loaded ? "and it is already loaded." : "and it fits at \(ModelMemory.label(suggestion.context)).")
    }
    /// The button that goes on: Switch model, or Open Models when there is none to switch to.
    public var action: String { suggestion == nil ? ImageCard.openModels : ImageCard.switchModel }

    /// The same question in a terminal, where the last choice is the one Esc takes.
    public var question: ApprovalRequest {
        var request = ApprovalRequest(tool: "model", title: title, detail: text, subject: "")
        request.choices = [ImageCard.switchModel, ImageCard.keepGoing]
        return request
    }
}
