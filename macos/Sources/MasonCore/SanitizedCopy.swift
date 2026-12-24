import Foundation

/// The sanitized copy of a session (docs/design/review-fixes.md §12). It starts empty and takes over only what was
/// cleaned, so anything a session comes to hold later stays home until it is added here. What files held is left out;
/// their paths and how many lines it was stay. Windows CodeSanitizedCopy.cs and Linux core/sanitized.cpp leave out the
/// same.
public struct SanitizedCopy {
    public static let workspace = "<workspace>"
    /// What an export says about itself, in the same words on every platform.
    public static let sanitized = "The copy leaves out the project's path, likely secrets, pictures, and the text of files that Mason read or changed. What commands and searches showed stays, so look through the copy before you share it."
    public static let whole = "The file holds the whole conversation, with the text of files that Mason read or changed."
    public static let pictureLeftOut = "[picture left out]"
    /// Mason writes its instructions anew for each request; they carry the project's and the user's own.
    static let instructionsLeftOut = "[instructions left out]"

    /// One folder of the project's path: its letters as text has them, and as JSON may write them (\u00fc).
    struct Folder {
        var letters: [(bytes: [UInt8], units: [UInt16])]
        init(_ name: Substring) { letters = name.unicodeScalars.map { (Array(String($0).utf8), Array(String($0).utf16)) } }
    }
    private let roots: [[Folder]]

    private init(_ session: Session) {
        var seen: Set<String> = []
        let named: [String] = [session.workspace, session.project].compactMap { $0 }.filter { seen.insert($0).inserted }
        // In small steps: older Swift compilers give up on one long expression.
        let longestFirst = named.sorted { $0.utf8.count > $1.utf8.count }
        roots = longestFirst.map { path -> [Folder] in path.split(whereSeparator: { $0 == "/" || $0 == "\\" }).map(Folder.init) }.filter { $0.count > 1 }
    }

    public static func of(_ session: Session) -> Session { SanitizedCopy(session).copy(session) }

    private func copy(_ from: Session) -> Session {
        var made = Session(workspace: Self.workspace)
        made.id = from.id; made.title = clean(from.title); made.detail = clean(from.detail); made.updated = from.updated
        made.permission = from.permission; made.askOnly = from.askOnly; made.network = from.network; made.state = from.state
        made.promptTokens = from.promptTokens; made.agent = from.agent; made.compactions = from.compactions; made.earlier = from.earlier.map { TurnPlaces.Earlier(summary: clean($0.summary), requests: clean($0.requests)) }
        made.repeatStop = from.repeatStop.map { RepeatStop(tool: $0.tool, subject: clean($0.subject), times: $0.times, model: $0.model) }
        made.ending = from.ending; made.reasoning = from.reasoning; made.askedAboutImages = from.askedAboutImages
        made.automaticCompaction = from.automaticCompaction; made.contextWindow = from.contextWindow; made.tokensPerSecond = from.tokensPerSecond
        made.changesMode = from.changesMode; made.verification = from.verification.map(clean); made.commitAfterRun = from.commitAfterRun
        made.suggestedNote = from.suggestedNote.map { NoteSuggestion(text: clean($0.text), turn: $0.turn) }
        made.ask = from.ask.map { OpenAsk(kind: $0.kind, question: clean($0.question), options: $0.options?.map(clean), recommended: $0.recommended) }
        made.planSteps = from.planSteps?.map { PlanStep(step: clean($0.step), status: $0.status) }
        made.milestones = from.milestones?.map { step in
            var kept = Milestone(title: clean(step.title), decision: clean(step.decision), files: step.files.map(clean), dependsOn: step.dependsOn, workflow: step.workflow)
            kept.id = step.id
            return kept
        }
        made.references = from.references?.map(clean)
        made.caught = from.caught?.map(caught)
        made.messages = from.messages.map(message)
        made.archived = from.archived?.map(message)
        made.activities = from.activities.map(activity)
        made.turns = from.turns.map(turn)
        return made
    }

    private func turn(_ from: Turn) -> Turn {
        var made = Turn(request: clean(from.request), firstActivity: from.firstActivity)
        made.id = from.id; made.firstMessage = from.firstMessage; made.answer = clean(withoutCall(from.answer)); made.undone = from.undone; made.undoNumber = from.undoNumber; made.started = from.started; made.finished = from.finished
        made.caught = from.caught?.map(caught)
        made.notes = from.notes?.map { TurnNote(at: $0.at, text: clean(withoutCall($0.text))) }
        made.steering = from.steering?.map(clean); made.skills = from.skills; made.thought = from.thought
        made.reasoning = from.reasoning.map { clean(withoutCall($0)) }; made.compacted = from.compacted
        func changed(_ change: FileChange) -> FileChange {
            FileChange(path: clean(change.path), before: change.before.map(leftOut), after: leftOut(change.after), afterMissing: change.afterMissing, byCommand: change.byCommand, made: change.made)
        }
        made.changes = from.changes.map(changed); made.design = from.design?.map(changed)
        return made
    }

    private func activity(_ from: Activity) -> Activity {
        var made = Activity(tool: from.tool, subject: clean(from.subject), state: from.state, result: clean(from.result), at: from.at)
        made.id = from.id; made.clicked = from.clicked?.map(clean); made.allowedBy = from.allowedBy.map(clean); made.app = from.app
        made.computer = from.computer?.map { ComputerStep(line: clean($0.line), ok: $0.ok) }
        if let helper = from.helper {
            var trace = HelperTrace(task: clean(helper.task), files: helper.files.map(clean), check: helper.check.map(clean), model: helper.model, contextTokens: helper.contextTokens)
            trace.steps = helper.steps.map { HelperStep(tool: $0.tool, subject: clean($0.subject), state: $0.state, added: $0.added, removed: $0.removed, refusedBy: $0.refusedBy.map(clean)) }
            trace.caught = helper.caught; trace.checks = helper.checks.map { HelperCheck(what: clean($0.what), passed: $0.passed) }
            trace.running = helper.running; trace.done = helper.done
            trace.summary = helper.summary.map(clean); trace.stoppedBecause = helper.stoppedBecause.map(clean)
            made.helper = trace
        }
        return made
    }

    private func caught(_ from: Caught) -> Caught {
        var made = Caught(kind: from.kind, activityId: from.activityId, at: from.at, detail: clean(from.detail))
        made.id = from.id
        return made
    }

    private func message(_ from: ChatMessage) -> ChatMessage {
        var text = from.content
        switch from.role {
        case "system": text = Self.instructionsLeftOut
        case "assistant": text = clean(withoutCall(text))
        case "user": text = clean(withoutReferences(text))
        default: text = clean(text)
        }
        if from.images?.isEmpty == false { text += "\n" + Self.pictureLeftOut }
        var made = ChatMessage(role: from.role, content: text, toolCallId: from.toolCallId)
        made.toolCalls = from.toolCalls?.map { ToolCall(id: $0.id, name: $0.name, arguments: arguments($0.name, $0.arguments)) }
        made.reasoning = from.reasoning.map { clean(withoutCall($0)) }
        return made
    }

    // MARK: calls

    private func arguments(_ tool: String, _ text: String) -> String {
        if let node = try? JSONSerialization.jsonObject(with: Data(text.utf8)),
           let data = try? JSONSerialization.data(withJSONObject: clean(node, name: nil, file: Self.writesFile(tool)), options: [.sortedKeys, .withoutEscapingSlashes]) {
            return String(decoding: data, as: UTF8.self)
        }
        // A call that writes a file and cannot be read is all file text, as far as anyone can tell.
        return Self.writesFile(tool) && !text.isEmpty ? "{\"content\":\"" + leftOut(text) + "\"}" : clean(text)
    }

    private static func writesFile(_ tool: String) -> Bool { ["write_file", "edit_file"].contains(Agent.offeredName(tool)) }
    private static let nameFields: Set<String> = ["path", "file_path", "file", "filename", "directory", "sha256", "expected_sha256"]

    /// Every text in a call cleaned. In one that writes a file, everything but the file's name is what the file held.
    private func clean(_ node: Any, name: String?, file: Bool) -> Any {
        if let fields = node as? [String: Any] {
            // {"name": "API_KEY", "value": "…"}: what the value holds stands in the field beside it.
            let beside = fields.compactMap { field, value in (value as? String).flatMap { Secrets.namesSecret(field, $0) ? $0 : nil } }.min()
            return Dictionary(fields.map { key, value in
                (clean(key), clean(value, name: Secrets.isValue(key) && !Secrets.named(key) ? beside ?? key : key, file: file))
            }, uniquingKeysWith: { first, _ in first })
        }
        if let items = node as? [Any] { return items.map { clean($0, name: name, file: file) } }
        if let text = node as? String {
            if text.isEmpty { return text }
            if let name, Secrets.named(name, text) { return Secrets.hidden }
            return file && !Self.nameFields.contains(name?.lowercased() ?? "") ? leftOut(text) : clean(text)
        }
        if let name, node is NSNumber, !(node is Bool), Secrets.named(name) { return Secrets.hidden }
        return node
    }

    /// Where a call that the model wrote as text can start.
    private static let callMarks = ["<tool", "<function", "<|", "[TOOL_CALLS]", "```json", "```tool"]

    /// A model that writes its calls as text leaves the file it writes in its reply. From the first mark of such a call
    /// on, the reply is left out.
    func withoutCall(_ text: String) -> String {
        var cut = text.drop(while: \.isWhitespace).first == "{" ? text.startIndex : text.endIndex
        for mark in Self.callMarks { if let found = text.range(of: mark, range: text.startIndex..<cut) { cut = found.lowerBound } }
        guard cut < text.endIndex, text[cut...].split(whereSeparator: { !($0.isASCII && $0.isLetter || $0 == "_") }).contains(where: { Self.writesFile(String($0)) }) else { return text }
        return String(text[..<cut]) + leftOut(String(text[cut...]))
    }

    /// A request that names files with @ carries what they held; their names stay.
    func withoutReferences(_ text: String) -> String {
        guard let block = text.range(of: FileMentions.referencedHeader) else { return text }
        return String(text[..<block.upperBound]) + Self.runs(String(text[block.upperBound...])) { line in
            guard line.starts(with: "--- ".utf8) else { return !line.isEmpty }
            // "--- src/cart.py" names a file; any other line that starts so is a file's own.
            let words = line.dropFirst(4).split(separator: UInt8(ascii: " "))
            guard let path = words.first, words.dropFirst().first.map({ $0.elementsEqual("---".utf8) }) ?? true else { return true }
            return !path.contains(UInt8(ascii: ".")) && !path.contains(UInt8(ascii: "/"))
        }
    }

    // MARK: text

    func clean(_ text: String) -> String {
        guard !text.isEmpty else { return text }
        return Secrets.hide(withoutPath(Self.withoutFileLines(text)))
    }

    private static func lines(_ count: Int) -> String { count == 1 ? "[1 line left out]" : "[\(count) lines left out]" }

    /// What stands where a file's text was. A patch keeps the lines that name its files.
    func leftOut(_ text: String) -> String {
        if text.isEmpty { return "" }
        guard text.contains("*** Begin Patch") || text.contains("*** Update File:") else {
            var bytes = Substring(text).utf8
            while let last = bytes.last, last == 10 || last == 13 { bytes.removeLast() }
            return Self.lines(bytes.reduce(1) { $1 == 10 ? $0 + 1 : $0 })
        }
        return clean(Self.runs(text) { !$0.starts(with: "*** ".utf8) })
    }

    /// Results show a file's lines with their numbers (12, a tab, the text); those lines are the file's.
    static func withoutFileLines(_ text: String) -> String {
        guard text.utf8.contains(9) else { return text }
        return runs(text) { line in
            let number = line.drop { $0 == 32 }
            let rest = number.drop { $0 >= 48 && $0 <= 57 }
            return rest.startIndex > number.startIndex && rest.first == 9
        }
    }

    /// The text with each run of matching lines replaced by how many they were.
    private static func runs(_ text: String, _ leave: (Slice<UnsafeBufferPointer<UInt8>>) -> Bool) -> String {
        var text = text
        return text.withUTF8 { bytes in
            var made: [UInt8] = [], run = 0, at = 0
            made.reserveCapacity(bytes.count)
            while at <= bytes.count {
                let end = bytes[at...].firstIndex(of: 10) ?? bytes.count, last = end == bytes.count
                var line = bytes[at..<end]
                if line.last == 13 { line.removeLast() }
                if leave(line) { run += 1 } else {
                    if run > 0 { made += Array(lines(run).utf8) + [10]; run = 0 }
                    made += bytes[at..<end]
                    if !last { made.append(10) }
                }
                at = end + 1
            }
            if run > 0 { made += Array(lines(run).utf8) }
            return String(decoding: made, as: UTF8.self)
        }
    }

    /// The project's folder, written with either slash and with slashes doubled or escaped inside JSON.
    func withoutPath(_ text: String) -> String {
        roots.reduce(text) { text, folders in
            var text = text
            return text.withUTF8 { bytes in
                var made: [UInt8] = [], copied = 0, i = 0
                while i < bytes.count {
                    guard bytes[i] == Self.slash || bytes[i] == Self.back else { i += 1; continue }
                    let first = Self.slashes(bytes, i)
                    var at = first
                    for (index, folder) in folders.enumerated() {
                        let next = index == 0 ? at : Self.slashes(bytes, at)
                        guard index == 0 || next > at, let end = Self.folder(bytes, next, folder) else { at = -1; break }
                        at = end
                    }
                    if at < 0 { i = first; continue }
                    made += bytes[copied..<i]
                    made += Array(Self.workspace.utf8)
                    copied = at; i = at
                }
                return copied == 0 ? String(decoding: bytes, as: UTF8.self) : String(decoding: made + bytes[copied...], as: UTF8.self)
            }
        }
    }

    private static let slash = UInt8(ascii: "/"), back = UInt8(ascii: "\\")

    private static func slashes(_ text: UnsafeBufferPointer<UInt8>, _ from: Int) -> Int {
        var i = from
        while i < text.count, i - from < 32, text[i] == slash || text[i] == back { i += 1 }
        return i
    }

    /// Where one folder's name ends when it stands at `position`, nil when another one does.
    private static func folder(_ text: UnsafeBufferPointer<UInt8>, _ position: Int, _ name: Folder) -> Int? {
        func lower(_ c: UInt8) -> UInt8 { c >= 65 && c <= 90 ? c + 32 : c }
        var at = position
        letters: for letter in name.letters {
            if at + letter.bytes.count <= text.count, letter.bytes.indices.allSatisfy({ lower(text[at + $0]) == lower(letter.bytes[$0]) }) { at += letter.bytes.count; continue }
            for unit in letter.units {
                // The backslash of \u00fc is already past when the name starts with that letter.
                let code = slashes(text, at)
                guard code + 5 <= text.count, text[code] == UInt8(ascii: "u"), let value = UInt16(String(decoding: text[(code + 1)..<(code + 5)], as: UTF8.self), radix: 16), value == unit else { return nil }
                at = code + 5
            }
        }
        return at
    }
}
