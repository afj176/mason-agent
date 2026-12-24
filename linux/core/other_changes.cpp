#include "other_changes.hpp"

#include <algorithm>
#include <set>
#include <string_view>

#include "git_state.hpp"
#include "own_git.hpp"
#include "visible.hpp"

namespace mason::other_changes {

namespace {

const FileChange* change_of(const Turn& turn, const std::string& path) {
    const auto found = std::find_if(turn.changes.begin(), turn.changes.end(), [&](const FileChange& change) { return change.path == path; });
    return found == turn.changes.end() ? nullptr : &*found;
}

/// The folder had no repository of its own when the request began, so nobody noted what was in it for this one.
bool is_new(const OtherChanges& others, const std::string& root) { return !others.repository || (others.inside && git_state::is_repository(root)); }

/// Whether a request of this session left the file with this content (null: no file), and it did not have it on its list.
bool is_masons(const Session& session, const std::string& path, const std::string* now) {
    return std::any_of(session.turns.begin(), session.turns.end(), [&](const Turn& turn) {
        if (!turn.others || turn.others->files.count(path)) return false;
        const FileChange* change = change_of(turn, path);
        return change && change->left(now);
    });
}

/// The files `git commit` took in since this commit was current ("" is no commit yet). A pull or a rebase changes files too,
/// but takes in nothing that is uncommitted. Which was which is in the log that Git keeps of HEAD, the newest first.
std::set<std::string> taken_in(const std::string& root, const std::string& commit) {
    const auto changed = git_state::differences(root, commit, "HEAD");
    if (!changed || changed->empty()) return {};
    const std::vector<std::string> moves = split(own_git::run(root, own_git::programs(root), {"reflog", "show", "--no-show-signature", "--format=%H %gs", "-200", "HEAD"}).output, '\n', false);
    const auto id = [&](size_t at) { return at < moves.size() ? moves[at].substr(0, moves[at].find(' ')) : commit; };
    std::set<std::string> made, paths;
    for (size_t i = 0; i < moves.size() && id(i) != commit; i++) {
        // "commit: …", "commit (amend): …", "commit (initial): …"
        const std::string what = moves[i].substr(std::min(moves[i].size(), id(i).size() + 1));
        if (!starts_with(what, "commit")) continue;
        const auto files = git_state::differences(root, starts_with(what, "commit (initial)") ? "" : id(i + 1), id(i));
        if (files) for (const git_state::Difference& file : *files) made.insert(file.path);
    }
    // One that was undone again took nothing in.
    for (const git_state::Difference& file : *changed) {
        if (made.count(file.path)) paths.insert(file.path);
    }
    return paths;
}

/// What is in a file, to tell whether another one is the same under a new name: its lines, each once.
std::set<std::string_view> lines_of(std::string_view text, const std::string& blob) {
    std::set<std::string_view> found;
    if (!blob.empty()) return {blob};
    while (!text.empty()) {
        const size_t end = text.find('\n');
        std::string_view line = text.substr(0, end);
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        if (!line.empty()) found.insert(line);
        text = end == std::string_view::npos ? std::string_view() : text.substr(end + 1);
    }
    return found;
}

/// "a.txt", "a.txt and b.txt", "a.txt, b.txt and c.txt", "a.txt, b.txt and 3 more"
std::string named(std::vector<std::string>& paths) {
    std::sort(paths.begin(), paths.end());
    std::vector<std::string> shown;
    for (size_t i = 0; i < paths.size() && i < (paths.size() > 3 ? 2 : 3); i++) shown.push_back(visible::line(paths[i]));
    if (paths.size() > 3) shown.push_back(std::to_string(paths.size() - 2) + " more");
    const std::string last = shown.back();
    shown.pop_back();
    return shown.empty() ? last : join(shown, ", ") + " and " + last;
}

}  // namespace

void find(Session& session) {
    Turn& request = session.turns.back();
    try {
        const Workspace workspace(session.workspace);
        if (request.others && is_new(*request.others, workspace.root())) return;
        OtherChanges now;
        now.repository = git_state::in_repository(workspace.root());
        now.inside = now.repository && !git_state::is_repository(workspace.root());
        if (now.repository) {
            const git_state::Status status = git_state::read_status(workspace.root());
            std::set<std::string> changed;
            for (const Turn& turn : session.turns) {
                for (const FileChange& change : turn.changes) changed.insert(change.path);
            }
            std::vector<std::string> tracked;
            for (const git_state::Dirty& file : status.files) {
                // What was changed in one of its own files during a pause stays in the folder; Mason's version is committed.
                if (request.others && !request.others->files.count(file.path) && change_of(request, file.path)) continue;
                if (changed.count(file.path)) {
                    uintmax_t read = 0;
                    const std::optional<snapshot::Entry> there = snapshot::look(workspace, file.path, nullptr, read);
                    if (there && !there->unread && is_masons(session, file.path, there->data.get())) continue;
                }
                now.files[file.path] = file.partly ? std::nullopt : std::optional(status.head);
                if (!file.base.empty()) tracked.push_back(file.path);
            }
            for (const std::string& same : git_state::same_as_pointer(workspace.root(), "HEAD", tracked)) now.files.erase(same);
        }
        request.others = std::move(now);
    } catch (const std::exception&) {
        // A request that goes on keeps the list it has.
    }
}

void look(Session& session, const Turn& worker, const Workspace& workspace, const std::string& path, const std::string& now, const snapshot::Map* files) {
    Turn& request = session.turns.back();
    // What Git said right before a command. In a repository the snapshot holds only what was uncommitted.
    const bool said = files && (files->git || files->uncommitted);
    if (!request.others || (said && !(files->git ? files->count(path) : files->uncommitted->count(path)))) return;
    const FileChange *here = change_of(worker, path), *before = change_of(request, path);
    if ((here && here->left(&now)) || (before && before->left(&now)) || is_masons(session, path, &now)) return;
    // In a new repository nobody noted what was there, so only what replaced Mason's version is new.
    if (is_new(*request.others, workspace.root()) && !here && !before) return;
    const auto known = request.others->files.find(path);
    if (known != request.others->files.end() && !known->second) return;
    std::optional<std::string> commit;
    try {
        if (!files) {
            const git_state::Status seen = git_state::read_status(workspace.root(), nullptr, path);
            if (seen.files.empty() || !git_state::same_as_pointer(workspace.root(), "HEAD", {path}).empty()) return;
            if (!seen.files[0].partly) commit = seen.head;
        } else if (said) {
            commit = files->head;
            // The same question as above. The command is over, so it is about what was in the file before.
            if (known == request.others->files.end() && !commit->empty()) {
                for (const auto& [name, original] : git_state::pointed(workspace.root(), *commit, {path})) {
                    if (git_state::is_original(std::make_shared<const std::string>(now), original)) return;
                }
            }
        }
    } catch (const std::exception&) {
        // Git can't say, so it counts as changed.
    }
    request.others->files[path] = commit;
}

void settle(Turn& turn, const std::string& workspace) {
    if (!turn.others) return;
    auto& others = turn.others->files;
    try {
        const std::string root = Workspace(workspace).root();
        std::map<std::string, std::set<std::string>> known;
        const auto taken = [&](const std::optional<std::string>& since, const std::string& path) {
            if (!since) return false;
            const auto [files, first] = known.try_emplace(*since);
            if (first) files->second = taken_in(root, *since);
            return files->second.count(path) > 0;
        };
        std::vector<const FileChange*> gone;
        for (const FileChange& change : turn.changes) {
            const auto other = others.find(change.path);
            if (other == others.end()) continue;
            if (taken(other->second, change.path)) others.erase(other);
            else if (change.deleted()) gone.push_back(&change);
        }
        if (gone.empty()) return;
        // Which of the new files have a line, and how many of the lines of a file that is gone are in each of them.
        std::map<std::string_view, std::vector<const FileChange*>> have;
        for (const FileChange& change : turn.changes) {
            if (!change.created() || others.count(change.path)) continue;
            for (const std::string_view line : lines_of(change.after, change.after_blob)) have[line].push_back(&change);
        }
        for (const FileChange* file : gone) {
            const std::set<std::string_view> lines = lines_of(file->from() ? std::string_view(*file->from()) : std::string_view(), file->since ? file->since->blob : file->before_blob);
            std::map<const FileChange*, size_t> same;
            for (const std::string_view line : lines) {
                if (const auto found = have.find(line); found != have.end()) for (const FileChange* made : found->second) same[made]++;
            }
            const std::optional<std::string> since = others[file->path];
            for (const auto& [made, count] : same) {
                if (count * 2 > lines.size() && !taken(since, made->path)) others.emplace(made->path, since);
            }
        }
    } catch (const std::exception&) {
        // Git can't say, so the list stays as it is.
    }
}

void shorten(Turn& turn) {
    if (turn.others) std::erase_if(turn.others->files, [&](const auto& file) { return !change_of(turn, file.first); });
}

std::string stay_out(std::vector<std::string> paths) {
    const std::string names = named(paths);
    return names + (paths.size() == 1 ? " stays out: it had" : " stay out: they had") + " other uncommitted changes.";
}

std::string not_committed(std::vector<std::string> paths) { return "Not committed: " + named(paths) + " had other uncommitted changes."; }

}  // namespace mason::other_changes
