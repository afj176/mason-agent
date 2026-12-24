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
};
/// For a project as it is now. `writable` are the folders outside it that its commands may write.
GitFiles git_files(const std::string& project, const std::vector<std::string>& writable = {});

/// The bubblewrap mounts that keep them: those in the project, or those outside it.
std::vector<std::string> git_mounts(const GitFiles& git, const std::string& project, bool in_project);

/// Whether a line a command printed says that one of them stayed as it was.
bool git_refused(const std::string& line);

/// The missing ones, made just before a run and removed after it, so a command can't make them. Several runs may share
/// them.
class GitPlaceholders {
public:
    explicit GitPlaceholders(const GitFiles& git);
    ~GitPlaceholders();
    GitPlaceholders(const GitPlaceholders&) = delete;
    GitPlaceholders& operator=(const GitPlaceholders&) = delete;
private:
    std::vector<std::string> made_;
};

}  // namespace mason::sandbox
