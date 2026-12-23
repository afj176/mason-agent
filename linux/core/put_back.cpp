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

}  // namespace

std::optional<std::string> before(const FileChange& change, const BlobStore& blobs, bool& readable) { return version(change.before, change.before_blob, blobs, readable); }

std::optional<std::string> after(const FileChange& change, const BlobStore& blobs, bool& readable) {
    return change.after_missing ? std::nullopt : version(change.after, change.after_blob, blobs, readable);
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
        step.from = before(change, blobs, step.readable);
        step.to = after(change, blobs, step.readable);
        if (!redo) std::swap(step.from, step.to);
        if (!redo || change.lost()) step.why = why_not(workspace, turn, change);
        found.push_back(std::move(step));
    }
    return found;
}

Moved move(const Workspace& workspace, const std::vector<Step>& steps) {
    enum class End { Same, Done, Conflict, Kept };
    std::vector<End> ends(steps.size(), End::Same);
    std::vector<std::string> why(steps.size());
    std::vector<size_t> writes;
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
    for (size_t i = 0; i < steps.size(); i++) {
        const Step& step = steps[i];
        std::optional<std::string> current;
        try {
            std::error_code ignored;
            if (!fs::is_directory(workspace.resolve(step.path), ignored)) current = workspace.data(step.path);
        } catch (const std::exception&) {
            ends[i] = End::Conflict;
            continue;
        }
        if (!step.why.empty()) {
            if (step.to && current == step.to) continue;
            ends[i] = End::Kept;
            why[i] = step.why;
        } else if (!step.readable || (current != step.to && current != step.from)) {
            ends[i] = End::Conflict;
        } else if (current == step.to) {
            continue;
        } else if (step.to) {
            writes.push_back(i);
        } else {
            act(i, [](const fs::path& file) { fs::remove(file); });
        }
    }
    for (const size_t i : writes) {
        act(i, [&](const fs::path& file) {
            std::error_code ignored;
            if (fs::is_directory(file, ignored) && !clear_empty(file)) throw Error("not empty");
            workspace.write_data(steps[i].path, *steps[i].to);
        });
    }
    Moved moved;
    for (size_t i = 0; i < steps.size(); i++) {
        if (ends[i] == End::Kept) moved.kept.push_back({steps[i].path, why[i]});
        else (ends[i] == End::Done ? moved.done : ends[i] == End::Same ? moved.same : moved.conflicts).push_back(steps[i].path);
    }
    return moved;
}

std::string words(const Reasons& kept) {
    std::string text;
    for (size_t i = 0; i < kept.size() && i < 5; i++) text += (i > 0 ? ", " : "") + kept[i].first + " (" + kept[i].second + ")";
    return text + (kept.size() > 5 ? " and " + std::to_string(kept.size() - 5) + " more" : "");
}

}  // namespace mason::put_back
