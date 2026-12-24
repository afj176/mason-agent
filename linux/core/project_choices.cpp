#include "project_choices.hpp"

#include "network.hpp"
#include "sandbox.hpp"
#include "trust.hpp"

namespace mason {

ProjectChoices::ProjectChoices(const std::string& folder, const std::string& copy, const fs::path& home) : home_(home), project_(trust::project_of(folder, home)) {
    // A folder that had the copy's name before can have left files of its own.
    for (const std::string& each : {project_, trust::real(copy)}) {
        for (const std::string& problem : {policies::problem(home, each), project_notes::problem(home, each)}) {
            if (!problem.empty()) throw Error(problem);
        }
        ApprovalRules(home, each).may_change();
    }
    if (const std::string problem = network_settings::projects_problem(home); !problem.empty()) throw Error(problem);
    policy_ = policies::load(home, project_, true);
    notes_ = project_notes::load(home, project_);
    dismissed_ = project_notes::dismissed(home, project_);
    rules_ = ApprovalRules(home, project_).rules();
    internet_ = network_settings::project_mode(home, project_);
}

void ProjectChoices::give(const std::string& copy) const {
    std::optional<ProjectPolicy> policy = policy_;
    if (policy) policy->workspace = trust::real(copy);
    policies::set(policy, home_, copy);
    if (!notes_.empty() || !project_notes::load(home_, copy).empty()) {
        project_notes::clear(copy, home_);
        project_notes::restore(notes_, copy, home_);
    }
    for (const std::string& text : dismissed_) project_notes::dismiss(text, copy, home_);
    if (ApprovalRules kept(home_, copy); !rules_.empty() || !kept.rules().empty()) kept.replace(sandbox::rules_in_copy(rules_, project_, copy));
    if (internet_ != network_settings::project_mode(home_, copy)) network_settings::set_project(home_, copy, internet_);
    trust::accept_copy(project_, copy, home_);
}

}  // namespace mason
