// The interactive mason session for Linux. It needs no options: it finds a running model, restarts the one
// used last, offers the coding models on this computer, or suggests a download that fits.
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <csignal>
#include <cstdlib>
#include <future>
#include <map>
#include <set>
#include <iostream>
#include <mutex>
#include <thread>

#include "engine_devices.hpp"
#include "model_needs.hpp"
#include "generation.hpp"
#include "notes.hpp"
#include "language.hpp"
#include "least_used.hpp"
#include "agent.hpp"
#include "open_question.hpp"
#include "edits.hpp"
#include "changes_card.hpp"
#include "keep.hpp"
#include "downloads.hpp"
#include "hub_header.hpp"
#include "transfer.hpp"
#include "sanitized.hpp"
#include "review.hpp"
#include "planning.hpp"
#include "schedules.hpp"
#include "script.hpp"
#include "session_lock.hpp"
#include "experiments.hpp"
#include "delivery.hpp"
#include "background.hpp"
#include "background_command.hpp"
#include "gpu_lock.hpp"
#include "helpers.hpp"
#include "bundles.hpp"
#include "mcp_environment.hpp"
#include "models.hpp"
#include "model_card.hpp"
#include "model_panels.hpp"
#include "model_updates.hpp"
#include "model_memory.hpp"
#include "catalogue.hpp"
#include "access.hpp"
#include "asks.hpp"
#include "visuals.hpp"
#include "documents.hpp"
#include "updates.hpp"
#include "chat.hpp"
#include "message_box.hpp"
#include "abilities.hpp"
#include "step_out.hpp"
#include "sandbox.hpp"
#include "scenes.hpp"
#include "discover.hpp"
#include "terminal.hpp"
#include "typing.hpp"
#include "trust.hpp"
#include "trust_question.hpp"
#include "live.hpp"
#include "models_view.hpp"
#include "file_mentions.hpp"
#include "search_settings.hpp"
#include "web.hpp"
#include "design.hpp"
#include "browser.hpp"

#include <termios.h>
#include <unistd.h>

using namespace mason;
using term::paint;

namespace {

volatile std::sig_atomic_t g_interrupts = 0;  // Ctrl+C presses seen at the prompt
volatile std::sig_atomic_t g_ending = 0;      // the terminal closed or a stop was requested
std::atomic<bool>* g_running_cancel = nullptr;

void on_interrupt(int) {
    if (g_running_cancel) g_running_cancel->store(true);
    else g_interrupts = g_interrupts + 1;
}
void on_ending(int) { g_ending = 1; if (g_running_cancel) g_running_cancel->store(true); }

const char* const kSpinner[] = {"⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"};

std::string label_of(const std::string& tool) { return replace_all(tool, "_", " "); }

/// A line typed without being shown (an API key). Nothing at the end of input.
std::optional<std::string> read_hidden() {
    termios before{};
    const bool tty = isatty(0) && tcgetattr(0, &before) == 0;
    if (tty) {
        termios quiet = before;
        quiet.c_lflag &= ~static_cast<tcflag_t>(ECHO);
        quiet.c_lflag |= ECHONL;
        tcsetattr(0, TCSANOW, &quiet);
    }
    std::string line;
    const bool got = static_cast<bool>(std::getline(std::cin, line));
    if (tty) tcsetattr(0, TCSANOW, &before);
    if (!got) {
        std::cin.clear();
        return std::nullopt;
    }
    return line;
}

/// Runs Test once and prints how it went: "Found 8 results in 0.6 s" or the §4 words.
void search_test_line(const fs::path& home, const std::string& query) {
    term::line(paint(term::dim, "  Searching for \"" + query + "\"…"));
    const web::SearchCheck check = web::test_search(home, query);
    if (check.found) term::line("  " + paint(term::green, "✓ ") + check.text);
    else term::line("  " + paint(term::yellow, check.text));
}

/// /search: where web_search sends searches (docs/design/search-providers.md §5). The same files as Settings.
void search_command(const std::string& rest, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    const auto show = [&] { term::line("  Web search: " + search_settings::summary(home)); };
    if (verb.empty()) {
        show();
        term::line(paint(term::dim, "  /search use duckduckgo|searxng ADDRESS|brave|tavily · /search test [query]"));
        return;
    }
    if (verb == "test") {
        const std::string query = trim(trim(rest).substr(4));
        search_test_line(home, query.empty() ? search_settings::kTestQuery : query);
        return;
    }
    if (verb != "use" || words.size() < 2 || !search_settings::known(to_lower(words[1]))) {
        term::line(paint(term::yellow, "  /search use duckduckgo, /search use searxng ADDRESS, /search use brave or /search use tavily."));
        return;
    }
    const std::string provider = to_lower(words[1]);
    search_settings::Choice choice = search_settings::to_change(home);
    if (provider == search_settings::kSearxng) {
        const std::string typed = words.size() >= 3 ? words[2] : choice.searxng;
        const std::optional<std::string> address = search_settings::searxng_address(typed);
        if (!address) {
            term::line(paint(term::yellow, std::string("  ") + search_settings::kBadAddress));
            return;
        }
        choice.searxng = *address;
    }
    if (search_settings::needs_key(provider)) {
        const bool saved = !search_settings::key(home, provider).empty();
        term::write("  " + search_settings::name(provider) + " API key" + (saved ? " (Enter keeps the saved one)" : "") + ": ");
        const std::string key = trim(read_hidden().value_or(""));
        if (!key.empty()) search_settings::save_key(home, provider, key);
        if (search_settings::key(home, provider).empty()) term::line(paint(term::dim, "  " + search_settings::key_link_text(provider) + ": " + search_settings::key_link(provider)));
    }
    choice.provider = provider;
    // The choice is saved even when the test that follows fails.
    search_settings::save(home, choice);
    show();
    search_test_line(home, search_settings::kTestQuery);
}

/// What a request prints while it runs (docs/design/live-runs.md): answer text goes into scrollback line by line as it
/// arrives; thinking is the status `Thinking 8s`, then a dim `Thought for 8s` over the thinking itself; a tool row shows above the status
/// line from the moment its call starts and is replaced by its ✓ / ✗ line when it ends. Used on the terminal loop only.
class LivePrinter {
public:
    using Clock = live::Clock;
    /// `root` is the project folder, where a reply's charts and diagrams are saved (.mason/out); empty is the current folder.
    explicit LivePrinter(std::function<void(const Activity&)> show, std::string root = "") : show_(std::move(show)), root_(std::move(root)) { turn_.start(); }

    void event(const AgentEvent& event) {
        if (event.kind == AgentEvent::Kind::FollowUp) {
            // A follow-up starts a new live turn; what the last one held back goes out first.
            turn_.finish();
            settle();
            turn_.apply(event);
            printed_.clear();
            return;
        }
        if (event.kind == AgentEvent::Kind::Caught || event.kind == AgentEvent::Kind::Progress) return;
        if (event.kind == AgentEvent::Kind::Discarded) {
            // What was printed stays in the scrollback. Its last line ends there, and what was held back is not printed.
            if (line_open_) term::raw_text("\n");
            line_open_ = false;
            stream_ = live::LineStream();
        }
        // A helper's card is printed by the caller; here it only claims its row.
        turn_.apply(event);
        settle();
        if (event.kind == AgentEvent::Kind::Text) write_text(event.text);
        // update_plan's list is printed whole each time it changes.
        if (event.kind == AgentEvent::Kind::Plan) write_text("\nPlan:\n" + event.text + "\n");
    }
    /// The run ended: open text and thinking close, rows still running end.
    void finish() {
        turn_.finish();
        settle();
    }
    /// The rows of tools and checks still running, for the lines above the status.
    std::vector<std::string> rows(Clock::time_point now) const {
        std::vector<std::string> made;
        const std::string spin = spinner(now);
        for (const live::Item& item : turn_.items) {
            if (!item.running() || (item.kind != live::ItemKind::Tool && item.kind != live::ItemKind::Check)) continue;
            if (item.kind == live::ItemKind::Tool && item.tool == "delegate_task") continue;
            const std::string label = item.kind == live::ItemKind::Check ? item.text : live::tool_label(item.tool, item.subject, item.lines);
            const std::string time = term::right_align(live::elapsed(item.seconds(now)), 6);
            made.push_back("  " + paint(term::accent, spin) + " " + paint(term::dim, time) + "  " + term::clip(replace_all(label, "\n", " "), std::max(20, term::width() - 14)));
        }
        return made;
    }
    /// The phase the status names: Getting ready, Thinking, Writing, Working, Checking. Never a row's label or counts.
    std::string doing(Clock::time_point now) { return turn_.phrase(now); }
    /// A frame streaming in (docs/design/design-live.md §0): "Drawing home.html · 212 lines", for the status line.
    std::string drawing() const {
        for (const live::Item& item : turn_.items) {
            if (!item.running() || item.kind != live::ItemKind::Tool) continue;
            if (item.tool != "write_file" && item.tool != "create_file" && item.tool != "replace_file") continue;
            const std::string path = trim(item.subject);
            if (design::is_frame_path(path, "design") || design::is_frame_path(path, "designs")) return live::tool_label(item.tool, path, item.lines);
        }
        return "";
    }
    /// The words the last text item streamed, so the end of the run does not print the answer again.
    std::string last_text() const {
        for (auto it = turn_.items.rbegin(); it != turn_.items.rend(); ++it) {
            if (it->kind == live::ItemKind::Text) return it->text;
        }
        return "";
    }
    /// The spinner's frame from the clock, about eight frames a second however often the screen is drawn.
    static std::string spinner(Clock::time_point now) {
        const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(now.time_since_epoch()).count();
        return kSpinner[(ms / 125) % 10];
    }

private:
    /// Saved rules, workflows and language servers that can't be read are said when a run needs them: a line of its own in a
    /// terminal; a script reads it once, on stderr, apart from the answers.
    static bool say_rules_unread(const live::Item& item) {
        if (item.state != kNoteState || (item.text.find(ApprovalRules::kUnheld) == std::string::npos && !starts_with(item.text, workflows::kLeftOut) && !starts_with(item.text, language_servers::kNamedServers))) return false;
        static std::set<std::string> said;
        if (term::interactive) {
            for (const std::string& row : term::fold("── " + item.text + " ──", std::max(20, term::width() - 4))) term::line(paint(term::dim, "  " + row));
        } else if (said.insert(item.text).second) {
            std::cerr << item.text << std::endl;
        }
        return true;
    }

    /// Prints, in order, what has ended since the last look.
    void settle() {
        for (const live::Item& item : turn_.items) {
            if (printed_.count(item.id)) continue;
            switch (item.kind) {
                case live::ItemKind::Preparing:
                    if (!item.running()) printed_.insert(item.id);
                    break;
                case live::ItemKind::Thinking:
                    if (!item.closed) break;
                    printed_.insert(item.id);
                    term::line(paint(term::dim, "  Thought for " + live::elapsed(std::max(1, item.seconds()))));
                    // The thinking itself, dim, before the reply it led to (as Codex and Claude show it).
                    for (const std::string& thought : split(::mason::reasoning::keep(item.text), '\n')) term::line(paint(term::dim, "    " + thought));
                    break;
                case live::ItemKind::Text:
                    if (!item.closed || item.id != streaming_) break;
                    printed_.insert(item.id);
                    end_text();
                    break;
                case live::ItemKind::Tool:
                    if (item.running()) break;
                    printed_.insert(item.id);
                    if (item.activity) show_(*item.activity);
                    else term::line("  " + paint(term::red, "✗") + " " + paint(term::bold, live::tool_label(item.tool, item.subject, item.lines, true)));
                    break;
                case live::ItemKind::Check: {
                    if (item.running()) break;
                    printed_.insert(item.id);
                    if (say_rules_unread(item)) break;
                    // A compaction is one muted line, as on Windows (small-model-harness.md §6). A longer note goes on under it.
                    if (item.state == kNoteState) {
                        if (item.text == trust::kLeftOut && !term::interactive) { say_left_out(); break; }
                        const std::vector<std::string> rows = term::fold(item.text, std::max(20, term::width() - 9));
                        for (size_t at = 0; at < rows.size(); at++) term::line(paint(term::dim, (at == 0 ? "  ── " : "   ") + rows[at] + (at + 1 == rows.size() ? " ──" : "")));
                        break;
                    }
                    const std::string mark = item.state == "completed" ? paint(term::green, "✓") : paint(term::red, "✗");
                    term::line("  " + mark + " " + paint(term::dim, item.text));
                    break;
                }
            }
        }
    }
    void write_text(const std::string& piece) {
        if (turn_.items.empty()) return;
        const live::Item& item = turn_.items.back();
        if (item.kind != live::ItemKind::Text || item.closed) return;
        if (item.id != streaming_) {
            // A new piece of text: a blank line before it, as before an answer.
            streaming_ = item.id;
            stream_ = live::LineStream();
            line_open_ = false;
            term::line();
            if (!term::styled) {
                // Not a terminal: the words go straight through, with nothing held back.
                term::raw_text(trim_leading_newlines(item.text));
                line_open_ = !item.text.empty() && item.text.back() != '\n';
                return;
            }
            out(stream_.feed(item.text));
            return;
        }
        if (!term::styled) {
            term::raw_text(piece);
            line_open_ = !piece.empty() ? piece.back() != '\n' : line_open_;
            return;
        }
        out(stream_.feed(piece));
    }
    void end_text() {
        if (!term::styled) {
            if (line_open_) term::raw_text("\n");
            line_open_ = false;
            // The words went through as written; a chart or diagram in them is saved and named in one line.
            for (const live::Item& item : turn_.items) {
                if (item.id != streaming_) continue;
                for (const std::string& note : term::saved_notes(item.text, root_)) term::line(note);
            }
            return;
        }
        out(stream_.finish());
    }
    void out(const std::string& ready) {
        if (ready.empty()) return;
        std::string text = ready;
        if (text.back() == '\n') text.pop_back();
        for (const std::string& line : term::rich(text, root_, true, term::width() - 2)) term::line("  " + line);
    }
    static std::string trim_leading_newlines(const std::string& text) {
        const size_t first = text.find_first_not_of("\r\n");
        return first == std::string::npos ? "" : text.substr(first);
    }

    std::function<void(const Activity&)> show_;
    std::string root_;
    live::Turn turn_;
    std::set<std::string> printed_;
    std::string streaming_;
    live::LineStream stream_;
    bool line_open_ = false;
};

/// Use the last model if still listed, otherwise require a unique local replacement.
/// Worked out on its own thread while the session store loads (docs/design/harness-speed.md §9).
struct Discovered {
    std::optional<ModelEndpoint> endpoint;
    std::string name;
    bool recent = false;
    bool multiple = false;
};
bool lists_model(const ModelEndpoint& target) {
    const auto listed = OpenAIClient::models(target.url, target.key);
    return listed && std::find(listed->begin(), listed->end(), target.model) != listed->end();
}

Discovered replacement_model() {
    Discovered found;
    for (const auto& server : detect_servers()) {
        const auto& target = server.endpoint;
        if (target.model.empty() || !LocalModel::chat_name(target.model) || found.endpoint == target) continue;
        if (found.endpoint) return {std::nullopt, "", false, true};
        found = {target, target.model + " (" + server.name + ")"};
    }
    return found;
}
Discovered discover_running_model() {
    try {
        if (const auto last = Preferences::load().last_endpoint; last && !last->model.empty() &&
            LocalModel::chat_name(last->model) && lists_model(*last)) return {*last, last->model, true};
        return replacement_model();
    } catch (const std::exception&) {
        return {};
    }
}

constexpr auto choose_running = "Several local models are running. Choose one with /model NUMBER.";

// A server can replace its model on the same port between two turns. Never replay a request after it started.
bool ensure_model(std::optional<ModelEndpoint>& endpoint, std::string& name, bool pinned) {
    if (endpoint && lists_model(*endpoint)) return true;
    if (!endpoint || (!pinned && !is_remote_url(endpoint->url) && endpoint->key.empty())) {
        const auto found = replacement_model();
        if (found.multiple) { term::line(paint(term::yellow, choose_running)); return false; }
        if (found.endpoint) {
            endpoint = found.endpoint;
            name = found.name;
            Preferences preferences = Preferences::load();
            preferences.last_endpoint = endpoint;
            preferences.save();
            term::line(paint(term::dim, "  Using " + name + " at " + endpoint->url));
            return true;
        }
    }
    term::line(paint(term::yellow, endpoint ? "  " + name + " is not answering at " + endpoint->url + ". Start it again or choose another with /model."
                                          : "  No model is running. Start one or choose a connection with /model."));
    return false;
}

/// `/thinking [auto|off|low|medium|high]` (and `/reasoning`), for a session or a chat. True when `level` changed.
bool thinking_command(std::string& level, const std::string& rest, const std::optional<ModelEndpoint>& endpoint, const std::string& name) {
    const std::string asked = to_lower(trim(rest));
    if (!asked.empty()) {
        const std::optional<std::string> chosen = thinking::parse(asked);
        if (!chosen) throw Error(thinking::kUsage);
        level = *chosen;
    }
    term::line("  Thinking: " + paint(term::bold, thinking::label(level)) + (asked.empty() ? paint(term::dim, "  ·  /thinking auto|off|low|medium|high") : ""));
    const std::optional<DeclaredAbilities> declared = endpoint ? abilities::remembered(abilities::key_for(*endpoint)) : std::nullopt;
    if (declared && !declared->thinks()) term::line(paint(term::dim, "  " + name + " doesn't say it thinks, so this may change nothing."));
    return !asked.empty();
}

/// The running server a `/model NUMBER or NAME` means: a row of the list, else the one whose model has that name.
const RunningServer* server_named(const std::vector<RunningServer>& servers, const std::string& asked) {
    if (asked.find_first_not_of("0123456789") == std::string::npos) {
        const size_t number = asked.size() <= 9 ? std::stoul(asked) : 0;
        return number >= 1 && number <= servers.size() ? &servers[number - 1] : nullptr;
    }
    for (const bool exact : {true, false}) {
        const RunningServer* found = nullptr;
        for (const RunningServer& server : servers) {
            if (!(exact ? to_lower(server.endpoint.model) == to_lower(asked) : contains_ci(server.endpoint.model, asked))) continue;
            if (found) throw Error("Multiple matches. Use /model NUMBER.");
            found = &server;
        }
        if (found) return found;
    }
    return nullptr;
}

/// A StreamSink that hands each piece to `emit` as the engine's events.
StreamSink sink_of(const std::function<void(const AgentEvent&)>& emit) {
    StreamSink sink;
    sink.text = [emit](const std::string& piece) { emit({AgentEvent::Kind::Text, piece, {}}); };
    sink.reasoning = [emit](const std::string& piece) { emit({AgentEvent::Kind::Reasoning, piece, {}}); };
    sink.tool_call_started = [emit](size_t index, const std::string& name) {
        AgentEvent event{AgentEvent::Kind::ToolCallStarted, name, {}};
        event.index = index;
        emit(event);
    };
    sink.tool_args = [emit](size_t index, size_t bytes, size_t lines, const std::string& head) {
        AgentEvent event{AgentEvent::Kind::ToolArgs, head, {}};
        event.index = index;
        event.bytes = bytes;
        event.lines = lines;
        emit(event);
    };
    return sink;
}

/// /theme and "mason theme": lists the families, or saves one to appearance.json for the CLI and the app.
void theme_command(const std::string& asked) {
    const std::string name = trim(asked);
    const std::string mode = to_lower(name);
    if (mode == "light" || mode == "dark" || mode == "system") {
        try {
            theme::save_mode(data_home(), mode);
        } catch (const std::exception& error) {
            term::line(paint(term::red, "  The mode could not be saved: ") + error.what());
            return;
        }
        term::line("  " + paint(std::string(term::accent) + term::bold, "✓") + " Mode set to " + paint(term::accent, mode) + paint(term::dim, ". Mason Agent uses it the next time it starts."));
        return;
    }
    if (!name.empty()) {
        const theme::Family* found = theme::try_find(name);
        if (!found) {
            std::vector<std::string> slugs;
            for (const theme::Family& item : theme::families()) slugs.push_back(item.slug());
            term::line(paint(term::red, "  No theme called " + name + ". ") + "Choose one of: " + join(slugs, ", ") + ".");
            return;
        }
        theme::save(data_home(), *found);
        term::use_theme(*found);
        term::line("  " + paint(std::string(term::accent) + term::bold, "✓") + " Theme set to " + paint(term::accent, found->name) + paint(term::dim, ". Mason Agent uses it the next time it starts."));
        return;
    }
    term::line();
    for (const theme::Family& item : theme::families()) {
        const bool current = &item == term::family;
        const std::string swatch = term::styled ? term::style("38;2;" + term::rgb_code(item.dark.accent)) + "■" + term::reset + " " + term::style("38;2;" + term::rgb_code(item.light.accent)) + "■" + term::reset : "";
        term::line("  " + (current ? paint(std::string(term::accent) + term::bold, "›") : std::string(" ")) + " " + swatch + " " + term::pad(item.slug(), 12) + (current ? paint(term::dim, "current") : ""));
    }
    term::line(paint(term::dim, "  Mode: " + theme::saved_mode(data_home())));
    term::line(paint(term::dim, "  /theme NAME chooses one; /theme light|dark|system sets the mode. Both are shared with Mason Agent."));
}

/// What the engine reports while a request runs, handed from its thread to the terminal loop.
struct RunFeed {
    std::mutex lock;
    /// The engine's events in the order they happened, for the terminal loop to print.
    std::vector<AgentEvent> events;
    RunProgress progress;
    /// What the engine asks the user now.
    OpenQuestion<bool> question;
    bool done = false;
    /// A helper's live line while it works, and the lines to print for what it finished.
    std::string helper_live;
    std::vector<std::string> helper_lines;
    std::map<std::string, size_t> helper_printed;
    std::map<std::string, size_t> helper_caught;

    void helper(const Activity& activity) {
        const std::optional<helpers::Card> card = helpers::Card::from_text(activity.helper);
        if (!card) return;
        size_t& printed = helper_printed[activity.id];
        if (printed == 0 && card->rows.empty() && card->running) helper_lines.push_back("  " + helpers::live_line(*card));
        // Each step the helper finished, indented under it, in order.
        while (printed < card->rows.size() && card->rows[printed].state != "running") {
            const helpers::Row& row = card->rows[printed++];
            const std::string mark = row.state == "completed" ? "\u2713" : row.state == "denied" ? "\u2298" : row.state == "skipped" ? "\u21bb" : "\u2717";
            std::string line = "      " + mark + " " + label_of(row.tool) + " " + replace_all(row.subject, "\n", " ");
            if (row.added || row.removed) line += "  +" + std::to_string(row.added) + " \u2212" + std::to_string(row.removed);
            helper_lines.push_back(line);
        }
        size_t& caught_seen = helper_caught[activity.id];
        while (caught_seen < card->caught.size()) helper_lines.push_back("      \u26e8 Mason caught: " + caught::label(card->caught[caught_seen++].kind));
        if (card->running) helper_live = helpers::live_line(*card);
        else {
            helper_live.clear();
            if (card->report && printed != static_cast<size_t>(-1)) {
                helper_lines.push_back("  " + helpers::live_line(*card));
                helper_lines.push_back("    " + helpers::closing(*card));
                printed = static_cast<size_t>(-1);
            }
        }
    }

    void push(const AgentEvent& event) {
        std::lock_guard<std::mutex> guard(lock);
        if (event.kind == AgentEvent::Kind::Progress) { progress = event.progress; return; }
        if (event.kind == AgentEvent::Kind::Helper) helper(event.activity);
        events.push_back(event);
    }
    /// The live strip: "Mason caught 2 · 1 of 3 checks pass · 41.2 tok/s · 8.1K / 32K".
    std::string strip() {
        std::lock_guard<std::mutex> guard(lock);
        return join(progress.strip(), " \u00b7 ");
    }
    /// A helper's live line while one works.
    std::string helper_doing() {
        std::lock_guard<std::mutex> guard(lock);
        return helper_live;
    }
};

class Cli {
public:
    Cli(SessionStore& store, Workspace workspace, Session session) : store_(store), workspace_(std::move(workspace)), session_(std::move(session)) {
        // The project's one design state, without a watcher: it records what Mason checked (design-live.md §1).
        try {
            design_state_ = std::make_unique<design::DesignState>(workspace_.root(), store_.home(), false);
        } catch (const std::exception&) {
        }
    }

    std::optional<ModelEndpoint> endpoint;
    std::string endpoint_name;

    bool pinned = false;
    void remember(const ModelEndpoint& chosen, const std::string& name) { use(chosen, name, true); }

    void set_permission(Permission permission) {
        session_.permission = permission;
        session_.ask_only = permission == Permission::ReadOnly;
        // Plan also ends "Allow all commands this session".
        if (session_.ask_only) access_tools::set_commands_allowed(session_.id, false);
        store_.save(session_);
    }

    /// `note` is what to say about the session it starts with: newer ones that are open elsewhere.
    void loop(bool resumed, const std::string& note) {
        // A newer version whose files were changing places when Mason was stopped is finished before a model is started.
        downloads::settle(store_.home());
        if (!endpoint) find_running_model();
        std::vector<std::string> lines = {
            paint(std::string(term::bold) + term::accent, "Mason Agent") + paint(term::dim, "  ·  " + workspace_.root()),
            paint(term::dim, "model ") + (endpoint ? endpoint_name : paint(term::yellow, needs_choice_ ? "choose with /model" : "none running")) + paint(term::dim, "  ·  " + access_status() + "  ·  /help for commands"),
        };
        if (resumed) lines.push_back(paint(term::dim, "resumed ") + session_.title + paint(term::dim, "  ·  " + std::to_string(session_.turns.size()) + " requests  ·  " + session_.state));
        term::line();
        // In a wide colour terminal the app icon sits at the left with the session lines beside its middle.
        const std::vector<std::string> picture = term::picture();
        if (picture.empty()) {
            for (const std::string& text : lines) term::line("  " + text);
        } else {
            const int first = (static_cast<int>(picture.size()) - static_cast<int>(lines.size())) / 2;
            for (int row = 0; row < static_cast<int>(picture.size()); row++) {
                const int at = row - first;
                term::line("  " + picture[row] + (at >= 0 && at < static_cast<int>(lines.size()) ? "   " + lines[at] : ""));
            }
        }
        if (!note.empty()) term::line("  " + paint(term::dim, note));
        // A newer release, from the last check; the cache is refreshed in the background, at most once a day. The
        // download of a release that is installed by now is cleared first.
        {
            updates::prune(store_.home());
            const updates::State cached = updates::load(store_.home());
            if (const std::string version = updates::notice(cached, false); !version.empty()) term::line("  " + paint(term::dim, "Mason " + version + " is available: " + cached.url));
            checks_.start([home = store_.home()](const CancelToken& stop) { updates::check(home, false, std::time(nullptr), nullptr, nullptr, stop); });
            // A newer llama.cpp for the build Mason manages, from the last daily check.
            const std::string runtime = llama::find();
            if (const auto newer = llama::update_for(runtime, llama::load_check(data_home()))) {
                term::line("  " + paint(term::dim, "llama.cpp " + newer->tag + " is out (you have b" + std::to_string(llama::build_of(runtime)) + ") · /models runtime"));
            }
            checks_.start([](const CancelToken& stop) { llama::check(data_home(), false, std::time(nullptr), nullptr, stop); });
        }
        // Say which model was picked and why, so a run never starts on a model nobody chose without a word.
        if (endpoint && !picked_.empty()) term::line("  " + paint(term::dim, picked_));
        if (needs_choice_) term::line(paint(term::yellow, choose_running));
        else if (!endpoint) first_run();
        announce_background();
        while (true) {
            announce_background();
            // The session this terminal went on from is free for another mason, and so is one that Mason Agent goes on
            // with too while nothing is done here.
            const bool shared = handed_off_ == session_.id;
            store_.leave(shared ? std::set<std::string>{} : std::set<std::string>{session_.id});
            if (!shared) store_.take(session_.id);
            const std::optional<std::string> input = read_request();
            if (!input) { term::line(); return; }
            if (input->empty()) continue;
            try {
                ours_ = take_back();
                if (!ours_ && !session_lock::leaves_alone(*input)) throw Error(session_lock::kElsewhere);
                if (*input == "\x1b\x1b" || *input == "^[^[") { rewind_command(""); continue; }
                if ((*input)[0] == '/') { if (!command(*input)) return; }
                else send(answer_ask(*input));
            } catch (const Cancelled&) {
                term::line(paint(term::yellow, "  Cancelled."));
            } catch (const std::exception& error) {
                term::line(paint(term::red, std::string("✗ ") + error.what()));
            }
        }
    }

    /// After /design open the session goes on in Mason Agent too. Before anything is done with it here, what was done
    /// there is read and said. False while Mason Agent works in it.
    bool take_back() {
        if (handed_off_ != session_.id) return true;
        // The app leaves it within a second of the last thing done there.
        for (int tries = 0; tries < 15 && !store_.take(session_.id); tries++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        if (!store_.take(session_.id)) return false;
        if (const std::optional<Session> latest = store_.open(session_.id)) {
            for (size_t i = session_.turns.size(); i < latest->turns.size(); i++) term::line(paint(term::dim, "  In Mason Agent: ") + term::clip(replace_all(latest->turns[i].request, "\n", " "), std::max(20, term::width() - 20)));
            session_ = *latest;
        }
        return true;
    }

    void shutdown() {
        term::raw(false);
        // The daily checks may still be talking to GitHub: stop them and wait, before exit tears libcurl down.
        checks_.stop();
        // A download keeps its partial file, for /models resume.
        if (discover_) discover_->stop();
        loaded_.clear();
        // Every save is on disk before the program ends; one that could not be written is said.
        if (const std::string failed = SessionStore::write_errors(); !failed.empty()) term::problem("Mason could not save: " + failed);
    }

    /// `mason discover [TEXT]`: the full-screen browser, or printed lists for text, a pipe or a small window.
    int discover(const std::string& text) {
        if (text.empty() && term::interactive && term::styled && term::width() >= 80 && term::height() >= 20) {
            discover_terminal().browse();
            return 0;
        }
        return discover_terminal().command(text, true) ? 0 : 1;
    }

private:
    std::unique_ptr<DiscoverTerminal> discover_;
    DiscoverTerminal& discover_terminal() {
        if (discover_) return *discover_;
        DiscoverTerminal::Host host;
        host.files = [this](bool again) {
            if (again || listed_.empty()) listed_ = look_for_models();
            return listed_;
        };
        host.room = [this](const std::optional<MemoryReading>& reading) {
            memory_ = reading ? *reading : recent_memory(std::chrono::seconds(5));
            return room();
        };
        host.judged = [this](const LocalModel& file, const model_card::Room& where) -> std::optional<DiscoverTerminal::Host::Judged> {
            const MemoryProfile& profile = profile_of(file);
            if (profile.unreadable) return std::nullopt;
            const model_card::Room own = room_of(where, file);
            return DiscoverTerminal::Host::Judged{model_card::under(file, profile, {}, llama::find(), own.memory), own.free_for(file.path), records::find(abilities::key_of_file(file.path), store_.home())};
        };
        host.loaded = [this](const std::string& path) -> std::optional<int> {
            const ModelServer* server = loaded_.find(path);
            return server ? std::optional<int>(server->context) : std::nullopt;
        };
        host.in_use = [this] { return loaded_.in_use() ? std::string(loaded_.in_use()->model.path) : std::string(); };
        host.busy = [this](const std::string& label, const std::function<void(const CancelToken&, const DiscoverTerminal::Host::Say&)>& work) {
            busy<bool>(label, [&](const auto& progress, const CancelToken& cancel) {
                work(cancel, progress);
                return true;
            });
        };
        host.download = [this](const UnfinishedDownload& download) { return run_download(download, false); };
        host.ending = [] { return g_ending != 0 || g_interrupts != 0; };
        host.open = [](const std::string& uri) { updates::open(uri); };
        host.home = store_.home();
        return *(discover_ = std::make_unique<DiscoverTerminal>(std::move(host)));
    }
    /// The daily update checks started with the prompt. Stopped and joined on the way out, also when an error
    /// leaves the loop, so none is still inside libcurl when the process exits.
    StoppableThreads checks_;
    /// The folder, with the project it is a copy of when the session is a background run's.
    Workspace project() const { return Workspace(workspace_.root(), session_.project); }
    SessionStore& store_;
    Workspace workspace_;
    Session session_;
    /// The models this session loaded. All stop when mason ends.
    LoadedModels loaded_;
    ModelUpdates newest_;
    std::vector<LocalModel> listed_;
    std::vector<HubModel> found_;
    std::vector<models_view::Pick> picks_;
    std::chrono::steady_clock::time_point last_interrupt_{};
    /// Memory needs read from each listed model's metadata, and the last memory reading.
    std::map<std::string, MemoryProfile> profiles_;
    MemoryReading memory_;
    /// What was typed to leave the model list, kept as the start of the next request.
    std::string pending_input_;
    /// The request /rewind put back, for the next prompt to start with.
    std::string prefill_;

    /// The prompt with `start` already typed. After /design new's "Design ", the placeholder shows dim behind it until more is typed.
    std::optional<std::string> edit_line(const std::string& start) {
        return typing::edit(prompt(), start, [] { return g_ending != 0; },
                            [](const std::string& text) { return design::start_placeholder_shows(text) ? std::string(design::kStartPlaceholder) : std::string(); });
    }

    /// /rewind (docs/design/steps-and-rewind.md §4): pick one of your messages with the arrow keys, then Enter rewinds the
    /// files and the conversation, f only the files, c only the conversation; Esc cancels. Without a terminal:
    /// /rewind NUMBER [files|conversation|both]. The request goes back on the prompt.
    void rewind_command(const std::string& rest) {
        if (session_.turns.empty()) { term::line(paint(term::dim, "  Nothing to rewind in this session.")); return; }
        const std::vector<std::pair<std::string, std::string>> choices = keep::rewind_choices(session_, store_.home());
        const std::vector<std::string> words = split(rest, ' ', false);
        size_t chosen = session_.turns.size() - 1;
        std::optional<keep::Rewind> what;
        if (!words.empty()) {
            const int number = std::atoi(words[0].c_str());
            if (number < 1 || static_cast<size_t>(number) > session_.turns.size()) throw Error("Use /rewind NUMBER [files|conversation|both], with a number from 1 to " + std::to_string(session_.turns.size()) + ".");
            chosen = static_cast<size_t>(number) - 1;
            what = words.size() > 1 ? keep::rewind_from(to_lower(words[1])) : std::optional<keep::Rewind>(keep::Rewind::Both);
            if (!what) throw Error("Use files, conversation or both.");
        } else if (!term::interactive) {
            for (const std::string& line : rewind_list(choices, chosen, false)) term::line(line);
            term::line(paint(term::dim, "  /rewind NUMBER [files|conversation|both]"));
            return;
        } else {
            int drawn = 0;
            term::raw(true);
            while (!what) {
                std::vector<std::string> lines = rewind_list(choices, chosen, true);
                lines.push_back(paint(term::dim, "  Enter: files and conversation · f: files · c: conversation · Esc: cancel"));
                term::draw(lines, drawn);
                const int pressed = term::read_key();
                if (pressed == term::kUp && chosen > 0) chosen--;
                else if (pressed == term::kDown && chosen + 1 < session_.turns.size()) chosen++;
                else if (pressed == term::kEnter) what = keep::Rewind::Both;
                else if (pressed == 'f' || pressed == 'F') what = keep::Rewind::Files;
                else if (pressed == 'c' || pressed == 'C') what = keep::Rewind::Conversation;
                else if (pressed == term::kEscape || pressed == 3 || pressed == 'q') break;
            }
            term::raw(false);
            if (!what) { term::line(paint(term::dim, "  Nothing rewound.")); return; }
        }
        const std::string request = session_.turns[chosen].request;
        const keep::Outcome outcome = keep::rewind(session_, store_.home(), chosen, *what);
        store_.save(session_);
        if (!outcome.message.empty()) term::line(paint(term::green, "  ✓ ") + outcome.message);
        if (!outcome.conflicts.empty()) term::line(paint(term::yellow, "  Changed since, left alone: " + join(outcome.conflicts, ", ")));
        // Files only keeps the conversation, so the request stays in it; otherwise it goes back on the prompt.
        if (*what != keep::Rewind::Files) {
            if (term::interactive) prefill_ = request;
            else term::line(paint(term::dim, "  The request was: ") + request);
        }
    }
    /// The messages to rewind to, oldest first, numbered, the chosen one marked: `› 2  Make the atmosphere…  2 files`.
    static std::vector<std::string> rewind_list(const std::vector<std::pair<std::string, std::string>>& choices, size_t chosen, bool mark) {
        size_t widest = 0;
        for (const auto& [text, files] : choices) widest = std::max(widest, utf8_length(text));
        std::vector<std::string> lines;
        for (size_t i = 0; i < choices.size(); ++i) {
            const bool here = mark && i == chosen;
            const std::string padded = choices[i].first + std::string(widest - utf8_length(choices[i].first) + 2, ' ');
            const std::string line = std::string(here ? "› " : "  ") + std::to_string(i + 1) + "  " + padded + choices[i].second;
            lines.push_back(here ? paint(std::string(term::accent) + term::bold, line) : line);
        }
        return lines;
    }
    /// The high estimate for the running model, for the line above the prompt; 0 when not estimated.
    double run_gib_ = 0;

    /// The session's access level: "Ask before changes" (docs/design/access.md).
    std::string mode_name() const { return access_tools::choice(access_tools::level_of(session_)).name; }
    /// What Mason can touch and use: "Auto · Internet asks · Tools 12".
    std::string access_status() const {
        try {
            return access_tools::status(session_, store_.home());
        } catch (const std::exception&) {
            return access_tools::label(session_, store_.home());
        }
    }
    std::string prompt() const {
        return paint(term::dim, access_status() + " ") + paint(std::string(term::accent) + term::bold, "› ");
    }

    // ---- input -------------------------------------------------------------------------------------------------

    /// One line from the terminal, or nothing at end of input. Ctrl+C at the prompt asks once; a second press within five seconds leaves.
    std::optional<std::string> read_line() {
        while (true) {
            std::string line;
            errno = 0;
            if (std::getline(std::cin, line)) return line;
            if (g_ending) return std::nullopt;
            if (g_interrupts > 0) {
                g_interrupts = 0;
                std::cin.clear();
                clearerr(stdin);
                const auto now = std::chrono::steady_clock::now();
                if (last_interrupt_.time_since_epoch().count() != 0 && now - last_interrupt_ < std::chrono::seconds(5)) return std::nullopt;
                last_interrupt_ = now;
                term::line();
                term::line(paint(term::dim, "  Press Ctrl+C again or type /exit to leave."));
                term::write(prompt());
                continue;
            }
            return std::nullopt;
        }
    }

    /// The answer to a question that is answered with a line.
    std::string answer_line() {
        typing::comes_into_view();
        return typing::answered(trim(read_line().value_or("")));
    }

    /// One request. A trailing backslash continues on the next line.
    std::optional<std::string> read_request() {
        // What /rewind put back, or what was typed while Mason worked, is at the prompt to go on with.
        std::string start = std::exchange(prefill_, "");
        if (start.empty()) {
            start = typing::message.message();
            typing::message.clear();
        }
        std::string text;
        while (true) {
            term::line();
            // While this session's model runs, its status sits above the prompt.
            if (text.empty()) {
                if (const std::string footer = running_footer(); !footer.empty()) term::line(footer);
            }
            if (!start.empty() && term::interactive) {
                const std::optional<std::string> edited = edit_line(std::exchange(start, ""));
                if (!edited || !ends_with(*edited, "\\")) return edited;
                text = edited->substr(0, edited->size() - 1) + "\n";
                continue;
            }
            // A key typed to leave the model list starts the next request.
            const std::string typed = text.empty() ? pending_input_ : "";
            pending_input_.clear();
            term::write((text.empty() ? prompt() : paint(term::dim, "  … ")) + typed);
            std::optional<std::string> line = read_line();
            if (line) line = typed + *line;
            // Lines pasted at the prompt are one request.
            if (line && typing::came_with_more()) line = edit_line(*line + "\n");
            if (!line) return text.empty() ? std::nullopt : std::optional<std::string>(trim(text));
            if (!line->empty() && line->back() == '\\') { text += line->substr(0, line->size() - 1) + "\n"; continue; }
            return trim(text + *line);
        }
    }

    bool confirm(const std::string& question) {
        if (!term::interactive) { term::line("  " + question + " Not confirmed: there is no terminal to ask."); return false; }
        term::write("  " + question + "  " + paint(term::accent, "y") + " yes   " + paint(term::accent, "n") + " no  › ");
        const std::string answer = to_lower(answer_line());
        return answer == "y" || answer == "yes";
    }

    static bool stops(const typing::Press& pressed) { return pressed.kind == typing::Press::Kind::Escape || pressed.kind == typing::Press::Kind::Interrupt; }

    /// Runs work on another thread behind a status line. Esc or Ctrl+C cancels it; anything else typed waits for the prompt.
    template <typename T>
    T busy(const std::string& label, const std::function<T(const std::function<void(const std::string&)>&, const CancelToken&)>& work, const std::string& escape = "Esc to cancel") {
        const CancelToken cancel = make_cancel();
        std::mutex lock;
        std::string detail = label;
        auto progress = [&](const std::string& text) { std::lock_guard<std::mutex> guard(lock); detail = text.empty() ? label : text; };
        std::future<T> result = std::async(std::launch::async, [&] { return work(progress, cancel); });
        g_running_cancel = cancel.get();
        typing::listen();
        const auto started = std::chrono::steady_clock::now();
        int frame = 0;
        while (result.wait_for(std::chrono::milliseconds(0)) != std::future_status::ready) {
            if (const typing::Press pressed = typing::press(100); stops(pressed)) cancel->store(true);
            else typing::message.add(pressed);
            std::string shown;
            { std::lock_guard<std::mutex> guard(lock); shown = detail; }
            const long seconds = std::chrono::duration_cast<std::chrono::seconds>(std::chrono::steady_clock::now() - started).count();
            term::set_status(std::string("  ") + kSpinner[frame++ % 10] + " " + term::clip(shown, std::max(20, term::width() - 34)) + "  ·  " + std::to_string(seconds) + "s  ·  " + escape);
        }
        g_running_cancel = nullptr;
        term::set_status("");
        term::raw(false);
        return result.get();
    }

    // ---- background runs ---------------------------------------------------------------------------------------

    background::Watcher watcher_;

    /// Says which background runs finished or need an OK since the last prompt, once each.
    void announce_background() {
        if (discover_) discover_->announce();
        try {
            watcher_.poll(store_.home(), [&](const std::string& id, const std::string& title, const std::string& body) {
                const auto mine = background::all(&workspace_, store_.home());
                size_t number = 0;
                for (size_t i = 0; i < mine.size(); i++) {
                    if (mine[i].first.id == id) number = i + 1;
                }
                const std::string n = std::to_string(number);
                if (ends_with(title, " needs your OK")) {
                    // Named for the run that asks, which is not this session, with the way to answer or go to it.
                    const std::string run = title.substr(0, title.size() - std::string(" needs your OK").size());
                    const TaskStatus state = background::status(id, store_.home());
                    term::line("  " + paint(term::accent, "\u25cf Approval for " + run) +
                               paint(term::dim, number == 0 ? "  (another project)" : "  ·  " + background::how_to_answer(number, state) + "  ·  /bg open " + n + " goes to it"));
                    if (const auto& asked = state.approval) show_request({asked->tool, asked->title, asked->detail, asked->subject, asked->choices});
                    return;
                }
                term::line("  " + paint(term::accent, "\u25cf " + title) + paint(term::dim, "  " + body + (number == 0 ? "" : "  /bg apply " + n)));
            });
        } catch (const std::exception&) {
        }
    }

    Permission run_permission() const { return session_.ask_only ? Permission::ReadOnly : session_.permission; }

    /// /bg: the list, the numbered actions, and starting a run. Choices the engine leaves to the user are asked here.
    void background_command(const std::string& rest) {
        const fs::path home = store_.home();
        const background::Runs runs = background::all(&workspace_, home);
        const background::BgCommand asked = background::read_bg_command(rest, runs.size());
        auto say = [&](const std::string& text) {
            for (const std::string& line : split(text, '\n')) term::line("  " + line);
        };
        if (asked.verb == "start") {
            if (asked.doubtful && !confirm("There is no /bg " + asked.request + ". Start it as a request?")) {
                term::line(paint(term::dim, "  Nothing was started. /bg help lists the commands."));
                return;
            }
            if (!enter_folder(workspace_.root(), store_.home()) || !ensure_model(endpoint, endpoint_name, pinned)) return;
            auto start = [&](const std::string& git) { say(background::start_command(asked.request, git, workspace_, endpoint, run_permission(), background::own_program(), home)); };
            try {
                start(asked.git);
            } catch (const background::NotARepository&) {
                // Asked once per project: initialise Git so the run gets its own copy, or run in the project folder.
                if (!term::interactive) {
                    start("here");
                    return;
                }
                term::line("  This project is not a Git repository, so a background run cannot work in its own copy.");
                term::write("  " + paint(term::accent, "y") + " initialise one   " + paint(term::accent, "n") + " run in this folder  › ");
                const std::string answer = to_lower(answer_line());
                if (answer == "y" || answer == "yes") start("init");
                else {
                    background::remember_here(workspace_, home);
                    start("here");
                }
            }
            return;
        }
        // The run is kept while a question about it is open: a new one can move the numbers meanwhile.
        const std::string n = asked.numbers.empty() ? "" : std::to_string(asked.numbers[0]);
        if (asked.verb == "apply" && asked.files.empty()) {
            const auto& [chosen, state] = runs[static_cast<size_t>(asked.numbers[0]) - 1];
            say(background::apply_text(n, chosen, "", home));
            if (!term::interactive || state.active() || !chosen.isolated() || background::discarded(chosen.id, home)) return;
            term::write("  Apply which? " + paint(term::accent, "all") + ", numbers like 1,3, or Enter to leave them in the worktree  › ");
            const std::string answer = answer_line();
            if (answer.empty()) { term::line(paint(term::dim, "  Left in the worktree. /bg apply " + n + " shows them again.")); return; }
            say(background::apply_text(n, chosen, answer, home));
            return;
        }
        if (asked.verb == "open") {
            const auto& [chosen, state] = runs[static_cast<size_t>(asked.numbers[0]) - 1];
            say(background::open_text(chosen, state, home));
            if (state.active() || state.session.empty()) return;
            // A finished run's session can be continued here, in its worktree.
            if (!term::interactive) { term::line(paint(term::dim, "  /resume lists its session; continuing it works in the run's worktree.")); return; }
            term::write("  Continue this run here? [y/N] ");
            const std::string answer = to_lower(answer_line());
            if (answer != "y" && answer != "yes") return;
            const std::optional<Session> found = store_.open(state.session);
            if (!found) throw Error("This run's session could not be read.");
            session_ = *found;
            term::line("  Continuing " + paint(term::bold, session_.title) + paint(term::dim, chosen.isolated() ? "  ·  in worktree " + chosen.branch + "; /bg apply " + n + " brings its changes here" : ""));
            return;
        }
        if (asked.verb == "discard" && !asked.sure) {
            for (const int number : asked.numbers) {
                try {
                    ask_discard(std::to_string(number), runs[static_cast<size_t>(number) - 1].first, say);
                } catch (const std::exception& error) {
                    if (asked.numbers.size() == 1) throw;
                    say(error.what());
                }
            }
            return;
        }
        say(background::bg_command(rest, workspace_, endpoint, run_permission(), background::own_program(), home));
    }

    /// /bg discard for one run: asks before its worktree and branch go.
    void ask_discard(const std::string& n, const BackgroundTask& run, const std::function<void(const std::string&)>& say) {
        const bool loses = run.isolated() && !background::discarded(run.id, store_.home());
        const std::string said = background::discard_text(n, run, false, store_.home());
        if (!loses) { say(said); return; }
        say(said.substr(0, said.rfind(" /bg discard")));
        if (!term::interactive) { term::line(paint(term::dim, "  Not discarded: there is no terminal to ask. /bg discard " + n + " yes does it.")); return; }
        term::write("  Discard it? [y/N] ");
        const std::string answer = to_lower(answer_line());
        if (answer != "y" && answer != "yes") { term::line(paint(term::dim, "  Kept it.")); return; }
        say(background::discard_text(n, run, true, store_.home()));
    }

    // ---- running a request -------------------------------------------------------------------------------------

    void send(const std::string& input) {
        if (!enter_folder(session_.workspace, store_.home())) return;
        // A model this session loaded that ended by itself is forgotten; another loaded one takes over.
        if (loaded_.drop_ended() && endpoint && !lists_model(*endpoint)) use_loaded();
        if (!ensure_model(endpoint, endpoint_name, pinned)) return;
        // Files named as @path join the session's references, so the model gets their contents (at most six).
        if (input.find('@') != std::string::npos) {
            try {
                const std::vector<std::string> added = file_mentions::attach(session_, input, workspace_.files(".", 2000).paths);
                for (const std::string& path : added) term::line(paint(term::dim, "  Attached @" + path));
                if (!added.empty()) store_.save(session_);
            } catch (const std::exception&) {
            }
        }
        OpenAIClient model(*endpoint);
        RunFeed feed;
        const CancelToken cancel = make_cancel();
        const size_t first_activity = session_.activities.size(), turns_before = session_.turns.size();
        const auto started = std::chrono::steady_clock::now();
        Agent agent(store_, model, [&](const ApprovalRequest& request) { return feed.question.ask(request).value_or(false); }, [&](const AgentEvent& event) { feed.push(event); });
        agent.offers_model_switch = term::interactive;
        const Preferences chosen = Preferences::load();
        agent.action_limit = Agent::step_limit(chosen.step_limit);                  // /steps
        agent.time_limit = Agent::time_limit_for(chosen.time_limit_minutes);        // /timelimit
        agent.set_computer_shots(pictures_folder());   // computer-use.md §11.4
        std::thread worker([&] {
            // /design variants: the host starts the helpers itself (design-tools.md §4.5).
            if (host_work_) {
                try {
                    host_work_(agent, cancel);
                } catch (const std::exception& error) {
                    session_.state = "Failed";
                    session_.detail = error.what();
                }
            } else {
                agent.run(session_, input, cancel);
            }
            std::lock_guard<std::mutex> guard(feed.lock);
            feed.done = true;
        });
        g_running_cancel = cancel.get();
        term::line();
        typing::listen();
        LivePrinter printer([this](const Activity& activity) { show(activity); }, workspace_.root());
        bool stopping = false;
        // What the user types while Mason works: Enter queues it for after this request; a leading ! steers instead.
        typing::Text& typed = typing::message;
        // The app computer use is in, for the status line "● Mason is using Paint · Esc to stop".
        std::string computer_app;
        while (true) {
            std::vector<AgentEvent> events;
            std::vector<std::string> helper_now;
            bool done;
            // Read first, so that what happened before the question is printed above it.
            const std::shared_ptr<const ApprovalRequest> asking = feed.question.now();
            {
                std::lock_guard<std::mutex> guard(feed.lock);
                helper_now.swap(feed.helper_lines);
                events.swap(feed.events);
                done = feed.done;
            }
            for (const std::string& line : helper_now) {
                term::line(paint(starts_with(line, "      ") ? term::dim : term::accent, term::clip(line, std::max(20, term::width() - 2))));
            }
            // Everything the engine said, in order: text into scrollback as it arrives, rows as calls start and end.
            for (const AgentEvent& event : events) {
                printer.event(event);
                if (event.kind == AgentEvent::Kind::Caught) {
                    // What Mason caught is its own line, in the accent colour with a shield.
                    const Caught& entry = event.caught;
                    term::line("  " + paint(term::accent, "\u26e8 Mason caught: " + caught::label(entry.kind)) + paint(term::dim, entry.detail.empty() ? "" : "  " + term::clip(replace_all(entry.detail, "\n", " "), std::max(10, term::width() - 40))));
                } else if (event.kind == AgentEvent::Kind::Computer) {
                    computer_app = event.text;
                } else if (event.kind == AgentEvent::Kind::FollowUp) {
                    term::line();
                    term::line(paint(term::accent, "  ▸ ") + term::clip(replace_all(event.text, "\n", " "), std::max(20, term::width() - 8)));
                }
            }
            if (done) break;
            if (asking) {
                term::set_rows({});
                term::set_status("");
                feed.question.answer(asking->number, approve(*asking, cancel));
                continue;
            }
            const typing::Press pressed = typing::press(40);
            if (stops(pressed)) {
                cancel->store(true);
            } else if (!term::interactive) {
            } else if (pressed.kind == typing::Press::Kind::Enter && !typing::more_follows()) {
                const std::string line = typed.message();
                if (line.empty()) {
                    typed.clear();
                } else {
                    const bool steer = line.front() == '!';
                    const std::string text = trim(steer ? line.substr(1) : line);
                    term::set_status("");
                    try {
                        agent.send_while_running(text, steer);
                        // A message that is refused stays where it was typed.
                        typed.clear();
                        // A steer prints at once as the user's line, with when Mason reads it (docs/design/run-fixes.md §2).
                        if (steer) term::line("  › " + term::clip(text, std::max(20, term::width() - 44)) + " " + paint(term::dim, std::string("(") + live::kSteerCaption + ")"));
                        else term::line(paint(term::dim, "  ＋ queued: ") + term::clip(text, std::max(20, term::width() - 18)));
                    } catch (const std::exception& error) {
                        term::line(paint(term::yellow, std::string("  ") + error.what()));
                    }
                }
            } else {
                typed.add(pressed);
            }
            if (cancel->load() && !stopping) { stopping = true; term::line(paint(term::dim, "  Stopping…")); }
            // One status line: the phase and the whole run's time (`Writing · 4s`), then the strip. Rows carry the rest.
            const auto now = std::chrono::steady_clock::now();
            const std::vector<std::string> rows = printer.rows(now);
            term::set_rows(rows);
            const std::string helper = feed.helper_doing();
            const std::string drawing = printer.drawing();
            const std::string doing = !drawing.empty() ? drawing : !helper.empty() ? helper : printer.doing(now);
            const std::string strip = feed.strip();
            const int room = std::max(20, term::width() - 44 - static_cast<int>(utf8_length(strip)));
            const int seconds = static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(now - started).count());
            const std::string spin = rows.empty() ? LivePrinter::spinner(now) : " ";
            const std::string time = term::pad(live::elapsed(seconds), 6);
            if (!computer_app.empty() && typed.empty()) {
                term::set_status("  " + paint(term::accent, computer::status_line(computer_app)) + paint(term::dim, "  · " + time));
            } else if (typed.empty()) {
                term::set_status("  " + spin + " " + (static_cast<int>(utf8_length(doing)) > room ? utf8_prefix(doing, static_cast<size_t>(room - 1)) + "…" : doing) + " · " + time + "  ·  " +
                                 (strip.empty() ? "" : paint(term::accent, strip) + "  ·  ") + "Esc to stop · type to queue");
            } else {
                term::set_status("  " + spin + " " + paint(term::dim, "Enter queues · start with ! to steer  › ") +
                                 typed.tail(std::max(10, term::width() - 50)));
            }
        }
        worker.join();
        g_running_cancel = nullptr;
        printer.finish();
        term::set_rows({});
        term::set_status("");
        term::raw(false);
        outcome(first_activity, turns_before, std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count(), printer.last_text());
    }

    void show(const Activity& activity) {
        if (activity.tool == "delegate_task" && !activity.helper.empty()) return;
        if (computer::is_tool(activity.tool)) {
            // Computer use (computer-use.md §11.4): one line a step, refusals with ✕, the screenshot's path on its line.
            const std::vector<std::string> steps = scenes::computer_steps({activity});
            for (size_t i = 0; i < steps.size(); i++) {
                const bool refused = starts_with(steps[i], "✕");
                const bool shot = !activity.image.empty() && i + 1 == steps.size() && !refused;
                std::string where = shot ? fs::relative(activity.image, workspace_.root()).string() : "";
                term::line("  " + (refused ? paint(term::red, steps[i]) : paint(term::green, "✓") + " " + steps[i]) + (where.empty() ? "" : paint(term::dim, "  · " + where)));
            }
            if (steps.empty()) term::line("  " + paint(term::dim, "· " + label_of(activity.tool)));
            return;
        }
        // A frame written (design-live.md §0): "✓ Drew home.html", as the thread's row reads when it is done.
        if (activity.state == "completed" && (activity.tool == "write_file" || activity.tool == "create_file" || activity.tool == "replace_file") &&
            design::is_frame_path(activity.subject, design::folder_of(workspace_.root()))) {
            term::line("  " + paint(term::green, "✓") + " " + paint(term::bold, live::tool_label(activity.tool, activity.subject, 0, false)));
            return;
        }
        // A command that ran and exited nonzero reads "exit N", a result; ✗ is for calls that could not run.
        const std::optional<int> exit = activity.state == "failed" ? scenes::command(activity).exit_code : std::nullopt;
        const bool exited = exit && *exit != 0;
        const std::string mark = activity.state == "completed" ? paint(term::green, "✓") : exited ? paint(term::yellow, "•") : activity.state == "failed" ? paint(term::red, "✗")
                               : activity.state == "denied" ? paint(term::yellow, "⊘") : activity.state == "skipped" ? paint(term::yellow, "↻") : paint(term::dim, "·");
        const std::string label = label_of(activity.tool);
        const std::string note = exited ? "  Exit " + std::to_string(*exit) : activity.state == "denied" ? "  " + (activity.rule.empty() ? "declined" : term::clip(activity.rule, 80))
                               : activity.state == "skipped" ? "  skipped · repeated" : "";
        term::line("  " + mark + " " + paint(term::bold, label) + " " + term::clip(replace_all(activity.subject, "\n", " "), std::max(10, term::width() - static_cast<int>(label.size() + note.size()) - 8)) + paint(term::dim, note));
        if (activity.state == "skipped" || (activity.tool != "run_shell" && activity.state != "failed")) return;
        std::vector<std::string> lines;
        for (const std::string& line : term::lines_of(activity.result)) {
            if (!trim(line).empty()) lines.push_back(line);
        }
        const size_t limit = activity.state == "failed" ? 10 : 6;
        if (lines.size() > limit) term::line(paint(term::dim, "    │ … " + std::to_string(lines.size() - limit) + " earlier lines"));
        for (size_t i = lines.size() > limit ? lines.size() - limit : 0; i < lines.size(); i++) term::line(paint(term::dim, "    │ " + term::clip(lines[i], term::width() - 8)));
    }

    void outcome(size_t first_activity, size_t turns_before, double seconds, const std::string& streamed = "") {
        const Turn* turn = session_.turns.size() > turns_before ? &session_.turns.back() : nullptr;
        // An answer that streamed into scrollback is not printed again.
        if (turn && !turn->answer.empty() && trim(turn->answer) != trim(streamed)) {
            term::line();
            for (const std::string& line : term::markdown(turn->answer)) term::line("  " + line);
        }
        // A terminal can't draw a reply's SVG: each finished block is saved as .mason/out/reply-N.svg.
        if (turn && !turn->answer.empty()) {
            try {
                for (const std::string& line : design::save_reply_pictures(workspace_, turn->answer, static_cast<int>(session_.turns.size()))) term::line("  " + paint(term::accent, "◆") + " " + line);
            } catch (const std::exception& error) {
                term::line(paint(term::dim, std::string("  ") + error.what()));
            }
        }
        if (turn && !turn->changes.empty()) {
            term::line();
            for (size_t i = 0; i < turn->changes.size() && i < 30; i++) {
                const FileChange& change = turn->changes[i];
                const std::string mark = paint(term::accent, change.deleted() ? "D" : change.created() ? "A" : "M");
                const std::string source = change.by_command ? paint(term::dim, "  by a command") : "";
                const std::string name = visible::line(change.path);
                if (change.opaque()) { term::line("  " + mark + " " + name + "  " + paint(term::dim, "binary or large file") + source); continue; }
                const DiffCounts counts = diff_counts(change.from(), change.deleted() ? "" : change.after);
                term::line("  " + mark + " " + name + "  " + paint(term::green, "+" + std::to_string(counts.added)) + " " + paint(term::red, "−" + std::to_string(counts.removed)) + source);
            }
            term::line(paint(term::dim, "  /diff shows the changes · /undo puts the files back"));
            drew_lines(*turn);
        }
        term::line();
        // How the request ended, from the one table of endings; a session saved before endings shows its state.
        const std::optional<EndingStyle> look = session_.ending ? ending_style(session_.ending->code) : std::nullopt;
        std::string state = session_.state == "Completed" ? paint(term::green, "✓ Completed") : session_.state == "Stopped" ? paint(term::yellow, "■ Stopped")
                          : session_.state == "Failed" ? paint(term::red, "✗ Failed") : paint(term::yellow, "● " + session_.state);
        if (look) {
            const std::string tone = look->tone == "success" ? term::green : look->tone == "warning" ? term::yellow : look->tone == "accent" ? term::accent
                                   : look->tone == "danger" ? term::red : term::dim;
            state = paint(tone, look->glyph + " " + look->headline);
        }
        const size_t steps = session_.activities.size() - first_activity;
        char elapsed[32];
        if (seconds < 90) std::snprintf(elapsed, sizeof elapsed, "%ds", static_cast<int>(seconds));
        else std::snprintf(elapsed, sizeof elapsed, "%.1f min", seconds / 60);
        if (turn) {
            // The changes card (docs/design/thread-first.md §4): the same headline and files figure as the app.
            std::vector<Activity> steps(session_.activities.begin() + static_cast<std::ptrdiff_t>(std::min(turn->first_activity, session_.activities.size())), session_.activities.end());
            changes_card::RunFacts facts;
            // A run that drew frames: Ready to review counts only the files outside design/ (the Drew lines cover those).
            const bool drew = design::frames_card(*turn, design::read(workspace_.root())).has_value();
            for (const keep::File& file : keep::files_of(session_, store_.home(), turn->id)) {
                if (drew && design::in_design(file.path)) continue;
                facts.files++;
                facts.added += file.added;
                facts.removed += file.removed;
                if (file.state == "kept") facts.kept++;
                else if (file.state == "undone") facts.undone++;
                else facts.undecided++;
                if (facts.page.empty() && !file.deleted && visuals::opens_in_preview(file.path)) facts.page = file.path;
            }
            facts.mode = keep::key(keep::mode_of(session_, store_.home()));
            facts.ask_only = session_.ask_only || session_.permission == Permission::ReadOnly;
            // Nothing for a run that changed no files (docs/design/asks.md §5).
            if (const std::optional<changes_card::Card> card = changes_card::build(*turn, steps, facts)) {
                bool first = true;
                for (const std::string& line : split(changes_card::text(*card), '\n')) {
                    term::line("  " + (first ? paint(term::green, line) : line));
                    first = false;
                }
                if (card->outcome == changes_card::Outcome::Ready) term::line(paint(term::dim, "  /changes keep all · /changes undo <file> · /changes to list them"));
                else if (card->outcome == changes_card::Outcome::Kept) term::line(paint(term::dim, "  /changes undo run puts the run back"));
                term::line();
            }
        }
        // A repeat Mason skipped is not a step the model took, nor a failed one: it is counted on its own.
        const size_t skipped = static_cast<size_t>(std::count_if(session_.activities.begin() + static_cast<std::ptrdiff_t>(std::min(first_activity, session_.activities.size())), session_.activities.end(),
                                                                 [](const Activity& activity) { return activity.state == "skipped"; }));
        const size_t taken = steps - skipped;
        std::string facts = std::to_string(taken) + " tool call" + (taken == 1 ? "" : "s");
        if (skipped > 0) facts += "  ·  " + std::to_string(skipped) + (skipped == 1 ? " repeat skipped" : " repeats skipped");
        facts += "  ·  " + std::string(elapsed);
        if (session_.prompt_tokens > 0) facts += "  ·  " + std::to_string(session_.prompt_tokens) + " tokens of context";
        if (!session_.pending_input.empty()) facts += "  ·  " + std::to_string(session_.pending_input.size()) + " queued, /queue runs them";
        if (look && session_.ending->code != "done" && session_.ending->kept > 0) facts += "  ·  " + std::to_string(session_.ending->kept) + (session_.ending->kept == 1 ? " file kept" : " files kept");
        term::line("  " + state + paint(term::dim, "  ·  " + facts));
        // What Mason caught during the request, by kind, and the steps a stopped loop would have used.
        if (turn && !turn->caught.empty()) {
            term::line("  " + paint(term::accent, "\u26e8 " + caught::outcome(turn->caught)) +
                       (turn->steps_saved > 0 ? paint(term::dim, "  ·  " + std::to_string(turn->steps_saved) + (turn->steps_saved == 1 ? " step saved" : " steps saved")) : ""));
        }
        if (look) {
            // What the ending means, dim and wrapped under the outcome line; a model loop explains itself.
            const std::string& code = session_.ending->code;
            const int room = std::max(30, term::width() - 6);
            auto say = [&](const std::string& text) { for (const std::string& line : term::wrap(text, room)) term::line("    " + paint(term::dim, line)); };
            if (code == "model_loop" && session_.repeat_stop) say(session_.repeat_stop->explanation());
            else if (code != "stopped" && code != "done" && code != "question" && !session_.detail.empty()) say(session_.detail);
            if (const std::string note = finished_note(session_); !note.empty()) say(note);
            if (const std::string hint = ending_hint(code); !hint.empty()) say(hint);
        } else if (!session_.detail.empty()) {
            term::line("  " + paint(term::dim, session_.detail));
        }
        if (turn && session_.ask) {
            show_ask(*session_.ask);
            typing::comes_into_view(true);
        }
        if (turn && !session_.suggested_note.empty()) suggested_note();
    }

    /// The answers of an open ask (docs/design/asks.md §5): one numbered line each, ` · recommended` dim. The reply at
    /// the prompt answers it: a number picks that answer, anything else is sent as typed.
    void show_ask(const OpenAsk& ask) {
        const std::vector<asks::Row> rows = asks::rows(ask);
        if (rows.empty()) return;
        term::line();
        if (ask.access()) term::line("  " + paint(term::bold, asks::kAccessTitle) + paint(term::dim, "  ·  Now: " + mode_name()));
        for (size_t i = 0; i < rows.size(); i++) {
            const asks::Row& row = rows[i];
            term::line("  " + paint(term::accent, std::to_string(i + 1)) + "  " + row.answer + paint(term::dim, std::string(row.recommended ? " · recommended" : "") + (row.detail.empty() ? "" : " · " + row.detail)));
        }
        term::line(paint(term::dim, "  " + std::string(ask.access() ? "1–4 sets the access level" : "Type 1–" + std::to_string(rows.size())) + ", or answer in your own words"));
    }

    /// A reply to an open ask: a number picks that answer; for access, 1–3 set the level as /access does first.
    std::string answer_ask(const std::string& typed) {
        if (!session_.ask) return typed;
        const asks::Picked picked = asks::reply(*session_.ask, typed);
        if (picked.level) {
            const std::string said = access_tools::command(access_tools::choice(*picked.level).word, session_, store_.home());
            store_.save(session_);
            for (const std::string& line : split(said, '\n')) term::line(paint(term::dim, "  " + line));
        }
        if (picked.message != typed) term::line(paint(term::dim, "  › ") + picked.message);
        return picked.message;
    }

    /// Mason suggested a note with this answer: y keeps it, n dismisses it, Enter leaves it undecided and unsaved.
    void suggested_note() {
        const std::string text = session_.suggested_note;
        term::line();
        term::line("  " + paint(std::string(term::accent) + term::bold, "Remember this for next time?"));
        term::line("  “" + text + "”");
        if (!term::interactive) return;
        term::write("  " + paint(term::accent, "y") + " remember   " + paint(term::accent, "n") + " dismiss   " + paint(term::dim, "Enter to skip") + "  › ");
        const std::string answer = to_lower(answer_line());
        if (answer != "y" && answer != "yes" && answer != "n" && answer != "no") return;
        try {
            if (answer[0] == 'y') {
                project_notes::add(text, "", workspace_, store_.home());
                term::line(paint(term::dim, "  Kept. Mason reads it with every request in this project."));
            } else {
                project_notes::dismiss(text, workspace_.root(), store_.home());
                term::line(paint(term::dim, "  Dismissed. Mason will not suggest it again."));
            }
            session_.suggested_note.clear();
            store_.save(session_);
        } catch (const std::exception& error) {
            term::line(paint(term::yellow, std::string("  ") + error.what()));
        }
    }

    // ---- approvals ---------------------------------------------------------------------------------------------

    /// Whether the question on the screen has gone: the request was stopped, or nobody needs the answer any more.
    static bool taken_back(const ApprovalRequest& request, const CancelToken& cancel) { return cancel->load() || (request.over && request.over()); }

    /// Called in raw mode. y allows once, a saves a rule for this project, n or Esc declines.
    bool approve(const ApprovalRequest& request, const CancelToken& cancel) {
        if (!request.choices.empty()) return choose(request, cancel);
        const std::string bar = paint(term::yellow, "  ▌ ");
        term::line();
        // small-model-harness.md §4: a command is headed "Run this command?" with the command as the model wrote it, and the
        // shell and folder on a dim line under it.
        term::line(bar + paint(term::bold, request.heading.empty() ? "Review " + label_of(request.tool) : request.heading));
        show_request(request);
        if (!term::interactive) { term::line(bar + "Declined: there is no terminal to ask."); return false; }
        // A command's ask (docs/design/access.md, board B): 1 Yes, 2 Yes, all commands this session, 3 Always allow, 4 No.
        // "Always allow" only when a rule could answer for it; the other numbers stay as they are.
        const bool commands = saved_rules::is_command(request.tool), rule = request.offer.has_value();
        while (true) {
            if (commands) {
                term::line("  " + paint(term::accent, "1") + " Yes   " + paint(term::accent, "2") + " Yes, all commands this session   " +
                           (rule ? paint(term::accent, "3") + " Always allow \"" + *request.offer + "\" in this project   " : "") + paint(term::accent, "4") + " No");
                term::write("  " + paint(term::bold, "Allow?") + "  › ");
            } else {
                term::write("  " + paint(term::bold, "Allow?") + "  " + paint(term::accent, "y") + " once   " + (rule ? paint(term::accent, "a") + " always for this project…   " : "") +
                            paint(term::accent, "n") + " decline  › ");
            }
            char choice = typing::answer(std::string(commands ? "124ysn" : "yn") + (!rule ? "" : commands ? "3a" : "a"), [&] { return taken_back(request, cancel); });
            if (choice == 0) { term::line("cancelled"); return false; }
            if (choice == 27) choice = 'n';
            if (choice >= '1' && choice <= '4') choice = "ysan"[choice - '1'];
            if (choice == 'n') { term::line(paint(term::yellow, "declined")); return false; }
            if (choice == 'y') { term::line(paint(term::green, "allowed once")); return true; }
            if (choice == 's') {
                // In memory only: /access ask-commands, picking Plan or leaving the CLI ends it.
                access_tools::set_commands_allowed(session_.id, true);
                term::line(paint(term::green, "all commands allowed for this session") + paint(term::dim, "  ·  /access ask-commands asks again"));
                return true;
            }
            term::line("always");
            if (request.tool == saved_rules::kHosts) {
                // A host is kept exactly as named, in the project's one list of always-allowed hosts.
                try {
                    ApprovalRules(store_.home(), session_.listed_under()).add(saved_rules::kHosts, request.subject);
                } catch (const std::exception& error) {
                    term::line(paint(term::red, std::string("  ") + error.what()));
                    continue;
                }
                term::line(paint(term::green, "  Saved: always allow " + request.subject + " for this project") + paint(term::dim, "  ·  /rules lists and removes them"));
                return true;
            }
            // What was offered, or what the user types instead.
            const bool edit = !request.files.empty();
            term::raw(false);
            term::write((edit ? std::string("  Allow changes to [") : "  Allow " + label_of(request.tool) + (commands ? " when it starts with [" : " for [")) + paint(term::cyan, *request.offer) + "] (Enter keeps it, a single - cancels): ");
            typing::comes_into_view();
            const std::string typed = typing::answered(trim(read_line().value_or("-")));
            typing::listen();
            if (typed != "-" && add_rule(edit ? saved_rules::kEdits : request.tool, typed.empty() ? *request.offer : typed, true)) return true;
        }
    }

    /// What is asked about (docs/design/review-fixes.md §22). A command is shown whole, wrapped to the window; a long diff
    /// says how much it leaves out.
    static void show_request(const ApprovalRequest& request) {
        const std::string bar = paint(term::yellow, "  ▌ ");
        const int width = std::max(20, term::width() - 6);
        const bool command = saved_rules::is_command(request.tool), edit = saved_rules::is_edit(request.tool);
        for (const std::string& row : term::fold(request.title, width)) term::line(bar + (command ? paint(term::cyan, row) : row));
        const std::vector<std::string> detail = edit ? edits::cut(term::lines_of(request.detail), 40) : term::fold(request.detail, width);
        const size_t shown = command || edit ? detail.size() : std::min<size_t>(40, detail.size());
        for (size_t i = 0; i < shown; i++) {
            const std::string& row = detail[i];
            term::line(bar + paint(edit && starts_with(row, "+") ? term::green : edit && starts_with(row, "-") ? term::red : term::dim, edit ? term::clip(row, width) : row));
        }
        if (const size_t more = detail.size() - shown; more > 0) term::line(bar + paint(term::dim, "… " + std::to_string(more) + (more == 1 ? " more line" : " more lines")));
    }

    /// Keeps a rule for this project, or says what is wrong with it. True when it is saved.
    bool add_rule(const std::string& tool, const std::string& typed, bool allow) {
        try {
            const ApprovalRules::Rule rule = ApprovalRules(store_.home(), session_.listed_under()).add(tool, typed, allow);
            term::line(paint(term::green, "  Saved: " + rule.label()) + paint(term::dim, "  ·  /rules lists and removes them"));
            return true;
        } catch (const std::exception& error) {
            term::line(paint(term::red, std::string("  ") + error.what()));
            return false;
        }
    }

    /// A question with its own answers (the sandbox question): the same three choices as the app, by number.
    bool choose(const ApprovalRequest& request, const CancelToken& cancel) {
        if (request.tool == ApprovalRequest::kReadImages) return choose_images(request, cancel);
        const std::string bar = paint(term::yellow, "  ▌ ");
        const size_t last = request.choices.size() - 1;
        const auto pick = [&](size_t index) {
            if (request.chosen) *request.chosen = static_cast<int>(index);
            term::line(paint(index == last ? term::yellow : term::green, request.choices[index]));
            return index != last;
        };
        // Computer use's ask (computer-use.md §11.4, board D): the numbered choices with periods, the warning in amber.
        const bool app_ask = request.tool == "request_app_access";
        const int width = std::max(20, term::width() - 6);
        term::line();
        for (const std::string& row : term::fold(request.title, width)) term::line(bar + paint(term::bold, row));
        for (const std::string& line : term::lines_of(request.detail)) {
            const bool warning = line == computer::kWarnCommands || line == computer::kWarnFiles || line == computer::kWarnSettings;
            for (const std::string& row : term::fold(line, width)) term::line(bar + (warning ? paint(term::yellow, row) : row));
        }
        if (!term::interactive) {
            term::line(bar + "Kept blocked: there is no terminal to ask.");
            if (request.chosen) *request.chosen = static_cast<int>(last);
            return false;
        }
        std::string offered;
        for (size_t i = 0; i < request.choices.size(); i++) offered += paint(term::accent, std::to_string(i + 1) + (app_ask ? "." : "")) + " " + request.choices[i] + (app_ask ? "  " : "   ");
        term::write("  " + offered + "› ");
        std::string numbers;
        for (size_t i = 0; i < request.choices.size() && i < 9; i++) numbers += static_cast<char>('1' + i);
        const char answer = typing::answer(numbers, [&] { return taken_back(request, cancel); });
        if (answer == 0) { term::line("cancelled"); return pick(last) && false; }
        return pick(answer == 27 ? last : static_cast<size_t>(answer - '1'));
    }

    /// "NAME can't read images": keep going without, or switch to a model here that can. The request waits and carries on.
    bool choose_images(const ApprovalRequest& request, const CancelToken& cancel) {
        const std::string bar = paint(term::yellow, "  ▌ ");
        if (listed_.empty()) listed_ = look_for_models();
        for (const LocalModel& model : listed_) profile_of(model);
        memory_ = read_memory();
        const std::optional<model_card::ImageModel> found = model_card::image_model(listed_, profiles_, room(), store_.home());
        term::line();
        term::line(bar + paint(term::bold, endpoint_name + " can't read images"));
        term::line(bar + model_card::image_ask(request.detail, found));
        const std::string keep = request.choices.front(), change = request.choices.back();
        term::write("  " + paint(term::accent, "1") + " " + keep + (found ? "   " + paint(term::accent, "2") + " " + change : paint(term::dim, "   ·  /models search finds one that can")) + "  › ");
        const char answer = typing::answer(found ? "12" : "1", [&] { return taken_back(request, cancel); });
        if (answer == 0) { term::line("cancelled"); return false; }
        const bool switching = answer == '2';
        term::line(paint(switching ? term::green : term::yellow, switching ? change : keep));
        if (request.chosen) *request.chosen = switching ? 1 : 0;
        if (!switching) return true;
        // The model in use comes back when the other one doesn't start.
        std::optional<LocalModel> before;
        model_card::Settings kept;
        if (const ModelServer* now = loaded_.in_use()) {
            before = now->model;
            kept = {now->context, now->cpu_only, now->cache};
        }
        auto* const running = g_running_cancel;
        try {
            if (found->loaded) {
                loaded_.use(found->model.path);
                use_loaded();
                term::line("  Using " + paint(term::bold, endpoint_name));
            } else if (!start(found->model, 0, false, {}) && before) {
                start(*before, kept.context, kept.cpu, kept.cache);
            }
        } catch (const Cancelled&) {
            if (before) start(*before, kept.context, kept.cpu, kept.cache);
        }
        g_running_cancel = running;
        typing::listen();
        if (endpoint && request.switched) *request.switched = *endpoint;
        return true;
    }

    // ---- commands ----------------------------------------------------------------------------------------------

    /// Returns false to leave.
    bool command(const std::string& input) {
        const size_t space = input.find(' ');
        std::string name = to_lower(input.substr(0, space)), rest = space == std::string::npos ? "" : trim(input.substr(space + 1));
        // "/review changes" asks the model to review; a bare "/review" is the permission shortcut.
        const bool review_changes = name == "/review" && rest.rfind("changes", 0) == 0;
        if (review_changes) rest = rest.size() > 7 ? rest.substr(8) : "";
        if (!review_changes && (name == "/read" || name == "/review" || name == "/edits" || name == "/auto")) { rest = name.substr(1); name = "/permission"; }
        if (name == "/exit" || name == "/quit") return false;
        if (name == "/help" || name == "/?") { help(); return true; }
        if (name == "/new") {
            if (!session_.turns.empty() || !ours_) {
                Session fresh = store_.create(workspace_.root());
                access_tools::start_after(session_, fresh, store_.home());
                store_.save(fresh);
                session_ = std::move(fresh);
            }
            term::line(paint(term::dim, "  New session · " + mode_name()));
            if (!rest.empty()) send(rest);
            return true;
        }
        if (name == "/resume" || name == "/sessions") {
            // Listed from the session index; only the one resumed is read whole.
            std::vector<Session> mine;
            for (const Session& item : store_.listing()) {
                if (item.workspace != workspace_.root() && item.project != workspace_.root()) continue;
                if ((item.turn_count() > 0 || item.id == session_.id) && mine.size() < 20) mine.push_back(item);
            }
            const std::vector<std::string> words = split(rest, ' ', false);
            if (!words.empty() && to_lower(words[0]) == "delete") {
                const int chosen = words.size() == 2 ? std::atoi(words[1].c_str()) : 0;
                if (chosen < 1 || static_cast<size_t>(chosen) > mine.size()) throw Error("Use /sessions delete NUMBER. /sessions lists them.");
                const Session doomed = mine[static_cast<size_t>(chosen) - 1];
                if (background::works_on(doomed.id, store_.home())) throw Error("Stop the run before deleting this session.");
                const std::string question = "Delete session " + std::to_string(chosen) + ", " + doomed.title + "?";
                if (!term::interactive) { term::line("  " + question + " Not confirmed: there is no terminal to ask."); return true; }
                term::write("  " + question + " y/n ");
                const std::string answer = to_lower(answer_line());
                if (answer != "y" && answer != "yes") { term::line(paint(term::dim, "  Kept.")); return true; }
                store_.remove(doomed.id);
                term::line(paint(term::dim, "  Deleted " + doomed.title + "."));
                if (doomed.id == session_.id) {
                    // The session in use is gone: carry on in a fresh one.
                    Session fresh = store_.create(workspace_.root());
                    access_tools::start_after(session_, fresh, store_.home());
                    store_.save(fresh);
                    session_ = std::move(fresh);
                    term::line(paint(term::dim, "  New session · " + mode_name()));
                }
                return true;
            }
            const int number = rest.empty() ? 0 : std::atoi(rest.c_str());
            if (number >= 1 && static_cast<size_t>(number) <= mine.size()) {
                const std::optional<Session> whole = store_.open(mine[static_cast<size_t>(number) - 1].id);
                if (!whole) throw Error(store_.unreadable_words().empty() ? "That session is gone." : store_.unreadable_words());
                session_ = *whole;
                term::line("  Resumed " + paint(term::bold, session_.title) + paint(term::dim, "  ·  " + mode_name()));
                return true;
            }
            term::line();
            for (size_t i = 0; i < mine.size(); i++) {
                const bool current = mine[i].id == session_.id;
                term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + (current ? paint(term::bold, term::clip(mine[i].title, 60)) : term::clip(mine[i].title, 60)) +
                           paint(term::dim, "  ·  " + mine[i].state + (current ? "  ← current" : !starts_with(mine[i].title, "Background: ") && store_.elsewhere(mine[i].id) ? "  ·  open in another mason" : "")));
            }
            if (std::any_of(mine.begin(), mine.end(), [&](const Session& item) { return item.workspace != workspace_.root(); })) {
                term::line(paint(term::dim, "  A Background: session works in its run's worktree; continuing it changes the worktree, and /bg apply brings the changes here."));
            }
            term::line(paint(term::dim, "  Continue one with /resume NUMBER; delete one with /sessions delete NUMBER."));
            if (const std::string words = store_.unreadable_words(); !words.empty()) term::line(paint(term::yellow, "  " + words));
            return true;
        }
        if (name == "/ask") {
            session_.ask_only = true;
            access_tools::set_commands_allowed(session_.id, false);
            store_.save(session_);
            term::line(paint(term::dim, "  Plan: Mason reads and answers. It changes nothing and runs nothing."));
            return true;
        }
        if (name == "/build") {
            session_.ask_only = false;
            if (session_.permission == Permission::ReadOnly) session_.permission = Permission::ReviewEdits;
            store_.save(session_);
            term::line(paint(term::dim, "  " + mode_name()));
            return true;
        }
        // The older words for /access: read (Plan), review (Ask before changes), edits (Edit files) and auto (Auto).
        // The old /permission words reach Full access through /access, so its one-time warning still shows.
        if ((name == "/permission" || name == "/permissions") && (to_lower(rest) == "full" || to_lower(rest) == "full-access")) { name = "/access"; rest = "full"; }
        if (name == "/permission" || name == "/permissions") {
            if (rest.empty()) { term::line("  " + mode_name() + paint(term::dim, "  ·  /access plan | ask | edits | auto")); return true; }
            const std::string choice = to_lower(rest);
            if (choice == "read" || choice == "read-only") set_permission(Permission::ReadOnly);
            else if (choice == "review") set_permission(Permission::ReviewEdits);
            else if (choice == "edits") set_permission(Permission::WorkspaceEdits);
            else if (choice == "auto") set_permission(Permission::Auto);
            else throw Error("Use /access plan, ask, edits or auto.");
            const access_tools::Choice& now = access_tools::choice(access_tools::level_of(session_));
            term::line(paint(term::dim, std::string("  ") + now.name + ": " + now.detail));
            if (choice == "auto" && !shell::sandbox_available()) term::line(paint(term::yellow, "  bubblewrap cannot create a sandbox here, so Auto refuses commands. Install bubblewrap, or pick Edit files (/access edits)."));
            return true;
        }
        if (name == "/status") { status(); return true; }
        if (name == Agent::kContinue) {
            // Goes on with a paused request from where it stopped (the app's Continue).
            if (!session_.ending || !resumable_ending(session_.ending->code)) {
                term::line(paint(term::dim, "  There is no paused request to continue."));
                return true;
            }
            send(Agent::kContinue);
            return true;
        }
        if (name == "/steps") {
            Preferences preferences = rest.empty() ? Preferences::read() : Preferences::to_change();
            // docs/design/harness-like-codex-claude.md §1: no limit by default; /steps off clears a number.
            if (!rest.empty()) {
                const std::string digits = to_lower(trim(rest));
                if (digits == "off" || digits == "none") {
                    preferences.step_limit = 0;
                } else {
                    if (digits.empty() || digits.size() > 3 || digits.find_first_not_of("0123456789") != std::string::npos || std::stoi(digits) < Agent::kMinActionLimit || std::stoi(digits) > Agent::kMaxActionLimit) {
                        throw Error("Use /steps with a number from 1 to 500, or /steps off.");
                    }
                    preferences.step_limit = std::stoi(digits);
                }
                preferences.save(true);
            }
            const int limit = Agent::step_limit(preferences.step_limit);
            term::line("  Step limit: " + (limit > 0 ? std::to_string(limit) : std::string("none")) +
                       paint(term::dim, limit > 0 ? "  ·  /steps off · /continue resumes a paused request" : "  ·  /steps 1–500 sets one"));
            return true;
        }
        if (name == "/timelimit") {
            const std::string word = to_lower(trim(rest));
            Preferences preferences = word.empty() ? Preferences::read() : Preferences::to_change();
            if (!word.empty()) {
                if (word == "off" || word == "none" || word == "0") preferences.time_limit_minutes = 0;
                else if (word.size() <= 4 && word.find_first_not_of("0123456789") == std::string::npos && std::stoi(word) >= 1 && std::stoi(word) <= 1440) preferences.time_limit_minutes = std::stoi(word);
                else throw Error("Use /timelimit with minutes from 1 to 1440, or off.");
                preferences.save(true);
            }
            term::line("  Time limit: " + (preferences.time_limit_minutes > 0 ? std::to_string(preferences.time_limit_minutes) + " minutes per request" : std::string("none")) +
                       paint(term::dim, "  ·  time waiting for you never counts · /timelimit MINUTES|off"));
            return true;
        }
        if (name == "/theme") { theme_command(rest); return true; }
        if (name == "/diff") { diff(rest); return true; }
        if (name == "/files" || name == "/file") { files_command(rest); return true; }
        if (name == "/changes") {
            // Review changes when done, the commit switch, and keeping or undoing what it changed (docs/design/access.md).
            const std::string said = keep::command(rest, session_, store_.home());
            if (ours_) store_.save(session_);
            for (const std::string& line : split(said, '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/undo" || name == "/redo") {
            const bool redo = name == "/redo";
            const std::optional<UndoResult> result = Agent::undo_latest(session_, store_, redo);
            if (!result) { term::line(paint(term::dim, redo ? "  Nothing to redo." : "  Nothing to undo in this session.")); return true; }
            term::line(paint(term::green, "  ✓ " + std::to_string(result->restored.size()) + " file" + (result->restored.size() == 1 ? "" : "s") + (redo ? " reapplied" : " put back")) +
                       (result->skipped.empty() ? "" : paint(term::yellow, "  ·  changed since, left alone: " + join(result->skipped, ", "))) +
                       (result->kept.empty() ? "" : paint(term::yellow, "  ·  could not be put back: " + result->kept)));
            if (!result->saved.empty()) term::line(paint(term::dim, "  " + result->saved));
            return true;
        }
        if (name == "/rules") { rules(rest); return true; }
        if (name == "/compact" && (to_lower(rest) == "auto" || to_lower(rest).rfind("auto ", 0) == 0)) {
            const auto [on, said] = compaction::auto_text(to_lower(rest).substr(4), session_.automatic_compaction);
            if (on != session_.automatic_compaction) {
                session_.automatic_compaction = on;
                store_.save(session_);
            }
            term::line("  " + said);
            return true;
        }
        if (name == "/compact") { compact(); return true; }
        if (name == "/thinking" || name == "/reasoning") {
            if (thinking_command(session_.reasoning, rest, endpoint, endpoint_name)) store_.save(session_);
            return true;
        }
        const std::vector<std::string> parts = split(rest, ' ', false);
        if ((name == "/agent" || name == "/agents" || name == "/commands") && !parts.empty() && to_lower(parts[0]) == "new") {
            const bool is_command = name == "/commands";
            if (parts.size() != 2) throw Error(std::string("Use ") + (is_command ? "/commands" : "/agent") + " new NAME.");
            const fs::path made = customization::create(workspace_, parts[1], is_command);
            term::line("  Made " + made.string());
            open_in_editor(made);
            return true;
        }
        if (name == "/agent" || name == "/agents") { agent(rest); return true; }
        if (name == "/commands") { commands(); return true; }
        if (name == "/queue") {
            if (session_.pending_input.empty()) term::line(paint(term::dim, "  Nothing is queued. While Mason works, type a message and press Enter to queue it, or start it with ! to steer."));
            else send("/queue");
            return true;
        }
        if (name == "/schedule" || name == "/schedules") {
            if (starts_with(to_lower(rest), "run ")) {
                const std::string wanted = to_lower(trim(rest.substr(4)));
                std::optional<Schedule> found;
                for (const Schedule& item : schedules::read_list(store_.home())) {
                    if (to_lower(item.name) == wanted) found = item;
                }
                if (!found) throw Error("No schedule named " + wanted + ". /schedule lists them.");
                term::line("  " + found->name + ": " + schedules::start(*found, store_.home(), background::own_program()));
            } else {
                for (const std::string& line : split(schedules::command(rest, store_.home(), workspace_.root(), endpoint), '\n')) term::line("  " + line);
            }
            return true;
        }
        if (name == "/experiment" || name == "/experiments") {
            for (const std::string& line : split(experiments::command(rest, workspace_, store_.home()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/bundle" || name == "/bundles") {
            for (const std::string& line : split(bundles::command(rest, store_.home()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/languages" || name == "/language") {
            if (starts_with(trim(rest), "install")) term::line("  Installing. This can take a few minutes.");
            for (const std::string& line : split(language_servers::command(rest, &workspace_, store_.home()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/notes" || name == "/note") {
            const std::string given = project_notes::arguments(name, rest);
            if (given == "clear") {
                const size_t count = project_notes::load(store_.home(), workspace_.root()).size();
                if (count > 0) {
                    if (!term::interactive) { term::line("  Not cleared: there is no terminal to ask."); return true; }
                    term::write("  Clear all " + std::to_string(count) + (count == 1 ? " note" : " notes") + "? [y/N] ");
                    const std::string answer = to_lower(answer_line());
                    if (answer != "y" && answer != "yes") { term::line(paint(term::dim, "  Kept them.")); return true; }
                }
            }
            const std::vector<std::string> lines = split(project_notes::command(given, workspace_, store_.home()), '\n');
            const bool list = !lines.empty() && lines.front() == project_notes::kListTitle;
            for (size_t i = 0; i < lines.size(); i++) {
                // The list: its title in bold, each note's time and file dim under it, and the hint dim at the end.
                if (list && i == 0) term::line("  " + paint(term::bold, lines[i]));
                else if (list && (starts_with(lines[i], " ") || i + 1 == lines.size())) term::line("  " + paint(term::dim, lines[i]));
                else term::line("  " + lines[i]);
            }
            return true;
        }
        if (name == "/generation") {
            // What an unset one means is asked for only when the settings are shown.
            const generation::Defaults asked = trim(rest).empty() && endpoint ? generation::defaults(*endpoint) : generation::Defaults{};
            for (const std::string& line : split(generation::command(rest, endpoint, store_.home(), asked), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/policy") {
            for (const std::string& line : split(policies::command(rest, project(), store_.home()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/network") {
            for (const std::string& line : split(network_settings::session_command(rest, session_, store_.home()), '\n')) term::line("  " + line);
            if (ours_) store_.save(session_);
            return true;
        }
        if (name == "/sandbox") {
            for (const std::string& line : split(sandbox::command(rest, store_.home(), project().project()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/search") {
            search_command(rest, store_.home());
            return true;
        }
        if (name == "/remote") {
            for (const std::string& line : split(remote_command(rest, store_.home()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/roles" || name == "/role") { term::line(std::string("  ") + model_words::kOneModel); return true; }
        if (name == "/bg") {
            background_command(rest);
            return true;
        }
        if (name == "/task" || name == "/tasks") {
            if (starts_with(to_lower(rest), "start ") && (!enter_folder(workspace_.root(), store_.home()) || !ensure_model(endpoint, endpoint_name, pinned))) return true;
            const std::string said = background::command(rest, workspace_, endpoint, auto_or_full(session_.permission) && !session_.ask_only, background::own_program(), store_.home());
            for (const std::string& line : split(said, '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/deliver") {
            const delivery::Said said = delivery::command(rest, workspace_, store_.home());
            for (const std::string& line : split(said.text, '\n')) term::line("  " + line);
            if (!said.request.empty()) send(said.request);
            return true;
        }
        if (name == "/design") { design_command(rest); return true; }
        if (name == "/comment" || name == "/comments") {
            if (to_lower(rest) == "send") {
                if (session_.comments.empty()) term::line(paint(term::dim, "  No comments are waiting."));
                else send(" ");
            } else {
                for (const std::string& line : split(review::command(rest, workspace_, session_), '\n')) term::line("  " + line);
                if (ours_) store_.save(session_);
            }
            return true;
        }
        if (name == "/milestone" || name == "/milestones") {
            // A check can run a workflow, so it shows progress and can be stopped.
            const std::string said = starts_with(to_lower(rest), "check")
                ? busy<std::string>("Checking the milestone", [&](const std::function<void(const std::string&)>&, const CancelToken& cancel) { return milestones::command(rest, project(), session_, store_.home(), cancel); })
                : milestones::command(rest, project(), session_, store_.home());
            for (const std::string& line : split(said, '\n')) term::line("  " + line);
            if (ours_) store_.save(session_);
            return true;
        }
        if (name == "/review") {
            if (!ensure_model(endpoint, endpoint_name, pinned)) return true;
            OpenAIClient model(*endpoint);
            const ReviewFindings found = busy<ReviewFindings>("Reviewing what this session changed", [&](const auto&, const CancelToken& cancel) { return review::findings(session_, workspace_, model, cancel); });
            for (const ReviewComment& item : found.comments) {
                if (session_.comments.size() < review::kLimit) session_.comments.push_back(item);
            }
            store_.save(session_);
            for (const std::string& line : split(review::summary(found), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/rewind") { rewind_command(rest); return true; }
        if (name == "/fork") {
            const std::vector<std::string> words = split(rest, ' ', false);
            const int number = words.empty() ? 0 : std::atoi(words[0].c_str());
            if (number < 1) {
                for (size_t i = 0; i < session_.turns.size(); i++) term::line("  " + paint(term::dim, std::to_string(i + 1)) + "  " + term::clip(replace_all(session_.turns[i].request, "\n", " "), std::max(20, term::width() - 8)));
                for (const std::string& line : split(transfer::kHelp, '\n')) term::line(paint(term::dim, "  " + line));
                return true;
            }
            const SessionFork made = transfer::fork(session_, store_, static_cast<size_t>(number) - 1, words.size() > 1 && to_lower(words[1]) == "files");
            session_ = made.session;
            term::line("  " + session_.detail);
            term::line(paint(term::dim, "  The request was: ") + made.request);
            return true;
        }
        if (name == "/export") {
            const auto [name_given, sanitize] = transfer::export_line(rest);
            if (name_given.empty()) throw Error("Use /export FILE, or /export FILE sanitized.");
            const fs::path file = fs::absolute(starts_with(name_given, "~/") ? fs::path(home_dir()) / name_given.substr(2) : fs::path(name_given));
            write_file_atomic(file, transfer::export_session(session_, sanitize));
            term::line(std::string("  Saved ") + (sanitize ? "a sanitized copy of " : "") + "this session to " + file.string());
            term::line(paint(term::dim, std::string("  ") + (sanitize ? sanitized::kSanitized : sanitized::kWhole)));
            return true;
        }
        if (name == "/import") {
            if (rest.empty()) throw Error("Use /import FILE.");
            const fs::path file = starts_with(rest, "~/") ? fs::path(home_dir()) / rest.substr(2) : fs::path(rest);
            session_ = transfer::import_session(read_file(file), store_, workspace_.root());
            term::line("  " + session_.detail + paint(term::dim, "  ·  " + std::to_string(session_.turns.size()) + " requests"));
            return true;
        }
        if (name == "/window" || name == "/windows") {
            term::line("  Use /computer.");
            return true;
        }
        if (name == "/computer") {
            for (const std::string& line : split(computer::command(rest, store_.home()), '\n')) term::line("  " + line);
            if (ours_) store_.save(session_);
            return true;
        }
        if (name == "/skills") { skills_command(rest); return true; }
        if (name == "/skill") {
            const size_t gap = rest.find(' ');
            const std::string skill = rest.substr(0, gap);
            std::string asked = gap == std::string::npos ? "" : trim(rest.substr(gap + 1));
            if (skill.empty()) throw Error("Use /skill NAME [request]. /skills lists them.");
            const std::vector<Skill> known = skills::all(workspace_, store_.home());
            skills::request(known, skill, "");  // refuses an unknown or switched-off skill before asking for a request
            if (asked.empty()) {
                if (!term::interactive) throw Error("Use /skill " + skill + " REQUEST.");
                term::write("  " + paint(term::bold, "Request for " + skill + ": "));
                asked = trim(read_line().value_or(""));
                if (asked.empty()) { term::line(paint(term::dim, "  Nothing sent.")); return true; }
            }
            send(skills::request(known, skill, asked));
            return true;
        }
        if (name == "/access") {
            // Full access warns once per computer (docs/design/access.md, board C).
            if (access_tools::level_from(rest) == access_tools::Level::Full && access_tools::level_of(session_) != access_tools::Level::Full && !access_tools::full_access_confirmed(store_.home())) {
                term::line("  " + paint(std::string(term::yellow) + term::bold, access_tools::kFullTitle));
                term::line("  " + std::string(access_tools::kFullBody));
                for (const char* bullet : access_tools::full_bullets()) term::line(paint(term::dim, "  · ") + bullet);
                if (!term::interactive) { term::line(paint(term::dim, "  Not turned on: there is no terminal to ask. mason --full-access starts a session at Full access.")); return true; }
                term::write("  " + std::string(access_tools::kFullConfirm) + "? y/N ");
                const std::string answer = to_lower(answer_line());
                if (answer != "y" && answer != "yes") { term::line(paint(term::dim, "  Kept " + mode_name() + ".")); return true; }
                access_tools::confirm_full_access(store_.home());
            }
            const std::vector<std::string> lines = split(access_tools::command(rest, session_, store_.home()), '\n');
            if (ours_) store_.save(session_);
            for (size_t i = 0; i < lines.size(); i++) {
                // The listing: its title in bold and the hint dim.
                if (rest.empty() && i == 0) term::line("  " + paint(term::bold, lines[i]));
                else if (rest.empty() && i + 1 == lines.size()) term::line("  " + paint(term::dim, lines[i]));
                else term::line("  " + lines[i]);
            }
            return true;
        }
        if (name == "/tools") {
            const access_tools::ToolsSaid said = access_tools::tools_command(rest, session_, store_.home());
            if (said.add == "connector") { mcp_command(trim("add " + said.add_rest)); return true; }
            if (said.add == "skill") { skills_command(trim("new " + said.add_rest)); return true; }
            if (said.add == "extension") { return command(trim("/bundle install " + said.add_rest)); }
            if (said.add == "language") { return command(trim("/languages install " + said.add_rest)); }
            for (const std::string& line : split(said.text, '\n')) {
                const bool heading = !line.empty() && line[0] != ' ' && !starts_with(line, "/");
                term::line("  " + (heading ? paint(term::bold, line) : starts_with(line, "/") || starts_with(line, "  ○") ? paint(term::dim, line) : line));
            }
            return true;
        }
        if (name == "/update" || name == "/updates") {
            if (to_lower(trim(rest)) == "install") { install_update(); return true; }
            if (rest.empty() && updates::problem(store_.home()).empty()) term::line(paint(term::dim, "  Asking GitHub for the latest release…"));
            for (const std::string& line : split(updates::command(rest, store_.home()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/mcp") { mcp_command(rest); return true; }
        if (name == "/model") { choose_model(rest); return true; }
        if (name == "/models") { models(rest); return true; }
        if (name == "/discover") { discover_terminal().command(rest); return true; }
        // A custom command from the project or the data folder runs as a request.
        if (customization::expand(customization::commands(store_.home(), session_.workspace), input)) { send(input); return true; }
        term::line(paint(term::yellow, "  Unknown command " + name + ".") + paint(term::dim, " /help lists them; /commands lists your own."));
        return true;
    }

    // ---- design (docs/design/design-tools.md §5, board E) ------------------------------------------------------

    /// Set while /design variants runs: what the worker does in place of a request.
    std::function<void(Agent&, const CancelToken&)> host_work_;
    /// Set once the session was handed to Mason Agent: the next request reads it again, with what was done there.
    /// The session /design open handed to Mason Agent.
    std::string handed_off_;
    /// False while Mason Agent works in that session: a command that runs then leaves it as it is, and saves nothing.
    bool ours_ = true;
    /// The project's design state (no watcher): the checks Mason made of each frame.
    std::unique_ptr<design::DesignState> design_state_;
    /// "See it live: /design open home.html" is printed once, after the first frame.
    bool said_live_ = false;

    /// A frame named on the command line: in the design folder, else an error that says how to list them.
    const design::Frame& frame_named(const design::Snapshot& snapshot, const std::string& name) const {
        const design::Frame* frame = snapshot.find(name);
        if (!frame) throw Error("No frame named " + name + " in " + snapshot.folder + "/. /design lists them.");
        return *frame;
    }

    /// Where the pictures of a run go: in the project, or in Mason's data folder when .mason/out leads out of the project.
    fs::path pictures_folder() const {
        try {
            return workspace_.resolve(".mason/out");
        } catch (const InvalidPath&) {
            return {};
        }
    }

    /// /design compare NAME [PAGE] (design-live.md §2): the frame and the built page, and what differs.
    void design_compare(const design::Snapshot& snapshot, const std::vector<std::string>& words) {
        if (words.size() < 2) throw Error("Use /design compare NAME [PAGE].");
        const design::Frame& frame = frame_named(snapshot, words[1]);
        const std::string page = design::built_page(workspace_, frame, words.size() > 2 ? words[2] : "", design::launch_address(workspace_.root()));
        const fs::path out = workspace_.resolve(".mason/out");
        const design::Comparison result = busy<design::Comparison>("Comparing", [&](const auto&, const CancelToken& cancel) { return design::compare(workspace_, frame.path, page, out, cancel); });
        if (!result.error.empty()) {
            term::line("  " + result.error);
            return;
        }
        term::line("  " + paint(term::bold, result.header()));
        for (const std::string& line : split(result.text(), '\n')) {
            if (line != result.line()) term::line("  " + line);
        }
        term::line(paint(term::dim, "  Pictures: .mason/out/" + frame.stem() + "-frame.png · -built.png · -difference.png"));
        if (!result.list.empty()) term::line(paint(term::dim, "  Ask Mason to fix them: /design fix " + frame.name()));
        if (design_state_) design_state_->set_comparison(result);
    }

    /// /design history NAME, /design restore NAME N and /design name NAME N TEXT (design-live.md §5).
    void design_versions(const std::string& verb, const design::Snapshot& snapshot, const std::vector<std::string>& words) {
        if (words.size() < 2) throw Error("Use /design history NAME.");
        const design::Frame& frame = frame_named(snapshot, words[1]);
        const std::vector<design::Version> list = design::versions(workspace_.root(), frame.path);
        if (verb == "history") {
            term::line("  " + paint(term::bold, design::history_line(list.size())));
            for (size_t i = 0; i < list.size(); i++) {
                const design::Version& version = list[i];
                term::line("  " + paint(term::dim, term::right_align(std::to_string(i + 1), 3)) + "  " + design::version_title(version) + (version.name ? paint(term::accent, "  ★ " + *version.name) : "") +
                           (i == 0 ? paint(term::dim, "  now") : ""));
            }
            if (!list.empty()) term::line(paint(term::dim, "  /design restore " + frame.name() + " N · /design name " + frame.name() + " N TEXT"));
            return;
        }
        if (words.size() < 3) throw Error("Use /design " + verb + " NAME N" + (verb == "name" ? " TEXT" : "") + ".");
        const int number = std::atoi(words[2].c_str());
        if (number < 1 || static_cast<size_t>(number) > list.size()) throw Error("No version " + words[2] + " of " + frame.name() + ". /design history " + frame.name() + " lists them.");
        const design::Version& version = list[static_cast<size_t>(number - 1)];
        if (verb == "name") {
            std::string text;
            for (size_t i = 3; i < words.size(); i++) text += (text.empty() ? "" : " ") + words[i];
            if (trim(text).empty()) throw Error("Use /design name NAME N TEXT.");
            design::name_version(workspace_.root(), frame.path, version.file, trim(text));
            term::line("  Named version " + std::to_string(number) + " of " + frame.name() + ": " + trim(text));
            return;
        }
        design::restore_version(workspace_, session_, frame.path, version.file);
        store_.save(session_);
        term::line("  Restored " + frame.name() + " to " + design::version_title(version));
    }

    /// /design system with code in the project (design-live.md §4): the proposal, numbered; numbers to drop; then
    /// only the kept items are written.
    bool design_system_from_code() {
        if (!term::interactive) return false;
        std::string sources;
        std::vector<design::Proposal> items;
        // A proposal left in .mason/design-proposal/ (read when the project opened) is reviewed again first.
        if (design_state_ && !design_state_->proposal().empty()) {
            items = design_state_->proposal();
            sources = design_state_->proposal_sources();
            term::write("  " + std::string(design::kSystemToReview) + " · " + design::kept_line(items) + ". " + design::kOpenReview + "? Y/n ");
            const std::string again = to_lower(answer_line());
            if (again == "n" || again == "no") items.clear();
        }
        if (items.empty()) {
            if (!design::has_code(workspace_.root())) return false;
            term::write("  " + std::string(design::kReadFromProject) + "? Y/n ");
            const std::string answer = to_lower(answer_line());
            if (answer == "n" || answer == "no") return false;
            items = busy<std::vector<design::Proposal>>("Reading the project", [&](const auto&, const CancelToken&) { return design::read_system_from(workspace_.root(), &sources); });
            if (items.empty()) {
                term::line("  Mason found no colours, type or spacing to read in this project.");
                return false;
            }
            design::save_proposal(workspace_.root(), items, fs::path(workspace_.root()).filename().string(), sources);
            if (design_state_) design_state_->set_proposal(items, sources);
        }
        term::line("  " + paint(term::dim, sources + " · proposal in " + design::kProposalFolder + "/"));
        for (size_t i = 0; i < items.size(); i++) {
            const design::Proposal& item = items[i];
            term::line("  " + paint(term::dim, term::right_align(std::to_string(i + 1), 3)) + "  " + item.kind + "  " + paint(term::bold, item.name) + (item.token.empty() ? "" : "  " + paint(term::accent, item.token)) + "  " +
                       item.value + (item.detail.empty() ? "" : paint(term::dim, "  " + item.detail)) + (item.kept ? "" : paint(term::dim, "  dropped")));
        }
        term::write("  Numbers to drop (Enter keeps the rest): ");
        for (const std::string& part : split(replace_all(answer_line(), ",", " "), ' ', false)) {
            const int number = std::atoi(part.c_str());
            if (number >= 1 && static_cast<size_t>(number) <= items.size()) items[static_cast<size_t>(number - 1)].kept = false;
        }
        const std::vector<std::string> written = design::write_system(workspace_, session_, items, fs::path(workspace_.root()).filename().string());
        store_.save(session_);
        if (design_state_) design_state_->set_proposal({}, "");
        term::line("  " + design::kept_line(items) + " · wrote " + join(written, ", "));
        return true;
    }

    /// /design new (design-live.md §6): the start panel's choices as a short numbered prompt, then the request.
    void design_new(const design::Snapshot& snapshot) {
        design::StartChoices choices;
        const auto pick = [&](const std::string& question) -> int {
            for (const std::string& line : design::start_prompt(question, snapshot.systems)) term::write("  " + line + "  › ");
            return std::atoi(trim(read_line().value_or("")).c_str());
        };
        if (const int what = pick("what"); what >= 1 && static_cast<size_t>(what) <= design::start_whats().size()) choices.what = design::start_whats()[static_cast<size_t>(what - 1)].first;
        if (pick("look") == 1) choices.look = "sketch";
        if (!snapshot.systems.empty()) {
            const int system = pick("system");
            if (system >= 1 && static_cast<size_t>(system) <= snapshot.systems.size()) {
                choices.system = snapshot.systems[static_cast<size_t>(system - 1)];
                choices.system_name = snapshot.system && snapshot.system->folder == choices.system ? snapshot.system->name : choices.system;
            }
        } else {
            for (const std::string& line : design::start_prompt("system", snapshot.systems)) term::line("  " + paint(term::dim, line));
        }
        term::write("  References (paths, Enter for none)  › ");
        for (const std::string& part : split(read_line().value_or(""), ' ', false)) {
            if (!trim(part).empty()) choices.references.push_back(trim(part));
        }
        term::write("  " + std::string(design::kDescribePlaceholder) + "  › ");
        const std::string describe = trim(read_line().value_or(""));
        if (describe.empty()) {
            term::line(paint(term::dim, "  Nothing sent."));
            return;
        }
        send(design::start_request(choices, describe));
    }

    /// After a run that wrote frames: one line a frame, with its picture rendered into .mason/out (§9.3).
    void drew_lines(const Turn& turn) {
        const design::Snapshot snapshot = design::read(workspace_.root());
        const std::optional<design::FramesCard> card = design::frames_card(turn, snapshot);
        if (!card) return;
        const bool browser = !browser::find().empty();
        for (const std::string& path : card->paths) {
            const design::Frame* frame = snapshot.find(path);
            if (!frame) continue;
            std::string picture = ".mason/out/" + frame->stem() + ".png";
            if (browser) {
                try {
                    const fs::path out = workspace_.resolve(".mason/out");
                    std::error_code failure;
                    fs::create_directories(out, failure);
                    browser::render(workspace_, frame->path, frame->width, frame->height, "", out / (frame->stem() + ".png"));
                } catch (const std::exception&) {
                    picture = "none (the browser could not draw it)";
                }
            } else {
                picture = "none (no Chrome or Chromium to draw it)";
            }
            // design-live.md §1: each frame with what Mason found when it looked.
            std::string state;
            if (design_state_) {
                const std::map<std::string, design::FrameCheck> checks = design_state_->checks();
                const auto check = checks.find(frame->path);
                state = design::check_state(check == checks.end() ? nullptr : &check->second);
            }
            term::line("  " + paint(term::accent, "◆") + " " + design::drew_line(*frame, picture) + (state.empty() ? "" : " · " + state));
        }
        // After the first frame, once: "See it live: /design open home.html" (design-live.md §0).
        if (!said_live_ && !card->paths.empty()) {
            said_live_ = true;
            term::line("  " + paint(term::dim, design::see_it_live(design::frame_name(card->paths.front()))));
        }
    }

    void design_command(const std::string& rest) {
        const std::vector<std::string> words = split(trim(rest), ' ', false);
        const std::string verb = words.empty() ? "" : to_lower(words[0]);
        const design::Snapshot snapshot = design::read(workspace_.root(), design::chosen_system(store_.home(), workspace_.root()));
        if (verb.empty() || verb == "list") {
            const std::vector<std::string> lines = split(design::listing(snapshot), '\n');
            for (size_t i = 0; i < lines.size(); i++) term::line("  " + (i == 0 ? paint(term::bold, lines[i]) : lines[i]));
            // design-live.md §8: links to frames that are not there.
            for (const design::Link& link : design::links(snapshot, workspace_.root())) {
                if (link.missing) term::line("  " + paint(term::yellow, "! ") + design::frame_name(link.from) + ": " + design::missing_link_line(design::frame_name(link.to)));
            }
            // The thread card's words: a proposal waits in .mason/design-proposal/.
            if (design_state_ && !design_state_->proposal().empty()) {
                term::line("  " + paint(term::accent, design::kSystemToReview) + paint(term::dim, " · " + design::kept_line(design_state_->proposal()) + " · /design system"));
            }
            return;
        }
        if (verb == "help") {
            term::line("  " + std::string(design::kHelpRow));
            term::line("  " + std::string(design::kHelpRowLive));
            return;
        }
        if (verb == "new") {
            // Start a design (design-live.md §6): the same choices as the app's panel, as a short numbered prompt.
            if (term::interactive) {
                design_new(snapshot);
            } else {
                for (const char* question : {"what", "look", "system"}) {
                    for (const std::string& line : design::start_prompt(question, snapshot.systems)) term::line("  " + line);
                }
                term::line("  Type " + std::string(design::kStartDraft) + paint(term::dim, std::string("… ") + design::kStartPlaceholder));
            }
            return;
        }
        if (verb == "compare") {
            design_compare(snapshot, words);
            return;
        }
        if (verb == "fix") {
            // Fix the differences the last /design compare found, with both pictures.
            const std::optional<design::Comparison> last = design_state_ ? design_state_->comparison() : std::nullopt;
            if (!last || last->list.empty() || (words.size() > 1 && design::frame_name(last->frame) != words[1] && last->frame != words[1])) throw Error("Compare first: /design compare NAME.");
            for (const fs::path& picture : {last->frame_png, last->built_png}) session_.pending_images.push_back(documents::data_url(picture.string(), read_file(picture)));
            send(design::fix_request(*last));
            design_state_->set_comparison(std::nullopt);
            return;
        }
        if (verb == "history" || verb == "restore" || verb == "name") {
            design_versions(verb, snapshot, words);
            return;
        }
        if (verb == "open") {
            const std::string line = design::hand_off(store_, session_, words.size() > 1 ? words[1] : "");
            handed_off_ = session_.id;
            term::line("  " + line);
            return;
        }
        if (verb == "system") {
            // With code in the project, the first step is "Read it from this project" (design-live.md §4).
            if (design_system_from_code()) return;
            send(design::system_request());
            return;
        }
        if (verb == "variants") {
            if (words.size() < 2) throw Error("Use /design variants NAME N, with N from 2 to 4.");
            const design::Frame* frame = snapshot.find(words[1]);
            if (!frame) throw Error("No frame named " + words[1] + " in " + snapshot.folder + "/. /design lists them.");
            const int count = words.size() > 2 ? std::atoi(words[2].c_str()) : 3;
            if (count < 2 || count > 4) throw Error("Ask for 2, 3 or 4 variants.");
            std::string direction;
            for (size_t i = 3; i < words.size(); i++) direction += (direction.empty() ? "" : " ") + words[i];
            const std::string original = frame->path;
            host_work_ = [this, original, count, direction](Agent& agent, const CancelToken& cancel) { agent.run_variants(session_, original, count, direction, cancel); };
            try {
                send(design::variants_request(original, count, direction));
            } catch (...) {
                host_work_ = nullptr;
                throw;
            }
            host_work_ = nullptr;
            return;
        }
        if (verb == "export") {
            if (words.size() < 3) throw Error("Use /design export NAME png|pdf|svg|html (NAME is a frame, a deck or all).");
            const std::string name = words[1], format = to_lower(words[2]);
            std::vector<design::Frame> frames;
            std::string file_name;
            if (to_lower(name) == "all") frames = snapshot.frames;
            else if (const design::Frame* frame = snapshot.find(name)) frames = {*frame};
            else {
                const std::string deck = snapshot.folder + "/" + (ends_with(name, "/") ? name.substr(0, name.size() - 1) : name);
                frames = snapshot.deck(deck);
                file_name = fs::path(deck).filename().string();
            }
            if (frames.empty()) throw Error("No frame or deck named " + name + " in " + snapshot.folder + "/. /design lists them.");
            const std::string shown_format = format == "png" && words.size() > 3 && (words[3] == "2x" || words[3] == "2×") ? "png2x" : format;
            const std::vector<design::Saved> saved = busy<std::vector<design::Saved>>("Exporting", [&](const auto&, const CancelToken& cancel) {
                return design::export_frames(workspace_, frames, shown_format, workspace_.resolve(".mason/out"), ".mason/out", file_name, cancel);
            });
            for (const design::Saved& item : saved) term::line("  " + item.line());
            return;
        }
        throw Error(std::string("Use ") + design::kHelpRow + ".");
    }

    void help() {
        const std::pair<const char*, const char*> rows[] = {
            {"/new [request]", "Start a separate session, optionally with its first request"},
            {"/resume [number]", "List this folder's sessions, or continue one"},
            {"/sessions delete NUMBER", "Delete a session from this folder, after you confirm"},
            {"/ask · /build", "Older words: /ask picks Plan; /build leaves Plan for the level it had (Ask before changes if none)"},
            {"/permission read|review|edits|auto", "Older words for /access plan|ask|edits|auto (also /read, /review, /edits, /auto)"},
            {"/diff [path]", "Show what this session changed"},
            {"/files [text]", "The project's files as a tree, or the ones matching text; @path in a request attaches one"},
            {"/files show PATH|N [line]", "Print a file with line numbers"},
            {"/undo · /redo", "Put back, or reapply, everything the latest request changed"},
            {"/changes review|keep", "Review changes when done, or keep them automatically (every run can still be undone)"},
            {"/changes commit on|off", "Also commit after each run"},
            {"/changes keep|undo FILE", "Keep or undo one file (also keep all, undo all, undo FILE PART, undo run)"},
            {"/compact", "Replace the conversation so far with a summary to free context"},
            {"/compact auto on|off", "Compact automatically when the context fills up, or never"},
            {"/queue", "Run the messages you queued, after a stop or a failure"},
            {"/continue", "Continue the last request from where it stopped"},
            {"/steps [1-500|off]", "Show or set the step limit for one request (none unless you choose)"},
            {"/timelimit [MINUTES|off]", "Show or set a time limit for one request (none unless you choose)"},
            {"/thinking auto|off|low|medium|high", "How much the model thinks in this session. /reasoning does the same"},
            {"/agent [name|none]", "List your custom agents, or use one for this session"},
            {"/agent new NAME", "Make .mason/agents/NAME.md and open it"},
            {"/commands", "List your custom slash commands"},
            {"/commands new NAME", "Make .mason/commands/NAME.md and open it"},
            {"/comment PATH:LINE NOTE", "Pin a note to a line, sent with your next request (see /comment help)"},
            {design::kHelpRow, "Frames in design/: list them, start a design, open one in Mason Agent, make a design system, draw variants, export"},
            {"/milestone", "A saved plan: milestones, the files each covers and how each is checked"},
            {"/bundle", "Install a folder of skills and documentation for every project to use (see /bundle help)"},
            {"/languages", "The languages in this project and the language server that checks each; install one (see /languages help)"},
            {"/notes", "Notes kept for this project. Mason reads every note, up to 12 (see /notes help)"},
            {"/note TEXT", "Keep a note for this project"},
            {"/generation", "Temperature, top P and the like, kept for the model in use (see /generation help)"},
            {"/policy", "This project's limits: tools switched off, the workflows that may run, and whether its hooks run (see /policy help)"},
            {"/network", "Internet for commands in Auto and for web_fetch/web_search: ask before each host, or off"},
            {"/search", "Where web_search sends searches: DuckDuckGo, SearXNG, Brave Search or Tavily"},
            {"/search use duckduckgo|searxng ADDRESS|brave|tavily", "Choose the provider; brave and tavily ask for the key without showing it"},
            {"/search test [query]", "Run one search with the provider you chose"},
            {"/sandbox", "This project's sandbox: writable folders, hidden paths, variables, Local servers (see /sandbox help)"},
            {"/skills", "Every skill: on, off or hidden, where it comes from and what it is for"},
            {"/skills show NAME", "Print a skill's path and its SKILL.md"},
            {"/skills new NAME [description]", "Make a skill in .mason/skills"},
            {"/skills on|off NAME", "Switch a skill on or off for this project"},
            {"/skill NAME [request]", "Run a request that follows a skill"},
            {"/access", "What Mason may do in this session: the level, Internet, the switches and the shell"},
            {"/access plan|ask|edits|auto|full", "Set the level: Plan, Ask before changes, Edit files, Auto or Full access"},
            {"/access ask-commands", "Ask before commands again after \"Yes, all commands this session\""},
            {"/access internet off|web|all", "Set Internet: off, web asks, or all ask"},
            {"/tools", "What Mason can use in this project: built-in tools, skills and connectors"},
            {"/tools on|off NAME", "Switch a row on or off for this project, by its short id or name"},
            {"/tools add [skill|connector|extension|language]", "Add a skill, connector (MCP), extension or language support"},
            {"/update [on|off]", "Check for a newer Mason release now, or switch the daily check"},
            {"/update install", "Download, verify and install the newer release"},
            {"/remote [add URL [KEY] | remove URL]", "Model servers on other computers of your network"},
            {"/bg REQUEST", "Run a request in the background, in its own copy of the project (a worktree)"},
            {"/bg", "Background runs, numbered; /bg allow|deny|pick|open|apply|discard|stop N (see /bg help)"},
            {"/task", "Background runs by id, for scripts and older habits (see /task help)"},
            {"/deliver", "Build one commit from the hunks you choose and open a draft pull request; bring CI results back (see /deliver help)"},
            {"/experiment", "Try something in a copy of the project in its own worktree, then apply the hunks you want (see /experiment help)"},
            {"/review changes", "Have the model read what this session changed and pin what it finds as comments"},
            {"/rewind [NUMBER] [files|conversation|both]", "Go back to before one of your messages (also Esc Esc, then Enter); the message comes back to change and send"},
            {"/fork NUMBER [files]", "A new session from before an earlier request; \"files\" also puts the project back"},
            {"/export FILE [sanitized] · /import FILE", "Save this session as a file, or add an exported one to this project"},
            {"/computer [on|off|forget NAME|deny NAME]", "Computer use: let Mason use apps you allow, and the apps it may use"},
            {"/schedule", "List scheduled requests; add, switch, remove or run one (see /schedule help)"},
            {"/mcp", "List your MCP servers and the tools Mason may call"},
            {"/mcp add NAME URL|PROGRAM [ARGS]", "Register a server on this computer, then choose its tools"},
            {"/mcp add NAME --env X=VALUE PROGRAM", "Give the program an environment variable; ${X} is read when it starts"},
            {"/mcp allow NAME TOOL…|all", "Choose which of a server's tools Mason may call"},
            {"/mcp tools NAME · on|off|remove NAME", "See what a server offers; switch it on or off; remove it"},
            {"/mcp import", "Register the servers in this project's .mcp.json"},
            {"/rules [revoke NUMBER]", "Saved rules for this project, or remove one"},
            {"/rules allow|deny COMMAND", "Never ask about commands that start with it, or never run them: /rules deny git push"},
            {"/rules allow|deny edits PATH", "The same for changes to a file or a folder: /rules deny edits secrets/"},
            {"/model [NUMBER|NAME]", "List the loaded and connected models, or use one"},
            {"/models", "The model in use, other loaded models and the files on this computer"},
            {"/models list", "The files on this computer with what fits; choose one with the arrow keys"},
            {"/models all", "The list with vision companion files as rows of their own"},
            {"/models library [--images] [--page N]", "Six files at a time, or only those that read images"},
            {"/models builds [NUMBER]", "The other builds of the model in use, or of a file, and what fits"},
            {"/models start NUMBER|NAME [SIZE] [cpu]", "Load a model and stop the one in use; a size such as 64k or 1m skips the picker"},
            {"/models start NUMBER|NAME --alongside", "Load a model and keep the others"},
            {"/models setup NUMBER|NAME [SIZE] [cpu|gpu]", "Review the best fit and settings before loading. Also on start: --kv f16|q8_0|q4_0, --gpu-layers N and --dry-run"},
            {"/models stop [NAME]", "Unload the model in use, or the named one"},
            {"/models info NUMBER", "What a model declares and its track record here"},
            {"/models picks [smallest|NUMBER]", "Ranked models sized to this PC. Use --page N to browse or a number to download"},
            {"/models folders", "List folders, or use add PATH, remove PATH, downloads PATH, common on|off"},
            {"/models connections [add URL]", "The model servers running on this computer; add one and use it"},
            {"/models start FOLDER", "Serve a folder of Transformers weights through Python (PyTorch)"},
            {"/models check NUMBER|FOLDER · python [PATH]", "Check a Transformers folder; choose the Python that serves them"},
            {"/discover [TEXT]", "What is new and fits this computer, or a search in plain words: /discover reads images under 20 GB"},
            {"/discover N, N builds", "Details of a result, or every build of it"},
            {"/discover get N [BUILD]", "Download its best fit, or the build you name"},
            {"/models search TEXT", "Search Hugging Face for repositories"},
            {"/models download REPO [BUILD]", "List a repository's builds, or download one; Esc pauses it"},
            {"/models update [NUMBER|NAME]", "Get the newer version of a model on this computer; only what changed is downloaded"},
            {"/models pause [NAME]", "List paused downloads; Esc pauses the one running"},
            {"/models resume [NAME]", "Continue a paused download from where it stopped"},
            {"/models cancel [NAME]", "Delete a paused download"},
            {"/models setup", "Suggest coding models that fit this computer and download one"},
            {"/models runtime [PATH|managed]", "Install or update llama.cpp, or use your own llama-server"},
            {"/status", "Session, model, access level and storage"},
            {"/theme [name]", "List the theme families, or choose one (shared with Mason Agent)"},
            {"/theme light|dark|system", "Choose the light or dark mode, or follow the system (shared with Mason Agent)"},
            {"/exit", "Leave (Ctrl+C twice also works)"},
        };
        term::line();
        for (const auto& [name, text] : rows) term::line("  " + paint(term::accent, term::pad(name, 36)) + " " + paint(term::dim, text));
        term::line();
        term::line(paint(term::dim, "  While Mason works: Esc or Ctrl+C stops the run. Type a message and press Enter to queue it for afterwards,"));
        term::line(paint(term::dim, "  or start it with ! to steer it before its next step. End a line with \\ to continue on the next line."));
    }

    void compact() {
        if (session_.messages.size() <= 2) { term::line(paint(term::dim, "  There is nothing to compact yet.")); return; }
        if (!ensure_model(endpoint, endpoint_name, pinned)) return;
        term::line(paint(term::dim, "  Compacting the conversation… the original messages are kept."));
        const size_t before = session_.messages.size();
        OpenAIClient model(*endpoint);
        Session working = session_;
        if (!compaction::compact(working, model, 0)) { term::line(paint(term::dim, "  There is nothing to compact yet.")); return; }
        session_ = working;
        store_.save(session_);
        term::line(paint(term::green, "  ✓ " + std::to_string(before - 1) + " messages replaced by a summary") + paint(term::dim, "  ·  it travels with your next request"));
    }

    void agent(const std::string& rest) {
        const std::vector<Definition> agents = customization::agents(store_.home(), session_.workspace);
        if (rest.empty()) {
            if (agents.empty()) { term::line(paint(term::dim, "  No custom agents. Add a Markdown file to .mason/agents (or .claude/agents) in this project.")); return; }
            term::line();
            for (const Definition& item : agents) {
                const bool current = to_lower(item.name) == to_lower(session_.agent);
                term::line("  " + paint(current ? term::bold : term::accent, term::pad(item.name, 20)) + " " + paint(term::dim, term::clip(item.description, std::max(20, term::width() - 40))) +
                           (current ? paint(term::dim, "  ← current") : ""));
            }
            term::line(paint(term::dim, "  Use one with /agent NAME · /agent none goes back to the default."));
            return;
        }
        const std::string wanted = to_lower(rest);
        if (wanted == "none" || wanted == "default" || wanted == "off") {
            session_.agent.clear();
            store_.save(session_);
            term::line(paint(term::dim, "  Default agent."));
            return;
        }
        for (const Definition& item : agents) {
            if (to_lower(item.name) != wanted) continue;
            session_.agent = item.name;
            store_.save(session_);
            term::line("  Agent: " + paint(term::bold, item.name) + paint(term::dim, "  ·  " + item.source));
            return;
        }
        throw Error("No agent named " + rest + ". /agent lists them.");
    }

    /// Opens a file in $VISUAL or $EDITOR, when one is set and there is a terminal, and waits for it to close.
    void open_in_editor(const fs::path& file) {
        const char* visual = std::getenv("VISUAL");
        const char* editor = visual && *visual ? visual : std::getenv("EDITOR");
        if (!editor || !*editor || !term::interactive) return;
        term::raw(false);
        const int status = std::system((std::string(editor) + " " + shell::quote(file.string())).c_str());
        if (status != 0) term::line(paint(term::yellow, "  The editor ended with an error; the file is kept."));
    }

    /// /skills: list, show, new, on and off. A new skill opens in $VISUAL or $EDITOR when one is set.
    void skills_command(const std::string& rest) {
        const std::vector<std::string> words = split(trim(rest), ' ', false);
        if (!words.empty() && to_lower(words[0]) == "new") {
            if (words.size() < 2) throw Error("Use /skills new NAME [description].");
            const std::string description = join(std::vector<std::string>(words.begin() + 2, words.end()), " ");
            const fs::path made = skills::create(workspace_, words[1], description);
            term::line("  " + paint(term::green, "✓") + " Made " + made.string());
            open_in_editor(made);
            return;
        }
        const std::string said = skills::command(rest, project(), store_.home());
        const bool listing = words.empty() || to_lower(words[0]) == "list";
        for (const std::string& line : split(said, '\n')) {
            if (listing && line.find("  hidden  ") != std::string::npos) term::line("  " + paint(term::dim, line));
            else if (listing && line.find("  off     ") != std::string::npos) term::line("  " + paint(term::dim, line));
            else term::line("  " + line);
        }
    }

    void commands() {
        const std::vector<Definition> found = customization::commands(store_.home(), session_.workspace);
        if (found.empty()) { term::line(paint(term::dim, "  No custom commands. Add a Markdown file to .mason/commands (or .claude/commands) in this project.")); return; }
        term::line();
        for (const Definition& item : found) term::line("  " + paint(term::accent, term::pad("/" + item.name, 22)) + " " + paint(term::dim, term::clip(item.description, std::max(20, term::width() - 30))));
        term::line(paint(term::dim, "  Run one by typing it, with any arguments after the name."));
    }

    /// MCP servers are registered in Mason's data folder, for every project, and can only do what is allowed here.
    void mcp_command(const std::string& rest) {
        const std::vector<std::string> words = mcp::command_words(rest);
        const std::string verb = words.empty() ? "list" : to_lower(words[0]);
        std::vector<McpServer> servers = verb == "list" || verb == "tools" ? mcp::all(store_.home()) : mcp::to_change(store_.home());
        auto index = [&](size_t word) -> size_t {
            const std::string wanted = word < words.size() ? to_lower(words[word]) : "";
            for (size_t i = 0; i < servers.size(); i++) {
                if (to_lower(servers[i].name) == wanted) return i;
            }
            throw Error("No MCP server named " + wanted + ". /mcp lists them.");
        };
        auto show_offered = [&](const McpServer& server) {
            try {
                const std::vector<McpTool> offered = mcp::discover(server);
                if (offered.empty()) { term::line(paint(term::dim, "  " + server.name + " offers no tools.")); return; }
                for (const McpTool& tool : offered) {
                    const bool allowed = server.allows_tool(tool.name);
                    term::line("    " + (allowed ? paint(term::green, "✓") : paint(term::dim, "·")) + " " + (allowed ? paint(term::bold, term::pad(tool.name, 22)) : term::pad(tool.name, 22)) + " " +
                               paint(term::dim, term::clip(tool.description, std::max(20, term::width() - 34))));
                }
                term::line(paint(term::dim, "  ✓ marks what Mason may call. Change it with /mcp allow " + server.name + " TOOL… or /mcp allow " + server.name + " all."));
            } catch (const std::exception& error) {
                term::line(paint(term::yellow, "  " + server.name + " did not answer: ") + error.what());
            }
        };
        if (verb == "import") {
            for (const std::string& line : split(mcp::import_project(workspace_.root(), store_.home()), '\n')) term::line("  " + line);
            return;
        }
        if (verb == "list") {
            if (const std::vector<std::string> offered = mcp::importable(workspace_.root(), store_.home()); !offered.empty()) {
                term::line(paint(term::dim, "  This project's .mcp.json lists " + join(offered, ", ") + ". /mcp import registers them."));
            }
            if (servers.empty()) {
                term::line(paint(term::dim, "  No MCP servers. Add one with /mcp add NAME http://127.0.0.1:PORT/mcp, or /mcp add NAME [--env NAME=VALUE] PROGRAM [ARGS]."));
                return;
            }
            term::line();
            for (const McpServer& server : servers) {
                term::line("  " + paint(server.enabled ? term::accent : term::dim, term::pad(server.name, 16)) + " " + term::clip(server.transport(), std::max(20, term::width() - 44)) + (server.enabled ? "" : paint(term::dim, "  off")));
                term::line(paint(term::dim, "    " + (server.tools.empty() ? std::string("no tools allowed yet") : "may call: " + join(server.tools, ", "))));
                if (!server.env.empty()) term::line(paint(term::dim, "    environment: " + mcp::variable_names(server)));
            }
            term::line(paint(term::dim, "  Every call asks first unless a saved rule allows it. /mcp tools NAME shows what a server offers."));
        } else if (verb == "add") {
            const McpServer server = mcp::typed({words.begin() + 1, words.end()});
            for (const McpServer& existing : servers) {
                if (to_lower(existing.name) == to_lower(server.name)) throw Error("An MCP server named " + server.name + " is already registered.");
            }
            mcp::validate(server);
            servers.push_back(server);
            mcp::save(servers, store_.home());
            term::line("  Registered " + paint(term::bold, server.name) + paint(term::dim, "  ·  " + server.transport() + "  ·  no tools allowed yet"));
            show_offered(server);
        } else if (verb == "tools") {
            show_offered(servers[index(1)]);
        } else if (verb == "allow") {
            McpServer& server = servers[index(1)];
            const std::vector<std::string> wanted(words.begin() + 2, words.end());
            if (wanted.empty()) throw Error("Name the tools to allow, or use all (or none).");
            if (wanted == std::vector<std::string>{"none"}) {
                server.tools.clear();
            } else {
                std::vector<std::string> offered;
                for (const McpTool& tool : mcp::discover(server)) offered.push_back(tool.name);
                if (wanted == std::vector<std::string>{"all"}) {
                    server.tools = offered;
                } else {
                    for (const std::string& tool : wanted) {
                        if (std::find(offered.begin(), offered.end(), tool) == offered.end()) throw Error(server.name + " does not offer a tool named " + tool + ".");
                    }
                    server.tools = wanted;
                }
            }
            mcp::save(servers, store_.home());
            term::line("  " + server.name + " may call: " + (server.tools.empty() ? paint(term::dim, "nothing") : join(server.tools, ", ")));
        } else if (verb == "on" || verb == "off") {
            McpServer& server = servers[index(1)];
            server.enabled = verb == "on";
            mcp::save(servers, store_.home());
            term::line(paint(term::dim, "  " + server.name + " is " + verb + "."));
        } else if (verb == "remove") {
            const size_t at = index(1);
            const std::string removed = servers[at].name;
            servers.erase(servers.begin() + static_cast<std::ptrdiff_t>(at));
            mcp::save(servers, store_.home());
            term::line(paint(term::dim, "  Removed " + removed + "."));
        } else {
            throw Error("Use /mcp, /mcp add, /mcp tools, /mcp allow, /mcp on, /mcp off or /mcp remove.");
        }
    }

    void status() {
        auto row = [](const std::string& label, const std::string& value) { term::line("  " + paint(term::dim, term::pad(label, 12)) + " " + value); };
        term::line();
        row("Project", workspace_.root());
        row("Session", session_.title + paint(term::dim, "  " + session_.id.substr(0, 8) + " · " + session_.state));
        row("Model", endpoint ? endpoint_name + paint(term::dim, "  " + endpoint->url) : paint(term::yellow, "none running"));
        row("Access", mode_name());
        row("Shell", shell::path() + (shell::sandbox_available() ? paint(term::dim, "  ·  sandbox available for Auto") : paint(term::yellow, "  ·  no sandbox: Auto refuses commands")));
        if (!session_.agent.empty()) row("Agent", session_.agent);
        if (!session_.reasoning.empty()) row("Thinking", thinking::label(session_.reasoning));
        if (session_.prompt_tokens > 0) row("Context", std::to_string(session_.prompt_tokens) + " tokens in the last request");
        if (session_.compactions > 0) row("Compacted", std::to_string(session_.compactions) + (session_.compactions == 1 ? " time; " : " times; ") + std::to_string(session_.archived.size()) + " messages archived");
        row("Stored in", store_.folder().string());
    }

    // ---- /files: the project's files, the ones matching text, and one file with line numbers ----------------------

    /// The latest numbered list from /files TEXT, for /files show N.
    std::vector<std::string> last_files_;

    file_mentions::Marks file_marks() {
        std::vector<std::string> undone;
        try {
            for (const keep::File& file : keep::files(session_, store_.home())) {
                if (file.state == "undone") undone.push_back(file.path);
            }
        } catch (const std::exception&) {
        }
        return file_mentions::marks(session_, undone);
    }

    void files_command(const std::string& rest) {
        const std::vector<std::string> files = workspace_.files(".", 2000).paths;
        const file_mentions::Marks marks = file_marks();
        const auto marked = [&](const std::string& path) {
            const auto found = marks.find(path);
            return found == marks.end() ? std::string() : paint(term::yellow, found->second) + " ";
        };
        const std::vector<std::string> words = split(rest, ' ', false);
        if (!words.empty() && to_lower(words[0]) == "show") {
            show_file(std::vector<std::string>(words.begin() + 1, words.end()));
            return;
        }
        if (rest.empty()) {
            const std::vector<file_mentions::TreeRow> rows = file_mentions::tree(files, marks);
            const std::string folder = fs::path(workspace_.root()).filename().string();
            term::line(paint(term::dim, "  " + std::to_string(files.size()) + (files.size() == 1 ? " file in " : " files in ") + folder));
            const size_t shown = std::min<size_t>(rows.size(), 200);
            for (size_t i = 0; i < shown; i++) {
                const file_mentions::TreeRow& row = rows[i];
                const std::string mark = row.mark.empty() ? "" : paint(term::yellow, row.mark) + " ";
                const std::string name = visible::line(row.name);
                term::line("  " + std::string(static_cast<size_t>(row.depth) * 2, ' ') + mark + (row.folder ? paint(term::dim, name) : name));
            }
            if (rows.size() > shown) term::line(paint(term::dim, "  … " + std::to_string(rows.size() - shown) + " more. /files TEXT finds a file."));
            return;
        }
        const std::vector<std::string> found = file_mentions::suggest(rest, files, 20);
        if (found.empty()) {
            term::line(paint(term::dim, "  No file matches " + rest + "."));
            return;
        }
        last_files_ = found;
        for (size_t i = 0; i < found.size(); i++) term::line(term::left_pad(std::to_string(i + 1), 3) + "  " + marked(found[i]) + visible::line(found[i]));
    }

    /// /files show PATH|N [LINE]: 200 lines from LINE, with dim line numbers.
    void show_file(std::vector<std::string> words) {
        if (words.empty()) {
            term::line(paint(term::dim, "  Use /files show PATH or /files show N (a number from /files TEXT), and a line to start at."));
            return;
        }
        const auto number = [](const std::string& text) { return !text.empty() && text.size() <= 9 && std::all_of(text.begin(), text.end(), [](char c) { return std::isdigit(static_cast<unsigned char>(c)); }); };
        int from = 1;
        if (words.size() > 1 && number(words.back())) {
            from = std::max(1, std::atoi(words.back().c_str()));
            words.pop_back();
        }
        std::string path = join(words, " ");
        if (path.size() >= 2 && path.front() == '"' && path.back() == '"') path = path.substr(1, path.size() - 2);
        if (number(path) && !workspace_.exists(path)) {
            const size_t index = static_cast<size_t>(std::atoi(path.c_str()));
            if (index < 1 || index > last_files_.size()) {
                term::line(paint(term::yellow, "  There is no file " + path + " in the last list.") + paint(term::dim, " /files TEXT numbers the files that match."));
                return;
            }
            path = last_files_[index - 1];
        }
        if (starts_with(path, "@")) path = path.substr(1);
        std::string content;
        try {
            const fs::path full = workspace_.resolve(path);
            std::error_code failure;
            if (fs::is_regular_file(full, failure) && fs::file_size(full, failure) > Workspace::kMaxFileBytes) {
                term::line(paint(term::yellow, "  " + path + " is too large to print (over 2 MiB)."));
                return;
            }
            const std::optional<std::string> bytes = workspace_.data(path);
            if (bytes && fs::is_regular_file(full, failure) && (!is_valid_utf8(*bytes) || bytes->find('\0') != std::string::npos)) {
                term::line(paint(term::yellow, "  " + path + " is a binary file, so it is not printed."));
                return;
            }
            content = workspace_.read(path);
        } catch (const std::exception& error) {
            term::line(paint(term::yellow, std::string("  ") + error.what()));
            return;
        }
        std::vector<std::string> lines = split(content, '\n');
        if (!lines.empty() && lines.back().empty()) lines.pop_back();
        if (lines.empty()) {
            term::line(paint(term::dim, "  " + path + " is empty."));
            return;
        }
        const size_t total = lines.size();
        const size_t first = std::min<size_t>(static_cast<size_t>(from), total);
        const size_t last = std::min(total, first + 199);
        for (size_t i = first; i <= last; i++) {
            std::string text = replace_all(lines[i - 1], "\t", "    ");
            if (!text.empty() && text.back() == '\r') text.pop_back();
            term::line(paint(term::dim, term::left_pad(std::to_string(i), 5)) + "  " + text);
        }
        if (last < total) {
            const std::string shown_path = path.find(' ') != std::string::npos ? "\"" + path + "\"" : path;
            term::line(paint(term::dim, "  … lines " + std::to_string(first) + "–" + std::to_string(last) + " of " + std::to_string(total) + ". /files show " + shown_path + " " + std::to_string(last + 1) + " for more."));
        }
    }

    void diff(const std::string& filter) {
        // As /changes lists them: from the version the user last had, so no line of theirs shows as Mason's.
        std::vector<keep::File> found;
        for (keep::File& file : keep::files(session_, store_.home())) {
            if (filter.empty() || contains_ci(file.path, filter)) found.push_back(std::move(file));
        }
        if (found.empty()) { term::line(paint(term::dim, filter.empty() ? "  This session has not changed any files." : "  No changed file matches " + filter + ".")); return; }
        int budget = 400;
        for (const keep::File& file : found) {
            if (file.opaque) {
                term::line();
                term::line("  " + paint(term::bold, visible::line(file.path)) + paint(term::dim, std::string("  binary or large file, ") + (file.deleted ? "deleted" : file.created ? "created" : "changed")));
                continue;
            }
            const std::vector<DiffLine> rows = diff_lines(file.before, file.after.value_or(""));
            term::line();
            term::line("  " + paint(term::bold, visible::line(file.path)) + "  " + paint(term::green, "+" + std::to_string(file.added)) + " " + paint(term::red, "−" + std::to_string(file.removed)) +
                       (file.deleted ? paint(term::dim, "  deleted") : file.created ? paint(term::dim, "  new file") : "") + (file.by_command ? paint(term::dim, "  by a command") : ""));
            // Two lines of context around each change, with gaps marked.
            std::vector<bool> keep(rows.size(), false);
            for (size_t i = 0; i < rows.size(); i++) {
                if (rows[i].kind == ' ') continue;
                for (size_t near = i >= 2 ? i - 2 : 0; near <= std::min(rows.size() - 1, i + 2); near++) keep[near] = true;
            }
            bool gap = false;
            for (size_t i = 0; i < rows.size() && budget > 0; i++) {
                if (!keep[i]) { gap = true; continue; }
                if (gap && i > 0) term::line(paint(term::dim, "       ⋯"));
                gap = false;
                budget--;
                const std::string text = term::clip(replace_all(rows[i].text, "\t", "    "), term::width() - 12);
                const std::string number = paint(term::dim, term::left_pad(std::to_string(rows[i].number), 6) + " ");
                term::line(number + (rows[i].kind == '+' ? paint(term::green, "+ " + text) : rows[i].kind == '-' ? paint(term::red, "- " + text) : "  " + text));
            }
            if (budget <= 0) { term::line(paint(term::dim, "  … more changes not shown. Use /diff PATH for one file.")); return; }
        }
    }

    /// /rules: the project's saved rules (docs/design/review-fixes.md §1), and adding or removing one.
    void rules(const std::string& rest) {
        const std::string text = trim(rest);
        const size_t gap = text.find_first_of(" \t\n");
        const std::string verb = to_lower(text.substr(0, gap)), given = gap == std::string::npos ? "" : trim(text.substr(gap));
        ApprovalRules saved(store_.home(), session_.listed_under());
        if (verb.empty()) {
            if (const std::string problem = saved.problem(); !problem.empty()) {
                term::line(paint(term::red, "  " + problem));
                return;
            }
            if (saved.rules().empty()) {
                term::line(paint(term::dim, "  No saved rules. Add one with /rules allow COMMAND or /rules deny COMMAND; for changes to files, /rules allow edits PATH or /rules deny edits PATH."));
                return;
            }
            term::line();
            for (size_t i = 0; i < saved.rules().size(); i++) {
                const ApprovalRules::Rule& rule = saved.rules()[i];
                term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + (rule.allow ? paint(term::green, "allow") : paint(term::red, "deny ")) + "  " + label_of(rule.tool) + "  " +
                           paint(term::cyan, !rule.prefix.empty() ? rule.prefix : rule.idle() ? "(any, no longer used)" : "(any)"));
            }
            term::line(paint(term::dim, "  Remove one with /rules revoke NUMBER. Rules are shared with the desktop app."));
            return;
        }
        if (verb == "revoke") {
            saved.may_change();
            const bool number = !given.empty() && given.size() < 6 && given.find_first_not_of("0123456789") == std::string::npos;
            const size_t index = number ? static_cast<size_t>(std::atoi(given.c_str())) : 0;
            if (index < 1 || index > saved.rules().size()) throw Error("Use /rules revoke NUMBER from the /rules list.");
            const ApprovalRules::Rule removed = saved.rules()[index - 1];
            saved.remove(index - 1);
            term::line(paint(term::dim, "  Revoked: " + removed.label()));
            return;
        }
        if (verb != "allow" && verb != "deny") throw Error("Use /rules, /rules allow or deny COMMAND, /rules allow or deny edits PATH, or /rules revoke NUMBER.");
        const bool edits = to_lower(given) == saved_rules::kEdits || starts_with(to_lower(given), std::string(saved_rules::kEdits) + " ");
        add_rule(edits ? saved_rules::kEdits : "run_command", edits ? trim(given.substr(std::string(saved_rules::kEdits).size())) : given, verb == "allow");
    }

    // ---- models ------------------------------------------------------------------------------------------------

    void use(const ModelEndpoint& chosen, const std::string& name, bool explicit_choice = false) {
        endpoint = chosen;
        pinned = explicit_choice;
        // A connected server's model leaves the loaded ones as they are.
        if (const ModelServer* server = loaded_.find(chosen)) loaded_.use(server->model.path);
        else loaded_.use_none();
        // A server on another computer is marked remote wherever its name shows (§15).
        endpoint_name = is_remote_url(chosen.url) && name.find("(remote)") == std::string::npos ? name + " (remote)" : name;
        Preferences preferences = Preferences::load();
        preferences.last_endpoint = chosen;
        preferences.save();
        // What the server declares about the model, kept for /models info and the checks that need images.
        abilities::read_server(chosen, store_.home());
    }

    /// Uses the loaded model that is in use now, or none when the last one was unloaded.
    void use_loaded() {
        if (const ModelServer* server = loaded_.in_use()) {
            use(server->endpoint, model_card::display_name(server->model));
            return;
        }
        endpoint.reset();
        endpoint_name.clear();
    }

    /// The memory now, and what Mason's own models hold of it.
    model_card::Room room() {
        model_card::Room room{memory_, {}, {}};
        const std::string runtime = llama::find();
        for (const auto& server : loaded_.all()) {
            const model_card::Settings settings{server->context, server->cpu_only, server->cache};
            // Judged where it runs: on its own card, or where PyTorch does.
            const MemoryReading where = server->model.transformers && memory_.python ? *memory_.python : devices::on(memory_, server->devices);
            const auto at = [&](const model_card::Settings& asked) { return model_card::under(server->model, profile_of(server->model), asked, runtime, where); };
            room.loaded.push_back(model_card::loaded(model_card::display_name(server->model), server->model.path, at, settings, where, server->devices, loaded_.in_use() == server.get()));
        }
        if (endpoint && !loaded_.in_use()) room.connected = endpoint_name;
        return room;
    }

    /// The room for one model: on its own card, on several together, or where PyTorch runs (model_card::room_for).
    model_card::Room room_of(const model_card::Room& all, const LocalModel& model, bool as_it_runs = true) {
        const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path), store_.home());
        return model_card::room_for(all, model, profile_of(model), llama::find(), record ? &*record : nullptr, as_it_runs);
    }

    /// Reads the memory a model can have: all that the one it replaces gives back, or only what is free beside it. The
    /// sizes on offer, and `size` first, are worked out exactly when the engine does it in a few seconds.
    void read_memory_for(const LocalModel& model, bool alongside, int size = 0) {
        const auto place = [&] {
            model_card::Room all = room();
            // Loaded beside the others, it gets back nothing of what they hold.
            if (alongside) for (model_card::Loaded& loaded : all.loaded) loaded.in_use = false;
            const model_card::Room own = room_of(all, model, false);
            return own.memory.usable() && !alongside && loaded_.in_use() ? own.free_for(model.path) : own.memory;
        };
        memory_ = read_memory();
        const MemoryReading all = memory_;
        const std::string runtime = llama::find();
        const MemoryReading first = place();
        if (!model.transformers && !needs::tool(runtime).empty() && first.usable()) {
            const MemoryProfile& profile = profile_of(model);
            const bool cpu = !first.gpu;
            const int best = sizes::best_fit(model_card::under(model, profile, {}, runtime, first), first, nullptr).context;
            std::vector<int> wanted = sizes::chips(ladder_steps(profile), best, size);
            if (size > 0) wanted.insert(wanted.begin(), size);
            for (int step : ladder_steps(profile)) wanted.push_back(step);
            busy<bool>("Working out the memory it needs", [&](const auto&, const CancelToken& cancel) {
                const auto started = std::chrono::steady_clock::now();
                for (int tokens : wanted) {
                    if (is_cancelled(cancel) || std::chrono::steady_clock::now() - started > std::chrono::seconds(6)) break;
                    needs::measure(model.path, runtime, first.devices, cpu, {tokens}, cancel);
                }
                return true;
            }, "Esc to skip");
        }
        memory_ = all;
        memory_ = place();
    }

    /// The engine can't use the graphics chip: the card's words, and what to type.
    std::string notice_line(const std::optional<model_card::Notice>& notice) {
        if (!notice) return "";
        const char* next = notice->fix == model_card::Notice::Fix::GetVulkan ? " /models runtime gets it." : "";
        return "  " + paint(term::yellow, "▲ " + notice->heading + ".") + " " + notice->text + paint(term::dim, next);
    }

    /// "Best fit", "Suggested", "Largest that fits in memory" or "Too big for this computer": the card's labels.
    static std::string best_label(const sizes::BestFit& best) {
        return best.too_big ? "Too big for this computer" : best.processor && best.largest ? "Largest that fits in memory" : best.processor || best.partly ? "Suggested" : "Best fit";
    }

    /// A model that is already answering: the one used last, else the first local server found. Which one, and why, is
    /// said under the banner, the same words as the app.
    void find_running_model() {
        // Usually already found: the search began when the program started.
        const Discovered found = discovery_.valid() ? discovery_.get() : discover_running_model();
        needs_choice_ = found.multiple;
        if (!found.endpoint) return;
        if (found.recent) {
            endpoint = *found.endpoint;
            endpoint_name = found.name;
            picked_ = model_words::picked(endpoint_name, model_words::kPickRecent);
            return;
        }
        use(*found.endpoint, found.name);
        picked_ = model_words::picked(endpoint_name, model_words::kPickRunning);
    }
    std::string picked_;
    bool needs_choice_ = false;
    std::future<Discovered> discovery_;

public:
    void take_discovery(std::future<Discovered> started) { discovery_ = std::move(started); }

private:

    void choose_model(const std::string& rest) {
        // The models this session loaded come first, then what other servers have.
        std::vector<RunningServer> servers;
        for (const auto& server : loaded_.all()) {
            ModelEndpoint at = server->endpoint;
            at.model = model_card::display_name(server->model);
            servers.push_back({"Loaded by Mason", at});
        }
        const size_t own = servers.size();
        for (const RunningServer& server : busy<std::vector<RunningServer>>("Looking for running model servers", [](const auto&, const CancelToken&) { return detect_servers(); })) {
            if (!loaded_.find(server.endpoint)) servers.push_back(server);
        }
        if (servers.empty()) { term::line(paint(term::dim, "  No model server is running on this computer. /models list shows the models here and starts one.")); return; }
        if (!rest.empty()) {
            const RunningServer* chosen = server_named(servers, rest);
            if (!chosen) throw Error("No loaded or connected model is called \"" + rest + "\". /models start NAME loads one from this computer.");
            if (const size_t at = static_cast<size_t>(chosen - servers.data()); at < own) {
                loaded_.use(std::string(loaded_.all()[at]->model.path));
                use_loaded();
            } else {
                use(chosen->endpoint, chosen->endpoint.model + " (" + chosen->name + ")", true);
            }
            term::line("  Model: " + paint(term::bold, endpoint_name));
            return;
        }
        term::line();
        for (size_t i = 0; i < servers.size(); i++) {
            const bool current = i < own ? loaded_.in_use() == loaded_.all()[i].get() : endpoint && servers[i].endpoint == *endpoint;
            term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + paint(term::green, "●") + " " + (current ? paint(term::bold, servers[i].endpoint.model) : servers[i].endpoint.model) +
                       paint(term::dim, "  " + servers[i].name + " · " + servers[i].endpoint.url + (current ? "  ← in use" : "")));
        }
        term::line(paint(term::dim, "  Choose with /model NUMBER or NAME."));
    }

    static size_t model_offset(size_t count, size_t page, size_t size) {
        const size_t pages = std::max<size_t>(1, (count + size - 1) / size);
        if (page < 1 || page > pages) throw Error("Choose a page from 1 to " + std::to_string(pages) + ".");
        if (pages > 1) term::line(paint(term::dim, "  Page " + std::to_string(page) + " of " + std::to_string(pages) + " · --page NUMBER"));
        return (page - 1) * size;
    }

    void models(const std::string& rest) {
        const size_t space = rest.find(' ');
        const std::string verb = to_lower(rest.substr(0, space));
        std::string argument = space == std::string::npos ? "" : trim(rest.substr(space + 1));
        size_t page = 1;
        if (verb == "library" || verb == "picks") {
            const auto flag = argument.find("--page");
            if (flag != std::string::npos) {
                const auto number = trim(argument.substr(flag + 6));
                if ((flag && argument[flag - 1] != ' ') || argument.substr(flag, 7) != "--page " || number.empty() ||
                    number.size() > 9 || number.find_first_not_of("0123456789") != std::string::npos || !(page = std::stoul(number)))
                    throw Error("Use --page NUMBER after the filter.");
                argument = trim(argument.substr(0, flag));
                if (verb == "picks" && !argument.empty() && argument != "smallest") throw Error("Use /models picks [smallest] --page NUMBER.");
            }
        }
        if (verb.empty()) { overview(); library("", 1); files_and_engine(); }
        else if (verb == "list") list_models();
        else if (verb == "all") list_models(true);
        else if (verb == "picks") {
            if (argument.empty() || argument == "smallest") picks(argument == "smallest", page);
            else if (argument.size() <= 9 && argument.find_first_not_of("0123456789") == std::string::npos) take_pick(std::stoul(argument));
            else throw Error("Use /models picks [smallest] --page NUMBER.");
        }
        else if (verb == "folders") {
            if (!argument.empty()) {
                const auto split = argument.find(' ');
                change_model_folder(argument.substr(0, split), split == std::string::npos ? "" : trim(argument.substr(split + 1)));
                listed_.clear();
            }
            term::line(Preferences::read().include_common ? "Common folders on" : "Common folders off");
            for (const ModelFolder& folder : model_folders()) term::line(folder.name + (folder.name == folder.path.string() ? "" : " · " + folder.path.string()));
            term::line("New downloads go to " + download_folder().string());
        }
        else if (verb == "library") library(argument, page);
        else if (verb == "builds") discover_terminal().builds_of(argument, endpoint && !loaded_.in_use() ? endpoint_name : "");
        else if (verb == "connections") connections(argument);
        else if (verb == "info") model_info(argument);
        else if (verb == "setup" && !argument.empty()) start_named(argument, true);
        else if (verb == "start") start_named(argument);
        else if (verb == "python") {
            if (!argument.empty()) {
                if (access(argument.c_str(), X_OK) != 0) throw Error(argument + " is not a program.");
                Preferences preferences = Preferences::to_change();
                preferences.python = argument;
                preferences.save(true);
            }
            const std::string found = transformers::python();
            term::line(paint(term::dim, "  Transformers models run with ") + (found.empty() ? paint(term::yellow, "no python3 found") : found) + paint(term::dim, "  ·  it needs PyTorch and Transformers installed"));
        }
        else if (verb == "check") {
            if (listed_.empty()) listed_ = look_for_models();
            const int number = std::atoi(argument.c_str());
            const LocalModel model = number >= 1 && std::to_string(number) == argument && static_cast<size_t>(number) <= listed_.size() ? listed_[static_cast<size_t>(number) - 1] : transformers::model_at(argument);
            if (!model.transformers) throw Error(model.name + " is a GGUF file; /models check is for Transformers folders.");
            const std::string said = busy<std::string>("Checking " + model.name, [&](const auto&, const CancelToken& cancel) { return transformers::check(model, false, cancel); });
            term::line(paint(term::green, "  ✓ ") + said);
        }
        else if (verb == "stop") {
            stop_model(argument);
        } else if (verb == "search") search(argument);
        else if (verb == "download") download(argument);
        else if (verb == "update") update_model(argument);
        else if (verb == "pause") pause_download(argument);
        else if (verb == "resume") resume_download(argument);
        else if (verb == "cancel") cancel_download(argument);
        else if (verb == "setup") setup();
        else if (verb == "runtime") {
            // /models runtime PATH uses the user's own llama-server; /models runtime managed goes back to Mason's build.
            if (!argument.empty()) {
                Preferences preferences = Preferences::to_change();
                if (to_lower(argument) == "managed") preferences.runtime.clear();
                else {
                    std::error_code failure;
                    const fs::path chosen = fs::weakly_canonical(starts_with(argument, "~") ? fs::path(home_dir()) / argument.substr(argument.size() > 1 ? 2 : 1) : fs::path(argument), failure);
                    if (failure || ::access(chosen.c_str(), X_OK) != 0 || fs::is_directory(chosen, failure)) throw Error(argument + " is not a llama-server Mason can run.");
                    preferences.runtime = chosen.string();
                }
                preferences.save(true);
                term::line(paint(term::green, "  ✓ ") + (preferences.runtime.empty() ? "Using the llama.cpp Mason manages" : "Using your own llama-server") + paint(term::dim, "  " + llama::find()));
                return;
            }
            const std::string path = install_runtime(true);
            if (!path.empty()) term::line(paint(term::green, "  ✓ llama.cpp is ready") + paint(term::dim, "  " + path));
        } else term::line(paint(term::yellow, "  Use /models, /models list, picks, library, builds, search, start, stop, download, update, pause, resume, cancel, setup, runtime or connections."));
    }

    // ---- the Models page's views (docs/design/models-page.md), with the same words ----

    DeclaredAbilities declared_of(const LocalModel& model) { return abilities::known(model, store_.home()); }

    static std::string table_cell(const std::string& text, size_t width) { return term::pad(term::clip(text, static_cast<int>(width)), width); }

    /// The model in use when this session loaded it.
    std::optional<LocalModel> model_in_use() const {
        const ModelServer* server = loaded_.in_use();
        return server ? std::optional(server->model) : std::nullopt;
    }

    /// `/models stop [NAME]`: unloads the model in use, or the named one.
    void stop_model(const std::string& asked) {
        const ModelServer* server = asked.empty() ? loaded_.in_use() : nullptr;
        for (const bool exact : {true, false}) {
            if (asked.empty() || server) break;
            for (const auto& item : loaded_.all()) {
                const std::string name = model_card::display_name(item->model);
                if (!(exact ? to_lower(name) == to_lower(asked) || to_lower(item->model.name) == to_lower(asked) : contains_ci(item->model.name, asked))) continue;
                if (server) throw Error("Multiple matches. Type more of the name.");
                server = item.get();
            }
        }
        if (!server) {
            std::vector<std::string> names;
            for (const auto& item : loaded_.all()) names.push_back(model_card::display_name(item->model));
            term::line(paint(term::dim, names.empty() ? "  This session has not loaded a model." : "  Choose one to stop: " + join(names, ", ") + "."));
            return;
        }
        const std::string name = model_card::display_name(server->model);
        const bool used = loaded_.in_use() == server;
        loaded_.unload(std::string(server->model.path));
        if (used) use_loaded();
        term::line(paint(term::dim, "  Unloaded " + name + "." + (used && endpoint ? " Using " + endpoint_name + " now." : "")));
    }

    /// `/models`: the model in use and what it needs, then the other loaded ones. The files follow.
    void overview() {
        loaded_.drop_ended();
        memory_ = read_memory();
        model_card::Room now = room();
        term::line();
        if (const ModelServer* server = loaded_.in_use()) {
            const LocalModel& model = server->model;
            now = room_of(now, model);
            const std::string name = model_card::display_name(model), runtime = llama::find();
            const model_card::Settings settings{server->context, server->cpu_only, server->cache};
            const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
            const model_card::Card card = model_card::card(name, model.path, settings, [&](const model_card::Settings& asked) { return model_card::under(model, profile_of(model), asked, runtime, now.memory); }, settings, false, now,
                                                           record ? &*record : nullptr, !model.transformers);
            term::line("  " + paint(term::green, "● " + card.state_line));
            term::line("  " + paint(term::bold, name) + "  " + paint(term::dim, join(std::vector<std::string>{model_card::quant(model, &profile_of(model)), models_view::gb_text(static_cast<double>(model.on_disk()))}, " · ")));
            std::vector<std::string> can;
            for (const model_card::Can& item : model_card::can_do(declared_of(model))) can.push_back((item.yes ? paint(term::green, "✓ ") : paint(term::yellow, "✕ ")) + item.text);
            term::line("  " + join(can, "   "));
            term::line();
            if (card.notice) {
                term::line(notice_line(card.notice));
                term::line();
            }
            // The size in view and its lines, then the other sizes: the same words as the Models card.
            term::line("  " + paint(card.label_tone == Tone::Over ? term::red : term::accent, card.label) + "  " + paint(term::bold, card.headline));
            for (const model_card::Line& line : card.lines) term::line("  " + (line.tone == Tone::Good ? paint(term::green, "✓ ") : paint(tone_style(line.tone), "· ")) + line.text);
            if (!card.sentence.empty()) term::line(paint(term::dim, "  " + card.sentence));
            // What it could hold, said only where that is another answer.
            if (const auto open = least_used::room(room(), store_.home())) {
                const auto best = [&](const model_card::Room& where) {
                    const model_card::Room own = room_of(where, model);
                    return discover::placed({}, 0, model_card::under(model, profile_of(model), {}, runtime, own.memory), own.free_for(model.path), record ? &*record : nullptr);
                };
                if (const discover::Fit alone = best(*open); alone.wholly() && alone.differs(best(room()))) term::line(paint(term::dim, "  With nothing else open: ") + context_label(alone.room) + " context");
            }
            term::line();
            term::line("  " + paint(term::dim, "Context size · " + card.floor_note));
            for (const model_card::Chip& chip : card.chips) {
                term::line("  " + paint(chip.chosen ? term::accent : term::dim, chip.chosen ? "› " : "  ") + table_cell(chip.label, 6) + table_cell(chip.need, 10) + paint(tone_style(chip.tone), chip.line));
            }
            if (!card.all_sizes.empty()) term::line(paint(term::dim, "  " + card.all_sizes + " and custom sizes: /models start NUMBER SIZE, such as 48k or 1m"));
        } else if (endpoint) {
            const bool answering = OpenAIClient::models(endpoint->url, endpoint->key, 3).has_value();
            term::line("  " + (answering ? paint(term::green, "● In use") : paint(term::yellow, "○ Not answering")) + "  " + paint(term::bold, endpoint_name) + paint(term::dim, "  " + endpoint->url));
        } else {
            term::line("  " + paint(term::dim, "○ ") + paint(term::bold, "No model is loaded"));
            term::line(paint(term::dim, "  /models start NUMBER loads one below · /models picks suggests one for this computer"));
        }
        bool first = true;
        for (const auto& server : loaded_.all()) {
            if (server.get() == loaded_.in_use()) continue;
            if (std::exchange(first, false)) {
                term::line();
                term::line("  " + paint(term::dim, "Also loaded"));
            }
            const std::string name = model_card::display_name(server->model);
            term::line("  " + paint(term::green, "● ") + name + paint(term::dim, " · " + context_label(server->context) + " · /model " + name + " uses it · /models stop " + name));
        }
    }

    /// `/models picks`: ranked models sized to this PC.
    void picks(bool smallest, size_t page) {
        using namespace models_view;
        const Machine machine = read_machine();
        if (listed_.empty()) listed_ = look_for_models();
        const auto candidates = busy<std::vector<Candidate>>("Finding picks for this PC", [this](const auto& progress, const CancelToken& cancel) { return load_candidates(progress, cancel, false, store_.home()); });
        std::map<std::string, std::string> architectures;
        for (const LocalModel& model : listed_) {
            if (model.startable() && !profile_of(model).architecture.empty()) architectures[model.path] = profile_of(model).architecture;
        }
        std::string loaded;
        if (const auto model = model_in_use()) {
            if (const auto found = architectures.find(model->path); found != architectures.end()) loaded = found->second;
        }
        const std::map<std::string, ModelRecord> all = records::load(store_.home());
        auto chosen = choose_picks(candidates, machine, listed_, architectures, all, loaded);
        term::line();
        std::vector<std::string> facts;
        if (machine.has_gpu()) facts.push_back(gb_number(machine.gpu_total) + (machine.gpu_shared ? " GB shared memory" : " GB graphics memory"));
        if (machine.ram_total > 0 && !machine.gpu_shared) facts.push_back(gb_number(machine.ram_total) + " GB system memory");
        term::line("  " + paint(term::dim, "THIS PC  ") + paint(term::bold, machine.has_gpu() ? short_device_name(machine.gpu) : machine.cpu.empty() ? "This computer" : machine.cpu) + paint(term::dim, "  " + join(facts, " · ")));
        term::line("  " + paint(term::dim, std::string(machine.has_gpu() && !machine.gpu_shared ? "Graphics memory models can use" : "Memory models can use") + " · about " + gb_text(usable_bytes(machine))));
        if (chosen.empty()) term::line(paint(term::yellow, candidates.empty() ? "  Couldn’t load model details from Hugging Face." : "  None of the models checked fit the current budget, even at 4k context. Try /models search TEXT."));
        if (smallest) std::stable_sort(chosen.begin(), chosen.end(), [](const Pick& a, const Pick& b) { return a.download < b.download; });
        picks_ = chosen;
        const auto offset = model_offset(chosen.size(), page, 5);
        for (size_t i = offset; i < std::min(offset + 5, chosen.size()); i++) {
            const Pick& pick = chosen[i];
            term::line();
            term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + paint(term::bold, pick.name) +
                       paint(term::dim, "  " + pick.publisher + " · " + pick.quant + " · " + gb_text(pick.download)) + (pick.recommended ? paint(term::accent, " · TOP PICK") : ""));
            term::line("      " + paint(pick.tight ? term::yellow : term::green, pick.fit));
            for (const auto& [done, words] : pick.checklist) term::line("      " + (done ? paint(term::green, "✓ ") : paint(term::dim, "○ ")) + words);
            term::line("      " + paint(term::dim, "→ ") + pick.button);
        }
        if (!chosen.empty()) term::line(paint(term::dim, "  " + picks_note()));
        if (!chosen.empty()) term::line(paint(term::dim, "  Download a pick with /models picks NUMBER"));
    }

    /// `/models picks NUMBER`: download a pick (or use it when it is on this PC already).
    void take_pick(size_t number) {
        if (picks_.empty() || number < 1 || number > picks_.size()) throw Error("Use /models picks first, then /models picks NUMBER.");
        const models_view::Pick pick = picks_[number - 1];
        if (!pick.local_path.empty()) {
            if (listed_.empty()) listed_ = look_for_models();
            for (const LocalModel& model : listed_) {
                if (model.path == pick.local_path) { start(model); return; }
            }
        }
        fetch(pick.build, pick.repository);
    }

    /// `/models library [--images]`: every file on this computer, with whether it reads images, the context that fits, the
    /// speed measured here and its size. A file Mason can't run says why.
    void library(const std::string& argument, size_t page) {
        const bool images = argument == "--images";
        if (!argument.empty() && !images) throw Error("Use /models library [--images] [--page NUMBER].");
        listed_ = look_for_models();
        look_for_newer();
        memory_ = recent_memory(std::chrono::seconds(5));
        const model_card::Room now = room();
        const std::map<std::string, ModelRecord> all = records::load(store_.home());
        const std::string runtime = llama::find();
        std::vector<size_t> rows;
        for (size_t i = 0; i < listed_.size(); i++) {
            if (!images || (listed_[i].startable() && declared_of(listed_[i]).reads_images())) rows.push_back(i);
        }
        term::line();
        term::line("  " + paint(term::dim, "    " + table_cell("MODEL", 44) + table_cell("READS IMAGES", 14) + table_cell("CONTEXT THAT FITS", 27) + table_cell("SPEED", 14) + "SIZE"));
        const size_t offset = model_offset(rows.size(), page, 6);
        for (size_t j = offset; j < std::min(offset + 6, rows.size()); j++) {
            const size_t i = rows[j];
            const LocalModel& model = listed_[i];
            const bool runs = model.startable();
            const DeclaredAbilities declared = declared_of(model);
            const std::string quant = model_card::quant(model, &profile_of(model)), name = model_card::display_name(model) + (quant.empty() ? "" : "  " + quant);
            std::string fits = "Doesn't run here";
            std::string style = term::dim;
            if (runs) {
                const model_card::Room own = room_of(now, model);
                const model_card::Fits fit = model_card::fits(model_card::under(model, profile_of(model), {}, runtime, own.memory), own.free_for(model.path));
                fits = fit.text;
                style = tone_style(fit.tone);
            }
            const auto record = all.find(abilities::key_of_file(model.path));
            const bool measured = record != all.end() && record->second.speed;
            const std::string speed = runs || measured ? records::speed_cell(record == all.end() ? nullptr : &record->second) : "–";
            const model_card::Loaded* loaded = now.find(model.path);
            term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + table_cell(name, 44) + table_cell(runs ? model_card::reads_images(declared) : "–", 14) + paint(style, table_cell(fits, 27)) +
                       paint(term::dim, table_cell(speed, 14)) + term::right_align(models_view::gb_text(static_cast<double>(model.on_disk())), 8) + (loaded ? paint(term::green, loaded->in_use ? "  In use" : "  Loaded") : ""));
            if (!runs) term::line("      " + paint(term::yellow, term::clip(model.verdict() + ".", std::max(30, term::width() - 8))));
            if (const std::string newer = newer_line(model); !newer.empty()) term::line("      " + newer);
        }
        if (rows.empty()) term::line(paint(term::dim, images ? "  No model on this computer says it reads images. /models search finds one." : "  No models on this computer yet. /models picks suggests one, /models folders add PATH looks in a folder."));
        else term::line(paint(term::dim, "  /models start NUMBER · /models info NUMBER"));
    }

    // ---- newer versions of the models that are here, from the same list as the app's (docs/design/model-pages.md §7) ----

    /// Asks Hugging Face for what wasn't asked for today. It gives up after a few seconds: the list matters more.
    void look_for_newer() {
        try {
            busy<bool>("Looking for newer versions of your models", [&](const auto&, const CancelToken& cancel) {
                const CancelToken stop = make_cancel();
                std::atomic<bool> done{false};
                std::thread clock([&] {
                    for (int tenths = 0; tenths < 80 && !done && !is_cancelled(cancel); tenths++) std::this_thread::sleep_for(std::chrono::milliseconds(100));
                    stop->store(true);
                });
                const bool any = newest_.check(listed_, stop);
                done = true;
                clock.join();
                return any;
            });
        } catch (const Cancelled&) {
        }
    }

    /// "Newer version available  /models update 3 gets it, 10.4 GB", or how far it is. Empty when there is none.
    std::string newer_line(const LocalModel& model) {
        if (const auto job = newest_.coming(model, downloads::unfinished(store_.home()))) return paint(job->problem.empty() ? term::dim : term::yellow, coming_text(*job));
        const std::optional<ModelUpdate> newer = newest_.of(model, listed_);
        if (!newer) return "";
        const auto at = std::find_if(listed_.begin(), listed_.end(), [&](const LocalModel& one) { return one.path == model.path; });
        return paint(term::accent, ModelUpdate::kTitle) + "  " + paint(term::accent, "/models update" + (at == listed_.end() ? "" : " " + std::to_string(at - listed_.begin() + 1))) +
               paint(term::dim, " gets it, " + models_view::gb_text(static_cast<double>(newer->fetch)));
    }
    static std::string coming_text(const UnfinishedDownload& job) {
        return ModelUpdate::coming_text(job, models_view::part_text(static_cast<double>(job.done()), static_cast<double>(job.total())) + (job.running() ? "" : " · Paused"));
    }
    std::string shown_name(const LocalModel& model) {
        const std::string quant = model_card::quant(model, &profile_of(model));
        return model_card::display_name(model) + (quant.empty() ? "" : " " + quant);
    }

    /// `/models update [NUMBER|NAME]`: the newer version of a file, of the model in use, or of the only one that has one.
    void update_model(const std::string& wanted) {
        if (listed_.empty()) listed_ = look_for_models();
        look_for_newer();
        std::optional<LocalModel> file;
        if (!wanted.empty()) {
            const bool number = wanted.size() < 6 && wanted.find_first_not_of("0123456789") == std::string::npos;
            const size_t at = number ? std::stoul(wanted) : 0;
            if (at >= 1 && at <= listed_.size()) file = listed_[at - 1];
            for (const LocalModel& model : listed_) {
                if (!file && contains_ci(shown_name(model), wanted)) file = model;
            }
            if (!file) throw Error("No model on this computer matches \"" + wanted + "\". /models library lists them.");
        } else {
            std::vector<LocalModel> all;
            for (const LocalModel& model : listed_) {
                if (newest_.of(model, listed_)) all.push_back(model);
            }
            const auto own = model_in_use();
            for (const LocalModel& model : all) {
                if (own && own->path == model.path) file = model;
            }
            if (!file && all.size() == 1) file = all.front();
            if (!file) {
                term::line(all.empty() ? "  " + newest_.nothing(listed_) : "  " + paint(term::bold, ModelUpdate::kTitle));
                for (const LocalModel& model : all) term::line("    " + table_cell(shown_name(model), 48) + newer_line(model));
                return;
            }
        }
        const std::string name = shown_name(*file);
        if (const auto job = newest_.coming(*file, downloads::unfinished(store_.home()))) {
            term::line("  " + coming_text(*job) + paint(term::dim, job->running() ? "" : "  /models resume " + job->name));
            return;
        }
        const std::string repository = newest_.repository_of(*file);
        if (repository.empty() || file->transformers) {
            term::line("  " + name + paint(term::dim, repository.empty() ? " didn’t come from Hugging Face, so Mason doesn’t know of a newer one." : " is a folder of Transformers weights. Mason knows of newer versions of GGUF files only."));
            return;
        }
        // An answer from this morning can't start the wrong download: the repository is read once more.
        HubRepository now;
        try {
            now = busy<HubRepository>("Reading " + repository, [&](const auto&, const CancelToken& cancel) { return newest_.ask(repository, cancel); });
        } catch (const Cancelled&) {
            throw;
        } catch (const HubMissing&) {
            term::line("  " + paint(term::yellow, repository + " isn’t on Hugging Face any more."));
            return;
        } catch (const std::exception& error) {
            term::line("  " + paint(term::yellow, dynamic_cast<const HubBusy*>(&error) ? error.what() : "Hugging Face didn’t answer. Try again in a few minutes."));
            return;
        }
        const std::optional<ModelUpdate> newer = newest_.newer(*file, now, listed_);
        if (!newer) {
            term::line("  " + name + " is up to date.");
            return;
        }
        term::line("  " + paint(term::bold, ModelUpdate::kTitle) + "  " + name + paint(term::dim, "  " + models_view::gb_text(static_cast<double>(newer->fetch)) + " to download. " + newer->hint()));
        if (confirm("Update it?")) run_download(newer->download(now));
    }

    /// The end of `/models`: where the files and the engine stand, in the words of the app's two panels.
    void files_and_engine() {
        const std::set<std::string> companions = companion_files(listed_);
        std::vector<model_panels::Job> jobs;
        for (const UnfinishedDownload& item : downloads::unfinished(store_.home())) jobs.push_back(model_panels::job_of(item));
        const std::string runtime = llama::find();
        const llama::CheckState checked = llama::load_check(data_home());
        const auto line = [](const model_panels::Line& said, const char* command) {
            const std::string plain = "  " + said.start + (said.end.empty() ? "" : " · " + said.end);
            const std::string gap(utf8_length(plain) < 60 ? 62 - utf8_length(plain) : 2, ' ');
            term::line("  " + said.start + (said.end.empty() ? "" : " · " + paint(said.warn ? term::yellow : "", said.end)) + gap + paint(term::dim, command));
        };
        term::line();
        line(model_panels::files_summary(model_panels::held(listed_, companions), model_panels::disk(model_panels::free_bytes(), jobs, model_panels::runnable_sizes(listed_, companions))), "/models library");
        line(model_panels::engine_summary(runtime, llama::update_for(runtime, checked), checked.checked_at, model_card::engine_notice(memory_, false)), "/models runtime");
    }

    /// `/models connections`: the model servers running on this computer, by address. `add URL [MODEL]` adds one and
    /// uses it, like Engine › Add a server… in the app.
    void connections(const std::string& argument) {
        const std::vector<std::string> words = split(argument, ' ', false);
        if (!words.empty()) {
            if (to_lower(words[0]) != "add" || words.size() < 2) throw Error("Use /models connections, or /models connections add URL [MODEL].");
            const std::string url = validated_endpoint(words[1]);
            std::string name = words.size() > 2 ? words[2] : "";
            if (name.empty()) {
                const auto listed = OpenAIClient::models(url, "", 3);
                if (!listed || listed->empty()) throw Error("Nothing answered at " + url + ".");
                name = listed->front();
            }
            use(ModelEndpoint{url, name, ""}, name, true);
            term::line(paint(term::green, "  ✓ ") + "Using " + name + paint(term::dim, " at " + url));
            return;
        }
        const auto servers = busy<std::vector<RunningServer>>("Looking for running model servers", [](const auto&, const CancelToken&) { return detect_servers(); });
        term::line();
        term::line("  " + paint(term::bold, "Connections"));
        if (servers.empty()) { term::line(paint(term::dim, "  No model server is running on this computer. /models list shows the models here and starts one.")); return; }
        std::vector<std::string> urls;
        for (const RunningServer& server : servers) {
            if (std::find(urls.begin(), urls.end(), server.endpoint.url) == urls.end()) urls.push_back(server.endpoint.url);
        }
        for (const std::string& url : urls) {
            const auto began = std::chrono::steady_clock::now();
            const bool answered = OpenAIClient::models(url).has_value();
            const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - began).count();
            std::string name;
            std::vector<std::string> names;
            for (const RunningServer& server : servers) {
                if (server.endpoint.url != url) continue;
                name = server.name;
                names.push_back(server.endpoint.model + (endpoint && *endpoint == server.endpoint ? " (in use)" : ""));
            }
            char timing[16];
            std::snprintf(timing, sizeof timing, "%.1f", seconds);
            term::line("  " + paint(term::bold, table_cell(name, 18)) + table_cell(url, 30) + (answered ? paint(term::green, std::string("● Answered in ") + timing + " s") : paint(term::dim, "○ Not running")));
            term::line(paint(term::dim, "      " + join(names, " · ")));
        }
        term::line(paint(term::dim, "  Use one with /model NUMBER or NAME."));
    }

    // ---- step 1: the list ----

    static const std::string& tone_style(Tone tone) {
        switch (tone) {
            case Tone::Good: return term::green;
            case Tone::Tight: return term::yellow;
            case Tone::Over: return term::red;
            case Tone::Muted: break;
        }
        return term::dim;
    }

    static std::string gib(double bytes) { return gib_text(bytes / kGiB) + " GiB"; }

    const MemoryProfile& profile_of(const LocalModel& model) {
        auto found = profiles_.find(model.path);
        if (found == profiles_.end() || found->second.unreadable) found = profiles_.insert_or_assign(model.path, read_profile(model)).first;
        return found->second;
    }

    /// "llama.cpp b12716", "llama.cpp", or "llama.cpp not installed".
    static std::string runtime_name(const std::string& runtime) {
        if (runtime.empty()) return "llama.cpp not installed";
        for (const fs::path& part : fs::path(runtime)) {
            const std::string text = part.string();
            if (text.size() > 1 && text[0] == 'b' && std::all_of(text.begin() + 1, text.end(), [](unsigned char c) { return std::isdigit(c); })) return "llama.cpp " + text;
        }
        return "llama.cpp";
    }

    /// One row of the list, highlighted when chosen with the arrow keys.
    std::string model_row(size_t i, size_t name_width, bool highlighted) {
        const LocalModel& model = listed_[i];
        const model_card::Room own = room_of(room(), model);
        const FitSummary fit = sizes::summarize_fit(model, model_card::under(model, profile_of(model), {}, llama::find(), own.memory), own.free_for(model.path));
        std::string marks, plain_marks;
        for (const FitMark& mark : fit.marks) {
            marks += paint(tone_style(mark.tone), mark.symbol);
            plain_marks += mark.symbol;
        }
        const size_t mark_room = utf8_length(plain_marks) < 7 ? 7 - utf8_length(plain_marks) : 1;
        const ModelServer* loaded = loaded_.find(model.path);
        const std::string name = term::pad(term::clip(model.name, static_cast<int>(name_width)), name_width);
        const std::string shown_name = highlighted && term::styled ? paint(term::inverse, name) : model.startable() ? paint(term::bold, name) : name;
        return std::string(highlighted ? " ›" : "  ") + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + shown_name + term::right_align(gib(static_cast<double>(model.on_disk())), 9) + "  " +
               term::pad(model.startable() ? model_card::reads_images(declared_of(model)) : "–", 14) + marks + std::string(mark_room, ' ') + paint(term::dim, model.startable() ? fit.note : model.verdict()) + (loaded ? paint(term::green, loaded == loaded_.in_use() ? "  ● in use" : "  ● loaded") : "") +
               precision_column(model);
    }

    /// "  IQ1_S · 1.6 bits/weight", in yellow for a model that was squeezed too far (/models info says so in words).
    std::string precision_column(const LocalModel& model) {
        const MemoryProfile& profile = profile_of(model);
        const std::string precision = precision_label(profile, fs::path(model.path).filename().string());
        if (precision.empty()) return "";
        return "  " + paint(profile.squeezed_too_far() ? term::yellow : term::dim, precision);
    }

    /// What one model declares, its record here, and what each context size did.
    void model_info(const std::string& argument) {
        if (listed_.empty()) listed_ = look_for_models();
        const int number = std::atoi(argument.c_str());
        const LocalModel* found = nullptr;
        if (number >= 1 && std::to_string(number) == argument && static_cast<size_t>(number) <= listed_.size()) found = &listed_[static_cast<size_t>(number) - 1];
        for (const LocalModel& model : listed_) {
            if (!found && !argument.empty() && to_lower(model.name) == to_lower(argument)) found = &model;
        }
        if (!found) throw Error("Use /models info NUMBER from /models list.");
        if (!found->startable()) term::line("  " + paint(term::yellow, found->verdict() + "."));
        const LocalModel model = *found;
        const DeclaredAbilities declared = abilities::known(model, store_.home());
        const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path), store_.home());
        term::line();
        term::line("  " + paint(term::bold, model.name) + precision_column(model));
        if (profile_of(model).squeezed_too_far()) term::line("  " + paint(term::yellow, kSqueezedTooFar));
        for (const AbilityGroup& group : abilities::chips(declared)) {
            term::line("  " + paint(term::dim, group.source == "Not declared" ? "Abilities" : group.source) + "  " + join(group.chips, " \u00b7 "));
        }
        if (model.role() == "vision" && !model.projector().empty()) term::line(paint(term::dim, "  + companion file " + fs::path(model.projector()).filename().string()));
        term::line();
        term::line("  " + paint(record && record->coding.runs > 0 ? term::bold : term::dim, records::track_heading(record ? &*record : nullptr)));
        if (record && record->coding.runs > 0) {
            for (const records::TrackRow& row : records::track(*record)) {
                std::string bar;
                if (row.share) {
                    const int filled = static_cast<int>(std::lround(*row.share * 20));
                    for (int i = 0; i < 20; i++) bar += i < filled ? "\u2588" : "\u2591";
                    bar = paint(term::accent, bar) + "  ";
                }
                term::line("  " + term::pad(row.label, 22) + bar + paint(term::dim, row.value));
            }
        }
        const MemoryProfile& profile = profile_of(model);
        if (model.startable()) {
            // Read now: what an earlier start left out for the model it replaced is not left out twice.
            memory_ = recent_memory(std::chrono::seconds(5));
            term::line();
            term::line("  " + paint(term::dim, "Context"));
            const model_card::Room own = room_of(room(), model);
            const MemoryProfile here = model_card::under(model, profile, {}, llama::find(), own.memory);
            const MemoryReading free = own.free_for(model.path);
            for (int step : ladder_steps(profile)) {
                const FitAssessment fit = assess(here, free, step);
                const std::string estimate = memory_.usable() && fit.estimated ? "about " + gib_range(fit) + " GiB estimated" : "";
                term::line("  " + term::pad(context_label(step), 6) + paint(term::dim, records::context_note(step, record ? &*record : nullptr, estimate)));
            }
        }
    }

    void list_models(bool companions = false) {
        struct Found {
            std::vector<LocalModel> models;
            std::map<std::string, MemoryProfile> profiles;
            MemoryReading memory;
            std::string runtime;
        };
        Found found = busy<Found>("Looking for models on this computer", [](const auto&, const CancelToken& cancel) {
            Found result;
            result.models = look_for_models();
            // Models from the Hugging Face cache name their repository; its card is fetched once and kept.
            try {
                abilities::fetch_cards(result.models);
            } catch (const std::exception&) {
            }
            for (const LocalModel& model : result.models) {
                check_cancel(cancel);
                result.profiles[model.path] = read_profile(model);
            }
            result.memory = read_memory();
            result.runtime = llama::find();
            return result;
        });
        listed_ = std::move(found.models);
        profiles_ = std::move(found.profiles);
        memory_ = found.memory;
        // Vision companion files are shown with their model, not as rows of their own, unless asked for.
        size_t hidden = 0;
        if (!companions) {
            const size_t before = listed_.size();
            listed_.erase(std::remove_if(listed_.begin(), listed_.end(), [](const LocalModel& model) { return model.role() == "projector"; }), listed_.end());
            hidden = before - listed_.size();
        }
        if (listed_.empty()) {
            term::line(paint(term::dim, "  No model files were found on this computer."));
            term::line(paint(term::dim, "  /models setup suggests one that fits and downloads it · /models search TEXT looks on Hugging Face."));
            return;
        }
        const std::string device = !memory_.usable() ? "no memory reading" : memory_.gpu ? short_device_name(memory_.device) : memory_.device;
        term::line("  " + paint(term::bold, "On this computer") + paint(term::dim, " · " + runtime_name(found.runtime) + " · " + device) +
                   (memory_.usable() ? paint(term::dim, " · ") + gib_text(memory_.free_gib()) + paint(term::dim, " of " + gib_text(memory_.total_gib()) + " GiB free") : ""));
        if (const auto notice = model_card::engine_notice(memory_, false)) term::line(notice_line(notice));
        term::line();
        const size_t shown = std::min<size_t>(listed_.size(), 40);
        size_t name_width = 26;
        for (size_t i = 0; i < shown; i++) name_width = std::max(name_width, std::min<size_t>(utf8_length(listed_[i].name) + 1, 40));
        term::line(paint(term::dim, "   #  " + term::pad("Model", name_width) + term::right_align("Size", 9) + "  " + term::pad("Reads images", 14) + "Fit"));
        for (size_t i = 0; i < shown; i++) term::line(model_row(i, name_width, false));
        const int after = (listed_.size() > shown ? 3 : 2) + (hidden > 0 ? 1 : 0);  // lines below the last row
        if (listed_.size() > shown) term::line(paint(term::dim, "      … and " + std::to_string(listed_.size() - shown) + " more files · /models library shows them all"));
        if (hidden > 0) term::line(paint(term::dim, "      " + std::to_string(hidden) + (hidden == 1 ? " companion file" : " companion files") + " shown with their model · /models all lists them too"));
        term::line();
        const bool choose = term::interactive && static_cast<int>(shown) + after + 2 < term::height();
        term::line(choose ? paint(term::dim, "  ↑↓ choose  ⏎ open  · or type ") + "/models start 1 64k" + paint(term::dim, " to skip the picker")
                          : paint(term::dim, "  Start one with ") + "/models start NUMBER [SIZE] [cpu]" + paint(term::dim, "; without a size it uses the best fit."));
        if (!choose) return;

        // Arrow keys move a highlighted row; Enter opens the picker for it; anything else returns to the prompt.
        size_t at = 0;
        while (at + 1 < shown && !listed_[at].startable()) at++;
        auto up_lines = [&](size_t row) { return static_cast<int>(shown - row) + after; };
        term::raw(true);
        term::rewrite_above(up_lines(at), model_row(at, name_width, true));
        bool open = false;
        while (!g_ending) {
            const int pressed = term::read_key();
            if (pressed == term::kNoKey) continue;
            if (pressed == term::kUp || pressed == term::kDown) {
                const size_t next = pressed == term::kUp ? (at == 0 ? 0 : at - 1) : std::min(shown - 1, at + 1);
                if (next == at) continue;
                term::rewrite_above(up_lines(at), model_row(at, name_width, false));
                at = next;
                term::rewrite_above(up_lines(at), model_row(at, name_width, true));
                continue;
            }
            if (pressed == term::kEnter) open = true;
            else if (pressed >= 32 && pressed < 127) pending_input_ = std::string(1, static_cast<char>(pressed));
            break;
        }
        term::rewrite_above(up_lines(at), model_row(at, name_width, false));
        term::raw(false);
        if (!open) return;
        const LocalModel model = listed_[at];
        if (!model.startable()) {
            term::line(paint(term::yellow, "  " + model.name + " cannot be started here: ") + model.verdict() + ".");
            return;
        }
        picker(model, false);
    }

    // ---- step 2: the picker ----

    std::vector<std::string> picker_lines(const LocalModel& model, const MemoryProfile& profile, const std::vector<int>& steps, size_t chosen, bool cpu, bool explain) {
        // On the processor the sizes are judged against system memory.
        const bool processor = cpu || !memory_.gpu;
        const MemoryReading where = processor ? memory_.processor() : memory_;
        const MemoryProfile needs = model_card::under(model, profile, {0, cpu, {}}, llama::find(), memory_);
        std::vector<std::string> lines = {"", "  " + paint(term::bold, model.name)};
        std::vector<std::string> facts;
        if (const std::string precision = precision_label(profile, fs::path(model.path).filename().string()); !precision.empty()) facts.push_back(precision);
        facts.push_back(model.transformers ? "Transformers" : "GGUF");
        if (!profile.architecture.empty()) facts.push_back(profile.architecture);
        facts.push_back("max " + context_label(profile.context_cap()));
        facts.push_back(gib(static_cast<double>(model.on_disk())) + " on disk");
        lines.push_back("  " + paint(term::dim, join(facts, " · ")));
        if (profile.squeezed_too_far()) lines.push_back("  " + paint(term::yellow, kSqueezedTooFar));
        lines.push_back("");
        std::string labels = "  " + paint(term::dim, term::pad("Context", 9)), memory = "  " + paint(term::dim, term::pad("GiB", 9)), fits = "  " + paint(term::dim, term::pad("Fit", 9));
        // A model can have many sizes: the columns on show are the ones around the chosen one.
        constexpr size_t kColumns = 6;
        const size_t first = steps.size() <= kColumns ? 0 : std::min(chosen > kColumns / 2 ? chosen - kColumns / 2 : 0, steps.size() - kColumns);
        for (size_t i = first; i < std::min(steps.size(), first + kColumns); i++) {
            const FitAssessment fit = assess(needs, where, steps[i]);
            std::string gib_cell = "—", mark = "?";
            if (where.usable() && fit.estimated) gib_cell = gib_text(fit.low_gib);
            else if (where.usable() && fit.weight_gib > 0) gib_cell = gib_text(fit.weight_gib) + "+";
            // The one judge of fit, so a size never reads tighter than a larger one.
            const sizes::Verdict verdict = sizes::judge(needs, where, steps[i], nullptr);
            if (verdict == sizes::Verdict::Fits) mark = "●";
            else if (verdict == sizes::Verdict::JustFits) mark = "◐";
            else if (verdict == sizes::Verdict::TooBig) mark = fit.lower_bound ? "✕" : "○";
            const std::string& tone = tone_style(verdict == sizes::Verdict::Fits ? Tone::Good : verdict == sizes::Verdict::JustFits ? Tone::Tight : verdict == sizes::Verdict::TooBig && fit.lower_bound ? Tone::Over : Tone::Muted);
            auto cell = [&](const std::string& text, const std::string& style) {
                if (i != chosen) return paint(style, term::right_align(text, 7) + " ");
                return term::styled ? paint(term::selected, term::right_align(text, 7) + " ") : term::right_align("[" + text + "]", 8);
            };
            labels += cell(context_label(steps[i]), "");
            memory += cell(gib_cell, tone);
            fits += cell(mark, tone);
        }
        lines.insert(lines.end(), {labels, memory, fits});
        const FitAssessment fit = assess(needs, where, steps.empty() ? kSmallestContext : steps[chosen]);
        if (!steps.empty()) {
            // What happened at this size before, else a real estimate for it, else that it is measured when started.
            const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path), store_.home());
            const std::string estimate = where.usable() && fit.estimated ? "about " + gib_range(fit) + " GiB estimated" : "";
            lines.push_back("  " + paint(term::dim, term::pad("Here", 9) + context_label(steps[chosen]) + " \u00b7 " + records::context_note(steps[chosen], record ? &*record : nullptr, estimate)));
        }
        lines.push_back("");
        const std::string place = processor ? "CPU" : "GPU";
        if (!where.usable()) {
            lines.push_back("  " + term::pad(place, 9) + paint(term::dim, "no memory reading yet · fit is checked when it starts"));
        } else {
            // 30 cells over all the memory: other apps, the model and its cache, the margin up to the high estimate, free, and the spare kept at the end.
            const double total = where.total_gib(), model_gib = fit.estimated ? fit.low_gib : fit.weight_gib, margin = fit.estimated ? fit.high_gib - fit.low_gib : 0;
            auto cells = [&](double gib_value) { return std::max(0, static_cast<int>(std::lround(gib_value / total * 30))); };
            const int other = std::min(30, cells(total - where.free_gib()));
            const int body = std::min(30 - other, cells(model_gib));
            const int extra = std::min(30 - other - body, cells(margin));
            auto repeat = [](const char* glyph, int count) { std::string out; for (int i = 0; i < count; i++) out += glyph; return out; };
            const std::string bar = paint(term::dim, repeat(term::styled ? "█" : "▓", other)) + paint(term::accent, repeat("█", body)) + paint(term::yellow, repeat("▒", extra)) +
                                    paint(term::dim, repeat("░", 30 - other - body - extra) + "│");
            const std::string verdict = to_lower(fit.label());
            const std::string numbers = fit.estimated ? " · " + gib_range(fit) + " of " + gib_text(where.free_gib()) + " GiB"
                                                      : " · weights " + gib_text(fit.weight_gib) + " GiB of " + gib_text(where.free_gib()) + " GiB free";
            lines.push_back("  " + term::pad(place, 9) + bar + "  " + paint(std::string(term::bold) + tone_style(tone_of(fit.fit)), verdict) + paint(term::dim, numbers));
            lines.push_back("  " + std::string(9, ' ') + paint(term::dim, "other apps  model + cache   margin  spare"));
        }
        lines.push_back("");
        lines.push_back("  " + paint(term::accent, "←→") + paint(term::dim, " context   ") + (memory_.gpu ? paint(term::accent, "g") + paint(term::dim, " GPU  ") + paint(term::accent, "c") + paint(term::dim, " CPU   ") : std::string()) +
                        paint(term::accent, "?") + paint(term::dim, " how this is estimated   ") + paint(term::accent, "⏎") + paint(term::dim, " start   ") + paint(term::accent, "esc") + paint(term::dim, " back"));
        if (explain) {
            lines.push_back("");
            std::string current;
            const size_t room = static_cast<size_t>(std::max(30, term::width() - 6));
            for (const std::string& word : split(fit_explanation(profile), ' ', false)) {
                if (!current.empty() && utf8_length(current) + 1 + utf8_length(word) > room) {
                    lines.push_back("  " + paint(term::dim, current));
                    current.clear();
                }
                current += (current.empty() ? "" : " ") + word;
            }
            if (!current.empty()) lines.push_back("  " + paint(term::dim, current));
        }
        return lines;
    }

    /// Chooses the context and GPU or CPU, redrawn in place, then starts. Without a terminal the suggestion is used.
    void picker(const LocalModel& model, bool cpu_asked, bool alongside = false) {
        const MemoryProfile profile = profile_of(model);
        read_memory_for(model, alongside);
        if (const auto notice = model.transformers ? std::nullopt : model_card::engine_notice(memory_, false)) term::line(notice_line(notice));
        // docs/design/run-fixes.md §3: the record, the estimate, else the largest size not yet seen failing.
        const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
        const std::string runtime = llama::find();
        const sizes::Under under = [&](const CachePlan& plan) { return model_card::under(model, profile, {0, false, plan}, runtime, memory_); };
        const sizes::BestFit suggestion = sizes::best_fit(under({}), memory_, record ? &*record : nullptr);
        // Mason places the size: wholly on the card when it fits, else as many layers as fit.
        const auto start_placed = [&](int context, bool cpu) {
            const sizes::Placement placed = sizes::place(context, sizes::Answer::SystemMemory, under, memory_, record ? &*record : nullptr, !model.transformers);
            start(model, context, cpu || placed.cpu, cpu ? CachePlan{} : placed.cache, alongside);
        };
        if (!term::interactive) {
            term::line(paint(term::dim, "  " + best_label(suggestion) + ": " + context_label(suggestion.context) + " · " + suggestion.why));
            start_placed(suggestion.context, cpu_asked);
            return;
        }
        std::vector<int> steps = ladder_steps(profile);
        if (std::find(steps.begin(), steps.end(), suggestion.context) == steps.end()) {
            steps.push_back(suggestion.context);
            std::sort(steps.begin(), steps.end());
        }
        const int wanted = suggestion.context;
        size_t chosen = 0;
        for (size_t i = 0; i < steps.size(); i++) {
            if (std::abs(steps[i] - wanted) < std::abs(steps[chosen] - wanted)) chosen = i;
        }
        bool cpu = cpu_asked || suggestion.processor, explain = false;
        int drawn = 0;
        term::raw(true);
        while (!g_ending) {
            term::draw(picker_lines(model, profile, steps, chosen, cpu, explain), drawn);
            int pressed = term::kNoKey;
            while (pressed == term::kNoKey && !g_ending) pressed = term::read_key();
            if (pressed == term::kLeft && chosen > 0) chosen--;
            else if (pressed == term::kRight && chosen + 1 < steps.size()) chosen++;
            else if (pressed == 'g' || pressed == 'G') cpu = false;
            else if (pressed == 'c' || pressed == 'C') cpu = true;
            else if (pressed == '?') explain = true;
            else if (pressed == term::kEnter) {
                term::raw(false);
                start_placed(steps.empty() ? suggestion.context : steps[chosen], cpu);
                return;
            } else if (pressed == term::kEscape || pressed == 3 || pressed == 'q') break;
        }
        term::raw(false);
    }

    // ---- step 4: a typed size that may not fit ----

    /// Asks before starting at a size that just fits or is too large on the GPU. Returns the context and device to use,
    /// or nothing to cancel.
    std::optional<std::pair<int, bool>> check_typed_size(const LocalModel& model, int context, bool cpu, CachePlan plan, bool alongside) {
        if (cpu) return std::make_pair(context, cpu);
        read_memory_for(model, alongside, context);
        // Asked for the graphics chip where the engine can use none: it runs on the processor, and the start says so.
        if (!memory_.gpu) return std::make_pair(context, cpu);
        const MemoryProfile profile = model_card::under(model, profile_of(model), {context, false, plan}, llama::find(), memory_);
        const FitAssessment fit = assess(profile, memory_, context);
        if (fit.fit != Fit::Tight && fit.fit != Fit::TooLarge) return std::make_pair(context, cpu);
        const std::string label = context_label(context);
        const std::string mark = fit.fit == Fit::Tight ? paint(term::yellow, "◐ Just fits at " + label) : paint(term::red, "✕ Too large at " + label);
        const std::string spare = gib_text(fit.free_gib) + " GiB free, " + gib_text(fit.spare_gib) + " kept spare";
        term::line("  " + mark + paint(term::dim, fit.estimated ? " · " + gib_range(fit) + " GiB needed, " + spare
                                                                : " · the weights alone are " + gib_text(fit.weight_gib) + " GiB, " + spare));
        const sizes::BestFit suggestion = sizes::best_fit(profile, memory_, nullptr);
        const bool smaller = suggestion.whole && !suggestion.processor && suggestion.context != context;
        if (!term::interactive) {
            term::line(paint(term::dim, "    Starting anyway, as asked. There is no terminal to ask."));
            return std::make_pair(context, cpu);
        }
        term::write("    " + paint(term::accent, "y") + " start anyway   " +
                    (smaller ? paint(term::accent, "s") + " use " + context_label(suggestion.context) + " instead   " : paint(term::accent, "c") + " use CPU   ") +
                    paint(term::accent, "n") + " cancel  " + paint(term::accent, "› "));
        typing::listen();
        const char pressed = typing::answer(smaller ? "yns" : "ync", [] { return g_ending != 0; });
        term::raw(false);
        if (pressed == 'y') { term::line("start anyway"); return std::make_pair(context, false); }
        if (pressed == 's') { term::line("use " + context_label(suggestion.context)); return std::make_pair(suggestion.context, false); }
        if (pressed == 'c') { term::line("use CPU"); return std::make_pair(context, true); }
        term::line("cancel");
        return std::nullopt;
    }

    /// The line above the prompt while this session's model runs.
    std::string running_footer() const {
        const ModelServer* server = loaded_.in_use();
        if (!server || !server->running()) return "";
        std::string facts = context_label(server->context) + " · " + (server->cpu_only ? "CPU" : "GPU") + (run_gib_ > 0 ? " · ~" + gib_text(run_gib_) + " GiB" : "");
        if (const size_t others = loaded_.all().size() - 1; others > 0) facts += " · " + std::to_string(others) + " more loaded";
        std::string host = server->endpoint.url;
        if (starts_with(host, "http://")) host = host.substr(7);
        if (!host.empty() && host.back() == '/') host.pop_back();
        return "  " + paint(term::green, "●") + " " + model_card::display_name(server->model) + "  " + paint(term::dim, facts) + "  " + paint(term::dim, host) + "  " + paint(term::dim, "/models stop");
    }

    LocalModel named_folder_;

    void start_named(const std::string& argument, bool setup = false) {
        std::vector<std::string> words = split(argument, ' ', false);
        bool cpu = false, explicit_device = false, preview = false, alongside = false;
        CachePlan plan;
        bool kv_given = false;
        for (auto it = words.begin(); it != words.end();) {
            if (*it == "--kv" && !kv_given) {
                it = words.erase(it);
                if (it == words.end()) throw Error("Missing KV format.");
                plan.kv = *it;
                kv_given = true;
                it = words.erase(it);
            } else if (*it == "--gpu-layers" && plan.layers == -1) {
                it = words.erase(it);
                if (it == words.end() || it->empty() || it->size() > 4 || it->find_first_not_of("0123456789") != std::string::npos)
                    throw Error("Choose a positive GPU layer count.");
                plan.layers = std::stoi(*it);
                it = words.erase(it);
            } else if (*it == "--dry-run" && !preview) {
                preview = true;
                it = words.erase(it);
            } else if (*it == "--alongside" && !alongside) {
                alongside = true;
                it = words.erase(it);
            } else if (*it == "--thinking") {
                throw Error("Thinking is chosen while you work: /thinking auto, off, low, medium or high.");
            } else if (starts_with(*it, "--")) throw Error("Unknown or repeated model option.");
            else ++it;
        }
        int context = 0;
        for (size_t i = words.size(); i-- > 1;) {
            const std::optional<int> tokens = parse_context_size(words[i]);  // 16384, 16k or 16K
            if (to_lower(words[i]) == "cpu" || to_lower(words[i]) == "gpu") { explicit_device = true; cpu = to_lower(words[i]) == "cpu"; words.erase(words.begin() + static_cast<std::ptrdiff_t>(i)); }
            else if (tokens) { context = *tokens; words.erase(words.begin() + static_cast<std::ptrdiff_t>(i)); }
        }
        const std::string wanted = join(words, " ");
        if (wanted.empty()) throw Error("Use /models start NUMBER or NAME. /models list shows them.");
        if (listed_.empty()) listed_ = look_for_models();
        const LocalModel* model = nullptr;
        const int number = std::atoi(wanted.c_str());
        if (number >= 1 && std::to_string(number) == wanted && static_cast<size_t>(number) <= listed_.size()) model = &listed_[static_cast<size_t>(number) - 1];
        else if (starts_with(wanted, "/") || starts_with(wanted, "~")) {
            named_folder_ = transformers::model_at(wanted);
            model = &named_folder_;
        } else {
            for (const LocalModel& candidate : listed_) {
                if (candidate.startable() && contains_ci(candidate.name, wanted)) { model = &candidate; break; }
            }
        }
        if (!model) throw Error("No model on this computer matches \"" + wanted + "\". /models list shows them.");
        if (!model->startable()) throw Error(model->name + " cannot be started here: " + model->verdict() + ".");
        const LocalModel chosen = *model;
        bool advanced = kv_given || plan.layers != -1;
        if (advanced && (cpu || chosen.transformers)) throw Error("Cache and layer settings require GPU compute and GGUF.");
        if (advanced) explicit_device = true;
        const auto& base = profile_of(chosen);
        // Any size up to what the model declares; more is refused ("NAME holds up to 1M.").
        if (context) {
            const sizes::CustomSize typed = sizes::custom_size(std::to_string(context), base, model_card::display_name(chosen));
            if (!typed.tokens) throw Error(typed.problem);
            context = *typed.tokens;
        }
        // No size and nothing to preview: the picker, or the best fit without a terminal.
        if (context == 0 && !(setup || preview || advanced)) { picker(chosen, cpu, alongside); return; }
        read_memory_for(chosen, alongside, context);
        if (const auto notice = chosen.transformers ? std::nullopt : model_card::engine_notice(memory_, false)) term::line(notice_line(notice));
        const auto prefs = Preferences::load();
        const auto saved = prefs.setups.find(chosen.path);
        const bool remembered = !context && saved != prefs.setups.end() && saved->second.context > 0 && saved->second.context <= base.context_cap();
        // Placed by hand: --kv, --gpu-layers, cpu or gpu typed now, or kept from a setup that was.
        bool by_hand = explicit_device;
        if (remembered) {
            context = saved->second.context;
            if (!explicit_device && saved->second.by_hand) {
                cpu = saved->second.cpu || !memory_.gpu;
                if (!cpu) plan = saved->second.cache;
                by_hand = true;
            }
        }
        const std::string runtime = llama::find();
        const sizes::Under under = [&](const CachePlan& cache) { return model_card::under(chosen, base, {0, false, cache}, runtime, memory_); };
        const auto record = records::find(abilities::key_of_file(chosen.path));
        const sizes::BestFit best = sizes::best_fit(under({}), memory_, record ? &*record : nullptr);
        if (!context) context = best.context;
        // Mason places the size unless it was placed by hand: wholly on the card when it fits, else as many layers as fit.
        const sizes::Answer answer = remembered ? model_card::answer_of({context, saved->second.cpu, saved->second.cache}) : sizes::Answer::SystemMemory;
        const sizes::Placement placed = sizes::place(context, answer, under, memory_, record ? &*record : nullptr, !chosen.transformers);
        if (!by_hand) {
            cpu = placed.cpu;
            plan = placed.cache;
        }
        const std::string size = context_label(context);
        const bool too_big = memory_.gpu && !placed.whole && !placed.unread;
        std::vector<std::string> choices;
        if (placed.too_big) {
            choices.push_back("  " + size + " is too big for this computer's memory.");
        } else if (too_big) {
            choices.push_back("  " + size + " is " + gib_text(placed.over_gib) + " GB too big for " + (memory_.shared ? "your " + short_device_name(memory_.device) : "this card") + ".");
            if (!placed.no_room) {
                const std::string part = "    " + std::string(memory_.shared ? "Run " : "Put ") + gib_text(placed.split_gib) + (memory_.shared ? " GB on the processor" : " GB in system memory");
                // Mason does that by itself; whole layers can also be asked for.
                choices.push_back(!placed.part ? "    Run it on the processor: cpu" : placed.part->layers > 0 ? part + ": --gpu-layers " + std::to_string(placed.part->layers) : part);
            }
            if (!placed.pack_kv.empty()) choices.push_back("    Pack the conversation tighter: --kv " + placed.pack_kv);
        } else if (placed.just) {
            choices.push_back("  " + size + " just fits.");
        }
        if (setup || preview || advanced) {
            // Without a graphics chip the engine can use, it runs on the processor whatever was asked.
            const bool processor = cpu || !memory_.gpu;
            const MemoryProfile profile = model_card::under(chosen, base, {0, cpu, plan}, runtime, memory_);
            term::line("  " + chosen.name + "  " + std::to_string(context) + " tokens  " + (processor ? "CPU" : "GPU"));
            if (!cpu && !chosen.transformers) term::line("  " + plan_detail(plan, base));
            if (!cpu && !profile.evidence(context).empty()) term::line("  " + profile.evidence(context));
            const auto fit = assess(profile, processor ? memory_.processor() : memory_, context);
            if (!processor && fit.fit == Fit::Tight) term::line("  Possible with limited headroom.");
            // What part of it takes says nothing about a size the computer can't hold.
            if (!placed.too_big) term::line("  " + fit.label() + "  " + fit_detail(fit, profile, processor));
            term::line("  " + best_label(best) + ": " + context_label(best.context) + " · " + best.why);
            for (const std::string& line : choices) term::line(line);
            if (preview || (setup && !term::interactive)) return;
            if (setup && !confirm(loaded_.in_use() && !alongside ? "Stop the running model and load this setup?" : "Load this setup?")) return;
        } else if (!by_hand && !choices.empty()) {
            // A size that is too big is placed, and says how.
            term::line(paint(term::dim, choices[0]));
            if (placed.too_big || placed.just) {
            } else if (placed.packed) {
                term::line(paint(term::dim, "  Pack the conversation tighter."));
            } else if (choices.size() > 1) {
                term::line(paint(term::dim, "  " + trim(choices[1].substr(0, choices[1].find(':'))) + "." + (placed.pack_kv.empty() ? "" : " Or pack the conversation tighter with --kv " + placed.pack_kv + ".")));
            }
        }
        // A size placed by hand that may not fit asks first.
        const auto settled = by_hand ? check_typed_size(chosen, context, cpu, plan, alongside) : std::make_optional(std::make_pair(context, cpu));
        if (settled && start(chosen, settled->first, settled->second, plan, alongside) && setup) {
            if (const ModelServer* server = loaded_.find(chosen.path)) {
                auto prefs = Preferences::to_change();
                prefs.setups[chosen.path] = {server->context, server->cpu_only, server->cache, by_hand};
                prefs.save(true);
            }
        }
    }

    /// The start steps on one line: done ones ticked, the current one spinning (or crossed when it failed).
    static std::string stage_line(int current, bool done, bool failed, int frame, long seconds) {
        std::string painted = "  ", plain = "  ";
        for (int i = 0; i < 4; i++) {
            const std::string name = kStartStages[i];
            std::string piece;
            std::string style = term::dim;
            if (done || i < current) { piece = "✓ " + name; style = term::green; }
            else if (i == current) { piece = (failed ? "✗ " : std::string(kSpinner[frame % 10]) + " ") + name; style = failed ? term::red : term::accent; }
            else piece = "· " + name;
            painted += (i ? "   " : "") + paint(style, piece);
            plain += (i ? "   " : "") + piece;
        }
        if (done || failed) return painted;
        char clock[32];
        std::snprintf(clock, sizeof clock, "%ld:%02ld", seconds / 60, seconds % 60);
        const size_t length = utf8_length(plain);
        return painted + std::string(length < 58 ? 58 - length : 2, ' ') + paint(term::dim, std::string(clock) + " · esc cancels");
    }

    /// Starts a model in place of the one in use, or beside it, showing each start step in place. Without a context the
    /// settings Mason remembers for it are used.
    bool start(const LocalModel& chosen, int context = 0, bool cpu_only = false, CachePlan plan = {}, bool alongside = false) {
        const LocalModel model = chosen;  // the list, or the server it came from, may change while this runs
        // Transformers weights run through Python, not llama.cpp.
        std::string runtime = model.transformers ? "python" : llama::find();
        if (runtime.empty()) {
            term::line(paint(term::yellow, "  llama.cpp is not installed yet; it runs GGUF models."));
            runtime = install_runtime(false);
        }
        if (runtime.empty()) return false;
        // The one it replaces is stopped first, so both never hold memory at once.
        const bool connected = endpoint && !loaded_.find(*endpoint);
        loaded_.make_room(model.path, alongside);
        if (!connected && endpoint && !loaded_.find(*endpoint)) {
            endpoint.reset();
            endpoint_name.clear();
        }
        // When it doesn't start, a model that is still loaded is used.
        struct Back {
            Cli& cli;
            ~Back() {
                try {
                    if (!cli.endpoint && cli.loaded_.in_use()) cli.use_loaded();
                } catch (const std::exception&) {
                }
            }
        } back{*this};
        const MemoryProfile profile = profile_of(model);
        if (context <= 0) {
            memory_ = read_memory();
            memory_ = room_of({memory_, {}, {}}, model).memory;
            const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
            const model_card::Settings settings = model_card::remembered(model, [&](const CachePlan& cache) { return model_card::under(model, profile, {0, false, cache}, runtime, memory_); }, memory_, Preferences::load(), record ? &*record : nullptr);
            context = settings.context;
            if (!cpu_only) {
                cpu_only = settings.cpu;
                plan = settings.cache;
            }
        }
        term::line("  " + paint(term::bold, "Starting " + model.name) + paint(term::dim, " · " + context_label(context) + " · " + (cpu_only || !recent_memory(std::chrono::seconds(15)).gpu ? "CPU" : "GPU")));
        const CancelToken cancel = make_cancel();
        std::atomic<int> stage{0};
        std::future<std::unique_ptr<ModelServer>> pending = std::async(std::launch::async, [&] {
            return ModelServer::start(model, runtime, context, cpu_only, nullptr, cancel, [&](int step) { stage = step; }, plan);
        });
        g_running_cancel = cancel.get();
        const bool live = term::interactive;
        if (live) term::raw(true);
        const auto began = std::chrono::steady_clock::now();
        int frame = 0;
        while (pending.wait_for(std::chrono::milliseconds(live ? 0 : 100)) != std::future_status::ready) {
            if (!live) continue;
            const int pressed = term::read_key();
            if (pressed == 3 || pressed == term::kEscape) cancel->store(true);
            const long seconds = std::chrono::duration_cast<std::chrono::seconds>(std::chrono::steady_clock::now() - began).count();
            term::overwrite(stage_line(stage, false, false, frame++, seconds));
        }
        g_running_cancel = nullptr;
        auto finish = [&](const std::string& text) {
            if (live) { term::overwrite(text); term::raw(false); term::line(); }
            else term::line(text);
        };
        std::shared_ptr<ModelServer> server;
        try {
            server = pending.get();
        } catch (const Cancelled&) {
            finish(stage_line(stage, false, true, 0, 0));
            throw;
        } catch (const RuntimeTooOld& error) {
            finish(stage_line(stage, false, true, 0, 0));
            // This llama.cpp can't run the model's architecture: the build Mason manages can be updated first.
            if (llama::managed(runtime)) {
                term::line(paint(term::yellow, "  Needs a newer llama.cpp · you have b" + std::to_string(llama::build_of(runtime))) + paint(term::dim, std::string("  (") + error.what() + ")"));
                if (!confirm("Update llama.cpp and load " + model.name + "?")) return false;
                llama::save_lack(data_home(), runtime, model.path);
                if (install_runtime(true).empty()) return false;
                return start(model, context, cpu_only, plan, alongside);
            }
            term::line(paint(term::yellow, "  Needs a newer llama.cpp than the one at " + fs::path(runtime).parent_path().string()) +
                       paint(term::dim, "  https://github.com/ggml-org/llama.cpp/releases/latest"));
            return false;
        } catch (const Error& error) {
            finish(stage_line(stage, false, true, 0, 0));
            term::line(paint(term::red, "  ✗ Couldn't load " + model.name + ": ") + error.what());
            return false;
        }
        finish(stage_line(4, true, false, 0, 0));
        loaded_.add(server, alongside);
        const std::string name = model_card::display_name(model);
        std::string host = server->endpoint.url;
        if (starts_with(host, "http://")) host = host.substr(7);
        if (!host.empty() && host.back() == '/') host.pop_back();
        if (alongside && (connected || loaded_.in_use() != server.get())) {
            if (connected) loaded_.use_none();
            term::line("  " + paint(term::green, "✓ Loaded") + paint(term::dim, " · " + host + " · ") + name + " waits beside " + endpoint_name + paint(term::dim, "  ·  /model " + name + " uses it"));
        } else {
            use(server->endpoint, name);
            const MemoryReading where = devices::on(read_memory(), server->devices);
            const FitAssessment fit = assess(model_card::under(model, profile, {server->context, server->cpu_only, server->cache}, runtime, where), server->cpu_only ? where.processor() : where, server->context);
            run_gib_ = fit.estimated ? fit.high_gib : 0;
            Preferences preferences = Preferences::load();
            preferences.last_model_path = model.path;
            preferences.last_context = server->context;
            preferences.last_cpu = server->cpu_only;
            preferences.last_cache = server->cache;
            preferences.save();
            term::line("  " + paint(term::green, "✓ Ready") + paint(term::dim, " · " + host + " · ") + name + " is in use" + paint(term::dim, "  ·  stops when you leave mason"));
        }
        // Started at a smaller size than asked (docs/design/run-fixes.md §3).
        if (!server->note.empty()) term::line(paint(term::yellow, "  " + server->note));
        if (!server->reader_note.empty()) {
            term::line(paint(term::yellow, "  " + server->reader_note));
            const auto newer = llama::update_for(runtime, busy<llama::CheckState>("Looking for a newer llama.cpp", [](const auto&, const CancelToken& stop) { return llama::check(data_home(), false, std::time(nullptr), nullptr, stop); }));
            term::line(paint(term::dim, newer ? "  llama.cpp " + newer->tag + " is out (you have b" + std::to_string(llama::build_of(runtime)) + ") · /models runtime"
                                        : llama::managed(runtime) ? "  Mason looks for a newer llama.cpp every day." : "  https://github.com/ggml-org/llama.cpp/releases"));
        }
        return true;
    }

    /// /update install: downloads the release file for this kind of install, checks it, and installs it.
    void install_update() {
        const fs::path home = store_.home();
        if (const std::string unread = updates::problem(home); !unread.empty()) throw Error(unread);
        std::string problem;
        term::line(paint(term::dim, "  Asking GitHub for the latest release…"));
        const updates::State state = updates::check(home, true, std::time(nullptr), nullptr, &problem);
        if (!problem.empty()) throw Error("Mason could not reach GitHub: " + problem);
        if (updates::notice(state, false).empty()) { term::line("  Mason " + updates::current() + " is the latest release."); return; }
        const fs::path program = updates::self();
        const updates::Kind kind = updates::install_kind(program);
        if (kind == updates::Kind::None) {
            term::line("  This copy of Mason was not installed from a release, so it can't replace itself.");
            term::line(paint(term::dim, "  Download Mason " + state.latest + " from " + state.url));
            return;
        }
        const std::optional<updates::Asset> asset = updates::asset_for(state, kind);
        if (!asset) throw Error("Mason " + state.latest + " has no " + updates::asset_name(kind, state.latest) + " to download.");
        term::line("  Mason " + state.latest + " · " + asset->name + " · " + byte_text(asset->size));
        term::line(paint(term::dim, "  From Mason's release on GitHub, checked against the published file before it installs" + std::string(kind == updates::Kind::Deb ? "; apt-get installs it with your administrator password" : ", installed under " + updates::prefix_of(program).string())));
        if (!confirm("Download and install it?")) return;
        fs::path file = updates::downloaded(state, kind, home);
        if (file.empty()) {
            file = busy<fs::path>("Downloading " + asset->name, [&](const auto& progress, const CancelToken& cancel) {
                return updates::download(state, *asset, home, [&](int64_t done, int64_t total) {
                    progress("Downloading " + std::to_string(done / 1'000'000) + " of " + std::to_string(std::max<int64_t>(1, (total + 999'999) / 1'000'000)) + " MB");
                }, cancel);
            });
        }
        term::line(paint(term::green, "  ✓ ") + "Verified " + asset->name);
        const std::string said = updates::install(file, kind, program);
        term::line(paint(term::green, "  ✓ ") + said + paint(term::dim, "  Start mason again to use " + state.latest + "."));
    }

    std::string install_runtime(bool force) {
        if (!force) {
            if (const std::string existing = llama::find(); !existing.empty()) return existing;
        }
        // A build that can't use the graphics chip here makes way for one that can.
        const bool vulkan = busy<bool>("Looking for a graphics chip", [](const auto&, const CancelToken&) { return recent_memory(std::chrono::seconds(60)).engine == MemoryReading::Engine::NoBackend; });
        const int beyond = llama::beyond(data_home(), llama::find());
        const llama::Release release = busy<llama::Release>("Finding the current llama.cpp release", [vulkan, beyond](const auto&, const CancelToken& cancel) { return llama::latest(cancel, vulkan, beyond); });
        if (!vulkan) llama::require_newer(release, beyond);
        term::line("  llama.cpp " + release.tag + " · " + release.asset + " · " + byte_text(release.size));
        term::line(paint(term::dim, "  From the official ggml-org release on GitHub" + std::string(release.sha256.empty() ? "" : ", checked against the published file") + ", installed under " + llama::managed_folder().string()));
        if (!confirm("Download and install it?")) return "";
        const std::string installed = busy<std::string>("Installing llama.cpp", [&](const auto& progress, const CancelToken& cancel) { return llama::install(release, progress, cancel); });
        if (Preferences preferences = Preferences::load(); vulkan && !installed.empty() && !preferences.runtime.empty()) {
            preferences.runtime.clear();
            preferences.save();
        }
        devices::forget(true);
        forget_memory_reading();
        return installed;
    }

    void search(const std::string& query) {
        if (query.empty()) throw Error("Use /models search TEXT, for example /models search qwen coder.");
        const auto results = busy<std::vector<HubModel>>("Searching Hugging Face", [&](const auto&, const CancelToken& cancel) { return hub_search(query, cancel); });
        found_.assign(results.begin(), results.begin() + static_cast<std::ptrdiff_t>(std::min<size_t>(results.size(), 20)));
        if (found_.empty()) { term::line(paint(term::dim, "  Nothing on Hugging Face matches \"" + query + "\".")); return; }
        term::line();
        if (listed_.empty()) listed_ = look_for_models();
        const std::time_t now = std::time(nullptr);
        for (size_t i = 0; i < found_.size(); i++) {
            const std::string when = models_view::date_text(found_[i].modified, now);
            term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + paint(term::bold, term::clip(found_[i].id, 60)) +
                       paint(term::dim, "  ↓ " + models_view::downloads_text(found_[i].downloads) + (when.empty() ? "" : " · " + when) + (found_[i].gated ? " · access terms" : "")));
            // What the Hugging Face entry declares, before anything is downloaded: the same facts as Discover.
            int here = 0;
            for (const LocalModel& model : listed_) here += model.repository() == found_[i].id && model.role() != "projector" ? 1 : 0;
            std::vector<std::string> facts;
            for (const models_view::Fact& fact : models_view::result_facts(found_[i], here)) facts.push_back(fact.plain ? fact.text : paint(tone_style(fact.tone), fact.text));
            term::line("      " + join(facts, paint(term::dim, " · ")));
            term::line(paint(term::dim, "      " + found_[i].verdict()));
        }
        if (results.size() > found_.size()) term::line(paint(term::dim, "      … " + std::to_string(results.size() - found_.size()) + " more results. Narrow the search to see them."));
        term::line(paint(term::dim, "  See the builds of one with /models download NUMBER."));
    }

    void download(const std::string& argument) {
        const size_t space = argument.find(' ');
        const std::string first = argument.substr(0, space), second = space == std::string::npos ? "" : trim(argument.substr(space + 1));
        if (first.empty()) throw Error("Use /models download NUMBER (from a search) or OWNER/NAME, then choose a build.");
        const int number = std::atoi(first.c_str());
        const std::string id = number >= 1 && std::to_string(number) == first && static_cast<size_t>(number) <= found_.size() ? found_[static_cast<size_t>(number) - 1].id : first;
        const HubRepository repository = busy<HubRepository>("Reading " + id, [&](const auto&, const CancelToken& cancel) { return hub_inspect(id, cancel); });
        const std::vector<HubBuild>& choices = repository.builds;
        if (choices.empty()) { term::line(paint(term::yellow, "  " + id + " has no GGUF builds to download.")); return; }
        if (second.empty()) {
            const auto machine = models_view::read_machine();
            const auto best = models_view::best_fit(repository, machine);
            const auto cap = abilities::parse_hub(repository.entry).context_train;
            const auto projector = repository.reads_images() ? repository.projector() : std::nullopt;
            // The header of the suggested build rates every build: the context costs the same for all of them.
            const HubBuild* sampled = nullptr;
            for (const HubBuild& build : choices) {
                if (!build.is_projector() && !models_view::draft_head(build) && (best ? build.file == *best : !sampled)) sampled = &build;
            }
            std::optional<hub::Header> header;
            if (sampled) {
                try {
                    header = busy<hub::Header>("Reading the file on Hugging Face", [&](const auto&, const CancelToken& cancel) { return hub::read(repository, *sampled, cancel); });
                } catch (const Cancelled&) {
                    throw;
                } catch (const std::exception&) {
                    term::line(paint(term::dim, "  Mason couldn't read the file on Hugging Face. It checks the model after the download."));
                }
            }
            const MemoryReading free = recent_memory(std::chrono::seconds(30));
            term::line();
            term::line("  " + paint(term::bold, repository.id) + paint(term::dim, "  license " + (repository.license.empty() ? "not stated" : repository.license) + (repository.gated ? " · access terms apply" : "") +
                       " · " + models_view::gb_text(models_view::usable_bytes(machine)) + " available for a model"));
            if (header || !repository.entry.is_null()) {
                for (const std::string& line : abilities::chip_lines(header ? header->declared : abilities::parse_hub(repository.entry))) term::line("  " + paint(term::dim, line));
            }
            for (size_t i = 0; i < choices.size() && i < 40; i++) {
                const HubBuild& build = choices[i];
                const auto estimate = models_view::file_fit(build, machine, cap, projector ? projector->bytes : 0);
                std::string fit = build.is_projector() ? paint(term::dim, "vision companion file") : models_view::draft_head(build) ? paint(term::dim, "helps another model") : estimate.text;
                if (header && !build.is_projector() && !models_view::draft_head(build)) {
                    const model_card::Fits rated = hub::fits(*header, repository, build, projector, free);
                    fit = paint(tone_style(rated.tone), rated.text);
                }
                const std::string shown = build.parts.empty() ? build.file : build.file + " (" + std::to_string(build.parts.size()) + " parts)";
                term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + term::pad(term::clip(shown, 46), 46) + " " + paint(term::dim, term::pad(byte_text(build.bytes), 12)) + " " + fit +
                           (best && *best == build.file ? paint(term::accent, "  ← suggested") : ""));
            }
            term::line(paint(term::dim, "  Download one with /models download " + repository.id + " NUMBER."));
            return;
        }
        const HubBuild* build = nullptr;
        const int pick = std::atoi(second.c_str());
        if (pick >= 1 && std::to_string(pick) == second && static_cast<size_t>(pick) <= choices.size()) build = &choices[static_cast<size_t>(pick) - 1];
        else {
            // Part of a name means the model itself before a file that only helps another one.
            for (const bool helper : {false, true}) {
                for (const HubBuild& candidate : choices) {
                    if (!build && models_view::draft_head(candidate) == helper && contains_ci(candidate.file, second)) build = &candidate;
                }
            }
        }
        if (!build) throw Error("No build of " + id + " matches \"" + second + "\".");
        fetch(*build, repository);
    }

    /// Downloads one build after confirmation, then offers to start it.
    bool fetch(const HubBuild& build, const HubRepository& repository) {
        term::line("  " + paint(term::bold, repository.id) + " · " + build.file + " · " + byte_text(build.bytes) + " · license " + (repository.license.empty() ? "not stated" : repository.license));
        term::line(paint(term::dim, "  From huggingface.co, checked against the published file, saved under " + download_folder().string()));
        if (repository.gated) term::line(paint(term::yellow, "  This repository has access terms. If the download is refused, accept them at https://huggingface.co/" + repository.id + " and download the file there."));
        // A repository whose card says image-text-to-text: its projector comes along, so the model reads pictures
        // (docs/design/run-fixes.md §4).
        std::optional<HubBuild> companion;
        if (repository.reads_images() && !build.is_projector()) companion = repository.projector();
        if (companion) term::line(paint(term::dim, "  With its picture reader, " + companion->file + " · " + byte_text(companion->bytes) + ", so it can look at pages and pictures"));
        if (!confirm("Download it?")) return false;
        return run_download(downloads::prepare(repository, build, companion));
    }

    /// Runs or resumes a download in this terminal. Esc pauses it and keeps what it has; /models resume continues it.
    /// `offer` asks to start it afterwards.
    bool run_download(const UnfinishedDownload& download, bool offer = true) {
        fs::path file;
        try {
            file = busy<fs::path>("Downloading " + download.name, [&](const auto& progress, const CancelToken& cancel) {
                auto last = std::chrono::steady_clock::now() - std::chrono::seconds(1);
                // While nothing arrives the line says only why, so it isn't cut off.
                bool waiting = false;
                return downloads::run(download, [&](int64_t done, int64_t total) {
                    const auto now = std::chrono::steady_clock::now();
                    if (waiting || now - last < std::chrono::milliseconds(250)) return;
                    last = now;
                    progress("Downloading " + download.name + " · " + std::to_string(total > 0 ? done * 100 / total : 0) + "% · " + byte_text(done) + " of " + byte_text(total));
                }, cancel, store_.home(), downloads::Source(), [&](const std::string& note) {
                    waiting = !note.empty();
                    if (waiting) progress(note);
                });
            }, "Esc to pause");
        } catch (const DownloadPaused& paused) {
            term::line(paint(term::yellow, std::string("  ⏸ ") + paused.what()) + paint(term::dim, "  /models resume continues it · /models cancel deletes it"));
            return false;
        } catch (const Cancelled&) {
            term::line(paint(term::dim, "  Cancelled " + download.name + " and deleted its partial file."));
            return false;
        } catch (const Error& error) {
            // One that stopped by itself stays on the list.
            const auto left = downloads::find(download.key(), store_.home());
            if (!left || left->problem.empty()) throw;
            throw Error(std::string(error.what()) + " /models resume tries again.");
        }
        term::line(paint(term::green, download.update() ? "  ✓ Updated and verified" : "  ✓ Downloaded and verified") + paint(term::dim, "  " + file.string()));
        if (std::any_of(download.files.begin(), download.files.end(), [&](const HubBuild& part) { return part.is_projector() && !download.kept.count(part.file); })) term::line(paint(term::green, "  ✓ Picture reader downloaded"));
        listed_.clear();
        profiles_.erase(file.string());
        const LocalModel model{file.stem().string(), file.string(), download.files.front().bytes, "Mason downloads"};
        if (download.update() && loaded_.find(model.path)) {
            term::line(paint(term::dim, std::string("  ") + ModelUpdate::kNextTime));
            return true;
        }
        if (!offer || !model.startable() || !confirm("Start it now?")) return true;
        return start(model);
    }

    /// The downloads that haven't finished (`/models pause` with none running).
    void list_downloads() {
        downloads::prune(store_.home());
        const std::vector<UnfinishedDownload> all = downloads::unfinished(store_.home());
        if (all.empty()) { term::line(paint(term::dim, "  No download is paused or running.")); return; }
        term::line();
        for (const UnfinishedDownload& item : all) {
            const int64_t done = item.done(), total = item.total();
            term::line("  " + paint(term::bold, term::clip(item.name, 48)) + "  " + paint(term::dim, models_view::gb_number(static_cast<double>(done)) + " of " + models_view::gb_text(static_cast<double>(total)) + " · " +
                       std::to_string(total > 0 ? done * 100 / total : 0) + "% · ") + (item.running() ? paint(term::accent, "Downloading") : !item.problem.empty() ? paint(term::red, "Needs attention") + paint(term::dim, " · " + term::clip(item.problem, 60)) : paint(term::yellow, "Paused")));
        }
        term::line(paint(term::dim, "  /models resume [NAME] continues one · /models cancel [NAME] deletes one"));
    }

    /// The unfinished download a command names, or the only one when none is named.
    std::optional<UnfinishedDownload> named_download(const std::string& name) {
        const std::vector<UnfinishedDownload> all = downloads::unfinished(store_.home());
        if (all.empty()) { term::line(paint(term::dim, "  No download is paused or running.")); return std::nullopt; }
        if (name.empty() && all.size() > 1 && !std::all_of(all.begin(), all.end(), [&](const UnfinishedDownload& item) { return item.key() == all.front().key(); })) {
            term::line(paint(term::yellow, "  More than one download hasn't finished. Name one:"));
            list_downloads();
            return std::nullopt;
        }
        if (auto found = downloads::find(name, store_.home())) return found;
        term::line(paint(term::yellow, "  No unfinished download matches \"" + name + "\".") + paint(term::dim, " /models pause lists them."));
        return std::nullopt;
    }

    /// `/models pause [NAME]`: lists the paused downloads; one running in the app or another terminal stops and keeps
    /// what it has. (Esc pauses the one running here.)
    void pause_download(const std::string& name) {
        const std::vector<UnfinishedDownload> all = downloads::unfinished(store_.home());
        const bool any_running = std::any_of(all.begin(), all.end(), [](const UnfinishedDownload& item) { return item.running(); });
        if (name.empty() && !any_running) { list_downloads(); return; }
        const std::optional<UnfinishedDownload> found = named_download(name);
        if (!found) return;
        if (!found->running()) { term::line(paint(term::dim, "  " + found->name + " is already paused. /models resume continues it.")); return; }
        downloads::request_stop(found->key(), "pause", store_.home());
        term::line(paint(term::dim, "  Pausing " + found->name + ". It keeps the " + byte_text(found->done()) + " it has; /models resume continues it."));
    }

    /// `/models resume [NAME]`: continues a paused download here, from where it stopped.
    void resume_download(const std::string& name) {
        const std::optional<UnfinishedDownload> found = named_download(name);
        if (!found) return;
        if (found->running()) { term::line(paint(term::dim, "  " + found->name + " is downloading in another window.")); return; }
        run_download(*found);
    }

    /// `/models cancel [NAME]`: stops a download and deletes its partial file.
    void cancel_download(const std::string& name) {
        const std::optional<UnfinishedDownload> found = named_download(name);
        if (!found) return;
        const bool running = found->running();
        downloads::request_stop(found->key(), "cancel", store_.home());
        term::line(paint(term::dim, running ? "  Cancelling " + found->name + "; its partial file is deleted when it stops." : "  Cancelled " + found->name + " and deleted its partial file."));
    }

    void setup() {
        using namespace models_view;
        const auto candidates = busy<std::vector<Candidate>>("Finding models for this PC", [this](const auto& progress, const CancelToken& cancel) {
            return load_candidates(progress, cancel, false, store_.home());
        });
        const auto machine = read_machine();
        const auto picks = choose_picks(candidates, machine, {}, {}, {}, "");
        term::line("  " + paint(term::dim, gb_text(usable_bytes(machine)) + " available for a model"));
        if (picks.empty()) { term::line(paint(term::yellow, "  No fitting model found. Try /models search.")); return; }
        for (size_t i = 0; i < picks.size(); i++) {
            const auto& pick = picks[i];
            term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + paint(term::bold, pick.repository.id) + " · " + pick.quant + " · " + gb_text(pick.download));
            term::line(paint(term::dim, "      " + pick.fit + " · " + pick.checklist.front().second));
        }
        term::line(paint(term::dim, picks_note()));
        if (!term::interactive) return;
        term::write("  Download which? Type a number, or press Enter to skip: ");
        const int number = std::atoi(answer_line().c_str());
        if (number < 1 || static_cast<size_t>(number) > picks.size()) return;
        fetch(picks[static_cast<size_t>(number) - 1].build, picks[static_cast<size_t>(number) - 1].repository);
    }

    /// Runs when nothing is answering at startup: restart the model used last, else offer the coding models here, else offer a download.
    void first_run() {
        if (!term::interactive) {
            term::line(paint(term::yellow, "  No model is running.") + paint(term::dim, " /models list shows the models on this computer; /models setup finds one to download; /discover shows what is new and fits."));
            return;
        }
        try {
            const Preferences preferences = Preferences::load();
            std::error_code failure;
            if (!preferences.last_model_path.empty() && fs::exists(preferences.last_model_path, failure) && !llama::find().empty()) {
                const fs::path file = preferences.last_model_path;
                const LocalModel model{file.stem().string(), file.string(), static_cast<int64_t>(fs::file_size(fs::canonical(file, failure), failure)), "Last used"};
                term::line(paint(term::dim, "  Nothing is answering yet, so Mason is starting the model you used last."));
                // Placed again for the engine and memory here, not where it once ran.
                const model_card::Settings last = busy<model_card::Settings>("Reading model sizes and memory", [&](const auto&, const CancelToken&) {
                    return model_card::placed_again(model, llama::find(), {preferences.last_context, preferences.last_cpu, preferences.last_cache});
                });
                if (start(model, last.context, last.cpu, last.cache)) return;
            }
            listed_ = busy<std::vector<LocalModel>>("Looking for models on this computer", [](const auto&, const CancelToken&) { return look_for_models(); });
            std::vector<LocalModel> choices;
            for (const LocalModel& model : listed_) {
                if (model.startable() && choices.size() < 12) choices.push_back(model);
            }
            term::line();
            if (choices.empty()) {
                term::line("  Nothing is answering and no model was found on this computer.");
                if (confirm("Find one that fits this computer and download it?")) setup();
                else term::line(paint(term::dim, "  Later: /models setup, /models search TEXT, or start your own server and type /model."));
                return;
            }
            term::line("  Nothing is answering yet. Models on this computer:");
            for (size_t i = 0; i < choices.size(); i++) {
                term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + paint(term::bold, term::clip(choices[i].name, 60)) + paint(term::dim, "  " + byte_text(choices[i].on_disk())));
            }
            term::write("  Start which? Type a number, or press Enter to skip: ");
            const int number = std::atoi(answer_line().c_str());
            if (number >= 1 && static_cast<size_t>(number) <= choices.size()) start(choices[static_cast<size_t>(number) - 1]);
            else term::line(paint(term::dim, "  Later: /models list shows them · /models setup suggests a download · /model switches to a running server."));
        } catch (const Cancelled&) {
            term::line(paint(term::yellow, "  Cancelled.") + paint(term::dim, " /models continues when you are ready."));
        } catch (const std::exception& error) {
            term::line(paint(term::red, std::string("  ✗ ") + error.what()));
        }
    }
};

/// What a chat reports while it answers, handed from its thread to the terminal loop.
struct ChatFeed {
    std::mutex lock;
    std::condition_variable answered;
    /// What the model and the tools did, in order, for the terminal loop to print.
    std::vector<AgentEvent> events;
    const ApprovalRequest* asking = nullptr;
    std::optional<ChatAnswer> answer;
    bool done = false;

    ChatAnswer ask(const ApprovalRequest& request) {
        std::unique_lock<std::mutex> guard(lock);
        asking = &request;
        answer.reset();
        answered.wait(guard, [&] { return answer.has_value(); });
        asking = nullptr;
        return *answer;
    }
};

/// mason chat: the app's Chat in the terminal, with the same saved conversations. Not tied to a project: it never
/// reads files or runs commands. It may read the web, read skills and call MCP servers, each asking first.
class ChatCli {
public:
    explicit ChatCli(ChatStore& store) : store_(store) {}
    std::optional<ModelEndpoint> endpoint;
    std::string endpoint_name;
    bool pinned = false;

    void loop(bool resume) {
        bool needs_choice = false;
        if (!endpoint) {
            auto found = discover_running_model();
            endpoint = found.endpoint;
            endpoint_name = found.name;
            needs_choice = found.multiple;
            if (needs_choice) term::line(paint(term::yellow, choose_running));
        }
        // A chat of its own: one in the list that has no message yet may be open in another Mason.
        if (resume) conversation_ = store_.latest().value_or(ChatConversation());
        term::line();
        term::line("  " + paint(std::string(term::bold) + term::accent, "Mason Chat") + paint(term::dim, "  ·  not tied to a project: no files, no commands"));
        term::line("  " + paint(term::dim, "model ") + (endpoint ? endpoint_name : paint(term::yellow, needs_choice ? "choose with /model" : "none running")) + paint(term::dim, "  ·  /help for commands"));
        name_unreadable();
        if (resume && conversation_.messages.size() > 1) {
            term::line("  " + paint(term::dim, "resumed ") + conversation_.title + paint(term::dim, "  ·  " + std::to_string(conversation_.messages.size()) + " messages"));
            show_last_answer();
        }
        while (true) {
            term::line();
            if (!attachments_.empty()) {
                std::vector<std::string> names;
                for (const ChatAttachment& file : attachments_) names.push_back(file.name);
                term::line(paint(term::dim, "  attached: " + join(names, ", ")));
            }
            const std::string prompt = paint(std::string(term::accent) + term::bold, "chat › "), start = typing::message.message();
            typing::message.clear();
            if (start.empty() || !term::interactive) term::write(prompt);
            // What was typed while the answer was written is at the prompt to go on with.
            const std::optional<std::string> input = start.empty() || !term::interactive ? read_line() : typing::edit(prompt, start, [] { return g_ending != 0; });
            if (!input) { term::line(); return; }
            const std::string text = trim(start.empty() && typing::came_with_more() ? typing::edit(prompt, *input + "\n", [] { return g_ending != 0; }).value_or("") : *input);
            if (text.empty()) continue;
            try {
                if (text[0] == '/') { if (!command(text)) return; }
                else send(text);
            } catch (const Cancelled&) {
                term::line(paint(term::yellow, "  Cancelled."));
            } catch (const std::exception& error) {
                term::line(paint(term::red, std::string("  ✗ ") + error.what()));
            }
        }
    }

private:
    ChatStore& store_;
    ChatConversation conversation_;
    std::vector<ChatAttachment> attachments_;
    fs::path home_ = data_home();
    std::chrono::steady_clock::time_point last_interrupt_{};

    std::optional<std::string> read_line() {
        while (true) {
            std::string line;
            if (std::getline(std::cin, line)) return line;
            if (g_ending) return std::nullopt;
            if (g_interrupts > 0) {
                g_interrupts = 0;
                std::cin.clear();
                clearerr(stdin);
                const auto now = std::chrono::steady_clock::now();
                if (last_interrupt_.time_since_epoch().count() != 0 && now - last_interrupt_ < std::chrono::seconds(5)) return std::nullopt;
                last_interrupt_ = now;
                term::line();
                term::line(paint(term::dim, "  Press Ctrl+C again or type /exit to leave."));
                term::write(paint(std::string(term::accent) + term::bold, "chat › "));
                continue;
            }
            return std::nullopt;
        }
    }

    ChatTools tools() const {
        ChatTools made;
        made.home = home_;
        // A server that refused tools earlier in this run is sent none.
        if (endpoint) made.calls_tools = chat::calls_tools(*endpoint);
        return made;
    }

    void show_last_answer() {
        for (auto message = conversation_.messages.rbegin(); message != conversation_.messages.rend(); ++message) {
            if (message->role == "assistant" && message->tool_calls.empty() && !trim(message->content).empty()) {
                term::line();
                for (const std::string& line : term::markdown(message->content)) term::line("  " + line);
                return;
            }
        }
    }

    void show_step(const Activity& step) {
        const std::string mark = step.state == "completed" ? paint(term::green, "✓") : step.state == "denied" ? paint(term::yellow, "⊘") : paint(term::red, "✗");
        const std::string label = label_of(step.tool);
        term::line("  " + mark + " " + paint(term::bold, label) + " " + term::clip(replace_all(step.subject, "\n", " "), std::max(10, term::width() - static_cast<int>(label.size()) - 8)));
        if (step.state == "failed") term::line(paint(term::dim, "    │ " + term::clip(replace_all(step.result, "\n", " "), term::width() - 8)));
    }

    /// One key: y once, a always, n no. Esc or Ctrl+C is no.
    ChatAnswer approve(const ApprovalRequest& request, const CancelToken& cancel) {
        const std::string bar = paint(term::yellow, "  ▌ ");
        const int width = std::max(20, term::width() - 6);
        term::line();
        for (const std::string& row : term::fold(request.title, width)) term::line(bar + paint(term::bold, row));
        for (const std::string& row : term::fold(request.detail, width)) term::line(bar + paint(term::dim, row));
        if (!term::interactive) { term::line(bar + "Declined: there is no terminal to ask."); return ChatAnswer::No; }
        const bool host = request.tool == "network";
        term::write("  " + paint(term::bold, "Allow?") + "  " + paint(term::accent, "y") + " once   " + paint(term::accent, "a") + (host ? " always in Chat   " : " always   ") + paint(term::accent, "n") + " no  › ");
        switch (typing::answer("yan", [&] { return cancel->load(); })) {
            case 0: term::line("cancelled"); return ChatAnswer::No;
            case 'y': term::line(paint(term::green, "once")); return ChatAnswer::Once;
            case 'a': term::line(paint(term::green, "always")); return ChatAnswer::Always;
            default: term::line(paint(term::yellow, "no")); return ChatAnswer::No;
        }
    }

    void send(const std::string& text) {
        if (!ensure_model(endpoint, endpoint_name, pinned)) return;
        OpenAIClient model(*endpoint);
        ChatFeed feed;
        ChatTools with = tools();
        const bool could_call_tools = with.calls_tools;
        with.approve = [&](const ApprovalRequest& request) { return feed.ask(request); };
        const auto emit = [&feed](const AgentEvent& event) {
            std::lock_guard<std::mutex> guard(feed.lock);
            feed.events.push_back(event);
        };
        with.step = [emit](const Activity& step) { emit({step.state == "running" ? AgentEvent::Kind::ActivityStarted : AgentEvent::Kind::ActivityFinished, "", step}); };
        with.event = emit;
        const CancelToken cancel = make_cancel();
        ChatConversation working = conversation_;
        const std::vector<ChatAttachment> files = attachments_;
        attachments_.clear();
        std::string problem;
        std::thread worker([&] {
            try {
                chat::send(working, text, files, model, store_, sink_of(emit), cancel, &with);
            } catch (const Cancelled&) {
                problem = "Stopped.";
            } catch (const std::exception& error) {
                problem = error.what();
            }
            std::lock_guard<std::mutex> guard(feed.lock);
            feed.done = true;
        });
        g_running_cancel = cancel.get();
        typing::listen();
        const auto started = std::chrono::steady_clock::now();
        LivePrinter printer([this](const Activity& step) { show_step(step); });
        while (true) {
            std::vector<AgentEvent> events;
            const ApprovalRequest* asking = nullptr;
            bool done;
            {
                std::lock_guard<std::mutex> guard(feed.lock);
                events.swap(feed.events);
                if (feed.asking && !feed.answer) asking = feed.asking;
                done = feed.done;
            }
            for (const AgentEvent& event : events) printer.event(event);
            if (done) break;
            if (asking) {
                term::set_rows({});
                term::set_status("");
                const ChatAnswer answer = approve(*asking, cancel);
                { std::lock_guard<std::mutex> guard(feed.lock); feed.answer = answer; }
                feed.answered.notify_all();
                continue;
            }
            const typing::Press pressed = typing::press(40);
            if (pressed.kind == typing::Press::Kind::Escape || pressed.kind == typing::Press::Kind::Interrupt) cancel->store(true);
            else typing::message.add(pressed);
            const auto now = std::chrono::steady_clock::now();
            const std::vector<std::string> rows = printer.rows(now);
            term::set_rows(rows);
            const std::string shown = printer.doing(now);
            const int room = std::max(20, term::width() - 34);
            const int seconds = static_cast<int>(std::chrono::duration_cast<std::chrono::seconds>(now - started).count());
            if (!typing::message.empty()) term::set_status(typing::message_line());
            else term::set_status("  " + (rows.empty() ? LivePrinter::spinner(now) : std::string(" ")) + " " +
                             (static_cast<int>(utf8_length(shown)) > room ? utf8_prefix(shown, static_cast<size_t>(room - 1)) + "…" : shown) + " · " + term::pad(live::elapsed(seconds), 6) + "  ·  Esc to stop");
        }
        worker.join();
        g_running_cancel = nullptr;
        printer.finish();
        term::set_rows({});
        term::set_status("");
        term::raw(false);
        // Whatever happened, the store has the conversation as far as it got. The files of a message it did not take, such as
        // one that is too long, wait for the next one.
        if (!message_box::took(conversation_, &working)) attachments_ = files;
        conversation_ = working;
        if (could_call_tools && !chat::calls_tools(model)) {
            term::line(paint(term::yellow, std::string("  ") + chat::kNoTools) + paint(term::dim, " The message was sent without them; this chat's tools stay off until mason restarts."));
        }
        if (!problem.empty()) {
            term::line(paint(problem == "Stopped." ? term::yellow : term::red, "  " + problem));
            return;
        }
        // The answer streamed into scrollback as it was written; it is printed here only if it did not.
        if (!answered_with(printer.last_text())) show_last_answer();
    }

    /// The chats that can't be read are left out, and named where chats are listed (docs/design/review-fixes.md §25).
    void name_unreadable() const {
        if (const std::string words = store_.unreadable_words(); !words.empty()) term::line(paint(term::yellow, "  " + words));
    }

    bool answered_with(const std::string& streamed) const {
        if (trim(streamed).empty()) return false;
        for (auto message = conversation_.messages.rbegin(); message != conversation_.messages.rend(); ++message) {
            if (message->role == "assistant" && message->tool_calls.empty()) return trim(message->content) == trim(streamed);
        }
        return false;
    }

    /// Returns false to leave.
    bool command(const std::string& input) {
        const size_t space = input.find(' ');
        const std::string name = to_lower(input.substr(0, space)), rest = space == std::string::npos ? "" : trim(input.substr(space + 1));
        if (name == "/exit" || name == "/quit") return false;
        if (name == "/search") {
            search_command(rest, home_);
            return true;
        }
        if (name == "/help" || name == "/?") {
            const std::pair<const char*, const char*> rows[] = {
                {"/new", "Start a new chat"},
                {"/resume [number]", "List recent chats, or continue one"},
                {"/attach FILE", "Attach a text file, picture, PDF or Word document to the next message (up to 5)"},
                {"/thinking auto|off|low|medium|high", "How much the model thinks in this chat. /reasoning does the same"},
                {"/compact auto on|off", "Compact automatically when the context fills up, or never"},
                {"/tools", "This chat's tools: web, skills and MCP, each on or off"},
                {"/tools on|off web|skills|mcp", "Switch one on or off for this chat"},
                {"/model [NUMBER|NAME]", "List running model servers, or switch to one"},
                {"/search [use PROVIDER | test]", "Where web_search sends searches (see /search)"},
                {"/help", "These commands"},
                {"/exit", "Leave (Ctrl+C twice also works)"},
            };
            term::line();
            for (const auto& [command_name, text] : rows) term::line("  " + paint(term::accent, term::pad(command_name, 40)) + " " + paint(term::dim, text));
            term::line();
            term::line(paint(term::dim, "  Approvals take one key: y once, a always, n no. While an answer comes, Esc stops it."));
            return true;
        }
        if (name == "/new") {
            conversation_ = ChatConversation();
            attachments_.clear();
            term::line(paint(term::dim, "  New chat."));
            return true;
        }
        if (name == "/resume") {
            // The app may have saved chats since this started.
            store_.reload();
            std::vector<ChatConversation> recent;
            for (const ChatConversation& item : store_.conversations()) {
                if (item.messages.size() > 1 && recent.size() < 20) recent.push_back(item);
            }
            if (recent.empty()) { term::line(paint(term::dim, "  No saved chats yet.")); name_unreadable(); return true; }
            int number = rest.empty() ? 0 : std::atoi(rest.c_str());
            if (number < 1) {
                term::line();
                for (size_t i = 0; i < recent.size(); i++) {
                    const bool current = recent[i].id == conversation_.id;
                    term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + (current ? paint(term::bold, term::clip(recent[i].title, 60)) : term::clip(recent[i].title, 60)) +
                               paint(term::dim, "  ·  " + recent[i].updated.substr(0, 10) + (current ? "  ← current" : "")));
                }
                name_unreadable();
                if (!term::interactive) { term::line(paint(term::dim, "  Continue one with /resume NUMBER.")); return true; }
                term::write("  Which one? Type a number, or press Enter to stay: ");
                number = std::atoi(trim(read_line().value_or("")).c_str());
            }
            if (number >= 1 && static_cast<size_t>(number) <= recent.size()) {
                conversation_ = recent[static_cast<size_t>(number) - 1];
                attachments_.clear();
                term::line("  Resumed " + paint(term::bold, conversation_.title));
                show_last_answer();
            }
            return true;
        }
        if (name == "/attach") {
            if (rest.empty()) throw Error("Use /attach FILE.");
            if (attachments_.size() >= ChatAttachment::kMaxPerMessage) throw Error("Attach at most 5 files to one message.");
            const fs::path file = starts_with(rest, "~/") ? fs::path(home_dir()) / rest.substr(2) : fs::path(rest);
            ChatAttachment attached = ChatAttachment::from_file(file);
            term::line(paint(term::dim, "  Attached " + attached.name + "; it goes with your next message."));
            attachments_.push_back(std::move(attached));
            return true;
        }
        if (name == "/thinking" || name == "/reasoning") {
            if (thinking_command(conversation_.reasoning, rest, endpoint, endpoint_name)) store_.save_setting(conversation_);
            return true;
        }
        if (name == "/roles" || name == "/role") { term::line(std::string("  ") + model_words::kOneModel); return true; }
        if (name == "/compact") {
            const std::string asked = to_lower(rest);
            if (asked != "auto" && asked.rfind("auto ", 0) != 0) throw Error("Use /compact auto on or /compact auto off.");
            const auto [on, said] = compaction::auto_text(asked.substr(4), conversation_.automatic_compaction, true);
            if (on != conversation_.automatic_compaction) {
                conversation_.automatic_compaction = on;
                store_.save_setting(conversation_);
            }
            term::line("  " + said);
            return true;
        }
        if (name == "/tools") {
            const std::vector<std::string> words = split(rest, ' ', false);
            if (!words.empty()) {
                const std::string verb = to_lower(words[0]);
                if ((verb != "on" && verb != "off") || words.size() != 2) throw Error("Use /tools on|off web|skills|mcp.");
                chat::set_tool(conversation_, words[1], verb == "on");
                store_.save_setting(conversation_);
            }
            for (const std::string& line : split(chat::describe_tools(conversation_, tools()), '\n')) term::line("  " + line);
            return true;
        }
        if (name == "/model") {
            const std::vector<RunningServer> servers = detect_servers();
            if (servers.empty()) { term::line(paint(term::dim, "  No model server is running on this computer. Run mason and /models to start one.")); return true; }
            if (!rest.empty()) {
                const RunningServer* found = server_named(servers, rest);
                if (!found) throw Error("No running model is called \"" + rest + "\".");
                const RunningServer& chosen = *found;
                endpoint = chosen.endpoint;
                pinned = true;
                endpoint_name = chosen.endpoint.model + " (" + chosen.name + ")";
                Preferences preferences = Preferences::load();
                preferences.last_endpoint = chosen.endpoint;
                preferences.save();
                term::line("  Model: " + paint(term::bold, endpoint_name));
                return true;
            }
            term::line();
            for (size_t i = 0; i < servers.size(); i++) {
                const bool current = endpoint && servers[i].endpoint == *endpoint;
                term::line("  " + paint(term::dim, term::left_pad(std::to_string(i + 1), 2)) + "  " + paint(term::green, "●") + " " + (current ? paint(term::bold, servers[i].endpoint.model) : servers[i].endpoint.model) +
                           paint(term::dim, "  " + servers[i].name + " · " + servers[i].endpoint.url + (current ? "  ← current" : "")));
            }
            term::line(paint(term::dim, "  Choose with /model NUMBER or NAME."));
            return true;
        }
        term::line(paint(term::yellow, "  Unknown command " + name + ".") + paint(term::dim, " /help lists them."));
        return true;
    }
};

const char* const kUsage =
    "mason [--workspace PATH] [--resume] [--endpoint URL --model ID] [--plan | --review | --edits | --auto | --full-access]\n"
    "      [--trust]\n"
    "  Opens an interactive session in the current folder. No options are needed: mason uses a model that is\n"
    "  already running, restarts the one you used last, or helps you choose or download one.\n"
    "  The first time in a folder mason asks whether you trust it; --trust answers that beforehand.\n"
    "  New sessions start at Ask before changes (--review). --plan starts at Plan (--read-only also works),\n"
    "  --edits at Edit files, --auto at Auto and --full-access at Full access (no asks; deny rules still refuse).\n"
    "  /access changes the level in a session.\n"
    "mason chat [--resume] [--endpoint URL --model ID]\n"
    "  Chat with the model, not tied to a project: the same saved chats as Mason Agent's Chat. It can read the web,\n"
    "  read skills and call MCP servers, asking first. --resume continues the latest chat.\n"
    "mason discover [TEXT]\n"
    "  Browse the models that are new on Hugging Face and fit this computer; with TEXT, prints a search in plain\n"
    "  words, such as: mason discover reads images under 20 GB. An OWNER/NAME or a link shows that model,\n"
    "  mason discover OWNER/NAME builds lists its builds, and mason discover get OWNER/NAME [BUILD] downloads it.\n"
    "mason --run-due\n"
    "  Starts the scheduled requests that are due as background runs, and exits. For cron or a systemd timer; the app does this itself while open.\n"
    "mason theme [blueprint|evergreen|graphite|kiln|retro-neon|tidepool|saffron|rosewood|ultraviolet|light|dark|system]\n"
    "  Lists the theme families, or chooses one or the light/dark mode for the CLI and Mason Agent.\n";

}  // namespace

int main(int argc, char** argv) {
    // Inside the sandbox this program is started as the forwarder to Mason's network relay.
    if (const auto forwarded = network::maybe_forward(argc, argv)) return *forwarded;
    std::vector<std::string> arguments(argv + 1, argv + argc);
    // The accent follows the theme family chosen in Mason Agent or with "mason theme".
    term::use_theme(theme::saved(data_home()));
    if (!arguments.empty() && arguments[0] == "theme") {
        try {
            theme_command(join(std::vector<std::string>(arguments.begin() + 1, arguments.end()), " "));
            return 0;
        } catch (const std::exception& error) {
            term::problem(error.what());
            return 1;
        }
    }
    if (!arguments.empty() && arguments[0] == "chat") {
        // mason chat: the app's Chat in the terminal. Plain mason stays the coding agent.
        bool resume_chat = false;
        std::string url, id;
        for (size_t i = 1; i < arguments.size(); i++) {
            const std::string& name = arguments[i];
            if (name == "--help" || name == "-h") { std::cout << kUsage; return 0; }
            if (name == "--resume") resume_chat = true;
            else if ((name == "--endpoint" || name == "--model") && i + 1 < arguments.size()) (name == "--endpoint" ? url : id) = arguments[++i];
            else {
                term::problem("Unknown option " + name + ", or it needs a value. Run mason chat --help.");
                return 1;
            }
        }
        try {
            if (url.empty() != id.empty()) throw Error("Use --endpoint and --model together.");
            struct sigaction interrupt {};
            interrupt.sa_handler = on_interrupt;
            sigaction(SIGINT, &interrupt, nullptr);
            struct sigaction ending {};
            ending.sa_handler = on_ending;
            sigaction(SIGTERM, &ending, nullptr);
            sigaction(SIGHUP, &ending, nullptr);
            std::signal(SIGPIPE, SIG_IGN);
            gpu_lock::configure(data_home(), false);
            ChatStore store;
            ChatCli chat(store);
            if (!url.empty()) {
                chat.endpoint = ModelEndpoint{validated_endpoint(url), id, ""};
                chat.pinned = true;
                chat.endpoint_name = id;
            }
            chat.loop(resume_chat);
            term::raw(false);
            return 0;
        } catch (const std::exception& error) {
            term::raw(false);
            term::problem(error.what());
            return 1;
        }
    }
    if (!arguments.empty() && arguments[0] == "discover") {
        std::vector<std::string> words(arguments.begin() + 1, arguments.end());
        if (std::any_of(words.begin(), words.end(), [](const std::string& word) { return word == "--help" || word == "-h"; })) { std::cout << kUsage; return 0; }
        try {
            if (std::any_of(words.begin(), words.end(), [](const std::string& word) { return starts_with(word, "--"); })) throw Error("Use mason discover, or mason discover TEXT.");
            struct sigaction interrupt {};
            interrupt.sa_handler = on_interrupt;
            sigaction(SIGINT, &interrupt, nullptr);
            struct sigaction ending {};
            ending.sa_handler = on_ending;
            for (const int stop : {SIGTERM, SIGHUP, SIGQUIT}) sigaction(stop, &ending, nullptr);
            std::signal(SIGPIPE, SIG_IGN);
            SessionStore store;
            // It belongs to no project: a session in a folder of its own that is never saved.
            const fs::path place = store.home() / "cli" / "discover";
            fs::create_directories(place);
            Workspace workspace(place.string());
            Session session;
            session.workspace = workspace.root();
            Cli cli(store, workspace, session);
            int result = 1;
            try {
                result = cli.discover(trim(join(words, " ")));
            } catch (const Cancelled&) {
                result = 0;
            } catch (const std::exception& error) {
                term::raw(false);
                term::problem(error.what());
            }
            cli.shutdown();
            return result;
        } catch (const std::exception& error) {
            term::raw(false);
            term::problem(error.what());
            return 1;
        }
    }
    // A script operation prints JSON Lines and exits; everything else opens the interactive session.
    if (!arguments.empty() && script::names().count(arguments[0])) {
        trust::first_start(data_home());
        return script::run(arguments, [](const std::string& line) { std::cout << line << std::endl; });
    }
    std::string workspace_path, endpoint_url, model_id;
    std::optional<Permission> permission;
    bool resume = false;
    bool run_due = false, trusts = false;
    for (size_t i = 0; i < arguments.size(); i++) {
        const std::string& name = arguments[i];
        if (name == "--help" || name == "-h") { std::cout << kUsage << script::kUsage; return 0; }
        if (name == "--version") { std::cout << "mason " MASON_VERSION "\n"; return 0; }
        if (name == "--auto") permission = Permission::Auto;
        // The flag is the consent: no warning (docs/design/access.md).
        else if (name == "--full-access") permission = Permission::FullAccess;
        else if (name == "--edits") permission = Permission::WorkspaceEdits;
        else if (name == "--review") permission = Permission::ReviewEdits;
        else if (name == "--plan" || name == "--read-only") permission = Permission::ReadOnly;
        else if (name == "--resume") resume = true;
        else if (name == "--run-due") run_due = true;
        else if (name == "--trust") trusts = true;
        else if ((name == "--workspace" || name == "--endpoint" || name == "--model") && i + 1 < arguments.size()) {
            (name == "--workspace" ? workspace_path : name == "--endpoint" ? endpoint_url : model_id) = arguments[++i];
        } else {
            term::problem("Unknown option " + name + ", or it needs a value. Run mason --help.");
            return 1;
        }
    }
    try {
        // Before anything is added: the projects Mason knows now are the ones trusted without asking.
        trust::first_start(data_home());
        if (run_due) {
            // For a system timer (cron, systemd): run whatever is due, say what happened, and leave.
            SessionStore store;
            bool any = false;
            for (const Schedule& schedule : schedules::due(schedules::read_list(store.home()))) {
                const std::string outcome = schedules::start(schedule, store.home(), background::own_program(), true);
                if (outcome.empty()) continue;  // the app has this one
                term::line(schedule.name + " in " + schedule.workspace + ": " + outcome);
                any = true;
            }
            if (!any) std::cout << "No schedule is due.\n";
            return 0;
        }
        if (endpoint_url.empty() != model_id.empty()) throw Error("Use --endpoint and --model together.");
        Workspace workspace(workspace_path.empty() ? fs::current_path().string() : workspace_path);
        if (!enter_folder(workspace.root(), data_home(), trusts)) return 0;
        // Looking for a running model starts now, beside reading the sessions; the prompt does not wait for a scan.
        std::future<Discovered> discovery;
        if (endpoint_url.empty()) discovery = std::async(std::launch::async, discover_running_model);
        SessionStore store;
        // One that no other program has open: the session used last with --resume, or one still waiting for its first
        // request.
        std::vector<std::string> skipped;
        std::optional<Session> session = store.open_newest(workspace.root(), resume, skipped);
        if (resume && !session) {
            const std::string words = store.unreadable_words();
            throw Error(skipped.empty() ? "No saved session to resume in this folder." + (words.empty() ? "" : "\n" + words) : session_lock::kElsewhere);
        }
        if (!session) {
            session = store.create(workspace.root());
            // A new session starts at Ask before changes, with "Review changes when done" from Settings.
            access_tools::start(*session, store.home());
            store.save(*session);
        }

        struct sigaction interrupt {};
        interrupt.sa_handler = on_interrupt;  // no SA_RESTART: a blocked read returns, so the prompt can react
        sigaction(SIGINT, &interrupt, nullptr);
        struct sigaction ending {};
        ending.sa_handler = on_ending;
        sigaction(SIGTERM, &ending, nullptr);
        sigaction(SIGHUP, &ending, nullptr);
        std::signal(SIGPIPE, SIG_IGN);

        // Requests from this terminal take their turn on the GPU ahead of background runs.
        gpu_lock::configure(store.home(), false);
        Cli cli(store, workspace, *session);
        if (discovery.valid()) cli.take_discovery(std::move(discovery));
        if (permission) cli.set_permission(*permission);
        if (!endpoint_url.empty()) {
            // Remembered, so the next plain "mason" and the app use the same server while it is running.
            // A server on another computer named on the command line is added explicitly by doing so (§15).
            if (is_remote_url(endpoint_url)) {
                bool known = false;
                std::string root = trim(endpoint_url);
                while (!root.empty() && root.back() == '/') root.pop_back();
                if (root.size() >= 3 && root.compare(root.size() - 3, 3, "/v1") == 0) root.resize(root.size() - 3);
                for (const RemoteServer& item : remote_servers(store.home())) known = known || to_lower(item.url) == to_lower(root + "/");
                if (!known) add_remote_server(store.home(), endpoint_url);
            }
            cli.remember(ModelEndpoint{validated_endpoint(endpoint_url), model_id, ""}, model_id);
        }
        cli.loop(resume, resume ? session_lock::skipped(skipped) : "");
        cli.shutdown();
        store.leave();
        return 0;
    } catch (const std::exception& error) {
        term::raw(false);
        term::problem(error.what());
        return 1;
    }
}
