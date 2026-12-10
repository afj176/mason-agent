// The agent loop: ask the model, run the tool it calls, hand the result back, until it answers in text.
#pragma once
#include <atomic>
#include <chrono>
#include <algorithm>
#include <future>
#include <map>
#include <set>
#include "language.hpp"
#include "desktop.hpp"
#include "harness.hpp"
#include "mcp.hpp"
#include "network.hpp"
#include "web.hpp"
#include "policy.hpp"
#include "tools.hpp"
#include "hooks.hpp"
#include "model.hpp"
#include "semantic.hpp"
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
};

/// Where a running request stands, for the live strip beside the context counter.
struct RunProgress {
    int caught = 0;                       ///< Entries on this request's "Mason caught" ledger.
    int checks_passed = 0, checks_total = 0;  ///< Mason's own checks, when it planned any.
    bool checked = false;                 ///< The checks have run at least once; until then they are only planned.
    double tokens_per_second = 0;         ///< Of the latest reply, when the server reported it.
    int prompt_tokens = 0, window = 0;    ///< Context used by the latest request, and the model's window (0 when unknown).
    /// "Mason caught 2", "1 of 3 checks pass", "41.2 tok/s", "8.1K / 32K": the parts that are known.
    std::vector<std::string> strip() const;
};

struct AgentEvent {
    /// Helper: a helper (delegate_task) moved on; `activity` is the parent's delegate_task call with its card updated.
    /// Reasoning: thinking text as it streams. ModelCallStarted: a model call begins (`text` is its purpose: "step",
    /// "planning", "reviewer", "compaction"), so the next text is a new item. ToolCallStarted: a tool call's name arrived
    /// (`text`), at `index` of the reply, before its arguments. ToolArgs: its arguments so far (`bytes`, `lines`, and
    /// `text`, their first bytes). Check: one of Mason's own checks (`id`, `text` its label, `state` running/completed/failed).
    /// Steered: a steering message joined the running request (`text`), before its next model call.
    enum class Kind { Text, ActivityStarted, ActivityFinished, Status, FollowUp, Caught, Progress, Helper, Reasoning, ModelCallStarted, ToolCallStarted, ToolArgs, Check, Plan, Steered } kind;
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

/// Always-allow rules a user saved for one project. They only skip the prompt; they never widen the sandbox.
class ApprovalRules {
public:
    struct Rule { std::string tool, prefix; };
    ApprovalRules(const fs::path& home, const std::string& workspace);
    const std::vector<Rule>& rules() const { return rules_; }
    bool allows(const std::string& tool, const std::string& subject) const;
    void add(const std::string& tool, const std::string& prefix);
    void remove(size_t index);
    /// The program and its first argument for a command ("git status"), the folder for a file.
    static std::string suggestion(const std::string& tool, const std::string& subject);
private:
    void persist() const;
    fs::path file_;
    std::vector<Rule> rules_;
};

struct UndoResult {
    std::vector<std::string> restored, skipped;
};

class Agent {
public:
    /// The step limit: 200 model steps by default, settable from 1 to 500 (docs/design/harness-speed.md §8).
    static constexpr int kActionLimit = 200;
    static constexpr int kMinActionLimit = 1, kMaxActionLimit = 500;
    /// The saved choice as a limit: 0 (nothing saved) is the default, anything else is kept within 1–500.
    static int step_limit(int saved) { return saved <= 0 ? kActionLimit : std::clamp(saved, kMinActionLimit, kMaxActionLimit); }
    /// How many times one step is asked again when the model server drops it (§2), and the unit of the waits between
    /// (1, 2, 4, 8, 16 of them). Tests make the unit small.
    static constexpr int kModelRetries = 5;
    std::chrono::duration<double> retry_unit = std::chrono::seconds(1);
    /// How many model steps one request may take before it pauses at the step limit. Tests make it small.
    int action_limit = kActionLimit;
    /// What resumes a request paused at its step or time limit, with a fresh step budget: the Continue button and /continue.
    static constexpr const char* kContinue = "/continue";
    /// How long one request may run before Mason pauses it, like a stop, at its time limit (docs/design/agent-loop.md
    /// §8). Zero, the default, is no limit; Settings can set one. Time spent waiting for the user never counts.
    std::chrono::milliseconds time_limit = std::chrono::milliseconds(0);
    /// The saved choice in minutes as a limit: 0 (nothing saved) is no limit, anything else is kept within 1–1440.
    static std::chrono::milliseconds time_limit_for(int minutes) { return minutes <= 0 ? std::chrono::milliseconds(0) : std::chrono::minutes(std::min(minutes, 1440)); }
    /// "Prove changes with tests" (docs/design/agent-loop.md §2): the before-and-after test proof, off by default.
    static constexpr const char* kProveLabel = "Prove changes with tests";
    bool prove_changes = false;
    /// Nobody is watching this run (mason exec, a background or scheduled run): a question is answered with
    /// kNobodyToAsk and the run carries on (docs/design/agent-loop.md §12).
    bool unattended = false;
    /// Whether a command line runs a project's tests (pytest, npm test, go test, cargo test, ctest, …).
    static bool runs_tests(const std::string& command);
    /// Whether the request, or the session's last three, is about a web page: only then is check_page offered (§5).
    static bool about_a_page(const std::string& request, const Session& session);
    /// What enable_tools answers: the group's tools with their definitions as JSON, one a line. The tool list itself never
    /// changes during a run (docs/design/agent-loop.md §15), so the definitions come back as the call's result.
    static std::string loaded_text(const std::string& group, const std::vector<ToolSpec>& specs);
    static constexpr const char* kNobodyToAsk = "No one can answer during this run; decide yourself and say what you assumed.";
    /// Added to an answer the output limit cut off (docs/design/agent-loop.md §17).
    static constexpr const char* kSummaryCutShort = "(The closing summary was cut short by the model's output limit. The work above is kept.)";
    /// The result of each call after the one that stopped a batch (refused, unreadable, declined or waiting for the user).
    static constexpr const char* kNotRunInBatch = "Not run: Mason stopped this batch at an earlier call in the same response (it was refused, could not be read, was declined or needs the user). Call it again if it is still needed.";
    /// One run of an identical call in a row: what it returned, and whether it was a poll that really waited.
    struct StreakEntry {
        std::string result;
        bool waited = false;
    };
    /// The model is looping when its last two identical calls returned exactly the same thing and neither was a poll
    /// that waited. A changed result is progress; a poll that waited is patience.
    static bool looping(const std::vector<StreakEntry>& streak);
    /// Tools that only look at the workspace. Repeating one with nothing changed in between cannot make progress.
    static inline const std::set<std::string> kReadOnlyTools = {"read_file", "open_file", "list_files", "search_files", "search_next", "read_lines", "semantic_search"};
    /// Added to the second unchanged result of a read made earlier (not back to back) since the workspace last changed.
    static constexpr const char* kUnchangedReadWarning = "[Mason: you already made this exact call earlier and nothing in the workspace has changed since, so this is the same result. Use what you have, make the change, or finish. Mason will not run this call a third time until something changes.]";
    /// True when text for a source file has no real line breaks but several literal \n sequences followed by indentation
    /// or a tag: the model escaped its newlines twice, and writing it would put "\n" text into the file.
    static bool escaped_twice(const std::string& path, const std::string& text);
    static constexpr const char* kEscapedTwiceMessage = "Not written: this text has no real line breaks but contains literal \\n sequences, so its newlines were escaped twice. The page would show \"\\n\" and stop reading the CSS. Send the same text again with real line breaks (a single \\n in the JSON string, not \\\\n).";
    using Approve = std::function<bool(const ApprovalRequest&)>;
    using Emit = std::function<void(const AgentEvent&)>;

    /// `approve` and `emit` are called on the thread that calls `run`.
    Agent(SessionStore& store, ChatModel& model, Approve approve, Emit emit);

    static const std::vector<ToolSpec>& tools();
    /// Offered only when the user has registered an MCP server, so sessions without one keep a short tool list.
    static const std::vector<ToolSpec>& mcp_tools();
    /// Tools beyond the basic file and shell ones. Which of them a request is offered depends on the session and the project.
    static std::vector<ToolSpec> extra_tools(const Session& session, const Workspace& workspace, bool semantic = false, bool presents = false, const fs::path& home = data_home());
    /// Set by an app that can show things to the user: a file at a line ("file") or a project page ("page").
    /// Hooks run only inside the sandbox. Tests on a computer without one turn this off.
    void set_hooks_need_sandbox(bool needed) { hooks_need_sandbox_ = needed; }
    /// The reviewer that reads a request's changes before it may finish. Normally the model chosen with /roles; a test supplies its own.
    /// The relay this session's sandboxed commands may use, or nothing when they have no network. For tests.
    NetworkRelay* relay_for(const Session& session) { return relay(session); }
    /// For tests: how web_fetch and web_search resolve names and read pages, instead of the network.
    void set_web(web::Resolve resolve, web::Fetch fetch) { web_resolve_ = std::move(resolve); web_fetch_ = std::move(fetch); }
    void set_reviewer(ChatModel* reviewer) { reviewer_ = reviewer; }
    /// The model that looks at a picture of a page whose checks all passed, and its record key. Normally the visual
    /// role, else the coding model when its server declares image input; a test supplies its own.
    void set_judge(ChatModel* judge, std::string key = "") { judge_ = judge; judge_key_ = std::move(key); }
    /// In Auto, after every check of a page passes, a model that reads images looks at the page. Tests may turn it off.
    bool visual_checks = true;
    /// Said when no model that reads images is set, so a page whose checks passed was not looked at.
    static constexpr const char* kNoJudge = "No model that reads images is set, so the page was not looked at.";
    /// What the judge is told before it looks.
    static constexpr const char* kJudgeSystem = "You check a web page against a request. Reply with JSON only.";
    /// The judge's reply as Mason reads it: verdict yes, no or unsure; anything else is unsure.
    struct VisualVerdict {
        std::string verdict = "unsure", reason, missing;
    };
    static VisualVerdict parse_verdict(const std::string& text);
    /// What goes back to the coding model when the judge said no.
    static std::string visual_hand_back(const VisualVerdict& verdict);
    void set_presenter(std::function<void(const std::string& kind, const std::string& path, int line)> present) { present_ = std::move(present); }
    /// Acceptance checks run when the project defines them (mason.acceptance.json) or the user asks for them
    /// (docs/design/agent-loop.md §1). No model call plans them. Tests may turn them off.
    bool derives_checks = true;
    /// What reads and operates the attached window. Left unset, it is this computer's accessibility interface.
    void set_desktop(std::shared_ptr<DesktopAutomation> automation) { desktop_ = std::move(automation); }
    /// What looks at a picture of the attached window. Left unset, it is the running model, which must take images.
    void set_vision(std::shared_ptr<DesktopVision> vision) { vision_ = std::move(vision); }
    /// The window tools a session is offered: none without an attached window, and no acting in a read-only session.
    static std::vector<ToolSpec> desktop_tools(const Session& session, bool available);
    /// What searches code by meaning. Left unset, it is the embeddings server saved in settings, if there is one.
    void set_semantic(std::shared_ptr<SemanticModels> models) { semantic_ = std::move(models); }
    /// True when no background job from the last request is still held.
    bool jobs_empty() { return jobs_.empty(); }
    static constexpr size_t kFollowUpLimit = 16;
    /// How many times Mason's own checks hand the work back to the model in one request: all of them together, once
    /// (docs/design/agent-loop.md §2).
    static constexpr int kRepairLimit = 1;
    /// The name of the workflow in mason.workflows.json that Mason runs to verify a request.
    static constexpr const char* kVerifyWorkflow = "verify";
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
    /// Sends a session's reasoning level with its requests the way Chat sends it, in the client's extra body.
    /// Each run gets its own client, so this never reaches another session's requests.
    static void apply_reasoning(const std::string& level, ChatModel& model);
    /// The Thinking choice of Models › In use: "off" for every request, "on" sends nothing, "planning" decided per request (thinks
    /// on Mason's planning calls, not on tool-call steps). Empty sends nothing.
    static void apply_thinking(const std::string& choice, ChatModel& model);
    /// A tool call without a result would make the next request invalid for the model, so calls that were cut short are closed.
    static void close_open_calls(Session& session);

private:
    void run_turn(Session& session, const std::string& request, const CancelToken& cancel);
    /// Builds a single-page offline store with the catalog component, and checks it. Returns false, having changed
    /// nothing, when the request is not one the component fully covers; the request then takes the ordinary path.
    bool build_catalog(const std::string& request, const Workspace& workspace, Session& session, const CancelToken& cancel);
    /// The verify workflow's command, when the project defines one.
    std::optional<std::string> verify_command(const Workspace& workspace) const;
    /// Mason runs the workflow itself, so it needs the permission a command would: Auto, or a saved rule for "workflow verify".
    bool may_verify(const Session& session) const;
    /// Runs the verify workflow, or returns nothing when there is none or it may not be run.
    std::optional<CommandResult> verify_run(const Workspace& workspace, const Session& session, const CancelToken& cancel);
    /// After the model's answer: when the request changed files and the project has a verify workflow, the receipt.
    std::optional<Verification> verify(const Workspace& workspace, const Session& session, const std::optional<CommandResult>& baseline, int repairs, const CancelToken& cancel);
    /// The before-and-after test proof (docs/design/test-proof.md): the project's own suites, run on the change and on
    /// the original source with the current tests. In Auto it runs in the sandbox; otherwise it is asked about once per
    /// request (`approved` keeps the answer). Nothing when the project has no suite for the change.
    std::optional<TestProofResult> prove_with_tests(const Workspace& workspace, Session& session, std::optional<bool>& approved, const CancelToken& cancel);
    /// The project as it was when the request started, the "before" of the test proof, and whether it is complete.
    std::optional<snapshot::Map> request_start_;
    bool request_start_complete_ = true;
    std::string perform(const ToolCall& call, const Workspace& workspace, Session& session, const CancelToken& cancel);
    /// delegate_task: runs a helper with the same model, a fresh context and edits only to the listed files, and
    /// returns its report. `activity` is the call's own activity, whose card is updated as the helper works.
    std::string run_helper(const json& arguments, const Workspace& workspace, Session& session, Activity& activity, size_t slot, const CancelToken& cancel);
    /// delegate_readonly: one question about named files, answered in a separate context with checked citations.
    std::string ask_readonly(const json& arguments, const Workspace& workspace, const CancelToken& cancel);
    int depth_ = 0;
    /// A helper's files: the only ones it may edit. Empty for a run that is not a helper.
    std::vector<std::string> scope_;
    /// A helper's system prompt, in place of the usual one.
    std::string helper_prompt_;
    /// delegate_readonly questions asked in the request in progress.
    int readonly_asked_ = 0;
    /// The tools for this request: the built-in ones, the extra ones that fit the session and the project, and the
    /// MCP tools when a server is registered.
    std::vector<ToolSpec> offered_tools(const Session& session, const Workspace& workspace) const;
    /// Carries out one of the extra tools. Returns nothing when the tool is not one of them; otherwise the state and the result.
    std::optional<std::pair<std::string, std::string>> perform_extra(const ToolCall& call, const json& arguments, const Workspace& workspace, Session& session, const CancelToken& cancel);
    bool allowed(const ApprovalRequest& request, Session& session);
    /// Puts an entry on the session's and the request's "Mason caught" ledger and tells the app.
    void note(Session& session, const std::string& kind, const std::string& detail, const std::string& activity_id = "");
    /// Asks the model for the next step, streaming what it sends as events (text, thinking, tool calls as they start),
    /// and keeps its thinking and any text before a tool call on the turn, so the thread shows them after the run too.
    ModelReply ask_model(Session& session, const std::vector<ToolSpec>& tools, const CancelToken& cancel);
    /// One of Mason's own checks: a live row while it runs and, with a session, a note on the turn when it ends.
    std::string begin_check(const std::string& label);
    void end_check(Session* session, const std::string& id, const std::string& label, const std::string& state);
    std::map<std::string, std::chrono::steady_clock::time_point> checks_started_;
    /// After every check passed: a picture of each checked page at 1280 px, looked at by a model that reads images.
    /// Returns what to hand back to the coding model when the judge said no, or an empty string.
    std::string look_at_pages(Session& session, const Workspace& workspace, const std::string& request, const CancelToken& cancel);
    ChatModel* judge_ = nullptr;
    std::string judge_key_;
    /// Sends where the request stands to the app: caught entries, checks, speed and context.
    void report_progress(const Session& session);
    int window_ = 0;
    /// Records what a command created, changed or deleted, and returns the paths.
    std::vector<std::string> record_command_changes(const snapshot::Map& before, const Workspace& workspace, Session& session);

    SessionStore& store_;
    ChatModel& model_;
    Approve approve_;
    Emit emit_;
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
    ChatModel* reviewer_ = nullptr;
    /// The project's policy, read when a request starts.
    std::optional<ProjectPolicy> policy_;
    bool hooks_need_sandbox_ = true;
    /// Runs the project's workflows marked for an event, when the user's policy turns hooks on, and only in Auto.
    /// Returns what failed, or an empty string.
    std::string run_hooks(const std::string& event, const Workspace& workspace, Session& session, const CancelToken& cancel);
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
    bool hook_allows_ = false, hook_denied_ = false;
    std::string hook_context_;
    int stop_blocks_ = 0;
    std::set<std::string> instructions_seen_;  // AGENTS.md / CLAUDE.md files already given this request
    std::optional<Search> last_search_;  // this request's latest search_files call, which search_next continues
    std::shared_ptr<SemanticModels> semantic_;
    std::shared_ptr<DesktopAutomation> desktop_;
    std::shared_ptr<DesktopVision> vision_;
    std::shared_ptr<DesktopAutomation> desktop_automation() const { return desktop_ ? desktop_ : desktop::system(); }
    /// The controls from the latest observation of the attached window; an action must name one of them.
    std::vector<DesktopControl> last_observation_;
    std::optional<std::pair<std::string, std::string>> perform_desktop(const ToolCall& call, const json& arguments, Session& session, const CancelToken& cancel);
    std::shared_ptr<SemanticModels> semantic_models() const;
    /// Follow-ups that arrive while a request runs. Everything here is read and changed under the lock.
    std::mutex inbox_lock_;
    std::vector<FollowUp> inbox_;
    bool accepting_ = false;
    CancelToken turn_cancel_;
    /// Set when the request in progress was stopped because it reached the time limit, not by the user.
    std::atomic<bool> timed_out_{false};
    /// Milliseconds this request spent waiting for the user (approvals), which the time limit does not count.
    std::atomic<long long> waited_ms_{0};
    /// Answers to approvals this run, by tool and subject (agent-loop.md §12).
    std::map<std::string, bool> run_answers_;
    /// When the wait for the user in progress began (steady clock, milliseconds), or 0 when nobody is being waited for.
    std::atomic<long long> waiting_since_ms_{0};
    /// Adds the steering messages that arrived since the last model call to the conversation.
    void take_steering(Session& session);
    /// Set when the model ran tests that passed after its last change, so the test proof has nothing to add.
    bool tests_passed_since_change_ = false;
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
    /// Set by perform when the latest call was refused (by the policy or the access level), so the batch stops there.
    bool last_refused_ = false;
    /// When a sandboxed command failed because of the sandbox, Mason asks the user (Run outside the sandbox, Allow
    /// internet for this project, Keep blocked) and returns what came of it; nothing when the sandbox was not the cause.
    /// `command` is what runs, `shown` what the user reads.
    std::optional<std::pair<std::string, std::string>> ask_about_sandbox(const std::string& command, const std::string& shown, const std::string& output, Activity& activity,
                                                                         const Workspace& workspace, Session& session, const CancelToken& cancel, const std::vector<std::string>& refused = {});
    /// Request start of a resumed request (/continue): the turn and the conversation go on as they are.
    bool resuming_ = false;
    bool gate_ran_ = false;  // a beforeVerify hook ran at the latest answer: Mason built or ran something itself
};

/// Tools the model asks for a group at a time with enable_tools. Everything else is offered from the start, so the
/// model is not sent every definition with every step.
/// The project as each recent request found it (the test proof's "before"), kept per session in this process so
/// /continue, which runs on a new agent, keeps the start the paused request had.
namespace request_starts {
void keep(const std::string& session, const snapshot::Map& start, bool complete);
std::optional<std::pair<snapshot::Map, bool>> find(const std::string& session);
}  // namespace request_starts

/// What the model has read in each recent session (full path to text), kept in this process so the next request,
/// even on a new agent, still knows it (docs/design/agent-loop.md §9).
namespace seen_files {
void keep(const std::string& session, const std::map<std::string, std::string>& seen);
std::optional<std::map<std::string, std::string>> find(const std::string& session);
}  // namespace seen_files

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
