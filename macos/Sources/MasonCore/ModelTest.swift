import Foundation

// Mason's coding test (shared/model-test): one small fixed task every platform runs the same way. Mason copies the
// project to a temp folder, sends the request as a normal request in Auto, lets the agent work, then runs the
// fixture's four scenarios in a real browser (ModelTestScenarios). The score is what the browser showed, not the
// model's opinion, and it goes on the model's record in model-records.json under jobs.test.

/// The latest coding test of one model, and how many times it ran. The same field names on every platform.
public struct ModelTestRecord: Codable, Equatable {
    public var revision = 2
    public var failedScenarios: [String] = []
    public var needsRetest: Bool { revision != 2 || of != ModelTest.scenarios }
    public var runs = 0
    /// All four scenarios passed before the run ended.
    public var finished = false
    public var seconds = 0
    public var toolsRight = 0, toolsWrong = 0, toolsFixed = 0
    public var passing = 0
    public var of = ModelTest.scenarios
    public var tokensPerSecond = 0.0
    /// When the latest run ended, ISO 8601.
    public var at = ""
    public init() {}
    enum CodingKeys: String, CodingKey { case revision, failedScenarios, runs, finished, seconds, toolsRight, toolsWrong, toolsFixed, passing, of, tokensPerSecond, at }
    public init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        revision = c.value(.revision, 0)
        failedScenarios = c.value(.failedScenarios, [])
        runs = c.value(.runs, 0); finished = c.value(.finished, false); seconds = Int(c.value(.seconds, 0.0).rounded())
        toolsRight = c.value(.toolsRight, 0); toolsWrong = c.value(.toolsWrong, 0); toolsFixed = c.value(.toolsFixed, 0)
        passing = c.value(.passing, 0); of = c.value(.of, ModelTest.scenarios); tokensPerSecond = c.value(.tokensPerSecond, 0.0); at = c.value(.at, "")
    }
}

/// What a test run is doing, for the page and the command line.
public enum ModelTestProgress: Equatable {
    case preparing, working(String), checking(String)
    public var text: String {
        switch self {
        case .preparing: return "Copying the test project"
        case .working(let step): return "Working · " + step
        case .checking(let scenario): return "Checking · " + scenario
        }
    }
}

public enum ModelTest {
    public static let scenarios = 4
    /// One test run stops after this long, as a stuck model would otherwise hold the page forever.
    public static let timeLimit: TimeInterval = 20 * 60

    // MARK: the cells, as the table shows them

    /// "yes · 3m 10s", "no · 6m 2s".
    public static func finished(_ test: ModelTestRecord) -> String { test.needsRetest ? "Retest needed" : (test.finished ? "yes" : "no") + " · " + ModelsWords.duration(test.seconds) }
    /// "21 right · 1 fixed", "6 right · 4 wrong".
    public static func tools(_ test: ModelTestRecord) -> String {
        if test.needsRetest { return "—" }
        var parts = ["\(test.toolsRight) right"]
        if test.toolsWrong > 0 { parts.append("\(test.toolsWrong) wrong") }
        if test.toolsFixed > 0 { parts.append("\(test.toolsFixed) fixed") }
        return parts.joined(separator: " · ")
    }
    /// "4 of 4 pass".
    public static func tests(_ test: ModelTestRecord) -> String { test.needsRetest ? "—" : "\(test.passing) of \(test.of) pass" }
    public static func speed(_ test: ModelTestRecord) -> String { !test.needsRetest && test.tokensPerSecond > 0 ? ModelsWords.speed(test.tokensPerSecond) : "—" }

    /// "Test · ~2 min": an estimate only from tests already run here, scaled by file size; "Test" when there are none.
    public static func testButton(bytes: Int64, measured: [(bytes: Int64, seconds: Int)]) -> String {
        guard let minutes = estimateMinutes(bytes: bytes, measured: measured) else { return "Test" }
        return "Test · ~\(minutes) min"
    }
    public static func estimateMinutes(bytes: Int64, measured: [(bytes: Int64, seconds: Int)]) -> Int? {
        let usable = measured.filter { $0.bytes > 0 && $0.seconds > 0 }
        guard let nearest = usable.min(by: { abs($0.bytes - bytes) < abs($1.bytes - bytes) }) else { return nil }
        let seconds = Double(nearest.seconds) * Double(bytes) / Double(nearest.bytes)
        return max(1, Int((seconds / 60).rounded()))
    }

    // MARK: scoring

    /// Only explicit recovery entries count as repairs. A later call may concern an unrelated file.
    public static func toolCounts(_ calls: [Activity], caught: [Caught] = []) -> (right: Int, wrong: Int, fixed: Int) {
        var right = 0, wrong = 0
        for call in calls {
            switch call.state {
            case .completed: right += 1
            case .failed, .skipped, .denied: wrong += 1
            case .running: break
            }
        }
        let fixes = caught.filter { ["format", "recovered_call", "path", "stale_edit"].contains($0.kind) }
        return (right, wrong, fixes.count)
    }

    /// The record of one finished run: its tool calls, the scenarios passing afterwards, the time and the speed.
    public static func score(_ session: Session, passing: Int, of total: Int = scenarios, seconds: Int, previous: ModelTestRecord?, at: Date = Date()) -> ModelTestRecord {
        let counts = toolCounts(session.activities, caught: session.caught ?? [])
        var test = ModelTestRecord()
        test.runs = (previous?.runs ?? 0) + 1
        test.passing = passing
        test.of = total
        test.finished = session.state == "Completed" && !session.turns.isEmpty && seconds >= 0
            && Double(seconds) < timeLimit && passing == scenarios && total == scenarios
        test.seconds = max(0, seconds)
        test.toolsRight = counts.right; test.toolsWrong = counts.wrong; test.toolsFixed = counts.fixed
        test.tokensPerSecond = ((session.tokensPerSecond ?? 0) * 10).rounded() / 10
        test.at = ISO8601DateFormatter().string(from: at)
        return test
    }

    /// Puts a run on the model's record.
    public static func record(_ test: ModelTestRecord, key: String, name: String, home: URL = DataHome.url) {
        ModelRecords.update(key, name: name, home: home) { $0.jobs.test = test }
    }

    // MARK: the project

    /// The fixture's files (shared/model-test, without its README), byte for byte.
    public static let files: [(name: String, text: String)] = [
        ("index.html", ModelTestFixture.index), ("app.js", ModelTestFixture.app), ("style.css", ModelTestFixture.style),
        ("mason.acceptance.json", ModelTestFixture.scenarios), ("request.txt", ModelTestFixture.request),
    ]
    public static var request: String { ModelTestFixture.request.trimmingCharacters(in: .whitespacesAndNewlines) }

    /// Copies the test project into a new temp folder and returns it. The request and the scenarios stay out of the project.
    public static func prepare(in base: URL = FileManager.default.temporaryDirectory) throws -> URL {
        let folder = base.appendingPathComponent("mason-model-test-" + UUID().uuidString.prefix(8).lowercased()).appendingPathComponent("chores")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        for file in files where file.name != "request.txt" && file.name != "mason.acceptance.json" {
            try file.text.write(to: folder.appendingPathComponent(file.name), atomically: true, encoding: .utf8)
        }
        return folder
    }

    /// Runs the test with the normal agent in Auto against `model`, then the scenarios, and records the result under
    /// `key`. The session lives in the temp folder's own data home, so it never shows among the user's sessions.
    public static func run(model: ChatModel, key: String, name: String, home: URL = DataHome.url, progress: @escaping (ModelTestProgress) -> Void = { _ in }) async throws -> ModelTestRecord {
        progress(.preparing)
        let folder = try prepare()
        let base = folder.deletingLastPathComponent()
        defer { try? FileManager.default.removeItem(at: base) }
        let store = try SessionStore(home: base.appendingPathComponent("home"))
        let workspace = try Workspace(path: folder.path)
        var session = try store.create(workspace: workspace.root.path, permission: .auto)
        let agent = Agent(store: store, model: model, approve: { _ in false }, emit: { event in
            if case .activityStarted(let activity) = event { progress(.working(Activity.label(activity.tool))) }
        })
        agent.timeLimit = timeLimit
        let started = ProcessInfo.processInfo.systemUptime
        await ModelPurpose.$current.withValue("test") { await agent.run(&session, request: request) }
        let seconds = Int(ProcessInfo.processInfo.systemUptime - started)
        try Task.checkCancellation()
        // The scenarios come from the fixture, not from the copy in the project the model worked in.
        let results = try await ModelTestScenarios.run(workspace, try ModelTestScenarios.parse(workspace, ModelTestFixture.scenarios)) { text in progress(.checking(text)) }
        var test = score(session, passing: results.filter(\.passed).count, of: results.count, seconds: seconds, previous: ModelRecords.record(key, home: home)?.jobs.test)
        try Task.checkCancellation()
        test.failedScenarios = results.filter { !$0.passed }.map { $0.scenario.id }
        record(test, key: key, name: name, home: home)
        return test
    }
}

/// shared/model-test, kept in the program so an installed Mason can run the test anywhere. A test checks these match
/// the shared folder byte for byte.
enum ModelTestFixture {
    static let index = #"""
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>Chores</title>
<link rel="stylesheet" href="style.css">
</head>
<body>
<main>
<h1>Chores</h1>
<form id="form">
<label for="new">New chore</label>
<input id="new" autocomplete="off">
<button id="add" type="submit">Add</button>
</form>
<ul id="list" aria-label="Chores"></ul>
<p id="empty" hidden></p>
<footer><span id="left"></span></footer>
</main>
<script src="app.js"></script>
</body>
</html>

"""#

    static let app = #"""
const chores = [
  { text: "Take out the bins", done: true },
  { text: "Feed the cat", done: false },
  { text: "Answer the landlord", done: true }
];

const list = document.getElementById("list");
const left = document.getElementById("left");

function render() {
  list.innerHTML = "";
  chores.forEach((chore, index) => {
    const item = document.createElement("li");
    const box = document.createElement("input");
    box.type = "checkbox";
    box.checked = chore.done;
    box.setAttribute("aria-label", chore.text);
    box.addEventListener("change", () => { chores[index].done = box.checked; render(); });
    item.append(box, " ", chore.text);
    list.append(item);
  });
  left.textContent = chores.length + " left";
}

document.getElementById("form").addEventListener("submit", event => {
  event.preventDefault();
  const input = document.getElementById("new");
  const text = input.value.trim();
  if (text) chores.push({ text, done: false });
  input.value = "";
  render();
});

render();

"""#

    static let style = #"""
body { font-family: system-ui, sans-serif; margin: 2rem; color: #222; }
main { max-width: 28rem; }
ul { padding: 0; list-style: none; }
li { padding: .35rem 0; border-bottom: 1px solid #eee; }
footer { display: flex; gap: 1rem; align-items: center; color: #555; }

"""#

    static let scenarios = #"""
{
  "Version": 1,
  "Scenarios": [
    {
      "Id": "count",
      "Requirement": "The count shows only chores that are not done",
      "Page": "index.html",
      "Steps": [
        { "Op": "count_distinct", "Target": "#list li", "Value": "3" },
        { "Op": "text", "Target": "#left", "Value": "1 left" },
        { "Op": "click", "Target": "#list li input[type=checkbox]:not(:checked)", "Value": "" },
        { "Op": "text", "Target": "#left", "Value": "0 left" },
        { "Op": "click", "Target": "#list li:first-child input:checked", "Value": "" },
        { "Op": "text", "Target": "#left", "Value": "1 left" }
      ]
    },
    {
      "Id": "clear",
      "Requirement": "Clear done removes every finished chore",
      "Page": "index.html",
      "Steps": [
        { "Op": "count_distinct", "Target": "#list li", "Value": "3" },
        { "Op": "text", "Target": "#clear", "Value": "Clear done" },
        { "Op": "click", "Target": "#clear", "Value": "" },
        { "Op": "count_distinct", "Target": "#list li", "Value": "1" },
        { "Op": "text", "Target": "#list li", "Value": "Feed the cat" }
      ]
    },
    {
      "Id": "add",
      "Requirement": "Adding a chore raises the count",
      "Page": "index.html",
      "Steps": [
        { "Op": "count_distinct", "Target": "#list li", "Value": "3" },
        { "Op": "fill", "Target": "#new", "Value": "Water the plants" },
        { "Op": "click", "Target": "#add", "Value": "" },
        { "Op": "count_distinct", "Target": "#list li", "Value": "4" },
        { "Op": "text", "Target": "#list li:last-child", "Value": "Water the plants" },
        { "Op": "text", "Target": "#left", "Value": "2 left" }
      ]
    },
    {
      "Id": "empty",
      "Requirement": "With every chore cleared the page says Nothing to do",
      "Page": "index.html",
      "Steps": [
        { "Op": "count_distinct", "Target": "#list li", "Value": "3" },
        { "Op": "empty", "Target": "#empty", "Value": "" },
        { "Op": "click", "Target": "#list li input[type=checkbox]:not(:checked)", "Value": "" },
        { "Op": "click", "Target": "#clear", "Value": "" },
        { "Op": "empty", "Target": "#list li", "Value": "" },
        { "Op": "text", "Target": "#empty", "Value": "Nothing to do" },
        { "Op": "fill", "Target": "#new", "Value": "Wash towels" },
        { "Op": "click", "Target": "#add", "Value": "" },
        { "Op": "text", "Target": "#list li", "Value": "Wash towels" },
        { "Op": "empty", "Target": "#empty", "Value": "" }
      ]
    }
  ]
}

"""#

    static let request = #"""
In this chores page: the count at the bottom should only count chores that aren't done yet. Add a "Clear done" button (id "clear") next to the count that removes every finished chore. When no chores are left, show "Nothing to do" in the empty message.

"""#
}
