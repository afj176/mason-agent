// What the user chose for a project and Mason keeps outside it: whether it is trusted, its policy with the tools, skills and
// workflows that are off, its notes, its saved rules with the sandbox choices for its commands, and its internet setting. An
// experiment or a worktree Mason makes is a project of its own and begins with all of these. What is changed later stays
// where it is changed. A background run has no choices of its own (Workspace::project).
#pragma once
#include "agent.hpp"
#include "notes.hpp"
#include "policy.hpp"

namespace mason {

class ProjectChoices {
public:
    /// Read before the copy is made. When one of the files can't be read there is no copy: what was off or refused would be
    /// back in it (docs/design/review-fixes.md §26).
    ProjectChoices(const std::string& folder, const std::string& copy, const fs::path& home);
    /// Gives them to the copy, in place of what an earlier one by its name has left.
    void give(const std::string& copy) const;

private:
    fs::path home_;
    std::string project_;
    std::optional<ProjectPolicy> policy_;
    std::vector<ProjectNote> notes_;
    std::vector<std::string> dismissed_;
    std::vector<ApprovalRules::Rule> rules_;
    std::string internet_;
};

}  // namespace mason
