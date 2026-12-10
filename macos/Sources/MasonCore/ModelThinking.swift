import Foundation

// Thinking for a model Mason runs (docs/design/models-page.md, M1): Off, On for planning only, or On. Kept per model
// file in model-thinking.json ({"<full path of the model file>": "off" | "planning" | "on"}, as on Windows and Linux),
// shared by the app and the command line, so a model starts the way it was last set. No entry means On.
//
// Off starts llama-server with --reasoning-budget 0. On and On for planning only start it with thinking available;
// planning only then switches thinking per request: Mason's planning calls think, the steps that answer a tool result
// do not. The switch is llama.cpp's per-request `chat_template_kwargs: {"enable_thinking": false}`, which overrides the
// server's default for that request only.

public enum ModelThinking: String, CaseIterable, Codable, Sendable {
    case off, planning, on

    /// The words on the Thinking select and in the command line.
    public var words: String {
        switch self {
        case .off: return "Off"
        case .planning: return "On for planning only"
        case .on: return "On"
        }
    }

    /// The hint under the select.
    public var hint: String { self == .planning ? "Faster edits, careful plans" : "" }

    /// The mode for the words on the select or a command-line word (off, on, planning).
    public init?(words: String) {
        let text = words.trimmingCharacters(in: .whitespaces).lowercased()
        guard let found = ModelThinking.allCases.first(where: { $0.rawValue == text || $0.words.lowercased() == text }) else { return nil }
        self = found
    }

    // MARK: saved per model

    static func file(_ home: URL) -> URL { home.appendingPathComponent("model-thinking.json") }

    static func all(home: URL) -> [String: String] {
        (try? Data(contentsOf: file(home))).flatMap { try? JSONDecoder().decode([String: String].self, from: $0) } ?? [:]
    }

    static func full(_ path: String) -> String { URL(fileURLWithPath: path).standardizedFileURL.path }

    /// The mode saved for a model file; On when nothing was saved.
    public static func saved(file path: String, home: URL = DataHome.url) -> ModelThinking {
        all(home: home)[full(path)].flatMap(ModelThinking.init(rawValue:)) ?? .on
    }

    /// The mode for a server Mason started, by its address; nil for a server Mason did not start. Mason's record of
    /// starts knows the file by its record key (the file name), so the saved paths are matched on that.
    public static func saved(endpoint: ModelEndpoint, home: URL = DataHome.url) -> ModelThinking? {
        guard let key = ModelKeys.file(for: endpoint, home: home) else { return nil }
        let match = all(home: home).filter { ModelRecords.key(file: $0.key) == key }.sorted { $0.key < $1.key }.first
        return match.flatMap { ModelThinking(rawValue: $0.value) } ?? .on
    }

    /// Saves a model file's mode.
    public static func save(_ mode: ModelThinking, file path: String, home: URL = DataHome.url) throws {
        var saved = all(home: home)
        saved[full(path)] = mode.rawValue
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try encoder.encode(saved).write(to: file(home), options: .atomic)
    }

    /// True when the change needs the server started again: Off is set when the server starts, the others per request.
    public static func needsRestart(from old: ModelThinking, to new: ModelThinking) -> Bool { (old == .off) != (new == .off) }

    // MARK: per request

    /// A planning call is every request that does not answer a tool result: the first call of a request, a call after
    /// Mason handed back a failed check, and Mason's own planning (checks to run, milestones, summaries). A request
    /// whose last message is a tool result is a tool-call step.
    public static func isPlanningCall(_ messages: [ChatMessage]) -> Bool { messages.last?.role != "tool" }

    /// Adds the per-request switch to a request body. Only On for planning only changes anything, and a thinking
    /// switch the caller already set (a session's /reasoning) is left as it is.
    ///
    /// The switch is decided once per request, never flipped per step (docs/design/harness-speed.md §1): a call that
    /// offers tools is the agent's working loop, and every step of it runs with thinking off, so the prompt the server
    /// cached stays the same. Mason's own planning calls offer no tools and think.
    public static func apply(_ mode: ModelThinking?, messages: [ChatMessage], tools: Bool = false, to body: inout [String: Any]) {
        guard mode == .planning else { return }
        var kwargs = body["chat_template_kwargs"] as? [String: Any] ?? [:]
        guard kwargs["enable_thinking"] == nil else { return }
        kwargs["enable_thinking"] = !tools && isPlanningCall(messages)
        body["chat_template_kwargs"] = kwargs
    }
}
