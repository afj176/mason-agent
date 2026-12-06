#include "keep.hpp"

#include <algorithm>
#include <regex>

#include "harness.hpp"
#include "planning.hpp"
#include "shell.hpp"
#include "workspace.hpp"

namespace mason::keep {

namespace {

const char* const kSettingsFile = "changes.json";

/// One side of a recorded change as bytes: its text, or its blob; nothing for a file that was not there.
std::optional<std::string> side(const std::optional<std::string>& text, const std::string& blob, bool missing, const BlobStore& blobs, bool& readable) {
    if (missing) return std::nullopt;
    if (!blob.empty()) {
        std::optional<std::string> found = blobs.get(blob);
        readable = readable && found.has_value();
        return found;
    }
    return text;
}

std::string fingerprint(const std::optional<std::string>& content) { return content ? sha256_hex(*content).substr(0, 16) : "gone"; }

std::string base(const std::string& path) {
    const size_t slash = path.find_last_of('/');
    return slash == std::string::npos ? path : path.substr(slash + 1);
}

std::string names(const std::vector<std::string>& paths) {
    std::vector<std::string> shown;
    for (size_t i = 0; i < paths.size() && i < 3; i++) shown.push_back(base(paths[i]));
    return join(shown, ", ") + (paths.size() > 3 ? " and " + std::to_string(paths.size() - 3) + " more" : "");
}

/// The plain message for files left alone because someone changed them after Mason did.
std::string conflict_words(const std::vector<std::string>& paths) {
    if (paths.empty()) return "";
    return names(paths) + (paths.size() == 1 ? " changed" : " changed") + " after Mason edited " + (paths.size() == 1 ? "it" : "them") + ", so " +
           (paths.size() == 1 ? "it was" : "they were") + " left alone.";
}

void decide(Session& session, const std::string& path, const std::string& state, const std::string& version) {
    auto found = std::find_if(session.decisions.begin(), session.decisions.end(), [&](const FileDecision& item) { return item.path == path; });
    if (state.empty()) {
        if (found != session.decisions.end()) session.decisions.erase(found);
        return;
    }
    if (found != session.decisions.end()) *found = {path, state, version};
    else session.decisions.push_back({path, state, version});
}

/// A file's merged change from the requests in `turns` that were not undone.
std::vector<File> merge(const Session& session, const fs::path& home, const std::string& only_turn) {
    const BlobStore blobs(home);
    std::vector<File> found;
    for (const Turn& turn : session.turns) {
        if (turn.undone) continue;
        if (!only_turn.empty() && turn.id != only_turn) continue;
        for (const FileChange& change : turn.changes) {
            bool readable = true;
            const std::optional<std::string> after = side(change.after, change.after_blob, change.after_missing, blobs, readable);
            auto existing = std::find_if(found.begin(), found.end(), [&](const File& item) { return item.path == change.path; });
            if (existing == found.end()) {
                File file;
                file.path = change.path;
                file.before = side(change.before, change.before_blob, change.created(), blobs, readable);
                file.created = change.created();
                file.opaque = change.opaque() || !readable;
                found.push_back(std::move(file));
                existing = found.end() - 1;
            } else {
                existing->opaque = existing->opaque || change.opaque() || !readable;
            }
            existing->after = after;
            existing->deleted = change.after_missing;
            existing->by_command = existing->by_command || change.by_command;
            existing->turn = turn.id;
        }
    }
    for (File& file : found) {
        file.version = fingerprint(file.after);
        if (!file.opaque) {
            const DiffCounts counts = diff_counts(file.before, file.after.value_or(""));
            file.added = counts.added;
            file.removed = counts.removed;
        }
        for (const FileDecision& decision : session.decisions) {
            if (decision.path == file.path && decision.version == file.version) file.state = decision.state;
        }
    }
    return found;
}

std::optional<File> find_file(const Session& session, const fs::path& home, const std::string& path) {
    for (File& file : merge(session, home, "")) {
        if (file.path == path) return file;
    }
    return std::nullopt;
}

/// The latest record of a file in requests not undone, which a part-undo updates so the record stays Mason's version.
FileChange* latest_change(Session& session, const std::string& path) {
    for (auto turn = session.turns.rbegin(); turn != session.turns.rend(); ++turn) {
        if (turn->undone) continue;
        for (auto change = turn->changes.rbegin(); change != turn->changes.rend(); ++change) {
            if (change->path == path) return &*change;
        }
    }
    return nullptr;
}

std::vector<std::string> plain_lines(const std::string& text) {
    std::string normalized = replace_all(text, "\r\n", "\n");
    if (!normalized.empty() && normalized.back() == '\n') normalized.pop_back();
    if (normalized.empty()) return {};
    return split(normalized, '\n');
}

std::string first_match(const std::vector<std::string>& lines, const std::regex& pattern, int group) {
    for (const std::string& line : lines) {
        std::smatch match;
        if (std::regex_search(line, match, pattern)) return trim(match[group].str());
    }
    return "";
}

std::string clip(const std::string& text, size_t limit) { return utf8_length(text) <= limit ? text : trim(utf8_prefix(text, limit - 1)) + "…"; }

/// What a part of a diff is, from its changed lines: a function, class, heading, element or rule it touches.
std::string what_part(const std::vector<std::string>& added, const std::vector<std::string>& removed, const std::vector<std::string>& above) {
    // The function or class the part sits in, when the lines just above it declare one.
    for (const std::string& line : above) {
        if (std::regex_search(line, std::regex(R"(^\S)")) && !std::regex_search(line, std::regex(R"((?:function\s+|def\s+|fn\s+|class\s+)[A-Za-z_$])"))) break;
        std::smatch match;
        if (std::regex_search(line, match, std::regex(R"((?:function\s+|def\s+|fn\s+)([A-Za-z_$][\w$]*))"))) return "Function " + match[1].str();
        if (std::regex_search(line, match, std::regex(R"(class\s+([A-Za-z_$][\w$]*))"))) return "Class " + match[1].str();
    }
    for (const std::vector<std::string>* lines : {&added, &removed}) {
        std::string name = first_match(*lines, std::regex(R"((?:function\s+|def\s+|fn\s+)([A-Za-z_$][\w$]*))"), 1);
        if (!name.empty()) return "Function " + name;
        name = first_match(*lines, std::regex(R"(class\s+([A-Za-z_$][\w$]*))"), 1);
        if (!name.empty()) return "Class " + name;
        name = first_match(*lines, std::regex(R"(<h[1-6][^>]*>([^<]{1,60}))"), 1);
        if (!name.empty()) return "Heading “" + clip(name, 40) + "”";
        name = first_match(*lines, std::regex(R"(<(section|nav|header|footer|main|form|canvas|script|style|table)\b)"), 1);
        if (!name.empty()) return "The <" + name + "> element";
        name = first_match(*lines, std::regex(R"(\bid="([^"]{1,40})\")"), 1);
        if (!name.empty()) return "#" + name;
        name = first_match(*lines, std::regex(R"(^\s*([.#]?[A-Za-z][\w-]*(?:[\s>+~:.#-]+[\w-]+)*)\s*\{\s*$)"), 1);
        if (!name.empty()) return "Style " + clip(name, 40);
        name = first_match(*lines, std::regex(R"((?:const|let|var)\s+([A-Za-z_$][\w$]*))"), 1);
        if (!name.empty()) return clip(name, 40);
    }
    if (!added.empty() && removed.empty()) return "New lines";
    if (added.empty() && !removed.empty()) return "Removed lines";
    return "Changed lines";
}

bool is_repository(const Session& session) {
    std::error_code failure;
    return fs::exists(fs::path(session.workspace) / ".git", failure);
}

}  // namespace

std::string key(Mode mode) { return mode == Mode::Ask ? "ask" : mode == Mode::Keep ? "keep" : "review"; }

std::optional<Mode> mode_from(const std::string& given) {
    const std::string text = to_lower(trim(given));
    if (text == "ask") return Mode::Ask;
    if (text == "review") return Mode::Review;
    if (text == "keep") return Mode::Keep;
    return std::nullopt;
}

std::string label(Mode mode) { return mode == Mode::Ask ? "Ask before each edit" : mode == Mode::Keep ? "Keep automatically" : "Review when done"; }

std::string explain(Mode mode) {
    if (mode == Mode::Ask) return "You approve every file before it's written.";
    if (mode == Mode::Keep) return "No review step. Every run can still be undone from its summary.";
    return "Edits land, then you keep or undo each file.";
}

Defaults defaults(const fs::path& home) {
    Defaults found;
    try {
        const json saved = json::parse(read_file(home / kSettingsFile));
        found.mode = mode_from(saved.value("mode", "review")).value_or(Mode::Review);
        found.commit = saved.value("commit", false);
    } catch (const std::exception&) {
    }
    return found;
}

void save_defaults(const fs::path& home, const Defaults& chosen) {
    write_file_atomic(home / kSettingsFile, json{{"mode", key(chosen.mode)}, {"commit", chosen.commit}}.dump(2) + "\n");
}

Mode mode_of(const Session& session, const fs::path& home) {
    if (const std::optional<Mode> chosen = mode_from(session.changes_mode)) return *chosen;
    // A session from before the choice existed: asking before each edit is Ask; otherwise the default, which can't be
    // Ask for a session whose edits already land.
    if (session.permission == Permission::ReviewEdits) return Mode::Ask;
    const Mode fallback = defaults(home).mode;
    return fallback == Mode::Ask ? Mode::Review : fallback;
}

bool commits(const Session& session, const fs::path& home) { return session.commit_after_run.value_or(defaults(home).commit); }

void set_mode(Session& session, Mode mode) {
    session.changes_mode = key(mode);
    if (session.ask_only || session.permission == Permission::ReadOnly) return;
    if (mode == Mode::Ask) session.permission = Permission::ReviewEdits;
    else if (session.permission == Permission::ReviewEdits) session.permission = Permission::WorkspaceEdits;
}

std::vector<File> files(const Session& session, const fs::path& home) { return merge(session, home, ""); }

std::vector<File> files_of(const Session& session, const fs::path& home, const std::string& turn_id) {
    std::vector<File> mine = merge(session, home, turn_id);
    // The decision belongs to the session's version of the file, which a later request may have changed again.
    const std::vector<File> all = merge(session, home, "");
    for (File& file : mine) {
        file.state.clear();
        for (const File& latest : all) {
            if (latest.path == file.path) file.state = latest.state;
        }
    }
    return mine;
}

std::string tally(const std::vector<File>& list) {
    int kept = 0, undone = 0, open = 0;
    for (const File& file : list) {
        if (file.state == "kept") kept++;
        else if (file.state == "undone") undone++;
        else open++;
    }
    return std::to_string(kept) + " kept · " + std::to_string(undone) + " undone · " + std::to_string(open) + " to go. Nothing is final until you commit.";
}

bool has_review(const Session& session, const fs::path& home) {
    if (mode_of(session, home) != Mode::Review) return false;
    for (const File& file : files(session, home)) {
        if (file.state.empty()) return true;
    }
    return false;
}

std::vector<Hunk> hunks(const std::optional<std::string>& before, const std::string& after) {
    const std::vector<DiffLine> rows = diff_lines(before, after);
    std::vector<Hunk> found;
    size_t i = 0;
    while (i < rows.size()) {
        if (rows[i].kind == ' ') { i++; continue; }
        Hunk hunk;
        hunk.first = i;
        size_t last = i;
        size_t j = i;
        // Changed lines separated by two unchanged lines or fewer are one part.
        while (j < rows.size()) {
            if (rows[j].kind != ' ') { last = j; j++; continue; }
            size_t gap = j;
            while (gap < rows.size() && rows[gap].kind == ' ' && gap - j < 3) gap++;
            if (gap < rows.size() && rows[gap].kind != ' ' && gap - j <= 2) { j = gap; continue; }
            break;
        }
        hunk.last = last;
        std::vector<std::string> added, removed;
        int start = 0, end = 0, old_start = 0, old_end = 0;
        for (size_t k = hunk.first; k <= hunk.last; k++) {
            if (rows[k].kind == '-') {
                removed.push_back(rows[k].text);
                if (!old_start) old_start = rows[k].number;
                old_end = rows[k].number;
            } else {
                if (rows[k].kind == '+') added.push_back(rows[k].text);
                if (!start) start = rows[k].number;
                end = rows[k].number;
            }
        }
        if (!start) { start = old_start; end = old_end; }
        hunk.start = start;
        hunk.end = end;
        // The unchanged lines just above, nearest first, up to the first line at the left margin.
        std::vector<std::string> above;
        for (size_t k = hunk.first; k-- > 0 && above.size() < 40;) {
            if (rows[k].kind == '-') continue;
            if (trim(rows[k].text).empty()) continue;
            above.push_back(rows[k].text);
        }
        hunk.what = what_part(added, removed, above);
        hunk.title = hunk.what + " · " + (start == end ? "line " + std::to_string(start) : "lines " + std::to_string(start) + "–" + std::to_string(end));
        found.push_back(std::move(hunk));
        i = last + 1;
    }
    return found;
}

Outcome keep_file(Session& session, const fs::path& home, const std::string& path) {
    Outcome outcome;
    const std::optional<File> file = find_file(session, home, path);
    if (!file) { outcome.message = path + " isn't one of this session's changes."; return outcome; }
    decide(session, path, "kept", file->version);
    outcome.done.push_back(path);
    outcome.message = "Kept " + base(path) + ".";
    return outcome;
}

Outcome keep_all(Session& session, const fs::path& home) {
    Outcome outcome;
    for (const File& file : files(session, home)) {
        if (!file.state.empty()) continue;
        decide(session, file.path, "kept", file.version);
        outcome.done.push_back(file.path);
    }
    outcome.message = outcome.done.empty() ? "Nothing left to keep." : "Kept " + std::to_string(outcome.done.size()) + (outcome.done.size() == 1 ? " file." : " files.");
    return outcome;
}

Outcome undo_file(Session& session, const fs::path& home, const std::string& path) {
    Outcome outcome;
    const std::optional<File> file = find_file(session, home, path);
    if (!file) { outcome.message = path + " isn't one of this session's changes."; return outcome; }
    if (file->state == "undone") { outcome.message = base(path) + " is already put back."; return outcome; }
    const Workspace workspace(session.workspace);
    std::optional<std::string> current;
    bool readable = true;
    try {
        current = workspace.data(path);
    } catch (const std::exception&) {
        readable = false;
    }
    if (!readable || current != file->after || (file->opaque && !file->created && !file->before)) {
        outcome.conflicts.push_back(path);
        outcome.message = conflict_words(outcome.conflicts);
        return outcome;
    }
    if (file->before) workspace.write_data(path, *file->before);
    else workspace.remove(path);
    decide(session, path, "undone", file->version);
    outcome.done.push_back(path);
    outcome.message = (file->created ? "Removed " : "Put back ") + base(path) + ".";
    session.pending_note = "The user undid your changes to " + path + ". Read it again before relying on what you saw earlier.";
    return outcome;
}

Outcome undo_all(Session& session, const fs::path& home) {
    Outcome outcome;
    for (const File& file : files(session, home)) {
        if (!file.state.empty()) continue;
        const Outcome one = undo_file(session, home, file.path);
        outcome.done.insert(outcome.done.end(), one.done.begin(), one.done.end());
        outcome.conflicts.insert(outcome.conflicts.end(), one.conflicts.begin(), one.conflicts.end());
    }
    std::vector<std::string> said;
    if (!outcome.done.empty()) said.push_back("Put back " + std::to_string(outcome.done.size()) + (outcome.done.size() == 1 ? " file." : " files."));
    if (!outcome.conflicts.empty()) said.push_back(conflict_words(outcome.conflicts));
    outcome.message = said.empty() ? "Nothing left to undo." : join(said, " ");
    if (!outcome.done.empty()) session.pending_note = "The user undid your changes to " + names(outcome.done) + ". Read affected files again before relying on what you saw earlier.";
    return outcome;
}

Outcome undo_part(Session& session, const fs::path& home, const std::string& path, size_t index) {
    Outcome outcome;
    const std::optional<File> file = find_file(session, home, path);
    if (!file || file->opaque || !file->after) { outcome.message = "That part can't be undone on its own."; return outcome; }
    const std::vector<Hunk> parts = hunks(file->before, *file->after);
    if (index >= parts.size()) { outcome.message = "That part isn't in the change any more."; return outcome; }
    const Workspace workspace(session.workspace);
    std::optional<std::string> current;
    try {
        current = workspace.data(path);
    } catch (const std::exception&) {
    }
    if (current != file->after) {
        outcome.conflicts.push_back(path);
        outcome.message = conflict_words(outcome.conflicts);
        return outcome;
    }
    // Mason's version with this part as it was: its added lines dropped, its removed lines back.
    const std::vector<DiffLine> rows = diff_lines(file->before, *file->after);
    const Hunk& part = parts[index];
    std::vector<std::string> lines;
    for (size_t i = 0; i < rows.size(); i++) {
        const bool inside = i >= part.first && i <= part.last;
        if (rows[i].kind == ' ' || (rows[i].kind == '+' && !inside) || (rows[i].kind == '-' && inside)) lines.push_back(rows[i].text);
    }
    const std::string ending = file->after->find("\r\n") != std::string::npos ? "\r\n" : "\n";
    std::string text = join(lines, ending);
    const bool trailing = !file->after->empty() ? (file->after->back() == '\n') : (file->before && !file->before->empty() && file->before->back() == '\n');
    if (!text.empty() && trailing) text += ending;
    if (file->before && text == *file->before) return undo_file(session, home, path);
    workspace.write_data(path, text);
    // The record follows: Mason's version is now the file without that part, so the rest can still be kept or undone.
    if (FileChange* change = latest_change(session, path)) {
        change->after = text;
        change->after_blob.clear();
        change->after_missing = false;
    }
    decide(session, path, "", "");
    outcome.done.push_back(path);
    outcome.message = "Undid “" + part.what + "” in " + base(path) + ".";
    session.pending_note = "The user undid part of your change to " + path + " (" + part.title + "). Read it again before relying on what you saw earlier.";
    return outcome;
}

Outcome undo_run(Session& session, const fs::path& home, const std::string& turn_id) {
    Outcome outcome;
    auto turn = std::find_if(session.turns.begin(), session.turns.end(), [&](const Turn& item) { return item.id == turn_id; });
    if (turn == session.turns.end() || turn->changes.empty()) { outcome.message = "That run changed no files."; return outcome; }
    if (turn->undone) { outcome.message = "That run is already undone."; return outcome; }
    const Workspace workspace(session.workspace);
    const BlobStore blobs(home);
    for (const FileChange& change : turn->changes) {
        bool readable = true;
        const std::optional<std::string> before = side(change.before, change.before_blob, change.created(), blobs, readable);
        const std::optional<std::string> after = side(change.after, change.after_blob, change.after_missing, blobs, readable);
        std::optional<std::string> current;
        try {
            current = workspace.data(change.path);
        } catch (const std::exception&) {
            readable = false;
        }
        if (!readable || current != after) {
            outcome.conflicts.push_back(change.path);
            continue;
        }
        if (before) workspace.write_data(change.path, *before);
        else workspace.remove(change.path);
        outcome.done.push_back(change.path);
        decide(session, change.path, "", "");
    }
    turn->undone = true;
    std::vector<std::string> said;
    said.push_back("Undid the run: put back " + std::to_string(outcome.done.size()) + (outcome.done.size() == 1 ? " file." : " files."));
    if (!outcome.conflicts.empty()) said.push_back(conflict_words(outcome.conflicts));
    outcome.message = join(said, " ");
    session.pending_note = "The user undid the file changes of the request \"" + utf8_prefix(turn->request, 200) + "\". Read affected files again before relying on what you saw earlier.";
    return outcome;
}

Outcome commit(const Session& session, const fs::path& home, const Turn& turn) {
    Outcome outcome;
    if (!is_repository(session)) { outcome.message = "Not committed: this project isn't a Git repository."; return outcome; }
    std::vector<std::string> paths;
    for (const File& file : files_of(session, home, turn.id)) {
        if (file.state != "undone") paths.push_back(file.path);
    }
    if (paths.empty()) return outcome;
    const Workspace workspace(session.workspace);
    std::string quoted;
    for (const std::string& path : paths) quoted += " " + shell::quote(path);
    std::string title = trim(replace_all(turn.request, "\n", " "));
    if (utf8_length(title) > 72) title = trim(utf8_prefix(title, 71)) + "…";
    if (title.empty()) title = "Mason's changes";
    // The repository's own hooks and monitors are not started by this.
    const std::string command = "git -c core.hooksPath=/dev/null -c core.fsmonitor= add -A --" + quoted + " && git -c core.hooksPath=/dev/null -c core.fsmonitor= commit -q -m " + shell::quote(title) + " --" + quoted;
    const CommandResult result = shell::run(command, workspace, false, 60);
    if (result.exit_code != 0) {
        outcome.conflicts = paths;
        const std::vector<std::string> said = plain_lines(result.output);
        outcome.message = "Couldn't commit: " + (said.empty() ? std::string("Git stopped") : clip(said.back(), 120));
        return outcome;
    }
    outcome.done = paths;
    outcome.message = "Committed " + std::to_string(paths.size()) + (paths.size() == 1 ? " file." : " files.");
    return outcome;
}

const char* const kHelp =
    "/changes                     list the files this session changed, kept, undone or to go\n"
    "/changes ask|review|keep     when Mason changes files: ask before each edit, review when done, keep automatically\n"
    "/changes commit on|off       also commit after each run\n"
    "/changes keep <file>|all     keep a file's change, or every file not yet decided\n"
    "/changes undo <file>         put a file back as it was before this session\n"
    "/changes undo <file> <part>  undo one part of a file's change (parts are numbered from 1)\n"
    "/changes undo all            put back every file not yet kept\n"
    "/changes undo run            undo the latest run that changed files";

std::string command(const std::string& rest, Session& session, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    std::vector<std::string> args;
    for (const std::string& word : words) {
        if (!trim(word).empty()) args.push_back(trim(word));
    }
    if (args.empty()) {
        const std::vector<File> list = files(session, home);
        std::string text = "When Mason changes files: " + label(mode_of(session, home)) + (commits(session, home) ? " · " + std::string(kCommitLabel) : "");
        if (list.empty()) return text + "\nNo files changed in this session.";
        for (const File& file : list) {
            const std::string mark = file.state == "kept" ? "✓" : file.state == "undone" ? "↺" : "·";
            text += "\n  " + mark + " " + file.path + (file.opaque ? "" : "  +" + std::to_string(file.added) + " −" + std::to_string(file.removed)) + (file.created ? "  new file" : "") +
                    (file.state.empty() ? "" : "  " + file.state);
            if (!file.opaque && file.after && file.state != "undone") {
                const std::vector<Hunk> parts = hunks(file.before, *file.after);
                if (parts.size() > 1) {
                    for (size_t i = 0; i < parts.size(); i++) text += "\n      " + std::to_string(i + 1) + ". " + parts[i].title;
                }
            }
        }
        return text + "\n" + tally(list);
    }
    const std::string verb = to_lower(args[0]);
    if (const std::optional<Mode> mode = mode_from(verb); mode && args.size() == 1) {
        set_mode(session, *mode);
        return "When Mason changes files: " + label(*mode) + ". " + explain(*mode);
    }
    if (verb == "commit" && args.size() == 2 && (to_lower(args[1]) == "on" || to_lower(args[1]) == "off")) {
        session.commit_after_run = to_lower(args[1]) == "on";
        return std::string(kCommitLabel) + ": " + (*session.commit_after_run ? "on." : "off.");
    }
    if (verb == "keep" && args.size() == 2) return (to_lower(args[1]) == "all" ? keep_all(session, home) : keep_file(session, home, args[1])).message;
    if (verb == "undo" && args.size() == 2 && to_lower(args[1]) == "run") {
        for (auto turn = session.turns.rbegin(); turn != session.turns.rend(); ++turn) {
            if (!turn->undone && !turn->changes.empty()) return undo_run(session, home, turn->id).message;
        }
        return "No run with changes to undo.";
    }
    if (verb == "undo" && args.size() == 2 && to_lower(args[1]) == "all") return undo_all(session, home).message;
    if (verb == "undo" && args.size() == 2) return undo_file(session, home, args[1]).message;
    if (verb == "undo" && args.size() == 3) {
        const std::string& number = args[2];
        if (number.empty() || number.size() > 4 || number.find_first_not_of("0123456789") != std::string::npos || std::stoi(number) < 1) return kHelp;
        return undo_part(session, home, args[1], static_cast<size_t>(std::stoi(number) - 1)).message;
    }
    return kHelp;
}

}  // namespace mason::keep
