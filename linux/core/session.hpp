// Sessions: the conversation with the model, what the tools did, and what each request changed.
#pragma once
#include <mutex>
#include <map>
#include <memory>

#include "util.hpp"

namespace mason {

/// What Mason may do without asking.
enum class Permission {
    ReadOnly,        ///< Reads and answers; no edits, no commands.
    ReviewEdits,     ///< Asks before each edit and each command.
    WorkspaceEdits,  ///< Edits apply without asking; commands still ask.
    Auto,            ///< Edits apply and commands run without asking, inside a sandbox limited to the project.
};
std::string permission_label(Permission permission);
std::string permission_key(Permission permission);
Permission permission_from_key(const std::string& key);

struct ToolCall {
    std::string id, name;
    std::string arguments;  ///< JSON object text, exactly as the model produced it.
};

struct ChatMessage {
    std::string role, content;
    std::vector<ToolCall> tool_calls;
    std::string tool_call_id;
    /// Pictures that go with a chat message, each as a data: address. The model receives them beside the text.
    std::vector<std::string> images = {};
};

struct Activity {
    std::string id = new_id();
    std::string tool, subject;
    std::string state = "running";  ///< running, completed, failed, denied or skipped (a repeat Mason did not run)
    std::string result;
    /// A picture that goes with the activity: the screenshot a visual check looked at.
    std::string image = "";
    /// For a visual check: the verdict (yes, no, unsure, or empty when no model looked) and the record key of the model that judged.
    std::string verdict = "", judge = "";
    /// For delegate_task: the helper's card as JSON (helpers::Card), updated while the helper works.
    std::string helper = "";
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
    std::string tool;     ///< The tool's name, as the model called it.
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
/// The one table of endings: done, unverified, question, model_loop, model_stuck, step_limit, time_limit, blocked,
/// stopped, model_unavailable and failed. Nothing for an unknown code, so an old session falls back to its state.
std::optional<EndingStyle> ending_style(const std::string& code);
/// Whether Continue resumes a run that ended this way: the step and time limits, and a model server that kept dropping.
inline bool resumable_ending(const std::string& code) { return code == "step_limit" || code == "time_limit" || code == "model_dropped"; }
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

    bool opaque() const { return !before_blob.empty() || !after_blob.empty(); }
    bool created() const { return !before && before_blob.empty(); }
    bool deleted() const { return after_missing; }
};

/// A message sent while a request was running. A steering message joins the running request before its next model
/// call, without cancelling anything; a queued one waits until the request completes.
struct FollowUp {
    std::string id = new_id();
    std::string text;
    bool steer = false;
};

/// What Mason itself found when it ran the project's `verify` workflow around a request that changed files.
/// The model does not write this; it is the result of the command.
struct Verification {
    std::string workflow, command;
    /// passed, fixed (failed before, passes now), regression (passed before, fails now), failingBefore (failed before
    /// and still fails), failed (fails, with nothing from before to compare), or notRun (Mason was not allowed to run it).
    std::string verdict;
    std::optional<int> exit_code, baseline_exit_code;
    std::string output;  ///< The end of the output of the run after the changes, or why it was not run.
    int repairs = 0;     ///< How many times the model was handed a regression to repair.
    std::string summary() const;
};

/// A check Mason worked out from a request. `kind` is document_text, browser_heading, browser_text, browser_click,
/// browser_canvas (a visible canvas draws at least two colours) or browser_flow; for a flow, `steps` holds each step as op, target, value.
struct DerivedCheck {
    int unit = 0;  ///< The requirement this checks, numbered from 1 in the order the request states them.
    std::string feature, kind, path, target, expected;
    std::vector<std::vector<std::string>> steps;
    std::string application;
};

struct DerivedResult {
    DerivedCheck check;
    std::string state;  ///< passed, failed, or notRun (no browser on this computer)
    std::string detail;
};

/// What Mason found when it checked a request's requirements itself. The model does not write this.
struct DerivedReceipt {
    std::vector<DerivedResult> results;
    std::vector<std::string> unverified;  ///< Requirements Mason had no way to check.
    int repairs = 0;                      ///< How many times the model was handed a failed check to fix.
    /// Requirements a model that reads images looked at on the page and agreed with, so they count as checked "by looking".
    std::vector<std::string> looked = {};
};

/// What one test showed in the before-and-after test proof (docs/design/test-proof.md §3). `verdict` is proven, new,
/// doesnt-prove, broke, fails, already-failing or flaky; `before` is "failed", "passed", "missing" or "".
struct ProofTest {
    std::string suite, id, verdict, message;
    std::optional<std::string> file;
    std::string before = "";
};

/// One suite's runs. `problem` says why the after run could not be used; `before_problem` why the before run could not.
struct ProofSuite {
    std::string key, name, folder, command, reader;
    bool compared_before = false;
    int still_passing = 0, uncompared = 0;
    std::string problem = "", before_problem = "";
};

/// The before-and-after test proof of a request: the project's own suites, run on the change and on the original source.
struct TestProofResult {
    std::vector<ProofSuite> suites;
    std::vector<ProofTest> tests;
    /// Files someone changed while Mason had the original code back; they were left as they were.
    std::vector<std::string> conflicts;
    bool only_tests_changed = false;

    std::vector<ProofTest> blocking() const {
        std::vector<ProofTest> found;
        for (const ProofTest& test : tests) {
            if (test.verdict == "broke" || test.verdict == "fails") found.push_back(test);
        }
        return found;
    }
    int proven() const {
        int count = 0;
        for (const ProofTest& test : tests) count += test.verdict == "proven";
        return count;
    }
};
/// The proof as a session saves it, in the same camelCase fields as Windows.
json test_proof_json(const TestProofResult& proof);
TestProofResult test_proof_from_json(const json& saved);

/// Something a request showed between its steps that is not an activity (docs/design/live-runs.md): what the model
/// thought ("thinking"), text it wrote before a tool call ("text"), or a check Mason ran itself ("check"). `at` is the
/// session activity index it came before, so the thread shows it in the same place after the run as during it.
struct TurnNote {
    std::string kind, text;
    size_t at = 0;
    int seconds = 0;
    std::string state = "";  ///< For a check: "completed" or "failed".
};

struct Turn {
    std::string id = new_id();
    std::string request, answer;
    /// Messages the user sent to steer this request while it ran, in order (docs/design/agent-loop.md §7).
    std::vector<std::string> steering;
    std::vector<FileChange> changes;
    bool undone = false;
    size_t first_activity = 0;
    /// Set when the project has a `verify` workflow and the request changed files.
    std::optional<Verification> verification;
    /// Set in Auto when Mason worked out checks from the request and ran them itself.
    std::optional<DerivedReceipt> checks;
    /// How many checks Mason planned for this request; set before the work starts, so an ending can say they never ran.
    int planned_checks = 0;
    /// The before-and-after test proof for this request (docs/design/test-proof.md), when the project has tests.
    std::optional<TestProofResult> test_proof;
    /// What Mason caught during this request.
    std::vector<Caught> caught;
    /// Steps a stopped loop would have used up to the step limit; 0 when none was stopped.
    int steps_saved = 0;
    /// How many times this request compacted the conversation, and the most prompt tokens one step sent.
    int compactions = 0, peak_prompt_tokens = 0;
    /// When the request started and ended (ISO 8601), for "Worked 1m 12s"; empty in sessions saved before they were kept.
    std::string started = "", finished = "";
    /// For-you-to-try items the user tried and said look right (docs/design/thread-first.md §3).
    std::vector<std::string> looked_right = {};
    /// Thinking, text before tool calls and Mason's own checks, in the order they happened.
    std::vector<TurnNote> notes = {};
};

/// What the user decided about one file the session changed: "kept" or "undone", and the fingerprint of Mason's
/// version it was decided on, so a later change to the file asks again.
struct FileDecision {
    std::string path, state, version;
};

/// A note on one line of a file. `revision` is the file's SHA-256 when the note was made; a note on a line the
/// request removed (`original`) quotes the old text and is located by its old line number.
struct ReviewComment {
    std::string id = new_id();
    std::string path, revision;
    bool original = false;
    int line = 0;
    std::string quote, note;
};

/// A window of another app, as the user attached it to a session.
struct DesktopWindow {
    int pid = 0;
    std::string app, title;
};

struct MilestoneReceipt {
    std::string id = new_id();
    std::string at = now_iso();
    std::string revision, detail;
    bool manual = false;  ///< True when a person recorded what they saw; false when a workflow passed.
};

/// One step of a saved plan: what it decides, the files it covers, what must come first, and how it is checked
/// (a workflow from mason.workflows.json, or by the user recording what they saw).
struct Milestone {
    std::string id = new_id();
    std::string title, decision;
    std::vector<std::string> files, depends_on;
    std::string workflow;
    std::optional<MilestoneReceipt> receipt;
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
    /// Told to the model with the next request: what the user undid or redid outside the conversation.
    std::string pending_note;
    /// A note Mason suggested with suggest_note in the latest request, until the user keeps or dismisses it.
    std::string suggested_note;
    /// The custom agent whose instructions frame each request, if one is selected.
    std::string agent;
    /// Messages a compaction replaced with a summary, oldest first.
    std::vector<ChatMessage> archived;
    int compactions = 0;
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
    /// The window of another app the user attached, which Mason may read and, with approval, operate.
    std::optional<DesktopWindow> desktop;
    /// Set when the latest request ended because the model repeated a tool call.
    std::optional<RepeatStop> repeat_stop;
    /// How the latest request ended; empty while one runs and in sessions saved before endings existed.
    std::optional<RunEnding> ending;
    /// The ask the latest request ended on, until the next user message.
    std::optional<OpenAsk> ask;
    /// The reasoning level sent with this session's requests (off, low, medium, high); empty leaves it to the server.
    std::string reasoning;
    /// Whether a long conversation is summarized when the context fills up. Sessions saved before the setting existed are on.
    bool automatic_compaction = true;
    /// Everything Mason caught in this session, oldest first. Each request's own entries are also on its turn.
    std::vector<Caught> caught;
    /// Generation speed of the latest reply, in tokens per second, when the server reported it; 0 when not known.
    double tokens_per_second = 0;
    /// When Mason changes files (docs/design/thread-first.md §5): "ask", "review" or "keep"; empty follows the setting.
    std::string changes_mode = "";
    /// Also commit after each run; empty follows the setting.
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

json message_json(const ChatMessage& message);
ChatMessage message_from_json(const json& item);
json to_json(const Session& session);
Session session_from_json(const json& value);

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
    /// The whole session, read from disk when only its summary was loaded.
    std::optional<Session> load(const std::string& id);
    /// A store that keeps its sessions in memory only, for a helper's private conversation. It reads nothing from disk.
    static std::unique_ptr<SessionStore> in_memory(fs::path home);
    /// Reads one session from disk again (another process may have written it), or adds it when it is new here.
    std::optional<Session> reload(const std::string& id);
    const fs::path& home() const { return home_; }
    const fs::path& folder() const { return folder_; }
    /// Newest first, every one whole (each partial one is read now).
    const std::vector<Session>& sessions() const;
    /// The sessions listed under a project: those working in it, and background runs copied from it.
    std::vector<Session> sessions_in(const std::string& workspace) const;
    Session create(const std::string& workspace, Permission permission = Permission::ReviewEdits);
    void save(Session& session);
    void remove(const std::string& id);

private:
    SessionStore(fs::path home, bool persist);
    fs::path home_, folder_;
    bool persist_ = true;
    mutable std::vector<Session> sessions_;
    /// The latest saved copy of each session: kept for a store in memory, shared with the writer otherwise.
    std::map<std::string, std::shared_ptr<const Session>> kept_;
    mutable std::map<std::string, std::weak_ptr<const Session>> recent_;
    /// The whole session for `stub`, from the latest save or from disk. Called with lock_ held.
    std::optional<Session> whole(const Session& stub) const;
    /// The app saves from the engine thread and the main thread; saving, creating and removing take this lock.
    mutable std::mutex lock_;
};

}  // namespace mason
