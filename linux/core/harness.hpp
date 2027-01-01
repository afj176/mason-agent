// Pieces the agent loop builds on: what a command changed, custom agents and commands, and conversation compaction.
#pragma once
#include <chrono>
#include <map>
#include <optional>
#include <set>
#include <unordered_set>

#include "model.hpp"
#include "prompt_size.hpp"
#include "workspace.hpp"

namespace mason {

// ---- what a command changed ------------------------------------------------------------------------------------

/// The project's files as they were at one moment, held in memory while a command runs, so that what the command
/// created, changed or deleted can be recorded and undone. Excluded folders are not followed.
namespace snapshot {

using Data = std::shared_ptr<const std::string>;
using Time = std::chrono::system_clock::time_point;

struct Entry {
    uintmax_t size = 0;
    fs::file_time_type modified;
    Data data;
    /// False when the file was written so close to the capture that it could change again without its
    /// modification time moving; such an entry is always read again.
    bool settled = true;
    /// There is no file: HEAD has it and it is deleted, or the run knew it before the ignore rules hid it.
    bool missing = false;
    /// In a repository, Git's name for HEAD's version of this file; empty when HEAD does not have it.
    std::string base = "";
    /// What is there now can't be read: it is too large, a link, or Mason has no access. `data` is what the file was when
    /// the run could last read it, or null when only HEAD's version is known.
    bool unread = false;
    /// The file can be run; for a missing one, HEAD's version of it.
    bool runs = false;
};

/// Paths, where one that ends in "/" is a folder and stands for all it holds.
class Names {
public:
    void add(const std::string& name) { all_.insert(name); }
    bool cover(const std::string& path) const;

private:
    std::unordered_set<std::string> all_;
};

/// One capture. In a repository it holds only the files that differ from HEAD, and a file it leaves out is as HEAD has
/// it (docs/design/agent-loop.md §9); elsewhere it holds every file.
struct Map : std::map<std::string, Entry> {
    bool git = false;
    std::string head;  ///< In a repository, HEAD's commit; empty before the first one.
    /// What was on disk and is not held (docs/design/review-fixes.md §2): what the ignore rules hide, files over the size
    /// limits, links, nested repositories and what could not be read.
    std::shared_ptr<const Names> left_out;
    bool stopped = false;  ///< The file limit cut it off.
    Time began;            ///< When it began, by the clock that gives files their creation times.
    /// In a project that is a folder inside a repository every file is held. When the run is to be committed, this names the
    /// ones that Git showed as changed, against `head`; nothing when Git couldn't say.
    std::optional<std::set<std::string>> uncommitted;
    bool commits = false;  ///< The run is to be committed. The next capture takes it over from the one before.
};

struct Change {
    std::string path;
    Data before, after;  ///< Null when the file did not exist on that side.
    /// What the file was before can't be read any more: Git no longer has that version, or only a filter program could
    /// make the file from it.
    bool lost = false;
    /// What the file is now can't be read; `after` is null.
    bool unread = false;
    /// The file is gone, and it could be run.
    bool ran = false;
};

constexpr uintmax_t kMaxFileBytes = 8 * 1024 * 1024;
constexpr uintmax_t kMaxTotalBytes = 256 * 1024 * 1024;
constexpr size_t kMaxFiles = 5000;

/// Reads the project. In a Git repository only the files that differ from HEAD are read (git status), so there is no
/// walk of the whole tree; elsewhere every file is listed. A file whose size and modification time match `previous` is
/// taken from there instead of being read again. `complete` is set to false when a limit left some files out; those
/// are not tracked. `previous` is this run's last capture: what it held stays known when the ignore rules or the file
/// limit leave it out now (docs/design/review-fixes.md §2).
Map capture(const Workspace& workspace, const Map& previous = {}, bool* complete = nullptr);
/// What the folder has at a path, taken over from `known` when it is that version. Nothing when Mason can't say: no
/// access, a link on the way, or over the limits. `total` counts the bytes held.
std::optional<Entry> look(const Workspace& workspace, const std::string& path, const Entry* known, uintmax_t& total);
/// What differs between two captures of a project, in path order (docs/design/review-fixes.md §2 and §3). `after` was
/// taken just now, so a file it leaves out is as the folder has it. A file `before` can't speak for counts as unchanged,
/// and one that was committed meanwhile is compared with the version in the earlier capture's own commit. Without
/// `workspace` the two lists alone are compared. `looked_at` gets the files `after` does not tell enough of, though they
/// were known before: with them in `after`, the run's next command knows them too.
std::vector<Change> changes(const Map& before, const Map& after, const Workspace* workspace = nullptr, std::map<std::string, Entry>* looked_at = nullptr);
/// When the file system says a file was created; nothing when it does not say.
std::optional<Time> created_at(const fs::path& file);

/// Mason 2.13 to 2.21 put the original code in place for a moment to run a project's tests on it, and recorded the
/// swap in home/test-proof/<project key>.json first. When such a record is still there, that run was interrupted: each
/// file still exactly as the swap left it gets the user's change back, and the record is removed. Returns the files
/// that changed meanwhile, which are left alone.
std::vector<std::string> finish_interrupted_swap(const fs::path& home, const Workspace& workspace);

}  // namespace snapshot

/// File contents that cannot live in the session as text (binary, or larger than the text limit), kept by SHA-256.
class BlobStore {
public:
    explicit BlobStore(const fs::path& home) : folder_(home / "blobs") {}
    std::string put(const std::string& data) const;
    std::optional<std::string> get(const std::string& name) const;
private:
    fs::path folder_;
};

// ---- custom agents and commands --------------------------------------------------------------------------------

/// A Markdown definition with simple "key: value" front matter.
struct Definition {
    std::string name, description, body;
    std::string source;  ///< Where it came from, relative to the project when it is a project file.
    std::map<std::string, std::string> fields;
};

/// Custom agents and slash commands defined as Markdown, in the layouts other harnesses use:
/// agents in .mason/agents, .agents/agents or .claude/agents; commands in .mason/commands, .claude/commands,
/// .opencode/command or .opencode/commands; plus `agents` and `commands` in Mason's data folder for every project.
/// Project files win. A command body may use $ARGUMENTS and $1–$9. An agent body becomes standing instructions.
namespace customization {

std::vector<Definition> agents(const fs::path& home, const std::string& workspace);
std::vector<Definition> commands(const fs::path& home, const std::string& workspace);
Definition parse(const std::string& name, std::string text, const std::string& source);
/// Expands "/name arguments" when a custom command has that name; otherwise returns nothing.
std::optional<std::string> expand(const std::vector<Definition>& commands, const std::string& input);
/// The request sent to the model: a custom command expanded, framed by the session agent's instructions.
std::string prepare(const fs::path& home, const Session& session, const std::string& input);
/// The text a new agent or command starts with: a description to fill in and a heading for the body.
std::string template_text(const std::string& name, bool command);
/// Makes .mason/agents/NAME.md or .mason/commands/NAME.md from the template and returns the file.
fs::path create(const Workspace& workspace, const std::string& name, bool command);

}  // namespace customization

// ---- tool results sized to the window --------------------------------------------------------------------------

/// docs/design/small-model-harness.md §2: what the model gets back from one tool is about a tenth of its window,
/// between 4,000 and 30,000 characters, keeping the start and the end. The activity and the UI keep the full text.
/// The same rule and words as Windows (CodeResultBudget).
namespace result_budget {
constexpr int kDefaultWindow = 32 * 1024;
constexpr size_t kMinCharacters = 4000, kMaxCharacters = 30000;
/// The cap in characters for a window of `window` tokens (32K when it is 0 or unknown): tokens × 4 × 0.1.
size_t characters(int window);
/// The model's copy of a tool result: anything longer than the cap keeps its start (two thirds) and end (a third), cut
/// at line breaks when one is near, with "[N characters left out of the middle to fit the model's context. …]" saying
/// how to get the rest for this tool.
std::string fit(const std::string& tool, const std::string& text, int window);
/// The same with a cap of `most` characters.
std::string fit_in(const std::string& tool, const std::string& text, size_t most);
/// How to get what was left out, for one tool.
std::string how_to_get_more(const std::string& tool);
}  // namespace result_budget

// ---- compaction ------------------------------------------------------------------------------------------------

/// Replaces the older part of a conversation with a summary the model writes, so a long session keeps fitting in the
/// model's context. The messages it replaces are kept in the session's archive; nothing is thrown away.
namespace compaction {

/// Compaction starts by itself when the next prompt takes this share of the model's context.
constexpr double kThreshold = 0.75;
/// About how many tokens the next prompt takes: the last accepted one, and what was said since. All of it by its size
/// when no server counted yet.
int next_prompt(int prompt_tokens, const std::vector<ChatMessage>& messages);
bool needed(int prompt_tokens, int window);
/// The same for a session whose next prompt takes this much. After a summary that did not help, the next one waits.
bool needed(const Session& session, int prompt, int window);
/// Whether an unshortened prompt can still be sent when no summary came: about an eighth of the context is left for the reply.
bool has_room(int prompt_tokens, int window);
/// What a coding run stops with when its context is full and automatic compaction is off (the same words as Windows).
constexpr const char* kFullMessage = "Coding context is full and automatic compaction is off. Originals are retained; compact manually or load a larger context.";
/// What a chat stops with in the same case. Chat has no manual compaction.
constexpr const char* kChatFullMessage = "Chat context is full and automatic compaction is off. Originals are retained; start a new chat or load a larger context.";
/// True when the last request left no room to work: fewer than 128 tokens of the context are free (the Windows rule).
bool full(int prompt_tokens, int window);
/// /compact auto [on|off]: the setting after the command (`current` when none is given) and what to print.
std::pair<bool, std::string> auto_text(const std::string& argument, bool current, bool chat = false);
/// Where the kept tail begins when `keep` recent messages stay as they are. A tool result is never separated from
/// the assistant message that asked for it.
size_t cut(const std::vector<ChatMessage>& messages, size_t keep);
/// How many of the newest messages stay word for word beside a summary: `most`, or fewer when they take more than a third
/// of the context.
size_t beside_summary(const std::vector<ChatMessage>& messages, size_t most, int window);
/// How many of the newest messages the model has not answered yet: the calls whose results it has not seen, or the request,
/// and all that follows. They stay as they are while the rest is shortened.
size_t unanswered(const Session& session);
/// Whether what stands before `start` is worth a summary: two messages, or one that takes more than a third of the context.
/// A request that fits no prompt would stop every later one too.
bool worth_a_summary(const std::vector<ChatMessage>& messages, size_t start, int window);
/// The most requests one summary makes. A longer history gives up its oldest part first: a session that grew in a large
/// context can go on in a small one.
constexpr size_t kMaxParts = 64;
/// Summarises everything before the most recent `keep` messages. Returns false when there was nothing to compact.
/// `smaller` asks for a shorter summary in smaller pieces: the retry after a failed compaction (agent-loop.md §17).
/// `window` is the context's size when it is not what the model's server says (0: ask it).
bool compact(Session& session, ChatModel& model, size_t keep, const CancelToken& cancel = nullptr, bool smaller = false, int window = 0);
/// When summarizing failed twice: archives the oldest messages without a summary, keeping the newest that fit in
/// about half the context (at least the last `keep`), with a note saying so. Returns false when nothing was archived.
bool keep_newest(Session& session, int window, size_t keep);
/// small-model-harness.md §6: a compaction is one muted line in the thread, not a "Mason caught" entry.
constexpr const char* kLineLabel = "Context compacted";
/// "Context compacted · 26K → 14K" (before → after tokens, as Windows writes them), or the label alone when either
/// is unknown.
std::string line(int before, int after);
/// About how many tokens the messages take: four characters a token, as the prompt the model is sent next.
int estimate_tokens(const std::vector<ChatMessage>& messages);
// docs/design/run-fixes.md §3, like Claude Code: before a summary, old tool results are cleared.
/// The newest tool results that are never cleared.
constexpr size_t kKeptResults = 8;
/// A result this long or shorter stays as it is.
constexpr size_t kClearAbove = 300;
/// Clearing alone is enough when the prompt is then under this share of the window: no summary is asked for.
constexpr double kClearedEnough = 0.6;
/// The thread's line when no summary came and the run goes on with the whole conversation.
constexpr const char* kNotShortened = "No summary came from the model, so nothing was shortened";
/// The thread's line for a compaction that only cleared old results.
constexpr const char* kClearedLine = "Cleared old tool results to make room";
/// The latest three requests in the user's words, as they stand after a summary; "" when there are none.
std::string recent_requests(const Session& session);
/// Whether a message holds what stands for the conversation before it.
bool carries_summary(const std::string& content);
/// The thread's line when only old thinking gave way.
constexpr const char* kThinkingLine = "Cleared old thinking to make room";
/// Takes the thinking out of the oldest replies, as little of it as is `enough`, and never out of the newest one that has
/// some (docs/design/agent-loop.md §16). When even that is not enough, all of it but the newest is gone. Returns whether
/// anything changed.
bool drop_old_thinking(std::vector<ChatMessage>& messages, const std::function<bool(const std::vector<ChatMessage>&)>& enough);
/// What a cleared result says: "[Cleared to save room: read_file design/home.html, 412 lines. Run it again if you need
/// it.]", naming the tool and its main argument.
std::string cleared_text(const std::string& tool, const std::string& subject, size_t lines);
/// Replaces each tool result older than the newest `kept` and longer than kClearAbove characters with
/// cleared_text. Edits and writes keep their first line. The user's messages, the model's words, the plan and the
/// user's answers are never cleared. Returns how many results changed.
size_t clear_old_results(std::vector<ChatMessage>& messages, size_t kept = kKeptResults);
/// What the model has not answered yet can fill a small context by itself. Its older results are then cleared too, until the
/// prompt has room. The newest one stays, and gives up its middle when it alone is too long, as after a change to a
/// smaller context.
bool make_room(Session& session, const prompt_size::Measure& measure, int window);
/// The note the kept messages start with after keep_newest.
constexpr const char* kKeptNewest = "Earlier steps of this conversation were archived without a summary, because summarizing them failed. Read files again if you need them.";

}  // namespace compaction

}  // namespace mason
