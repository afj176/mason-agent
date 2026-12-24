import Foundation
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// How the words of a command are read. none: one program with its own word list. unknown: a shell may read it, or
/// something else, so it is never plain.
public enum RuleShell: Equatable, Sendable {
    case none, posix, unknown

    /// How the shell at this path reads a command.
    public static func of(_ path: String) -> RuleShell {
        ["zsh", "bash", "sh", "dash"].contains((path as NSString).lastPathComponent) ? .posix : .unknown
    }
}

/// A command the saved rules are asked about: its text, the shell that reads it, the folder it runs in and the project.
/// `words` holds the program and its arguments when no shell reads them.
public struct RuleCommand: Equatable, Sendable {
    public var text: String
    public var shell: RuleShell
    public var folder: String
    public var project: String
    public var words: [String]?

    public init(_ text: String, shell: RuleShell, folder: String, project: String) {
        self.text = text; self.shell = shell; self.folder = folder; self.project = project
    }

    /// One program with its own arguments, which no shell reads.
    public static func program(_ words: [String], folder: String, project: String) -> RuleCommand {
        var command = RuleCommand("", shell: .none, folder: folder, project: project)
        command.words = words
        return command
    }
}

public enum RuleAnswer: String, Equatable, Sendable { case ask, allow, deny }

/// What the saved rules say about a request, and the rule that says it. `offer` is what "Always allow…" would save; nil
/// when no rule could answer for the request.
public struct RuleVerdict: Equatable {
    public var answer: RuleAnswer
    public var rule: ApprovalRules.Rule?
    public var plain = true
    public var offer: String?
}

/// What the rules ask the computer: what PATH finds, where links lead, which folders can be entered and which variables
/// are set. Tests give their own answers.
open class RuleLookups: @unchecked Sendable {
    public static let here = RuleLookups()
    public init() {}

    /// The file a bare program name runs from PATH in this folder, or nil. `outside` leaves out the folders inside it. When
    /// that depends on a folder which is not known, the answer is the bare name: something may be there.
    open func onPath(_ name: String, folder: String?, outside: String?) -> String? {
        for entry in LoginPath.shared.path.split(separator: ":", omittingEmptySubsequences: false).map(String.init) {
            guard let place = RulePaths.isAbsolute(entry) ? entry : folder.map({ entry.isEmpty ? $0 : $0 + "/" + entry }) else { return name }
            if let outside, RulePaths.within(outside, real(place)) { continue }
            let file = place + "/" + name
            var isFolder: ObjCBool = false
            if access(file, X_OK) == 0, FileManager.default.fileExists(atPath: file, isDirectory: &isFolder), !isFolder.boolValue { return file }
        }
        return nil
    }

    open func canEnter(_ folder: String) -> Bool {
        var isFolder: ObjCBool = false
        return FileManager.default.fileExists(atPath: folder, isDirectory: &isFolder) && isFolder.boolValue && access(folder, X_OK) == 0
    }

    /// The path with its links followed. What is not there yet stays as it is written, behind the folder that is.
    open func real(_ path: String) -> String {
        var there = path, rest: [String] = [], info = stat()
        while there != "/", lstat(there, &info) != 0 { rest.insert(RulePaths.name(there), at: 0); there = RulePaths.folder(there) }
        // A link to nothing could lead anywhere.
        guard let found = realpath(there, nil) else { return "/" }
        defer { free(found) }
        return rest.isEmpty ? String(cString: found) : RulePaths.trimmed(String(cString: found), root: "") + "/" + rest.joined(separator: "/")
    }

    /// Whether two paths that differ only in upper and lower case, or in how an accent is stored, are one file here.
    open func same(_ one: String, _ other: String) -> Bool {
        var first = stat(), second = stat()
        return stat(one, &first) == 0 && stat(other, &second) == 0 && first.st_dev == second.st_dev && first.st_ino == second.st_ino
    }

    open func isSet(_ variable: String) -> Bool { ProcessInfo.processInfo.environment[variable] != nil }
}

/// Paths by their bytes. In a Swift string an accent joins the / in front of it to one character, and that / no longer
/// ends a folder's name.
enum RulePaths {
    private static let slash = UInt8(ascii: "/")

    static func isAbsolute(_ path: String) -> Bool { path.utf8.first == slash }
    static func isHome(_ path: String) -> Bool { path.utf8.first == UInt8(ascii: "~") }
    static func pieces(_ path: String) -> [String] { path.utf8.split(separator: slash).map { String(Substring($0)) } }
    static func within(_ folder: String, _ path: String) -> Bool {
        let folder = trimmed(folder, root: "")
        return path.utf8.elementsEqual(folder.utf8) || path.utf8.starts(with: (folder + "/").utf8)
    }
    /// The last name of a path.
    static func name(_ path: String) -> String { path.utf8.lastIndex(of: slash).map { String(path[path.utf8.index(after: $0)...]) } ?? path }
    /// The path without its last name.
    static func folder(_ path: String) -> String {
        guard let last = path.utf8.lastIndex(of: slash), last > path.startIndex else { return "/" }
        return String(path[..<last])
    }
    /// The path without a / at its end.
    static func trimmed(_ path: String, root: String = "/") -> String {
        var end = path.utf8.endIndex
        while end > path.startIndex, path.utf8[path.utf8.index(before: end)] == slash { end = path.utf8.index(before: end) }
        return end == path.startIndex ? root : String(path[..<end])
    }
}

/// Saved rules for commands (docs/design/review-fixes.md §1). A command is read the way its shell reads it. An allow rule
/// answers only for a plain command, where it is certain what runs; a deny rule also looks through the text of one that is
/// not plain. No recursion and one pass over the text, so a very long command costs nothing worth noticing.
///
/// Words are C strings in one block of memory, because a Swift string for every word, or an array read byte by byte, is
/// slow in a debug build.
public enum CommandRules {
    public static let maxRule = 400
    private static let maxParts = 200

    // A shell's own words: another command follows them.
    private static let ownWords = NameSet("!", "if", "then", "else", "elif", "while", "until", "for", "do", "case", "select", "function", "coproc", "[[", "time", "repeat", "foreach")
    // Programs and built-ins that run what follows them.
    private static let wrappers = NameSet("sudo", "doas", "env", "nohup", "nice", "time", "command", "builtin", "exec", "eval", "xargs", "start", "call", "if", "for", "timeout", "setsid", "stdbuf", "noglob", "nocorrect", "-",
                                          "source", ".", "return", "exit", "arch", "caffeinate", "sandbox-exec", "script", "taskpolicy", "xcrun")
    // Those of them that can run a built-in too.
    private static let ownWrappers = NameSet("command", "builtin", "exec", "noglob", "nocorrect", "-")
    private static let shells = NameSet("sh", "bash", "zsh", "dash", "ksh", "ash", "fish", "csh", "tcsh", "cmd", "powershell", "pwsh")
    // Built-ins after which later words no longer mean what they say: they run text, give a name a new meaning as
    // NAME=value does, or change how the shell reads the rest.
    private static let changing = NameSet("eval", "trap", "export", "declare", "typeset", "readonly", "local", "float", "integer", "let", "read", "getopts", "mapfile", "readarray", "vared", "unset", "alias", "unalias", "hash", "unhash",
                                          "enable", "disable", "autoload", "functions", "unfunction", "zmodload", "shopt", "setopt", "unsetopt", "emulate", "private", "getln", "zstyle", "zformat", "zparseopts", "zregexparse", "history",
                                          "fc", "jobs", "compgen", "dirs")
    private static let options = NameSet("set")
    private static let harmless = NameSet("pipefail", "errexit", "nounset", "xtrace")
    // Built-ins that calculate with what they are given, and the tests that do: of numbers, and whether a stream is a terminal.
    private static let calculating = NameSet("exit", "return", "shift", "break", "continue", "logout", "bye")
    private static let numberTests = NameSet("-eq", "-ne", "-lt", "-le", "-gt", "-ge", "-t")
    private static let moving = NameSet("cd", "pushd", "popd", "chdir")
    // The letters the Mac's file system takes for plain ones: ſh is sh there.
    private static let doubles = [("ſ", "s"), ("\u{212A}", "k"), ("ß", "ss"), ("ẞ", "ss"), ("ﬀ", "ff"), ("ﬁ", "fi"), ("ﬂ", "fl"), ("ﬃ", "ffi"), ("ﬄ", "ffl"), ("ﬅ", "st"), ("ﬆ", "st")]

    public static func isCommandTool(_ tool: String) -> Bool { ["run_command", "start_job", "start_terminal"].contains(Agent.offeredName(tool)) }

    /// What the saved rules say about a command, deny first.
    public static func judge(_ rules: [ApprovalRules.Rule], tool: String, command: RuleCommand, lookups: RuleLookups = .here) -> RuleVerdict {
        // A shell may read it after all, and find more in it than its plain text shows.
        if command.shell == .unknown {
            var typed = command
            typed.shell = .posix
            let said = Question(typed, lookups).answer(rules, Agent.offeredName(tool))
            if said.answer == .deny { return said }
        }
        return Question(command, lookups).answer(rules, Agent.offeredName(tool))
    }

    /// A rule's words: blanks separate them and quotes of either kind hold one together. The same in every shell.
    static func words(_ rule: String) -> [String] {
        var words: [String] = [], word = "", quote: Unicode.Scalar?
        for scalar in rule.unicodeScalars {
            if let open = quote { if scalar == open { quote = nil } else { word.unicodeScalars.append(scalar) }; continue }
            if scalar == "\"" || scalar == "'" { quote = scalar; continue }
            if !scalar.properties.isWhitespace { word.unicodeScalars.append(scalar); continue }
            if !word.isEmpty { words.append(word); word = "" }
        }
        if !word.isEmpty { words.append(word) }
        return words
    }

    /// Why this text can't be a rule for commands, or nil when it can.
    static func problem(_ rule: String) -> String? {
        if rule.unicodeScalars.allSatisfy(\.properties.isWhitespace) { return "Type the start of a command, such as git push." }
        if rule.utf16.count > maxRule { return "A rule can have up to \(maxRule) characters." }
        var quote: Unicode.Scalar?
        for scalar in rule.unicodeScalars {
            if scalar.properties.generalCategory == .control { return "Put the rule on one line." }
            if let open = quote { if scalar == open { quote = nil } }
            else if scalar == "\"" || scalar == "'" { quote = scalar }
            else if ";|&<>`".unicodeScalars.contains(scalar) { return "A rule names one command, without \(scalar)." }
        }
        if quote != nil { return "A quote is not closed." }
        let words = words(rule)
        guard let program = words.first, let last = words.last else { return "Type the start of a command, such as git push." }
        if last == "*" || last == "**" { return "A rule covers every command that starts with it. Leave out the *." }
        return program.unicodeScalars.contains { "*?[$%=".unicodeScalars.contains($0) } ? "Start the rule with a program's name, such as git." : nil
    }

    // MARK: words

    /// A word, ended by a zero as C strings are.
    private struct Word {
        let start: UnsafePointer<CChar>
        let count: Int

        var text: String { String(cString: start) }
        func starts(_ sign: Sign) -> Bool { start[0] == sign.rawValue }
        func holds(_ sign: Sign) -> Bool { strchr(start, Int32(sign.rawValue)) != nil }
        func holds(anyOf bytes: UnsafePointer<CChar>) -> Bool { strpbrk(start, bytes) != nil }
        func isAll(_ bytes: UnsafePointer<CChar>) -> Bool { strspn(start, bytes) == count }
        func isSame(_ other: Word) -> Bool { count == other.count && strcmp(start, other.start) == 0 }
        /// An option. PowerShell takes the longer dashes for one too.
        var isOption: Bool { starts(.dash) || strncmp(start, "–", 3) == 0 || strncmp(start, "—", 3) == 0 || strncmp(start, "―", 3) == 0 }
        /// A number that is written out, or one the shell keeps itself ($? is the last exit code), or an option.
        var isNumberOrOption: Bool {
            if count == 2, starts(.dollar) { return strspn(start + 1, Group.kept) == 1 }
            let sign = starts(.dash) || starts(.plus) ? 1 : 0
            return count > sign && strspn(start + sign, Group.decimals) == count - sign || count > 1 && starts(.dash) && strspn(start + 1, Group.letters) == count - 1
        }
        /// Whether printf takes everything as text with this format. %d and a width of * calculate, %n gives a variable a value.
        var printsText: Bool {
            if holds(.dollar) { return false }
            var from = start
            while let percent = strchr(from, Int32(Sign.percent.rawValue)) {
                from = UnsafePointer(percent) + 1
                from += strspn(from, Group.widths)
                if from[0] == Sign.end.rawValue { return true }
                if strspn(from, Group.texts) == 0 { return false }
                from += 1
            }
            return true
        }

        /// A program's name without its folder.
        var name: Word {
            guard let slash = strrchr(start, Int32(Sign.slash.rawValue)) else { return self }
            let before = UnsafePointer(slash) - start + 1
            return before == count ? self : Word(start: start + before, count: count - before)
        }
        /// What follows the first = in it.
        var value: Word? { strchr(start, Int32(Sign.equals.rawValue)).map(after) }
        /// What follows the last one, when there are more.
        var lastValue: Word? {
            guard let first = strchr(start, Int32(Sign.equals.rawValue)), let last = strrchr(start, Int32(Sign.equals.rawValue)), first != last else { return nil }
            return after(last)
        }
        private func after(_ sign: UnsafeMutablePointer<CChar>) -> Word { Word(start: UnsafePointer(sign) + 1, count: count - (UnsafePointer(sign) - start) - 1) }
        /// The first byte, small.
        var first: Int {
            let first = Int(UInt8(truncatingIfNeeded: start[0]))
            return first >= 65 && first <= 90 ? first + 32 : first
        }
    }

    /// The characters that mean something here.
    private enum Sign: CChar {
        case end = 0, tab = 9, newline = 10, lineReturn = 13, space = 32, bang = 33, double = 34, hash = 35, dollar = 36, percent = 37, ampersand = 38, single = 39, open = 40, close = 41, plus = 43, dash = 45, dot = 46, slash = 47
        case semicolon = 59, less = 60, equals = 61, more = 62, at = 64, bracket = 91, escape = 92, tick = 96, brace = 123, pipe = 124, unbrace = 125, tilde = 126
        /// Any other character.
        case other = 1

        static let all: UnsafePointer<Sign> = {
            let made = UnsafeMutablePointer<Sign>.allocate(capacity: 256)
            for byte in 0..<256 { made[byte] = byte < 127 ? Sign(rawValue: CChar(byte)) ?? .other : .other }
            return UnsafePointer(made)
        }()
    }

    /// The bytes a run of characters can have, or ends with, for strspn and strcspn.
    private enum Group {
        private static let alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ", names = alphabet + "0123456789"
        private static func bytes(_ text: String, _ more: ClosedRange<Int>...) -> UnsafePointer<CChar> {
            let all = Array(text.utf8) + more.joined().map { UInt8($0) } + [0]
            let made = UnsafeMutablePointer<CChar>.allocate(capacity: all.count)
            for (place, byte) in all.enumerated() { made[place] = CChar(truncatingIfNeeded: byte) }
            return UnsafePointer(made)
        }
        static let ascii = bytes("", 1...127)
        static let control = bytes("", 1...8, 11...31, 127...127)
        static let line = bytes("\n")
        static let blanks = bytes(" ", 9...13)
        static let letters = bytes(alphabet)
        static let digits = bytes("0123456789")
        static let decimals = bytes("0123456789.")
        static let pluses = bytes("+")
        static let wordEnds = bytes(" \t\n;&|<>\\'\"`(){}$")
        static let quoteEnds = bytes("\"`\\$")
        /// What can stand between a $ and a [, with zsh's own signs and the letters beyond ASCII. Some of the signs can stand
        /// before the name.
        static let named = bytes(names + "_+=~^#*@?$!-", 128...255)
        static let nameSigns = bytes("=~^+#")
        static let identifier = bytes(names + "_")
        static let login = bytes(names + "._-+")
        static let git = bytes(names + "-:./")
        static let patterns = bytes("*?[$")
        /// $? $# $$ $!: numbers of the shell's own.
        static let kept = bytes("?#$!")
        /// The options of set, print and printf's format that do nothing else than they say.
        static let stops = bytes("euxo")
        static let prints = bytes("nlr")
        static let widths = bytes("0123456789.-+ #'")
        static let texts = bytes("sbqc%")
        /// Where the text of a command that is not plain is cut, or loses a character.
        static let textEnds = bytes(" !;&|<>\\'\"`(){},$", 1...31, 127...127)
    }

    /// The memory words live in.
    private final class WordBytes {
        private var blocks: [UnsafeMutablePointer<CChar>] = []
        deinit { for block in blocks { block.deallocate() } }

        func block(_ size: Int) -> UnsafeMutablePointer<CChar> {
            let made = UnsafeMutablePointer<CChar>.allocate(capacity: size)
            blocks.append(made)
            return made
        }

        /// The text with zeros behind it, so a look at what follows its last byte stays inside.
        func keep(_ text: String) -> Word {
            var text = text
            return text.withUTF8 { bytes in
                let made = block(bytes.count + 4)
                if let start = bytes.baseAddress { memcpy(made, start, bytes.count) }
                memset(made + bytes.count, 0, 4)
                return Word(start: UnsafePointer(made), count: bytes.count)
            }
        }

        /// The words, each cut at the blanks in it.
        func split(_ words: [Word]) -> [Word] {
            var size = 1, split: [Word] = []
            for word in words { size += word.count + 1 }
            var free = block(size)
            for word in words {
                var at = word.start
                while true {
                    at += strspn(at, Group.blanks)
                    let length = strcspn(at, Group.blanks)
                    if length == 0 { break }
                    memcpy(free, at, length); free[length] = 0
                    split.append(Word(start: UnsafePointer(free), count: length))
                    free += length + 1; at += length
                }
            }
            return split
        }
    }

    /// A few names. The first byte of a word rules most of them out.
    private struct NameSet {
        private let byFirst: [[Word]], bytes = WordBytes()

        init(_ names: String...) {
            var byFirst = [[Word]](repeating: [], count: 256)
            for name in names.map(bytes.keep) { byFirst[name.first].append(name) }
            self.byFirst = byFirst
        }

        func contains(_ word: Word) -> Bool {
            let near = byFirst[word.first]
            return !near.isEmpty && near.contains { $0.isSame(word) }
        }
        /// The same for a program's name, in capitals or not, as the Mac's file system finds it.
        func names(_ word: Word) -> Bool {
            let name = word.name, near = byFirst[name.first]
            return !near.isEmpty && near.contains { $0.count == name.count && strcasecmp($0.start, name.start) == 0 }
        }
    }

    /// Whether the shell at this word is given something to run besides a file of its own: any option, or nothing, which
    /// reads the commands from its input. Command Prompt and Windows PowerShell take plain words as a command too.
    private static func runsText(_ words: [Word], _ at: Int) -> Bool {
        guard shells.names(words[at]) else { return false }
        let shell = words[at].name.text.lowercased()
        if shell == "cmd" || shell == "powershell" || at + 1 == words.count || words[at + 1].count == 0 { return true }
        let next = words[at + 1]
        return next.isOption || next.starts(.plus) || shell == "pwsh" && next.starts(.slash)
    }

    // MARK: reading

    /// One command of a line and what stands on either side of it.
    private struct Part {
        /// next: a ; or a line break. beside: a & that lets the next command run at the same time.
        enum Joint { case next, and, or, pipe, beside }
        let words: [Word]
        let before: Joint, after: Joint
    }

    private struct Reader {
        private let text: UnsafePointer<CChar>, count: Int
        private let shell: RuleShell
        private let signs = Sign.all
        private let out: UnsafeMutablePointer<CChar>
        private var written = 0, at = 0, named = 0
        private var parts: [Part] = [], words: [Word] = []
        private var before = Part.Joint.next

        init(_ line: Word, _ shell: RuleShell, _ bytes: WordBytes) {
            text = line.start; count = line.count; self.shell = shell
            // Every word gets a zero behind it, and a program's name can get ./ in front.
            out = bytes.block(line.count + 3 * (maxParts + 2))
        }

        private func sign(_ place: Int) -> Sign { signs[Int(UInt8(truncatingIfNeeded: text[place]))] }

        /// The commands of the line, or nil when it is not plain.
        mutating func read() -> [Part]? {
            guard readable() else { return nil }
            while at < count {
                switch sign(at) {
                case .space, .tab: at += 1
                case .escape where sign(at + 1) == .newline: at += 2
                // A comment ends with its line, whatever is in it.
                case .hash: at += strcspn(text + at, Group.line)
                case .newline:
                    at += 1
                    guard end(.next, line: true) else { return nil }
                case .semicolon:
                    at += 1
                    guard end(.next) else { return nil }
                case .pipe:
                    let next = sign(at + 1)
                    at += next == .pipe || next == .ampersand ? 2 : 1
                    guard end(next == .pipe ? .or : .pipe) else { return nil }
                case .ampersand:
                    let next = sign(at + 1)
                    // zsh's &! lets the command run on by itself. In the others the ! belongs to the next word.
                    if next == .bang { return nil }
                    at += next == .ampersand ? 2 : 1
                    guard next == .more ? redirection() : end(next == .ampersand ? .and : .beside) else { return nil }
                case .less, .more:
                    guard redirection() else { return nil }
                default:
                    let from = at
                    guard let (word, bare) = nextWord(program: words.isEmpty) else { return nil }
                    if bare, word.count > 0, sign(at) == .less || sign(at) == .more, word.isAll(Group.digits) {
                        // One digit right before it is the stream it means. More of them, or a joined line between, are that
                        // in bash and a word of their own in zsh.
                        guard at == from + 1, redirection() else { return nil }
                    } else { words.append(word) }
                }
            }
            return end(.next) ? parts : nil
        }

        /// Nothing in the text makes the shell see something else than what is written.
        private func readable() -> Bool {
            guard shell == .posix, strcspn(text, Group.control) == count else { return false }
            // The control characters beyond ASCII: C2, then 80 to 9F.
            var from = text
            while let lead = strchr(from, 0xC2) {
                from = UnsafePointer(lead) + 1
                if UInt8(truncatingIfNeeded: from[0]) < 0xA0 { return false }
            }
            return true
        }

        /// Ends the current command; false when what it runs is not certain.
        private mutating func end(_ joint: Part.Joint, line: Bool = false) -> Bool {
            if words.isEmpty { if !line { before = joint }; return true } // a line may break after && and |
            guard parts.count < maxParts, CommandRules.isCertain(words, shell) else { return false }
            parts.append(Part(words: words, before: before, after: joint))
            words = []; before = joint
            return true
        }

        /// Passes over a redirection to another stream or to nowhere; false for any other.
        private mutating func redirection() -> Bool {
            let writes = sign(at) == .more
            at += 1
            if writes, sign(at) == .more { at += 1 }
            let stream = sign(at) == .ampersand
            if stream { at += 1 }
            while true {
                let next = sign(at)
                if next == .space || next == .tab { at += 1 } else if next == .escape, sign(at + 1) == .newline { at += 2 } else { break }
            }
            guard let (file, _) = nextWord(program: false) else { return false }
            if stream, file.count > 0 {
                let digits = strspn(file.start, Group.digits)
                if digits == file.count || digits == file.count - 1 && file.start[digits] == Sign.dash.rawValue { return true }
                if !writes { return false }
            }
            return strcmp(file.start, "/dev/null") == 0
        }

        private mutating func put(_ sign: Sign) { out[written] = sign.rawValue; written += 1 }
        private mutating func copy(_ length: Int) { memcpy(out + written, text + at, length); written += length; at += length }

        /// The word that starts here, without its quotes, and whether it had none; nil when it is not plain.
        private mutating func nextWord(program: Bool) -> (Word, Bool)? {
            let from = written
            var bare = true
            reading: while at < count {
                if program, written == from, namedTilde(bare) { put(.dot); put(.slash) }
                let plain = strcspn(text + at, Group.wordEnds)
                if plain > 0 { copy(plain); continue }
                switch sign(at) {
                case .escape:
                    at += 1
                    if at == count { return nil }
                    if sign(at) == .newline { at += 1 } else { bare = false; copy(1) }
                case .single:
                    at += 1; bare = false
                    guard let close = strchr(text + at, Int32(Sign.single.rawValue)) else { return nil }
                    copy(UnsafePointer(close) - (text + at)); at += 1
                case .double:
                    at += 1; bare = false
                    guard quoted() else { return nil }
                case .dollar:
                    if computes(quoted: false) { return nil }
                    copy(1)
                case .brace:
                    // Git's own @{0} and @{upstream}. Braces that make several words are not plain.
                    let last = at + 1 + strspn(text + at + 1, Group.git)
                    guard at > 0, sign(at - 1) == .at, sign(last) == .unbrace else { return nil }
                    for place in at..<last where sign(place) == .dot && sign(place + 1) == .dot { return nil }
                    copy(last + 1 - at)
                case .tick, .open, .close, .unbrace: return nil
                default: break reading
                }
            }
            put(.end)
            return (Word(start: UnsafePointer(out + from), count: written - from - 1), bare)
        }

        /// The rest of a text in double quotes; false when something in it runs, or nothing ends it.
        private mutating func quoted() -> Bool {
            while true {
                let plain = strcspn(text + at, Group.quoteEnds)
                if plain > 0 { copy(plain) }
                if at >= count { return false }
                switch sign(at) {
                case .double: at += 1; return true
                case .dollar:
                    if computes(quoted: true) { return false }
                    copy(1)
                case .escape:
                    switch sign(at + 1) {
                    case .newline: at += 2
                    case .dollar, .tick, .double, .escape: at += 1; copy(1)
                    default: copy(1)
                    }
                default: return false
                }
            }
        }

        /// Whether the $ here is more than a name: one of ( { [ or, outside of double quotes, a quote follows it, or [ follows
        /// the name, where zsh calculates (and can set a variable). A joined line could hide either. $_ is the last word of the
        /// command before, so that one could say what this one does.
        private mutating func computes(quoted: Bool) -> Bool {
            switch sign(at + 1) {
            case .open, .brace, .bracket: return true
            case .single, .double: if !quoted { return true }
            default: break
            }
            let name = at + 1 + strspn(text + at + 1, Group.nameSigns)
            if text[name] == 95, strspn(text + name, Group.identifier) == 1 { return true } // _
            // One run of names is read once, however many of them it holds: $a$a$a…
            named = max(named, at + 1)
            named += strspn(text + named, Group.named)
            return sign(named) == .bracket || sign(named) == .escape && sign(named + 1) == .newline
        }

        /// Whether a ~ starts the word but is the name of a folder there: only without quotes is it the home folder.
        private func namedTilde(_ bare: Bool) -> Bool {
            switch sign(at) {
            case .escape, .double, .single: return sign(at + 1) == .tilde
            case .tilde:
                let end = sign(at + 1 + strspn(text + at + 1, Group.login))
                return !bare || end == .escape || end == .double || end == .single
            default: return false
            }
        }
    }

    /// Whether it is certain which program these words run.
    private static func isCertain(_ words: [Word], _ shell: RuleShell) -> Bool {
        let program = words[0]
        if program.count == 0 { return false }
        if shell == .none {
            // Mason starts it with exec, which would take an option as its own.
            if program.starts(.dash) { return false }
        } else {
            if program.starts(.percent) || program.holds(anyOf: Group.patterns) || ownWords.contains(program) { return false }
            // ~- and ~1 are folders the shell was in before, ~+ the one it is in.
            if program.starts(.tilde), strspn(program.start + 1, Group.digits) > 0 || program.start[1] == Sign.dash.rawValue || program.start[1] == Sign.plus.rawValue { return false }
            // NAME=value and NAME+=value give a variable a value. In zsh a number is such a name too, and =git is the git it finds.
            let name = strspn(program.start, Group.identifier)
            if program.start[name + strspn(program.start + name, Group.pluses)] == Sign.equals.rawValue { return false }
        }
        // Behind a program that runs what follows it, any later word may be the one that runs.
        let last = wrappers.names(program) ? words.count : 1, own = ownWrappers.contains(program) ? words.count : 1
        var later = Later(words: words)
        for at in 0..<last where runsText(words, at) || at < own && (changes(words, at, &later) || calculates(words, at, &later)) { return false }
        return true
    }

    /// The last word of a kind. Each is looked for once, however many built-ins stand in front of it.
    private struct Later {
        let words: [Word]
        lazy var element = words.lastIndex { $0.holds(.bracket) } ?? 0
        lazy var numberTest = words.lastIndex(where: numberTests.contains) ?? 0
        lazy var other = words.lastIndex { !$0.isNumberOrOption } ?? 0
        lazy var otherThanNot = words.lastIndex { !$0.isNumberOrOption && strcmp($0.start, "!") != 0 } ?? 0
        lazy var naming = words.lastIndex { $0.starts(.dash) && strchr($0.start, 112) != nil } ?? 0 // p
    }

    private static func changes(_ words: [Word], _ at: Int, _ later: inout Later) -> Bool {
        let word = words[at]
        if changing.contains(word) { return true }
        if options.contains(word) { return !words[(at + 1)...].allSatisfy(onlyStopsOrShows) }
        // wait -p NAME gives a variable a value.
        return strcmp(word.start, "wait") == 0 && later.naming > at
    }

    /// The options of "set" that only stop or show: set -e, set -euo pipefail.
    private static func onlyStopsOrShows(_ word: Word) -> Bool {
        harmless.contains(word) || word.count > 1 && (word.starts(.dash) || word.starts(.plus)) && strspn(word.start + 1, Group.stops) == word.count - 1
    }

    /// Whether a built-in here works something out that is not just a number. zsh then runs the command in path[$(…)] and sets
    /// the variable in PATH=1, also from single quotes. In bash too, test -v runs the command in such an index.
    private static func calculates(_ words: [Word], _ at: Int, _ later: inout Later) -> Bool {
        let word = words[at]
        if calculating.contains(word) { return later.other > at }
        if strcmp(word.start, "test") == 0 { return later.element > at || later.numberTest > at && later.otherThanNot > at }
        if strcmp(word.start, "print") == 0 {
            // Besides these, its options read a format, give a variable a value or look at the text in another way.
            for option in words[(at + 1)...] {
                guard option.count > 1, option.starts(.dash), strcmp(option.start, "--") != 0 else { break }
                if strspn(option.start + 1, Group.prints) != option.count - 1 { return true }
            }
            return false
        }
        var format = at + 1
        guard strcmp(word.start, "printf") == 0, format < words.count else { return false }
        if strcmp(words[format].start, "--") == 0 { format += 1 } else if words[format].starts(.dash) { return true } // printf -v NAME gives a variable a value
        return format < words.count && !words[format].printsText && later.other > format
    }

    // MARK: answering

    /// A command that needs a rule, and the folder it runs in, with links followed; nil when that is not certain.
    private struct Stand { let words: [Word]; let folder: String? }

    private struct Ruled {
        let rule: ApprovalRules.Rule, words: [Word], number: Int
        let name: Word, ascii: Bool

        init(_ rule: ApprovalRules.Rule, _ words: [Word], _ number: Int) {
            self.rule = rule; self.words = words; self.number = number
            name = words[0].name; ascii = name.isAll(Group.ascii)
        }
        /// Whether this word names the rule's program, in capitals or not. The Mac takes both ways to store é for one name.
        func names(_ word: Word) -> Bool {
            let other = word.name
            return name.count == other.count && strcasecmp(name.start, other.start) == 0 || !ascii && name.text.lowercased() == other.text.lowercased()
        }
    }

    /// Rules by the first letter of their program.
    private struct RuleIndex {
        private var byFirst = [[Ruled]](repeating: [], count: 256), others: [Ruled] = []
        private(set) var isEmpty = true

        init(_ rules: [Ruled]) {
            for ruled in rules { if ruled.ascii { byFirst[ruled.name.first].append(ruled) } else { others.append(ruled) } }
            isEmpty = rules.isEmpty
        }
        /// The rules for the program this word names.
        func named(_ word: Word) -> [Ruled] {
            let near = byFirst[word.name.first]
            return near.isEmpty && others.isEmpty ? near : (near + others).filter { $0.names(word) }
        }
    }

    private final class Question {
        private let command: RuleCommand, lookups: RuleLookups, bytes = WordBytes()
        private lazy var project = lookups.real(RulePaths.trimmed(command.project))
        private var found: [[String?]: String?] = [:]

        init(_ command: RuleCommand, _ lookups: RuleLookups) { self.command = command; self.lookups = lookups }

        func answer(_ rules: [ApprovalRules.Rule], _ tool: String) -> RuleVerdict {
            let known = rules.filter { $0.tool == "*" || CommandRules.isCommandTool($0.tool) }.map { ($0, CommandRules.words($0.prefix).map(bytes.keep)) }
            // A rule without words names nothing: it can refuse everything, but it allows nothing.
            if let any = known.first(where: { $0.deny == true && $1.isEmpty }) { return RuleVerdict(answer: .deny, rule: any.0) }
            let ruled = known.enumerated().compactMap { $1.1.isEmpty ? nil : Ruled($1.0, $1.1, $0) }
            let denied = RuleIndex(ruled.filter { $0.rule.deny == true })
            let allowed = RuleIndex(ruled.filter { $0.rule.deny != true && ($0.rule.tool == "*" || Agent.offeredName($0.rule.tool) == tool) })

            let text = bytes.keep(command.words?.joined(separator: " ") ?? command.text)
            let odd = CommandRules.doubles.filter { strstr(text.start, $0.0) != nil }
            guard let parts = parts(text), odd.isEmpty || !parts.contains(where: { runsDouble($0, odd.map(\.0)) }) else {
                let letters = odd.isEmpty ? text : bytes.keep(odd.reduce(text.text) { $0.replacingOccurrences(of: $1.0, with: $1.1, options: .literal) })
                if !denied.isEmpty, let named = inText(denied, letters) { return RuleVerdict(answer: .deny, rule: named, plain: false) }
                return RuleVerdict(answer: .ask, plain: false)
            }
            if !denied.isEmpty { for part in parts { if let rule = refused(denied, part.words) { return RuleVerdict(answer: .deny, rule: rule) } } }

            var first: ApprovalRules.Rule?, offer: String?, asks = false, ends = true
            for stand in stands(parts) {
                if let ruled = allowed.named(stand.words[0]).first(where: { allows($0.words, stand) }) { first = first ?? ruled.rule; continue }
                asks = true
                // "Always allow…" ends the question only when every command that still needs a rule could get one.
                if ends { let next = self.offer(stand); offer = offer ?? next; ends = next != nil }
            }
            guard let first, !asks else { return RuleVerdict(answer: .ask, offer: ends ? offer : nil) }
            return RuleVerdict(answer: .allow, rule: first)
        }

        private func parts(_ text: Word) -> [Part]? {
            guard let given = command.words else {
                var reader = Reader(text, command.shell, bytes)
                return reader.read()
            }
            // Without a shell a ~ is a folder of that name.
            let words = given.enumerated().map { bytes.keep($0.offset == 0 && RulePaths.isHome($0.element) ? "./" + $0.element : $0.element) }
            guard !words.isEmpty, !given.contains(where: { $0.utf8.contains(0) }), CommandRules.isCertain(words, .none) else { return nil }
            return [Part(words: words, before: .next, after: .next)]
        }

        /// Whether a word that may run holds one of these letters.
        private func runsDouble(_ part: Part, _ letters: [String]) -> Bool {
            part.words[..<(CommandRules.wrappers.names(part.words[0]) ? part.words.count : 1)].contains { word in letters.contains { strstr(word.start, $0) != nil } }
        }

        // MARK: the folder

        /// The commands that need a rule. A cd to a folder that is written out and inside the project needs none; what
        /// follows it runs there.
        private func stands(_ parts: [Part]) -> [Stand] {
            var stands: [Stand] = [], left: [String?] = []
            var folder: String? = RulePaths.trimmed(command.folder), open = false
            var real = folder.map(lookups.real)
            for part in parts {
                // After a cd that can fail, only && makes sure that the rest runs in the new folder.
                if open, part.before != .and { folder = nil; real = nil; left = []; open = false }
                let verb = part.words[0]
                guard command.shell != .none, CommandRules.moving.contains(verb) else {
                    stands.append(Stand(words: part.words, folder: real))
                    // A cd behind "command" moves too.
                    if CommandRules.wrappers.names(verb), part.words[1...].contains(where: CommandRules.moving.contains) { folder = nil; real = nil }
                    continue
                }
                let back = strcmp(verb.start, "popd") == 0, pushes = strcmp(verb.start, "pushd") == 0
                let to = back ? (part.words.count == 1 ? left.popLast() ?? nil : nil) : target(part.words, folder)
                // pushd +1, pushd -n and popd +1 change what popd goes back to in ways of their own.
                if back || pushes, to == nil { left = [] } else if pushes { left.append(folder) }
                let goesOn = part.before != .pipe && (part.after == .next || part.after == .and), leads = to.map(lookups.real)
                let dropped = goesOn && leads.map { RulePaths.within(project, $0) } == true
                if !dropped { stands.append(Stand(words: part.words, folder: real)) }
                folder = goesOn && part.before != .or ? to : nil
                real = folder == nil ? nil : leads
                // Not every sh has pushd, popd and chdir.
                open = !dropped || part.before == .and || strcmp(verb.start, "cd") != 0 || !lookups.canEnter(to!)
            }
            return stands
        }

        /// The folder a cd goes to, when it is written out.
        private func target(_ words: [Word], _ folder: String?) -> String? {
            let at = words.count > 2 && strcmp(words[1].start, "--") == 0 ? 2 : 1
            guard words.count == at + 1 else { return nil }
            let word = words[at]
            guard word.count > 0, word.count < 1024, !word.starts(.dash), !word.starts(.plus), !word.starts(.tilde), !word.holds(anyOf: Group.patterns) else { return nil }
            let absolute = word.starts(.slash), pieces = RulePaths.pieces(word.text)
            // cd looks for a name in the folders of CDPATH first.
            if !absolute, pieces[0] != ".", pieces[0] != "..", lookups.isSet("CDPATH") { return nil }
            guard absolute || folder != nil else { return nil }
            // For cd, .. takes away the name before it as it is written, also when that is a link.
            var place = absolute ? [] : RulePaths.pieces(folder ?? "")
            for piece in pieces where piece != "." { if piece == ".." { _ = place.popLast() } else { place.append(piece) } }
            return "/" + place.joined(separator: "/")
        }

        /// The file a path names from this folder, in the folder that really holds it; nil when that is not certain. A ~ stays
        /// as it is written.
        private func full(_ path: String, _ folder: String?) -> String? {
            if RulePaths.isHome(path) { return path }
            let absolute = RulePaths.isAbsolute(path)
            guard path.utf8.count < 1024, absolute || folder != nil else { return nil }
            var place = absolute ? [] : RulePaths.pieces(folder ?? ""), named = false
            for piece in RulePaths.pieces(path) where piece != "." {
                // The way up from this folder is certain, from one behind a link it is not.
                if piece != ".." { place.append(piece); named = true } else if named || absolute { return nil } else { _ = place.popLast() }
            }
            guard named, let file = place.popLast() else { return nil }
            return RulePaths.trimmed(lookups.real("/" + place.joined(separator: "/")), root: "") + "/" + file
        }

        // MARK: allow

        private func allows(_ rule: [Word], _ stand: Stand) -> Bool {
            guard rule.count <= stand.words.count else { return false }
            for at in rule.indices.dropFirst() where !rule[at].isSame(stand.words[at]) { return false }
            return isSameProgram(rule[0], stand.words[0], stand.folder)
        }

        /// Whether this word runs the rule's program: the same file, or a built-in of the same name.
        private func isSameProgram(_ ruled: Word, _ given: Word, _ folder: String?) -> Bool {
            let rule = ruled.text, word = given.text, paths = (ruled.holds(.slash), given.holds(.slash))
            let meant = paths.0 ? full(rule, project) : find(rule, project), runs = paths.1 ? full(word, folder) : find(word, folder)
            // Two paths that are not certain are not the same, but two names that PATH doesn't have are a built-in.
            guard let meant, let runs else { return paths == (false, false) && meant == nil && runs == nil && ruled.isSame(given) }
            // A file in the project that stands in for a program found elsewhere is not what a rule means.
            if paths != (true, true), RulePaths.within(project, runs), find(paths.1 ? rule : word, folder, outside: true) != nil { return false }
            return isEqual(meant, runs)
        }

        private func isEqual(_ one: String, _ other: String) -> Bool {
            one.utf8.elementsEqual(other.utf8) || one.lowercased() == other.lowercased() && lookups.same(one, other)
        }

        /// The file a bare name runs in this folder, in the folder that really holds it.
        private func find(_ name: String, _ folder: String?, outside: Bool = false) -> String? {
            let key = [name, folder, outside ? "outside" : nil]
            if let known = found[key] { return known }
            let file = name.utf8.count < 256 ? lookups.onPath(name, folder: folder, outside: outside ? project : nil).map { full($0, nil) ?? $0 } : nil
            found[key] = .some(file)
            return file
        }

        // MARK: deny

        private func refused(_ rules: RuleIndex, _ words: [Word]) -> ApprovalRules.Rule? {
            if let first = named(rules, words[...]) { return first }
            // "bash build.sh" runs build.sh.
            if CommandRules.shells.names(words[0]) { return named(rules, words[1...]) }
            // A word with blanks may be a whole command: env -S "git push".
            return CommandRules.wrappers.names(words[0]) ? named(rules, bytes.split(words)[...], anywhere: true) : nil
        }

        /// How far the words of a rule were found, and whether the next word can be the value of an option.
        private struct Begun { let ruled: Ruled; var matched = 1, value = false }

        /// The rule whose words start at the first of these, or anywhere among them. Options between its words are passed over,
        /// each with a value of its own, so "git -C . push" is a git push. In zsh =git is the git it finds, and x='git push' in
        /// a text may run later as $x.
        private func named(_ rules: RuleIndex, _ words: ArraySlice<Word>, anywhere: Bool = false, text: Bool = false) -> ApprovalRules.Rule? {
            var begun: [Begun] = []
            for at in words.indices {
                let word = words[at]
                var kept = 0
                for i in begun.indices {
                    var one = begun[i]
                    if one.ruled.words[one.matched].isSame(word) {
                        one.matched += 1; one.value = false
                        if one.matched == one.ruled.words.count { return one.ruled.rule }
                    } else if word.starts(.dash) { one.value = !word.holds(.equals) } else if one.value { one.value = false } else { continue }
                    // Two that came as far go on as one.
                    if begun[..<kept].contains(where: { $0.ruled.number == one.ruled.number && $0.matched == one.matched && $0.value == one.value }) { continue }
                    begun[kept] = one; kept += 1
                }
                begun.removeLast(begun.count - kept)
                if anywhere || at == words.startIndex {
                    var begins = rules.named(word)
                    if text || word.starts(.equals), let value = word.value { begins += rules.named(value) }
                    if text, let last = word.lastValue { begins += rules.named(last) }
                    for ruled in begins { if ruled.words.count == 1 { return ruled.rule }; begun.append(Begun(ruled: ruled)) }
                } else if begun.isEmpty { return nil }
            }
            return nil
        }

        /// The rule whose words are somewhere in the text of a command that is not plain: without its quotes and the shell's
        /// escape character, cut where a new command could start.
        private func inText(_ rules: RuleIndex, _ line: Word) -> ApprovalRules.Rule? {
            let text = line.start, signs = Sign.all
            var free = bytes.block(line.count + 2), length = 0, at = 0, words: [Word] = []
            func sign(_ place: Int) -> Sign { signs[Int(UInt8(truncatingIfNeeded: text[place]))] }
            while at <= line.count {
                let plain = strcspn(text + at, Group.textEnds)
                if plain > 0 { memcpy(free + length, text + at, plain); length += plain; at += plain; continue }
                let next = sign(at + 1)
                var cuts = at == line.count
                switch sign(at) {
                case .escape: at += next == .newline ? 2 : next == .lineReturn && sign(at + 2) == .newline ? 3 : 1; continue
                case .double, .single: at += 1; continue
                case .dollar:
                    // $'git' and $"git" are quotes too.
                    if next != .double, next != .single { free[length] = text[at]; length += 1 }
                    at += 1
                    continue
                case .lineReturn where next != .newline: at += 1; continue
                case .bang, .semicolon, .pipe, .ampersand, .open, .close, .brace, .unbrace, .less, .more, .tick, .newline: cuts = true
                default: break // a blank, a control character or a comma: {git,push} is two words
                }
                at += 1
                if length > 0 {
                    free[length] = 0
                    words.append(Word(start: UnsafePointer(free), count: length))
                    free += length + 1; length = 0
                }
                guard cuts else { continue }
                if let rule = named(rules, words[...], anywhere: true, text: true) { return rule }
                words.removeAll(keepingCapacity: true)
            }
            return nil
        }

        // MARK: Always allow…

        /// What "Always allow…" would save for this command: the program and its first argument, when that is not an option.
        /// A program that runs another keeps all its words, and gets a rule only when they name the other one.
        private func offer(_ stand: Stand) -> String? {
            let given = stand.words, longest = 3 * CommandRules.maxRule // in bytes
            guard given[0].count <= longest, let program = shown(given[0], stand.folder) else { return nil }
            let wraps = CommandRules.wrappers.names(given[0])
            var words = [program]
            if wraps {
                guard given.count <= CommandRules.maxRule, given.allSatisfy({ $0.count <= longest }),
                      given[1...].contains(where: { $0.count > 0 && !$0.isOption && strspn($0.start, Group.digits) == 0 && !$0.holds(.equals) }) else { return nil }
                words += given[1...].map(\.text)
            } else if given.count > 1, given[1].count > 0, given[1].count <= longest, !given[1].isOption { words.append(given[1].text) }
            while true {
                let rule = words.map(Question.quoted).joined(separator: " ")
                if CommandRules.problem(rule) == nil, allows(CommandRules.words(rule).map(bytes.keep), stand) { return rule }
                if wraps || words.count == 1 { return nil }
                words.remove(at: 1)
            }
        }

        private static func quoted(_ word: String) -> String {
            guard word.isEmpty || word.unicodeScalars.contains(where: { $0.properties.isWhitespace || "\"';|&<>`".unicodeScalars.contains($0) }) else { return word }
            return word.utf8.contains(UInt8(ascii: "\"")) ? "'" + word + "'" : "\"" + word + "\""
        }

        /// A program as a rule names it: the bare name when that runs the same file, else its path in the project.
        private func shown(_ word: Word, _ folder: String?) -> String? {
            let path = word.holds(.slash), text = word.text
            guard let file = path ? full(text, folder) : find(text, folder) else { return path ? nil : text } // a built-in, or a program that is not there
            let bare = RulePaths.name(file)
            if isSameProgram(bytes.keep(bare), word, folder) { return bare }
            if path, RulePaths.isHome(text) || RulePaths.isAbsolute(text) || folder == project { return text }
            return RulePaths.within(project, file) ? "./" + RulePaths.pieces(file).dropFirst(RulePaths.pieces(project).count).joined(separator: "/") : file
        }
    }
}
