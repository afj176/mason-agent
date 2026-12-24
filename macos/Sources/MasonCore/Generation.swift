import Foundation

// Generation settings kept for one model connection: how the model picks its words when it works as the coding
// agent. A setting left unset is not sent, so the server's own default applies. Top K, Min P and repeat penalty are
// llama.cpp's; another server may ignore them.

public enum Generation {
    public struct Field {
        public let key: String
        public let label: String
        public let low: Double
        public let high: Double
        public let whole: Bool
    }

    public static let fields: [Field] = [
        Field(key: "temperature", label: "Temperature", low: 0, high: 2, whole: false),
        Field(key: "top_p", label: "Top P", low: 0, high: 1, whole: false),
        Field(key: "top_k", label: "Top K", low: 0, high: 1000, whole: true),
        Field(key: "min_p", label: "Min P", low: 0, high: 1, whole: false),
        Field(key: "repeat_penalty", label: "Repeat penalty", low: 0, high: 2, whole: false),
        Field(key: "seed", label: "Seed", low: 0, high: 2_147_483_647, whole: true),
    ]

    // MARK: what a setting left alone uses

    /// The settings a model works with when nothing is set: the ones its author recommends, which llama.cpp starts from,
    /// and the ones the running engine says it uses. Mason shows them and never sends them.
    public struct Defaults: Equatable {
        public var file: [String: Double]
        public var engine: [String: Double]
        public init(file: [String: Double] = [:], engine: [String: Double] = [:]) { self.file = file; self.engine = engine }

        /// The settings the engine says it uses. Its seed is a new one for every request, so that one isn't told.
        static let told = ["temperature", "top_k", "top_p", "min_p", "repeat_penalty"]

        /// llama.cpp's `GET /props`.
        static func engine(_ props: [String: Any]) -> [String: Double] {
            let settings = props["default_generation_settings"] as? [String: Any]
            guard let params = settings?["params"] as? [String: Any] else { return [:] }
            var found: [String: Double] = [:]
            for key in told { if let value = params[key] as? NSNumber { found[key] = value.doubleValue } }
            return found
        }

        /// "0.005 · set by the model", "0.8 · server default" or "Model default", for a field nothing is typed in.
        public func shown(_ field: Field) -> String {
            // Only a value that can't be one is left out. One outside what Mason lets you type still is: a top K of 0 turns
            // it off, and some authors recommend that.
            func usable(_ value: Double?) -> String? {
                guard let value, value.isFinite, value >= 0, !field.whole || value <= Double(Int32.max) else { return nil }
                return Generation.shown(value, field)
            }
            let recommended = usable(file[field.key]), used = usable(engine[field.key])
            if let recommended, used == nil || used == recommended { return recommended + " · set by the model" }
            if let used { return used + " · server default" }
            return "Model default"
        }
    }

    /// What is used for the settings left alone on a connection. `path` is the model's file when Mason loaded it; else the
    /// engine names the file, which is only looked at when the engine is on this Mac.
    public static func defaults(for endpoint: ModelEndpoint?, path: String?) async -> Defaults {
        guard let endpoint, let base = try? ModelEndpoint.validated(endpoint.url) else { return Defaults() }
        let answer = await ModelWeb.answer(endpoint, "props")
        let props = answer.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        let here = ["127.0.0.1", "localhost", "::1", "[::1]"].contains(base.host?.lowercased() ?? "")
        var file = path
        if file == nil, here { file = props["model_path"] as? String }
        let recommended = await Task.detached { file.flatMap { GgufFile.at($0)?.sampling } ?? [:] }.value
        return Defaults(file: recommended, engine: Defaults.engine(props))
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("generation.json") }

    /// A connection is a server and a model on it.
    static func name(_ endpoint: ModelEndpoint) -> String { endpoint.url + " " + endpoint.model }

    static func saved(_ home: URL) -> SavedFile<[String: [String: Double]]> { SavedFile(file(home), "The generation settings") }
    static func all(home: URL) -> [String: [String: Double]] { (try? saved(home).read()) ?? [:] }
    /// Why they can't be read, for where they are shown; nil when they can be.
    public static func problem(home: URL = DataHome.url) -> String? { saved(home).problem }

    /// The settings kept for a connection, by request field.
    public static func values(for endpoint: ModelEndpoint, home: URL = DataHome.url) -> [String: Double] {
        (all(home: home)[name(endpoint)] ?? [:]).filter { entry in fields.contains { $0.key == entry.key } }
    }

    /// The same settings as they go in a request: whole numbers where the server expects them.
    static func body(for endpoint: ModelEndpoint, home: URL = DataHome.url) -> [String: Any] {
        var body: [String: Any] = [:]
        for (key, value) in values(for: endpoint, home: home) {
            guard fields.first(where: { $0.key == key })?.whole == true else { body[key] = value; continue }
            if let whole = Int(exactly: value.rounded()) { body[key] = whole }
        }
        return body
    }

    static func save(_ values: [String: Double], for endpoint: ModelEndpoint, home: URL) throws {
        var all = try saved(home).toChange() ?? [:]
        all[name(endpoint)] = values.isEmpty ? nil : values
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try saved(home).write(encoder.encode(all))
    }

    public static func shown(_ value: Double, _ field: Field) -> String {
        guard field.whole, let whole = Int(exactly: value.rounded()) else { return String(format: "%g", value) }
        return String(whole)
    }

    public static let help = """
        /generation                  The generation settings kept for the model in use
        /generation NAME VALUE       Set one: temperature (0–2), top_p (0–1), top_k (0–1000), min_p (0–1), repeat_penalty (0–2), seed
        /generation NAME off         Leave one to the server's default
        /generation clear            Leave them all to the server's defaults
        They apply to this server and model whenever it works as the coding agent. Chats have their own options.
        """

    /// `defaults` is only needed to list the settings.
    public static func command(_ rest: String, endpoint: ModelEndpoint?, defaults: Defaults = Defaults(), home: URL = DataHome.url) throws -> String {
        let words = rest.split(separator: " ").map(String.init)
        if words.first == "help" { return help }
        guard let endpoint else { throw MasonError("No model is in use. Generation settings are kept for a model, so start or choose one first.") }
        var values = values(for: endpoint, home: home)
        if words.isEmpty {
            if let problem = problem(home: home) { return problem }
            var lines = ["Generation settings for \(endpoint.model) at \(endpoint.url):"]
            for field in fields {
                lines.append("\(field.key)  ·  " + (values[field.key].map { shown($0, field) } ?? defaults.shown(field)))
            }
            return lines.joined(separator: "\n")
        }
        if words == ["clear"] {
            try save([:], for: endpoint, home: home)
            return "Generation settings for \(endpoint.model) are left to the server's defaults."
        }
        let key = words[0].lowercased().replacingOccurrences(of: "-", with: "_")
        guard words.count == 2, let field = fields.first(where: { $0.key == key }) else {
            throw MasonError("Use /generation NAME VALUE, with one of: " + fields.map(\.key).joined(separator: ", ") + ".")
        }
        if ["off", "default", "none"].contains(words[1].lowercased()) {
            values[field.key] = nil
            try save(values, for: endpoint, home: home)
            return "\(field.label) is left to the server's default for \(endpoint.model)."
        }
        guard let value = Double(words[1]), value >= field.low, value <= field.high, !field.whole || value == value.rounded() else {
            throw MasonError("\(field.label) is a \(field.whole ? "whole number" : "number") from \(shown(field.low, field)) to \(shown(field.high, field)), or off.")
        }
        values[field.key] = value
        try save(values, for: endpoint, home: home)
        return "\(field.label) is \(shown(value, field)) for \(endpoint.model)."
    }
}
