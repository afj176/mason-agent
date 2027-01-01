import Foundation
import MasonCore
#if canImport(Darwin)
import Darwin
#else
import Glibc
#endif

/// Styled terminal output with one transient status line, and single-key input for approvals and stopping a run.
/// Falls back to plain text when output is not a terminal or NO_COLOR is set.
enum Term {
    static let styled = isatty(1) != 0 && (ProcessInfo.processInfo.environment["NO_COLOR"] ?? "").isEmpty
    static let interactive = isatty(0) != 0 && isatty(1) != 0
    private static let lock = NSLock()
    private static var saved: termios?

    /// Stands in Mason's own colours for the escape character until they are printed (`shown`).
    static let mark = String(Visible.mark)
    static let reset = mark + "[0m", bold = mark + "[1m", dim = mark + "[2m"
    static let green = mark + "[38;2;120;200;140m", red = mark + "[38;2;240;120;120m"
    static let yellow = mark + "[38;2;230;190;110m", cyan = mark + "[38;2;130;190;220m"

    /// The theme family chosen in Mason Agent's Settings or with `mason theme` (appearance.json), used for the accent colour.
    private(set) static var theme = ThemeFamilies.saved()
    /// Mason's accent, from the theme family.
    private(set) static var accent = accentStyle(theme)
    /// The highlighted row or cell: the family's accent as the background.
    private(set) static var selected = selectedStyle(theme)

    /// A light terminal background gets the family's light-mode accent. COLORFGBG ("15;0") is the only widely set hint;
    /// without it the terminal is taken to be dark, as most are.
    static var lightBackground: Bool {
        guard let colors = ProcessInfo.processInfo.environment["COLORFGBG"], let last = colors.split(separator: ";").last, let background = Int(last) else { return false }
        return background == 7 || background == 15
    }
    static func rgb(_ color: UInt32) -> String {
        let c = ThemeFamilies.channels(color)
        return "\(c.red);\(c.green);\(c.blue)"
    }
    private static func accentStyle(_ family: ThemeFamily) -> String { colour(family.tokens(dark: !lightBackground).accent) }
    private static func selectedStyle(_ family: ThemeFamily) -> String {
        let tokens = family.tokens(dark: !lightBackground)
        return "\(mark)[48;2;\(rgb(tokens.accent))m" + colour(tokens.onAccent) + bold
    }
    static func colour(_ value: UInt32) -> String { "\(mark)[38;2;\(rgb(value))m" }
    static func useTheme(_ family: ThemeFamily) {
        theme = family
        accent = accentStyle(family)
        selected = selectedStyle(family)
    }

    /// The app icon drawn with upper half blocks (two pixel rows per line) in 24-bit colour, one string per line.
    /// Empty when colour is off or the terminal is narrower than 80 columns.
    static func picture() -> [String] {
        guard styled, width >= 80 else { return [] }
        let rows = PixelBear.pixels.map { Array($0) }
        func cell(_ row: [Character], _ x: Int) -> String { String(row[(x * 6)..<(x * 6 + 6)]) }
        func color(_ hex: String) -> String {
            let value = UInt32(hex, radix: 16) ?? 0
            return rgb(value)
        }
        var lines: [String] = []
        for row in 0..<(PixelBear.size / 2) {
            let top = rows[row * 2], bottom = rows[row * 2 + 1]
            var line = ""
            for x in 0..<PixelBear.size {
                let upper = cell(top, x), lower = cell(bottom, x)
                if upper == "......" && lower == "......" { line += reset + " " }
                else if lower == "......" { line += reset + "\(mark)[38;2;\(color(upper))m▀" }
                else if upper == "......" { line += reset + "\(mark)[38;2;\(color(lower))m▄" }
                else { line += "\(mark)[38;2;\(color(upper))m\(mark)[48;2;\(color(lower))m▀" }
            }
            lines.append(line + reset)
        }
        return lines
    }

    static func paint(_ style: String, _ text: String) -> String { styled && !text.isEmpty ? style + text + reset : text }

    /// What all text goes through on its way out: Mason's colours, and nothing else a terminal acts on
    /// (docs/design/review-fixes.md §22). The moves of the cursor are added after it.
    private static func shown(_ text: String) -> String { Visible.print(text) }

    static var width: Int {
        var size = winsize()
        return ioctl(1, UInt(TIOCGWINSZ), &size) == 0 && size.ws_col > 0 ? min(max(Int(size.ws_col), 40), 200) : 100
    }
    /// A line that fits the width, also with its control characters shown as signs.
    static func clip(_ text: String, _ width: Int) -> String {
        let text = Visible.text(text)
        return width < 2 || text.count <= width ? text : String(text.prefix(width - 1)) + "…"
    }

    /// Nobody can read what mason says once a write fails: it ends, as other programs do in `mason … | head`.
    private static func put(_ text: String) {
        do { try FileHandle.standardOutput.write(contentsOf: Data(text.utf8)) } catch { BrokenPipe.end() }
    }
    /// One line on standard error, for a command that could not be done.
    static func complain(_ text: String) { try? FileHandle.standardError.write(contentsOf: Data((Visible.text(text) + "\n").utf8)) }
    // In raw mode the terminal no longer turns "\n" into a new line at column one, so lines end with "\r\n".
    private static var newline: String { saved == nil ? "\n" : "\r\n" }

    /// The live area under the output: rows still running and the one status line, redrawn in place
    /// (docs/design/live-runs.md, "`mason`"). Each line is already styled and fits the width.
    private static var live: [String] = []
    /// How many lines of the live area are on screen now.
    private static var liveShown = 0
    private static let syncOn = ESC + "[?2026h", syncOff = ESC + "[?2026l"
    private static var ESC: String { String(UnicodeScalar(27)) }

    /// Moves to the start of the live area and erases it.
    private static func eraseLive() -> String {
        guard liveShown > 0 else { return "" }
        let up = liveShown > 1 ? ESC + "[" + String(liveShown - 1) + "A" : ""
        liveShown = 0
        return up + "\r" + ESC + "[J"
    }

    /// One redraw as one write: the lines that join the output, then the live area again, wrapped in synchronized
    /// output so the terminal never shows it half drawn. Nothing is written when nothing changed.
    static func frame(print lines: [String], live next: [String]? = nil) {
        lock.lock(); defer { lock.unlock() }
        let area = tty ? (next ?? live) : []
        guard !lines.isEmpty || area != live || liveShown != area.count else { return }
        let drawn = tty && (liveShown > 0 || !area.isEmpty)
        var out = drawn ? syncOn + eraseLive() : ""
        for text in lines { out += shown(text).replacingOccurrences(of: "\n", with: newline) + newline }
        live = area
        if drawn {
            out += area.map(shown).joined(separator: newline)
            liveShown = area.count
            out += syncOff
        }
        put(out)
    }

    /// Writes a complete line above the live area.
    static func line(_ text: String = "") { frame(print: [text]) }

    /// Writes text without a newline and clears the live area; used for prompts.
    static func write(_ text: String) {
        lock.lock(); defer { lock.unlock() }
        let cleared = liveShown > 0 ? syncOn + eraseLive() + syncOff : ""
        live = []
        put(cleared + shown(text))
    }

    /// Replaces the live area with one status line, under the lines `above`; an empty value removes it all. Ignored when
    /// output is not a terminal.
    static func setStatus(_ text: String, above: [String] = []) {
        let next = clip(text.replacingOccurrences(of: "\n", with: " "), width - 1)
        frame(print: [], live: next.isEmpty ? [] : above + [paint(dim, next)])
    }

    /// Hides the cursor while a run draws its live area, and shows it again.
    static func cursor(_ visible: Bool) {
        guard tty else { return }
        lock.lock(); defer { lock.unlock() }
        put(ESC + (visible ? "[?25h" : "[?25l"))
    }

    /// Raw mode delivers each key as it is pressed, without echo, and Ctrl+C as a key instead of a signal.
    static func raw(_ on: Bool) {
        // Leaving a run shows the cursor again, whatever the input is.
        if !on { cursor(true) }
        guard isatty(0) != 0 else { return }
        if on {
            guard saved == nil else { return }
            var current = termios()
            guard tcgetattr(0, &current) == 0 else { return }
            saved = current
            current.c_lflag &= ~tcflag_t(ECHO | ICANON | ISIG)
            withUnsafeMutablePointer(to: &current.c_cc) { pointer in
                pointer.withMemoryRebound(to: cc_t.self, capacity: Int(NCCS)) { cc in cc[Int(VMIN)] = 0; cc[Int(VTIME)] = 1 }
            }
            tcsetattr(0, TCSANOW, &current)
        } else if var previous = saved {
            tcsetattr(0, TCSANOW, &previous)
            saved = nil
            lock.lock(); defer { lock.unlock() }
            if pastesMarked { pastesMarked = false; put(ESC + "[?2004l") }
        }
    }
    private static var pastesMarked = false
    /// Has the terminal put marks around a pasted text until raw mode ends.
    static func markPastes() {
        lock.lock(); defer { lock.unlock() }
        guard tty, saved != nil, !pastesMarked else { return }
        pastesMarked = true
        put(ESC + "[?2004h")
    }
    /// One line typed without showing it on screen, for an API key. Echo comes back on afterwards, whatever happens.
    static func readHidden() -> String? {
        guard isatty(0) != 0 else { return readLine() }
        var previous = termios()
        guard tcgetattr(0, &previous) == 0 else { return readLine() }
        var quiet = previous
        quiet.c_lflag &= ~tcflag_t(ECHO)
        quiet.c_lflag |= tcflag_t(ECHONL)
        tcsetattr(0, TCSANOW, &quiet)
        defer { tcsetattr(0, TCSANOW, &previous) }
        return readLine()
    }
    /// One key in raw mode, or nil after a tenth of a second with none.
    static func key() -> UInt8? {
        var byte: UInt8 = 0
        return read(0, &byte, 1) == 1 ? byte : nil
    }
    static func drainKeys() { while key() != nil {} }

    /// True when output goes to a terminal, so lines can be redrawn in place (with or without colour).
    static let tty = isatty(1) != 0
    /// Terminal rows; 24 when it does not say.
    static var height: Int {
        var size = winsize()
        return ioctl(1, UInt(TIOCGWINSZ), &size) == 0 && size.ws_row > 0 ? Int(size.ws_row) : 24
    }

    // MARK: the whole window

    private static var full = false
    static var fullScreen: Bool { lock.lock(); defer { lock.unlock() }; return full }
    /// The window as it is, without the limits lines are printed with.
    static var window: (width: Int, height: Int) {
        var size = winsize()
        return ioctl(1, UInt(TIOCGWINSZ), &size) == 0 && size.ws_col > 0 && size.ws_row > 0 ? (Int(size.ws_col), Int(size.ws_row)) : (80, 24)
    }
    /// Takes the whole window in raw mode with the cursor hidden.
    static func enterFullScreen() {
        guard tty else { return }
        raw(true)
        lock.lock(); defer { lock.unlock() }
        guard !full else { return }
        full = true
        atexit { Term.restore() }
        put(ESC + "[?1049h" + ESC + "[?25l" + ESC + "[2J")
    }
    /// Gives the window back with what was on it, the cursor and the way keys are read. Safe to call at any time and twice.
    static func restore() {
        lock.lock()
        if full { full = false; put(ESC + "[?1049l") }
        lock.unlock()
        raw(false)
    }
    /// Draws the whole window from its first line, in one write and without scrolling. Nothing once it was given back.
    static func screen(_ lines: [String]) {
        lock.lock(); defer { lock.unlock() }
        guard full else { return }
        put(syncOn + ESC + "[H" + lines.map { shown($0) + ESC + "[K" }.joined(separator: "\r\n") + ESC + "[J" + syncOff)
    }
    /// What was typed within a tenth of a second in raw mode; nil when the terminal is gone.
    static func typed() -> [UInt8]? {
        var bytes = [UInt8](repeating: 0, count: 1024)
        let count = read(0, &bytes, bytes.count)
        if count < 0 { return errno == EINTR || errno == EAGAIN ? [] : nil }
        return Array(bytes.prefix(count))
    }

    enum Key: Equatable { case up, down, left, right, enter, escape, interrupt, character(Character), other }
    /// Waits for one key in raw mode and names it; arrows arrive as escape sequences.
    static func readKey() -> Key {
        while true {
            guard let byte = key() else { continue }
            switch byte {
            case 27:
                guard let next = key() else { return .escape }
                guard next == 91 || next == 79, let final = key() else { drainKeys(); return .escape }
                switch final {
                case 65: return .up
                case 66: return .down
                case 67: return .right
                case 68: return .left
                default: drainKeys(); return .other
                }
            case 13, 10: return .enter
            case 3: return .interrupt
            case 32..<127: return .character(Character(UnicodeScalar(byte)))
            default: drainKeys(); return .other
            }
        }
    }

    /// Writes text where the cursor is, for output that is not a terminal.
    static func emit(_ text: String) { draw(shown(text)) }
    /// Writes what moves the cursor itself.
    private static func draw(_ text: String) {
        lock.lock(); defer { lock.unlock() }
        put(text)
    }
    /// Replaces the line the cursor is on, without ending it.
    static func redrawLine(_ text: String) { draw("\r\u{1B}[2K" + shown(text)) }
    /// Replaces the line the cursor is on and ends it.
    static func finishLine(_ text: String) { draw("\r\u{1B}[2K" + shown(text) + newline) }
    /// Replaces the `previous` rows that end where the cursor is, and leaves the cursor behind the last one.
    static func redrawRows(_ rows: [String], previous: Int) {
        draw(syncOn + (previous > 1 ? "\u{1B}[\(previous - 1)A" : "") + "\r\u{1B}[J" + rows.map(shown).joined(separator: "\r\n") + syncOff)
    }
    /// The columns a text takes, without its colours.
    static func columns(_ text: String) -> Int { DiscoverText.columns(text) }
    /// Replaces the `previous` lines just written with `lines`, cursor ending below them.
    static func redraw(_ lines: [String], previous: Int) {
        var text = previous > 0 ? "\u{1B}[\(previous)A\r\u{1B}[J" : ""
        for line in lines { text += shown(line) + newline }
        draw(text)
    }
    /// Rewrites one line `up` lines above the cursor and returns to where the cursor was.
    static func rewrite(up: Int, _ text: String) {
        guard up > 0 else { return }
        draw("\u{1B}[\(up)A\r\u{1B}[2K" + shown(text) + "\r\u{1B}[\(up)B")
    }
    /// Words wrapped to a width, for text printed under a picker that is redrawn by line count.
    static func wrap(_ text: String, _ width: Int) -> [String] {
        var lines: [String] = [], current = ""
        for word in text.split(separator: " ") {
            if !current.isEmpty, current.count + 1 + word.count > width { lines.append(current); current = "" }
            current += (current.isEmpty ? "" : " ") + word
        }
        if !current.isEmpty { lines.append(current) }
        return lines
    }

    /// Markdown for a terminal: fenced code, headings, bullets, bold and inline code. Other syntax is left as written.
    static func markdown(_ text: String) -> [String] {
        var code = false
        return Visible.text(text).replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n", omittingEmptySubsequences: false).map { raw in
            let line = String(raw)
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("```") {
                code.toggle()
                return paint(dim, code ? "  ┌─ " + trimmed.dropFirst(3) : "  └─")
            }
            if code { return paint(dim, "  │ ") + paint(cyan, line) }
            if trimmed.hasPrefix("#") { return paint(bold + accent, trimmed.drop { $0 == "#" }.trimmingCharacters(in: .whitespaces)) }
            // Nested items keep their indentation, two columns a level, so the nesting reads as it was written.
            let spaces = line.replacingOccurrences(of: "\t", with: "    ").prefix { $0 == " " }.count
            let indent = String(repeating: " ", count: spaces)
            if let (marker, rest) = ProseLine.listMarker(trimmed) {
                let shown = marker == "•" ? ((spaces / 2) % 2 == 0 ? "•" : "◦") : marker
                return indent + paint(accent, shown) + " " + inline(rest)
            }
            if trimmed.hasPrefix("> ") { return indent + paint(dim, "│ ") + inline(String(trimmed.dropFirst(2))) }
            return indent + inline(trimmed)
        }
    }
    static func inline(_ text: String) -> String {
        guard styled else { return text }
        var result = "", rest = Substring(text)
        while let start = rest.firstIndex(where: { $0 == "`" || $0 == "*" }) {
            result += rest[..<start]
            let after = rest[rest.index(after: start)...]
            if rest[start] == "`", let end = after.firstIndex(of: "`") {
                result += cyan + after[..<end] + reset; rest = after[after.index(after: end)...]
            } else if rest[start...].hasPrefix("**"), let end = after.dropFirst().range(of: "**") {
                result += bold + after.dropFirst()[..<end.lowerBound] + reset; rest = after[end.upperBound...]
            } else {
                result.append(rest[start]); rest = after
            }
        }
        return result + rest
    }
}

extension Term {
    /// A reply for the terminal (docs/design/rich-replies.md §8): tables as aligned columns (box rules only on a
    /// terminal), code with colours, and a chart or diagram as one line naming the SVG it was saved to, with its source
    /// when the output is piped. Lines come without the two-column indent.
    static func reply(_ text: String, root: URL) -> [String] {
        var lines: [String] = []
        for block in MarkdownBlocks.split(text, final: true) {
            let shown = block.shown
            switch block.kind {
            case .table:
                if case .table(let table) = shown {
                    // On a terminal: markers become bold and long cells wrap to the width (less the two-column indent).
                    lines += ReplyPrint.table(table, tty: tty, width: tty ? width - 2 : nil, bold: { paint(bold, $0) })
                } else { lines += markdown(block.text) }
            case .code:
                if let saved = ReplyPrint.save(block, in: root) {
                    lines.append(paint(accent, saved))
                    if !tty { lines += ["```" + block.language] + block.text.components(separatedBy: "\n") + ["```"] }
                } else {
                    lines.append(paint(dim, "┌─ " + CodeHeader.parse(info: block.language).label))
                    for line in block.text.components(separatedBy: "\n") { lines.append(paint(dim, "│ ") + coloured(line, block.fenceLanguage)) }
                    lines.append(paint(dim, "└─"))
                }
            case .prose:
                for line in block.text.components(separatedBy: "\n") {
                    if let picture = ReplyPicture.only(line) { lines.append(paint(accent, ReplyPrint.picture(picture))) }
                    else { lines += markdown(line) }
                }
            }
            if shown == .notDrawn { lines.append(paint(dim, block.undrawn)) }
            lines.append("")
        }
        if lines.last == "" { lines.removeLast() }
        return lines
    }

    /// A line of code with colours by language on a terminal; as written otherwise.
    static func coloured(_ line: String, _ language: String) -> String {
        guard styled else { return line }
        return Syntax.tokens(line, language: language).map { token in
            switch token.kind {
            case .keyword: return paint(accent, token.text)
            case .string: return paint(green, token.text)
            case .number: return paint(yellow, token.text)
            case .comment: return paint(dim, token.text)
            case .plain: return paint(cyan, token.text)
            }
        }.joined()
    }
}
