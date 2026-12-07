// The side panel's tabs and the review panel (docs/design/thread-first.md §3): the files this session changed at the
// left, one file's diff at the right with Keep file, Undo file and "Undo this part" on each part, and comments on lines
// that Mason can be asked to fix.
#include "window.hpp"

namespace mason::app {

namespace {

Gtk::Label* words(const std::string& text, const char* css) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    if (css && *css) label->add_css_class(css);
    return label;
}

/// "+12" or "+3 −1" in the diff colours.
Gtk::Widget* figures(int added, int removed) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 4);
    box->add_css_class("file-figures");
    box->append(*words("+" + std::to_string(added), "figure-added"));
    if (removed > 0) box->append(*words("−" + std::to_string(removed), "figure-removed"));
    return box;
}

}  // namespace

void MainWindow::refresh_surface() {
    const Session* session = controller_.session();
    const std::vector<keep::File> files = controller_.changed_files();
    size_t undecided = 0;
    for (const keep::File& file : files) {
        if (file.state.empty()) undecided++;
    }
    std::string print = panel_ + "|" + (session ? session->id : "") + "|" + std::to_string(files.size()) + "|" + std::to_string(undecided) + (controller_.running ? "|run" : "|idle");
    if (print == surface_shown_) return;
    surface_shown_ = print;
    clear(surface_);
    // Moments and Plan come from the ⋯ menu; while one is shown its name stands before the tabs.
    if (panel_ == "moments" || panel_ == "plan") {
        auto* title = words(panel_ == "moments" ? "Moments" : "Plan", "surface-title");
        surface_.append(*title);
        if (panel_ == "moments" && controller_.running) {
            auto* live = words("Live", "live-pill");
            live->set_tooltip_text("Showing each step as it happens");
            surface_.append(*live);
        }
    }
    const auto tab = [this](const std::string& id, const std::string& label, const std::string& tip) {
        auto* button = Gtk::make_managed<Gtk::Button>(label);
        button->add_css_class("panel-tab");
        if (panel_ == id) button->add_css_class("panel-tab-selected");
        button->set_valign(Gtk::Align::CENTER);
        button->set_tooltip_text(tip);
        button->signal_clicked().connect([this, id] { Glib::signal_idle().connect_once([this, id] { open_panel(id); }); });
        surface_.append(*button);
    };
    tab("changes", files.empty() ? "Changes" : "Changes " + std::to_string(files.size()), "The files this session changed");
    tab("website", "Preview", "The project's pages: look at one, and pick an element to tell Mason about");
    tab("files", "Files", "The project's files, to read");
    auto* gap = Gtk::make_managed<Gtk::Box>();
    gap->set_hexpand(true);
    surface_.append(*gap);
    if (panel_ == "changes" && undecided > 0) {
        auto* undo = Gtk::make_managed<Gtk::Button>("Undo all");
        undo->add_css_class("header-button");
        undo->set_valign(Gtk::Align::CENTER);
        undo->set_tooltip_text("Put back every file not yet kept");
        undo->set_sensitive(!controller_.running);
        undo->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.undo_all(); }); });
        auto* keep_all = Gtk::make_managed<Gtk::Button>("Keep all");
        keep_all->add_css_class("suggested-action");
        keep_all->add_css_class("header-button");
        keep_all->set_valign(Gtk::Align::CENTER);
        keep_all->set_tooltip_text("Keep every file not yet undone");
        keep_all->set_sensitive(!controller_.running);
        keep_all->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.keep_all(); }); });
        surface_.append(*undo);
        surface_.append(*keep_all);
    }
    auto* close = Gtk::make_managed<Gtk::Button>();
    close->set_icon_name("window-close-symbolic");
    close->add_css_class("flat");
    close->add_css_class("header-icon");
    close->set_valign(Gtk::Align::CENTER);
    close->set_tooltip_text("Close the panel");
    gtk_accessible_update_property(GTK_ACCESSIBLE(close->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Close the panel", -1);
    close->signal_clicked().connect([this] { changes_toggle_.set_active(false); });
    surface_.append(*close);
}

void MainWindow::refresh_review() {
    const Session* session = controller_.session();
    const std::vector<keep::File> files = controller_.changed_files();
    if (!files.empty() && std::none_of(files.begin(), files.end(), [&](const keep::File& file) { return file.path == review_path_; })) review_path_ = files.front().path;
    if (files.empty()) review_path_.clear();
    std::string print = (session ? session->id : "") + "|" + review_path_ + "|" + comment_at_ + (controller_.running ? "|run|" : "|idle|");
    for (const keep::File& file : files) print += file.path + file.state + file.version + std::to_string(file.added) + "," + std::to_string(file.removed) + "|";
    if (session) {
        for (const ReviewComment& item : session->comments) print += item.id;
    }
    if (print == review_shown_) return;
    review_shown_ = print;
    while (Gtk::Widget* child = review_.get_first_child()) review_.remove(*child);
    if (files.empty()) {
        auto* empty = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
        empty->set_valign(Gtk::Align::CENTER);
        empty->set_vexpand(true);
        empty->set_halign(Gtk::Align::CENTER);
        auto* title = words("No changes yet", "review-empty-title");
        title->set_xalign(0.5);
        auto* lede = dim_label("Files this session changes appear here, to keep or undo.");
        lede->set_xalign(0.5);
        empty->append(*title);
        empty->append(*lede);
        review_.append(*empty);
        return;
    }
    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
    body->set_vexpand(true);

    // ---- the file list: 220 px, a mark for each file's state, the lines added, and the tally at its foot ----
    auto* list_column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    list_column->add_css_class("review-files");
    list_column->set_size_request(220, -1);
    list_column->set_hexpand(false);
    auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 1);
    list->set_margin(6);
    for (const keep::File& file : files) {
        auto* button = Gtk::make_managed<Gtk::Button>();
        button->add_css_class("flat");
        button->add_css_class("review-file-row");
        const bool chosen = file.path == review_path_;
        if (chosen) button->add_css_class("review-file-chosen");
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        if (file.state == "kept" || file.state == "undone") {
            line->append(*words(file.state == "kept" ? "✓" : "↺", file.state == "kept" ? "review-kept-mark" : "review-undone-mark"));
        } else {
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("file-dot");
            if (chosen && file.state.empty()) dot->add_css_class("file-dot-chosen");
            dot->set_valign(Gtk::Align::CENTER);
            line->append(*dot);
        }
        auto* name = Gtk::make_managed<Gtk::Label>();
        const std::string shown = fs::path(file.path).filename().string();
        if (file.state == "undone") name->set_markup("<s>" + escape(shown) + "</s>");
        else name->set_text(shown);
        name->set_xalign(0);
        name->set_hexpand(true);
        name->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
        if (file.state == "undone") name->add_css_class("dim-label");
        line->append(*name);
        if (!file.state.empty()) line->append(*words(file.state, "review-state"));
        else if (!file.opaque) line->append(*figures(file.added, 0));
        button->set_child(*line);
        const std::string state = file.state.empty() ? "to review" : file.state;
        button->set_tooltip_text(file.path + " · " + state);
        gtk_accessible_update_property(GTK_ACCESSIBLE(button->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (file.path + ", " + state).c_str(), -1);
        const std::string path = file.path;
        button->signal_clicked().connect([this, path] {
            review_path_ = path;
            comment_at_.clear();
            Glib::signal_idle().connect_once([this] { refresh_review(); });
        });
        list->append(*button);
    }
    auto* list_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    list_scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    list_scroll->set_vexpand(true);
    list_scroll->set_child(*list);
    list_column->append(*list_scroll);
    auto* tally = words(keep::tally(files), "review-tally");
    tally->set_wrap(true);
    list_column->append(*tally);
    body->append(*list_column);

    // ---- the file: its name, what happened to it, Undo file, Keep file and Open ↗, then its parts ----
    const keep::File& file = *std::find_if(files.begin(), files.end(), [&](const keep::File& item) { return item.path == review_path_; });
    auto* view = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    view->set_hexpand(true);
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    header->add_css_class("review-file-header");
    // One line, as drawn: the name, then what happened to it in muted words.
    auto* naming = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    naming->set_hexpand(true);
    auto* title = words(file.path, "review-file-name");
    title->set_ellipsize(Pango::EllipsizeMode::START);
    naming->append(*title);
    std::string kind = file.deleted ? "deleted" : file.created ? "new file" : "changed";
    if (file.by_command) kind += " by a command";
    if (file.state == "kept") kind += " · kept";
    else if (file.state == "undone") kind += " · undone";
    naming->append(*words(kind, "review-file-kind"));
    header->append(*naming);
    const std::string path = file.path;
    auto* undo = Gtk::make_managed<Gtk::Button>("Undo file");
    undo->add_css_class("header-button");
    undo->add_css_class("file-button");
    undo->set_valign(Gtk::Align::CENTER);
    undo->set_sensitive(file.state != "undone" && !controller_.running);
    undo->set_tooltip_text("Put this file back as it was before Mason changed it");
    undo->signal_clicked().connect([this, path] { Glib::signal_idle().connect_once([this, path] { controller_.undo_file(path); }); });
    auto* keep_button = Gtk::make_managed<Gtk::Button>("Keep file");
    keep_button->add_css_class("header-button");
    keep_button->add_css_class("file-button");
    keep_button->set_valign(Gtk::Align::CENTER);
    keep_button->set_sensitive(file.state.empty() && !controller_.running);
    keep_button->set_tooltip_text("Keep this file (Ctrl+Enter)");
    keep_button->signal_clicked().connect([this, path] {
        Glib::signal_idle().connect_once([this, path] {
            controller_.keep_file(path);
            review_step(1);
        });
    });
    auto* open = Gtk::make_managed<Gtk::Button>("Open ↗");
    open->add_css_class("header-button");
    open->add_css_class("file-button");
    open->add_css_class("flat");
    open->set_valign(Gtk::Align::CENTER);
    open->set_sensitive(!file.deleted);
    open->set_tooltip_text("Read the whole file in Files");
    open->signal_clicked().connect([this, path] { Glib::signal_idle().connect_once([this, path] { show_file(path, 1); }); });
    header->append(*undo);
    header->append(*keep_button);
    header->append(*open);
    view->append(*header);

    auto* diff = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
    diff->set_margin(12);
    if (file.opaque) {
        diff->append(*dim_label("A binary or large file, so there are no lines to show. Undo file puts it back."));
    } else {
        const std::string after = file.after.value_or("");
        const std::vector<DiffLine> rows = diff_lines(file.before, after);
        const std::vector<keep::Hunk> parts = keep::hunks(file.before, after);
        size_t shown_to = 0;
        for (size_t h = 0; h < parts.size(); h++) {
            const keep::Hunk& part = parts[h];
            auto* hunk = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
            hunk->add_css_class("hunk");
            auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            top->add_css_class("hunk-header");
            auto* what = words(part.title, "hunk-title");
            what->set_hexpand(true);
            what->set_ellipsize(Pango::EllipsizeMode::END);
            top->append(*what);
            auto* undo_part = Gtk::make_managed<Gtk::Button>("Undo this part");
            undo_part->add_css_class("flat");
            undo_part->add_css_class("result-link");
            undo_part->set_sensitive(file.state != "undone" && !controller_.running);
            undo_part->set_tooltip_text("Put back only these lines");
            undo_part->signal_clicked().connect([this, path, h] { Glib::signal_idle().connect_once([this, path, h] { controller_.undo_part(path, h); }); });
            top->append(*undo_part);
            hunk->append(*top);
            // One line of context either side, without repeating a line the part before showed.
            const size_t from = std::max(part.first > 0 ? part.first - 1 : 0, shown_to);
            const size_t to = std::min(rows.size() - 1, part.last + 1);
            shown_to = to + 1;
            for (size_t i = from; i <= to && i < rows.size(); i++) {
                const DiffLine& row = rows[i];
                auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
                line->add_css_class("diff-row");
                if (row.kind == '+') line->add_css_class("diff-added");
                else if (row.kind == '-') line->add_css_class("diff-removed");
                // The line number: click it to comment on the line.
                auto* number = Gtk::make_managed<Gtk::Button>(std::to_string(row.number));
                number->add_css_class("flat");
                number->add_css_class("line-number");
                const std::string at = path + "|" + std::string(1, row.kind) + "|" + std::to_string(row.number);
                number->set_tooltip_text("Comment on this line");
                gtk_accessible_update_property(GTK_ACCESSIBLE(number->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Comment on line " + std::to_string(row.number)).c_str(), -1);
                number->signal_clicked().connect([this, at] {
                    comment_at_ = comment_at_ == at ? "" : at;
                    Glib::signal_idle().connect_once([this] { refresh_review(); });
                });
                line->append(*number);
                auto* mark = words(std::string(1, row.kind == ' ' ? ' ' : row.kind), "diff-mark");
                line->append(*mark);
                auto* text = words(replace_all(row.text, "\t", "    "), "diff-text");
                text->set_selectable(true);
                text->set_hexpand(true);
                line->append(*text);
                hunk->append(*line);
                // Comments already on this line, waiting to go with the next message.
                if (session) {
                    for (const ReviewComment& item : session->comments) {
                        if (item.path != path || item.line != row.number || item.original != (row.kind == '-')) continue;
                        auto* note = words(item.note, "line-comment");
                        note->set_wrap(true);
                        hunk->append(*note);
                    }
                }
                if (comment_at_ == at) {
                    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
                    box->add_css_class("comment-box");
                    auto* entry = Gtk::make_managed<Gtk::Entry>();
                    entry->set_placeholder_text("What should change here?");
                    gtk_accessible_update_property(GTK_ACCESSIBLE(entry->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Comment", -1);
                    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
                    buttons->set_halign(Gtk::Align::END);
                    auto* discard = Gtk::make_managed<Gtk::Button>("Delete");
                    discard->add_css_class("header-button");
                    discard->signal_clicked().connect([this] {
                        comment_at_.clear();
                        Glib::signal_idle().connect_once([this] { refresh_review(); });
                    });
                    auto* fix = Gtk::make_managed<Gtk::Button>("Ask Mason to fix");
                    fix->add_css_class("header-button");
                    fix->add_css_class("suggested-action");
                    const DiffLine copy = row;
                    const auto ask = [this, entry, path, copy] {
                        const std::string note = trim(entry->get_text());
                        if (note.empty()) return;
                        comment_at_.clear();
                        Glib::signal_idle().connect_once([this, path, copy, note] { ask_to_fix(path, copy, note); });
                    };
                    entry->signal_activate().connect(ask);
                    fix->signal_clicked().connect(ask);
                    auto* when = words("Sent with your next message — or now:", "review-file-kind");
                    when->set_hexpand(true);
                    buttons->set_halign(Gtk::Align::FILL);
                    buttons->append(*when);
                    buttons->append(*discard);
                    buttons->append(*fix);
                    box->append(*entry);
                    box->append(*buttons);
                    hunk->append(*box);
                    Glib::signal_idle().connect_once([entry] { entry->grab_focus(); });
                }
            }
            diff->append(*hunk);
        }
        if (parts.empty()) diff->append(*dim_label(file.state == "undone" ? "This file is back as it was." : "No lines changed."));
    }
    auto* diff_scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    diff_scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::AUTOMATIC);
    diff_scroll->set_vexpand(true);
    diff_scroll->set_child(*diff);
    view->append(*diff_scroll);
    body->append(*view);
    review_.append(*body);

    auto* hint = words("Click a line number to comment · J / K next file · Ctrl+Enter keep file", "review-hint");
    review_.append(*hint);
}

void MainWindow::review_step(int step) {
    const std::vector<keep::File> files = controller_.changed_files();
    if (files.empty()) return;
    size_t at = 0;
    for (size_t i = 0; i < files.size(); i++) {
        if (files[i].path == review_path_) at = i;
    }
    const long next = static_cast<long>(at) + step;
    if (next < 0 || next >= static_cast<long>(files.size())) return;
    review_path_ = files[static_cast<size_t>(next)].path;
    comment_at_.clear();
    refresh_review();
}

void MainWindow::ask_to_fix(const std::string& path, const DiffLine& row, const std::string& note) {
    if (!controller_.add_comment(path, row, note)) return;
    // The comment goes now when Mason is free; otherwise it waits, attached, for the next message.
    if (!controller_.running) controller_.send("");
    else adw_toast_overlay_add_toast(toasts_, adw_toast_new("Your comment goes with your next message."));
}

}  // namespace mason::app
