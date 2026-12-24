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

std::vector<Change> changes(const Map& before, const Map& after, const Workspace* workspace, std::map<std::string, Entry>* looked_at) {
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
    // `unread`: something is there, and Mason can't read what. `ran`: the earlier version could be run.
    const auto add = [&](const std::string& path, const Data& then, const Data& now, bool unread, bool ran = false) {
        if (!then && !now) return;
        // The same shared data (taken over from the previous capture) is the same text: no comparison needed.
        if (then && now && (then == now || *then == *now)) return;
        found.push_back({path, then, now, false, unread, ran && !now && !unread});
    };
    // Without a list to look in, a file that nothing touched since is what it was.
    const auto lost = [&](const std::string& path, const Data& now, bool unread) {
        if (!now || !untouched_since(fs::path(workspace->root()) / path, before.began)) found.push_back({path, nullptr, now, true, unread});
    };
    std::vector<std::pair<std::string, std::string>> asked;
    struct Now {
        Data data;
        bool unread, ran;
    };
    std::vector<Now> asked_now;
    uintmax_t read = 0;
    for (const std::string& path : paths) {
        const Entry *earlier = find(before, path), *later = find(after, path);
        const auto row = moved.find(path);
        // What was left out before, or could not be read, is unknown.
        if (beyond.cover(path) || (earlier ? earlier->unread && !earlier->data : before.left_out && before.left_out->cover(path))) continue;
        // Git's name for what the file was, when the earlier list does not have it: it was as that side's commit has it.
        const std::string id = earlier || was_at.empty() ? "" : row != moved.end() ? row->second.before : later ? later->base : "";
        const bool known = earlier ? !earlier->missing : !id.empty() || (!was_at.empty() && !told);
        // What only the later side leaves out was known before, so the folder is asked. What was not known stays unlisted.
        const bool left = !later && after.left_out && after.left_out->cover(path);
        if (left && !(known && workspace)) continue;
        Data now;
        bool unread = later && later->unread;
        if (later) {
            if (!unread && !later->missing) now = later->data;
        } else if (workspace) {
            std::optional<Entry> there = look(*workspace, path, earlier, read);
            unread = !there;
            if (there && !there->missing) now = there->data;
            // Git has it and does not call it deleted, so it was never checked out (a sparse checkout).
            if (there && !now && after.git && told && !(row != moved.end() ? row->second.after : earlier ? earlier->base : "").empty()) continue;
            if (looked_at && known && (left || unread)) {
                if (!there && earlier) {
                    there = *earlier;
                    there->unread = true;
                }
                if (there) looked_at->emplace(path, *there);
            }
        }
        if (unread && !known) continue;
        if (earlier) {
            add(path, earlier->missing ? nullptr : earlier->data, now, unread, earlier->runs);
            continue;
        }
        // Not listed before, so as the earlier commit has it. Without Git nobody can say what that was.
        if (!was_at.empty() && !after.git) continue;
        if (!id.empty() && !workspace) continue;
        if (before.stopped) {
            // The list was cut off, so the file may have been there with content nobody noted. Only one the file system
            // calls newer is new.
            const std::optional<Time> made = workspace && id.empty() ? created_at(fs::path(workspace->root()) / path) : std::nullopt;
            if (made && *made > before.began) add(path, nullptr, now, unread);
            continue;
        }
        if (!was_at.empty() && !told) {
            lost(path, now, unread);
        } else if (!id.empty()) {
            asked.push_back({id, path});
            asked_now.push_back({now, unread, row != moved.end() ? row->second.ran() : later && later->runs});
        } else {
            add(path, nullptr, now, unread);
        }
    }
    if (!asked.empty()) {
        std::vector<git_state::Version> versions;
        try {
            versions = git_state::versions(workspace->root(), asked, kMaxFileBytes, kMaxTotalBytes, [&](size_t at) { return asked_now[at].data; });
        } catch (const Error&) {
        }
        versions.resize(asked.size());
        for (size_t i = 0; i < asked.size(); i++) {
            const git_state::Version& version = versions[i];
            const auto& [now, unread, ran] = asked_now[i];
            // A Git LFS file whose original is not on this computer: its pointer still says whether this is it.
            if (!version.data && git_state::is_original(now, version)) continue;
            if (version.data) add(asked[i].second, version.data, now, unread, ran);
            else if (!version.too_large) lost(asked[i].second, now, unread);
            if (unread && version.data && looked_at) {
                const Entry* later = find(after, asked[i].second);
                Entry& was = (*looked_at)[asked[i].second] = later ? *later : Entry{};
                was.unread = true;
                was.data = version.data;
            }
        }
        std::sort(found.begin(), found.end(), [](const Change& a, const Change& b) { return a.path < b.path; });
    }
    return found;
}

}  // namespace mason::snapshot
