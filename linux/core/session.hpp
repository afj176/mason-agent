// Sessions: the conversation with the model, what the tools did, and what each request changed.
#pragma once
#include <functional>
#include <mutex>
#include <map>
#include <memory>
#include <set>

#include "util.hpp"

namespace mason {

/// What Mason may do without asking.
enum class Permission {
    ReadOnly,        ///< Reads and answers; no edits, no commands.
    ReviewEdits,     ///< Asks before each edit and each command.
    WorkspaceEdits,  ///< Edits apply without asking; commands still ask.
    Auto,            ///< Edits apply and commands run without asking, inside a sandbox limited to the project.
    FullAccess,      ///< Full access: nothing asks (deny rules and project hooks still do); commands run outside the sandbox, with the internet.
};
/// Auto or Full access: the levels that edit and run commands without asking. Everything Auto may do, Full access may do too.
inline bool auto_or_full(Permission permission) { return permission == Permission::Auto || permission == Permission::FullAccess; }
std::string permission_label(Permission permission);
std::string permission_key(Permission permission);
Permission permission_from_key(const std::string& key);

struct ToolCall {
    std::string id, name;
    std::string arguments;  ///< JSON object text, as the model produced it.
    /// The reply stopped inside this call, so it is not run (docs/design/review-fixes.md §6). Known while the step runs only.
    bool cut = false;
};

struct ChatMessage {
    std::string role, content;
    std::vector<ToolCall> tool_calls;
    std::string tool_call_id;
    /// Pictures that go with a chat message, each as a data: address. The model receives them beside the text.
    std::vector<std::string> images = {};
    /// What the model thought before this reply. Kept, and sent back with it, when the model's template keeps it
    /// (docs/design/agent-loop.md §16).
    std::string reasoning = {};
};

struct Activity {
    std::string id = new_id();
    std::string tool, subject;
    std::string state = "running";  ///< running, completed, failed, denied or skipped (a repeat Mason did not run)
    std::string result;
    /// A picture that goes with the activity.
    std::string image = "";
    /// For delegate_task: the helper's card as JSON (helpers::Card), updated while the helper works.
    std::string helper = "";
    /// For a denied step a saved rule refused: "Denied by project rule · git push".
    std::string rule = "";
};

/// Something Mason caught and dealt with during a run: a repaired reply, a stopped loop, a corrected path.
/// `kind` is one of the ledger kinds (caught::kinds()); `activity_id` names the activity it came with, when there is one.
struct Caught {
    std::string kind;
    std::string activity_id = "";
    std::string at = now_iso();
    std::string detail = "";
};

namespace caught {
/// Every ledger kind, in the order the outcome lists them.
const std::vector<std::string>& kinds();
/// The short label a person reads for one entry: "Stopped a loop".
std::string label(const std::string& kind);
/// The count with its words: (2, "loop") → "2 loops stopped".
std::string counted(const std::string& kind, int count);
/// "Mason caught 3: 2 loops stopped, 1 JavaScript error", or empty when nothing was caught.
std::string outcome(const std::vector<Caught>& entries);
/// How many entries of each kind, in kinds() order, leaving out kinds with none.
std::vector<std::pair<std::string, int>> breakdown(const std::vector<Caught>& entries);
}  // namespace caught

/// The model kept asking for the same tool call and got the same result each time, so Mason did not run the last one
/// and stopped the request there. Cleared when the next request starts.
struct RepeatStop {
    std::string tool;     ///< The tool's name, as the model called it; empty when its replies were the same text over and over.
    std::string subject;  ///< What the call was about, as the activity shows it: a path, a command.
    int times = 3;        ///< How many times in a row the model asked, the skipped call included.
    std::string model;    ///< The model that ran, or empty when it is not known.
    bool kept = false;    ///< The request had already changed a file or run a command when Mason stopped it.

    static constexpr const char* kOrigin = "This came from the model, not Mason.";
    /// The tool and subject as the transcript shows them: "write file index.html".
    std::string call() const;
    std::string who() const { return model.empty() ? "The model" : model; }
    /// For the session's detail: "<who> kept repeating <call> with the same result, so Mason stopped it. …"
    std::string detail() const;
    /// Shown under the outcome in the CLI and the app.
    std::string explanation() const;
};

/// How a request ended, saved with the session and cleared when the next request starts. `code` is one of the codes
/// ending_style knows; `kept` is how many files the request changed that are still changed when it ended.
struct RunEnding {
    std::string code;
    int kept = 0;
};

/// How an ending looks, the same in the CLI and the app. `tone` is success, warning, accent, neutral or danger.
struct EndingStyle {
    std::string glyph, tone, headline, cause;
};
/// The one table of endings: done, question, model_loop, model_stuck, step_limit, time_limit, model_dropped, empty_reply,
/// blocked, stopped, model_unavailable and failed. Nothing for an unknown code, so an old session falls back to its state.
std::optional<EndingStyle> ending_style(const std::string& code);
/// Whether Continue resumes a run that ended this way: the step and time limits, a model server that kept dropping, and a
/// model that sent no answer.
inline bool resumable_ending(const std::string& code) { return code == "step_limit" || code == "time_limit" || code == "model_dropped" || code == "empty_reply"; }
/// The line said after an ending's detail, or empty when the ending has none.
std::string ending_hint(const std::string& code, bool terminal = true);

/// One file as it was before a request first touched it, so the request can be undone.
struct FileChange {
    std::string path;
    std::optional<std::string> before;  ///< Empty when the request created the file.
    std::string after;
    /// Set when a side is binary or too large to keep as text; the content is in the blob store under this SHA-256.
    std::string before_blob = "", after_blob = "";
    bool after_missing = false;  ///< A command deleted the file.
    bool by_command = false;     ///< A command, not an edit tool, made the change.
    /// Mason looked at everything in the folder before the command ran, ignored files too, so a file it made is new
    /// (docs/design/review-fixes.md §2). Sessions of Mason 2.38 and earlier don't say so.
    bool noted = false;
    /// Set when someone else wrote the file between two of the request's steps: what it was then, as text or by its name
    /// in the blob store (neither: there was no file). The change begins there, so nothing that takes it back goes past
    /// what the user wrote (docs/design/review-fixes.md §2).
    struct Version {
        std::optional<std::string> text;
        std::string blob = "";
    };
    std::optional<Version> since = std::nullopt;
    /// The user's own step, in the Design tab: what Mason does to the file after it is a change of its own.
    bool yours = false;
    /// The file could be run when it was last taken away, by the request or by an undo: brought back, it can be again.
    bool executable = false;

    /// before_blob of a file whose earlier version could not be read from Git. No blob has this name.
    static constexpr const char* kLost = "lost";
    bool lost() const { return before_blob == kLost; }
    /// The text the change begins with.
    const std::optional<std::string>& from() const { return since ? since->text : before; }
    bool opaque() const { return !(since ? since->blob : before_blob).empty() || !after_blob.empty(); }
    /// Whether the change begins at a file the user saved while the request ran.
    bool from_saved() const { return since && (since->text || !since->blob.empty()) && (since->text != before || since->blob != before_blob); }
    bool created() const { return !before && before_blob.empty(); }
    bool deleted() const { return after_missing; }
    /// Whether this change left the file as this version: its text, or its name in the blob store; neither is no file.
    bool left(const std::string* text, const std::string& blob = "") const;
};

/// A message sent while a request was running. A steering message joins the running request before its next model
/// call, without cancelling anything; a queued one waits until the request completes.
struct FollowUp {
    std::string id = new_id();
    std::string text;
    bool steer = false;
};

/// Something a request showed between its steps that is not an activity (docs/design/live-runs.md): what the model
/// thought ("thinking"), text it wrote before a tool call ("text"), or a step Mason took itself ("check"). `at` is the
/// session activity index it came before, so the thread shows it in the same place after the run as during it.
struct TurnNote {
    std::string kind, text;
    size_t at = 0;
    int seconds = 0;
    std::string state = "";  ///< For a check: "completed", "failed" or kNoteState.
};
/// A check whose end is a muted line with no mark or time, such as "Context compacted · 26K → 14K"
/// (small-model-harness.md §6).
inline constexpr const char* kNoteState = "note";

/// The files a request leaves out of its commit ("Also commit after each run"): they hold uncommitted changes that aren't
/// Mason's (other_changes.hpp).
struct OtherChanges {
    /// By their path from the project, each with the commit that was current when these changes were noticed: a
    /// `git commit` after it that has the file took them in. Nothing when that can't be said, as with a file that was only
    /// staged in part.
    std::map<std::string, std::optional<std::string>> files;
    /// False when the folder was no Git repository when the request began, so nothing in it was uncommitted.
    bool repository = true;
    /// The project was a folder inside the repository. A repository that the request makes of it is another one.
    bool inside = false;
};

struct Turn {
    std::string id = new_id();
    std::string request, answer;
    /// Messages the user sent to steer this request while it ran, in order (docs/design/agent-loop.md §7).
    std::vector<std::string> steering;
    std::vector<FileChange> changes;
    /// What the user changed in the Design tab after this request. It is in the Changes list, but it isn't the request's,
    /// so undoing or rewinding that leaves these files as they are (docs/design/review-fixes.md §2).
    std::vector<FileChange> design = {};
    /// Files whose content could not be read any more after a command (too large, a link, no access), each with what it
    /// was before. They are in no list; Undo compares them with the folder and names the ones that differ
    /// (docs/design/review-fixes.md §2).
    std::vector<FileChange> unread = {};
    bool undone = false;
    /// The place of this request's undo among all undos in the session, counted up; nothing when it is not undone, or when
    /// a version undid it that kept no order (docs/design/review-fixes.md §2).
    std::optional<int> undo_number = std::nullopt;
    size_t first_activity = 0;
    /// Where this request's messages begin in the conversation (turn_places.hpp); nothing in sessions saved before it was
    /// kept.
    std::optional<std::ptrdiff_t> first_message = std::nullopt;
    /// What Mason caught during this request.
    std::vector<Caught> caught;
    /// Steps a stopped loop would have used up to the step limit; 0 when none was stopped.
    int steps_saved = 0;
    /// How many times this request compacted the conversation, and the most prompt tokens one step sent.
    int compactions = 0, peak_prompt_tokens = 0;
    /// Compactions that only cleared old tool results, with no summary (docs/design/run-fixes.md §3).
    int cleared = 0;
    /// The built-in skills Mason added to this request's context (docs/design/harness-like-codex-claude.md §2).
    std::vector<std::string> skills = {};
    /// When the request started and ended (ISO 8601), for "Worked 1m 12s"; empty in sessions saved before they were kept.
    std::string started = "", finished = "";
    /// Thinking, text before tool calls and Mason's own steps (compacting), in the order they happened.
    std::vector<TurnNote> notes = {};
    /// The generation speed of this request's last reply, when its server reported one; it goes on the model's record
    /// when the request ends and is not kept with the session.
    double tokens_per_second = 0;

    /// Nothing when "Also commit after each run" was off, or when Git couldn't say.
    std::optional<OtherChanges> others = std::nullopt;

    /// What the Changes list has of it, in order: its own changes, unless it is undone, and then (`tab`) the user's.
    std::vector<const FileChange*> listed(bool tab = true) const;
    /// Whether an undo has something to put back or to name.
    bool touched_files() const { return !changes.empty() || !unread.empty(); }
    /// Adds what a step did to a file (add_change). The first version the file had in this request stays, so Undo goes
    /// back to that.
    void add(FileChange change);
    /// Adds a file to `unread`. The first version it had in this request stays.
    void add_unread(const FileChange& file);
};

/// What the user decided about one file the session changed: "kept" or "undone", and the fingerprint of Mason's
/// version it was decided on, so a later change to the file asks again.
struct FileDecision {
    std::string path, state, version;
    bool operator==(const FileDecision&) const = default;
};

/// A note on one line of a file. `revision` is the file's SHA-256 when the note was made; a note on a line the
/// request removed (`original`) quotes the old text and is located by its old line number.
/// A note on an element of a design frame (docs/design/design-tools.md §9.1) is the same comment with `selector` set:
/// `path` is the frame, `quote` the element's text (its first 80 characters), `description` how people name the
/// element, and `x`, `y` where it is in the frame.
struct ReviewComment {
    std::string id = new_id();
    std::string path, revision;
    bool original = false;
    int line = 0;
    std::string quote, note;
    std::string selector = "", description = "";
    double x = 0, y = 0;
    bool design() const { return !selector.empty(); }
    bool operator==(const ReviewComment&) const = default;
};

struct MilestoneReceipt {
    std::string id = new_id();
    std::string at = now_iso();
    std::string revision, detail;
    bool manual = false;  ///< True when a person recorded what they saw; false when a workflow passed.
    bool operator==(const MilestoneReceipt&) const = default;
};

/// One step of a saved plan: what it decides, the files it covers, what must come first, and how it is checked
/// (a workflow from mason.workflows.json, or by the user recording what they saw).
struct Milestone {
    std::string id = new_id();
    std::string title, decision;
    std::vector<std::string> files, depends_on;
    std::string workflow;
    std::optional<MilestoneReceipt> receipt;
    bool operator==(const Milestone&) const = default;
};

/// What the model asked the user and is waiting on (docs/design/asks.md): a question from ask_user, with its short
/// answers when it gave them, or an access ask from request_access, whose answers are the access levels. Kept with the
/// session until the next user message.
struct OpenAsk {
    std::string kind = "question";  ///< "question" or "access"
    std::string text;               ///< The question, or for access the reason.
    std::vector<std::string> options = {};
    int recommended = 0;  ///< 1-based; 0 when none is recommended.
    bool access() const { return kind == "access"; }
};

struct Session {
    std::string id = new_id();
    std::string title = "New session";
    std::string workspace;
    /// The project this session is listed under when it works somewhere else: a background run works in its own
    /// worktree, and belongs to the project it was copied from. Empty when that is the workspace itself.
    std::string project = "";
    /// The project the session list shows this session under.
    const std::string& listed_under() const { return project.empty() ? workspace : project; }
    Permission permission = Permission::ReviewEdits;
    bool ask_only = false;
    /// This session's internet choice: "default" (web tools ask, commands offline), "ask", "off", or empty to follow the computer's setting.
    std::string network = "";
    std::string state = "Ready";
    std::string detail;
    std::string updated = now_iso();
    std::vector<ChatMessage> messages;
    std::vector<Activity> activities;
    std::vector<Turn> turns;
    int prompt_tokens = 0;
    /// Set when no summary came, or when the prompt was still large after one: it has to grow to this before another is
    /// asked for. Known while Mason runs only.
    int summary_again_at = 0;
    /// Told to the model with the next request: what the user undid or redid outside the conversation.
    std::string pending_note;
    /// A note Mason suggested with suggest_note in the latest request, until the user keeps or dismisses it.
    std::string suggested_note;
    /// The custom agent whose instructions frame each request, if one is selected.
    std::string agent;
    /// Messages a compaction replaced with a summary, oldest first.
    std::vector<ChatMessage> archived;
    int compactions = 0;
    /// What stands for the messages that the latest compaction took out: the summary, and the list of the newest requests
    /// written after it. It is part of the first message after them, and is kept here for a rewind that takes that
    /// message away.
    struct Earlier {
        std::string summary, requests;
        std::string text() const { return summary + requests; }
    };
    std::optional<Earlier> earlier = std::nullopt;
    /// Follow-ups waiting their turn, oldest first. "/queue" resumes them after a stop.
    std::vector<FollowUp> pending_input;
    /// Comments on lines of the project, sent with the next request.
    std::vector<ReviewComment> comments;
    /// The saved plan, if the user made one.
    std::vector<Milestone> milestones;
    /// The model's working plan from update_plan (docs/design/harness-parity.md §10): steps and their status (pending,
    /// in_progress, completed). Kept through compaction and Continue.
    struct PlanStep {
        std::string step, status;
    };
    std::vector<PlanStep> plan_steps;
    /// Pictures that go with the next request (mason exec -i), as data: addresses. Not saved.
    std::vector<std::string> pending_images;
    /// Set when the latest request ended because the model repeated a tool call.
    std::optional<RepeatStop> repeat_stop;
    /// How the latest request ended; empty while one runs and in sessions saved before endings existed.
    std::optional<RunEnding> ending;
    /// The ask the latest request ended on, until the next user message.
    std::optional<OpenAsk> ask;
    /// How much the model thinks in this session (thinking::choices): off, low, medium or high; empty is Auto.
    std::string reasoning;
    /// Whether the user was asked to switch to a model that reads images. Once per session.
    bool asked_for_images = false;
    /// Whether a long conversation is summarized when the context fills up. Sessions saved before the setting existed are on.
    bool automatic_compaction = true;
    /// Everything Mason caught in this session, oldest first. Each request's own entries are also on its turn.
    std::vector<Caught> caught;
    /// Generation speed of the latest reply, in tokens per second, when the server reported it; 0 when not known.
    double tokens_per_second = 0;
    /// When Mason changes files (docs/design/thread-first.md §5): "ask", "review" or "keep"; empty follows the setting.
    std::string changes_mode = "";
    /// Also commit after each run; empty follows the setting.
    std::string verification;
    std::optional<bool> commit_after_run = std::nullopt;
    /// The files the user kept or undid, one entry per file.
    std::vector<FileDecision> decisions = {};
    /// Project files whose contents go with every request, at most six (file_mentions::kReferenceLimit): the files a
    /// request named as @path. Read fresh for each request.
    std::vector<std::string> references = {};

    /// Set on a session read from the session index (SessionStore::listing): everything but its conversation, activities,
    /// turns, archive and catches is here; SessionStore::load reads the rest. Never saved.
    bool partial = false;
    size_t partial_turns = 0;
    bool partial_untouched = false;
    /// The number of requests, also for a partial session.
    size_t turn_count() const { return partial ? partial_turns : turns.size(); }
};

/// A session nothing has happened in yet: "New session" with no request, activity, follow-up, comment or plan.
bool untouched(const Session& session);
/// The sidebar lists every session but an untouched one, which shows only while it is open on the session screen
/// (`open_id`): leave the new-session screen without sending anything and its row goes away. The session stays on
/// disk, and New session in that project opens it again.
bool listed_in_sidebar(const Session& session, const std::string& open_id);

/// What the end of a session's row in the list says.
enum class RowMark { None, NeedsYou, Working, Review };
/// A session needs the user while its running request asks something (`asking` is that session), while its background run
/// needs an OK (`waiting`), or when its last answer was a question. That goes before everything else: the question shows
/// nowhere but there (docs/design/review-fixes.md §5). `running` is the session whose request runs, or empty.
RowMark row_mark(const Session& session, const std::string& running, const std::string& asking, const std::set<std::string>& waiting, bool review);

json message_json(const ChatMessage& message);
ChatMessage message_from_json(const json& item);
json to_json(const Session& session);
Session session_from_json(const json& value);

/// Adds what a step did to a file to the session's latest request.
void add_change(Session& session, FileChange change);

/// What a finished request has to say besides its check, on one line: what became of "Also commit after each run", for
/// one. Empty when there is nothing, and for a request that ended in another way.
std::string finished_note(const Session& session);

/// What the user changed in a session, to be made in another copy of it (session_changes.hpp).
using SessionChange = std::vector<std::function<void(Session&)>>;

/// Sessions as one JSON file each, written atomically. A session interrupted mid-run is marked so on load; nothing is replayed.
/// Sessions are written on a background thread, newest first: a save replaces any write of the same session still
/// waiting. The list is read from home/session-index.json, which holds each session's summary, so opening Mason does
/// not decode every conversation (docs/design/harness-speed.md §9).
class SessionStore {
public:
    explicit SessionStore(fs::path home = data_home());
    ~SessionStore();
    SessionStore(const SessionStore&) = delete;
    SessionStore& operator=(const SessionStore&) = delete;
    /// Waits until every session saved so far, by any store in this process, is on disk.
    static void flush();
    /// Waits like flush(), then says which writes failed and have not succeeded since; empty when all are on disk.
    static std::string write_errors();
    /// Why the last background write of this session failed, once; empty when it did not. The app shows it after its
    /// next save (a save never throws for it, so a run on another thread is not stopped by a full disk).
    std::string take_write_error(const std::string& id);
    /// Newest first, as the index has them: a session not opened yet is `partial` (its summary only).
    const std::vector<Session>& listing() const { return sessions_; }
    /// The names of the files that can't be read as a session. They stay as they are, and are left out of every list
    /// (docs/design/review-fixes.md §25).
    std::vector<std::string> unreadable() const;
    /// What a list of sessions says about them: "1 session could not be read: NAME.json". Empty when there are none.
    std::string unreadable_words() const;
    /// The whole session, read from disk when only its summary was loaded.
    std::optional<Session> load(const std::string& id);
    /// A store that keeps its sessions in memory only, for a helper's private conversation. It reads nothing from disk.
    static std::unique_ptr<SessionStore> in_memory(fs::path home);
    /// Reads one session from disk again (another process may have written it), or adds it when it is new here.
    std::optional<Session> reload(const std::string& id);

    /// Makes a session this program's to change (docs/design/review-fixes.md §14): false while another program has it
    /// open. It stays so until `leave`, and at the latest until the program ends. Saving a session takes it too.
    bool take(const std::string& id);
    /// Whether this program has it, and whether another one does.
    bool has(const std::string& id) const;
    bool elsewhere(const std::string& id) const;
    /// Leaves every session but these to other programs, once what was saved is on disk. Returns the ones it left.
    std::vector<std::string> leave(const std::set<std::string>& keep = {});
    /// Takes a session and reads it from disk again, as the program that had it before may have changed it. Throws
    /// while another program has it open; nothing when it can't be read.
    std::optional<Session> open(const std::string& id);
    /// The newest session of a folder that no other program has open, opened: with `used` the last one with requests,
    /// otherwise one that waits for its first. `skipped` gets the titles of the newer ones that are open elsewhere.
    std::optional<Session> open_newest(const std::string& workspace, bool used, std::vector<std::string>& skipped);
    const fs::path& home() const { return home_; }
    const fs::path& folder() const { return folder_; }
    /// Newest first, every one whole (each partial one is read now).
    const std::vector<Session>& sessions() const;
    /// The sessions listed under a project: those working in it, and background runs copied from it.
    std::vector<Session> sessions_in(const std::string& workspace) const;
    Session create(const std::string& workspace, Permission permission = Permission::ReviewEdits);
    void save(Session& session);
    void remove(const std::string& id);
    /// The user changed the session while a run works on a copy of its own (docs/design/review-fixes.md §19). The change
    /// is written into what was saved last, and goes into every copy saved until end_run.
    void change_during_run(const Session& before, const Session& after);
    /// The run's copy as the user should see it: with what they changed meanwhile.
    Session with_changes(Session session) const;
    /// The run is over: its copy gets what the user changed meanwhile, and is saved with it.
    void end_run(Session& session);

private:
    SessionStore(fs::path home, bool persist);
    fs::path home_, folder_;
    bool persist_ = true;
    mutable std::vector<Session> sessions_;
    /// The latest saved copy of each session: kept for a store in memory, shared with the writer otherwise.
    std::map<std::string, std::shared_ptr<const Session>> kept_;
    mutable std::map<std::string, std::weak_ptr<const Session>> recent_;
    mutable std::set<std::string> unreadable_;
    /// A session that can't be read is listed no more, and its file is named when it is there. Called with lock_ held.
    void leave_out(const std::string& id) const;
    /// The whole session for `stub`, from the latest save or from disk. Called with lock_ held.
    std::optional<Session> whole(const Session& stub) const;
    std::optional<Session> read_again(const std::string& id, bool interrupted);
    fs::path lock_file(const std::string& id) const { return folder_ / (id + ".lock"); }
    bool running_elsewhere(const Session& session) const;
    /// What the user changed in the sessions runs work on, oldest first.
    std::map<std::string, std::vector<SessionChange>> meanwhile_;
    /// Saves this copy as it is. Called with lock_ held.
    void write(Session& session);
    /// The app saves from the engine thread and the main thread; saving, creating and removing take this lock.
    mutable std::mutex lock_;
};

}  // namespace mason
