#include "discover_page.hpp"

#include <cmath>
#include <utility>
#ifdef MASON_HAVE_WEBP
#include <webp/decode.h>
#endif

#include "discover_parts.hpp"
#include "least_used.hpp"

namespace mason::app {

using namespace parts;
using Step = DiscoverState::Step;

namespace {

void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

// Over the theme family's colours, as the rest of the Models page.
const char* const kCss = R"css(
.dp-title { font-size: 22px; font-weight: 700; }
.dp-tabs { padding: 3px; border-radius: 8px; border: 1px solid @mason_seam; background: @card_bg_color; }
button.dp-tab { min-height: 28px; padding: 0 14px; border-radius: 6px; border: 1px solid transparent; background: transparent; box-shadow: none; font-size: 13px; font-weight: 600; color: @mason_muted; }
button.dp-tab:hover { color: @window_fg_color; }
.dp-news { font-size: 12px; font-weight: 600; color: @accent_color; }
.dp-news.mp-tight { color: @mason_fit_tight; }
.mp-dot.dp-news-dot { background: @accent_color; }
button.dp-tab.dp-on { background: @window_bg_color; border-color: @mason_seam; color: @window_fg_color; }
entry.dp-search { min-height: 46px; padding: 0 16px; border-radius: 10px; font-size: 14px; background: @popover_bg_color; border: 1px solid @mason_seam; }
entry.dp-search { padding-right: 92px; }
entry.dp-search > image.left { margin-right: 12px; color: @mason_muted; }
.dp-ends { margin-right: 9px; }
.dp-ends spinner { color: @mason_muted; }
.dp-ends > button { min-width: 32px; min-height: 32px; padding: 0; border-radius: 6px; background: none; box-shadow: none; color: @mason_muted; }
.dp-ends > button:hover { background: alpha(@view_fg_color, 0.06); }
.dp-ends > button image { -gtk-icon-size: 12px; }
.dp-key { margin-right: 16px; padding: 2px 7px; border-radius: 5px; border: 1px solid @mason_seam; font-size: 11px; color: @mason_muted; background: @card_bg_color; }
.dp-38 { font-size: 38px; font-weight: 600; letter-spacing: -0.5px; }
.dp-34 { font-size: 34px; font-weight: 600; }
.dp-32 { font-size: 32px; font-weight: 700; }
.dp-30 { font-size: 30px; font-weight: 700; }
.dp-28 { font-size: 28px; font-weight: 600; }
.dp-24 { font-size: 24px; font-weight: 700; }
.dp-20 { font-size: 20px; font-weight: 700; }
.dp-17 { font-size: 17px; font-weight: 700; }
.dp-16 { font-size: 16px; font-weight: 700; }
.dp-14 { font-size: 14px; }
.dp-14b { font-size: 14px; font-weight: 700; }
.dp-13 { font-size: 13px; }
.dp-13b { font-size: 13px; font-weight: 600; }
button.dp-chip, menubutton.dp-chip > button { min-height: 30px; padding: 0 13px; border-radius: 16px; border: 1px solid @mason_seam; background: @window_bg_color; box-shadow: none; font-size: 13px; font-weight: 400; }
button.dp-chip:hover, menubutton.dp-chip > button:hover { background: alpha(@view_fg_color, 0.05); }
button.dp-chip.dp-on { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.12); font-weight: 600; }
button.dp-chip image, menubutton.dp-chip image { -gtk-icon-size: 12px; color: @mason_muted; }
.dp-panel { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 20px 23px; }
button.dp-tile { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 15px 16px; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-tile:hover { background: mix(@card_bg_color, @view_fg_color, 0.04); }
button.dp-result { background: transparent; border: 1px solid transparent; border-radius: 12px; padding: 11px 14px; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-result:hover { background: alpha(@view_fg_color, 0.04); }
button.dp-build { background: transparent; border: 1px solid transparent; border-radius: 8px; padding: 0 12px; min-height: 0; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-build:hover { background: alpha(@view_fg_color, 0.05); }
button.dp-build .mp-mono { font-size: 13px; }
.dp-build-heads { padding: 0 13px; min-height: 22px; }
.dp-builds { margin: 0 -12px; }
button.dp-tile.dp-chosen, button.dp-result.dp-chosen, button.dp-build.dp-chosen, button.dp-choice.dp-chosen { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.12); }
button.dp-choice { background: transparent; border: 1px solid @mason_seam; border-radius: 8px; padding: 11px 13px 12px 13px; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-choice:hover { background: alpha(@view_fg_color, 0.05); }
.dp-ring { min-width: 5px; min-height: 5px; border: 2px solid @accent_bg_color; border-radius: 9px; }
.dp-mark { min-width: 15px; min-height: 15px; border: 1px solid @mason_muted; border-radius: 9px; background: alpha(@view_fg_color, 0.05); }
.dp-mark.dp-on { border-color: @accent_bg_color; background: @card_bg_color; }
.dp-mark.dp-on > box { min-width: 9px; min-height: 9px; border-radius: 5px; background: @accent_bg_color; }
.dp-bar { background: alpha(@view_fg_color, 0.09); border-radius: 6px; }
.dp-trouble { background: @window_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 15px 18px 16px 18px; }
menubutton.dp-what > button { min-height: 32px; padding: 0 12px; border-radius: 8px; border: 1px solid @mason_seam; background: @card_bg_color; box-shadow: none; font-size: 13px; font-weight: 400; }
menubutton.dp-what > button:hover { background: mix(@card_bg_color, @view_fg_color, 0.05); }
menubutton.dp-what > button:checked { border-color: @accent_bg_color; }
menubutton.dp-what image { -gtk-icon-size: 15px; }
menubutton.dp-what image.dp-arrow { -gtk-icon-size: 12px; color: @mason_muted; }
popover.dp-what-fits > contents { padding: 17px 18px; border-radius: 12px; background-clip: border-box; border: 1px solid alpha(@view_fg_color, 0.16); }
.dp-up { margin-top: -6px; }
button.dp-row { background: transparent; box-shadow: none; border-radius: 8px; padding: 0 10px; margin: 0 -10px; font-weight: 400; font-size: 13px; min-height: 0; }
button.dp-row:hover { background: alpha(@view_fg_color, 0.05); }
button.dp-act { min-height: 34px; padding: 0 16px; border-radius: 8px; font-size: 13px; font-weight: 600; box-shadow: none; }
button.dp-act:not(.suggested-action) { border: 1px solid @mason_seam; background: @window_bg_color; }
button.dp-act:not(.suggested-action):hover { background: mix(@window_bg_color, @view_fg_color, 0.06); }
button.dp-act image { -gtk-icon-size: 14px; }
button.dp-dot { padding: 8px 5px; min-width: 0; min-height: 0; background: none; box-shadow: none; }
button.dp-dot > box { min-width: 7px; min-height: 7px; border-radius: 4px; background: alpha(@view_fg_color, 0.35); }
button.dp-dot.dp-on > box { min-width: 18px; background: @accent_bg_color; }
.dp-letter { background: alpha(@view_fg_color, 0.1); font-weight: 700; }
.dp-picture { background: white; }
.dp-fit-dot { min-width: 7px; min-height: 7px; border-radius: 4px; background: @mason_muted; }
.dp-fit-dot.mp-good { background: @mason_fit_good; }
.dp-fit-dot.mp-tight { background: @mason_fit_tight; }
.dp-fit-dot.mp-over { background: @mason_fit_over; }
.dp-line { min-height: 1px; background: @mason_seam; }
button.dp-icon { min-width: 24px; min-height: 24px; padding: 0; background: none; box-shadow: none; color: @mason_muted; }
button.dp-icon image, button.dp-row image { -gtk-icon-size: 12px; }
button.dp-back { background: none; box-shadow: none; padding: 3px 8px 3px 6px; margin-left: -6px; min-height: 0; color: @accent_color; font-size: 13px; font-weight: 600; }
button.dp-back image { -gtk-icon-size: 12px; }
.dp-new { background: alpha(@accent_bg_color, 0.1); border: 1px solid @mason_seam; border-radius: 10px; }
.dp-new > button.mp-list-row { padding: 0 12px; }
)css";

void style_once() {
    static bool styled = false;
    if (std::exchange(styled, true)) return;
    auto provider = Gtk::CssProvider::create();
    provider->load_from_data(kCss);
    Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
}

/// Everything a widget shows, in words: the page is drawn again only when this changes.
void read_widget(Gtk::Widget& widget, std::string& print) {
    print += '<';
    char** classes = gtk_widget_get_css_classes(widget.gobj());
    for (char** css = classes; css && *css; css++) print += std::string(*css) + ' ';
    g_strfreev(classes);
    print += widget.get_name().raw() + (widget.get_sensitive() ? "" : "|off");
    print += '|' + said_of(widget);
    if (const auto* label = dynamic_cast<Gtk::Label*>(&widget)) print += '|' + label->get_text().raw();
    if (const auto* bar = dynamic_cast<SegmentBar*>(&widget)) print += '|' + bar->print();
    if (auto* picture = dynamic_cast<Gtk::Image*>(&widget)) {
        const char* icon = gtk_image_get_icon_name(picture->gobj());
        print += '|' + (icon ? std::string(icon) : std::to_string(reinterpret_cast<uintptr_t>(gtk_image_get_paintable(picture->gobj()))));
    }
    for (Gtk::Widget* child = widget.get_first_child(); child; child = child->get_next_sibling()) read_widget(*child, print);
    print += '>';
}
std::string print_of(Gtk::Widget& widget) {
    std::string print;
    read_widget(widget, print);
    return print;
}
/// The widget with this name; one that ends in "|" is the start of a name.
Gtk::Widget* named_widget(Gtk::Widget& widget, const std::string& name) {
    const std::string own = widget.get_name().raw();
    if (own == name || (!name.empty() && name.back() == '|' && own.rfind(name, 0) == 0)) return &widget;
    for (Gtk::Widget* child = widget.get_first_child(); child; child = child->get_next_sibling()) {
        if (Gtk::Widget* found = named_widget(*child, name)) return found;
    }
    return nullptr;
}

// ---- in place ----
// When something on a page changes, the widgets that still stand for the same thing stay and take over the new words, so
// nothing blinks, the pointer keeps what it is on and the page keeps its height (docs/design/model-pages.md §2).

/// What has to be the same for a widget to take the place of another: its kind, its name (which says what a click on it
/// does), its classes and how it is laid out.
std::string shape_of(Gtk::Widget& widget) {
    std::string shape = G_OBJECT_TYPE_NAME(widget.gobj());
    char** classes = gtk_widget_get_css_classes(widget.gobj());
    std::set<std::string> sorted;
    for (char** css = classes; css && *css; css++) sorted.insert(*css);
    g_strfreev(classes);
    for (const std::string& css : sorted) shape += '.' + css;
    shape += '#' + widget.get_name().raw();
    const auto add = [&](int number) { shape += ',' + std::to_string(number); };
    int wide = 0, high = 0;
    widget.get_size_request(wide, high);
    for (const int number : {wide, high, widget.get_margin_top(), widget.get_margin_bottom(), widget.get_margin_start(), widget.get_margin_end(), static_cast<int>(widget.get_halign()), static_cast<int>(widget.get_valign()),
                             static_cast<int>(widget.get_hexpand()), static_cast<int>(widget.get_vexpand()), static_cast<int>(widget.get_sensitive()), static_cast<int>(widget.get_visible())}) add(number);
    if (auto* box = dynamic_cast<Gtk::Box*>(&widget)) {
        add(static_cast<int>(box->get_orientation()));
        add(box->get_spacing());
    }
    if (auto* label = dynamic_cast<Gtk::Label*>(&widget)) {
        for (const int number : {static_cast<int>(label->get_wrap()), static_cast<int>(label->get_ellipsize()), label->get_lines(), label->get_width_chars(), label->get_max_width_chars(), static_cast<int>(label->get_xalign() * 10)}) add(number);
    }
    return shape;
}

/// Takes a widget out of where it is and puts it somewhere else. It is held meanwhile: the last one to let go ends it.
void move_widget(Gtk::Widget& widget, const std::function<void()>& out, const std::function<void()>& in) {
    GObject* held = G_OBJECT(widget.gobj());
    g_object_ref(held);
    out();
    in();
    g_object_unref(held);
}

std::vector<Gtk::Widget*> children_of(Gtk::Widget& widget) {
    std::vector<Gtk::Widget*> children;
    for (Gtk::Widget* child = widget.get_first_child(); child; child = child->get_next_sibling()) children.push_back(child);
    return children;
}

bool settle(Gtk::Widget& now, Gtk::Widget& next);

/// The children of a row or a column, in order: the ones that are still there stay, the others come and go around them.
template <typename Rows>
void settle_rows(Rows& now, Rows& next) {
    const std::vector<Gtk::Widget*> had = children_of(now), wanted = children_of(next);
    std::vector<std::string> shapes;
    for (Gtk::Widget* child : had) shapes.push_back(shape_of(*child));
    size_t at = 0;
    Gtk::Widget* before = nullptr;
    for (Gtk::Widget* want : wanted) {
        const std::string shape = shape_of(*want);
        size_t same = at;
        while (same < had.size() && shapes[same] != shape) same++;
        if (same < had.size()) {
            // What stood between has gone.
            for (; at < same; at++) now.remove(*had[at]);
            at = same + 1;
            if (settle(*had[same], *want)) {
                before = had[same];
                continue;
            }
            now.remove(*had[same]);
        }
        move_widget(*want, [&] { next.remove(*want); }, [&] {
            if (before) want->insert_after(now, *before);
            else want->insert_at_start(now);
        });
        before = want;
    }
    for (; at < had.size(); at++) now.remove(*had[at]);
}

void settle_grid(Gtk::Grid& now, Gtk::Grid& next) {
    using Place = std::tuple<int, int, int, int>;
    const auto places = [](Gtk::Grid& grid) {
        std::map<Place, Gtk::Widget*> all;
        for (Gtk::Widget* child : children_of(grid)) {
            int left = 0, top = 0, width = 0, height = 0;
            grid.query_child(*child, left, top, width, height);
            all[{top, left, width, height}] = child;
        }
        return all;
    };
    std::map<Place, Gtk::Widget*> had = places(now);
    for (const auto& [place, want] : places(next)) {
        if (const auto own = had.find(place); own != had.end()) {
            Gtk::Widget* child = own->second;
            had.erase(own);
            if (settle(*child, *want)) continue;
            now.remove(*child);
        }
        const auto [top, left, width, height] = place;
        move_widget(*want, [&, want = want] { next.remove(*want); }, [&, want = want, top = top, left = left, width = width, height = height] { now.attach(*want, left, top, width, height); });
    }
    for (const auto& [place, child] : had) now.remove(*child);
}

/// GTK knows some of Mason's own widgets by one name, so both are asked what they are.
template <typename Kind, typename Bring>
bool both(Gtk::Widget& now, Gtk::Widget& next, const Bring& bring) {
    auto *one = dynamic_cast<Kind*>(&now), *two = dynamic_cast<Kind*>(&next);
    if (one && two) bring(*one, *two);
    return one && two;
}

/// Makes `now` show what `next` shows. False when it can't: then `next` takes its place.
bool settle(Gtk::Widget& now, Gtk::Widget& next) {
    if (shape_of(now) != shape_of(next)) return false;
    if (dynamic_cast<Gtk::MenuButton*>(&now)) return print_of(now) == print_of(next);
    if (const std::string said = said_of(next); said != said_of(now)) accessible(now, said);
    if (const Glib::ustring tip = next.get_tooltip_text(); tip != now.get_tooltip_text()) now.set_tooltip_text(tip);
    if (both<Gtk::Label>(now, next, [](auto& one, auto& two) {
            if (one.get_text() != two.get_text()) one.set_text(two.get_text());
        })) return true;
    if (both<SegmentBar>(now, next, [](auto& one, auto& two) {
            if (one.print() != two.print()) one.set_parts(two.parts());
        })) return true;
    if (both<Gtk::Button>(now, next, [](auto& one, auto& two) {
            Gtk::Widget *face = one.get_child(), *wanted = two.get_child();
            if (wanted && !(face && settle(*face, *wanted))) move_widget(*wanted, [&] { two.unset_child(); }, [&] { one.set_child(*wanted); });
        })) return true;
    if (both<WrapRow>(now, next, [](auto& one, auto& two) { settle_rows(one, two); })) return true;
    if (both<Gtk::Box>(now, next, [](auto& one, auto& two) { settle_rows(one, two); })) return true;
    if (both<Gtk::Grid>(now, next, [](auto& one, auto& two) { settle_grid(one, two); })) return true;
    return print_of(now) == print_of(next);
}

/// A picture file as a texture. Hugging Face sends WebP, which GTK itself doesn't read.
Glib::RefPtr<Gdk::Texture> read_picture(const std::string& file) {
    static std::map<std::string, Glib::RefPtr<Gdk::Texture>> kept;
    std::error_code problem;
    const std::string key = file + "|" + std::to_string(fs::last_write_time(file, problem).time_since_epoch().count());
    if (const auto known = kept.find(key); known != kept.end()) return known->second;
    Glib::RefPtr<Gdk::Texture> texture;
    try {
        const std::string bytes = read_file(file);
#ifdef MASON_HAVE_WEBP
        int width = 0, height = 0;
        const auto* data = reinterpret_cast<const uint8_t*>(bytes.data());
        if (WebPGetInfo(data, bytes.size(), &width, &height) && width > 0 && height > 0 && width <= 4096 && height <= 4096) {
            if (uint8_t* pixels = WebPDecodeRGBA(data, bytes.size(), &width, &height)) {
                const auto held = Glib::Bytes::create(pixels, static_cast<gsize>(width) * static_cast<gsize>(height) * 4);
                WebPFree(pixels);
                texture = Gdk::MemoryTexture::create(width, height, Gdk::MemoryTexture::Format::R8G8B8A8, held, static_cast<gsize>(width) * 4);
            }
        }
#endif
        if (!texture) texture = Gdk::Texture::create_from_bytes(Glib::Bytes::create(bytes.data(), bytes.size()));
    } catch (const std::exception&) {
        // The first letter stands in for it.
    }
    kept[key] = texture;
    return texture;
}

}  // namespace

void settle_lines(Gtk::Box& now, Gtk::Box& next) { settle_rows(now, next); }

// ---- widgets -------------------------------------------------------------------------------------------------------

WrapRow::WrapRow(int spacing, int line_spacing) : spacing_(spacing), line_spacing_(line_spacing) {
    set_hexpand(true);
    // A managed widget is taken apart by GTK before this object goes.
    signal_destroy().connect([this] { let_go(); });
}

WrapRow::~WrapRow() { let_go(); }

void WrapRow::let_go() {
    if (!gobj()) return;
    while (Gtk::Widget* child = get_first_child()) child->unparent();
}

void WrapRow::append(Gtk::Widget& child) { child.insert_at_end(*this); }

int WrapRow::lay_out(int width, const std::function<void(Gtk::Widget&, int, int, int, int)>& place) const {
    std::vector<std::tuple<Gtk::Widget*, int, int, int>> line;
    int x = 0, y = 0, tall = 0;
    const auto end_line = [&] {
        if (place) {
            int left = std::max(0, width - (x - spacing_)), moved = 0;
            for (const auto& [child, at, wide, high] : line) {
                const int more = child->get_hexpand() ? std::exchange(left, 0) : 0;
                place(*child, at + moved, y + (tall - high) / 2, wide + more, high);
                moved += more;
            }
        }
        line.clear();
    };
    for (auto* child = const_cast<WrapRow*>(this)->get_first_child(); child; child = child->get_next_sibling()) {
        if (!child->get_visible()) continue;
        int minimum = 0, natural = 0, skip = 0, skip2 = 0;
        child->measure(Gtk::Orientation::HORIZONTAL, -1, minimum, natural, skip, skip2);
        const int wide = std::max(minimum, std::min(natural, width));
        int high = 0, high_natural = 0;
        child->measure(Gtk::Orientation::VERTICAL, wide, high, high_natural, skip, skip2);
        if (x > 0 && x + wide > width) {
            end_line();
            y += tall + line_spacing_;
            x = tall = 0;
        }
        line.push_back({child, x, wide, high_natural});
        x += wide + spacing_;
        tall = std::max(tall, high_natural);
    }
    end_line();
    return y + tall;
}

void WrapRow::measure_vfunc(Gtk::Orientation orientation, int for_size, int& minimum, int& natural, int& minimum_baseline, int& natural_baseline) const {
    minimum_baseline = natural_baseline = -1;
    minimum = natural = 0;
    if (orientation == Gtk::Orientation::VERTICAL) {
        minimum = natural = lay_out(for_size < 0 ? G_MAXINT / 2 : for_size, nullptr);
        return;
    }
    for (auto* child = const_cast<WrapRow*>(this)->get_first_child(); child; child = child->get_next_sibling()) {
        if (!child->get_visible()) continue;
        int least = 0, own = 0, skip = 0, skip2 = 0;
        child->measure(Gtk::Orientation::HORIZONTAL, -1, least, own, skip, skip2);
        minimum = std::max(minimum, least);
        natural += (natural > 0 ? spacing_ : 0) + own;
    }
}

void WrapRow::size_allocate_vfunc(int width, int, int) {
    lay_out(width, [](Gtk::Widget& child, int x, int y, int wide, int high) { child.size_allocate(Gtk::Allocation(x, y, wide, high), -1); });
}

Gtk::Widget* maker_logo(DiscoverState& state, const std::string& maker, int size) {
    style_once();
    const std::string file = state.picture(maker), name = state.maker_name(maker);
    auto* logo = Gtk::make_managed<Gtk::Box>();
    logo->set_size_request(size, size);
    logo->set_hexpand(false);
    logo->set_halign(Gtk::Align::START);
    logo->set_valign(Gtk::Align::CENTER);
    logo->set_overflow(Gtk::Overflow::HIDDEN);
    // Rounded in proportion to its size.
    static std::set<int> sizes;
    const std::string css = "dp-logo-" + std::to_string(size);
    if (sizes.insert(size).second) {
        auto provider = Gtk::CssProvider::create();
        provider->load_from_data("." + css + " { border-radius: " + std::to_string(std::lround(size * 0.19)) + "px; font-size: " + std::to_string(std::lround(size * 0.44)) + "px; }");
        Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
    }
    logo->add_css_class(css);
    if (const auto texture = file.empty() ? Glib::RefPtr<Gdk::Texture>() : read_picture(file)) {
        logo->add_css_class("dp-picture");
        auto* picture = Gtk::make_managed<Gtk::Image>(texture);
        picture->set_pixel_size(size);
        accessible(*picture, name);
        logo->append(*picture);
        return logo;
    }
    logo->add_css_class("dp-letter");
    auto* letter = Gtk::make_managed<Gtk::Label>(name.empty() ? "?" : Glib::ustring(name).substr(0, 1).uppercase());
    letter->set_hexpand(true);
    letter->set_xalign(0.5);
    gtk_accessible_update_state(GTK_ACCESSIBLE(letter->gobj()), GTK_ACCESSIBLE_STATE_HIDDEN, TRUE, -1);
    logo->append(*letter);
    return logo;
}

namespace {
int natural_width(const Gtk::Widget& widget) {
    int least = 0, own = 0, skip = 0, skip2 = 0;
    widget.measure(Gtk::Orientation::HORIZONTAL, -1, least, own, skip, skip2);
    return own;
}
}  // namespace

ModelsTabs::ModelsTabs(Controller& controller, const std::string& page, std::function<void(const std::string&)> open, Gtk::Widget* tools)
    : Gtk::Box(Gtk::Orientation::VERTICAL, 12), controller_(controller), page_(page), tools_(tools) {
    style_once();
    title_.append(*label("Models", {"dp-title"}));
    line_.append(title_);
    row_.add_css_class("dp-tabs");
    row_.set_valign(Gtk::Align::CENTER);
    for (const auto& [to, name] : {std::pair("card", "In use"), std::pair("discover", "Discover"), std::pair("files", "Files"), std::pair("engine", "Engine")}) {
        Tab tab{to, name, Gtk::make_managed<Gtk::Button>(), label("", {"dp-news"}), column(0, {"mp-dot", "dp-news-dot"})};
        auto* words = row(7);
        words->append(*label(name));
        tab.dot->set_valign(Gtk::Align::CENTER);
        words->append(*tab.dot);
        words->append(*tab.news);
        tab.button->set_child(*words);
        tab.button->add_css_class("dp-tab");
        if (to == page) tab.button->add_css_class("dp-on");
        else tab.button->signal_clicked().connect([open, to = std::string(to)] { soon([open, to] { open(to); }); });
        row_.append(*tab.button);
        tabs_.push_back(tab);
    }
    line_.append(row_);
    line_.append(*spacer());
    if (tools_) {
        tools_->set_valign(Gtk::Align::CENTER);
        line_.append(*tools_);
    } else {
        if (page == "discover") {
            auto* face = row(9);
            what_mark_.set_valign(Gtk::Align::CENTER);
            face->append(what_mark_);
            face->append(what_line_);
            auto* arrow = Gtk::make_managed<Gtk::Image>();
            arrow->set_from_icon_name("pan-down-symbolic");
            arrow->add_css_class("dp-arrow");
            face->append(*arrow);
            what_fits_.set_child(*face);
            what_fits_.add_css_class("dp-what");
            what_fits_.set_valign(Gtk::Align::CENTER);
            auto* popover = Gtk::make_managed<Gtk::Popover>();
            popover->set_has_arrow(false);
            popover->set_halign(Gtk::Align::END);
            popover->add_css_class("dp-what-fits");
            popover->signal_show().connect([this] {
                what_open_ = true;
                fill_what_fits();
            });
            popover->signal_closed().connect([this] { what_open_ = false; });
            what_fits_.set_popover(*popover);
            what_fits_.set_visible(false);
            line_.append(what_fits_);
        }
        auto* chip = Gtk::make_managed<Gtk::Image>();
        chip->set_from_icon_name("application-x-executable-symbolic");
        chip->set_pixel_size(15);
        chip->add_css_class("mp-muted");
        graphics_.append(*chip);
        name_.add_css_class("mp-muted");
        name_.add_css_class("dp-13");
        graphics_.append(name_);
        line_.append(graphics_);
    }
    append(line_);
    refresh();
    built_ = true;
}

void ModelsTabs::refresh() {
    for (const Tab& tab : tabs_) {
        const model_panels::News news = tab.page == "files" ? model_panels::files_news(controller_.download_jobs()) : tab.page == "engine" ? model_panels::engine_news(controller_.engine_state()) : model_panels::News{};
        const std::string said = tab.name + (news.text.empty() ? "" : ", " + news.text) + (tab.page == page_ ? ", chosen" : "");
        if (tab.button->get_name().raw() == said) continue;
        tab.button->set_name(said);
        accessible(*tab.button, said);
        tab.news->set_text(news.text);
        tab.news->set_visible(!news.text.empty());
        tab.dot->set_visible(news.dot);
        if (news.warn) tab.news->add_css_class("mp-tight");
        else tab.news->remove_css_class("mp-tight");
    }
    // Where the answer would be another one with nothing else open it says what is free now; on Discover it is a button.
    std::string differs = free_;
    bool alone = false;
    // Not while the window is built: the day's list isn't worked through before anyone looks.
    if (page_ == "discover" && built_) {
        DiscoverState& state = controller_.discover_state();
        alone = state.alone();
        if (alone) differs = "Nothing else open, " + model_card::free_only(state.open_pc()->free);
        else if (state.day_differs() || state.search_differs()) differs = model_card::free_line(state.pc().free);
    }
    name_.set_text(differs.empty() ? whole_line() : differs);
    if (page_ == "discover") {
        const std::string shown = differs + (alone ? "|alone" : "");
        if (shown != what_shown_) {
            if (what_shown_.empty() || differs.empty() || alone != (what_shown_.find("|alone") != std::string::npos)) {
                while (Gtk::Widget* mark = what_mark_.get_first_child()) what_mark_.remove(*mark);
                if (alone) {
                    what_mark_.append(*ring());
                } else {
                    auto* chip = Gtk::make_managed<Gtk::Image>();
                    chip->set_from_icon_name("application-x-executable-symbolic");
                    what_mark_.append(*chip);
                }
            }
            what_shown_ = shown;
            what_line_.set_text(differs);
            accessible(what_fits_, differs + ". Show what fits");
        }
        if (what_open_) fill_what_fits();
    }
    lay_out();
}

std::string ModelsTabs::whole_line() const {
    const MemoryReading& memory = controller_.memory;
    if (!memory.gpu || memory.total_bytes <= 0) return "";
    char size[48];
    std::snprintf(size, sizeof size, ", %.0f GB %s memory", memory.total_bytes / kGiB, memory.shared ? "shared" : "graphics");
    return short_device_name(memory.device) + size;
}

void ModelsTabs::set_free(const std::string& line) {
    if (std::exchange(free_, line) != line) refresh();
}

/// "Show what fits": right now, or with nothing else open.
void ModelsTabs::fill_what_fits() {
    DiscoverState& state = controller_.discover_state();
    const discover::Pc* open = state.open_pc();
    Gtk::Popover* popover = what_fits_.get_popover();
    if (!open || !popover) return;
    auto next = std::make_unique<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
    next->set_size_request(392, -1);
    next->append(*label("Show what fits", {"dp-16"}));
    auto* choices = column(8);
    for (const bool alone : {false, true}) {
        const auto [fit, all] = state.day_fits(alone);
        const bool chosen = state.alone() == alone;
        const std::string title = alone ? "With nothing else open" : "Right now", free = model_card::free_only((alone ? *open : state.pc()).free, true);
        const std::string count = std::to_string(fit) + " of " + std::to_string(all), what = all == 1 ? "model fits" : "models fit";
        auto* line = row(12);
        line->append(*round_mark(chosen));
        auto* words = column(1);
        words->set_hexpand(true);
        words->set_valign(Gtk::Align::CENTER);
        words->append(*label(title, {"mp-strong", "dp-14"}));
        words->append(*label(free, {"mp-muted", "dp-13"}));
        line->append(*words);
        auto* right = column(0);
        right->set_valign(Gtk::Align::CENTER);
        for (Gtk::Label* one : {label(count, {"dp-17"}), label(what, {"mp-muted", "dp-13"})}) {
            one->set_xalign(1);
            right->append(*one);
        }
        line->append(*right);
        auto* button = Gtk::make_managed<Gtk::Button>();
        button->set_child(*line);
        button->add_css_class("dp-choice");
        if (chosen) button->add_css_class("dp-chosen");
        button->set_name(alone ? "what-fits-alone" : "what-fits-now");
        accessible(*button, title + ". " + free + ". " + count + " " + what + (chosen ? ". Chosen" : ""));
        button->signal_clicked().connect([this, alone] {
            what_fits_.popdown();
            soon([&state = controller_.discover_state(), alone] { state.show_alone(alone); });
        });
        choices->append(*button);
    }
    next->append(*choices);
    for (const model_card::Hold& hold : model_card::apps_hold(state.pc().room)) {
        auto* used = column(6);
        auto* line = row(12);
        auto* name = label(hold.name, {"dp-13"});
        name->set_hexpand(true);
        line->append(*name);
        line->append(*label("other apps use " + gib_text(hold.apps_gib) + " of " + models_view::gb_text(hold.total_gib * kGiB), {"mp-muted", "dp-13"}));
        used->append(*line);
        // The colour other apps have in every memory bar.
        used->append(*meter(hold.total_gib > 0 ? std::clamp(hold.apps_gib / hold.total_gib, 0.0, 1.0) : 0, 8, "", 0.32));
        next->append(*used);
    }
    auto* note = wrapped("“Nothing else open” is the least your other apps have used since Mason was installed, so Linux itself is still counted.", {"dp-13"});
    // As wide as the menu, not as wide as its text.
    note->set_width_chars(1);
    note->set_max_width_chars(1);
    next->append(*note);
    // While it is open only what changed is drawn again.
    if (auto* now = dynamic_cast<Gtk::Box*>(popover->get_child())) {
        settle_rows(*now, *next);
        return;
    }
    popover->set_child(*Gtk::manage(next.release()));
}

void ModelsTabs::set_room(int width) {
    if (width == room_) return;
    room_ = width;
    lay_out();
}

void ModelsTabs::lay_out() {
    const int tabs = natural_width(row_), title = natural_width(*title_.get_first_child()) + line_.get_spacing();
    title_.set_visible(title + tabs <= room_);
    if (!tools_) {
        const bool choice = page_ == "discover" && what_shown_.size() > 0 && title + tabs + natural_width(what_line_) + 104 <= room_;
        if (page_ == "discover" && what_fits_.get_visible() != choice) what_fits_.set_visible(choice);
        graphics_.set_visible(!choice && !name_.get_text().empty() && title + tabs + natural_width(name_) + 63 <= room_);
        return;
    }
    Gtk::Box& home = title + tabs + natural_width(*tools_) + 40 <= room_ ? line_ : static_cast<Gtk::Box&>(*this);
    if (auto* now = static_cast<Gtk::Box*>(tools_->get_parent()); now != &home) {
        now->remove(*tools_);
        home.append(*tools_);
        tools_->set_halign(&home == &line_ ? Gtk::Align::END : Gtk::Align::START);
    }
}

// ---- the page ------------------------------------------------------------------------------------------------------

DiscoverPage::DiscoverPage(Controller& controller, Links links) : Gtk::Box(Gtk::Orientation::VERTICAL), controller_(controller), state_(controller.discover_state()), links_(std::move(links)), tabs_(controller, "discover", links_.show) {
    style_once();
    auto* all = column(18);
    all->set_margin_top(22);
    all->set_margin_bottom(28);
    all->set_margin_start(24);
    all->set_margin_end(24);
    top_.append(tabs_);
    box_.set_placeholder_text("Search, or say what you need: “small, reads images, under 10 GB”");
    box_.set_icon_from_icon_name("system-search-symbolic", Gtk::Entry::IconPosition::PRIMARY);
    box_.set_icon_sensitive(Gtk::Entry::IconPosition::PRIMARY, false);
    box_.add_css_class("dp-search");
    accessible(box_, "Search models, or say what you need");
    auto* field = Gtk::make_managed<Gtk::Overlay>();
    field->set_child(box_);
    hint_.add_css_class("dp-key");
    hint_.set_halign(Gtk::Align::END);
    hint_.set_valign(Gtk::Align::CENTER);
    hint_.set_can_target(false);
    gtk_accessible_update_state(GTK_ACCESSIBLE(hint_.gobj()), GTK_ACCESSIBLE_STATE_HIDDEN, TRUE, -1);
    field->add_overlay(hint_);
    auto* ends = row(12, {"dp-ends"});
    ends->set_halign(Gtk::Align::END);
    ends->set_valign(Gtk::Align::CENTER);
    asking_.set_size_request(16, 16);
    asking_.set_valign(Gtk::Align::CENTER);
    asking_.set_can_target(false);
    accessible(asking_, "Searching Hugging Face");
    ends->append(asking_);
    clear_.set_icon_name("window-close-symbolic");
    accessible(clear_, "Clear the search");
    clear_.signal_clicked().connect([this] {
        box_.set_text("");
        box_.grab_focus();
    });
    ends->append(clear_);
    field->add_overlay(*ends);
    asking_.set_visible(false);
    clear_.set_visible(false);
    top_.append(*field);
    all->append(top_);
    all->append(slot_);
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 1164);
    adw_clamp_set_tightening_threshold(ADW_CLAMP(clamp), 1164);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(all->gobj()));
    // The page never keeps the window from getting narrower: it lays itself out again.
    scroll_.set_policy(Gtk::PolicyType::EXTERNAL, Gtk::PolicyType::AUTOMATIC);
    scroll_.set_vexpand(true);
    scroll_.set_child(*Glib::wrap(clamp));
    append(scroll_);

    // The day's list answers while typing; Hugging Face is asked after a pause or with Enter.
    box_.signal_changed().connect([this] {
        show_ends();
        if (typing_) typed();
    });
    box_.signal_activate().connect([this] {
        stop_waiting();
        state_.typed = trim(box_.get_text());
        state_.start_search(true);
    });
    auto focus = Gtk::EventControllerFocus::create();
    focus->signal_enter().connect([this] {
        in_box_ = true;
        show_ends();
    });
    focus->signal_leave().connect([this] {
        in_box_ = false;
        show_ends();
    });
    box_.add_controller(focus);
    auto keys = Gtk::EventControllerKey::create();
    keys->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType) {
        if (key == GDK_KEY_Escape && !box_.get_text().empty()) {
            box_.set_text("");
            return true;
        }
        if (key == GDK_KEY_Down && body_) {
            if (Gtk::Widget* first = named_widget(*body_, "chosen-result|")) return first->grab_focus();
        }
        return false;
    }, false);
    box_.add_controller(keys);
    // Esc goes back a step, and from the first page to the model in use.
    auto escape = Gtk::EventControllerKey::create();
    escape->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType) {
        if (key != GDK_KEY_Escape || state_.at().step == Step::Home) return false;
        if (state_.at().step == Step::Search) search("");
        else state_.back();
        return true;
    }, false);
    add_controller(escape);
    state_.changed.connect([this] { soon_refresh(); });
    scroll_.get_hadjustment()->signal_changed().connect([this] { measure_room(); });
    scroll_.get_vadjustment()->signal_value_changed().connect([this] {
        if (!following_) state_.scroll = scroll_.get_vadjustment()->get_value();
    });
}

DiscoverPage::~DiscoverPage() {
    *alive_ = false;
    wait_.disconnect();
}

void DiscoverPage::soon_refresh() {
    if (!get_mapped() || std::exchange(queued_, true)) return;
    Glib::signal_idle().connect_once([this, alive = alive_] {
        if (!*alive) return;
        queued_ = false;
        refresh();
    });
}

void DiscoverPage::measure_room() {
    const int width = static_cast<int>(scroll_.get_hadjustment()->get_page_size());
    if (width <= 1) return;
    width_ = std::min(1116, width - 48);
    soon([this, alive = alive_] { if (*alive) tabs_.set_room(width_); });
    const int room = width_ >= 900 ? 2 : width_ >= 600 ? 1 : 0;
    // Two columns need all of a wide page's left half, or a page that is one below the other.
    const bool narrow = room == 0 || (room == 2 && width_ < 1094);
    if (room == room_ && narrow == narrow_) return;
    room_ = room;
    narrow_ = narrow;
    shown_.clear();
    soon_refresh();
}

void DiscoverPage::opened() {
    state_.read_day();
    if (state_.typed != box_.get_text().raw()) set_text(state_.typed);
    refresh();
}

void DiscoverPage::set_text(const std::string& text) {
    typing_ = false;
    box_.set_text(text);
    before_ = text;
    typing_ = true;
    stop_waiting();
}

void DiscoverPage::stop_waiting() {
    wait_.disconnect();
    waiting_ = false;
}

void DiscoverPage::typed() {
    stop_waiting();
    const std::string now = box_.get_text().raw();
    const bool pasted = now.size() > before_.size() + 1;
    before_ = now;
    state_.typed = trim(now);
    // A pasted link or OWNER/NAME opens that model at once.
    if (pasted && !discover::parse(state_.typed).repository.empty()) return state_.start_search(true);
    state_.start_search(false);
    // One letter is a search only when nothing on today's list has it. A cleared box with a filter that stays is one too.
    if (state_.ask().empty() || (Glib::ustring(state_.typed).size() == 1 && !state_.groups().today.empty())) return;
    waiting_ = true;
    wait_ = Glib::signal_timeout().connect([this] {
        waiting_ = false;
        if (state_.at().step == Step::Search && !state_.answered() && !state_.ask().empty()) state_.ask_hub();
        state_.changed.emit();
        return false;
    }, 700);
}

/// The key that brings the search is only said while the box is empty and waits.
void DiscoverPage::show_ends() {
    const bool empty = box_.get_text().empty();
    hint_.set_visible(empty && !in_box_);
    clear_.set_visible(!empty);
}

void DiscoverPage::search(const std::string& text) {
    set_text(text);
    state_.search_for({}, text);
}

void DiscoverPage::focus_search() {
    if (state_.at().step != Step::Home && state_.at().step != Step::Search) state_.home();
    refresh();
    scroll_.get_vadjustment()->set_value(0);
    box_.grab_focus();
    box_.select_region(0, -1);
}

void DiscoverPage::refresh() {
    tabs_.refresh();
    if (open_menus_ > 0) return;
    controller_.measure_files();
    const DiscoverState::Spot spot = state_.at();
    const bool moved = turn_ != state_.turn;
    top_.set_visible(spot.step == Step::Home || spot.step == Step::Search);
    const bool asking = spot.step == Step::Search && searching();
    asking_.set_visible(asking);
    if (asking) asking_.start();
    else asking_.stop();
    if (moved && state_.typed != trim(box_.get_text())) set_text(state_.typed);
    auto next = std::make_unique<Gtk::Box>(Gtk::Orientation::VERTICAL, 20);
    // Parts fill the height of their own row; none stretches a short page down to the window's edge.
    next->set_vexpand(false);
    switch (spot.step) {
        case Step::Home: fill_day(*next); break;
        case Step::Search: fill_search(*next); break;
        case Step::Model: fill_model(*next, spot.id); break;
        case Step::Made: fill_made(*next, spot); break;
    }
    const std::string print = print_of(*next);
    if (print == shown_ && body_ && !moved) return;
    // Another page, or one laid out for another width, comes whole.
    const bool same = body_ && !moved && !shown_.empty();
    shown_ = print;
    // A redraw keeps the keyboard where it was.
    std::string focused;
    if (body_ && !moved) {
        GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
        GtkWidget* focus = root ? gtk_root_get_focus(root) : nullptr;
        if (focus && gtk_widget_is_ancestor(focus, GTK_WIDGET(body_->gobj()))) focused = gtk_widget_get_name(focus);
    }
    if (same) {
        settle_rows(*body_, *next);
    } else {
        if (body_) slot_.remove(*body_);
        body_ = std::move(next);
        slot_.append(*body_);
    }
    if (!focused.empty()) {
        GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
        GtkWidget* focus = root ? gtk_root_get_focus(root) : nullptr;
        const bool kept = focus && gtk_widget_is_ancestor(focus, GTK_WIDGET(body_->gobj())) && focused == gtk_widget_get_name(focus);
        if (Gtk::Widget* own = kept ? nullptr : named_widget(*body_, focused)) own->grab_focus();
    }
    if (!moved) return;
    turn_ = state_.turn;
    // Back to where the page was, once it has its height again.
    following_ = true;
    Glib::signal_timeout().connect_once([this, alive = alive_, where = state_.scroll] {
        if (!*alive) return;
        scroll_.get_vadjustment()->set_value(where);
        following_ = false;
        state_.scroll = where;
    }, 40);
    if (spot.step == Step::Model || spot.step == Step::Made) {
        if (Gtk::Widget* back = named_widget(*body_, "back")) back->grab_focus();
        if (GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj())); root && GTK_IS_WINDOW(root)) gtk_window_set_focus_visible(GTK_WINDOW(root), FALSE);
    }
}

// ---- pieces --------------------------------------------------------------------------------------------------------

Gtk::Label* DiscoverPage::text(const std::string& words, std::initializer_list<const char*> classes) const {
    Gtk::Label* widget = clipped(words, classes);
    widget->set_width_chars(1);
    return widget;
}

Gtk::Label* DiscoverPage::prose(const std::string& words, int lines, std::initializer_list<const char*> classes) const {
    Gtk::Label* widget = wrapped(words, classes);
    widget->set_valign(Gtk::Align::START);
    widget->set_width_chars(1);
    if (lines > 0) {
        widget->set_lines(lines);
        widget->set_ellipsize(Pango::EllipsizeMode::END);
    }
    return widget;
}

Gtk::Label* DiscoverPage::heading(const std::string& words, const char* size) const {
    // The role is fixed when a widget is made.
    auto* made = GTK_LABEL(g_object_new(GTK_TYPE_LABEL, "accessible-role", GTK_ACCESSIBLE_ROLE_HEADING, "label", words.c_str(), nullptr));
    Gtk::Label* widget = Glib::wrap(made);
    widget->set_manage();
    widget->set_xalign(0);
    widget->add_css_class(size);
    widget->set_ellipsize(Pango::EllipsizeMode::END);
    widget->set_tooltip_text(words);
    return widget;
}

Gtk::Widget* DiscoverPage::fit_line(const Hit& hit, const char* size, bool build) {
    const auto named = [&](const discover::Fit& fit) { return build && fit.wholly() && fit.here.empty() && !fit.checking && fit.build ? discover::build_name(*fit.build) + ", " : ""; };
    const std::optional<discover::Fit> now = state_.alone() && hit.fit.here.empty() && hit.fit.wholly() ? state_.other_fit(hit.model) : std::nullopt;
    auto* line = row(8);
    if (now) {
        line->append(*ring());
        line->append(*label(named(hit.fit) + hit.fit.word().text, {size, "mp-strong"}));
        Gtk::Label* today = text(named(*now) + replace_all(now->word().text, " context", "") + " right now", {size, "mp-muted"});
        today->set_hexpand(true);
        line->append(*today);
        return line;
    }
    const models_view::Fact fact = hit.fit.line();
    auto* dot = Gtk::make_managed<Gtk::Box>();
    dot->add_css_class("dp-fit-dot");
    dot->add_css_class(tone_class(fact.tone));
    dot->set_valign(Gtk::Align::CENTER);
    line->append(*dot);
    line->append(*label(named(hit.fit) + fact.text, {size, "mp-strong", tone_class(fact.tone)}));
    return line;
}

Gtk::Box* DiscoverPage::panel(int spacing) const { return column(spacing, {"dp-panel"}); }

Gtk::Button* DiscoverPage::tile(Gtk::Widget& content, const std::string& name, std::function<void()> click, const char* css, bool chosen, const std::string& about) const {
    auto* widget = Gtk::make_managed<Gtk::Button>();
    widget->set_child(content);
    widget->add_css_class(css);
    if (chosen) widget->add_css_class("dp-chosen");
    widget->set_name(about.empty() ? name : css + ("|" + about));
    accessible(*widget, name + (chosen ? ". Chosen" : ""));
    widget->signal_clicked().connect([click = std::move(click)] { soon(click); });
    return widget;
}

Gtk::Button* DiscoverPage::act(const std::string& words, std::function<void()> click, bool main, const char* icon, const std::string& about) const {
    auto* widget = Gtk::make_managed<Gtk::Button>();
    auto* face = row(9);
    face->set_halign(Gtk::Align::CENTER);
    if (*icon) {
        auto* picture = Gtk::make_managed<Gtk::Image>();
        picture->set_from_icon_name(icon);
        face->append(*picture);
    }
    face->append(*label(words));
    widget->set_child(*face);
    widget->add_css_class("dp-act");
    if (main) widget->add_css_class("suggested-action");
    widget->set_valign(Gtk::Align::CENTER);
    widget->set_name(words + (about.empty() ? "" : "|" + about));
    accessible(*widget, words);
    widget->signal_clicked().connect([click = std::move(click)] { soon(click); });
    return widget;
}

Gtk::Button* DiscoverPage::strong_link(const std::string& words, std::function<void()> click, const std::string& about) const {
    auto* widget = link(words, [click = std::move(click)] { soon(click); });
    widget->add_css_class("mp-link-13");
    widget->add_css_class("mp-strong");
    widget->set_halign(Gtk::Align::START);
    widget->set_name(words + (about.empty() ? "" : "|" + about));
    accessible(*widget, words);
    return widget;
}

Gtk::Button* DiscoverPage::chip(const std::string& words, const std::string& name, std::function<void()> click, bool on, const char* icon) const {
    auto* widget = Gtk::make_managed<Gtk::Button>();
    auto* face = row(8);
    face->append(*label(words));
    if (*icon) {
        auto* picture = Gtk::make_managed<Gtk::Image>();
        picture->set_from_icon_name(icon);
        face->append(*picture);
    }
    widget->set_child(*face);
    widget->add_css_class("dp-chip");
    if (on) widget->add_css_class("dp-on");
    widget->set_valign(Gtk::Align::CENTER);
    widget->set_name(name);
    accessible(*widget, name);
    widget->signal_clicked().connect([click = std::move(click)] { soon(click); });
    return widget;
}

Gtk::MenuButton* DiscoverPage::menu(Gtk::Widget& face, const std::string& name, Gtk::Widget& content, const char* css) {
    auto* widget = Gtk::make_managed<Gtk::MenuButton>();
    widget->set_child(face);
    widget->add_css_class(css);
    widget->set_valign(Gtk::Align::CENTER);
    accessible(*widget, name);
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->set_has_arrow(false);
    popover->add_css_class("mp-menu");
    popover->set_halign(Gtk::Align::END);
    auto* list = Gtk::make_managed<Gtk::ScrolledWindow>();
    list->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    list->set_propagate_natural_height(true);
    list->set_max_content_height(440);
    list->set_child(content);
    popover->set_child(*list);
    popover->signal_show().connect([this] { open_menus_++; });
    popover->signal_closed().connect([this, alive = alive_] {
        soon([this, alive] {
            if (!*alive) return;
            open_menus_ = std::max(0, open_menus_ - 1);
            refresh();
        });
    });
    widget->set_popover(*popover);
    return widget;
}

Gtk::Button* DiscoverPage::get_or_use(const discover::Model& model, const discover::Fit& fit, bool main, bool named) {
    const std::string name = discover::title(model.id);
    if (!fit.here.empty()) {
        if (const LocalModel* file = state_.file_here(model, fit)) {
            const std::string words = fit.here == "In use" ? "Open it" : "Use this model";
            Gtk::Button* use = act(words, [this, path = file->path] { links_.card(path); }, main, "", file->path);
            accessible(*use, words + ". " + name);
            return use;
        }
    }
    if (!model.build || !fit.build) return nullptr;
    if (fit.place == discover::Place::NeedsAccess) {
        Gtk::Button* ask = act("Needs access", [this, id = model.build->id] { open_on_hub(id); }, main, "", model.build->id);
        accessible(*ask, "Needs access. " + name);
        return ask;
    }
    const models_view::Found found = discover::found_of(model, *fit.build);
    const std::string build = discover::build_name(*fit.build);
    auto [words, can_get] = controller_.get_words(found);
    if (can_get) words = (named ? "Get " + build : "Get") + ", " + models_view::gb_text(found.bytes);
    Gtk::Button* get = act(words, [this, found] { controller_.fetch(found); }, main && can_get, can_get ? "folder-download-symbolic" : "", found.id + "|" + fit.build->file);
    get->set_sensitive(can_get);
    accessible(*get, words + ". " + name + " " + build);
    return get;
}

Gtk::Widget* DiscoverPage::get_part(const discover::Model& model, const discover::Fit& fit, bool wide) {
    if (model.build && fit.build && fit.here.empty()) {
        const models_view::Found found = discover::found_of(model, *fit.build);
        const std::string key = downloads::prepare(found.repository, found.build, found.companion, false).key(), build = discover::build_name(*fit.build);
        const auto part = [&](const std::string& title, const std::string& far, double fraction, const std::string& says, bool stopped, bool still) {
            auto* all = column(8);
            auto* top = row(12);
            Gtk::Label* what = text(title, {"mp-strong", "dp-13"});
            what->set_hexpand(true);
            top->append(*what);
            top->append(*label(far, {"mp-small-text", stopped ? "mp-tight" : "mp-muted"}));
            all->append(*top);
            all->append(*meter(fraction, 6, stopped ? "mason_fit_tight" : still ? "mason_muted" : "accent_bg_color"));
            if (!says.empty()) all->append(*prose(says, 0, {"mp-small-text", stopped ? "mp-tight" : "mp-muted"}));
            return all;
        };
        const auto button = [&](Gtk::Box& acts, const std::string& words, std::function<void()> click) {
            Gtk::Button* one = act(words, std::move(click), false, "", key);
            accessible(*one, words + " " + build);
            acts.append(*one);
            return one;
        };
        if (controller_.download && controller_.download->key == key) {
            const DownloadState& state = *controller_.download;
            Gtk::Box* all = part(build, progress_text(state, false), state.fraction, state.note, false, false);
            auto* acts = row(8);
            button(*acts, "Pause", [this] { controller_.pause_download(); })->set_sensitive(!state.pausing);
            button(*acts, "Cancel", [this, key] { controller_.cancel_download(key); });
            all->append(*acts);
            return all;
        }
        for (const UnfinishedDownload& item : controller_.paused_downloads) {
            if (item.key() != key) continue;
            const bool stopped = !item.problem.empty();
            const int64_t done = item.done(), total = item.total();
            Gtk::Box* all = part((stopped ? "Stopped: " : "") + build, bytes_of(done, total), total > 0 ? static_cast<double>(done) / static_cast<double>(total) : 0,
                                 item.running() ? "Downloading in another Mason window" : stopped ? item.problem : "", stopped, true);
            auto* acts = row(8);
            if (!item.running()) button(*acts, stopped ? "Retry" : "Resume", [this, key] { controller_.resume_download(key); });
            button(*acts, "Cancel", [this, key] { controller_.cancel_download(key); });
            all->append(*acts);
            return all;
        }
    }
    Gtk::Button* get = get_or_use(model, fit, true, true);
    if (get && wide) {
        get->set_size_request(-1, 38);
        get->set_hexpand(true);
    } else if (get) {
        get->set_halign(Gtk::Align::START);
    }
    return get;
}

std::string DiscoverPage::about(const discover::Model& model, bool licence, bool released) const {
    const std::string age = discover::age(model.created, std::time(nullptr));
    std::vector<std::string> said;
    for (const std::string& part : {state_.maker_name(model.maker()), discover::weight_beside(model), age.empty() ? "" : (released ? "released " : "") + age, licence ? discover::licence(model.license) : ""}) {
        if (!part.empty()) said.push_back(part);
    }
    return join(said, ", ");
}

namespace {
const char* const kTrending = "One card per model. Copies and builds are grouped inside.";
std::string made_words(const discover::Model& model, bool tunes) {
    std::vector<std::string> said;
    if (model.builds > 0) said.push_back(discover::whole(model.builds) + (model.builds == 1 ? " build" : " builds"));
    if (tunes && model.fine_tunes > 0) said.push_back(discover::whole(model.fine_tunes) + (model.fine_tunes == 1 ? " fine-tune" : " fine-tunes"));
    return join(said, ", ");
}
}  // namespace

// ---- the page of the day -------------------------------------------------------------------------------------------

void DiscoverPage::fill_day(Gtk::Box& page) {
    auto* quick = Gtk::make_managed<WrapRow>();
    quick->add_css_class("dp-up");
    for (const auto& [words, ask] : discover::quick()) {
        quick->append(*chip(words, words, [this, ask = ask] {
            set_text("");
            state_.search_for(ask, "");
        }));
    }
    page.append(*quick);
    if (Gtk::Widget* line = alone_line()) page.append(*line);
    const discover::Day* known = state_.known_day();
    if (!known) {
        if (state_.problem().empty() || state_.reading()) {
            const DiscoverState::Arriving* coming = state_.arriving();
            fill_arriving(page, coming ? coming->models : std::vector<discover::Model>{}, coming ? coming->total : 0);
            return;
        }
        auto* sorry = panel(8);
        sorry->append(*heading(state_.problem(), "dp-17"));
        sorry->append(*prose("Discover reads what is new from Hugging Face. Your own models still work.", 0, {"mp-muted", "dp-13"}));
        auto* buttons = row(8);
        buttons->set_margin_top(6);
        buttons->append(*act("Try again", [this] { state_.read_day(true); }, true));
        buttons->append(*act("Files", [this] { links_.show("files"); }));
        sorry->append(*buttons);
        page.append(*sorry);
        return;
    }
    const discover::Day day = *known;
    if (!state_.problem().empty()) {
        auto* line = row(12);
        char date[32];
        std::tm local{};
        localtime_r(&day.at, &local);
        std::strftime(date, sizeof date, "%e %b", &local);
        line->append(*label("From " + trim(date) + ". " + state_.problem(), {"mp-small-text", "mp-tight"}));
        line->append(*strong_link("Try again", [this] { state_.read_day(true); }));
        page.append(*line);
    }
    const std::vector<Hit> all = state_.day_hits();
    std::vector<std::string> ids;
    for (const Hit& hit : all) ids.push_back(hit.model.id);
    const Name name = [titles = discover::titles(ids)](const Hit& hit) { return titles.at(hit.model.id); };
    if (const auto shown = discover::spotlight(all); !shown.empty()) page.append(*spotlight(shown, all, day, name));

    if (const auto trending = discover::trending(all, 4); !trending.empty()) {
        auto* more = strong_link("See all", [this] {
            set_text("");
            state_.show_all_trending();
        });
        accessible(*more, "See all trending models");
        std::vector<Gtk::Widget*> cards;
        for (const Hit& hit : trending) cards.push_back(trend_card(hit, name(hit)));
        page.append(*trend_row(kTrending, more, cards));
    }
    const auto coding = discover::best_at_coding(all, day.coding_key);
    const auto small = discover::small_ones(all);
    Gtk::Widget* first = coding.empty() ? nullptr : coding_card(coding, day, name);
    Gtk::Widget* second = small.empty() ? nullptr : small_card(small, name);
    if (first && second && room_ == 2) {
        page.append(*shares(14, {{first, 3}, {second, 2}}));
    } else {
        for (Gtk::Widget* one : {first, second}) {
            if (one) page.append(*one);
        }
    }
    auto* makers = Gtk::make_managed<WrapRow>(10, 8);
    for (const std::string& maker : discover::makers(day)) {
        auto* face = row(9);
        face->append(*maker_logo(state_, maker, 20));
        face->append(*label(state_.maker_name(maker)));
        Gtk::Button* one = tile(*face, "Models by " + state_.maker_name(maker), [this, maker] {
            discover::Ask ask;
            ask.maker = maker;
            set_text("");
            state_.search_for(ask, "");
        }, "dp-chip", false, maker);
        makers->append(*one);
    }
    if (!makers->get_first_child()) {
        delete makers;
        return;
    }
    auto* section = box(room_ == 2 ? Gtk::Orientation::HORIZONTAL : Gtk::Orientation::VERTICAL, room_ == 2 ? 26 : 10);
    section->append(*heading("By maker", "dp-14b"));
    section->append(*makers);
    page.append(*section);
}

/// What everything here is about while Discover shows nothing else open, and the way back.
Gtk::Widget* DiscoverPage::alone_line() {
    if (!state_.alone()) return nullptr;
    auto* line = row(9);
    line->append(*ring());
    line->append(*label("Showing what fits with nothing else open.", {"mp-strong", "dp-13"}));
    std::string apps = least_used::apps_line(state_.pc().room, state_.open_pc()->room);
    if (!apps.empty() && apps.back() == '.') apps.pop_back();
    Gtk::Label* now = text(room_ == 0 ? "" : apps + " right now.", {"mp-muted", "dp-13"});
    now->set_hexpand(true);
    line->append(*now);
    line->append(*strong_link("Show right now", [this] { state_.show_alone(false); }));
    return line;
}

Gtk::Widget* DiscoverPage::trend_row(const std::string& says, Gtk::Widget* end, const std::vector<Gtk::Widget*>& cards) const {
    auto* section = column(10);
    auto* head = row(12);
    head->append(*heading("Trending this week", "dp-17"));
    Gtk::Label* note = text(room_ == 0 ? "" : says, {"mp-muted", "dp-13"});
    note->set_hexpand(true);
    head->append(*note);
    if (end) head->append(*end);
    section->append(*head);
    section->append(*even(room_ == 2 ? 4 : room_ == 1 ? 2 : 1, 14, cards));
    return section;
}

Gtk::Widget* DiscoverPage::quiet_card() const {
    auto* card = column(14, {"dp-panel", "dp-quiet-card"});
    auto* top = row(11);
    top->append(*quiet(38, 38));
    auto* title = column(8);
    title->set_valign(Gtk::Align::CENTER);
    title->append(*quiet(110));
    title->append(*quiet(74, 10));
    top->append(*title);
    card->append(*top);
    auto* words = column(8);
    words->append(*quiet());
    words->append(*quiet());
    words->append(*quiet(140));
    card->append(*words);
    auto* foot = column(12);
    foot->append(*quiet(86));
    foot->append(*quiet(130, 10));
    card->append(*foot);
    return card;
}

Gtk::Widget* DiscoverPage::quiet_spotlight() const {
    auto* card = panel(16);
    card->append(*quiet(170));
    auto* head = row(15);
    head->append(*quiet(52, 52));
    auto* title = column(10);
    title->set_valign(Gtk::Align::CENTER);
    title->append(*quiet(room_ == 0 ? 180 : 280, 24));
    title->append(*quiet(160));
    head->append(*title);
    card->append(*head);
    auto* words = column(9);
    words->append(*quiet(room_ == 2 ? 520 : -1));
    words->append(*quiet(room_ == 2 ? 420 : 200));
    card->append(*words);
    card->append(*quiet(240));
    auto* buttons = row(10);
    buttons->append(*quiet(134, 36));
    buttons->append(*quiet(104, 36));
    card->append(*buttons);
    return card;
}

void DiscoverPage::fill_arriving(Gtk::Box& page, const std::vector<discover::Model>& models, size_t total) {
    auto* line = row(13);
    line->append(*busy());
    line->append(*label(models.empty() ? "Reading today’s list on Hugging Face" : "Reading today’s list, " + std::to_string(models.size()) + " of " + std::to_string(total) + " models", {"mp-muted", "dp-13"}));
    line->append(*meter(total > 0 ? static_cast<double>(models.size()) / static_cast<double>(total) : 0, 4));
    page.append(*line);
    discover::Day day;
    day.at = std::time(nullptr);
    day.models = models;
    const std::vector<Hit> all = state_.hits_of(models);
    std::vector<std::string> ids;
    for (const Hit& hit : all) ids.push_back(hit.model.id);
    const Name name = [titles = discover::titles(ids)](const Hit& hit) { return titles.at(hit.model.id); };
    // The order may still change until all are there, so the spotlight stays on its model.
    const auto shown = discover::spotlight(all);
    page.append(shown.empty() ? *quiet_spotlight() : *spotlight(shown, all, day, name));
    std::vector<Gtk::Widget*> cards;
    for (const Hit& hit : discover::trending(all, 4)) cards.push_back(trend_card(hit, name(hit)));
    while (cards.size() < std::min<size_t>(4, total == 0 ? 4 : total)) cards.push_back(quiet_card());
    page.append(*trend_row(kTrending, nullptr, cards));
}

Gtk::Widget* DiscoverPage::spotlight(const std::vector<Hit>& shown, const std::vector<Hit>& all, const discover::Day& day, const Name& name) {
    const auto own = std::find_if(shown.begin(), shown.end(), [this](const Hit& hit) { return hit.model.id == spotlight_; });
    const Hit& hit = own == shown.end() ? shown.front() : *own;
    spotlight_ = hit.model.id;
    const discover::Model& model = hit.model;
    const bool wide = room_ == 2;
    auto* words = column(15);
    words->set_hexpand(true);
    words->append(*label("Trending now, and it fits", {"mp-accent", "mp-strong", "dp-13"}));
    auto* head = row(15);
    head->append(*maker_logo(state_, model.maker(), wide ? 52 : 44));
    auto* title = column(2);
    title->set_hexpand(true);
    title->append(*heading(name(hit), wide ? "dp-30" : "dp-24"));
    title->append(*text(about(model, false, true), {"mp-muted", "dp-13"}));
    head->append(*title);
    words->append(*head);
    if (!model.words.empty()) {
        auto* said = prose(model.words, 3, {"dp-14"});
        said->set_max_width_chars(74);
        said->set_halign(Gtk::Align::START);
        words->append(*said);
    }
    auto* facts = column(7);
    if (hit.fit.checking) {
        auto* line = row(10);
        line->append(*busy());
        line->append(*label("Checking how it fits this computer…", {"mp-muted", "dp-13"}));
        facts->append(*line);
    } else {
        facts->append(*fit_line(hit, "dp-13", true));
    }
    for (const std::string& fact : discover::facts(hit, day, all)) {
        auto* line = row(11);
        line->append(*tick());
        line->append(*prose(fact, 0, {"dp-13"}));
        facts->append(*line);
    }
    words->append(*facts);
    auto* buttons = Gtk::make_managed<WrapRow>(10, 8);
    if (Gtk::Button* get = get_or_use(model, hit.fit, true)) buttons->append(*get);
    buttons->append(*act("See details", [this, id = model.id] { open(id); }, false, "", model.id));
    words->append(*buttons);

    auto* dots = row(3);
    dots->set_halign(wide ? Gtk::Align::CENTER : Gtk::Align::START);
    for (size_t i = 0; i < shown.size() && shown.size() > 1; i++) {
        auto* dot = Gtk::make_managed<Gtk::Button>();
        auto* mark = Gtk::make_managed<Gtk::Box>();
        mark->set_valign(Gtk::Align::CENTER);
        dot->set_child(*mark);
        dot->add_css_class("dp-dot");
        const std::string id = shown[i].model.id;
        const bool on = id == hit.model.id;
        if (on) dot->add_css_class("dp-on");
        dot->set_name("spotlight|" + id);
        accessible(*dot, name(shown[i]) + ", " + std::to_string(i + 1) + " of " + std::to_string(shown.size()) + (on ? ", chosen" : ""));
        dot->signal_clicked().connect([this, id] {
            spotlight_ = id;
            soon_refresh();
        });
        dots->append(*dot);
    }
    auto* card = panel(0);
    if (!wide) {
        words->append(*dots);
        card->append(*words);
        return card;
    }
    auto* layout = row(24);
    // The words' room holds the longest of them, so the dots never move the page.
    layout->set_size_request(-1, 300);
    layout->append(*words);
    auto* right = column(0);
    right->set_size_request(300, -1);
    auto* bear = pose_picture(pose::choose_model, 210, "choosing a model");
    bear->set_vexpand(true);
    right->append(*bear);
    right->append(*dots);
    layout->append(*right);
    card->append(*layout);
    return card;
}

Gtk::Widget* DiscoverPage::trend_card(const Hit& hit, const std::string& name) {
    const discover::Model& model = hit.model;
    const std::string age = discover::age(model.created, std::time(nullptr)), made = made_words(model, false), maker = state_.maker_name(model.maker());
    auto* all = column(12);
    auto* top = row(11);
    top->append(*maker_logo(state_, model.maker(), 38));
    auto* title = column(1);
    title->set_hexpand(true);
    title->append(*text(name, {"mp-strong", "dp-14"}));
    title->append(*text(maker + (age.empty() ? "" : ", " + age), {"mp-note"}));
    top->append(*title);
    all->append(*top);
    auto* words = prose(model.words, 3, {"dp-13"});
    words->set_vexpand(true);
    all->append(*words);
    auto* foot = column(9);
    foot->append(*fit_line(hit));
    foot->append(*text(discover::count(model.downloads) + " downloads" + (made.empty() ? "" : ", " + made), {"mp-note"}));
    all->append(*foot);
    return tile(*all, name + " by " + maker + ". " + hit.fit.line().text, [this, id = model.id] { open(id); }, "dp-tile", false, model.id);
}

Gtk::Widget* DiscoverPage::coding_card(const std::vector<Hit>& hits, const discover::Day& day, const Name& name) {
    const std::string score = discover::score_name(*discover::score(hits.front().model, day.coding_key), &day);
    double most = 100;
    for (const Hit& hit : hits) most = std::max(most, discover::score(hit.model, day.coding_key)->value);
    auto* card = panel(12);
    auto* head = row(12);
    auto* title = heading("Best at coding that fits here", "dp-17");
    title->set_hexpand(true);
    head->append(*title);
    head->append(*label(score + " score", {"mp-note"}));
    card->append(*head);
    auto* list = column(0);
    const bool wide = room_ > 0;
    for (const Hit& hit : hits) {
        const double value = discover::score(hit.model, day.coding_key)->value;
        const std::string number = discover::score_text(value);
        auto* line = row(12);
        line->append(*maker_logo(state_, hit.model.maker(), 28));
        auto* who = text(name(hit), {"mp-strong"});
        if (wide) {
            who->set_valign(Gtk::Align::CENTER);
            auto* parts = shares(12, {{who, 6}, {meter(value / most), 7}});
            parts->set_valign(Gtk::Align::CENTER);
            line->append(*parts);
        } else {
            who->set_hexpand(true);
            line->append(*who);
        }
        auto* figure = label(number, {"mp-strong"});
        figure->set_size_request(36, -1);
        figure->set_xalign(1);
        line->append(*figure);
        if (wide) {
            // A guess from the size is not shown as an answer.
            auto* room = label(hit.fit.checking ? hit.fit.word().text : hit.fit.room > 0 ? context_label(hit.fit.room) + " context" : "", {"mp-note"});
            room->set_size_request(84, -1);
            room->set_xalign(1);
            line->append(*room);
        }
        Gtk::Button* one = tile(*line, name(hit) + ". " + score + " " + number + ". " + hit.fit.line().text, [this, id = hit.model.id] { open(id); }, "dp-row", false, "coding|" + hit.model.id);
        one->set_size_request(-1, 40);
        list->append(*one);
    }
    card->append(*list);
    auto* note = prose("Scores come from each maker, for the full-size model. Smaller builds can score lower.", 0, {"mp-note"});
    note->set_vexpand(true);
    note->set_valign(Gtk::Align::END);
    card->append(*note);
    return card;
}

Gtk::Widget* DiscoverPage::small_card(const std::vector<Hit>& hits, const Name& name) {
    auto* card = panel(12);
    card->append(*heading("Small and quick", "dp-17"));
    auto* list = column(4);
    for (const Hit& hit : hits) {
        const std::string can = discover::sentence(discover::can_do(hit.model)), size = models_view::gb_text(hit.fit.bytes);
        auto* line = row(12);
        line->append(*maker_logo(state_, hit.model.maker(), 36));
        auto* words = column(1);
        words->set_hexpand(true);
        words->set_valign(Gtk::Align::CENTER);
        words->append(*text(name(hit), {"mp-strong"}));
        words->append(*text(can.empty() ? about(hit.model) : can, {"mp-note"}));
        line->append(*words);
        line->append(*label(size, {"mp-muted"}));
        Gtk::Button* one = tile(*line, name(hit) + ". " + size + ". " + can, [this, id = hit.model.id] { open(id); }, "dp-row", false, "small|" + hit.model.id);
        one->set_size_request(-1, 54);
        list->append(*one);
    }
    card->append(*list);
    return card;
}

// ---- search --------------------------------------------------------------------------------------------------------

void DiscoverPage::fill_search(Gtk::Box& page) {
    using discover::Order;
    static const std::pair<Order, const char*> orders[] = {
        {Order::BestMatch, "Fits here first, then the coding score"}, {Order::Trending, "What people look at this week"}, {Order::Newest, "Latest release first"},
        {Order::MostDownloaded, "Over the last month"}, {Order::Smallest, "Smallest download first"}};
    const DiscoverState::Groups found = state_.groups();
    const bool asking = searching(), failed = !asking && !state_.search_problem().empty();
    // What Mason read, and the order.
    auto* top = row(12);
    top->add_css_class("dp-up");
    auto* read = Gtk::make_managed<WrapRow>();
    const auto chips = discover::chips(state_.ask(), state_.maker_name(state_.ask().maker));
    for (const auto& [words, without] : chips) read->append(*chip(words, "Remove " + words, [this, words = words] { search_without(words); }, true, "window-close-symbolic"));
    top->append(*read);
    auto* sorted = row(8);
    sorted->set_valign(Gtk::Align::START);
    if (room_ > 0) sorted->append(*label("Sorted by", {"mp-muted", "dp-13"}));
    auto* face = row(8);
    face->append(*label(discover::order_name(state_.order)));
    auto* arrow = Gtk::make_managed<Gtk::Image>();
    arrow->set_from_icon_name("pan-down-symbolic");
    face->append(*arrow);
    auto* list = column(2);
    list->set_size_request(270, -1);
    Gtk::MenuButton* sort = menu(*face, std::string("Sorted by ") + discover::order_name(state_.order), *list, "dp-chip");
    for (const auto& [order, hint] : orders) {
        auto* words = column(1);
        words->append(*label(discover::order_name(order), {"mp-strong"}));
        words->append(*label(hint, {"mp-small-text", "mp-muted"}));
        auto* item = tile(*words, std::string(discover::order_name(order)) + ". " + hint, [this, order = order] {
            state_.order = order;
            state_.chosen.clear();
            soon_refresh();
        }, "mp-menu-row");
        if (order == state_.order) item->add_css_class("mp-chosen");
        item->signal_clicked().connect([sort] { sort->popdown(); });
        list->append(*item);
    }
    sorted->append(*sort);
    top->append(*sorted);
    page.append(*top);
    if (Gtk::Widget* line = alone_line()) page.append(*line);
    // "Nothing found" is an answer: it is only said after one (docs/design/model-pages.md §3).
    if (found.size() == 0 && !asking && !failed) {
        if (state_.answered()) fill_nothing(page);
        return;
    }

    const std::vector<Hit> all = found.all();
    std::vector<std::string> ids;
    for (const Hit& hit : all) ids.push_back(hit.model.id);
    const auto titles = discover::titles(ids);
    const bool beside = room_ == 2 && !all.empty();
    const Hit* chosen = all.empty() ? nullptr : &all.front();
    for (const Hit& hit : all) {
        if (hit.model.id == state_.chosen) chosen = &hit;
    }
    auto* results = column(4);
    results->set_hexpand(true);
    results->set_valign(Gtk::Align::START);
    const auto head = [&](const std::string& title, Gtk::Widget* says) {
        auto* line = row(10);
        line->set_margin_start(14);
        line->set_margin_top(results->get_first_child() ? 20 : 0);
        line->set_margin_bottom(6);
        line->append(*heading(title, "dp-13b"));
        if (says) line->append(*says);
        results->append(*line);
    };
    const auto count = [](size_t number) { return label(number == 1 ? "1 model" : std::to_string(number) + " models", {"mp-muted", "dp-13"}); };
    const auto rows = [&](const std::vector<Hit>& hits) {
        for (const Hit& hit : hits) results->append(*result_row(hit, titles.at(hit.model.id), beside && chosen && hit.model.id == chosen->model.id, beside));
    };
    if (!found.today.empty()) {
        head("On today’s list", count(found.today.size()));
        rows(found.today);
    }
    // Hugging Face's answer comes under it: nothing above moves.
    if (asking) {
        auto* says = row(9);
        says->append(*busy(12));
        says->append(*label("Searching…", {"mp-muted", "dp-13"}));
        head("More on Hugging Face", says);
        for (const auto& [name, words] : {std::pair(147, 380), std::pair(120, 346), std::pair(164, 363)}) {
            auto* line = row(13);
            line->set_margin_start(14);
            line->set_margin_end(14);
            line->set_margin_top(12);
            line->set_margin_bottom(12);
            line->append(*quiet(40, 40));
            auto* parts = column(9);
            parts->set_hexpand(true);
            parts->append(*quiet(name));
            parts->append(*quiet(room_ == 0 ? name : words, 11));
            parts->append(*quiet(120, 10));
            line->append(*parts);
            line->append(*quiet(64));
            results->append(*line);
        }
    } else if (failed) {
        head("More on Hugging Face", nullptr);
        std::string problem = state_.search_problem();
        while (!problem.empty() && problem.back() == '.') problem.pop_back();
        Gtk::Button* again = act("Try again", [this] {
            state_.ask_hub();
            state_.changed.emit();
        }, false, "view-refresh-symbolic");
        accessible(*again, "Search Hugging Face again");
        results->append(*trouble(problem, found.today.empty() ? "Mason couldn’t look any further than today’s list." : "There may be more models with this name. The ones above are from today’s list.", *again));
    } else if (!found.more.empty()) {
        head("More on Hugging Face", count(found.more.size()));
        rows(found.more);
    }
    if (!found.close.empty() && !asking) {
        if (found.today.empty() && found.more.empty() && !failed) {
            Gtk::Label* none = prose("Nothing matches all of that. These come close.", 0, {"mp-muted", "dp-13"});
            none->set_margin_start(14);
            none->set_margin_top(6);
            none->set_margin_bottom(6);
            results->append(*none);
        }
        head("Close to what you asked", nullptr);
        rows(found.close);
    }
    if (!beside) {
        page.append(*results);
        return;
    }
    learn_preview(chosen->model.id);
    auto* both = row(20);
    both->append(*results);
    Gtk::Widget* side = preview(*chosen, titles.at(chosen->model.id));
    side->set_size_request(500, -1);
    side->set_valign(Gtk::Align::START);
    both->append(*side);
    page.append(*both);
}

void DiscoverPage::search_without(const std::string& chip) {
    // The filters may have changed since the chip was drawn.
    for (const auto& [words, without] : discover::chips(state_.ask(), state_.maker_name(state_.ask().maker))) {
        if (words != chip) continue;
        discover::Ask kept = without;
        kept.name.clear();
        kept.repository.clear();
        const std::string name = without.name;
        set_text(name);
        state_.search_for(kept, name);
        return;
    }
}

void DiscoverPage::fill_nothing(Gtk::Box& page) {
    const discover::Ask& ask = state_.ask();
    const auto chips = discover::chips(ask, state_.maker_name(ask.maker));
    const std::string asked = ask.repository.empty() ? ask.name : ask.repository;
    auto* acts = Gtk::make_managed<WrapRow>(10, 8);
    acts->set_margin_top(6);
    acts->append(*act("Clear the search", [this] {
        set_text("");
        state_.search_for({}, "");
    }));
    if (!asked.empty() && chips.size() == 1) {
        acts->append(*act("Search without “" + chips.front().first + "”", [this, words = chips.front().first] { search_without(words); }));
    } else if (!asked.empty() && chips.size() > 1) {
        acts->append(*act("Search without the filters", [this] {
            const std::string name = state_.ask().name;
            set_text(name);
            state_.search_for({}, name);
        }));
    }
    auto* words = column(8);
    words->set_hexpand(true);
    words->set_valign(Gtk::Align::CENTER);
    words->append(*heading(asked.empty() ? "No model has all of that" : "No model is called “" + asked + "”", "dp-20"));
    words->append(*prose(asked.empty() ? "Mason looked at today’s list and what is trending on Hugging Face." : "Mason searched today’s list and all of Hugging Face. Check the spelling, or search with fewer words.", 0, {"mp-muted", "dp-13"}));
    words->append(*acts);
    auto* card = row(28, {"dp-panel"});
    if (room_ > 0) {
        auto* bear = pose_picture(pose::reading, 148, "looking for it");
        bear->set_valign(Gtk::Align::CENTER);
        card->append(*bear);
    }
    card->append(*words);
    page.append(*card);
    const discover::Day* day = state_.known_day();
    if (!day) return;
    std::vector<std::string> ids;
    for (const discover::Model& model : day->models) ids.push_back(model.id);
    const auto titles = discover::titles(ids);
    std::vector<Gtk::Widget*> cards;
    for (const Hit& hit : discover::trending(state_.day_hits(), 4)) cards.push_back(trend_card(hit, titles.at(hit.model.id)));
    if (!cards.empty()) page.append(*trend_row("While you’re here", nullptr, cards));
}

void DiscoverPage::learn_preview(const std::string& id) {
    if (std::exchange(previewed_, id) == id) return;
    Glib::signal_timeout().connect_once([this, alive = alive_, id] {
        if (!*alive || previewed_ != id || state_.at().step != Step::Search) return;
        if (const discover::Model* model = state_.model_of(id); model && !model->unread) state_.learn_builds(discover::Model(*model));
    }, 800);
}

Gtk::Widget* DiscoverPage::result_row(const Hit& hit, const std::string& name, bool chosen, bool preview) {
    const discover::Model& model = hit.model;
    const std::string words = model.words.empty() ? discover::sentence(discover::can_do(model)) : model.words, maker = state_.maker_name(model.maker());
    auto* line = row(13);
    auto* logo = maker_logo(state_, model.maker(), 40);
    logo->set_valign(Gtk::Align::START);
    line->append(*logo);
    auto* about = column(2);
    about->set_hexpand(true);
    auto* title = row(9);
    auto* who = clipped(name, {"mp-strong", "dp-14"});
    title->append(*who);
    title->append(*text(maker, {"mp-note"}));
    title->get_last_child()->set_hexpand(true);
    about->append(*title);
    about->append(*text(words, {"dp-13"}));
    about->append(*text(made_words(model, true), {"mp-note"}));
    line->append(*about);
    auto* right = column(3);
    right->set_valign(Gtk::Align::START);
    auto* size = label(hit.fit.build ? models_view::gb_text(hit.fit.bytes) : "", {"mp-strong", "dp-13"});
    size->set_xalign(1);
    right->append(*size);
    Gtk::Widget* fit = nullptr;
    if (hit.miss.empty()) {
        fit = fit_line(hit);
    } else {
        auto* miss = row(8);
        auto* dot = Gtk::make_managed<Gtk::Box>();
        dot->add_css_class("dp-fit-dot");
        dot->add_css_class("mp-tight");
        dot->set_valign(Gtk::Align::CENTER);
        miss->append(*dot);
        auto* why = clipped(hit.miss, {"mp-small-text", "mp-strong", "mp-tight"});
        why->set_max_width_chars(34);
        miss->append(*why);
        fit = miss;
    }
    fit->set_halign(Gtk::Align::END);
    right->append(*fit);
    line->append(*right);
    Gtk::Button* one = tile(*line, name + " by " + maker + ". " + (hit.miss.empty() ? hit.fit.line().text : hit.miss) + ". " + words, [this, id = model.id, chosen, preview] {
        if (preview && !chosen) {
            state_.chosen = id;
            soon_refresh();
        } else {
            open(id);
        }
    }, "dp-result", chosen, model.id);
    // Down from the search box leads to it.
    if (chosen) one->set_name("chosen-result|" + model.id);
    return one;
}

Gtk::Widget* DiscoverPage::preview(const Hit& hit, const std::string& name) {
    const discover::Model model = state_.with_here(hit.model);
    auto* card = panel(16);
    const discover::Fit fit = state_.picked_fit(model, &state_.ask());
    auto* head = row(13);
    head->append(*maker_logo(state_, model.maker(), 46));
    auto* title = column(2);
    title->set_hexpand(true);
    title->append(*heading(name, "dp-20"));
    discover::Model ageless = model;
    ageless.created.reset();
    title->append(*text(about(ageless, true), {"mp-muted", "dp-13"}));
    head->append(*title);
    card->append(*head);
    if (Gtk::Widget* can = abilities(model)) card->append(*can);
    card->append(*divider());
    auto* buttons = Gtk::make_managed<WrapRow>(10, 8);
    if (model.unread) {
        card->append(state_.reading_model(model.id) ? *builds_reading(state_, model.id, 34) : *builds_unread(state_, model.id));
    } else if (!fit.build) {
        card->append(*no_build());
    } else {
        card->append(*fit_words(model, fit, false));
        auto* choose = column(8);
        auto* top = row(12);
        Gtk::Label* what = heading("Choose a build", "dp-13b");
        what->set_hexpand(true);
        top->append(*what);
        if (const size_t count = discover::runnable(model.build).size(); count > 1) {
            top->append(*strong_link("All " + std::to_string(count) + " builds", [this, id = model.id] {
                state_.show_all_builds(id, true);
                open(id);
            }, model.id));
        }
        choose->append(*top);
        Gtk::Box* list = build_list(state_, model, fit.build->file, false, 34, [this, id = model.id](const HubBuild& build) {
            if (const discover::Model* now = state_.model_of(id)) state_.pick(*now, build);
        }, BuildsIn::Narrow);
        list->add_css_class("dp-builds");
        choose->append(*list);
        card->append(*choose);
        if (Gtk::Widget* get = get_part(model, fit, false)) {
            if (dynamic_cast<Gtk::Button*>(get)) buttons->append(*get);
            else card->append(*get);
        }
    }
    if (!hit.miss.empty()) {
        auto* part = column(4);
        part->append(*heading("Why it’s only close", "dp-13b"));
        part->append(*prose(hit.miss + ".", 0, {"dp-13"}));
        card->append(*part);
    }
    buttons->append(*act("See details", [this, id = model.id] { open(id); }, false, "", model.id));
    card->append(*buttons);
    return card;
}

}  // namespace mason::app
