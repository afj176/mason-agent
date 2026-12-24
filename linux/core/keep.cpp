#include "keep.hpp"

#include <algorithm>
#include <map>
#include <set>
#include <thread>

#include "git_state.hpp"
#include "harness.hpp"
#include "other_changes.hpp"
#include "own_git.hpp"
#include "planning.hpp"
#include "put_back.hpp"
#include "turn_places.hpp"
#include "workspace.hpp"
#include "rx.hpp"
#include "saved_file.hpp"

namespace mason::keep {

namespace {

const char* const kSettingsFile = "changes.json";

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

/// What an undo says of the files that did not go back to what they were before Mason's changes.
std::vector<std::string> left_words(const Outcome& outcome) {
    std::vector<std::string> said;
    if (!outcome.saved.empty()) said.push_back(put_back::saved_words(outcome.saved));
    if (!outcome.conflicts.empty()) said.push_back(conflict_words(outcome.conflicts));
    if (!outcome.kept.empty()) said.push_back("Could not be put back: " + put_back::words(outcome.kept) + ".");
    return said;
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

/// A file's merged change from the requests that were not undone, from request number `first` on, and (`design`) from what
/// the user did in the Design tab after them. It begins at the version the user last edited (docs/design/review-fixes.md
/// §2): where a request found the file other than the one before had left it.
std::vector<File> merge(const Session& session, const fs::path& home, const std::string& only_turn, size_t first = 0, bool design = true) {
    const BlobStore blobs(home);
    std::vector<File> found;
    std::map<std::string, const FileChange*> last;
    for (size_t at = first; at < session.turns.size(); at++) {
        const Turn& turn = session.turns[at];
        if (!only_turn.empty() && turn.id != only_turn) continue;
        for (const FileChange* listed : turn.listed(design)) {
            const FileChange& change = *listed;
            bool readable = true;
            const std::optional<std::string> after = put_back::after(change, blobs, readable);
            auto existing = std::find_if(found.begin(), found.end(), [&](const File& item) { return item.path == change.path; });
            const FileChange*& previous = last[change.path];
            if (!previous || change.since || !previous->left(change.before ? &*change.before : nullptr, change.before_blob)) {
                File file;
                file.path = change.path;
                file.before = put_back::begins(change, blobs, file.before_read);
                file.saved = change.from_saved();
                file.created = !file.before && file.before_read;
                file.opaque = !(change.since ? change.since->blob : change.before_blob).empty();
                file.began = change.yours ? "" : turn.id;
                if (existing != found.end()) *existing = std::move(file);
                else existing = found.insert(found.end(), std::move(file));
            }
            previous = &change;
            existing->opaque = existing->opaque || !change.after_blob.empty() || !readable;
            existing->after = after;
            existing->after_read = readable;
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
        for (std::vector<FileChange>* made : {&turn->design, &turn->changes}) {
            if (made == &turn->changes && turn->undone) continue;
            for (auto change = made->rbegin(); change != made->rend(); ++change) {
                if (change->path == path) return &*change;
            }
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

std::string first_match(const std::vector<std::string>& lines, const rx::regex& pattern, int group) {
    for (const std::string& line : lines) {
        rx::smatch match;
        if (rx::regex_search(line, match, pattern)) return trim(match[group].str());
    }
    return "";
}

std::string clip(const std::string& text, size_t limit) { return utf8_length(text) <= limit ? text : trim(utf8_prefix(text, limit - 1)) + "…"; }

/// What a part of a diff is, from its changed lines: a function, class, heading, element or rule it touches.
std::string what_part(const std::vector<std::string>& added, const std::vector<std::string>& removed, const std::vector<std::string>& above) {
    // The function or class the part sits in, when the lines just above it declare one.
    for (const std::string& line : above) {
        if (rx::regex_search(line, rx::regex(R"(^\S)")) && !rx::regex_search(line, rx::regex(R"((?:function\s+|def\s+|fn\s+|class\s+)[A-Za-z_$])"))) break;
        rx::smatch match;
        if (rx::regex_search(line, match, rx::regex(R"((?:function\s+|def\s+|fn\s+)([A-Za-z_$][\w$]*))"))) return "Function " + match[1].str();
        if (rx::regex_search(line, match, rx::regex(R"(class\s+([A-Za-z_$][\w$]*))"))) return "Class " + match[1].str();
    }
    for (const std::vector<std::string>* lines : {&added, &removed}) {
        std::string name = first_match(*lines, rx::regex(R"((?:function\s+|def\s+|fn\s+)([A-Za-z_$][\w$]*))"), 1);
        if (!name.empty()) return "Function " + name;
        name = first_match(*lines, rx::regex(R"(class\s+([A-Za-z_$][\w$]*))"), 1);
        if (!name.empty()) return "Class " + name;
        name = first_match(*lines, rx::regex(R"(<h[1-6][^>]*>([^<]{1,60}))"), 1);
        if (!name.empty()) return "Heading “" + clip(name, 40) + "”";
        name = first_match(*lines, rx::regex(R"(<(section|nav|header|footer|main|form|canvas|script|style|table)\b)"), 1);
        if (!name.empty()) return "The <" + name + "> element";
        name = first_match(*lines, rx::regex(R"(\bid="([^"]{1,40})\")"), 1);
        if (!name.empty()) return "#" + name;
        name = first_match(*lines, rx::regex(R"(^\s*([.#]?[A-Za-z][\w-]*(?:[\s>+~:.#-]+[\w-]+)*)\s*\{\s*$)"), 1);
        if (!name.empty()) return "Style " + clip(name, 40);
        name = first_match(*lines, rx::regex(R"((?:const|let|var)\s+([A-Za-z_$][\w$]*))"), 1);
        if (!name.empty()) return clip(name, 40);
    }
    if (!added.empty() && removed.empty()) return "New lines";
    if (added.empty() && !removed.empty()) return "Removed lines";
    return "Changed lines";
}

bool is_repository(const Session& session) { return git_state::is_repository(session.workspace); }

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

namespace {
constexpr const char* kSettings = "The settings for reviewing changes";
Defaults defaults_from(const json& given) {
    const json saved = saved_file::object(given);
    return {mode_from(saved.value("mode", "review")).value_or(Mode::Review), saved.value("commit", false)};
}
}  // namespace

Defaults defaults(const fs::path& home) { return saved_file::read_or_nothing(home / kSettingsFile, defaults_from); }

std::string defaults_problem(const fs::path& home) { return saved_file::problem(home / kSettingsFile, kSettings, defaults_from); }

void save_defaults(const fs::path& home, const Defaults& chosen) {
    saved_file::write(home / kSettingsFile, json{{"mode", key(chosen.mode)}, {"commit", chosen.commit}}.dump(2) + "\n", kSettings, defaults_from);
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

std::vector<File> files_of(const Session& session, const fs::path& home, const std::string& turn_id, bool design) {
    std::vector<File> mine = merge(session, home, turn_id, 0, design);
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

namespace {

/// Puts these files back as they were before the session first changed them, all in one go. `steps`: what is looked at
/// besides them.
Outcome put_files_back(Session& session, const std::vector<File>& chosen, std::vector<put_back::Step> steps = {}) {
    const Workspace workspace(session.workspace);
    for (const File& file : chosen) {
        put_back::Step step{file.path, file.after, file.before};
        step.readable = file.before_read && file.after_read;
        step.saved = file.saved;
        for (const Turn& turn : session.turns) {
            if (turn.id != file.began) continue;
            const auto first = std::find_if(turn.changes.begin(), turn.changes.end(), [&](const FileChange& change) { return change.path == file.path; });
            if (first != turn.changes.end() && !first->since) step.why = put_back::why_not(workspace, turn, *first);
        }
        if (const FileChange* last = latest_change(session, file.path)) step.runs = last->executable;
        steps.push_back(std::move(step));
    }
    const put_back::Moved moved = put_back::move(workspace, steps);
    put_back::remember(session, moved);
    for (const File& file : chosen) {
        for (const std::vector<std::string>* back : {&moved.done, &moved.same}) {
            if (std::find(back->begin(), back->end(), file.path) != back->end()) decide(session, file.path, "undone", file.version);
        }
    }
    return {moved.done, moved.conflicts, "", moved.kept, moved.saved};
}

/// The same for several files, with what to say of them.
Outcome undo_several(Session& session, const std::vector<File>& chosen, std::vector<put_back::Step> besides = {}) {
    Outcome outcome = put_files_back(session, chosen, std::move(besides));
    std::vector<std::string> said = left_words(outcome);
    if (!outcome.done.empty()) said.insert(said.begin(), "Put back " + std::to_string(outcome.done.size()) + (outcome.done.size() == 1 ? " file." : " files."));
    outcome.message = said.empty() ? "Nothing left to undo." : join(said, " ");
    if (!outcome.done.empty()) put_back::tell(session, "The user undid your changes to " + names(outcome.done) + ". Read affected files again before relying on what you saw earlier.");
    return outcome;
}

}  // namespace

Outcome undo_file(Session& session, const fs::path& home, const std::string& path) {
    Outcome outcome;
    const std::optional<File> file = find_file(session, home, path);
    if (!file) { outcome.message = path + " isn't one of this session's changes."; return outcome; }
    if (file->state == "undone") { outcome.message = base(path) + " is already put back."; return outcome; }
    outcome = put_files_back(session, {*file});
    if (!outcome.ok()) {
        outcome.message = join(left_words(outcome), " ");
        return outcome;
    }
    outcome.message = outcome.done.empty() ? base(path) + " is already put back." : (file->created ? "Removed " : "Put back ") + base(path) + ".";
    put_back::tell(session, "The user undid your changes to " + path + ". Read it again before relying on what you saw earlier.");
    return outcome;
}

Outcome undo_all(Session& session, const fs::path& home) {
    std::vector<File> open = files(session, home);
    // A file Mason could not read any more after a run is in no list, but undoing everything says when it stays changed.
    std::vector<put_back::Step> besides;
    for (const Turn& turn : session.turns) {
        if (turn.undone) continue;
        for (put_back::Step& step : put_back::unread(turn, BlobStore(home))) {
            if (std::any_of(open.begin(), open.end(), [&](const File& file) { return file.path == step.path; }) ||
                std::any_of(besides.begin(), besides.end(), [&](const put_back::Step& known) { return known.path == step.path; })) continue;
            besides.push_back(std::move(step));
        }
    }
    open.erase(std::remove_if(open.begin(), open.end(), [](const File& file) { return !file.state.empty(); }), open.end());
    return undo_several(session, open, std::move(besides));
}

Outcome undo_part(Session& session, const fs::path& home, const std::string& path, size_t index) {
    Outcome outcome;
    const std::optional<File> file = find_file(session, home, path);
    if (!file || file->opaque) { outcome.message = "That part can't be undone on its own."; return outcome; }
    const std::vector<Hunk> parts = hunks(file->before, file->after.value_or(""));
    if (index >= parts.size()) { outcome.message = "That part isn't in the change any more."; return outcome; }
    // With the only part everything goes back, line endings and the end of the file too: a file Mason made goes, and one
    // it deleted comes back.
    if (parts.size() == 1 || !file->after) return undo_file(session, home, path);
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
    // Mason's version with this part as it was: its added lines dropped, its removed lines back. Every other line keeps its
    // own ending; one that comes back takes the only one the file has now, or its own when the file has both.
    const std::vector<DiffLine> rows = diff_lines(file->before, *file->after);
    const FileLines now = file_lines(*file->after), was = file_lines(file->before.value_or(""));
    const auto has = [&](const char* ending) { return std::find(now.ends.begin(), now.ends.end(), ending) != now.ends.end(); };
    const std::string only = has("\r\n") == has("\n") ? "" : has("\n") ? "\n" : "\r\n";
    const Hunk& part = parts[index];
    std::vector<std::pair<std::string, std::string>> lines;
    for (size_t i = 0; i < rows.size(); i++) {
        const size_t line = static_cast<size_t>(rows[i].number) - 1;
        const bool inside = i >= part.first && i <= part.last;
        if (rows[i].kind == ' ' || (rows[i].kind == '+' && !inside)) lines.push_back({rows[i].text, now.ends[line]});
        if (rows[i].kind == '-' && inside) lines.push_back({rows[i].text, only.empty() ? was.ends[line] : only});
    }
    const std::string usual = only.empty() ? now.usual() : only;
    const bool trailing = !file->after->empty() && file->after->back() == '\n';
    std::string text;
    for (size_t i = 0; i < lines.size(); i++) text += lines[i].first + (i + 1 == lines.size() && !trailing ? "" : lines[i].second.empty() ? usual : lines[i].second);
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
    put_back::tell(session, "The user undid part of your change to " + path + " (" + part.title + "). Read it again before relying on what you saw earlier.");
    return outcome;
}

Outcome undo_run(Session& session, const fs::path& home, const std::string& turn_id) {
    Outcome outcome;
    auto turn = std::find_if(session.turns.begin(), session.turns.end(), [&](const Turn& item) { return item.id == turn_id; });
    if (turn == session.turns.end() || !turn->touched_files()) { outcome.message = "That run changed no files."; return outcome; }
    if (turn->undone) { outcome.message = "That run is already undone."; return outcome; }
    const Workspace workspace(session.workspace);
    const put_back::Moved moved = put_back::move(workspace, put_back::steps(workspace, *turn, BlobStore(home)));
    put_back::remember(session, moved);
    outcome = {moved.done, moved.conflicts, "", moved.kept, moved.saved};
    for (const std::string& path : moved.done) decide(session, path, "", "");
    for (const std::string& path : moved.same) decide(session, path, "", "");
    put_back::mark_undone(session, *turn, true);
    put_back::follow_design(session, workspace, *turn, moved);
    std::vector<std::string> said = left_words(outcome);
    said.insert(said.begin(), "Undid the run: put back " + std::to_string(outcome.done.size()) + (outcome.done.size() == 1 ? " file." : " files."));
    outcome.message = join(said, " ");
    put_back::tell(session, "The user undid the file changes of the request \"" + utf8_prefix(turn->request, 200) + "\". Read affected files again before relying on what you saw earlier.");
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
    static const rx::regex sentence_end(R"([.!?](\s|$))");
    rx::smatch end;
    if (rx::regex_search(first, end, sentence_end)) first = first.substr(0, static_cast<size_t>(end.position(0)));
    static const rx::regex speaker(R"(^(I've|I have|I)\s+)", rx::regex::icase);
    first = rx::regex_replace(first, speaker, "");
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
    // The project may be a folder inside the repository. Git then runs in that folder and is asked about it only.
    if (!git_state::in_repository(session.workspace)) { outcome.message = "Not committed: this project isn't a Git repository."; return outcome; }
    const Workspace workspace(session.workspace);
    const std::string& root = workspace.root();
    std::vector<std::string> paths, out;
    bool followed = false;
    try {
        // First the wait for another Git program: the files, what is staged and the current commit may change until it ends.
        const bool busy = git_state::busy(root);
        // The files this run changed, its commands' included, as the run left them (docs/design/agent-loop.md §10). What
        // the current commit already has needs no other: the model may have committed its work itself, or moved to another
        // commit (docs/design/review-fixes.md §3).
        std::set<std::string> open;
        for (const git_state::Dirty& file : git_state::read_status(root).files) open.insert(file.path);
        std::vector<File> chosen;
        for (File& file : files_of(session, home, turn.id, false)) {
            if (file.state == "undone" || !open.count(file.path)) continue;
            // Without Mason's version there is nothing to commit but what is in the folder.
            if (!file.after_read || (turn.others && turn.others->files.count(file.path))) out.push_back(file.path);
            else chosen.push_back(std::move(file));
        }
        if (!turn.others && !chosen.empty()) { outcome.message = "Not committed: Git couldn't say which files had other changes."; return outcome; }
        if (!out.empty()) outcome.message = other_changes::not_committed(out);
        if (chosen.empty()) return outcome;
        if (git_state::mid_merge(root)) { outcome.message = "Not committed: a merge or rebase is not finished yet."; return outcome; }
        if (busy) { outcome.message = "Not committed: another Git program is working in this repository."; return outcome; }
        // A separate index holds HEAD plus Mason's version of each file, so an edit the user made meanwhile (in these files
        // or any other, staged or not) is never committed. git commit itself runs, so the user's identity, signing and
        // hooks apply; which programs run for those is their own settings' choice, never the repository's (own_git).
        const fs::path scratch = home / "tmp" / ("commit-" + new_id().substr(0, 12));
        fs::create_directories(scratch);
        struct Cleanup {
            fs::path folder;
            ~Cleanup() { std::error_code ignored; fs::remove_all(folder, ignored); }
        } cleanup{scratch};
        const std::vector<std::string> programs = own_git::programs(root);
        const auto git = [&](const std::vector<std::string>& arguments, own_git::Call call) {
            call.index = (scratch / "index").string();
            own_git::Result said = own_git::run(root, programs, arguments, call);
            if (said.code == 0) return said.output;
            const std::vector<std::string> words = plain_lines(said.error);
            throw Error(words.empty() ? "Git stopped" : clip(words.back(), 120));
        };
        const bool first = own_git::run(root, programs, {"rev-parse", "--verify", "--quiet", "HEAD^{commit}"}).code != 0;
        git(first ? std::vector<std::string>{"read-tree", "--empty"} : std::vector<std::string>{"read-tree", "HEAD"}, {});
        const std::string way = git_state::way_from_top(root);  // Git takes the names of --cacheinfo from the top.
        std::string as_they_are, gone;
        for (size_t i = 0; i < chosen.size(); i++) {
            const File& file = chosen[i];
            if (!file.after) { gone += file.path + '\0'; continue; }
            std::optional<std::string> current;
            try {
                current = workspace.data(file.path);
            } catch (const std::exception&) {
            }
            if (current == file.after) { as_they_are += file.path + '\0'; continue; }
            // The user changed the file after Mason did: Mason's version is committed, theirs stays in the working tree.
            const fs::path copy = scratch / ("file-" + std::to_string(i));
            write_file_atomic(copy, *file.after);
            const std::string blob = trim(git({"hash-object", "-w", "--path=" + file.path, "--", copy.string()}, {.use = own_git::Use::Add}));
            const std::string listed = git({"ls-files", "-s", "-z", "--", file.path}, {});
            std::error_code ignored;
            const bool runs = (fs::status(fs::path(root) / file.path, ignored).permissions() & fs::perms::owner_exec) != fs::perms::none;
            git({"update-index", "--add", "--cacheinfo", (listed.size() > 6 ? listed.substr(0, 6) : runs ? "100755" : "100644") + "," + blob + "," + way + file.path}, {});
        }
        if (!gone.empty()) git({"update-index", "--force-remove", "-z", "--stdin"}, {.input = gone});
        // Git lists none of these as ignored, or they would not be open; "--force" is for one the user added all the same.
        if (!as_they_are.empty()) git({"add", "--force", "--pathspec-from-file=-", "--pathspec-file-nul"}, {.use = own_git::Use::Add, .input = as_they_are});
        // "A", path, "M", path…: what the commit will hold, against the current one (or nothing, before the first).
        const std::vector<std::string> staged = split(git({"diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-renames", "--relative", "--name-status", "-z"}, {}), '\0', false);
        std::vector<File> committed;
        std::string names;
        for (size_t i = 0; i + 1 < staged.size(); i += 2) {
            File file;
            file.path = staged[i + 1];
            file.created = staged[i] == "A";
            file.deleted = staged[i] == "D";
            paths.push_back(file.path);
            names += file.path + '\0';
            committed.push_back(std::move(file));
        }
        if (committed.empty()) return outcome;
        write_file_atomic(scratch / "message", commit_message(turn.answer, committed));
        git({"commit", "-q", "-F", (scratch / "message").string()}, {.use = own_git::Use::Commit, .seconds = 120});
        // The user's index follows the new commit for these files only; anything else they staged stays staged. Another Git
        // program may have begun meanwhile, so this waits for it. The commit stands either way.
        for (int tries = 0; tries < 20 && !followed; tries++) {
            const own_git::Result said = own_git::run(root, programs, {"reset", "-q", "--pathspec-from-file=-", "--pathspec-file-nul"}, {.input = names});
            followed = said.code == 0;
            if (!followed && said.error.find("index.lock") == std::string::npos) break;
            if (!followed) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    } catch (const Error& error) {
        outcome.conflicts = paths;
        outcome.message = std::string("Couldn't commit: ") + error.what();
        return outcome;
    }
    outcome.done = paths;
    outcome.message = "Committed " + std::to_string(paths.size()) + (paths.size() == 1 ? " file." : " files.");
    if (!out.empty()) outcome.message += " " + other_changes::stay_out(out);
    if (!followed) outcome.message += " Another Git program was busy, so Git lists them as changed until you run git reset.";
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
/// The latest request, when it changed files and was not undone, or the user changed some in the Design tab after it.
const Turn* latest_run(const Session& session) {
    if (session.turns.empty()) return nullptr;
    const Turn& last = session.turns.back();
    return last.listed().empty() ? nullptr : &last;
}
}  // namespace

Filter default_filter(const Session& session) { return latest_run(session) ? Filter::ThisRun : Filter::WholeSession; }

std::vector<File> uncommitted(const Session& session, const fs::path& home) {
    std::vector<File> found;
    if (!is_repository(session)) return found;
    const Workspace workspace(session.workspace);
    std::optional<git_state::Status> status = git_state::status(workspace.root());
    if (!status) return found;
    if (status->files.size() > 200) status->files.resize(200);
    std::vector<std::pair<std::string, std::string>> asked;
    std::vector<git_state::Data> now;
    for (const git_state::Dirty& item : status->files) {
        File file;
        file.path = item.path;
        file.created = item.base.empty();
        try {
            file.after = workspace.data(item.path);
        } catch (const std::exception&) {
            file.opaque = true;
        }
        file.deleted = !file.after && !file.opaque;
        // A protected file's text is not shown, so it is not asked for either.
        asked.push_back({file.opaque ? "" : item.base, item.path});
        now.push_back(file.after ? std::make_shared<const std::string>(*file.after) : nullptr);
        found.push_back(std::move(file));
    }
    std::vector<git_state::Version> versions(found.size());
    try {
        versions = git_state::versions(workspace.root(), asked, snapshot::kMaxFileBytes, snapshot::kMaxTotalBytes, [&](size_t at) { return now[at]; });
    } catch (const Error&) {
    }
    const std::vector<File> mine = merge(session, home, "");
    const auto is_binary = [](const std::optional<std::string>& text) { return text && text->find('\0') != std::string::npos; };
    std::vector<File> shown;
    for (size_t i = 0; i < found.size(); i++) {
        File& file = found[i];
        if (versions[i].data) file.before = *versions[i].data;
        // Git compares with its filters off, so a Git LFS file can look changed and be what it was.
        if (!file.created && file.after && (file.before == file.after || (!file.before && git_state::is_original(fs::path(workspace.root()) / file.path, versions[i])))) continue;
        file.opaque = file.opaque || (!file.created && !file.before) || is_binary(file.before) || is_binary(file.after) || (file.after && file.after->size() > 2'000'000);
        if (!file.opaque) {
            const DiffCounts counts = diff_counts(file.before, file.after.value_or(""));
            file.added = counts.added;
            file.removed = counts.removed;
        }
        file.version = fingerprint(file.after);
        const auto own = std::find_if(mine.begin(), mine.end(), [&](const File& item) { return item.path == file.path; });
        if (own != mine.end()) {
            file.state = own->state;
            file.turn = own->turn;
            file.by_command = own->by_command;
        } else {
            file.outside = true;
        }
        shown.push_back(std::move(file));
    }
    return shown;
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
    for (size_t i = 0; i + 1 < session.turns.size(); i++) runs += session.turns[i].listed().empty() ? 0 : 1;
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
    std::vector<File> chosen = files(session, home);
    chosen.erase(std::remove_if(chosen.begin(), chosen.end(), [&](const File& file) {
        return !file.state.empty() || std::find(paths.begin(), paths.end(), file.path) == paths.end();
    }), chosen.end());
    return undo_several(session, chosen);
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
    // Each file goes from the latest version back to where the change begins, and not past an edit of the user's. One that
    // the user left otherwise in the Design tab stays as it is.
    const std::vector<File> now = merge(session, home, "", turn);
    for (const File& file : merge(session, home, "", turn, false)) {
        const auto listed = std::find_if(now.begin(), now.end(), [&](const File& item) { return item.path == file.path; });
        if (listed->version == file.version) plan.files.push_back({file.path, file.added, file.removed, file.created, file.opaque});
    }
    return plan;
}

namespace {

/// Takes request `turn` and every later one out of the session: their messages from `at` on, steps and turns. Returns
/// the summary that went with them, for the next request.
std::string drop_turns(Session& session, size_t turn, size_t at) {
    const size_t first = std::min(session.turns[turn].first_activity, session.activities.size());
    const std::string summary = turn_places::cut(session, turn, at);
    std::set<std::string> gone;
    for (size_t i = first; i < session.activities.size(); i++) gone.insert(session.activities[i].id);
    session.activities.erase(session.activities.begin() + static_cast<std::ptrdiff_t>(first), session.activities.end());
    session.caught.erase(std::remove_if(session.caught.begin(), session.caught.end(), [&](const Caught& entry) { return !entry.activity_id.empty() && gone.count(entry.activity_id); }), session.caught.end());
    // Decisions about files no request still changes go with them.
    std::set<std::string> still;
    for (const Turn& item : session.turns) {
        for (const std::vector<FileChange>* made : {&item.changes, &item.design}) {
            for (const FileChange& change : *made) still.insert(change.path);
        }
    }
    session.decisions.erase(std::remove_if(session.decisions.begin(), session.decisions.end(), [&](const FileDecision& decision) { return !still.count(decision.path); }), session.decisions.end());
    session.ending.reset();
    session.repeat_stop.reset();
    session.suggested_note.clear();
    session.ask.reset();
    session.prompt_tokens = 0;
    session.state = "Ready";
    session.detail.clear();
    return summary;
}

}  // namespace

Outcome rewind(Session& session, const fs::path& home, size_t turn, Rewind what) {
    Outcome outcome;
    if (turn >= session.turns.size()) { outcome.message = "There is no such message to rewind to."; return outcome; }
    const std::string request = session.turns[turn].request, waiting = session.pending_note;
    // The conversation's cut is found first, so nothing changes when it cannot be made.
    const turn_places::Place place = turn_places::find(session, turn);
    if (what != Rewind::Files && place.kind != turn_places::Place::Kind::At) {
        throw Error(std::string("That message ") + turn_places::why(place) + " The conversation stays as it is. Rewind to " +
                    (place.kind == turn_places::Place::Kind::Summarized ? "a later one" : "another one") + ", or the files only.");
    }
    if (what != Rewind::Conversation) {
        const auto named = [&](const std::string& path) {
            return std::find(outcome.conflicts.begin(), outcome.conflicts.end(), path) != outcome.conflicts.end() ||
                   std::any_of(outcome.kept.begin(), outcome.kept.end(), [&](const auto& item) { return item.first == path; });
        };
        // Newest first, so each request's files go back to what the one before it left.
        for (size_t i = session.turns.size(); i-- > turn;) {
            if (session.turns[i].undone || !session.turns[i].touched_files()) continue;
            const Outcome one = undo_run(session, home, session.turns[i].id);
            for (const std::string& path : one.done) {
                if (std::find(outcome.done.begin(), outcome.done.end(), path) == outcome.done.end()) outcome.done.push_back(path);
                outcome.saved.erase(std::remove(outcome.saved.begin(), outcome.saved.end(), path), outcome.saved.end());  // it went on from there
            }
            outcome.saved.insert(outcome.saved.end(), one.saved.begin(), one.saved.end());
            for (const auto& [path, why] : one.kept) {
                if (!named(path)) outcome.kept.push_back({path, why});
            }
            for (const std::string& path : one.conflicts) {
                if (!named(path)) outcome.conflicts.push_back(path);
            }
        }
        // A file put back by one request and left alone by an earlier one is still changed: it is named, not counted. One
        // that went back to a version the user saved during a run is both, since that is said of it.
        const auto only_named = [&](const std::string& path) { return named(path) && std::find(outcome.saved.begin(), outcome.saved.end(), path) == outcome.saved.end(); };
        outcome.done.erase(std::remove_if(outcome.done.begin(), outcome.done.end(), only_named), outcome.done.end());
    }
    const std::string summary = what == Rewind::Files ? "" : drop_turns(session, turn, place.at);
    std::vector<std::string> said;
    if (what == Rewind::Files) said.push_back(outcome.done.empty() ? "No files to put back." : "Put back " + count_files(outcome.done.size()) + ".");
    else if (what == Rewind::Conversation) said.push_back("Rewound the conversation to before “" + short_request(request) + "”. The files are as they were.");
    else said.push_back("Rewound to before “" + short_request(request) + "”" + (outcome.done.empty() ? "." : " and put back " + count_files(outcome.done.size()) + "."));
    for (const std::string& words : left_words(outcome)) said.push_back(words);
    outcome.message = join(said, " ");
    // What the model is told with the next request.
    if (what == Rewind::Conversation && session.turns.size() == turn) {
        session.pending_note = "The user rewound the conversation to an earlier point but kept the files as they are now. Read files again before relying on what you saw earlier.";
    } else if (what == Rewind::Files) {
        // One sentence for all of them, after what waited before.
        session.pending_note = waiting;
        put_back::tell(session, "The user put the files back as they were before the request \"" + utf8_prefix(request, 200) + "\". Read affected files again before relying on what you saw earlier.");
    } else if (!outcome.ok()) {
        std::vector<std::string> left = outcome.conflicts;
        for (const auto& [path, why] : outcome.kept) left.push_back(path);
        session.pending_note = "These files were kept as they are: " + names(left) + ". Read them before relying on them.";
    } else {
        session.pending_note.clear();
    }
    if (!summary.empty()) session.pending_note = summary + (session.pending_note.empty() ? "" : "\n\n" + session.pending_note);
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
    "/changes undo <file>         put a file back as you last had it\n"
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
            if (!turn->undone && turn->touched_files()) return undo_run(session, home, turn->id).message;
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
