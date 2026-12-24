import Foundation
#if canImport(Network)
import Network
#endif

/// The proxy of the views that show a project's pages (docs/design/design-tools.md §6). The moment a page's script
/// follows a link, WebKit looks up the name of that computer and connects to it: before it asks Mason, and without a look
/// at the rules. A name alone can carry something away. Through a proxy WebKit hands the name over instead of looking it
/// up, and this one goes on only to this computer.
public final class LoopbackRelay: @unchecked Sendable {
    /// The relay listens on 127.0.0.1 at this port.
    public let port: Int
    private let listener: Int32
    private let patience: Int
    private let lock = NSLock()
    private var log: [String] = []
    private var stopped = false

    /// `patience`, how many seconds a connection has to say where it wants to go, is there for tests.
    public init(patience: Int = 15) throws {
        self.patience = patience
        let descriptor = NetworkRelay.stream(AF_INET)
        guard descriptor >= 0 else { throw MasonError("The page relay could not start.") }
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard bound == 0, named == 0, listen(descriptor, 64) == 0 else { close(descriptor); throw MasonError("The page relay could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        Thread { [self] in serve() }.start()
    }

    /// Where the relay went on to and what it refused, in order.
    public var receipts: [String] { lock.lock(); defer { lock.unlock() }; return log }

    private func record(_ line: String) { lock.lock(); if log.count < 128 { log.append(line) }; lock.unlock() }

    /// The thread that waits for connections closes its socket itself, once a last connection has woken it.
    public func stop() {
        lock.lock(); let already = stopped; stopped = true; lock.unlock()
        if !already, let last = NetworkRelay.connected(to: ([127, 0, 0, 1], port)) { close(last) }
    }

    private func serve() {
        defer { close(listener) }
        while true {
            let client = accept(listener, nil, nil)
            lock.lock(); let over = stopped; lock.unlock()
            if over { if client >= 0 { close(client) }; return }
            // Without a free socket, a moment later there may be one.
            guard client >= 0 else { usleep(100_000); continue }
            Thread { [self] in handle(client) }.start()
        }
    }

    /// The addresses of this computer that a destination stands for, in the order the system tries them itself; nil for
    /// any other computer.
    static func addresses(of host: String) -> [[UInt8]]? {
        let four: [UInt8] = [127, 0, 0, 1], six = [UInt8](repeating: 0, count: 15) + [1]
        switch host.lowercased() {
        case "localhost": return [six, four]
        case "127.0.0.1": return [four]
        case "::1", "[::1]": return [six]
        default: return nil
        }
    }

    private func handle(_ client: Int32) {
        defer { close(client) }
        NetworkRelay.quiet(client)
        LoopbackRelay.limit(client, SO_RCVTIMEO, seconds: patience)
        var head = [UInt8](), buffer = [UInt8](repeating: 0, count: 2048)
        while head.count < 8192, !NetworkRelay.ends(head) {
            let count = recv(client, &buffer, buffer.count, 0)
            if count <= 0 { return }
            head.append(contentsOf: buffer[0..<count])
        }
        func refuse(_ status: String) { NetworkRelay.send(client, Array("HTTP/1.1 \(status)\r\nConnection: close\r\nContent-Length: 0\r\n\r\n".utf8)) }
        let end = NetworkRelay.headEnd(head) ?? head.count
        let line = String(decoding: head[..<end], as: UTF8.self).components(separatedBy: "\r\n").first ?? ""
        let words = line.split(separator: " ").map(String.init)
        guard NetworkRelay.ends(head), words.first == "CONNECT", let wanted = NetworkRelay.destination(words) else {
            record("refused: a request that was not a tunnel")
            return refuse("405 Method Not Allowed")
        }
        guard (1...65535).contains(wanted.port), let addresses = LoopbackRelay.addresses(of: wanted.host) else {
            record("refused: \(wanted.host):\(wanted.port)")
            return refuse("403 Forbidden")
        }
        var found: Int32?
        for address in addresses where found == nil { found = NetworkRelay.connected(to: (address, wanted.port)) }
        guard let server = found else {
            record("nobody there: \(wanted.host):\(wanted.port)")
            return refuse("502 Bad Gateway")
        }
        defer { close(server) }
        record("connected: \(wanted.host):\(wanted.port)")
        LoopbackRelay.limit(client, SO_RCVTIMEO, seconds: 0)
        LoopbackRelay.limit(server, SO_SNDTIMEO, seconds: 0)
        // What came right behind the request's head already belongs to the server.
        guard NetworkRelay.send(client, Array("HTTP/1.1 200 Connection established\r\n\r\n".utf8)), NetworkRelay.send(server, Array(head[end...])) else { return }
        // Each way has a thread of its own, so a long upload and its answer never wait for each other.
        let answers = DispatchGroup()
        answers.enter()
        Thread { LoopbackRelay.carry(server, to: client); answers.leave() }.start()
        LoopbackRelay.carry(client, to: server)
        answers.wait()
    }

    /// Carries what one end says to the other until one of them has gone, and then ends both. A quiet connection stays: a
    /// page may wait for hours for its server's next word.
    private static func carry(_ from: Int32, to: Int32) {
        var chunk = [UInt8](repeating: 0, count: 64 * 1024)
        while true {
            let count = recv(from, &chunk, chunk.count, 0)
            if count < 0, errno == EINTR { continue }
            if count <= 0 || !NetworkRelay.send(to, Array(chunk[0..<count])) { break }
        }
        shutdown(from, Int32(SHUT_RDWR))
        shutdown(to, Int32(SHUT_RDWR))
    }

    /// How long a socket waits; 0 is without an end.
    private static func limit(_ descriptor: Int32, _ what: Int32, seconds: Int) {
        var time = timeval(tv_sec: seconds, tv_usec: 0)
        setsockopt(descriptor, SOL_SOCKET, what, &time, socklen_t(MemoryLayout<timeval>.size))
    }
}

#if canImport(Network)
extension LoopbackRelay {
    /// The relay as the only way out of a web view's store. A proxy that refuses isn't gone around unless one asks for it.
    public var proxies: [ProxyConfiguration] {
        let place = NWEndpoint.hostPort(host: .ipv4(.loopback), port: NWEndpoint.Port(integerLiteral: UInt16(port)))
        return [ProxyConfiguration(httpCONNECTProxy: place)]
    }

    /// WebRTC and WebTransport go past the rules, and past the proxy as well, so the pages are without them. WebKit has a
    /// switch for each that its public headers don't name; where there is none, nothing happens. `preferences` are a web
    /// view's.
    public static func switchOffCalls(in preferences: NSObject) {
        if preferences.responds(to: NSSelectorFromString("_setPeerConnectionEnabled:")) { preferences.setValue(false, forKey: "peerConnectionEnabled") }
        let list = NSSelectorFromString("_features"), set = NSSelectorFromString("_setEnabled:forFeature:"), key = NSSelectorFromString("key")
        guard let kind = type(of: preferences) as AnyObject as? NSObject, kind.responds(to: list), preferences.responds(to: set),
              let features = kind.perform(list)?.takeUnretainedValue() as? [NSObject] else { return }
        for feature in features where feature.responds(to: key) && feature.value(forKey: "key") as? String == "WebTransportEnabled" {
            // No object arrives as false.
            preferences.perform(set, with: nil, with: feature)
        }
    }
}
#endif
