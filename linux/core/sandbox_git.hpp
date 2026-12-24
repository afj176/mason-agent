// What a command in the Auto sandbox may not write for Git's sake (docs/design/review-fixes.md §4): the files that tell
// Git where to look and what to run, in the project and in the repositories inside it. Git reads them outside the sandbox
// too, so what a command put there would run without it. The same files as on macOS (SandboxGit.swift). The ones of a
// worktree's main repository are in sandbox_worktree.hpp.
#pragma once
#include "util.hpp"

namespace mason::sandbox {

struct GitFiles {
    /// Neither written nor removed; one that isn't there can't be made.
    std::vector<std::string> files;
    /// The folders those are in, up to the repository's own .git, the outer ones first: none can be moved away with them.
    std::vector<std::string> folders;
    /// The folder of the project's own repository, links followed; empty without one.
    std::string own = "";
    /// Each .git that is a link, and what it says. Nothing can be mounted over a link.
    std::vector<std::pair<std::string, std::string>> links = {};
};
/// For a project as it is now. `writable` are the folders outside it that its commands may write, and `unseen` those they
/// don't see.
GitFiles git_files(const std::string& project, const std::vector<std::string>& writable = {}, const std::vector<std::string>& unseen = {});

/// The bubblewrap mounts that keep them: those in the project, or those outside it.
std::vector<std::string> git_mounts(const GitFiles& git, const std::string& project, bool in_project);

/// Puts back the links a command replaced or removed; what it made in their place gets another name. Returns what to say
/// about it, or "".
std::string put_links_back(const GitFiles& git);

/// Whether a line a command printed says that one of them stayed as it was.
bool git_refused(const std::string& line);

/// A command can't remove the protected folders that only stand in for missing ones, and `git stash -u` and `git clean`
/// would stop at them. So Git in the sandbox has them on its ignore list, in the project's own repository and no other.
/// These are the variables that say so, after the settings `given` holds already.
std::vector<std::pair<std::string, std::string>> ignore_variables(const GitFiles& git, const std::vector<std::pair<std::string, std::string>>& given);
/// Writes that list, in the sandbox: the user's own ignore file, as Git finds it there, and these folders.
void write_ignore_list(const std::vector<std::string>& folders);

}  // namespace mason::sandbox
