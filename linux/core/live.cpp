#include "live.hpp"
#include "computer.hpp"
#include "design.hpp"
#include "step_out.hpp"

#include <algorithm>
#include <cctype>

namespace mason::live {

int Item::seconds(Clock::time_point now) const {
    const Clock::time_point until = running() ? now : (ended == Clock::time_point{} ? now : ended);
    return static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(until - started).count());
}

void Turn::start() {
    items.clear();
    step_ = 0;
    started = Clock::now();
    phrase_.clear();
    wanted_.clear();
    phrase_kind_ = -1;
    Item ready;
    ready.kind = ItemKind::Preparing;
    ready.text = "Getting ready";
    add(std::move(ready));
}

Item& Turn::add(Item item) {
    item.version = ++version;
    items.push_back(std::move(item));
    return items.back();
}

Item* Turn::open(ItemKind kind) {
    if (items.empty()) return nullptr;
    Item& last = items.back();
    return last.kind == kind && !last.closed ? &last : nullptr;
}

void Turn::end_preparing() {
    for (Item& item : items) {
        if (item.kind == ItemKind::Preparing && item.running()) {
            item.state = "completed";
            item.ended = Clock::now();
            item.closed = true;
            item.version = ++version;
        }
    }
}

void Turn::close_open() {
    if (items.empty()) return;
    Item& last = items.back();
    if ((last.kind == ItemKind::Text || last.kind == ItemKind::Thinking) && !last.closed) {
        last.closed = true;
        last.state = "completed";
        last.ended = Clock::now();
        last.version = ++version;
    }
}

bool Turn::text(const std::string& piece) {
    if (piece.empty()) return false;
    end_preparing();
    if (Item* thinking = open(ItemKind::Thinking)) {
        (void)thinking;
        close_open();
    }
    bool added = false;
    Item* item = open(ItemKind::Text);
    if (!item) {
        // Leading blank lines would only push the text down.
        if (trim(piece).empty()) return false;
        Item fresh;
        fresh.kind = ItemKind::Text;
        item = &add(std::move(fresh));
        added = true;
    }
    item->text += piece;
    item->version = ++version;
    return added;
}

bool Turn::reasoning(const std::string& piece) {
    if (piece.empty()) return false;
    end_preparing();
    bool added = false;
    Item* item = open(ItemKind::Thinking);
    if (!item) {
        close_open();
        Item fresh;
        fresh.kind = ItemKind::Thinking;
        item = &add(std::move(fresh));
        added = true;
    }
    item->text += piece;
    item->version = ++version;
    return added;
}

bool Turn::tool_call(size_t index, const std::string& name) {
    end_preparing();
    close_open();
    Item row;
    row.kind = ItemKind::Tool;
    row.tool = name;
    row.step = step_;
    row.call_index = static_cast<int>(index);
    add(std::move(row));
    return true;
}

void Turn::tool_args(size_t index, size_t bytes, size_t lines, const std::string& head) {
    for (auto it = items.rbegin(); it != items.rend(); ++it) {
        if (it->kind != ItemKind::Tool || it->step != step_ || it->call_index != static_cast<int>(index) || it->activity) continue;
        it->bytes = bytes;
        it->lines = lines;
        if (it->subject.empty()) it->subject = subject_from_arguments(head);
        it->version = ++version;
        return;
    }
}

void Turn::model_call() {
    end_preparing();
    close_open();
    step_++;
    reply_from_ = items.size();
}

void Turn::discard() {
    items.erase(std::remove_if(items.begin() + static_cast<std::ptrdiff_t>(std::min(reply_from_, items.size())), items.end(),
                               [](const Item& item) { return !item.activity && (item.kind == ItemKind::Text || item.kind == ItemKind::Thinking || item.kind == ItemKind::Tool); }),
                items.end());
    version++;
}

bool Turn::step(const Activity& activity) {
    end_preparing();
    for (Item& item : items) {
        if (item.kind == ItemKind::Tool && item.activity && item.activity->id == activity.id) {
            item.activity = activity;
            item.subject = activity.subject;
            item.state = activity.state;
            if (!item.running() && item.ended == Clock::time_point{}) item.ended = Clock::now();
            item.version = ++version;
            return false;
        }
    }
    // The row the model's call started, when it is still waiting for its activity.
    for (Item& item : items) {
        if (item.kind == ItemKind::Tool && !item.activity && item.tool == activity.tool) {
            item.activity = activity;
            item.subject = activity.subject;
            item.call_index = -1;
            item.state = activity.state;
            if (!item.running()) item.ended = Clock::now();
            item.version = ++version;
            return false;
        }
    }
    close_open();
    Item row;
    row.kind = ItemKind::Tool;
    row.tool = activity.tool;
    row.subject = activity.subject;
    row.activity = activity;
    row.state = activity.state;
    if (!row.running()) row.ended = row.started;
    add(std::move(row));
    return true;
}

bool Turn::apply(const AgentEvent& event) {
    switch (event.kind) {
        case AgentEvent::Kind::Text: return text(event.text);
        case AgentEvent::Kind::Reasoning: return reasoning(event.text);
        case AgentEvent::Kind::ModelCallStarted: model_call(); return false;
        case AgentEvent::Kind::Discarded: discard(); return false;
        case AgentEvent::Kind::ToolCallStarted: return tool_call(event.index, event.text);
        case AgentEvent::Kind::ToolArgs: tool_args(event.index, event.bytes, event.lines, event.text); return false;
        case AgentEvent::Kind::ActivityStarted:
        case AgentEvent::Kind::ActivityFinished:
        case AgentEvent::Kind::Helper: return step(event.activity);
        case AgentEvent::Kind::Check: {
            if (event.state == "running") {
                end_preparing();
                close_open();
                Item row;
                row.id = event.id;
                row.kind = ItemKind::Check;
                row.text = event.text;
                add(std::move(row));
                return true;
            }
            for (Item& item : items) {
                if (item.id != event.id) continue;
                item.text = event.text;
                item.state = event.state;
                item.ended = Clock::now();
                item.version = ++version;
            }
            return false;
        }
        case AgentEvent::Kind::Status: set_phrase(event.text); return false;
        // update_plan: the step in progress is the run line's phrase (docs/design/harness-parity.md §10).
        case AgentEvent::Kind::Plan: {
            for (const std::string& line : split(event.text, '\n')) {
                if (starts_with(line, "[~] ")) set_phrase(line.substr(4));
            }
            return false;
        }
        case AgentEvent::Kind::FollowUp: start(); return true;
        case AgentEvent::Kind::Caught:
        case AgentEvent::Kind::Progress: return false;
    }
    return false;
}

void Turn::finish() {
    close_open();
    for (Item& item : items) {
        if (!item.running()) continue;
        item.state = item.kind == ItemKind::Tool || item.kind == ItemKind::Check ? "failed" : "completed";
        item.ended = Clock::now();
        item.closed = true;
        item.version = ++version;
    }
}

void Turn::set_phrase(const std::string& text) {
    wanted_ = text;
    version++;
}

std::string Turn::phrase(Clock::time_point now) {
    std::string wanted = wanted_;
    int kind = -1;
    if (!items.empty()) {
        const Item& last = items.back();
        // A status the engine said stands until something newer shows; a running item says what is happening.
        if (last.running() || wanted.empty()) {
            switch (last.kind) {
                case ItemKind::Preparing: wanted = last.running() ? "Getting ready" : wanted; break;
                case ItemKind::Thinking: if (last.running()) wanted = "Thinking"; break;
                case ItemKind::Text: if (last.running()) wanted = "Writing"; break;
                // The row says what the tool or check is; the line says only the phase.
                case ItemKind::Tool: if (last.running()) wanted = "Working"; break;
                case ItemKind::Check: if (last.running()) wanted = "Checking"; break;
            }
            if (last.running()) kind = static_cast<int>(last.kind);
        }
    }
    if (wanted.empty()) wanted = "Working";
    if (phrase_.empty() || (wanted != phrase_ && (kind != phrase_kind_ || now - phrase_at_ >= std::chrono::milliseconds(500)))) {
        if (wanted != phrase_) phrase_at_ = now;
        phrase_ = wanted;
        phrase_kind_ = kind;
    }
    return phrase_;
}

Turn replay(const mason::Turn& turn, const std::vector<Activity>& activities) {
    Turn shown;
    const Clock::time_point now = Clock::now();
    const auto note_item = [&](const TurnNote& note) {
        Item item;
        item.kind = note.kind == "thinking" ? ItemKind::Thinking : note.kind == "check" ? ItemKind::Check : ItemKind::Text;
        item.text = note.text;
        item.state = note.state.empty() ? "completed" : note.state;
        item.closed = true;
        item.replayed = true;
        item.started = now - std::chrono::seconds(note.seconds);
        item.ended = now;
        shown.add(std::move(item));
    };
    size_t next = 0;
    for (size_t i = 0; i < activities.size(); i++) {
        const size_t at = turn.first_activity + i;
        while (next < turn.notes.size() && turn.notes[next].at <= at) note_item(turn.notes[next++]);
        Item item;
        item.kind = ItemKind::Tool;
        item.tool = activities[i].tool;
        item.subject = activities[i].subject;
        item.activity = activities[i];
        item.state = activities[i].state == "running" ? "failed" : activities[i].state;
        item.closed = true;
        item.started = item.ended = now;
        shown.add(std::move(item));
    }
    while (next < turn.notes.size()) note_item(turn.notes[next++]);
    return shown;
}

std::string tool_label(const std::string& tool, const std::string& subject, size_t lines, bool running) {
    (void)running;
    // Computer use: "Using Paint · Clicked Save", the app and its latest step (computer-use.md §11.4).
    if (computer::is_tool(tool)) {
        const std::vector<std::string> parts = split(subject, '\n');
        const std::string app = parts.empty() ? "" : trim(parts.front());
        const std::string step = parts.size() > 1 ? trim(parts.back()) : "";
        if (tool == "request_app_access" && step.empty()) return app.empty() ? "Asking to use an app" : "Asking to use " + app;
        std::string label = app.empty() ? "Using the computer" : "Using " + app;
        if (!step.empty()) label += " · " + step;
        return utf8_length(label) > 90 ? utf8_prefix(label, 89) + "…" : label;
    }
    // A design frame being written (docs/design/design-live.md §0): "Drawing home.html · 212 lines", then "Drew home.html".
    if (tool == "write_file" || tool == "create_file" || tool == "replace_file") {
        const std::string path = trim(subject);
        if (design::is_frame_path(path, "design") || design::is_frame_path(path, "designs")) return running ? design::drawing_label(design::frame_name(path), lines) : design::drew_label(design::frame_name(path));
    }
    std::string shown = replace_all(replace_all(trim(subject), "\r", ""), "\n", " ");
    if (utf8_length(shown) > 80) shown = utf8_prefix(shown, 79) + "…";
    std::string verb, nothing;
    if (tool == "write_file") verb = "Writing", nothing = "a file";
    else if (tool == "edit_file" || tool == "apply_edits") verb = "Editing", nothing = "a file";
    else if (tool == "read_file" || tool == "read_lines") verb = "Reading", nothing = "a file";
    else if (tool == "list_files" || tool == "list_dir" || tool == "list_directory") verb = "Listing", nothing = "the files";
    else if (tool == "search_files" || tool == "search" || tool == "grep" || tool == "find_files") verb = "Searching for", nothing = "text";
    else if (tool == "run_shell" || tool == "run_command" || tool == "start_job" || tool == "start_terminal") verb = "Running", nothing = "a command";
    else if (tool == "run_workflow") verb = "Running the workflow", nothing = "";
    else if (tool == "web_search") verb = "Searching the web for", nothing = "";
    else if (tool == "fetch_url" || tool == "read_page" || tool == "web_fetch") verb = "Reading", nothing = "a page";
    else if (tool == "check_page" || tool == "browse_page") verb = "Opening in a browser", nothing = "";
    else if (tool == "find_symbol") verb = "Looking up", nothing = "a name";
    else if (tool == "delegate_task") verb = "Helper:", nothing = "working";
    else {
        verb = replace_all(tool, "_", " ");
        if (!verb.empty()) verb[0] = static_cast<char>(std::toupper(static_cast<unsigned char>(verb[0])));
    }
    std::string label = verb;
    if (!shown.empty()) label += " " + shown;
    else if (!nothing.empty()) label += " " + nothing;
    if (lines > 0 && (tool == "write_file" || tool == "edit_file" || tool == "apply_edits")) label += " · " + std::to_string(lines) + (lines == 1 ? " line" : " lines");
    return label;
}

std::string subject_from_arguments(const std::string& head) {
    for (const char* key : {"path", "command", "query", "url", "name", "task"}) {
        const std::string quoted = std::string("\"") + key + "\"";
        size_t at = head.find(quoted);
        if (at == std::string::npos) continue;
        at = head.find(':', at + quoted.size());
        if (at == std::string::npos) continue;
        at = head.find_first_not_of(" \t\r\n", at + 1);
        if (at == std::string::npos || head[at] != '"') continue;
        std::string value;
        for (size_t i = at + 1; i < head.size(); i++) {
            const char c = head[i];
            if (c == '"') return value;
            if (c == '\\' && i + 1 < head.size()) {
                const char next = head[++i];
                value += next == 'n' ? ' ' : next == 't' ? ' ' : next;
                continue;
            }
            value += c;
        }
        // The value is still arriving: wait for all of it rather than show it growing.
        return "";
    }
    return "";
}

std::string elapsed(int seconds) {
    seconds = std::max(0, seconds);
    if (seconds < 60) return std::to_string(seconds) + "s";
    char text[24];
    std::snprintf(text, sizeof text, "%dm %02ds", seconds / 60, seconds % 60);
    return text;
}

std::string thinking_header(const Item& item, Clock::time_point now) {
    const int seconds = item.seconds(now);
    if (item.running()) return "Thinking · " + elapsed(seconds);
    // Thinking read back from the session: "Thought for 12s" when its time was kept, else "Thought".
    if (item.replayed && seconds <= 0) return reasoning::kCaption;
    return "Thought for " + elapsed(std::max(1, seconds));
}

void Waiting::sent(const std::string& text) {
    const std::string trimmed = trim(text);
    if (!trimmed.empty()) messages_.push_back(trimmed);
}

bool Waiting::given(const std::string& text) {
    const auto found = std::find(messages_.begin(), messages_.end(), trim(text));
    if (found == messages_.end()) return false;
    messages_.erase(found);
    return true;
}

bool Waiting::apply(const AgentEvent& event) {
    if (event.kind != AgentEvent::Kind::Steered && event.kind != AgentEvent::Kind::FollowUp) return false;
    return given(event.text);
}

// ---- Markdown blocks --------------------------------------------------------------------------------------------

namespace {
std::string kind_of_line(const std::string& trimmed) {
    if (starts_with(trimmed, "```")) return "code";
    if (starts_with(trimmed, "#")) return "heading";
    if (starts_with(trimmed, "|")) return "table";
    if (starts_with(trimmed, "- ") || starts_with(trimmed, "* ") || starts_with(trimmed, "+ ")) return "list";
    size_t digits = 0;
    while (digits < trimmed.size() && std::isdigit(static_cast<unsigned char>(trimmed[digits]))) digits++;
    if (digits > 0 && digits + 1 < trimmed.size() && (trimmed[digits] == '.' || trimmed[digits] == ')') && trimmed[digits + 1] == ' ') return "list";
    return "prose";
}
}  // namespace

std::vector<Block> blocks(const std::string& text, bool final) {
    std::vector<Block> found;
    std::optional<Block> current;
    const auto close = [&](size_t end) {
        if (!current) return;
        current->end = end;
        current->text = text.substr(current->start, end - current->start);
        current->closed = true;
        found.push_back(*current);
        current.reset();
    };
    const auto begin = [&](const std::string& kind, size_t at) {
        current = Block{kind, "", at, at, false};
    };
    size_t at = 0;
    while (at < text.size()) {
        const size_t newline = text.find('\n', at);
        const bool whole = newline != std::string::npos;
        const size_t next = whole ? newline + 1 : text.size();
        std::string line = text.substr(at, (whole ? newline : text.size()) - at);
        if (!line.empty() && line.back() == '\r') line.pop_back();
        const std::string trimmed = trim(line);
        if (!whole && !final) {
            // An unfinished line: it joins the open block, or starts the tail.
            if (!current && !trimmed.empty()) begin(kind_of_line(trimmed), at);
            break;
        }
        if (current && current->kind == "code") {
            if (starts_with(trimmed, "```")) close(next);
            at = next;
            continue;
        }
        if (trimmed.empty()) {
            close(at);
            at = next;
            continue;
        }
        const std::string kind = kind_of_line(trimmed);
        // An indented line under a list item belongs to it.
        const bool continues = current && ((current->kind == kind && kind != "heading") || (current->kind == "list" && kind == "prose" && !line.empty() && std::isspace(static_cast<unsigned char>(line[0]))) ||
                                           (current->kind == "prose" && kind == "prose"));
        if (!continues) {
            close(at);
            begin(kind, at);
        }
        if (kind == "heading") close(next);
        at = next;
    }
    if (current) {
        if (final) close(text.size());
        else {
            current->end = text.size();
            current->text = text.substr(current->start);
            found.push_back(*current);
        }
    }
    return found;
}

std::string LineStream::feed(const std::string& piece) {
    std::string out;
    tail_ += piece;
    size_t end;
    while ((end = tail_.find('\n')) != std::string::npos) {
        const std::string line = tail_.substr(0, end + 1);
        tail_.erase(0, end + 1);
        const std::string trimmed = trim(line);
        if (fence_) {
            // The whole fence goes out when it closes.
            block_ += line;
            if (starts_with(trimmed, "```")) {
                fence_ = false;
                out += block_;
                block_.clear();
            }
            continue;
        }
        if (starts_with(trimmed, "```")) {
            out += block_;
            block_ = line;
            fence_ = true;
            continue;
        }
        if (starts_with(trimmed, "|")) {
            // A table goes out once a line that is not part of it arrives.
            block_ += line;
            continue;
        }
        out += block_;
        block_.clear();
        out += line;
    }
    return out;
}

std::string LineStream::finish() {
    std::string out = block_ + tail_;
    block_.clear();
    tail_.clear();
    fence_ = false;
    return out;
}

}  // namespace mason::live
