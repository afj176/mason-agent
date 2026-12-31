// The live turn of a run or a chat reply as an ordered list of items (docs/design/live-runs.md): what the app and
// `mason` show while the model works. Only appended to and updated by id; nothing is cleared or replaced.
#pragma once
#include <chrono>

#include "agent.hpp"

namespace mason::live {

using Clock = std::chrono::steady_clock;

enum class ItemKind { Preparing, Thinking, Text, Tool, Check };

struct Item {
    std::string id = new_id();
    ItemKind kind = ItemKind::Text;
    /// Thinking and Text: the streamed words. Check: its label.
    std::string text;
    /// Tool: the tool's name, and its subject once known (path, command, query).
    std::string tool, subject;
    /// running, completed, failed, denied or skipped.
    std::string state = "running";
    Clock::time_point started = Clock::now(), ended = {};
    /// Thinking and Text: no more words join it.
    bool closed = false;
    /// Drawn again from a finished reply, not streamed: finished thinking is headed "Thought" (reasoning::kCaption).
    bool replayed = false;
    /// Tool: the model call it came from and its index in that reply, while the call is still being written.
    int step = 0, call_index = -1;
    size_t bytes = 0, lines = 0;
    /// Tool: the activity once Mason runs it.
    std::optional<Activity> activity;
    /// Bumped on every change, so a view updates only what changed.
    uint64_t version = 0;
    bool running() const { return state == "running"; }
    /// Seconds since it started, or how long it took once ended.
    int seconds(Clock::time_point now = Clock::now()) const;
};

class Turn {
public:
    /// Starts a live turn with its first row, `Getting ready`, which ends when the first model call or check begins.
    void start();
    /// Applies one engine event. Returns true when an item was added (the view gains a row), false when only text or a
    /// state changed.
    bool apply(const AgentEvent& event);
    /// Chat's steps: a running one starts or claims a tool row, a finished one ends it.
    bool step(const Activity& activity);
    bool text(const std::string& piece);
    bool reasoning(const std::string& piece);
    bool tool_call(size_t index, const std::string& name);
    void tool_args(size_t index, size_t bytes, size_t lines, const std::string& head);
    /// A new model call: the open text closes, so what it writes next is a new item.
    void model_call();
    /// The reply streaming since model_call was thrown away: its text, thinking and tool rows that never ran go.
    void discard();
    /// The run ended: every open item closes, running rows end.
    void finish();
    /// The phase on the one activity line under the last item: Getting ready, Thinking, Writing, Working (a tool),
    /// Checking, or what the engine said it is doing. Never a row's label or counts; the row carries those. A new phase
    /// shows at once; an engine phrase changes at most every 500 ms, so quick steps do not flicker.
    std::string phrase(Clock::time_point now = Clock::now());
    void set_phrase(const std::string& text);
    /// Appends an item as it is (for a finished turn drawn again).
    Item& add(Item item);

    std::vector<Item> items;
    Clock::time_point started = Clock::now();
    /// Bumped whenever anything changes.
    uint64_t version = 0;

private:
    Item* open(ItemKind kind);
    void close_open();
    void end_preparing();
    int step_ = 0;
    /// Where the items of the reply streaming now begin.
    size_t reply_from_ = 0;
    std::string phrase_, wanted_;
    Clock::time_point phrase_at_ = {};
    int phrase_kind_ = -1;
};

/// Thinking starts folded, live and finished, in Code and Chat (docs/design/run-fixes.md §1): the one-line header
/// alone, opened by clicking it, like Codex and Claude.
constexpr bool kThinkingStartsOpen = false;
/// A thinking row's header: `Thinking · 12s` while it runs, `Thought for 12s` once it ends, and `Thought`
/// (reasoning::kCaption) for thinking drawn again from a reply whose time was not kept.
std::string thinking_header(const Item& item, Clock::time_point now = Clock::now());

/// docs/design/run-fixes.md §2: the caption under a message sent during a run until the model has been given it.
inline constexpr const char* kSteerCaption = "Mason reads this at its next step";
/// Messages sent while a run works that the model has not been given yet, shown in the thread at once.
class Waiting {
public:
    void sent(const std::string& text);
    /// The model was given the message (Steered), or it became the next request (FollowUp): it leaves the list.
    /// Returns true when one left.
    bool given(const std::string& text);
    /// Applies an engine event: Steered and FollowUp give their text.
    bool apply(const AgentEvent& event);
    /// The run ended: whatever is left is queued as the next request, so no caption stays.
    void clear() { messages_.clear(); }
    const std::vector<std::string>& messages() const { return messages_; }

private:
    std::vector<std::string> messages_;
};

/// A finished request's items as they were shown live: its thinking, text before tool calls, checks and activities,
/// in order. `activities` are the request's own, starting at `turn.first_activity`. The answer is not an item.
Turn replay(const mason::Turn& turn, const std::vector<Activity>& activities);

/// What a tool row says: `Writing index.html · 412 lines`, `Reading app.js`, `Running npm test`.
std::string tool_label(const std::string& tool, const std::string& subject, size_t lines = 0, bool running = true);
/// The path, command, query or address in the first bytes of a call's arguments, even before they are complete JSON.
std::string subject_from_arguments(const std::string& head);
/// `8s`, `1m 05s`.
std::string elapsed(int seconds);

// ---- Markdown that grows: closed blocks are kept, only the open tail is read again -----------------------------

struct Block {
    /// prose, heading, list, code, table.
    std::string kind, text;
    size_t start = 0, end = 0;
    /// No later text can change it.
    bool closed = false;
};
/// Splits Markdown into blocks. With `final`, the text is complete and every block is closed; otherwise the last block
/// may still be open (a paragraph without its blank line, an unclosed fence or table, an unfinished line).
std::vector<Block> blocks(const std::string& text, bool final);

// ---- Text for a terminal: released line by line ----------------------------------------------------------------

/// Answer text on its way to a terminal's scrollback. Complete lines are released as they arrive; the unfinished last
/// line, an open code fence and a table are held until they close, so each release can be styled as it is.
class LineStream {
public:
    /// Adds streamed text; returns what is now ready (whole lines, each ending in a newline), or nothing.
    std::string feed(const std::string& piece);
    /// The text is complete: everything held back.
    std::string finish();
    /// Something is held back.
    bool holding() const { return !block_.empty() || !tail_.empty(); }

private:
    std::string block_, tail_;
    bool fence_ = false;
};

}  // namespace mason::live
