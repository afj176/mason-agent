// A command from the project's own files that Mason starts by itself: a workflow before a check, the server for a page.
// It is a command like any other (docs/design/review-fixes.md §4): the user sees it and answers, unless a saved rule or
// the access level did.
#pragma once
#include "agent.hpp"
#include "tools.hpp"

namespace mason::project_command {

/// The question for a workflow of the project; `what` says when it runs. Always allow saves the same rule as for one the
/// model asked to run.
ApprovalRequest question(const std::string& name, const ProjectWorkflow& workflow, const std::string& what);
/// The workflow's command as the saved rules read it; `root` is the project's folder.
saved_rules::Command read(const ProjectWorkflow& workflow, const std::string& root);
/// What the saved rules say: those for the command and those for the workflow's name. A refusal wins; nothing asks.
std::optional<bool> answered(const ApprovalRules& rules, const std::string& name, const ProjectWorkflow& workflow, const std::string& root);
/// Whether the workflow of a milestone may run now: a saved rule answers before the access level. Throws Error when a rule
/// refuses it, and in a folder that isn't trusted. A milestone without a workflow, which the user checks by eye, needs no
/// answer.
bool may_check(const std::string& name, const Workspace& workspace, const Session& session, const fs::path& home);

/// Whether the workflow that starts the project's server may run for the Website panel, or what to ask the user first.
/// It runs outside the sandbox, so every level but Full access asks.
struct Server {
    enum class Answer {
        Starts,   ///< a saved rule, the access level or an earlier yes answered
        Refused,  ///< a saved rule refuses it, or the folder isn't trusted
        Asks
    };
    Answer answer = Answer::Refused;
    std::string command = {};  ///< The command line this is about: what starts, whatever the file says later.
    ApprovalRequest question = {};
};
inline constexpr const char* kRefused = "A saved rule for this project says never to run this command.";
inline constexpr const char* kNotTrusted = "This folder isn't trusted yet, so its workflows aren't run. Open it in mason once, or add --trust.";
/// `home` is Mason's data folder. Throws Error when the project has no such workflow.
Server server(const std::string& name, const Workspace& workspace, const Session& session, const fs::path& home);
/// Keeps the user's yes for this command line, for the session, until Mason closes.
void allow_server(const std::string& command, const std::string& session);

}  // namespace mason::project_command
