import Foundation

/// One MCP server the user registered. Servers and their tool allowlists live in Mason's data folder
/// (`mcp-servers.json`), never in a project, so a project cannot add a server or widen what one may do.
/// The file has the same shape as on Windows and Linux.
public struct McpServer: Codable, Equatable {
    public var name: String
    /// For an HTTP server: its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.
    public var endpoint: String
    /// The tools the agent may call. A tool the server offers that is not listed here cannot be called.
    public var tools: [String]
    /// For a server started as a program: its full path, with `arguments`.
    public var executable: String?
    public var arguments: [String]?
    /// The resource URIs the agent may read.
    public var resources: [String]?
    public var enabled: Bool
    /// Headers sent to an HTTP server, such as an API key (harness-parity §11).
    public var headers: [String: String]?
    /// How long one request may take, in seconds; 20 when not set (harness-parity §11).
    public var timeoutSeconds: Double?
    /// What a server program finds in its environment (docs/design/review-fixes.md §20). ${NAME} and ${NAME:-default} are
    /// kept as written and read from Mason's own environment when the server starts. Kept in the file, as headers are.
    public var env: [String: String]?

    public init(name: String, endpoint: String = "", tools: [String] = [], executable: String? = nil, arguments: [String]? = nil, resources: [String]? = nil, enabled: Bool = true,
                headers: [String: String]? = nil, timeoutSeconds: Double? = nil, env: [String: String]? = nil) {
        self.name = name; self.endpoint = endpoint; self.tools = tools; self.executable = executable; self.arguments = arguments; self.resources = resources; self.enabled = enabled
        self.headers = headers; self.timeoutSeconds = timeoutSeconds; self.env = env
    }

    enum CodingKeys: String, CodingKey, CaseIterable {
        case name = "Name", endpoint = "Endpoint", tools = "Tools", executable = "Executable", arguments = "Arguments", resources = "Resources", enabled = "Enabled"
        case headers = "Headers", timeoutSeconds = "TimeoutSeconds", env = "Env"
    }
    struct AnyKey: CodingKey { var stringValue: String; var intValue: Int? { nil }; init?(stringValue: String) { self.stringValue = stringValue }; init?(intValue: Int) { nil } }

    /// Keys are matched without regard to case, as the Windows app does.
    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: AnyKey.self)
        func key(_ wanted: CodingKeys) -> AnyKey? { container.allKeys.first { $0.stringValue.lowercased() == wanted.rawValue.lowercased() } }
        guard let nameKey = key(.name) else { throw MasonError("An MCP registration has no name.") }
        name = try container.decode(String.self, forKey: nameKey)
        endpoint = try key(.endpoint).flatMap { try container.decodeIfPresent(String.self, forKey: $0) } ?? ""
        tools = try key(.tools).flatMap { try container.decodeIfPresent([String].self, forKey: $0) } ?? []
        executable = try key(.executable).flatMap { try container.decodeIfPresent(String.self, forKey: $0) }
        arguments = try key(.arguments).flatMap { try container.decodeIfPresent([String].self, forKey: $0) }
        resources = try key(.resources).flatMap { try container.decodeIfPresent([String].self, forKey: $0) }
        enabled = try key(.enabled).flatMap { try container.decodeIfPresent(Bool.self, forKey: $0) } ?? true
        headers = try key(.headers).flatMap { try container.decodeIfPresent([String: String].self, forKey: $0) }
        timeoutSeconds = try key(.timeoutSeconds).flatMap { try container.decodeIfPresent(Double.self, forKey: $0) }
        env = try key(.env).flatMap { try container.decodeIfPresent([String: String].self, forKey: $0) }
    }

    /// How the server is reached, for display and approvals.
    public var transport: String { executable.map { ([$0] + (arguments ?? [])).joined(separator: " ") } ?? endpoint }
    /// The time one request may take.
    public var timeout: TimeInterval { min(600, max(1, timeoutSeconds ?? Mcp.deadline)) }
    /// The host of an HTTPS server, which asks before Mason first talks to it; nil for one on this computer or a program.
    public var remoteHost: String? {
        // An address with a variable that isn't set gives none here; the request itself then says which one is missing.
        guard executable == nil, let endpoint = try? McpEnvironment.resolve(self.endpoint, server: name), endpoint.lowercased().hasPrefix("https://") else { return nil }
        return URLComponents(string: endpoint)?.host?.lowercased()
    }
}

public struct McpTool: Equatable {
    public let name: String
    public let description: String
    /// The server's readOnlyHint annotation: true when the tool only reads, false when it changes things, nil when not said.
    public var readOnly: Bool? = nil
    /// The server's inputSchema for the tool, as JSON text ("{}" when it gave none).
    public var schema: String = "{}"
    /// The tag the Add tools dialog shows beside the tool: "reads" or "changes things", or nil when the server did not say.
    public var tag: String? { readOnly.map { $0 ? "reads" : "changes things" } }
    public init(name: String, description: String, readOnly: Bool? = nil, schema: String = "{}") { self.name = name; self.description = description; self.readOnly = readOnly; self.schema = schema }
}

/// What a tool gave back, as JSON text. An error the tool reports is its result too, marked as failed.
public struct McpResult: Equatable {
    public var text: String
    public var failed = false
}

public enum Mcp {
    /// The version of MCP Mason offers. It goes on with older ones a server answers with (McpMessages).
    public static let protocolVersion = "2025-11-25"
    static let deadline: TimeInterval = 20

    static func file(_ home: URL) -> URL { home.appendingPathComponent("mcp-servers.json") }

    static func saved(_ home: URL) -> SavedFile<[McpServer]> {
        SavedFile(url: file(home), what: "The list of MCP servers") { data in
            guard data.count <= 262_144 else { throw MasonError("The MCP configuration is larger than 256 KiB.") }
            return try JSONDecoder().decode([McpServer].self, from: data)
        }
    }

    /// Every registration, including servers that are switched off.
    public static func all(home: URL) throws -> [McpServer] { try saved(home).read() ?? [] }
    /// The same before a change to the list.
    public static func toChange(home: URL) throws -> [McpServer] { try saved(home).toChange() ?? [] }
    /// Why the list can't be read, for where it is shown; nil when it can be.
    public static func problem(home: URL) -> String? { saved(home).problem }

    /// The servers the agent may use: switched on and valid. A broken file gives no servers, not an error mid-request.
    public static func enabled(home: URL) -> [McpServer] {
        guard let servers = try? all(home: home), servers.count <= 16, Set(servers.map(\.name)).count == servers.count else { return [] }
        return servers.filter { $0.enabled && (try? validate($0)) != nil }
    }

    public static func save(_ servers: [McpServer], home: URL) throws {
        guard servers.count <= 16, Set(servers.map(\.name)).count == servers.count else { throw MasonError("Register up to 16 MCP servers with distinct names.") }
        // One that is saved already as it is was checked then. Its program may be gone since, which stops no change to another.
        let before = try toChange(home: home)
        for server in servers where server.enabled && !before.contains(server) { try validate(server) }
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(servers)
        guard data.count <= 262_144 else { throw MasonError("The MCP configuration is larger than 256 KiB.") }
        try saved(home).write(data)
    }

    public static func validate(_ server: McpServer) throws {
        let name = server.name.trimmingCharacters(in: .whitespaces)
        guard !name.isEmpty, name.count <= 64, !name.contains("/"), server.tools.count <= 64 else { throw MasonError("An MCP server needs a short name without a slash and at most 64 tools.") }
        if let resources = server.resources, resources.count > 64 || resources.contains(where: { $0.trimmingCharacters(in: .whitespaces).isEmpty || $0.count > 2000 }) {
            throw MasonError("The resource list of \(server.name) is not valid.")
        }
        if let given = server.executable {
            let executable = try McpEnvironment.resolve(given, server: server.name)
            guard McpEnvironment.canStart(executable) else { throw MasonError("Register a program by its full path. \(executable) is not a program Mason can start.") }
            guard (server.arguments ?? []).count <= 40, !(server.arguments ?? []).contains(where: { $0.count > 4000 }) else { throw MasonError("\(server.name) has more than 40 arguments, or one that is too long.") }
            return try McpEnvironment.validate(server)
        }
        // Plain http only to a literal loopback address (a name could be pointed somewhere else); anything else is https,
        // and each new host asks before Mason talks to it (harness-parity §11).
        guard let url = URLComponents(string: try McpEnvironment.resolve(server.endpoint, server: server.name)), let host = url.host, url.user == nil, url.password == nil, url.fragment == nil else {
            throw MasonError("Register an MCP server by its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.")
        }
        let loopback = host == "::1" || host == "[::1]" || host.range(of: #"^127\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$"#, options: .regularExpression) != nil
        guard (url.scheme == "http" && loopback) || url.scheme == "https" else {
            throw MasonError("Register an MCP server by its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.")
        }
        for (header, value) in server.headers ?? [:] where header.isEmpty || header.contains(where: { ":\r\n ".contains($0) }) || value.contains(where: { "\r\n".contains($0) }) {
            throw MasonError("A header of \(server.name) is not valid.")
        }
    }

    // MARK: starting a program

    /// What a stdio server's approval is tied to: its program, arguments and variables (FNV-1a, as on Linux). A changed command
    /// asks again.
    static func startKey(_ server: McpServer) -> String {
        var hash: UInt64 = 1469598103934665603
        for byte in (([server.executable ?? ""] + (server.arguments ?? [])).joined(separator: "\u{1f}") + McpEnvironment.key(server)).utf8 { hash ^= UInt64(byte); hash = hash &* 1099511628211 }
        return String(format: "%016llx", hash)
    }
    static func startedFile(_ home: URL) -> URL { home.appendingPathComponent("mcp-started.json") }
    static func started(_ home: URL) -> SavedFile<[String: String]> { SavedFile(startedFile(home)) }

    /// Whether Mason may start this server by itself, to read its tools' schemas: an HTTP server always; a program once
    /// the user let Mason start it with this command.
    public static func startApproved(_ server: McpServer, home: URL) -> Bool {
        guard server.executable != nil else { return true }
        let saved = (try? started(home).read()) ?? [:]
        return saved[server.name] == startKey(server)
    }

    /// Remembers that the user let Mason start this server with this command.
    public static func rememberStart(_ server: McpServer, home: URL) {
        guard server.executable != nil, var saved = try? started(home).toChange() ?? [:] else { return }
        saved[server.name] = startKey(server)
        if let data = try? JSONSerialization.data(withJSONObject: saved, options: [.prettyPrinted, .sortedKeys]) { try? started(home).write(data) }
    }

    // MARK: native tools

    /// A native tool's name: mcp__<server>__<tool>, with characters a function name cannot hold turned into _.
    public static func nativeName(_ server: String, _ tool: String) -> String {
        let name = String(("mcp__" + server + "__" + tool).map { $0.isLetter && $0.isASCII || $0.isNumber && $0.isASCII || $0 == "_" || $0 == "-" ? $0 : "_" })
        return String(name.prefix(64))
    }

    private static let knownLock = NSLock()
    private static var known: [String: (tools: [McpTool], at: Date)] = [:]
    /// How long one that did not answer is left alone before it is asked again: npx may still have been downloading it.
    /// Tests shorten it.
    static var askedAgain: TimeInterval = 60
    static func key(_ server: McpServer) -> String { server.name + "\u{1f}" + server.endpoint + (server.executable ?? "") + "\u{1f}" + (server.arguments ?? []).joined(separator: "\u{1f}") + McpEnvironment.key(server) }

    /// The allowed tools of each server, with their schemas, asked once per process and remembered. A server that does not
    /// answer offers nothing. Stop ends the wait and leaves out what has not answered yet.
    public static func nativeTools(_ servers: [McpServer]) async -> [(server: McpServer, tool: McpTool)] {
        // Asked side by side, so several slow ones take no longer than one.
        let offered = await withTaskGroup(of: (Int, [McpTool]).self) { group -> [Int: [McpTool]] in
            for (place, server) in servers.enumerated() { group.addTask { (place, await offeredTools(server)) } }
            var answers: [Int: [McpTool]] = [:]
            for await (place, tools) in group { answers[place] = tools }
            return answers
        }
        var found: [(server: McpServer, tool: McpTool)] = []
        for (place, server) in servers.enumerated() {
            for tool in offered[place] ?? [] where server.tools.contains(tool.name) { found.append((server, tool)) }
        }
        return found
    }

    /// Every tool one server offers, as it said before or says now.
    private static func offeredTools(_ server: McpServer) async -> [McpTool] {
        let key = key(server), before = knownLock.withLock { known[key] }
        if let before, !before.tools.isEmpty || Date().timeIntervalSince(before.at) <= askedAgain { return before.tools }
        // Its full time is waited out once, so a server that hangs doesn't hold up every request.
        var asked = server
        if before != nil { asked.timeoutSeconds = min(server.timeout, 2) }
        if let tools = try? await discover(asked) { return tools }
        // One that Stop left no time to answer is asked again by the next request.
        if !Task.isCancelled { knownLock.withLock { known[key] = ([], Date()) } }
        return []
    }

    /// The tool spec the model is sent for one native tool.
    public static func spec(_ server: McpServer, _ tool: McpTool) -> ToolSpec {
        var schema = (try? JSONSerialization.jsonObject(with: Data(tool.schema.utf8))) as? [String: Any] ?? [:]
        if schema["type"] == nil { schema["type"] = "object" }
        if schema["properties"] == nil { schema["properties"] = [String: Any]() }
        let said = tool.description.isEmpty ? "A tool of the MCP server \(server.name)." : String(tool.description.prefix(1000))
        return ToolSpec(name: nativeName(server.name, tool.name), description: said + " (MCP server \(server.name); the user is asked first.)", parameters: schema)
    }

    // MARK: talking to a server

    public enum Operation { case tools(all: Bool), call(tool: String, arguments: [String: Any]), resources(all: Bool), read(uri: String) }

    /// Does one thing on a server. A stdio server stays running for the session; an HTTP server is connected for the
    /// request. Returns the result as JSON text.
    public static func request(_ server: McpServer, _ operation: Operation, home: URL = DataHome.url) async throws -> String { try await run(server, operation, home: home).text }

    /// Calls one allowed tool. The caller has asked the user first.
    public static func call(_ server: McpServer, tool: String, arguments: [String: Any], home: URL = DataHome.url) async throws -> McpResult {
        try await run(server, .call(tool: tool, arguments: arguments), home: home)
    }

    private static func run(_ server: McpServer, _ operation: Operation, home: URL) async throws -> McpResult {
        try validate(server)
        if case .call(let tool, _) = operation, !server.tools.contains(tool) { throw MasonError("\(tool) is not in the tools allowed for \(server.name).") }
        if case .read(let uri) = operation, server.resources?.contains(uri) != true { throw MasonError("\(uri) is not in the resources allowed for \(server.name).") }
        let ready = try McpEnvironment.resolved(server)
        do {
            if server.executable == nil {
                let link = McpHttp(ready, token: await McpOAuth.token(for: server, home: home))
                defer { link.close() }
                try await link.open()
                return try await perform(operation, server: server) { try await link.send($0, $1, id: $2) }
            }
            // One that has ended before it could take this request in is started again, once.
            for again in [false, true] {
                let link = try await McpPool.shared.link(server, ready: ready)
                try await link.ready(within: server.timeout)
                do {
                    let result = try await link.turn { () -> McpResult? in
                        guard again || link.alive else { return nil }
                        return try await perform(operation, server: server) { try await link.send($0, $1, id: $2, limit: server.timeout) }
                    }
                    if let result { return result }
                } catch let ended as McpEnded { if again { throw ended } }
            }
            throw MasonError("\(server.name) could not be started.")
        } catch let unauthorized as McpUnauthorized {
            throw MasonError("\(server.name) needs you to sign in (HTTP \(unauthorized.status)). Sign in with /mcp login \(server.name), or in Settings › MCP servers.")
        } catch let refused as McpAnswerError { throw MasonError(refused.words) } catch let ended as McpEnded { throw MasonError(ended.words) }
    }

    private static let ids = NSLock()
    private static var nextId = 100
    static func newId() -> Int { ids.withLock { nextId += 1; return nextId } }

    /// Does the one thing with a server that is ready for it.
    static func perform(_ operation: Operation, server: McpServer, send: (String, [String: Any], Int?) async throws -> Any) async throws -> McpResult {
        switch operation {
        case .read(let uri):
            return McpResult(text: try text(try await send("resources/read", ["uri": uri], newId())))
        case .call(let tool, let arguments):
            let result = try await send("tools/call", ["name": tool, "arguments": arguments], newId())
            return McpResult(text: try text(result), failed: (result as? [String: Any])?["isError"] as? Bool == true)
        case .tools(let all), .resources(let all):
            var isResources = false
            if case .resources = operation { isResources = true }
            var found: [Any] = [], cursor: String?
            for _ in 0..<16 {
                let listed = try await send(isResources ? "resources/list" : "tools/list", cursor.map { ["cursor": $0] } ?? [:], newId()) as? [String: Any] ?? [:]
                for item in listed[isResources ? "resources" : "tools"] as? [[String: Any]] ?? [] {
                    let key = item[isResources ? "uri" : "name"] as? String ?? ""
                    if all || (isResources ? server.resources?.contains(key) == true : server.tools.contains(key)) { found.append(item) }
                }
                cursor = listed["nextCursor"] as? String
                if cursor?.isEmpty != false { return McpResult(text: try text(found)) }
            }
            throw MasonError("\(server.name) listed more pages than Mason reads.")
        }
    }

    /// Every tool the server offers, whatever the allowlist says, so the user can choose.
    public static func discover(_ server: McpServer, home: URL = DataHome.url) async throws -> [McpTool] {
        let listed = try JSONSerialization.jsonObject(with: Data(try await request(server, .tools(all: true), home: home).utf8)) as? [[String: Any]] ?? []
        let tools = listed.map { item -> McpTool in
            let schema = (item["inputSchema"]).flatMap { try? JSONSerialization.data(withJSONObject: $0, options: [.sortedKeys]) }.map { String(decoding: $0, as: UTF8.self) } ?? "{}"
            return McpTool(name: item["name"] as? String ?? "", description: item["description"] as? String ?? "", readOnly: (item["annotations"] as? [String: Any])?["readOnlyHint"] as? Bool, schema: schema)
        }
        knownLock.withLock { known[key(server)] = (tools, Date()) }
        return tools
    }

    /// Ends every stdio server kept running.
    public static func stopAll() async { await McpPool.shared.stopAll() }

    static func text(_ value: Any) throws -> String {
        String(decoding: try JSONSerialization.data(withJSONObject: value, options: [.sortedKeys, .fragmentsAllowed]), as: UTF8.self)
    }
}
