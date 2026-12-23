import Foundation

/// What a tool hands back to the model is sized to the model's window (small-model-harness.md §2): about a tenth of the
/// window in characters, between 4,000 and 30,000, with a 32K window when none is declared. The activity and the user
/// interface keep the full text; only what the model reads is cut. The same sizes and words as Windows and Linux.
public enum ResultBudget {
    /// The window assumed when the model declares none.
    public static let unknownWindow = 32 * 1024
    public static let smallest = 4_000
    public static let largest = 30_000

    /// tokens × 4 characters × 0.1, kept within 4,000–30,000. A 32K window gives about 13,000.
    public static func characters(window: Int?) -> Int {
        let tokens = (window ?? 0) > 0 ? window! : unknownWindow
        return min(largest, max(smallest, tokens * 4 / 10))
    }

    /// The text whole when it fits; otherwise its first two thirds and last third of the cap, with one line between
    /// them saying how much of the middle was left out and how to get it.
    public static func fit(_ text: String, limit: Int, more: String) -> String {
        let characters = Array(text)
        guard characters.count > limit else { return text }
        let head = limit * 2 / 3, tail = limit - head
        // Cut at line breaks when one is near, so a line is not split in the middle.
        var headEnd = head
        if let line = characters[0...head].lastIndex(of: "\n"), line >= head / 2 { headEnd = line }
        var tailStart = characters.count - tail
        if let line = characters[tailStart...].firstIndex(of: "\n"), line <= characters.count - tail / 2 { tailStart = line }
        let omitted = tailStart - headEnd
        return String(characters[..<headEnd]) + "\n\n[" + grouped(omitted) + " characters left out of the middle to fit the model's context. " + more + "]\n\n"
            + String(characters[tailStart...])
    }

    /// How to get what was left out, in the tool's own terms.
    public static func more(_ tool: String) -> String {
        switch tool {
        case "run_command", "run_shell", "run_workflow", "poll_job", "terminal_status":
            return "Run a narrower command (filter the output, or write it to a file and read part of it) to see more."
        case "read_file", "open_file", "read_lines":
            return "Read a smaller range with offset and limit to see the rest."
        case "web_fetch":
            return "Call web_fetch again with an offset to read further."
        case "search_text", "search_files", "search_next", "list_files":
            return "Narrow the search or the folder to see the rest."
        default:
            return "Ask for a smaller part to see the rest."
        }
    }

    /// The text a tool call hands the model, sized to the window, and to `room` when that is less: what a chat's context
    /// still holds after the other results for this answer.
    public static func forModel(_ text: String, tool: String, window: Int?, room: Int = .max) -> String {
        fit(text, limit: min(room, characters(window: window)), more: more(tool))
    }

    /// 12345 → "12,345".
    static func grouped(_ count: Int) -> String {
        let digits = Array(String(count))
        var out = ""
        for (index, digit) in digits.enumerated() {
            if index > 0, (digits.count - index) % 3 == 0 { out.append(",") }
            out.append(digit)
        }
        return out
    }
}
