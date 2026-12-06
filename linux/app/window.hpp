// The main window: a sidebar of projects and sessions, and the Code and Models pages.
#pragma once
#include <adwaita.h>
#include <gtkmm.h>

#include <array>

#include "gpu.hpp"
#include "language.hpp"
#include "model_memory.hpp"
#include "palette.hpp"
#include "controller.hpp"
#include "browser.hpp"
#include "chat.hpp"
#include "abilities.hpp"
#include "derived.hpp"
#include "check_words.hpp"
#include "notes.hpp"
#include "preview.hpp"
#include "style.hpp"
#include "keep.hpp"

#include <set>

namespace mason::app {

/// When the coding model does not declare image input, says so and offers the models here that do, each with its
/// record for `job` ("visual" or "computerUse") and a Use button that starts it. Nothing when the model reads images.
void advise_images(Gtk::Widget& parent, Controller& controller, const std::string& job);

/// A branch mark drawn in the widget's colour, for Background (checks_card.cpp).
Gtk::Widget* branch_icon(int size);
/// Escapes text for Pango markup.
std::string escape(const std::string& text);
/// Inline Markdown (bold and code) as Pango markup.
std::string inline_markup(const std::string& text);
/// Removes every child of a box.
void clear(Gtk::Box& box);
/// A small label styled as secondary text.
Gtk::Label* dim_label(const std::string& text);
/// Text that wraps and, unless told otherwise, can be selected with the pointer.
Gtk::Label* text_label(const std::string& text, bool selectable = true);
/// A tool's name as a person reads it: "read file".
std::string label_of(const std::string& tool);
/// Changed lines with two lines of context; a row with kind 0 marks a gap.
std::vector<DiffLine> visible_rows(const std::vector<DiffLine>& rows);
/// A model's answer: prose with headings, bullets and inline code, and fenced code as scrollable blocks.
Gtk::Widget* answer_view(const std::string& text);
/// A table from an answer: its cells in a grid, and its numeric columns as bars against the first column.
Gtk::Widget* table_card(const TableData& table);

/// The Models page: running servers, the llama.cpp runtime, local model files and Hugging Face. Choosing a local
/// model pushes its panel: the context ladder with its memory fit, starting, and what else can be done with it.
class ModelsPage : public Gtk::Box {
public:
    explicit ModelsPage(Controller& controller);
    void refresh();
    /// Emitted when the user asks to talk to the running model in Chat.
    sigc::signal<void()> open_chat;

private:
    Controller& controller_;
    AdwNavigationView* navigation_ = nullptr;
    Gtk::ScrolledWindow library_;
    Gtk::Box content_{Gtk::Orientation::VERTICAL, 24};
    Gtk::Entry search_;
    std::string shown_;  ///< A fingerprint of what is displayed, so unchanged state does not rebuild the page.
    Gtk::Label* status_label_ = nullptr;  ///< Owned by the page; reset whenever the page is rebuilt.
    Gtk::ProgressBar* progress_ = nullptr;
    /// The graphics and memory readings: taken off the main thread every two seconds while the page is on screen.
    GpuSample gpu_;
    MemoryReading memory_;
    bool gpu_reading_ = false;
    std::vector<AdwActionRow*> gpu_rows_;  ///< Owned by the page; reset whenever the page is rebuilt.
    std::vector<std::pair<AdwActionRow*, LocalModel>> local_rows_;
    AdwPreferencesGroup* local_group_ = nullptr;
    /// Vision companion files are listed under their model; this shows them as rows of their own too.
    bool show_companions_ = false;
    std::shared_ptr<bool> alive_ = std::make_shared<bool>(true);
    sigc::connection gpu_timer_;
    void read_gpu();
    /// The memory note under each local model, updated in place with each reading.
    void update_local_rows();
    std::string local_subtitle(const LocalModel& model) const;

    // ---- one model's panel (model_detail.cpp) ----
    struct Detail {
        Gtk::Widget* status_dot = nullptr;
        Gtk::Label* status = nullptr;
        std::vector<std::pair<Gtk::ToggleButton*, int>> steps;
        std::vector<Gtk::Label*> step_memory;
        Gtk::Widget* fit_dot = nullptr;
        Gtk::Label *fit_title = nullptr, *device = nullptr, *fit_detail = nullptr, *explanation = nullptr;
        Gtk::ProgressBar* bar = nullptr;
        Gtk::Box* suggestion_row = nullptr;
        Gtk::Label* suggestion = nullptr;
        Gtk::ToggleButton *gpu = nullptr, *cpu = nullptr;
        Gtk::Button *start = nullptr, *use = nullptr, *chat = nullptr, *trash = nullptr;
        Gtk::Label *start_label = nullptr, *use_note = nullptr;
        /// What the record or an estimate says about the chosen context size.
        Gtk::Label* context_note = nullptr;
    };
    Detail detail_;
    AdwNavigationPage* detail_page_ = nullptr;
    std::optional<LocalModel> detail_model_;
    std::string detail_shown_;
    int detail_context_ = 0;
    bool detail_cpu_ = false;
    bool detail_chosen_ = false;  ///< The user picked a step or device; until then the panel follows the suggestion.
    bool detail_updating_ = false;
    void open_detail(const LocalModel& model);
    void build_detail();
    void update_detail();
    MemoryProfile detail_profile() const;
    bool detail_running() const;
    void confirm_trash();

public:
    ~ModelsPage() override;
};

/// The Settings page: saved approvals, agents and commands, MCP servers, and schedules.
class SettingsPage : public Gtk::ScrolledWindow {
public:
    explicit SettingsPage(Controller& controller);
    void refresh();
    /// Rebuilds the page when a background run's state changed since it was shown. Called every second.
    void refresh_background();
    /// Rebuilds the page and scrolls to one of its sections: "pull-request" or "background".
    void show_section(const std::string& section);

private:
    Controller& controller_;
    Gtk::Box page_{Gtk::Orientation::VERTICAL, 24};
    Gtk::Box content_{Gtk::Orientation::VERTICAL, 24};
    std::string shown_;  ///< A fingerprint of what is displayed, so unchanged state does not rebuild the page.
    /// Appearance: light, dark or the system's, and the theme family with a light and dark preview of each.
    void build_appearance();
    void show_appearance();
    GtkWidget* mode_row_ = nullptr;
    std::vector<std::pair<Gtk::ToggleButton*, const theme::Family*>> family_buttons_;
    bool showing_appearance_ = false;
    /// The sections the session bar's chips open. Owned by the page; reset whenever it is rebuilt.
    GtkWidget* delivery_group_ = nullptr;
    GtkWidget* task_group_ = nullptr;
    /// What the Background group last showed, so the page is rebuilt only when a run moved on.
    std::string background_shown_;
    /// The files left unticked in each Done card, by run, kept across rebuilds.
    std::map<std::string, std::set<std::string>> unticked_;
    /// The Done cards the user opened, kept open across rebuilds.
    std::set<std::string> expanded_;
    std::string background_print(const std::vector<std::pair<BackgroundTask, TaskStatus>>& tasks, const fs::path& home) const;
    /// Asks before removing a run's worktree and branch.
    void confirm_discard(const std::string& id, const std::string& title, const std::string& branch, const std::string& place);
public:
    /// The Tools groups the user opened, kept across rebuilds of the page.
    std::set<std::string> open_tool_groups_;

    /// Opens a file in the system's default app, or its folder in the file manager.
    void open_file(const std::string& path, bool folder);
    /// Asks for a name and description, makes .mason/skills/NAME/SKILL.md and opens it.
    void new_skill(const std::string& workspace);

private:
    /// Settings › General: whether Mason checks for a newer release once a day.
    void build_general();
    /// Settings › When Mason changes files: the default for new sessions, and committing after each run.
    void build_changes();
    GtkWidget* updates_row_ = nullptr;
    /// Shows a file's text, read-only.
    void show_text(const std::string& title, const std::string& path, const std::string& text);
};

/// The Chat page: saved conversations, the selected one, and a message box. Chat is not tied to a project: its tools
/// are the web, skills and MCP servers, switched per conversation with the Tools control.
class ChatPage : public Gtk::Box {
public:
    explicit ChatPage(Controller& controller);
    void refresh();

private:
    void refresh_buttons();
    void choose_files();

    Controller& controller_;
    Gtk::ListBox list_;
    Gtk::Box transcript_{Gtk::Orientation::VERTICAL, 16};
    Gtk::ScrolledWindow transcript_scroll_;
    Gtk::Box attachments_{Gtk::Orientation::HORIZONTAL, 6};
    Gtk::TextView draft_;
    Gtk::Button attach_{"Attach…"}, send_{"Send"}, stop_{"Stop"};
    /// Reasoning level, output limit and pinned reference for the selected chat.
    Gtk::MenuButton options_;
    Gtk::Popover options_popover_;
    Gtk::DropDown options_reasoning_;
    Gtk::Entry options_limit_;
    Gtk::TextView options_reference_;
    Gtk::CheckButton options_auto_compact_;
    bool options_updating_ = false;
    std::string options_shown_;
    /// Web, Skills and MCP for the selected chat.
    Gtk::MenuButton tools_;
    Gtk::Popover tools_popover_;
    Gtk::Switch tools_web_, tools_skills_, tools_mcp_;
    Gtk::Label tools_note_, tools_subtitle_;
    std::string tools_shown_;
    bool tools_updating_ = false;
    /// A compact line for one tool step: its mark, the tool and what it was about.
    Gtk::Widget* step_row(const Activity& step);
    /// The card that asks about a host or an MCP call, with Once, Always and No.
    Gtk::Widget* approval_card(const ApprovalRequest& request);
    Gtk::Label model_label_;
    Gtk::Label* live_label_ = nullptr;  ///< Owned by the transcript and reset when it is rebuilt.
    bool updating_ = false;
    std::string list_shown_, transcript_shown_, attachments_shown_;
};

class MainWindow {
public:
    MainWindow(Gtk::Application& application, Controller& controller);
    void present();

private:
    void refresh();
    void refresh_sidebar();
    void refresh_transcript();
    void refresh_composer();
    void refresh_changes();
    void open_project();
    /// The search box over sessions, projects, files, commands and chats (Ctrl+K), and going to what was chosen.
    void show_palette();
    void open_palette_item(const PaletteItem& item);
    Gtk::Widget* turn_widget(const Turn& turn, const std::vector<Activity>& activities, bool live);
    Gtk::Widget* activity_widget(const Activity& activity);
    Gtk::Widget* answer_widget(const std::string& text);

    // ---- the thread-first window (docs/design/thread-first.md) ----
    /// The update card at the sidebar's foot (docs/design/updates-models.md "Shared contracts"); it hides itself when
    /// there is nothing to say. update_card_stub.cpp stands in until update_card.cpp lands.
    Gtk::Widget& update_card();
    Gtk::Box* update_card_ = nullptr;
    void refresh_update_card();
    /// The centre: "session" (a session, or the new-session screen), "chat", "models" or "settings".
    void show_center(const std::string& page);
    std::string center_ = "code";
    /// The sidebar: New session, Search, Models; one group per project with its sessions, then Chats; Add project and
    /// Settings at the foot. Folds to a 52 px rail while the review panel is open, or when the user folds it.
    Gtk::ListBox nav_, foot_;
    Gtk::Box sidebar_box_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Widget* models_dot_ = nullptr;
    bool rail_ = false, rail_chosen_ = false;
    void set_rail(bool rail);
    Gtk::Button rail_toggle_;
    void new_session_here();
    /// The title bar's model chip: a dot and "<model> · local".
    Gtk::Box model_chip_box_{Gtk::Orientation::HORIZONTAL, 6};
    Gtk::Widget* model_dot_ = nullptr;
    Gtk::Label model_chip_label_;
    void refresh_model_chip();
    /// `Why?` beside a model that couldn't load, and the reason it opens.
    Gtk::MenuButton model_why_;
    Gtk::Label model_why_text_;
    /// While a model loads: `Your message will send when the model is ready.` and Cancel, over the request box.
    Gtk::Box held_row_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label held_text_;
    /// The session header (48 px): title, "<project> · <branch>", Changes +N, Preview and ⋯.
    Gtk::Box session_header_{Gtk::Orientation::HORIZONTAL, 10};
    Gtk::Label header_title_, header_where_, header_added_;
    Gtk::Button header_changes_, header_preview_;
    Gtk::MenuButton header_more_;
    std::string header_shown_;
    void refresh_header();
    void rename_session();
    /// The thread and request box columns: 720 px, 520 px while the side panel is open.
    GtkWidget* thread_clamp_ = nullptr;
    GtkWidget* composer_clamp_ = nullptr;
    /// The new-session screen: an 88 px pose, "What should we build in <project>?", the request box and suggestions.
    Gtk::Box new_hero_{Gtk::Orientation::VERTICAL, 14};
    Gtk::Label new_title_;
    Gtk::Box new_suggestions_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Box new_top_, new_bottom_;
    Gtk::MenuButton project_chip_;
    Gtk::Popover project_popover_;
    Gtk::Box project_list_{Gtk::Orientation::VERTICAL, 2};
    void fill_project_list();
    int new_screen_ = -1;  ///< 1 while the new-session screen shows, 0 while the thread does, -1 before either.
    /// One request in the thread: the request bubble, the folded "Worked …" line, the reply and the result card.
    Gtk::Widget* worked_line(const Turn& turn, const std::vector<Activity>& activities, bool live);
    Gtk::Widget* result_card(const Turn& turn, const std::vector<Activity>& activities);
    Gtk::Widget* try_items(const Turn& turn);
    std::set<std::string> worked_open_;
    /// Acts on a result card's button.
    void card_action(const std::string& action, const Turn& turn, const check_words::Result& result);
    /// Opens the side panel on a tab: "changes", "website" (Preview), "files", "moments" or "plan".
    void open_panel(const std::string& panel);
    /// The composer's "+" menu (Notes, Access, Tools, a window, Run in the background) and the "When Mason changes
    /// files" chip with its menu.
    Gtk::MenuButton plus_;
    Gtk::Popover plus_popover_;
    Gtk::MenuButton changes_chip_;
    Gtk::Popover changes_popover_;
    std::array<Gtk::CheckButton*, 3> mode_checks_{};
    Gtk::Switch commit_switch_;
    Gtk::MenuButton comments_pill_;
    Gtk::Popover comments_popover_;
    Gtk::Box comments_list_{Gtk::Orientation::VERTICAL, 4};
    void build_changes_chip();
    void refresh_changes_chip();
    // ---- the review panel (review_panel.cpp, docs/design/thread-first.md §3) ----
    Gtk::Stack side_stack_;
    Gtk::Box review_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Box review_files_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Box review_file_{Gtk::Orientation::VERTICAL, 0};
    std::string review_path_;    ///< The file shown, or empty for the first.
    std::string review_shown_;
    std::string comment_at_;     ///< The line with an open comment box: "<path>|<kind>|<number>".
    void refresh_review();
    void review_step(int step);
    /// Asks Mason to fix the thing a line comment says, now, or with the next message while a run is going.
    void ask_to_fix(const std::string& path, const DiffLine& row, const std::string& note);
    Gtk::Widget* approval_widget(const ApprovalRequest& request);
    /// A background run's "Needs your OK": named for the run, with Allow, Deny and Go to it when another session is in view.
    Gtk::Widget* background_approval_widget(const BackgroundTask& task, const TaskStatus& status, bool in_view);

    Controller& controller_;
    AdwApplicationWindow* window_ = nullptr;
    AdwToastOverlay* toasts_ = nullptr;
    AdwViewStack* stack_ = nullptr;
    GtkWidget* split_ = nullptr;

    Gtk::ListBox sidebar_;
    Gtk::Box transcript_{Gtk::Orientation::VERTICAL, 18};
    Gtk::ScrolledWindow transcript_scroll_;
    Gtk::Box approval_slot_{Gtk::Orientation::VERTICAL, 0};
    Gtk::TextView draft_;
    // ---- Access and Tools (access_tools.cpp): the request box's two chips, and the Add tools dialog ----
    /// What Mason can touch: Changes (the session's permission), Internet (its network choice) and Advanced.
    Gtk::MenuButton access_button_;
    Gtk::Popover access_popover_;
    Gtk::Label access_label_, access_subtitle_, internet_detail_;
    std::array<Gtk::CheckButton*, 4> change_radios_{};
    std::array<Gtk::ToggleButton*, 3> internet_toggles_{};
    bool access_updating_ = false;
    void build_access();
    void refresh_access();
    /// What Mason can use: built-in tools, skills and connectors, switched per project.
    Gtk::MenuButton tools_button_;
    Gtk::Popover tools_popover_;
    Gtk::Label tools_count_, tools_subtitle_;
    Gtk::SearchEntry tools_filter_;
    Gtk::Box tools_list_{Gtk::Orientation::VERTICAL, 2};
    std::vector<std::pair<Gtk::Widget*, std::string>> tool_row_widgets_;
    std::string tools_print_;
    bool tools_dirty_ = true;
    void build_tools_chip();
    /// Counts the rows again when something may have changed; `fill` also rebuilds the open popover's rows.
    void refresh_tools(bool fill);
    void fill_tools();
    void filter_tools();
    /// The Add tools dialog, opened on "skills", "connectors", "extensions" or "languages".
    void show_add_tools(const std::string& section);
    void refresh_add_tools();
    GtkWidget* add_tools_ = nullptr;
    Gtk::Stack* add_tools_stack_ = nullptr;
    Gtk::ListBox* add_tools_sections_ = nullptr;
    Gtk::Box *extensions_list_ = nullptr, *languages_list_ = nullptr, *all_languages_list_ = nullptr;
    Gtk::SearchEntry* language_filter_ = nullptr;
    std::vector<std::pair<GtkWidget*, std::string>> language_rows_;
    bool add_tools_scripts_ = false;  ///< The project has TypeScript or JavaScript, which Mason reads built in.
    void filter_languages();
    std::vector<const Language*> add_tools_languages_;
    std::string add_tools_shown_;
    std::shared_ptr<bool> add_tools_alive_;
    void open_settings();
    // ---- the update notice ----
    GtkWidget* update_banner_ = nullptr;
    Gtk::Button update_close_;
    std::string update_shown_;
    void refresh_update();
    Gtk::Button send_{"Send"}, stop_{"Stop"}, queue_{"Queue"}, steer_{"Steer"}, run_queued_;
    /// "Run in the background" beside Run here, and the line under it that says what that means.
    Gtk::Button background_{"Run in the background"};
    /// Build or Ask, a segmented control in the request box's row.
    Gtk::ToggleButton build_mode_{"Build"}, ask_mode_{"Ask"};
    Permission build_permission_ = Permission::ReviewEdits;  ///< What Build goes back to after Ask.
    Gtk::Label context_count_;  ///< "16k / 32k" in the request box's row.
    int context_window_ = 0;  ///< The model's context window, when the latest run reported it.
    /// Asks, once per project without Git, whether to initialise one or run in the project folder.
    void ask_git(const std::string& text);
    /// Every second: background runs that finished or need an OK, the open run's session, and the Background list.
    sigc::connection background_timer_;
    Gtk::Label waiting_;
    Gtk::Button model_button_;
    Gtk::ToggleButton changes_toggle_;
    Gtk::Box changes_{Gtk::Orientation::VERTICAL, 12};
    /// The notes waiting to go with the next request, above the request box.
    Gtk::Box comments_{Gtk::Orientation::VERTICAL, 4};
    /// Attaches a window of another app to the session.
    Gtk::MenuButton window_button_;
    Gtk::Popover window_popover_;
    Gtk::Box window_list_{Gtk::Orientation::VERTICAL, 4};
    void fill_window_list();
    /// Asks where to save a session, or which exported session to add to a project.
    void choose_export(const std::string& id, const std::string& title, bool sanitize);
    void choose_import(const std::string& workspace);
    std::string comments_shown_;
    /// The side panel shows Moments (the run as a feed), the changes, the plan, the project's files or its pages.
    std::string panel_ = "moments";
    bool adding_milestone_ = false;
    /// The Files panel: the list, or one file being read.
    std::string file_open_;
    int file_line_ = 1;
    bool file_preview_ = false;  ///< An open HTML file shows the running page instead of its source.
    bool file_finding_ = false;  ///< The find row is open over the file's source.
    std::unique_ptr<browser::PageServer> file_pages_;  ///< Serves the project for an HTML file's Preview.
    std::string file_pages_root_;
    void refresh_files();
    void show_file(const std::string& path, int line);
    /// The Website panel. Its widgets are kept while the panel is hidden, so the page stays loaded.
    Gtk::Box website_{Gtk::Orientation::VERTICAL, 8};
    bool website_built_ = false;
    Gtk::Entry web_address_, web_workflow_, web_port_;
    Gtk::Button web_pick_, web_verify_, web_add_, web_server_;
    Gtk::Label web_note_;
    GtkWidget* web_view_ = nullptr;
    std::unique_ptr<browser::PageServer> pages_;
    std::string pages_root_;  ///< The project the page server is for.
    std::string web_page_;    ///< The project page shown, or empty for a server's address.
    std::shared_ptr<preview::DevServer> dev_server_;
    std::optional<PreviewPick> picked_;
    void build_website();
    void refresh_website();
    void show_page(const std::string& page);
    void open_address(const std::string& address);
    void element_picked(const std::string& message);
    /// Moments (activity_panel.cpp): the run as a feed, newest first, with a card for each thing a step made and a
    /// quiet line for the rest. Opening a moment shows its change, report or reads in the panel.
    void refresh_activity();
    /// Opens Moments on the scene that holds this call, or on the feed when the id is empty.
    void show_activity(const std::string& activity_id);
    /// Shows Moments: the feed when `location` is empty, else "end" or "<call id>" or "<call id>|<path>" opened.
    void show_moments(const std::string& location);
    std::string activity_scene_;  ///< What Moments has open: "" for the feed, "end", a call's id, or "<call id>|<path>".
    bool activity_raw_ = false;   ///< Show each call's subject and result exactly as kept.
    double activity_scroll_ = 0;  ///< Where Moments was scrolled, kept while the same view is rebuilt.
    std::string activity_scroll_scene_;
    sigc::connection activity_scroll_watch_;
    /// The side panel: its header over whichever panel is shown. The header stays put while the panel scrolls.
    Gtk::Box side_{Gtk::Orientation::VERTICAL, 0};
    /// The header: "Moments" (and Live while a request runs) or "← Moments", then a shelf of chips for the other
    /// panels and for what the latest run made. Rebuilt only when what it shows changes.
    Gtk::Box surface_{Gtk::Orientation::HORIZONTAL, 8};
    std::string surface_shown_;
    std::string panel_session_;  ///< The session the side panel was last shown for.
    void refresh_surface();
    /// The session bar's chips: the published pull request, and background tasks still going. Read every few seconds.
    Gtk::Button pr_chip_, tasks_chip_;
    std::string chips_project_;
    sigc::connection chips_timer_;
    void refresh_chips(bool force);
    std::string observing_;  ///< The milestone whose observation is being written.
    void refresh_plan();
    Gtk::ScrolledWindow changes_scroll_;
    Gtk::Stack session_stack_;
    ModelsPage models_;
    ChatPage chat_;
    SettingsPage settings_;
    Gtk::Label* live_label_ = nullptr;  ///< Shows the model's streamed words; owned by the transcript and reset when it is rebuilt.
    /// The welcome page's pose: first launch until a project exists, then the open-project pose.
    PoseView* welcome_pose_ = nullptr;

    // ---- Notes (notes_tray.cpp): a tab on the request box, and the tray that slides up from behind it ----
    Gtk::Overlay conversation_overlay_;
    Gtk::Box* composer_card_ = nullptr;
    Gtk::Button notes_tab_;
    Gtk::Label notes_count_;
    Gtk::Revealer notes_revealer_;
    Gtk::Box notes_tray_{Gtk::Orientation::VERTICAL, 10};
    Gtk::Label notes_running_;
    Gtk::Entry notes_entry_, notes_about_entry_;
    Gtk::MenuButton notes_about_button_;
    Gtk::Popover notes_about_popover_;
    Gtk::Box notes_about_chip_{Gtk::Orientation::HORIZONTAL, 2};
    Gtk::Label notes_about_label_;
    Gtk::Button notes_add_{"Add"};
    Gtk::Box notes_empty_{Gtk::Orientation::VERTICAL, 8};
    Gtk::ScrolledWindow notes_scroll_;
    Gtk::Box notes_list_{Gtk::Orientation::VERTICAL, 6};
    Gtk::Box notes_footer_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label notes_sent_;
    Gtk::Box notes_confirm_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label notes_confirm_label_;
    std::vector<ProjectNote> notes_;
    std::vector<bool> notes_current_;
    std::string notes_root_;     ///< The project the notes are for.
    std::string notes_shown_;    ///< A fingerprint of the tray as shown.
    std::string notes_about_;    ///< The file the next note is about, or empty.
    std::string notes_editing_;  ///< The note being edited in place, or empty.
    bool notes_confirming_ = false;
    void build_notes();
    bool notes_open() const { return notes_revealer_.get_reveal_child(); }
    void open_notes(bool open);
    /// Reads the project's notes again. While a request runs they are only read when asked, not on every update.
    void load_notes(bool force);
    void refresh_notes();
    /// After a change to the notes: read them again and show them, once the click that made it is over.
    void notes_changed();
    void add_note();
    /// A toast, with an Undo button when `undo` is given.
    void notes_toast(const std::string& text, std::function<void()> undo);
    Gtk::Widget* note_row(const ProjectNote& note, bool current);
    /// The card at the end of an answer that offers the note Mason suggested.
    Gtk::Widget* suggestion_widget(const std::string& text);
    bool updating_ = false;
    std::string sidebar_shown_, transcript_shown_, changes_shown_;
    /// Whether each session waits for review, by session id: the fingerprint it was read for, and the answer.
    std::map<std::string, std::pair<std::string, bool>> review_cache_;
    bool has_review_cached(const Session& item);
    /// The latest request showed a result card, so no ending card follows it.
    bool last_card_ = false;
};

}  // namespace mason::app
