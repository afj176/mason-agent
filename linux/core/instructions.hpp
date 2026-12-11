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

/// Built-in skills (docs/design/harness-like-codex-claude.md §2): know-how for one kind of project, moved word for word
/// out of the built-in prompt. Mason checks each one's "when" test itself (no model call) and adds the skills that match
/// to the request's context, the way a project skill is read with read_skill. The run's record lists them.
namespace mason::builtin_skills {

struct Skill {
    std::string name, when, text;
};
const std::vector<Skill>& all();
/// What the tests look at, so tests can give them without a real project.
struct Facts {
    std::vector<std::string> files;                        ///< project-relative paths
    std::function<std::string(const std::string&)> read;  ///< a project file's text, or empty
    std::string request;
    bool node_options_by_auto = false;  ///< Mason's Auto runtime sets NODE_OPTIONS for this run. Never on Linux today.
    std::vector<std::string> touched = {};  ///< project files the request names or works on
    bool design_system = false;             ///< the request is Make a design system (docs/design/design-tools.md §4.4)
};
/// The names of the skills whose test matches, in the order of all().
std::vector<std::string> matching(const Facts& facts);
/// The text added to the request's context for these skills, or empty.
std::string context(const std::vector<std::string>& names);

}  // namespace mason::builtin_skills
