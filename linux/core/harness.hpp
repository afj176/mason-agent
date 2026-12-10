// Pieces the agent loop builds on: what a command changed, custom agents and commands, and conversation compaction.
#pragma once
#include <map>

#include "model.hpp"
#include "workspace.hpp"

namespace mason {

// ---- what a command changed ------------------------------------------------------------------------------------

/// The project's files as they were at one moment, held in memory while a command runs, so that what the command
/// created, changed or deleted can be recorded and undone. Excluded folders are not followed.
namespace snapshot {

struct Entry {
    uintmax_t size = 0;
    fs::file_time_type modified;
    std::shared_ptr<const std::string> data;
    /// False when the file was written so close to the capture that it could change again without its
    /// modification time moving; such an entry is always read again.
    bool settled = true;
    /// From Git (docs/design/agent-loop.md §9): in a repository a capture holds only the files that differ from HEAD,
    /// and a file it leaves out is as HEAD has it. `base` is the file in HEAD (null when HEAD lacks it), `missing` a
    /// file HEAD has that is deleted, and `head` the commit `base` came from.
    bool git = false, missing = false;
    std::shared_ptr<const std::string> base;
    std::string head;
};
using Map = std::map<std::string, Entry>;

struct Change {
    std::string path;
    std::shared_ptr<const std::string> before, after;  ///< Null when the file did not exist on that side.
};

constexpr uintmax_t kMaxFileBytes = 8 * 1024 * 1024;
constexpr uintmax_t kMaxTotalBytes = 256 * 1024 * 1024;
constexpr size_t kMaxFiles = 5000;

/// Reads the project. In a Git repository only the files that differ from HEAD are read (git status), so there is no
/// walk of the whole tree; elsewhere every file is listed. A file whose size and modification time match `previous` is
/// taken from there instead of being read again. `complete` is set to false when a limit left some files out; those
/// are not tracked.
Map capture(const Workspace& workspace, const Map& previous = {}, bool* complete = nullptr);
/// Whether a capture came from Git: it then holds only the files that differ from HEAD.
bool from_git(const Map& map);
/// A file's content in a capture: its own entry, else (for a Git capture) as HEAD has it, taken from `other`'s base.
/// Null when the file did not exist.
std::shared_ptr<const std::string> content_of(const Map& map, const std::string& path, const Map& other = {});
/// What differs between two captures, in path order.
std::vector<Change> changes(const Map& before, const Map& after);

/// A capture kept on disk: each file's SHA-256, with the contents in the blob store. The test proof uses these to put
/// a change back for a moment and restore it, even after a crash (docs/design/test-proof.md §2).
struct Stored {
    std::string id;
    std::map<std::string, std::string> files;  ///< path → SHA-256
};
/// A short stable name for a project folder: the first 24 hex digits of the SHA-256 of its path.
std::string project_key(const std::string& root);
/// Writes every file's contents to the blob store in `home` and the list to home/snapshots/<project key>/<id>.json.
Stored store(const fs::path& home, const Workspace& workspace, const Map& map);
std::optional<Stored> load(const fs::path& home, const Workspace& workspace, const std::string& id);
/// Removes a stored list (the contents stay in the blob store, which undo shares).
void discard(const fs::path& home, const Workspace& workspace, const std::string& id);
/// A file's contents as a stored capture recorded them, by SHA-256.
std::optional<std::string> content(const fs::path& home, const std::string& hash);
/// Puts each file that differs between the stored captures `from` and `to` as it is in `to`, but only a file that is
/// still exactly as in `from` (a file already as in `to` is left as it is). Returns the files that changed meanwhile,
/// which are left alone.
std::vector<std::string> restore(const fs::path& home, const Workspace& workspace, const std::string& from, const std::string& to);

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

// ---- compaction ------------------------------------------------------------------------------------------------

/// Replaces the older part of a conversation with a summary the model writes, so a long session keeps fitting in the
/// model's context. The messages it replaces are kept in the session's archive; nothing is thrown away.
namespace compaction {

/// Compaction starts by itself when the last request used this share of the model's context.
constexpr double kThreshold = 0.75;
bool needed(const Session& session, int window);
bool needed(int prompt_tokens, int window);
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
/// Summarises everything before the most recent `keep` messages. Returns false when there was nothing to compact.
/// `smaller` asks for a shorter summary in smaller pieces: the retry after a failed compaction (agent-loop.md §17).
bool compact(Session& session, ChatModel& model, size_t keep, const CancelToken& cancel = nullptr, bool smaller = false);
/// When summarizing failed twice: archives the oldest messages without a summary, keeping the newest that fit in
/// about half the context (at least the last `keep`), with a note saying so. Returns false when nothing was archived.
bool keep_newest(Session& session, int window, size_t keep);
/// The note the kept messages start with after keep_newest.
constexpr const char* kKeptNewest = "Earlier steps of this conversation were archived without a summary, because summarizing them failed. Read files again if you need them.";

}  // namespace compaction

}  // namespace mason
