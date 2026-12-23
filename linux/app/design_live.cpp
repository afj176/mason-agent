// Design round 2 in the window (docs/design/design-live.md, boards F–N): the tab opening on a frame's first streamed
// bytes, the thread's live thumbnail, check states on captions, Compare, Select and the adjustments bar, a design
// system read from the project, History, the guided start, Draw, link arrows and Play. Every part reads and changes
// the one design state of the project (core/design.hpp); none keeps its own copy of what the state holds.
#include "window.hpp"

#include "browser.hpp"
#include "computer.hpp"
#include "design.hpp"
#include "theme.hpp"
#include "web.hpp"
#include "rx.hpp"

#include <unistd.h>

#include <cctype>
#include <cmath>
#include <cstdio>
#include <thread>

#ifdef MASON_HAVE_WEBKIT
#include <webkit/webkit.h>
#endif

namespace mason::app {

#ifdef MASON_HAVE_WEBKIT
GtkWidget* project_web_view(WebKitUserContentManager* manager, GtkWidget* beside = nullptr);
GtkWidget* scaled_frame_view(GtkWidget* view, int width, int height, double scale);
void set_frame_scale(GtkWidget* view, int width, int height, double scale);
#endif

namespace {

Gtk::Label* live_words(const std::string& text, const char* css) {
    auto* made = Gtk::make_managed<Gtk::Label>(text);
    made->set_xalign(0);
    if (css && *css) made->add_css_class(css);
    return made;
}

Gtk::Button* live_button(const std::string& text, bool primary = false) {
    auto* button = Gtk::make_managed<Gtk::Button>(text);
    button->add_css_class("header-button");
    if (primary) button->add_css_class("suggested-action");
    button->set_valign(Gtk::Align::CENTER);
    return button;
}

std::string json_text(const std::string& text) { return json(text).dump(); }

std::string data_url(const std::string& png) { return "data:image/png;base64," + computer::base64(png); }

/// Picks the colour Mason's accent has in the theme in use: a widget styled with the token class reports it.
Gdk::RGBA accent_of(Gtk::Widget& widget) { return widget.get_color(); }

/// The ink for what is drawn on a frame (pen marks, Select's outline): the theme family's light-mode accent in every
/// app theme. Frames are light pages, and the dark-mode accent is a pale tint that does not read on them.
uint32_t frame_ink() { return theme::saved(data_home()).light.accent; }

Gdk::RGBA frame_ink_rgba() {
    const uint32_t ink = frame_ink();
    Gdk::RGBA colour;
    colour.set_rgba(((ink >> 16) & 0xff) / 255.0, ((ink >> 8) & 0xff) / 255.0, (ink & 0xff) / 255.0, 1.0);
    return colour;
}

/// The ink as #rrggbb, for what is drawn inside a frame's page.
std::string accent_hex() { return theme::hex(frame_ink()); }

#ifdef MASON_HAVE_WEBKIT
/// Runs a script in a web view and hands its string result (or empty) to `done` on the main loop.
void run_script(GtkWidget* view, const std::string& script, std::function<void(std::string)> done) {
    auto* held = new std::function<void(std::string)>(std::move(done));
    webkit_web_view_evaluate_javascript(
        WEBKIT_WEB_VIEW(view), script.c_str(), -1, nullptr, nullptr, nullptr,
        +[](GObject* source, GAsyncResult* result, gpointer data) {
            std::unique_ptr<std::function<void(std::string)>> callback(static_cast<std::function<void(std::string)>*>(data));
            std::string text;
            if (JSCValue* value = webkit_web_view_evaluate_javascript_finish(WEBKIT_WEB_VIEW(source), result, nullptr)) {
                if (jsc_value_is_string(value)) {
                    char* raw = jsc_value_to_string(value);
                    text = raw ? raw : "";
                    g_free(raw);
                }
                g_object_unref(value);
            }
            (*callback)(text);
        },
        held);
}

/// A PNG of what a web view shows.
void snapshot_view(GtkWidget* view, std::function<void(std::string)> done) {
    auto* held = new std::function<void(std::string)>(std::move(done));
    webkit_web_view_get_snapshot(
        WEBKIT_WEB_VIEW(view), WEBKIT_SNAPSHOT_REGION_VISIBLE, WEBKIT_SNAPSHOT_OPTIONS_NONE, nullptr,
        +[](GObject* source, GAsyncResult* result, gpointer data) {
            std::unique_ptr<std::function<void(std::string)>> callback(static_cast<std::function<void(std::string)>*>(data));
            std::string png;
            if (GdkTexture* texture = webkit_web_view_get_snapshot_finish(WEBKIT_WEB_VIEW(source), result, nullptr)) {
                if (GBytes* bytes = gdk_texture_save_to_png_bytes(texture)) {
                    gsize size = 0;
                    const auto* raw = static_cast<const char*>(g_bytes_get_data(bytes, &size));
                    png.assign(raw, size);
                    g_bytes_unref(bytes);
                }
                g_object_unref(texture);
            }
            (*callback)(png);
        },
        held);
}
#endif

/// Select (design-live.md §3): a click picks an element (shift adds), a drag picks the elements inside it; each comes
/// with its computed values and the tokens they come from. The adjustments not written yet are applied live, and the
/// picked elements are outlined. ELEMENTS returns the frame's elements for Draw's descriptions.
const char* const kSelectScript = R"JS(
(function (accent, adjustments, picked, properties) {
  const short = (element) => {
    if (element.id) return '#' + element.id;
    const tag = element.tagName.toLowerCase();
    if (element.classList.length) return tag + '.' + element.classList[0];
    const parent = element.parentElement;
    if (parent && parent !== document.body && parent.classList.length) return '.' + parent.classList[0] + ' ' + tag;
    return tag;
  };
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
  const tokenOf = (element, property) => {
    let found = /var\((--[\w-]+)/.exec(element.style.getPropertyValue(property));
    if (found) return found[1];
    for (const sheet of Array.from(document.styleSheets)) {
      let rules = [];
      try { rules = Array.from(sheet.cssRules || []); } catch (e) { continue; }
      for (const rule of rules) {
        if (!rule.selectorText || !rule.style) continue;
        let hit = false;
        try { hit = element.matches(rule.selectorText); } catch (e) {}
        if (!hit) continue;
        const value = rule.style.getPropertyValue(property) || (property === 'background-color' ? rule.style.getPropertyValue('background') : '');
        found = /var\((--[\w-]+)/.exec(value);
        if (found) return found[1];
      }
    }
    return '';
  };
  // The view's zoom shows in computed lengths: a 100px probe says by how much, and lengths are given back as the frame
  // has them (rounded, so 14.000001px reads 14px).
  const zoomed = () => {
    const probe = document.createElement('div');
    probe.style.cssText = 'position:absolute;visibility:hidden;width:100px;height:0';
    (document.body || document.documentElement).appendChild(probe);
    const factor = parseFloat(getComputedStyle(probe).width) / 100 || 1;
    probe.remove();
    return factor;
  };
  const unzoom = (value, factor) => value.replace(/(-?\d*\.?\d+)px/g, (all, number) => {
    const plain = Math.round(parseFloat(number) / factor * 100) / 100;
    return plain + 'px';
  });
  const info = (element) => {
    const box = element.getBoundingClientRect();
    const computed = getComputedStyle(element);
    const factor = zoomed();
    const styles = {}, tokens = {};
    properties.forEach((property) => {
      styles[property] = unzoom(computed.getPropertyValue(property), factor);
      const token = tokenOf(element, property);
      if (token) tokens[property] = token;
    });
    const text = (element.innerText || '').trim().replace(/\s+/g, ' ');
    return { selector: selector(element), text: text.length <= 60 ? text : '', tag: element.tagName.toLowerCase(), x: Math.round(box.left + scrollX), y: Math.round(box.top + scrollY), width: Math.round(box.width), height: Math.round(box.height), styles, tokens };
  };
  window.__masonElements = () => {
    const list = [];
    for (const element of Array.from(document.body ? document.body.querySelectorAll('*') : [])) {
      if (list.length >= 400 || element.closest('#__masonPicked')) continue;
      const box = element.getBoundingClientRect();
      if (box.width < 2 || box.height < 2) continue;
      const style = getComputedStyle(element);
      if (style.visibility === 'hidden' || style.display === 'none') continue;
      let own = '';
      element.childNodes.forEach((node) => { if (node.nodeType === 3) own += node.textContent; });
      list.push({ selector: short(element), text: own.trim().replace(/\s+/g, ' ').slice(0, 60), x: Math.round(box.left + scrollX), y: Math.round(box.top + scrollY), width: Math.round(box.width), height: Math.round(box.height) });
    }
    return JSON.stringify(list);
  };
  // The adjustments not written yet, shown live; put back before they are applied again.
  window.__masonApply = (list) => {
    (window.__masonApplied || []).forEach(([element, property, old]) => { if (old) element.style.setProperty(property, old); else element.style.removeProperty(property); });
    window.__masonApplied = [];
    list.forEach((item) => {
      const elements = item.property.startsWith('--') ? [document.documentElement] : (() => { try { return Array.from(document.querySelectorAll(item.selector)); } catch (e) { return []; } })();
      elements.forEach((element) => { window.__masonApplied.push([element, item.property, element.style.getPropertyValue(item.property)]); element.style.setProperty(item.property, item.after); });
    });
  };
  window.__masonOutline = (list) => {
    let layer = document.getElementById('__masonPicked');
    if (layer) layer.remove();
    if (!list.length) return;
    layer = document.createElement('div');
    layer.id = '__masonPicked';
    layer.style.cssText = 'position:absolute;left:0;top:0;width:0;height:0;pointer-events:none;z-index:2147483647';
    list.forEach((selected) => {
      let element = null;
      try { element = document.querySelector(selected); } catch (e) {}
      if (!element) return;
      const box = element.getBoundingClientRect();
      const mark = document.createElement('div');
      mark.style.cssText = 'position:absolute;border:2px solid ' + accent + ';border-radius:2px;left:' + (box.left + scrollX - 2) + 'px;top:' + (box.top + scrollY - 2) + 'px;width:' + box.width + 'px;height:' + box.height + 'px';
      layer.appendChild(mark);
    });
    document.body.appendChild(layer);
  };
  window.__masonRects = (list) => JSON.stringify({ width: innerWidth, rects: list.map((selected) => {
    let element = null;
    try { element = document.querySelector(selected); } catch (e) {}
    if (!element) return null;
    const box = element.getBoundingClientRect();
    return [box.left, box.top, box.width, box.height];
  }) });
  window.__masonApply(adjustments);
  window.__masonOutline(picked);
  if (window.__masonSelectInstalled) return;
  window.__masonSelectInstalled = true;
  const post = (message) => window.webkit.messageHandlers.masonDesign.postMessage(JSON.stringify(message));
  let start = null, band = null;
  document.addEventListener('mousedown', (event) => {
    if (!window.__masonDesign || window.__masonDesign.mode !== 'select' || event.button !== 0) return;
    event.preventDefault();
    start = { x: event.pageX, y: event.pageY, shift: event.shiftKey, target: event.target };
  }, true);
  document.addEventListener('mousemove', (event) => {
    if (!start) return;
    const left = Math.min(start.x, event.pageX), top = Math.min(start.y, event.pageY);
    const width = Math.abs(event.pageX - start.x), height = Math.abs(event.pageY - start.y);
    if (width + height < 6) return;
    if (!band) {
      band = document.createElement('div');
      band.style.cssText = 'position:absolute;pointer-events:none;z-index:2147483647;border:1px dashed ' + accent;
      document.body.appendChild(band);
    }
    band.style.left = left + 'px'; band.style.top = top + 'px'; band.style.width = width + 'px'; band.style.height = height + 'px';
  }, true);
  document.addEventListener('mouseup', (event) => {
    if (!start) return;
    const begun = start;
    start = null;
    if (band) { band.remove(); band = null; }
    const left = Math.min(begun.x, event.pageX), top = Math.min(begun.y, event.pageY), right = Math.max(begun.x, event.pageX), bottom = Math.max(begun.y, event.pageY);
    let items = [];
    if (right - left + bottom - top < 6) {
      if (begun.target instanceof Element && begun.target !== document.body && begun.target !== document.documentElement) items = [info(begun.target)];
    } else {
      // A drag picks the elements inside it that hold no other picked element, at most 8.
      const inside = Array.from(document.body.querySelectorAll('*')).filter((element) => {
        if (element.closest('#__masonPicked')) return false;
        const box = element.getBoundingClientRect();
        const x = box.left + scrollX, y = box.top + scrollY;
        return box.width > 1 && box.height > 1 && x >= left && y >= top && x + box.width <= right && y + box.height <= bottom;
      });
      items = inside.filter((element) => !inside.some((other) => other !== element && element.contains(other))).slice(0, 8).map(info);
    }
    if (items.length) post({ kind: 'select', add: begun.shift, items });
  }, true);
  document.addEventListener('click', (event) => {
    if (window.__masonDesign && window.__masonDesign.mode === 'select') { event.preventDefault(); event.stopPropagation(); }
  }, true);
})(ACCENT, ADJUSTMENTS, PICKED, PROPERTIES)
)JS";

/// The thin arrow for a link: a line from `a` to `b` with a small head.
void arrow(const Cairo::RefPtr<Cairo::Context>& cr, double ax, double ay, double bx, double by) {
    cr->move_to(ax, ay);
    cr->line_to(bx, by);
    cr->stroke();
    const double angle = std::atan2(by - ay, bx - ax), size = 7;
    cr->move_to(bx, by);
    cr->line_to(bx - size * std::cos(angle - 0.45), by - size * std::sin(angle - 0.45));
    cr->line_to(bx - size * std::cos(angle + 0.45), by - size * std::sin(angle + 0.45));
    cr->close_path();
    cr->fill();
}

void label_at(const Cairo::RefPtr<Cairo::Context>& cr, Gtk::Widget& widget, const std::string& text, double x, double y, const Gdk::RGBA& colour) {
    auto layout = widget.create_pango_layout(text);
    Pango::FontDescription font;
    font.set_size(10 * PANGO_SCALE);
    layout->set_font_description(font);
    layout->set_width(90 * PANGO_SCALE);
    layout->set_ellipsize(Pango::EllipsizeMode::END);
    int width = 0, height = 0;
    layout->get_pixel_size(width, height);
    cr->set_source_rgba(colour.get_red(), colour.get_green(), colour.get_blue(), 1);
    cr->move_to(x - width / 2.0, y - height - 2);
    layout->show_in_cairo_context(cr);
}

}  // namespace

// ---- §0 live side by side ------------------------------------------------------------------------------------------

std::vector<design::Frame> MainWindow::design_frames(const design::Snapshot& snapshot) const {
    std::vector<design::Frame> frames = snapshot.frames;
    design::DesignState* state = const_cast<Controller&>(controller_).design_state();
    if (!state) return frames;
    // A frame being drawn that is not on disk yet (a project with no design/ at all) shows from what was written.
    for (const auto& [path, partial] : state->drawing()) {
        if (snapshot.find(path)) continue;
        const bool frame = design::is_frame_path(path, snapshot.folder) || design::is_frame_path(path, "design");
        static const rx::regex variant("\\.v[0-9]+\\.(html?|svg)$", rx::regex::icase);
        if (!frame || rx::regex_search(path, variant)) continue;
        frames.push_back(design::placed_frame(path, partial, snapshot, design_graph_));
    }
    return frames;
}

void MainWindow::design_drawing_started(const std::string& path) {
    const bool showing = changes_toggle_.get_active() && panel_ == "design";
    const std::string request = controller_.live_turn_id.empty() ? "latest" : controller_.live_turn_id;
    if (!design_live_open_.should_open(request, showing)) {
        // A run that draws several frames shows them all on the canvas (no focus jumping between them).
        if (design_live_open_.opened_for() == request && !design_opened_for_.empty() && design_focus_ == design_opened_for_ && path != design_focus_) {
            design_focus_.clear();
            design_opened_for_.clear();
            if (design::DesignState* state = controller_.design_state()) state->set_focus("");
            design_shown_.clear();
            if (changes_toggle_.get_active() && panel_ == "design") refresh_design();
        }
        return;
    }
    // A single frame written alone is focused.
    design_opened_for_ = path;
    design_focus_ = path;
    if (design::DesignState* state = controller_.design_state()) state->set_focus(path);
    design_shown_.clear();
    const bool was_open = changes_toggle_.get_active();
    open_panel("design");
    // Narrower than 1200 px, the side panel takes half the window (design-live.md §0).
    const int width = gtk_widget_get_width(GTK_WIDGET(window_));
    if (width > 0 && width < 1200 && session_paned_) {
        Glib::signal_timeout().connect_once([this, width] {
            if (!session_paned_ || !changes_toggle_.get_active()) return;
            const int paned = session_paned_->get_width();
            const int panel = design::live_panel_width(width, 0);
            if (paned > panel) session_paned_->set_position(std::max(420 + 48, paned - panel));
        }, was_open ? 10 : 60);
    }
    relayout_design();
}

void MainWindow::design_keep_in_view(const std::string& path) {
    if (!controller_.running || design_user_scrolled_ == controller_.live_turn_id) return;
    if (design_board_.shown) {
        // design-canvas.md §4: a card keeps its size and its page fills in from the top, so only the canvas moves.
        const auto card = design_board_.items.find("card|" + path);
        if (card == design_board_.items.end()) return;
        const auto along = design_scroll_.get_vadjustment();
        const double top = card->second.to_y, bottom = top + design_board_.cards.at(path).height, shown = along->get_value();
        if (top - 50 < shown || bottom + 30 > shown + along->get_page_size()) along->set_value(std::max(0.0, top - 60));
        return;
    }
    const auto found = design_tiles_.find(path);
    if (found == design_tiles_.end() || !found->second.box) return;
    // The canvas brings the frame into view; inside the frame, the end of what is written so far.
    graphene_point_t at = GRAPHENE_POINT_INIT(0, 0), into;
    if (gtk_widget_compute_point(GTK_WIDGET(found->second.box->gobj()), GTK_WIDGET(design_canvas_.gobj()), &at, &into)) {
        auto adjustment = design_scroll_.get_vadjustment();
        const double top = into.y, bottom = into.y + found->second.box->get_height();
        const double shown_top = adjustment->get_value(), shown_bottom = shown_top + adjustment->get_page_size();
        if (top < shown_top || bottom > shown_bottom) adjustment->set_value(std::max(0.0, std::min(top - 12, bottom - adjustment->get_page_size() + 12)));
    }
#ifdef MASON_HAVE_WEBKIT
    if (found->second.view) {
        webkit_web_view_evaluate_javascript(WEBKIT_WEB_VIEW(found->second.view), "setTimeout(() => scrollTo(0, document.documentElement.scrollHeight), 40)", -1, nullptr, nullptr, nullptr,
                                            nullptr, nullptr);
    }
#endif
}

Gtk::Widget* MainWindow::design_thumbnail(const std::string& path) {
    auto* frame = Gtk::make_managed<Gtk::Box>();
    frame->add_css_class("design-thumb");
    frame->set_size_request(design::kThumbWidth, design::kThumbHeight);
    frame->set_valign(Gtk::Align::CENTER);
    frame->set_overflow(Gtk::Overflow::HIDDEN);
#ifdef MASON_HAVE_WEBKIT
    WebKitUserContentManager* manager = webkit_user_content_manager_new();
    GtkWidget* view = project_web_view(manager);
    g_object_unref(manager);
    gtk_widget_set_can_target(view, FALSE);
    auto* clip = Gtk::make_managed<Gtk::ScrolledWindow>();
    clip->set_policy(Gtk::PolicyType::EXTERNAL, Gtk::PolicyType::EXTERNAL);
    clip->set_size_request(design::kThumbWidth, design::kThumbHeight);
    clip->set_child(*Glib::wrap(scaled_frame_view(view, 1440, 900, static_cast<double>(design::kThumbWidth) / 1440)));
    clip->set_can_target(false);
    auto* stack = Gtk::make_managed<Gtk::Overlay>();
    stack->set_child(*clip);
    auto* note = Gtk::make_managed<Gtk::Label>();
    note->add_css_class("dim-label");
    note->add_css_class("design-writing-note-small");
    note->set_wrap(true);
    note->set_justify(Gtk::Justification::CENTER);
    note->set_max_width_chars(12);
    note->set_halign(Gtk::Align::CENTER);
    note->set_valign(Gtk::Align::CENTER);
    note->set_can_target(false);
    note->set_visible(false);
    stack->add_overlay(*note);
    frame->append(*stack);
    DesignThumb& thumb = design_thumbs_.emplace_back();
    thumb.view = view;
    thumb.note = GTK_WIDGET(note->gobj());
    thumb.path = path;
    // The entry forgets the view when the thread's row goes.
    g_object_add_weak_pointer(G_OBJECT(view), reinterpret_cast<gpointer*>(&thumb.view));
    Glib::signal_idle().connect_once([this] { refresh_design_thumbs(); });
#endif
    return frame;
}

void MainWindow::refresh_design_thumbs() {
    design_thumbs_.remove_if([](const DesignThumb& thumb) { return thumb.view == nullptr; });
#ifdef MASON_HAVE_WEBKIT
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session) return;
    const auto snapshot = state->now();
    const std::map<std::string, std::string> drawing = state->drawing();
    const std::string root = Workspace(session->workspace).root();
    std::error_code failure;
    if (!design_play_pages_ && fs::is_directory(fs::path(root) / snapshot->folder, failure)) design_play_pages_ = std::make_shared<browser::PageServer>(Workspace((fs::path(root) / snapshot->folder).string()));
    for (DesignThumb& thumb : design_thumbs_) {
        if (!thumb.view) continue;
        WebKitWebView* web = WEBKIT_WEB_VIEW(thumb.view);
        const auto partial = drawing.find(thumb.path);
        const design::Frame* on_disk = snapshot->find(thumb.path);
        const design::Frame sized = on_disk ? *on_disk : partial != drawing.end() ? design::drawing_frame(thumb.path, partial->second) : design::Frame{};
        const int width = sized.width > 0 ? sized.width : 1440, height = sized.height > 0 ? sized.height : 900;
        set_frame_scale(thumb.view, width, height, static_cast<double>(design::kThumbWidth) / width);
        if (thumb.note) {
            const bool empty = partial != drawing.end() && design::nothing_visible_yet(design::partial_frame(partial->second));
            gtk_widget_set_visible(thumb.note, empty);
            if (empty) gtk_label_set_text(GTK_LABEL(thumb.note), design::writing_styles_label(design::count_lines(partial->second)).c_str());
        }
        const std::string inside = thumb.path.substr(std::min(thumb.path.size(), snapshot->folder.size() + 1));
        const std::string base = design_play_pages_ ? design_play_pages_->address_of(inside) : "";
        if (partial != drawing.end()) {
            const std::string cut = design::partial_frame(partial->second);
            if (cut.empty() || cut == thumb.loaded) continue;
            webkit_web_view_load_html(web, cut.c_str(), base.empty() ? nullptr : base.c_str());
            thumb.loaded = cut;
        } else if (on_disk && thumb.loaded != "file:" + on_disk->size() + std::to_string(snapshot->frames.size())) {
            if (base.empty()) continue;
            webkit_web_view_load_uri(web, base.c_str());
            thumb.loaded = "file:" + on_disk->size() + std::to_string(snapshot->frames.size());
        }
    }
#endif
}

// ---- §1 the caption and its check state ----------------------------------------------------------------------------

Gtk::Widget* MainWindow::design_caption(const design::Frame& frame, bool drawing, size_t lines, Gtk::Label** label) {
    auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    column->append(*row);
    if (drawing) {
        auto* words = live_words(design::drawing_label(frame.name(), lines), "design-caption-drawing");
        row->append(*words);
        if (label) *label = words;
        return column;
    }
    design::DesignState* state = controller_.design_state();
    const bool overview = design_focus_.empty();
    std::string text = overview ? frame.name() : design_open_caption(frame);
    if (state && design_tool_ == "draw" && frame.path == design_focus_) {
        const auto marks = state->marks();
        if (const auto found = marks.find(frame.path); found != marks.end() && !found->second.empty())
            text += " · " + std::to_string(found->second.size()) + (found->second.size() == 1 ? " mark" : " marks");
    }
    auto* words = live_words(text, "design-caption");
    words->set_tooltip_text(frame.name() + " · " + frame.size());
    row->append(*words);
    if (overview) {
        words->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
        words->set_max_width_chars(18);
        words->set_hexpand(true);
        const auto count = std::count_if(design_links_.begin(), design_links_.end(), [&](const auto& link) { return link.from == frame.path; });
        if (count && (!design_flow_ || design_source_ != frame.path)) {
            row->append(*design_routes_button(frame, static_cast<size_t>(count)));
        }
    }
    if (label) *label = words;
    if (!state) return column;
    const auto& checks = design_presentation_.checks;
    const auto check = checks.find(frame.path);
    const design::FrameCheck* record = check == checks.end() ? nullptr : &check->second;
    const std::string said = design::check_state(record);
    if (!said.empty() && (!overview || (said != design::kNotChecked && said != design::kChecked))) {
        row->append(*live_words("·", "design-caption"));
        if (record && !record->issues().empty()) {
            // "2 issues": clicking lists them (board G).
            row->append(*design_issues_button(frame.path, said));
        } else {
            row->append(*live_words(said, said == design::kChecked ? "design-check-ok" : "design-check-none"));
        }
    }
    for (const auto& link : design_presentation_.routes) {
        if (link.from == frame.path && link.missing) column->append(*live_words(design::missing_link_line(design::frame_name(link.to)), "design-missing-link"));
    }
    return column;
}

Gtk::Widget* MainWindow::design_issues_button(const std::string& path, const std::string& said) {
    auto* issues = Gtk::make_managed<Gtk::Button>(said);
    issues->add_css_class("design-issues");
    issues->set_valign(Gtk::Align::CENTER);
    issues->set_tooltip_text("What Mason found when it last looked");
    issues->signal_clicked().connect([this, issues, path] { show_design_issues(*issues, path); });
    return issues;
}

/// "3 links": shows the frame and where its links go, in Flow.
Gtk::Widget* MainWindow::design_routes_button(const design::Frame& frame, size_t count) {
    auto* routes = Gtk::make_managed<Gtk::Button>(std::to_string(count) + (count == 1 ? " link" : " links"));
    routes->add_css_class("header-button");
    routes->set_tooltip_text("Show links from " + frame.name());
    routes->signal_clicked().connect([this, path = frame.path] {
        Glib::signal_idle().connect_once([this, path] {
            design_source_ = path;
            design_flow_ = true;
            design_zoom_ = 0;
            design_shown_.clear();
            refresh_design();
        });
    });
    return routes;
}

void MainWindow::show_design_issues(Gtk::Widget& anchor, const std::string& path) {
    design::DesignState* state = controller_.design_state();
    if (!state) return;
    const auto& checks = design_presentation_.checks;
    const auto check = checks.find(path);
    if (check == checks.end()) return;
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->set_parent(anchor);
    auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    content->set_margin(10);
    content->set_size_request(300, -1);
    content->append(*live_words(design::issues_title(check->second, design::frame_name(path)), "result-headline"));
    content->append(*live_words(design::issues_line(check->second), "dim-label"));
    int number = 0;
    for (const std::string& issue : check->second.issues()) {
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        auto* badge = live_words(std::to_string(++number), "design-number");
        badge->set_xalign(0.5);
        badge->set_valign(Gtk::Align::START);
        line->append(*badge);
        auto* words = live_words(issue, "");
        words->set_wrap(true);
        words->set_max_width_chars(44);
        line->append(*words);
        content->append(*line);
    }
    auto* hint = live_words("Click an issue to show it on the frame", "dim-label");
    hint->add_css_class("caption");
    content->append(*hint);
    auto* open = live_button("Open " + design::frame_name(path));
    open->set_halign(Gtk::Align::END);
    open->signal_clicked().connect([this, popover, path] {
        popover->popdown();
        Glib::signal_idle().connect_once([this, path] { open_design(path); });
    });
    content->append(*open);
    popover->set_child(*content);
    popover->signal_closed().connect([popover] { Glib::signal_idle().connect_once([popover] { popover->unparent(); }); });
    popover->popup();
}

// ---- §8 Flow connections ----------------------------------------------------------------------------------------------------

Gtk::Widget* MainWindow::design_links_layer(Gtk::Widget& grid) {
    auto* overlay = Gtk::make_managed<Gtk::Overlay>();
    overlay->set_child(grid);
    overlay->set_halign(Gtk::Align::START);
    overlay->set_valign(Gtk::Align::START);
    if (design_routes_.empty()) return overlay;
    auto* area = Gtk::make_managed<Gtk::DrawingArea>();
    area->add_css_class("design-token");
    area->set_can_target(false);
    overlay->add_overlay(*area);
    area->set_draw_func([this, area](const Cairo::RefPtr<Cairo::Context>& cr, int, int) {
        const auto source = design_tiles_.find(design_source_);
        if (source == design_tiles_.end() || !source->second.overlay) return;
        graphene_rect_t a;
        if (!gtk_widget_compute_bounds(GTK_WIDGET(source->second.overlay->gobj()), GTK_WIDGET(area->gobj()), &a)) return;
        const auto colour = accent_of(*area);
        for (size_t i = 0; i < design_routes_.size(); ++i) {
            const auto& link = design_routes_[i];
            Gtk::Widget* target = nullptr;
            if (auto to = design_tiles_.find(link.to); to != design_tiles_.end()) target = to->second.overlay;
            else if (auto missing = design_missing_.find(link.to); missing != design_missing_.end()) target = missing->second;
            graphene_rect_t b;
            if (!target || !gtk_widget_compute_bounds(GTK_WIDGET(target->gobj()), GTK_WIDGET(area->gobj()), &b)) continue;
            const double x = a.origin.x + a.size.width, y = a.origin.y + a.size.height * (0.2 + 0.6 * (i + 0.5) / design_routes_.size());
            const double tx = b.origin.x, ty = b.origin.y + b.size.height / 2, mid = (x + tx) / 2;
            cr->save();
            cr->set_line_width(1.75);
            cr->set_source_rgba(colour.get_red(), colour.get_green(), colour.get_blue(), 0.95);
            if (link.missing) cr->set_dash(std::vector<double>{5, 4}, 0);
            cr->move_to(x, y);
            cr->curve_to(mid, y, mid, ty, tx, ty);
            cr->stroke();
            cr->arc(x, y, 4, 0, 6.284);
            cr->fill();
            cr->arc(tx, ty, 4, 0, 6.284);
            cr->fill();
            cr->restore();
            if (!link.label.empty()) label_at(cr, *area, link.label, mid, (y + ty) / 2 - 4, colour);
        }
    });
    // Repaint after a full-page measurement changes the placement of a destination.
    grid.signal_map().connect([area] { area->queue_draw(); });
    return overlay;
}

// ---- §2 Compare ----------------------------------------------------------------------------------------------------------

void MainWindow::design_compare(const std::string& frame, const std::string& page) {
    const Session* session = controller_.session();
    design::DesignState* state = controller_.design_state();
    if (!session || !state) return;
    const Workspace workspace(session->workspace);
    const auto snapshot = state->now();
    const design::Frame* found = snapshot->find(frame);
    if (!found) return;
    const std::string target = design::built_page(workspace, *found, page, design::launch_address(workspace.root()));
    const fs::path folder = fs::temp_directory_path() / ("mason-compare-" + std::to_string(getuid())) / session->id;
    const std::weak_ptr<bool> alive = design_alive_;
    const std::string project = workspace.root(), frame_path = found->path;
    controller_.notice.emit("Comparing " + found->name() + " with the built page…");
    std::thread([this, alive, project, frame_path, target, folder] {
        design::Comparison result;
        try {
            result = design::compare(Workspace(project), frame_path, target, folder);
        } catch (const std::exception&) {
            result.frame = frame_path;
            result.page = target;
            result.error = design::kCompareEmpty;
        }
        Glib::signal_idle().connect_once([this, alive, result] {
            if (alive.expired()) return;
            if (design::DesignState* now = controller_.design_state()) {
                now->set_comparison(result);
                design_focus_ = result.frame;
                open_panel("design");
            }
        });
    }).detach();
}

void MainWindow::build_compare_view() {
    design::DesignState* state = controller_.design_state();
    if (!state) return;
    const std::optional<design::Comparison> comparison = state->comparison();
    if (!comparison) return;
    // The row: "‹ All frames   Compare · home.html with /index.html   [Side by side | Overlay | Difference]".
    auto* back = live_button("‹ All frames");
    back->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            if (design::DesignState* now = controller_.design_state()) now->set_comparison(std::nullopt);
        });
    });
    design_row_.append(*back);
    auto* title = live_words(comparison->header(), "design-frame-name");
    title->set_hexpand(true);
    title->set_ellipsize(Pango::EllipsizeMode::END);
    design_row_.append(*title);
    if (comparison->error.empty()) {
        auto* modes = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
        modes->add_css_class("linked");
        for (const auto& [key, words] : std::vector<std::pair<std::string, std::string>>{{"side", "Side by side"}, {"overlay", "Overlay"}, {"difference", "Difference"}}) {
            auto* mode = Gtk::make_managed<Gtk::ToggleButton>(words);
            mode->add_css_class("panel-tab");
            if (design_compare_mode_ == key) mode->add_css_class("panel-tab-selected");
            mode->set_active(design_compare_mode_ == key);
            mode->signal_clicked().connect([this, key] {
                Glib::signal_idle().connect_once([this, key] {
                    design_compare_mode_ = key;
                    design_shown_.clear();
                    refresh_design();
                });
            });
            modes->append(*mode);
        }
        design_row_.append(*modes);
    }
    if (!comparison->error.empty()) {
        // Empty: "Mason could not open the built page. Set it in Preview, then Compare again."
        auto* empty = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
        empty->set_valign(Gtk::Align::CENTER);
        empty->set_halign(Gtk::Align::CENTER);
        empty->set_margin_top(60);
        auto* words = live_words(comparison->error, "dim-label");
        words->set_wrap(true);
        words->set_max_width_chars(44);
        words->set_justify(Gtk::Justification::CENTER);
        empty->append(*words);
        auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        buttons->set_halign(Gtk::Align::CENTER);
        auto* preview = live_button("Open Preview");
        preview->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { open_panel("website"); }); });
        auto* again = live_button("Compare again", true);
        again->signal_clicked().connect([this, frame = comparison->frame] {
            Glib::signal_idle().connect_once([this, frame] {
                std::string named;
                if (preview_item_.kind == "page" || starts_with(preview_item_.source, "http://")) named = preview_item_.source;
                design_compare(frame, named);
            });
        });
        buttons->append(*preview);
        buttons->append(*again);
        empty->append(*buttons);
        design_canvas_.append(*empty);
        design_hint_.set_text("Compare · the approved frame and the built page");
        return;
    }
    const int available = std::max(320, (side_.get_width() > 0 ? side_.get_width() : 720) - 40);
    const auto picture = [](const fs::path& file, int width, int height) {
        auto* shown = Gtk::make_managed<Gtk::Picture>();
        shown->set_filename(file.string());
        shown->set_can_shrink(true);
        shown->set_content_fit(Gtk::ContentFit::CONTAIN);
        shown->set_size_request(width, height);
        shown->set_halign(Gtk::Align::START);
        shown->set_valign(Gtk::Align::START);
        return shown;
    };
    const int w = std::max(1, comparison->width), h = std::max(1, comparison->height);
    if (design_compare_mode_ == "side") {
        const double scale = std::min(1.0, (available - 16) / 2.0 / w);
        auto* pair = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 16);
        for (const auto& [file, words] : {std::pair<fs::path, std::string>{comparison->frame_png, "Frame · " + design::frame_name(comparison->frame)},
                                          {comparison->built_png, "Built · " + comparison->header().substr(comparison->header().rfind(" with ") + 6)}}) {
            auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
            auto* frame = Gtk::make_managed<Gtk::Box>();
            frame->add_css_class("design-frame");
            frame->append(*picture(file, static_cast<int>(w * scale), static_cast<int>(h * scale)));
            column->append(*frame);
            column->append(*live_words(words, "design-caption"));
            pair->append(*column);
        }
        design_canvas_.append(*pair);
    } else if (design_compare_mode_ == "overlay") {
        const double scale = std::min(1.0, static_cast<double>(available) / w);
        auto* stack = Gtk::make_managed<Gtk::Overlay>();
        stack->add_css_class("design-frame");
        stack->set_halign(Gtk::Align::START);
        stack->set_child(*picture(comparison->frame_png, static_cast<int>(w * scale), static_cast<int>(h * scale)));
        auto* built = picture(comparison->built_png, static_cast<int>(w * scale), static_cast<int>(h * scale));
        built->set_opacity(design_overlay_);
        stack->add_overlay(*built);
        auto* slider_row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
        slider_row->append(*live_words("Opacity", "design-prop-name"));
        auto* slider = Gtk::make_managed<Gtk::Scale>(Gtk::Orientation::HORIZONTAL);
        slider->set_range(0, 1);
        slider->set_value(design_overlay_);
        slider->set_size_request(200, -1);
        slider->signal_value_changed().connect([this, slider, built] {
            design_overlay_ = slider->get_value();
            built->set_opacity(design_overlay_);
        });
        slider_row->append(*slider);
        design_canvas_.append(*slider_row);
        design_canvas_.append(*stack);
        design_canvas_.append(*live_words("Built page over the frame", "design-caption"));
    } else {
        const double scale = std::min(1.0, static_cast<double>(available) / w);
        auto* frame = Gtk::make_managed<Gtk::Box>();
        frame->add_css_class("design-frame");
        frame->set_halign(Gtk::Align::START);
        frame->append(*picture(comparison->difference_png, static_cast<int>(w * scale), static_cast<int>(h * scale)));
        design_canvas_.append(*frame);
        design_canvas_.append(*live_words("Changed areas tinted", "design-caption"));
    }
    // What differs: numbered, each with its element and kind (board H).
    auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    list->add_css_class("design-bar");
    list->append(*live_words(comparison->list.empty() ? "No differences" : comparison->list.size() == 1 ? "1 difference" : std::to_string(comparison->list.size()) + " differences",
                             "design-bar-title"));
    int number = 0;
    for (const design::Difference& item : comparison->list) {
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        row->add_css_class("design-diff-row");
        auto* badge = live_words(std::to_string(++number), "design-number");
        badge->set_xalign(0.5);
        badge->set_valign(Gtk::Align::START);
        row->append(*badge);
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        words->set_hexpand(true);
        words->append(*live_words(item.selector + (item.text.empty() ? "" : " \"" + item.text + "\""), "design-prop-value"));
        auto* detail = live_words(item.detail, "dim-label");
        detail->set_wrap(true);
        words->append(*detail);
        row->append(*words);
        auto* kind = live_words(item.kind, "design-kind");
        kind->add_css_class("design-kind-" + item.kind);
        kind->set_valign(Gtk::Align::START);
        row->append(*kind);
        list->append(*row);
    }
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    buttons->set_margin_top(8);
    auto* right = live_button(design::kLooksRight);
    right->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            if (design::DesignState* now = controller_.design_state()) now->set_comparison(std::nullopt);
        });
    });
    auto* fix = live_button(design::kFixDifferences, true);
    fix->set_sensitive(!controller_.running && !comparison->list.empty());
    fix->signal_clicked().connect([this, result = *comparison] {
        Glib::signal_idle().connect_once([this, result] {
            // The list, with both pictures, as a new request.
            const auto attached = controller_.draft().pictures;
            controller_.attach_image(result.frame_png.string());
            controller_.attach_image(result.built_png.string());
            if (!controller_.send(design::fix_request(result))) {
                controller_.draft().pictures = attached;
                refresh_composer();
                return;
            }
            if (controller_.running) design_build_turn_ = controller_.live_turn_id.empty() ? "latest" : controller_.live_turn_id;
            if (design::DesignState* now = controller_.design_state()) now->set_comparison(std::nullopt);
        });
    });
    buttons->append(*right);
    buttons->append(*fix);
    list->append(*buttons);
    design_canvas_.append(*list);
    design_hint_.set_text("Compare · the approved frame and the built page at the frame's size · Esc to leave");
}

// ---- §3 Select, the Properties column and the adjustments bar ------------------------------------------------------------

std::string MainWindow::design_adjust_script() const {
    design::DesignState* state = const_cast<Controller&>(controller_).design_state();
    json adjustments = json::array(), picked = json::array(), names = json::array();
    if (state && !state->showing_before()) {
        for (const design::Adjustment& item : state->adjustments()) {
            if (item.frame != design_focus_ && !starts_with(item.property, "--")) continue;
            adjustments.push_back({{"selector", item.selector}, {"property", item.property}, {"after", item.after}});
        }
    }
    if (design_tool_ == "select") {
        for (const json& item : design_selected_) picked.push_back(item.value("selector", ""));
    }
    for (const design::Property& property : design::properties()) names.push_back(property.css);
    // The outline is drawn in the accent of the theme in use, read from a widget styled with it.
    const std::string accent = accent_hex();
    std::string script = kSelectScript;
    script = replace_all(script, "ACCENT, ADJUSTMENTS, PICKED, PROPERTIES", json_text(accent) + ", " + adjustments.dump() + ", " + picked.dump() + ", " + names.dump());
    return script;
}

void MainWindow::refresh_adjust_bar() {
    design::DesignState* state = controller_.design_state();
    // The drawing chip, "Drawing · home.html ×", lives on the message box with the other pills.
    if (state) {
        std::string marked;
        for (const auto& [frame, marks] : state->marks()) {
            if (!marks.empty()) marked = frame;
        }
        design_draw_chip_.set_visible(!marked.empty());
        if (!marked.empty()) design_draw_chip_.set_label(design::drawing_chip(marked));
    } else {
        design_draw_chip_.set_visible(false);
    }
    // §4: "Design system to review" with Open review, while a system read from the project waits.
    clear(design_proposal_card_);
    const std::vector<design::Proposal> proposed = state ? state->proposal() : std::vector<design::Proposal>{};
    design_proposal_card_.set_visible(!proposed.empty());
    if (!proposed.empty()) {
        design_proposal_card_.add_css_class("design-bar");
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        words->set_hexpand(true);
        auto* title = live_words(design::kSystemToReview, "design-bar-title");
        words->append(*title);
        auto* detail = live_words(design::kept_line(proposed) + " · " + design::kProposalFolder + "/", "dim-label");
        detail->set_ellipsize(Pango::EllipsizeMode::END);
        words->append(*detail);
        design_proposal_card_.append(*words);
        auto* open = live_button(design::kOpenReview, true);
        open->set_valign(Gtk::Align::CENTER);
        open->signal_clicked().connect([this] {
            Glib::signal_idle().connect_once([this] {
                design_review_open_ = true;
                design_shown_.clear();
                open_panel("design");
                refresh_design();
            });
        });
        design_proposal_card_.append(*open);
    }
    clear(design_adjust_bar_);
    const std::vector<design::Adjustment> list = state ? state->adjustments() : std::vector<design::Adjustment>{};
    design_adjust_bar_.set_visible(!list.empty());
    if (list.empty()) return;
    design_adjust_bar_.add_css_class("design-bar");
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    // The words on their own line, so a narrow thread never cuts "3 adjustments · home.html" down; the buttons below,
    // to the right.
    auto* title = live_words(design::adjustments_bar(list), "design-bar-title");
    title->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    design_adjust_bar_.append(*title);
    auto* gap = Gtk::make_managed<Gtk::Box>();
    gap->set_hexpand(true);
    row->append(*gap);
    auto* before = Gtk::make_managed<Gtk::ToggleButton>("Before/After");
    before->add_css_class("header-button");
    before->set_active(state->showing_before());
    before->set_tooltip_text("Show the frame without the adjustments, then with them");
    before->signal_toggled().connect([this, before] {
        const bool on = before->get_active();
        Glib::signal_idle().connect_once([this, on] {
            if (design::DesignState* now = controller_.design_state()) now->show_before(on);
        });
    });
    row->append(*before);
    auto* undo = live_button("Undo");
    undo->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            if (design::DesignState* now = controller_.design_state()) now->undo_adjustment();
        });
    });
    row->append(*undo);
    auto* clear_all = live_button("Clear");
    clear_all->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            if (design::DesignState* now = controller_.design_state()) now->clear_adjustments();
        });
    });
    row->append(*clear_all);
    auto* apply = live_button("Apply myself");
    apply->set_sensitive(!controller_.running);
    apply->set_tooltip_text("Write simple cases straight to the frame: an inline style or a token's value. Undo covers it, and Mason is told.");
    apply->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            design::DesignState* now = controller_.design_state();
            const Session* session = controller_.session();
            if (!now || !session) return;
            const std::vector<design::Adjustment> pending = now->adjustments();
            design::Applied applied;
            const Workspace workspace(session->workspace);
            if (controller_.design_change([&](Session& updated) { applied = design::apply_adjustments(workspace, updated, pending); })) {
                now->clear_adjustments();
                if (!applied.skipped.empty()) controller_.notice.emit("Mason could not tell where to write " + join(applied.skipped, ", ") + ". Send it to Mason instead.");
            }
        });
    });
    row->append(*apply);
    auto* send = live_button("Send to Mason", true);
    send->set_sensitive(!controller_.running);
    send->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { design_send_adjustments(); }); });
    row->append(*send);
    design_adjust_bar_.append(*row);
}

Gtk::Widget* MainWindow::design_properties() {
    auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    column->add_css_class("design-knobs");
    column->set_size_request(260, -1);
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session) return column;
    if (design_selected_.empty()) {
        column->append(*live_words("Properties", "result-headline"));
        auto* none = live_words("Click an element in the frame, or drag to select several. Changes show live and stay pending until you send or apply them.", "dim-label");
        none->set_wrap(true);
        none->set_max_width_chars(30);
        column->append(*none);
        return column;
    }
    const json first = design_selected_.front();
    const std::string heading = design_selected_.size() == 1 ? first.value("selector", "") : std::to_string(design_selected_.size()) + " elements";
    auto* head = live_words(heading, "result-headline");
    head->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
    column->append(*head);
    if (design_selected_.size() == 1 && !first.value("text", "").empty()) column->append(*live_words("\"" + first.value("text", "") + "\"", "dim-label"));
    const auto snapshot = state->now();
    const std::vector<design::Adjustment> pending = state->adjustments();
    const std::string frame = design_focus_;
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    scroll->set_vexpand(true);
    scroll->set_min_content_height(360);
    auto* rows = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
    std::string group;
    for (const design::Property& property : design::properties()) {
        if (group != property.group) {
            group = property.group;
            std::string upper = group;
            for (char& c : upper) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
            auto* section = live_words(upper, "design-section");
            section->set_margin_top(8);
            rows->append(*section);
        }
        const json styles = first.contains("styles") && first["styles"].is_object() ? first["styles"] : json::object();
        const json tokens = first.contains("tokens") && first["tokens"].is_object() ? first["tokens"] : json::object();
        const std::string now = styles.value(property.css, "");
        const std::string token = tokens.value(property.css, "");
        std::string after;
        for (const design::Adjustment& item : pending) {
            if (item.frame == frame && item.selector == first.value("selector", "") && item.property == property.css) after = item.after;
        }
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        auto* name = live_words(property.label, "design-prop-name");
        name->set_size_request(78, -1);
        line->append(*name);
        auto* values = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
        values->set_hexpand(true);
        auto* entry = Gtk::make_managed<Gtk::Entry>();
        entry->add_css_class("design-prop-value");
        entry->set_text(!after.empty() ? after : !token.empty() ? token : now);
        entry->set_tooltip_text(token.empty() ? now : token + " · " + now);
        entry->set_width_chars(12);
        const auto commit = [this, frame, property, now](const std::string& value) {
            Glib::signal_idle().connect_once([this, frame, property, now, value] {
                design::DesignState* live = controller_.design_state();
                if (!live || trim(value).empty()) return;
                for (const json& item : design_selected_) {
                    const json styles = item.contains("styles") && item["styles"].is_object() ? item["styles"] : json::object();
                    design::Adjustment adjustment{frame, item.value("selector", ""), item.value("text", ""), property.css, styles.value(property.css, now), trim(value)};
                    if (adjustment.before == adjustment.after) continue;
                    live->adjust(adjustment);
                }
            });
        };
        entry->signal_activate().connect([entry, commit] {
            std::string value = entry->get_text();
            // A token typed by name stands for its value.
            if (starts_with(trim(value), "--")) value = "var(" + trim(value) + ")";
            commit(value);
        });
        values->append(*entry);
        if (!after.empty()) values->append(*live_words(token.empty() ? now : token, "design-prop-old"));
        line->append(*values);
        // A value from a token offers the tokens first (board I).
        const std::vector<design::Token> offered = design::tokens_for(property.css, snapshot->tokens);
        if (!offered.empty()) {
            auto* tokens_button = Gtk::make_managed<Gtk::MenuButton>();
            tokens_button->set_icon_name("pan-down-symbolic");
            tokens_button->add_css_class("flat");
            tokens_button->set_tooltip_text("Tokens");
            auto* popover = Gtk::make_managed<Gtk::Popover>();
            auto* menu = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
            menu->set_margin(6);
            for (const design::Token& item : offered) {
                auto* choice = Gtk::make_managed<Gtk::Button>();
                choice->add_css_class("flat");
                auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
                words->append(*live_words(item.name, "design-token"));
                words->append(*live_words(item.value, "design-swatch-value"));
                choice->set_child(*words);
                choice->signal_clicked().connect([popover, commit, name = item.name] {
                    popover->popdown();
                    commit("var(" + name + ")");
                });
                menu->append(*choice);
            }
            popover->set_child(*menu);
            tokens_button->set_popover(*popover);
            line->append(*tokens_button);
        }
        rows->append(*line);
    }
    scroll->set_child(*rows);
    column->append(*scroll);
    // Link to…: the element links to another frame, written as a user change (§8).
    auto* link = Gtk::make_managed<Gtk::MenuButton>();
    link->set_label("Link to…");
    link->add_css_class("header-button");
    link->set_sensitive(design_selected_.size() == 1 && !controller_.running);
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* menu = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
    menu->set_margin(6);
    for (const design::Frame& other : snapshot->frames) {
        if (other.path == frame || !other.variant_of.empty()) continue;
        auto* choice = Gtk::make_managed<Gtk::Button>(other.name());
        choice->add_css_class("flat");
        choice->signal_clicked().connect([this, popover, frame, target = other.path, selector = first.value("selector", ""), text = first.value("text", "")] {
            popover->popdown();
            Glib::signal_idle().connect_once([this, frame, target, selector, text] {
                const Session* current = controller_.session();
                if (!current) return;
                const Workspace workspace(current->workspace);
                controller_.design_change([&](Session& updated) { design::link_element(workspace, updated, frame, selector, text, target); });
            });
        });
        menu->append(*choice);
    }
    popover->set_child(*menu);
    link->set_popover(*popover);
    link->set_halign(Gtk::Align::START);
    column->append(*link);
    return column;
}

void MainWindow::design_send_adjustments() {
    design::DesignState* state = controller_.design_state();
    if (!state || controller_.running) return;
    const std::vector<design::Adjustment> list = state->adjustments();
    if (list.empty()) return;
    const std::string text = design::adjustments_request(list);
    const auto finish = [this, box = controller_.box()](const std::string& request, const std::string& before_png, const std::string& after_png) {
        // The pictures take a moment. When another session is in view by then, or a request runs, the adjustments wait here.
        if (controller_.box() != box || controller_.running) return;
        const auto attached = controller_.draft().pictures;
        if (!before_png.empty()) controller_.attach_picture("before.png", data_url(before_png));
        if (!after_png.empty()) controller_.attach_picture("after.png", data_url(after_png));
        if (!controller_.send(request)) {
            controller_.draft().pictures = attached;
            refresh_composer();
            return;
        }
        if (design::DesignState* now = controller_.design_state()) now->clear_adjustments();
        design_selected_.clear();
    };
#ifdef MASON_HAVE_WEBKIT
    const auto tile = design_tiles_.find(design_focus_);
    if (tile != design_tiles_.end() && tile->second.view) {
        // The visible frame before and after (the same on every platform): the adjustments taken off, a picture, put
        // back, another.
        GtkWidget* view = tile->second.view;
        json applied = json::array();
        for (const design::Adjustment& item : list) applied.push_back({{"selector", item.selector}, {"property", item.property}, {"after", item.after}});
        const std::string hide = "window.__masonOutline && window.__masonOutline([]); window.__masonApply && window.__masonApply([]); ''";
        const std::string show = "window.__masonApply && window.__masonApply(" + applied.dump() + "); ''";
        run_script(view, hide, [this, view, show, text, finish](std::string) {
            snapshot_view(view, [this, view, show, text, finish](std::string before_png) {
                run_script(view, show, [this, view, text, finish, before_png](std::string) {
                    snapshot_view(view, [text, finish, before_png](std::string after_png) { finish(text, before_png, after_png); });
                });
            });
        });
        return;
    }
#endif
    finish(text, "", "");
}

// ---- §4 a design system read from the project -----------------------------------------------------------------------------

void MainWindow::design_read_system() {
    const Session* session = controller_.session();
    if (!session) return;
    const std::string project = Workspace(session->workspace).root();
    const std::weak_ptr<bool> alive = design_alive_;
    controller_.notice.emit("Reading the project's styles, components, fonts and logo…");
    std::thread([this, alive, project] {
        std::string sources;
        std::vector<design::Proposal> items;
        try {
            items = design::read_system_from(project, &sources);
            if (!items.empty()) design::save_proposal(project, items, fs::path(project).filename().string(), sources);
        } catch (const std::exception&) {
        }
        Glib::signal_idle().connect_once([this, alive, items, sources] {
            if (alive.expired()) return;
            design::DesignState* state = controller_.design_state();
            if (!state) return;
            if (items.empty()) {
                controller_.notice.emit("Mason found no colours, type or spacing to read in this project. Make a design system with Mason instead.");
                return;
            }
            state->set_proposal(items, sources);
            design_review_open_ = true;
            design_shown_.clear();
            open_panel("design");
        });
    }).detach();
}

void MainWindow::build_system_review() {
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session) return;
    const std::vector<design::Proposal> items = state->proposal();
    auto* back = live_button("‹ All frames");
    back->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            // The proposal keeps waiting in .mason/design-proposal/; the card's Open review comes back to it.
            design_review_open_ = false;
            design_shown_.clear();
            refresh_design();
        });
    });
    design_row_.append(*back);
    auto* title = live_words("Design system from this project", "design-frame-name");
    title->set_hexpand(true);
    design_row_.append(*title);
    design_row_.append(*live_words(design::kept_line(items), "result-count"));
    auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
    card->add_css_class("design-bar");
    auto* sources = live_words(state->proposal_sources(), "dim-label");
    sources->set_wrap(true);
    card->append(*sources);
    const std::vector<std::pair<std::string, std::vector<std::string>>> sections = {
        {"COLOURS", {"colour"}}, {"TYPE", {"type"}}, {"SPACING", {"spacing"}}, {"RADIUS AND SHADOW", {"radius", "shadow"}}, {"COMPONENTS", {"component", "logo"}}};
    for (const auto& [heading, kinds] : sections) {
        bool any = false;
        for (size_t index = 0; index < items.size(); index++) {
            const design::Proposal& item = items[index];
            if (std::find(kinds.begin(), kinds.end(), item.kind) == kinds.end()) continue;
            if (!any) {
                auto* section = live_words(heading, "design-section");
                section->set_margin_top(10);
                card->append(*section);
                any = true;
            }
            auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
            row->add_css_class("design-review-row");
            if (!item.kept) row->add_css_class("design-review-dropped");
            // The sample: a swatch for a colour, the words in the face for type, the value otherwise.
            Gdk::RGBA colour;
            if (item.kind == "colour" && colour.set(item.value)) {
                auto* chip = Gtk::make_managed<Gtk::DrawingArea>();
                chip->set_content_width(28);
                chip->set_content_height(28);
                chip->set_valign(Gtk::Align::CENTER);
                chip->set_draw_func([colour](const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
                    cr->rectangle(0.5, 0.5, width - 1, height - 1);
                    cr->set_source_rgba(colour.get_red(), colour.get_green(), colour.get_blue(), colour.get_alpha());
                    cr->fill_preserve();
                    cr->set_source_rgba(0, 0, 0, 0.16);
                    cr->set_line_width(1);
                    cr->stroke();
                });
                row->append(*chip);
            } else if (item.kind == "type") {
                auto* sample = Gtk::make_managed<Gtk::Label>("Aa");
                Pango::AttrList attributes;
                auto family = Pango::Attribute::create_attr_family(item.value);
                attributes.insert(family);
                auto sized = Pango::Attribute::create_attr_size_absolute(18 * PANGO_SCALE);
                attributes.insert(sized);
                sample->set_attributes(attributes);
                sample->set_size_request(28, -1);
                row->append(*sample);
            } else {
                auto* blank = Gtk::make_managed<Gtk::Box>();
                blank->set_size_request(28, 28);
                row->append(*blank);
            }
            auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
            words->set_hexpand(true);
            auto* top = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
            top->append(*live_words(item.name, ""));
            if (!item.token.empty()) top->append(*live_words(item.token, "design-token"));
            words->append(*top);
            auto* detail = live_words(item.value + (item.detail.empty() ? "" : " · " + item.detail), "design-swatch-value");
            detail->set_ellipsize(Pango::EllipsizeMode::END);
            words->append(*detail);
            row->append(*words);
            auto* pair = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
            pair->add_css_class("linked");
            for (const bool keep : {true, false}) {
                auto* choice = Gtk::make_managed<Gtk::ToggleButton>(keep ? "Keep" : "Drop");
                choice->add_css_class("design-choice");
                if (item.kept == keep) choice->add_css_class("design-choice-on");
                choice->set_active(item.kept == keep);
                choice->signal_clicked().connect([this, index, keep] {
                    Glib::signal_idle().connect_once([this, index, keep] {
                        if (design::DesignState* now = controller_.design_state()) now->keep_item(index, keep);
                    });
                });
                pair->append(*choice);
            }
            pair->set_valign(Gtk::Align::CENTER);
            row->append(*pair);
            card->append(*row);
        }
    }
    auto* note = live_words("Only kept items are written to DESIGN.md and tokens.css.", "dim-label");
    note->set_margin_top(8);
    card->append(*note);
    auto* buttons = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    buttons->set_halign(Gtk::Align::END);
    auto* all = live_button("Keep all");
    all->signal_clicked().connect([this, count = items.size()] {
        Glib::signal_idle().connect_once([this, count] {
            if (design::DesignState* now = controller_.design_state()) {
                for (size_t index = 0; index < count; index++) now->keep_item(index, true);
            }
        });
    });
    auto* done = live_button("Done", true);
    done->set_sensitive(!controller_.running);
    done->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            design::DesignState* now = controller_.design_state();
            const Session* current = controller_.session();
            if (!now || !current) return;
            const std::vector<design::Proposal> chosen = now->proposal();
            const Workspace workspace(current->workspace);
            const std::string name = fs::path(workspace.root()).filename().string();
            if (controller_.design_change([&](Session& updated) { design::write_system(workspace, updated, chosen, name); })) now->set_proposal({}, "");
        });
    });
    buttons->append(*all);
    buttons->append(*done);
    card->append(*buttons);
    design_canvas_.append(*card);
    design_hint_.set_text("Keep or drop each item · Done writes design/DESIGN.md and design/tokens.css");
}

// ---- §5 History --------------------------------------------------------------------------------------------------------

Gtk::Widget* MainWindow::design_history_strip(const design::Frame& frame) {
    auto* column = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    const Session* session = controller_.session();
    if (!session) return column;
    const std::string root = Workspace(session->workspace).root();
    const std::vector<design::Version> list = design::versions(root, frame.path);
    column->append(*live_words(design::history_line(list.size()), "design-caption"));
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::NEVER);
    scroll->set_min_content_height(118);
    auto* strip = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    std::error_code failure;
    if (!design_play_pages_ && fs::is_directory(fs::path(root) / design::folder_of(session->workspace), failure))
        design_play_pages_ = std::make_shared<browser::PageServer>(Workspace((fs::path(root) / design::folder_of(session->workspace)).string()));
    for (size_t index = 0; index < list.size(); index++) {
        const design::Version& version = list[index];
        auto* card = Gtk::make_managed<Gtk::Button>();
        card->add_css_class("flat");
        auto* inside = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
        inside->add_css_class("design-version");
        if (version.file == design_version_) inside->add_css_class("design-version-selected");
        const int tw = 120, th = std::max(40, static_cast<int>(120.0 * frame.height / std::max(1, frame.width)));
        auto* picture = Gtk::make_managed<Gtk::Overlay>();
        picture->set_size_request(tw, std::min(th, 80));
#ifdef MASON_HAVE_WEBKIT
        if (index < 12) {
            // The newest twelve as small pictures; older ones by their words alone.
            WebKitUserContentManager* manager = webkit_user_content_manager_new();
            GtkWidget* view = project_web_view(manager);
            g_object_unref(manager);
            gtk_widget_set_can_target(view, FALSE);
            GtkWidget* shown = scaled_frame_view(view, std::max(1, frame.width), std::max(1, frame.height), static_cast<double>(tw) / std::max(1, frame.width));
            try {
                const std::string text = design::version_text(root, frame.path, version.file);
                const std::string inside_path = frame.path.substr(std::min(frame.path.size(), design::folder_of(session->workspace).size() + 1));
                const std::string base = design_play_pages_ ? design_play_pages_->address_of(inside_path) : "";
                webkit_web_view_load_html(WEBKIT_WEB_VIEW(view), text.c_str(), base.empty() ? nullptr : base.c_str());
            } catch (const std::exception&) {
            }
            auto* clip = Gtk::make_managed<Gtk::ScrolledWindow>();
            clip->set_policy(Gtk::PolicyType::EXTERNAL, Gtk::PolicyType::EXTERNAL);
            clip->set_size_request(tw, std::min(th, 80));
            clip->set_child(*Glib::wrap(shown));
            clip->set_can_target(false);
            picture->set_child(*clip);
        }
#endif
        if (index == 0) {
            auto* now = live_words("Now", "design-now");
            now->set_halign(Gtk::Align::START);
            now->set_valign(Gtk::Align::START);
            now->set_margin(4);
            picture->add_overlay(*now);
        }
        inside->append(*picture);
        const std::string title = design::version_title(version);
        auto* who = live_words(title.substr(0, title.find(" · ", title.find(" · ") + 3)), "caption");
        who->set_ellipsize(Pango::EllipsizeMode::END);
        who->set_max_width_chars(16);
        inside->append(*who);
        if (version.name) {
            auto* named = live_words("Named: " + *version.name, "design-token");
            named->set_ellipsize(Pango::EllipsizeMode::END);
            named->set_max_width_chars(16);
            inside->append(*named);
        }
        card->set_child(*inside);
        card->set_tooltip_text(title);
        card->signal_clicked().connect([this, file = version.file] {
            Glib::signal_idle().connect_once([this, file] {
                design_version_ = design_version_ == file ? "" : file;
                design_version_before_ = false;
                design_shown_.clear();
                refresh_design();
            });
        });
        strip->append(*card);
    }
    scroll->set_child(*strip);
    column->append(*scroll);
    return column;
}

Gtk::Widget* MainWindow::design_version_header(const design::Frame& frame) {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    row->add_css_class("design-bar");
    const Session* session = controller_.session();
    if (!session) return row;
    const std::string root = Workspace(session->workspace).root();
    std::optional<design::Version> shown;
    for (const design::Version& version : design::versions(root, frame.path)) {
        if (version.file == design_version_) shown = version;
    }
    if (!shown) return row;
    auto* title = live_words(design::version_title(*shown) + (shown->name ? " · " + *shown->name : ""), "design-bar-title");
    title->set_hexpand(true);
    title->set_ellipsize(Pango::EllipsizeMode::END);
    row->append(*title);
    auto* before = Gtk::make_managed<Gtk::ToggleButton>("Before/After");
    before->add_css_class("header-button");
    before->set_active(design_version_before_);
    before->set_tooltip_text("This version, then the current one");
    before->signal_toggled().connect([this, before] {
        const bool on = before->get_active();
        Glib::signal_idle().connect_once([this, on] {
            design_version_before_ = on;
            design_shown_.clear();
            refresh_design();
        });
    });
    row->append(*before);
    auto* name = Gtk::make_managed<Gtk::MenuButton>();
    name->set_label("Name this version");
    name->add_css_class("header-button");
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    content->set_margin(8);
    auto* entry = Gtk::make_managed<Gtk::Entry>();
    entry->set_placeholder_text("Approved by Sam");
    if (shown->name) entry->set_text(*shown->name);
    auto* save = live_button("Save", true);
    const auto submit = [this, popover, entry, root, path = frame.path, file = shown->file] {
        const std::string text = trim(entry->get_text());
        popover->popdown();
        if (text.empty()) return;
        Glib::signal_idle().connect_once([this, root, path, file, text] {
            try {
                design::name_version(root, path, file, text);
            } catch (const std::exception& error) {
                controller_.notice.emit(error.what());
            }
            design_shown_.clear();
            refresh_design();
        });
    };
    save->signal_clicked().connect(submit);
    entry->signal_activate().connect(submit);
    content->append(*entry);
    content->append(*save);
    popover->set_child(*content);
    name->set_popover(*popover);
    row->append(*name);
    auto* restore = live_button("Restore", true);
    restore->set_sensitive(!controller_.running);
    restore->set_tooltip_text("Write this version back as your change: Undo covers it, and Mason is told");
    restore->signal_clicked().connect([this, path = frame.path, file = shown->file] {
        Glib::signal_idle().connect_once([this, path, file] {
            const Session* current = controller_.session();
            if (!current) return;
            const Workspace workspace(current->workspace);
            if (controller_.design_change([&](Session& updated) { design::restore_version(workspace, updated, path, file); })) {
                design_version_.clear();
                design_shown_.clear();
                refresh_design();
            }
        });
    });
    row->append(*restore);
    auto* close = Gtk::make_managed<Gtk::Button>();
    close->set_icon_name("window-close-symbolic");
    close->add_css_class("flat");
    close->set_tooltip_text("Back to the current version");
    close->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            design_version_.clear();
            design_shown_.clear();
            refresh_design();
        });
    });
    row->append(*close);
    return row;
}

// ---- §6 the guided start -------------------------------------------------------------------------------------------------

void MainWindow::refresh_start_panel() {
    clear(design_start_);
    design_start_.set_visible(design_start_open_);
    if (!design_start_open_) return;
    design_start_.add_css_class("design-bar");
    auto* head = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* title = live_words(design::kStartLabel, "design-bar-title");
    title->set_hexpand(true);
    head->append(*title);
    auto* close = Gtk::make_managed<Gtk::Button>();
    close->set_icon_name("window-close-symbolic");
    close->add_css_class("flat");
    close->set_tooltip_text("Close");
    close->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            design_start_open_ = false;
            refresh_start_panel();
            refresh_composer();
        });
    });
    head->append(*close);
    design_start_.append(*head);
    const auto line = [this](const std::string& label) {
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
        auto* name = live_words(label, "design-prop-name");
        name->set_size_request(104, -1);
        row->append(*name);
        design_start_.append(*row);
        return row;
    };
    const auto chip = [this](Gtk::Box* row, const std::string& words, bool on, std::function<void()> act) {
        auto* button = Gtk::make_managed<Gtk::Button>(words);
        button->add_css_class("design-choice");
        if (on) button->add_css_class("design-choice-on");
        button->signal_clicked().connect([this, act] {
            Glib::signal_idle().connect_once([this, act] {
                act();
                refresh_start_panel();
            });
        });
        row->append(*button);
    };
    Gtk::Box* what = line("What");
    for (const auto& [key, words] : design::start_whats()) chip(what, words, design_start_choices_.what == key, [this, key = key] { design_start_choices_.what = key; });
    Gtk::Box* look = line("Look");
    chip(look, "Sketch", design_start_choices_.look == "sketch", [this] { design_start_choices_.look = "sketch"; });
    chip(look, "Finished", design_start_choices_.look == "finished", [this] { design_start_choices_.look = "finished"; });
    Gtk::Box* system = line("Design system");
    design::DesignState* state = controller_.design_state();
    const auto snapshot = state ? state->now() : nullptr;
    if (snapshot && !snapshot->systems.empty()) {
        for (const std::string& folder : snapshot->systems) {
            std::string shown = folder;
            if (snapshot->system && snapshot->system->folder == folder) shown = snapshot->system->name + " (" + folder + "/)";
            chip(system, shown, design_start_choices_.system == folder, [this, folder, shown] {
                design_start_choices_.system = folder;
                design_start_choices_.system_name = shown.substr(0, shown.find(" ("));
            });
        }
        chip(system, "None yet", design_start_choices_.system.empty(), [this] {
            design_start_choices_.system.clear();
            design_start_choices_.system_name.clear();
        });
    } else {
        system->append(*live_words("None yet", "dim-label"));
        auto* make = live_button("Make one first");
        make->set_sensitive(!controller_.running);
        make->signal_clicked().connect([this] {
            Glib::signal_idle().connect_once([this] {
                design_start_open_ = false;
                refresh_start_panel();
                controller_.send(design::system_request());
            });
        });
        system->append(*make);
    }
    Gtk::Box* references = line("References");
    auto* attach = live_button("Attach pictures");
    attach->signal_clicked().connect([this] { choose_images(); });
    references->append(*attach);
    auto* capture = Gtk::make_managed<Gtk::MenuButton>();
    capture->set_label("Capture a page…");
    capture->add_css_class("header-button");
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* content = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    content->set_margin(8);
    auto* entry = Gtk::make_managed<Gtk::Entry>();
    entry->set_placeholder_text("index.html or http://127.0.0.1:5173/");
    entry->set_width_chars(30);
    auto* take = live_button("Capture", true);
    const auto submit = [this, popover, entry] {
        const std::string page = trim(entry->get_text());
        popover->popdown();
        if (page.empty()) return;
        design_start_choices_.references.push_back("capture:" + page);
        Glib::signal_idle().connect_once([this] { design_capture_page(); });
    };
    take->signal_clicked().connect(submit);
    entry->signal_activate().connect(submit);
    content->append(*entry);
    content->append(*take);
    popover->set_child(*content);
    capture->set_popover(*popover);
    references->append(*capture);
    for (const std::string& reference : design_start_choices_.references) {
        if (!starts_with(reference, "capture:")) references->append(*live_words(fs::path(reference).filename().string(), "design-token"));
    }
    Gtk::Box* describe = line("Describe it");
    describe->append(*live_words("In the message box below", "dim-label"));
    auto* note = live_words(design::kStartFootnote, "dim-label");
    note->add_css_class("caption");
    note->set_wrap(true);
    design_start_.append(*note);
}

void MainWindow::design_capture_page() {
    // "Capture a page…": the page is captured with browse_page's capture step, saved under design/assets/.
    std::string page;
    for (auto it = design_start_choices_.references.begin(); it != design_start_choices_.references.end(); ++it) {
        if (starts_with(*it, "capture:")) {
            page = it->substr(8);
            design_start_choices_.references.erase(it);
            break;
        }
    }
    const Session* session = controller_.session();
    if (page.empty() || !session) return;
    const std::string project = Workspace(session->workspace).root();
    const std::weak_ptr<bool> alive = design_alive_;
    controller_.notice.emit("Capturing " + page + "…");
    std::thread([this, alive, project, page] {
        std::string saved, said;
        try {
            const Workspace workspace(project);
            std::string stem = fs::path(page).stem().string();
            if (starts_with(page, "http://") || starts_with(page, "https://")) {
                static const rx::regex local("^https?://(127\\.0\\.0\\.1|localhost|\\[::1\\])(:[0-9]+)?(/|$)", rx::regex::icase);
                if (!rx::regex_search(page, local)) throw Error("Mason captures pages on this computer only: a project page, or the address of its preview.");
                stem = "page";
            }
            if (stem.empty()) stem = "page";
            const std::string name = design::free_name(fs::path(project) / "design" / "assets", stem + "-capture", ".png");
            const fs::path picture = fs::path(project) / "design" / "assets" / name;
            std::error_code failure;
            fs::create_directories(picture.parent_path(), failure);
            if (starts_with(page, "http")) {
                browser::render_page(workspace, page, 1440, 900, picture);
            } else {
                const browser::Result result = browser::run(workspace, page, json::array({{{"action", "capture"}, {"selector", "body"}}}), nullptr, picture);
                for (const browser::Capture& capture : result.captures) said = browser::save_capture(workspace, capture);
            }
            saved = "design/assets/" + name;
        } catch (const std::exception& error) {
            said = error.what();
        }
        Glib::signal_idle().connect_once([this, alive, saved, said] {
            if (alive.expired()) return;
            if (!saved.empty()) {
                design_start_choices_.references.push_back(saved);
                controller_.notice.emit("Saved " + saved);
            } else {
                controller_.notice.emit(said);
            }
            refresh_start_panel();
        });
    }).detach();
}

std::string MainWindow::design_compose(const std::string& text) {
    std::string out = text;
    if (design_start_open_) {
        // The panel's choices go first; the skill skips the questions they answer (§6).
        out = design::start_request(design_start_choices_, text);
        design_start_open_ = false;
        refresh_start_panel();
    }
    design::DesignState* state = controller_.design_state();
    if (!state) return out;
    for (const auto& [frame, marks] : state->marks()) {
        if (marks.empty()) continue;
        // The drawing goes as a picture of the frame with the marks, and the marks by element for models without
        // vision (§7).
        const json captured = json::parse(design_draw_elements_.empty() ? "{}" : design_draw_elements_, nullptr, false);
        const bool same = captured.is_object() && captured.value("frame", "") == frame;
        const std::vector<design::Element> elements = same && captured.contains("elements") ? design::elements_of(captured["elements"]) : std::vector<design::Element>{};
        // A message that came back to the box has it already.
        const std::string drawn = "The user drew on " + frame + ": " + design::describe_marks(marks, elements) + ".";
        if (out.find(drawn) == std::string::npos) out += "\n\n" + drawn;
        if (same && !design_draw_png_.empty()) {
            if (const std::optional<design::Picture> picture = design::decode_png(design_draw_png_)) {
                const double scale = picture->width / std::max(1.0, captured.value("width", 1.0));
                controller_.attach_picture("drawing-" + fs::path(frame).stem().string() + ".png", data_url(design::encode_png(design::with_marks(*picture, marks, scale, frame_ink()))));
            }
        }
        if (const Session* session = controller_.session()) design_marks_sent_ = session->id;
    }
    return out;
}

// ---- §7 Draw ---------------------------------------------------------------------------------------------------------------

Gtk::Widget* MainWindow::design_draw_tools() {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    for (const auto& [key, words] : std::vector<std::pair<std::string, std::string>>{{"pen", "Pen"}, {"arrow", "Arrow"}, {"box", "Box"}, {"eraser", "Eraser"}}) {
        auto* tool = Gtk::make_managed<Gtk::Button>(words);
        tool->add_css_class("header-button");
        if (design_pen_ == key) tool->add_css_class("design-pen-on");
        tool->signal_clicked().connect([this, key] {
            Glib::signal_idle().connect_once([this, key] {
                design_pen_ = key;
                design_shown_.clear();
                refresh_design();
            });
        });
        row->append(*tool);
    }
    auto* clear_marks = live_button("Clear");
    clear_marks->signal_clicked().connect([this] {
        Glib::signal_idle().connect_once([this] {
            if (design::DesignState* state = controller_.design_state()) state->clear_marks();
        });
    });
    row->append(*clear_marks);
    const std::string what = design_pen_ == "pen" ? "Pen" : design_pen_ == "arrow" ? "Arrow" : design_pen_ == "box" ? "Box" : "Eraser";
    auto* hint = live_words(what + " · marks sit over the frame and are not part of it", "dim-label");
    hint->set_margin_start(8);
    hint->set_ellipsize(Pango::EllipsizeMode::END);
    row->append(*hint);
    return row;
}

Gtk::Widget* MainWindow::design_draw_layer(const design::Frame& frame, double scale) {
    auto* area = Gtk::make_managed<Gtk::DrawingArea>();
    area->add_css_class("design-token");
    area->set_cursor(Gdk::Cursor::create("crosshair"));
    // The stroke being drawn, in frame coordinates, before it is a mark.
    auto stroke = std::make_shared<design::Mark>();
    area->set_draw_func([this, path = frame.path, scale, stroke, colour = frame_ink_rgba()](const Cairo::RefPtr<Cairo::Context>& cr, int, int) {
        cr->set_source_rgba(colour.get_red(), colour.get_green(), colour.get_blue(), 1);
        cr->set_line_width(3);
        cr->set_line_cap(Cairo::Context::LineCap::ROUND);
        cr->set_line_join(Cairo::Context::LineJoin::ROUND);
        std::vector<design::Mark> marks;
        if (design::DesignState* state = controller_.design_state()) {
            const auto all = state->marks();
            if (const auto found = all.find(path); found != all.end()) marks = found->second;
        }
        if (!stroke->points.empty()) marks.push_back(*stroke);
        for (const design::Mark& mark : marks) {
            if (mark.points.empty()) continue;
            const auto& a = mark.points.front();
            const auto& b = mark.points.back();
            if (mark.kind == "box") {
                cr->rectangle(std::min(a.first, b.first) * scale, std::min(a.second, b.second) * scale, std::abs(b.first - a.first) * scale, std::abs(b.second - a.second) * scale);
                cr->stroke();
            } else if (mark.kind == "arrow") {
                arrow(cr, a.first * scale, a.second * scale, b.first * scale, b.second * scale);
            } else {
                cr->move_to(a.first * scale, a.second * scale);
                for (const auto& point : mark.points) cr->line_to(point.first * scale, point.second * scale);
                cr->stroke();
            }
        }
    });
    auto drag = Gtk::GestureDrag::create();
    drag->signal_drag_begin().connect([this, area, stroke, path = frame.path, scale](double x, double y) {
        if (design_pen_ == "eraser") {
            // The eraser takes off the mark nearest the click.
            design::DesignState* state = controller_.design_state();
            if (!state) return;
            const auto all = state->marks();
            const auto found = all.find(path);
            if (found == all.end()) return;
            double best = 1e18;
            size_t index = SIZE_MAX;
            for (size_t i = 0; i < found->second.size(); i++) {
                for (const auto& point : found->second[i].points) {
                    const double d = std::hypot(point.first * scale - x, point.second * scale - y);
                    if (d < best) {
                        best = d;
                        index = i;
                    }
                }
            }
            if (index != SIZE_MAX && best < 40) Glib::signal_idle().connect_once([this, path, index] {
                if (design::DesignState* now = controller_.design_state()) now->erase_mark(path, index);
            });
            return;
        }
        stroke->kind = design_pen_;
        stroke->points = {{x / scale, y / scale}};
        area->queue_draw();
    });
    drag->signal_drag_update().connect([this, area, stroke, drag_ptr = drag.get(), scale](double dx, double dy) {
        if (stroke->points.empty()) return;
        double sx = 0, sy = 0;
        drag_ptr->get_start_point(sx, sy);
        const std::pair<double, double> point{(sx + dx) / scale, (sy + dy) / scale};
        if (stroke->kind == "pen") stroke->points.push_back(point);
        else stroke->points = {stroke->points.front(), point};
        area->queue_draw();
    });
    drag->signal_drag_end().connect([this, stroke, path = frame.path](double, double) {
        if (stroke->points.size() < 2) {
            stroke->points.clear();
            return;
        }
        const design::Mark mark = *stroke;
        stroke->points.clear();
        Glib::signal_idle().connect_once([this, path, mark] {
            if (design::DesignState* state = controller_.design_state()) state->add_mark(path, mark);
        });
    });
    area->add_controller(drag);
    // The picture and the elements the marks are described by, taken from the frame once it has drawn.
    Glib::signal_timeout().connect_once([this] { design_capture_drawing(); }, 700);
    return area;
}

void MainWindow::design_capture_drawing() {
#ifdef MASON_HAVE_WEBKIT
    const auto tile = design_tiles_.find(design_focus_);
    if (tile == design_tiles_.end() || !tile->second.view || design_tool_ != "draw") return;
    GtkWidget* view = tile->second.view;
    const std::string frame = design_focus_;
    design::DesignState* state = controller_.design_state();
    const auto snapshot = state ? state->now() : nullptr;
    const design::Frame* found = snapshot ? snapshot->find(frame) : nullptr;
    const int width = found ? found->width : 1440;
    run_script(view, "window.__masonOutline && window.__masonOutline([]); window.__masonElements ? window.__masonElements() : '[]'", [this, view, frame, width](std::string elements) {
        const json list = json::parse(elements.empty() ? "[]" : elements, nullptr, false);
        design_draw_elements_ = json{{"frame", frame}, {"width", width}, {"elements", list.is_array() ? list : json::array()}}.dump();
        snapshot_view(view, [this](std::string png) { design_draw_png_ = png; });
    });
#endif
}

// ---- §8 Play ----------------------------------------------------------------------------------------------------------------

void MainWindow::leave_play() {
    design_play_ = false;
    design_play_trail_.clear();
    design_shown_.clear();
    refresh_design();
}

void MainWindow::build_play_view() {
    design::DesignState* state = controller_.design_state();
    const Session* session = controller_.session();
    if (!state || !session) return;
    const auto snapshot = state->now();
    const std::string start = design::start_frame(*snapshot);
    if (start.empty()) {
        design_play_ = false;
        return;
    }
    if (design_play_trail_.empty()) design_play_trail_.push_back(start);
    auto* back = live_button("‹ Back");
    back->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { leave_play(); }); });
    design_row_.append(*back);
    auto* title = live_words("Play · " + design::frame_name(design_play_trail_.back()), "design-frame-name");
    title->set_hexpand(true);
    design_row_.append(*title);
    design_row_.append(*live_words("Esc to leave", "dim-label"));
    std::vector<design::Frame> frames;
    for (const design::Frame& frame : snapshot->frames) {
        if (frame.variant_of.empty() && frame.deck.empty()) frames.push_back(frame);
    }
    // The dot strip: one dot a frame, the one shown in the accent colour; and the trail so far.
    auto* dots = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
    dots->set_halign(Gtk::Align::CENTER);
    auto* trail = live_words(design::play_trail(design_play_trail_), "dim-label");
    trail->set_halign(Gtk::Align::CENTER);
    const auto paint_dots = [dots, frames](const std::string& here) {
        clear(*dots);
        for (const design::Frame& frame : frames) {
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("design-dot");
            if (frame.path == here) dot->add_css_class("design-dot-here");
            dot->set_valign(Gtk::Align::CENTER);
            dot->set_tooltip_text(frame.name());
            dots->append(*dot);
        }
    };
    paint_dots(design_play_trail_.back());
    const design::Frame* shown = snapshot->find(design_play_trail_.back());
    const int available = std::max(320, (side_.get_width() > 0 ? side_.get_width() : 720) - 40);
    const int fw = shown ? shown->width : 1440, fh = shown ? shown->height : 900;
    const double scale = std::min(1.0, static_cast<double>(available) / fw);
    auto* frame_box = Gtk::make_managed<Gtk::Box>();
    frame_box->add_css_class("design-frame");
    frame_box->set_halign(Gtk::Align::START);
#ifdef MASON_HAVE_WEBKIT
    const std::string root = Workspace(session->workspace).root();
    std::error_code failure;
    if (!design_play_pages_ && fs::is_directory(fs::path(root) / snapshot->folder, failure)) design_play_pages_ = std::make_shared<browser::PageServer>(Workspace((fs::path(root) / snapshot->folder).string()));
    WebKitUserContentManager* manager = webkit_user_content_manager_new();
    GtkWidget* view = project_web_view(manager);
    g_object_unref(manager);
    GtkWidget* scaled = scaled_frame_view(view, fw, fh, scale);
    // Links move between frames: each page loaded is where Play is now.
    struct Parts {
        MainWindow* window;
        Gtk::Label* title;
        Gtk::Label* trail;
        std::function<void(const std::string&)> dots;
        std::string folder;
    };
    auto* parts = new Parts{this, title, trail, paint_dots, snapshot->folder};
    g_object_set_data_full(G_OBJECT(view), "mason-play", parts, +[](gpointer data) { delete static_cast<Parts*>(data); });
    g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer) {
        if (event != WEBKIT_LOAD_FINISHED) return;
        auto* held = static_cast<Parts*>(g_object_get_data(G_OBJECT(web), "mason-play"));
        const char* uri = webkit_web_view_get_uri(web);
        if (!held || !uri) return;
        std::string address = uri;
        const size_t path_at = address.find('/', address.find("//") + 2);
        std::string page = path_at == std::string::npos ? "" : address.substr(path_at + 1);
        page = page.substr(0, page.find_first_of("?#"));
        if (page.empty()) return;
        const std::string frame = held->folder + "/" + web::percent_decode(page);
        MainWindow* window = held->window;
        if (window->design_play_trail_.empty() || window->design_play_trail_.back() != frame) window->design_play_trail_.push_back(frame);
        held->title->set_text("Play · " + design::frame_name(frame));
        held->trail->set_text(design::play_trail(window->design_play_trail_));
        held->dots(frame);
    }), nullptr);
    if (design_play_pages_) {
        const std::string inside = design_play_trail_.back().substr(std::min(design_play_trail_.back().size(), snapshot->folder.size() + 1));
        webkit_web_view_load_uri(WEBKIT_WEB_VIEW(view), design_play_pages_->address_of(inside).c_str());
    }
    auto* clip = Gtk::make_managed<Gtk::ScrolledWindow>();
    clip->set_policy(Gtk::PolicyType::EXTERNAL, Gtk::PolicyType::EXTERNAL);
    clip->set_size_request(static_cast<int>(fw * scale), static_cast<int>(fh * scale));
    clip->set_child(*Glib::wrap(scaled));
    frame_box->append(*clip);
#else
    frame_box->append(*live_words("Play needs WebKitGTK to show the frames.", "dim-label"));
#endif
    design_canvas_.append(*frame_box);
    design_canvas_.append(*dots);
    design_canvas_.append(*trail);
    design_hint_.set_text("Links move between frames");
}

}  // namespace mason::app
