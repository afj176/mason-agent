import Foundation

/// What was typed after /bg (docs/design/review-fixes.md §25, Terminal). A command's word followed by nothing but runs'
/// numbers is that command; with anything else after it, it is a request. So "stop 2" stops run 2, and "stop the flicker
/// in the header" is work for a new run.
public struct BackgroundCommand: Equatable {
    public enum Verb { case list, help, allow, deny, open, apply, discard, stop, start, here, initialise }

    public var verb: Verb
    /// The runs it is about, as /bg numbers them.
    public var runs: [Int] = []
    /// What a new run is asked to do.
    public var request = ""
    /// For `apply`: the numbers of the files, or "all". Without any, the files are listed.
    public var files: [String] = []
    /// For `discard`: "yes" was typed, so it is not asked about.
    public var confirmed = false
    /// A single word that is no command, alone or with a run's number ("status", "cancel 1"). It starts only after asking.
    public var doubtful = false

    /// Whether it starts a run.
    public var starts: Bool { verb == .start || verb == .here || verb == .initialise }
    /// What is said about a doubtful one, and when it is not started.
    public var unknown: String { "There is no /bg \(request)." }
    public static let notStarted = "Nothing was started. /bg help lists the commands."

    /// `count`: how many runs /bg lists.
    public static func read(_ typed: String, of count: Int) throws -> BackgroundCommand {
        let typed = typed.trimmingCharacters(in: .whitespacesAndNewlines)
        let words = typed.split(whereSeparator: \.isWhitespace).map(String.init)
        guard let first = words.first else { return BackgroundCommand(verb: .list) }
        let word = first.lowercased(), rest = Array(words.dropFirst())

        if rest.isEmpty, word == "list" { return BackgroundCommand(verb: .list) }
        if rest.isEmpty, word == "help" || word == "--help" { return BackgroundCommand(verb: .help) }
        if word == "here" || word == "init" {
            let request = typed.dropFirst(first.count).trimmingCharacters(in: .whitespacesAndNewlines)
            guard !request.isEmpty else { throw MasonError("Use /bg \(word) REQUEST.") }
            return BackgroundCommand(verb: word == "here" ? .here : .initialise, request: request)
        }
        if word.hasPrefix("--") { throw MasonError(first + " is not an option of /bg.\n" + BackgroundTasks.usage) }

        let acts: [String: Verb] = ["allow": .allow, "deny": .deny, "open": .open, "apply": .apply, "discard": .discard, "stop": .stop]
        guard let verb = acts[word] else {
            let letters = word.allSatisfy { $0.isASCII && $0.isLetter }
            let named = numbers(rest) ?? []
            let aboutRuns = !named.isEmpty && named.allSatisfy { $0 >= 1 && $0 <= count }
            return BackgroundCommand(verb: .start, request: typed, doubtful: letters && (rest.isEmpty || aboutRuns))
        }
        if rest.contains(where: isRequest) { return BackgroundCommand(verb: .start, request: typed) }
        guard count > 0 else { throw MasonError("No background runs in this project. /bg REQUEST starts one.") }

        var command = BackgroundCommand(verb: verb), named = rest
        if verb == .discard, named.last?.lowercased() == "yes" { command.confirmed = true; named.removeLast() }
        // "apply 1 3" is file 3 of run 1. Written as a list, "1, 3" or "#1 and #3", both are runs.
        let next = named.prefix { between($0) }.count + 1
        if verb == .apply, next < named.count, !named[next - 1].hasSuffix(","), !between(named[next]), !named[next].hasPrefix("#"), !named[next].hasPrefix(",") {
            command.files = files(named[next...].joined(separator: " "))
            named = Array(named[..<next])
        }
        guard let found = numbers(named), let one = found.first else {
            throw MasonError("Choose a run by its number, for example /bg \(word) 1. /bg lists them.")
        }
        for number in found where !command.runs.contains(number) { command.runs.append(number) }
        if verb == .open || verb == .apply, command.runs.count > 1 { throw MasonError("One run at a time: /bg \(word) \(one).") }
        guard command.runs.allSatisfy({ $0 >= 1 && $0 <= count }) else { throw MasonError("Choose a run from 1 to \(count). /bg lists them.") }
        return command
    }

    /// The files chosen in "all", "1 3", "1,3" or "1 and 3".
    public static func files(_ typed: String) -> [String] {
        let words = typed.split { $0 == "," || $0.isWhitespace }.map { $0.lowercased() }
        return words.filter { !between($0) }
    }

    /// The numbers in "1 2", "1, 2", "#1 and #2" or "run 2"; nil when something else is among them.
    private static func numbers(_ words: [String]) -> [Int]? {
        var found: [Int] = []
        for word in words.joined(separator: ",").split(separator: ",").map(String.init) where !between(word) {
            let digits = word.drop { $0 == "#" }
            guard digits.allSatisfy({ $0.isASCII && $0.isNumber }), let number = Int(digits) else { return nil }
            found.append(number)
        }
        return found
    }

    private static func between(_ word: String) -> Bool { ["and", "&", "run", "runs"].contains(word.lowercased()) }

    /// A word that names neither runs nor files.
    private static func isRequest(_ word: String) -> Bool {
        word.contains(where: \.isLetter) && !between(word) && !["all", "yes"].contains(word.lowercased())
    }
}
