// Files in the side panel and the @ picker in the request box (Files access, option C): the header's Files button,
// Ctrl+Shift+E and Ctrl+P, the filter box over the tree with A/M marks, and @path in a request. The rules for matching,
// the tree and the marks are file_mentions, the same on every platform.
#include "window.hpp"

#include <cctype>

namespace mason::app {

namespace {

std::string folder_of(const std::string& path) {
    const size_t slash = path.rfind('/');
    return slash == std::string::npos ? "" : path.substr(0, slash);
}

std::string name_of(const std::string& path) {
    const size_t slash = path.rfind('/');
    return slash == std::string::npos ? path : path.substr(slash + 1);
}

/// One row: an icon, the name, the folder it is in (for a match) and the mark in the warning colour.
Gtk::Widget* file_row(const std::string& icon, const std::string& name, const std::string& where, const std::string& mark, int depth, bool folder) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    box->set_margin_start(2 + depth * 16);
    auto* image = Gtk::make_managed<Gtk::Image>();
    image->set_from_icon_name(icon);
    image->set_pixel_size(14);
    if (folder) image->add_css_class("file-folder");
    box->append(*image);
    auto* label = Gtk::make_managed<Gtk::Label>(name);
    label->set_xalign(0);
    label->set_ellipsize(Pango::EllipsizeMode::END);
    label->add_css_class(folder ? "file-folder" : "file-name");
    box->append(*label);
    auto* folder_label = Gtk::make_managed<Gtk::Label>(where);
    folder_label->set_xalign(0);
    folder_label->set_hexpand(true);
    folder_label->set_ellipsize(Pango::EllipsizeMode::START);
    folder_label->add_css_class("file-where");
    folder_label->set_visible(!where.empty());
    if (where.empty()) label->set_hexpand(true);
    box->append(*folder_label);
    if (!mark.empty()) {
        auto* marked = Gtk::make_managed<Gtk::Label>(mark);
        marked->add_css_class("file-mark");
        marked->set_tooltip_text(mark == "A" ? "Added in this session" : "Modified in this session");
        box->append(*marked);
    }
    return box;
}

}  // namespace

void MainWindow::toggle_files() {
    if (!controller_.session()) return;
    if (changes_toggle_.get_active() && panel_ == "files") {
        changes_toggle_.set_active(false);
        return;
    }
    open_panel("files");
}

void MainWindow::focus_files_filter() {
    if (!controller_.session()) return;
    if (!changes_toggle_.get_active() || panel_ != "files") open_panel("files");
    Glib::signal_idle().connect_once([this] {
        files_filter_.grab_focus();
        files_filter_.select_region(0, -1);
    });
}

void MainWindow::fill_file_rows(bool force) {
    const Session* session = controller_.session();
    if (!session) return;
    const std::vector<std::string>& files = controller_.project_files();
    const file_mentions::Marks marks = controller_.file_marks();
    const std::string query = trim(files_filter_.get_text());
    std::string print = session->id + "|" + query + "|" + std::to_string(files.size()) + "|" + std::to_string(std::hash<std::string>{}(join(files, "\n"))) + "|";
    for (const auto& [path, mark] : marks) print += path + mark + ",";
    for (const std::string& folder : files_opened_) print += "+" + folder;
    for (const std::string& folder : files_closed_) print += "-" + folder;
    if (!force && print == files_rows_shown_) return;
    files_rows_shown_ = print;
    clear(files_rows_);
    if (files.empty()) {
        files_rows_.append(*dim_label("This project has no files yet."));
        return;
    }
    auto* list = Gtk::make_managed<Gtk::ListBox>();
    list->set_selection_mode(Gtk::SelectionMode::NONE);
    list->set_activate_on_single_click(true);
    list->add_css_class("navigation-sidebar");
    list->add_css_class("file-tree");
    gtk_accessible_update_property(GTK_ACCESSIBLE(list->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "The project's files", -1);
    // What each row does: a folder opens or closes, a file opens in the viewer.
    struct Target { bool folder; std::string path; bool open; };
    auto targets = std::make_shared<std::vector<Target>>();
    if (!query.empty()) {
        const std::vector<std::string> found = file_mentions::suggest(query, files, 200);
        if (found.empty()) {
            files_rows_.append(*dim_label("No file matches " + query + "."));
            return;
        }
        for (const std::string& path : found) {
            const auto mark = marks.find(path);
            list->append(*file_row("text-x-generic-symbolic", name_of(path), folder_of(path), mark == marks.end() ? "" : mark->second, 0, false));
            targets->push_back({false, path, false});
        }
    } else {
        // Folders that hold a changed file start open, so the marks show without looking for them.
        std::set<std::string> changed_folders;
        for (const auto& [path, mark] : marks) {
            for (std::string folder = folder_of(path); !folder.empty(); folder = folder_of(folder)) changed_folders.insert(folder);
        }
        std::vector<std::string> above;  // the folder names down to the current row
        int hidden_below = -1;           // rows deeper than this are inside a closed folder
        for (const file_mentions::TreeRow& row : file_mentions::tree(files, marks)) {
            if (hidden_below >= 0 && row.depth > hidden_below) continue;
            hidden_below = -1;
            above.resize(static_cast<size_t>(row.depth));
            const std::string name = row.folder ? row.name.substr(0, row.name.size() - 1) : row.name;
            const std::string path = above.empty() ? name : join(above, "/") + "/" + name;
            if (row.folder) {
                above.push_back(name);
                const bool open = files_opened_.count(path) || (!files_closed_.count(path) && changed_folders.count(path));
                if (!open) hidden_below = row.depth;
                list->append(*file_row(open ? "folder-open-symbolic" : "folder-symbolic", name, "", "", row.depth, true));
                targets->push_back({true, path, open});
            } else {
                list->append(*file_row("text-x-generic-symbolic", name, "", row.mark, row.depth, false));
                targets->push_back({false, path, false});
            }
        }
    }
    list->signal_row_activated().connect([this, targets](Gtk::ListBoxRow* row) {
        const int index = row->get_index();
        if (index < 0 || static_cast<size_t>(index) >= targets->size()) return;
        const Target target = (*targets)[static_cast<size_t>(index)];
        if (target.folder) {
            if (target.open) {
                files_opened_.erase(target.path);
                files_closed_.insert(target.path);
            } else {
                files_closed_.erase(target.path);
                files_opened_.insert(target.path);
            }
            Glib::signal_idle().connect_once([this] { fill_file_rows(true); });
            return;
        }
        file_open_ = target.path;
        file_line_ = 1;
        file_preview_ = false;
        file_finding_ = false;
        // Rebuilding the panel removes this list, so it happens after the click is over.
        Glib::signal_idle().connect_once([this] { refresh_changes(); });
    });
    files_rows_.append(*list);
    if (files.size() >= 2000) files_rows_.append(*dim_label("The first 2,000 files are listed. Type in the filter to find others."));
}

void MainWindow::build_mention_picker() {
    // The Files filter box, kept across rebuilds of the panel so typing in it is never interrupted.
    files_filter_.set_placeholder_text(file_mentions::kFilterHint);
    files_filter_.set_margin_bottom(4);
    gtk_accessible_update_property(GTK_ACCESSIBLE(files_filter_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Filter files", -1);
    files_filter_.signal_search_changed().connect([this] {
        if (!file_open_.empty()) {
            // Typing over a file being read goes back to the list, with the focus still in the box.
            file_open_.clear();
            refresh_changes();
            files_filter_.grab_focus_without_selecting();
            files_filter_.set_position(-1);
            return;
        }
        fill_file_rows(true);
    });
    // Enter opens the best match.
    files_filter_.signal_activate().connect([this] {
        const std::string query = trim(files_filter_.get_text());
        if (query.empty()) return;
        const std::vector<std::string> found = file_mentions::suggest(query, controller_.project_files(), 1);
        if (!found.empty()) Glib::signal_idle().connect_once([this, path = found.front()] { show_file(path, 1); });
    });

    // The @ picker: a list of up to eight files over the request box, which keeps the focus while it shows.
    mention_popover_.set_parent(draft_);
    mention_popover_.set_autohide(false);
    mention_popover_.set_has_arrow(false);
    mention_popover_.set_position(Gtk::PositionType::TOP);
    mention_popover_.set_can_focus(false);
    mention_popover_.add_css_class("mention-popover");
    mention_list_.set_selection_mode(Gtk::SelectionMode::SINGLE);
    mention_list_.set_activate_on_single_click(true);
    mention_list_.set_can_focus(false);
    mention_list_.add_css_class("mention-picker");
    mention_list_.add_css_class("navigation-sidebar");
    gtk_accessible_update_property(GTK_ACCESSIBLE(mention_list_.gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Files to mention", -1);
    mention_list_.set_size_request(320, -1);
    mention_popover_.set_child(mention_list_);
    mention_list_.signal_row_activated().connect([this](Gtk::ListBoxRow* row) {
        const int index = row->get_index();
        Glib::signal_idle().connect_once([this, index] { mention_pick(index); });
    });
    draft_.get_buffer()->property_cursor_position().signal_changed().connect([this] { refresh_mention(); });
    // Leaving the request box closes the list, unless the focus came back (a click on a row picks and returns it).
    auto focus = Gtk::EventControllerFocus::create();
    focus->signal_leave().connect([this] {
        Glib::signal_timeout().connect_once([this] {
            if (!draft_.has_focus() && mention_popover_.get_visible()) mention_popover_.popdown();
        }, 250);
    });
    draft_.add_controller(focus);
}

void MainWindow::refresh_mention() {
    if (mention_inserting_) return;
    const Session* session = controller_.session();
    const auto buffer = draft_.get_buffer();
    std::optional<std::string> typed;
    Gtk::TextBuffer::iterator cursor = buffer->get_iter_at_mark(buffer->get_insert());
    if (session && draft_.has_focus()) {
        const std::string text = buffer->get_text(true);
        const std::string before = buffer->get_text(buffer->begin(), cursor, true);
        typed = file_mentions::typing(text, before.size());
    }
    std::vector<std::string> found;
    if (typed) found = file_mentions::suggest(*typed, controller_.project_files(), 8);
    if (found.empty()) {
        mention_items_.clear();
        if (mention_popover_.get_visible()) mention_popover_.popdown();
        return;
    }
    if (found != mention_items_) {
        mention_items_ = found;
        mention_index_ = 0;
        while (Gtk::Widget* child = mention_list_.get_first_child()) mention_list_.remove(*child);
        const file_mentions::Marks marks = controller_.file_marks();
        for (const std::string& path : found) {
            const auto mark = marks.find(path);
            auto* row = Gtk::make_managed<Gtk::ListBoxRow>();
            row->set_can_focus(false);
            row->set_child(*file_row("text-x-generic-symbolic", name_of(path), folder_of(path), mark == marks.end() ? "" : mark->second, 0, false));
            mention_list_.append(*row);
        }
    }
    mention_index_ = std::clamp(mention_index_, 0, static_cast<int>(mention_items_.size()) - 1);
    if (Gtk::ListBoxRow* row = mention_list_.get_row_at_index(mention_index_)) mention_list_.select_row(*row);
    // The list points at the caret.
    Gdk::Rectangle at;
    draft_.get_iter_location(cursor, at);
    int x = 0, y = 0;
    draft_.buffer_to_window_coords(Gtk::TextWindowType::WIDGET, at.get_x(), at.get_y(), x, y);
    mention_popover_.set_pointing_to(Gdk::Rectangle(x, y, 1, std::max(1, at.get_height())));
    if (!mention_popover_.get_visible()) mention_popover_.popup();
}

void MainWindow::mention_pick(int index) {
    if (index < 0 || static_cast<size_t>(index) >= mention_items_.size()) return;
    const std::string path = mention_items_[static_cast<size_t>(index)];
    const auto buffer = draft_.get_buffer();
    const std::string text = buffer->get_text(true);
    const std::string before = buffer->get_text(buffer->begin(), buffer->get_iter_at_mark(buffer->get_insert()), true);
    const auto [result, caret] = file_mentions::insert(text, before.size(), path);
    mention_inserting_ = true;
    buffer->set_text(result);
    buffer->place_cursor(buffer->get_iter_at_offset(static_cast<int>(g_utf8_strlen(result.c_str(), static_cast<gssize>(caret)))));
    mention_inserting_ = false;
    mention_items_.clear();
    mention_popover_.popdown();
    draft_.grab_focus();
}

bool MainWindow::mention_key(guint key) {
    if (!mention_popover_.get_visible() || mention_items_.empty()) return false;
    const int count = static_cast<int>(mention_items_.size());
    if (key == GDK_KEY_Up || key == GDK_KEY_KP_Up || key == GDK_KEY_Down || key == GDK_KEY_KP_Down) {
        const int step = key == GDK_KEY_Up || key == GDK_KEY_KP_Up ? -1 : 1;
        mention_index_ = (mention_index_ + step + count) % count;
        if (Gtk::ListBoxRow* row = mention_list_.get_row_at_index(mention_index_)) mention_list_.select_row(*row);
        return true;
    }
    if (key == GDK_KEY_Return || key == GDK_KEY_KP_Enter || key == GDK_KEY_Tab) {
        mention_pick(mention_index_);
        return true;
    }
    if (key == GDK_KEY_Escape) {
        mention_items_.clear();
        mention_popover_.popdown();
        return true;
    }
    return false;
}

void MainWindow::refresh_references() {
    const Session* session = controller_.session();
    std::string print = session ? session->id + "|" : "";
    if (session) {
        for (const std::string& path : session->references) print += path + "|";
    }
    if (print == references_shown_) return;
    references_shown_ = print;
    clear(references_);
    if (!session) {
        references_.set_visible(false);
        return;
    }
    for (const std::string& path : session->references) {
        auto* chip = Gtk::make_managed<Gtk::Button>("@" + name_of(path) + " ×");
        chip->add_css_class("reference-chip");
        chip->set_valign(Gtk::Align::CENTER);
        chip->set_tooltip_text(path + " goes with every request. Click to remove it.");
        gtk_accessible_update_property(GTK_ACCESSIBLE(chip->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Remove the reference to " + path).c_str(), -1);
        chip->signal_clicked().connect([this, path] { Glib::signal_idle().connect_once([this, path] { controller_.remove_reference(path); }); });
        references_.append(*chip);
    }
    references_.set_visible(!session->references.empty());
}

}  // namespace mason::app
