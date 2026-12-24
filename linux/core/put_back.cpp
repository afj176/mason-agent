#include "put_back.hpp"

#include <algorithm>
#include <ctime>

namespace mason::put_back {

namespace {

std::optional<std::string> version(const std::optional<std::string>& text, const std::string& blob, const BlobStore& blobs, bool& readable) {
    if (blob.empty()) return text;
    std::optional<std::string> found = blobs.get(blob);
    readable = readable && found.has_value();
    return found;
}

/// A folder that holds no files makes way for one; true when it did.
bool clear_empty(const fs::path& folder) {
    std::error_code failure;
    std::vector<fs::path> inside;
    for (fs::recursive_directory_iterator it(folder, failure), end; !failure && it != end; it.increment(failure)) {
        if (it->is_symlink(failure) || !it->is_directory(failure)) return false;
        inside.push_back(it->path());
    }
    if (failure) return false;
    // Innermost first: fs::remove takes only an empty folder.
    for (auto one = inside.rbegin(); one != inside.rend(); ++one) fs::remove(*one, failure);
    return fs::remove(folder, failure) && !failure;
}

/// Whether a link is on the way to a file, or in its place.
bool behind_link(const Workspace& workspace, const std::string& path) {
    fs::path at = workspace.root();
    for (const std::string& part : split(path, '/', false)) {
        std::error_code failure;
        if (fs::is_symlink(fs::symlink_status(at /= part, failure))) return true;
    }
    return false;
}

/// A file's content now, or nothing when there is no file. Throws when it can't be read.
std::optional<std::string> content(const Workspace& workspace, const std::string& path) {
    std::error_code failure;
    if (fs::is_directory(workspace.resolve(path), failure)) return std::nullopt;
    return workspace.data(path);
}

}  // namespace

std::optional<std::string> before(const FileChange& change, const BlobStore& blobs, bool& readable) { return version(change.before, change.before_blob, blobs, readable); }

std::optional<std::string> after(const FileChange& change, const BlobStore& blobs, bool& readable) {
    return change.after_missing ? std::nullopt : version(change.after, change.after_blob, blobs, readable);
}

std::optional<std::string> begins(const FileChange& change, const BlobStore& blobs, bool& readable) {
    return change.since ? version(change.since->text, change.since->blob, blobs, readable) : before(change, blobs, readable);
}

std::string why_not(const Workspace& workspace, const Turn& turn, const FileChange& change) {
    if (change.lost()) return "its version can't be read from Git";
    if (!change.created() || !change.by_command || change.noted) return "";
    std::tm started{};
    if (!strptime(turn.started.c_str(), "%Y-%m-%dT%H:%M:%SZ", &started)) return "";
    const std::optional<snapshot::Time> made = snapshot::created_at(fs::path(workspace.root()) / change.path);
    return made && *made < snapshot::Time(std::chrono::seconds(timegm(&started))) ? "it was there before the run" : "";
}

std::vector<Step> steps(const Workspace& workspace, const Turn& turn, const BlobStore& blobs, bool redo) {
    std::vector<Step> found;
    for (const FileChange& change : turn.changes) {
        Step step{change.path};
        step.from = begins(change, blobs, step.readable);
        step.to = after(change, blobs, step.readable);
        step.runs = change.executable;
        step.saved = !redo && change.from_saved();
        if (!redo) std::swap(step.from, step.to);
        if (!change.since && (!redo || change.lost())) step.why = why_not(workspace, turn, change);
        found.push_back(std::move(step));
    }
    if (!redo) {
        for (Step& step : unread(turn, blobs)) found.push_back(std::move(step));
    }
    return found;
}

std::vector<Step> unread(const Turn& turn, const BlobStore& blobs) {
    std::vector<Step> found;
    for (const FileChange& file : turn.unread) {
        // A later step of the request changed it again: that record puts it back.
        if (std::any_of(turn.changes.begin(), turn.changes.end(), [&](const FileChange& change) { return change.path == file.path; })) continue;
        Step step{file.path};
        step.from = step.to = before(file, blobs, step.readable);
        found.push_back(std::move(step));
    }
    return found;
}

void mark_undone(Session& session, Turn& turn, bool undone) {
    if (!undone) {
        turn.undo_number.reset();
    } else if (!turn.undone) {
        int last = 0;
        for (const Turn& one : session.turns) last = std::max(last, one.undo_number.value_or(0));
        turn.undo_number = last + 1;
    }
    turn.undone = undone;
}

void follow_design(Session& session, const Workspace& workspace, const Turn& turn, const Moved& moved) {
    const auto among = [](const std::vector<std::string>& paths, const std::string& path) { return std::find(paths.begin(), paths.end(), path) != paths.end(); };
    std::vector<std::string> seen;
    for (size_t at = static_cast<size_t>(&turn - session.turns.data()); at < session.turns.size(); at++) {
        std::vector<FileChange>& design = session.turns[at].design;
        std::erase_if(design, [&](const FileChange& mine) { return among(moved.done, mine.path) || among(moved.same, mine.path); });
        for (FileChange& mine : design) {
            if (!turn.undone || among(seen, mine.path)) continue;
            seen.push_back(mine.path);
            const auto own = std::find_if(turn.changes.begin(), turn.changes.end(), [&](const FileChange& change) { return change.path == mine.path; });
            // It begins later when the user typed in the file first, or when the request's own beginning is in doubt.
            if (own == turn.changes.end() || !own->left(mine.before ? &*mine.before : nullptr, mine.before_blob) || (!own->since && !why_not(workspace, turn, *own).empty())) continue;
            mine.before = own->before;
            mine.before_blob = own->before_blob;
            mine.since = own->since;
        }
    }
}

Turn* undone_last(Session& session) {
    Turn *latest = nullptr, *in_a_row = nullptr;
    bool after_undone = false;
    for (Turn& turn : session.turns) {
        if (turn.changes.empty()) continue;
        if (turn.undone && !after_undone) in_a_row = &turn;
        // Of two with the same number the earlier one comes first: the later one was made on top of it.
        if (turn.undone && turn.undo_number && (!latest || *turn.undo_number > *latest->undo_number)) latest = &turn;
        after_undone = turn.undone;
    }
    return latest ? latest : in_a_row;
}

Moved move(const Workspace& workspace, const std::vector<Step>& steps) {
    enum class End { Same, Done, Conflict, Kept };
    std::vector<End> ends(steps.size(), End::Same);
    std::vector<std::string> why(steps.size());
    std::vector<bool> there(steps.size());
    std::vector<size_t> removals, writes;
    Moved moved;
    const auto act = [&](size_t at, const std::function<void(const fs::path&)>& change) {
        try {
            change(workspace.resolve(steps[at].path));
            ends[at] = End::Done;
        } catch (const std::exception&) {
            std::error_code ignored;
            ends[at] = End::Kept;
            why[at] = fs::is_directory(fs::path(workspace.root()) / steps[at].path, ignored) ? "a folder is in its place" : "it could not be written";
        }
    };
    const auto write = [&](size_t at) {
        act(at, [&](const fs::path& file) {
            std::error_code ignored;
            if (fs::is_directory(file, ignored) && !clear_empty(file)) throw Error("not empty");
            const bool comes_back = !fs::exists(file, ignored);
            workspace.write_data(steps[at].path, *steps[at].to);
            if (comes_back && steps[at].runs) Workspace::let_run(file);
        });
    };
    // Every file is looked at before the first one goes: one may be read through a link to another.
    for (size_t i = 0; i < steps.size(); i++) {
        const Step& step = steps[i];
        std::optional<std::string> current;
        try {
            current = content(workspace, step.path);
        } catch (const std::exception&) {
            ends[i] = End::Conflict;
            continue;
        }
        there[i] = current.has_value();
        if (!step.why.empty()) {
            if (step.to && current == step.to) continue;
            ends[i] = End::Kept;
            why[i] = step.why;
        } else if (!step.readable || (current != step.to && current != step.from)) {
            ends[i] = End::Conflict;
        } else if (current == step.to) {
            continue;
        } else {
            (step.to ? writes : removals).push_back(i);
        }
    }
    for (const size_t i : removals) {
        act(i, [&](const fs::path& file) {
            const bool ran = Workspace::can_run(file);
            fs::remove(file);
            if (ran) moved.ran.push_back(steps[i].path);
        });
    }
    for (const size_t i : writes) write(i);
    // A run may move a file and leave a link to it. What went or was written just now is then what the first path leads
    // to, so that one is looked at again: when its content went with it, it gets it back.
    for (size_t i = 0; i < steps.size(); i++) {
        if (!there[i] || !steps[i].to || !steps[i].readable || ends[i] == End::Kept || !behind_link(workspace, steps[i].path)) continue;
        try {
            const std::optional<std::string> now = content(workspace, steps[i].path);
            if (!now) write(i);
            else if (now != steps[i].to) ends[i] = End::Conflict;
            else if (ends[i] == End::Conflict) ends[i] = End::Same;
        } catch (const std::exception&) {
            ends[i] = End::Conflict;
        }
    }
    for (size_t i = 0; i < steps.size(); i++) {
        if (ends[i] == End::Kept) moved.kept.push_back({steps[i].path, why[i]});
        else (ends[i] == End::Done ? moved.done : ends[i] == End::Same ? moved.same : moved.conflicts).push_back(steps[i].path);
        if (ends[i] == End::Done && steps[i].saved) moved.saved.push_back(steps[i].path);
    }
    return moved;
}

void remember(Session& session, const Moved& moved) {
    for (Turn& turn : session.turns) {
        for (FileChange& change : turn.changes) {
            if (std::find(moved.ran.begin(), moved.ran.end(), change.path) != moved.ran.end()) change.executable = true;
        }
    }
}

void tell(Session& session, const std::string& sentence) {
    std::string& waiting = session.pending_note;
    if (!ends_with(waiting, sentence)) waiting += (waiting.empty() ? "" : "\n\n") + sentence;
}

std::string words(const Reasons& kept) {
    std::string text;
    for (size_t i = 0; i < kept.size() && i < 5; i++) text += (i > 0 ? ", " : "") + kept[i].first + " (" + kept[i].second + ")";
    return text + (kept.size() > 5 ? " and " + std::to_string(kept.size() - 5) + " more" : "");
}

std::string saved_words(const std::vector<std::string>& paths) {
    if (paths.empty()) return "";
    std::vector<std::string> named;
    for (size_t i = 0; i < paths.size() && i < 3; i++) named.push_back(fs::path(paths[i]).filename().string());
    if (paths.size() > 3) named.push_back(std::to_string(paths.size() - 3) + " more");
    const std::string last = named.back();
    named.pop_back();
    return (named.empty() ? "" : join(named, ", ") + " and ") + last + " went back to the version" + (paths.size() == 1 ? "" : "s") + " you saved during the run.";
}

}  // namespace mason::put_back
