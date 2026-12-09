// What Git already knows about a project (docs/design/agent-loop.md §9 and §2): which files differ from HEAD, what a
// file is in HEAD, and a temporary worktree for running the "before" side of the test proof. A project counts as a
// repository when its own folder holds .git, the same rule as the Changes panel and "Also commit after each run".
#pragma once
#include <optional>
#include <string>
#include <vector>

#include "workspace.hpp"

namespace mason::git_state {

/// True when the project folder holds .git (a folder, or the file a linked worktree has) and git runs.
bool is_repository(const std::string& root);

/// One file that differs from HEAD, relative to the project. `untracked` files and added ones are not in HEAD.
struct Dirty {
    std::string path;
    bool in_head = true;
};
struct Status {
    std::string head;  ///< HEAD's commit id; empty in a repository with no commit yet.
    std::vector<Dirty> files;
};
/// `git status` against HEAD, untracked files included and ignored ones left out. Nothing when git fails.
std::optional<Status> status(const Workspace& workspace);

/// Each path's content in HEAD (nothing for a path HEAD does not have), read with one `git cat-file --batch`.
std::vector<std::optional<std::string>> head_contents(const Workspace& workspace, const std::vector<std::string>& paths);

/// Runs one git command line (the arguments already quoted) in the project, without the repository's hooks or file
/// monitor. Returns the exit code and the whole standard output; standard error is dropped.
std::pair<int, std::string> run(const Workspace& workspace, const std::string& arguments, double seconds = 60);

/// A detached worktree of HEAD at `folder`, which must not exist yet. False when git could not make one.
bool add_worktree(const Workspace& workspace, const fs::path& folder);
/// Removes a worktree made by add_worktree, and its folder.
void remove_worktree(const Workspace& workspace, const fs::path& folder);

}  // namespace mason::git_state
