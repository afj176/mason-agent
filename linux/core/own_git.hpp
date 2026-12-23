// Every Git call Mason makes for itself (docs/design/review-fixes.md §4). A folder can bring a .git/config that names
// programs: hooks, a file monitor, filters, a diff or text conversion program. None of them runs in these calls, and
// submodules are not entered. The repository chooses the names of its filters and of the hooks in its configuration, so
// those are switched off through the environment (GIT_CONFIG_KEY_n), where a name may hold any character; "-c" would cut
// a name at its first "=". Git's housekeeping after a commit is left to the user's own next Git call: it can start a
// program of the repository's too (gc.recentObjectsHook).
#pragma once
#include "util.hpp"

namespace mason::own_git {

/// What a Git call may do beyond looking.
enum class Use {
    Look,    ///< Mason's own look at the repository: none of its programs runs and nothing is fetched.
    Add,     ///< Adding files for a commit the user asked for. The filters run, as with the user's own "git add":
             ///< without them a Git LFS file would be committed whole and an encrypted file in plain text.
    Commit,  ///< The commit itself. It is signed when the user signs their commits, and the hooks they set up for all
             ///< their repositories run; the programs for both are theirs, never the repository's.
    Push,    ///< A push the user asked for: it may reach the network, and is signed like a commit.
};

struct Call {
    Use use = Use::Look;
    std::string input = "";  ///< What Git reads on its standard input.
    std::string index = "";  ///< A private index file, so the user's own is left alone.
    double seconds = 90;
    CancelToken cancel = nullptr;
};

/// What one Git call printed. The output is bytes: a file's content is not always text.
struct Result {
    int code = 0;
    std::string output, error;
};

/// The filters and hooks set up in the configuration (the repository's, the user's and the system's, with what they
/// include), by section and name: "filter.lfs". Reading them runs nothing.
std::vector<std::string> programs(const std::string& root, const CancelToken& cancel = nullptr);

/// Runs Git in `root` with the programs named in `off` (from `programs`) switched off. Throws only when Git cannot start
/// or the user stopped; a call that failed or took too long has a code other than 0.
Result run(const std::string& root, const std::vector<std::string>& off, const std::vector<std::string>& arguments, const Call& call = {});

/// One Git call on its own: what it printed, or an Error with Git's words ("git status failed: …").
std::string ask(const std::string& root, const std::vector<std::string>& arguments, const Call& call = {});

}  // namespace mason::own_git
