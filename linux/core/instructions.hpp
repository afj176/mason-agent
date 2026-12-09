// Project instructions (docs/design/harness-parity.md §4), layered as in Codex and Claude Code: the user's file
// (~/.mason/AGENTS.md, also ~/.codex/AGENTS.md and ~/.claude/CLAUDE.md), then the repository root, then each folder down
// to the file being worked on. AGENTS.md and CLAUDE.md count the same, CLAUDE.local.md is read too, @path imports are
// followed one level, and too long is clipped with a note.
#pragma once
#include "util.hpp"

#include <set>

namespace mason::instructions {

constexpr size_t kFileLimit = 16 * 1024;
constexpr size_t kTotalLimit = 48 * 1024;
/// The names read in each folder, in order.
const std::vector<std::string>& names();

/// The instructions for a session in `project`: the user's files, then every folder from the repository root down to
/// the project. `home` is the user's home folder. Each file read is added to `seen`.
std::string context(const std::string& project, const std::string& home, std::set<std::string>* seen = nullptr);
/// The instructions in folders between the project and a project-relative file that `seen` does not hold yet, for the
/// first time the model reads or edits something there. Empty when there are none.
std::string for_path(const std::string& project, const std::string& relative, std::set<std::string>& seen);
/// One file's text with its @path imports (one level) put in, clipped to kFileLimit.
std::string read_with_imports(const fs::path& file);

}  // namespace mason::instructions
