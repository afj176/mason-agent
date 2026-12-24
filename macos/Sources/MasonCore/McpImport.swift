import Foundation

/// Taking over the servers a project's .mcp.json lists (docs/design/review-fixes.md §20): what each one needs comes along,
/// also its environment variables; what can't be taken over is named with the reason and stops no other server.
extension Mcp {
    /// One entry of the file: the server it describes, or why Mason can't take it over; and what the user should know about it.
    private struct Entry { var server: McpServer, reason = "", notes: [String] = [] }

    /// Numbers, true and false are taken as they are written.
    private static func written(_ value: Any?) -> String? {
        if let text = value as? String { return text }
        guard let value, !(value is NSNull), !(value is [Any]), !(value is [String: Any]) else { return nil }
        return (try? JSONSerialization.data(withJSONObject: value, options: [.fragmentsAllowed])).map { String(decoding: $0, as: UTF8.self) }
    }
    private static func values(_ given: Any?) throws -> [String: String]? {
        guard let given = given as? [String: Any], !given.isEmpty else { return nil }
        var found: [String: String] = [:]
        for (name, value) in given.sorted(by: { $0.key < $1.key }) {
            guard let text = written(value) else { throw MasonError("the value of \(name) is not text") }
            found[name] = text
        }
        return found
    }

    /// The server an entry describes. Throws the reason when Mason can't take it over.
    private static func read(_ value: Any, project: URL, into found: inout Entry) throws {
        let name = found.server.name
        guard let entry = value as? [String: Any] else { throw MasonError("it doesn't describe a server") }
        let url = written(entry["url"]), command = written(entry["command"]), type = written(entry["type"])
        guard url != nil || command != nil else { throw MasonError("it names no program and no address") }
        if let type, !["stdio", "http", "streamablehttp"].contains(type.lowercased().filter { $0 != "-" && $0 != "_" }) { throw MasonError("Mason doesn't know its connection type, \(type)") }
        let used = url != nil ? ["type", "url", "headers"] : ["type", "command", "args", "env"]
        let unused = entry.filter { !($0.value is NSNull) && !used.contains($0.key) }.keys.sorted()
        if !unused.isEmpty { found.notes.append("Mason doesn't use these settings of \(name): " + unused.joined(separator: ", ") + ".") }
        if let url {
            found.server.endpoint = url
            found.server.headers = try values(entry["headers"])
            return
        }
        guard let command else { return }
        found.server.env = try values(entry["env"])
        let listed = entry["args"] as? [Any] ?? []
        let arguments: [String?] = listed.map { written($0) }
        guard !arguments.contains(nil) else { throw MasonError("one of its arguments is not text") }
        found.server.arguments = arguments.compactMap { $0 }
        found.server.executable = command
        func inProject(_ path: String) -> Bool {
            var folder: ObjCBool = false
            return !path.isEmpty && !path.hasPrefix("/") && FileManager.default.fileExists(atPath: project.appendingPathComponent(path).path, isDirectory: &folder) && !folder.boolValue
        }
        // A bare program name is found on PATH, so the registration holds its full path.
        if McpEnvironment.references(command).isEmpty {
            if command.contains("/"), inProject(command) { throw MasonError("\(command) is a program of this project, so add the server yourself with the program's full path") }
            guard let program = McpEnvironment.find(command, project: project) else { throw MasonError("\(command) was not found on this computer") }
            found.server.executable = program
        }
        for argument in found.server.arguments ?? [] where argument.count <= 1000 && inProject(argument) {
            found.notes.append("The argument \(argument) of \(name) is a file in this project. Give its full path, or the server won't find it.")
        }
    }

    /// The entries of a project's .mcp.json (Claude Code's format: {"mcpServers": {name: {command, args, env} or
    /// {url, headers}}}), or why the file gives none.
    private static func entries(_ project: URL) -> (found: [Entry], problem: String?) {
        let file = project.appendingPathComponent(".mcp.json")
        guard FileManager.default.fileExists(atPath: file.path) else { return ([], "This project has no .mcp.json.") }
        guard let data = try? Data(contentsOf: file) else { return ([], "This project's .mcp.json can't be read.") }
        guard data.count <= 262_144 else { return ([], "This project's .mcp.json is larger than 256 KiB.") }
        guard let parsed = try? JSONSerialization.jsonObject(with: data) else { return ([], "This project's .mcp.json can't be read.") }
        guard let listed = (parsed as? [String: Any])?["mcpServers"] as? [String: Any], !listed.isEmpty else { return ([], "This project's .mcp.json lists no servers.") }
        return (listed.sorted { $0.key < $1.key }.map { name, value in
            var entry = Entry(server: McpServer(name: name))
            do { try read(value, project: project, into: &entry) } catch { entry.reason = (error as? MasonError)?.description ?? "it can't be read" }
            return entry
        }, nil)
    }

    /// The servers a project's .mcp.json lists that Mason can take over. Nothing when there is none.
    public static func projectServers(_ project: URL) -> [McpServer] { entries(project).found.filter(\.reason.isEmpty).map(\.server) }

    /// Those that are not registered yet: what is offered for import.
    public static func importable(_ project: URL, home: URL) -> [McpServer] {
        let names = Set(((try? all(home: home)) ?? []).map { $0.name.lowercased() })
        return projectServers(project).filter { !names.contains($0.name.lowercased()) }
    }

    /// Registers the project's .mcp.json servers that are not registered yet, with no tools allowed until the user chooses.
    /// Returns what was done, for the user: also the names of the values that came along, never the values.
    public static func importProject(_ project: URL, home: URL) throws -> String {
        let (found, problem) = entries(project)
        if let problem { return problem }
        var registered = try toChange(home: home), added: [McpServer] = [], skipped: [String] = [], notes: [String] = []
        for entry in found where !registered.contains(where: { $0.name.lowercased() == entry.server.name.lowercased() }) {
            var reason = entry.reason
            if reason.isEmpty {
                do { try validate(entry.server); if registered.count >= 16 { reason = "Mason keeps at most 16 servers" } } catch {
                    reason = (error as? MasonError)?.description ?? "it is not valid"
                    if reason.hasSuffix(".") { reason.removeLast() }
                }
            }
            guard reason.isEmpty else { skipped.append("\(entry.server.name) (\(reason))"); continue }
            registered.append(entry.server); added.append(entry.server); notes += entry.notes
        }
        if added.isEmpty, skipped.isEmpty { return "Every server in .mcp.json is registered already." }
        var said: [String] = []
        if !added.isEmpty {
            try save(registered, home: home)
            said.append("Registered " + added.map(\.name).joined(separator: ", ") + " from .mcp.json. No tools are allowed yet: choose them with /mcp allow NAME TOOL… in mason.")
            var kept: [String] = [], read: [String] = []
            for server in added {
                let values = [server.env, server.headers].flatMap { ($0 ?? [:]).sorted { $0.key < $1.key } }
                for (name, value) in values where McpEnvironment.references(value).isEmpty && !kept.contains(name) { kept.append(name) }
                for text in (server.arguments ?? []) + [server.endpoint, server.executable ?? ""] + values.map(\.value) {
                    for name in McpEnvironment.references(text) where !read.contains(name) { read.append(name) }
                }
            }
            if !kept.isEmpty { said.append("Also took over \(names(kept)). \(kept.count == 1 ? "It is" : "They are") kept in Mason's data folder on this computer.") }
            if !read.isEmpty { said.append("\(names(read)) \(read.count == 1 ? "is" : "are") read from your environment when the server starts.") }
        }
        said += notes
        if !skipped.isEmpty { said.append("Not registered: " + skipped.joined(separator: "; ")) }
        return said.joined(separator: "\n")
    }

    private static func names(_ names: [String]) -> String { names.count == 1 ? names[0] : names.dropLast().joined(separator: ", ") + " and " + (names.last ?? "") }
}
