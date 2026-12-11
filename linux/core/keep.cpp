#include "keep.hpp"

#include <algorithm>
#include <regex>
#include <set>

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
    // Review and Keep are the "Review changes when done" switch and leave the access level alone (docs/design/access.md).
    // Ask, the older word, is the Ask before changes level.
    if (mode != Mode::Ask || session.ask_only || session.permission == Permission::ReadOnly) return;
    session.permission = Permission::ReviewEdits;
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

std::string commit_message(const std::string& answer, const std::vector<File>& files) {
    // The subject: the answer's first sentence, as a short summary ("Fixed the total in calc.py"), when it says
    // something; otherwise what happened to the files ("Add hello.txt").
    std::string first;
    for (const std::string& raw : split(answer, '\n')) {
        std::string line = trim(raw);
        while (!line.empty() && (line[0] == '#' || line[0] == '-' || line[0] == '*' || line[0] == '>')) line = trim(line.substr(1));
        if (!line.empty()) { first = line; break; }
    }
    first = replace_all(replace_all(first, "**", ""), "`", "");
    static const std::regex sentence_end(R"([.!?](\s|$))");
    std::smatch end;
    if (std::regex_search(first, end, sentence_end)) first = first.substr(0, static_cast<size_t>(end.position(0)));
    static const std::regex speaker(R"(^(I've|I have|I)\s+)", std::regex::icase);
    first = std::regex_replace(first, speaker, "");
    if (!first.empty() && first[0] >= 'a' && first[0] <= 'z') first[0] = static_cast<char>(first[0] - 'a' + 'A');
    const size_t words = split(trim(first), ' ', false).size();
    std::string subject;
    if (words >= 3) {
        subject = first;
    } else {
        std::vector<std::string> added, removed, changed;
        for (const File& file : files) (file.created ? added : file.deleted ? removed : changed).push_back(fs::path(file.path).filename().string());
        std::vector<std::string> parts;
        const auto said = [](const std::string& verb, const std::vector<std::string>& names) {
            return verb + " " + (names.size() <= 3 ? join(names, ", ") : names[0] + ", " + names[1] + " and " + std::to_string(names.size() - 2) + " more");
        };
        if (!changed.empty()) parts.push_back(said("Update", changed));
        if (!added.empty()) parts.push_back(said(parts.empty() ? "Add" : "add", added));
        if (!removed.empty()) parts.push_back(said(parts.empty() ? "Remove" : "remove", removed));
        subject = join(parts, "; ");
    }
    if (subject.empty()) subject = "Mason's changes";
    subject = clip(subject, 72);
    std::string body;
    for (size_t i = 0; i < files.size() && i < 20; i++) body += "\n- " + files[i].path;
    if (files.size() > 20) body += "\n- and " + std::to_string(files.size() - 20) + " more";
    return subject + "\n\nChanged by Mason:" + body + "\n";
}

Outcome commit(const Session& session, const fs::path& home, const Turn& turn) {
    Outcome outcome;
    if (!is_repository(session)) { outcome.message = "Not committed: this project isn't a Git repository."; return outcome; }
    // The files this run changed, its commands' included, as the run left them (docs/design/agent-loop.md §10).
    std::vector<File> chosen;
    for (const File& file : files_of(session, home, turn.id)) {
        if (file.state != "undone") chosen.push_back(file);
    }
    if (chosen.empty()) return outcome;
    const Workspace workspace(session.workspace);
    // A separate index holds HEAD plus Mason's version of each file, so an edit the user made meanwhile (in these files
    // or any other, staged or not) is never committed. git commit itself runs, so the repository's hooks, signing,
    // identity and the user's other settings apply (sandboxed commands cannot plant .git/hooks); only the file monitor
    // is not started.
    const fs::path scratch = home / "tmp" / ("commit-" + new_id().substr(0, 12));
    fs::create_directories(scratch);
    struct Cleanup {
        fs::path folder;
        ~Cleanup() { std::error_code ignored; fs::remove_all(folder, ignored); }
    } cleanup{scratch};
    std::string script = "set -e\ng() { git -c core.fsmonitor= \"$@\"; }\nexport GIT_INDEX_FILE=" + shell::quote((scratch / "index").string()) +
                         "\ng read-tree HEAD 2>/dev/null || g read-tree --empty\n";
    std::vector<std::string> paths;
    for (size_t i = 0; i < chosen.size(); i++) {
        const File& file = chosen[i];
        const std::string path = shell::quote(file.path);
        paths.push_back(file.path);
        if (file.deleted || (!file.after && !file.opaque)) {
            script += "g update-index --force-remove -- " + path + "\n";
            continue;
        }
        std::string source = path;
        if (file.after) {
            const fs::path copy = scratch / ("file-" + std::to_string(i));
            write_file_atomic(copy, *file.after);
            source = shell::quote(copy.string());
        }
        script += "blob=$(g hash-object -w --path=" + path + " -- " + source + ")\n"
                  "mode=$(g ls-files -s -- " + path + " | cut -c1-6)\n"
                  "if [ -z \"$mode\" ]; then if [ -x " + path + " ]; then mode=100755; else mode=100644; fi; fi\n"
                  "g update-index --add --cacheinfo \"$mode,$blob,\"" + path + "\n";
    }
    write_file_atomic(scratch / "message", commit_message(turn.answer, chosen));
    std::string quoted;
    for (const std::string& path : paths) quoted += " " + shell::quote(path);
    script += "g commit -q -F " + shell::quote((scratch / "message").string()) + "\nunset GIT_INDEX_FILE\ng reset -q --" + quoted + " >/dev/null 2>&1 || true\n";
    const fs::path script_file = scratch / "commit.sh";
    write_file_atomic(script_file, script);
    const CommandResult result = shell::run("sh " + shell::quote(script_file.string()), workspace, false, 120);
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

// ---- Changes: This run · Whole session · Not committed ----

std::string filter_key(Filter filter) { return filter == Filter::ThisRun ? "run" : filter == Filter::NotCommitted ? "git" : "session"; }
std::string filter_label(Filter filter) { return filter == Filter::ThisRun ? "This run" : filter == Filter::NotCommitted ? "Not committed" : "Whole session"; }

std::optional<Filter> filter_from(const std::string& given) {
    const std::string text = to_lower(trim(given));
    if (text == "run" || text == "this run") return Filter::ThisRun;
    if (text == "session" || text == "whole session" || text == "all") return Filter::WholeSession;
    if (text == "git" || text == "not committed" || text == "uncommitted") return Filter::NotCommitted;
    return std::nullopt;
}

bool in_git(const Session& session) { return is_repository(session); }

namespace {
/// The latest request, when it changed files and was not undone.
const Turn* latest_run(const Session& session) {
    if (session.turns.empty()) return nullptr;
    const Turn& last = session.turns.back();
    return last.changes.empty() || last.undone ? nullptr : &last;
}
}  // namespace

Filter default_filter(const Session& session) { return latest_run(session) ? Filter::ThisRun : Filter::WholeSession; }

std::vector<File> uncommitted(const Session& session, const fs::path& home) {
    std::vector<File> found;
    if (!is_repository(session)) return found;
    const Workspace workspace(session.workspace);
    const CommandResult status = shell::run("git -c core.fsmonitor= status --porcelain=v1 -z --untracked-files=all", workspace, false, 30);
    if (status.exit_code != 0) return found;
    const std::vector<File> mine = merge(session, home, "");
    std::vector<std::string> fields;
    std::string field;
    for (char c : status.output) {
        if (c == '\0') { fields.push_back(field); field.clear(); }
        else field += c;
    }
    if (!field.empty()) fields.push_back(field);
    for (size_t i = 0; i < fields.size() && found.size() < 200; i++) {
        const std::string& entry = fields[i];
        if (entry.size() < 4) continue;
        const std::string code = entry.substr(0, 2);
        const std::string path = entry.substr(3);
        // A rename names the old path in the next field.
        if (code[0] == 'R' || code[0] == 'C') i++;
        if (!path.empty() && path.back() == '/') continue;
        File file;
        file.path = path;
        const bool untracked = code == "??" || code[0] == 'A';
        if (!untracked) {
            const CommandResult head = shell::run("git -c core.fsmonitor= show " + shell::quote("HEAD:" + path), workspace, false, 30);
            if (head.exit_code == 0 && !head.truncated) file.before = head.output;
            else if (head.exit_code == 0) file.opaque = true;
        }
        file.created = !file.before && !file.opaque;
        try {
            file.after = workspace.data(path);
        } catch (const std::exception&) {
            file.opaque = true;
        }
        file.deleted = !file.after && !file.opaque;
        const auto is_binary = [](const std::optional<std::string>& text) { return text && text->find('\0') != std::string::npos; };
        if (is_binary(file.before) || is_binary(file.after) || (file.after && file.after->size() > 2'000'000)) file.opaque = true;
        if (!file.opaque) {
            const DiffCounts counts = diff_counts(file.before, file.after.value_or(""));
            file.added = counts.added;
            file.removed = counts.removed;
        }
        file.version = fingerprint(file.after);
        const auto own = std::find_if(mine.begin(), mine.end(), [&](const File& item) { return item.path == path; });
        if (own != mine.end()) {
            file.state = own->state;
            file.turn = own->turn;
            file.by_command = own->by_command;
        } else {
            file.outside = true;
        }
        found.push_back(std::move(file));
    }
    return found;
}

std::vector<File> filtered(const Session& session, const fs::path& home, Filter filter) {
    if (filter == Filter::NotCommitted) return uncommitted(session, home);
    if (filter == Filter::ThisRun) {
        const Turn* run = latest_run(session);
        return run ? files_of(session, home, run->id) : std::vector<File>{};
    }
    return files(session, home);
}

std::string short_request(const std::string& request, size_t limit) {
    std::string line = trim(replace_all(replace_all(request, "\r\n", " "), "\n", " "));
    while (line.find("  ") != std::string::npos) line = replace_all(line, "  ", " ");
    if (utf8_length(line) <= limit) return line;
    // Cut at the last whole word when one ends past the middle, so a word is not split.
    std::string cut = utf8_prefix(line, limit);
    const size_t space = cut.find_last_of(' ');
    if (space != std::string::npos && utf8_length(cut.substr(0, space)) > limit / 2) cut = cut.substr(0, space);
    return trim(cut) + "…";
}

namespace {
std::string count_files(size_t count) { return std::to_string(count) + (count == 1 ? " file" : " files"); }
}  // namespace

std::string filter_caption(const Session& session, Filter filter, size_t count) {
    if (filter == Filter::ThisRun) {
        const Turn* run = latest_run(session);
        if (!run) return "The latest request changed no files";
        return "From “" + short_request(run->request) + "” · " + count_files(count);
    }
    if (filter == Filter::NotCommitted) return "Git's working tree against the last commit · " + count_files(count);
    return "Every change in this session · " + count_files(count);
}

std::string filter_footer(const Session& session, const fs::path& home, Filter filter, const std::vector<File>& shown) {
    size_t open = 0;
    for (const File& file : shown) {
        if (file.state.empty() && !file.outside) open++;
    }
    const std::string to_go = open == 0 ? "Nothing left to review." : std::to_string(open) + " to go.";
    if (filter == Filter::NotCommitted) {
        size_t outside = 0;
        for (const File& file : shown) outside += file.outside ? 1 : 0;
        if (outside == 0) return to_go;
        return to_go + " " + (outside == shown.size() ? std::string("None of these") : std::to_string(outside) + " of these") + " came from outside this session.";
    }
    if (filter == Filter::WholeSession) return tally(shown);
    std::vector<File> earlier;
    for (const File& file : files(session, home)) {
        if (std::none_of(shown.begin(), shown.end(), [&](const File& item) { return item.path == file.path; })) earlier.push_back(file);
    }
    if (earlier.empty()) return to_go + " Nothing is final until you commit.";
    const bool all_kept = std::all_of(earlier.begin(), earlier.end(), [](const File& file) { return file.state == "kept"; });
    size_t runs = 0;
    for (size_t i = 0; i + 1 < session.turns.size(); i++) runs += !session.turns[i].changes.empty() && !session.turns[i].undone ? 1 : 0;
    const std::string from = runs == 1 ? "from the first run" : "from earlier runs";
    const std::string files_word = earlier.size() == 1 ? "The 1 file " : "The " + std::to_string(earlier.size()) + " files ";
    return to_go + " " + files_word + from + (all_kept ? (earlier.size() == 1 ? " was kept earlier" : " were kept earlier") : "") + " — see " + (earlier.size() == 1 ? "it" : "them") +
           " under Whole session.";
}

Outcome keep_these(Session& session, const fs::path& home, const std::vector<std::string>& paths) {
    Outcome outcome;
    for (const File& file : files(session, home)) {
        if (!file.state.empty() || std::find(paths.begin(), paths.end(), file.path) == paths.end()) continue;
        decide(session, file.path, "kept", file.version);
        outcome.done.push_back(file.path);
    }
    outcome.message = outcome.done.empty() ? "Nothing left to keep." : "Kept " + count_files(outcome.done.size()) + ".";
    return outcome;
}

Outcome undo_these(Session& session, const fs::path& home, const std::vector<std::string>& paths) {
    Outcome outcome;
    for (const File& file : files(session, home)) {
        if (!file.state.empty() || std::find(paths.begin(), paths.end(), file.path) == paths.end()) continue;
        const Outcome one = undo_file(session, home, file.path);
        outcome.done.insert(outcome.done.end(), one.done.begin(), one.done.end());
        outcome.conflicts.insert(outcome.conflicts.end(), one.conflicts.begin(), one.conflicts.end());
    }
    std::vector<std::string> said;
    if (!outcome.done.empty()) said.push_back("Put back " + count_files(outcome.done.size()) + ".");
    if (!outcome.conflicts.empty()) said.push_back(conflict_words(outcome.conflicts));
    outcome.message = said.empty() ? "Nothing left to undo." : join(said, " ");
    if (!outcome.done.empty()) session.pending_note = "The user undid your changes to " + names(outcome.done) + ". Read affected files again before relying on what you saw earlier.";
    return outcome;
}

std::string panel_from_saved(const std::string& saved) {
    const std::string text = to_lower(trim(saved));
    if (text == "changes" || text == "files" || text == "plan" || text == "website" || text == "design") return text;
    if (text == "preview") return "website";
    return "changes";
}

// ---- Rewind to here ----

std::optional<Rewind> rewind_from(const std::string& word) {
    const std::string text = to_lower(trim(word));
    if (text.empty() || text == "both" || text == "b" || text == "all" || text == "files and conversation") return Rewind::Both;
    if (text == "files" || text == "file" || text == "f" || text == "files only") return Rewind::Files;
    if (text == "conversation" || text == "c" || text == "chat" || text == "conversation only") return Rewind::Conversation;
    return std::nullopt;
}

std::string RewindPlan::detail(Rewind what) const {
    if (what == Rewind::Files) return "Keep the conversation, put the files back";
    if (what == Rewind::Conversation) return "Keep the files as they are now";
    const std::string undo = files.empty() ? "No files to undo" : "Undo " + count_files(files.size());
    return undo + " and remove " + std::to_string(replies) + (replies == 1 ? " reply" : " replies");
}

std::optional<RewindPlan> rewind_plan(const Session& session, const fs::path& home, size_t turn) {
    if (turn >= session.turns.size()) return std::nullopt;
    RewindPlan plan;
    plan.turn = turn;
    plan.request = session.turns[turn].request;
    plan.quote = "“" + short_request(plan.request) + "” and everything after it.";
    plan.replies = static_cast<int>(session.turns.size() - turn);
    const BlobStore blobs(home);
    // Each file goes from the version before the first of these requests touched it to the latest one.
    std::vector<std::pair<RewindFile, std::pair<std::optional<std::string>, std::optional<std::string>>>> sides;
    for (size_t i = turn; i < session.turns.size(); i++) {
        const Turn& item = session.turns[i];
        if (item.undone) continue;
        for (const FileChange& change : item.changes) {
            bool readable = true;
            const std::optional<std::string> after = side(change.after, change.after_blob, change.after_missing, blobs, readable);
            auto existing = std::find_if(sides.begin(), sides.end(), [&](const auto& entry) { return entry.first.path == change.path; });
            if (existing == sides.end()) {
                RewindFile file;
                file.path = change.path;
                file.created = change.created();
                file.opaque = change.opaque() || !readable;
                sides.push_back({file, {side(change.before, change.before_blob, change.created(), blobs, readable), after}});
            } else {
                existing->first.opaque = existing->first.opaque || change.opaque() || !readable;
                existing->second.second = after;
            }
        }
    }
    for (auto& [file, versions] : sides) {
        if (!file.opaque) {
            const DiffCounts counts = diff_counts(versions.first, versions.second.value_or(""));
            file.added = counts.added;
            file.removed = counts.removed;
        }
        plan.files.push_back(file);
    }
    return plan;
}

namespace {

/// Where request `turn`'s own message starts in the conversation: the user message that carries its text, counted from
/// the end so a request typed twice finds the right one. Nothing when compaction folded it into a summary.
std::optional<size_t> request_message(const Session& session, size_t turn) {
    const std::string request = trim(session.turns[turn].request);
    if (request.empty()) return std::nullopt;
    size_t later = 0;
    for (size_t i = turn + 1; i < session.turns.size(); i++) later += trim(session.turns[i].request) == request ? 1 : 0;
    for (size_t i = session.messages.size(); i-- > 0;) {
        const ChatMessage& message = session.messages[i];
        if (message.role != "user") continue;
        const std::string content = trim(message.content);
        if (content != request && !ends_with(content, "\n\n" + request) && !ends_with(content, request)) continue;
        if (later == 0) return i;
        later--;
    }
    return std::nullopt;
}

/// Takes request `turn` and every later one out of the session: their messages, steps and turns.
void drop_turns(Session& session, size_t turn) {
    // The first of these requests (or a later one) whose message is still in the conversation marks where it is cut.
    std::optional<size_t> cut;
    for (size_t i = turn; i < session.turns.size() && !cut; i++) cut = request_message(session, i);
    if (cut) {
        session.messages.erase(session.messages.begin() + static_cast<std::ptrdiff_t>(*cut), session.messages.end());
    } else {
        // Compaction folded these requests into its summary: only the instructions are kept, so nothing of them is left.
        const bool system = !session.messages.empty() && session.messages.front().role == "system";
        session.messages.erase(session.messages.begin() + (system ? 1 : 0), session.messages.end());
    }
    const size_t first = std::min(session.turns[turn].first_activity, session.activities.size());
    std::set<std::string> gone;
    for (size_t i = first; i < session.activities.size(); i++) gone.insert(session.activities[i].id);
    session.activities.erase(session.activities.begin() + static_cast<std::ptrdiff_t>(first), session.activities.end());
    session.caught.erase(std::remove_if(session.caught.begin(), session.caught.end(), [&](const Caught& entry) { return !entry.activity_id.empty() && gone.count(entry.activity_id); }), session.caught.end());
    session.turns.erase(session.turns.begin() + static_cast<std::ptrdiff_t>(turn), session.turns.end());
    // Decisions about files no request still changes go with them.
    std::set<std::string> still;
    for (const Turn& item : session.turns) {
        for (const FileChange& change : item.changes) still.insert(change.path);
    }
    session.decisions.erase(std::remove_if(session.decisions.begin(), session.decisions.end(), [&](const FileDecision& decision) { return !still.count(decision.path); }), session.decisions.end());
    session.ending.reset();
    session.repeat_stop.reset();
    session.suggested_note.clear();
    session.prompt_tokens = 0;
    session.state = "Ready";
    session.detail.clear();
}

}  // namespace

Outcome rewind(Session& session, const fs::path& home, size_t turn, Rewind what) {
    Outcome outcome;
    if (turn >= session.turns.size()) { outcome.message = "There is no such message to rewind to."; return outcome; }
    const std::string request = session.turns[turn].request;
    if (what != Rewind::Conversation) {
        // Newest first, so each request's files go back to what the one before it left.
        for (size_t i = session.turns.size(); i-- > turn;) {
            if (session.turns[i].undone || session.turns[i].changes.empty()) continue;
            const Outcome one = undo_run(session, home, session.turns[i].id);
            for (const std::string& path : one.done) {
                if (std::find(outcome.done.begin(), outcome.done.end(), path) == outcome.done.end()) outcome.done.push_back(path);
            }
            for (const std::string& path : one.conflicts) {
                if (std::find(outcome.conflicts.begin(), outcome.conflicts.end(), path) == outcome.conflicts.end()) outcome.conflicts.push_back(path);
            }
        }
        // A file put back by one request and left alone by an earlier one is still changed: it is named, not counted.
        outcome.done.erase(std::remove_if(outcome.done.begin(), outcome.done.end(), [&](const std::string& path) {
            return std::find(outcome.conflicts.begin(), outcome.conflicts.end(), path) != outcome.conflicts.end();
        }), outcome.done.end());
    }
    if (what != Rewind::Files) drop_turns(session, turn);
    std::vector<std::string> said;
    if (what == Rewind::Files) said.push_back(outcome.done.empty() ? "No files to put back." : "Put back " + count_files(outcome.done.size()) + ".");
    else if (what == Rewind::Conversation) said.push_back("Rewound the conversation to before “" + short_request(request) + "”. The files are as they were.");
    else said.push_back("Rewound to before “" + short_request(request) + "”" + (outcome.done.empty() ? "." : " and put back " + count_files(outcome.done.size()) + "."));
    if (!outcome.conflicts.empty()) said.push_back(conflict_words(outcome.conflicts));
    outcome.message = join(said, " ");
    // What the model is told with the next request.
    if (what == Rewind::Conversation && session.turns.size() == turn) {
        session.pending_note = "The user rewound the conversation to an earlier point but kept the files as they are now. Read files again before relying on what you saw earlier.";
    } else if (what == Rewind::Files) {
        session.pending_note = "The user put the files back as they were before the request \"" + utf8_prefix(request, 200) + "\". Read affected files again before relying on what you saw earlier.";
    } else if (!outcome.conflicts.empty()) {
        session.pending_note = "These files were changed outside Mason and kept as they are: " + names(outcome.conflicts) + ". Read them before relying on them.";
    } else {
        session.pending_note.clear();
    }
    return outcome;
}

std::vector<std::pair<std::string, std::string>> rewind_choices(const Session& session, const fs::path& home) {
    std::vector<std::pair<std::string, std::string>> found;
    for (const Turn& turn : session.turns) {
        size_t files = 0;
        if (!turn.undone) {
            std::set<std::string> paths;
            for (const FileChange& change : turn.changes) paths.insert(change.path);
            files = paths.size();
        }
        found.push_back({short_request(turn.request, 36), files == 0 ? "" : count_files(files)});
    }
    (void)home;
    return found;
}

const char* const kHelp =
    "/changes                     list the files this session changed, kept, undone or to go\n"
    "/changes review|keep         review changes when done, or keep them automatically (every run can still be undone)\n"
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
        std::string text = std::string(kReviewLabel) + ": " + (mode_of(session, home) != Mode::Keep ? "on" : "off") + " · " + kCommitLabel + ": " + (commits(session, home) ? "on" : "off");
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
        if (*mode == Mode::Ask) return "Ask before changes: you OK each edit and each command.";
        return std::string(kReviewLabel) + ": " + (*mode == Mode::Review ? "on. " : "off. ") + explain(*mode);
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
