// Everything the window shows, and the background work behind it.
// State is only read and changed on the GTK main thread. Work runs on other threads and comes back through `post`.
#pragma once
#include "chat.hpp"
#include "schedules.hpp"
#include <chrono>
#include <deque>
#include <map>
#include <mutex>
#include <set>
#include <thread>

#include <glibmm/dispatcher.h>
#include <sigc++/sigc++.h>

#include "review.hpp"
#include "agent.hpp"
#include "open_question.hpp"
#include "transfer.hpp"
#include "planning.hpp"
#include "models.hpp"
#include "model_card.hpp"
#include "model_panels.hpp"
#include "model_memory.hpp"
#include "background.hpp"
#include "updates.hpp"
#include "models_view.hpp"
#include "keep.hpp"
#include "access.hpp"
#include "downloads.hpp"
#include "model_updates.hpp"
#include "hub_header.hpp"
#include "generation.hpp"
#include "live.hpp"
#include "file_mentions.hpp"
#include "design.hpp"
#include "open_sessions.hpp"
#include "message_box.hpp"

namespace mason::app {

struct DownloadState {
    std::string name;
    double fraction = 0;
    /// Bytes done and in all, the speed, and the seconds left (-1 when not known).
    int64_t done = 0, total = 0;
    double bytes_per_second = 0, seconds_left = -1;
    /// The download's key in the unfinished list, for Pause and Cancel.
    std::string key;
    /// Pause was pressed and the download is stopping.
    bool pausing = false;
    /// Why nothing arrives right now: "Connection lost. Trying again in 8 seconds."
    std::string note;
};

class DiscoverState;

class Controller {
public:
    Controller();
    ~Controller();

    /// Emitted on the main thread whenever the structure of what the window shows has changed: sessions, turns, files,
    /// approvals, pages ("state changed").
    sigc::signal<void()> changed;
    /// Emitted on the main thread when only the live turn moved on: streamed text, thinking, a tool row, a status
    /// ("stream changed"). The window updates just the live rows, at most once a frame (docs/design/live-runs.md).
    sigc::signal<void()> stream_changed;
    /// A short message for the user (a toast).
    sigc::signal<void(const std::string&)> notice;
    sigc::signal<void(const std::string&, const std::string&)> save_failed;
    void retry_save(const std::string& id);
    /// A send with no model to run: the window says so in a dialog that leads to Models (model_words::kNoModel).
    sigc::signal<void()> no_model;
    /// Something waits for a yes: the window shows this and calls `yes` for it. `removes`: it can't be taken back.
    struct Question { std::string title, text, button; std::function<void()> yes; bool removes = true; };
    sigc::signal<void(const Question&)> asks_first;
    /// The model asks to show the user a file at a line ("file") or one of the project's pages ("page").
    sigc::signal<void(const std::string& kind, const std::string& path, int line)> present;

    // ---- sessions ----
    const std::vector<Session>& sessions() const { return sessions_; }
    /// The session files that can't be read, in words for the end of the list; empty when all can.
    std::string unreadable_sessions() const;
    std::string sessions_folder() const { return store_ ? store_->folder().string() : ""; }
    const Session* session() const;
    std::vector<std::string> projects() const;
    std::string selection;
    void select(const std::string& id);
    void new_session(const std::string& folder = "");
    /// Asks before the session is deleted, or says why it can't be now (docs/design/review-fixes.md §19).
    void delete_session(const std::string& id);
    void set_permission(Permission permission);
    /// Sets the session's access level (docs/design/access.md): Plan is ask-only; the others set the permission.
    void set_level(access_tools::Level level);
    /// The access chip's "Review changes when done" switch: the changes mode review (on) or keep (off).
    bool review_when_done() const;
    void set_review_when_done(bool on);
    /// Sets this session's Internet choice: an index into access_tools::internet() (Off, Web asks, All ask).
    void set_internet(int index);
    /// Emitted when /tools add, /skills new or a Tools popover asks for the Add tools dialog, with the section to open:
    /// "skills", "connectors", "extensions" or "languages".
    sigc::signal<void(const std::string&)> add_tools_requested;

    // ---- a new Mason (docs/design/updates-models.md §A; the card is update_card.cpp) ----
    /// A newer release to tell the user about, and its page; empty when there is none or it was put off with Later.
    std::string update_version, update_url;
    enum class UpdateStage { Hidden, Available, Downloading, Ready, Failed };
    struct UpdateCard {
        UpdateStage stage = UpdateStage::Hidden;
        std::string version, notes, reason;
        int64_t done = 0, total = 0;
        /// Restart now was pressed while a run works: it restarts when the run ends.
        bool restart_waiting = false;
        /// When I quit was chosen: the update installs as Mason closes.
        bool on_quit = false;
    };
    UpdateCard update;
    /// Reads the cache, then checks GitHub in the background when a check is due (never more than once a day). With
    /// "Install updates automatically" on, a new release downloads by itself.
    void check_updates();
    /// Later: hides the card for this version only.
    void dismiss_update();
    /// Update / Try again: downloads and verifies the release file for this kind of install. A copy not installed
    /// from a release opens the release page instead.
    void start_update();
    void cancel_update();
    /// Restart now: installs and reopens Mason, after the run that is working ends.
    void restart_to_update();
    /// When I quit: installs as Mason closes.
    void update_when_quit();
    /// What's new / Download page.
    void open_update_page();
    /// Asks the window to close Mason so the new version can start.
    sigc::signal<void()> quit_requested;

    // ---- running a request ----
    bool running = false;
    /// The session the running request belongs to, which need not be the one in view.
    std::string running_session;
    /// Whether that is the session in view: only there does the message box steer it, stop it and queue for it.
    bool running_here() const { return running && running_session == selection; }
    /// Its title, cut to a line, or empty.
    std::string running_title() const;
    /// Says that a request is running, and where, when it is not in the session in view. A message stays in the box it was
    /// typed in then (docs/design/review-fixes.md §25).
    bool busy_elsewhere();
    /// The running request's live turn: thinking, text, tool rows and checks, in order, appended to and never cleared.
    live::Turn live;
    /// The turn of the running session it belongs to; empty while only compaction runs.
    std::string live_turn_id;
    std::vector<Activity> live_activities;
    /// Where the running request stands, for the strip beside the context counter, and what Mason caught so far.
    RunProgress live_progress;
    std::vector<Caught> live_caught;
    /// What the running request asks now, while it still needs the answer.
    std::optional<ApprovalRequest> approval;
    /// The session that waits for an answer from the user, or empty.
    std::string asking_session() const { return approval ? running_session : ""; }
    /// The question, while the session that asked it is in view: another one shows none of it and answers none
    /// (docs/design/review-fixes.md §5).
    const ApprovalRequest* approval_here() const { return approval && running_here() ? &*approval : nullptr; }
    /// Sends a message in the session in view: a command is done, a request starts, or it waits for the model that loads.
    /// False when it was not taken; the user is told why, and the text belongs in the box still.
    bool send(const std::string& text);
    void stop();
    /// Hands a message to the running request of the session in view: queued for after it completes, or steering it now.
    /// False when it was not taken.
    bool follow_up(const std::string& text, bool steer);
    /// Follow-ups sent during the current request that have not started yet.
    int waiting_follow_ups = 0;
    /// Steering messages shown in the thread at once, with "Mason reads this at its next step" under them, until the
    /// model is given them (docs/design/run-fixes.md §2).
    live::Waiting waiting_steers;
    /// Runs the follow-ups a stopped or failed request left waiting.
    void run_queued();
    /// Answers the pending approval.
    void answer(bool allow);
    /// "Always Allow…": keeps the rule for the project of the session that asked, and allows. Throws Error with what is
    /// wrong with the rule; then the question still waits.
    void allow_always(const std::string& typed);
    /// "Allow all commands this session" on a command's ask: allows it and every later command of the asking session,
    /// in memory only (docs/design/access.md, board B).
    void allow_commands_this_session();
    /// The pill's ✕: commands in the session in view ask again.
    void ask_commands_again();
    /// Answers a pending question with its own choices (the sandbox question) by the chosen one's index.
    void answer_choice(size_t index);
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
    /// Emitted when a command has put text in the box of the session in view.
    sigc::signal<void()> draft_suggested;
    /// Tells the user which MCP servers are registered and what each may call.
    void show_mcp_servers();
    /// Mason's data folder, or an empty path when it could not be opened.
    fs::path home() const { return store_ ? store_->home() : data_home(); }
    /// Asks a registered MCP server what tools it offers, for the Settings page. The answer lands in `mcp_offered`.
    void discover_mcp(const std::string& name);
    std::map<std::string, std::vector<McpTool>> mcp_offered;
    /// Asks a server that is not registered yet what tools it offers, for the Add tools dialog. `done` runs on the main
    /// thread with the tools, or with why it could not ask.
    void discover_new_mcp(const McpServer& server, std::function<void(const std::vector<McpTool>&, const std::string&)> done);
    /// Settings › Web search's Test: one search with the saved choice, off the main thread; `done` runs on it.
    void test_web_search(std::function<void(const web::SearchCheck&)> done);
    std::string mcp_busy;  ///< The server being asked, or empty.
    /// "/schedule ..." typed in the request box: list, add, switch or remove a schedule, or run one now.
    void schedule_command(const std::string& arguments);
    /// Runs every schedule that is due (or the one named), one after another, each as its own unattended session.
    void run_due_schedules(const std::string& only = "");
    /// Reads a listed session whole. One that can't be read leaves the list, which names its file instead.
    bool readable(const std::string& id);
    /// A system notification for something that happened while the window was in the background.
    sigc::signal<void(const std::string& title, const std::string& body)> notification;

    // ---- trusting a folder (docs/design/review-fixes.md §4) ----
    /// True when the user trusts the folder. Else the window asks and nothing goes on: `then` runs after a yes, `kept`
    /// after a no.
    bool trusts(const std::string& folder, std::function<void()> then, std::function<void()> kept = nullptr);
    /// The window asks about this folder and answers with answer_trust.
    sigc::signal<void(const std::string& folder)> trust_question;
    void answer_trust(bool yes);

    // ---- background runs ----
    /// Starts a request as a background run, in its own worktree. `git` answers what a project without Git asks:
    /// "" asks (through git_question), "init" initialises a repository, "here" runs in the project folder.
    /// False when it was not taken; when it can't start later on, the text is back in the box.
    bool run_in_background(const std::string& text, const std::string& git = "");
    /// The project has no Git repository and the user has not chosen yet: the window asks, then runs it again with the answer.
    sigc::signal<void(const std::string& text)> git_question;
    /// `request` is the question the user saw: the answer never goes to one that came after it.
    void background_answer(const std::string& id, const std::string& request, bool allow, int choice = -1);
    void background_apply(const std::string& id, const std::vector<std::string>& paths);
    void background_discard(const std::string& id);
    void background_stop(const std::string& id);
    /// Shows a background run's session, read again from disk, in the thread.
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
    /// Whether `item` has changes to review, worked out on a worker thread (a session listed from the index is read
    /// there too). Empty until the first answer; `changed` follows each answer. The answer is kept per session until
    /// its requests, decisions, state or save time change.
    std::optional<bool> review_known(const Session& item);
    /// The session read whole (a listed summary is loaded first), or null when it cannot be read. Every path that
    /// copies a session to change, save or export it goes through this.
    Session* whole(const std::string& id) const;
    /// What to say while the session in view is open in another mason, or its background run is going: it shows here
    /// for reading (docs/design/review-fixes.md §14). Empty when it is open here.
    std::string elsewhere;
    void keep_file(const std::string& path);
    void keep_all();
    void undo_file(const std::string& path);
    void undo_all();
    void undo_part(const std::string& path, size_t hunk);
    void undo_run(const std::string& turn_id);
    /// The header's "Keep these" / "Undo these" for the files a Changes filter shows.
    void keep_these(const std::vector<std::string>& paths);
    void undo_these(const std::vector<std::string>& paths);
    /// Rewinds to before this request (docs/design/steps-and-rewind.md §4). Returns the request's text for the request
    /// box, or nothing when a run is going or the request is not found.
    std::optional<std::string> rewind(const std::string& turn_id, mason::keep::Rewind what);
    void rename_session(const std::string& id, const std::string& title);
    /// The session's reasoning level: "" for the server's default, or off, low, medium, high (as /reasoning).
    /// The Thinking choice of the session, or of the chat: empty for Auto, else off, low, medium or high. It never
    /// reloads the model.
    std::string thinking(bool in_chat) const;
    void set_thinking(const std::string& choice, bool in_chat);
    /// The project's files for the Files panel and the @ picker (at most 2,000), read again when older than a few
    /// seconds or for another project.
    const std::vector<std::string>& project_files();
    const std::vector<std::string>& files_of(const std::string& project);
    /// A/M marks for the files the current session changed (file_mentions::marks), the files the user undid left out.
    mason::file_mentions::Marks file_marks();
    /// Takes one file off the session's references (the chips over the request box).
    void remove_reference(const std::string& path);
    /// Forks the current checkout, pending edits included, into a sibling Git worktree `PROJECT-NAME` on the branch
    /// `mason/NAME`, and continues the conversation there in a new session.
    void fork_into_worktree(const std::string& name);

    // ---- comments and milestones ----
    /// Pins a note to a line of a diff. It is sent with the next request. Returns false when it could not be added.
    bool add_comment(const std::string& path, const DiffLine& row, const std::string& note);
    void remove_comment(const std::string& id);

    // ---- design (docs/design/design-tools.md §4) ----
    /// The design state of the session's project, made on first use and watched while the app runs; nothing when
    /// there is no session. The tab, the thread cards and the message box chips all read it.
    design::DesignState* design_state();
    /// Emitted on the main thread with the paths under design/ that changed (a write, a partial write, a file moved
    /// outside Mason, or variants starting and ending).
    sigc::signal<void(const std::vector<std::string>&)> design_changed;
    /// Pins a comment to an element of a frame; it goes with the next request like a line comment.
    bool add_design_comment(const std::string& frame, const std::string& selector, const std::string& text, const std::string& description, double x, double y, const std::string& note);
    /// Edit text: writes the change back, or makes it a comment when the old text is there more than once.
    void design_text_edit(const std::string& frame, const std::string& before, const std::string& after);
    /// Knobs › Keep: writes the value into the frame or tokens.css.
    /// Variants › Keep this one.
    void keep_design_variant(const std::string& original, const std::string& chosen);
    /// True (and says so) while a run works on the session in view: the tab's changes wait for it to end.
    bool design_busy();
    /// A user change to the design files (docs/design/design-live.md: Apply myself, Link to…, Restore, Done in the system
    /// review): runs `change` on a copy of the session, keeps it, and reloads the design state. Refused while a run works
    /// on the session. False when it failed (the notice says why).
    bool design_change(const std::function<void(Session&)>& change);
    /// Open in Design on a reply's ```html block: saves it as a new frame and returns its path, or "".
    std::string open_reply_page(const std::string& html, int reply);
    /// The design comments the running request answers: their pins stay until the run ends.
    std::vector<ReviewComment> answering_pins;
    /// Variants: one helper per variant on the same model, as a request in this session.
    void run_design_variants(const std::string& frame, int count, const std::string& direction);
    /// Opens a session handed over by `mason` (`--open-session FILE`): an id already here is selected, not copied.
    /// Returns false when the file could not be read.
    bool open_handed_off(const std::string& file);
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
    /// Opens a new session holding the conversation before this request, with the request in its message box.
    void fork_session(const std::string& turn_id, bool restore_files);
    void export_session(const std::string& id, const std::string& path, bool sanitize);
    void import_session(const std::string& path, const std::string& workspace);

    // ---- computer use (docs/design/computer-use.md) ----
    /// The app Mason is using now, for the strip "Mason is using Paint · Esc to stop"; empty when it is not.
    std::string computer_app;
    sigc::signal<void(const std::string&)> computer_changed;
    /// Settings › Computer use, stored in computer-use.json.
    computer::Settings computer_settings() const;
    void set_computer_enabled(bool on);
    void set_show_hidden_after(bool on);
    /// Removes an app from Always-allowed apps or Denied apps.
    void forget_computer_app(const std::string& id, bool denied);

    // ---- chat ----
    const std::vector<ChatConversation>& chats() const { return chats_; }
    /// The chat files that can't be read, in words for the end of the list; empty when all can.
    std::string unreadable_chats() const { return chat_store_ ? chat_store_->unreadable_words() : ""; }
    std::string chats_folder() const { return chat_store_ ? chat_store_->folder().string() : ""; }
    const ChatConversation* chat() const;
    std::string chat_selection;
    bool chat_running = false;
    /// The chat being answered, which need not be the one in view, or the one answered last.
    std::string running_chat;
    bool answering_here() const { return chat_running && running_chat == chat_selection; }
    /// The answer being written: thinking, text and tool steps, as they arrive.
    live::Turn chat_turn;
    /// Why the last answer did not arrive, until the next message is sent.
    std::string chat_problem;
    /// The line over the message box of the chat in view, when nothing waits there (message_box::over_chat).
    std::string chat_line() const;
    void select_chat(const std::string& id);
    /// Reads the chats again, so ones mason chat made or continued appear. Never while a reply is running.
    void reload_chats();
    void new_chat();
    /// Sets the selected chat's reasoning level ("default" for the server's own), output limit (0 for none) and pinned reference.
    void configure_chat(const std::string& reasoning, int max_tokens, const std::string& reference);
    /// Asks before the chat is deleted.
    void delete_chat(const std::string& id);
    void attach_to_chat(const std::string& path);
    void detach_from_chat(const std::string& name);
    /// Sends a message in the chat in view, or keeps it for the model that loads. False when it was not taken.
    bool send_chat(const std::string& text);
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

    // ---- message boxes (docs/design/review-fixes.md §18 and §25) ----
    /// What is typed and attached in every session's and every chat's box, and the messages that wait for a model.
    message_box::Drafts drafts;
    message_box::Waiting held;
    /// The box of the session in view, and of the chat in view.
    const std::string& box() const { return selection; }
    std::string chat_box() const { return message_box::of_chat(chat_selection); }
    message_box::Message& draft() { return drafts[box()]; }
    message_box::Message& chat_draft() { return drafts[chat_box()]; }
    /// A picture for the next request of the session in view, the same as @image.png (docs/design/harness-parity.md §13):
    /// from a file, or as its data. At most five go with one request; one of the same name takes the place of the other.
    void attach_image(const std::string& path);
    void attach_picture(const std::string& name, const std::string& data);
    /// A new session in a project that was picked. What is typed in one that has not started goes along: the same request,
    /// for another project.
    void pick_project(const std::string& folder);
    /// The line above a box: its message waits for the model, or for what runs before it. Empty when none waits.
    std::string held_line(bool in_chat) const;
    /// Cancel on that line: the model stops loading, and what waited is back in its box.
    void cancel_held(bool in_chat);
    /// Writes what is typed to disk when it changed, once a second and as Mason closes.
    void keep_drafts();

    // ---- the model in use (docs/design/models-page.md) ----
    // One choice for the whole app: every screen shows and changes this.
    std::optional<ModelEndpoint> endpoint;
    std::string endpoint_name;
    /// The models Mason has loaded; none of them is in use while a connected server's model is.
    const LoadedModels& loaded() const { return loaded_; }
    /// The one in use when Mason loaded it, else null.
    const ModelServer* server() const { return loaded_.in_use(); }
    static model_card::Settings settings_of(const ModelServer& server) { return {server.context, server.cpu_only, server.cache}; }
    /// Uses a connected server's model. The models Mason loaded stay loaded.
    void use(const ModelEndpoint& chosen, const std::string& name);
    /// Uses a loaded model: the next request goes to it.
    void use_loaded(const std::string& path);
    /// The title bar's choice: a loaded model is used at once, another is loaded and the one in use stops.
    void pick_model(const LocalModel& model);
    /// Loads a model as the one in use and stops the one before it, or keeps it with `alongside`. Without a context the
    /// settings Mason remembers for it are used. `remember` keeps these settings for it. What would stop a model that
    /// is answering waits until the request ends.
    void start_model(const LocalModel& model, model_card::Settings settings = {}, bool alongside = false, bool remember = false);
    /// Stops a loaded model. When it was in use, another loaded one is used next.
    void unload(const std::string& path);
    /// The model being started, with what, and the step it is on ("inspect", "load", "check", "ready"), or empty.
    std::string starting_path, starting_stage;
    model_card::Settings starting;
    /// The model that loads when the running request ends, or empty.
    std::string waiting_path() const { return waiting_load_ ? waiting_load_->model.path : ""; }
    /// Whether the model in use declares that it thinks: the Thinking button shows.
    bool model_thinks() const;

    // ---- the models on this computer ----
    /// Models served by a server the user runs (and Mason's own, which are in `loaded`).
    std::vector<RunningServer> servers;
    /// The servers have been looked for since Mason started, and are being looked for now. Only this computer is asked.
    bool servers_known = false, servers_looking = false;
    void look_for_servers();
    std::vector<LocalModel> local_models;
    /// The vision companion files among them, which load with the model beside them (companion_files).
    std::set<std::string> companions;
    /// Each local model's memory needs from its metadata, read with the scan, by path.
    std::map<std::string, MemoryProfile> profiles;
    std::string runtime_path;
    void refresh_models(bool start_last_if_needed = false);
    /// True while the model folders are scanned (on their own thread, beside a model that is starting).
    bool scanning_models() const { return scanning_; }
    /// When the folders were last looked through.
    std::time_t models_checked_at = 0;
    /// Moves a model's files to the Trash, then scans again. Not while it is loaded.
    void trash_model(const LocalModel& model);
    /// What a model's file or server declares, read again when a server has said something new.
    const DeclaredAbilities& declared(const LocalModel& model) const;
    /// The model's memory needs under these settings, with the starts seen at them.
    MemoryProfile profile_under(const LocalModel& model, const model_card::Settings& settings, const MemoryReading& where) const;
    /// The room for one model (model_card::room_for): on its own card, on several together, or where PyTorch runs.
    model_card::Room room_of(const model_card::Room& all, const LocalModel& model, bool as_it_runs = true) const;
    /// The settings Mason remembers for a model, or suggests.
    model_card::Settings settings_for(const LocalModel& model) const;
    /// Where memory stands now. `read_memory_now` takes a new reading; `memory_changed` follows when it moved.
    MemoryReading memory;
    /// A reading has come back: before that, "can't be read" is not true yet.
    bool memory_read = false;
    model_card::Room room() const;
    void read_memory_now();
    /// "Check again": the engine is asked again which graphics chips it sees.
    void check_engine();
    /// "Get the Vulkan engine": the current build that can use graphics chips, beside the one here.
    void get_vulkan_engine() { update_runtime(true); }
    /// Works out exactly what a model needs at these sizes, in the background and in this order (model_needs).
    /// `memory_changed` follows each figure.
    void measure_needs(const LocalModel& model, const MemoryReading& where, bool cpu, std::vector<int> sizes);
    /// Then the other models here, at a few sizes each, so a list says what the card would say. One at a time, after the model
    /// on the card and never beside a load. Asked for whenever a page is drawn: each file is measured once.
    void measure_files();
    /// Goes up with every figure that arrives.
    int figures = 0;
    sigc::signal<void()> memory_changed;
    /// Whether the engine in use knows an architecture; nothing while that can't be told.
    std::optional<bool> engine_loads(const std::string& architecture) const { return runtime_library_ ? llama::loads(*runtime_library_, architecture) : std::nullopt; }
    bool engine_read() const { return runtime_library_ != nullptr; }
    /// Discover: one state for its page, the title bar's list and the card's dropdown. Made when it is first asked for.
    DiscoverState& discover_state();

    // ---- Hugging Face and downloads ----
    /// What the search found, as it arrives; `hub_problem` when it could not look.
    std::vector<models_view::Found> hub_found;
    std::string hub_query, hub_problem;
    bool hub_busy() const { return hub_task_.busy(); }
    void search(const std::string& query);
    /// Models that fit this computer, offered while it has none. Read once.
    std::vector<models_view::Found> suggestions;
    void find_suggestions();
    /// What is used for the generation settings nobody set, for the model in use. It is asked for behind the page, again
    /// when the model changes or after half a minute, and `changed` follows. For the main loop only.
    const generation::Defaults& generation_defaults();
    /// The Hugging Face model opened on the Models card, before it is downloaded (docs/design/model-fit.md, section 9).
    /// `model` stands in for its file; `header` comes when it has been read.
    struct HubModelOpen {
        models_view::Found found;
        LocalModel model;
        std::optional<hub::Header> header;
        /// What the build needs, when Discover knows it: the engine's own figures.
        std::optional<MemoryProfile> known = std::nullopt;
        bool failed = false;
        int turn = 0;  ///< which opening this is: the answer to an earlier one is not for it
    };
    std::optional<HubModelOpen> hub_open;
    void open_on_card(const models_view::Found& found);
    /// Discover may know more of the opened build by now.
    void know_open();
    /// The file of a build that is on this computer already, or null.
    const LocalModel* on_this_computer(const models_view::Found& found) const;
    /// Whether a build can be downloaded now, and what its button says: "Get · 17.6 GB", then how the download stands.
    std::pair<std::string, bool> get_words(const models_view::Found& found) const;
    /// Downloads a build and its picture reader. Nothing loads by itself.
    void fetch(const models_view::Found& found);
    std::optional<DownloadState> download;
    /// Downloads that stopped before they finished (Pause, or Mason quit), oldest first.
    std::vector<UnfinishedDownload> paused_downloads;
    /// Newer versions of the models that are here (docs/design/model-pages.md §7), from the list `mason` shares.
    std::optional<ModelUpdate> newer_of(const LocalModel& model);
    /// The download that brings the newer version of a model, while it isn't finished.
    std::optional<UnfinishedDownload> newer_coming(const LocalModel& model);
    /// Asks Hugging Face while Models is open, for each repository once a day.
    void look_for_newer();
    /// Reads the repository once more, so an answer from this morning can't start the wrong download, and gets what changed.
    void get_newer(const LocalModel& model);
    /// The model whose repository is being read for that.
    std::string getting_newer;
    /// Reads the paused downloads again (another window or `mason` may have changed them).
    void refresh_downloads();
    /// Pause keeps the partial file; Resume continues from it; Cancel deletes it.
    void pause_download();
    void resume_download(const std::string& key);
    void cancel_download(const std::string& key);
    /// Every download that has not finished, as the tabs and panels count them, and what that leaves of the disk.
    std::vector<model_panels::Job> download_jobs() const;
    model_panels::Disk download_disk() const;

    // ---- trying a model ----
    /// Test speed: one short reply from the model in use. The speed its server reports goes on the model's record
    /// (records::record_speed), so the card, Files and the terminal show the same number.
    bool speed_testing = false;
    void test_speed();

    // ---- a model that can't read images ----
    /// The running request waits for an answer to "This model can't read images".
    bool image_ask() const { return approval && approval->tool == ApprovalRequest::kReadImages; }
    /// A model on this computer that reads images and fits.
    std::optional<model_card::ImageModel> image_model() const;
    /// Switch model: that one is loaded or used, and the request carries on with it.
    void switch_for_images();
    /// Keep going without, or go on with the model in use now.
    void answer_images(bool switched);

    /// What Mason is doing with llama.cpp ("Finding the current llama.cpp release…"), or empty.
    const std::string& engine_busy() const { return engine_task_.label; }
    /// How much of the engine being downloaded is here, from 0 to 1.
    double engine_fraction = 0;
    void cancel_engine() { if (engine_task_.busy()) engine_task_.cancel->store(true); }
    /// How the engine stands: the tab's news, the panel's notice and what is beside its name.
    model_panels::Engine engine_state() const;
    void install_runtime();

    // ---- a newer llama.cpp (§B) ----
    /// The newer release for the llama.cpp Mason manages, when there is one. The shell draws a dot on its Models row.
    std::optional<llama::Release> runtime_update;
    /// When GitHub was last asked, or 0.
    std::time_t runtime_checked_at = 0;
    /// Checks at start and once a day, cached in runtime-check.json.
    void check_runtime();
    /// Update llama.cpp: installs the newer build beside the old one, then offers to reload a running model on it.
    void update_runtime(bool vulkan = false);
    /// The model to reload on the new build, and that build: the window asks `Reload <model> on b<new>?`.
    sigc::signal<void(const std::string& model, const std::string& build)> reload_asked;
    void reload_on_new_runtime();
    /// The user's own llama-server, or empty to go back to the build Mason manages.
    void choose_runtime(const std::string& path);

    // ---- a model that needs a newer llama.cpp (§C) ----
    struct PickState {
        enum class Kind { Selectable, NeedsRuntime, OwnRuntimeTooOld };
        Kind kind = Kind::Selectable;
        /// `Needs a newer llama.cpp · you have b<old>` or `Needs a newer llama.cpp than the one at <folder>`.
        std::string text;
    };
    /// Whether the picker may load this model with the runtime in use.
    PickState pick_state(const std::string& path) const;
    /// Update and load: installs the latest llama.cpp, then loads the model.
    void update_runtime_and_load(const std::string& path);

    // ---- loaded means ready (§D) ----
    struct ModelChip {
        enum class State { None, Loading, Ready, Failed };
        State state = State::None;
        std::string text, reason;
    };
    /// The title-bar chip: `<model> · local`, `<model> · loading`, `No model running`, `Couldn't load <model>`.
    ModelChip model_chip() const;
    /// Stops a load at once (Cancel in the composer, or Esc in the chip). Messages that wait for it go back to their boxes.
    void cancel_load();
    /// Why the last load failed, and which model; cleared by the next load.
    std::string load_failure, load_failure_model;
    /// The loading percentage from the server log, or -1.
    int load_percent = -1;

    // ---- no model, no send (docs/design/small-model-harness.md §7) ----
    /// Whether the composers may send: ready, loading, the chosen Mason-run model stopped, or no model chosen.
    models_view::SendGate send_gate() const;
    /// Load <model>: starts the model chosen last with its remembered context and device, as Models does.
    void load_chosen();
    /// Open Models, from a composer's no-model line.
    sigc::signal<void()> models_requested;
    /// Open Discover, where it was left.
    sigc::signal<void()> discover_requested;

private:
    /// What the library of the runtime in use can load, read with the model scan.
    std::shared_ptr<const llama::Library> runtime_library_;
    std::string runtime_library_path_;
    /// The update being downloaded, and what Restart now installs.
    CancelToken update_cancel_;
    std::thread update_thread_;
    fs::path update_file_;
    updates::Kind update_kind_ = updates::Kind::None;
    /// Installs the downloaded update, and reopens Mason when `relaunch`.
    bool install_update(bool relaunch);
    sigc::connection update_wait_, runtime_timer_;
    /// The model the last runtime update left running on the old build.
    std::string reload_path_;
    std::thread speed_thread_;
    /// Runs after a load succeeds: sends a held message and removes older managed builds.
    void model_ready_now();
    /// Starts a request in the session in view, or keeps it for the model that loads. `work` is what Mason does there in
    /// place of a request.
    bool submit(const std::string& text, message_box::Work work = nullptr);
    /// Starts a request in its session, whatever is in view. False when it could not start; the user is told why.
    bool begin(const message_box::Outgoing& message);
    bool begin_chat(const message_box::Outgoing& message);
    /// Shows the chats as the store has them now.
    void read_chats();
    /// Whether a request can start in a session, which opens it. When it can't, the user is told why.
    bool may_start(const std::string& id);
    /// Sends what waited, each message in its own session or chat: when a model is ready, and when a request or an answer
    /// has ended. What can't be sent goes back to its box.
    void send_held();
    std::string drafts_saved_;

    /// Runs `work` on the main thread soon. Safe to call from any thread. With `state` false, `changed` does not follow.
    void post(std::function<void()> work, bool state = true);
    void drain();
    void replace(const Session& session);
    /// Lists the store's sessions again, keeping the ones already read whole here.
    void relist();
    /// Saves a changed session and shows it.
    void keep(Session& session);
    /// Whether a session can be deleted now; when it can't, the user is told why.
    bool may_delete(const std::string& id);
    /// The run in this session is over: its copy gets what the user changed meanwhile.
    void end_run(Session& session);
    void remove_session(const std::string& id);
    void remove_chat(const std::string& id);
    /// Runs or resumes a download as model-page work; the strip shows it until it finishes or pauses.
    void run_download(const UnfinishedDownload& job);
    /// One kind of work with models, on its own thread: one at a time of each kind.
    struct Task {
        std::thread thread;
        CancelToken cancel;
        std::string label;
        bool busy() const { return !label.empty(); }
    };
    Task engine_task_, load_task_, adopt_task_, hub_task_, header_task_, download_task_, newer_task_, get_newer_task_;
    ModelUpdates model_updates_;
    /// The download that runs now.
    std::optional<UnfinishedDownload> download_job_;
    /// When it last looked for newer versions, and in which scan's models.
    std::chrono::steady_clock::time_point newer_looked_{};
    std::time_t newer_scan_ = 0;
    /// A model's memory needs as they were read, without any settings.
    MemoryProfile raw_profile(const LocalModel& model) const;
    void read_open_header();
    int hub_turn_ = 0;
    /// Starts the work. It gets a progress callback and a cancel token; what it returns runs on the main thread.
    using TaskWork = std::function<std::function<void()>(const std::function<void(const std::string&)>&, const CancelToken&)>;
    void run_task(Task& task, const std::string& label, TaskWork work);
    /// Installs a llama.cpp release on the engine task, with how far it is.
    std::string install_engine(const llama::Release& release, const std::function<void(const std::string&)>& progress, const CancelToken& cancel);

    LoadedModels loaded_;
    /// A server taken off the list of model servers is not offered or used any more. Whether its model was in use.
    bool drop_removed_servers();
    /// Shows the loaded model in use as `endpoint`, or none.
    void show_in_use();
    /// The model in use changed: a request waiting for one that reads images carries on.
    void after_switch();
    /// A request or a chat is using this model now.
    bool answering(const ModelServer& server) const;
    /// The models the running request and the chat started with.
    ModelEndpoint run_endpoint_, chat_endpoint_;
    struct WaitingLoad {
        LocalModel model;
        model_card::Settings settings;
        bool alongside = false, remember = false;
    };
    /// Loads when the running request ends; and the model a request was using when it asked about images.
    std::optional<WaitingLoad> waiting_load_, paused_model_;
    void start_waiting();
    /// The choice made while another model was loading.
    std::function<void()> next_load_;
    bool reading_memory_ = false, read_memory_again_ = false;
    std::thread needs_thread_;
    CancelToken needs_cancel_;
    std::string needs_key_;
    std::set<std::string> files_measured_;
    mutable std::map<std::string, DeclaredAbilities> declared_;
    mutable long long declared_stamp_ = -1;
    /// What the search box says now, and the memory a downloaded model could use.
    std::string hub_wanted_;
    bool suggestions_read_ = false;
    generation::Defaults defaults_;
    std::optional<ModelEndpoint> defaults_of_;
    std::string defaults_path_;
    std::chrono::steady_clock::time_point defaults_at_;
    Task defaults_task_;
    double room_for_download() const;

    std::unique_ptr<DiscoverState> discover_;
    std::unique_ptr<SessionStore> store_;
    /// The folder the user is being asked about, and what goes on after the answer.
    std::string trust_folder_;
    std::function<void()> trust_then_, trust_kept_;
    std::unique_ptr<OpenSessions> open_;
    std::string looked_at_;
    /// Opens the session in view and leaves the others; `say` emits `changed` when that changes what the window shows.
    void look_at_session(bool say);
    /// Opens a session to change it. False, with a notice, while another mason has it open.
    bool claim(const std::string& id);
    /// Whether a background run is working in the session.
    bool works_in_background(const std::string& id) const;
    /// The session in view, to be changed: every path that saves it starts here. Null, with a notice, while another
    /// mason has it open.
    const Session* editable();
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
    /// One design state per project, kept while the app runs; each listener posts to the main thread.
    std::map<std::string, std::unique_ptr<design::DesignState>> design_states_;
    CancelToken chat_cancel_;
    /// Sessions listed from the index are partial until opened: session() reads the selected one whole.
    mutable std::vector<Session> sessions_;
    /// How many times each session was replaced here, and how many times the whole list was: the cache key for what
    /// depends on a session's changes (no file bodies hashed).
    std::string background_print_, chats_print_;
    std::map<std::string, uint64_t> session_versions_;
    uint64_t sessions_epoch_ = 0;
    uint64_t session_version(const std::string& id) const {
        const auto found = session_versions_.find(id);
        return (found == session_versions_.end() ? 0 : found->second) + (sessions_epoch_ << 32);
    }
    struct ReviewWork {
        std::mutex lock;
        std::deque<std::tuple<std::string, std::string, std::optional<Session>>> jobs;  ///< key, id, the session when whole
        bool running = false;
    };
    std::shared_ptr<ReviewWork> review_work_ = std::make_shared<ReviewWork>();
    std::thread review_thread_;  ///< joined before the controller (and the session writer) goes away
    std::map<std::string, std::pair<std::string, bool>> review_cache_;
    std::map<std::string, std::string> review_asked_;  ///< id → the key being worked out

    Glib::Dispatcher dispatcher_;
    std::mutex queue_lock_;
    /// Work for the main thread, and whether it changes state (then `changed` follows) or only the live turn.
    std::deque<std::pair<std::function<void()>, bool>> queue_;
    /// Engine events on their way to the main thread, in order. A worker adds to it and wakes the main thread once;
    /// the main thread takes everything that piled up since, so a fast stream is applied in batches.
    struct FeedEntry {
        bool chat;
        AgentEvent event;
    };
    std::mutex feed_lock_;
    std::vector<FeedEntry> feed_;
    bool feed_posted_ = false;
    void feed(bool chat, AgentEvent event);
    void flush_feed();
    /// Changed files by session, kept until the session's changes or decisions change.
    mutable std::map<std::string, std::pair<std::string, std::vector<mason::keep::File>>> files_cache_;
    std::vector<std::string> project_files_;
    std::string project_files_root_;
    std::chrono::steady_clock::time_point project_files_read_{};

    std::thread run_thread_, scan_thread_;
    CancelToken scan_cancel_;
    bool scanning_ = false, scan_again_ = false;
    /// At launch: the model used last starts at once (or the server it ran on is adopted after /health), while the
    /// model folders are scanned beside it (docs/design/harness-speed.md §9).
    void start_remembered();
    CancelToken run_cancel_;
    /// The questions of the run and of the chat, between the threads that ask them and the cards (`approval`, `chat_approval`).
    OpenQuestion<bool> question_;
    OpenQuestion<ChatAnswer> chat_question_;
    /// Shows on `card` what is asked now: another question, or none once it is answered or nobody needs the answer.
    template <typename Answer>
    void show_question(const OpenQuestion<Answer>& question, std::optional<ApprovalRequest>& card);
    /// False once the controller is going away; read from worker threads, so atomic.
    std::shared_ptr<std::atomic<bool>> alive_ = std::make_shared<std::atomic<bool>>(true);
    background::Watcher background_watcher_;
};

}  // namespace mason::app
