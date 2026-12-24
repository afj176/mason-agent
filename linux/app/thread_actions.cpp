// Your messages in the thread (docs/design/steps-and-rewind.md §4, board Rewind): Copy · Edit · Rewind to here under
// each one, the rewind dialog, and the picker Esc Esc opens. Also what a reply made (rich-replies.md §6) and the
// side panel's Preview picker and Changes filter.
#include "window.hpp"

#include "visuals.hpp"

#include <algorithm>
#include <filesystem>

namespace mason::app {

namespace fs = std::filesystem;

namespace {

Gtk::Button* word_button(const std::string& text, const char* css) {
    auto* button = Gtk::make_managed<Gtk::Button>(text);
    button->add_css_class("flat");
    if (css && *css) button->add_css_class(css);
    return button;
}

size_t turn_index(const Session& session, const std::string& turn_id) {
    for (size_t i = 0; i < session.turns.size(); ++i) {
        if (session.turns[i].id == turn_id) return i;
    }
    return session.turns.size();
}

int count_lines(const std::string& text) {
    if (text.empty()) return 0;
    int lines = static_cast<int>(std::count(text.begin(), text.end(), '\n'));
    if (text.back() != '\n') lines++;
    return lines;
}

/// Shows a dialog over the window (AdwDialog where libadwaita has it, a modal window otherwise).
GtkWidget* present_dialog(GtkWindow* parent, const std::string& title, Gtk::Widget& content, int width) {
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_dialog_new();
    adw_dialog_set_title(dialog, title.c_str());
    adw_dialog_set_content_width(dialog, width);
    adw_dialog_set_child(dialog, content.gobj());
    adw_dialog_present(dialog, GTK_WIDGET(parent));
    return GTK_WIDGET(dialog);
#else
    GtkWidget* dialog = adw_window_new();
    gtk_window_set_title(GTK_WINDOW(dialog), title.c_str());
    gtk_window_set_default_size(GTK_WINDOW(dialog), width, -1);
    gtk_window_set_modal(GTK_WINDOW(dialog), true);
    gtk_window_set_transient_for(GTK_WINDOW(dialog), parent);
    adw_window_set_content(ADW_WINDOW(dialog), content.gobj());
    gtk_window_present(GTK_WINDOW(dialog));
    return dialog;
#endif
}

/// Opens a file in the app the system uses for it.
void launch(GtkWindow* parent, const std::string& path) {
    GFile* file = g_file_new_for_path(path.c_str());
    GtkFileLauncher* launcher = gtk_file_launcher_new(file);
    g_object_unref(file);
    gtk_file_launcher_launch(launcher, parent, nullptr, +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_launch_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    }, nullptr);
}

void close_dialog(GtkWidget* dialog) {
#if ADW_CHECK_VERSION(1, 5, 0)
    adw_dialog_close(ADW_DIALOG(dialog));
#else
    gtk_window_destroy(GTK_WINDOW(dialog));
#endif
}

}  // namespace

void MainWindow::set_full_steps(bool on) {
    try {
        Preferences preferences = Preferences::to_change();
        preferences.full_step_details = on;
        preferences.save(true);
    } catch (const std::exception& error) {
        controller_.notice.emit(error.what());
        return;
    }
    full_steps_ = on;
    if (!on) steps_open_.clear();
    refresh_transcript();
}

Gtk::Widget* MainWindow::request_actions(const Turn& turn) {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 2);
    row->add_css_class("request-actions");
    row->set_halign(Gtk::Align::END);
    auto* copy = word_button("Copy", "request-action");
    copy->signal_clicked().connect([copy, text = turn.request] { copy_text(*copy, text); });
    auto* edit = word_button("Edit", "request-action");
    edit->set_tooltip_text("Put this message in the box to change and send again");
    edit->signal_clicked().connect([this, text = turn.request] {
        draft_.get_buffer()->set_text(text);
        draft_.grab_focus();
    });
    auto* rewind = word_button("Rewind to here", "request-action");
    const bool running = controller_.running;
    rewind->set_sensitive(!running);
    rewind->set_tooltip_text(running ? "Stop the run first" : "Go back to before this message");
    rewind->signal_clicked().connect([this, id = turn.id] { Glib::signal_idle().connect_once([this, id] { show_rewind(id); }); });
    row->append(*copy);
    row->append(*edit);
    row->append(*rewind);
    // The words show while the pointer is over the message (or a key is on them), as on the board.
    row->set_opacity(0.0);
    auto motion = Gtk::EventControllerMotion::create();
    motion->signal_enter().connect([row](double, double) { row->set_opacity(1.0); });
    motion->signal_leave().connect([row] { row->set_opacity(0.0); });
    auto holder = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    holder->append(*row);
    auto focus = Gtk::EventControllerFocus::create();
    focus->signal_enter().connect([row] { row->set_opacity(1.0); });
    focus->signal_leave().connect([row] { row->set_opacity(0.0); });
    row->add_controller(focus);
    // The motion controller goes on the message's column once the row is in it.
    auto attached = std::make_shared<bool>(false);
    row->signal_realize().connect([row, motion, attached] {
        if (*attached) return;
        *attached = true;
        if (Gtk::Widget* parent = row->get_parent()) {
            if (Gtk::Widget* column = parent->get_parent()) column->add_controller(motion);
        }
    });
    return holder;
}

Gtk::Widget* MainWindow::reply_files(const Turn& turn) {
    const Session* session = controller_.session();
    if (!session || turn.answer.empty()) return nullptr;
    std::vector<std::pair<std::string, std::string>> rows;
    std::set<std::string> seen;
    // A file or two the request made has a row of its own; a whole site of them stays on the result card.
    std::vector<const FileChange*> made;
    for (const FileChange& change : turn.changes) {
        if (!change.before && !visuals::file_badge(change.path).empty()) made.push_back(&change);
    }
    if (made.size() <= 2) {
        for (const FileChange* change : made) {
            if (seen.count(change->path)) continue;
            seen.insert(change->path);
            const int lines = count_lines(change->after);
            rows.push_back({change->path, "new file · " + std::to_string(lines) + (lines == 1 ? " line" : " lines")});
        }
    }
    for (const std::string& path : visuals::named_files(turn.answer)) {
        if (seen.count(path)) continue;
        std::error_code error;
        if (!fs::exists(fs::path(session->workspace) / path, error)) continue;
        seen.insert(path);
        rows.push_back({path, ""});
    }
    if (rows.empty()) return nullptr;
    if (rows.size() > 6) rows.resize(6);
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    box->add_css_class("reply-files");
    for (const auto& [path, detail] : rows) box->append(*file_row(path, detail));
    return box;
}

void MainWindow::show_rewind(const std::string& turn_id) {
    const Session* session = controller_.session();
    if (!session) return;
    const size_t index = turn_index(*session, turn_id);
    const std::optional<keep::RewindPlan> plan = keep::rewind_plan(*session, controller_.home().empty() ? data_home() : controller_.home(), index);
    if (!plan) return;

    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    body->add_css_class("rewind-dialog");
    body->set_margin(20);
    auto* title = Gtk::make_managed<Gtk::Label>("Rewind to before this message?");
    title->add_css_class("rewind-title");
    title->set_xalign(0);
    auto* quote = Gtk::make_managed<Gtk::Label>(plan->quote);
    quote->add_css_class("rewind-quote");
    quote->set_xalign(0);
    quote->set_wrap(true);
    body->append(*title);
    body->append(*quote);
    auto* heading = Gtk::make_managed<Gtk::Label>("What to rewind");
    heading->add_css_class("rewind-heading");
    heading->set_xalign(0);
    body->append(*heading);

    auto chosen = std::make_shared<keep::Rewind>(keep::Rewind::Both);
    Gtk::CheckButton* group = nullptr;
    const std::vector<std::pair<keep::Rewind, std::string>> choices = {
        {keep::Rewind::Both, "Files and conversation"}, {keep::Rewind::Files, "Files only"}, {keep::Rewind::Conversation, "Conversation only"}};
    for (const auto& [what, words] : choices) {
        auto* card = Gtk::make_managed<Gtk::CheckButton>();
        card->add_css_class("rewind-choice");
        auto* text = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        auto* name = Gtk::make_managed<Gtk::Label>(words);
        name->add_css_class("rewind-choice-title");
        name->set_xalign(0);
        auto* detail = Gtk::make_managed<Gtk::Label>(plan->detail(what));
        detail->add_css_class("rewind-choice-detail");
        detail->set_xalign(0);
        text->append(*name);
        text->append(*detail);
        card->set_child(*text);
        if (group) card->set_group(*group);
        else group = card;
        card->set_active(what == keep::Rewind::Both);
        card->signal_toggled().connect([card, chosen, choice = what] {
            if (card->get_active()) *chosen = choice;
        });
        body->append(*card);
    }

    if (!plan->files.empty()) {
        // Three chips to a row: a FlowBox measures wrapped rows wrongly in a dialog of natural height.
        auto* chips = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
        Gtk::Box* row = nullptr;
        size_t in_row = 0;
        for (const keep::RewindFile& file : plan->files) {
            if (!row || in_row == 3) {
                row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
                chips->append(*row);
                in_row = 0;
            }
            in_row++;
            auto* chip = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
            chip->add_css_class("rewind-chip");
            auto* name = Gtk::make_managed<Gtk::Label>(fs::path(file.path).filename().string());
            name->set_tooltip_text(file.path);
            name->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
            name->set_max_width_chars(22);
            chip->append(*name);
            if (file.added > 0) {
                auto* minus = Gtk::make_managed<Gtk::Label>("−" + std::to_string(file.added));
                minus->add_css_class("rewind-chip-removed");
                chip->append(*minus);
            }
            if (file.removed > 0) {
                auto* plus = Gtk::make_managed<Gtk::Label>("+" + std::to_string(file.removed));
                plus->add_css_class("rewind-chip-added");
                chip->append(*plus);
            }
            row->append(*chip);
        }
        if (plan->files.size() > 9) {
            // Rows past the third say how many more instead.
            while (chips->get_last_child() && plan->files.size() > 9) {
                Gtk::Widget* last = chips->get_last_child();
                size_t rows = 0;
                for (Gtk::Widget* child = chips->get_first_child(); child; child = child->get_next_sibling()) rows++;
                if (rows <= 3) break;
                chips->remove(*last);
            }
            auto* more = dim_label("and " + std::to_string(plan->files.size() - 9) + " more");
            more->set_xalign(0);
            chips->append(*more);
        }
        body->append(*chips);
    }
    auto* note = Gtk::make_managed<Gtk::Label>("Your message goes back in the box so you can change it and send again. Files you edited yourself since then are left alone.");
    note->add_css_class("rewind-note");
    note->set_xalign(0);
    note->set_wrap(true);
    note->set_max_width_chars(60);
    body->append(*note);

    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
    auto* go = Gtk::make_managed<Gtk::Button>("Rewind");
    go->add_css_class("suggested-action");
    go->add_css_class("rewind-go");
    if (controller_.running) {
        go->set_sensitive(false);
        go->set_tooltip_text("Stop the run first");
    }
    buttons->append(*cancel);
    buttons->append(*go);
    body->append(*buttons);

    GtkWidget* dialog = present_dialog(GTK_WINDOW(window_), "Rewind to here", *body, 480);
    cancel->signal_clicked().connect([dialog] { close_dialog(dialog); });
    go->signal_clicked().connect([this, dialog, chosen, turn_id] {
        close_dialog(dialog);
        const keep::Rewind what = *chosen;
        Glib::signal_idle().connect_once([this, what, turn_id] {
            const std::optional<std::string> request = controller_.rewind(turn_id, what);
            if (!request) return;
            // Files only keeps the conversation, so the request stays where it is; otherwise it goes back in the box.
            if (what != keep::Rewind::Files) draft_.get_buffer()->set_text(*request);
            draft_.grab_focus();
            refresh();
        });
    });
    go->grab_focus();
}

void MainWindow::show_rewind_picker() {
    const Session* session = controller_.session();
    if (!session || session->turns.empty()) return;
    if (controller_.running) {
        controller_.notice.emit("Stop the run first, then rewind.");
        return;
    }
    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    body->add_css_class("rewind-dialog");
    body->set_margin(20);
    auto* title = Gtk::make_managed<Gtk::Label>("Rewind to before which message?");
    title->add_css_class("rewind-title");
    title->set_xalign(0);
    body->append(*title);
    auto* list = Gtk::make_managed<Gtk::ListBox>();
    list->add_css_class("boxed-list");
    list->set_selection_mode(Gtk::SelectionMode::BROWSE);
    const auto choices = keep::rewind_choices(*session, controller_.home().empty() ? data_home() : controller_.home());
    std::vector<std::string> ids;
    // Newest first, so Enter on the first row goes back one message.
    for (size_t i = session->turns.size(); i-- > 0;) {
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        row->set_margin(10);
        auto* text = Gtk::make_managed<Gtk::Label>(i < choices.size() ? choices[i].first : keep::short_request(session->turns[i].request, 36));
        text->set_xalign(0);
        text->set_hexpand(true);
        auto* detail = dim_label(i < choices.size() ? choices[i].second : "");
        row->append(*text);
        row->append(*detail);
        list->append(*row);
        ids.push_back(session->turns[i].id);
    }
    body->append(*list);
    auto* hint = dim_label("Enter picks a message · Esc closes");
    hint->set_xalign(0);
    body->append(*hint);
    GtkWidget* dialog = present_dialog(GTK_WINDOW(window_), "Rewind", *body, 440);
    list->signal_row_activated().connect([this, dialog, ids](Gtk::ListBoxRow* row) {
        const int at = row ? row->get_index() : -1;
        if (at < 0 || static_cast<size_t>(at) >= ids.size()) return;
        close_dialog(dialog);
        const std::string id = ids[at];
        Glib::signal_idle().connect_once([this, id] { show_rewind(id); });
    });
    if (Gtk::ListBoxRow* first = list->get_row_at_index(0)) {
        list->select_row(*first);
        first->grab_focus();
    }
}

// ---- Changes filter ----

keep::Filter MainWindow::changes_filter() const {
    const Session* session = controller_.session();
    if (changes_filter_) {
        if (*changes_filter_ != keep::Filter::NotCommitted || (session && keep::in_git(*session))) return *changes_filter_;
    }
    return session ? keep::default_filter(*session) : keep::Filter::WholeSession;
}

std::vector<keep::File> MainWindow::shown_changes() {
    const Session* session = controller_.session();
    if (!session) return {};
    const keep::Filter filter = changes_filter();
    if (filter == keep::Filter::WholeSession) return controller_.changed_files();
    if (filter == keep::Filter::ThisRun) {
        for (auto turn = session->turns.rbegin(); turn != session->turns.rend(); ++turn) {
            if (!turn->changes.empty() && !turn->undone) return controller_.changed_files(turn->id);
        }
        return {};
    }
    return keep::filtered(*session, controller_.home().empty() ? data_home() : controller_.home(), filter);
}

// ---- Preview ----

void MainWindow::show_in_preview(const PreviewItem& item) {
    if (item.empty()) return;
    // From Chat, Preview opens in a window of its own beside the chat; a page opens in the browser.
    if (center_ == "chat") {
        if (item.kind == "page") {
            const Session* session = controller_.session();
            const fs::path path = session ? fs::path(session->workspace) / item.source : fs::path(item.source);
            launch(GTK_WINDOW(window_), path.string());
            return;
        }
        // Its own window resizes like any other; the size it is left at is where the next Preview opens.
        auto* window = new Gtk::Window();
        window->set_title(item.title);
        const Preferences saved = Preferences::load();
        if (saved.chat_preview_width > 0 && saved.chat_preview_height > 0) window->set_default_size(std::max(300, saved.chat_preview_width), std::max(200, saved.chat_preview_height));
        else window->set_default_size(720, 520);
        gtk_window_set_transient_for(window->gobj(), GTK_WINDOW(window_));
        auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
        scroll->set_child(*preview_viewer(item, ""));
        window->set_child(*scroll);
        window->signal_close_request().connect([window] {
            if (window->get_width() > 0 && window->get_height() > 0 && !window->is_maximized()) {
                Preferences preferences = Preferences::load();
                preferences.chat_preview_width = window->get_width();
                preferences.chat_preview_height = window->get_height();
                preferences.save();
            }
            Glib::signal_idle().connect_once([window] { delete window; });
            return false;
        }, false);
        window->present();
        return;
    }
    preview_item_ = item;
    preview_source_ = false;
    if (item.kind == "page") {
        const std::string path = item.source;
        // A PDF opens in the system's viewer: the page view does not page through PDFs.
        if (visuals::file_badge(path) == "pdf") {
            const Session* session = controller_.session();
            const fs::path full = session ? fs::path(session->workspace) / path : fs::path(path);
            launch(GTK_WINDOW(window_), full.string());
            return;
        }
        show_page(path);
        refresh_transcript();
        return;
    }
    panel_ = "website";
    if (!changes_toggle_.get_active()) changes_toggle_.set_active(true);
    changes_shown_.clear();
    refresh_changes();
    refresh_transcript();
}

std::vector<PreviewItem> MainWindow::preview_choices(bool project) {
    std::vector<PreviewItem> found;
    const Session* session = controller_.session();
    if (!session) return found;
    if (!project) {
        std::set<std::string> seen;
        for (const Turn& turn : session->turns) {
            for (const visuals::Visual& visual : visuals::visuals(turn.answer)) {
                if (visual.kind == "code") continue;
                const std::string key = visual.kind + "|" + visual.source;
                if (seen.count(key)) continue;
                seen.insert(key);
                found.push_back({visual.kind, visual.title, visual.source});
            }
        }
        return found;
    }
    // The project's own pages and pictures, a few folders deep.
    std::error_code error;
    const fs::path root(session->workspace);
    fs::recursive_directory_iterator walk(root, fs::directory_options::skip_permission_denied, error);
    for (auto entry = walk; !error && entry != fs::recursive_directory_iterator(); entry.increment(error)) {
        const std::string name = entry->path().filename().string();
        if (entry->is_directory(error)) {
            if (entry.depth() >= 3 || name.empty() || name[0] == '.' || name == "node_modules" || name == "build" || name == "dist" || name == "target") entry.disable_recursion_pending();
            continue;
        }
        const std::string relative = fs::relative(entry->path(), root, error).generic_string();
        const std::string badge = visuals::file_badge(relative);
        if (badge == "html" || badge == "pdf") found.push_back({"page", relative, relative});
        else if (badge == "png" || badge == "jpg" || badge == "svg" || badge == "gif" || badge == "webp") found.push_back({"picture", relative, relative});
        if (found.size() >= 60) break;
    }
    std::sort(found.begin(), found.end(), [](const PreviewItem& a, const PreviewItem& b) { return a.source < b.source; });
    return found;
}

Gtk::Widget* MainWindow::preview_picker() {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    row->add_css_class("preview-picker");
    auto* pick = Gtk::make_managed<Gtk::MenuButton>();
    pick->add_css_class("preview-pick");
    pick->set_label(preview_item_.empty() ? (web_address_.get_text().empty() ? std::string("Pick something to preview") : std::string(web_address_.get_text())) : preview_item_.title);
    pick->set_hexpand(true);
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    list->set_margin(8);
    for (const bool project : {false, true}) {
        const std::vector<PreviewItem> items = preview_choices(project);
        auto* heading = Gtk::make_managed<Gtk::Label>(project ? "THE PROJECT" : "FROM THIS CONVERSATION");
        heading->add_css_class("preview-section");
        heading->set_xalign(0);
        list->append(*heading);
        if (items.empty()) {
            auto* none = dim_label(project ? "No pages or pictures" : "Nothing to show yet");
            none->set_xalign(0);
            list->append(*none);
        }
        for (const PreviewItem& item : items) {
            auto* button = Gtk::make_managed<Gtk::Button>();
            button->add_css_class("flat");
            button->add_css_class("preview-choice");
            // The name, then what it is in muted words at the right (board VisualsOpen).
            auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 16);
            auto* name = Gtk::make_managed<Gtk::Label>(item.title);
            name->set_xalign(0);
            name->set_hexpand(true);
            name->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
            name->set_width_chars(26);
            name->set_max_width_chars(40);
            auto* kind = Gtk::make_managed<Gtk::Label>(item.kind == "picture" ? "picture" : item.kind);
            kind->add_css_class("preview-kind");
            line->append(*name);
            line->append(*kind);
            button->set_child(*line);
            if (item == preview_item_) button->add_css_class("preview-choice-current");
            button->signal_clicked().connect([this, popover, item] {
                popover->popdown();
                Glib::signal_idle().connect_once([this, item] { show_in_preview(item); });
            });
            list->append(*button);
        }
    }
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    scroll->set_propagate_natural_height(true);
    scroll->set_max_content_height(420);
    scroll->set_child(*list);
    popover->set_child(*scroll);
    pick->set_popover(*popover);
    row->append(*pick);
    // An HTML page can show its source instead of the running page.
    const std::string page = preview_item_.kind == "page" ? preview_item_.source : std::string(web_address_.get_text());
    if (preview_item_.empty() || preview_item_.kind == "page") {
        if (visuals::file_badge(page) == "html") {
            auto* source = Gtk::make_managed<Gtk::ToggleButton>("Source");
            source->add_css_class("flat");
            source->set_active(preview_source_);
            source->signal_toggled().connect([this, source] {
                preview_source_ = source->get_active();
                Glib::signal_idle().connect_once([this] {
                    changes_shown_.clear();
                    refresh_changes();
                });
            });
            row->append(*source);
        }
    }
    return row;
}

}  // namespace mason::app
