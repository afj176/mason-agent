import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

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

    public init(name: String, endpoint: String = "", tools: [String] = [], executable: String? = nil, arguments: [String]? = nil, resources: [String]? = nil, enabled: Bool = true,
                headers: [String: String]? = nil, timeoutSeconds: Double? = nil) {
        self.name = name; self.endpoint = endpoint; self.tools = tools; self.executable = executable; self.arguments = arguments; self.resources = resources; self.enabled = enabled
        self.headers = headers; self.timeoutSeconds = timeoutSeconds
    }

    enum CodingKeys: String, CodingKey, CaseIterable {
        case name = "Name", endpoint = "Endpoint", tools = "Tools", executable = "Executable", arguments = "Arguments", resources = "Resources", enabled = "Enabled"
        case headers = "Headers", timeoutSeconds = "TimeoutSeconds"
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
    }

    /// How the server is reached, for display and approvals.
    public var transport: String { executable.map { ([$0] + (arguments ?? [])).joined(separator: " ") } ?? endpoint }
    /// The time one request may take.
    public var timeout: TimeInterval { min(600, max(1, timeoutSeconds ?? Mcp.deadline)) }
    /// The host of an HTTPS server, which asks before Mason first talks to it; nil for one on this computer or a program.
    public var remoteHost: String? {
        guard executable == nil, endpoint.lowercased().hasPrefix("https://") else { return nil }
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

public enum Mcp {
    public static let protocolVersion = "2025-06-18"
    static let replyLimit = 1024 * 1024
    static let deadline: TimeInterval = 20

    static func file(_ home: URL) -> URL { home.appendingPathComponent("mcp-servers.json") }

    /// Every registration, including servers that are switched off.
    public static func all(home: URL) throws -> [McpServer] {
        let path = file(home)
        guard FileManager.default.fileExists(atPath: path.path) else { return [] }
        let data = try Data(contentsOf: path)
        guard data.count <= 262_144 else { throw MasonError("The MCP configuration is larger than 256 KiB.") }
        return try JSONDecoder().decode([McpServer].self, from: data)
    }

    /// The servers the agent may use: switched on and valid. A broken file gives no servers, not an error mid-request.
    public static func enabled(home: URL) -> [McpServer] {
        guard let servers = try? all(home: home), servers.count <= 16, Set(servers.map(\.name)).count == servers.count else { return [] }
        return servers.filter { $0.enabled && (try? validate($0)) != nil }
    }

    public static func save(_ servers: [McpServer], home: URL) throws {
        guard servers.count <= 16, Set(servers.map(\.name)).count == servers.count else { throw MasonError("Register up to 16 MCP servers with distinct names.") }
        for server in servers where server.enabled { try validate(server) }
        let encoder = JSONEncoder(); encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(servers)
        guard data.count <= 262_144 else { throw MasonError("The MCP configuration is larger than 256 KiB.") }
        try FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        try data.write(to: file(home), options: .atomic)
    }

    public static func validate(_ server: McpServer) throws {
        let name = server.name.trimmingCharacters(in: .whitespaces)
        guard !name.isEmpty, name.count <= 64, !name.contains("/"), server.tools.count <= 64 else { throw MasonError("An MCP server needs a short name without a slash and at most 64 tools.") }
        if let resources = server.resources, resources.count > 64 || resources.contains(where: { $0.trimmingCharacters(in: .whitespaces).isEmpty || $0.count > 2000 }) {
            throw MasonError("The resource list of \(server.name) is not valid.")
        }
        if let executable = server.executable {
            guard executable.hasPrefix("/"), FileManager.default.isExecutableFile(atPath: executable), (server.arguments ?? []).count <= 40, !(server.arguments ?? []).contains(where: { $0.count > 4000 }) else {
                throw MasonError("Register a program by its full path. \(executable) is not a program Mason can start.")
            }
            return
        }
        // Plain http only to a literal loopback address (a name could be pointed somewhere else); anything else is https,
        // and each new host asks before Mason talks to it (harness-parity §11).
        guard let url = URLComponents(string: server.endpoint), let host = url.host, url.user == nil, url.password == nil, url.fragment == nil else {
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

    /// What a stdio server's approval is tied to: its program and arguments (FNV-1a, as on Linux). A changed command asks again.
    static func startKey(_ server: McpServer) -> String {
        var hash: UInt64 = 1469598103934665603
        for byte in ([server.executable ?? ""] + (server.arguments ?? [])).joined(separator: "\u{1f}").utf8 { hash ^= UInt64(byte); hash = hash &* 1099511628211 }
        return String(format: "%016llx", hash)
    }
    static func startedFile(_ home: URL) -> URL { home.appendingPathComponent("mcp-started.json") }

    /// Whether Mason may start this server by itself, to read its tools' schemas: an HTTP server always; a program once
    /// the user let Mason start it with this command.
    public static func startApproved(_ server: McpServer, home: URL) -> Bool {
        guard server.executable != nil else { return true }
        let saved = (try? Data(contentsOf: startedFile(home))).flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: String] } ?? [:]
        return saved[server.name] == startKey(server)
    }

    /// Remembers that the user let Mason start this server with this command.
    public static func rememberStart(_ server: McpServer, home: URL) {
        guard server.executable != nil else { return }
        var saved = (try? Data(contentsOf: startedFile(home))).flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: String] } ?? [:]
        saved[server.name] = startKey(server)
        try? FileManager.default.createDirectory(at: home, withIntermediateDirectories: true)
        if let data = try? JSONSerialization.data(withJSONObject: saved, options: [.prettyPrinted, .sortedKeys]) { try? data.write(to: startedFile(home), options: .atomic) }
    }

    // MARK: native tools

    /// A native tool's name: mcp__<server>__<tool>, with characters a function name cannot hold turned into _.
    public static func nativeName(_ server: String, _ tool: String) -> String {
        let name = String(("mcp__" + server + "__" + tool).map { $0.isLetter && $0.isASCII || $0.isNumber && $0.isASCII || $0 == "_" || $0 == "-" ? $0 : "_" })
        return String(name.prefix(64))
    }

    private static let knownLock = NSLock()
    private static var known: [String: [McpTool]] = [:]
    static func key(_ server: McpServer) -> String { server.name + "\u{1f}" + server.endpoint + (server.executable ?? "") + "\u{1f}" + (server.arguments ?? []).joined(separator: "\u{1f}") }

    /// The allowed tools of each server, with their schemas, asked once per process and remembered. A server that
    /// does not answer offers nothing.
    public static func nativeTools(_ servers: [McpServer]) async -> [(server: McpServer, tool: McpTool)] {
        var found: [(server: McpServer, tool: McpTool)] = []
        for server in servers {
            let key = key(server)
            var offered = knownLock.withLock { known[key] }
            if offered == nil {
                offered = (try? await discover(server)) ?? []
                knownLock.withLock { known[key] = offered }
            }
            for tool in offered ?? [] where server.tools.contains(tool.name) { found.append((server, tool)) }
        }
        return found
    }

    /// The tool spec the model is sent for one native tool.
    public static func spec(_ server: McpServer, _ tool: McpTool) -> ToolSpec {
        var schema = (try? JSONSerialization.jsonObject(with: Data(tool.schema.utf8))) as? [String: Any] ?? [:]
        if schema["type"] == nil { schema["type"] = "object" }
        if schema["properties"] == nil { schema["properties"] = [String: Any]() }
        let said = tool.description.isEmpty ? "A tool of the MCP server \(server.name)." : String(tool.description.prefix(1000))
        return ToolSpec(name: nativeName(server.name, tool.name), description: said + " (MCP server \(server.name); the user is asked first.)", parameters: schema)
    }

    // MARK: .mcp.json

    /// The servers a project's .mcp.json lists (Claude Code's format: {"mcpServers": {name: {command, args} or
    /// {url, headers}}}), for the user to import. Nothing when there is none.
    public static func projectServers(_ project: URL) -> [McpServer] {
        let file = project.appendingPathComponent(".mcp.json")
        guard let data = try? Data(contentsOf: file), data.count <= 262_144,
              let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any], let listed = root["mcpServers"] as? [String: Any] else { return [] }
        var servers: [McpServer] = []
        for (name, value) in listed.sorted(by: { $0.key < $1.key }) {
            guard let entry = value as? [String: Any] else { continue }
            var server = McpServer(name: name)
            if let url = entry["url"] as? String { server.endpoint = url }
            else if var command = entry["command"] as? String {
                // A bare program name is found on PATH, so the registration holds its full path.
                if !command.contains("/") {
                    for folder in (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":") where FileManager.default.isExecutableFile(atPath: String(folder) + "/" + command) {
                        command = String(folder) + "/" + command; break
                    }
                }
                server.executable = command
                server.arguments = (entry["args"] as? [Any])?.compactMap { $0 as? String }
            } else { continue }
            if let headers = entry["headers"] as? [String: Any] { server.headers = headers.compactMapValues { $0 as? String } }
            servers.append(server)
        }
        return servers
    }

    /// The servers a project's .mcp.json lists that are not registered yet: what is offered for import.
    public static func importable(_ project: URL, home: URL) -> [McpServer] {
        let names = Set(((try? all(home: home)) ?? []).map { $0.name.lowercased() })
        return projectServers(project).filter { !names.contains($0.name.lowercased()) }
    }

    /// Registers them, with no tools allowed yet. A server that is not valid here is left out and named.
    @discardableResult
    public static func importServers(_ servers: [McpServer], home: URL) throws -> (added: [String], skipped: [String]) {
        var all = try all(home: home), added: [String] = [], skipped: [String] = []
        for server in servers where !all.contains(where: { $0.name.lowercased() == server.name.lowercased() }) {
            if (try? validate(server)) == nil { skipped.append(server.name); continue }
            all.append(server); added.append(server.name)
        }
        try save(all, home: home)
        return (added, skipped)
    }

    // MARK: talking to a server

    public enum Operation { case tools(all: Bool), call(tool: String, arguments: [String: Any]), resources(all: Bool), read(uri: String) }

    /// Does one thing on a server. A stdio server stays running for the session; an HTTP server is connected for the
    /// request. Returns the result as JSON text.
    public static func request(_ server: McpServer, _ operation: Operation, home: URL = DataHome.url) async throws -> String {
        try validate(server)
        if case .call(let tool, _) = operation, !server.tools.contains(tool) { throw MasonError("\(tool) is not in the tools allowed for \(server.name).") }
        if case .read(let uri) = operation, server.resources?.contains(uri) != true { throw MasonError("\(uri) is not in the resources allowed for \(server.name).") }
        let link: McpLink
        if server.executable != nil {
            link = try await McpPool.shared.link(server)
        } else {
            link = McpHttp(server, token: await McpOAuth.token(for: server, home: home))
        }
        do {
            if server.executable == nil { _ = try await initialize(link, server) }
            let result = try await perform(operation, on: link, server: server)
            if server.executable == nil { link.close() }
            return result
        } catch {
            if server.executable != nil { await McpPool.shared.drop(server) } else { link.close() }
            if let unauthorized = error as? McpUnauthorized { throw MasonError("\(server.name) needs you to sign in (HTTP \(unauthorized.status)). Sign in with /mcp login \(server.name), or in Settings › MCP servers.") }
            throw error
        }
    }

    static func initialize(_ link: McpLink, _ server: McpServer) async throws -> Any {
        let hello = try await link.send("initialize", ["protocolVersion": protocolVersion, "capabilities": [String: Any](), "clientInfo": ["name": "Mason Agent", "version": "2.0"]], id: 1)
        guard (hello as? [String: Any])?["protocolVersion"] as? String == protocolVersion else { throw MasonError("\(server.name) does not speak MCP \(protocolVersion).") }
        _ = try await link.send("notifications/initialized", [:], id: nil)
        return hello
    }

    private static let ids = NSLock()
    private static var nextId = 100
    static func newId() -> Int { ids.withLock { nextId += 1; return nextId } }

    static func perform(_ operation: Operation, on link: McpLink, server: McpServer) async throws -> String {
        switch operation {
        case .read(let uri):
            return try text(try await link.send("resources/read", ["uri": uri], id: newId()))
        case .call(let tool, let arguments):
            let result = try await link.send("tools/call", ["name": tool, "arguments": arguments], id: newId())
            if (result as? [String: Any])?["isError"] as? Bool == true { throw MasonError("The MCP tool reported a failure: " + (try text(result))) }
            return try text(result)
        case .tools(let all), .resources(let all):
            var isResources = false
            if case .resources = operation { isResources = true }
            var found: [Any] = [], cursor: String?
            for _ in 0..<16 {
                let listed = try await link.send(isResources ? "resources/list" : "tools/list", cursor.map { ["cursor": $0] } ?? [:], id: newId()) as? [String: Any] ?? [:]
                for item in listed[isResources ? "resources" : "tools"] as? [[String: Any]] ?? [] {
                    let key = item[isResources ? "uri" : "name"] as? String ?? ""
                    if all || (isResources ? server.resources?.contains(key) == true : server.tools.contains(key)) { found.append(item) }
                }
                cursor = listed["nextCursor"] as? String
                if cursor?.isEmpty != false { return try text(found) }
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
        knownLock.withLock { known[key(server)] = tools }
        return tools
    }

    /// Ends every stdio server kept running.
    public static func stopAll() async { await McpPool.shared.stopAll() }

    static func text(_ value: Any) throws -> String {
        String(decoding: try JSONSerialization.data(withJSONObject: value, options: [.sortedKeys, .fragmentsAllowed]), as: UTF8.self)
    }

    /// The reply with this id out of one JSON-RPC message; nil when the message is something else.
    static func match(_ json: String, id: Int) throws -> Any? {
        guard let object = try? JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any], (object["id"] as? Int) == id else { return nil }
        if let error = object["error"] { throw MasonError("The MCP server answered with an error: " + ((try? text(error)) ?? "unknown")) }
        guard let result = object["result"] else { throw MasonError("The MCP server sent a reply without a result.") }
        return result
    }
}

/// The stdio servers kept running for the session (harness-parity §11): started once, then each request goes to its
/// server in turn. One that fails mid-request is started again next time.
actor McpPool {
    static let shared = McpPool()
    private var links: [String: McpStdio] = [:]

    func link(_ server: McpServer) async throws -> McpLink {
        let key = Mcp.key(server)
        if let running = links[key], running.process.isRunning { return running }
        let started = try McpStdio(server)
        do { _ = try await Mcp.initialize(started, server) } catch { started.close(); throw error }
        links[key] = started
        return started
    }

    func drop(_ server: McpServer) {
        links.removeValue(forKey: Mcp.key(server))?.close()
    }

    func stopAll() {
        for link in links.values { link.close() }
        links = [:]
    }
}

protocol McpLink: AnyObject {
    /// Sends one message. With an id it waits for and returns that reply's result; without one it is a notification.
    func send(_ method: String, _ parameters: [String: Any], id: Int?) async throws -> Any
    func close()
}

/// The server answered 401 or 403: it needs the user to sign in (OAuth).
struct McpUnauthorized: Error { let status: Int }

/// Streamable HTTP: each message is a POST, answered with JSON or a short event stream.
final class McpHttp: NSObject, McpLink, URLSessionTaskDelegate, @unchecked Sendable {
    let server: McpServer
    let token: String?
    var sessionId: String?
    lazy var session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.timeoutIntervalForRequest = server.timeout; configuration.timeoutIntervalForResource = server.timeout
        return URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
    }()
    init(_ server: McpServer, token: String? = nil) { self.server = server; self.token = token }

    /// A registered server must answer itself; a redirect could lead somewhere else.
    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(nil)
    }

    func perform(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        try await withCheckedThrowingContinuation { continuation in
            session.dataTask(with: request) { data, response, error in
                if let response = response as? HTTPURLResponse { continuation.resume(returning: (data ?? Data(), response)) }
                else { continuation.resume(throwing: MasonError("\(self.server.name) did not answer at \(self.server.endpoint)" + (error.map { ": \($0.localizedDescription)" } ?? "."))) }
            }.resume()
        }
    }

    func send(_ method: String, _ parameters: [String: Any], id: Int?) async throws -> Any {
        guard let url = URL(string: server.endpoint) else { throw MasonError("\(server.endpoint) is not an address.") }
        var message: [String: Any] = ["jsonrpc": "2.0", "method": method, "params": parameters]
        if let id { message["id"] = id }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.httpBody = try JSONSerialization.data(withJSONObject: message)
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.setValue("application/json, text/event-stream", forHTTPHeaderField: "Accept")
        for (header, value) in server.headers ?? [:] { request.setValue(value, forHTTPHeaderField: header) }
        if let token { request.setValue("Bearer " + token, forHTTPHeaderField: "Authorization") }
        if let sessionId { request.setValue(sessionId, forHTTPHeaderField: "Mcp-Session-Id") }
        if method != "initialize" { request.setValue(Mcp.protocolVersion, forHTTPHeaderField: "MCP-Protocol-Version") }
        let (data, response) = try await perform(request)
        if response.statusCode == 401 || response.statusCode == 403 { throw McpUnauthorized(status: response.statusCode) }
        guard (200..<300).contains(response.statusCode) else { throw MasonError("\(server.name) answered \(method) with HTTP \(response.statusCode).") }
        if method == "initialize", let given = response.value(forHTTPHeaderField: "Mcp-Session-Id") { sessionId = given }
        guard let id else { return NSNull() }
        guard data.count <= Mcp.replyLimit else { throw MasonError("The reply from \(server.name) is larger than 1 MiB.") }
        let body = String(decoding: data, as: UTF8.self)
        if (response.value(forHTTPHeaderField: "Content-Type") ?? "").lowercased().hasPrefix("text/event-stream") {
            for event in body.replacingOccurrences(of: "\r\n", with: "\n").components(separatedBy: "\n\n") {
                let json = event.split(separator: "\n").filter { $0.hasPrefix("data:") }.map { $0.dropFirst(5).trimmingCharacters(in: .whitespaces) }.joined(separator: "\n")
                if !json.isEmpty, let result = try Mcp.match(json, id: id) { return result }
            }
        } else if let result = try Mcp.match(body, id: id) { return result }
        throw MasonError("\(server.name) did not answer \(method).")
    }

    func close() {
        if let sessionId, let url = URL(string: server.endpoint) {
            var request = URLRequest(url: url)
            request.httpMethod = "DELETE"
            request.setValue(sessionId, forHTTPHeaderField: "Mcp-Session-Id")
            request.setValue(Mcp.protocolVersion, forHTTPHeaderField: "MCP-Protocol-Version")
            for (header, value) in server.headers ?? [:] { request.setValue(value, forHTTPHeaderField: header) }
            if let token { request.setValue("Bearer " + token, forHTTPHeaderField: "Authorization") }
            session.dataTask(with: request).resume()
        }
        session.finishTasksAndInvalidate()
    }
}

/// A server started as a program: one JSON message per line on its standard input and output. It keeps running
/// between requests; each request has the server's time limit, and one that runs past it ends the server.
final class McpStdio: McpLink, @unchecked Sendable {
    let server: McpServer
    let process = Process()
    let input = Pipe(), output = Pipe()
    var pending = Data()
    /// One request at a time.
    let queue = DispatchQueue(label: "mason.mcp.stdio")

    init(_ server: McpServer) throws {
        self.server = server
        let executable = server.executable ?? ""
        process.executableURL = URL(fileURLWithPath: executable)
        process.arguments = server.arguments ?? []
        process.currentDirectoryURL = URL(fileURLWithPath: executable).deletingLastPathComponent()
        var environment = ProcessInfo.processInfo.environment
        for variable in ["NODE_OPTIONS", "NODE_PATH", "PYTHONPATH", "PYTHONHOME"] { environment.removeValue(forKey: variable) }
        process.environment = environment
        process.standardInput = input; process.standardOutput = output; process.standardError = FileHandle.nullDevice
        signal(SIGPIPE, SIG_IGN)
        do { try process.run() } catch { throw MasonError("\(server.name) could not be started: \(error.localizedDescription)") }
        // Close this side's copies of the server's ends, so its exit is seen as the end of its output.
        try? output.fileHandleForWriting.close()
        try? input.fileHandleForReading.close()
    }

    func send(_ method: String, _ parameters: [String: Any], id: Int?) async throws -> Any {
        var message: [String: Any] = ["jsonrpc": "2.0", "method": method, "params": parameters]
        if let id { message["id"] = id }
        var line = try JSONSerialization.data(withJSONObject: message)
        guard line.count <= 32768 else { throw MasonError("The request to \(server.name) is larger than 32 KiB.") }
        line.append(0x0A)
        let payload = line
        let name = server.name, input = input, output = output, limit = server.timeout, started = process
        return try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Any, Error>) in
            queue.async { [self] in
                // A request past the server's time limit ends the server; the pool starts it again next time.
                var answered = false
                let lock = NSLock()
                DispatchQueue.global().asyncAfter(deadline: .now() + limit) {
                    lock.lock(); let done = answered; lock.unlock()
                    // SIGKILL: a server that stopped answering may not heed a polite request to end.
                    if !done, started.isRunning { kill(started.processIdentifier, SIGKILL) }
                }
                defer { lock.lock(); answered = true; lock.unlock() }
                do {
                    try input.fileHandleForWriting.write(contentsOf: payload)
                    guard let id else { continuation.resume(returning: NSNull()); return }
                    var received = 0
                    while true {
                        while let end = pending.firstIndex(of: 0x0A) {
                            let text = String(decoding: pending[pending.startIndex..<end], as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                            pending = Data(pending[pending.index(after: end)...])
                            if !text.isEmpty, let result = try Mcp.match(text, id: id) { continuation.resume(returning: result); return }
                        }
                        let more = output.fileHandleForReading.availableData
                        if more.isEmpty { throw MasonError("\(name) stopped before answering \(method)" + (started.isRunning ? "." : " (within its \(Int(limit))-second limit).")) }
                        received += more.count
                        if received > Mcp.replyLimit { throw MasonError("The reply from \(name) is larger than 1 MiB.") }
                        pending.append(more)
                    }
                } catch { continuation.resume(throwing: (error as? MasonError) ?? MasonError("\(name) could not be reached: \(error.localizedDescription)")) }
            }
        }
    }

    func close() {
        try? input.fileHandleForWriting.close()
        let started = process
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.25) { if started.isRunning { started.terminate() } }
    }
}
