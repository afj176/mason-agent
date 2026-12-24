import XCTest
import Foundation
@testable import MasonCore

/// A sanitized export keeps its promise (docs/design/review-fixes.md §12): shared/tests/sanitized-export.json says what
/// must be gone and what must stay, the same on every platform.
final class SanitizedExportTests: XCTestCase {
    private struct Shared: Decodable {
        struct Case: Decodable { var text: String; var hides: [String]; var keeps: [String] }
        var cases: [Case]
        var exact: [String: [[String]]]
    }
    private let value = "q7Rt2Vx9Lm4Zp8Kd1Wn6"
    /// Put together here so that nobody's scanner takes it for a real one.
    private let webToken = ["eyJhbGciOiJIUzI1NiJ9", "eyJzdWIiOiIxMjM0NTY3ODkwIn0", "dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U"].joined(separator: ".")

    private func shared() throws -> Shared {
        var root = URL(fileURLWithPath: #filePath)
        while root.path != "/", !FileManager.default.fileExists(atPath: root.appendingPathComponent("shared/tests/sanitized-export.json").path) { root.deleteLastPathComponent() }
        return try JSONDecoder().decode(Shared.self, from: Data(contentsOf: root.appendingPathComponent("shared/tests/sanitized-export.json")))
    }

    private func exported(_ session: Session) throws -> String { String(decoding: try SessionTransfer.export(session, sanitize: true), as: UTF8.self) }
    /// The session a file holds, read back.
    private func copy(_ session: Session) throws -> Session {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return try decoder.decode(SessionTransfer.Exported.self, from: SessionTransfer.export(session, sanitize: true)).session
    }

    func testTheSharedCases() throws {
        for item in try shared().cases {
            // As it is, as a message, and as what a command printed.
            var session = Session(workspace: "/Users/ana/projects/shop")
            session.messages = [ChatMessage(role: "user", content: item.text), ChatMessage(role: "tool", content: "exit 0\n" + item.text, toolCallId: "1")]
            session.activities = [Activity(tool: "run_command", subject: "env", state: .completed, result: "exit 0\n" + item.text)]
            let made = try copy(session)
            for text in [Secrets.hide(item.text)] + made.messages.map(\.content) + made.activities.map(\.result) {
                for secret in item.hides { XCTAssertFalse(text.contains(secret), item.text + " → " + text) }
                for kept in item.keeps { XCTAssertTrue(text.contains(kept), item.text + " → " + text) }
            }
            let file = try exported(session)
            for secret in item.hides { XCTAssertFalse(file.contains(secret), item.text) }
        }
    }

    func testTheSharedTextsComeOutExactlyAsWritten() throws {
        for (group, items) in try shared().exact {
            for item in items { XCTAssertEqual(Secrets.hide(item[0]), item[item.count - 1], group) }
        }
    }

    private func hidden(_ text: String, _ expected: String, line: UInt = #line) { XCTAssertEqual(Secrets.hide(text), expected, line: line) }
    private func kept(_ text: String, line: UInt = #line) { XCTAssertEqual(Secrets.hide(text), text, line: line) }

    func testOnlyTheValueIsHidden() throws {
        let h = Secrets.hidden
        hidden(#"{"password":"ends in a backslash\\","user":"ana"}"#, #"{"password":"\#(h)","user":"ana"}"#)
        hidden(#"{"password":"has a \" in it","user":"ana"}"#, #"{"password":"\#(h)","user":"ana"}"#)
        hidden(#"{"token": 12345678, "next": 1}"#, #"{"token": "\#(h)", "next": 1}"#)
        hidden("db.password=q7R x9L\nport=5432", "db.password=\(h) x9L\nport=5432")
        hidden("password: correct horse battery\nuser: ana", "password: \(h)\nuser: ana")
        hidden("  - password = correct horse battery  \n", "  - password = \(h)  \n")
        hidden("DB_PASSWORD=\nDB_HOST=localhost", "DB_PASSWORD=\nDB_HOST=localhost")
        hidden("Server=localhost;User Id=ana;Password=\(value);Database=shop", "Server=localhost;User Id=ana;Password=\(h);Database=shop")
        hidden("https://api.example.com/v1?api_key=\(value)&page=2", "https://api.example.com/v1?api_key=\(h)&page=2")
        hidden("curl -H 'Authorization: Basic YW5hOnNlY3JldA==' -H \"X-Auth-Token: \(value)\" https://example.com/v1", "curl -H 'Authorization: \(h)' -H \"X-Auth-Token: \(h)\" https://example.com/v1")
        hidden("curl -H 'Cookie: session=\(value); theme=dark' https://example.com", "curl -H 'Cookie: \(h)' https://example.com")
        hidden("curl -u ana:hunter2 https://example.com", "curl -u ana:\(h) https://example.com")
        hidden("> Authorization: Bearer \(value)\n> Host: example.com", "> Authorization: \(h)\n> Host: example.com")
        hidden("headers.set(\"x-api-key\", \"\(value)\");", "headers.set(\"x-api-key\", \"\(h)\");")
        hidden("os.environ[\"API_KEY\"] = '\(value)'", "os.environ[\"API_KEY\"] = '\(h)'")
        hidden("deploy --token \(value) --region eu", "deploy --token \(h) --region eu")
        hidden("[\"--password\", \"\(value)\", \"--user\", \"ana\"]", "[\"--password\", \"\(h)\", \"--user\", \"ana\"]")
        hidden("<password>\(value)</password>", "<password>\(h)</password>")
        hidden("token = b'\(value)'", "token = b'\(h)'")
        hidden("fetch(u, {headers: {A: `Bearer \(value)`}})", "fetch(u, {headers: {A: `Bearer \(h)`}})")
        hidden("STRIPE_KEY=rk_live_\(value)", "STRIPE_KEY=\(h)")
        hidden("sk-abcdefghijklmnopqrstu and hf_abcdefghijklmnopqrstuv", "\(h) and \(h)")
        hidden("-----BEGIN RSA PRIVATE KEY-----\nMIIEow+/=\nabc\n-----END RSA PRIVATE KEY-----\nnext", "-----BEGIN RSA PRIVATE KEY-----\(h)-----END RSA PRIVATE KEY-----\nnext")
        hidden("key: \"-----BEGIN PRIVATE KEY-----\\nMIIEow\\nab", "key: \"-----BEGIN PRIVATE KEY-----\(h)")
        hidden("mysql://root:pa$s@db:3306/shop https://example.com:8443/a@b", "mysql://root:\(h)@db:3306/shop https://example.com:8443/a@b")
        // Only spaces between the name and the value.
        hidden("setx API_TOKEN \"\(value)\" /M", "setx API_TOKEN \"\(h)\" /M")
        hidden("aws configure set aws_secret_access_key wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY --profile ana", "aws configure set aws_secret_access_key \(h) --profile ana")
        hidden("setx DB_PASS hunter2-Zebra91&& run", "setx DB_PASS \(h)&& run")
        hidden("the token 3f786850e387550fdab836ed7e6dc881de23001b.", "the token \(h).")
        // A web token and a Google key inside other text; the parts keep no secret from their neighbours.
        hidden("?jwt=" + webToken + "&page=2", "?jwt=\(h)&page=2")
        hidden("[AI" + "zaSyA1234567890abcdefghijklmnopqrstuv]", "[\(h)]")
        // YAML blocks: with a tag, a comment and marks of their own, as a diff shows them, at the end, and inside JSON.
        hidden("a:\n  secret: !!binary |2-  # the old one\n      one two\n\n     three\n  next: 1", "a:\n  secret: !!binary |2-  # the old one\n      \(h)\n  next: 1")
        hidden("   password: >\n-    old one\n+    new one\n   user: ana", "   password: >\n-    \(h)\n   user: ana")
        hidden("password: |\r\n  one\r\n  two\r\nuser: ana\r\n", "password: |\r\n  \(h)\r\nuser: ana\r\n")
        hidden("password: |\n  one\n  two", "password: |\n  \(h)")
        hidden(#"{"log":"password: |\n  one \"two\"\n  three","user":"ana"}"#, #"{"log":"password: |\n  \#(h)","user":"ana"}"#)
        hidden(#"{"log":"{\"yaml\":\"  token: |\\n    one\\n  name: ana\"}"}"#, #"{"log":"{\"yaml\":\"  token: |\\n    \#(h)\\n  name: ana\"}"}"#)
        hidden("key: |\n  \(value)\nname: ana", "key: |\n  \(h)\nname: ana")
        hidden("password = \"\"\"\none \"two\"\nthree\"\"\"\nuser = \"ana\"", "password = \"\"\"\(h)\"\"\"\nuser = \"ana\"")
        // JSON inside JSON inside JSON stays whole.
        func quoted(_ text: String) throws -> String { String(decoding: try JSONSerialization.data(withJSONObject: ["log": text]), as: UTF8.self) }
        func unquoted(_ text: String) throws -> String { try XCTUnwrap((JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])?["log"] as? String) }
        let inner = "{\"password\": \"\(value)\", \"user\": \"ana\"}"
        XCTAssertEqual(try unquoted(Secrets.hide(try quoted(inner))), "{\"password\": \"\(h)\", \"user\": \"ana\"}")
        XCTAssertEqual(try unquoted(unquoted(Secrets.hide(try quoted(quoted(inner))))), "{\"password\": \"\(h)\", \"user\": \"ana\"}")
    }

    func testWhatIsNoSecretStays() {
        kept("key: |\n  some words of a text\nname: ana")
        kept("password: |\nuser: ana")
        kept("secret: |\n\n")
        kept("The token count was 512 and the password policy changed in May2026.")
        kept("the secret src/Auth/Login2 folder")
        kept("eyJhbGciOiJIUzI1NiJ9 alone, eyJhbGciOiJIUzI1NiJ9.txt and AIzaShort")
        kept("git clone ssh://git@github.com/ana/shop.git")
        kept("task-management-application-overview.md and risk-assessment-for-the-project")
        kept("PWD=/home/ana/shop")
        kept("12 tests pass: 12, fail: 0")
        kept("Password::from(value) and secret://vault")
        kept(#"{"password": null, "required": ["username", "password", "email"]}"#)
        kept(#"{"token": {"type": "string"}, "key": "Section2-Heading-Main", "author": "Ana"}"#)
        kept("docker run -u 1000:1000 image")
        kept("-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----")
        kept("Use --token to sign in. It is a token.")
    }

    func testFilesPicturesAndThePathAreLeftOut() throws {
        let root = "/Users/ana/Müller shop", secretLine = "    return cart.total * 1.19  # the whole file"
        let file = (1...40).map { $0 == 20 ? secretLine : "line \($0)" }.joined(separator: "\n") + "\n"
        let numbered = "Edited src/cart.py.\n" + file.split(separator: "\n").enumerated().map { "\($0.offset + 1)\t\($0.element)" }.joined(separator: "\n") + "\nTypes: no problems."
        func json(_ value: [String: Any]) throws -> String { String(decoding: try JSONSerialization.data(withJSONObject: value, options: .sortedKeys), as: UTF8.self) }
        let patch = "*** Begin Patch\n*** Update File: src/cart.py\n@@\n-old\n+\(secretLine)\n*** End Patch"
        var session = Session(workspace: root)
        session.title = "Fix \(root)"
        var request = ChatMessage(role: "user", content: "Fix @src/cart.py in \(root)\n\n" + [FileMentions.referencedHeader, "--- src/cart.py\n" + file, "--- src/note.txt\n--- \(secretLine)\n"].joined(separator: "\n\n"))
        request.images = ["data:image/png;base64,AAAA"]
        var working = ChatMessage(role: "assistant", content: "Working on it.", toolCalls: [
            ToolCall(id: "1", name: "write_file", arguments: try json(["path": "src/cart.py", "content": file])),
            ToolCall(id: "2", name: "edit_file", arguments: try json(["path": "src/cart.py", "edits": [["old_text": "a\nb", "new_text": secretLine]]])),
            ToolCall(id: "3", name: "apply_patch", arguments: try json(["input": patch])),
            ToolCall(id: "4", name: "write_file", arguments: #"{"path":"src/cart.py","content":""# + secretLine),
            ToolCall(id: "5", name: "run_command", arguments: try json(["command": "curl -H \"x-api-key: \(value)\" https://example.com", "directory": root])),
            ToolCall(id: "7", name: "set_variables", arguments: try json(["variables": [["name": "DB_PASS2", "value": "hunter2"], ["value": "hunter2", "key": "API_KEY"], ["key": "auth", "secret_value": "hunter2"], ["name": "HOST", "value": "web01"]], "tokens": [value], "key": value])),
        ])
        working.reasoning = "The token is token=\(value)"
        session.messages = [ChatMessage(role: "system", content: "Rules for \(root)"), request, working, ChatMessage(role: "tool", content: numbered, toolCallId: "1"),
                            ChatMessage(role: "assistant", content: "I will write it.\n<tool_call>\n{\"name\": \"write_file\", \"arguments\": {\"path\": \"a\", \"content\": \"\(secretLine)\"}}\n</tool_call>", toolCalls: [ToolCall(id: "6", name: "write_file", arguments: "{}")])]
        session.archived = [working]
        session.activities = [Activity(tool: "write_file", subject: "src/cart.py", state: .completed, result: numbered)]
        var turn = Turn(request: "Fix it")
        turn.steering = ["the password is password=\(value)"]
        turn.changes = [FileChange(path: "src/cart.py", before: file, after: file + "more\n"), FileChange(path: "gone.py", before: file, after: "", afterMissing: true)]
        turn.design = [FileChange(path: "page.html", before: file, after: file + "mine\n", yours: true)]
        turn.notes = [TurnNote(at: 0, text: "```json\n{\"name\": \"write_file\", \"content\": \"\(secretLine)\"}\n```")]
        turn.answering = [ReviewComment(path: "src/cart.py", revision: "", original: false, line: 1, quote: secretLine, note: "why")]
        session.turns = [turn]
        session.comments = turn.answering
        session.seenFiles = ["src/cart.py": "ab"]
        session.pendingNote = secretLine

        let text = try exported(session)
        XCTAssertFalse(text.contains("cart.total"), "none of a file's text is left: arguments, results, references, changes and calls written as text")
        XCTAssertFalse(text.contains(value) || text.contains("AAAA"))
        XCTAssertFalse(text.lowercased().contains("müller") || text.contains("Rules for"))
        let made = try copy(session)
        XCTAssertEqual(made.turns[0].changes.map(\.before), ["[40 lines left out]", "[40 lines left out]"])
        XCTAssertEqual(made.turns[0].changes.map(\.after), ["[41 lines left out]", ""])
        XCTAssertEqual(made.turns[0].changes.map(\.path), ["src/cart.py", "gone.py"])
        XCTAssertEqual(made.turns[0].design?.map { [$0.path, $0.before ?? "", $0.after] }, [["page.html", "[40 lines left out]", "[41 lines left out]"]], "what you changed in the Design tab")
        let calls = try XCTUnwrap(made.messages[2].toolCalls)
        XCTAssertEqual(calls[0].arguments, #"{"content":"[40 lines left out]","path":"src/cart.py"}"#)
        XCTAssertEqual(calls[1].arguments, #"{"edits":[{"new_text":"[1 line left out]","old_text":"[2 lines left out]"}],"path":"src/cart.py"}"#)
        XCTAssertTrue(calls[2].arguments.contains(#"*** Update File: src/cart.py\n[3 lines left out]\n*** End Patch"#), calls[2].arguments)
        XCTAssertEqual(calls[3].arguments, #"{"content":"[1 line left out]"}"#)
        XCTAssertTrue(calls[4].arguments.contains(#""directory":"<workspace>""#) && calls[4].arguments.contains("https://example.com"), calls[4].arguments)
        // The value whose name another field says, and the keys in a list.
        XCTAssertEqual(calls[5].arguments, #"{"key":"<redacted>","tokens":["<redacted>"],"variables":[{"name":"DB_PASS2","value":"<redacted>"},{"key":"API_KEY","value":"<redacted>"},{"key":"auth","secret_value":"<redacted>"},{"name":"HOST","value":"web01"}]}"#)
        XCTAssertEqual(made.messages[3].content, "Edited src/cart.py.\n[40 lines left out]\nTypes: no problems.")
        XCTAssertEqual(made.activities[0].result, "Edited src/cart.py.\n[40 lines left out]\nTypes: no problems.")
        XCTAssertTrue(made.messages[1].content.hasPrefix("Fix @src/cart.py in <workspace>\n\n" + FileMentions.referencedHeader + "\n\n--- src/cart.py\n[40 lines left out]"), made.messages[1].content)
        XCTAssertTrue(made.messages[1].content.hasSuffix(SanitizedCopy.pictureLeftOut))
        XCTAssertEqual(made.messages[2].content, "Working on it.")
        XCTAssertEqual(made.messages[4].content, "I will write it.\n[3 lines left out]")
        XCTAssertEqual(made.messages.count, session.messages.count)
        XCTAssertTrue(String(decoding: try SessionTransfer.export(session, sanitize: false), as: UTF8.self).contains("cart.total"), "an export that is not sanitized holds the whole conversation")
    }

    func testThePathIsGoneInEverySpelling() {
        var session = Session(workspace: "/Users/ana/Müller shop")
        session.project = "/Users/ana/shop"
        for text in ["/Users/ana/Müller shop/src", #"\/Users\/ana\/Müller shop\/src"#, #"\\/Users\\/ana\\/Müller shop\\/src"#, "/users/ana/Müller shop/src", #"/Users/ana/M\u00fcller shop/src"#, "/Users/ana/shop/src"] {
            session.title = text
            XCTAssertEqual(SanitizedCopy.of(session).title.replacingOccurrences(of: "\\", with: ""), "<workspace>/src", text)
        }
        session.title = "/Users/ana/other and //Users/ and /"
        XCTAssertEqual(SanitizedCopy.of(session).title, session.title)
    }

    /// The time grows with the length alone, also for the texts that are hardest to search.
    func testALongSessionTakesNoLongerThanItsLength() throws {
        var noise = ""
        for i in 0..<9_000 { noise += i % 3 == 0 ? "PATH=/usr/bin key: value " : i % 3 == 1 ? "{\"password\": \"\(value)\", \"n\": 1}\n" : "-----BEGIN PRIVATE KEY-----\n" }
        let hard = [noise, "password=\"" + String(repeating: "\\", count: 250_000), String(repeating: "token=\"\\\"", count: 30_000), String(repeating: "a", count: 250_000) + "=",
                    String(repeating: "://a:", count: 50_000), String(repeating: "password=a;", count: 24_000), String(repeating: "/", count: 250_000), String(repeating: "/Users/ana/projects/", count: 12_000), String(repeating: "key=pwd=/", count: 28_000),
                    String(repeating: "eyJ-", count: 50_000), String(repeating: "eyJa.", count: 40_000), String(repeating: "password: |\n\n", count: 15_000), String(repeating: "password: | #", count: 15_000),
                    "password: |\\n  " + String(repeating: "\\", count: 200_000), String(repeating: "password = \"\"\"", count: 12_000), String(repeating: "token Ab3", count: 20_000),
                    (0..<700).map { String(repeating: " ", count: $0) + "key: |\n" }.joined()]
            // Names that wait for a value further on: in another field, in a list, below, in an element, after an option.
            + ["name: token value: ", "value: a ", "tokens: [\"a\", ", "tokens:\n- a\n", "`tokens:[a`,", "token:\n - ", "<a:password x>", "<a name=token ", "token || ", "**token:** ", "| token ", "mysql -p ", "curl -u'a ", "password=-----BEGIN PRIVATE KEY-----"]
                .map { String(repeating: $0, count: 150_000 / $0.utf8.count) }
        var session = Session(workspace: "/Users/ana/projects/shop")
        session.messages = hard.map { ChatMessage(role: "tool", content: $0, toolCallId: "1") }
        let started = Date()
        let text = try exported(session)
        XCTAssertFalse(text.contains(value))
        // 4 MB in an unoptimized build; anything that tries again from every character takes minutes.
        XCTAssertLessThan(Date().timeIntervalSince(started), 25)
        print("sanitized \(hard.reduce(0) { $0 + $1.utf8.count }) bytes in \(Date().timeIntervalSince(started)) s")
    }
}
