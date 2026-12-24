#include "project_command.hpp"

#include "access.hpp"
#include "trust.hpp"

#include <algorithm>
#include <mutex>

namespace mason {

namespace project_command {

namespace {

std::mutex allowed_lock;
/// The commands the user said yes to, by session: asked about once each.
std::set<std::pair<std::string, std::string>>& allowed() {
    static std::set<std::pair<std::string, std::string>> all;
    return all;
}

ProjectWorkflow named(const std::string& name, const Workspace& workspace) {
    const std::map<std::string, ProjectWorkflow> known = workflows::load(workspace);
    const auto found = known.find(name);
    if (found == known.end()) throw Error("No workflow named " + name + " in mason.workflows.json.");
    return found->second;
}

}  // namespace

ApprovalRequest question(const std::string& name, const ProjectWorkflow& workflow, const std::string& what) {
    const std::string command = workflows::command_line(workflow);
    ApprovalRequest request{"run_workflow", "Run the workflow " + name + ": " + command,
                            "The project's workflow " + name + ", from mason.workflows.json. " + what + " It is not sandboxed.", "workflow " + name};
    request.exact = request.subject + "\n" + command;
    return request;
}

saved_rules::Command read(const ProjectWorkflow& workflow, const std::string& root) {
    std::vector<std::string> words = {workflow.executable};
    words.insert(words.end(), workflow.arguments.begin(), workflow.arguments.end());
    return saved_rules::Command::program(words, root, root + "/" + workflow.directory);
}

std::optional<bool> answered(const ApprovalRules& rules, const std::string& name, const ProjectWorkflow& workflow, const std::string& root) {
    using saved_rules::Answer;
    ApprovalRequest command{"run_command", "", "", ""};
    command.command = read(workflow, root);
    const Answer line = rules.judge(command).answer, named = rules.judge(question(name, workflow, "")).answer;
    if (line == Answer::Deny || named == Answer::Deny) return false;
    if (line == Answer::Allow || named == Answer::Allow) return true;
    return std::nullopt;
}

bool may_check(const std::string& name, const Workspace& workspace, const Session& session, const fs::path& home) {
    std::optional<bool> said;
    if (!name.empty()) {
        if (!trust::trusted(session.workspace, home)) throw Error(kNotTrusted);
        const std::map<std::string, ProjectWorkflow> known = workflows::load(workspace);
        if (const auto found = known.find(name); found != known.end()) said = answered(ApprovalRules(home, session.listed_under()), name, found->second, workspace.root());
    }
    if (said == false) throw Error(kRefused);
    return said.value_or(auto_or_full(session.permission));
}

Server server(const std::string& name, const Workspace& workspace, const Session& session, const fs::path& home) {
    const ProjectWorkflow workflow = named(name, workspace);
    const std::string command = workflows::command_line(workflow);
    if (!trust::trusted(session.workspace, home)) return {Server::Answer::Refused, command};
    if (const std::optional<bool> saved = answered(ApprovalRules(home, session.listed_under()), name, workflow, workspace.root())) return {*saved ? Server::Answer::Starts : Server::Answer::Refused, command};
    {
        std::lock_guard<std::mutex> guard(allowed_lock);
        if (allowed().count({session.id, command})) return {Server::Answer::Starts, command};
    }
    if ((session.permission == Permission::FullAccess && !session.ask_only) || access_tools::commands_allowed(session.id)) return {Server::Answer::Starts, command};
    return {Server::Answer::Asks, command, question(name, workflow, "The Website panel opens the page it serves. It runs with your account until you stop it.")};
}

void allow_server(const std::string& command, const std::string& session) {
    std::lock_guard<std::mutex> guard(allowed_lock);
    allowed().insert({session, command});
}

}  // namespace project_command

bool Agent::trusts(const Session& session) const { return trust::trusted(session.workspace, rules_home_); }

void Agent::say_left_out(Session& session) {
    if (depth_ > 0 || session.turns.empty()) return;
    const std::vector<TurnNote>& said = session.turns.back().notes;
    if (std::any_of(said.begin(), said.end(), [](const TurnNote& note) { return note.text == trust::kLeftOut; })) return;
    end_check(&session, begin_check(trust::kLeftOut), trust::kLeftOut, kNoteState);
}

bool Agent::may_start(const std::string& name, const ProjectWorkflow& workflow, Session& session) {
    if (const std::optional<bool> saved = project_command::answered(ApprovalRules(rules_home_, session.listed_under()), name, workflow, session.workspace)) return *saved;
    if (auto_or_full(session.permission) || access_tools::commands_allowed(session.id)) return true;
    // What a hook said about the model's last call does not answer for this one.
    hook_allows_ = false;
    const bool yes = allowed(project_command::question(name, workflow, "Mason runs it by itself before it checks the work, with your account."), session);
    allowed_note_.clear();
    return yes;
}

}  // namespace mason
