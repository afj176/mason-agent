import XCTest
#if canImport(WebKit)
import WebKit
#endif
@testable import MasonCore

/// A server that does one thing with every connection, on 127.0.0.1 or, with `six`, on ::1; nil where there is none.
/// It isn't part of the test class: on a Mac `bind` is something else there.
private final class Door: @unchecked Sendable {
    private(set) var port = 0
    private let listener: Int32
    private let lock = NSLock()
    private var count = 0
    var guests: Int { lock.lock(); defer { lock.unlock() }; return count }

    init?(six: Bool = false, _ serve: @escaping (Int32) -> Void) {
        listener = NetworkRelay.stream(six ? AF_INET6 : AF_INET)
        var bound: Int32 = -1
        if six {
            var address = sockaddr_in6()
            address.sin6_family = sa_family_t(AF_INET6)
            address.sin6_addr = in6addr_loopback
            var length = socklen_t(MemoryLayout<sockaddr_in6>.size)
            bound = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(listener, $0, length) == 0 ? getsockname(listener, $0, &length) : -1 } }
            port = Int(UInt16(bigEndian: address.sin6_port))
        } else {
            var address = sockaddr_in()
            address.sin_family = sa_family_t(AF_INET)
            address.sin_addr.s_addr = inet_addr("127.0.0.1")
            var length = socklen_t(MemoryLayout<sockaddr_in>.size)
            bound = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(listener, $0, length) == 0 ? getsockname(listener, $0, &length) : -1 } }
            port = Int(UInt16(bigEndian: address.sin_port))
        }
        guard bound == 0, listen(listener, 16) == 0 else { close(listener); return nil }
        Thread { [self] in
            while true {
                let client = accept(listener, nil, nil)
                if client < 0 { return }
                NetworkRelay.quiet(client)
                lock.lock(); count += 1; lock.unlock()
                Thread { serve(client); close(client) }.start()
            }
        }.start()
    }
}

/// The proxy of the views that show a project's pages: this computer and nobody else (docs/design/design-tools.md §6).
final class LoopbackRelayTests: XCTestCase {
    /// Says one word to whoever comes, then says back what it hears.
    private static let greets: (Int32) -> Void = { client in
        NetworkRelay.send(client, Array("hello".utf8))
        echoes(client)
    }
    private static let echoes: (Int32) -> Void = { client in
        var chunk = [UInt8](repeating: 0, count: 64 * 1024)
        while true {
            let count = recv(client, &chunk, chunk.count, 0)
            if count <= 0 || !NetworkRelay.send(client, Array(chunk[0..<count])) { return }
        }
    }

    /// The next `length` bytes, or fewer when the other end goes first or ten seconds pass.
    private func read(_ line: Int32, _ length: Int) -> [UInt8] {
        var time = timeval(tv_sec: 10, tv_usec: 0)
        setsockopt(line, SOL_SOCKET, SO_RCVTIMEO, &time, socklen_t(MemoryLayout<timeval>.size))
        var all = [UInt8](), chunk = [UInt8](repeating: 0, count: 64 * 1024)
        while all.count < length {
            let count = recv(line, &chunk, min(chunk.count, length - all.count), 0)
            if count <= 0 { break }
            all.append(contentsOf: chunk[0..<count])
        }
        return all
    }

    /// Asks the relay, and gives the first line of its answer; the connection behind it is ready for more.
    private func ask(_ relay: LoopbackRelay, _ request: String) throws -> (said: String, line: Int32) {
        let line = try XCTUnwrap(NetworkRelay.connected(to: ([127, 0, 0, 1], relay.port)))
        XCTAssertTrue(NetworkRelay.send(line, Array((request + "\r\n\r\n").utf8)))
        var head = [UInt8]()
        while !NetworkRelay.ends(head) {
            let next = read(line, 1)
            if next.isEmpty { break }
            head += next
        }
        return (String(decoding: head, as: UTF8.self).components(separatedBy: "\r\n")[0], line)
    }

    func testOnlyThisComputerIsReached() throws {
        let relay = try LoopbackRelay(), four = try XCTUnwrap(Door(Self.greets))
        defer { relay.stop() }
        var own = ["127.0.0.1:\(four.port)", "localhost:\(four.port)", "LOCALHOST:\(four.port)"]
        // A server that is only at the newer of the two addresses is reached by either name for it.
        if let six = Door(six: true, Self.greets) { own += ["[::1]:\(six.port)", "localhost:\(six.port)"] }
        for place in own {
            let (said, line) = try ask(relay, "CONNECT \(place) HTTP/1.1\r\nHost: \(place)")
            XCTAssertEqual(said, "HTTP/1.1 200 Connection established", place)
            XCTAssertEqual(String(decoding: read(line, 5), as: UTF8.self), "hello", place)
            NetworkRelay.send(line, Array("and back".utf8))
            XCTAssertEqual(String(decoding: read(line, 8), as: UTF8.self), "and back", place)
            close(line)
        }
        let came = four.guests
        for place in ["x.elsewhere.test:80", "127.0.0.1.evil.example:\(four.port)", "localhost.evil.example:\(four.port)", "localhost.:\(four.port)", "10.9.9.9:80", "0.0.0.0:\(four.port)", "127.0.0.2:\(four.port)",
                      "[::ffff:127.0.0.1]:\(four.port)", "user@localhost:\(four.port)", "localhost:0", "localhost:70000", "localhost:-1", ":\(four.port)"] {
            let (said, line) = try ask(relay, "CONNECT \(place) HTTP/1.1")
            XCTAssertEqual(said, "HTTP/1.1 403 Forbidden", place)
            close(line)
        }
        for request in ["GET http://127.0.0.1:\(four.port)/ HTTP/1.1", "GET / HTTP/1.1", "CONNECT localhost", "CONNECT localhost HTTP/1.1", "rubbish"] {
            let (said, line) = try ask(relay, request)
            XCTAssertEqual(said, "HTTP/1.1 405 Method Not Allowed", request)
            close(line)
        }
        XCTAssertEqual(four.guests, came, "and nobody was connected to")
        XCTAssertTrue(relay.receipts.contains("refused: x.elsewhere.test:80"))
        // A server that isn't there yet is no reason to wait.
        let gone = try ask(relay, "CONNECT localhost:1 HTTP/1.1")
        XCTAssertEqual(gone.said, "HTTP/1.1 502 Bad Gateway")
        close(gone.line)
    }

    /// A page may wait for hours for its server's next word, but whoever says nothing at all isn't waited for.
    func testAQuietConnectionStays() throws {
        let relay = try LoopbackRelay(patience: 1), server = try XCTUnwrap(Door(Self.echoes))
        defer { relay.stop() }
        let silent = try XCTUnwrap(NetworkRelay.connected(to: ([127, 0, 0, 1], relay.port)))
        let (said, line) = try ask(relay, "CONNECT 127.0.0.1:\(server.port) HTTP/1.1")
        XCTAssertTrue(said.contains("200"))
        usleep(2_500_000)
        NetworkRelay.send(line, Array("still here".utf8))
        XCTAssertEqual(String(decoding: read(line, 10), as: UTF8.self), "still here")
        let started = Date()
        XCTAssertEqual(read(silent, 1), [])
        XCTAssertLessThan(Date().timeIntervalSince(started), 5)
        close(silent); close(line)
    }

    /// A long upload and its answer at the same time: neither waits for the other.
    func testBothWaysAtOnce() throws {
        let relay = try LoopbackRelay(), server = try XCTUnwrap(Door(Self.echoes)), length = 48 * 1024 * 1024
        defer { relay.stop() }
        let (_, line) = try ask(relay, "CONNECT 127.0.0.1:\(server.port) HTTP/1.1")
        defer { close(line) }
        Thread { NetworkRelay.send(line, [UInt8](repeating: 7, count: length)) }.start()
        usleep(500_000)
        XCTAssertEqual(read(line, length).count, length)
    }

    /// The last word of a server arrives, and with either end the other one's connection ends too.
    func testAnEndIsPassedOn() throws {
        let relay = try LoopbackRelay()
        defer { relay.stop() }
        let answers = try XCTUnwrap(Door { NetworkRelay.send($0, [UInt8](repeating: 1, count: 3_000_000)) })
        let (_, line) = try ask(relay, "CONNECT 127.0.0.1:\(answers.port) HTTP/1.1")
        XCTAssertEqual(read(line, 4_000_000).count, 3_000_000, "all of it, and then the end")
        close(line)
        let left = expectation(description: "the server sees that the page has gone")
        let waits = try XCTUnwrap(Door { client in
            var one: UInt8 = 0
            if recv(client, &one, 1, 0) == 0 { left.fulfill() }
        })
        let (_, other) = try ask(relay, "CONNECT 127.0.0.1:\(waits.port) HTTP/1.1")
        close(other)
        wait(for: [left], timeout: 10)
    }

    func testAStoppedRelayTakesNobody() throws {
        let relay = try LoopbackRelay()
        relay.stop(); relay.stop()
        let deadline = Date().addingTimeInterval(5)
        var line = NetworkRelay.connected(to: ([127, 0, 0, 1], relay.port))
        while let open = line, Date() < deadline { close(open); usleep(50_000); line = NetworkRelay.connected(to: ([127, 0, 0, 1], relay.port)) }
        XCTAssertNil(line)
    }

    #if canImport(WebKit)
    /// Refuses, as the app does, to go anywhere but this computer.
    @MainActor private final class StaysHere: NSObject, WKNavigationDelegate {
        func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
            let host = navigationAction.request.url?.host ?? ""
            decisionHandler(host == "127.0.0.1" || host == "localhost" ? .allow : .cancel)
        }
    }

    /// The server with the pages (Tests/page-test-server.py). It ends with the pipe it reads.
    private struct Pages {
        let four: Int, named: Int, door: Int
        private let process = Process(), input = Pipe()

        init() throws {
            let script = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("page-test-server.py").path
            let output = Pipe()
            process.executableURL = URL(fileURLWithPath: "/usr/bin/env")
            process.arguments = ["python3", script]
            process.standardInput = input; process.standardOutput = output; process.standardError = FileHandle.nullDevice
            do { try process.run() } catch { throw XCTSkip("python3 is not available here.") }
            var line = Data()
            while line.last != 10 {
                let next = output.fileHandleForReading.readData(ofLength: 1)
                if next.isEmpty { break }
                line += next
            }
            guard let ports = try? JSONDecoder().decode([String: Int].self, from: line), let four = ports["four"], let named = ports["named"], let door = ports["door"] else { throw XCTSkip("The page server did not start.") }
            self.four = four; self.named = named; self.door = door
        }

        func stop() { try? input.fileHandleForWriting.close() }

        struct Seen: Decodable { var seen: [String], came: Int }
        func seen() throws -> Seen { try JSONDecoder().decode(Seen.self, from: Data(contentsOf: URL(string: "http://127.0.0.1:\(four)/seen")!)) }
    }

    @MainActor private func wait(_ seconds: TimeInterval, until enough: () -> Bool) -> Bool {
        let deadline = Date().addingTimeInterval(seconds)
        while Date() < deadline {
            if enough() { return true }
            RunLoop.main.run(until: Date().addingTimeInterval(0.05))
        }
        return enough()
    }

    /// The rules of the app's views, compiled by this Mac.
    @MainActor private func rules() throws -> WKContentRuleList {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent("mason-relay-" + UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        addTeardownBlock { try? FileManager.default.removeItem(at: folder) }
        let store = try XCTUnwrap(WKContentRuleListStore(url: folder))
        var compiled: WKContentRuleList?
        store.compileContentRuleList(forIdentifier: "loopback", encodedContentRuleList: SitePreview.loopbackOnly) { list, _ in compiled = list }
        _ = wait(30) { compiled != nil }
        return try XCTUnwrap(compiled)
    }

    /// A view as LoopbackGate has them, or a plain one without a relay.
    @MainActor private func view(_ relay: LoopbackRelay?, _ guide: StaysHere) throws -> WKWebView {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        if let relay {
            configuration.websiteDataStore.proxyConfigurations = relay.proxies
            configuration.userContentController.add(try rules())
            LoopbackRelay.switchOffCalls(in: configuration.preferences)
        }
        let view = WKWebView(frame: NSRect(x: 0, y: 0, width: 600, height: 400), configuration: configuration)
        view.navigationDelegate = guide
        return view
    }

    /// With this Mac's own WebKit: a page talks to its server as before, by either name, in every way it has.
    @MainActor func testPagesOfThisComputerWorkThroughTheRelay() throws {
        let pages = try Pages(), relay = try LoopbackRelay(), guide = StaysHere(), all = "events fetch other socket"
        defer { pages.stop(); relay.stop(); withExtendedLifetime(guide) {} }
        let four = "http://127.0.0.1:\(pages.four)", named = "http://localhost:\(pages.named)"
        let first = try XCTUnwrap(URL(string: four + "/asks?other=" + named)), second = try XCTUnwrap(URL(string: named + "/asks?other=" + four))
        /// Whether a page could call another computer directly, past the rules and the proxy.
        func calls(_ view: WKWebView) -> String {
            var said: String?
            view.evaluateJavaScript("typeof RTCPeerConnection + ' ' + typeof WebTransport") { value, _ in said = value as? String ?? "?" }
            _ = wait(10) { said != nil }
            return said ?? ""
        }
        let plain = try view(nil, guide)
        plain.load(URLRequest(url: first))
        guard wait(60, until: { plain.title == all }) else { throw XCTSkip("A plain web view shows no such page here either: \(plain.title ?? "")") }
        print("WebRTC and WebTransport in a plain web view: \(calls(plain))")
        for page in [first, second] {
            let kept = try view(relay, guide)
            kept.load(URLRequest(url: page))
            let works = wait(60) { kept.title == all }
            XCTAssertTrue(works, "\(page): \(kept.title ?? "nothing"), \(relay.receipts)")
            XCTAssertEqual(calls(kept), "undefined undefined")
        }
        print("Pages of this computer: \(relay.receipts.isEmpty ? "WebKit went around the relay" : relay.receipts.joined(separator: ", "))")
    }

    /// And a link that a page follows by itself reaches nobody: no name is looked up here, and nobody is connected to.
    @MainActor func testALinkReachesNobody() throws {
        let pages = try Pages(), relay = try LoopbackRelay(), guide = StaysHere()
        defer { pages.stop(); relay.stop(); withExtendedLifetime(guide) {} }
        // "localhost." is this computer too, but not one of the names the views may go to.
        var links: [(to: String, target: String)] = []
        for name in ["localhost.", "x.elsewhere.test"] {
            links.append((to: "http://\(name):\(pages.door)/x", target: ""))
            links.append((to: "https://\(name):\(pages.door)/x", target: "_blank"))
        }
        func follow(_ view: WKWebView) throws {
            for (number, link) in links.enumerated() {
                var page = URLComponents(string: "http://127.0.0.1:\(pages.four)/follows")
                page?.queryItems = [URLQueryItem(name: "to", value: link.to), URLQueryItem(name: "target", value: link.target), URLQueryItem(name: "name", value: "\(number)")]
                view.load(URLRequest(url: try XCTUnwrap(page?.url)))
                guard wait(60, until: { view.title == "followed \(number)" }) else { throw XCTSkip("The page was not shown here: \(view.title ?? "")") }
                _ = wait(1) { false }
            }
        }
        try follow(view(nil, guide))
        let plain = try pages.seen().came
        guard plain > 0 else { throw XCTSkip("Here a followed link connects to nobody, with or without the relay.") }
        try follow(view(relay, guide))
        let kept = try pages.seen().came - plain, handed = relay.receipts.contains("refused: x.elsewhere.test:\(pages.door)")
        print("Links to elsewhere: \(plain) connections without the relay, \(kept) with it: \(relay.receipts.joined(separator: ", "))")
        // A WebKit that hands over the other name and still comes by itself has taken "localhost." for this computer.
        XCTAssertTrue(kept == 0 || handed, "a link went around the relay: \(relay.receipts)")
    }
    #endif
}
