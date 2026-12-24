import Foundation

/// The questions one request asks the user, one at a time and in the order they came: its own, its helpers' and those
/// its commands' connections bring (docs/design/review-fixes.md §16). Answering one brings up the next, and Stop answers
/// them all with no. They belong to the session the request runs in: only there are they shown and answered (§5).
public final class QuestionLine: @unchecked Sendable {
    public enum Kind {
        /// Yes or no.
        case approval(ApprovalRequest)
        /// One of the request's named answers.
        case choice(ApprovalRequest)
        /// The model to go on with, when the one in use can't read images.
        case images(ImageCard)
    }

    public enum Answer {
        case no
        case yes
        /// The index of a named answer.
        case picked(Int)
        case model(ChatModel)
    }

    public struct Question: Identifiable {
        public let id = UUID()
        /// The session that asks.
        public let session: UUID
        public let kind: Kind

        /// Whether a session's thread shows this question. Another session shows nothing of it.
        public func isShown(in open: UUID?) -> Bool { session == open }
    }

    /// A card has to have been on screen this long before an answer counts: a double click, or a Return held down, that
    /// answered one card must not answer the next, which nobody has read yet.
    public static let glance: TimeInterval = 0.4

    public let session: UUID
    private let changed: () -> Void
    private let lock = NSLock()
    private var line: [(question: Question, answer: CheckedContinuation<Answer, Never>)] = []
    /// Since when the first question is on screen.
    private var since = Date.distantPast
    private var closed = false

    /// `changed` is told, on whichever thread it happens, that another question is asked now, or none.
    public init(session: UUID, changed: @escaping () -> Void = {}) { self.session = session; self.changed = changed }

    /// The question being asked now: the first in line.
    public var current: Question? { lock.lock(); defer { lock.unlock() }; return line.first?.question }
    /// Everything that waits, in order.
    public var waiting: [Question] { lock.lock(); defer { lock.unlock() }; return line.map(\.question) }

    /// Asks, and waits for the answer. A request that is stopped, before or meanwhile, gets no.
    public func ask(_ kind: Kind) async -> Answer {
        let question = Question(session: session, kind: kind)
        return await withTaskCancellationHandler {
            await withCheckedContinuation { (continuation: CheckedContinuation<Answer, Never>) in
                lock.lock()
                let known: Answer? = closed || Task.isCancelled ? .no : covered(kind)
                if known == nil {
                    if line.isEmpty { since = Date() }
                    line.append((question, continuation))
                }
                lock.unlock()
                if let known { continuation.resume(returning: known) } else { changed() }
            }
        } onCancel: { settle(question.id, .no, byUser: false) }
    }

    /// Whether the user's answer to a question counts: it is the one being asked, and it has been on screen for a moment.
    public func canAnswer(_ id: UUID, at now: Date = Date()) -> Bool {
        lock.lock(); defer { lock.unlock() }
        return line.first?.question.id == id && now.timeIntervalSince(since) >= QuestionLine.glance
    }

    /// The session was brought into view: its card is on screen only from now.
    public func opened() { lock.lock(); since = Date(); lock.unlock() }

    /// Gives a question its answer and brings up the next. False when it had one already.
    @discardableResult
    public func resolve(_ id: UUID, _ answer: Answer) -> Bool { settle(id, answer, byUser: true) }

    @discardableResult
    private func settle(_ id: UUID, _ answer: Answer, byUser: Bool) -> Bool {
        lock.lock()
        guard let index = line.firstIndex(where: { $0.question.id == id }) else { lock.unlock(); return false }
        let before = line.first?.question.id, taken = line.remove(at: index)
        var answered: [(waiting: CheckedContinuation<Answer, Never>, answer: Answer)] = [(taken.answer, answer)]
        // A no holds for exactly what was asked (§8), so whoever waits with the same question has its answer too. One that
        // leaves because its helper was stopped says nothing about it.
        var refused: String?
        if byUser, case .no = answer { refused = QuestionLine.sameAgain(taken.question.kind) }
        // "Allow all commands this session" answers the commands behind it too, and a rule saved with it what it names.
        line = line.filter { entry in
            var known = covered(entry.question.kind)
            if known == nil, let refused, QuestionLine.sameAgain(entry.question.kind) == refused { known = .no }
            guard let answer = known else { return true }
            answered.append((entry.answer, answer))
            return false
        }
        if line.first?.question.id != before { since = Date() }
        lock.unlock()
        for item in answered { item.waiting.resume(returning: item.answer) }
        changed()
        return true
    }

    /// Stop, and the end of the request: everything that waits gets no, and so does whatever is asked after this.
    public func close() {
        lock.lock()
        closed = true
        let left = line
        line = []
        lock.unlock()
        for entry in left { entry.answer.resume(returning: .no) }
        if !left.isEmpty { changed() }
    }

    /// What answers a question without the user: a saved rule, or for a command that every command of the session is
    /// allowed. A helper asks as its own session, so the engine does not know it for one that was already running.
    private func covered(_ kind: Kind) -> Answer? {
        guard case .approval(let request) = kind else { return nil }
        if let said = request.settled?() { return said ? .yes : .no }
        return SessionAllow.isCommand(request.tool) && SessionAllow.commands(session) ? .yes : nil
    }

    /// What makes a question the same one again; nil for one with named answers, which is asked every time.
    private static func sameAgain(_ kind: Kind) -> String? {
        guard case .approval(let request) = kind else { return nil }
        return Agent.RunAnswers.key(request)
    }

    // MARK: as the engine asks

    /// `Agent`'s yes or no.
    public func approve(_ request: ApprovalRequest) async -> Bool {
        if case .yes = await ask(.approval(request)) { return true }
        return false
    }

    /// `Agent.choose`: the index of a named answer, or nil to leave things as they are.
    public func choose(_ request: ApprovalRequest) async -> Int? {
        if case .picked(let index) = await ask(.choice(request)) { return index }
        return nil
    }
}
