// The agent loop: ask the model, run the tool it calls, hand the result back, until it answers in text.
#pragma once
#include <atomic>
#include <deque>
#include <chrono>
#include <algorithm>
#include <future>
#include <map>
#include <set>
#include <mutex>
#include "language.hpp"
#include "computer.hpp"
#include "design.hpp"
#include "harness.hpp"
#include "mcp.hpp"
#include "network.hpp"
#include "question_line.hpp"
#include "web.hpp"
#include "policy.hpp"
#include "saved_rules.hpp"
#include "tools.hpp"
#include "hooks.hpp"
#include "imports.hpp"
#include "model.hpp"
#include "run_answers.hpp"
#include "shell.hpp"

namespace mason {

struct ApprovalRequest {
    std::string tool, title, detail;
    std::string subject;  ///< What an always-allow rule would match: the command text or the file path.
    /// A question with its own answers instead of Allow / Decline, such as the sandbox question (Run outside the
    /// sandbox, Allow internet for this project, Keep blocked). The app or terminal shows one button per choice,
    /// stores the chosen index in `chosen` and answers true, or answers false for the last choice. No always-allow rule.
    std::vector<std::string> choices = {};
    std::shared_ptr<int> chosen = nullptr;
    /// For a command (small-model-harness.md §4): the card's heading ("Run this command?", or "Run outside the
    /// sandbox?"), with `title` the command as the model wrote it and the first line of `detail` the shell and the
    /// folder ("bash · in src"). Empty for everything else, which is headed "Review <tool>".
    std::string heading = "";
    /// Computer use's ask (computer-use.md, board A): the app's icon, an icon-theme name or a PNG path, or empty.
    std::string icon = "";
    /// For kReadImages: the model the request carries on with, once the user switched and it is ready.
    std::shared_ptr<std::optional<ModelEndpoint>> switched = nullptr;
    /// What it is about to the letter, where the subject does not say it all: an edit's file and text, a command and its
    /// folder, a call and its arguments. An answer holds for exactly this (docs/design/review-fixes.md §8).
    std::string exact = "";
    /// The ask's tool when the model in use can't read a picture a step needs. `detail` names what it would look at.
    static constexpr const char* kReadImages = "read_images";
    /// For the saved rules (docs/design/review-fixes.md §1): a command as its shell reads it, and the files an edit touches.
    std::optional<saved_rules::Command> command = std::nullopt;
    std::vector<std::string> files = {};
    /// What "Always allow…" would save. Nothing when no rule could answer for this request; then it is not offered.
    std::optional<std::string> offer = std::nullopt;
    /// Whether nobody needs the answer any more: the request was stopped, or the command that wanted to reach a site has
    /// ended. Whoever shows the question takes it away then (docs/design/review-fixes.md §16).
    std::function<bool()> over = nullptr;
    /// Which of the questions a program shows this is, so that an answer reaches the one it was given to (OpenQuestion).
    size_t number = 0;
};

/// The ask's words for a command (small-model-harness.md §4), the same as Windows.
namespace command_ask {
inline constexpr const char* kHeading = "Run this command?";
/// "bash · in src": the shell's name (nothing for run_command, which runs the program itself) and the folder relative to the project, or the
/// project folder's name when it runs there.
std::string where(const std::string& shell, const std::string& root, const std::string& folder);
/// A program and its arguments as one line a person reads: quoted only where needed.
std::string line(const std::string& program, const std::vector<std::string>& arguments);
}  // namespace command_ask

/// Where a running request stands, for the live strip beside the context counter.
struct RunProgress {
    int caught = 0;                       ///< Entries on this request's "Mason caught" ledger.
    double tokens_per_second = 0;         ///< Of the latest reply, when the server reported it.
    int prompt_tokens = 0, window = 0;    ///< Context used by the latest request, and the model's window (0 when unknown).
    /// "Mason caught 2", "41.2 tok/s", "8.1K / 32K": the parts that are known.
    std::vector<std::string> strip() const;
};

struct AgentEvent {
    /// Helper: a helper (delegate_task) moved on; `activity` is the parent's delegate_task call with its card updated.
    /// Reasoning: thinking text as it streams. ModelCallStarted: a model call begins (`text` is its purpose: "step",
    /// "planning", "compaction"), so the next text is a new item. ToolCallStarted: a tool call's name arrived
    /// (`text`), at `index` of the reply, before its arguments. ToolArgs: its arguments so far (`bytes`, `lines`, and
    /// `text`, their first bytes). Check: a step Mason takes itself, such as compacting (`id`, `text` its label, `state` running/completed/failed).
    /// Discarded: the reply streaming now was thrown away, so what it showed goes too.
    /// Steered: a steering message joined the running request (`text`), before its next model call.
    /// Computer: Mason is using an app (`text`, its name) or has stopped using the computer (`text` empty), for the strip
    /// "Mason is using Paint · Esc to stop" and the CLI's status line (docs/design/computer-use.md §4.5).
    enum class Kind { Text, ActivityStarted, ActivityFinished, Status, FollowUp, Caught, Progress, Helper, Reasoning, ModelCallStarted, ToolCallStarted, ToolArgs, Check, Plan, Steered, Computer, Discarded } kind;
    std::string text;
    Activity activity;
    /// For FollowUp: the session as the previous request left it; `text` is the follow-up about to run.
    std::shared_ptr<const Session> session = nullptr;
    /// For Caught: the ledger entry Mason just recorded.
    Caught caught = {};
    /// For Progress, and with Caught: where the request stands.
    RunProgress progress = {};
    /// For ToolCallStarted and ToolArgs.
    size_t index = 0, bytes = 0, lines = 0;
    /// For Check.
    std::string id = "", state = "";
};

/// The answers a user saved for one project. They only skip the prompt or refuse; they never widen the sandbox. What a
/// rule answers for is in saved_rules.hpp; one for a workflow or a server's tool answers for its own tool only. A rule with
/// `allow` false refuses and wins (saved as "allow": false).
/// When their file can't be read there are none, so none allows anything, and it is never written over
/// (docs/design/review-fixes.md §1, §26).
class ApprovalRules {
public:
    using Rule = saved_rules::Rule;
    /// `what` is what the file holds, for the words when it can't be read.
    ApprovalRules(const fs::path& home, const std::string& workspace, const std::string& what = "This project's saved rules");
    const std::vector<Rule>& rules() const { return rules_; }
    /// Where the rules are listed: "This project's saved rules could not be read: 1f2e.json." Empty when they could.
    std::string problem() const { return problem_; }
    /// The same where a run starts, with what follows from it.
    std::string warning() const;
    static constexpr const char* kUnheld = "Rules that refuse don't apply until it is put right.";
    /// Throws, naming the file, when it can't be read.
    void may_change();
    /// The folder with every project's rules.
    static fs::path folder(const fs::path& home) { return home / "approval-rules"; }
    /// What the rules say about a request, and what "Always allow…" would save for it. The files of an edit are looked up
    /// in `folder`, which is the project's own unless the run works in a copy. A command given only as text can be refused
    /// but not allowed: nothing says how it is read.
    saved_rules::Verdict judge(const ApprovalRequest& request, const std::string& folder = "") const;
    bool allows(const std::string& tool, const std::string& subject) const;
    /// Keeps a rule and returns it as it is kept; it takes the place of one for the same thing. Throws Error when the text
    /// can't be a rule.
    Rule add(const std::string& tool, const std::string& prefix, bool allow = true);
    void remove(size_t index);
    /// These take the place of all there are, each as it is.
    void replace(std::vector<Rule> rules);
private:
    void persist() const;
    std::string workspace_, what_, problem_;
    fs::path file_;
    std::vector<Rule> rules_;
};

struct UndoResult {
    std::vector<std::string> restored, skipped;
    std::string kept;  ///< The files that could not be put back, each with the reason: "a.txt (its version can't be read from Git)".
    std::string saved;  ///< "a.txt went back to the version you saved during the run.", or nothing.
};


class Agent {
public:
    /// The step limit (docs/design/harness-like-codex-claude.md §1): none by default for every run, watched or not (the
    /// app, interactive mason, background agents, helpers, schedules, mason exec), as in Claude Code and Codex. The user
    /// may set 1–500. 0 is no limit.
    static constexpr int kMinActionLimit = 1, kMaxActionLimit = 500;
    /// The old default, 200, saved by earlier versions though the user never chose it.
    static constexpr int kOldDefaultLimit = 200;
    /// The saved choice as a limit: 0 (nothing saved) is no limit, and so is exactly 200, the old default the user
    /// never chose; anything else is kept within 1–500.
    static int step_limit(int saved) {
        if (saved <= 0 || saved == kOldDefaultLimit) return 0;
        return std::clamp(saved, kMinActionLimit, kMaxActionLimit);
    }
    /// What the model reads at the end of a step's context when a limit applies (§1), or nothing when none does:
    /// "Limits: step 37 of 200 · 4 of 10 minutes." and, from 90% of either, the sentence kCloseToLimit after it.
    /// `steps` 0 is no step limit; `limit` 0 is no time limit; `used` is the time the request has worked.
    static std::string limits_line(int step, int steps, std::chrono::milliseconds used, std::chrono::milliseconds limit);
    static constexpr const char* kCloseToLimit = "Close to the limit: finish the current part and summarise what is left.";
    /// How many times one step is asked again when the model server drops it (§2), and the unit of the waits between
    /// (1, 2, 4, 8, 16 of them). Tests make the unit small.
    static constexpr int kModelRetries = 5;
    std::chrono::duration<double> retry_unit = std::chrono::seconds(1);
    /// How many model steps one request may take before it pauses at the step limit; 0 is no limit, the default (§1).
    /// Callers set it with step_limit(saved). Tests make it small.
    int action_limit = 0;
    /// What resumes a request paused at its step or time limit, with a fresh step budget: the Continue button and /continue.
    static constexpr const char* kContinue = "/continue";
    /// How long one request may run before Mason pauses it, like a stop, at its time limit (docs/design/agent-loop.md
    /// §8). Zero, the default, is no limit; Settings can set one. Time spent waiting for the user never counts.
    std::chrono::milliseconds time_limit = std::chrono::milliseconds(0);
    /// The saved choice in minutes as a limit: 0 (nothing saved) is no limit, anything else is kept within 1–1440.
    static std::chrono::milliseconds time_limit_for(int minutes) { return minutes <= 0 ? std::chrono::milliseconds(0) : std::chrono::minutes(std::min(minutes, 1440)); }
    /// Nobody is watching this run (mason exec, a background or scheduled run): a question is answered with
    /// kNobodyToAsk and the run carries on (docs/design/agent-loop.md §12).
    bool unattended = false;
    /// Whether the request, or the session's last three, is about a web page: only then is check_page offered (§5).
    static bool about_a_page(const std::string& request, const Session& session);
    /// What enable_tools answers: the group's tools with their definitions as JSON, one a line. The tool list itself never
    /// changes during a run (docs/design/agent-loop.md §15), so the definitions come back as the call's result.
    static std::string loaded_text(const std::string& group, const std::vector<ToolSpec>& specs);
    /// view_design's description, word for word (docs/design/design-tools.md §9.2).
    static constexpr const char* kViewDesignDescription = "Render a design frame from design/ in a sandboxed browser and look at it: returns a picture (if you read images) or a description, plus console errors and anything that overflows the frame. Use it on every frame you write before you finish.";
    /// Variants (design-tools.md §4.5): runs one helper per variant on the same model, started by the host rather than
    /// the model, as one request of the session that the thread shows like any other with its helpers' steps.
    void run_variants(Session& session, const std::string& frame, int count, const std::string& direction, const CancelToken& cancel = nullptr);
    static constexpr const char* kNobodyToAsk ="No one can answer during this run; decide yourself and say what you assumed.";
    /// Added to an answer the output limit cut off (docs/design/agent-loop.md §17).
    static constexpr const char* kSummaryCutShort = "(The closing summary was cut short by the model's output limit. The work above is kept.)";
    /// docs/design/review-fixes.md §7: what the model reads after an empty reply, and what the run says after the third in a row.
    static constexpr const char* kEmptyReply = "Your reply was empty. Continue the request with a tool call, or answer in plain text.";
    static constexpr const char* kEmptyReplies = "The model sent an empty reply three times.";
    /// The result of each call after the one that stopped a batch (refused, unreadable, declined or waiting for the user).
    static constexpr const char* kNotRunInBatch = "Not run: Mason stopped this batch at an earlier call in the same response (it was refused, could not be read, was declined or needs the user). Call it again if it is still needed.";
    /// docs/design/harness-like-codex-claude.md §3: a call under a name that is accepted but not offered, as the offered
    /// tool's call when it does exactly that tool's job (read_lines → read_file with offset and limit, apply_edits →
    /// edit_file with edits, create_file and replace_file → write_file, run_shell → run_command, search_text →
    /// search_files, check_page → browse_page with steps). Other calls come back as they are; apply_patch, create_directory,
    /// navigate_code, repository_map, inspect_symbol and the older forms of run_command and browse_page keep their own
    /// way of running, with the offered name on their step line.
    static ToolCall as_offered(const ToolCall& call);
    /// One run of an identical call in a row: what it returned, and whether it was a poll that really waited.
    struct StreakEntry {
        std::string result;
        bool waited = false;
    };
    /// How many of the last identical calls in a row returned exactly the same thing, none of them a poll that waited
    /// (§5): 0 for none, 1 for a call whose result differs from the one before. A changed result is progress; a poll
    /// that waited is patience.
    static int repeats(const std::vector<StreakEntry>& streak);
    /// §5: the identical call that gets the note (the 3rd), and the one that asks the user or ends an unattended run (the 5th).
    static constexpr int kLoopNote = 3, kLoopAsk = 5;
    /// The note on the result of the 3rd (and 4th) identical call: "You have made this exact call 3 times with the same
    /// result. Try a different approach, or ask the user."
    static std::string loop_note(int times);
    /// The question at the 5th: "The model keeps repeating read_file app.js." with kKeepGoing and kStopLoop.
    static std::string loop_question(const std::string& step);
    static constexpr const char* kKeepGoing = "Keep going";
    static constexpr const char* kStopLoop = "Stop";
    /// What a skipped re-read of something unchanged adds to the earlier result it gives back.
    static constexpr const char* kSkippedReread = "[Mason: nothing in the workspace has changed since you made this exact call earlier, so this is that result again; the call was not run. Use what you have, make the change, or finish.]";
    /// Tools that only look at the workspace. Repeating one with nothing changed in between cannot make progress.
    static inline const std::set<std::string> kReadOnlyTools = {"read_file", "open_file", "list_files", "search_files", "search_next", "read_lines"};
    /// Added to the second unchanged result of a read made earlier (not back to back) since the workspace last changed.
    static constexpr const char* kUnchangedReadWarning = "[Mason: you already made this exact call earlier and nothing in the workspace has changed since, so this is the same result. Use what you have, make the change, or finish. Mason will not run this call a third time until something changes.]";
    /// True when text for a source file has no real line breaks but several literal \n sequences followed by indentation
    /// or a tag: the model escaped its newlines twice, and writing it would put "\n" text into the file.
    static bool escaped_twice(const std::string& path, const std::string& text);
    static constexpr const char* kEscapedTwiceMessage = "Not written: this text has no real line breaks but contains literal \\n sequences, so its newlines were escaped twice. The page would show \"\\n\" and stop reading the CSS. Send the same text again with real line breaks (a single \\n in the JSON string, not \\\\n).";
    using Approve = std::function<bool(const ApprovalRequest&)>;
    using Emit = std::function<void(const AgentEvent&)>;

    /// What a run says when the project's saved rules can't be read; empty when they can.
    static std::string rules_unread(const Session& session, const fs::path& rules_home);

    /// `emit` is called on the thread that calls `run`. `approve` is asked one question at a time, and comes from another
    /// thread when a command that runs wants to reach a site. `rules_home` is the data folder with what the user set up
    /// (policy, saved rules, trust, tools, servers, skills, notes and everything else in Settings), when the session is kept
    /// in another one.
    Agent(SessionStore& store, ChatModel& model, Approve approve, Emit emit, const fs::path& rules_home = {});
    ~Agent();

    static const std::vector<ToolSpec>& tools();
    /// About how many tokens a new code session's instructions and tool definitions take: the system prompt and the
    /// tools every step is sent, counted like the context meter (compaction::estimate_tokens). The coding floor is
    /// four times this (docs/design/models-page.md, sizes::coding_floor).
    static int instructions_tokens();
    /// Offered only when the user has registered an MCP server, so sessions without one keep a short tool list.
    static const std::vector<ToolSpec>& mcp_tools();
    /// Tools beyond the basic file and shell ones. Which of them a request is offered depends on the session and the project.
    static std::vector<ToolSpec> extra_tools(const Session& session, const Workspace& workspace, bool presents = false, const fs::path& home = data_home());
    /// Set by an app that can show things to the user: a file at a line ("file") or a project page ("page").
    /// Hooks run only inside the sandbox. Tests on a computer without one turn this off.
    void set_hooks_need_sandbox(bool needed) { hooks_need_sandbox_ = needed; }
    /// The relay this session's sandboxed commands may use, or nothing when they have no network. For tests.
    NetworkRelay* relay_for(const Session& session) { return relay(session); }
    /// For tests: how web_fetch and web_search resolve names and read pages, instead of the network.
    void set_web(web::Resolve resolve, web::Fetch fetch) { web_resolve_ = std::move(resolve); web_fetch_ = std::move(fetch); }
    void set_presenter(std::function<void(const std::string& kind, const std::string& path, int line)> present) { present_ = std::move(present); }
    /// What sees the screen and makes the input for computer use. Left unset, it is this computer's (X11 or Wayland).
    void set_computer(std::shared_ptr<computer::Driver> driver) { computer_ = std::move(driver); }
    /// Where screenshots are saved (the CLI's .mason/out). Left unset, a folder of the session in Mason's data folder.
    void set_computer_shots(const fs::path& folder) { computer_shots_ = folder; }
    /// For tests: whether the coding model reads images, instead of asking its server.
    std::optional<bool> reads_images_override;
    /// Set where a person is there to answer: a step that needs a picture the model can't read asks once per session
    /// whether to switch to a model that can (docs/design/models-page.md).
    bool offers_model_switch = false;
    /// The computer use tools a session is offered (docs/design/computer-use.md §11.2): none while it is off.
    static std::vector<ToolSpec> computer_tools(const Session& session, const fs::path& home, bool available);
    /// True when no background job from the last request is still held.
    bool jobs_empty() { return jobs_.empty(); }
    static constexpr size_t kFollowUpLimit = 16;
    /// How many times what Mason has when the model stops (language-server errors, a failed hook) goes
    /// back to the model in one request: all of it together, once (docs/design/agent-loop.md §2).
    static constexpr int kRepairLimit = 1;
    /// How many questions delegate_readonly answers in one request.
    static constexpr int kReadOnlyBudget = 4;
    /// Set on a helper's own engine: 1. A helper is never offered delegate_task, so helpers do not start helpers.
    int depth() const { return depth_; }
    /// Runs a request, then any follow-ups sent while it ran. "/queue" resumes follow-ups left from an earlier stop.
    /// A queued follow-up runs only after a request that completed; a steering one runs whatever happened.
    /// The session is saved after every step, so an interruption loses nothing that already happened.
    void run(Session& session, const std::string& request, const CancelToken& cancel = nullptr);
    /// Adds a message while a request is running; safe to call from another thread. A steering message is added before
    /// the next model call without cancelling what is running (docs/design/agent-loop.md §7); otherwise the message is
    /// queued until the request completes.
    void send_while_running(const std::string& text, bool steer);
    /// What the model reads before a steering message.
    static constexpr const char* kSteerLead = "The user added this while you were working:\n";

    /// Puts back every file the latest request changed, whether an edit tool or a command changed it. A file changed
    /// again since is left alone and reported. Returns nothing when there is no such request.
    static std::optional<UndoResult> undo_latest(Session& session, SessionStore& store, bool redo = false);
    /// Sends the conversation's Thinking choice with the requests of `model` (docs/design/models-page.md): a level for
    /// every request, or Auto: the model thinks on Mason's planning calls and skips it on tool-call steps when it
    /// declares that it thinks, and is left alone otherwise and at Plan, where every step is planning. Decided once
    /// for a request, so the prompt the server cached stays valid from step to step.
    static void apply_thinking(const std::string& level, bool declares, bool planning_only, ChatModel& model);
    /// A tool call without a result would make the next request invalid for the model, so calls that were cut short are closed.
    static void close_open_calls(Session& session);

private:
    /// Why this request's files don't go into a commit ("Also commit after each run"), as a clause; empty when they do.
    std::string held_back_;
    void run_turn(Session& session, const std::string& request, const CancelToken& cancel);
    std::string perform(const ToolCall& call, const Workspace& workspace, Session& session, const CancelToken& cancel);
    /// delegate_task: runs a helper with the same model, a fresh context and edits only to the listed files, and
    /// returns its report. `activity` is the call's own activity, whose card is updated as the helper works.
    std::string run_helper(const json& arguments, const Workspace& workspace, Session& session, Activity& activity, size_t slot, const CancelToken& cancel);
    /// delegate_readonly: one question about named files, answered in a separate context with checked citations.
    std::string ask_readonly(const json& arguments, const Workspace& workspace, const CancelToken& cancel);
    int depth_ = 0;
    /// The session a helper works for. Its request keeps the list of files with other changes (Turn::others).
    Session* works_for_ = nullptr;
    /// A helper's files: the only ones it may edit. Empty for a run that is not a helper.
    std::vector<std::string> scope_;
    /// A helper's system prompt, in place of the usual one.
    std::string helper_prompt_;
    /// delegate_readonly questions asked in the request in progress.
    int readonly_asked_ = 0;
    /// The tools for this request: the built-in ones, the extra ones that fit the session and the project, and the
    /// MCP tools when a server is registered.
    std::vector<ToolSpec> offered_tools(const Session& session, const Workspace& workspace, const CancelToken& cancel) const;
    /// Carries out one of the extra tools. Returns nothing when the tool is not one of them; otherwise the state and the result.
    std::optional<std::pair<std::string, std::string>> perform_extra(const ToolCall& call, const json& arguments, const Workspace& workspace, Session& session, const CancelToken& cancel);
    bool allowed(const ApprovalRequest& given, Session& session);
    /// The same for a question of a helper's, which waits in this request's line.
    bool allowed_for_helper(const ApprovalRequest& request, Session& session);
    /// What answers an ask without the user (docs/design/access.md): a saved rule (a deny rule first), then Full access
    /// (not a project's hooks), then "Allow all commands this session" for a command. Nothing when the user is asked; then
    /// `offer` is what "Always allow…" would save.
    std::optional<bool> answered_unasked(const ApprovalRequest& request, const Session& session, std::optional<std::string>* offer = nullptr);
    /// What the project's saved rules say about a request.
    saved_rules::Verdict ruled(const ApprovalRequest& request, const Session& session) const;
    /// A request whose saved rules can't be read says so once: those that refuse don't hold in it.
    void say_rules_unread(Session& session);
    bool rules_unread_said_ = false;
    /// For a file a request goes on without, because it can't be read (docs/design/review-fixes.md §7): a line in the run,
    /// once. A helper's run is part of the one that started it and says nothing.
    void say_unread(Session& session, const std::string& line);
    std::set<std::string> unread_said_;
    /// A deny rule holds at every access level, also where nothing is asked (docs/design/review-fixes.md §1): these throw
    /// saved_rules::Refused when one names a file the tool would change, or the command it would run.
    void may_change(const std::string& tool, const std::vector<std::string>& files, const Session& session) const;
    void may_run(const std::string& tool, const saved_rules::Command& command, const Session& session) const;
    /// The step note for the call in progress when Full access or the session allow answered its ask: "Allowed by Full access".
    std::string allowed_note_;
    /// Puts an entry on the session's and the request's "Mason caught" ledger and tells the app.
    void note(Session& session, const std::string& kind, const std::string& detail, const std::string& activity_id = "");
    /// Asks the model for the next step, streaming what it sends as events (text, thinking, tool calls as they start),
    /// and keeps its thinking and any text before a tool call on the turn, so the thread shows them after the run too.
    ModelReply ask_model(Session& session, const std::vector<ToolSpec>& tools, const CancelToken& cancel);
    /// A step Mason takes itself (compacting): a live row while it runs and, with a session, a note on the turn when it ends.
    std::string begin_check(const std::string& label);
    void end_check(Session* session, const std::string& id, const std::string& label, const std::string& state);
    std::map<std::string, std::chrono::steady_clock::time_point> checks_started_;
    /// Sends where the request stands to the app: caught entries, speed and context.
    void report_progress(const Session& session);
    int window_ = 0;
    /// Who changed the files: a command, a workflow that runs at an event, or a hook. What the last two make of a file the
    /// request edited, as a formatter does, is part of that edit; a version the user wrote since stays the user's when they go
    /// over it. Nothing else a hook writes, such as a log, is the request's.
    enum class By { Command, Workflow, Hook };
    /// Records what was created, changed or deleted, and returns the paths.
    std::vector<std::string> record_command_changes(const snapshot::Map& before, const Workspace& workspace, Session& session, By by = By::Command);
    /// Runs your hooks for an event, and records what they made of the files this request changed.
    hooks::Outcome ask_hooks(const std::string& event, const std::string& subject, const json& input, const Workspace& workspace, Session& session, const CancelToken& cancel);

    SessionStore& store_;
    ChatModel& model_;
    Approve approve_;
    Emit emit_;
    const fs::path rules_home_;
    /// The project as last read, so each command only re-reads the files that changed.
    snapshot::Map snapshot_;
    /// Background programs started during the current request.
    Jobs jobs_;
    /// The tool groups this request has loaded with enable_tools.
    std::set<std::string> enabled_groups_;
    /// Every tool this run may call, loaded group or not (the definitions enable_tools hands back).
    std::vector<ToolSpec> run_allowed_;
    /// The language servers this request has started, and what the user said about starting each.
    /// This project's language servers, shared across requests (LanguageSessions::for_workspace).
    std::shared_ptr<LanguageSessions> languages_;
    LanguageSessions& languages(const Workspace& workspace) {
        if (!languages_) languages_ = LanguageSessions::for_workspace(workspace.root());
        return *languages_;
    }
    /// A language check of an edit, running while the model is asked for its next step; what it finds goes with the
    /// next tool result (or back to the model before it finishes).
    struct PendingCheck {
        std::string activity_id, server;
        std::future<std::pair<std::string, bool>> found;  ///< the note, and whether it is a failure to check
        std::string file = "";                             ///< the checked file (its seen_ key)
    };
    std::vector<PendingCheck> pending_checks_;
    /// Waits for the checks still running and returns what they found, also adding it to each edit's activity.
    /// A check of a file in `edited_again` is dropped: that file was just edited again, so what was found is stale.
    std::string collect_checks(Session& session, const std::set<std::string>& edited_again = {});
    std::map<std::string, bool> language_answers_;
    std::set<std::string> language_told_;
    /// What the language's server says about a file this request just wrote, to go back with the edit's result.
    std::string language_note(const std::string& path, const Workspace& workspace, Session& session, const CancelToken& cancel);
    /// The tools offered for the request in progress, for the message about an unknown tool.
    std::vector<std::string> offered_names_;
    /// What the model asked with ask_user or request_access. The request stops there and waits for the user's next message.
    std::optional<OpenAsk> pending_ask_;
    /// Whether this request has suggested its one note with suggest_note.
    bool suggested_note_ = false;
    /// The project's policy, read when a request starts.
    std::optional<ProjectPolicy> policy_;
    bool hooks_need_sandbox_ = true;
    /// Runs the project's workflows marked for an event, when the user's policy turns hooks on: in Auto in the sandbox, at
    /// Full access outside it, as the commands there. Below those the ones before a check are asked about, once the
    /// request changed something to check. Returns what failed, or an empty string.
    std::string run_hooks(const std::string& event, const Workspace& workspace, Session& session, const CancelToken& cancel, bool* ran_all = nullptr);
    /// The relay this request's sandboxed commands may reach hosts through, once one has been needed.
    std::unique_ptr<NetworkRelay> network_;
    NetworkRelay* relay(const Session& session);
    /// This request's access to the web, made when web_fetch or web_search is first called. Host answers last for the request.
    std::unique_ptr<web::Access> web_;
    /// What a web tool fetches through, for tests; left unset, the real resolver and HTTPS client.
    web::Resolve web_resolve_;
    web::Fetch web_fetch_;
    std::string perform_web(const ToolCall& call, const json& arguments, Session& session, Activity& activity, const CancelToken& cancel, std::string& state);
    std::string network_note(size_t since);
    std::function<void(const std::string&, const std::string&, int)> present_;
    /// For a variant helper run_variants started on a thread: its approvals go to the parent, in the parent's line.
    std::function<bool(const ApprovalRequest&)> helper_approve_;
    /// Everything this request asks the user, its helpers' questions and its commands' included.
    QuestionLine questions_;
    /// What variant helpers share with the parent while they run side by side: its events and session. Never held while the
    /// user decides, so that the others go on.
    std::mutex helpers_lock_;
    /// How many questions the session awaits review for.
    int reviewing_ = 0;
    struct Search {
        std::string query, path = ".", glob;
        bool regex = false, case_sensitive = false;
        int context = 0;
        std::string mode = "lines";
    };
    std::vector<hooks::Command> hooks_;  // this request's hooks (§12)
    std::set<std::string> mcp_hosts_;    // HTTPS MCP hosts the user allowed in this agent's life (§11)
    std::vector<std::string> pending_images_, pending_image_names_;  // pictures read_file returned this step (§13)
    bool model_reads_images();
    /// The same, after offering to switch to a model that can.
    bool can_see(Session& session, const std::string& what);
    void apply_session_thinking(const Session& session);
    bool hook_allows_ = false, hook_denied_ = false;
    std::string hook_context_;
    int stop_blocks_ = 0;
    /// docs/design/design-live.md §1: frames this request wrote and has not looked at since; each asked about once.
    design::LookRule look_rule_;
    /// §2: a Build it request's compare was given to the model (once a request).
    bool compared_ = false;
    Imports imports_;  // the AGENTS.md / CLAUDE.md files this request was given, and what those may bring in
    // docs/design/review-fixes.md §4 (project_command.cpp). In a folder the user hasn't trusted, the parts of the project
    // that act by themselves are left out, which each request says once.
    bool trusted_ = false;
    bool trusts(const Session& session) const;
    void say_left_out(Session& session);
    /// Whether a workflow the project starts by itself may run now: a saved rule, the access level or the user says.
    bool may_start(const std::string& name, const ProjectWorkflow& workflow, Session& session);
    std::optional<Search> last_search_;  // this request's latest search_files call, which search_next continues
    std::shared_ptr<computer::Driver> computer_;
    fs::path computer_shots_;
    std::shared_ptr<computer::Driver> computer_driver() const { return computer_ ? computer_ : computer::system(); }
    /// This request's use of the computer, made at its first computer call and finished when the request ends.
    std::unique_ptr<computer::Run> computer_run_;
    Session* computer_session_ = nullptr;
    /// The caller's stop for the request in progress: Esc stops the run as the Stop button does. Set under `inbox_lock_`.
    CancelToken caller_cancel_;
    std::string perform_computer(const ToolCall& call, const json& arguments, Session& session, Activity& activity, const CancelToken& cancel, std::string& state);
    /// Follow-ups that arrive while a request runs. Everything here is read and changed under the lock.
    std::mutex inbox_lock_;
    std::vector<FollowUp> inbox_;
    bool accepting_ = false;
    CancelToken turn_cancel_;
    /// The stop of the request in progress.
    CancelToken stop_token();
    /// Whether the request is being stopped. Its own signal follows the caller's a moment later; whoever asks needs it now.
    bool stopping();
    /// What the step that was at work then says.
    const char* stopped_words() const { return timed_out_ ? "Stopped at the request's time limit." : "Stopped by the user."; }
    /// Set when the request in progress was stopped because it reached the time limit, not by the user.
    std::atomic<bool> timed_out_{false};
    /// The time this request waited for the user (approvals), which the time limit does not count.
    WaitClock waits_;
    /// Answers to approvals this run (agent-loop.md §12).
    RunAnswers run_answers_;
    /// A message from the user makes every question a new one.
    void forget_answers();
    /// What has answered a question by the time its turn comes, such as a rule saved on the card before it. It may change
    /// what the card offers.
    using Settled = std::function<std::optional<bool>(ApprovalRequest& request)>;
    /// Asks the user once the questions before this one are answered (docs/design/review-fixes.md §16). Nothing when the
    /// answer isn't needed any more, which is no "no" of the user's. The wait never counts toward the time limit.
    std::optional<bool> ask(ApprovalRequest request, const Settled& settled = nullptr);
    /// Asks about a host; "Always allow…" keeps it with the project's rules. A "no" holds for the web tools, for commands and
    /// for helpers alike. Any thread may ask: this touches nothing of the session.
    std::optional<bool> ask_about_host(const ApprovalRequest& request, const std::string& project);
    /// Adds the steering messages that arrived since the last model call to the conversation.
    void take_steering(Session& session);
    /// Set by perform when the latest tool call failed on a path the project does not allow.
    bool last_invalid_path_ = false;
    /// Set by run_command when the user allowed it to run outside the Auto sandbox (step_out), for its step's receipt.
    bool stepped_out_ = false;
    /// Set by perform when it read a path such as "/workspace/app.js" as the project path it means: "given → relative".
    std::string last_corrected_;
    /// The text of each file as the model last saw it (from read, write and edit results), by full path. It carries
    /// across the session's requests and is dropped for a file only when it changed outside the model's own tools
    /// (docs/design/agent-loop.md §9). An edit or overwrite is refused only when the file changed on disk since then.
    std::map<std::string, std::string> seen_;
    /// A helper's files as its prompt gave them, seen from its first step.
    std::map<std::string, std::string> given_;
    static std::string seen_key(const Workspace& workspace, const std::string& path);
    /// The refusal for an edit of a file that changed on disk since the model saw it, with its current text; nothing when it did not.
    std::optional<std::string> stale(const Workspace& workspace, const std::string& path, const std::string& current, const std::string& old_text);
    void see(const Workspace& workspace, const std::string& path, const std::string& text);
    /// Right before an approved edit is written: each file must still be the one its card was made from (nothing: no
    /// such file). Otherwise it throws, so nothing is written, and the model has seen the current text from then on.
    void still_as_shown(const Workspace& workspace, const std::vector<std::pair<std::string, std::optional<std::string>>>& files);
    /// Called before an edit is written, with what is in the file (nothing: there is none). It may hold changes that aren't
    /// Mason's (other_changes::look). And an edit of the ignore rules may hide files the run's next command changes, so
    /// what is there is noted first (docs/design/review-fixes.md §2).
    void before_edit(const Workspace& workspace, Session& session, const std::string& path, const std::optional<std::string>& now);
    /// Set by perform when the latest call was refused (by the policy or the access level), so the batch stops there.
    bool last_refused_ = false;
    /// When a sandboxed command failed because of the sandbox, Mason asks the user (Run outside the sandbox, Allow
    /// internet for this project, Keep blocked) and returns what came of it; nothing when the sandbox was not the cause.
    /// `command` is what ran, its folder included, and what runs again with the same time limit; `shown` is what the user reads.
    std::optional<std::pair<std::string, std::string>> ask_about_sandbox(const std::string& command, const std::string& shown, const std::string& output, Activity& activity,
                                                                         const Workspace& workspace, Session& session, const CancelToken& cancel, double seconds, const std::vector<std::string>& refused = {});
    /// Request start of a resumed request (/continue): the turn and the conversation go on as they are.
    bool resuming_ = false;
    /// When the request in progress began, and how long it has worked since (waits for the user left out).
    std::chrono::steady_clock::time_point run_began_ = std::chrono::steady_clock::now();
    std::chrono::milliseconds used_ms() const;
    /// The file a call names that an earlier call of the same response failed to change (§4), or empty.
    static std::string depends_on_failed(const json& arguments, const std::set<std::string>& failed, const Workspace& workspace);
    /// The line the model reads at the end of the next step's context (the limits, §1), sent but never saved.
    std::string step_note_;
};

/// What the model has read in each recent session (full path to text), kept in this process so the next request,
/// even on a new agent, still knows it (docs/design/agent-loop.md §9).
namespace seen_files {
void keep(const std::string& session, const std::map<std::string, std::string>& seen);
std::optional<std::map<std::string, std::string>> find(const std::string& session);
}  // namespace seen_files

/// Tools the model asks for a group at a time with enable_tools. Everything else is offered from the start, so the
/// model is not sent every definition with every step.
namespace tool_groups {
struct Group {
    std::string name, summary;
    std::vector<std::string> tools;
};
const std::vector<Group>& all();
/// The group a tool belongs to, or an empty string for a tool that is always offered.
std::string group_of(const std::string& tool);
/// The groups that have a tool this session may use and are not loaded yet.
std::vector<Group> waiting(const std::vector<ToolSpec>& allowed, const std::set<std::string>& enabled);
/// What the model is sent for one step: the tools always offered, the groups loaded so far, and enable_tools while a group is still waiting.
std::vector<ToolSpec> offered(const std::vector<ToolSpec>& allowed, const std::set<std::string>& enabled);
}  // namespace tool_groups

}  // namespace mason
