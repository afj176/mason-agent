// The programs Mason starts for itself: Git, ripgrep, Node, Python, pdftotext, bubblewrap. They are looked for on PATH, but
// none of them comes out of the project (docs/design/review-fixes.md §4). PATH can lead into it, as node_modules/.bin or an
// active Python environment does, and what lies there came with the project. What a command of the model finds is not
// decided here. The same rules as Windows (CodePrograms.cs).
#pragma once
#include "util.hpp"

namespace mason::programs {

/// The first program of this name on PATH that didn't come with the project, by its full path, or "". A folder on PATH that
/// isn't named in full is passed over: it would be looked for where Mason was started. `more` are folders to look in after
/// those. Without a project it is the folder Mason was started in.
std::string find(const std::string& name, const std::string& project = "", const std::vector<std::string>& more = {});

/// Whether a program came with the project: it lies there, or a link leads there. To the project belong the repository it is
/// in and, for a worktree, the folder it was made from. Your home folder and the whole disk came from nobody, so the
/// programs in them are yours also while Mason works there.
bool from_project(const std::string& program, const std::string& project = "");

}  // namespace mason::programs
