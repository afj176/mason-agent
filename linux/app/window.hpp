// The main window: a sidebar of projects and sessions, and the Code and Models pages.
#pragma once
#include <adwaita.h>
#include <gtkmm.h>

#include <array>
#include <list>

#include "gpu.hpp"
#include "language.hpp"
#include "model_memory.hpp"
#include "palette.hpp"
#include "controller.hpp"
#include "browser.hpp"
#include "chat.hpp"
#include "abilities.hpp"
#include "changes_card.hpp"
#include "notes.hpp"
#include "preview.hpp"
#include "style.hpp"
#include "models_page.hpp"
#include "design_board.hpp"
#include "design_look.hpp"
#include "keep.hpp"
#include "live_view.hpp"
#include "rich_view.hpp"
#include "rule_widgets.hpp"

#include <set>

namespace mason::app {


/// An app's mark for computer use: its icon (an icon-theme name or a PNG path), else its first letter in a square of
/// the accent colour.
Gtk::Widget* app_mark(const std::string& icon, const std::string& name, int size);
/// A branch mark drawn in the widget's colour, for Background (changes_card.cpp).
Gtk::Widget* branch_icon(int size);
/// Escapes text for Pango markup.
std::string escape(const std::string& text);
/// A notice at the bottom of the window. A long one wraps, so that a file it names can be read to the end.
AdwToast* notice_toast(const std::string& text);
/// Inline Markdown (bold, italic, code and web links) as Pango markup. Paths of the project's files become
/// "mason-file:" links, which follow_file_links opens in Files.
std::string inline_markup(const std::string& text);
/// Opens a "mason-file:PATH#LINE" link of the label in the side panel's Files; other links go to the browser.
void follow_file_links(Gtk::Label& label);
/// A small label styled as secondary text.
Gtk::Label* dim_label(const std::string& text);
/// Wraps a label at its words, or at any character while its text is one that can't be broken at words
/// (visuals::unbroken). For text that Mason didn't write: a reply, a request, a command, what a tool gave back.
void wrap_text(Gtk::Label& label);
/// Text that wraps and, unless told otherwise, can be selected with the pointer.
Gtk::Label* text_label(const std::string& text, bool selectable = true);
/// A tool's name as a person reads it: "read file".
std::string label_of(const std::string& tool);
/// Changed lines with two lines of context; a row with kind 0 marks a gap.
std::vector<DiffLine> visible_rows(const std::vector<DiffLine>& rows);
/// A model's answer: prose with headings, bullets and inline code, and fenced code as scrollable blocks.
Gtk::Widget* answer_view(const std::string& text);
/// The same, with closed tables drawn by `table`.
Gtk::Widget* answer_view(const std::string& text, const TableRenderer& table);

/// The Settings page: saved rules, agents and commands, MCP servers, and schedules.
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
    NewRule new_rule_;
    /// Appearance: light, dark or the system's, and the theme family with a light and dark preview of each.
    void build_appearance();
    void show_appearance();
    GtkWidget* mode_row_ = nullptr;
    std::vector<std::pair<Gtk::ToggleButton*, const theme::Family*>> family_buttons_;
    bool showing_appearance_ = false;
    /// The sections the session bar's chips open. Owned by the page; reset whenever it is rebuilt.
    GtkWidget* delivery_group_ = nullptr;
    GtkWidget* task_group_ = nullptr;
    /// Settings › Computer use, for show_section("computer-use").
    GtkWidget* computer_group_ = nullptr;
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
    GtkWidget *updates_row_ = nullptr, *automatic_row_ = nullptr, *review_row_ = nullptr, *commit_row_ = nullptr, *steps_row_ = nullptr, *minutes_row_ = nullptr;
    /// Under them: that what they show could not be read (docs/design/review-fixes.md §26).
    GtkWidget *updates_unread_ = nullptr, *changes_unread_ = nullptr, *limits_unread_ = nullptr;
    std::string web_unread_;
    /// These rows are built once. They show what is saved now: the terminal can have changed it, a change can have been
    /// refused, and a file that could not be read can be right again.
    void show_saved();
    bool showing_saved_ = false;
    /// Changes the step limit or the time limit, or says why it can't.
    void save_limit(const std::function<void(Preferences&)>& change);
    /// Settings › Web search (docs/design/search-providers.md §3): where web_search sends searches, the chosen
    /// provider's address or key, and Test. Rebuilt in place when the choice changes.
    void build_web_search();
    void fill_web_search();
    /// Runs Test once, off the main thread; the line under the chosen provider says how it went.
    void test_web_search();
    Gtk::Box web_search_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Label* web_result_ = nullptr;
    std::string web_result_text_;
    bool web_result_good_ = false;
    int web_test_round_ = 0;
    /// Shows a file's text, read-only.
    void show_text(const std::string& title, const std::string& path, const std::string& text);
};

/// The Chat page: saved conversations, the selected one, and a message box. Chat is not tied to a project: its tools
/// are the web, skills and MCP servers, switched per conversation with the Tools control.
class ChatPage : public Gtk::Box {
public:
    explicit ChatPage(Controller& controller);
    void refresh();
    /// Whether the page itself says why the last message got no answer, in the conversation or over the message box.
    bool says(const std::string& problem) const;
    /// Opens Settings: the Search settings link under a failed web search.
    std::function<void()> open_settings;

private:
    void refresh_buttons();
    void choose_files();

    Controller& controller_;
    Gtk::ListBox list_;
    Gtk::Box transcript_{Gtk::Orientation::VERTICAL, 16};
    Gtk::ScrolledWindow transcript_scroll_;
    Gtk::Box attachments_{Gtk::Orientation::HORIZONTAL, 6};
    Gtk::TextView draft_;
    /// Whose box draft_ shows: what is typed there goes in the controller's `drafts` under this name.
    std::string box_shown_;
    bool showing_draft_ = false;
    void show_draft();
    Gtk::Button attach_{"Attach…"}, send_{"Send"}, stop_{"Stop"};
    /// Output limit and pinned reference for the selected chat.
    Gtk::MenuButton options_;
    Gtk::Popover options_popover_;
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
    ThinkingButton thinking_;
    /// The held-message line while a model loads, and the no-model line with Load and Open Models
    /// (docs/design/small-model-harness.md §7), above the message box as in a session.
    Gtk::Box held_row_{Gtk::Orientation::HORIZONTAL, 8}, gate_row_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label held_text_, gate_text_;
    Gtk::Button held_cancel_{"Cancel"}, gate_load_, gate_models_{"Open Models"};
    /// What the model does not read of the conversation, or why a message is back in the box, in the same place
    /// (docs/design/review-fixes.md §25).
    Gtk::Label context_text_;
    models_view::SendGate gate_;
    void refresh_gate();
    /// The answer being written (docs/design/live-runs.md): the message sent and the live items, after the saved
    /// messages. The saved messages' widgets are kept and only new ones are added.
    std::unique_ptr<LiveView> live_view_;
    Gtk::Box* live_box_ = nullptr;
    Gtk::Box* approval_slot_ = nullptr;
    std::string shown_chat_, shown_last_;
    size_t shown_messages_ = 0;
    std::string live_shown_;
    bool pinned_ = true, scrolling_ = false;
    void scroll_to_latest();
    Gtk::Widget* message_widget(const ChatConversation& chat, size_t index);
public:
    /// The live rows, at most once a frame, and the elapsed times once a second (called by the window).
    void live_frame();
    void live_tick();
private:
    /// The thread look (docs/design/thread-first.md §1): a 48 px header with the chat's title and ⋯, and the + menu
    /// in the request box that holds Attach, Options and Tools.
    Gtk::Label header_title_;
    Gtk::MenuButton more_, plus_;
    Gtk::Popover plus_popover_;
    Gtk::Label* placeholder_ = nullptr;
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
    void open_folder(const std::string& folder);
    /// The search box over sessions, projects, files, commands and chats (Ctrl+K), and going to what was chosen.
    void show_palette();
    void open_palette_item(const PaletteItem& item);
    /// One request in the thread. With `live`, its items stream into that view; `has_card` hears whether a result card shows.
    Gtk::Widget* turn_widget(const Turn& turn, const std::vector<Activity>& activities, LiveView* live, bool* has_card);
    /// Each request's widget, kept until that request changes; the running one owns its live view.
    struct TurnView {
        std::string id, print;
        Gtk::Widget* widget = nullptr;
        std::unique_ptr<LiveView> live;
        bool has_card = false;
    };
    std::vector<TurnView> turn_views_;
    std::string thread_session_, tail_shown_, approval_shown_;
    /// The turns, then how the run ended or a suggested note.
    Gtk::Box turns_{Gtk::Orientation::VERTICAL, 18}, thread_tail_{Gtk::Orientation::VERTICAL, 18};
    LiveView* live_view();
    /// The live rows, at most once a frame, and the elapsed times once a second.
    void live_frame();
    void live_tick();
    bool frame_pending_ = false;
    sigc::connection live_timer_;
    /// The thread follows new content only while it is within 40 px of the bottom; otherwise `Jump to latest` shows.
    Gtk::Overlay thread_overlay_;
    Gtk::Button jump_;
    bool pinned_ = true, scrolling_ = false;
    bool near_bottom();
    void scroll_to_latest();
    Gtk::Widget* activity_widget(const Activity& activity);
    Gtk::Widget* answer_widget(const std::string& text);

    // ---- the thread-first window (docs/design/thread-first.md) ----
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
    Gtk::Button held_cancel_{"Cancel"};
    /// No model to answer (docs/design/small-model-harness.md §7): `No model is running.` with `Load <model>` and
    /// Open Models, or `Choose a model to start.` with Open Models, in the same box; Send is off meanwhile.
    Gtk::Box gate_row_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label gate_text_;
    Gtk::Button gate_load_, gate_models_{"Open Models"};
    models_view::SendGate gate_;
    /// Why the session in view can only be read, when another mason has it open, with New session beside it.
    Gtk::Box away_row_{Gtk::Orientation::HORIZONTAL, 8};
    Gtk::Label away_text_;
    Gtk::Button away_new_{"New session"};
    /// The session header (48 px): title, "<project> · <branch>", Changes +N, Preview and ⋯.
    Gtk::Box session_header_{Gtk::Orientation::HORIZONTAL, 10};
    Gtk::Label header_title_, header_where_, header_added_;
    Gtk::Button header_changes_, header_files_, header_preview_;
    Gtk::MenuButton header_more_;
    std::string header_shown_;
    void refresh_header();
    void rename_session();
    /// The ⋯ menu's More: pick a request to fork before, and fork into a sibling Git worktree.
    void choose_fork();
    void choose_worktree_fork();
    /// "Choose a model first", with Open Models (model_words), when a send finds no model to run.
    void show_no_model();
    bool no_model_open_ = false;
    /// ⋯ › More › Reasoning: a radio whose state is the session's level ("default" for the server's own).
    Glib::RefPtr<Gio::SimpleAction> reasoning_action_;
    /// The thread and request box columns: 720 px, 520 px while the side panel is open.
    GtkWidget* thread_clamp_ = nullptr;
    GtkWidget* composer_clamp_ = nullptr;
    /// The seam between the thread and the side panel. Its position is the thread column's width while the panel is
    /// open; dragging it, F8 then Left/Right, or a double-click (back to 520) change it, and the width is saved.
    Gtk::Paned* session_paned_ = nullptr;
    int thread_beside_ = 0;      ///< The chosen thread width beside the panel; 0 is 520 (Preferences::thread_beside_panel).
    bool placing_seam_ = false;  ///< Set while Mason moves the seam itself, so only the user's moves are saved.
    bool seam_pressed_ = false;  ///< A button is down in the session page: a move now is the user dragging the seam.
    bool seam_moved_ = false;    ///< The user moved the seam during this press; saved when it is released.
    guint32 seam_last_press_ = 0;  ///< When the seam was last pressed, for its double-click; 0 after one.
    /// The thread's width beside the panel, in px, kept to at least 420 with 360 left for the panel.
    int thread_beside_width() const;
    /// Sizes the thread and request box columns to the seam (open) or to 720 px (closed).
    void fit_thread(bool open);
    void place_seam();
    /// The sidebar's width when open: 252 px, or 200–400 as the user dragged its edge (the rail stays 52).
    int sidebar_width_ = 0;  ///< 0 is 252 (Preferences::sidebar_width).
    Gtk::Separator* sidebar_seam_ = nullptr;
    int sidebar_width() const;
    void set_sidebar_width(int width);
    /// The list of changed files beside the diff: 220 px, or 160 up to half the panel as dragged.
    int changes_list_width_ = 0;  ///< 0 is 220 (Preferences::changes_list_width).
    /// Saves the seams' widths with the app's other preferences.
    void save_seams();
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
    /// With `outside_design`, only files outside design/ count (a Drew card above shows the frames).
    Gtk::Widget* changes_card(const Turn& turn, const std::vector<Activity>& activities, bool outside_design = false);
    std::set<std::string> worked_open_;
    /// The steps under an opened "Worked …" line (steps_view.cpp, docs/design/steps-and-rewind.md §2): one row per
    /// step, each opening in place. `steps_open_` holds "<turn id>|<first call>" of the rows opened.
    Gtk::Widget* steps_view(const Turn& turn, const std::vector<Activity>& activities);
    std::string steps_print(const Turn& turn) const;
    std::set<std::string> steps_open_;
    /// "Show full step details" in the ⋯ menu, kept with the app's preferences: every step opens with its whole output.
    bool full_steps_ = false;
    void set_full_steps(bool on);
    /// Rewind to here (docs/design/steps-and-rewind.md §4): the dialog for one of your messages, the picker that Esc
    /// Esc in an empty request box opens, and when Esc was last pressed there.
    void show_rewind(const std::string& turn_id);
    void show_rewind_picker();
    gint64 last_escape_ = 0;
    Gtk::Label rewind_hint_;
    /// A request's Copy · Edit · Rewind to here, shown under its bubble on hover or focus.
    Gtk::Widget* request_actions(const Turn& turn);
    /// Files a reply made or names that have something to look at (pages, PDFs, pictures, CSV), as rows with Open.
    Gtk::Widget* reply_files(const Turn& turn);
    /// Acts on a result card's button.
    void card_action(const std::string& action, const Turn& turn, const mason::changes_card::Card& result);
    /// Opens the side panel on a tab: "changes", "website" (Preview), "files" or "plan". A saved "moments" opens Changes.
    void open_panel(const std::string& panel);
    /// The composer's "+" menu (Notes, Tools, a window, Run in the background).
    Gtk::MenuButton plus_;
    Gtk::Popover plus_popover_;
    Gtk::MenuButton comments_pill_;
    /// Pictures attached to the next request; clicking the pill removes them.
    Gtk::Button images_pill_;
    void choose_images();
    Gtk::Popover comments_popover_;
    Gtk::Box comments_list_{Gtk::Orientation::VERTICAL, 4};
    // ---- the review panel (review_panel.cpp, docs/design/thread-first.md §3) ----
    Gtk::Stack side_stack_;
    Gtk::Box review_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Box review_files_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Box review_file_{Gtk::Orientation::VERTICAL, 0};
    std::string review_path_;    ///< The file shown, or empty for the first.
    std::string review_shown_;
    std::string comment_at_;     ///< The line with an open comment box: "<path>|<kind>|<number>".
    void refresh_review();
    Gtk::Widget* changes_filter_row(const std::vector<keep::File>& files);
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
    /// Whose box draft_ shows: what is typed there goes in the controller's `drafts` under this name.
    std::string box_shown_;
    bool showing_draft_ = false;
    /// Puts the text of the session in view in draft_ when it is not there yet.
    void show_draft();
    /// Empties a session's box when its message has gone.
    void clear_draft(const std::string& box);
    // ---- Access and Tools (access_tools.cpp): the request box's two chips, and the Add tools dialog ----
    /// The access chip (docs/design/access.md): pencil, the level's name, chevron. Its menu: WHAT MASON MAY DO with the
    /// five levels, then Internet, "Review changes when done", "Also commit after each run" and More access settings….
    /// At Full access the chip is amber with a shield icon.
    Gtk::MenuButton access_button_;
    Gtk::Popover access_popover_;
    Gtk::Label access_label_;
    Gtk::Image access_icon_;
    std::array<Gtk::Button*, access_tools::kLevels> level_rows_{};
    std::array<Gtk::Image*, access_tools::kLevels> level_checks_{};
    std::array<Gtk::ToggleButton*, 3> internet_toggles_{};
    /// The Internet line's choices, and the words that replace them while Full access is on.
    Gtk::Box* internet_segments_ = nullptr;
    Gtk::Label internet_full_;
    /// "Commands allowed ✕" after the chip while "Allow all commands this session" is on; ✕ asks again.
    Gtk::Box commands_pill_{Gtk::Orientation::HORIZONTAL, 4};
    Gtk::Switch review_switch_, commit_switch_;
    Gtk::Revealer access_more_;
    /// "Shift+Tab to switch", at the right of the request box's row: shown when wanted and the row is wide enough.
    Gtk::Label access_hint_;
    bool access_hint_wanted_ = false;
public:
    void update_access_hint();
private:
    bool access_updating_ = false;
    void build_access();
    void refresh_access();
    /// Shift+Tab in the request box: the next level.
    void next_level();
    /// Sets a level from the menu or Shift+Tab; Full access warns first, once per computer (docs/design/access.md).
    void choose_level(access_tools::Level level);
    // ---- the answers panel (asks_panel.cpp, docs/design/asks.md §1 and §2) ----
    /// On top of the message box while the session waits on an ask with answers: the pose, the title and ✕, one row
    /// per answer, and "Or answer in your own words…". Picking sends the answer as the user's next message.
    Gtk::Box asks_panel_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Entry asks_entry_;
    std::vector<Gtk::Button*> asks_rows_;
    int asks_highlight_ = 0;
    std::string asks_shown_;   ///< What the panel shows: session, ask and highlight.
    std::string asks_closed_;  ///< The ask the user closed with ✕ or Esc; it stays closed until another ask.
    void build_asks();
    void refresh_asks();
    /// Picks answer `index` (0-based): sets the access level for an access answer, then sends its message.
    void asks_pick(int index);
    void asks_move(int delta);
    /// Enter: the typed text when the field has some, else the highlighted answer.
    void asks_enter();
    void asks_close();
    /// 1–N, ↑/↓, Enter and Esc for the panel; `typing` is true in the field, where digits are text.
    bool asks_key(guint key, Gdk::ModifierType state, bool typing);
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
    // ---- the update card (update_card.cpp, docs/design/updates-models.md §A) ----
public:
    /// The card at the foot of the sidebar: a new Mason, its download, Ready to install, or why it couldn't update.
    /// It hides itself when there is nothing to say. Built once; the shell places it.
    Gtk::Widget& update_card();
private:
    Gtk::Box* update_card_ = nullptr;
    std::string update_card_shown_;
    Gtk::ProgressBar* update_progress_ = nullptr;
    Gtk::Label* update_progress_text_ = nullptr;
    void refresh_update_card();
    Gtk::Button send_{"Send"}, stop_{"Stop"}, queue_{"Queue"}, steer_{"Steer"}, run_queued_;
    /// "Run in the background" beside Run here, and the line under it that says what that means.
    Gtk::Button background_{"Run in the background"};
    Gtk::Label context_count_;  ///< "16k / 32k" in the request box's row.
    int context_window_ = 0;  ///< The model's context window, when the latest run reported it.
    /// Asks, once per project without Git, whether to initialise one or run in the project folder.
    void ask_git(const std::string& text);
    /// The question before something that can't be taken back, such as deleting a session.
    void ask_first(const Controller::Question& question);
    /// trust_question.cpp: whether the user trusts a folder, before Mason works in it.
    void ask_trust(const std::string& folder);
    /// False when the session's folder has to be asked about first: the text stays in the box, and a yes presses `button`.
    bool trusted_to_send(Gtk::Button& button);
    /// Runs `work` now, or once the user has said that the session's folder is trusted.
    void when_trusted(const std::function<void()>& work);
    /// Every second: background runs that finished or need an OK, the open run's session, and the Background list.
    sigc::connection background_timer_;
    Gtk::Label waiting_;
    Gtk::MenuButton model_button_;
    ModelMenu model_menu_;
    ThinkingButton thinking_;
    Gtk::ToggleButton changes_toggle_;
    Gtk::Box changes_{Gtk::Orientation::VERTICAL, 12};
    /// The notes waiting to go with the next request, above the request box.
    Gtk::Box comments_{Gtk::Orientation::VERTICAL, 4};
    /// Attaches a window of another app to the session.
    /// Computer use's strip (docs/design/computer-use.md §4.5, board C): "Mason is using Paint · Esc to stop", a small
    /// window kept above the others at the top of the screen while Mason uses an app. Mason's own windows are
    /// covered in its screenshots.
    Gtk::Window* strip_ = nullptr;
    Gtk::Label* strip_label_ = nullptr;
    void show_strip(const std::string& app);
    /// The ask "Let Mason use Paint?" (board A): the reason, the limit, the warning in amber, and three answers.
    Gtk::Widget* app_access_card(const ApprovalRequest& request);
    /// Asks where to save a session, or which exported session to add to a project.
    void choose_export(const std::string& id, const std::string& title, bool sanitize);
    void choose_import(const std::string& workspace);
    std::string comments_shown_;
    /// The side panel shows the changes (the default), the plan, the project's files or Preview.
    std::string panel_ = "changes";
    /// Changes: This run, Whole session or Not committed; nothing follows the latest run (keep::default_filter).
    std::optional<keep::Filter> changes_filter_;
    keep::Filter changes_filter() const;
    /// The files the Changes panel shows for its filter.
    std::vector<keep::File> shown_changes();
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
    // ---- Files (files_panel.cpp): the header button, Ctrl+Shift+E and Ctrl+P, the tree, the @ picker ----
    /// Opens the side panel on Files, or closes the panel when it already shows Files (the header button, Ctrl+Shift+E).
    void toggle_files();
    /// Ctrl+P: opens Files and puts the focus in its filter box, with its text selected.
    void focus_files_filter();
    /// The filter box, always at the top of Files; typing in it while a file is open goes back to the list.
    Gtk::SearchEntry files_filter_;
    /// The tree (folders first, A/M marks), or with text in the filter the files that match it.
    Gtk::Box files_rows_{Gtk::Orientation::VERTICAL, 0};
    std::string files_rows_shown_;
    /// Folders the user opened or closed in the tree; a folder with a changed file in it starts open.
    std::set<std::string> files_opened_, files_closed_;
    void fill_file_rows(bool force);
    /// The @ picker: up to eight files under the request box while the caret is in an @partial.
    Gtk::Popover mention_popover_;
    Gtk::ListBox mention_list_;
    std::vector<std::string> mention_items_;
    int mention_index_ = 0;
    bool mention_inserting_ = false;
    void build_mention_picker();
    void refresh_mention();
    void mention_pick(int index);
    /// Up, Down, Enter, Tab and Esc while the picker shows; false when it does not take the key.
    bool mention_key(guint key);
    /// The files the session references (@path in a request), as chips over the request box, each with ×.
    Gtk::Box references_{Gtk::Orientation::HORIZONTAL, 6};
    std::string references_shown_;
    void refresh_references();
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
    /// Starting one takes up to 45 seconds, on a thread of its own. The window waits for that thread when it closes and
    /// owns what it started, so no server goes on running without Mason.
    std::shared_ptr<preview::DevServer> server_started_;
    StoppableThreads server_start_;
    /// The question for the command that starts the server (trust_question.cpp), while it is open.
    Gtk::Widget* web_question_ = nullptr;
    void close_web_question();
    void start_server();
    void run_server(const std::string& folder, const std::string& workflow, const std::string& command, int port);
    std::optional<PreviewPick> picked_;
    void build_website();
    void refresh_website();
    void show_page(const std::string& page);
    void open_address(const std::string& address);
    void element_picked(const std::string& message);
    /// Preview (docs/design/rich-replies.md §6): what it shows from the conversation (a chart, table, diagram, picture or
    /// page), or nothing for the project's pages; the picker at its top; and an HTML page's source.
    PreviewItem preview_item_;
    bool preview_source_ = false;
    void show_in_preview(const PreviewItem& item);

    // ---- the Design tab (design_panel.cpp, docs/design/design-tools.md §4) ----
public:
    /// `mason-agent --design FRAME` and Open in Design: opens the tab with that frame focused (empty: the canvas).
    void open_design(const std::string& frame);
private:
    struct DesignTile {
        GtkWidget* view = nullptr;   ///< The frame's web view (WebKit), or a picture without it.
        Gtk::Overlay* overlay = nullptr;
        Gtk::ScrolledWindow* clip = nullptr;  ///< Keeps the view, as big as its page, to the tile.
        Gtk::Label* caption = nullptr;
        Gtk::Label* note = nullptr;  ///< "Writing the styles · 34 lines" while the streamed part draws nothing yet (§0).
        Gtk::ProgressBar* progress = nullptr;  ///< Along the top edge while the frame is written.
        Gtk::Box* box = nullptr;
        std::string path;
        int width = 0, height = 0;
        int page_width = 0, page_height = 0;
        double scale = 1;
        bool full_page = false;
        std::string loaded;  ///< "file" or the partial text last shown
        /// Serves design/ to this frame alone: each frame has an origin of its own (its own port).
        std::shared_ptr<browser::PageServer> pages;
    };
    std::map<std::string, DesignTile> design_tiles_;
    Gtk::Box design_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Box design_row_{Gtk::Orientation::HORIZONTAL, 4};
    Gtk::ScrolledWindow design_scroll_;
    /// What the scrolled window holds: the aligned canvas (By size and By page), or everything else the tab shows.
    Gtk::Box design_stage_{Gtk::Orientation::VERTICAL, 0};
    Gtk::Box design_canvas_{Gtk::Orientation::VERTICAL, 16};
    Gtk::Label design_hint_;
    double design_fit_ = 1;
    /// Lays the frames out again a moment after the panel's width settles.
    sigc::connection design_relayout_;
    void relayout_design();
    bool design_was_running_ = false;
    /// Gone when the window goes: work on other threads checks it before touching the tab.
    std::shared_ptr<bool> design_alive_ = std::make_shared<bool>(true);
    std::string design_shown_;       ///< What the canvas was built for.
    std::string design_focus_;       ///< The focused frame, or empty for the canvas.
    bool design_flow_ = false;
    std::string design_source_, design_canvas_session_;
    void size_design_page(GtkWidget* view, int height);
    bool design_by_page_ = false;    ///< By page, else By size
    double design_card_size_ = 0;    ///< the card size as a percentage; 0 is automatic
    std::string design_tool_;        ///< "", comment, text, knobs or variants
    double design_zoom_ = 0;         ///< 0 is Fit
    std::string design_export_scope_ = "frame";  ///< frame, all or deck
    bool design_export_open_ = false;
    std::string design_build_turn_;  ///< The turn Build it started, to open Preview when it ends with changes.
    std::string design_opened_for_;  ///< The frame a run's live opening focused (design-live.md §0).
    int design_listener_ = -1;
    /// Start a design (docs/design/run-fixes.md §6): the message box becomes "Design " with the cursor after it, and the
    /// placeholder after it reads "a page, a screen, an app or a logo".
    void start_a_design();


    Gtk::Box design_ask_{Gtk::Orientation::VERTICAL, 0};  ///< The Variants ask, over the message box.
    Gtk::Button design_chip_clear_;
    void build_design();
    void refresh_design();
    void design_files_changed(const std::vector<std::string>& paths);
    Gtk::Widget* design_tile(const design::Frame& frame, double scale, bool focused);
    void load_design_tile(DesignTile& tile, const std::string& partial);
    void design_message(const std::string& message);
    void show_design_ask(const std::string& frame);
    void design_export(const std::string& format);
    Gtk::Widget* design_cards(const Turn& turn);
    void design_run_ended();
    std::string design_mode_script() const;

    /// A frame's web view (or its picture) in a clip of the tile's size.
    Gtk::Overlay* design_sheet(DesignTile& tile, const design::Frame& frame, bool focused);
    /// The moving bar and the note on a frame while it is written.
    void design_drawing_parts(DesignTile& tile, const std::string& so_far);
    void pulse_design_progress(Gtk::ProgressBar* bar);
    /// A tile whose file changed, or that has more written: its page, its caption and its note.
    void redraw_design_tile(DesignTile& tile, const std::map<std::string, std::string>& drawing);

    // ---- the aligned canvas (design_canvas.cpp, docs/design/design-canvas.md, part 1) ----
    /// Something on the canvas that glides to its place: a card, its title, a heading, an empty slot or a reserved place.
    struct DesignBoardItem {
        Gtk::Widget* widget = nullptr;
        std::string print;  ///< what it was made to say
        double x = 0, y = 0, scale = 1;
        double from_x = 0, from_y = 0, from_scale = 1, to_x = 0, to_y = 0;
        int width = 0;
        bool placed = false, drawn = false;
    };
    struct DesignBoardCard {
        DesignTile tile;
        Gtk::Label* warning = nullptr;
        Gtk::Widget* more = nullptr;
        Glib::RefPtr<Gtk::Adjustment> page;  ///< how far down its page the card shows
        std::string title_print;
        int width = 0, height = 0;
        int full = 0;  ///< the whole page's height, in the page's own pixels
        bool drawing = false, stale = false;
        double glide_from = 0, glide_to = 0;
        gint64 glide_start = 0, glide_until = 0;
    };
    struct DesignBoard {
        Gtk::Fixed fixed;
        std::string project;
        std::vector<design::Card> list;
        std::map<std::string, DesignBoardCard> cards;
        std::map<std::string, DesignBoardItem> items;
        bool shown = false, ticking = false;
        double zoom = 0;
        double top = 0, back_to = -1;  ///< where it was scrolled to when a frame was opened
        gint64 moving_since = 0;
        sigc::connection resize;
    } design_board_;
    Gtk::Scale* design_size_slider_ = nullptr;
    void build_design_board();
    void show_design_board(bool on);
    void clear_design_board();
    void drop_design_card(const std::string& name);
    void refresh_design_board(const std::vector<design::Frame>& frames, const std::string& start);
    void refresh_design_card(const design::Card& made, const design::Frame& frame, const std::map<std::string, std::string>& drawing);
    void fit_design_card(DesignBoardCard& card);
    void glide_design_page(const std::string& path, bool on);
    void add_to_design_board(const std::string& key, Gtk::Widget& widget);
    void place_on_design_board(const std::string& key, double x, double y, int width, int height, bool glide);
    void lay_out_design_board(bool glide);
    bool draw_design_board(gint64 now);
    void move_design_board();
    void set_design_card_size(double size);
    Gtk::Widget* design_size_slider();
    void draw_missing_designs(const std::string& size, const std::string& page);

    // ---- Look, Match and the open page's width (design_look.cpp, docs/design/design-canvas.md §6 to §8) ----
    struct DesignLookSlider {
        Gtk::Box view{Gtk::Orientation::VERTICAL, 4};
        Gtk::Scale scale{Gtk::Orientation::HORIZONTAL};
    };
    /// The Look bar and what it tries: one state for the canvas, Flow and the open page.
    struct DesignLook {
        Gtk::Grid card;
        Gtk::Box left{Gtk::Orientation::HORIZONTAL, 14}, middle{Gtk::Orientation::HORIZONTAL, 18}, right{Gtk::Orientation::HORIZONTAL, 10};
        Gtk::Box colours{Gtk::Orientation::VERTICAL, 4}, wells{Gtk::Orientation::HORIZONTAL, 6};
        DesignLookSlider spacing, corners, titles;
        Gtk::Label own_corners;
        Gtk::Button shuffle, hold, reset, keep;
        std::string project;
        std::shared_ptr<const design::Snapshot> snapshot;  ///< what `look` was read from
        std::optional<design::Look> look;                  ///< nothing when there is nothing to change
        design::LookState state;
        bool open = false, before = false, running = false;
        int shape = -1;  ///< 0, 1 or 2: one row, two or three
        int cover = 0;   ///< how much of the canvas the bar covers
        sigc::connection sending;
    } design_look_;
    Gtk::Overlay design_over_;  ///< the canvas or the open page, with the Look bar over it
    void build_design_look();
    void arrange_design_look();
    void read_design_look();
    void fill_design_look();
    void ready_design_look();
    Gtk::Widget* design_look_well(const design::Colours& family);
    void open_design_look(bool open);
    void shuffle_design_look();
    void hold_design_look(bool on);
    void design_look_changed(bool wave);
    std::string design_look_script(bool ease) const;
    void send_design_look(bool wave);
    void keep_design_look();
    Gtk::Widget* design_look_toggle();
    bool design_look_key(guint key);
    /// §7: what each page on the canvas measured, and where they disagree.
    std::map<std::string, design::Parts> design_parts_;
    std::vector<design::Finding> design_findings_;
    sigc::connection design_matching_;
    Gtk::MenuButton* design_match_ = nullptr;
    Gtk::Label* design_all_match_ = nullptr;
    void design_parts_measured(GtkWidget* view, const std::string& report);
    void read_design_match();
    void show_design_match();
    void add_design_match();
    void fill_design_match();
    void mark_design_cards(const std::set<std::string>& odd);
    void add_to_message(const std::string& request);
    /// §8: the open page, which may be shown at another width, and the row of its group's pages under it.
    struct DesignPin {
        Gtk::Label* label = nullptr;
        double x = 0, y = 0;
    };
    struct DesignOpen {
        design::Frame frame;  ///< at its own size
        int width = 0;        ///< the width it is shown at
        int over = -1;        ///< how far it runs past its right edge; -1 until it is measured
        int room = 0;
        bool sized = false, film = false;
        Gtk::Widget* grip = nullptr;
        std::vector<DesignPin> pins;
        double from = 0, from_scale = 0;  ///< where a drag of the handle began
        gint64 pressed = 0;
    } design_open_;
    Gtk::Button* design_zoom_button_ = nullptr;
    Gtk::Box design_tools_row_{Gtk::Orientation::HORIZONTAL, 4};  ///< the tools, when one row is too narrow for them
    Gtk::Box design_film_{Gtk::Orientation::HORIZONTAL, 10};
    std::map<std::string, Gtk::Button*> design_film_pages_;
    std::map<std::string, Glib::RefPtr<Gdk::Texture>> design_pictures_;
    DesignTile design_picturing_;  ///< the page whose picture is being taken
    sigc::connection design_picture_stop_;
    std::vector<design::Card> design_card_list();
    std::vector<design::Card> design_group(const std::string& path);
    void focus_design(const std::string& path);
    void fit_design_tools(Gtk::Box& tools);
    Gtk::Widget* design_size_switch(const std::string& path);
    int design_open_height() const;
    double design_open_fit(int width, int height) const;
    std::string design_open_caption(const design::Frame& frame) const;
    void design_over_measured(GtkWidget* view, int over);
    void say_design_width();
    void set_design_width(double width, double largest);
    Gtk::Widget* design_grip();
    void build_design_grip();
    static int film_width(const design::Card& card);
    std::vector<design::Card> design_film_cards(const std::string& path);
    void fill_design_film();
    void show_design_picture(const std::string& path);
    void next_design_picture();
    void take_design_picture(GtkWidget* view);

    // ---- design round 2 (design_live.cpp, docs/design/design-live.md, boards F–N) ----
    /// §0: the tab opens on a request's first streamed frame, once per request; closed again, it stays closed.
    design::LiveOpen design_live_open_;
    std::string design_user_scrolled_;  ///< the request during which the user scrolled the canvas themselves
    bool design_scrolling_ = false;     ///< the canvas is being scrolled by Mason, not the user
    sigc::connection design_pulse_;     ///< moves the progress bar on frames being drawn
    std::vector<Gtk::ProgressBar*> design_progress_;
    struct DesignThumb {
        GtkWidget* view = nullptr;
        GtkWidget* note = nullptr;  ///< "Writing the styles · 34 lines", over the picture until it draws something
        std::string path, loaded;
    };
    std::list<DesignThumb> design_thumbs_;  ///< a list: each view's weak pointer points into its entry
    /// The thread's live 96×60 picture of a frame being drawn.
    Gtk::Widget* design_thumbnail(const std::string& path);
    void refresh_design_thumbs();
    /// A frame started streaming: opens the tab (once per request) and keeps the frame in view.
    void design_drawing_started(const std::string& path);
    void design_keep_in_view(const std::string& path);
    /// The frames to show while some are being drawn that are not on disk yet.
    std::vector<design::Frame> design_frames(const design::Snapshot& snapshot) const;
    /// §1: "home.html · 1440×900 · ✓ Checked", the issues badge opening its list, or the drawing label.
    Gtk::Widget* design_caption(const design::Frame& frame, bool drawing, size_t lines, Gtk::Label** label = nullptr);
    Gtk::Widget* design_issues_button(const std::string& path, const std::string& said);
    Gtk::Widget* design_routes_button(const design::Frame& frame, size_t count);
    void show_design_issues(Gtk::Widget& anchor, const std::string& path);
    /// §8: one source and its direct destinations in Flow.
    Gtk::Widget* design_links_layer(Gtk::Widget& grid);
    std::shared_ptr<const design::Snapshot> design_link_snapshot_;
    std::vector<design::Link> design_graph_, design_links_, design_routes_;
    design::Presentation design_presentation_;
    std::map<std::string, Gtk::Widget*> design_missing_;
    /// §2: Compare: side by side, overlay or difference.
    std::string design_compare_mode_ = "side";
    double design_overlay_ = 0.5;
    bool design_comparing_ = false;
    void design_compare(const std::string& frame, const std::string& page);
    void build_compare_view();
    /// §3: Select and its properties; the adjustments bar over the message box.
    std::vector<json> design_selected_;
    Gtk::Box design_adjust_bar_{Gtk::Orientation::VERTICAL, 6};
    void refresh_adjust_bar();
    Gtk::Widget* design_properties();
    std::string design_adjust_script() const;
    void design_send_adjustments();
    /// §4: a design system read from the project, item by item.
    void design_read_system();
    void build_system_review();
    /// §5: the History strip and the version shown.
    bool design_history_ = false;
    std::string design_version_;
    bool design_version_before_ = false;
    Gtk::Widget* design_history_strip(const design::Frame& frame);
    Gtk::Widget* design_version_header(const design::Frame& frame);
    /// §6: Start a design's panel over the message box.
    Gtk::Box design_start_{Gtk::Orientation::VERTICAL, 10};
    design::StartChoices design_start_choices_;
    bool design_start_open_ = false;
    void refresh_start_panel();
    void design_capture_page();
    /// The message as sent: the start panel's choices and the drawing go with it.
    std::string design_compose(const std::string& text);
    /// §7: Draw: the pen, arrow, box or eraser; the marks live in the design state.
    std::string design_pen_ = "pen";
    Gtk::Button design_draw_chip_;
    std::string design_draw_png_;
    std::string design_draw_elements_;
    double design_draw_scale_ = 1;
    Gtk::Box design_proposal_card_{Gtk::Orientation::HORIZONTAL, 10};  ///< "Design system to review" · Open review (§4)
    std::string design_marks_sent_;  ///< the session whose marks went with its message, until that run ends
    Gtk::Widget* design_draw_layer(const design::Frame& frame, double scale);
    Gtk::Widget* design_draw_tools();
    void design_capture_drawing();
    /// §4: the system review shows on the tab while open; ‹ All frames leaves the proposal waiting (the card's Open
    /// review comes back to it), as on Windows and macOS.
    bool design_review_open_ = false;
    /// §8: Play: the start frame full size; links move between frames.
    bool design_play_ = false;
    std::vector<std::string> design_play_trail_;
    std::shared_ptr<browser::PageServer> design_play_pages_;
    void build_play_view();
    void leave_play();
    /// What the thread last marked "Showing in Preview"; when Preview closes or shows something else the thread is
    /// drawn again so the mark follows it.
    std::string showing_key_;
    void sync_showing();
    Gtk::Widget* preview_picker();
    /// The picker's entries: what the conversation showed, in reply order, then the project's pages.
    std::vector<PreviewItem> preview_choices(bool project);
    /// The side panel: its header over whichever panel is shown. The header stays put while the panel scrolls.
    Gtk::Box side_{Gtk::Orientation::VERTICAL, 0};
    /// The header: the panel tabs (Changes, Preview, Files), the header buttons for the panel, and Close. Rebuilt only
    /// when what it shows changes.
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
    /// The welcome page's pose: first launch until a project exists, then the open-project pose.
    PoseView* welcome_pose_ = nullptr;

    // ---- Notes (notes_tray.cpp): a tab on the request box, and the tray that slides up from behind it ----
    Gtk::Overlay conversation_overlay_;
    /// The new-session suggestions on screen, so they are built again only when the project's change.
    std::string suggestions_shown_;
    Gtk::Box* composer_card_ = nullptr;
    /// Parts of the request box that move or hide when it becomes the one-line box beside the review panel.
    Gtk::Widget *composer_pills_ = nullptr, *composer_draft_ = nullptr, *composer_row_ = nullptr;
    Gtk::Label* composer_placeholder_ = nullptr;
    void set_compact_composer(bool compact);
    Gtk::Button notes_tab_;
    Gtk::Label notes_count_;
    Gtk::Revealer notes_revealer_;
    Gtk::Box notes_tray_{Gtk::Orientation::VERTICAL, 10};
    Gtk::Label notes_running_, notes_unread_;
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
    std::string notes_problem_;  ///< Why they can't be shown, or empty.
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
    std::string sidebar_shown_, changes_shown_;
    /// Whether each session waits for review, by session id: the fingerprint it was read for, and the answer.
    bool has_review_cached(const Session& item);
    /// Each project's .git/HEAD modification time and the branch it named.
    std::map<std::string, std::pair<long long, std::string>> head_cache_;
    std::string tools_disk_print_, chips_disk_print_;
};

}  // namespace mason::app
