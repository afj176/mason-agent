import Foundation
#if canImport(FoundationXML)
import FoundationXML
#endif

/// One test's result: passed, failed or skipped, with the first part of its failure message and its file when the
/// framework says.
public struct TestOutcome: Codable, Equatable, Sendable {
    public var id: String
    public var outcome: String
    public var message: String = ""
    public var file: String?
    public init(id: String, outcome: String, message: String = "", file: String? = nil) { self.id = id; self.outcome = outcome; self.message = message; self.file = file }
}

/// Reads per-test results from the output frameworks already write (docs/design/test-proof.md, "Reading results"). A
/// test reported twice keeps its worst outcome. Readers never throw on odd content: what cannot be read is left out.
/// The same readers as Windows' CodeTestReports and Linux's.
public enum TestReports {
    public static let maxTests = 20_000
    static let ansi = try! NSRegularExpression(pattern: "\u{1B}\\[[0-9;?]*[ -/]*[@-~]")

    typealias Add = (_ id: String?, _ outcome: String, _ message: String?, _ file: String?) -> Void

    public static func read(_ reader: String, _ documents: [String]) -> [TestOutcome] {
        var results: [String: TestOutcome] = [:]
        var order: [String] = []
        let add: Add = { id, outcome, message, file in
            guard var id = id?.trimmingCharacters(in: .whitespacesAndNewlines), !id.isEmpty, results.count < maxTests else { return }
            if id.count > 400 { id = String(id.prefix(400)) }
            let path = file.flatMap { $0.trimmingCharacters(in: .whitespaces).isEmpty ? nil : $0.replacingOccurrences(of: "\\", with: "/") }
            let entry = TestOutcome(id: id, outcome: outcome, message: short(message), file: path)
            if let known = results[id] {
                if rank(outcome) > rank(known.outcome) { results[id] = entry }
            } else { results[id] = entry; order.append(id) }
        }
        for raw in documents {
            let text = stripAnsi(raw)
            switch reader {
            case "junit": junit(text, add)
            case "trx": trx(text, add)
            case "tap": tap(text, add)
            case "go-json": goJson(text, add)
            case "dart-json": dartJson(text, add)
            case "jest-json": jestJson(text, add)
            case "rspec-json": rspecJson(text, add)
            case "cargo-text":
                lines(text, #"^test (\S+) \.\.\. (ok|FAILED|ignored)\b"#, idGroup: 1, outcomeGroup: 2, { $0 == "ok" ? "passed" : $0 == "FAILED" ? "failed" : "skipped" }, add)
            case "nextest-text":
                lines(text, #"^\s*(PASS|FAIL|SIGSEGV|SIGABRT|TIMEOUT|LEAK-FAIL|SKIP)\s+\[[^\]]*\]\s+(\S+)\s+(\S+)\s*$"#, idGroup: 3, outcomeGroup: 1, binGroup: 2,
                      { $0 == "PASS" ? "passed" : $0 == "SKIP" ? "skipped" : "failed" }, add)
            case "unittest-text": unittest(text, add)
            case "minitest-text":
                lines(text, #"^(\S+#\S+) = [\d.]+ s = ([.FES])\s*$"#, idGroup: 1, outcomeGroup: 2, { $0 == "." ? "passed" : $0 == "S" ? "skipped" : "failed" }, add)
            default: break
            }
        }
        return order.compactMap { results[$0] }
    }

    static func rank(_ outcome: String) -> Int { outcome == "failed" ? 2 : outcome == "passed" ? 1 : 0 }

    static func stripAnsi(_ text: String) -> String {
        ansi.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: "")
    }

    public static func short(_ message: String?) -> String {
        guard let message, !message.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return "" }
        let text = stripAnsi(message).trimmingCharacters(in: .whitespacesAndNewlines)
        return text.count > 1200 ? String(text.prefix(1200)) : text
    }

    static func groups(_ regex: NSRegularExpression, _ line: String) -> [String?]? {
        guard let m = regex.firstMatch(in: line, range: NSRange(line.startIndex..., in: line)) else { return nil }
        return (0..<m.numberOfRanges).map { Range(m.range(at: $0), in: line).map { String(line[$0]) } }
    }

    static func splitLines(_ text: String) -> [String] {
        text.split(separator: "\n", omittingEmptySubsequences: false).map { line in
            var s = String(line); while s.hasSuffix("\r") { s.removeLast() }; return s
        }
    }

    // MARK: XML

    /// Collects testcase (JUnit) or UnitTestResult (TRX) elements. A document that does not parse gives nothing.
    final class XmlCollector: NSObject, XMLParserDelegate {
        struct Case { var attributes: [String: String]; var failed = false; var skipped = false; var message = ""; var failureText = ""; var inFailure = 0; var depth = 0; var trxMessage: String?; var inMessage = false }
        let element: String
        var current: Case?
        var cases: [Case] = []
        init(element: String) { self.element = element }

        static func local(_ name: String) -> String { name.split(separator: ":").last.map(String.init) ?? name }

        func parser(_ parser: XMLParser, didStartElement elementName: String, namespaceURI: String?, qualifiedName qName: String?, attributes: [String: String] = [:]) {
            let name = XmlCollector.local(elementName)
            if current == nil {
                if name == element { current = Case(attributes: attributes) }
                return
            }
            current!.depth += 1
            if current!.inFailure > 0 { current!.inFailure += 1; return }
            if element == "testcase", current!.depth == 1 {
                if name == "failure" || name == "error", !current!.failed {
                    current!.failed = true; current!.inFailure = 1
                    if let m = attributes["message"], !m.isEmpty { current!.message = m + "\n" }
                } else if name == "skipped" { current!.skipped = true }
            }
            if element == "UnitTestResult", name == "Message", current!.trxMessage == nil { current!.inMessage = true; current!.trxMessage = "" }
        }

        func parser(_ parser: XMLParser, foundCharacters string: String) { append(string) }
        func parser(_ parser: XMLParser, foundCDATA CDATABlock: Data) { append(String(decoding: CDATABlock, as: UTF8.self)) }
        func append(_ string: String) {
            guard current != nil else { return }
            if current!.inFailure > 0 { current!.failureText += string }
            if current!.inMessage { current!.trxMessage! += string }
        }

        func parser(_ parser: XMLParser, didEndElement elementName: String, namespaceURI: String?, qualifiedName qName: String?) {
            guard current != nil else { return }
            if current!.depth == 0 { cases.append(current!); current = nil; return }
            current!.depth -= 1
            if current!.inFailure > 0 { current!.inFailure -= 1 }
            if current!.inMessage, XmlCollector.local(elementName) == "Message" { current!.inMessage = false }
        }

        static func parse(_ text: String, element: String) -> [Case] {
            let parser = XMLParser(data: Data(text.utf8))
            parser.shouldResolveExternalEntities = false
            let collector = XmlCollector(element: element)
            parser.delegate = collector
            return parser.parse() ? collector.cases : []
        }
    }

    static func junit(_ text: String, _ add: Add) {
        // Some runners (busted -o junit, bats) print other lines around the XML.
        guard let start = text.firstIndex(of: "<") else { return }
        for c in XmlCollector.parse(String(text[start...]), element: "testcase") {
            let id = [c.attributes["classname"], c.attributes["name"]].compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: ".")
            add(id, c.failed ? "failed" : c.skipped ? "skipped" : "passed", c.failed ? c.message + c.failureText : nil, c.attributes["file"])
        }
    }

    static func trx(_ text: String, _ add: Add) {
        for c in XmlCollector.parse(text, element: "UnitTestResult") {
            let outcome: String
            switch c.attributes["outcome"] {
            case "Passed": outcome = "passed"
            case "Failed", "Error", "Timeout", "Aborted": outcome = "failed"
            default: outcome = "skipped"
            }
            add(c.attributes["testName"], outcome, c.trxMessage, nil)
        }
    }

    // MARK: text

    static func tap(_ text: String, _ add: Add) {
        let regex = try! NSRegularExpression(pattern: #"^\s*(not ok|ok)\s+\d+(?:\s+-)?\s+(.+?)(?:\s+#\s*(SKIP|TODO)\b.*)?$"#, options: [.caseInsensitive])
        for line in splitLines(text) {
            guard let g = groups(regex, line) else { continue }
            add(g[2], g[3] != nil ? "skipped" : g[1]?.lowercased() == "ok" ? "passed" : "failed", nil, nil)
        }
    }

    static func unittest(_ text: String, _ add: Add) {
        // "test_total (calc_test.CalcTest.test_total) ... ok" (3.11+), "test_total (calc_test.CalcTest) ... ok" (older).
        let regex = try! NSRegularExpression(pattern: #"^(\w+) \(([\w.]+)\)\s*\.\.\. (ok|FAIL|ERROR|skipped|expected failure|unexpected success)\b"#)
        for line in splitLines(text) {
            guard let g = groups(regex, line), let name = g[1], let place = g[2], let said = g[3] else { continue }
            let id = place.hasSuffix("." + name) ? place : place + "." + name
            var module = id.contains(".") ? String(id[..<id.lastIndex(of: ".")!]) : id
            if module.contains(".") { module = String(module[..<module.lastIndex(of: ".")!]) }
            add(id, said == "ok" || said == "expected failure" ? "passed" : said == "skipped" ? "skipped" : "failed", nil, module.replacingOccurrences(of: ".", with: "/") + ".py")
        }
    }

    static func lines(_ text: String, _ pattern: String, idGroup: Int, outcomeGroup: Int, binGroup: Int? = nil, _ outcome: (String) -> String, _ add: Add) {
        let regex = try! NSRegularExpression(pattern: pattern)
        for line in splitLines(text) {
            guard let g = groups(regex, line), let id = g[idGroup], let said = g[outcomeGroup] else { continue }
            add((binGroup.flatMap { g[$0] }.map { $0 + " " } ?? "") + id, outcome(said), nil, nil)
        }
    }

    // MARK: JSON

    static func jsonLines(_ text: String) -> [[String: Any]] {
        splitLines(text).compactMap { line in
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            guard trimmed.hasPrefix("{") else { return nil }
            return (try? JSONSerialization.jsonObject(with: Data(trimmed.utf8))) as? [String: Any]
        }
    }

    static func int(_ value: Any?) -> Int? { (value as? NSNumber)?.intValue ?? (value as? Int) }

    static func goJson(_ text: String, _ add: Add) {
        var output: [String: String] = [:]
        for e in jsonLines(text) {
            guard let test = e["Test"] as? String, let action = e["Action"] as? String else { continue }
            let id = (e["Package"] as? String ?? "") + "/" + test
            if action == "output", let said = e["Output"] as? String {
                if (output[id]?.count ?? 0) < 4000 { output[id, default: ""] += said }
                continue
            }
            let outcome = action == "pass" ? "passed" : action == "fail" ? "failed" : action == "skip" ? "skipped" : nil
            if let outcome { add(id, outcome, outcome == "failed" ? output[id] : nil, nil) }
        }
    }

    static func dartJson(_ text: String, _ add: Add) {
        var names: [Int: (name: String, file: String?)] = [:]
        var errors: [Int: String] = [:]
        for e in jsonLines(text) {
            switch e["type"] as? String {
            case "testStart":
                guard let t = e["test"] as? [String: Any], let id = int(t["id"]) else { continue }
                var file = (t["root_url"] as? String) ?? (t["url"] as? String)
                if let given = file, let url = URL(string: given), url.isFileURL { file = url.path }
                names[id] = (t["name"] as? String ?? "", file)
            case "error":
                if let id = int(e["testID"]) { errors[id] = e["error"] as? String ?? "" }
            case "testDone":
                if e["hidden"] as? Bool == true { continue }
                guard let id = int(e["testID"]), let known = names[id] else { continue }
                let skipped = e["skipped"] as? Bool == true
                add(known.name, skipped ? "skipped" : (e["result"] as? String) == "success" ? "passed" : "failed", errors[id], known.file)
            default: break
            }
        }
    }

    static func jestJson(_ text: String, _ add: Add) {
        guard let root = (try? JSONSerialization.jsonObject(with: Data(text.utf8))) as? [String: Any], let files = root["testResults"] as? [[String: Any]] else { return }
        for file in files {
            let path = file["name"] as? String
            for a in (file["assertionResults"] as? [[String: Any]]) ?? [] {
                let status = a["status"] as? String ?? ""
                let message = (a["failureMessages"] as? [Any]).map { $0.map { $0 as? String ?? "" }.joined(separator: "\n") }
                let id = (a["fullName"] as? String) ?? (a["title"] as? String) ?? ""
                add(id, status == "passed" ? "passed" : status == "failed" ? "failed" : "skipped", message, path)
            }
        }
    }

    static func rspecJson(_ text: String, _ add: Add) {
        // RSpec may print "Run options: exclude {:slow=>true}" first: the report is the first object that opens with a key.
        guard let start = text.range(of: "{\"") else { return }
        guard let root = (try? JSONSerialization.jsonObject(with: Data(text[start.lowerBound...].utf8))) as? [String: Any],
              let examples = root["examples"] as? [[String: Any]] else { return }
        for e in examples {
            let status = e["status"] as? String ?? ""
            let message = (e["exception"] as? [String: Any])?["message"] as? String
            var file = e["file_path"] as? String
            if let given = file, given.hasPrefix("./") { file = String(given.dropFirst(2)) }
            add((e["full_description"] as? String) ?? (e["id"] as? String), status == "passed" ? "passed" : status == "failed" ? "failed" : "skipped", message, file)
        }
    }
}
