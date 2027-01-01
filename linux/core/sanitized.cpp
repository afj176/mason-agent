#include "sanitized.hpp"

#include <algorithm>
#include <functional>
#include <set>

#include "file_mentions.hpp"
#include "helpers.hpp"
#include "policy.hpp"
#include "secrets.hpp"

namespace mason::sanitized {
namespace {

/// Mason writes its instructions anew for each request; they carry the project's and the user's own.
constexpr const char* kInstructionsLeftOut = "[instructions left out]";

bool slash(char c) { return c == '/' || c == '\\'; }
char lower(char c) { return c >= 'A' && c <= 'Z' ? static_cast<char>(c + 32) : c; }
bool writes_file(const std::string& tool) {
    const std::string name = canonical_tool(tool);
    return name == "write_file" || name == "edit_file";
}

std::string lines(size_t count) { return count == 1 ? "[1 line left out]" : "[" + std::to_string(count) + " lines left out]"; }

/// The text with each run of matching lines replaced by how many they were.
std::string runs(std::string_view text, const std::function<bool(std::string_view)>& leave) {
    std::string made;
    made.reserve(text.size());
    size_t run = 0, at = 0;
    while (at <= text.size()) {
        const size_t found = text.find('\n', at);
        const bool last = found == std::string_view::npos;
        const std::string_view whole = text.substr(at, last ? std::string_view::npos : found - at);
        std::string_view line = whole;
        if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
        if (leave(line)) {
            run++;
        } else {
            if (run > 0) made += lines(run) + "\n";
            run = 0;
            made += whole;
            if (!last) made += '\n';
        }
        if (last) break;
        at = found + 1;
    }
    if (run > 0) made += lines(run);
    return made;
}

/// Results show a file's lines with their numbers (12, a tab, the text); those lines are the file's.
std::string without_file_lines(const std::string& text) {
    if (text.find('\t') == std::string::npos) return text;
    return runs(text, [](std::string_view line) {
        size_t at = line.find_first_not_of(' ');
        const size_t digits = at;
        while (at < line.size() && line[at] >= '0' && line[at] <= '9') at++;
        return at > digits && at < line.size() && line[at] == '\t';
    });
}

/// A request that names files with @ carries what they held; their names stay.
std::string without_references(const std::string& text) {
    const std::string header = file_mentions::kReferencedHeader;
    const size_t block = text.find(header);
    if (block == std::string::npos) return text;
    return text.substr(0, block + header.size()) + runs(std::string_view(text).substr(block + header.size()), [](std::string_view line) {
        if (line.substr(0, 4) != "--- ") return !line.empty();
        // "--- src/cart.py ---" names a file; any other line that starts so is a file's own.
        const std::string_view rest = line.substr(4), path = rest.substr(0, rest.find(' '));
        const std::string_view after = rest.substr(path.size());
        return !((after.empty() || after.substr(0, 4) == " ---") && path.find_first_of("./") != std::string_view::npos);
    });
}

class Copier {
public:
    explicit Copier(const Session& session) {
        std::vector<std::string> paths = {session.workspace, session.project};
        std::sort(paths.begin(), paths.end(), [](const std::string& a, const std::string& b) { return a.size() > b.size(); });
        paths.erase(std::unique(paths.begin(), paths.end()), paths.end());
        for (const std::string& path : paths) {
            std::vector<std::string> folders;
            std::string folder;
            for (char c : path + "/") {
                if (!slash(c)) folder += c;
                else if (!folder.empty()) folders.push_back(std::exchange(folder, ""));
            }
            if (folders.size() > 1) roots_.push_back(std::move(folders));
        }
    }

    Session copy(const Session& from) const {
        Session made;
        made.id = from.id;
        made.title = clean(from.title);
        made.workspace = kWorkspace;
        made.permission = from.permission;
        made.ask_only = from.ask_only;
        made.network = from.network;
        made.state = from.state;
        made.detail = clean(from.detail);
        made.updated = from.updated;
        for (const ChatMessage& message : from.messages) made.messages.push_back(this->message(message));
        for (const ChatMessage& message : from.archived) made.archived.push_back(this->message(message));
        for (const Activity& activity : from.activities) made.activities.push_back(this->activity(activity));
        for (const Turn& turn : from.turns) made.turns.push_back(this->turn(turn));
        for (const Caught& entry : from.caught) made.caught.push_back(caught(entry));
        made.prompt_tokens = from.prompt_tokens;
        made.suggested_note = clean(from.suggested_note);
        made.agent = from.agent;
        made.compactions = from.compactions;
        if (from.earlier) made.earlier = Session::Earlier{clean(from.earlier->summary), clean(from.earlier->requests)};
        for (const Milestone& step : from.milestones) made.milestones.push_back({step.id, clean(step.title), clean(step.decision), clean(step.files), step.depends_on, step.workflow, std::nullopt});
        for (const Session::PlanStep& step : from.plan_steps) made.plan_steps.push_back({clean(step.step), step.status});
        if (from.repeat_stop) {
            made.repeat_stop = from.repeat_stop;
            made.repeat_stop->subject = clean(from.repeat_stop->subject);
        }
        made.ending = from.ending;
        if (from.ask) made.ask = OpenAsk{from.ask->kind, clean(from.ask->text), clean(from.ask->options), from.ask->recommended};
        made.reasoning = from.reasoning;
        made.asked_for_images = from.asked_for_images;
        made.automatic_compaction = from.automatic_compaction;
        made.tokens_per_second = from.tokens_per_second;
        made.changes_mode = from.changes_mode;
        made.verification = clean(from.verification);
        made.commit_after_run = from.commit_after_run;
        made.references = clean(from.references);
        return made;
    }

private:
    std::vector<std::vector<std::string>> roots_;

    Turn turn(const Turn& from) const {
        Turn made;
        made.id = from.id;
        made.request = clean(from.request);
        made.answer = clean(without_call(from.answer));
        made.steering = clean(from.steering);
        for (const auto list : {&Turn::changes, &Turn::design}) {
            for (const FileChange& change : from.*list) {
                FileChange kept;
                kept.path = clean(change.path);
                if (change.before) kept.before = left_out(*change.before);
                kept.after = left_out(change.after);
                kept.after_missing = change.after_missing;
                kept.by_command = change.by_command;
                kept.yours = change.yours;
                (made.*list).push_back(std::move(kept));
            }
        }
        made.undone = from.undone;
        made.undo_number = from.undo_number;
        made.first_activity = from.first_activity;
        made.first_message = from.first_message;
        for (const Caught& entry : from.caught) made.caught.push_back(caught(entry));
        made.steps_saved = from.steps_saved;
        made.compactions = from.compactions;
        made.peak_prompt_tokens = from.peak_prompt_tokens;
        made.cleared = from.cleared;
        made.skills = from.skills;
        made.started = from.started;
        made.finished = from.finished;
        for (const TurnNote& note : from.notes) made.notes.push_back({note.kind, clean(without_call(note.text)), note.at, note.seconds, note.state});
        return made;
    }

    Activity activity(const Activity& from) const {
        Activity made;
        made.id = from.id;
        made.tool = from.tool;
        made.subject = clean(from.subject);
        made.state = from.state;
        made.result = clean(from.result);
        made.rule = clean(from.rule);
        if (const std::optional<helpers::Card> helper = helpers::Card::from_text(from.helper)) {
            helpers::Card card = *helper;
            card.task = clean(card.task);
            card.files = clean(card.files);
            for (helpers::Row& row : card.rows) row.subject = clean(row.subject);
            for (Caught& entry : card.caught) entry.detail = clean(entry.detail);
            for (helpers::Check& check : card.checks) check.what = clean(check.what);
            if (card.report) {
                card.report->summary = clean(card.report->summary);
                for (helpers::FileChanged& file : card.report->files_changed) file.path = clean(file.path);
                for (helpers::Check& check : card.report->checks) check.what = clean(check.what);
            }
            made.helper = card.to_text();
        }
        return made;
    }

    Caught caught(const Caught& from) const { return {from.kind, from.activity_id, from.at, clean(from.detail)}; }

    ChatMessage message(const ChatMessage& from) const {
        ChatMessage made;
        made.role = from.role;
        made.tool_call_id = from.tool_call_id;
        made.content = from.role == "system" ? kInstructionsLeftOut
                       : clean(from.role == "assistant" ? without_call(from.content) : from.role == "user" ? without_references(from.content) : from.content);
        if (!from.images.empty()) made.content += std::string("\n") + kPictureLeftOut;
        made.reasoning = clean(without_call(from.reasoning));
        for (const ToolCall& call : from.tool_calls) made.tool_calls.push_back({call.id, call.name, arguments(call.name, call.arguments)});
        return made;
    }

    // ---- calls ----

    std::string arguments(const std::string& tool, const std::string& text) const {
        const json node = outside_json(text);
        if (node.is_object() || node.is_array()) return clean(node, "", writes_file(tool)).dump(-1, ' ', false, json::error_handler_t::replace);
        // A call that writes a file and cannot be read is all file text, as far as anyone can tell.
        return writes_file(tool) && !text.empty() ? json{{"content", left_out(text)}}.dump() : clean(text);
    }

    /// Every text in a call cleaned. In one that writes a file, everything but the file's name is what the file held.
    json clean(const json& node, const std::string& name, bool file) const {
        static const std::set<std::string> names = {"path", "file_path", "file", "filename", "directory", "sha256", "expected_sha256"};
        if (node.is_object()) {
            // {"name": "API_KEY", "value": "…"}: what the value holds stands in the field beside it.
            std::string beside;
            for (const auto& [key, value] : node.items())
                if (beside.empty() && value.is_string() && secrets::names_secret(key, value.get_ref<const std::string&>())) beside = value.get<std::string>();
            json made = json::object();
            for (const auto& [key, value] : node.items()) made[clean(key)] = clean(value, !beside.empty() && secrets::is_value(key) && !secrets::named(key) ? beside : key, file);
            return made;
        }
        if (node.is_array()) {
            json made = json::array();
            for (const json& item : node) made.push_back(clean(item, name, file));
            return made;
        }
        if (node.is_string()) {
            const std::string& text = node.get_ref<const std::string&>();
            if (text.empty()) return text;
            if (!name.empty() && secrets::named(name, text)) return secrets::kHidden;
            return file && !names.count(to_lower(name)) ? left_out(text) : clean(text);
        }
        if (node.is_number() && !name.empty() && secrets::named(name)) return secrets::kHidden;
        return node;
    }

    /// A model that writes its calls as text leaves the file it writes in its reply. From the first mark of such a call
    /// on, the reply is left out.
    std::string without_call(const std::string& text) const {
        const size_t first = text.find_first_not_of(" \t\r\n");
        size_t cut = first != std::string::npos && text[first] == '{' ? 0 : text.size();
        for (const char* mark : {"<tool", "<function", "<|", "[TOOL_CALLS]", "```json", "```tool"}) cut = std::min(cut, text.find(mark));
        std::string word;
        for (size_t i = cut; i <= text.size() && cut < text.size(); i++) {
            const char c = i < text.size() ? lower(text[i]) : ' ';
            if ((c >= 'a' && c <= 'z') || c == '_') { word += text[i]; continue; }
            if (!word.empty() && writes_file(word)) return text.substr(0, cut) + left_out(text.substr(cut));
            word.clear();
        }
        return text;
    }

    // ---- text ----

    std::string clean(const std::string& text) const { return text.empty() ? text : secrets::hide(without_path(without_file_lines(text))); }
    std::vector<std::string> clean(const std::vector<std::string>& items) const {
        std::vector<std::string> made;
        for (const std::string& item : items) made.push_back(clean(item));
        return made;
    }

    /// What stands where a file's text was. A patch keeps the lines that name its files.
    std::string left_out(const std::string& text) const {
        if (text.empty()) return "";
        if (text.find("*** Begin Patch") != std::string::npos || text.find("*** Update File:") != std::string::npos) return clean(runs(text, [](std::string_view line) { return line.substr(0, 4) != "*** "; }));
        const size_t last = text.find_last_not_of("\r\n");
        return lines(1 + static_cast<size_t>(std::count(text.begin(), text.begin() + static_cast<std::ptrdiff_t>(last == std::string::npos ? 0 : last), '\n')));
    }

    /// The project's folder, written with either slash and with slashes doubled or escaped inside JSON.
    std::string without_path(std::string text) const {
        for (const std::vector<std::string>& folders : roots_) {
            std::string made;
            size_t copied = 0, i = 0;
            while (i < text.size()) {
                if (!slash(text[i])) { i++; continue; }
                const size_t first = slashes(text, i);
                size_t at = first;
                for (size_t index = 0; index < folders.size() && at != std::string::npos; index++) {
                    const size_t next = index == 0 ? at : slashes(text, at);
                    at = index > 0 && next == at ? std::string::npos : folder(text, next, folders[index]);
                }
                if (at == std::string::npos) { i = first; continue; }
                made.append(text, copied, i - copied).append(kWorkspace);
                copied = i = at;
            }
            if (copied > 0) text = made.append(text, copied, std::string::npos);
        }
        return text;
    }

    static size_t slashes(const std::string& text, size_t from) {
        size_t i = from;
        while (i < text.size() && i - from < 32 && slash(text[i])) i++;
        return i;
    }

    /// Where one folder's name ends when it stands at `at`, npos when another one does. Letters may be written as \u00fc.
    static size_t folder(const std::string& text, size_t at, const std::string& name) {
        for (size_t i = 0; i < name.size();) {
            const unsigned char lead = static_cast<unsigned char>(name[i]);
            const size_t length = std::min(name.size() - i, lead < 0x80 ? size_t{1} : lead < 0xe0 ? size_t{2} : lead < 0xf0 ? size_t{3} : size_t{4});
            bool same = at + length <= text.size();
            for (size_t k = 0; same && k < length; k++) same = lower(text[at + k]) == lower(name[i + k]);
            if (same) { at += length; i += length; continue; }
            unsigned point = length == 1 ? lead : lead & (0xffu >> (length + 1));
            for (size_t k = 1; k < length; k++) point = point << 6 | (static_cast<unsigned char>(name[i + k]) & 0x3f);
            std::vector<unsigned> units = {point};
            if (point > 0xffff) units = {0xd800 + ((point - 0x10000) >> 10), 0xdc00 + ((point - 0x10000) & 0x3ff)};
            for (unsigned unit : units) {
                // The backslash of \u00fc is already past when the name starts with that letter.
                const size_t code = slashes(text, at);
                if (code + 5 > text.size() || text[code] != 'u') return std::string::npos;
                unsigned value = 0;
                for (size_t k = 1; k <= 4; k++) {
                    const char c = lower(text[code + k]);
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return std::string::npos;
                    value = value * 16 + static_cast<unsigned>(c <= '9' ? c - '0' : c - 'a' + 10);
                }
                if (value != unit) return std::string::npos;
                at = code + 5;
            }
            i += length;
        }
        return at;
    }
};

}  // namespace

Session copy(const Session& session) { return Copier(session).copy(session); }

}  // namespace mason::sanitized
