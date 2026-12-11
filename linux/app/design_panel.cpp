// The Design tab of the side panel (docs/design/design-tools.md §4, boards A–D): the canvas of frames in design/,
// comments, Edit text, Knobs, Variants, Export and Build it, and the thread's Drew N frames and design system cards.
// Every part reads the one design state of the project (core/design.hpp); none keeps its own copy.
#include "window.hpp"

#include "browser.hpp"
#include "design.hpp"
#include "visuals.hpp"

#include <cmath>
#include <regex>
#include <sstream>
#include <thread>
#include <tuple>

#ifdef MASON_HAVE_WEBKIT
#include <webkit/webkit.h>
#endif

namespace mason::app {

#ifdef MASON_HAVE_WEBKIT
GtkWidget* project_web_view(WebKitUserContentManager* manager);
#endif

namespace {

Gtk::Label* design_words(const std::string& text, const char* css) {
    auto* made = Gtk::make_managed<Gtk::Label>(text);
    made->set_xalign(0);
    if (css && *css) made->add_css_class(css);
    return made;
}

/// Phone frames are narrower than 600 px; Desktop is the rest.
bool shown_by(const design::Frame& frame, const std::string& filter) {
    if (filter == "desktop") return frame.width >= 600;
    if (filter == "phone") return frame.width < 600;
    return true;
}

std::string json_text(const std::string& text) { return json(text).dump(); }

std::string plural(size_t n, const char* one, const char* many) { return std::to_string(n) + " " + (n == 1 ? one : many); }

/// Put aside before a redraw and put back after it, so a frame keeps its scroll position.
const char* const kSaveScroll = "try { sessionStorage.setItem('__masonScroll', scrollX + ',' + scrollY); } catch (e) {}";
const char* const kRestoreScroll = "try { const at = (sessionStorage.getItem('__masonScroll') || '').split(','); if (at.length === 2) scrollTo(+at[0], +at[1]); } catch (e) {}";

/// What a click does inside a frame: in Comment mode it names the element and where it is; in Edit text mode the
/// text under the pointer becomes editable and the change is posted when it loses focus. Installed once per page.
const char* const kDesignScript = R"JS(
(function (mode) {
  if (window.__masonDesign) { window.__masonDesign.mode = mode; document.documentElement.style.cursor = mode === 'comment' ? 'crosshair' : ''; return; }
  const state = window.__masonDesign = { mode };
  document.documentElement.style.cursor = mode === 'comment' ? 'crosshair' : '';
  const post = (message) => window.webkit.messageHandlers.masonDesign.postMessage(JSON.stringify(message));
  const selector = (element) => {
    if (element.id) return '#' + CSS.escape(element.id);
    const parts = [];
    while (element && element.nodeType === 1 && element !== document.body && parts.length < 4) {
      let part = element.tagName.toLowerCase();
      if (element.classList.length) part += '.' + Array.from(element.classList).slice(0, 2).map((name) => CSS.escape(name)).join('.');
      const parent = element.parentElement;
      if (parent) {
        const same = Array.from(parent.children).filter((child) => child.tagName === element.tagName);
        if (same.length > 1) part += ':nth-of-type(' + (same.indexOf(element) + 1) + ')';
      }
      parts.unshift(part);
      if (element.id) break;
      element = parent;
    }
    return parts.join(' > ') || 'body';
  };
  const names = { h1: 'the heading', h2: 'the heading', h3: 'the heading', h4: 'the heading', button: 'the button', a: 'the link', img: 'the picture', p: 'the paragraph', nav: 'the navigation', header: 'the header', footer: 'the footer', input: 'the field', li: 'the list item', section: 'the section' };
  const describe = (element) => {
    const text = (element.innerText || '').trim().replace(/\s+/g, ' ');
    const tag = element.tagName.toLowerCase();
    const name = names[tag] || 'the ' + tag;
    return text && text.length <= 40 ? name + ' "' + text + '"' : name;
  };
  document.addEventListener('click', (event) => {
    const element = event.target;
    if (!(element instanceof Element)) return;
    if (state.mode === 'comment') {
      event.preventDefault(); event.stopPropagation();
      post({ kind: 'comment', selector: selector(element), text: (element.innerText || '').trim().slice(0, 80), description: describe(element), x: Math.round(event.pageX), y: Math.round(event.pageY) });
    } else if (state.mode === 'text' && !element.isContentEditable && element.children.length === 0 && (element.innerText || '').trim()) {
      event.preventDefault(); event.stopPropagation();
      const before = element.innerText;
      element.contentEditable = 'true';
      element.focus();
      element.addEventListener('blur', () => {
        element.contentEditable = 'false';
        if (element.innerText !== before) post({ kind: 'text', before, after: element.innerText });
      }, { once: true });
    }
  }, true);
  document.addEventListener('keydown', (event) => {
    const active = document.activeElement;
    if (state.mode === 'text' && active && active.isContentEditable && event.key === 'Enter' && !event.shiftKey) { event.preventDefault(); active.blur(); }
  }, true);
})(MODE);
)JS";

}  // namespace

// ---- opening the tab -------------------------------------------------------------------------------------------

void MainWindow::open_design(const std::string& frame) {
    design_focus_ = frame;
    if (design::DesignState* state = controller_.design_state()) {
        if (!frame.empty()) {
            const auto now = state->now();
            const design::Frame* found = now->find(frame);
            design_focus_ = found ? found->path : "";
        }
        state->set_focus(design_focus_);
    }
    design_shown_.clear();
    open_panel("design");
    // The panel's width is known once it is shown: the frames are laid out for it then.
    relayout_design();
}

void MainWindow::relayout_design() {
    design_relayout_.disconnect();
    design_relayout_ = Glib::signal_timeout().connect([this] {
        if (changes_toggle_.get_active() && panel_ == "design") refresh_design();
        return false;
    }, 250);
}

void MainWindow::build_design() {
    design_.add_css_class("design-panel");
    design_scroll_.set_vexpand(true);
    design_scroll_.set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::AUTOMATIC);
    design_scroll_.set_child(design_canvas_);
    design_canvas_.set_margin(12);
    design_.append(design_row_);
    design_.append(design_scroll_);
    design_.append(design_hint_);
    design_row_.add_css_class("design-row");
    design_hint_.add_css_class("review-hint");
    design_hint_.set_xalign(0);
    design_hint_.set_ellipsize(Pango::EllipsizeMode::END);
    // Ctrl+wheel zooms; F fits.
    auto scroll = Gtk::EventControllerScroll::create();
    scroll->set_flags(Gtk::EventControllerScroll::Flags::VERTICAL);
    scroll->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    scroll->signal_scroll().connect([this, controller = scroll.get()](double, double dy) {
        if ((controller->get_current_event_state() & Gdk::ModifierType::CONTROL_MASK) != Gdk::ModifierType::CONTROL_MASK) return false;
        const double now = design_zoom_ > 0 ? design_zoom_ : design_fit_;
        design_zoom_ = std::clamp(now * (dy < 0 ? 1.1 : 1 / 1.1), 0.1, 2.0);
        Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
        return true;
    }, false);
    design_.add_controller(scroll);
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) {
        if ((key == GDK_KEY_f || key == GDK_KEY_F) && (state & (Gdk::ModifierType::CONTROL_MASK | Gdk::ModifierType::ALT_MASK)) == Gdk::ModifierType{}) {
            design_zoom_ = 0;
            Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
            return true;
        }
        return false;
    }, false);
    design_.add_controller(keys);
    controller_.design_changed.connect([this](const std::vector<std::string>& paths) { design_files_changed(paths); });

    // The Variants ask sits over the message box like the other asks.
    design_ask_.add_css_class("asks-panel");
    design_ask_.set_visible(false);
    // The × on the comments chip drops every design comment (and so every pin).
    design_chip_clear_.set_label("×");
    design_chip_clear_.add_css_class("flat");
    design_chip_clear_.add_css_class("asks-close");
    design_chip_clear_.set_tooltip_text("Remove these comments");
    design_chip_clear_.set_visible(false);
    design_chip_clear_.signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            const Session* session = controller_.session();
            if (!session) return;
            for (const ReviewComment& item : design::comments(*session)) controller_.remove_comment(item.id);
        });
    });
}

// ---- the panel -----------------------------------------------------------------------------------------------

void MainWindow::refresh_design() {
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session) {
        clear(design_canvas_);
        design_shown_.clear();
        return;
    }
    const auto snapshot = state->now();
    if (!design_focus_.empty() && !snapshot->find(design_focus_)) design_focus_.clear();
    const std::map<std::string, std::string> drawing = state->drawing();
    const std::vector<design::VariantRun> runs = state->variants();
    const std::vector<ReviewComment> comments = design::comments(*session);
    std::string print = session->id + "|" + design_focus_ + "|" + design_filter_ + "|" + design_tool_ + "|" + std::to_string(design_zoom_) + "|" +
                        std::to_string(side_.get_width()) + "|" + (design_export_open_ ? "x" : "-") + (snapshot->system ? snapshot->system->name : "") + "|";
    for (const design::Frame& frame : snapshot->frames) print += frame.path + ":" + frame.size() + ",";
    print += "|";
    for (const auto& [path, partial] : drawing) print += path + (partial.empty() ? "" : "+") + ",";
    print += "|";
    for (const design::VariantRun& run : runs) print += run.file + run.state + ",";
    for (const ReviewComment& item : comments) print += item.id;
    for (const ReviewComment& item : controller_.answering_pins) print += item.id;
    if (print == design_shown_) return;
    design_shown_ = print;
    design_tiles_.clear();
    clear(design_row_);
    clear(design_canvas_);

    // The second row: All frames · Desktop · Phone, or ‹ All frames and the frame's name; the tools; the zoom.
    const design::Frame* focused = design_focus_.empty() ? nullptr : snapshot->find(design_focus_);
    if (focused) {
        auto* back = Gtk::make_managed<Gtk::Button>("‹ All frames");
        back->add_css_class("flat");
        back->add_css_class("panel-tab");
        back->set_tooltip_text("Back to every frame");
        back->signal_clicked().connect([this] {
            Glib::signal_idle().connect_once([this] {
                design_focus_.clear();
                design_tool_.clear();
                if (design::DesignState* now = controller_.design_state()) now->set_focus("");
                design_shown_.clear();
                refresh_design();
            });
        });
        design_row_.append(*back);
        auto* name = design_words(focused->name(), "design-frame-name");
        name->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
        design_row_.append(*name);
    } else {
        auto* segments = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
        segments->add_css_class("segmented");
        for (const auto& [key, text] : std::vector<std::pair<std::string, std::string>>{{"all", "All frames"}, {"desktop", "Desktop"}, {"phone", "Phone"}}) {
            auto* button = Gtk::make_managed<Gtk::ToggleButton>(text);
            button->add_css_class("segment");
            button->set_active(design_filter_ == key);
            button->signal_clicked().connect([this, key] {
                design_filter_ = key;
                Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
            });
            segments->append(*button);
        }
        design_row_.append(*segments);
    }
    auto* gap = Gtk::make_managed<Gtk::Box>();
    gap->set_hexpand(true);
    design_row_.append(*gap);
    for (const auto& [key, text] : std::vector<std::pair<std::string, std::string>>{{"comment", "Comment"}, {"text", "Edit text"}, {"knobs", "Knobs"}, {"variants", "Variants"}}) {
        auto* button = Gtk::make_managed<Gtk::ToggleButton>(text);
        button->add_css_class("panel-tab");
        if (design_tool_ == key) button->add_css_class("panel-tab-selected");
        button->set_active(design_tool_ == key);
        button->set_sensitive(!snapshot->frames.empty() && (key != "variants" || !controller_.running));
        button->set_tooltip_text(key == "comment"   ? "Click an element in the frame to comment on it"
                                 : key == "text"    ? "Click text in the frame and type; the change is written back"
                                 : key == "knobs"   ? "Sliders and colours for the frame's knobs and the design system's tokens"
                                                    : "Draw other versions of this frame, each by a helper on the same model");
        button->signal_clicked().connect([this, key, first = snapshot->frames.empty() ? std::string() : snapshot->frames.front().path] {
            Glib::signal_idle().connect_once([this, key, first] {
                // A tool works on one frame: the first one when none is focused.
                if (design_focus_.empty()) design_focus_ = first;
                design_tool_ = design_tool_ == key ? "" : key;
                if (design_tool_ == "variants") show_design_ask(design_focus_);
                design_shown_.clear();
                refresh_design();
            });
        });
        design_row_.append(*button);
    }
    auto* zoom = Gtk::make_managed<Gtk::Button>();
    zoom->add_css_class("flat");
    zoom->add_css_class("panel-tab");
    zoom->add_css_class("tabular");
    design_row_.append(*zoom);

    // The frames to show and the scale: Fit makes a frame about 300 px wide on the canvas, or fills the panel when focused.
    std::vector<design::Frame> frames;
    for (const design::Frame& frame : snapshot->frames) {
        if (focused) continue;
        if (!frame.variant_of.empty()) continue;
        if (shown_by(frame, design_filter_)) frames.push_back(frame);
    }
    const int available = std::max(320, (side_.get_width() > 0 ? side_.get_width() : 720) - 40);
    if (snapshot->frames.empty()) {
        // The empty tab.
        auto* empty = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
        empty->set_valign(Gtk::Align::CENTER);
        empty->set_halign(Gtk::Align::CENTER);
        empty->set_vexpand(true);
        empty->set_margin_top(80);
        empty->append(*pose_picture(pose::listening, 56, "waiting for a design"));
        auto* title = design_words(design::kEmptyTitle, "result-headline");
        title->set_halign(Gtk::Align::CENTER);
        empty->append(*title);
        auto* body = design_words(design::kEmptyBody, "dim-label");
        body->set_wrap(true);
        body->set_max_width_chars(40);
        body->set_justify(Gtk::Justification::CENTER);
        body->set_halign(Gtk::Align::CENTER);
        empty->append(*body);
        // A way in (docs/design/run-fixes.md §6): Start a design, the primary button, beside Make a design system.
        auto* ways = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        ways->set_halign(Gtk::Align::CENTER);
        ways->set_margin_top(10);
        auto* start = Gtk::make_managed<Gtk::Button>(design::kStartLabel);
        start->add_css_class("suggested-action");
        start->set_tooltip_text("Ask Mason to design a page, a screen, an app or a logo");
        start->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { start_a_design(); }); });
        auto* system = Gtk::make_managed<Gtk::Button>(design::kMakeSystemLabel);
        system->add_css_class("header-button");
        system->set_tooltip_text("Write design/DESIGN.md and design/tokens.css from what the project already uses");
        system->set_sensitive(!controller_.running);
        system->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { controller_.send(design::system_request()); }); });
        ways->append(*start);
        ways->append(*system);
        empty->append(*ways);
        design_canvas_.append(*empty);
        zoom->set_visible(false);
        design_hint_.set_text(design::kCanvasHint);
        return;
    }
    if (focused) {
        const std::vector<std::string> variants = design::variants_of(*snapshot, focused->path);
        const bool showing_variants = design_tool_ == "variants" && !variants.empty();
        const bool knobs = design_tool_ == "knobs";
        const int room = available - (knobs ? 240 : 0);
        if (showing_variants) {
            // Variants of {frame} with "{N} helpers · same model"; the original and each variant side by side.
            auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            header->add_css_class("design-variants-header");
            auto* title = design_words("Variants of " + focused->name(), "result-headline");
            title->set_hexpand(true);
            header->append(*title);
            header->append(*design_words(std::to_string(variants.size()) + (variants.size() == 1 ? " helper" : " helpers") + " · same model", "result-count"));
            design_canvas_.append(*header);
            const double scale = design_zoom_ > 0 ? design_zoom_ : std::min(1.0, (room - 16.0 * variants.size()) / ((variants.size() + 1.0) * focused->width));
            design_fit_ = scale;
            auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 16);
            std::vector<std::string> shown = {focused->path};
            shown.insert(shown.end(), variants.begin(), variants.end());
            for (const std::string& path : shown) {
                const design::Frame* frame = snapshot->find(path);
                if (!frame) continue;
                auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
                column->append(*design_tile(*frame, scale, false));
                if (path != focused->path) {
                    auto* keep = Gtk::make_managed<Gtk::Button>("Keep this one");
                    keep->add_css_class("result-action");
                    keep->set_halign(Gtk::Align::START);
                    keep->set_sensitive(!controller_.running && std::none_of(runs.begin(), runs.end(), [&](const design::VariantRun& run) { return run.file == path && run.state == "running"; }));
                    keep->signal_clicked().connect([this, original = focused->path, path] {
                        Glib::signal_idle().connect_once([this, original, path] {
                            controller_.keep_design_variant(original, path);
                            design_tool_.clear();
                            design_shown_.clear();
                            refresh_design();
                        });
                    });
                    column->append(*keep);
                }
                row->append(*column);
            }
            design_canvas_.append(*row);
            design_hint_.set_text(design::variants_hint(focused->name()));
        } else {
            const double scale = design_zoom_ > 0 ? design_zoom_ : std::min(1.0, static_cast<double>(room) / focused->width);
            design_fit_ = std::min(1.0, static_cast<double>(room) / focused->width);
            auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
            body->append(*design_tile(*focused, scale, true));
            if (knobs) {
                // Knobs: a slider or colour for each knob of the frame and each main token; Reset and Keep.
                auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
                column->add_css_class("design-knobs");
                column->set_size_request(220, -1);
                auto* head = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
                auto* title = design_words("Knobs", "result-headline");
                title->set_hexpand(true);
                head->append(*title);
                const std::string frame_path = focused->path;
                const std::string tokens_path = snapshot->system ? snapshot->system->tokens_path() : "";
                auto* reset = Gtk::make_managed<Gtk::Button>("Reset");
                reset->add_css_class("header-button");
                reset->signal_clicked().connect([this, frame_path, tokens_path] {
                    Glib::signal_idle().connect_once([this, frame_path, tokens_path] {
                        if (design::DesignState* now = controller_.design_state()) {
                            now->reset_knobs(frame_path);
                            if (!tokens_path.empty()) now->reset_knobs(tokens_path);
                        }
                        design_shown_.clear();
                        refresh_design();
                    });
                });
                auto* keep = Gtk::make_managed<Gtk::Button>("Keep");
                keep->add_css_class("suggested-action");
                keep->add_css_class("header-button");
                keep->signal_clicked().connect([this, frame_path, tokens_path] {
                    Glib::signal_idle().connect_once([this, frame_path, tokens_path] {
                        design::DesignState* now = controller_.design_state();
                        if (!now) return;
                        for (const std::string& file : {frame_path, tokens_path}) {
                            if (file.empty()) continue;
                            for (const auto& [variable, value] : now->knob_values(file)) controller_.keep_design_knob(file, variable, value);
                            now->reset_knobs(file);
                        }
                        design_shown_.clear();
                        refresh_design();
                    });
                });
                head->append(*reset);
                head->append(*keep);
                column->append(*head);
                const std::vector<design::Knob> list = state->knobs(frame_path);
                if (list.empty()) {
                    auto* none = design_words("This frame declares no knobs, and there are no tokens. Ask Mason to add knobs for spacing and accent.", "dim-label");
                    none->set_wrap(true);
                    none->set_max_width_chars(28);
                    column->append(*none);
                }
                for (const design::Knob& knob : list) {
                    const std::string file = knob.source == "tokens" ? tokens_path : frame_path;
                    const auto held = state->knob_values(file);
                    const std::string value = held.count(knob.variable) ? held.at(knob.variable) : knob.value;
                    auto* item = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
                    auto* label = design_words(knob.label + (knob.source == "tokens" ? " · token" : ""), "caption");
                    item->append(*label);
                    const auto apply = [this, file, variable = knob.variable](const std::string& now) {
                        if (design::DesignState* live = controller_.design_state()) live->set_knob(file, variable, now);
#ifdef MASON_HAVE_WEBKIT
                        for (auto& [path, tile] : design_tiles_) {
                            if (!tile.view) continue;
                            const std::string script = "document.documentElement.style.setProperty(" + json_text(variable) + "," + json_text(now) + ")";
                            webkit_web_view_evaluate_javascript(WEBKIT_WEB_VIEW(tile.view), script.c_str(), -1, nullptr, nullptr, nullptr, nullptr, nullptr);
                        }
#endif
                    };
                    if (knob.kind == "color") {
                        auto* well = Gtk::make_managed<Gtk::ColorDialogButton>(Gtk::ColorDialog::create());
                        Gdk::RGBA colour;
                        if (colour.set(value)) well->set_rgba(colour);
                        well->set_halign(Gtk::Align::START);
                        well->property_rgba().signal_changed().connect([well, apply] { apply(well->get_rgba().to_string()); });
                        item->append(*well);
                    } else if (knob.kind == "length" || knob.kind == "number") {
                        std::smatch parts;
                        static const std::regex number("^(-?[0-9]*\\.?[0-9]+)([a-z%]*)$");
                        const std::string trimmed = trim(value);
                        double at = 0;
                        std::string unit;
                        if (std::regex_match(trimmed, parts, number)) {
                            at = std::stod(parts[1].str());
                            unit = parts[2].str();
                        }
                        const double low = knob.max > knob.min ? knob.min : 0, high = knob.max > knob.min ? knob.max : std::max(1.0, at * 3);
                        auto* slider = Gtk::make_managed<Gtk::Scale>(Gtk::Orientation::HORIZONTAL);
                        slider->set_range(low, high);
                        slider->set_increments(unit.empty() ? 0.05 : 1, unit.empty() ? 0.25 : 4);
                        slider->set_digits(unit.empty() ? 2 : 0);
                        slider->set_draw_value(true);
                        slider->set_value(at);
                        slider->signal_value_changed().connect([slider, apply, unit] {
                            std::ostringstream text;
                            text << slider->get_value();
                            apply(text.str() + unit);
                        });
                        item->append(*slider);
                    } else {
                        auto* entry = Gtk::make_managed<Gtk::Entry>();
                        entry->set_text(value);
                        entry->signal_changed().connect([entry, apply] { apply(entry->get_text()); });
                        item->append(*entry);
                    }
                    column->append(*item);
                }
                body->append(*column);
            }
            design_canvas_.append(*body);
            design_hint_.set_text(design_export_open_ ? design::kExportHint : design::kFocusedHint);
        }
        zoom->set_label(std::to_string(static_cast<int>(std::lround((design_zoom_ > 0 ? design_zoom_ : design_fit_) * 100))) + "%");
    } else {
        // The canvas: decks as a row of slides, the other frames in a grid, each named under it.
        double widest = 1;
        for (const design::Frame& frame : frames) widest = std::max<double>(widest, frame.width);
        const double fit = std::min(1.0, 300.0 / widest);
        design_fit_ = fit;
        const double scale = design_zoom_ > 0 ? design_zoom_ : fit;
        auto* grid = Gtk::make_managed<Gtk::FlowBox>();
        grid->set_selection_mode(Gtk::SelectionMode::NONE);
        grid->set_homogeneous(false);
        grid->set_column_spacing(20);
        grid->set_row_spacing(20);
        grid->set_valign(Gtk::Align::START);
        grid->set_halign(Gtk::Align::START);
        grid->set_max_children_per_line(12);
        std::set<std::string> decks;
        for (const design::Frame& frame : frames) {
            if (!frame.deck.empty()) {
                if (!decks.insert(frame.deck).second) continue;
                auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
                const std::vector<design::Frame> slides = snapshot->deck(frame.deck);
                row->append(*design_words(fs::path(frame.deck).filename().string() + " · " + plural(slides.size(), "slide", "slides") + " · " + frame.size(), "caption"));
                auto* slides_row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
                for (const design::Frame& slide : slides) slides_row->append(*design_tile(slide, scale * 0.6, false));
                row->append(*slides_row);
                design_canvas_.append(*row);
                continue;
            }
            grid->append(*design_tile(frame, scale, false));
        }
        design_canvas_.append(*grid);
        zoom->set_label(std::to_string(static_cast<int>(std::lround((design_zoom_ > 0 ? design_zoom_ : design_fit_) * 100))) + "%");
        design_hint_.set_text(design_export_open_ ? design::kExportHint : design::kCanvasHint);
    }
    zoom->set_tooltip_text("Fit, or 100%");
    zoom->signal_clicked().connect([this] {
        design_zoom_ = design_zoom_ > 0 ? 0 : 1;
        Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
    });
}

Gtk::Widget* MainWindow::design_tile(const design::Frame& frame, double scale, bool focused) {
    DesignTile tile;
    tile.path = frame.path;
    tile.width = std::max(1, static_cast<int>(std::lround(frame.width * scale)));
    tile.height = std::max(1, static_cast<int>(std::lround(frame.height * scale)));
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    box->set_halign(Gtk::Align::START);
    box->set_valign(Gtk::Align::START);
    auto* overlay = Gtk::make_managed<Gtk::Overlay>();
    overlay->add_css_class("design-frame");
    overlay->set_size_request(tile.width, tile.height);
    overlay->set_halign(Gtk::Align::START);
    overlay->set_valign(Gtk::Align::START);
    overlay->set_hexpand(false);
    design::DesignState* state = controller_.design_state();
    const std::map<std::string, std::string> drawing = state ? state->drawing() : std::map<std::string, std::string>{};
    const bool being_drawn = drawing.count(frame.path) > 0;
    if (being_drawn) overlay->add_css_class("design-frame-drawing");
#ifdef MASON_HAVE_WEBKIT
    // A fresh origin per frame: each tile's server serves design/ alone, on its own port.
    WebKitUserContentManager* manager = webkit_user_content_manager_new();
    webkit_user_content_manager_register_script_message_handler(manager, "masonDesign", nullptr);
    g_signal_connect(manager, "script-message-received::masonDesign", G_CALLBACK(+[](WebKitUserContentManager*, JSCValue* value, gpointer self) {
        char* text = jsc_value_to_string(value);
        const std::string message = text ? text : "";
        g_free(text);
        Glib::signal_idle().connect_once([window = static_cast<MainWindow*>(self), message] { window->design_message(message); });
    }), this);
    GtkWidget* view = project_web_view(manager);
    g_object_unref(manager);
    WebKitSettings* settings = webkit_web_view_get_settings(WEBKIT_WEB_VIEW(view));
    webkit_settings_set_allow_file_access_from_file_urls(settings, FALSE);
    webkit_settings_set_allow_universal_access_from_file_urls(settings, FALSE);
    webkit_web_view_set_zoom_level(WEBKIT_WEB_VIEW(view), scale);
    gtk_widget_set_size_request(view, tile.width, tile.height);
    // Only the focused frame takes clicks; on the canvas a click focuses the frame.
    gtk_widget_set_can_target(view, focused ? TRUE : FALSE);
    // A redraw keeps the frame's scroll position: it was put aside before the reload and is put back here.
    g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer) {
        if (event != WEBKIT_LOAD_FINISHED) return;
        webkit_web_view_evaluate_javascript(web, kRestoreScroll, -1, nullptr, nullptr, nullptr, nullptr, nullptr);
    }), nullptr);
    if (focused) {
        g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer self) {
            if (event != WEBKIT_LOAD_FINISHED) return;
            auto* window = static_cast<MainWindow*>(self);
            const std::string script = window->design_mode_script();
            webkit_web_view_evaluate_javascript(web, script.c_str(), -1, nullptr, nullptr, nullptr, nullptr, nullptr);
        }), this);
    }
    tile.view = view;
    // The web view asks to be as big as its page; a clip of the frame's size keeps it to the tile.
    gtk_widget_set_hexpand(view, FALSE);
    gtk_widget_set_vexpand(view, FALSE);
    auto* clip = Gtk::make_managed<Gtk::ScrolledWindow>();
    clip->set_policy(Gtk::PolicyType::EXTERNAL, Gtk::PolicyType::EXTERNAL);
    clip->set_propagate_natural_width(false);
    clip->set_propagate_natural_height(false);
    clip->set_size_request(tile.width, tile.height);
    clip->set_hexpand(false);
    clip->set_vexpand(false);
    clip->set_halign(Gtk::Align::START);
    clip->set_valign(Gtk::Align::START);
    clip->set_child(*Glib::wrap(view));
    overlay->set_child(*clip);
#else
    auto* picture = Gtk::make_managed<Gtk::Picture>();
    picture->set_can_shrink(true);
    picture->set_content_fit(Gtk::ContentFit::CONTAIN);
    picture->set_size_request(tile.width, tile.height);
    tile.view = GTK_WIDGET(picture->gobj());
    overlay->set_child(*picture);
#endif
    // Pins, numbered in the accent colour, at the elements commented on.
    if (focused) {
        if (const Session* session = controller_.session()) {
            int number = 0;
            // The comments waiting to be sent, and those the running request answers (they clear when it ends).
            std::vector<ReviewComment> pins = design::comments(*session);
            for (const ReviewComment& item : controller_.answering_pins) {
                if (std::none_of(pins.begin(), pins.end(), [&](const ReviewComment& kept) { return kept.id == item.id; })) pins.push_back(item);
            }
            for (const ReviewComment& item : pins) {
                if (item.path != frame.path) continue;
                auto* pin = Gtk::make_managed<Gtk::Label>(std::to_string(++number));
                pin->add_css_class("design-pin");
                pin->set_halign(Gtk::Align::START);
                pin->set_valign(Gtk::Align::START);
                pin->set_margin_start(std::max(0, static_cast<int>(item.x * scale) - 10));
                pin->set_margin_top(std::max(0, static_cast<int>(item.y * scale) - 10));
                pin->set_tooltip_text(item.description + ": " + item.note);
                pin->set_can_target(true);
                overlay->add_overlay(*pin);
            }
        }
    } else {
        auto click = Gtk::GestureClick::create();
        click->signal_released().connect([this, path = frame.path](int, double, double) {
            Glib::signal_idle().connect_once([this, path] { open_design(path); });
        });
        overlay->add_controller(click);
        overlay->set_cursor(Gdk::Cursor::create("pointer"));
    }
    box->append(*overlay);
    // "{name} · {W}×{H}", or "{name} · drawing" in the accent colour while it is written.
    auto* caption = design_words(being_drawn ? frame.name() + " · drawing" : frame.name() + " · " + frame.size(), being_drawn ? "design-caption-drawing" : "design-caption");
    box->append(*caption);
    tile.overlay = overlay;
    tile.caption = caption;
    tile.box = box;
    auto& kept = design_tiles_[frame.path] = tile;
    const auto partial = drawing.find(frame.path);
    load_design_tile(kept, partial == drawing.end() ? "" : partial->second);
    return box;
}

void MainWindow::load_design_tile(DesignTile& tile, const std::string& partial) {
    const Session* session = controller_.session();
    if (!session || !tile.view) return;
    const std::string folder = design::folder_of(session->workspace);
    const std::string root = (fs::path(Workspace(session->workspace).root()) / folder).string();
#ifdef MASON_HAVE_WEBKIT
    if (!tile.pages) {
        // design/ alone is served, and to this frame alone: no files outside design/, a fresh origin per frame.
        std::error_code failure;
        if (!fs::is_directory(root, failure)) return;
        tile.pages = std::make_shared<browser::PageServer>(Workspace(root));
    }
    const std::string inside = tile.path.substr(std::min(tile.path.size(), folder.size() + 1));
    const std::string address = tile.pages->address_of(inside);
    WebKitWebView* web = WEBKIT_WEB_VIEW(tile.view);
    const char* now = webkit_web_view_get_uri(web);
    const bool shown = now && address == now;
    if (shown) webkit_web_view_evaluate_javascript(web, kSaveScroll, -1, nullptr, nullptr, nullptr, nullptr, nullptr);
    if (!partial.empty()) {
        // A long write streams: the part written so far, with the frame's own address for its links.
        webkit_web_view_load_html(web, partial.c_str(), address.c_str());
        tile.loaded = partial;
        return;
    }
    if (tile.loaded == "file" && shown) webkit_web_view_reload(web);
    else webkit_web_view_load_uri(web, address.c_str());
    tile.loaded = "file";
#else
    // No built-in web view: the frame is drawn by the browser into a picture.
    const std::string path = tile.path;
    const std::string workspace = session->workspace;
    const fs::path picture = fs::path(Workspace(workspace).root()) / ".mason" / "out" / ("tab-" + fs::path(path).stem().string() + ".png");
    GtkWidget* target = tile.view;
    std::thread([this, path, workspace, picture, target, alive = std::weak_ptr<bool>(design_alive_)] {
        try {
            design::view(Workspace(workspace), path, "", "", picture);
        } catch (const std::exception&) {
        }
        Glib::signal_idle().connect_once([this, path, picture, target, alive] {
            if (alive.expired()) return;
            const auto tile = design_tiles_.find(path);
            if (tile == design_tiles_.end() || tile->second.view != target) return;
            std::error_code failure;
            if (fs::exists(picture, failure)) gtk_picture_set_filename(GTK_PICTURE(target), picture.c_str());
        });
    }).detach();
    tile.loaded = "file";
#endif
}

std::string MainWindow::design_mode_script() const {
    const std::string mode = design_tool_ == "comment" ? "comment" : design_tool_ == "text" ? "text" : "";
    std::string script = replace_all(kDesignScript, "MODE", json_text(mode));
    // Knob values not kept yet stay applied when the frame redraws.
    if (design::DesignState* state = controller_.design_state(); state && !design_focus_.empty()) {
        const auto snapshot = state->now();
        std::vector<std::string> files = {design_focus_};
        if (snapshot->system) files.push_back(snapshot->system->tokens_path());
        for (const std::string& file : files) {
            for (const auto& [variable, value] : state->knob_values(file)) {
                script += ";document.documentElement.style.setProperty(" + json_text(variable) + "," + json_text(value) + ")";
            }
        }
    }
    return script;
}

void MainWindow::design_message(const std::string& message) {
    const json parsed = json::parse(message, nullptr, false);
    if (!parsed.is_object() || design_focus_.empty()) return;
    const std::string kind = parsed.value("kind", "");
    if (kind == "text") {
        controller_.design_text_edit(design_focus_, parsed.value("before", ""), parsed.value("after", ""));
        return;
    }
    if (kind != "comment") return;
    const auto tile = design_tiles_.find(design_focus_);
    if (tile == design_tiles_.end() || !tile->second.overlay) return;
    const std::string selector = parsed.value("selector", "body"), text = parsed.value("text", ""), description = parsed.value("description", "the element");
    const double x = parsed.value("x", 0.0), y = parsed.value("y", 0.0);
    // The popover: "Comment on {description}", the note, Cancel and Add.
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->set_parent(*tile->second.overlay);
    const double shown = design_zoom_ > 0 ? design_zoom_ : design_fit_;
    Gdk::Rectangle at(static_cast<int>(x * shown), static_cast<int>(y * shown), 1, 1);
    popover->set_pointing_to(at);
    auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    content->set_margin(10);
    content->set_size_request(280, -1);
    auto* title = design_words(design::popover_title(description), "result-headline");
    title->set_wrap(true);
    title->set_max_width_chars(36);
    content->append(*title);
    auto* entry = Gtk::make_managed<Gtk::Entry>();
    entry->set_placeholder_text("Your note");
    content->append(*entry);
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
    cancel->add_css_class("header-button");
    auto* add = Gtk::make_managed<Gtk::Button>("Add");
    add->add_css_class("suggested-action");
    add->add_css_class("header-button");
    buttons->append(*cancel);
    buttons->append(*add);
    content->append(*buttons);
    popover->set_child(*content);
    const std::string frame = design_focus_;
    const auto submit = [this, popover, entry, frame, selector, text, description, x, y] {
        const std::string note = entry->get_text();
        popover->popdown();
        Glib::signal_idle().connect_once([this, frame, selector, text, description, x, y, note] {
            if (controller_.add_design_comment(frame, selector, text, description, x, y, note)) {
                design_shown_.clear();
                refresh_design();
            }
        });
    };
    add->signal_clicked().connect(submit);
    entry->signal_activate().connect(submit);
    cancel->signal_clicked().connect([popover] { popover->popdown(); });
    popover->signal_closed().connect([popover] { Glib::signal_idle().connect_once([popover] { popover->unparent(); }); });
    popover->popup();
    entry->grab_focus();
}

// ---- changes from the files --------------------------------------------------------------------------------------

void MainWindow::design_files_changed(const std::vector<std::string>& paths) {
    design::DesignState* state = controller_.design_state();
    if (!state) return;
    const auto snapshot = state->now();
    // A run that writes a frame opens the tab, focused on that frame (only for frames). The run's first frame opens the
    // Design tab even when the panel shows another tab (design-tools.md §4.7, run-fixes.md §6).
    const bool first_of_run = changes_toggle_.get_active() && panel_ != "design" && design_opened_for_ != controller_.live_turn_id;
    if (controller_.running && (!changes_toggle_.get_active() || first_of_run)) {
        for (const std::string& path : paths) {
            if (const design::Frame* frame = snapshot->find(path); frame && frame->variant_of.empty()) {
                design_opened_for_ = controller_.live_turn_id;
                open_design(frame->path);
                return;
            }
        }
    }
    surface_shown_.clear();
    if (changes_toggle_.get_active()) refresh_surface();
    if (!changes_toggle_.get_active() || panel_ != "design") return;
    const std::string before = design_shown_;
    refresh_design();
    if (design_shown_ != before) return;
    // The same frames: only the ones that changed redraw (a tokens file redraws them all).
    const std::map<std::string, std::string> drawing = state->drawing();
    const bool tokens = std::any_of(paths.begin(), paths.end(), [](const std::string& path) { return fs::path(path).extension() == ".css"; });
    for (auto& [path, tile] : design_tiles_) {
        const bool changed = tokens || std::find(paths.begin(), paths.end(), path) != paths.end();
        if (!changed) continue;
        const auto partial = drawing.find(path);
        load_design_tile(tile, partial == drawing.end() ? "" : partial->second);
    }
}

void MainWindow::design_run_ended() {
    const bool running = controller_.running;
    if (running == design_was_running_) return;
    design_was_running_ = running;
    if (running) return;
    if (design::DesignState* state = controller_.design_state()) {
        for (const auto& [path, partial] : state->drawing()) state->end_drawing(path);
    }
    design_shown_.clear();
    // Build it: when its run ends with changes, Preview opens on the built page.
    if (!design_build_turn_.empty()) {
        const std::string turn_id = design_build_turn_;
        design_build_turn_.clear();
        if (const Session* session = controller_.session()) {
            for (const Turn& turn : session->turns) {
                if (turn.id != turn_id && !(turn_id == "latest" && &turn == &session->turns.back())) continue;
                for (const FileChange& change : turn.changes) {
                    if (change.deleted() || design::in_design(change.path) || !visuals::opens_in_preview(change.path)) continue;
                    show_in_preview(PreviewItem{"page", change.path, change.path});
                    return;
                }
            }
        }
    }
}

// ---- the Variants ask -----------------------------------------------------------------------------------------

void MainWindow::show_design_ask(const std::string& frame) {
    clear(design_ask_);
    if (frame.empty()) {
        design_ask_.set_visible(false);
        return;
    }
    const design::Frame* found = nullptr;
    std::shared_ptr<const design::Snapshot> snapshot;
    if (design::DesignState* state = controller_.design_state()) {
        snapshot = state->now();
        found = snapshot->find(frame);
    }
    if (!found) return;
    // Already drawn: the variants show; the ask is for drawing more.
    const std::string name = found->name();
    auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    header->add_css_class("asks-header");
    header->append(*pose_picture(pose::listening, 26, "listening"));
    auto* title = design_words("How many variants of " + name + "?", "asks-title");
    title->set_hexpand(true);
    title->set_ellipsize(Pango::EllipsizeMode::END);
    header->append(*title);
    auto* close = Gtk::make_managed<Gtk::Button>("✕");
    close->add_css_class("flat");
    close->add_css_class("asks-close");
    close->set_tooltip_text("Close");
    close->signal_clicked().connect([this] { design_ask_.set_visible(false); });
    header->append(*close);
    design_ask_.append(*header);
    auto* direction = Gtk::make_managed<Gtk::Entry>();
    direction->set_placeholder_text("Direction (optional)");
    for (int count = 2; count <= 4; count++) {
        auto* row = Gtk::make_managed<Gtk::Button>();
        row->add_css_class("asks-row");
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        line->append(*design_words(std::to_string(count - 1), "asks-number"));
        line->append(*design_words(std::to_string(count), "asks-answer"));
        row->set_child(*line);
        row->signal_clicked().connect([this, count, direction, path = found->path] {
            const std::string toward = trim(direction->get_text());
            design_ask_.set_visible(false);
            Glib::signal_idle().connect_once([this, count, toward, path] {
                controller_.run_design_variants(path, count, toward);
                design_shown_.clear();
                refresh_design();
            });
        });
        design_ask_.append(*row);
    }
    auto* own = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    own->add_css_class("asks-own");
    direction->set_hexpand(true);
    own->append(*direction);
    design_ask_.append(*own);
    design_ask_.set_visible(true);
}

// ---- Export --------------------------------------------------------------------------------------------------

void MainWindow::design_export(const std::string& format) {
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session) return;
    const auto snapshot = state->now();
    std::vector<design::Frame> frames;
    const design::Frame* focused = design_focus_.empty() ? nullptr : snapshot->find(design_focus_);
    if (design_export_scope_ == "all") {
        for (const design::Frame& frame : snapshot->frames) {
            if (frame.variant_of.empty()) frames.push_back(frame);
        }
    } else if (design_export_scope_ == "deck") {
        const design::Frame* in_deck = focused && !focused->deck.empty() ? focused : nullptr;
        if (!in_deck) {
            for (const design::Frame& frame : snapshot->frames) {
                if (!frame.deck.empty()) { in_deck = &frame; break; }
            }
        }
        if (in_deck) frames = snapshot->deck(in_deck->deck);
    } else {
        if (focused) frames.push_back(*focused);
        else if (!snapshot->frames.empty()) frames.push_back(snapshot->frames.front());
    }
    if (format == "svg") {
        frames.erase(std::remove_if(frames.begin(), frames.end(), [](const design::Frame& frame) { return frame.kind != "svg"; }), frames.end());
    }
    if (frames.empty()) {
        adw_toast_overlay_add_toast(toasts_, adw_toast_new("There is no frame to export."));
        return;
    }
    const std::string workspace = session->workspace;
    const std::string name = design_export_scope_ == "deck" && !frames.front().deck.empty() ? fs::path(frames.front().deck).filename().string() : "";
    const fs::path folder = design::downloads_folder();
    std::thread([this, workspace, frames, format, folder, name, alive = std::weak_ptr<bool>(design_alive_)] {
        std::string said, saved;
        try {
            const std::vector<design::Saved> made = design::export_frames(Workspace(workspace), frames, format, folder, "Downloads", name);
            if (!made.empty()) saved = made.size() == 1 ? made.front().file.filename().string() : plural(made.size(), "file", "files");
        } catch (const std::exception& error) {
            said = error.what();
        }
        Glib::signal_idle().connect_once([this, said, saved, folder, alive] {
            if (alive.expired()) return;
            AdwToast* toast = adw_toast_new(said.empty() ? ("Saved " + saved + " to Downloads").c_str() : said.c_str());
            adw_toast_set_timeout(toast, 6);
            if (said.empty()) {
                adw_toast_set_button_label(toast, "Show in folder");
                const std::string uri = Glib::filename_to_uri(folder.string());
                g_object_set_data_full(G_OBJECT(toast), "folder", g_strdup(uri.c_str()), g_free);
                g_signal_connect(toast, "button-clicked", G_CALLBACK(+[](AdwToast* self, gpointer) {
                    const char* where = static_cast<const char*>(g_object_get_data(G_OBJECT(self), "folder"));
                    if (where) g_app_info_launch_default_for_uri(where, nullptr, nullptr);
                }), nullptr);
            }
            adw_toast_overlay_add_toast(toasts_, toast);
        });
    }).detach();
}

// ---- the thread's cards ---------------------------------------------------------------------------------------

Gtk::Widget* MainWindow::design_cards(const Turn& turn) {
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session || turn.changes.empty() || turn.undone) return nullptr;
    const auto snapshot = state->now();
    const std::optional<design::FramesCard> frames = design::frames_card(turn, *snapshot);
    const std::optional<design::SystemCard> system = design::system_card(turn, *snapshot, Workspace(session->workspace).root());
    if (!frames && !system) return nullptr;
    auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    // The same component as Ready to review: the pose, the headline, rows, and the action at the right.
    const auto card = [this](const std::string& headline, const std::string& line, Gtk::Widget* body, const std::string& action, std::function<void()> act) {
        auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        box->add_css_class("result-card");
        auto* header = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        header->add_css_class("result-header");
        header->append(*pose_picture(pose::review, 28, headline));
        auto* titles = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        titles->set_valign(Gtk::Align::CENTER);
        titles->append(*design_words(headline, "result-headline"));
        auto* where = design_words(line, "result-files");
        where->set_ellipsize(Pango::EllipsizeMode::END);
        titles->append(*where);
        header->append(*titles);
        box->append(*header);
        if (body) box->append(*body);
        auto* footer = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        footer->add_css_class("result-footer");
        auto* push = Gtk::make_managed<Gtk::Box>();
        push->set_hexpand(true);
        footer->append(*push);
        auto* button = Gtk::make_managed<Gtk::Button>(action);
        button->add_css_class("result-action");
        button->add_css_class("suggested-action");
        button->signal_clicked().connect([act] { Glib::signal_idle().connect_once(act); });
        footer->append(*button);
        box->append(*footer);
        gtk_accessible_update_property(GTK_ACCESSIBLE(box->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (headline + ". " + line).c_str(), -1);
        return box;
    };
    if (system) {
        auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 12);
        body->add_css_class("result-file-list");
        // Up to five swatches in equal columns across the card, each with its name and value under it; words wrap
        // rather than clip.
        auto* swatches = Gtk::make_managed<Gtk::Grid>();
        swatches->set_column_spacing(10);
        swatches->set_column_homogeneous(true);
        int column_at = 0;
        for (const auto& [name, value] : system->swatches) {
            Gdk::RGBA colour;
            if (!colour.set(value)) continue;
            auto* swatch = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
            auto* chip = Gtk::make_managed<Gtk::DrawingArea>();
            chip->set_content_width(52);
            chip->set_content_height(34);
            chip->set_halign(Gtk::Align::START);
            chip->set_draw_func([colour](const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
                const double r = 6, w = width - 1, h = height - 1;
                cr->begin_new_sub_path();
                cr->arc(0.5 + w - r, 0.5 + r, r, -M_PI / 2, 0);
                cr->arc(0.5 + w - r, 0.5 + h - r, r, 0, M_PI / 2);
                cr->arc(0.5 + r, 0.5 + h - r, r, M_PI / 2, M_PI);
                cr->arc(0.5 + r, 0.5 + r, r, M_PI, 3 * M_PI / 2);
                cr->close_path();
                cr->set_source_rgba(colour.get_red(), colour.get_green(), colour.get_blue(), colour.get_alpha());
                cr->fill_preserve();
                cr->set_source_rgba(0, 0, 0, 0.16);
                cr->set_line_width(1);
                cr->stroke();
            });
            swatch->append(*chip);
            for (const auto& [text, css] : {std::pair<std::string, const char*>{name, "caption"}, {value, "design-swatch-value"}}) {
                auto* label = design_words(text, css);
                label->set_wrap(true);
                label->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
                label->set_xalign(0);
                label->set_max_width_chars(4);
                swatch->append(*label);
            }
            swatches->attach(*swatch, column_at++, 0);
        }
        if (column_at > 0) body->append(*swatches);
        // The type line in the system's own font at its real relative sizes, then the family's name.
        auto* type = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 14);
        for (const auto& [word, size, weight] : {std::tuple<const char*, int, Pango::Weight>{"Display", 22, Pango::Weight::BOLD}, {"Heading", 16, Pango::Weight::SEMIBOLD}, {"Body", 13, Pango::Weight::NORMAL}}) {
            auto* label = Gtk::make_managed<Gtk::Label>(word);
            Pango::AttrList attributes;
            auto sized = Pango::Attribute::create_attr_size_absolute(size * PANGO_SCALE);
            attributes.insert(sized);
            auto weighted = Pango::Attribute::create_attr_weight(weight);
            attributes.insert(weighted);
            if (!system->family.empty()) {
                auto family = Pango::Attribute::create_attr_family(system->family);
                attributes.insert(family);
            }
            label->set_attributes(attributes);
            label->set_valign(Gtk::Align::BASELINE);
            type->append(*label);
        }
        if (!system->family.empty()) {
            auto* family = design_words(system->family, "caption");
            family->set_valign(Gtk::Align::BASELINE);
            family->set_ellipsize(Pango::EllipsizeMode::END);
            type->append(*family);
        }
        body->append(*type);
        // Three samples drawn from the tokens: a filled button in the accent, an outlined one, and a card.
        Gdk::RGBA accent;
        if (!system->accent.empty() && accent.set(system->accent)) {
            const double radius = std::min(system->radius, 18.0);
            const bool light = accent.get_red() * 0.299 + accent.get_green() * 0.587 + accent.get_blue() * 0.114 > 160.0 / 255;
            const std::string colour = accent.to_string();
            std::ostringstream rule;
            rule << "radius:" << radius << ";accent:" << colour;
            const std::string key = std::to_string(std::hash<std::string>{}(rule.str()) % 1000000007);
            static std::set<std::string> styled;
            if (styled.insert(key).second) {
                std::ostringstream css;
                css << ".design-sample-" << key << " { border-radius: " << radius << "px; padding: 6px 14px; font-size: 12px; }\n"
                    << ".design-sample-" << key << ".filled { background: " << colour << "; color: " << (light ? "black" : "white") << "; }\n"
                    << ".design-sample-" << key << ".outlined { border: 1px solid " << colour << "; color: " << colour << "; }\n"
                    << ".design-sample-" << key << ".inset { border: 1px solid @mason_seam; background: alpha(@view_fg_color, 0.04); padding: 6px 12px; }\n";
                auto provider = Gtk::CssProvider::create();
                provider->load_from_data(css.str());
                Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
            }
            auto* samples = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            for (const auto& [word, kind] : {std::pair<const char*, const char*>{"Button", "filled"}, {"Secondary", "outlined"}, {"Card", "inset"}}) {
                auto* sample = Gtk::make_managed<Gtk::Label>(word);
                sample->add_css_class("design-sample-" + key);
                sample->add_css_class(kind);
                sample->set_valign(Gtk::Align::CENTER);
                samples->append(*sample);
            }
            body->append(*samples);
        }
        column->append(*card(system->headline, system->line, body, system->action, [this] { open_design(""); }));
    }
    if (frames) {
        auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        list->add_css_class("result-file-list");
        for (const auto& [name, size] : frames->rows) {
            auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            row->add_css_class("result-file");
            auto* button = Gtk::make_managed<Gtk::Button>(name);
            button->add_css_class("result-link");
            button->set_hexpand(true);
            button->set_halign(Gtk::Align::START);
            button->set_tooltip_text("Open " + name + " in Design");
            const std::string folder = design::folder_of(session->workspace);
            button->signal_clicked().connect([this, path = folder + "/" + name] { Glib::signal_idle().connect_once([this, path] { open_design(path); }); });
            row->append(*button);
            auto* measure = design_words(size, "result-files");
            measure->set_valign(Gtk::Align::CENTER);
            row->append(*measure);
            list->append(*row);
        }
        const std::string first = frames->paths.empty() ? "" : frames->paths.front();
        column->append(*card(frames->headline, frames->line, list, frames->action, [this, first] { open_design(first); }));
    }
    return column;
}

}  // namespace mason::app
