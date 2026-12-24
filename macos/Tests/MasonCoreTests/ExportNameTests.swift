import XCTest
@testable import MasonCore

/// /export FILE [sanitized]: "sanitized" is the last or the first word, and all the rest is the file's name. Taken apart at
/// its spaces, "/export My session sanitized" would save the whole session, secrets and all, as "My".
final class ExportNameTests: XCTestCase {
    func testTheLastOrFirstWordSaysSanitizedAndTheRestIsTheName() {
        for (typed, name, sanitized) in [
            ("a.json", "a.json", false), ("a.json sanitized", "a.json", true), ("  a.json   Sanitized ", "a.json", true),
            ("My session.json", "My session.json", false), ("My session.json sanitized", "My session.json", true), ("~/My notes/a b\tsanitized", "~/My notes/a b", true),
            ("sanitized copy.json", "copy.json", true), (" Sanitized  My session.json", "My session.json", true),
            ("my sanitized copy.json", "my sanitized copy.json", false), ("not-sanitized", "not-sanitized", false), ("sanitized sanitized", "sanitized", true),
        ] {
            let said = SessionTransfer.exportWords(typed)
            XCTAssertEqual(said?.name, name, typed); XCTAssertEqual(said?.sanitized, sanitized, typed)
        }
        for typed in ["", "  ", "sanitized", " SANITIZED "] { XCTAssertNil(SessionTransfer.exportWords(typed), typed + ": no file is named") }
    }
}
