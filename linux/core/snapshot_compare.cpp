// What differs between two captures of a project (docs/design/review-fixes.md §2 and §3).
#include "git_state.hpp"
#include "harness.hpp"

#include <algorithm>
#include <fcntl.h>
#include <set>
#include <sys/stat.h>

namespace mason::snapshot {

namespace {

Time time_of(const statx_timestamp& stamp) {
    return Time(std::chrono::duration_cast<Time::duration>(std::chrono::seconds(stamp.tv_sec) + std::chrono::nanoseconds(stamp.tv_nsec)));
}

/// Whether nothing has written to a file, renamed it or put another in its place since then.
bool untouched_since(const fs::path& file, Time then) {
    struct statx info {};
    return ::statx(AT_FDCWD, file.c_str(), AT_SYMLINK_NOFOLLOW, STATX_CTIME, &info) == 0 && (info.stx_mask & STATX_CTIME) && time_of(info.stx_ctime) < then;
}

/// What the folder has at a path: a file's content, or null when there is no file. Nothing when Mason can't say.
std::optional<Data> on_disk(const Workspace& workspace, const std::string& path, uintmax_t& total) {
    try {
        const fs::path file = workspace.resolve(path);
        std::error_code failure;
        const fs::file_status kind = fs::symlink_status(file, failure);
        if (!fs::exists(kind) || fs::is_directory(kind)) return Data{};
        if (!fs::is_regular_file(kind)) return std::nullopt;
        const uintmax_t size = fs::file_size(file, failure);
        if (failure || size > kMaxFileBytes || total + size > kMaxTotalBytes) return std::nullopt;
        total += size;
        return std::make_shared<const std::string>(read_file(file));
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

const Entry* find(const Map& map, const std::string& path) {
    const auto found = map.find(path);
    return found == map.end() ? nullptr : &found->second;
}

}  // namespace

bool Names::cover(const std::string& path) const {
    if (all_.empty()) return false;
    if (all_.count(path)) return true;
    for (size_t at = path.rfind('/'); at != std::string::npos && at > 0; at = path.rfind('/', at - 1)) {
        if (all_.count(path.substr(0, at + 1))) return true;
    }
    return false;
}

std::optional<Time> created_at(const fs::path& file) {
    struct statx info {};
    if (::statx(AT_FDCWD, file.c_str(), AT_SYMLINK_NOFOLLOW, STATX_BTIME, &info) != 0 || !(info.stx_mask & STATX_BTIME)) return std::nullopt;
    return time_of(info.stx_btime);
}

std::vector<Change> changes(const Map& before, const Map& after, const Workspace* workspace) {
    // A file neither list names is as its side's commit has it, so after a commit, a checkout or a reset the files that
    // differ between the two commits are looked at as well.
    const std::string was_at = before.git ? before.head : "", is_at = after.git ? after.head : "";
    std::map<std::string, git_state::Difference> moved;
    Names beyond;
    bool told = true;
    if (workspace && after.git && was_at != is_at) {
        const auto found = git_state::differences(workspace->root(), was_at, is_at);
        told = found.has_value();
        for (const git_state::Difference& row : found.value_or(std::vector<git_state::Difference>{})) {
            if (Workspace::forbidden_path(row.path)) continue;
            // Links and submodules are not files Mason keeps, and more files than a capture holds are left alone.
            if (!row.other_kind() && moved.size() < kMaxFiles) { moved.emplace(row.path, row); continue; }
            beyond.add(row.path);
            if (row.other_kind()) beyond.add(row.path + "/");
        }
    }
    std::set<std::string> paths;
    for (const auto& item : before) paths.insert(item.first);
    for (const auto& item : after) paths.insert(item.first);
    for (const auto& item : moved) paths.insert(item.first);

    std::vector<Change> found;
    const auto add = [&](const std::string& path, const Data& then, const Data& now) {
        if (!then && !now) return;
        // The same shared data (taken over from the previous capture) is the same text: no comparison needed.
        if (then && now && (then == now || *then == *now)) return;
        found.push_back({path, then, now});
    };
    // Without a list to look in, a file that nothing touched since is what it was.
    const auto lost = [&](const std::string& path, const Data& now) {
        if (!now || !untouched_since(fs::path(workspace->root()) / path, before.began)) found.push_back({path, nullptr, now, true});
    };
    std::vector<std::pair<std::string, std::string>> asked;
    std::vector<Data> asked_now;
    uintmax_t read = 0;
    for (const std::string& path : paths) {
        const Entry *earlier = find(before, path), *later = find(after, path);
        if (beyond.cover(path) || (!earlier && before.left_out && before.left_out->cover(path)) || (!later && after.left_out && after.left_out->cover(path))) continue;
        const auto row = moved.find(path);
        Data now;
        if (later) {
            now = later->missing ? nullptr : later->data;
        } else if (workspace) {
            const std::optional<Data> there = on_disk(*workspace, path, read);
            if (!there) continue;
            now = *there;
            // Git has it and does not call it deleted, so it was never checked out (a sparse checkout).
            if (!now && after.git && told && !(row != moved.end() ? row->second.after : earlier ? earlier->base : "").empty()) continue;
        }
        if (earlier) {
            add(path, earlier->missing ? nullptr : earlier->data, now);
            continue;
        }
        // Not listed before, so as the earlier commit has it. Without Git nobody can say what that was.
        if (!was_at.empty() && !after.git) continue;
        const std::string id = was_at.empty() ? "" : row != moved.end() ? row->second.before : later ? later->base : "";
        if (!id.empty() && !workspace) continue;
        if (before.stopped) {
            // The list was cut off, so the file may have been there with content nobody noted. Only one the file system
            // calls newer is new.
            const std::optional<Time> made = workspace && id.empty() ? created_at(fs::path(workspace->root()) / path) : std::nullopt;
            if (made && *made > before.began) add(path, nullptr, now);
            continue;
        }
        if (!was_at.empty() && !told) {
            lost(path, now);
        } else if (!id.empty()) {
            asked.push_back({id, path});
            asked_now.push_back(now);
        } else {
            add(path, nullptr, now);
        }
    }
    if (!asked.empty()) {
        std::vector<git_state::Version> versions;
        try {
            versions = git_state::versions(workspace->root(), asked, kMaxFileBytes, kMaxTotalBytes, [&](size_t at) { return asked_now[at]; });
        } catch (const Error&) {
        }
        versions.resize(asked.size());
        for (size_t i = 0; i < asked.size(); i++) {
            const git_state::Version& version = versions[i];
            // A Git LFS file whose original is not on this computer: its pointer still says whether this is it.
            if (!version.data && git_state::is_original(asked_now[i], version)) continue;
            if (version.data) add(asked[i].second, version.data, asked_now[i]);
            else if (!version.too_large) lost(asked[i].second, asked_now[i]);
        }
        std::sort(found.begin(), found.end(), [](const Change& a, const Change& b) { return a.path < b.path; });
    }
    return found;
}

}  // namespace mason::snapshot
