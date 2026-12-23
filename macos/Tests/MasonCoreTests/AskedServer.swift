import Foundation
@testable import MasonCore

/// A server on 127.0.0.1 whose answers a test makes from the requests; it keeps every request for the test to look at.
final class AskedServer: @unchecked Sendable {
    struct Request {
        var verb = "", path = "", headers: [String: String] = [:], body = Data()
        var json: [String: Any] { (try? JSONSerialization.jsonObject(with: body)) as? [String: Any] ?? [:] }
    }
    struct Answer {
        var status = 200, headers: [String: String] = [:], body = Data()
        /// The length it names, when that is not what it sends: a connection that breaks off.
        var length: Int?
        /// It hangs up without a word.
        var gone = false
        init(_ status: Int = 200, _ body: String = "", headers: [String: String] = [:], length: Int? = nil) { self.init(status, Data(body.utf8), headers: headers, length: length) }
        init(_ status: Int = 200, _ body: Data, headers: [String: String] = [:], length: Int? = nil) { self.status = status; self.body = body; self.headers = headers; self.length = length }
    }

    let port: Int
    private let listener: Int32
    private let lock = NSLock()
    private var kept: [Request] = []
    private let answer: (Request) -> Answer

    init(_ answer: @escaping (Request) -> Answer) throws {
        self.answer = answer
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard descriptor >= 0, bound == 0, named == 0, listen(descriptor, 16) == 0 else { throw MasonError("The test's server could not start.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
        Thread { [self] in serve() }.start()
    }

    var url: String { "http://127.0.0.1:\(port)" }
    var requests: [Request] { lock.lock(); defer { lock.unlock() }; return kept }

    func stop() {
        #if canImport(Darwin)
        shutdown(listener, SHUT_RDWR)
        #else
        shutdown(listener, Int32(SHUT_RDWR))
        #endif
        close(listener)
    }

    private func serve() {
        while true {
            let client = accept(listener, nil, nil)
            if client < 0 { return }
            #if canImport(Darwin)
            // A client that hangs up must not stop the test run with SIGPIPE.
            var on: Int32 = 1
            setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
            #endif
            Thread { [self] in handle(client); close(client) }.start()
        }
    }

    private func handle(_ client: Int32) {
        var received = Data(), buffer = [UInt8](repeating: 0, count: 65536), end: Range<Data.Index>?
        while end == nil {
            let count = recv(client, &buffer, buffer.count, 0)
            if count <= 0 { return }
            received.append(contentsOf: buffer[0..<count])
            end = received.range(of: Data("\r\n\r\n".utf8))
        }
        guard let end else { return }
        let lines = String(decoding: received[..<end.lowerBound], as: UTF8.self).components(separatedBy: "\r\n"), first = lines[0].split(separator: " ").map(String.init)
        var request = Request(verb: first.first ?? "", path: first.count > 1 ? first[1] : "")
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":") else { continue }
            request.headers[line[..<colon].lowercased()] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        let length = request.headers["content-length"].flatMap(Int.init) ?? 0
        while received.count - end.upperBound < length {
            let count = recv(client, &buffer, buffer.count, 0)
            if count <= 0 { return }
            received.append(contentsOf: buffer[0..<count])
        }
        request.body = Data(received[end.upperBound...])
        lock.lock(); kept.append(request); lock.unlock()
        let given = answer(request)
        if given.gone { return }
        var head = "HTTP/1.1 \(given.status) Answer\r\nContent-Length: \(given.length ?? given.body.count)\r\nConnection: close\r\n"
        for (name, value) in given.headers { head += "\(name): \(value)\r\n" }
        let bytes = [UInt8](Data((head + "\r\n").utf8) + given.body)
        var sent = 0
        while sent < bytes.count {
            let wrote = bytes[sent...].withUnsafeBufferPointer { pointer -> Int in
                #if canImport(Darwin)
                return Darwin.send(client, pointer.baseAddress, pointer.count, 0)
                #else
                return Glibc.send(client, pointer.baseAddress, pointer.count, Int32(MSG_NOSIGNAL))
                #endif
            }
            if wrote <= 0 { return }
            sent += wrote
        }
        // On a Mac, what arrives together with the end of a connection that breaks off is thrown away.
        if let length = given.length, length > given.body.count { usleep(300_000) }
    }
}
