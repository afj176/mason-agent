// Git worktrees in the Auto sandbox (docs/design/review-fixes.md §25). A background run, a scheduled run, an experiment
// and a worktree the user made have their files in one folder and their Git data in the project's own .git. A command
// there needs both: it commits on its own branch, and it can change neither the project's settings and hooks nor another
// worktree's files and index. Branches are shared, as they are for a run in the project itself.
#pragma once
#include "util.hpp"

#include <optional>

namespace mason::sandbox {

struct Worktree {
    std::string own;     ///< the project's .git/worktrees/NAME: what this worktree has checked out and staged
    std::string shared;  ///< the project's .git: the commits, branches, settings and hooks of all its worktrees
};

/// The Git data of a folder that is a worktree. Nothing when it is a repository of its own, or when the project does
/// not know it: a command can rewrite the .git file in its folder, but not the project's record of the worktree.
std::optional<Worktree> worktree_of(const std::string& workspace);

/// The bubblewrap mounts that let Git work in a worktree. They go after the ones that hide folders.
std::vector<std::string> worktree_mounts(const std::string& workspace);

}  // namespace mason::sandbox
