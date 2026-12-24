// The folders the user trusts Mason to work in (docs/design/review-fixes.md §4). A project's own files can run programs
// and steer the model, so Mason asks once per folder before it works there, as Codex and Claude Code do. The answers are
// kept in trusted-folders.json in Mason's data folder, which the app and mason share. The same rules and words as
// Windows (CodeTrust.cs) and macOS (Trust.swift).
#pragma once
#include "util.hpp"

namespace mason::trust {

inline constexpr const char* kFile = "trusted-folders.json";
inline constexpr const char* kTitle = "Trust this folder?";
inline constexpr const char* kText = "Mason can edit files and run commands here, and follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it came from.";
inline constexpr const char* kAccept = "Trust this folder";
inline constexpr const char* kCancel = "Cancel";
inline constexpr const char* kLeave = "Leave";
/// Said once by a run nobody was asked about, when it went on without parts of the project.
inline constexpr const char* kLeftOut = "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust.";

/// Whether the user trusts this folder: it or a folder it is in was trusted, or Mason made it for a project that is.
/// `home` is Mason's data folder, here and below.
bool trusted(const std::string& folder, const fs::path& home);
/// Keeps the user's yes. Returns a line to show when that did not go as usual, else nothing.
std::string accept(const std::string& folder, const fs::path& home);
/// A copy Mason makes beside a project (a fork, a worktree) is trusted when the project is.
void accept_copy(const std::string& project, const std::string& copy, const fs::path& home);
/// A project removed from Mason is asked about again when it comes back.
void forget(const std::string& folder, const fs::path& home);
/// The project a folder in Mason's own data folder was made for (a background run's copy), else the folder itself: the
/// folder to ask about.
std::string project_of(const std::string& folder, const fs::path& home);
/// Run when Mason starts, before it opens anything. The first time, the projects Mason already knows are trusted, so
/// nobody is asked about a folder they have worked in; after that the file exists and this does nothing. `user` is the
/// user's home folder.
void first_start(const fs::path& home, const std::string& user = home_dir());

/// A folder with its links followed; as written when it can't be opened now.
std::string real(const std::string& folder);
/// True for the folder itself and everything in it.
bool within(const std::string& folder, const std::string& path);

}  // namespace mason::trust
