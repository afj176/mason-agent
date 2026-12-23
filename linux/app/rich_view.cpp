#include "rich_view.hpp"

#include "style.hpp"
#include "window.hpp"
#include "design.hpp"

#include <gdk-pixbuf/gdk-pixbuf.h>
#include <algorithm>

#include <cmath>
#include <memory>

namespace mason::app {

namespace {

bool dark_mode() { return adw_style_manager_get_dark(adw_style_manager_get_default()); }

void set_colour(const Cairo::RefPtr<Cairo::Context>& cr, uint32_t rgb, double alpha = 1) {
    cr->set_source_rgba(((rgb >> 16) & 0xFF) / 255.0, ((rgb >> 8) & 0xFF) / 255.0, (rgb & 0xFF) / 255.0, alpha);
}

void rounded(const Cairo::RefPtr<Cairo::Context>& cr, double x, double y, double w, double h, double r) {
    r = std::max(0.0, std::min({r, w / 2, h / 2}));
    cr->begin_new_sub_path();
    cr->arc(x + w - r, y + r, r, -M_PI / 2, 0);
    cr->arc(x + w - r, y + h - r, r, 0, M_PI / 2);
    cr->arc(x + r, y + h - r, r, M_PI / 2, M_PI);
    cr->arc(x + r, y + r, r, M_PI, 3 * M_PI / 2);
    cr->close_path();
}

Gtk::Label* words(const std::string& text, const char* css) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    if (css && *css) label->add_css_class(css);
    return label;
}

/// A file the reply names, as a path in the project, or empty when it is not one.
std::string project_file(const std::string& path) {
    if (path.empty() || !rich_host().workspace) return "";
    const std::string root = rich_host().workspace();
    if (root.empty()) return "";
    std::error_code failure;
    const fs::path full = fs::path(path).is_absolute() ? fs::path(path) : fs::path(root) / path;
    if (!fs::is_regular_file(full, failure)) return "";
    return full.string();
}

/// The card every block sits in; `showing` marks the one open in Preview.
Gtk::Box* block_card(const PreviewItem& item) {
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    card->add_css_class("block-card");
    if (!item.empty() && rich_host().showing && rich_host().showing() == item) card->add_css_class("block-showing");
    return card;
}

bool is_showing(const PreviewItem& item) { return !item.empty() && rich_host().showing && rich_host().showing() == item; }

/// "Showing in Preview" at the right of a header, for the item open in Preview.
void mark_showing(Gtk::Box& header) {
    auto* note = words("Showing in Preview", "block-showing-note");
    header.append(*note);
    // While Preview shows it, the block is only its title and this note (board VisualsOpen): its word buttons, added
    // after this, are hidden once the header is on screen.
    header.signal_realize().connect([&header] {
        for (Gtk::Widget* child = header.get_first_child(); child; child = child->get_next_sibling()) {
            if (child->has_css_class("block-button")) child->set_visible(false);
        }
    });
}

/// Runs when the main loop is next free, unless the widget has gone by then. What waits goes with the widget, and the
/// work may take the widget away itself, so a copy of it runs.
void soon(Gtk::Widget& widget, const std::function<void()>& work) {
    Glib::signal_idle().connect_once(sigc::track_obj([work] {
        const std::function<void()> own = work;
        own();
    }, widget));
}

void open_item(const PreviewItem& item) {
    if (rich_host().open) Glib::signal_idle().connect_once([item] { rich_host().open(item); });
}

/// The code with its colours as Pango markup.
std::string code_markup(const std::string& code, const std::string& language) {
    const bool dark = dark_mode();
    const char* keyword = dark ? "#C79BE6" : "#8A4FB0";
    const char* name = dark ? "#8FB4E8" : "#2E5E9E";
    const char* string = dark ? "#8CCB9C" : "#2F7A45";
    const std::string number = theme::hex(theme::mix(family().tokens(dark).accent, dark ? 0xFFFFFF : 0x000000, dark ? 0.25 : 0.0));
    const char* comment = dark ? "#9C958B" : "#8A837A";
    std::string markup;
    bool first = true;
    for (const std::vector<visuals::Piece>& line : visuals::highlight(code, language)) {
        if (!first) markup += "\n";
        first = false;
        for (const visuals::Piece& piece : line) {
            const std::string text = escape(replace_all(piece.text, "\t", "    "));
            switch (piece.kind) {
                case visuals::Token::Keyword: markup += std::string("<span foreground=\"") + keyword + "\">" + text + "</span>"; break;
                case visuals::Token::Name: markup += std::string("<span foreground=\"") + name + "\">" + text + "</span>"; break;
                case visuals::Token::String: markup += std::string("<span foreground=\"") + string + "\">" + text + "</span>"; break;
                case visuals::Token::Number: markup += "<span foreground=\"" + number + "\">" + text + "</span>"; break;
                case visuals::Token::Comment: markup += std::string("<span foreground=\"") + comment + "\"><i>" + text + "</i></span>"; break;
                default: markup += text;
            }
        }
    }
    return markup;
}

/// The code of a block, coloured, in a strip that scrolls sideways.
Gtk::Widget* code_body(const std::string& code, const std::string& language) {
    auto* label = Gtk::make_managed<Gtk::Label>();
    label->set_markup(code_markup(code, language));
    label->set_xalign(0);
    label->set_yalign(0);
    label->set_selectable(true);
    label->add_css_class("code-text");
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::NEVER);
    scroll->set_child(*label);
    scroll->add_css_class("code-body");
    return scroll;
}

/// What stands in the place of a block that can't be drawn: its source, and the line that says so.
void add_source(Gtk::Box& box, const std::string& source, const std::string& language) {
    box.append(*code_body(source, language));
    auto* note = words(visuals::undrawn_note(language, source), "block-note");
    note->set_wrap(true);
    box.append(*note);
}

/// Fills a card with a block that can't be drawn; also when that shows only while it is painted.
void fill_undrawn(Gtk::Box& card, const std::string& label, const std::string& source, const std::string& language) {
    clear(card);
    auto* header = block_header(label);
    auto* copy = header_word("Copy", "Copy the source");
    copy->signal_clicked().connect([copy, source] { copy_text(*copy, source); });
    header->append(*copy);
    card.append(*header);
    add_source(card, source, language);
}

/// One cell's words with their inline Markdown drawn (bold, italic, code, links). A text cell wraps, at most about
/// 48 characters wide before it wraps and never narrower than a short word; a number stays on one line.
Gtk::Label* table_words(const std::string& text, const char* css, bool number, bool header = false) {
    auto* label = words("", css);
    // A header reads as one plain name in the header's own weight: its words without Markdown markers.
    if (header) label->set_text(visuals::plain_inline(text));
    else {
        label->set_markup(inline_markup(text));
        follow_file_links(*label);
    }
    label->set_valign(Gtk::Align::START);
    if (number) {
        label->set_xalign(1);
        label->add_css_class("tabular");
    } else {
        label->set_wrap(true);
        label->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
        label->set_width_chars(static_cast<int>(std::min<size_t>(utf8_length(visuals::plain_inline(text)), 10)));
        label->set_max_width_chars(48);
    }
    return label;
}

/// The grid of a table: semibold headers in the text colour, numbers right-aligned with tabular figures, a line between rows. Text
/// columns share the width and wrap; numbers keep to one line at the right.
/// `on_header` (when set) makes each header a button that sorts by its column.
Gtk::Widget* table_grid_of(const TableData& table, size_t limit, std::function<void(size_t)> on_header = nullptr) {
    auto* grid = Gtk::make_managed<Gtk::Grid>();
    grid->add_css_class("block-table");
    std::vector<bool> numbers;
    for (size_t column = 0; column < table.headers.size(); column++) numbers.push_back(visuals::numeric_column(table, column));
    const bool any_text = std::find(numbers.begin(), numbers.end(), false) != numbers.end();
    const int columns = static_cast<int>(table.headers.size());
    for (size_t column = 0; column < table.headers.size(); column++) {
        Gtk::Widget* cell;
        if (on_header) {
            auto* button = Gtk::make_managed<Gtk::Button>();
            button->set_child(*table_words(table.headers[column], "table-head", numbers[column], true));
            button->add_css_class("flat");
            button->add_css_class("table-sort");
            button->set_halign(numbers[column] ? Gtk::Align::END : Gtk::Align::FILL);
            button->set_tooltip_text("Sort by " + visuals::plain_inline(table.headers[column]));
            button->signal_clicked().connect([on_header, column] { Glib::signal_idle().connect_once([on_header, column] { on_header(column); }); });
            cell = button;
        } else {
            cell = table_words(table.headers[column], "table-head", numbers[column], true);
            cell->set_valign(Gtk::Align::FILL);
        }
        cell->set_hexpand(!numbers[column] || !any_text);
        grid->attach(*cell, static_cast<int>(column), 0);
    }
    const size_t shown = std::min(limit, table.rows.size());
    for (size_t row = 0; row < shown; row++) {
        auto* line = Gtk::make_managed<Gtk::Separator>(Gtk::Orientation::HORIZONTAL);
        line->add_css_class("table-rule");
        grid->attach(*line, 0, static_cast<int>(row * 2 + 1), columns, 1);
        for (size_t column = 0; column < table.headers.size(); column++) {
            auto* cell = table_words(column < table.rows[row].size() ? table.rows[row][column] : "", "table-cell", numbers[column]);
            cell->set_selectable(true);
            cell->set_hexpand(!numbers[column] || !any_text);
            grid->attach(*cell, static_cast<int>(column), static_cast<int>(row * 2 + 2));
        }
    }
    // No sideways scrolling: cells wrap to the card's width (a scrolled window would not give wrapped text its height).
    return grid;
}

/// What a Drawing is painted with, as the theme's colours.
uint32_t ink_of(const visuals::Palette& p, visuals::Ink ink, int series) {
    switch (ink) {
        case visuals::Ink::Text: return p.text;
        case visuals::Ink::Muted: return p.muted;
        case visuals::Ink::Grid: return p.grid;
        case visuals::Ink::Series: return p.series[static_cast<size_t>(std::max(0, series)) % p.series.size()];
        case visuals::Ink::Node: return p.node;
        case visuals::Ink::NodeLine: return p.node_line;
        case visuals::Ink::Edge: return p.edge;
        case visuals::Ink::Card: return p.card;
    }
    return p.text;
}

Glib::RefPtr<Gdk::Texture> texture_of(const visuals::Drawing& drawing) {
    const double scale = 2;
    auto surface = Cairo::ImageSurface::create(Cairo::Surface::Format::ARGB32, static_cast<int>(std::ceil(drawing.width * scale)), static_cast<int>(std::ceil(drawing.height * scale)));
    auto cr = Cairo::Context::create(surface);
    set_colour(cr, palette().card);
    cr->paint();
    cr->scale(scale, scale);
    paint(cr, drawing);
    surface->flush();
    std::string bytes;
    surface->write_to_png_stream([&bytes](const unsigned char* data, unsigned int length) {
        bytes.append(reinterpret_cast<const char*>(data), length);
        return CAIRO_STATUS_SUCCESS;
    });
    return Gdk::Texture::create_from_bytes(Glib::Bytes::create(bytes.data(), bytes.size()));
}

}  // namespace

RichHost& rich_host() {
    static RichHost host;
    return host;
}

visuals::Palette palette() {
    const bool dark = dark_mode();
    const theme::Tokens& t = family().tokens(dark);
    visuals::Palette p;
    p.text = t.text;
    p.muted = theme::mix(t.text, t.background, dark ? 0.4 : 0.45);
    p.grid = dark ? theme::mix(t.line, t.card, 0.3) : theme::mix(t.line, t.card, 0.4);
    p.card = t.card;
    p.node = t.pane;
    p.node_line = dark ? theme::mix(t.line, t.text, 0.15) : theme::mix(t.line, t.text, 0.08);
    p.edge = p.muted;
    p.series = {dark ? theme::mix(t.accent, 0xFFFFFF, 0.18) : theme::mix(t.accent, 0xFFFFFF, 0.2), dark ? 0x8FB4E8u : 0x2E5E9Eu, dark ? 0x8CCB9Cu : 0x2F7A45u, dark ? 0xC79BE6u : 0x8A4FB0u};
    return p;
}

void paint(const Cairo::RefPtr<Cairo::Context>& cr, const visuals::Drawing& drawing) {
    using visuals::Shape;
    const visuals::Palette p = palette();
    cr->set_line_join(Cairo::Context::LineJoin::ROUND);
    // Grey antialiasing: coloured fringes on small chart text read as noise.
    Cairo::FontOptions options;
    options.set_antialias(Cairo::ANTIALIAS_GRAY);
    cr->set_font_options(options);
    for (const Shape& shape : drawing.shapes) {
        const uint32_t colour = ink_of(p, shape.ink, shape.series);
        switch (shape.type) {
            case Shape::Type::Rect:
                rounded(cr, shape.x, shape.y, shape.w, shape.h, shape.radius);
                if (shape.ink == visuals::Ink::Node) {
                    set_colour(cr, colour);
                    cr->fill_preserve();
                    set_colour(cr, p.node_line);
                    cr->set_line_width(1);
                    cr->stroke();
                } else {
                    set_colour(cr, colour, shape.alpha);
                    cr->fill();
                }
                break;
            case Shape::Type::Line: {
                if (shape.points.size() < 2) break;
                cr->begin_new_path();
                cr->move_to(shape.points[0].first, shape.points[0].second);
                for (size_t i = 1; i < shape.points.size(); i++) cr->line_to(shape.points[i].first, shape.points[i].second);
                set_colour(cr, colour, shape.alpha);
                cr->set_line_width(shape.width);
                if (shape.dashed) cr->set_dash(std::vector<double>{4, 3}, 0);
                cr->stroke();
                cr->unset_dash();
                if (shape.arrow) {
                    const auto [x2, y2] = shape.points.back();
                    const auto [x1, y1] = shape.points[shape.points.size() - 2];
                    const double angle = std::atan2(y2 - y1, x2 - x1), size = 7;
                    cr->move_to(x2 + 3 * std::cos(angle), y2 + 3 * std::sin(angle));
                    cr->line_to(x2 + 3 * std::cos(angle) - size * std::cos(angle - 0.45), y2 + 3 * std::sin(angle) - size * std::sin(angle - 0.45));
                    cr->line_to(x2 + 3 * std::cos(angle) - size * std::cos(angle + 0.45), y2 + 3 * std::sin(angle) - size * std::sin(angle + 0.45));
                    cr->close_path();
                    cr->fill();
                }
                break;
            }
            case Shape::Type::Polygon:
                if (shape.points.empty()) break;
                cr->begin_new_path();
                cr->move_to(shape.points[0].first, shape.points[0].second);
                for (size_t i = 1; i < shape.points.size(); i++) cr->line_to(shape.points[i].first, shape.points[i].second);
                cr->close_path();
                set_colour(cr, colour, shape.alpha);
                if (shape.ink == visuals::Ink::Node) {
                    cr->fill_preserve();
                    set_colour(cr, p.node_line);
                    cr->set_line_width(1);
                    cr->stroke();
                } else {
                    cr->fill();
                }
                break;
            case Shape::Type::Text: {
                cr->select_font_face(shape.mono ? "monospace" : "sans-serif", Cairo::ToyFontFace::Slant::NORMAL, shape.bold ? Cairo::ToyFontFace::Weight::BOLD : Cairo::ToyFontFace::Weight::NORMAL);
                cr->set_font_size(shape.size);
                Cairo::TextExtents extents;
                cr->get_text_extents(shape.text, extents);
                const double x = shape.anchor == 1 ? shape.x - extents.x_advance / 2 : shape.anchor == 2 ? shape.x - extents.x_advance : shape.x;
                set_colour(cr, colour, shape.alpha);
                cr->move_to(x, shape.y);
                cr->show_text(shape.text);
                break;
            }
            case Shape::Type::Arc:
                cr->begin_new_path();
                if (shape.inner <= 0) {
                    if (shape.end - shape.start < 2 * M_PI - 1e-6) cr->move_to(shape.x, shape.y);
                    cr->arc(shape.x, shape.y, shape.radius, shape.start, shape.end);
                } else {
                    cr->arc(shape.x, shape.y, shape.radius, shape.start, shape.end);
                    cr->arc_negative(shape.x, shape.y, shape.inner, shape.end, shape.start);
                }
                cr->close_path();
                set_colour(cr, colour, shape.alpha);
                cr->fill();
                break;
        }
    }
}

Gtk::Widget* drawing_view(const visuals::Drawing& drawing, std::function<void()> failed, std::function<visuals::Drawing(double, double)> layout, int height) {
    auto* area = Gtk::make_managed<Gtk::DrawingArea>();
    auto shown = std::make_shared<visuals::Drawing>(drawing);
    const int natural_height = height > 0 ? height : static_cast<int>(std::ceil(drawing.height));
    area->set_content_height(natural_height);
    area->set_hexpand(true);
    gtk_accessible_update_property(GTK_ACCESSIBLE(area->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, drawing.description.c_str(), -1);
    area->set_draw_func([area, shown, layout, failed](const Cairo::RefPtr<Cairo::Context>& cr, int width, int area_height) {
        // GTK's own code calls this: an error that left here would end the app.
        try {
            if (layout) {
                *shown = layout(width, area_height);
                paint(cr, *shown);
                return;
            }
            // A diagram keeps its own size; a wide one is scaled down to the width, and a narrow one is centred.
            const double scale = shown->width > width ? std::max(0.4, width / std::max(1.0, shown->width)) : 1.0;
            cr->translate(std::max(0.0, (width - shown->width * scale) / 2), 0);
            cr->scale(scale, scale);
            paint(cr, *shown);
        } catch (const std::exception&) {
            soon(*area, failed);
        }
    });
    if (!layout) {
        area->signal_resize().connect([area, shown, natural_height](int width, int) {
            const double scale = shown->width > width ? std::max(0.4, width / std::max(1.0, shown->width)) : 1.0;
            const int wanted = static_cast<int>(std::ceil(natural_height * scale));
            if (wanted != area->get_content_height()) soon(*area, [area, wanted] { area->set_content_height(wanted); });
        });
    }
    return area;
}

void copy_text(Gtk::Widget& from, const std::string& text) { from.get_clipboard()->set_text(text); }

void copy_image(Gtk::Widget& from, const visuals::Drawing& drawing) {
    try {
        if (const Glib::RefPtr<Gdk::Texture> texture = texture_of(drawing)) from.get_clipboard()->set_texture(texture);
    } catch (const std::exception&) {
        // No memory for a picture this large: the clipboard keeps what it had.
    }
}

void save_drawing(Gtk::Widget& from, const visuals::Drawing& drawing, const std::string& title) {
    auto* window = dynamic_cast<Gtk::Window*>(from.get_root());
    auto dialog = Gtk::FileDialog::create();
    dialog->set_title("Save the picture");
    dialog->set_initial_name(visuals::slug(title) + ".png");
    auto filters = Gio::ListStore<Gtk::FileFilter>::create();
    auto png = Gtk::FileFilter::create();
    png->set_name("PNG picture");
    png->add_pattern("*.png");
    auto svg = Gtk::FileFilter::create();
    svg->set_name("SVG drawing");
    svg->add_pattern("*.svg");
    filters->append(png);
    filters->append(svg);
    dialog->set_filters(filters);
    const visuals::Drawing copy = drawing;
    dialog->save(*window, [dialog, copy](const Glib::RefPtr<Gio::AsyncResult>& result) {
        try {
            const auto file = dialog->save_finish(result);
            if (!file) return;
            const std::string path = file->get_path();
            if (ends_with(to_lower(path), ".svg")) {
                write_file_atomic(path, visuals::svg(copy, palette()));
                return;
            }
            const double scale = 2;
            auto surface = Cairo::ImageSurface::create(Cairo::Surface::Format::ARGB32, static_cast<int>(std::ceil(copy.width * scale)), static_cast<int>(std::ceil(copy.height * scale)));
            auto cr = Cairo::Context::create(surface);
            set_colour(cr, palette().card);
            cr->paint();
            cr->scale(scale, scale);
            paint(cr, copy);
            surface->write_to_png(path);
        } catch (const Glib::Error&) {
            // Cancelled, or the folder could not be written: nothing to show.
        } catch (const std::exception&) {
        }
    });
}

Gtk::Box* block_header(const std::string& label, bool mono) {
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 4);
    header->add_css_class("block-header");
    auto* title = words(label, mono ? "block-title-mono" : "block-title");
    title->set_hexpand(true);
    title->set_ellipsize(Pango::EllipsizeMode::END);
    header->append(*title);
    return header;
}

Gtk::Button* header_word(const std::string& text, const std::string& tip) {
    auto* button = Gtk::make_managed<Gtk::Button>(text);
    button->add_css_class("flat");
    button->add_css_class("block-button");
    button->set_valign(Gtk::Align::CENTER);
    if (!tip.empty()) button->set_tooltip_text(tip);
    return button;
}

Gtk::Widget* table_block(const TableData& table) {
    const std::string title = "Table · " + std::to_string(table.rows.size()) + (table.rows.size() == 1 ? " row" : " rows");
    const PreviewItem item{"table", title, visuals::table_markdown(table)};
    auto* outer = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
    auto* card = block_card(item);
    auto* header = block_header(title);
    if (is_showing(item)) mark_showing(*header);
    auto* copy = header_word("Copy", "Copy as Markdown (Shift: as CSV)");
    const TableData data = table;
    copy->signal_clicked().connect([copy, data] {
        bool shift = false;
        if (auto seat = copy->get_display()->get_default_seat()) {
            if (auto keyboard = seat->get_keyboard()) shift = (keyboard->get_modifier_state() & Gdk::ModifierType::SHIFT_MASK) == Gdk::ModifierType::SHIFT_MASK;
        }
        copy_text(*copy, shift ? visuals::table_csv(data) : visuals::table_markdown(data));
    });
    // The secondary button copies CSV.
    auto secondary = Gtk::GestureClick::create();
    secondary->set_button(GDK_BUTTON_SECONDARY);
    secondary->signal_pressed().connect([copy, data](int, double, double) { copy_text(*copy, visuals::table_csv(data)); });
    copy->add_controller(secondary);
    header->append(*copy);
    const std::optional<visuals::Chart> chart = visuals::chart_from_table(table);
    if (chart) {
        auto* chart_it = header_word("Chart it", "Draw a chart of this table under it");
        auto drawn = std::make_shared<Gtk::Widget*>(nullptr);
        const std::string source = visuals::chart_json(*chart);
        chart_it->signal_clicked().connect([outer, drawn, source, chart_it] {
            if (*drawn) {
                outer->remove(**drawn);
                *drawn = nullptr;
                chart_it->set_label("Chart it");
                return;
            }
            *drawn = chart_block(source);
            outer->append(**drawn);
            chart_it->set_label("Hide chart");
        });
        header->append(*chart_it);
    }
    auto* open = header_word("Open", "Show the whole table in Preview");
    open->signal_clicked().connect([item] { open_item(item); });
    header->append(*open);
    card->append(*header);
    if (!is_showing(item)) {
        card->append(*table_grid_of(table, 200));
        if (table.rows.size() > 200) {
            auto* more = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
            more->add_css_class("block-footer");
            auto* says = words("Showing 200 of " + std::to_string(table.rows.size()), "block-footer-text");
            says->set_hexpand(true);
            more->append(*says);
            auto* all = header_word("Open", "Show the whole table in Preview");
            all->signal_clicked().connect([item] { open_item(item); });
            more->append(*all);
            card->append(*more);
        }
    }
    outer->append(*card);
    return outer;
}

Gtk::Widget* chart_block(const std::string& source) {
    const std::optional<visuals::Chart> parsed = visuals::drawable_chart(source);
    if (!parsed) return undrawn_block("Chart", source, "json");
    const visuals::Chart chart = *parsed;
    const std::string title = chart.title.empty() ? "Chart" : chart.title;
    const PreviewItem item{"chart", title, source};
    auto* card = block_card(item);
    auto* header = block_header(title);
    if (is_showing(item)) mark_showing(*header);
    auto* area_holder = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    auto* copy = header_word("Copy image", "Copy a picture of the chart");
    copy->signal_clicked().connect([copy, chart] { copy_image(*copy, visuals::draw_chart(chart, 720, 170)); });
    auto* save = header_word("Save", "Save the chart as PNG or SVG");
    save->signal_clicked().connect([save, chart, title] { save_drawing(*save, visuals::draw_chart(chart, 720, 170), title); });
    auto* open = header_word("Open", "Show the chart in Preview");
    open->signal_clicked().connect([item] { open_item(item); });
    header->append(*copy);
    header->append(*save);
    header->append(*open);
    card->append(*header);
    if (!is_showing(item)) {
        auto* view = drawing_view(visuals::draw_chart(chart, 720, 170), [card, source] { fill_undrawn(*card, "Chart", source, "json"); },
                                  [chart](double width, double height) { return visuals::draw_chart(chart, width, height); }, 170);
        view->add_css_class("block-drawing");
        card->append(*view);
    }
    (void)area_holder;
    return card;
}

Gtk::Widget* diagram_block(const std::string& source) {
    const std::optional<visuals::Drawing> drawn = visuals::drawable_diagram(source);
    if (!drawn) return undrawn_block("Diagram", source, "mermaid");
    const visuals::Drawing drawing = *drawn;
    const PreviewItem item{"diagram", "Diagram", source};
    auto* card = block_card(item);
    auto* header = block_header("Diagram");
    if (is_showing(item)) mark_showing(*header);
    auto* show_source = Gtk::make_managed<Gtk::ToggleButton>("Show source");
    show_source->add_css_class("flat");
    show_source->add_css_class("block-button");
    show_source->set_valign(Gtk::Align::CENTER);
    header->append(*show_source);
    auto* stack = Gtk::make_managed<Gtk::Stack>();
    stack->set_vhomogeneous(false);
    stack->set_hhomogeneous(false);
    auto* code = code_body(source, "mermaid");
    auto* copy = header_word("Copy image", "Copy a picture of the diagram");
    copy->signal_clicked().connect([copy, drawing] { copy_image(*copy, drawing); });
    auto* open = header_word("Open", "Show the diagram in Preview");
    open->signal_clicked().connect([item] { open_item(item); });
    header->append(*copy);
    header->append(*open);
    card->append(*header);
    if (is_showing(item)) return card;
    auto* view = drawing_view(drawing, [card, source] { fill_undrawn(*card, "Diagram", source, "mermaid"); });
    view->add_css_class("block-drawing");
    stack->add(*view, "drawing");
    stack->add(*code, "source");
    stack->set_visible_child("drawing");
    show_source->signal_toggled().connect([stack, show_source] { stack->set_visible_child(show_source->get_active() ? "source" : "drawing"); });
    card->append(*stack);
    return card;
}

Gtk::Widget* undrawn_block(const std::string& label, const std::string& source, const std::string& language) {
    auto* card = block_card({});
    fill_undrawn(*card, label, source, language);
    return card;
}

Gtk::Widget* code_block(const std::string& block, const std::string& line_before) {
    const std::string first = split(replace_all(block, "\r\n", "\n"), '\n').front();
    const visuals::CodeInfo info = visuals::code_info(first, line_before);
    const std::string code = visuals::fence_body(block);
    auto* card = block_card({});
    auto* header = block_header(info.label(), !info.path.empty());
    auto* copy = header_word("Copy", "Copy the code");
    copy->signal_clicked().connect([copy, code] { copy_text(*copy, code); });
    header->append(*copy);
    if (!project_file(info.path).empty()) {
        auto* open = header_word("Open file", "Open " + info.path + " in Files");
        const std::string path = info.path;
        const int line = info.first;
        open->signal_clicked().connect([path, line] {
            if (rich_host().open_file) Glib::signal_idle().connect_once([path, line] { rich_host().open_file(path, std::max(1, line)); });
        });
        header->append(*open);
    }
    card->append(*header);
    card->append(*code_body(code, info.language));
    return card;
}

// ---- SVG and HTML in a reply (docs/design/design-tools.md §4.1) ---------------------------------------------------

bool svg_fence(const std::string& block) {
    const std::string language = to_lower(visuals::fence_language(block));
    if (language == "svg") return true;
    if (language != "xml") return false;
    const std::string body = to_lower(trim(visuals::fence_body(block)));
    return body.rfind("<svg", 0) == 0 || (body.rfind("<?xml", 0) == 0 && body.find("<svg") != std::string::npos);
}

Gtk::Widget* svg_block(const std::string& source) {
    Gtk::Widget* sheet = svg_sheet();
    if (paint_svg(*sheet, source)) return sheet;
    return undrawn_block("Picture", source, "svg");
}

Gtk::Widget* svg_sheet() {
    // A white sheet with the frame's border and shadow, so a picture drawn for paper reads in dark mode too.
    auto* sheet = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    sheet->add_css_class("svg-sheet");
    sheet->set_halign(Gtk::Align::START);
    auto* picture = Gtk::make_managed<Gtk::Picture>();
    picture->set_can_shrink(false);
    picture->set_halign(Gtk::Align::START);
    picture->set_alternative_text("A picture from the reply");
    sheet->append(*picture);
    return sheet;
}

bool paint_svg(Gtk::Widget& sheet, const std::string& source) {
    auto* picture = dynamic_cast<Gtk::Picture*>(sheet.get_first_child());
    if (!picture) return false;
    const std::string safe = design::safe_svg(source);
    if (safe.empty()) return false;
    GdkPixbufLoader* loader = gdk_pixbuf_loader_new_with_mime_type("image/svg+xml", nullptr);
    if (!loader) return false;
    bool painted = false;
    // Fitted inside 560×420, never larger than its own size.
    g_signal_connect(loader, "size-prepared", G_CALLBACK(+[](GdkPixbufLoader* self, int width, int height, gpointer) {
        if (width <= 0 || height <= 0) return;
        const double scale = std::min({1.0, 560.0 / width, 420.0 / height});
        gdk_pixbuf_loader_set_size(self, std::max(1, static_cast<int>(width * scale)), std::max(1, static_cast<int>(height * scale)));
    }), nullptr);
    const bool written = gdk_pixbuf_loader_write(loader, reinterpret_cast<const guchar*>(safe.data()), safe.size(), nullptr);
    const bool closed = gdk_pixbuf_loader_close(loader, nullptr);
    if (written && closed) {
        if (GdkPixbuf* pixbuf = gdk_pixbuf_loader_get_pixbuf(loader)) {
            G_GNUC_BEGIN_IGNORE_DEPRECATIONS
            GdkTexture* texture = gdk_texture_new_for_pixbuf(pixbuf);
            G_GNUC_END_IGNORE_DEPRECATIONS
            gtk_picture_set_paintable(picture->gobj(), GDK_PAINTABLE(texture));
            picture->set_size_request(gdk_pixbuf_get_width(pixbuf), gdk_pixbuf_get_height(pixbuf));
            g_object_unref(texture);
            painted = true;
        }
    }
    g_object_unref(loader);
    return painted;
}

Gtk::Widget* html_block(const std::string& block, const std::string& line_before) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    box->append(*code_block(block, line_before));
    if (!rich_host().open_in_design) return box;
    auto* open = Gtk::make_managed<Gtk::Button>("Open in Design");
    open->add_css_class("result-action");
    open->set_halign(Gtk::Align::START);
    open->set_tooltip_text("Save this page as a frame in design/ and open it in the Design tab");
    const std::string html = visuals::fence_body(block);
    open->signal_clicked().connect([html] { Glib::signal_idle().connect_once([html] { if (rich_host().open_in_design) rich_host().open_in_design(html); }); });
    box->append(*open);
    return box;
}

Gtk::Widget* picture_block(const visuals::Picture& picture) {
    std::string source = picture.source;
    if (starts_with(source, "file://")) source = source.substr(7);
    const std::string file = project_file(source);
    const std::string title = picture.alt.empty() ? fs::path(source).filename().string() : picture.alt;
    const PreviewItem item{"picture", title, file};
    auto* card = block_card(item);
    auto* header = block_header(title);
    if (is_showing(item)) mark_showing(*header);
    if (!file.empty()) {
        auto* open = header_word("Open", "Show the picture at full size in Preview");
        open->signal_clicked().connect([item] { open_item(item); });
        header->append(*open);
    }
    card->append(*header);
    if (file.empty()) {
        auto* note = words(starts_with(source, "http") ? "This picture is on the web. Mason doesn't download it: " + source : "Couldn't find " + source + " in the project.", "block-note");
        note->set_wrap(true);
        card->append(*note);
        return card;
    }
    if (is_showing(item)) return card;
    auto* shown = Gtk::make_managed<Gtk::Picture>();
    shown->set_filename(file);
    if (!shown->get_paintable()) return undrawn_block(title, "![" + picture.alt + "](" + picture.source + ")", "markdown");
    shown->set_can_shrink(true);
    shown->set_content_fit(Gtk::ContentFit::CONTAIN);
    shown->set_alternative_text(picture.alt);
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 480);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 480);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(shown->gobj()));
    auto* holder = Glib::wrap(clamp);
    holder->set_halign(Gtk::Align::START);
    holder->set_size_request(std::min(480, 240), -1);
    holder->add_css_class("block-picture");
    card->append(*holder);
    return card;
}

Gtk::Widget* file_row(const std::string& path, const std::string& detail) {
    const std::string badge = visuals::file_badge(path);
    std::string kind = badge == "html" || badge == "pdf" ? "page" : badge == "csv" ? "table" : "picture";
    std::string source = project_file(path);
    std::string title = path;
    if (kind == "table") {
        // A CSV opens as a table.
        try {
            const std::string text = read_file(source);
            TableData table;
            for (const std::string& line : split(replace_all(text, "\r\n", "\n"), '\n')) {
                if (trim(line).empty()) continue;
                std::vector<std::string> cells;
                std::string cell;
                bool quoted = false;
                for (size_t i = 0; i < line.size(); i++) {
                    const char c = line[i];
                    if (c == '"') { if (quoted && i + 1 < line.size() && line[i + 1] == '"') { cell += '"'; i++; } else quoted = !quoted; }
                    else if (c == ',' && !quoted) { cells.push_back(cell); cell.clear(); }
                    else cell += c;
                }
                cells.push_back(cell);
                if (table.headers.empty()) table.headers = cells;
                else { cells.resize(table.headers.size()); table.rows.push_back(cells); }
                if (table.rows.size() >= 2000) break;
            }
            source = visuals::table_markdown(table);
            title = "Table · " + std::to_string(table.rows.size()) + " rows";
        } catch (const std::exception&) {
            kind.clear();
        }
    } else if (kind == "page") {
        source = path;
    }
    const PreviewItem item{kind, title, source};
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    row->add_css_class("file-row");
    auto* mark = words(badge.empty() ? "file" : badge, "file-badge");
    mark->set_xalign(0.5);
    mark->set_valign(Gtk::Align::CENTER);
    row->append(*mark);
    auto* names = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    names->set_hexpand(true);
    names->set_valign(Gtk::Align::CENTER);
    auto* name = words(path, "file-row-name");
    name->set_ellipsize(Pango::EllipsizeMode::START);
    names->append(*name);
    if (!detail.empty()) names->append(*words(detail, "file-row-detail"));
    row->append(*names);
    if (is_showing(item)) row->append(*words("Showing in Preview", "block-showing-note"));
    if (!kind.empty() && !project_file(path).empty()) {
        auto* open = header_word("Open", "Show it in Preview");
        open->signal_clicked().connect([item] { open_item(item); });
        row->append(*open);
    }
    return row;
}

Gtk::Widget* preview_viewer(const PreviewItem& item, const std::string& workspace) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    box->set_vexpand(true);
    auto* tools = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    tools->add_css_class("preview-tools");
    auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
    body->add_css_class("preview-body");
    body->set_vexpand(true);
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::AUTOMATIC);
    scroll->set_vexpand(true);
    scroll->set_child(*body);
    const auto gap = [tools] {
        auto* space = Gtk::make_managed<Gtk::Box>();
        space->set_hexpand(true);
        tools->append(*space);
    };
    const auto tool = [tools](const std::string& text, const std::string& tip) {
        auto* button = Gtk::make_managed<Gtk::Button>(text);
        button->add_css_class("header-button");
        button->add_css_class("file-button");
        button->set_valign(Gtk::Align::CENTER);
        button->set_tooltip_text(tip);
        tools->append(*button);
        return button;
    };
    // The item's source in its place, with the line that says so, when it can't be drawn.
    const auto undrawn = [body, source = item.source](const std::string& language) {
        clear(*body);
        add_source(*body, source, language);
    };
    if (item.kind == "chart") {
        const std::optional<visuals::Chart> parsed = visuals::drawable_chart(item.source);
        if (!parsed) {
            undrawn("json");
        } else {
            auto chart = std::make_shared<visuals::Chart>(*parsed);
            auto* kinds = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
            kinds->add_css_class("segmented");
            kinds->set_valign(Gtk::Align::CENTER);
            tools->append(*kinds);
            gap();
            auto* copy = tool("Copy image", "Copy a picture of the chart");
            auto* save = tool("Save…", "Save the chart as PNG or SVG");
            const std::string original = chart->kind;
            auto mode = std::make_shared<std::string>(original == "line" || original == "area" ? "line" : original == "bar" ? "bars" : original);
            auto rebuild = std::make_shared<std::function<void()>>();
            std::vector<std::pair<std::string, std::string>> choices = {{"bars", "Bars"}, {"line", "Line"}, {"table", "Table"}};
            if (original == "donut" || original == "number") choices.insert(choices.begin(), {original, original == "donut" ? "Donut" : "Number"});
            auto buttons = std::make_shared<std::vector<Gtk::ToggleButton*>>();
            for (const auto& [key, label] : choices) {
                auto* button = Gtk::make_managed<Gtk::ToggleButton>(label);
                button->add_css_class("segment");
                button->set_active(key == *mode);
                const std::string chosen = key;
                button->signal_clicked().connect([mode, chosen, rebuild] {
                    *mode = chosen;
                    Glib::signal_idle().connect_once([rebuild] { (*rebuild)(); });
                });
                kinds->append(*button);
                buttons->push_back(button);
            }
            const auto shown_chart = [chart, mode, original] {
                visuals::Chart copy = *chart;
                if (*mode == "bars") copy.kind = "bar";
                else if (*mode == "line") copy.kind = original == "area" ? "area" : "line";
                return copy;
            };
            *rebuild = [body, mode, chart, shown_chart, buttons, choices, undrawn] {
                for (size_t i = 0; i < buttons->size() && i < choices.size(); i++) (*buttons)[i]->set_active(choices[i].first == *mode);
                clear(*body);
                auto* title = words(chart->title.empty() ? "Chart" : chart->title, "preview-title");
                body->append(*title);
                std::string caption = chart->note;
                if (caption.empty() && !chart->x.empty()) caption = chart->x.front() + (chart->x.size() > 1 ? "–" + chart->x.back() : "");
                if (!chart->unit.empty()) caption += (caption.empty() ? "" : " · ") + chart->unit;
                if (!caption.empty()) body->append(*words(caption, "preview-caption"));
                if (*mode == "table") {
                    TableData table;
                    table.headers.push_back("");
                    for (const visuals::Series& series : chart->series) table.headers.push_back(series.name.empty() ? "Value" : series.name);
                    for (size_t i = 0; i < chart->x.size(); i++) {
                        std::vector<std::string> row = {chart->x[i]};
                        for (const visuals::Series& series : chart->series) row.push_back(i < series.values.size() ? visuals::format_value(series.values[i], chart->unit, false) : "");
                        table.rows.push_back(row);
                    }
                    if (chart->x.empty() && !chart->series.empty() && !chart->series[0].values.empty()) table.rows.push_back({"", visuals::format_value(chart->series[0].values.back(), chart->unit, false)});
                    body->append(*table_grid_of(table, 5000));
                    return;
                }
                const visuals::Chart drawn = shown_chart();
                body->append(*drawing_view(visuals::draw_chart(drawn, 820, 300), [undrawn] { undrawn("json"); }, [drawn](double width, double height) { return visuals::draw_chart(drawn, width, height); }, 300));
            };
            copy->signal_clicked().connect([copy, shown_chart] { copy_image(*copy, visuals::draw_chart(shown_chart(), 820, 300)); });
            save->signal_clicked().connect([save, shown_chart, chart] { save_drawing(*save, visuals::draw_chart(shown_chart(), 820, 300), chart->title.empty() ? "chart" : chart->title); });
            (*rebuild)();
        }
    } else if (item.kind == "table") {
        const std::optional<TableData> found = visuals::readable_table(item.source);
        if (!found) {
            undrawn("markdown");
        } else {
            auto table = std::make_shared<TableData>(*found);
            auto order = std::make_shared<std::pair<long, bool>>(-1, false);
            gap();
            auto* copy = tool("Copy", "Copy as Markdown (Shift: as CSV)");
            copy->signal_clicked().connect([copy, table] {
                bool shift = false;
                if (auto seat = copy->get_display()->get_default_seat()) {
                    if (auto keyboard = seat->get_keyboard()) shift = (keyboard->get_modifier_state() & Gdk::ModifierType::SHIFT_MASK) == Gdk::ModifierType::SHIFT_MASK;
                }
                copy_text(*copy, shift ? visuals::table_csv(*table) : visuals::table_markdown(*table));
            });
            auto rebuild = std::make_shared<std::function<void()>>();
            std::weak_ptr<std::function<void()>> weak = rebuild;
            *rebuild = [body, table, order, weak, item] {
                clear(*body);
                body->append(*words(item.title, "preview-title"));
                body->append(*words(order->first < 0 ? "Click a column's name to sort by it." : "Sorted by " + visuals::plain_inline(table->headers[static_cast<size_t>(order->first)]) + (order->second ? ", largest first." : "."),
                                    "preview-caption"));
                const TableData shown = order->first < 0 ? *table : visuals::sorted(*table, static_cast<size_t>(order->first), order->second);
                body->append(*table_grid_of(shown, 5000, [order, weak](size_t column) {
                    if (order->first == static_cast<long>(column)) order->second = !order->second;
                    else *order = {static_cast<long>(column), false};
                    if (auto again = weak.lock()) (*again)();
                }));
            };
            (*rebuild)();
            // The toolbar's Copy holds the rebuild alive for as long as the view is shown.
            copy->signal_destroy().connect([rebuild] {});
        }
    } else if (item.kind == "diagram") {
        const std::optional<visuals::Drawing> drawn = visuals::drawable_diagram(item.source);
        if (!drawn) {
            undrawn("mermaid");
        } else {
            const visuals::Drawing drawing = *drawn;
            auto* source = Gtk::make_managed<Gtk::ToggleButton>("Show source");
            source->add_css_class("header-button");
            source->add_css_class("file-button");
            source->set_valign(Gtk::Align::CENTER);
            tools->append(*source);
            gap();
            auto* copy = tool("Copy image", "Copy a picture of the diagram");
            copy->signal_clicked().connect([copy, drawing] { copy_image(*copy, drawing); });
            auto* save = tool("Save…", "Save the diagram as PNG or SVG");
            save->signal_clicked().connect([save, drawing] { save_drawing(*save, drawing, "diagram"); });
            auto* stack = Gtk::make_managed<Gtk::Stack>();
            stack->set_vhomogeneous(false);
            stack->add(*drawing_view(drawing, [undrawn] { undrawn("mermaid"); }), "drawing");
            stack->add(*code_body(item.source, "mermaid"), "source");
            source->signal_toggled().connect([stack, source] { stack->set_visible_child(source->get_active() ? "source" : "drawing"); });
            body->append(*stack);
        }
    } else if (item.kind == "picture") {
        gap();
        auto* picture = Gtk::make_managed<Gtk::Picture>();
        picture->set_filename(item.source);
        picture->set_can_shrink(true);
        picture->set_content_fit(Gtk::ContentFit::CONTAIN);
        picture->set_vexpand(true);
        picture->set_alternative_text(item.title);
        body->append(*picture);
    }
    (void)workspace;
    if (tools->get_first_child()) box->append(*tools);
    box->append(*scroll);
    return box;
}

}  // namespace mason::app
