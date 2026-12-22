#include "discover_page.hpp"

#include <cmath>
#ifdef MASON_HAVE_WEBP
#include <webp/decode.h>
#endif

#include "discover_parts.hpp"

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
entry.dp-search > image.left { margin-right: 12px; color: @mason_muted; }
.dp-key { margin-right: 16px; padding: 2px 7px; border-radius: 5px; border: 1px solid @mason_seam; font-size: 11px; color: @mason_muted; background: @card_bg_color; }
.dp-40 { font-size: 38px; font-weight: 600; letter-spacing: -0.5px; }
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
button.dp-chip, menubutton.dp-chip > button { min-height: 30px; padding: 0 13px; border-radius: 16px; border: 1px solid @mason_seam; background: @window_bg_color; box-shadow: none; font-size: 13px; font-weight: 400; }
button.dp-chip:hover, menubutton.dp-chip > button:hover { background: alpha(@view_fg_color, 0.05); }
button.dp-chip.dp-on { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.12); font-weight: 600; }
button.dp-chip image, menubutton.dp-chip image { -gtk-icon-size: 12px; color: @mason_muted; }
.dp-panel { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 20px 23px; }
button.dp-tile { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 15px 16px; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-tile:hover { background: mix(@card_bg_color, @view_fg_color, 0.04); }
button.dp-result { background: transparent; border: 1px solid transparent; border-radius: 12px; padding: 11px 14px; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-result:hover { background: alpha(@view_fg_color, 0.04); }
button.dp-build { background: @window_bg_color; border: 1px solid @mason_seam; border-radius: 8px; padding: 9px 8px 10px 11px; box-shadow: none; font-weight: 400; font-size: 13px; }
button.dp-build:hover { background: mix(@window_bg_color, @view_fg_color, 0.04); }
button.dp-tile.dp-chosen, button.dp-result.dp-chosen, button.dp-build.dp-chosen { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.12); }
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
.dp-quiet { background: @card_bg_color; border-radius: 12px; opacity: 0.55; }
.dp-table { padding: 0; }
.dp-table > * > * > box > box { border-bottom: 1px solid alpha(@mason_seam, 0.8); }
.dp-table > * > * > box > box:last-child { border-bottom: none; }
.dp-best { font-weight: 700; color: @mason_fit_good; }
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
    if (const auto* label = dynamic_cast<Gtk::Label*>(&widget)) print += '|' + label->get_text().raw();
    if (const auto* bar = dynamic_cast<SegmentBar*>(&widget)) print += '|' + bar->print();
    for (Gtk::Widget* child = widget.get_first_child(); child; child = child->get_next_sibling()) read_widget(*child, print);
    print += '>';
}
Gtk::Widget* named_widget(Gtk::Widget& widget, const Glib::ustring& name) {
    if (widget.get_name() == name) return &widget;
    for (Gtk::Widget* child = widget.get_first_child(); child; child = child->get_next_sibling()) {
        if (Gtk::Widget* found = named_widget(*child, name)) return found;
    }
    return nullptr;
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
            for (const auto& [child, at, wide, high] : line) place(*child, at, y + (tall - high) / 2, wide, high);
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
    const MemoryReading& memory = controller_.memory;
    std::string line;
    if (memory.gpu && memory.total_bytes > 0) {
        char size[48];
        std::snprintf(size, sizeof size, ", %.0f GB %s memory", memory.total_bytes / kGiB, memory.shared ? "shared" : "graphics");
        line = short_device_name(memory.device) + size;
    }
    name_.set_text(line);
    lay_out();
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
        graphics_.set_visible(!name_.get_text().empty() && title + tabs + natural_width(name_) + 63 <= room_);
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
        hint_.set_visible(box_.get_text().empty());
        if (typing_) typed();
    });
    box_.signal_activate().connect([this] {
        wait_.disconnect();
        state_.typed = trim(box_.get_text());
        state_.start_search(true);
    });
    auto keys = Gtk::EventControllerKey::create();
    keys->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType) {
        if (key == GDK_KEY_Escape && !box_.get_text().empty()) {
            box_.set_text("");
            return true;
        }
        if (key == GDK_KEY_Down && body_) {
            if (Gtk::Widget* first = named_widget(*body_, "chosen-result")) return first->grab_focus();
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
    if (room == room_) return;
    room_ = room;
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
    wait_.disconnect();
}

void DiscoverPage::typed() {
    wait_.disconnect();
    const std::string now = box_.get_text().raw();
    const bool pasted = now.size() > before_.size() + 1;
    before_ = now;
    state_.typed = trim(now);
    // A pasted link or OWNER/NAME opens that model at once.
    if (pasted && !discover::parse(state_.typed).repository.empty()) return state_.start_search(true);
    state_.start_search(false);
    if (state_.typed.size() < 2) return;
    wait_ = Glib::signal_timeout().connect([this] {
        if (state_.at().step == Step::Search && !state_.answered() && !state_.ask().empty()) {
            state_.ask_hub();
            state_.changed.emit();
        }
        return false;
    }, 900);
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
    const DiscoverState::Spot spot = state_.at();
    const bool moved = turn_ != state_.turn;
    top_.set_visible(spot.step == Step::Home || spot.step == Step::Search);
    if (moved && state_.typed != trim(box_.get_text())) set_text(state_.typed);
    auto next = std::make_unique<Gtk::Box>(Gtk::Orientation::VERTICAL, 20);
    switch (spot.step) {
        case Step::Home: fill_day(*next); break;
        case Step::Search: fill_search(*next); break;
        case Step::Model: fill_model(*next, spot.id); break;
        case Step::Compare: fill_compare(*next, spot.ids); break;
        case Step::Made: fill_made(*next, spot); break;
    }
    std::string print;
    read_widget(*next, print);
    if (print == shown_ && body_ && !moved) return;
    shown_ = print;
    // A redraw keeps the keyboard where it was.
    Glib::ustring focused;
    if (body_ && !moved) {
        GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
        GtkWidget* focus = root ? gtk_root_get_focus(root) : nullptr;
        if (focus && gtk_widget_is_ancestor(focus, GTK_WIDGET(body_->gobj()))) focused = gtk_widget_get_name(focus);
    }
    if (body_) slot_.remove(*body_);
    body_ = std::move(next);
    slot_.append(*body_);
    if (!focused.empty()) {
        if (Gtk::Widget* same = named_widget(*body_, focused)) same->grab_focus();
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
    if (spot.step == Step::Model || spot.step == Step::Compare || spot.step == Step::Made) {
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

Gtk::Widget* DiscoverPage::fit_line(const discover::Fit& fit) const {
    const models_view::Fact fact = fit.line();
    auto* line = row(8);
    auto* dot = Gtk::make_managed<Gtk::Box>();
    dot->add_css_class("dp-fit-dot");
    dot->add_css_class(tone_class(fact.tone));
    dot->set_valign(Gtk::Align::CENTER);
    line->append(*dot);
    line->append(*label(fact.text, {"mp-small-text", "mp-strong", tone_class(fact.tone)}));
    return line;
}

Gtk::Box* DiscoverPage::panel(int spacing) const { return column(spacing, {"dp-panel"}); }

Gtk::Button* DiscoverPage::tile(Gtk::Widget& content, const std::string& name, std::function<void()> click, const char* css, bool chosen) const {
    auto* widget = Gtk::make_managed<Gtk::Button>();
    widget->set_child(content);
    widget->add_css_class(css);
    if (chosen) widget->add_css_class("dp-chosen");
    widget->set_name(name);
    accessible(*widget, name + (chosen ? ". Chosen" : ""));
    widget->signal_clicked().connect([click = std::move(click)] { soon(click); });
    return widget;
}

Gtk::Button* DiscoverPage::act(const std::string& words, std::function<void()> click, bool main, const char* icon) const {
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
    widget->set_name(words);
    accessible(*widget, words);
    widget->signal_clicked().connect([click = std::move(click)] { soon(click); });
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

Gtk::Button* DiscoverPage::get_or_use(const discover::Model& model, const discover::Fit& fit, bool main) {
    const std::string name = discover::title(model.id);
    const auto say = [&](Gtk::Button* button, const std::string& words) {
        accessible(*button, words + ". " + name);
        button->set_name(words + "|" + model.id);
        return button;
    };
    if (!fit.here.empty()) {
        if (const LocalModel* file = state_.file_here(model, fit)) {
            const std::string words = fit.here == "In use" ? "Open it" : "Use this model";
            return say(act(words, [this, path = file->path] { links_.card(path); }, main), words);
        }
    }
    if (!model.build || !fit.build) return nullptr;
    if (fit.place == discover::Place::NeedsAccess) return say(act("Needs access", [this, id = model.build->id] { open_on_hub(id); }, main), "Needs access");
    const models_view::Found found = discover::found_of(model, *fit.build);
    auto [words, can_get] = controller_.get_words(found);
    if (can_get) words = "Get, " + models_view::gb_text(found.bytes);
    Gtk::Button* get = act(words, [this, found] { controller_.fetch(found); }, main && can_get, can_get ? "folder-download-symbolic" : "");
    get->set_sensitive(can_get);
    return say(get, words);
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
    const discover::Day* known = state_.known_day();
    if (!known) {
        if (state_.problem().empty() || state_.reading()) {
            page.append(*waiting());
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
        auto* again = link("Try again", [this] { soon([this] { state_.read_day(true); }); });
        again->set_name("Try again");
        line->append(*again);
        page.append(*line);
    }
    const std::vector<Hit> all = state_.day_hits();
    std::vector<std::string> ids;
    for (const Hit& hit : all) ids.push_back(hit.model.id);
    const Name name = [titles = discover::titles(ids)](const Hit& hit) { return titles.at(hit.model.id); };
    if (const auto shown = discover::spotlight(all); !shown.empty()) page.append(*spotlight(shown, all, day, name));

    if (const auto trending = discover::trending(all, 4); !trending.empty()) {
        auto* section = column(10);
        auto* head = row(12);
        head->append(*heading("Trending this week", "dp-17"));
        auto* note = text(room_ == 0 ? "" : "One card per model. Copies and builds are grouped inside.", {"mp-muted", "dp-13"});
        note->set_hexpand(true);
        head->append(*note);
        auto* more = link("See all", [this] {
            soon([this] {
                set_text("");
                state_.show_all_trending();
            });
        });
        more->add_css_class("mp-link-13");
        more->add_css_class("mp-strong");
        more->set_name("See all");
        accessible(*more, "See all trending models");
        head->append(*more);
        section->append(*head);
        std::vector<Gtk::Widget*> cards;
        for (const Hit& hit : trending) cards.push_back(trend_card(hit, name(hit)));
        section->append(*even(room_ == 2 ? 4 : room_ == 1 ? 2 : 1, 14, cards));
        page.append(*section);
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
        }, "dp-chip");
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

Gtk::Widget* DiscoverPage::waiting() const {
    auto* all = column(16);
    all->append(*label("Reading what’s new on Hugging Face…", {"mp-muted", "dp-13"}));
    const auto quiet = [](int height) {
        auto* one = Gtk::make_managed<Gtk::Box>();
        one->add_css_class("dp-quiet");
        one->set_size_request(-1, height);
        return one;
    };
    all->append(*quiet(320));
    std::vector<Gtk::Widget*> cards;
    for (int i = 0; i < 4; i++) cards.push_back(quiet(180));
    all->append(*even(room_ == 2 ? 4 : room_ + 1, 14, cards));
    all->append(*quiet(280));
    return all;
}

Gtk::Widget* DiscoverPage::spotlight(const std::vector<Hit>& shown, const std::vector<Hit>& all, const discover::Day& day, const Name& name) {
    spotlight_ = std::min(spotlight_, shown.size() - 1);
    const Hit& hit = shown[spotlight_];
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
    for (const std::string& fact : discover::facts(hit, day, all)) {
        auto* line = row(11);
        line->append(*tick());
        line->append(*prose(fact, 0, {"dp-13"}));
        facts->append(*line);
    }
    words->append(*facts);
    auto* buttons = Gtk::make_managed<WrapRow>(10, 8);
    if (Gtk::Button* get = get_or_use(model, hit.fit, true)) buttons->append(*get);
    buttons->append(*act("See details", [this, model] { open(model); }));
    buttons->append(*act("Compare", [this, model] { state_.compare_with(model); }));
    words->append(*buttons);

    auto* dots = row(3);
    dots->set_halign(wide ? Gtk::Align::CENTER : Gtk::Align::START);
    for (size_t i = 0; i < shown.size() && shown.size() > 1; i++) {
        auto* dot = Gtk::make_managed<Gtk::Button>();
        auto* mark = Gtk::make_managed<Gtk::Box>();
        mark->set_valign(Gtk::Align::CENTER);
        dot->set_child(*mark);
        dot->add_css_class("dp-dot");
        if (i == spotlight_) dot->add_css_class("dp-on");
        dot->set_name("spotlight-" + std::to_string(i));
        accessible(*dot, name(shown[i]) + ", " + std::to_string(i + 1) + " of " + std::to_string(shown.size()) + (i == spotlight_ ? ", chosen" : ""));
        dot->signal_clicked().connect([this, i] {
            spotlight_ = i;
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
    foot->append(*fit_line(hit.fit));
    foot->append(*text(discover::count(model.downloads) + " downloads" + (made.empty() ? "" : ", " + made), {"mp-note"}));
    all->append(*foot);
    return tile(*all, name + " by " + maker + ". " + hit.fit.line().text, [this, model] { open(model); }, "dp-tile");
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
            auto* room = label(hit.fit.room > 0 ? context_label(hit.fit.room) + " context" : "", {"mp-note"});
            room->set_size_request(84, -1);
            room->set_xalign(1);
            line->append(*room);
        }
        Gtk::Button* one = tile(*line, name(hit) + ". " + score + " " + number + ". " + hit.fit.line().text, [this, model = hit.model] { open(model); }, "dp-row");
        one->set_size_request(-1, 40);
        list->append(*one);
    }
    card->append(*list);
    auto* note = prose("Scores come from each maker, for the full-size model. Smaller builds can score lower. Run Mason’s coding test to see your own.", 0, {"mp-note"});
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
        Gtk::Button* one = tile(*line, name(hit) + ". " + size + ". " + can, [this, model = hit.model] { open(model); }, "dp-row");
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
    const discover::Results found = state_.results();
    const bool asking = state_.searching() || wait_.connected();
    // What Mason read, and the order.
    auto* top = row(12);
    top->add_css_class("dp-up");
    auto* read = Gtk::make_managed<WrapRow>();
    const auto chips = discover::chips(state_.ask(), state_.maker_name(state_.ask().maker));
    if (!chips.empty()) read->append(*label("Mason read that as", {"mp-muted", "dp-13"}));
    for (const auto& [words, without] : chips) {
        read->append(*chip(words, "Remove " + words, [this, without = without] {
            discover::Ask kept = without;
            kept.name.clear();
            set_text(without.name);
            state_.search_for(kept, without.name);
        }, true, "window-close-symbolic"));
    }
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
    const size_t count = found.matches.size() + found.close.size();
    if (!state_.search_problem().empty()) {
        auto* line = row(12);
        line->append(*label(state_.search_problem() + (count > 0 ? " These are from today’s list." : ""), {"mp-tight", "dp-13"}));
        auto* again = link("Try again", [this] {
            soon([this] {
                state_.ask_hub();
                state_.changed.emit();
            });
        });
        again->add_css_class("mp-link-13");
        again->set_name("Try again");
        line->append(*again);
        page.append(*line);
    }

    std::vector<std::string> ids;
    std::vector<const Hit*> all;
    for (const auto* hits : {&found.matches, &found.close}) {
        for (const Hit& hit : *hits) {
            ids.push_back(hit.model.id);
            all.push_back(&hit);
        }
    }
    const auto titles = discover::titles(ids);
    const bool beside = room_ == 2 && !all.empty();
    const Hit* chosen = all.empty() ? nullptr : all.front();
    for (const Hit* hit : all) {
        if (hit->model.id == state_.chosen) chosen = hit;
    }
    auto* results = column(4);
    results->set_hexpand(true);
    auto* head = row(10);
    head->set_margin_start(14);
    head->set_margin_bottom(4);
    head->append(*label(found.matches.size() == 1 ? "1 model" : std::to_string(found.matches.size()) + " models", {"mp-strong", "dp-13"}));
    head->append(*label(asking ? "Looking on Hugging Face…" : "copies grouped under each one", {"mp-muted", "dp-13"}));
    results->append(*head);
    if (found.matches.empty() && !asking) {
        auto* none = prose(found.close.empty() && !state_.search_problem().empty() ? "Nothing on today’s list matches that." : found.close.empty() ? "Nothing on Hugging Face matches that. Try fewer words, or remove a filter." : "Nothing matches all of that. These come close.", 0, {"mp-muted", "dp-13"});
        none->set_margin_start(14);
        results->append(*none);
    }
    for (const Hit& hit : found.matches) results->append(*result_row(hit, titles.at(hit.model.id), beside && &hit == chosen, beside));
    if (!found.close.empty()) {
        auto* line = divider();
        line->set_margin_top(8);
        line->set_margin_bottom(6);
        results->append(*line);
        auto* close = label("Close to what you asked", {"mp-muted", "mp-strong", "dp-13"});
        close->set_margin_start(14);
        close->set_margin_bottom(4);
        results->append(*close);
        for (const Hit& hit : found.close) results->append(*result_row(hit, titles.at(hit.model.id), beside && &hit == chosen, beside));
    }
    if (!beside) {
        page.append(*results);
        return;
    }
    auto* both = row(22);
    both->append(*results);
    auto* side = preview(*chosen, titles.at(chosen->model.id), found.matches);
    side->set_size_request(500, -1);
    side->set_valign(Gtk::Align::START);
    both->append(*side);
    page.append(*both);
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
        fit = fit_line(hit.fit);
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
    Gtk::Button* one = tile(*line, name + " by " + maker + ". " + (hit.miss.empty() ? hit.fit.line().text : hit.miss) + ". " + words, [this, model, chosen, preview] {
        if (preview && !chosen) {
            state_.chosen = model.id;
            soon_refresh();
        } else {
            open(model);
        }
    }, "dp-result", chosen);
    if (chosen) one->set_name("chosen-result");
    return one;
}

Gtk::Widget* DiscoverPage::preview(const Hit& hit, const std::string& name, const std::vector<Hit>& matches) {
    const discover::Model& model = hit.model;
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
    if (Gtk::Button* get = get_or_use(model, fit, true)) head->append(*get);
    card->append(*head);
    if (!model.words.empty()) card->append(*prose(model.words, 4, {"dp-13"}));
    if (Gtk::Widget* can = abilities(model)) card->append(*can);
    card->append(*divider());
    auto* block = column(12);
    fill_fit(*block, model, fit, false);
    card->append(*block);
    const auto say = [&](const std::string& what, const std::string& words) {
        auto* part = column(4);
        part->append(*heading(what, "mp-strong"));
        part->append(*prose(words, 0, {"dp-13"}));
        card->append(*part);
    };
    if (!matches.empty() && matches.front().model.id == model.id) {
        const std::string why = discover::why_first(hit, matches, state_.ask(), state_.order, state_.known_day(), std::time(nullptr));
        if (!why.empty()) say("Why it’s first", why);
    } else if (!hit.miss.empty()) {
        say("Why it’s only close", hit.miss + ".");
    }
    auto* buttons = Gtk::make_managed<WrapRow>(10, 8);
    buttons->append(*act("See details", [this, model] { open(model); }));
    const discover::Model* used = state_.in_use();
    buttons->append(*act(used && used->id != model.id ? "Compare with " + discover::title(used->id) : "Compare", [this, model] { state_.compare_with(model); }));
    card->append(*buttons);
    return card;
}

}  // namespace mason::app
