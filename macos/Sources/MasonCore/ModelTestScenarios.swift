import Foundation

// How the coding test is scored (ModelTest.swift): the fixture's scenarios, each a page and the steps that show one
// requirement holds, run in a real browser at a phone width and a desktop width. Only the test runs them.

struct ModelTestStep: Equatable {
    let op: String, target: String, value: String
}

struct ModelTestScenario: Equatable {
    let id: String, requirement: String, page: String
    let steps: [ModelTestStep]
}

struct ModelTestScenarioResult: Equatable {
    let scenario: ModelTestScenario
    let passed: Bool
    /// What each step observed, or where it stopped and why.
    let detail: [String]
}

enum ModelTestScenarios {
    static let widths = [390, 1280]
    static let actions: Set<String> = ["fill", "click", "double_click", "click_if_enabled", "reload"]
    static let assertions: Set<String> = ["count_distinct", "money", "shelf_price", "text", "empty", "capture", "same", "new_id"]

    /// Field names are matched without regard to case, as the Windows app does.
    static func field(_ object: [String: Any], _ name: String) -> Any? { object.first { $0.key.lowercased() == name }?.value }

    static func parse(_ workspace: Workspace, _ source: String) throws -> [ModelTestScenario] {
        guard let object = try? JSONSerialization.jsonObject(with: Data(source.utf8)) as? [String: Any], (field(object, "version") as? Int) == 1,
              let listed = field(object, "scenarios") as? [[String: Any]], (1...32).contains(listed.count) else {
            throw MasonError("Use version 1 with 1–32 uniquely named scenarios.")
        }
        var scenarios: [ModelTestScenario] = []
        for item in listed {
            guard let id = field(item, "id") as? String, !id.trimmingCharacters(in: .whitespaces).isEmpty, id.count <= 100,
                  let requirement = field(item, "requirement") as? String, !requirement.trimmingCharacters(in: .whitespaces).isEmpty, requirement.count <= 500,
                  let page = field(item, "page") as? String else { throw MasonError("Each scenario requires a bounded ID, a requirement and a page.") }
            _ = try workspace.resolve(page)
            let steps = try (field(item, "steps") as? [[String: Any]] ?? []).map { step -> ModelTestStep in
                guard let op = field(step, "op") as? String else { throw MasonError("Each step needs an Op.") }
                return ModelTestStep(op: op, target: field(step, "target") as? String ?? "", value: field(step, "value") as? String ?? "")
            }
            try validate(steps)
            scenarios.append(ModelTestScenario(id: id, requirement: requirement, page: page, steps: steps))
        }
        guard Set(scenarios.map(\.id)).count == scenarios.count else { throw MasonError("Use version 1 with 1–32 uniquely named scenarios.") }
        return scenarios
    }

    static func validate(_ steps: [ModelTestStep]) throws {
        guard (1...24).contains(steps.count) else { throw MasonError("Provide 1–24 observable browser steps.") }
        var captured = false
        for step in steps {
            guard step.target.count <= 180, step.value.count <= 300, actions.contains(step.op) || assertions.contains(step.op) else { throw MasonError("Unknown or oversized browser step: \(step.op).") }
            if step.op != "reload", step.target.trimmingCharacters(in: .whitespaces).isEmpty { throw MasonError("A browser step needs a target.") }
            if step.op == "count_distinct", !(Int(step.value).map { (1...1000).contains($0) } ?? false) { throw MasonError("Specify a positive distinct item count.") }
            if step.op == "money" || step.op == "shelf_price", Double(step.value) == nil { throw MasonError("Specify the expected decimal amount.") }
            if step.op == "text", step.value.trimmingCharacters(in: .whitespaces).isEmpty { throw MasonError("Specify exact visible text.") }
            if step.op == "same" || step.op == "new_id", !captured { throw MasonError("Capture a value before comparing it.") }
            if step.op == "capture" { captured = true }
        }
        guard let last = steps.last, assertions.contains(last.op), last.op != "capture" else { throw MasonError("End each scenario with an assertion.") }
    }

    /// Runs every scenario at each width. A scenario passes when every step does at both widths and the page raises no script error.
    static func run(_ workspace: Workspace, _ scenarios: [ModelTestScenario], progress: (String) -> Void = { _ in }) async throws -> [ModelTestScenarioResult] {
        var results: [ModelTestScenarioResult] = []
        for scenario in scenarios {
            try Task.checkCancellation()
            progress("Checking \(scenario.id)")
            var detail: [String] = [], passed = true
            if !workspace.exists(scenario.page) { passed = false; detail = ["The page is missing."] }
            for width in widths where passed {
                let steps: [[String: Any]] = [["action": "viewport", "width": width]] + scenario.steps.map { ["action": "accept", "op": $0.op, "target": $0.target, "value": $0.value] }
                let result = try await BrowserCheck.run(workspace, page: scenario.page, steps: steps)
                if let failed = result.steps.firstIndex(where: { !$0.ok }) {
                    passed = false
                    detail = ["at \(width)px, step \(failed + 1), \(result.steps[failed].action): \(result.steps[failed].detail)"]
                } else if result.steps.count != scenario.steps.count {
                    throw MasonError("The browser did not report all coding test steps. No score was saved.")
                } else if !result.errors.isEmpty {
                    passed = false
                    detail = ["at \(width)px the page raised: " + result.errors.prefix(3).joined(separator: "; ")]
                } else if width == widths.last {
                    detail = result.steps.filter { !$0.detail.isEmpty }.map { "\($0.action) = \($0.detail)" }
                }
            }
            results.append(ModelTestScenarioResult(scenario: scenario, passed: passed, detail: detail))
        }
        return results
    }
}
