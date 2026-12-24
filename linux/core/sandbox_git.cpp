#include "sandbox_git.hpp"

#include "ignore.hpp"
#include "rx.hpp"
#include "trust.hpp"

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

#include <algorithm>
#include <map>
#include <mutex>

namespace mason::sandbox {

namespace {

/// How much of the project is looked through for repositories: the nearest folders, and the nearest repositories.
constexpr size_t kMostFolders = 1000, kMostRepositories = 100;

/// The folders in a folder, by name, links left out.
std::vector<std::string> folders_in(const std::string& folder) {
    std::vector<std::string> names;
    std::error_code failure;
    for (fs::directory_iterator item(folder, fs::directory_options::skip_permission_denied, failure), end; !failure && item != end; item.increment(failure)) {
        std::error_code unknown;
        if (item->symlink_status(unknown).type() == fs::file_type::directory) names.push_back(item->path().filename().string());
    }
    std::sort(names.begin(), names.end());
    return names;
}

/// The path one of Git's small files holds, with its links followed; a relative one starts at `from`. Empty when it
/// holds none.
std::string pointed(const std::string& file, const std::string& label, const std::string& from) {
    std::error_code failure;
    if (!fs::is_regular_file(file, failure) || fs::file_size(file, failure) > 8192 || failure) return "";
    const std::string text = read_file(file);
    const std::string path = starts_with(text, label) ? trim(text.substr(label.size())) : "";
    return path.empty() ? "" : trust::real(path[0] == '/' ? path : from + "/" + path);
}

struct Finder {
    const std::string& project;
    const std::vector<std::string>& writable;
    GitFiles found = {};

    /// A command can write it: below the project or below a folder outside it that the user allowed.
    bool open(const std::string& path) const {
        const auto below = [&](const std::string& folder) { return path != folder && trust::within(folder, path); };
        return below(project) || std::any_of(writable.begin(), writable.end(), below);
    }
    static void add(std::vector<std::string>& list, const std::string& path) {
        if (std::find(list.begin(), list.end(), path) == list.end()) list.push_back(path);
    }
    void keep(const std::string& file) {
        if (open(file)) add(found.files, file);
    }
    /// Files in a folder of Git's own.
    void keep(const std::string& folder, const std::vector<std::string>& names) {
        for (const std::string& name : names) keep(folder + "/" + name);
        // Up to the repository's .git; Git data kept elsewhere is one folder.
        std::vector<std::string> above;
        for (fs::path at = folder; open(at.string()); at = at.parent_path()) {
            above.push_back(at.string());
            if (at.filename() == ".git") break;
        }
        if (!above.empty() && fs::path(above.back()).filename() != ".git") above.resize(1);
        for (const std::string& each : above) add(found.folders, each);
    }
    /// False when the folder is no repository's.
    bool repository(const std::string& folder) {
        const std::string git = folder + "/.git";
        std::error_code failure;
        std::string own = trust::real(git);
        if (fs::is_regular_file(git, failure)) {
            // A worktree's and a submodule's .git is a file that says where the folder is.
            keep(git);
            own = pointed(git, "gitdir:", folder);
            if (own.empty()) return true;
            if (!fs::is_directory(own, failure)) {
                keep(own);
                return true;
            }
        } else if (!fs::exists(git + "/HEAD", failure)) {
            return false;
        }
        const std::string named = pointed(own + "/commondir", "", own), shared = named.empty() ? own : named;
        // The settings, those of one worktree, where the part worktrees share is, and the hooks.
        for (const std::string& place : {own, shared}) keep(place, {"config", "config.worktree", "commondir", "hooks"});
        for (const std::string& worktree : folders_in(shared + "/worktrees")) keep(shared + "/worktrees/" + worktree, {"config.worktree", "commondir"});
        return true;
    }
};

std::mutex placeholder_lock;
/// The placeholders in use, with how many runs share each.
std::map<std::string, int>& placeholder_users() {
    static std::map<std::string, int> all;
    return all;
}

/// What a placeholder holds. Git reads a commondir that is there, and "." is the folder it is in: the place it would use
/// without one.
std::string content_of(const std::string& file) { return fs::path(file).filename() == "commondir" ? "." : ""; }

bool holds(const std::string& file, const std::string& content) {
    struct stat info {};
    if (::lstat(file.c_str(), &info) != 0 || !S_ISREG(info.st_mode) || info.st_size != static_cast<off_t>(content.size())) return false;
    try {
        return content.empty() || read_file(file) == content;
    } catch (const std::exception&) {
        return false;
    }
}

/// Makes the placeholder; false when something is there already.
bool make(const std::string& file) {
    const std::string name = fs::path(file).filename().string(), content = content_of(file);
    if (name == "hooks" || name == ".git") return ::mkdir(file.c_str(), 0755) == 0;
    const int fd = ::open(file.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0644);
    // One a stopped Mason left behind: Git itself writes no commondir like that.
    if (fd < 0) return !content.empty() && holds(file, content);
    const bool written = ::write(fd, content.data(), content.size()) == static_cast<ssize_t>(content.size());
    ::close(fd);
    // An empty commondir would stop Git.
    if (!written) ::unlink(file.c_str());
    return written;
}

}  // namespace

GitFiles git_files(const std::string& project, const std::vector<std::string>& writable) {
    Finder finder{project, writable};
    // Without a repository a command can't start one: Git would take the project for it from then on.
    if (!finder.repository(project)) finder.keep(project + "/.git");
    // What the project ignores is left out: a build's own downloads come and go.
    const IgnoreRules ignore(project);
    std::vector<std::string> inside = {""};
    size_t repositories = 0;
    for (size_t next = 0; next < inside.size() && next < kMostFolders; next++) {
        for (const std::string& name : folders_in(project + "/" + inside[next])) {
            const std::string path = inside[next].empty() ? name : inside[next] + "/" + name;
            if (name == ".git" || ignore.ignored_here(path, true)) continue;
            inside.push_back(path);
            if (repositories < kMostRepositories && finder.repository(project + "/" + path)) repositories++;
        }
    }
    std::sort(finder.found.folders.begin(), finder.found.folders.end());
    return finder.found;
}

std::vector<std::string> git_mounts(const GitFiles& git, const std::string& project, bool in_project) {
    std::vector<std::string> mounts;
    const auto add = [&](const char* how, const std::string& path) {
        std::error_code failure;
        // A link is left alone: mounting over it would follow it.
        const fs::file_type type = fs::symlink_status(path, failure).type();
        if (trust::within(project, path) == in_project && (type == fs::file_type::directory || type == fs::file_type::regular)) mounts.insert(mounts.end(), {how, path, path});
    };
    for (const std::string& folder : git.folders) add("--bind", folder);
    for (const std::string& file : git.files) add("--ro-bind", file);
    return mounts;
}

bool git_refused(const std::string& line) {
    // A mount answers a write with the first and a removal or a rename with the second.
    if (!contains_ci(line, "Read-only file system") && !contains_ci(line, "Device or resource busy")) return false;
    static const rx::regex named(R"((^|[^\w.-])\.git($|[^\w.-]))");
    return rx::regex_search(line, named);
}

GitPlaceholders::GitPlaceholders(const GitFiles& git) {
    std::lock_guard<std::mutex> guard(placeholder_lock);
    for (const std::string& file : git.files) {
        if (const auto shared = placeholder_users().find(file); shared != placeholder_users().end()) shared->second++;
        else if (make(file)) placeholder_users()[file] = 1;
        else continue;
        made_.push_back(file);
    }
}

GitPlaceholders::~GitPlaceholders() {
    std::lock_guard<std::mutex> guard(placeholder_lock);
    for (const std::string& file : made_) {
        const auto shared = placeholder_users().find(file);
        if (shared == placeholder_users().end() || --shared->second > 0) continue;
        placeholder_users().erase(shared);
        // What was written to it meanwhile, from outside the sandbox, stays.
        if (holds(file, content_of(file))) ::unlink(file.c_str());
        else ::rmdir(file.c_str());
    }
}

}  // namespace mason::sandbox
