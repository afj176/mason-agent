// The aligned canvas of the Design tab (docs/design/design-canvas.md, part 1): By size and By page. core/design_board.hpp
// decides which cards belong together and where each goes; this draws them. A card keeps its web view for as long as its
// frame is there, so changing the view, the size or opening a frame and coming back loads no page again.
#include "window.hpp"

#include "design.hpp"
#include "design_board.hpp"

#include <cmath>

#ifdef MASON_HAVE_WEBKIT
#include <webkit/webkit.h>
#endif

namespace mason::app {

#ifdef MASON_HAVE_WEBKIT
void set_frame_scale(GtkWidget* view, int width, int height, double scale);
#endif

namespace {

constexpr double kMoveSeconds = 0.5;    ///< a card gliding to its new place
constexpr double kRestSeconds = 0.25;   ///< the pointer rests this long before the page moves
constexpr double kBackSeconds = 0.4;    ///< the page back to its top
constexpr double kPageSpeed = 150;      ///< pixels a second a page glides at
constexpr int kTitleHeight = 22, kTitleGap = 28, kHeadHeight = 24;

Gtk::Label* canvas_words(const std::string& text, const char* css) {
    auto* made = Gtk::make_managed<Gtk::Label>(text);
    made->set_xalign(0);
    made->set_ellipsize(Pango::EllipsizeMode::END);
    made->add_css_class(css);
    return made;
}

/// The curve of the approved prototype, cubic-bezier(.2, .8, .2, 1): quick to leave, slow to arrive.
double eased(double t) {
    if (t <= 0) return 0;
    if (t >= 1) return 1;
    const auto along = [](double a, double b, double s) { return 3 * a * s * (1 - s) * (1 - s) + 3 * b * s * s * (1 - s) + s * s * s; };
    double low = 0, high = 1;
    for (int i = 0; i < 20; i++) {
        const double middle = (low + high) / 2;
        (along(0.2, 0.2, middle) < t ? low : high) = middle;
    }
    return along(0.8, 1, (low + high) / 2);
}

bool may_move() {
    const auto settings = Gtk::Settings::get_default();
    return settings && settings->property_gtk_enable_animations();
}

double seconds(gint64 from, gint64 now) { return static_cast<double>(now - from) / G_USEC_PER_SEC; }

}  // namespace

// ---- showing it ------------------------------------------------------------------------------------------------------

void MainWindow::build_design_board() {
    design_board_.fixed.set_visible(false);
    design_board_.fixed.set_valign(Gtk::Align::START);
    // Cards are laid out again when the room for them changes, after the change is done.
    const auto resized = [this] {
        if (!design_board_.shown || design_board_.resize.connected()) return;
        design_board_.resize = Glib::signal_idle().connect([this] {
            if (design_board_.shown) lay_out_design_board(false);
            return false;
        });
    };
    design_scroll_.get_vadjustment()->property_page_size().signal_changed().connect(resized);
    design_scroll_.get_hadjustment()->property_page_size().signal_changed().connect(resized);
    // Coming back from a frame, the canvas is where it was left once it has its height again.
    design_scroll_.get_vadjustment()->signal_changed().connect([this] {
        const auto along = design_scroll_.get_vadjustment();
        if (!design_board_.shown || design_board_.back_to < 0 || along->get_upper() - along->get_page_size() < design_board_.back_to - 1) return;
        const double to = std::exchange(design_board_.back_to, -1);
        Glib::signal_idle().connect_once([this, to] {
            if (design_board_.shown) design_scroll_.get_vadjustment()->set_value(to);
        });
    });
}

void MainWindow::show_design_board(bool on) {
    if (design_board_.shown == on) return;
    design_board_.shown = on;
    const auto along = design_scroll_.get_vadjustment();
    if (on) {
        design_board_.back_to = design_board_.top;
    } else {
        design_board_.top = along->get_value();
        design_board_.back_to = -1;
        along->set_value(0);
        // The pointer left with the canvas: no page stays part-way down.
        for (auto& [path, card] : design_board_.cards) {
            card.glide_until = 0;
            card.page->set_value(0);
        }
    }
    // Cards are laid out to the width there is, so only Flow and a zoomed frame pan sideways.
    design_scroll_.set_policy(on ? Gtk::PolicyType::EXTERNAL : Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::AUTOMATIC);
    design_board_.fixed.set_visible(on);
    design_canvas_.set_visible(!on);
}

void MainWindow::clear_design_board() {
    design_progress_.clear();
    while (!design_board_.cards.empty()) drop_design_card(design_board_.cards.begin()->first);
    for (auto& [key, item] : design_board_.items) design_board_.fixed.remove(*item.widget);
    design_board_.items.clear();
    design_board_.list.clear();
    design_board_.top = 0;
    if (design_board_.shown) design_scroll_.get_vadjustment()->set_value(0);
}

void MainWindow::drop_design_card(const std::string& name) {
    const std::string path = name;
    for (const char* part : {"card|", "title|", "warning|"}) {
        const auto item = design_board_.items.find(part + path);
        if (item == design_board_.items.end()) continue;
        design_board_.fixed.remove(*item->second.widget);
        design_board_.items.erase(item);
    }
    design_board_.cards.erase(path);
}

void MainWindow::refresh_design_board(const std::vector<design::Frame>& frames, const std::string& start) {
    design::DesignState* state = controller_.design_state();
    if (!state) return;
    DesignBoard& board = design_board_;
    if (board.project != state->project()) {
        clear_design_board();
        board.project = state->project();
    }
    const auto snapshot = state->now();
    const std::map<std::string, std::string> drawing = state->drawing();
    board.list = design::cards(frames, snapshot->folder, start, design::places(*snapshot, design_graph_, drawing, controller_.running));
    std::map<std::string, const design::Frame*> by_path;
    for (const design::Frame& frame : frames) by_path[frame.path] = &frame;
    std::vector<std::string> gone;
    for (const auto& [path, card] : board.cards) {
        if (std::none_of(board.list.begin(), board.list.end(), [&, name = path](const design::Card& made) { return made.path == name && !made.waiting; })) gone.push_back(path);
    }
    for (const std::string& path : gone) drop_design_card(path);
    for (const design::Card& made : board.list) {
        if (!made.waiting) refresh_design_card(made, *by_path.at(made.path), drawing);
    }
    show_design_board(true);
    lay_out_design_board(true);
    read_design_match();
}

// ---- one card ----------------------------------------------------------------------------------------------------------

void MainWindow::refresh_design_card(const design::Card& made, const design::Frame& frame, const std::map<std::string, std::string>& drawing) {
    const bool measured = frame.kind != "svg" && made.unit() != "slide";
    if (const auto old = design_board_.cards.find(frame.path); old != design_board_.cards.end() && old->second.tile.full_page != measured) drop_design_card(frame.path);
    const auto [found, fresh] = design_board_.cards.try_emplace(frame.path);
    DesignBoardCard& card = found->second;
    DesignTile& tile = card.tile;
    if (fresh) {
        tile.path = frame.path;
        tile.full_page = measured;
        tile.page_width = frame.width;
        tile.page_height = card.full = frame.height;
        auto* sheet = design_sheet(tile, frame, false);
        sheet->add_css_class("design-card");
        sheet->set_overflow(Gtk::Overflow::HIDDEN);
        // Scrolling over a card scrolls the canvas, and a click opens the frame: neither reaches the page.
        tile.clip->set_can_target(false);
        card.page = tile.clip->get_vadjustment();
        // More of the page follows: its bottom edge is shaded.
        card.more = Gtk::make_managed<Gtk::Box>();
        card.more->add_css_class("design-more");
        card.more->set_valign(Gtk::Align::END);
        card.more->set_can_target(false);
        sheet->add_overlay(*card.more);
        auto hover = Gtk::EventControllerMotion::create();
        hover->signal_enter().connect([this, path = frame.path](double, double) { glide_design_page(path, true); });
        hover->signal_leave().connect([this, path = frame.path] { glide_design_page(path, false); });
        sheet->add_controller(hover);
        add_to_design_board("card|" + frame.path, *sheet);
        card.warning = canvas_words("", "design-missing-link");
        add_to_design_board("warning|" + frame.path, *card.warning);
        card.stale = true;
    }
    if (tile.page_width != frame.width || tile.page_height != frame.height) {
        tile.page_width = frame.width;
        tile.page_height = card.full = frame.height;
    }
    tile.overlay->set_tooltip_text(frame.path + " · " + frame.size());
    const auto partial = drawing.find(frame.path);
    const bool being_drawn = partial != drawing.end();
    if (being_drawn != card.drawing || (being_drawn && !tile.progress)) {
        // Mason starts or ends this frame: the bar and the note come or go, and the page shows what there is now.
        card.drawing = being_drawn;
        card.stale = true;
        card.full = frame.height;
        if (being_drawn) {
            glide_design_page(frame.path, false);
            tile.overlay->add_css_class("design-card-drawing");
            design_drawing_parts(tile, partial->second);
        } else {
            tile.overlay->remove_css_class("design-card-drawing");
            tile.overlay->remove_overlay(*std::exchange(tile.progress, nullptr));
            tile.overlay->remove_overlay(*std::exchange(tile.note, nullptr));
        }
    } else if (being_drawn) {
        pulse_design_progress(tile.progress);
    }

    // Title above the card, then issues, state or link count. By page has only issues on a page's cards: the set has the title.
    // The row is made again only when what it says changes, so an open list of issues stays open.
    const auto& checks = design_presentation_.checks;
    const auto check = checks.find(frame.path);
    const design::FrameCheck* record = check == checks.end() ? nullptr : &check->second;
    std::string said = design::check_state(record);
    if (said == design::kChecked || said == design::kNotChecked) said.clear();
    const bool titled = !design_by_page_ || made.size.empty();
    const auto links = static_cast<size_t>(std::count_if(design_links_.begin(), design_links_.end(), [&](const design::Link& link) { return link.from == frame.path; }));
    const std::string print = made.title + "|" + said + "|" + std::to_string(links) + (titled ? "t" : "-") + (being_drawn ? "d" : "-");
    if (card.title_print != print) {
        card.title_print = print;
        const std::string key = "title|" + frame.path;
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        row->add_css_class("design-card-row");
        tile.caption = nullptr;
        if (being_drawn && titled) {
            tile.caption = canvas_words(design::drawing_label(frame.name(), design::count_lines(partial->second)), "design-caption-drawing");
            row->append(*tile.caption);
        } else {
            auto* title = canvas_words(titled ? made.title : "", "design-card-title");
            title->set_hexpand(true);
            row->append(*title);
            if (!being_drawn && record && !record->issues().empty()) row->append(*design_issues_button(frame.path, said));
            else if (titled && !said.empty()) row->append(*canvas_words(said, "design-check-none"));
            if (titled && links) row->append(*design_routes_button(frame, links));
        }
        add_to_design_board(key, *row);
    }
    std::vector<std::string> lost;
    for (const design::Link& link : design_presentation_.routes) {
        if (link.from == frame.path && link.missing) lost.push_back("⚠ " + design::missing_link_line(design::frame_name(link.to)));
    }
    card.warning->set_text(join(lost, "   "));
    card.warning->set_tooltip_text(join(lost, "\n"));
    card.warning->set_visible(!lost.empty());
    if (card.stale) {
        card.stale = false;
        load_design_tile(tile, being_drawn ? partial->second : "");
    }
}

/// The page at its full length behind a card's window onto it, and the shade when more follows.
void MainWindow::fit_design_card(DesignBoardCard& card) {
    if (card.width < 1 || card.height < 1) return;
    DesignTile& tile = card.tile;
    tile.scale = static_cast<double>(card.width) / tile.page_width;
#ifdef MASON_HAVE_WEBKIT
    // WebKit paints a scaled view up to two pixels short of its size, which left a pale line at the card's edge.
    // The page is shown that much larger, less on a small card, and the clip cuts it.
    set_frame_scale(tile.view, tile.page_width, card.full, (card.width + std::min(2.0, card.width / 70.0)) / tile.page_width);
#else
    gtk_widget_set_size_request(tile.view, card.width, std::max(1, static_cast<int>(std::lround(card.full * tile.scale))));
#endif
    tile.clip->set_size_request(card.width, card.height);
    card.more->set_visible(!card.drawing && card.full > card.height / tile.scale + 8);
}

/// §2: the page glides to its end while the pointer rests on its card, and back when it leaves.
void MainWindow::glide_design_page(const std::string& path, bool on) {
    const auto found = design_board_.cards.find(path);
    if (found == design_board_.cards.end()) return;
    DesignBoardCard& card = found->second;
    const double extra = card.full * card.tile.scale - card.height, now = card.page->get_value();
    if (on && (card.drawing || extra < 8 * card.tile.scale || !may_move())) return;
    if (!on && now < 0.5) {
        card.glide_until = 0;
        return;
    }
    card.glide_from = now;
    card.glide_to = on ? extra : 0;
    card.glide_start = g_get_monotonic_time() + (on ? static_cast<gint64>(kRestSeconds * G_USEC_PER_SEC) : 0);
    const double lasts = on ? std::max(1.2, (extra - now) / kPageSpeed) : may_move() ? kBackSeconds : 0;
    card.glide_until = card.glide_start + static_cast<gint64>(lasts * G_USEC_PER_SEC) + 1;
    move_design_board();
}

// ---- where everything goes -----------------------------------------------------------------------------------------------

void MainWindow::add_to_design_board(const std::string& key, Gtk::Widget& widget) {
    DesignBoardItem& item = design_board_.items[key];
    if (item.widget) design_board_.fixed.remove(*item.widget);
    item.widget = &widget;
    item.drawn = false;
    design_board_.fixed.put(widget, item.x, item.y);
}

void MainWindow::place_on_design_board(const std::string& key, double x, double y, int width, int height, bool glide) {
    DesignBoardItem& item = design_board_.items.at(key);
    // Whole pixels keep words sharp.
    x = std::round(x);
    y = std::round(y);
    item.widget->set_size_request(std::max(1, width), std::max(1, height));
    if (glide && item.placed) {
        item.from_x = item.x;
        item.from_y = item.y;
        // A card is laid out once, at its new size, and shown growing or shrinking from its old one.
        item.from_scale = starts_with(key, "card|") && item.width > 0 ? item.scale * item.width / width : 1;
    } else {
        item.from_x = x;
        item.from_y = y;
        item.from_scale = 1;
    }
    item.to_x = x;
    item.to_y = y;
    item.width = width;
    item.placed = true;
}

void MainWindow::lay_out_design_board(bool glide) {
    DesignBoard& board = design_board_;
    const double width = design_scroll_.get_width() > 1 ? design_scroll_.get_width() : side_.get_width() > 0 ? side_.get_width() : 720;
    const double height = design_scroll_.get_height() > 1 ? design_scroll_.get_height() : 700;
    glide = glide && may_move();
    const design::Board laid = design::board(board.list, design_by_page_, width, height, design_card_size_);
    std::set<std::string> kept;
    // What is not a card is made again only when it says something else.
    const auto part = [&](const std::string& key, const std::string& print, const std::function<Gtk::Widget*()>& make) {
        kept.insert(key);
        if (const auto found = board.items.find(key); found != board.items.end() && found->second.print == print) return;
        add_to_design_board(key, *make());
        board.items.at(key).print = print;
    };
    const bool busy = controller_.running;
    for (size_t i = 0; i < laid.heads.size(); i++) {
        const design::BoardHead& head = laid.heads[i];
        const std::string key = "head|" + head.key, count = head.count ? design::count_words(head.count, head.unit, head.of) : "", draw = busy ? "" : head.draw;
        part(key, head.title + "|" + count + "|" + draw, [&] {
            auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 9);
            auto* title = canvas_words(head.title, "design-board-head");
            title->set_valign(Gtk::Align::BASELINE);
            row->append(*title);
            if (!count.empty()) {
                auto* words = canvas_words(count, "design-board-count");
                words->set_ellipsize(Pango::EllipsizeMode::NONE);
                words->set_valign(Gtk::Align::BASELINE);
                row->append(*words);
            }
            if (!draw.empty()) {
                auto* link = Gtk::make_managed<Gtk::Button>("Draw the other " + std::to_string(head.of - head.count));
                link->add_css_class("flat");
                link->add_css_class("design-board-link");
                link->set_valign(Gtk::Align::BASELINE);
                link->signal_clicked().connect([this, draw] { Glib::signal_idle().connect_once([this, draw] { draw_missing_designs(draw, ""); }); });
                row->append(*link);
            }
            return row;
        });
        // As wide as the row leaves it, so a long name ends in … before the next heading.
        double right = width - 24;
        for (const design::BoardHead& other : laid.heads) {
            if (other.y == head.y && other.x > head.x) right = std::min(right, other.x - 12);
        }
        place_on_design_board(key, head.x, head.y, static_cast<int>(right - head.x), kHeadHeight, glide);
    }
    for (const design::BoardSlot& slot : laid.slots) {
        const std::string key = "slot|" + slot.page + "|" + slot.size, words = "Draw " + to_lower(slot.size), shown = slot.box.width >= 56 ? words : "+";
        part(key, shown + (busy ? "|busy" : ""), [&] {
            auto* button = Gtk::make_managed<Gtk::Button>(shown);
            button->add_css_class("flat");
            button->add_css_class("design-slot");
            if (auto* label = dynamic_cast<Gtk::Label*>(button->get_child())) {
                label->set_wrap(true);
                label->set_justify(Gtk::Justification::CENTER);
            }
            button->set_sensitive(!busy);
            button->set_tooltip_text(words + " · " + slot.title);
            gtk_accessible_update_property(GTK_ACCESSIBLE(button->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (words + " " + slot.title).c_str(), -1);
            button->signal_clicked().connect([this, size = slot.size, page = slot.page] { Glib::signal_idle().connect_once([this, size, page] { draw_missing_designs(size, page); }); });
            return button;
        });
        place_on_design_board(key, slot.box.x, slot.box.y, static_cast<int>(std::lround(slot.box.width)), static_cast<int>(std::lround(slot.box.height)), false);
    }
    for (size_t i = 0; i < board.list.size(); i++) {
        const design::Card& made = board.list[i];
        const design::BoardBox& box = laid.boxes[i];
        const int w = static_cast<int>(std::lround(box.width)), h = static_cast<int>(std::lround(box.height));
        if (made.waiting) {
            // §4: a page Mason has promised. It counts as no frame and opens nothing.
            const std::string key = "place|" + made.path, name = "place-title|" + made.path;
            part(key, "", [&] {
                auto* place = Gtk::make_managed<Gtk::Box>();
                place->add_css_class("design-place");
                return place;
            });
            place_on_design_board(key, box.x, box.y, w, h, false);
            if (!design_by_page_ || made.size.empty()) {
                part(name, made.title, [&] { return canvas_words(made.title, "design-card-title"); });
                place_on_design_board(name, box.x, box.y - kTitleGap, w, kTitleHeight, false);
            }
            continue;
        }
        DesignBoardCard& card = board.cards.at(made.path);
        card.width = w;
        card.height = h;
        fit_design_card(card);
        place_on_design_board("card|" + made.path, box.x, box.y, w, h, glide);
        place_on_design_board("title|" + made.path, box.x, box.y - kTitleGap, w, kTitleHeight, glide);
        place_on_design_board("warning|" + made.path, box.x, box.y + h + 2, w, 16, glide);
        for (const char* name : {"card|", "title|", "warning|"}) kept.insert(name + made.path);
    }
    for (auto item = board.items.begin(); item != board.items.end();) {
        if (kept.count(item->first)) {
            ++item;
            continue;
        }
        board.fixed.remove(*item->second.widget);
        item = board.items.erase(item);
    }
    board.fixed.set_size_request(-1, static_cast<int>(std::ceil(laid.height)) + design_look_.cover);
    board.zoom = laid.zoom;
    if (design_size_slider_) design_size_slider_->set_value(laid.zoom);
    const bool moves = std::any_of(board.items.begin(), board.items.end(), [](const auto& entry) {
        const DesignBoardItem& item = entry.second;
        return item.from_x != item.to_x || item.from_y != item.to_y || item.from_scale != 1;
    });
    board.moving_since = moves ? g_get_monotonic_time() : 0;
    if (draw_design_board(g_get_monotonic_time())) move_design_board();
}

/// Puts every part where it is at `now`. Returns true while something still moves.
bool MainWindow::draw_design_board(gint64 now) {
    DesignBoard& board = design_board_;
    const double at = board.moving_since ? eased(seconds(board.moving_since, now) / kMoveSeconds) : 1;
    for (auto& [key, item] : board.items) {
        const double x = item.from_x + (item.to_x - item.from_x) * at, y = item.from_y + (item.to_y - item.from_y) * at, scale = item.from_scale + (1 - item.from_scale) * at;
        if (item.drawn && x == item.x && y == item.y && scale == item.scale) continue;
        item.x = x;
        item.y = y;
        item.scale = scale;
        item.drawn = true;
        const graphene_point_t point = GRAPHENE_POINT_INIT(static_cast<float>(x), static_cast<float>(y));
        GskTransform* place = gsk_transform_translate(nullptr, &point);
        if (scale != 1) place = gsk_transform_scale(place, static_cast<float>(scale), static_cast<float>(scale));
        gtk_fixed_set_child_transform(board.fixed.gobj(), item.widget->gobj(), place);
        gsk_transform_unref(place);
    }
    if (at >= 1) board.moving_since = 0;
    bool moving = board.moving_since != 0;
    for (auto& [path, card] : board.cards) {
        if (!card.glide_until) continue;
        const double lasts = seconds(card.glide_start, card.glide_until), part = std::clamp(seconds(card.glide_start, now) / lasts, 0.0, 1.0);
        card.page->set_value(card.glide_from + (card.glide_to - card.glide_from) * (card.glide_to > 0 ? part : eased(part)));
        if (part >= 1) card.glide_until = 0;
        else moving = true;
    }
    return moving;
}

void MainWindow::move_design_board() {
    if (design_board_.ticking) return;
    design_board_.ticking = true;
    design_board_.fixed.add_tick_callback([this](const Glib::RefPtr<Gdk::FrameClock>&) {
        design_board_.ticking = draw_design_board(g_get_monotonic_time());
        return design_board_.ticking;
    });
}

// ---- what the user does ----------------------------------------------------------------------------------------------------

void MainWindow::set_design_card_size(double size) {
    design_card_size_ = size > 0 ? std::clamp(size, design::kSmallestCards, design::kLargestCards) : 0;
    // Cards jump while the size is dragged, and glide back to the automatic size.
    if (design_card_size_ > 0) {
        lay_out_design_board(false);
        return;
    }
    design_scroll_.get_vadjustment()->set_value(0);
    lay_out_design_board(true);
}

Gtk::Widget* MainWindow::design_size_slider() {
    design_size_slider_ = Gtk::make_managed<Gtk::Scale>(Gtk::Orientation::HORIZONTAL);
    design_size_slider_->set_range(design::kSmallestCards, design::kLargestCards);
    design_size_slider_->set_increments(2, 10);
    design_size_slider_->set_draw_value(false);
    design_size_slider_->set_size_request(96, -1);
    design_size_slider_->set_valign(Gtk::Align::CENTER);
    design_size_slider_->add_css_class("design-card-size");
    design_size_slider_->set_tooltip_text(design::kCardSize);
    gtk_accessible_update_property(GTK_ACCESSIBLE(design_size_slider_->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, design::kCardSize, -1);
    // Only what the user does: the canvas moves the slider to the size it chose without coming back here.
    design_size_slider_->signal_change_value().connect([this](Gtk::ScrollType, double value) {
        set_design_card_size(value);
        return false;
    }, false);
    return design_size_slider_;
}

/// §5: draws every page that lacks a size, or the one whose empty slot was clicked, as one request in this session.
void MainWindow::draw_missing_designs(const std::string& size, const std::string& page) {
    if (controller_.running) return;
    std::vector<design::Card> lacking = design::missing(design_board_.list, size);
    if (!page.empty()) std::erase_if(lacking, [&](const design::Card& made) { return made.page != page; });
    const std::string request = design::draw_request(design_board_.list, size, lacking);
    if (!request.empty()) controller_.send(request);
}

}  // namespace mason::app
