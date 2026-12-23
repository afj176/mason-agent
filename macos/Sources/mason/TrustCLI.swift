import Foundation
import MasonCore

// docs/design/review-fixes.md §4: mason asks once whether it may work in a folder. A pipe and `mason exec` have nobody to
// ask: the run goes on without the parts of the project that act by themselves, and says so.
extension CLI {
    /// Whether mason goes on in this folder. Nothing of the folder was read yet, and nothing changes when the user leaves.
    /// `yes` is --trust: the user's answer, given beforehand.
    static func enter(_ folder: String, home: URL, yes: Bool = false) -> Bool {
        if Trust.trusted(folder, home: home) { return true }
        if !yes, !Term.interactive { return true }
        // A background run's copy is trusted with its project, so the project is what the user is asked about.
        let asked = Trust.projectOf(folder, home: home)
        if !yes, !askTrust(asked) { return false }
        if let note = Trust.trust(asked, home: home) { Term.line(Term.paint(Term.yellow, "  " + note)) }
        return true
    }

    private static func askTrust(_ folder: String) -> Bool {
        let bar = Term.paint(Term.yellow, "  ▌ "), room = max(20, Term.width - 6)
        Term.line()
        Term.line(bar + Term.paint(Term.bold, Trust.title))
        var rest = Substring(Visible.line(folder))
        repeat { Term.line(bar + rest.prefix(room)); rest = rest.dropFirst(room) } while !rest.isEmpty
        for line in Term.wrap(Trust.text, room) { Term.line(bar + Term.paint(Term.dim, line)) }
        Term.write("  " + Term.paint(Term.accent, "1") + " " + Trust.accept + "   " + Term.paint(Term.accent, "2") + " " + Trust.leave + "  › ")
        Term.raw(true)
        defer { Term.raw(false) }
        Term.drainKeys()
        while true {
            guard let key = Term.key() else { continue }
            if key == UInt8(ascii: "1") { Term.line(Trust.accept); return true }
            if key == UInt8(ascii: "2") || key == 3 || (key == 27 && Term.wasEscapeAlone()) { Term.line(Trust.leave); return false }
        }
    }

    private static let saidLeftOut = Box(false)
    /// What a run left out of a folder that isn't trusted, once, on stderr: apart from the answer a script reads.
    static func sayLeftOut() {
        guard !saidLeftOut.value else { return }
        saidLeftOut.value = true
        Term.complain(Trust.leftOut)
    }
}
