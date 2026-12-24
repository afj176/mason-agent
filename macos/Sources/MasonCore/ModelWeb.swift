import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

/// The questions Mason asks a model server beside the chat: whether it is ready, its models, its context size. The
/// server's key goes with each of them, and to no other server (docs/design/review-fixes.md §21).
final class ModelWeb: NSObject, URLSessionDataDelegate, @unchecked Sendable {
    private struct Waiting { var body = Data(); let done: CheckedContinuation<(status: Int, body: Data)?, Never> }
    private static let shared = ModelWeb()
    private let lock = NSLock()
    private var waiting: [Int: Waiting] = [:]
    private lazy var session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        // Every question says how long it waits, and is about what the server does now.
        configuration.timeoutIntervalForRequest = 600
        configuration.urlCache = nil
        return URLSession(configuration: configuration, delegate: self, delegateQueue: nil)
    }()

    /// A question to the server of a connection, with that connection's key.
    static func request(_ endpoint: ModelEndpoint, _ path: String, body: [String: Any]? = nil, timeout: TimeInterval) -> URLRequest? {
        guard let base = try? ModelEndpoint.validated(endpoint.url) else { return nil }
        var request = URLRequest(url: base.appendingPathComponent(path))
        request.timeoutInterval = timeout
        if let bearer = endpoint.bearer(for: request.url) { request.setValue(bearer, forHTTPHeaderField: "Authorization") }
        if let body {
            request.httpMethod = "POST"
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = try? JSONSerialization.data(withJSONObject: body)
        }
        return request
    }

    /// The status and the body, or nil when nothing answered in time.
    static func answer(_ request: URLRequest) async -> (status: Int, body: Data)? { await shared.ask(request) }

    /// The body of a good answer to a question about the model in use.
    static func answer(_ endpoint: ModelEndpoint, _ path: String, body: [String: Any]? = nil, timeout: TimeInterval = 3) async -> Data? {
        guard let request = request(endpoint, path, body: body, timeout: timeout), let answer = await answer(request) else { return nil }
        return answer.status == 200 ? answer.body : nil
    }

    /// What to ask next when a server points somewhere else: only on the same computer, and with the key only at the
    /// address it was entered for.
    static func redirected(_ request: URLRequest, from first: URLRequest?) -> URLRequest? {
        guard let asked = first?.url, let next = request.url, asked.host?.lowercased() == next.host?.lowercased() else { return nil }
        let same = ModelEndpoint.hostPort(asked.absoluteString) == ModelEndpoint.hostPort(next.absoluteString)
        var request = request
        request.setValue(same ? first?.value(forHTTPHeaderField: "Authorization") : nil, forHTTPHeaderField: "Authorization")
        return request
    }

    private func ask(_ request: URLRequest) async -> (status: Int, body: Data)? {
        let task = lock.withLock { session.dataTask(with: request) }
        return await withTaskCancellationHandler {
            await withCheckedContinuation { done in
                lock.withLock { waiting[task.taskIdentifier] = Waiting(done: done) }
                task.resume()
                // Cancelled before it was waiting: nothing else would end it.
                if Task.isCancelled { task.cancel(); finish(task, nil) }
            }
        } onCancel: { task.cancel() }
    }

    private func finish(_ task: URLSessionTask, _ status: Int?) {
        guard let found = lock.withLock({ waiting.removeValue(forKey: task.taskIdentifier) }) else { return }
        found.done.resume(returning: status.map { ($0, found.body) })
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest, completionHandler: @escaping (URLRequest?) -> Void) {
        completionHandler(ModelWeb.redirected(request, from: task.originalRequest))
    }
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        lock.withLock { waiting[dataTask.taskIdentifier]?.body.append(data) }
    }
    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        finish(task, error == nil ? (task.response as? HTTPURLResponse)?.statusCode : nil)
    }
}
