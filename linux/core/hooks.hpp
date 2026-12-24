// Hooks (docs/design/harness-parity.md §12), in Claude Code's shape: PreToolUse, PostToolUse, UserPromptSubmit, Stop,
// SessionStart and Notification can each run a command. The command gets the event as JSON on stdin and may answer
// with JSON that allows, denies or adds context (or exit 2 with a reason on stderr to deny). Configured in
// .mason/hooks.json (the project's and ~/.mason/hooks.json); the same events are read from .claude/settings.json and
// .claude/settings.local.json. They work at every access level.
#pragma once
#include "util.hpp"

namespace mason::hooks {

struct Command {
    std::string event, matcher, command;
    double timeout_seconds = 60;
    bool project = false;  ///< from the project's files (asked about once), not the user's own
    std::string source;    ///< the file it came from
};

struct Outcome {
    bool deny = false;           ///< PreToolUse: do not run the tool. UserPromptSubmit: do not send the prompt. Stop: keep going.
    bool allow = false;          ///< PreToolUse: run without asking
    std::string reason;          ///< why, for the model (or the user)
    std::string context;         ///< text added for the model
    std::vector<std::string> ran;  ///< commands that ran, for the activity line
};

/// The events, in the order the spec lists them.
const std::vector<std::string>& events();
/// Every hook command that applies to `project`, from the user's files and the project's.
std::vector<Command> load(const std::string& project, const std::string& home);
/// Commands from `text` (either {"hooks": {...}} or the events at the top level).
std::vector<Command> parse(const std::string& text, const std::string& source, bool project);
/// Whether a hook's matcher covers a tool name: empty and "*" match all; otherwise a regular expression or names split by |.
bool matches(const std::string& matcher, const std::string& tool);
/// Whether one of the commands runs for this event and subject.
bool any(const std::vector<Command>& commands, const std::string& event, const std::string& subject);
/// Runs the commands for `event` whose matcher covers `subject` (the tool name, for tool events), in `project`, with
/// `input` (the event's JSON; hook_event_name, cwd and session_id are added). Stop ends the one that runs and throws Cancelled.
Outcome run(const std::vector<Command>& commands, const std::string& event, const std::string& subject, json input, const std::string& project, const std::string& session_id, const CancelToken& cancel = nullptr);
/// A stable key for the project's hook commands, so approving them once covers them until they change.
std::string fingerprint(const std::vector<Command>& commands);

}  // namespace mason::hooks
