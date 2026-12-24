import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// Signing in to an HTTPS MCP server with OAuth and PKCE (docs/design/harness-parity.md §11), as the MCP
/// authorization spec describes: the server's protected-resource metadata names its authorization server, Mason
/// registers itself there when the server allows it, the user signs in in the browser, and the code comes back to a
/// one-time listener on this computer. Tokens are kept in Mason's data folder, readable by the user only, and sent
/// to that server and nowhere else.
public enum McpOAuth {
    struct Saved: Codable {
        var accessToken: String
        var refreshToken: String?
        var expiresAt: Date?
        var clientId: String
        var tokenEndpoint: String
        var endpoint: String
    }

    static func file(_ home: URL) -> URL { home.appendingPathComponent("mcp-tokens.json") }
    static func key(_ server: McpServer) -> String { server.name + " " + address(server) }
    /// Where the server is, with the variables its address names filled in.
    static func address(_ server: McpServer) -> String { (try? McpEnvironment.resolve(server.endpoint, server: server.name)) ?? server.endpoint }

    static func tokens(_ home: URL) -> SavedFile<[String: Saved]> { SavedFile(file(home)) }
    static func load(_ home: URL) -> [String: Saved] { (try? tokens(home).read()) ?? [:] }

    static func store(_ all: [String: Saved], home: URL) {
        guard let data = try? JSONEncoder().encode(all) else { return }
        try? tokens(home).write(data)
        try? FileManager.default.setAttributes([.posixPermissions: 0o600], ofItemAtPath: file(home).path)
    }

    private static let changing = NSLock()

    /// Puts one server's sign-in in its place, or takes it away. Servers are asked side by side, so another one's may be
    /// renewed at the same moment.
    private static func keep(_ saved: Saved?, for server: McpServer, home: URL) {
        changing.withLock {
            var all = load(home)
            all[key(server)] = saved
            store(all, home: home)
        }
    }

    /// Whether the user signed in to this server.
    public static func signedIn(_ server: McpServer, home: URL = DataHome.url) -> Bool { load(home)[key(server)] != nil }

    public static func signOut(_ server: McpServer, home: URL = DataHome.url) { keep(nil, for: server, home: home) }

    /// The access token for this server, refreshed when it has expired; nil when the user has not signed in. A token
    /// is only ever given for the address it was issued for.
    public static func token(for server: McpServer, home: URL = DataHome.url) async -> String? {
        let address = address(server)
        guard var saved = load(home)[key(server)], saved.endpoint == address else { return nil }
        if let expires = saved.expiresAt, expires < Date().addingTimeInterval(30), let refresh = saved.refreshToken {
            let form = ["grant_type": "refresh_token", "refresh_token": refresh, "client_id": saved.clientId, "resource": address]
            if let answer = await post(saved.tokenEndpoint, form: form), let access = answer["access_token"] as? String {
                saved.accessToken = access
                if let newer = answer["refresh_token"] as? String { saved.refreshToken = newer }
                saved.expiresAt = (answer["expires_in"] as? NSNumber).map { Date().addingTimeInterval($0.doubleValue) }
                keep(saved, for: server, home: home)
            }
        }
        return saved.accessToken
    }

    // MARK: PKCE

    static let unreserved = Array("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~")

    public static func verifier() -> String {
        var generator = SystemRandomNumberGenerator()
        return String((0..<64).map { _ in unreserved[Int(generator.next(upperBound: UInt64(unreserved.count)))] })
    }

    /// base64url(SHA-256(verifier)), without padding: the S256 challenge.
    public static func challenge(_ verifier: String) -> String {
        var digest = Sha256()
        digest.update(Data(verifier.utf8))
        let hex = Array(digest.hex())
        var bytes = Data()
        var index = 0
        while index + 1 < hex.count { bytes.append(UInt8(String(hex[index...index + 1]), radix: 16) ?? 0); index += 2 }
        return bytes.base64EncodedString().replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_").replacingOccurrences(of: "=", with: "")
    }

    static func encode(_ form: [String: String]) -> String {
        var allowed = CharacterSet.alphanumerics
        allowed.insert(charactersIn: "-._~")
        return form.sorted { $0.key < $1.key }.map { $0.key + "=" + ($0.value.addingPercentEncoding(withAllowedCharacters: allowed) ?? "") }.joined(separator: "&")
    }

    // MARK: the sign-in

    /// Signs in to `server`: `open` shows the sign-in page (the browser), and the call returns once the user has
    /// signed in, or throws after five minutes.
    public static func login(_ server: McpServer, home: URL = DataHome.url, wait: TimeInterval = 300, open: @escaping (URL) -> Void) async throws {
        let address = address(server)
        guard server.executable == nil, let endpoint = URLComponents(string: address), let scheme = endpoint.scheme, let host = endpoint.host else {
            throw MasonError("Only an MCP server reached over HTTP(S) signs in.")
        }
        let origin = scheme + "://" + host + (endpoint.port.map { ":\($0)" } ?? "")
        // Where to sign in: the protected resource names its authorization server; else the server's own origin.
        var authority = origin
        let path = endpoint.path == "/" ? "" : endpoint.path
        var resource = await get(origin + "/.well-known/oauth-protected-resource" + path)
        if resource == nil { resource = await get(origin + "/.well-known/oauth-protected-resource") }
        if let first = (resource?["authorization_servers"] as? [String])?.first { authority = first }
        let base = authority.hasSuffix("/") ? String(authority.dropLast()) : authority
        var found: [String: Any]?
        for place in metadataPlaces(base) where found == nil { found = await get(place) }
        guard let metadata = found, let authorize = metadata["authorization_endpoint"] as? String, let tokenEndpoint = metadata["token_endpoint"] as? String else {
            throw MasonError("\(server.name) does not say where to sign in (no OAuth metadata at \(base)).")
        }
        for address in [authorize, tokenEndpoint] where !address.hasPrefix("https://") && !address.hasPrefix("http://127.0.0.1") && !address.hasPrefix("http://localhost") {
            throw MasonError("\(server.name) asks to sign in over a connection that is not secure: \(address).")
        }
        let listener = try LoopbackCallback()
        defer { listener.stop() }
        let redirect = "http://127.0.0.1:\(listener.port)/callback"
        // Mason registers itself when the authorization server allows it (dynamic client registration).
        guard let registration = metadata["registration_endpoint"] as? String,
              let registered = await post(registration, json: ["client_name": "Mason Agent", "redirect_uris": [redirect], "grant_types": ["authorization_code", "refresh_token"],
                                                               "response_types": ["code"], "token_endpoint_auth_method": "none"]),
              let clientId = registered["client_id"] as? String else {
            throw MasonError("\(server.name)'s sign-in does not let Mason register itself, so it cannot sign in from here.")
        }
        let verifier = McpOAuth.verifier(), state = McpOAuth.verifier().prefix(24)
        var asked = URLComponents(string: authorize)
        let existing = asked?.queryItems ?? []
        asked?.queryItems = existing + [
            URLQueryItem(name: "response_type", value: "code"), URLQueryItem(name: "client_id", value: clientId),
            URLQueryItem(name: "redirect_uri", value: redirect), URLQueryItem(name: "code_challenge", value: challenge(verifier)),
            URLQueryItem(name: "code_challenge_method", value: "S256"), URLQueryItem(name: "state", value: String(state)),
            URLQueryItem(name: "resource", value: address),
        ]
        guard let page = asked?.url else { throw MasonError("The sign-in address of \(server.name) is not valid.") }
        open(page)
        let query = try await listener.wait(seconds: wait)
        guard query["state"] == String(state) else { throw MasonError("The sign-in answer did not match the request, so it was not used.") }
        guard let code = query["code"] else { throw MasonError("The sign-in was not completed" + (query["error"].map { ": \($0)." } ?? ".")) }
        let form = ["grant_type": "authorization_code", "code": code, "redirect_uri": redirect, "client_id": clientId, "code_verifier": verifier, "resource": address]
        guard let answer = await post(tokenEndpoint, form: form), let access = answer["access_token"] as? String else {
            throw MasonError("\(server.name) did not give Mason a token.")
        }
        let saved = Saved(accessToken: access, refreshToken: answer["refresh_token"] as? String,
                          expiresAt: (answer["expires_in"] as? NSNumber).map { Date().addingTimeInterval($0.doubleValue) },
                          clientId: clientId, tokenEndpoint: tokenEndpoint, endpoint: address)
        keep(saved, for: server, home: home)
    }

    /// Where an authorization server may say what it offers. One with a path has it behind the well-known name (RFC 8414), or
    /// before it (OpenID Connect Discovery); MCP asks for all three, in this order.
    static func metadataPlaces(_ issuer: String) -> [String] {
        guard let parts = URLComponents(string: issuer), let scheme = parts.scheme, let host = parts.host, !parts.path.isEmpty else {
            return ["oauth-authorization-server", "openid-configuration"].map { issuer + "/.well-known/" + $0 }
        }
        let origin = scheme + "://" + host + (parts.port.map { ":\($0)" } ?? "")
        return [origin + "/.well-known/oauth-authorization-server" + parts.path, origin + "/.well-known/openid-configuration" + parts.path, issuer + "/.well-known/openid-configuration"]
    }

    static func get(_ address: String) async -> [String: Any]? {
        guard let url = URL(string: address) else { return nil }
        var request = URLRequest(url: url)
        request.timeoutInterval = 10
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        return await fetch(request)
    }

    static func post(_ address: String, form: [String: String]) async -> [String: Any]? {
        guard let url = URL(string: address) else { return nil }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"; request.timeoutInterval = 20
        request.setValue("application/x-www-form-urlencoded", forHTTPHeaderField: "Content-Type")
        request.setValue("application/json", forHTTPHeaderField: "Accept")
        request.httpBody = Data(encode(form).utf8)
        return await fetch(request)
    }

    static func post(_ address: String, json: [String: Any]) async -> [String: Any]? {
        guard let url = URL(string: address), let body = try? JSONSerialization.data(withJSONObject: json) else { return nil }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"; request.timeoutInterval = 20
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = body
        return await fetch(request)
    }

    static func fetch(_ request: URLRequest) async -> [String: Any]? {
        let data: Data? = await withCheckedContinuation { continuation in
            URLSession.shared.dataTask(with: request) { data, response, _ in
                continuation.resume(returning: ((response as? HTTPURLResponse).map { (200..<300).contains($0.statusCode) } ?? false) ? data : nil)
            }.resume()
        }
        return data.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
    }
}

/// A one-time listener on 127.0.0.1 for the browser's return from a sign-in page: it reads the query of the first
/// request, answers with a short page, and closes.
final class LoopbackCallback: @unchecked Sendable {
    let port: Int
    private let listener: Int32

    init() throws {
        #if canImport(Darwin)
        let descriptor = socket(AF_INET, SOCK_STREAM, 0)
        #else
        let descriptor = socket(AF_INET, Int32(SOCK_STREAM.rawValue), 0)
        #endif
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = 0
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        let bound = withUnsafePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(descriptor, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let named = withUnsafeMutablePointer(to: &address) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { getsockname(descriptor, $0, &length) } }
        guard descriptor >= 0, bound == 0, named == 0, listen(descriptor, 4) == 0 else { throw MasonError("Mason could not listen for the sign-in to finish.") }
        listener = descriptor
        port = Int(UInt16(bigEndian: address.sin_port))
    }

    func stop() {
        #if canImport(Darwin)
        shutdown(listener, SHUT_RDWR)
        #else
        shutdown(listener, Int32(SHUT_RDWR))
        #endif
        close(listener)
    }

    /// The query of the browser's request to /callback.
    func wait(seconds: TimeInterval) async throws -> [String: String] {
        let listener = listener
        return try await withCheckedThrowingContinuation { continuation in
            let once = NSLock()
            var done = false
            func finish(_ result: Result<[String: String], Error>) {
                once.lock(); defer { once.unlock() }
                guard !done else { return }
                done = true
                continuation.resume(with: result)
            }
            DispatchQueue.global().asyncAfter(deadline: .now() + seconds) { [self] in
                finish(.failure(MasonError("The sign-in did not finish within \(Int(seconds / 60)) minutes.")))
                stop()
            }
            Thread {
                while true {
                    let client = accept(listener, nil, nil)
                    if client < 0 { return }
                    var buffer = [UInt8](repeating: 0, count: 8192)
                    let read = recv(client, &buffer, buffer.count, 0)
                    let head = read > 0 ? String(decoding: buffer[0..<read], as: UTF8.self) : ""
                    let target = head.split(separator: " ").dropFirst().first.map(String.init) ?? ""
                    guard target.hasPrefix("/callback") else {
                        LoopbackCallback.answer(client, status: "404 Not Found", text: "Not here.")
                        close(client)
                        continue
                    }
                    var query: [String: String] = [:]
                    for item in URLComponents(string: "http://127.0.0.1" + target)?.queryItems ?? [] { query[item.name] = item.value ?? "" }
                    LoopbackCallback.answer(client, status: "200 OK", text: "Signed in. You can close this tab and go back to Mason.")
                    close(client)
                    finish(.success(query))
                    return
                }
            }.start()
        }
    }

    static func answer(_ client: Int32, status: String, text: String) {
        let body = "<!doctype html><meta charset=utf-8><title>Mason</title><p style=\"font:16px system-ui;margin:40px\">\(text)</p>"
        let reply = Array(("HTTP/1.1 \(status)\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n" + body).utf8)
        _ = reply.withUnsafeBufferPointer { pointer in
            #if canImport(Darwin)
            Darwin.send(client, pointer.baseAddress, pointer.count, 0)
            #else
            Glibc.send(client, pointer.baseAddress, pointer.count, Int32(MSG_NOSIGNAL))
            #endif
        }
    }
}
