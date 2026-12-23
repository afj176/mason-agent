import Foundation

/// The programs MCP servers run as, and the environment variables they get (docs/design/review-fixes.md §20).
public enum McpEnvironment {
    /// What Mason itself finds in its environment, with PATH as in the person's own terminal: where references are looked
    /// up, programs are found and a server's own environment starts from.
    static var own: () -> [String: String] = { LoginPath.shared.environment }

    // MARK: references

    private struct Reference { var range: Range<String.Index>, name: String, fallback: String? }

    /// The next ${NAME} or ${NAME:-default} in a text, from `from` on.
    private static func next(_ text: String, from: String.Index) -> Reference? {
        guard let found = text.range(of: #"\$\{[A-Za-z_][A-Za-z0-9_]*(:-[^}]*)?\}"#, options: .regularExpression, range: from..<text.endIndex) else { return nil }
        let inside = text[found].dropFirst(2).dropLast()
        guard let mark = inside.range(of: ":-") else { return Reference(range: found, name: String(inside), fallback: nil) }
        return Reference(range: found, name: String(inside[..<mark.lowerBound]), fallback: String(inside[mark.upperBound...]))
    }

    /// The variables a text names as ${NAME} or ${NAME:-default}, each once. They stay as written in a registration and are
    /// read from Mason's own environment when the server is used, so a key that lives in the environment is never copied.
    static func references(_ text: String) -> [String] {
        var names: [String] = [], from = text.startIndex
        while let found = next(text, from: from) {
            if !names.contains(found.name) { names.append(found.name) }
            from = found.range.upperBound
        }
        return names
    }

    /// The text with its references filled in. An empty variable counts as missing when there is a default.
    static func resolve(_ text: String, server: String) throws -> String {
        guard text.contains("${") else { return text }
        let variables = own()
        var filled = "", from = text.startIndex
        while let found = next(text, from: from) {
            filled += text[from..<found.range.lowerBound]
            if let value = variables[found.name], !value.isEmpty || found.fallback == nil { filled += value }
            else if let fallback = found.fallback { filled += fallback }
            else { throw MasonError("\(server) needs the environment variable \(found.name), which isn't set.") }
            from = found.range.upperBound
        }
        return filled + text[from...]
    }

    /// The registration with every reference filled in, for connecting only: it is never shown or saved.
    static func resolved(_ server: McpServer) throws -> McpServer {
        var ready = server
        ready.endpoint = try resolve(server.endpoint, server: server.name)
        ready.executable = try server.executable.map { try resolve($0, server: server.name) }
        ready.arguments = try server.arguments?.map { try resolve($0, server: server.name) }
        ready.headers = try server.headers?.mapValues { try resolve($0, server: server.name) }
        ready.env = try server.env?.mapValues { try resolve($0, server: server.name) }
        return ready
    }

    // MARK: variables

    /// Variables as the forms take them: one NAME=value a line. Nothing when there are none.
    public static func parse(_ text: String) throws -> [String: String]? {
        var variables: [String: String] = [:]
        for line in text.components(separatedBy: .newlines).map({ $0.trimmingCharacters(in: .whitespaces) }) where !line.isEmpty { try add(line, to: &variables) }
        return variables.isEmpty ? nil : variables
    }

    /// Takes one NAME=value into the variables.
    static func add(_ line: String, to variables: inout [String: String]) throws {
        guard let equals = line.firstIndex(of: "="), equals != line.startIndex else { throw MasonError("Write each variable as NAME=value.") }
        variables[line[..<equals].trimmingCharacters(in: .whitespaces)] = line[line.index(after: equals)...].trimmingCharacters(in: .whitespaces)
    }

    /// The names of a server's variables, to show; their values never are. Nothing when it has none.
    public static func names(_ server: McpServer) -> String? {
        guard let variables = server.env, !variables.isEmpty else { return nil }
        return variables.keys.sorted().joined(separator: ", ")
    }

    static func validate(_ server: McpServer) throws {
        for (name, value) in server.env ?? [:] {
            if name.isEmpty || name.unicodeScalars.contains(where: { $0.value <= 0x20 || $0 == "=" || $0.value == 0x7F }) { throw MasonError("\"\(name)\" is not a name for an environment variable.") }
            if value.contains("\0") || value.utf8.count > 32000 { throw MasonError("The value of \(name) can't be used in an environment variable.") }
        }
        if (server.env ?? [:]).count > 64 { throw MasonError("\(server.name) has more than 64 environment variables.") }
    }

    /// What tells two registrations apart by their variables, as written; empty without any, so approvals saved before
    /// servers had variables still hold.
    static func key(_ server: McpServer) -> String {
        (server.env ?? [:]).sorted { $0.key < $1.key }.map { "\u{1e}" + $0.key + "=" + $0.value }.joined()
    }

    /// What a server program finds in its environment: Mason's own, without the variables that would change what it loads,
    /// and the registration's.
    static func variables(for server: McpServer) -> [String: String] {
        var variables = own()
        for name in ["NODE_OPTIONS", "NODE_PATH", "PYTHONPATH", "PYTHONHOME"] { variables.removeValue(forKey: name) }
        // npx looks for node, which lies next to it, on PATH. The folder is not there when Mason was started from the Dock.
        let folder = URL(fileURLWithPath: server.executable ?? "/").deletingLastPathComponent().path, path = variables["PATH"] ?? ""
        if !path.split(separator: ":").contains(Substring(folder)) { variables["PATH"] = path.isEmpty ? folder : path + ":" + folder }
        for (name, value) in server.env ?? [:] { variables[name] = value }
        return variables
    }

    // MARK: programs

    static func canStart(_ path: String) -> Bool {
        var folder: ObjCBool = false
        return path.hasPrefix("/") && FileManager.default.fileExists(atPath: path, isDirectory: &folder) && !folder.boolValue && FileManager.default.isExecutableFile(atPath: path)
    }

    /// The full path of a program: as given, or for a bare name such as npx the first one on PATH or where Homebrew puts
    /// programs, which an app started from the Dock doesn't have on PATH. Programs inside `project` are passed over.
    /// Nothing when there is none Mason can start.
    public static func find(_ name: String, project: URL? = nil) -> String? {
        let name = name.trimmingCharacters(in: .whitespaces)
        if name.isEmpty { return nil }
        if name.contains("/") { return canStart(name) ? name : nil }
        let inside = project.map { $0.standardizedFileURL.path + "/" }
        let folders = (own()["PATH"] ?? "").split(separator: ":").map(String.init) + ["/opt/homebrew/bin", "/usr/local/bin"]
        for folder in folders {
            let program = URL(fileURLWithPath: folder).appendingPathComponent(name).standardizedFileURL.path
            if canStart(program), inside.map({ program.hasPrefix($0) }) != true { return program }
        }
        return nil
    }

    /// The program a person typed, by its full path; throws when it is not there. One that names a variable is left as typed
    /// and looked at when it starts.
    public static func require(_ name: String) throws -> String {
        if let program = find(name) { return program }
        if !FileManager.default.fileExists(atPath: name), references(name).isEmpty { throw MasonError("\(name) was not found on this computer.") }
        return name
    }

    /// Splits a line into words as a shell does: quotes keep words together, and a backslash keeps the next character.
    public static func words(_ line: String) -> [String] {
        var words: [String] = [], word = "", any = false, quote: Character?
        let all = Array(line)
        var at = 0
        while at < all.count {
            let c = all[at]
            if c == "\\", quote != "'", at + 1 < all.count, quote == nil || all[at + 1] == "\"" || all[at + 1] == "\\" {
                at += 1
                word.append(all[at]); any = true
            } else if let open = quote {
                if c == open { quote = nil } else { word.append(c) }
                any = true
            } else if c == "\"" || c == "'" {
                quote = c; any = true
            } else if c.isWhitespace {
                if any { words.append(word) }
                word = ""; any = false
            } else {
                word.append(c); any = true
            }
            at += 1
        }
        return any ? words + [word] : words
    }

    /// A server as typed: NAME [--env NAME=VALUE]… PROGRAM [ARGS], or NAME, an address and how it is asked.
    public static func typed(_ words: [String]) throws -> McpServer {
        let usage = MasonError("Use /mcp add NAME https://HOST/mcp [--header NAME:VALUE] [--timeout SECONDS], or /mcp add NAME [--env NAME=VALUE] PROGRAM [ARGS].")
        var server = McpServer(name: words.first ?? ""), rest = words.dropFirst(), variables: [String: String] = [:]
        while let option = rest.first, option.hasPrefix("-") {
            rest.removeFirst()
            if option == "--" { break }
            if option == "--env" || option == "-e", let variable = rest.popFirst() { try add(variable, to: &variables) }
            else if option.hasPrefix("--env=") { try add(String(option.dropFirst(6)), to: &variables) }
            else { throw usage }
        }
        guard let place = rest.popFirst() else { throw usage }
        guard place.contains("://") else {
            server.executable = try require(place)
            server.arguments = Array(rest)
            server.env = variables.isEmpty ? nil : variables
            return server
        }
        guard variables.isEmpty else { throw usage }
        server.endpoint = place
        while let option = rest.popFirst() {
            guard let value = rest.popFirst() else { throw MasonError("\(option) needs a value.") }
            switch option {
            case "--header":
                guard let colon = value.firstIndex(of: ":") else { throw MasonError("Write a header as NAME:VALUE.") }
                server.headers = (server.headers ?? [:]).merging([String(value[..<colon]): value[value.index(after: colon)...].trimmingCharacters(in: .whitespaces)]) { $1 }
            case "--timeout":
                guard let seconds = Double(value), (1...600).contains(seconds) else { throw MasonError("--timeout takes 1 to 600 seconds.") }
                server.timeoutSeconds = seconds
            default: throw MasonError("Unknown option \(option). Use --header or --timeout.")
            }
        }
        return server
    }
}
