import Foundation

/// In Auto, commands have no network. With "ask when needed" on, the sandbox may reach one thing: a relay Mason runs
/// on this computer, set as every command's proxy (docs/design/sandbox.md §7). The relay tunnels (CONNECT) or forwards
/// plain HTTP to a public, named host, and only after the user has allowed that host and port. A command cannot use
/// it to reach this computer or the local network.
public enum NetworkPolicy {
    /// The destination as it will be asked about: a DNS name, lowercased. Anything but a public name is refused.
    public static func host(_ value: String, port: Int) throws -> String {
        guard (1...65535).contains(port), (3...253).contains(value.utf8.count), value == value.trimmingCharacters(in: .whitespaces), !value.hasSuffix("."), !value.contains(":") else {
            throw MasonError("Only a named host and a port from 1 to 65535 are relayed.")
        }
        let name = value.lowercased()
        let labels = name.split(separator: ".", omittingEmptySubsequences: false)
        let numeric = labels.allSatisfy { !$0.isEmpty && $0.allSatisfy { $0.isASCII && $0.isNumber } }
        let wellFormed = labels.allSatisfy { label in
            (1...63).contains(label.count) && label.first != "-" && label.last != "-" && label.allSatisfy { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-") }
        }
        guard labels.count >= 2, !numeric, wellFormed, name != "localhost", !name.hasSuffix(".localhost"), !name.hasSuffix(".local"), !name.hasSuffix(".internal") else {
            throw MasonError("A local or malformed destination is not relayed.")
        }
        return name
    }

    /// What an approval names: the host alone for HTTPS on 443 (as saved rules always have), host:port otherwise.
    public static func subject(_ host: String, port: Int) -> String { port == 443 ? host : host + ":\(port)" }

    /// True for an address on the public internet: not this computer, a private network, a link-local, shared,
    /// documentation, benchmark or multicast range, nor an IPv6 form that carries one of those inside it.
    public static func isPublic(_ address: [UInt8]) -> Bool {
        var b = address
        if b.count == 16, b[0..<10].allSatisfy({ $0 == 0 }), b[10] == 0xff, b[11] == 0xff { b = Array(b[12...]) }
        if b.count == 4 {
            return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224 && !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && (16...31).contains(b[1]))
                && !(b[0] == 192 && (b[1] == 168 || b[1] == 0 || b[1] == 2)) && !(b[0] == 100 && (64...127).contains(b[1]))
                && !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100))) && !(b[0] == 203 && b[1] == 0 && b[2] == 113)
        }
        // Global unicast only; documentation, Teredo and 6to4 are refused.
        return b.count == 16 && (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8))) && !(b[0] == 0x20 && b[1] == 0x02)
    }
}

/// What Mason may reach on the internet. Three settings, for this computer (network.json, {"mode":"web"|"offline"})
/// and optionally per session (/network):
/// - "ask", unset (the default since 2.19): sandboxed commands in Auto (through the relay) and web_fetch/web_search both
///   ask before each host, so a package restore asks instead of failing (Codex and Claude Code reach the internet once
///   you allow it).
/// - "web": only the web tools ask and commands stay offline, the default before 2.19.
/// - "off": neither. The web tools are not offered, in the coding agent or in Chat. Stored explicitly as "offline".
/// A session saved with "default" chose web only before 2.19, and still reads as "web".
public enum NetworkSettings {
    public static let help = "Internet for commands in Auto and for web_fetch/web_search: ask before each host, or off"

    /// The settings in the order the app lists them, with their labels.
    public static let modes = ["ask", "web", "off"]
    public static let modeLabels = ["Default: commands and web ask", "Web only: commands offline, web asks", "Off: no internet"]

    private struct Computer: Codable { var mode: String? }
    private static func computer(_ home: URL) -> SavedFile<Computer> { SavedFile(home.appendingPathComponent("network.json"), "The internet setting of this computer") }

    /// The computer's setting: "ask" (unset), "web" or "off". While its file can't be read it counts as off, because "off"
    /// may be what it says (docs/design/review-fixes.md §26).
    public static func mode(home: URL = DataHome.url) -> String {
        do {
            switch try computer(home).read()?.mode {
            case "web": return "web"
            case "offline", "off": return "off"
            default: return "ask"
            }
        } catch { return "off" }
    }

    /// Why the internet counts as off although nobody may have chosen that; nil when the computer's setting can be read.
    public static func computerProblem(home: URL = DataHome.url) -> String? { computer(home).problem }

    /// A session's setting: its own choice when it has made one, otherwise its project's, otherwise the computer's.
    public static func mode(_ session: Session, home: URL = DataHome.url) -> String {
        switch session.network {
        case nil: return project(home: home, workspace: session.listedProject) ?? mode(home: home)
        case "ask": return "ask"
        case "off": return "off"
        default: return "web"
        }
    }

    /// Saves the computer's setting; "ask" removes it, so the computer is back to the default.
    public static func setComputer(_ mode: String, home: URL = DataHome.url) throws {
        let saved = computer(home)
        if mode == "web" || mode == "off" {
            try saved.write(JSONEncoder().encode(Computer(mode: mode == "web" ? "web" : "offline")))
        } else {
            _ = try saved.toChange()
            try? FileManager.default.removeItem(at: saved.url)
        }
    }

    static func projectFile(_ home: URL) -> URL { home.appendingPathComponent("project-network.json") }
    static func projects(_ home: URL) -> SavedFile<[String: String]> { SavedFile(projectFile(home), "The internet settings of your projects") }
    static func projectKey(_ workspace: String) -> String { URL(fileURLWithPath: workspace).standardizedFileURL.resolvingSymlinksInPath().path }

    /// A project's own setting, chosen with "Allow internet for this project"; nil follows the computer's.
    public static func project(home: URL = DataHome.url, workspace: String) -> String? {
        let all = (try? projects(home).read()) ?? [:]
        return all[projectKey(workspace)].flatMap { modes.contains($0) ? $0 : nil }
    }
    /// Why the projects' own settings can't be read; nil when they can be. Sessions follow the computer's until then.
    public static func projectsProblem(home: URL = DataHome.url) -> String? { projects(home).problem }

    /// Saves a project's setting ("ask", "web" or "off"), which its sessions follow unless they chose their own; nil
    /// removes it.
    public static func setProject(_ mode: String?, home: URL = DataHome.url, workspace: String) throws {
        if let mode, !modes.contains(mode) { throw MasonError("Unknown internet setting \(mode).") }
        var all = try projects(home).toChange() ?? [:]
        all[projectKey(workspace)] = mode
        try projects(home).write(JSONEncoder().encode(all))
    }

    /// Whether sandboxed commands in Auto ask for a host (only with "ask"); otherwise they have no network.
    public static func asks(home: URL = DataHome.url) -> Bool { mode(home: home) == "ask" }
    public static func asks(_ session: Session, home: URL = DataHome.url) -> Bool { mode(session, home: home) == "ask" }

    /// Whether web_fetch and web_search are offered: always, unless the setting is "off".
    public static func webAllowed(home: URL = DataHome.url) -> Bool { mode(home: home) != "off" }
    /// Full access opens any site without asking, so the web tools are offered whatever the setting says.
    public static func webAllowed(_ session: Session, home: URL = DataHome.url) -> Bool { AccessLevel.of(session) == .full || mode(session, home: home) != "off" }

    /// What a setting means, in one plain sentence.
    public static func describe(_ mode: String) -> String {
        switch mode {
        case "ask": return "Commands in Auto and web_fetch/web_search ask before each new host."
        case "off": return "No internet: commands in Auto are offline and web_fetch/web_search are not offered."
        default: return "Web only: commands in Auto are offline; web_fetch/web_search ask before each new host."
        }
    }

    /// The hosts the user chose to always allow for this project. A rule names one host exactly.
    public static func alwaysAllowed(home: URL, workspace: String) -> Set<String> {
        Set(ApprovalRules(home: home, workspace: workspace).rules.filter { $0.tool == "network" && $0.deny != true }.map { $0.prefix.lowercased() })
    }

    /// Removes a host from a project's always-allowed list.
    public static func forget(_ host: String, home: URL = DataHome.url, workspace: String) throws {
        var rules = ApprovalRules(home: home, workspace: workspace)
        try rules.mayChange()
        while let index = rules.rules.firstIndex(where: { $0.tool == "network" && $0.deny != true && $0.prefix.lowercased() == host.lowercased() }) { try rules.remove(at: index) }
    }

    // MARK: the hosts Chat may read without asking, for the whole computer

    static func chatSaved(_ home: URL) -> SavedFile<[String]> { SavedFile(home.appendingPathComponent("chat-hosts.json"), "The sites always allowed in Chat") }

    /// The hosts the user chose to always allow in Chat. They are kept apart from every project's list.
    public static func chatHosts(home: URL = DataHome.url) -> [String] { (try? chatSaved(home).read()) ?? [] }
    /// Why they can't be read, for where they are listed; nil when they can be.
    public static func chatHostsProblem(home: URL = DataHome.url) -> String? { chatSaved(home).problem }

    public static func addChatHost(_ host: String, home: URL = DataHome.url) throws { try changeChatHosts(home) { $0 + [host.lowercased()] } }
    public static func removeChatHost(_ host: String, home: URL = DataHome.url) throws { try changeChatHosts(home) { hosts in hosts.filter { $0 != host.lowercased() } } }

    private static func changeChatHosts(_ home: URL, _ change: ([String]) -> [String]) throws {
        let hosts = change(try chatSaved(home).toChange() ?? [])
        try chatSaved(home).write(JSONEncoder().encode(Array(Set(hosts).sorted().prefix(512))))
    }

    public static let note = "Web pages are read over HTTPS from public hosts only. Every new host asks first."

    /// What Chat's tools say while the internet is off on this computer; nil while it isn't.
    public static func chatNote(home: URL = DataHome.url) -> String? {
        if let unread = computerProblem(home: home) { return "Saved with this conversation. " + unread + " It counts as off, so Web stays off." }
        return webAllowed(home: home) ? nil : "Saved with this conversation. The internet is off on this computer, so Web stays off."
    }

    /// /network in a session: ask, web or off choose for this session, default takes the computer's setting, and
    /// "computer ask|web|off|default" changes the computer's setting.
    public static func sessionCommand(_ rest: String, session: inout Session, home: URL = DataHome.url) throws -> String {
        let words = rest.lowercased().split(separator: " ").map(String.init)
        switch words.first {
        case "ask", "web", "off": session.network = words[0]
        case "default": session.network = nil
        case "computer": return try command(words.dropFirst().joined(separator: " "), home: home)
        case nil: break
        default:
            return "/network                      " + help + "\n" +
                "/network ask                  Commands in Auto and web_fetch/web_search ask before each new host\n" +
                "/network web                  Commands in Auto are offline; web_fetch/web_search ask before each new host\n" +
                "/network off                  No internet: commands are offline and the web tools are not offered\n" +
                "/network default              This computer's setting\n" +
                "/network computer ask|web|off|default   The setting new sessions and Chat start with (default: ask)"
        }
        let current = mode(session, home: home)
        var said = "This session: " + describe(current)
        if current != "off" { said += " An answer lasts for that request; Always keeps a host for this project." }
        if let unread = computerProblem(home: home) { said += "\n" + unread + " It counts as off." } else { said += "\nThe computer's setting is " + mode(home: home) + "." }
        let allowed = alwaysAllowed(home: home, workspace: session.listedProject).sorted()
        if !allowed.isEmpty { said += "\nAlways allowed in this project: " + allowed.joined(separator: ", ") }
        if let problem = ApprovalRules(home: home, workspace: session.listedProject).problem { said += "\n" + problem }
        if let unread = projectsProblem(home: home) { said += "\n" + unread }
        return said
    }

    /// The computer's setting, shared by the command line and the app. "ask" and "default" remove the setting (the
    /// default asks); "web" and "off" are stored explicitly.
    public static func command(_ rest: String, home: URL = DataHome.url) throws -> String {
        let word = rest.trimmingCharacters(in: .whitespaces).lowercased()
        if ["ask", "web", "off", "default"].contains(word) {
            try setComputer(word == "default" ? "ask" : word, home: home)
        } else if !word.isEmpty {
            return "/network computer ask       New sessions: commands and web tools ask (the default). Chat: web tools ask\n/network computer web       New sessions: commands offline, web tools ask. Chat: web tools ask\n/network computer off       New sessions and Chat have no internet\n/network computer default   Back to ask"
        }
        let reach = "\nOnly public hosts are reachable, each host and port asked once: not this computer, not your local network (see /sandbox local)."
        if let unread = computerProblem(home: home) { return unread + " It counts as off, so new sessions and Chat have no web tools." + reach }
        let computer = mode(home: home)
        return "On this computer, new sessions start with: " + describe(computer) + (computer == "off" ? " Chat has no web tools." : " In Chat, web_fetch/web_search ask before each new host.") + reach
    }
}

public final class NetworkRelay: @unchecked Sendable {
    public typealias Address = (bytes: [UInt8], port: Int)
    /// The relay listens on 127.0.0.1 at this port.
    public let port: Int
    private let listener: Int32
    private let ask: (String) async -> Bool?
    private let resolve: (String) -> [Address]
    private let publicOnly: Bool
    private let lock = NSLock()
    private let asking = NSLock()
    private var decided: [String: Bool] = [:]
    /// The open question, and the hosts that connections wait for an answer about.
    private var question: Task<Void, Never>?
    private var wanted: [String: Int] = [:]
    /// The commands that have used this relay so far, and the last of them that has ended.
    private var begun = 0, ended = 0
    private var log: [String] = []
    /// Seconds its earlier questions waited for an answer, and when the open one was asked.
    private var waitedBefore: TimeInterval = 0
    private var askedAt: Date?
    private var stopped = false

    /// `approve` is asked once for each host. `resolve` and `publicOnly` exist for tests; a real relay looks names up
    /// with the system and connects only to public addresses.
    public convenience init(approve: @escaping (String) -> Bool, resolve: ((String) -> [Address])? = nil, publicOnly: Bool = true) throws {
        try self.init(ask: { approve($0) }, resolve: resolve, publicOnly: publicOnly)
    }

    /// `ask` asks the user about a host. It is cancelled once the command that wants the host has ended, and gives nil when
    /// that came before the answer: a question nobody answered is asked again.
    init(ask: @escaping (String) async -> Bool?, resolve: ((String) -> [Address])? = nil, publicOnly: Bool = true) throws {
        self.ask = ask
        self.resolve = resolve ?? NetworkRelay.lookup
        self.publicOnly = publicOnly
        let descriptor = NetworkRelay.stream(AF_INET)
        guard descriptor >= 0 else { throw MasonError("The network relay could not start.") }
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard bound == 0, named == 0, listen(descriptor, 32) == 0 else { close(descriptor); throw MasonError("The network relay could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        let thread = Thread { [self] in serve() }
        thread.start()
    }

    /// What the relay let through and what it refused, in order.
    public var receipts: [String] { lock.lock(); defer { lock.unlock() }; return log }

    /// What a command needs in its environment to use the relay: every proxy variable, in both spellings, so any
    /// program that honours one goes through it.
    public var environment: [String: String] {
        let proxy = "http://127.0.0.1:\(port)"
        var all = ["npm_config_https_proxy": proxy, "npm_config_proxy": proxy, "NO_PROXY": "", "no_proxy": ""]
        for name in ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"] { all[name] = proxy; all[name.lowercased()] = proxy }
        return all
    }

    /// A command that may use the relay is about to start. Give the number to `commandEnded` when it has ended.
    func commandBegan() -> Int { lock.lock(); defer { lock.unlock() }; begun += 1; return begun }

    /// The command has ended, or the user stopped it. Nobody waits any more for a site it wanted, so a question about one
    /// goes away, and the command's result says why it did not get there (docs/design/review-fixes.md §16).
    func commandEnded(_ command: Int) {
        lock.lock()
        guard command > ended else { lock.unlock(); return }
        ended = command
        let open = question, unanswered = wanted.keys.sorted()
        lock.unlock()
        for host in unanswered { record("not answered in time: \(host)") }
        open?.cancel()
    }

    public func stop() {
        lock.lock(); let already = stopped, open = question; stopped = true; lock.unlock()
        open?.cancel()
        if already { return }
        shutdown(listener, Int32(SHUT_RDWR))
        close(listener)
    }

    deinit { stop() }

    private func record(_ line: String) { lock.lock(); if log.count < 128 { log.append(line) }; lock.unlock() }

    private func serve() {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 {
                lock.lock(); let done = stopped; lock.unlock()
                if done { return }
                continue
            }
            // It belongs to the command that runs now, or to the last one, which left it behind.
            lock.lock(); let command = begun; lock.unlock()
            let thread = Thread { [self] in handle(client, of: command) }
            thread.start()
        }
    }

    private final class Answer: @unchecked Sendable { var allowed: Bool? }

    /// One question at a time, and one answer for each host and port while this relay lives. nil when the command that
    /// wants the host has ended before the user answered.
    private func allowed(_ host: String, for command: Int) -> Bool? {
        lock.lock(); wanted[host, default: 0] += 1; lock.unlock()
        defer { lock.lock(); wanted[host] = wanted[host].flatMap { $0 > 1 ? $0 - 1 : nil }; lock.unlock() }
        asking.lock(); defer { asking.unlock() }
        lock.lock()
        if let earlier = decided[host] { lock.unlock(); return earlier }
        // A relay that serves no command, but Mason's own reading of pages, has none that could have ended.
        if stopped || (command > 0 && command <= ended) { lock.unlock(); return nil }
        // This thread waits here while the user is asked on the agent's side.
        let answer = Answer(), answered = DispatchSemaphore(value: 0)
        question = Task { [ask] in answer.allowed = await ask(host); answered.signal() }
        askedAt = Date()
        lock.unlock()
        answered.wait()
        lock.lock(); defer { lock.unlock() }
        question = nil
        if let said = answer.allowed { decided[host] = said }
        waitedBefore += askedAt.map { Date().timeIntervalSince($0) } ?? 0; askedAt = nil
        return answer.allowed
    }

    /// The hosts the user said no to are asked about again (docs/design/review-fixes.md §8).
    func forgetRefusals() { lock.lock(); decided = decided.filter(\.value); lock.unlock() }

    /// Seconds its questions have waited for an answer so far, the open one too. A command's own time limit leaves them
    /// out (docs/design/review-fixes.md §7).
    var waited: TimeInterval { lock.lock(); defer { lock.unlock() }; return waitedBefore + (askedAt.map { Date().timeIntervalSince($0) } ?? 0) }

    private func handle(_ client: Int32, of command: Int) {
        defer { close(client) }
        NetworkRelay.quiet(client)
        var timeout = timeval(tv_sec: 15, tv_usec: 0)
        setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
        var head = [UInt8](), buffer = [UInt8](repeating: 0, count: 2048)
        while head.count < 8192, !NetworkRelay.ends(head) {
            let count = recv(client, &buffer, buffer.count, 0)
            if count <= 0 { return }
            head.append(contentsOf: buffer[0..<count])
        }
        func refuse(_ status: String, _ reason: String) {
            NetworkRelay.send(client, Array("HTTP/1.1 \(status)\r\nContent-Type: text/plain\r\nConnection: close\r\nContent-Length: \(reason.utf8.count + 1)\r\n\r\n\(reason)\n".utf8))
        }
        // Anything a client sent after the request's head already belongs to the tunnel (or the request's body).
        let end = NetworkRelay.headEnd(head) ?? head.count
        let early = Array(head[end...])
        let headText = String(decoding: head[..<end], as: UTF8.self)
        let words = (headText.components(separatedBy: "\r\n").first ?? "").split(separator: " ").map(String.init)
        guard NetworkRelay.ends(head), let wanted = NetworkRelay.destination(words) else {
            record("refused: a request that was not a proxy request")
            return refuse("405 Method Not Allowed", "Mason relays CONNECT tunnels and plain HTTP requests to named hosts.")
        }
        let name: String
        do { name = try NetworkPolicy.host(wanted.host, port: wanted.port) }
        catch {
            record("refused: \(wanted.host):\(wanted.port)")
            return refuse("403 Forbidden", (error as? MasonError)?.description ?? "Refused.")
        }
        let subject = NetworkPolicy.subject(name, port: wanted.port)
        guard let answer = allowed(subject, for: command) else { return } // nobody waits for it any more
        guard answer else {
            record("denied by you: \(subject)")
            return refuse("403 Forbidden", "The user did not allow \(subject).")
        }
        // The name is looked up here, outside the sandbox, and only a public address is connected to.
        guard let found = resolve(name).first(where: { !publicOnly || NetworkPolicy.isPublic($0.bytes) }),
              let upstream = NetworkRelay.connected(to: (found.bytes, found.port == 0 ? wanted.port : found.port)) else {
            record("allowed but unreachable: \(subject)")
            return refuse("502 Bad Gateway", "\(subject) could not be reached at a public address.")
        }
        defer { close(upstream) }
        var moved = 0
        if words[0] == "CONNECT" {
            NetworkRelay.send(client, Array("HTTP/1.1 200 Connection established\r\n\r\n".utf8))
            if !early.isEmpty, !NetworkRelay.send(upstream, early) { return }
        } else {
            // Plain HTTP: the request goes on with its path alone, the way the server expects it.
            var lines = headText.components(separatedBy: "\r\n")
            lines[0] = words[0] + " " + wanted.path + " " + words[2]
            if !NetworkRelay.send(upstream, Array(lines.joined(separator: "\r\n").utf8) + early) { return }
        }
        moved = early.count
        var fds = [pollfd(fd: client, events: Int16(POLLIN), revents: 0), pollfd(fd: upstream, events: Int16(POLLIN), revents: 0)]
        var chunk = [UInt8](repeating: 0, count: 32 * 1024)
        pumping: while moved < 4 * 1024 * 1024 * 1024 {
            // Two idle minutes end a tunnel.
            guard poll(&fds, 2, 120_000) > 0 else { break }
            for (index, other) in [(0, upstream), (1, client)] where fds[index].revents != 0 {
                let count = recv(fds[index].fd, &chunk, chunk.count, 0)
                if count <= 0 || !NetworkRelay.send(other, Array(chunk[0..<count])) { break pumping }
                moved += count
            }
        }
        record("allowed: \(subject), \(moved) bytes")
    }

    /// Where a proxy request goes: CONNECT host:port, or an absolute http:// URL (port 80 unless it names one).
    static func destination(_ words: [String]) -> (host: String, port: Int, path: String)? {
        guard words.count == 3, words[2].hasPrefix("HTTP/1.") else { return nil }
        if words[0] == "CONNECT" {
            guard let colon = words[1].lastIndex(of: ":"), let port = Int(words[1][words[1].index(after: colon)...]) else { return nil }
            return (String(words[1][..<colon]), port, "")
        }
        guard words[0].allSatisfy({ $0.isASCII && $0.isUppercase }), words[1].lowercased().hasPrefix("http://") else { return nil }
        let rest = words[1].dropFirst("http://".count)
        let authority = rest.prefix { $0 != "/" && $0 != "?" && $0 != "#" }
        var path = String(rest.dropFirst(authority.count))
        if path.isEmpty || !path.hasPrefix("/") { path = "/" + path }
        guard !authority.contains("@") else { return nil }
        if let colon = authority.lastIndex(of: ":") {
            guard let port = Int(authority[authority.index(after: colon)...]) else { return nil }
            return (String(authority[..<colon]), port, path)
        }
        return (String(authority), 80, path)
    }

    // MARK: sockets

    static func stream(_ family: Int32) -> Int32 {
        #if canImport(Darwin)
        return socket(family, SOCK_STREAM, 0)
        #else
        return socket(family, Int32(SOCK_STREAM.rawValue), 0)
        #endif
    }

    /// A socket whose other end has gone gives an error here, not a signal that would end Mason.
    static func quiet(_ descriptor: Int32) {
        #if canImport(Darwin)
        var on: Int32 = 1
        setsockopt(descriptor, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
        #endif
    }

    @discardableResult
    static func send(_ descriptor: Int32, _ bytes: [UInt8]) -> Bool {
        var sent = 0
        while sent < bytes.count {
            #if canImport(Darwin)
            let flags: Int32 = 0
            #else
            let flags = Int32(MSG_NOSIGNAL)
            #endif
            let count = bytes[sent...].withUnsafeBytes { Foundation.send(descriptor, $0.baseAddress, $0.count, flags) }
            if count <= 0 { return false }
            sent += count
        }
        return true
    }

    /// Where a request's head ends (after its blank line), if it has arrived.
    static func headEnd(_ bytes: [UInt8]) -> Int? {
        guard bytes.count >= 4 else { return nil }
        for index in 0...(bytes.count - 4) where bytes[index] == 13 && bytes[index + 1] == 10 && bytes[index + 2] == 13 && bytes[index + 3] == 10 { return index + 4 }
        return nil
    }

    static func ends(_ head: [UInt8]) -> Bool { headEnd(head) != nil }

    static func lookup(_ host: String) -> [Address] {
        var hints = addrinfo()
        #if canImport(Darwin)
        hints.ai_socktype = SOCK_STREAM
        #else
        hints.ai_socktype = Int32(SOCK_STREAM.rawValue)
        #endif
        var found: UnsafeMutablePointer<addrinfo>?
        guard getaddrinfo(host, nil, &hints, &found) == 0 else { return [] }
        defer { freeaddrinfo(found) }
        var addresses: [Address] = []
        var next = found
        while let entry = next {
            if entry.pointee.ai_family == AF_INET, let raw = entry.pointee.ai_addr {
                addresses.append((raw.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { withUnsafeBytes(of: $0.pointee.sin_addr) { Array($0) } }, 0))
            } else if entry.pointee.ai_family == AF_INET6, let raw = entry.pointee.ai_addr {
                addresses.append((raw.withMemoryRebound(to: sockaddr_in6.self, capacity: 1) { withUnsafeBytes(of: $0.pointee.sin6_addr) { Array($0) } }, 0))
            }
            next = entry.pointee.ai_next
        }
        return addresses
    }

    static func connected(to target: Address) -> Int32? {
        let six = target.bytes.count == 16
        let descriptor = stream(six ? AF_INET6 : AF_INET)
        guard descriptor >= 0 else { return nil }
        quiet(descriptor)
        var timeout = timeval(tv_sec: 15, tv_usec: 0)
        setsockopt(descriptor, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size))
        let result: Int32
        if six {
            var address = sockaddr_in6()
            address.sin6_family = sa_family_t(AF_INET6)
            address.sin6_port = in_port_t(UInt16(target.port).bigEndian)
            withUnsafeMutableBytes(of: &address.sin6_addr) { $0.copyBytes(from: target.bytes) }
            result = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in6>.size)) } }
        } else {
            var address = sockaddr_in()
            address.sin_family = sa_family_t(AF_INET)
            address.sin_port = in_port_t(UInt16(target.port).bigEndian)
            withUnsafeMutableBytes(of: &address.sin_addr) { $0.copyBytes(from: target.bytes) }
            result = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { connect(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        }
        if result != 0 { close(descriptor); return nil }
        return descriptor
    }
}
