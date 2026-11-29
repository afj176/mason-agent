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

Gtk::Label* label(const std::string& text, const char* css, bool wrap = true) {
    auto* item = Gtk::make_managed<Gtk::Label>(text);
    item->set_xalign(0);
    item->add_css_class(css);
    if (wrap) {
        item->set_wrap(true);
        item->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
    }
    return item;
}

Gtk::Widget* state_tile(words::Tone tone) {
    auto* tile = Gtk::make_managed<Gtk::Box>();
    tile->add_css_class("check-tile");
    tile->set_size_request(56, 56);
    tile->set_valign(Gtk::Align::CENTER);
    // The tile keeps its 56 px whatever its mark asks for.
    tile->set_hexpand(false);
    tile->set_halign(Gtk::Align::START);
    if (tone == words::Tone::Running) {
        auto* spinner = Gtk::make_managed<Gtk::Spinner>();
        spinner->set_size_request(24, 24);
        spinner->start();
        spinner->set_hexpand(true);
        spinner->set_halign(Gtk::Align::CENTER);
        spinner->set_valign(Gtk::Align::CENTER);
        tile->append(*spinner);
        tile->add_css_class("tone-idle");
        return tile;
    }
    const Glyph glyph = tone == words::Tone::Good ? Glyph::CheckCircle : tone == words::Tone::Look ? Glyph::Eye : tone == words::Tone::Bad ? Glyph::CrossCircle : Glyph::DashedCircle;
    tile->add_css_class(tone == words::Tone::Good ? "tone-good" : tone == words::Tone::Look ? "tone-look" : tone == words::Tone::Bad ? "tone-bad" : "tone-idle");
    auto* mark = Gtk::make_managed<MarkView>(glyph, 26);
    mark->set_hexpand(true);
    mark->set_valign(Gtk::Align::CENTER);
    tile->append(*mark);
    return tile;
}

Gtk::Widget* pill(const std::string& text, const char* tone) {
    auto* item = Gtk::make_managed<Gtk::Label>(text);
    item->add_css_class("check-pill");
    item->add_css_class(tone);
    item->set_valign(Gtk::Align::CENTER);
    return item;
}

/// One check: icon · what (14 px) and how (12 px secondary), Expected / Saw for a failure · a Details link.
Gtk::Widget* check_row(const words::Row& row, bool first) {
    auto* grid = Gtk::make_managed<Gtk::Grid>();
    grid->add_css_class("check-row");
    if (first) grid->add_css_class("first");
    grid->set_column_spacing(10);
    const Glyph glyph = row.mark == words::Mark::Passed ? Glyph::CheckCircle : row.mark == words::Mark::Looked ? Glyph::Photo : row.mark == words::Mark::Failed ? Glyph::CrossCircle
                      : row.mark == words::Mark::Pending ? Glyph::Clock : Glyph::DashedCircle;
    auto* icon_cell = Gtk::make_managed<Gtk::Box>();
    icon_cell->set_size_request(22, -1);
    auto* icon = Gtk::make_managed<MarkView>(glyph, 16);
    icon->add_css_class(row.mark == words::Mark::Passed || row.mark == words::Mark::Looked ? "mark-good" : row.mark == words::Mark::Failed ? "mark-bad" : "mark-muted");
    icon->set_margin_top(2);
    icon_cell->append(*icon);
    grid->attach(*icon_cell, 0, 0);
    auto* text = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    text->set_hexpand(true);
    text->append(*label(row.what, "check-what"));
    text->append(*label(row.how, "check-how"));
    if (row.expected || row.saw) {
        auto* pair = Gtk::make_managed<Gtk::Grid>();
        pair->set_column_spacing(8);
        pair->set_row_spacing(2);
        pair->set_margin_top(4);
        int line = 0;
        const auto add = [&](const char* name, const std::optional<std::string>& value) {
            if (!value) return;
            auto* key = label(name, "check-how", false);
            key->set_size_request(70, -1);
            key->set_valign(Gtk::Align::START);
            auto* said = label(*value, "check-value");
            said->set_hexpand(true);
            pair->attach(*key, 0, line);
            pair->attach(*said, 1, line);
            line++;
        };
        add("Expected", row.expected);
        add("Saw", row.saw);
        text->append(*pair);
    }
    grid->attach(*text, 1, 0);
    if (!row.details.empty()) {
        auto* details = label(row.details, "check-how");
        details->set_selectable(true);
        details->set_visible(false);
        text->append(*details);
        auto* link = Gtk::make_managed<Gtk::Button>("Details");
        link->add_css_class("flat");
        link->add_css_class("check-link");
        link->set_valign(Gtk::Align::START);
        link->set_tooltip_text("Where and how this was checked");
        link->signal_clicked().connect([details, link] {
            const bool open = !details->get_visible();
            details->set_visible(open);
            link->set_label(open ? "Hide" : "Details");
        });
        grid->attach(*link, 2, 0);
    }
    return grid;
}

}  // namespace

Gtk::Widget* branch_icon(int size) { return Gtk::make_managed<MarkView>(Glyph::Branch, size); }

Gtk::Widget* MainWindow::checks_card(const check_words::Card& card, int caught, const std::string& key) {
    constexpr int kRowsBeforeMore = 6;
    auto* surface = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    surface->add_css_class("checks-card");

    // Header: 56 px tile, headline and second line, pills on the right.
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 14);
    header->append(*state_tile(card.tone));
    auto* facts = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    facts->set_valign(Gtk::Align::CENTER);
    facts->set_hexpand(true);
    facts->append(*label(card.headline, "check-headline"));
    if (!card.subline.empty()) facts->append(*label(card.subline, "check-subline"));
    header->append(*facts);
    auto* pills = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    pills->set_valign(Gtk::Align::CENTER);
    if (card.passed > 0) pills->append(*pill(std::to_string(card.passed) + " passed", "state-done"));
    if (card.failed > 0) pills->append(*pill(std::to_string(card.failed) + " failed", "state-danger"));
    if (caught > 0) pills->append(*pill("Mason caught " + std::to_string(caught), "state-ready"));
    header->append(*pills);
    surface->append(*header);
    // In a narrow card the pills go under the second line, so the headline keeps its width.
    if (pills->get_first_child()) {
        auto under = std::make_shared<bool>(false);
        header->add_tick_callback([header, facts, pills, under](const Glib::RefPtr<Gdk::FrameClock>&) {
            const int width = header->get_width();
            if (width <= 0) return true;
            const bool narrow = width < 560;
            if (narrow == *under) return true;
            *under = narrow;
            pills->reference();
            pills->get_parent() == header ? header->remove(*pills) : facts->remove(*pills);
            if (narrow) {
                pills->set_halign(Gtk::Align::START);
                pills->set_margin_top(6);
                facts->append(*pills);
            } else {
                pills->set_halign(Gtk::Align::FILL);
                pills->set_margin_top(0);
                header->append(*pills);
            }
            pills->unreference();
            return true;
        });
    }

    // Rows, grouped. Past six, the rest sit behind "Show N more", which keeps its open state across refreshes.
    auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    list->set_margin_top(card.groups.empty() ? 0 : 12);
    auto* shown = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    auto* more = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    int count = 0;
    bool first_shown = true, first_more = true;
    for (const words::Group& group : card.groups) {
        Gtk::Box* host = count < kRowsBeforeMore ? shown : more;
        if (!group.label.empty()) {
            auto* heading = label(group.label, "check-group");
            heading->set_margin_top(host->get_first_child() ? 12 : 2);
            heading->set_margin_bottom(4);
            host->append(*heading);
            if (host == shown) first_shown = true;
            else first_more = true;
        }
        for (const words::Row& row : group.rows) {
            const bool hidden = count++ >= kRowsBeforeMore;
            bool& first = hidden ? first_more : first_shown;
            (hidden ? more : shown)->append(*check_row(row, first));
            first = false;
        }
    }
    list->append(*shown);
    if (more->get_first_child()) {
        auto* expander = Gtk::make_managed<Gtk::Expander>("Show " + std::to_string(count - kRowsBeforeMore) + " more");
        expander->add_css_class("check-more");
        expander->set_child(*more);
        expander->set_margin_top(6);
        expander->set_expanded(checks_expanded_.count(key) > 0);
        expander->property_expanded().signal_changed().connect([this, expander, key] {
            if (expander->get_expanded()) checks_expanded_.insert(key);
            else checks_expanded_.erase(key);
        });
        list->append(*expander);
    }
    if (!card.replaced.empty()) {
        auto* replaced = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
        replaced->set_margin_start(32);
        replaced->set_margin_top(4);
        replaced->set_visible(false);
        for (const std::string& line : card.replaced) replaced->append(*label(line + " · replaced by a later request", "check-how"));
        const std::string closed = "Show replaced checks (" + std::to_string(card.replaced.size()) + ")";
        auto* toggle = Gtk::make_managed<Gtk::Button>(closed);
        toggle->add_css_class("flat");
        toggle->add_css_class("check-link");
        toggle->set_halign(Gtk::Align::START);
        toggle->signal_clicked().connect([replaced, toggle, closed] {
            const bool open = !replaced->get_visible();
            replaced->set_visible(open);
            toggle->set_label(open ? "Hide replaced checks" : closed);
        });
        list->append(*toggle);
        list->append(*replaced);
    }
    surface->append(*list);
    // What assistive technology reads for the whole card.
    gtk_accessible_update_property(GTK_ACCESSIBLE(surface->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (card.headline + ". " + card.subline).c_str(), -1);
    return surface;
}

}  // namespace mason::app
