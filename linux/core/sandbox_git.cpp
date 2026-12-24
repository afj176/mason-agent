#include "sandbox_git.hpp"

#include "git_state.hpp"
#include "ignore.hpp"
#include "models.hpp"
#include "rx.hpp"
#include "trust.hpp"

#include <algorithm>
#include <fstream>
#include <string_view>

namespace mason::sandbox {

namespace {

/// How much of the project is looked through for repositories: the nearest folders, and the nearest repositories.
constexpr size_t kMostFolders = 1000, kMostRepositories = 100;
/// Where the ignore list is in the sandbox, whose /run is its own.
const std::string kIgnoreFolder = "/run/mason";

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
    const std::vector<std::string>&writable, &unseen;
    GitFiles found = {};

    /// A command can write it: below the project or below a folder outside it that the user allowed.
    bool open(const std::string& path) const {
        const auto below = [&](const std::string& folder) { return path != folder && trust::within(folder, path); };
        return below(project) || std::any_of(writable.begin(), writable.end(), below);
    }
    /// It is there, but not for a command: in a folder that is hidden, and not in one below it where commands work.
    bool out_of_sight(const std::string& path) const {
        std::error_code failure;
        if (path.empty() || !fs::exists(path, failure)) return false;
        return std::any_of(unseen.begin(), unseen.end(), [&](const std::string& given) {
            const std::string hidden = trust::real(given);
            const auto shown = [&](const std::string& folder) { return trust::within(hidden, folder) && trust::within(folder, path); };
            return trust::within(hidden, path) && !shown(project) && std::none_of(writable.begin(), writable.end(), shown);
        });
    }
    static void add(std::vector<std::string>& list, const std::string& path) {
        if (std::find(list.begin(), list.end(), path) == list.end()) list.push_back(path);
    }
    void keep(const std::string& file) {
        if (open(file)) add(found.files, file);
    }
    /// Files in a folder of Git's own.
    void keep(const std::string& folder, const std::vector<std::string>& names) {
        // Nothing can be mounted over a link, and a command could put its own file in its place. So with one among them the
        // whole folder is read-only, and so is what the link leads to.
        bool linked = false;
        for (const std::string& name : names) {
            std::error_code failure;
            if (!fs::is_symlink(folder + "/" + name, failure)) continue;
            linked = true;
            keep(trust::real(folder + "/" + name));
        }
        if (linked) keep(folder);
        for (const std::string& name : names) {
            if (!linked) keep(folder + "/" + name);
        }
        // Up to the repository's .git, or up to the project when Git's data is kept elsewhere.
        std::vector<std::string> above;
        for (fs::path at = folder; open(at.string()); at = at.parent_path()) {
            above.push_back(at.string());
            if (at.filename() == ".git") break;
        }
        for (const std::string& each : above) add(found.folders, each);
    }
    /// False when the folder is no repository's. `own` becomes the folder of its Git data.
    bool repository(const std::string& folder, std::string& own) {
        const std::string git = folder + "/.git";
        std::error_code failure;
        own = trust::real(git);
        if (fs::is_symlink(git, failure) && open(git)) found.links.push_back({git, fs::read_symlink(git, failure).string()});
        if (fs::is_regular_file(git, failure)) {
            // A worktree's and a submodule's .git is a file that says where the folder is.
            keep(git);
            own = pointed(git, "gitdir:", folder);
            if (own.empty()) return true;
            if (!fs::is_directory(own, failure)) {
                keep(own);
                return true;
            }
        } else if (!git_state::is_repository(folder)) {
            return false;
        }
        const std::string named = pointed(own + "/commondir", "", own), shared = named.empty() ? own : named;
        // The settings, those of one worktree, where the part worktrees share is, and the hooks.
        for (const std::string& place : {own, shared}) keep(place, {"config", "config.worktree", "commondir", "hooks"});
        for (const std::string& worktree : folders_in(shared + "/worktrees")) {
            const std::string data = shared + "/worktrees/" + worktree;
            keep(data, {"config.worktree", "commondir"});
            // Git there takes a worktree it can't see for gone, and `git worktree prune` would delete this. A background run's
            // copy is one, in Mason's own data. Git passes over a worktree that is locked, and does all else as before.
            if (out_of_sight(pointed(data + "/gitdir", "", data))) keep(data + "/locked");
        }
        return true;
    }
};

}  // namespace

GitFiles git_files(const std::string& project, const std::vector<std::string>& writable, const std::vector<std::string>& unseen) {
    Finder finder{project, writable, unseen};
    // Without a repository a command can't start one: Git would take the project for it from then on.
    std::string own;
    if (finder.repository(project, own)) finder.found.own = own;
    else finder.keep(project + "/.git");
    // What the project ignores is left out: a build's own downloads come and go.
    const IgnoreRules ignore(project);
    std::vector<std::string> inside = {""};
    size_t repositories = 0;
    for (size_t next = 0; next < inside.size() && next < kMostFolders; next++) {
        for (const std::string& name : folders_in(project + "/" + inside[next])) {
            const std::string path = inside[next].empty() ? name : inside[next] + "/" + name;
            if (name == ".git" || ignore.ignored_here(path, true)) continue;
            inside.push_back(path);
            if (repositories < kMostRepositories && finder.repository(project + "/" + path, own)) repositories++;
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

std::string put_links_back(const GitFiles& git) {
    std::string said;
    for (const auto& [link, leads] : git.links) {
        std::error_code failure;
        if (const fs::path now = fs::read_symlink(link, failure); !failure && now == leads) continue;
        std::string aside;
        if (fs::exists(fs::symlink_status(link, failure))) {
            for (int number = 1; aside.empty() || fs::exists(fs::symlink_status(aside, failure)); number++) aside = link + ".replaced" + (number > 1 ? "-" + std::to_string(number) : "");
            fs::rename(link, aside, failure);
        }
        fs::create_symlink(leads, link, failure);
        said += "\n[Sandbox: " + link + " is a link that commands can't replace" + (failure ? ", but it could not be put back." : ", so it was put back." + (aside.empty() ? "" : " What the command made there is now " + aside + ".")) + "]";
    }
    return said;
}

bool git_refused(const std::string& line) {
    // A mount answers a write with the first and a removal or a rename with the second.
    if (!contains_ci(line, "Read-only file system") && !contains_ci(line, "Device or resource busy")) return false;
    static const rx::regex named(R"((^|[^\w.-])\.git($|[^\w.-]))");
    return rx::regex_search(line, named);
}

std::vector<std::pair<std::string, std::string>> ignore_variables(const GitFiles& git, const std::vector<std::pair<std::string, std::string>>& given) {
    if (git.own.empty() || git.own.find('\n') != std::string::npos) return {};
    // Git takes the folder for a pattern, and its name may hold the characters that mean something in one.
    std::string folder;
    for (const char c : git.own) {
        if (std::string_view("*?[\\").find(c) != std::string_view::npos) folder += '\\';
        folder += c;
    }
    size_t count = 0;
    for (const auto& [name, value] : given) {
        if (name == "GIT_CONFIG_COUNT" && !value.empty() && value.size() < 6 && value.find_first_not_of("0123456789") == std::string::npos) count = std::stoul(value);
    }
    const std::string at = std::to_string(count);
    return {{"GIT_CONFIG_COUNT", std::to_string(count + 1)}, {"GIT_CONFIG_KEY_" + at, "includeIf.gitdir:" + folder + ".path"}, {"GIT_CONFIG_VALUE_" + at, kIgnoreFolder + "/git-config"}};
}

void write_ignore_list(const std::vector<std::string>& folders) {
    // Git reads one such file, so the user's own goes into it. It is looked up and read in here, where a command could.
    std::string file = trim(program_output({"git", "config", "--type=path", "--get", "core.excludesFile"}, std::chrono::seconds(5))), lines;
    if (file.empty()) {
        const char* settings = std::getenv("XDG_CONFIG_HOME");
        file = (settings && *settings ? std::string(settings) : home_dir() + "/.config") + "/git/ignore";
    }
    std::error_code failure;
    try {
        if (fs::is_regular_file(file, failure) && fs::file_size(file, failure) < (1U << 20)) lines = read_file(file) + "\n";
    } catch (const std::exception&) {
        // Git can't read it either.
    }
    for (const std::string& folder : folders) lines += "/" + folder + "/\n";
    fs::create_directories(kIgnoreFolder, failure);
    std::ofstream(kIgnoreFolder + "/git-ignore", std::ios::binary) << lines;
    std::ofstream(kIgnoreFolder + "/git-config") << "[core]\n\texcludesFile = " << kIgnoreFolder << "/git-ignore\n";
}

}  // namespace mason::sandbox
