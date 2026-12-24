// What Git already knows about a project (docs/design/agent-loop.md §9, docs/design/review-fixes.md §2–§4): which files
// differ from HEAD, what is ignored, and what a file is in a commit. A project counts as a repository when its own
// folder holds .git, the same rule as the Changes panel. "Also commit after each run" also works in a folder inside a
// repository: it asks for the files of that folder only, and every path here begins at the project.
#pragma once
#include "util.hpp"

namespace mason::git_state {

/// True when the project folder holds .git: a repository's folder, or the file a linked worktree and a submodule have. A
/// folder without a HEAD is none. An empty one stands there while a sandboxed command runs in a project without a
/// repository, so that the command can't make one (docs/design/sandbox.md §3).
bool is_repository(const std::string& root);
/// Whether the project belongs to a repository: it is one, or a folder inside one that Git doesn't ignore there.
bool in_repository(const std::string& root);
/// The top of the repository: the nearest folder that is one, from the project up. Empty when there is none.
fs::path top(const std::string& root);
/// The way to the project from there, as Git begins the names of its files: "apps/web/", or "" when it is the top itself.
std::string way_from_top(const std::string& root, const CancelToken& cancel = nullptr);
/// The checkout's Git folder; the project may be a folder inside the checkout. A linked worktree's .git is a file that
/// names it.
fs::path folder(const std::string& root);

/// One file that differs from HEAD, relative to the project. `base` is Git's name for HEAD's version of it, empty when
/// HEAD does not have the file. `link`: what HEAD has there is a link, so that version is no file's content. `runs`: HEAD's
/// version can be run. `partly`: some of its changes are staged and some are not.
struct Dirty {
    std::string path, base;
    bool link = false, runs = false, partly = false;
};
struct Status {
    std::string head;  ///< HEAD's commit id; empty in a repository with no commit yet.
    std::vector<Dirty> files;
    /// What Git does not list as a change: what the ignore rules hide, and nested repositories. A folder ends in "/".
    std::vector<std::string> left_out;
};
/// `git status` against HEAD, untracked files included, of the project or only of the file `path`. Throws an Error with
/// Git's words when it fails.
Status read_status(const std::string& root, const CancelToken& cancel = nullptr, const std::string& path = "");
/// The same, or nothing when this is no repository or Git can't say.
std::optional<Status> status(const std::string& root);

/// The status as `git status --porcelain` prints it, for the model and for scripts: an exit code and the text. A Git
/// LFS file that only looks changed is left out.
std::pair<int, std::string> status_text(const std::string& root, const CancelToken& cancel = nullptr);

using Data = std::shared_ptr<const std::string>;
/// One version of a file in the repository, as the project folder would hold it (line endings included).
struct Version {
    /// Null when it can't be read: Git no longer has it, only a filter program could turn what Git has into the file, or
    /// it is over the size limit.
    Data data;
    bool too_large = false;
    /// For a Git LFS file: the SHA-256 and the size of its content, which the repository only points to.
    std::string original = "";
    uintmax_t size = 0;
};
/// Reads versions by their Git object names, each with the file's path. `largest` is the size limit of one, `most` of
/// all together. `on_disk` gives a file as it is in the folder now: its line endings say which form of a text the folder
/// uses, where Git knows two (as it stores the text, and as it would check it out).
std::vector<Version> versions(const std::string& root, const std::vector<std::pair<std::string, std::string>>& asked, uintmax_t largest, uintmax_t most,
                              const std::function<Data(size_t)>& on_disk = nullptr);

/// One file that differs between two commits: Git's name for each one's version (empty: that commit does not have it)
/// and its mode.
struct Difference {
    std::string path, mode_before, before, mode_after, after;
    /// A link or a submodule on either side: not a file Mason keeps versions of.
    bool other_kind() const;
    /// The earlier version can be run.
    bool ran() const;
};
/// The project's files that differ between two commits; every file when there is only one (the other name is empty).
/// Nothing when Git can't tell: a commit is gone.
std::optional<std::vector<Difference>> differences(const std::string& root, const std::string& before, const std::string& after);

/// Whether a file goes through a filter that is set up: the folder and the repository then hold different content for it.
bool filtered(const std::string& root, const std::string& path);
/// Of these files, the Git LFS ones, with the original each has in a commit (or, for "", in the index).
std::vector<std::pair<std::string, Version>> pointed(const std::string& root, const std::string& revision, const std::vector<std::string>& paths, const CancelToken& cancel = nullptr);
/// Whether a file in the folder, or this content of one, is what a Git LFS pointer names.
bool is_original(const fs::path& file, const Version& version);
bool is_original(const Data& content, const Version& version);
/// Of these changed files, the ones that are what a commit (or, for "", the index) has after all. With the filters off,
/// Git takes a Git LFS file it looks at again for a changed one: the repository only holds a pointer to it, which names
/// the same content.
std::vector<std::string> same_as_pointer(const std::string& root, const std::string& revision, const std::vector<std::string>& paths, const CancelToken& cancel = nullptr);
/// Puts a copy in a file's place in one step; a file that was there keeps its permissions. False when that can't be done.
bool copy_into(const fs::path& original, const fs::path& file);
/// A new worktree is checked out with the filters off, so its Git LFS files are the pointers the repository holds. The
/// ones whose original is on this computer get it, from the store all worktrees of a repository share.
void fill_pointers(const std::string& root);

/// Whether a merge, rebase, cherry-pick or revert was begun and not finished: the next commit would conclude it.
bool mid_merge(const std::string& root);
/// Whether another Git program is changing the list of staged files, after up to two seconds of waiting for it to end.
bool busy(const std::string& root);

}  // namespace mason::git_state
