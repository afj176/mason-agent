// An experiment is a copy of a project in its own Git worktree, started from the project exactly as it stands
// (uncommitted and untracked files included). Work there does not touch the project; a hunk that turns out well is
// applied back by the user. Creating one is the user's own operation: the model cannot choose another workspace.
#pragma once
#include "own_git.hpp"
#include "workspace.hpp"

#include <ctime>

namespace mason {

struct Experiment {
    std::string name;
    std::string parent;  ///< The project it was started from.
    std::string path;    ///< The worktree it lives in.
    std::string branch;
    std::string revision;  ///< The commit that records the project's state when the experiment began.
    std::time_t created = 0;
};

struct ExperimentHunk {
    std::string id, title, patch;
};

namespace experiments {

extern const char* const kUsage;

/// Runs git in `workspace` through own_git and returns what it printed; Git's own words are thrown when it fails.
/// `identity` false leaves a commit to carry the user's own name.
std::string git(const Workspace& workspace, const std::vector<std::string>& arguments, const own_git::Call& call = {}, bool identity = true);

/// A short name for a text's exact content (FNV-1a), so something that has changed is not taken for what it was.
std::string fingerprint(const std::string& text);

/// Adds a worktree for a new branch at `destination`, which must be a new folder outside the project. Returns its path.
std::string create_worktree(const Workspace& project, const std::string& destination, const std::string& branch, const std::string& revision = "HEAD");

std::vector<Experiment> load(const fs::path& home);
/// This project's experiments whose worktrees still exist.
std::vector<Experiment> list(const Workspace& workspace, const fs::path& home);

/// Copies the project as it stands (uncommitted and untracked files included) into a new worktree at `destination` on
/// the new branch `branch`, without recording it as an experiment. Background runs work in one of these.
Experiment capture(const Workspace& workspace, const std::string& name, const std::string& branch, const std::string& destination);
/// Removes an experiment's worktree and its branch from the project it came from. Changes not applied are lost.
void discard(const Experiment& experiment);
/// Lines added and removed by one hunk or patch.
std::pair<int, int> counts(const std::string& patch);
/// Starts an experiment beside the project, in `PROJECT-NAME` on the branch `mason/NAME`, with what the user chose for the
/// project (project_choices.hpp).
Experiment fork(const Workspace& workspace, const std::string& name, const fs::path& home);
/// The files the experiment has changed since it began. `use` is Add when they are for a commit the user asked for.
std::vector<std::string> changed(const Experiment& experiment, own_git::Use use = own_git::Use::Look);
/// One file's changes, a hunk at a time. A file that was added, deleted or changed mode comes as one piece.
std::vector<ExperimentHunk> hunks(const Experiment& experiment, const std::string& path, own_git::Use use = own_git::Use::Look);
/// Applies one hunk to the project the experiment came from, where it was made. In a file that changed there since, its
/// lines have to be there once only. The user's index is left alone. The id is refused when the experiment has changed
/// since the hunk was read.
void apply(const Experiment& experiment, const std::string& path, const std::string& id);
/// Applies everything the experiment changed in one file, or nothing: the file is written only when every change in it
/// fits (docs/design/review-fixes.md §24). One the project does not have, or still has as the experiment found it, is taken
/// over byte for byte. Otherwise it throws, naming the file.
void apply_file(const Experiment& experiment, const std::string& path);

/// The /experiment command, shared by the command line and the app. Returns what to tell the user.
std::string command(const std::string& rest, const Workspace& workspace, const fs::path& home);

}  // namespace experiments
}  // namespace mason
