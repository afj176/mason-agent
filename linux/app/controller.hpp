// Everything the window shows, and the background work behind it.
// State is only read and changed on the GTK main thread. Work runs on other threads and comes back through `post`.
#pragma once
#include "chat.hpp"
#include "schedules.hpp"
#include <chrono>
#include <condition_variable>
#include <deque>
#include <map>
#include <mutex>
#include <thread>

#include <glibmm/dispatcher.h>
#include <sigc++/sigc++.h>

#include "acceptance.hpp"
#include "agent.hpp"
#include "transfer.hpp"
#include "planning.hpp"
#include "models.hpp"
#include "model_memory.hpp"
#include "background.hpp"
#include "keep.hpp"

namespace mason::app {

struct DownloadState {
    std::string title, detail;
    double fraction = 0;
};

class Controller {
public:
    Controller();
    ~Controller();

    /// Emitted on the main thread whenever something the window shows has changed.
    sigc::signal<void()> changed;
    /// A short message for the user (a toast).
    sigc::signal<void(const std::string&)> notice;
    /// The model asks to show the user a file at a line ("file") or one of the project's pages ("page").
    sigc::signal<void(const std::string& kind, const std::string& path, int line)> present;

    // ---- sessions ----
    const std::vector<Session>& sessions() const { return sessions_; }
    const Session* session() const;
    std::vector<std::string> projects() const;
    std::string selection;
    void select(const std::string& id);
    void new_session(const std::string& folder = "");
    void remove_session(const std::string& id);
    void set_permission(Permission permission);
    /// Sets this session's Internet choice: an index into access_tools::internet() (Off, Web asks, All ask).
    void set_internet(int index);
    /// Emitted when /tools add, /skills new or a Tools popover asks for the Add tools dialog, with the section to open:
    /// "skills", "connectors", "extensions" or "languages".
    sigc::signal<void(const std::string&)> add_tools_requested;

    // ---- update notices ----
    /// A newer release to tell the user about, and its page; empty when there is none or it was dismissed.
    std::string update_version, update_url;
    /// Reads the cache, then checks GitHub in the background when a check is due (never more than once a day).
    void check_updates();
    /// Hides the notice for this version only.
    void dismiss_update();

    // ---- running a request ----
    bool running = false;
    /// The session the running request belongs to, which need not be the one in view.
    std::string running_session;
    /// Its title, for "Approval for <title>" and "Stop <title>" when another session is in view.
    std::string running_title() const;
    /// Shows the session the running request belongs to.
    void go_to_running();
    std::string live_text, live_status;
    std::vector<Activity> live_activities;
    /// Where the running request stands, for the strip beside the context counter, and what Mason caught so far.
    RunProgress live_progress;
    std::vector<Caught> live_caught;
    std::optional<ApprovalRequest> approval;
    void send(const std::string& text);
    void stop();
    /// Hands a message to the running request: queued for after it completes, or steering it now.
    void follow_up(const std::string& text, bool steer);
    /// Follow-ups sent during the current request that have not started yet.
    int waiting_follow_ups = 0;
    /// Runs the follow-ups a stopped or failed request left waiting.
    void run_queued();
    /// Answers the pending approval. A non-empty prefix also saves an always-allow rule for the project.
    void answer(bool allow, const std::string& always_prefix = "");
    void undo(bool redo = false);
    /// When files were last put back (undo, redo, or a fork that restored them); the session shows the restored pose for a while.
    std::chrono::steady_clock::time_point restored_at{};
    /// Replaces the conversation so far with a summary from the model. The original messages stay in the session.
    void compact();
    /// Whether a session summarizes a long conversation by itself when the context fills up.
    void set_automatic_compaction(const std::string& id, bool on);
    /// The same for the selected chat.
    void set_chat_automatic_compaction(bool on);
    /// "" lists the project's custom agents, a name uses one, "none" goes back to the default.
    void choose_agent(const std::string& name);
    /// Runs one of the commands the app shares with the command line (/experiment, /deliver, /task, /roles, /policy,
    /// /network) and shows what it says.
    void host_command(const std::string& name, const std::string& rest);
    /// Emitted when a command hands back text to put in the request box.
    sigc::signal<void(const std::string&)> draft_suggested;
    /// Tells the user which MCP servers are registered and what each may call.
    void show_mcp_servers();
    /// Mason's data folder, or an empty path when it could not be opened.
    fs::path home() const { return store_ ? store_->home() : fs::path(); }
    /// Asks a registered MCP server what tools it offers, for the Settings page. The answer lands in `mcp_offered`.
    void discover_mcp(const std::string& name);
    std::map<std::string, std::vector<McpTool>> mcp_offered;
    /// Asks a server that is not registered yet what tools it offers, for the Add tools dialog. `done` runs on the main
    /// thread with the tools, or with why it could not ask.
    void discover_new_mcp(const McpServer& server, std::function<void(const std::vector<McpTool>&, const std::string&)> done);
    std::string mcp_busy;  ///< The server being asked, or empty.
    /// "/schedule ..." typed in the request box: list, add, switch or remove a schedule, or run one now.
    void schedule_command(const std::string& arguments);
    /// Runs every schedule that is due (or the one named), one after another, each as its own unattended session.
    void run_due_schedules(const std::string& only = "");
    /// A system notification for something that happened while the window was in the background.
    sigc::signal<void(const std::string& title, const std::string& body)> notification;

    // ---- background runs ----
    /// Starts a request as a background run, in its own worktree. `git` answers what a project without Git asks:
    /// "" asks (through git_question), "init" initialises a repository, "here" runs in the project folder.
    void run_in_background(const std::string& text, const std::string& git = "");
    /// The project has no Git repository and the user has not chosen yet: the window asks, then runs it again with the answer.
    sigc::signal<void(const std::string& text)> git_question;
    void background_answer(const std::string& id, bool allow);
    void background_apply(const std::string& id, const std::vector<std::string>& paths);
    void background_discard(const std::string& id);
    void background_stop(const std::string& id);
    /// Shows a background run's session, read again from disk, in the normal Moments feed.
    void open_background(const std::string& id);
    /// Every second: says when a run is done or needs an OK, and reads the open background session again.
    void poll_background();
    /// A background run is done or needs an OK: (run id, "<title> is done", what it did).
    sigc::signal<void(const std::string& id, const std::string& title, const std::string& body)> background_notification;
    /// The background run a notification was last about, so clicking it opens that run's card.
    std::string background_focus;
    /// Background runs waiting for the user's OK now, read every second.
    std::vector<std::pair<BackgroundTask, TaskStatus>> background_waiting;
    /// The mason program beside this app, which runs a background worker.
    std::string mason_program() const;

    // ---- keeping and undoing (controller_keep.cpp, docs/design/thread-first.md §4–5) ----
    /// When Mason changes files, for the session in view (or the default when none is).
    mason::keep::Mode changes_mode() const;
    bool commit_after_run() const;
    void set_changes_mode(mason::keep::Mode mode);
    void set_commit_after_run(bool on);
    mason::keep::Defaults keep_defaults() const;
    void set_keep_defaults(const mason::keep::Defaults& chosen);
    /// The session's changed files with the user's decisions; one request's files.
    std::vector<mason::keep::File> changed_files() const;
    std::vector<mason::keep::File> changed_files(const std::string& turn_id) const;
    bool has_review(const Session& session) const;
    void keep_file(const std::string& path);
    void keep_all();
    void undo_file(const std::string& path);
    void undo_all();
    void undo_part(const std::string& path, size_t hunk);
    void undo_run(const std::string& turn_id);
    /// A for-you-to-try item the user tried and says looks right.
    void looks_right(const std::string& turn_id, const std::string& item);
    void rename_session(const std::string& id, const std::string& title);

    // ---- the model chip and llama.cpp (docs/design/updates-models.md "Shared contracts") ----
    // Stubbed in update_card_stub.cpp until the models work lands; the shell only reads them.
    // The names and shapes match tf-linux-models (PR #84), which replaces these stubs.
    struct ModelChip {
        enum class State { None, Loading, WarmingUp, Ready, Failed };
        State state = State::None;
        std::string text, reason;
    };
    ModelChip model_chip() const;
    bool model_ready() const;
    void cancel_load();
    std::string held_message;
    static constexpr const char* kHeldNote = "Your message will send when the model is ready.";
    struct PickState {
        enum class Kind { Selectable, NeedsRuntime, OwnRuntimeTooOld };
        Kind kind = Kind::Selectable;
        std::string text;
    };
    PickState pick_state(const std::string& path) const;
    /// A newer llama.cpp for the one Mason manages, when there is one: the Models row gets a dot.
    std::optional<llama::Release> runtime_update;

    // ---- comments and milestones ----
    /// Pins a note to a line of a diff. It is sent with the next request. Returns false when it could not be added.
    bool add_comment(const std::string& path, const DiffLine& row, const std::string& note);
    void remove_comment(const std::string& id);
    /// Answers the note Mason suggested with the latest answer: "remember" keeps it, "dismiss" records it so it is
    /// not suggested again, and "edit" only clears it (the user finishes it in the Notes tray). Returns false when it failed.
    bool answer_suggestion(const std::string& choice);
    std::vector<MilestoneStatus> milestone_status() const;
    std::vector<std::string> workflow_names() const;
    bool put_milestone(const Milestone& item);
    void remove_milestone(const std::string& id);
    /// Runs the milestone's workflow, or records what the user saw.
    void check_milestone(const std::string& id, const std::string& observation);
    std::string milestone_busy;  ///< The milestone whose check is running, or empty.
    /// Has the model read what this session changed. What it finds is pinned as comments, to go with the next request.
    void review_changes();
    bool reviewing = false;

    // ---- fork, export and import ----
    /// Opens a new session holding the conversation before this request. The request is left in `forked_request`
    /// for the window to put back in the request box.
    void fork_session(const std::string& turn_id, bool restore_files);
    std::string forked_request;
    void export_session(const std::string& id, const std::string& path, bool sanitize);
    void import_session(const std::string& path, const std::string& workspace);

    // ---- an attached window ----
    /// The windows of other apps, or none when the accessibility service is not answering.
    std::vector<DesktopWindow> open_windows();
    /// Attaches a window to the session, or detaches with nothing.
    void attach_window(const std::optional<DesktopWindow>& window);

    // ---- chat ----
    const std::vector<ChatConversation>& chats() const { return chats_; }
    const ChatConversation* chat() const;
    std::string chat_selection;
    bool chat_running = false;
    std::string chat_live;
    /// Why the last answer did not arrive, until the next message is sent.
    std::string chat_problem;
    /// Files waiting to go with the next message.
    std::vector<ChatAttachment> chat_attachments;
    void select_chat(const std::string& id);
    /// Reads the chats again, so ones mason chat made or continued appear. Never while a reply is running.
    void reload_chats();
    void new_chat();
    /// Sets the selected chat's reasoning level ("default" for the server's own), output limit (0 for none) and pinned reference.
    void configure_chat(const std::string& reasoning, int max_tokens, const std::string& reference);
    void remove_chat(const std::string& id);
    void attach_to_chat(const std::string& path);
    void detach_from_chat(const std::string& name);
    void send_chat(const std::string& text);
    void stop_chat();
    /// Switches web, skills or mcp on or off for the selected chat; the choice is saved with it.
    void set_chat_tool(const std::string& group, bool on);
    /// Whether the model in use can call tools; when it cannot, Chat offers none.
    bool chat_calls_tools() const;
    /// The tool steps of the answer being written, as they start and end.
    std::vector<Activity> chat_steps;
    /// The message being answered, shown until the saved conversation has it.
    std::string chat_sending;
    /// A question the chat is waiting on: a host to read or an MCP call to make.
    std::optional<ApprovalRequest> chat_approval;
    void answer_chat(ChatAnswer answer);

    // ---- models ----
    std::optional<ModelEndpoint> endpoint;
    std::string endpoint_name;
    std::vector<RunningServer> servers;
    std::vector<LocalModel> local_models;
    /// Each local model's memory needs from its metadata, read with the scan, by path.
    std::map<std::string, MemoryProfile> profiles;
    std::string runtime_path;
    /// The model being started and the step it is on ("inspect", "load", "check", "ready"), or empty.
    std::string starting_path, starting_stage;
    std::string model_busy;  ///< What the Models page is doing, or empty.
    std::optional<DownloadState> download;
    std::vector<HubModel> search_results;
    std::optional<HubRepository> repository;
    std::vector<HubSuggestion> suggestions;
    const ModelServer* server() const { return server_.get(); }

    void use(const ModelEndpoint& chosen, const std::string& name);
    void refresh_models(bool start_last_if_needed = false);
    /// Starts a model. A context of 0 uses the suggestion for the memory free now; `cpu_only` keeps it off the GPU.
    void start_model(const LocalModel& model, int context = 0, bool cpu_only = false);
    /// Moves a model's files to the Trash, then scans again. Not while it runs.
    void trash_model(const LocalModel& model);
    void stop_server();
    void cancel_model_work();
    void install_runtime();
    void search(const std::string& query);
    void inspect(const std::string& id);
    void suggest();
    void fetch(const HubBuild& build, const HubRepository& from);

private:
    /// Runs `work` on the main thread soon. Safe to call from any thread.
    void post(std::function<void()> work);
    void drain();
    void replace(const Session& session);
    /// Saves a changed session and shows it.
    void keep(Session& session);
    /// Starts model-page work on a thread. `work` gets a progress callback and a cancel token; `done` runs on the main thread.
    void model_task(const std::string& label, std::function<std::function<void()>(const std::function<void(const std::string&)>&, const CancelToken&)> work);

    std::unique_ptr<SessionStore> store_;
    std::unique_ptr<ChatStore> chat_store_;
    std::vector<ChatConversation> chats_;
    std::thread chat_thread_, schedule_thread_, mcp_thread_, plan_thread_;
    CancelToken plan_cancel_;
    bool schedules_running_ = false;
    CancelToken schedule_cancel_;
    sigc::connection schedule_timer_;
    /// The engine working on the current request, set and cleared by the run thread under the lock.
    std::mutex agent_lock_;
    Agent* active_agent_ = nullptr;
    CancelToken chat_cancel_;
    std::vector<Session> sessions_;
    std::shared_ptr<ModelServer> server_;  // shared only so a finished start can be handed from its thread to the main thread

    Glib::Dispatcher dispatcher_;
    std::mutex queue_lock_;
    std::deque<std::function<void()>> queue_;

    std::thread run_thread_, model_thread_;
    CancelToken run_cancel_, model_cancel_;
    std::mutex approval_lock_;
    std::condition_variable approval_answered_;
    std::optional<bool> approval_answer_;
    std::optional<ChatAnswer> chat_answer_;
    std::shared_ptr<bool> alive_ = std::make_shared<bool>(true);
    background::Watcher background_watcher_;
};

}  // namespace mason::app
