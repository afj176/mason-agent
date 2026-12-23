#include "sandbox_worktree.hpp"

#include <map>
#include <mutex>

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

namespace mason::sandbox {

namespace {

bool within(const std::string& path, const std::string& folder) { return path == folder || starts_with(path, folder + "/"); }

/// The first line of one of Git's small files; empty when it is not there.
std::string first_line(const fs::path& file) {
    std::error_code failure;
    if (!fs::is_regular_file(file, failure) || fs::file_size(file, failure) > 8192 || failure) return "";
    const std::string text = read_file(file);
    return trim(text.substr(0, text.find('\n')));
}

/// Where a path written in one of those files leads, seen from the folder the file is in; empty when nothing is there.
std::string real_place(const std::string& written, const fs::path& from) {
    if (written.empty()) return "";
    std::error_code failure;
    const fs::path place = fs::canonical(from / written, failure);
    return failure ? "" : place.string();
}

std::mutex placeholder_lock;
/// The placeholders in use, with how many runs share each.
std::map<std::string, int>& placeholder_users() {
    static std::map<std::string, int> all;
    return all;
}

}  // namespace

std::optional<Worktree> worktree_of(const std::string& workspace) {
    try {
        const std::string root = real_place(workspace, "/");
        const std::string link = first_line(fs::path(root) / ".git");
        if (root.empty() || !starts_with(link, "gitdir:")) return std::nullopt;
        Worktree found;
        found.own = real_place(trim(link.substr(7)), root);
        const fs::path own = found.own;
        found.shared = own.parent_path().parent_path().string();
        if (own.parent_path().filename() != "worktrees" || real_place(first_line(own / "commondir"), own) != found.shared) return std::nullopt;
        if (real_place(first_line(own / "gitdir"), own) != (fs::path(root) / ".git").string()) return std::nullopt;
        // One inside the other is no worktree Git makes, and mounting one would cover the other.
        if (within(found.shared, root) || within(root, found.shared)) return std::nullopt;
        return found;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

std::vector<std::string> worktree_mounts(const std::string& workspace) {
    const std::optional<Worktree> tree = worktree_of(workspace);
    if (!tree) return {};
    std::vector<std::string> mounts = {"--ro-bind", tree->shared, tree->shared};
    // A link is left alone: mounting over it would follow it.
    const auto add = [&](const char* how, const std::string& path, fs::file_type type) {
        std::error_code failure;
        if (fs::symlink_status(path, failure).type() == type) mounts.insert(mounts.end(), {how, path, path});
    };
    // The folders Git shares between worktrees for what a commit writes (gitrepository-layout); all else stays read-only.
    for (const char* name : {"objects", "refs", "logs", "reftable", "lfs", "rr-cache"}) add("--bind", tree->shared + "/" + name, fs::file_type::directory);
    add("--bind", tree->own, fs::file_type::directory);
    // Which project this is, and the settings of this worktree alone.
    for (const char* name : {"commondir", "gitdir", "config.worktree"}) add("--ro-bind", tree->own + "/" + name, fs::file_type::regular);
    add("--ro-bind", workspace + "/.git", fs::file_type::regular);
    return mounts;
}

WorktreePlaceholder::WorktreePlaceholder(const std::string& workspace) {
    const std::optional<Worktree> tree = worktree_of(workspace);
    if (!tree) return;
    const std::string target = tree->own + "/config.worktree";
    std::lock_guard<std::mutex> guard(placeholder_lock);
    if (const auto shared = placeholder_users().find(target); shared != placeholder_users().end()) {
        shared->second++;
        made_ = target;
        return;
    }
    const int fd = ::open(target.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0644);
    if (fd < 0) return;
    ::close(fd);
    placeholder_users()[target] = 1;
    made_ = target;
}

WorktreePlaceholder::~WorktreePlaceholder() {
    if (made_.empty()) return;
    std::lock_guard<std::mutex> guard(placeholder_lock);
    const auto shared = placeholder_users().find(made_);
    if (shared == placeholder_users().end() || --shared->second > 0) return;
    placeholder_users().erase(shared);
    // Settings written to it meanwhile, from outside the sandbox, stay.
    struct stat info {};
    if (::lstat(made_.c_str(), &info) == 0 && S_ISREG(info.st_mode) && info.st_size == 0) ::unlink(made_.c_str());
}

}  // namespace mason::sandbox
