// The checks card, built to docs/design/run-screen.md §1: a state tile, headline and pills, then one plain sentence per
// check grouped under the part of the request it belongs to. The words come from check_words, as on Windows and macOS.
#include "window.hpp"

#include <cmath>

namespace mason::app {

namespace {

namespace words = check_words;

/// The marks are drawn rather than taken from the icon theme, so they look the same everywhere. Their colour is the
/// widget's CSS colour, so light and dark both follow the theme.
enum class Glyph { CheckCircle, CrossCircle, DashedCircle, Clock, Eye, Photo, Branch };

class MarkView : public Gtk::DrawingArea {
public:
    MarkView(Glyph glyph, int size) : glyph_(glyph) {
        set_content_width(size);
        set_content_height(size);
        set_valign(Gtk::Align::START);
        set_halign(Gtk::Align::CENTER);
        set_draw_func(sigc::mem_fun(*this, &MarkView::draw));
    }

private:
    void draw(const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
        const Gdk::RGBA ink = get_color();
        cr->set_source_rgba(ink.get_red(), ink.get_green(), ink.get_blue(), ink.get_alpha());
        const double s = std::min(width, height), x0 = (width - s) / 2, y0 = (height - s) / 2;
        cr->translate(x0, y0);
        cr->scale(s / 16.0, s / 16.0);
        cr->set_line_width(1.5);
        cr->set_line_cap(Cairo::Context::LineCap::ROUND);
        cr->set_line_join(Cairo::Context::LineJoin::ROUND);
        const auto circle = [&] {
            cr->arc(8, 8, 6.75, 0, 2 * M_PI);
            cr->stroke();
        };
        switch (glyph_) {
        case Glyph::CheckCircle:
            circle();
            cr->move_to(5.2, 8.2);
            cr->line_to(7.2, 10.2);
            cr->line_to(10.9, 6.2);
            cr->stroke();
            break;
        case Glyph::CrossCircle:
            circle();
            cr->move_to(5.8, 5.8);
            cr->line_to(10.2, 10.2);
            cr->move_to(10.2, 5.8);
            cr->line_to(5.8, 10.2);
            cr->stroke();
            break;
        case Glyph::DashedCircle: {
            std::vector<double> dash = {2.2, 2.0};
            cr->set_dash(dash, 0);
            circle();
            break;
        }
        case Glyph::Clock:
            circle();
            cr->move_to(8, 4.6);
            cr->line_to(8, 8);
            cr->line_to(10.4, 9.4);
            cr->stroke();
            break;
        case Glyph::Eye:
            // An eye with a check beneath: works, but take a look.
            cr->move_to(1.5, 7);
            cr->curve_to(4, 2.5, 12, 2.5, 14.5, 7);
            cr->curve_to(12, 11.5, 4, 11.5, 1.5, 7);
            cr->close_path();
            cr->stroke();
            cr->arc(8, 7, 1.9, 0, 2 * M_PI);
            cr->fill();
            cr->move_to(5.6, 13.4);
            cr->line_to(7.2, 14.8);
            cr->line_to(10.4, 12);
            cr->stroke();
            break;
        case Glyph::Photo:
            // A picture with a check: a model looked at the page.
            cr->move_to(3.5, 2);
            cr->line_to(12.5, 2);
            cr->arc(12.5, 3.5, 1.5, -M_PI / 2, 0);
            cr->line_to(14, 12.5);
            cr->arc(12.5, 12.5, 1.5, 0, M_PI / 2);
            cr->line_to(3.5, 14);
            cr->arc(3.5, 12.5, 1.5, M_PI / 2, M_PI);
            cr->line_to(2, 3.5);
            cr->arc(3.5, 3.5, 1.5, M_PI, 3 * M_PI / 2);
            cr->close_path();
            cr->stroke();
            cr->move_to(5, 8.3);
            cr->line_to(7, 10.3);
            cr->line_to(11, 6);
            cr->stroke();
            break;
        case Glyph::Branch:
            // A branch: two commits on a line and one that leaves it.
            cr->arc(4.5, 3.5, 1.7, 0, 2 * M_PI);
            cr->stroke();
            cr->arc(4.5, 12.5, 1.7, 0, 2 * M_PI);
            cr->stroke();
            cr->arc(11.5, 4.5, 1.7, 0, 2 * M_PI);
            cr->stroke();
            cr->move_to(4.5, 5.2);
            cr->line_to(4.5, 10.8);
            cr->move_to(11.5, 6.2);
            cr->curve_to(11.5, 9, 4.5, 8, 4.5, 10.8);
            cr->stroke();
            break;
        }
    }
    Glyph glyph_;
};

/// Check words with `code` in them, as Windows and macOS show them: the code in the monospace font, without the
/// backticks. An unmatched backtick stays as typed.
void set_inline_code(Gtk::Label& item, const std::string& text) {
    std::vector<std::string> parts{""};
    for (char c : text) {
        if (c == '`') parts.emplace_back();
        else parts.back() += c;
    }
    if (parts.size() % 2 == 0) { item.set_text(text); return; }
    std::string markup;
    for (size_t i = 0; i < parts.size(); ++i) {
        if (parts[i].empty()) continue;
        const std::string escaped = Glib::Markup::escape_text(parts[i]);
        markup += i % 2 == 1 ? "<tt>" + escaped + "</tt>" : escaped;
    }
    item.set_markup(markup);
}

Gtk::Label* label(const std::string& text, const char* css, bool wrap = true) {
    auto* item = Gtk::make_managed<Gtk::Label>(text);
    item->set_xalign(0);
    if (css && *css) item->add_css_class(css);
    if (wrap) {
        item->set_wrap(true);
        item->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
    }
    return item;
}

/// Seconds since the epoch from "2026-12-06T10:00:00Z", or -1.
long long seconds_of(const std::string& iso) {
    std::tm parts{};
    if (iso.size() < 19 || !strptime(iso.c_str(), "%Y-%m-%dT%H:%M:%S", &parts)) return -1;
    return static_cast<long long>(timegm(&parts));
}

/// "1m 12s", "45s", "1h 3m".
std::string duration_words(long long seconds) {
    if (seconds < 0) return "";
    if (seconds < 60) return std::to_string(seconds) + "s";
    if (seconds < 3600) return std::to_string(seconds / 60) + "m " + std::to_string(seconds % 60) + "s";
    return std::to_string(seconds / 3600) + "h " + std::to_string(seconds / 60 % 60) + "m";
}

std::string plural(int n, const char* one, const char* many) { return std::to_string(n) + " " + (n == 1 ? one : many); }

/// What a request did, folded into one line: "created 6 files · ran 1 command · checked in a browser".
std::string worked_parts(const Turn& turn, const std::vector<Activity>& activities) {
    int created = 0, changed = 0, commands = 0, reads = 0;
    bool browser = false;
    for (const FileChange& change : turn.changes) (change.created() ? created : changed)++;
    for (const Activity& activity : activities) {
        if (activity.state != "completed" && activity.state != "failed") continue;
        const std::string& tool = activity.tool;
        if (tool == "run_shell" || tool == "run_command" || tool == "run_workflow" || tool == "start_job" || tool == "start_terminal") commands++;
        else if (tool == "check_page" || tool == "open_preview" || tool == "visual_check" || tool == "verify_acceptance") browser = true;
        else if (tool == "read_file" || tool == "read_lines" || tool == "open_file") reads++;
    }
    std::vector<std::string> parts;
    if (created > 0) parts.push_back("created " + plural(created, "file", "files"));
    if (changed > 0) parts.push_back("changed " + plural(changed, "file", "files"));
    if (commands > 0) parts.push_back("ran " + plural(commands, "command", "commands"));
    if (browser) parts.push_back("checked in a browser");
    if (parts.empty() && reads > 0) parts.push_back("read " + plural(reads, "file", "files"));
    if (parts.empty() && !activities.empty()) parts.push_back(plural(static_cast<int>(activities.size()), "step", "steps"));
    return join(parts, " · ");
}

/// A 16 px status dot: a tinted circle with a tick or a cross, or an empty ring for something to try.
Gtk::Widget* status_dot(words::Mark mark) {
    const bool good = mark == words::Mark::Passed || mark == words::Mark::Looked;
    const bool bad = mark == words::Mark::Failed;
    auto* dot = Gtk::make_managed<Gtk::Label>(good ? "✓" : bad ? "✕" : "");
    dot->add_css_class("result-dot");
    dot->add_css_class(good ? "dot-good" : bad ? "dot-bad" : mark == words::Mark::ToTry ? "dot-try" : "dot-idle");
    dot->set_size_request(16, 16);
    dot->set_valign(Gtk::Align::CENTER);
    dot->set_halign(Gtk::Align::CENTER);
    return dot;
}

const char* pose_name(const std::string& pose) {
    if (pose == "needs-attention") return pose::attention;
    if (pose == "running-checks") return pose::checks;
    if (pose == "connected") return pose::connected;
    if (pose == "restored") return pose::restored;
    return pose::review;
}

}  // namespace

Gtk::Widget* branch_icon(int size) { return Gtk::make_managed<MarkView>(Glyph::Branch, size); }

// ---- the thread: the folded "Worked …" line, the result card and the things for you to try ----

Gtk::Widget* MainWindow::worked_line(const Turn& turn, const std::vector<Activity>& activities, bool live) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    auto* button = Gtk::make_managed<Gtk::Button>();
    button->add_css_class("worked-line");
    button->set_halign(Gtk::Align::START);
    auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    const bool open = worked_open_.count(turn.id) > 0;
    // Only a finished turn has this line; while a run is live its items are open and the activity line is under them.
    (void)live;
    auto* chevron = Gtk::make_managed<Gtk::Image>();
    chevron->set_from_icon_name(open ? "pan-down-symbolic" : "pan-end-symbolic");
    chevron->set_pixel_size(12);
    inside->append(*chevron);
    const long long start = seconds_of(turn.started), end = seconds_of(turn.finished);
    const std::string took = start >= 0 && end >= start ? duration_words(end - start) : "";
    const std::string parts = worked_parts(turn, activities);
    const std::string words = "Worked" + (took.empty() ? "" : " " + took) + (parts.empty() ? "" : " · " + parts);
    auto* text = Gtk::make_managed<Gtk::Label>(words);
    text->set_ellipsize(Pango::EllipsizeMode::END);
    text->set_xalign(0);
    inside->append(*text);
    button->set_child(*inside);
    gtk_accessible_update_property(GTK_ACCESSIBLE(button->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (words + (open ? ", shown" : ", folded")).c_str(), -1);
    button->set_tooltip_text(open ? "Fold the steps" : "Show each step");
    const std::string id = turn.id;
    button->signal_clicked().connect([this, id] {
        if (!worked_open_.erase(id)) worked_open_.insert(id);
        Glib::signal_idle().connect_once([this] { refresh_transcript(); });
    });
    box->append(*button);
    if (open && !activities.empty()) {
        // Opened, the line heads a card of one row per step, each opening in place (board S1).
        box->set_spacing(0);
        box->add_css_class("worked-card");
        button->add_css_class("worked-card-header");
        button->set_halign(Gtk::Align::FILL);
        box->append(*steps_view(turn, activities));
    }
    return box;
}

Gtk::Widget* MainWindow::result_card(const Turn& turn, const std::vector<Activity>& activities) {
    const Session* session = controller_.session();
    if (!session) return nullptr;
    const std::vector<keep::File> changed = controller_.changed_files(turn.id);
    words::RunFacts facts;
    for (const keep::File& file : changed) {
        facts.files++;
        facts.added += file.added;
        facts.removed += file.removed;
        if (file.state == "kept") facts.kept++;
        else if (file.state == "undone") facts.undone++;
        else facts.undecided++;
        if (facts.page.empty() && !file.deleted && visuals::opens_in_preview(file.path)) facts.page = file.path;
    }
    facts.mode = keep::key(controller_.changes_mode());
    facts.ask_only = session->ask_only || session->permission == Permission::ReadOnly;
    // Only when Mason has something for you to look at (docs/design/asks.md §3): no files changed, no card.
    const std::optional<words::Result> made = words::result(turn, activities, facts);
    if (!made) return nullptr;
    const words::Result& result = *made;

    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    card->add_css_class("result-card");
    // Header: the 28 px pose, the headline, and "N files changed +A −D".
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    header->add_css_class("result-header");
    header->append(*pose_picture(pose_name(result.pose), 28, result.headline));
    auto* titles = Gtk::make_managed<Gtk::FlowBox>();
    titles->set_selection_mode(Gtk::SelectionMode::NONE);
    titles->set_homogeneous(false);
    titles->set_min_children_per_line(1);
    titles->set_max_children_per_line(2);
    titles->set_column_spacing(10);
    titles->set_row_spacing(0);
    titles->set_halign(Gtk::Align::START);
    titles->set_valign(Gtk::Align::CENTER);
    titles->set_can_focus(false);
    titles->add_css_class("result-titles");
    titles->append(*label(result.headline, "result-headline", false));
    if (!result.count.empty()) titles->append(*label(result.count, "result-count", false));
    if (!result.files.empty()) {
        // The counts in the diff colours of the theme.
        auto* files = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 4);
        files->add_css_class("result-files");
        files->append(*label(plural(facts.files, "file changed", "files changed"), "", false));
        files->append(*label("+" + std::to_string(facts.added), "figure-added", false));
        files->append(*label("−" + std::to_string(facts.removed), "figure-removed", false));
        titles->append(*files);
    }
    header->append(*titles);
    card->append(*header);
    // The first 3 changed files: the path and what it added; the rest as one line that opens Changes.
    if (!changed.empty() && !turn.undone) {
        auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        list->add_css_class("result-file-list");
        for (size_t i = 0; i < changed.size() && i < visuals::kResultFileRows; i++) {
            const keep::File& file = changed[i];
            auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            line->add_css_class("result-file");
            auto* name = label(file.path, "result-file-path", false);
            name->set_hexpand(true);
            name->set_ellipsize(Pango::EllipsizeMode::END);
            name->set_tooltip_text(file.path);
            name->set_valign(Gtk::Align::CENTER);
            line->append(*name);
            auto* added = label("+" + std::to_string(file.added), "figure-added", false);
            added->set_valign(Gtk::Align::CENTER);
            line->append(*added);
            list->append(*line);
        }
        const std::string more = visuals::more_in_changes(changed.size());
        if (!more.empty()) {
            auto* rest = Gtk::make_managed<Gtk::Button>(more);
            rest->add_css_class("flat");
            rest->add_css_class("result-file-more");
            rest->set_halign(Gtk::Align::START);
            rest->set_tooltip_text("Show every file in Changes");
            const std::string first = changed.front().path;
            rest->signal_clicked().connect([this, first] {
                Glib::signal_idle().connect_once([this, first] {
                    review_path_ = first;
                    open_panel("changes");
                });
            });
            list->append(*rest);
        }
        card->append(*list);
    }
    // Failed checks keep their rows, with what was expected and what was seen, above the footer.
    if (result.failed > 0) {
        auto* rows = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        rows->add_css_class("result-rows");
        for (const words::ResultRow& row : result.rows) {
            if (row.mark != words::Mark::Failed) continue;
            auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            line->add_css_class("result-row");
            line->append(*status_dot(row.mark));
            auto* what = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
            what->set_hexpand(true);
            what->set_valign(Gtk::Align::CENTER);
            auto* sentence = label(row.what, "result-what", false);
            set_inline_code(*sentence, row.what);
            sentence->set_ellipsize(Pango::EllipsizeMode::END);
            sentence->set_tooltip_text(row.details.empty() ? row.what : row.what + "\n" + row.details);
            what->append(*sentence);
            if (row.expected || row.saw) {
                std::vector<std::string> pair;
                if (row.expected) pair.push_back("Expected " + *row.expected);
                if (row.saw) pair.push_back("saw " + *row.saw);
                what->append(*label(join(pair, " · "), "result-how"));
            }
            line->append(*what);
            if (!row.how.empty()) {
                auto* how = label(row.how, "result-how", false);
                how->set_valign(Gtk::Align::CENTER);
                line->append(*how);
            }
            rows->append(*line);
        }
        card->append(*rows);
    }
    // Footer: "Mason ran" and a chip per passed check, then the actions at the right.
    const std::vector<std::string> passed = words::ran(result);
    if (!passed.empty() || !result.actions.empty()) {
        auto* footer = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        footer->add_css_class("result-footer");
        if (!passed.empty()) {
            auto* chips = Gtk::make_managed<Gtk::FlowBox>();
            chips->set_selection_mode(Gtk::SelectionMode::NONE);
            chips->set_homogeneous(false);
            chips->set_column_spacing(6);
            chips->set_row_spacing(4);
            chips->set_max_children_per_line(8);
            chips->set_valign(Gtk::Align::CENTER);
            chips->set_can_focus(false);
            chips->add_css_class("result-titles");
            chips->append(*label("Mason ran", "result-ran", false));
            for (const std::string& what : passed) {
                auto* chip = label("✓ " + what, "ran-chip", false);
                chip->set_ellipsize(Pango::EllipsizeMode::END);
                chip->set_max_width_chars(36);
                chip->set_tooltip_text(what);
                chips->append(*chip);
            }
            chips->set_hexpand(true);
            footer->append(*chips);
        } else {
            auto* push = Gtk::make_managed<Gtk::Box>();
            push->set_hexpand(true);
            footer->append(*push);
        }
        bool first = true;
        const std::string turn_id = turn.id;
        for (const std::string& action : result.actions) {
            auto* button = Gtk::make_managed<Gtk::Button>(action);
            button->add_css_class("result-action");
            button->set_valign(Gtk::Align::CENTER);
            if (action == "Commit…") {
                button->add_css_class("flat");
                button->set_tooltip_text("Commit and open a pull request, in Settings");
            } else if (first && result.primary) {
                button->add_css_class("suggested-action");
            }
            first = false;
            button->signal_clicked().connect([this, action, turn_id, result] {
                const Session* now = controller_.session();
                if (!now) return;
                for (const Turn& item : now->turns) {
                    if (item.id == turn_id) { card_action(action, item, result); return; }
                }
            });
            footer->append(*button);
        }
        card->append(*footer);
    }
    gtk_accessible_update_property(GTK_ACCESSIBLE(card->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (result.headline + (result.files.empty() ? "" : ". " + result.files)).c_str(), -1);
    return card;
}

void MainWindow::card_action(const std::string& action, const Turn& turn, const words::Result& result) {
    if (action == "Review changes" || action == "See changes" || action == "Review anyway") {
        // The panel opens on the first file this run changed.
        const std::vector<keep::File> files = controller_.changed_files(turn.id);
        if (!files.empty()) review_path_ = files.front().path;
        open_panel("changes");
    } else if (action == "Keep all") {
        controller_.keep_all();
    } else if (action == "Undo all") {
        controller_.undo_all();
    } else if (action == "Undo run") {
        controller_.undo_run(turn.id);
    } else if (action == "Commit…") {
        adw_view_stack_set_visible_child_name(stack_, "settings");
        show_center("settings");
        settings_.show_section("pull-request");
    } else if (action == "Open preview") {
        if (!result.page.empty() && visuals::opens_in_preview(result.page)) show_in_preview(PreviewItem{"page", result.page, result.page});
        else open_panel("website");
    } else if (action == "Fix it") {
        // What failed goes back to Mason as the next request, with what was expected and what was seen.
        std::string ask = "These checks failed. Fix them, then check again:";
        for (const words::ResultRow& row : result.rows) {
            if (row.mark != words::Mark::Failed) continue;
            ask += "\n- " + row.what + (row.expected ? " — expected " + *row.expected : "") + (row.saw ? "; saw " + *row.saw : "");
        }
        if (!controller_.running) controller_.send(ask);
        else controller_.follow_up(ask, false);
    }
}

}  // namespace mason::app
