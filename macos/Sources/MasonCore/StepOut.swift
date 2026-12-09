import Foundation

/// Stepping out of the Auto sandbox for one command, the way Codex asks to run a command with escalated permissions.
/// run_command and run_shell take two optional fields together: outside_sandbox (true) and reason. In Auto the user is
/// asked first; if they allow it, that one command runs with their account, network and environment, like a reviewed
/// command at the other access levels. A saved project rule for the command answers the same way it does there. Outside
/// Auto every command is already reviewed and runs outside the sandbox, so the fields change nothing.
public enum StepOut {
    public static let reasonLimit = 300
    public static let title = "Run outside the sandbox?"

    /// Added to a sandboxed command's failure, so the model knows the way out exists and when to use it.
    public static let hint = "This ran inside the Auto sandbox: commands have no internet unless the session's internet setting asks, " +
        "and only the project folder is writable. If the sandbox caused this failure (a package restore or download, a compiler or tool the sandbox refused, " +
        "an \"Operation not permitted\" error outside the project), run the same command again with outside_sandbox true and a short reason; the user is asked first. " +
        "Do not use it for failures in the project's own code."

    /// What the tool guide says about the two fields.
    public static let fields = " In Auto, add outside_sandbox: true with a short reason to ask the user to run this one command outside the sandbox, " +
        "only when the sandbox blocks a step the request needs (a package restore, a compiler the sandbox does not admit). Leave both out otherwise."

    /// The two fields as the tool schemas list them: optional, never required.
    public static let properties: [String: [String: Any]] = [
        "outside_sandbox": ["type": "boolean"],
        "reason": ["type": "string", "maxLength": reasonLimit],
    ]

    /// Whether the call names either field: then both must come together.
    public static func asked(_ arguments: [String: Any]) -> Bool { arguments["outside_sandbox"] != nil || arguments["reason"] != nil }

    /// Whether the two fields ask to step out. They must come together, with a nonblank reason of at most 300 characters.
    public static func wanted(_ arguments: [String: Any], permission: Permission) throws -> Bool {
        guard let value = arguments["outside_sandbox"], !(value is String), let flag = value as? Bool else {
            throw MasonError("outside_sandbox must be true or false, together with reason.")
        }
        guard let reason = arguments["reason"] as? String else { throw MasonError("reason must be a short sentence, together with outside_sandbox.") }
        let trimmed = reason.trimmingCharacters(in: .whitespacesAndNewlines)
        if flag, trimmed.isEmpty || trimmed.count > reasonLimit {
            throw MasonError("outside_sandbox needs a nonblank reason of at most \(reasonLimit) characters saying what the sandbox blocks.")
        }
        return flag && permission == .auto
    }

    /// The approval's detail: the model's reason, then what allowing it means.
    public static func detail(_ reason: String, directory: String) -> String {
        "Why: " + reason.trimmingCharacters(in: .whitespacesAndNewlines) + "\n\nWorking directory: " + directory +
            "\n\nThis one command runs outside the Auto sandbox, with your macOS account, internet and environment, like a reviewed command. " +
            "Later commands go back into the sandbox. Deadline: 120 seconds. Interactive input is unavailable."
    }

    /// The step's receipt after the user's answer, so the step says it ran outside the sandbox.
    public static func receipt(_ authorization: String = "Review required") -> String { "Outside the sandbox · " + authorization }

    /// A sandboxed command's result with the hint added as its own field, kept apart from the command's output.
    public static func withHint(_ result: String) -> String { result + "\n[sandbox: " + hint + "]" }
}
