// What "Also commit after each run" leaves out of a request's commit (docs/design/review-fixes.md §3): the files with
// uncommitted changes that aren't Mason's. A request makes a list of them when it begins, and keeps it over a pause and
// Continue (Turn::others). Every other file it changes goes into its commit.
#pragma once
#include "harness.hpp"

namespace mason::other_changes {

/// Makes the list of the session's latest request, which begins or goes on now: what Git shows as changed, without the
/// files that are exactly as a request of this session left them, unless that one had them on its own list or kept none.
/// There is no list when Git can't say.
void find(Session& session);

/// Called right before a step of the latest request changes a file, with what is in it. When that is neither Mason's nor
/// in a commit, someone saved it while the request ran, so the file goes on the list. `worker` is the request, or what a
/// helper of it did so far. `files` is the project as it was before a command; without it, Git is asked about the file.
void look(Session& session, const Turn& worker, const Workspace& workspace, const std::string& path, const std::string& now, const snapshot::Map* files = nullptr);

/// When the request stops or ends. A file that `git commit` has taken in since is off the list: what the request changed in
/// it after that is its own. And a file it gave another name is on the list under that one too, with what was uncommitted
/// in it: the new file has more than half of its lines.
void settle(Turn& turn, const std::string& workspace);

/// When the request is over: only the files it changed itself matter from now on, and the list can be long.
void shorten(Turn& turn);

/// "a.txt and b.txt stay out: they had other uncommitted changes."
std::string stay_out(std::vector<std::string> paths);
/// "Not committed: a.txt had other uncommitted changes."
std::string not_committed(std::vector<std::string> paths);

}  // namespace mason::other_changes
