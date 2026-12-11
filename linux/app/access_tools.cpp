// The request box's access chip (docs/design/access.md), the Tools chip, their popovers and the Add tools dialog.
// The words come from access_tools in the engine, shared with /access and /tools.
#include "window.hpp"

#include "access.hpp"
#include "bundles.hpp"
#include "mcp.hpp"

#include <set>

namespace mason::app {

void advise_images(Gtk::Widget& parent, Controller& controller, const std::string& job) {
    if (!controller.endpoint) return;
    std::optional<DeclaredAbilities> declared = abilities::remembered(abilities::key_for(*controller.endpoint));
    if (!declared) declared = abilities::read_server(*controller.endpoint);
    const std::string warning = records::image_warning(controller.endpoint_name, *declared);
    if (warning.empty()) return;
    struct Request {
        Controller* controller;
        std::vector<records::ImageCandidate> candidates;
    };
    auto* request = new Request{&controller, records::image_models(controller.local_models, job)};
    if (request->candidates.size() > 3) request->candidates.resize(3);
    std::string body = warning;
    if (request->candidates.empty()) body += "\n\nNo model on this computer declares image input. Models can find one that does.";
    else {
        body += "\n\nModels here that read images:";
        for (const records::ImageCandidate& item : request->candidates) body += "\n• " + item.model.name + " · " + item.state;
    }
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* asked = static_cast<Request*>(data);
        const std::string said = response;
        if (!starts_with(said, "use-")) return;
        const size_t index = static_cast<size_t>(std::atoi(said.c_str() + 4));
        if (index < asked->candidates.size()) asked->controller->start_model(asked->candidates[index].model);
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
    const char* heading = "This model doesn't read images";
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(heading, body.c_str());
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "close", "Not now");
    for (size_t i = 0; i < request->candidates.size(); i++) {
        adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), ("use-" + std::to_string(i)).c_str(), ("Use " + request->candidates[i].model.name).c_str());
    }
    if (!request->candidates.empty()) adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "use-0", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "close");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(parent.gobj()));
#else
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(parent.gobj()));
    GtkWidget* dialog = adw_message_dialog_new(root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, heading, body.c_str());
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "close", "Not now");
    for (size_t i = 0; i < request->candidates.size(); i++) {
        adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), ("use-" + std::to_string(i)).c_str(), ("Use " + request->candidates[i].model.name).c_str());
    }
    if (!request->candidates.empty()) adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "use-0", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "close");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

namespace {

Gtk::Label* line_label(const std::string& text, std::initializer_list<const char*> classes, int width = 46) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    label->set_wrap(true);
    label->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
    label->set_max_width_chars(width);
    for (const char* name : classes) label->add_css_class(name);
    return label;
}

/// A heading over a group of choices or rows.
Gtk::Label* section_label(const std::string& text) {
    auto* label = line_label(text, {"heading", "access-section"});
    label->set_margin_top(6);
    return label;
}

/// A button that reads as a link.
Gtk::Button* link_button(const std::string& text) {
    auto* button = Gtk::make_managed<Gtk::Button>(text);
    button->add_css_class("flat");
    button->add_css_class("changed-link");
    button->set_halign(Gtk::Align::START);
    return button;
}

/// The chip's contents: an icon and a label, and for Tools a count pill.
Gtk::Box* chip_child(const char* icon, Gtk::Label& label, Gtk::Label* pill) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    auto* image = Gtk::make_managed<Gtk::Image>();
    image->set_from_icon_name(icon);
    box->append(*image);
    box->append(label);
    if (pill) box->append(*pill);
    return box;
}


AdwPreferencesGroup* pref_group(Gtk::Box& parent, const std::string& title) {
    GtkWidget* widget = adw_preferences_group_new();
    if (!title.empty()) adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(widget), title.c_str());
    gtk_box_append(parent.gobj(), widget);
    return ADW_PREFERENCES_GROUP(widget);
}

AdwActionRow* pref_row(AdwPreferencesGroup* into, const std::string& title, const std::string& subtitle) {
    GtkWidget* widget = adw_action_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(widget), Glib::Markup::escape_text(title).c_str());
    adw_action_row_set_subtitle(ADW_ACTION_ROW(widget), Glib::Markup::escape_text(subtitle).c_str());
    adw_action_row_set_subtitle_lines(ADW_ACTION_ROW(widget), 3);
    adw_preferences_group_add(into, widget);
    return ADW_ACTION_ROW(widget);
}

void row_button(AdwActionRow* row, const std::string& label, std::function<void()> action) {
    auto* button = Gtk::make_managed<Gtk::Button>(label);
    button->set_valign(Gtk::Align::CENTER);
    button->signal_clicked().connect(std::move(action));
    adw_action_row_add_suffix(row, GTK_WIDGET(button->gobj()));
}

}  // namespace

void MainWindow::open_settings() {
    access_popover_.popdown();
    tools_popover_.popdown();
    adw_view_stack_set_visible_child_name(stack_, "settings");
}

// ---- Access ----------------------------------------------------------------------------------------------------

void MainWindow::build_access() {
    // The chip (docs/design/access.md): pencil, the level's name, chevron; tinted with the accent.
    {
        auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        // A pencil, or a shield while Full access is on.
        access_icon_.set_from_icon_name("document-edit-symbolic");
        access_icon_.set_pixel_size(14);
        auto* chevron = Gtk::make_managed<Gtk::Image>();
        chevron->set_from_icon_name("pan-down-symbolic");
        chevron->set_pixel_size(12);
        box->append(access_icon_);
        box->append(access_label_);
        box->append(*chevron);
        access_button_.set_child(*box);
    }
    access_button_.add_css_class("access-chip");
    access_button_.set_valign(Gtk::Align::CENTER);
    access_button_.set_tooltip_text("What Mason may do in this session (Shift+Tab to switch)");

    // "Commands allowed ✕" (docs/design/access.md, board B): shown after the chip while the session allow is on.
    {
        commands_pill_.add_css_class("commands-pill");
        commands_pill_.set_valign(Gtk::Align::CENTER);
        auto* words = Gtk::make_managed<Gtk::Label>(access_tools::kCommandsAllowedPill);
        auto* close = Gtk::make_managed<Gtk::Button>();
        close->set_icon_name("window-close-symbolic");
        close->add_css_class("flat");
        close->add_css_class("commands-pill-close");
        close->set_tooltip_text(access_tools::kAskCommandsAgain);
        gtk_accessible_update_property(GTK_ACCESSIBLE(close->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, access_tools::kAskCommandsAgain, -1);
        close->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.ask_commands_again(); }); });
        commands_pill_.append(*words);
        commands_pill_.append(*close);
        commands_pill_.set_visible(false);
    }

    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    body->set_margin(8);
    body->set_size_request(400, -1);
    body->add_css_class("access-menu");
    auto* title = line_label("WHAT MASON MAY DO", {"caps-label"});
    title->set_margin_start(8);
    title->set_margin_top(4);
    title->set_margin_bottom(4);
    body->append(*title);

    // The five levels: a ✓ on the current one, the name over a muted line.
    for (int i = 0; i < access_tools::kLevels; i++) {
        const access_tools::Choice& choice = access_tools::levels()[i];
        auto* row = Gtk::make_managed<Gtk::Button>();
        row->add_css_class("flat");
        row->add_css_class("level-row");
        auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        auto* check = Gtk::make_managed<Gtk::Image>();
        check->set_from_icon_name("object-select-symbolic");
        check->set_pixel_size(14);
        check->set_valign(Gtk::Align::START);
        check->set_margin_top(2);
        check->add_css_class("level-check");
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 1);
        words->set_hexpand(true);
        words->append(*line_label(choice.name, {"level-name"}));
        words->append(*line_label(choice.detail, {"level-detail"}, 44));
        content->append(*check);
        content->append(*words);
        row->set_child(*content);
        gtk_accessible_update_property(GTK_ACCESSIBLE(row->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, choice.name, -1);
        row->signal_clicked().connect([this, i] {
            access_popover_.popdown();
            Glib::signal_idle().connect_once([this, i] { choose_level(static_cast<access_tools::Level>(i)); });
        });
        level_rows_[i] = row;
        level_checks_[i] = check;
        body->append(*row);
    }

    auto* divider = Gtk::make_managed<Gtk::Separator>(Gtk::Orientation::HORIZONTAL);
    divider->set_margin_top(4);
    divider->set_margin_bottom(4);
    body->append(*divider);

    // Internet, with today's choices at the right.
    const auto setting_line = [](const std::string& name, Gtk::Widget& control) {
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        line->add_css_class("access-line");
        auto* words = Gtk::make_managed<Gtk::Label>(name);
        words->set_xalign(0);
        words->set_hexpand(true);
        control.set_valign(Gtk::Align::CENTER);
        line->append(*words);
        line->append(control);
        return line;
    };
    auto* segments = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    segments->add_css_class("segmented");
    gtk_accessible_update_property(GTK_ACCESSIBLE(segments->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Internet", -1);
    for (int i = 0; i < 3; i++) {
        auto* toggle = Gtk::make_managed<Gtk::ToggleButton>(access_tools::internet()[i].name);
        toggle->add_css_class("segment");
        toggle->set_tooltip_text(access_tools::internet()[i].detail);
        if (i > 0) toggle->set_group(*internet_toggles_[0]);
        toggle->signal_toggled().connect([this, toggle, i] {
            if (access_updating_ || !toggle->get_active()) return;
            controller_.set_internet(i);
            tools_dirty_ = true;
        });
        internet_toggles_[i] = toggle;
        segments->append(*toggle);
    }
    // While Full access is on, the choices give way to "Allowed by Full access".
    internet_segments_ = segments;
    auto* internet_control = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    internet_full_.set_text(access_tools::kFullInternet);
    internet_full_.add_css_class("level-detail");
    internet_full_.set_visible(false);
    internet_control->append(*segments);
    internet_control->append(internet_full_);
    body->append(*setting_line("Internet", *internet_control));

    // Review changes when done (on: the result card offers Review; off: kept automatically, still undoable).
    review_switch_.set_tooltip_text("On: the result card offers Review. Off: changes are kept automatically, and every run can still be undone.");
    gtk_accessible_update_property(GTK_ACCESSIBLE(review_switch_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, keep::kReviewLabel, -1);
    review_switch_.property_active().signal_changed().connect([this] {
        if (access_updating_) return;
        const bool on = review_switch_.get_active();
        Glib::signal_idle().connect_once([this, on] { controller_.set_review_when_done(on); });
    });
    body->append(*setting_line(keep::kReviewLabel, review_switch_));
    commit_switch_.set_tooltip_text("Each finished run that changed files becomes a commit on the current branch.");
    gtk_accessible_update_property(GTK_ACCESSIBLE(commit_switch_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, keep::kCommitLabel, -1);
    commit_switch_.property_active().signal_changed().connect([this] {
        if (access_updating_) return;
        const bool on = commit_switch_.get_active();
        Glib::signal_idle().connect_once([this, on] { controller_.set_commit_after_run(on); });
    });
    body->append(*setting_line(keep::kCommitLabel, commit_switch_));

    // More access settings…: the shell commands run in and the project's settings, as before.
    auto* more = link_button("More access settings…");
    more->add_css_class("access-more");
    more->set_margin_top(2);
    more->signal_clicked().connect([this] { access_more_.set_reveal_child(!access_more_.get_reveal_child()); });
    body->append(*more);
    auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
    inside->set_margin_start(10);
    inside->set_margin_end(10);
    inside->set_margin_bottom(4);
    inside->append(*line_label("Command shell: " + access_tools::shell_name(), {"level-name"}));
    auto* path = line_label(access_tools::shell_path(), {"monospace", "level-detail"});
    path->set_selectable(true);
    inside->append(*path);
    inside->append(*line_label(access_tools::sandbox_note(), {"level-detail"}));
    auto* settings = link_button("Project settings");
    settings->signal_clicked().connect([this] { open_settings(); });
    inside->append(*settings);
    access_more_.set_child(*inside);
    access_more_.set_reveal_child(false);
    body->append(access_more_);

    access_popover_.set_child(*body);
    access_popover_.set_has_arrow(false);
    access_button_.set_popover(access_popover_);
    access_popover_.signal_show().connect([this] { refresh_access(); });
    access_popover_.signal_closed().connect([this] { access_more_.set_reveal_child(false); });
}

void MainWindow::refresh_access() {
    const Session* session = controller_.session();
    const fs::path home = controller_.home();
    access_button_.set_sensitive(session != nullptr && !controller_.running);
    const access_tools::Level level = session ? access_tools::level_of(*session) : access_tools::Level::Ask;
    const std::string name = access_tools::choice(level).name;
    access_label_.set_text(name);
    gtk_accessible_update_property(GTK_ACCESSIBLE(access_button_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Access: " + name).c_str(), -1);
    // Full access: an amber chip with a shield (docs/design/access.md, board A).
    const bool full = level == access_tools::Level::Full;
    access_icon_.set_from_icon_name(full ? "security-high-symbolic" : "document-edit-symbolic");
    if (full) access_button_.add_css_class("access-full");
    else access_button_.remove_css_class("access-full");
    commands_pill_.set_visible(session != nullptr && access_tools::commands_allowed(session->id));
    if (internet_segments_) internet_segments_->set_visible(!full);
    internet_full_.set_visible(full);
    if (!session) return;
    access_updating_ = true;
    const int net = access_tools::internet_index(*session, home);
    for (int i = 0; i < access_tools::kLevels; i++) {
        level_checks_[i]->set_opacity(i == static_cast<int>(level) ? 1.0 : 0.0);
        if (i == static_cast<int>(level)) level_rows_[i]->add_css_class("level-current");
        else level_rows_[i]->remove_css_class("level-current");
    }
    for (int i = 0; i < 3; i++) internet_toggles_[i]->set_active(i == net);
    review_switch_.set_active(controller_.review_when_done());
    commit_switch_.set_active(controller_.commit_after_run());
    access_updating_ = false;
}

void MainWindow::next_level() {
    const Session* session = controller_.session();
    if (!session || controller_.running) return;
    choose_level(access_tools::next(access_tools::level_of(*session)));
}

void MainWindow::choose_level(access_tools::Level level) {
    const Session* session = controller_.session();
    if (!session || controller_.running) return;
    const fs::path home = controller_.home();
    if (level != access_tools::Level::Full || access_tools::level_of(*session) == access_tools::Level::Full || access_tools::full_access_confirmed(home)) {
        controller_.set_level(level);
        tools_dirty_ = true;
        return;
    }
    // The first time on this computer Mason warns (docs/design/access.md): Cancel keeps the level as it was.
    std::string body = access_tools::kFullBody;
    body += "\n";
    for (const char* bullet : access_tools::full_bullets()) body += std::string("\n• ") + bullet;
    struct Asked {
        MainWindow* window;
        fs::path home;
    };
    auto* asked = new Asked{this, home};
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* from = static_cast<Asked*>(data);
        if (std::string(response) != "turn-on") return;
        try {
            access_tools::confirm_full_access(from->home);
        } catch (const std::exception&) {
        }
        MainWindow* window = from->window;
        Glib::signal_idle().connect_once([window] {
            window->controller_.set_level(access_tools::Level::Full);
            window->tools_dirty_ = true;
        });
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Asked*>(data); };
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(access_tools::kFullTitle, body.c_str());
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "cancel", "Cancel");
    adw_alert_dialog_add_response(ADW_ALERT_DIALOG(dialog), "turn-on", access_tools::kFullConfirm);
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "turn-on", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "cancel");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    gtk_widget_add_css_class(GTK_WIDGET(dialog), "full-access-dialog");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), asked, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(access_button_.gobj()));
#else
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(access_button_.gobj()));
    GtkWidget* dialog = adw_message_dialog_new(root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, access_tools::kFullTitle, body.c_str());
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "cancel", "Cancel");
    adw_message_dialog_add_response(ADW_MESSAGE_DIALOG(dialog), "turn-on", access_tools::kFullConfirm);
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "turn-on", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    gtk_widget_add_css_class(dialog, "full-access-dialog");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), asked, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

void MainWindow::update_access_hint() {
    // Hidden when the row has no room for it next to the controls (a narrow window).
    const int width = composer_row_ ? composer_row_->get_width() : 0;
    const bool show = access_hint_wanted_ && (width == 0 || width >= 560);
    if (access_hint_.get_visible() != show) access_hint_.set_visible(show);
}

// ---- Tools -----------------------------------------------------------------------------------------------------

void MainWindow::build_tools_chip() {
    auto* label = Gtk::make_managed<Gtk::Label>("Tools");
    tools_count_.add_css_class("count-pill");
    tools_button_.set_child(*chip_child("applications-engineering-symbolic", *label, &tools_count_));
    tools_button_.add_css_class("chip-menu");
    tools_button_.set_tooltip_text("What Mason can use in this project: built-in tools, skills and connectors");
    gtk_accessible_update_property(GTK_ACCESSIBLE(tools_button_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Tools", -1);

    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    body->set_margin(14);
    body->set_size_request(440, -1);
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
    auto* titles = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    titles->set_hexpand(true);
    titles->append(*line_label("What Mason can use", {"title-4"}, 24));
    tools_subtitle_.set_xalign(0);
    tools_subtitle_.add_css_class("dim-label");
    titles->append(tools_subtitle_);
    header->append(*titles);
    tools_filter_.set_placeholder_text("Find a tool");
    tools_filter_.set_valign(Gtk::Align::CENTER);
    tools_filter_.set_max_width_chars(14);
    gtk_accessible_update_property(GTK_ACCESSIBLE(tools_filter_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Find a tool", -1);
    tools_filter_.signal_search_changed().connect([this] { filter_tools(); });
    header->append(tools_filter_);
    body->append(*header);

    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    scroll->set_propagate_natural_height(true);
    scroll->set_max_content_height(380);
    scroll->set_child(tools_list_);
    body->append(*scroll);

    auto* footer = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    footer->set_margin_top(4);
    auto* add = Gtk::make_managed<Gtk::Button>("Add tools…");
    add->add_css_class("suggested-action");
    add->signal_clicked().connect([this] {
        tools_popover_.popdown();
        show_add_tools("skills");
    });
    auto* settings = link_button("Project settings");
    settings->set_hexpand(true);
    settings->set_halign(Gtk::Align::END);
    settings->signal_clicked().connect([this] { open_settings(); });
    footer->append(*add);
    footer->append(*settings);
    body->append(*footer);

    tools_popover_.set_child(*body);
    tools_button_.set_popover(tools_popover_);
    tools_popover_.signal_show().connect([this] {
        tools_dirty_ = true;
        refresh_tools(true);
    });
}

void MainWindow::refresh_tools(bool fill) {
    const Session* session = controller_.session();
    tools_button_.set_sensitive(session != nullptr);
    if (!session) {
        tools_count_.set_visible(false);
        return;
    }
    // The rows depend on the project, the Changes and Internet choices, and what is on disk.
    const std::string print = session->id + "|" + session->workspace + "|" + std::to_string(access_tools::changes_index(*session)) + "|" +
                              std::to_string(access_tools::internet_index(*session, controller_.home()));
    if (print == tools_print_ && !tools_dirty_ && !fill) return;
    tools_print_ = print;
    tools_dirty_ = false;
    const std::vector<access_tools::ToolRow> rows = access_tools::tool_rows(*session, controller_.home());
    const int on = access_tools::tools_on(rows);
    tools_count_.set_text(std::to_string(on));
    tools_count_.set_visible(true);
    tools_subtitle_.set_text("In this project · " + std::to_string(on) + " on");
    if (fill || tools_popover_.get_visible()) fill_tools();
}

void MainWindow::fill_tools() {
    const Session* session = controller_.session();
    clear(tools_list_);
    tool_row_widgets_.clear();
    if (!session) return;
    const fs::path home = controller_.home();
    const std::string workspace = session->workspace;
    const std::vector<access_tools::ToolRow> rows = access_tools::tool_rows(*session, home);
    const access_tools::ToolRow::Kind kinds[] = {access_tools::ToolRow::Kind::BuiltIn, access_tools::ToolRow::Kind::Skill, access_tools::ToolRow::Kind::Connector};
    for (int section = 0; section < 3; section++) {
        auto* heading = section_label(access_tools::sections()[section]);
        if (section == 0) heading->set_margin_top(0);
        tools_list_.append(*heading);
        bool any = false;
        for (const access_tools::ToolRow& row : rows) {
            if (row.kind != kinds[section]) continue;
            any = true;
            auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
            line->add_css_class("tool-row");
            gtk_accessible_update_property(GTK_ACCESSIBLE(line->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Use " + row.name).c_str(), -1);
            auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 1);
            words->set_hexpand(true);
            words->append(*line_label(row.name, {}, 34));
            words->append(*line_label(row.detail, {"dim-label", "caption"}, 40));
            line->append(*words);
            if (row.always_on) {
                auto* pill = Gtk::make_managed<Gtk::Label>("Always on");
                pill->add_css_class("always-pill");
                pill->set_valign(Gtk::Align::CENTER);
                line->append(*pill);
            } else {
                auto* toggle = Gtk::make_managed<Gtk::Switch>();
                toggle->set_valign(Gtk::Align::CENTER);
                // A locked row shows off and cannot be switched; the stored choice is unchanged.
                toggle->set_active(row.on && !row.locked);
                toggle->set_sensitive(!row.locked);
                const std::string label = row.kind == access_tools::ToolRow::Kind::Skill ? "Use " + row.name + " in this project"
                                          : row.kind == access_tools::ToolRow::Kind::Connector ? "Enable " + row.name : "Use " + row.name;
                gtk_accessible_update_property(GTK_ACCESSIBLE(toggle->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, label.c_str(), -1);
                toggle->property_active().signal_changed().connect([this, toggle, row, workspace, home] {
                    try {
                        access_tools::set_row(row, toggle->get_active(), workspace, home);
                    } catch (const std::exception& error) {
                        controller_.notice.emit(error.what());
                    }
                    // Checking pages by sight and operating windows need a model that reads images.
                    if (toggle->get_active() && (row.id == "browser" || row.id == "computer")) {
                        const std::string job = row.id == "computer" ? "computerUse" : "visual";
                        Glib::signal_idle().connect_once([this, job] { advise_images(tools_list_, controller_, job); });
                    }
                    // Counted again once the switch's own handling is over; Settings shows the change too.
                    tools_dirty_ = true;
                    Glib::signal_idle().connect_once([this] {
                        refresh_tools(false);
                        controller_.changed.emit();
                    });
                });
                line->append(*toggle);
            }
            tools_list_.append(*line);
            tool_row_widgets_.push_back({line, to_lower(row.name + " " + row.id)});
        }
        if (!any) {
            auto* none = line_label("None yet", {"dim-label"});
            none->set_margin_start(2);
            tools_list_.append(*none);
        }
    }
    filter_tools();
}

void MainWindow::filter_tools() {
    const std::string wanted = to_lower(trim(tools_filter_.get_text()));
    for (const auto& [widget, name] : tool_row_widgets_) widget->set_visible(wanted.empty() || name.find(wanted) != std::string::npos);
}

// ---- Add tools -------------------------------------------------------------------------------------------------

void MainWindow::show_add_tools(const std::string& section) {
    static const std::array<std::array<const char*, 3>, 4> sections = {{
        {"skills", "Skills", "Instructions for recurring work"},
        {"connectors", "Connectors", "Tool servers (MCP) on this computer"},
        {"extensions", "Extensions", "Bundles of skills and connectors"},
        {"languages", "Language support", "Precise code navigation"},
    }};
    if (add_tools_ && add_tools_stack_) {
        add_tools_stack_->set_visible_child(section);
        return;
    }
    const Session* session = controller_.session();
    const std::string workspace = session ? session->workspace : "";
    const fs::path home = controller_.home();
    add_tools_alive_ = std::make_shared<bool>(true);
    const std::shared_ptr<bool> alive = add_tools_alive_;

    auto* stack = Gtk::make_managed<Gtk::Stack>();
    stack->set_hexpand(true);
    stack->set_transition_type(Gtk::StackTransitionType::CROSSFADE);
    auto page = [stack](const std::string& name, const std::string& title, const std::string& about) {
        auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
        box->set_margin(24);
        box->append(*line_label(title, {"title-2"}));
        box->append(*line_label(about, {}, 60));
        auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
        scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
        scroll->set_child(*box);
        scroll->set_vexpand(true);
        stack->add(*scroll, name);
        return box;
    };

    // Skills.
    Gtk::Box* skills_page = page("skills", "Skills", "A skill is a folder of instructions Mason reads when a request matches it. Project skills travel with the repo; yours follow you to every project.");
    {
        auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        auto* make = Gtk::make_managed<Gtk::Button>("New skill…");
        make->add_css_class("suggested-action");
        make->set_sensitive(!workspace.empty());
        make->signal_clicked().connect([this, workspace] { settings_.new_skill(workspace); });
        auto* folder = Gtk::make_managed<Gtk::Button>("Show skills folder");
        folder->set_sensitive(!workspace.empty());
        folder->signal_clicked().connect([this, workspace] {
            const fs::path skills_folder = fs::path(workspace) / ".mason" / "skills";
            try {
                fs::create_directories(skills_folder);
                settings_.open_file(skills_folder.string(), false);
            } catch (const std::exception& error) {
                controller_.notice.emit(error.what());
            }
        });
        buttons->append(*make);
        buttons->append(*folder);
        skills_page->append(*buttons);
        if (workspace.empty()) skills_page->append(*line_label("Open a project first.", {"dim-label"}));
    }

    // Connectors: the add-server form, reworded, with the existing discovery and allow-list.
    Gtk::Box* connectors_page = page("connectors", "Connectors", "Connectors use MCP. Mason runs them on this computer and asks you which of their tools it may call.");
    {
        auto* grid = Gtk::make_managed<Gtk::Grid>();
        grid->set_row_spacing(8);
        grid->set_column_spacing(12);
        auto caption = [](const std::string& text) {
            auto* label = Gtk::make_managed<Gtk::Label>(text);
            label->set_xalign(0);
            return label;
        };
        auto* name = Gtk::make_managed<Gtk::Entry>();
        name->set_hexpand(true);
        name->set_placeholder_text("files");
        gtk_accessible_update_property(GTK_ACCESSIBLE(name->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Name", -1);
        auto* how = Gtk::make_managed<Gtk::DropDown>(Gtk::StringList::create({"Local program", "HTTP on this computer"}));
        gtk_accessible_update_property(GTK_ACCESSIBLE(how->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "How it runs", -1);
        auto* where_label = caption("Program and arguments");
        auto* where = Gtk::make_managed<Gtk::Entry>();
        where->set_placeholder_text("/full/path/to/program --stdio");
        gtk_accessible_update_property(GTK_ACCESSIBLE(where->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Program and arguments", -1);
        how->property_selected().signal_changed().connect([how, where_label, where] {
            const bool http = how->get_selected() == 1;
            where_label->set_text(http ? "Address" : "Program and arguments");
            where->set_placeholder_text(http ? "http://127.0.0.1:8088/mcp" : "/full/path/to/program --stdio");
            gtk_accessible_update_property(GTK_ACCESSIBLE(where->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, http ? "Address" : "Program and arguments", -1);
        });
        grid->attach(*caption("Name"), 0, 0);
        grid->attach(*name, 1, 0);
        grid->attach(*caption("How it runs"), 0, 1);
        grid->attach(*how, 1, 1);
        grid->attach(*where_label, 0, 2);
        grid->attach(*where, 1, 2);
        connectors_page->append(*grid);
        auto* find = Gtk::make_managed<Gtk::Button>("Find its tools");
        find->set_halign(Gtk::Align::START);
        connectors_page->append(*find);
        auto* found = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
        connectors_page->append(*found);
        auto* add = Gtk::make_managed<Gtk::Button>("Add connector");
        add->add_css_class("suggested-action");
        add->set_halign(Gtk::Align::START);
        connectors_page->append(*add);
        // The server as the form describes it.
        auto described = [name, how, where]() {
            McpServer server;
            server.name = trim(name->get_text());
            const std::vector<std::string> words = split(trim(where->get_text()), ' ', false);
            if (server.name.empty()) throw Error("Give the connector a name.");
            if (words.empty()) throw Error(how->get_selected() == 1 ? "Give the server's address on this computer." : "Give the full path of the program, then its arguments.");
            if (how->get_selected() == 1) server.endpoint = words[0];
            else {
                server.executable = words[0];
                server.arguments.assign(words.begin() + 1, words.end());
            }
            mcp::validate(server);
            return server;
        };
        find->signal_clicked().connect([this, alive, described, found, find] {
            McpServer server;
            try {
                server = described();
            } catch (const std::exception& error) {
                controller_.notice.emit(error.what());
                return;
            }
            clear(*found);
            found->append(*line_label("Asking " + server.name + " what it offers…", {"dim-label"}));
            find->set_sensitive(false);
            controller_.discover_new_mcp(server, [alive, found, find](const std::vector<McpTool>& offered, const std::string& problem) {
                if (!*alive) return;
                find->set_sensitive(true);
                clear(*found);
                if (!problem.empty()) { found->append(*line_label("It did not answer: " + problem, {"error"})); return; }
                if (offered.empty()) { found->append(*line_label("It offers no tools.", {"dim-label"})); return; }
                found->append(*line_label("Which tools Mason may call:", {"heading"}));
                for (const McpTool& tool : offered) {
                    auto* check = Gtk::make_managed<Gtk::CheckButton>();
                    auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 1);
                    words->append(*line_label(tool.read_only < 0 ? tool.name : tool.name + "  ·  " + (tool.read_only ? "reads" : "changes things"), {}));
                    if (!tool.description.empty()) words->append(*line_label(tool.description, {"dim-label", "caption"}, 60));
                    check->set_child(*words);
                    check->set_name(tool.name);
                    gtk_accessible_update_property(GTK_ACCESSIBLE(check->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Allow " + tool.name).c_str(), -1);
                    found->append(*check);
                }
            });
        });
        add->signal_clicked().connect([this, described, found, name, where, home] {
            try {
                McpServer server = described();
                std::vector<McpServer> all = mcp::all(home);
                for (const McpServer& existing : all) {
                    if (to_lower(existing.name) == to_lower(server.name)) throw Error("A connector named " + server.name + " is already added.");
                }
                for (Gtk::Widget* child = found->get_first_child(); child; child = child->get_next_sibling()) {
                    if (auto* check = dynamic_cast<Gtk::CheckButton*>(child); check && check->get_active()) server.tools.push_back(check->get_name());
                }
                all.push_back(server);
                mcp::save(all, home);
                controller_.notice.emit("Added " + server.name + (server.tools.empty() ? ". No tools are allowed yet; choose them in Settings." : "."));
                name->set_text("");
                where->set_text("");
                clear(*found);
                tools_dirty_ = true;
                controller_.changed.emit();
            } catch (const std::exception& error) {
                controller_.notice.emit(error.what());
            }
        });
    }

    // Extensions: the existing bundle install, then the installed ones with their actions.
    Gtk::Box* extensions_page = page("extensions", "Extensions", "An extension bundles skills, connectors and commands. Installing one adds them all, each still switchable on its own.");
    {
        auto* choose = Gtk::make_managed<Gtk::Button>("Choose extension…");
        choose->add_css_class("suggested-action");
        choose->set_halign(Gtk::Align::START);
        choose->signal_clicked().connect([this] {
            auto dialog = Gtk::FileDialog::create();
            dialog->set_title("Choose an Extension");
            dialog->select_folder(*Glib::wrap(GTK_WINDOW(window_)), [this, dialog](const Glib::RefPtr<Gio::AsyncResult>& result) {
                try {
                    if (const auto folder = dialog->select_folder_finish(result)) controller_.host_command("/bundle", "install " + folder->get_path());
                } catch (const Glib::Error&) {
                    // Cancelled.
                }
            });
        });
        extensions_page->append(*choose);
        extensions_list_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
        extensions_page->append(*extensions_list_);
    }

    // Language support: the existing language-server list, with Install buttons.
    Gtk::Box* languages_page = page("languages", "Language support", "After each edit Mason hands the file to its language's server, and the errors it reports go back to the model. Mason installs one only when you choose Install.");
    // Two lists: the languages in this project, then every language in the catalogue that is not already above.
    languages_list_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    languages_page->append(*languages_list_);
    auto* all_title = line_label("All languages", {"heading"});
    all_title->set_margin_top(6);
    languages_page->append(*all_title);
    language_filter_ = Gtk::make_managed<Gtk::SearchEntry>();
    language_filter_->set_placeholder_text("Find a language");
    gtk_accessible_update_property(GTK_ACCESSIBLE(language_filter_->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Find a language", -1);
    language_filter_->signal_search_changed().connect([this] { filter_languages(); });
    languages_page->append(*language_filter_);
    all_languages_list_ = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    languages_page->append(*all_languages_list_);
    add_tools_languages_.clear();
    add_tools_scripts_ = false;
    if (!workspace.empty()) {
        try {
            const Workspace project(workspace);
            add_tools_languages_ = language_servers::present(project);
            static const std::set<std::string> scripts = {"ts", "tsx", "js", "jsx", "mts", "cts", "mjs", "cjs"};
            for (const std::string& path : project.files(".", 5000).paths) {
                if (scripts.count(language_servers::kind_of(path))) { add_tools_scripts_ = true; break; }
            }
        } catch (const std::exception&) {
        }
    }

    // The left list of sections, each with its name and blurb.
    auto* list = Gtk::make_managed<Gtk::ListBox>();
    list->add_css_class("navigation-sidebar");
    list->set_size_request(230, -1);
    for (const auto& [key, title, blurb] : sections) {
        auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
        row->set_name(key);
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        words->set_margin(6);
        words->append(*line_label(title, {"heading"}, 26));
        words->append(*line_label(blurb, {"dim-label", "caption"}, 26));
        row->set_child(*words);
        gtk_accessible_update_property(GTK_ACCESSIBLE(row->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, title, -1);
        list->append(*row);
        if (key == section) list->select_row(*row);
    }
    list->signal_row_selected().connect([stack](Gtk::ListBoxRow* row) {
        if (row) stack->set_visible_child(row->get_name());
    });
    stack->set_visible_child(section);

    auto* split = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    split->append(*list);
    split->append(*Gtk::make_managed<Gtk::Separator>(Gtk::Orientation::VERTICAL));
    split->append(*stack);
    GtkWidget* toolbar = adw_toolbar_view_new();
    GtkWidget* header = adw_header_bar_new();
    adw_toolbar_view_add_top_bar(ADW_TOOLBAR_VIEW(toolbar), header);
    adw_toolbar_view_set_content(ADW_TOOLBAR_VIEW(toolbar), GTK_WIDGET(split->gobj()));
    add_tools_stack_ = stack;
    add_tools_sections_ = list;
    add_tools_shown_.clear();

    // Closing it refreshes the Tools popover and its count.
    auto closed = +[](gpointer, gpointer self) {
        auto* window = static_cast<MainWindow*>(self);
        if (window->add_tools_alive_) *window->add_tools_alive_ = false;
        window->add_tools_ = nullptr;
        window->add_tools_stack_ = nullptr;
        window->add_tools_sections_ = nullptr;
        window->extensions_list_ = window->languages_list_ = window->all_languages_list_ = nullptr;
        window->language_filter_ = nullptr;
        window->language_rows_.clear();
        window->tools_dirty_ = true;
        window->refresh_tools(false);
    };
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_dialog_new();
    adw_dialog_set_title(dialog, "Add tools");
    adw_dialog_set_content_width(dialog, 820);
    adw_dialog_set_content_height(dialog, 560);
    adw_dialog_set_child(dialog, toolbar);
    add_tools_ = GTK_WIDGET(dialog);
    g_signal_connect(dialog, "closed", G_CALLBACK(closed), this);
    adw_dialog_present(dialog, GTK_WIDGET(window_));
#else
    GtkWidget* dialog = adw_window_new();
    gtk_window_set_title(GTK_WINDOW(dialog), "Add tools");
    gtk_window_set_default_size(GTK_WINDOW(dialog), 820, 600);
    gtk_window_set_modal(GTK_WINDOW(dialog), true);
    gtk_window_set_transient_for(GTK_WINDOW(dialog), GTK_WINDOW(window_));
    adw_window_set_content(ADW_WINDOW(dialog), toolbar);
    add_tools_ = dialog;
    g_signal_connect(dialog, "destroy", G_CALLBACK(closed), this);
    gtk_window_present(GTK_WINDOW(dialog));
#endif
    refresh_add_tools();
}

void MainWindow::refresh_add_tools() {
    if (!add_tools_ || !extensions_list_ || !languages_list_ || !all_languages_list_) return;
    const fs::path home = controller_.home();
    const std::vector<InstalledBundle> installed = home.empty() ? std::vector<InstalledBundle>{} : bundles::list(home);
    // Each language's state: its server when installed, whether Mason can install one, or the setup hint.
    struct Shown {
        const Language* language;
        LanguageState state;
        std::string said;
        bool can_install;
    };
    std::vector<Shown> languages;
    for (const Language& entry : language_servers::known()) {
        const auto [said, can_install] = language_servers::described(entry, home);
        languages.push_back({&entry, language_servers::state(entry, home), said, can_install});
    }
    std::string print = add_tools_scripts_ ? "scripts|" : "|";
    for (const InstalledBundle& bundle : installed) print += bundle.name + bundle.version + "|";
    for (const Shown& item : languages) print += item.said + (item.can_install ? "1" : "0") + item.state.installed.value_or("") + "|";
    if (print == add_tools_shown_) return;
    add_tools_shown_ = print;
    auto run = [this](const std::string& name, const std::string& rest) { controller_.host_command(name, rest); };

    clear(*extensions_list_);
    AdwPreferencesGroup* installed_group = pref_group(*extensions_list_, "Installed");
    if (installed.empty()) pref_row(installed_group, "None yet", "A bundle is a folder with bundle.json, skills/NAME/SKILL.md and docs/*.md.");
    for (const InstalledBundle& bundle : installed) {
        const std::string name = bundle.name;
        AdwActionRow* line = pref_row(installed_group, bundle.name + " " + bundle.version, bundle.description);
        row_button(line, "Add Its Servers", [run, name] { run("/bundle", "servers " + name + " add"); });
        row_button(line, "Remove", [run, name] { run("/bundle", "remove " + name); });
    }

    auto language_row = [run](AdwPreferencesGroup* into, const Shown& item) {
        const std::string state = item.state.installed ? "Installed · " + *item.state.installed : item.said;
        AdwActionRow* line = pref_row(into, item.language->name, state);
        const std::string key = item.language->key;
        if (!item.state.installed && item.can_install) row_button(line, "Install", [run, key] { run("/languages", "install " + key); });
        return line;
    };
    clear(*languages_list_);
    AdwPreferencesGroup* project_group = pref_group(*languages_list_, "In this project");
    // TypeScript and JavaScript are read by the compiler that ships with Mason.
    if (add_tools_scripts_) pref_row(project_group, "TypeScript and JavaScript", "Built in");
    for (const Shown& item : languages) {
        if (std::find(add_tools_languages_.begin(), add_tools_languages_.end(), item.language) != add_tools_languages_.end()) language_row(project_group, item);
    }
    if (add_tools_languages_.empty() && !add_tools_scripts_) pref_row(project_group, "None yet", "No files in this project belong to a language Mason knows.");

    clear(*all_languages_list_);
    language_rows_.clear();
    AdwPreferencesGroup* all_group = pref_group(*all_languages_list_, "");
    for (const Shown& item : languages) {
        if (std::find(add_tools_languages_.begin(), add_tools_languages_.end(), item.language) != add_tools_languages_.end()) continue;
        AdwActionRow* line = language_row(all_group, item);
        language_rows_.push_back({GTK_WIDGET(line), to_lower(item.language->name + " " + item.language->key)});
    }
    filter_languages();
}

void MainWindow::filter_languages() {
    if (!language_filter_) return;
    const std::string wanted = to_lower(trim(language_filter_->get_text()));
    for (const auto& [row, name] : language_rows_) gtk_widget_set_visible(row, wanted.empty() || name.find(wanted) != std::string::npos);
}

}  // namespace mason::app
