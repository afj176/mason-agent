import Foundation

/// What is typed and not sent. Every session and every chat has a message box of its own, kept across restarts: text
/// typed in one never shows in another.
public struct Drafts: Codable, Equatable {
    public enum Box: Hashable, Sendable {
        case session(UUID), chat(UUID)
        public var isChat: Bool { if case .chat = self { return true }; return false }
    }

    private var sessions: [String: String] = [:]
    private var chats: [String: String] = [:]
    /// The files attached in each chat. They stay in memory only: a picture can be megabytes.
    private var attached: [Box: [ChatAttachment]] = [:]
    private enum CodingKeys: String, CodingKey { case sessions, chats }

    public init() {}

    /// The text in a box: empty where nothing is typed, and where no box is open.
    public subscript(box: Box?) -> String {
        get {
            switch box {
            case .session(let id): return sessions[id.uuidString] ?? ""
            case .chat(let id): return chats[id.uuidString] ?? ""
            case nil: return ""
            }
        }
        set {
            let text = newValue.isEmpty ? nil : newValue
            switch box {
            case .session(let id): sessions[id.uuidString] = text
            case .chat(let id): chats[id.uuidString] = text
            case nil: break
            }
        }
    }

    public subscript(files box: Box?) -> [ChatAttachment] {
        get { box.flatMap { attached[$0] } ?? [] }
        set { if let box { attached[box] = newValue.isEmpty ? nil : newValue } }
    }

    /// A message that was not sent goes back to the box it came from, in front of what was typed there since.
    public mutating func putBack(_ text: String, files: [ChatAttachment] = [], in box: Box) {
        let typed = self[box]
        if typed.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { self[box] = text }
        else if !text.isEmpty { self[box] = text + "\n\n" + typed }
        self[files: box] = files + self[files: box].filter { file in !files.contains { $0.name == file.name } }
    }

    /// What is typed goes along when another project is picked for a session that has not started.
    public mutating func move(from: Box?, to: Box?) {
        guard let from, let to, from != to, self[to].isEmpty else { return }
        self[to] = self[from]
        self[from] = ""
    }

    /// A session or chat that is deleted takes its box with it.
    public mutating func forget(_ box: Box) { self[box] = ""; self[files: box] = [] }

    /// Leaves out the boxes of sessions and chats that are gone, deleted elsewhere since.
    public mutating func keep(only boxes: Set<Box>) {
        sessions = sessions.filter { saved in UUID(uuidString: saved.key).map { boxes.contains(.session($0)) } ?? false }
        chats = chats.filter { saved in UUID(uuidString: saved.key).map { boxes.contains(.chat($0)) } ?? false }
        attached = attached.filter { boxes.contains($0.key) }
    }

    // MARK: the file

    static func file(_ home: URL) -> URL { home.appendingPathComponent("drafts.json") }

    public static func load(home: URL = DataHome.url) -> Drafts {
        (try? JSONDecoder().decode(Drafts.self, from: Data(contentsOf: file(home)))) ?? Drafts()
    }

    public func save(home: URL = DataHome.url) {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.sortedKeys]
        try? encoder.encode(self).write(to: Drafts.file(home), options: .atomic)
    }
}

extension Chat {
    /// Whether a chat has the message that was sent. One it refused, or that could not be saved, goes back to the box.
    public static func took(before: ChatConversation, after: ChatConversation?) -> Bool {
        func asked(_ chat: ChatConversation) -> [String] { chat.messages.filter { $0.role == "user" }.map(\.content) }
        return after.map { asked($0) != asked(before) } ?? false
    }
}
