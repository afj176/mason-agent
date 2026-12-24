import Foundation

/// What the Design tab asks for besides the words of a request.
public struct DesignAsk: Equatable, Sendable {
    /// Variants of a frame: helpers draw them, one each, instead of one request.
    public struct Variants: Equatable, Sendable {
        public let frame: String
        public let count: Int
        public let direction: String
        public init(frame: String, count: Int, direction: String) { self.frame = frame; self.count = count; self.direction = direction }
    }
    public var variants: Variants?
    /// Build it: Preview opens on the built page when the run ends.
    public var building: Bool
    /// Start a design: the design skill is offered from the first step.
    public var drawing: Bool
    public init(variants: Variants? = nil, building: Bool = false, drawing: Bool = false) {
        self.variants = variants; self.building = building; self.drawing = drawing
    }
}

/// Messages sent while a model loads (docs/design/review-fixes.md §18). Each belongs to the session or chat it was
/// written in, with the text it had: it is sent there when a model is ready, whatever is open, and goes back to that
/// message box when the load fails or is cancelled.
public struct HeldMessages: Equatable {
    public struct Message: Equatable {
        public let box: Drafts.Box
        public fileprivate(set) var text: String
        public fileprivate(set) var files: [ChatAttachment]
        public let design: DesignAsk?
        public init(_ text: String, files: [ChatAttachment] = [], design: DesignAsk? = nil, in box: Drafts.Box) {
            self.box = box; self.text = text; self.files = files; self.design = design
        }
        /// Continue, the messages left waiting, and variants: a button asks for them, and nothing of it was typed.
        var fromButton: Bool { design?.variants != nil || Agent.isContinue(text) || text == "/queue" }
    }

    public private(set) var waiting: [Message] = []
    public init() {}

    /// Holds a message. More typed for the same box goes with the message that waits there already, unless either is a
    /// command or asks for something of its own from the Design tab.
    public mutating func hold(_ message: Message) {
        guard message.design == nil, let index = waiting.lastIndex(where: { $0.box == message.box }), waiting[index].design == nil else { waiting.append(message); return }
        let first = waiting[index].text
        if first != message.text {
            if first.hasPrefix("/") || message.text.hasPrefix("/") { waiting.append(message); return }
            waiting[index].text = [first, message.text].filter { !$0.isEmpty }.joined(separator: "\n\n")
        }
        waiting[index].files += message.files.filter { file in !waiting[index].files.contains { $0.name == file.name } }
    }

    public func holds(_ box: Drafts.Box?) -> Bool { waiting.contains { $0.box == box } }

    /// The next message to send, and it no longer waits: one request runs at a time, and one chat answers at a time.
    public mutating func next(chat: Bool) -> Message? {
        guard let index = waiting.firstIndex(where: { $0.box.isChat == chat }) else { return nil }
        return waiting.remove(at: index)
    }

    /// A message that was taken to be sent and could not go, as when its session is open in another mason: it goes back
    /// where it was typed with what else waits for that box, and the next box has its turn.
    public mutating func giveBack(_ message: Message, to drafts: inout Drafts) {
        waiting.insert(message, at: 0)
        giveBack(to: &drafts, only: message.box)
    }

    /// A session or chat that is deleted takes what is held for it along.
    public mutating func forget(_ box: Drafts.Box) { waiting.removeAll { $0.box == box } }

    /// Everything held, or what is held for one box, put back where it was typed. What a button asked for is not: the
    /// button is still there.
    public mutating func giveBack(to drafts: inout Drafts, only box: Drafts.Box? = nil) {
        // From the last to the first, so the message sent first ends up in front.
        for message in waiting.reversed() where (box == nil || message.box == box) && !message.fromButton {
            drafts.putBack(message.text, files: message.files, in: message.box)
        }
        waiting.removeAll { box == nil || $0.box == box }
    }

    /// The line above the box of a message that waits although a model is ready: another request goes first.
    public static func afterRequest(_ title: String?) -> String { "Your message will send after the request in \(title ?? "another session")." }
    public static let afterAnswer = "Your message will send after the answer in another chat."
}
