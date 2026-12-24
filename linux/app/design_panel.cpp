// The Design tab of the side panel (docs/design/design-tools.md §4, boards A–D): the canvas of frames in design/,
// comments, Edit text, Knobs, Variants, Export and Build it, and the thread's Drew N frames and design system cards.
// Every part reads the one design state of the project (core/design.hpp); none keeps its own copy.
#include "window.hpp"

#include "browser.hpp"
#include "loopback_gate.hpp"
#include "design.hpp"
#include "numbers.hpp"
#include "visuals.hpp"
#include "rx.hpp"

#include <cmath>
#include <thread>
#include <tuple>

#ifdef MASON_HAVE_WEBKIT
#include <webkit/webkit.h>
#endif

namespace mason::app {

#ifdef MASON_HAVE_WEBKIT
/// A frame's web view at its true size, shown scaled. WebKit's own zoom keeps text above a smallest size (about 9px
/// on screen), so a 16px button read 27px at a third of the size; laid out at the frame's width and scaled by GTK,
/// the page renders and reads exactly as the frame is at any zoom, media queries included. Input is scaled too.
void set_frame_scale(GtkWidget* view, int width, int height, double scale) {
    GtkWidget* fixed = gtk_widget_get_parent(view);
    if (!fixed || !GTK_IS_FIXED(fixed)) return;
    webkit_web_view_set_zoom_level(WEBKIT_WEB_VIEW(view), 1.0);
    gtk_widget_set_size_request(view, std::max(1, width), std::max(1, height));
    GskTransform* shrink = gsk_transform_scale(nullptr, static_cast<float>(scale), static_cast<float>(scale));
    gtk_fixed_set_child_transform(GTK_FIXED(fixed), view, shrink);
    gsk_transform_unref(shrink);
    gtk_widget_set_size_request(fixed, std::max(1, static_cast<int>(std::lround(width * scale))), std::max(1, static_cast<int>(std::lround(height * scale))));
}

GtkWidget* scaled_frame_view(GtkWidget* view, int width, int height, double scale) {
    GtkWidget* fixed = gtk_fixed_new();
    gtk_fixed_put(GTK_FIXED(fixed), view, 0, 0);
    gtk_widget_set_overflow(fixed, GTK_OVERFLOW_HIDDEN);
    gtk_widget_set_halign(fixed, GTK_ALIGN_START);
    gtk_widget_set_valign(fixed, GTK_ALIGN_START);
    set_frame_scale(view, width, height, scale);
    return fixed;
}
#endif

namespace {

Gtk::Label* design_words(const std::string& text, const char* css) {
    auto* made = Gtk::make_managed<Gtk::Label>(text);
    made->set_xalign(0);
    if (css && *css) made->add_css_class(css);
    return made;
}

std::string json_text(const std::string& text) { return json(text).dump(); }

std::string plural(size_t n, const char* one, const char* many) { return std::to_string(n) + " " + (n == 1 ? one : many); }

/// Put aside before a redraw and put back after it, so a frame keeps its scroll position.
const char* const kSaveScroll = "try { sessionStorage.setItem('__masonScroll', scrollX + ',' + scrollY); } catch (e) {}";
const char* const kRestoreScroll = "try { const at = (sessionStorage.getItem('__masonScroll') || '').split(','); if (at.length === 2) scrollTo(+at[0], +at[1]); } catch (e) {}";

/// A page is as wide as its frame: scrollbars take no room, as on a phone.
const char* const kNoScrollbars = "html,body{scrollbar-width:none!important}html::-webkit-scrollbar,body::-webkit-scrollbar{display:none!important}";

/// design-canvas.md §7: the parts pages share, measured at the page's own size, before its view grows to the whole page.
/// H is the height of its first screen. Then the page's height, now and whenever it changes.
const char* const kMeasureScript = R"JS((() => {
  function measureParts(h){
    const W=innerWidth,Y=scrollY,box=e=>e.getBoundingClientRect(),round=v=>Math.round(v*10)/10;
    const seen=e=>{const r=box(e);return r.width>0&&r.height>0&&getComputedStyle(e).visibility!=='hidden'};
    const all=(root,q)=>[...root.querySelectorAll(q)].filter(seen),size=e=>parseFloat(getComputedStyle(e).fontSize);
    const title=all(document,'h1')[0],head=all(document,'header,nav,[role=banner],[role=navigation]').find(e=>{const r=box(e);return r.top+Y<24&&r.width>=W*.6&&r.height<h*.4&&!(title&&e.contains(title)&&size(title)>=32)});
    const foot=all(document,'footer,[role=contentinfo]').filter(e=>box(e).width>=W*.6).pop();
    const filled=e=>{const s=getComputedStyle(e);return s.backgroundImage!=='none'||!/^(transparent|rgba\(.*, 0\))$/.test(s.backgroundColor)};
    let button=null;
    for(let a=title&&title.parentElement;a&&a!==document.body&&a.tagName!=='MAIN'&&!button;a=a.parentElement)
    button=all(a,'button,a,[role=button]').filter(e=>filled(e)&&e.textContent.trim()&&box(e).top+Y<h&&!(head&&head.contains(e))).sort((x,y)=>box(y).width*box(y).height-box(x).width*box(x).height)[0]||null;
    return {title:title?round(size(title)):null,header:head?round(box(head).height):null,headerLinks:head?all(head,'a').length:0,footer:foot?round(box(foot).height):null,footerLinks:foot?all(foot,'a').length:0,button:button?round(box(button).height):null};
  }
  let viewport = innerHeight, last = 0;
  const measure = () => {
    const height = Math.max(document.documentElement.scrollHeight, document.body.scrollHeight);
    if (viewport === innerHeight && height !== last) window.webkit.messageHandlers.pageHeight.postMessage(height);
    viewport = innerHeight; last = height;
  };
  document.fonts.ready.then(() => {
    // A page that shows a look being tried does not say what its file holds.
    if (!(window.__masonLook && window.__masonLook.set.length)) try { window.webkit.messageHandlers.designParts.postMessage(JSON.stringify(measureParts(H))); } catch (e) {}
    const size = new ResizeObserver(measure);
    size.observe(document.body); size.observe(document.documentElement);
    measure();
  });
})())JS";

/// §8: how far the open page runs past its right edge.
const char* const kOverScript = R"JS((() => {
  let asked = 0;
  const say = () => { asked = 0; const page = document.documentElement; window.webkit.messageHandlers.pageOver.postMessage(Math.max(0, Math.round(page.scrollWidth - page.clientWidth))); };
  addEventListener('resize', () => { if (!asked) asked = requestAnimationFrame(say); });
  document.fonts.ready.then(say);
})())JS";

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
    design_stage_.append(design_board_.fixed);
    design_stage_.append(design_canvas_);
    design_scroll_.set_child(design_stage_);
    build_design_board();
    design_canvas_.set_margin(12);
    design_over_.set_child(design_scroll_);
    design_over_.set_vexpand(true);
    build_design_look();
    build_design_grip();
    design_tools_row_.add_css_class("design-row");
    design_tools_row_.set_visible(false);
    design_film_.add_css_class("design-film");
    design_film_.set_halign(Gtk::Align::CENTER);
    design_film_.set_visible(false);
    design_.append(design_row_);
    design_.append(design_tools_row_);
    design_.append(design_over_);
    design_.append(design_film_);
    design_.append(design_hint_);
    design_row_.add_css_class("design-row");
    design_hint_.add_css_class("review-hint");
    design_hint_.set_xalign(0);
    design_hint_.set_ellipsize(Pango::EllipsizeMode::END);
    // Ctrl+wheel zooms, or changes the card size in By size and By page; F fits.
    auto scroll = Gtk::EventControllerScroll::create();
    scroll->set_flags(Gtk::EventControllerScroll::Flags::BOTH_AXES);
    scroll->set_propagation_phase(Gtk::PropagationPhase::CAPTURE);
    scroll->signal_scroll().connect([this, controller = scroll.get()](double dx, double dy) {
        const Gdk::ModifierType held = controller->get_current_event_state();
        if ((held & Gdk::ModifierType::CONTROL_MASK) != Gdk::ModifierType::CONTROL_MASK) {
            // design-live.md §0: once the user scrolls the canvas, it no longer follows the frame being drawn.
            if (controller_.running) design_user_scrolled_ = controller_.live_turn_id;
            // By size and By page scroll as any page does.
            if (design_board_.shown) return false;
            // Zoomed in, a frame fills the canvas and its page would take the wheel: the canvas pans first (Shift
            // pans sideways), and the frame's own page scrolls once the canvas is at its edge.
            if ((held & Gdk::ModifierType::SHIFT_MASK) == Gdk::ModifierType::SHIFT_MASK && dx == 0) std::swap(dx, dy);
            bool moved = false;
            const auto pan = [&moved](const Glib::RefPtr<Gtk::Adjustment>& along, double delta) {
                if (!along || delta == 0) return;
                const double page = along->get_page_size();
                const double step = delta * std::pow(std::max(1.0, page), 2.0 / 3.0);
                const double top = along->get_upper() - page;
                const double to = std::clamp(along->get_value() + step, along->get_lower(), std::max(along->get_lower(), top));
                if (std::abs(to - along->get_value()) < 0.5) return;
                along->set_value(to);
                moved = true;
            };
            pan(design_scroll_.get_vadjustment(), dy);
            pan(design_scroll_.get_hadjustment(), dx);
            return moved;
        }
        if (dy == 0) return true;
        if (design_board_.shown) {
            set_design_card_size(design_board_.zoom * std::exp(-dy * 0.1));
            return true;
        }
        const double now = design_zoom_ > 0 ? design_zoom_ : design_fit_;
        const double next = std::clamp(now * (dy < 0 ? 1.1 : 1 / 1.1), 0.1, 2.0);
        // A step across 100% stops on it, so true size is one wheel step away.
        design_zoom_ = (now < 1 && next > 1) || (now > 1 && next < 1) ? 1.0 : next;
        Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
        return true;
    }, false);
    design_.add_controller(scroll);
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([this](guint key, guint, Gdk::ModifierType state) {
        const bool plain = (state & (Gdk::ModifierType::CONTROL_MASK | Gdk::ModifierType::ALT_MASK)) == Gdk::ModifierType{};
        // Ctrl+0: 100%, as on Windows.
        const bool control_only = (state & (Gdk::ModifierType::CONTROL_MASK | Gdk::ModifierType::ALT_MASK)) == Gdk::ModifierType::CONTROL_MASK;
        if (design_board_.shown && (((key == GDK_KEY_0 || key == GDK_KEY_KP_0) && control_only) || ((key == GDK_KEY_f || key == GDK_KEY_F) && plain))) {
            // Automatic: the largest cards that show every group.
            Glib::signal_idle().connect_once([this] { set_design_card_size(0); });
            return true;
        }
        if ((key == GDK_KEY_0 || key == GDK_KEY_KP_0) && control_only) {
            design_zoom_ = 1;
            Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
            return true;
        }
        if ((key == GDK_KEY_f || key == GDK_KEY_F) && plain) {
            design_zoom_ = 0;
            Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
            return true;
        }
        // design-live.md §3 and §7: S selects, D draws (on the focused frame, or the first one).
        if ((key == GDK_KEY_s || key == GDK_KEY_S || key == GDK_KEY_d || key == GDK_KEY_D) && plain && !design_play_ && !design_comparing_) {
            const std::string tool = key == GDK_KEY_s || key == GDK_KEY_S ? "select" : "draw";
            Glib::signal_idle().connect_once([this, tool] {
                design::DesignState* state = controller_.design_state();
                if (!state) return;
                const auto snapshot = state->now();
                if (snapshot->frames.empty()) return;
                if (design_focus_.empty()) design_focus_ = snapshot->frames.front().path;
                design_tool_ = design_tool_ == tool ? "" : tool;
                design_shown_.clear();
                refresh_design();
            });
            return true;
        }
        if (plain && !design_play_ && !design_comparing_ && design_look_key(key)) return true;
        // Esc leaves Play and Compare.
        if (key == GDK_KEY_Escape && (design_play_ || design_comparing_)) {
            Glib::signal_idle().connect_once([this] {
                if (design_play_) leave_play();
                else if (design::DesignState* state = controller_.design_state()) state->set_comparison(std::nullopt);
            });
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
        open_design_look(false);
        clear_design_board();
        clear(design_canvas_);
        clear(design_film_);
        design_film_pages_.clear();
        design_film_.set_visible(false);
        design_shown_.clear();
        return;
    }
    if (design_canvas_session_ != session->id) {
        design_canvas_session_ = session->id;
        open_design_look(false);
        design_flow_ = false;
        design_source_.clear();
        design_by_page_ = false;
        design_card_size_ = 0;
    }
    const auto snapshot = state->now();
    const std::map<std::string, std::string> drawing = state->drawing();
    if (!design_focus_.empty() && !snapshot->find(design_focus_) && !drawing.count(design_focus_)) design_focus_.clear();
    const std::vector<design::VariantRun> runs = state->variants();
    const std::vector<ReviewComment> comments = design::comments(*session);
    if (design_link_snapshot_ != snapshot) {
        design_graph_ = design::links(*snapshot, state->project());
        design_link_snapshot_ = snapshot;
    }
    design_presentation_ = design::present(design_graph_, state->checks(), drawing, controller_.running && controller_.running_session == session->id,
                                            controller_.live_activities.empty() ? nullptr : &controller_.live_activities.back());
    const auto& checks = design_presentation_.checks;
    read_design_look();
    // Another page, a tool or History shows the page at its own width again.
    const bool narrow_open = design_open_.frame.path != design_focus_ || design_history_ || !(design_tool_.empty() || design_tool_ == "knobs");
    if (narrow_open) design_open_.width = 0;
    const std::optional<design::Comparison> comparison = state->comparison();
    const std::vector<design::Proposal> proposal = state->proposal();
    std::string print = session->id + "|" + design_focus_ + "|" + (design_flow_ ? "f" : design_by_page_ ? "p" : "s") + "|" + design_tool_ + "|" + std::to_string(design_zoom_) + "|" +
                        std::to_string(side_.get_width()) + "|" + (design_export_open_ ? "x" : "-") + (controller_.running ? "r" : "-") + (snapshot->system ? snapshot->system->name : "") + "|" +
                        (design_history_ ? "h" + design_version_ + (design_version_before_ ? "b" : "") : "-") + (design_play_ ? "p" : "-") + design_pen_ + design_compare_mode_ + "|" +
                        (design_look_.look ? "l" : "-") + (design_look_.open ? "o" : "-") + "|";
    // An open page fits the tab's height too.
    if (!design_focus_.empty()) print += std::to_string(design_open_height()) + "+" + std::to_string(design_look_.cover) + "|";
    for (const auto& link : design_presentation_.routes) print += link.from + ">" + link.to + (link.missing ? "?" : "=") + link.label + "|";
    for (const auto& link : design_graph_) print += link.missing ? link.to + "!" : "";
    // The frames with those being drawn: one that says its size while it is written goes to its own group.
    const std::vector<design::Frame> all_frames = design_frames(*snapshot);
    for (const design::Frame& frame : all_frames) print += frame.path + ":" + frame.size() + frame.declared + ",";
    print += "|";
    // A frame being drawn redraws itself; the canvas is rebuilt only when one starts or ends.
    for (const auto& [path, partial] : drawing) print += path + ",";
    print += "|";
    for (const design::VariantRun& run : runs) print += run.file + run.state + ",";
    for (const ReviewComment& item : comments) print += item.id;
    for (const ReviewComment& item : controller_.answering_pins) print += item.id;
    for (const auto& [path, check] : checks) print += path + design::check_state(&check) + std::to_string(check.issues().size());
    if (comparison) print += "c" + comparison->frame + comparison->page + std::to_string(comparison->list.size()) + comparison->error;
    print += design_review_open_ ? "R" : "-";
    for (const design::Proposal& item : proposal) print += item.kept ? "k" : "d";
    for (const auto& [frame, marks] : state->marks()) print += frame + std::to_string(marks.size());
    print += std::to_string(state->adjustments().size()) + (state->showing_before() ? "B" : "A");
    for (const json& item : design_selected_) print += item.value("selector", "");
    if (print == design_shown_) return;
    design_shown_ = print;
    design_tiles_.clear();
    design_missing_.clear();
    design_routes_.clear();
    design_progress_.clear();
    design_size_slider_ = nullptr;
    design_match_ = nullptr;
    design_all_match_ = nullptr;
    design_zoom_button_ = nullptr;
    design_open_.grip = nullptr;
    design_open_.pins.clear();
    mark_design_cards({});
    clear(design_row_);
    clear(design_tools_row_);
    design_tools_row_.set_visible(false);
    design_canvas_.set_margin_bottom(12 + design_look_.cover);
    const bool plain_canvas = !comparison && !design_play_ && (proposal.empty() || !design_review_open_);
    design_look_.card.set_visible(design_look_.open && plain_canvas && !all_frames.empty());
    ready_design_look();
    if (!plain_canvas || design_focus_.empty()) {
        design_film_.set_visible(false);
        clear(design_film_);
        design_film_pages_.clear();
        design_picturing_ = {};
        design_picture_stop_.disconnect();
    }
    clear(design_canvas_);
    design_comparing_ = comparison.has_value();
    // The other modes of the tab: Compare, the system review and Play.
    if (comparison) {
        show_design_board(false);
        build_compare_view();
        return;
    }
    if (!proposal.empty() && design_review_open_) {
        show_design_board(false);
        build_system_review();
        return;
    }
    if (design_play_) {
        show_design_board(false);
        build_play_view();
        return;
    }

    // The second row: By size · By page · Flow, or the way back and the frame's name; the tools; the card size or the zoom.
    const design::Frame* focused = nullptr;
    for (const design::Frame& frame : all_frames) {
        if (!design_focus_.empty() && frame.path == design_focus_) focused = &frame;
    }
    if (focused) {
        auto* back = Gtk::make_managed<Gtk::Button>(std::string("‹ ") + (design_flow_ ? design::kFlow : design_by_page_ ? design::kByPage : design::kBySize));
        back->add_css_class("flat");
        back->add_css_class("panel-tab");
        back->set_tooltip_text("Back to every frame");
        back->signal_clicked().connect([this] {
            Glib::signal_idle().connect_once([this] {
                design_focus_.clear();
                design_tool_.clear();
                design_history_ = false;
                design_version_.clear();
                design_selected_.clear();
                if (design::DesignState* now = controller_.design_state()) now->set_focus("");
                design_shown_.clear();
                refresh_design();
            });
        });
        design_row_.append(*back);
        auto* name = design_words(focused->name(), "design-frame-name");
        name->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
        design_row_.append(*name);
        if (auto* sizes = design_size_switch(focused->path)) design_row_.append(*sizes);
    } else {
        auto* modes = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
        modes->add_css_class("segmented");
        for (const char* name : {design::kBySize, design::kByPage, design::kFlow}) {
            const bool flow = name == design::kFlow, by_page = name == design::kByPage;
            auto* button = Gtk::make_managed<Gtk::ToggleButton>(name);
            button->add_css_class("segment");
            button->set_active(flow ? design_flow_ : !design_flow_ && by_page == design_by_page_);
            button->signal_clicked().connect([this, flow, by_page] {
                design_flow_ = flow;
                if (!flow) design_by_page_ = by_page;
                design_source_.clear();
                design_zoom_ = 0;
                Glib::signal_idle().connect_once([this] {
                    design_scroll_.get_vadjustment()->set_value(0);
                    design_board_.top = 0;
                    design_shown_.clear();
                    refresh_design();
                });
            });
            modes->append(*button);
        }
        design_row_.append(*modes);
    }
    // The tools, in the board's order (design-live.md): Select · Comment · Edit text · Draw · Knobs · Variants; History
    // at the right of a focused frame. They take a second row when the first has no room for them.
    auto* tools = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 4);
    design_row_.append(*tools);
    for (const auto& [key, text] : std::vector<std::pair<std::string, std::string>>{
             {"select", "Select"}, {"comment", "Comment"}, {"text", "Edit text"}, {"draw", "Draw"}, {"knobs", "Knobs"}, {"variants", "Variants"}}) {
        if (!focused && key != "knobs") continue;
        auto* button = Gtk::make_managed<Gtk::ToggleButton>(text);
        button->add_css_class("panel-tab");
        if (design_tool_ == key) button->add_css_class("panel-tab-selected");
        button->set_active(design_tool_ == key);
        button->set_sensitive(!snapshot->frames.empty() && (key != "variants" || !controller_.running));
        button->set_tooltip_text(key == "select"    ? "Click an element, or drag to select several · S"
                                 : key == "comment" ? "Click an element in the frame to comment on it"
                                 : key == "text"    ? "Click text in the frame and type; the change is written back"
                                 : key == "draw"    ? "Pen, arrow, box and eraser over the frame · D"
                                 : key == "knobs"   ? "Sliders and colours for the frame's knobs and the design system's tokens"
                                                    : "Draw other versions of this frame, each by a helper on the same model");
        button->signal_clicked().connect([this, key, first = snapshot->frames.empty() ? std::string() : snapshot->frames.front().path] {
            Glib::signal_idle().connect_once([this, key, first] {
                // A tool works on one frame: the first one when none is focused.
                if (design_focus_.empty()) design_focus_ = first;
                design_tool_ = design_tool_ == key ? "" : key;
                if (design_tool_ == "knobs") open_design_look(false);
                if (design_tool_ != "select") design_selected_.clear();
                if (design_tool_ == "variants") show_design_ask(design_focus_);
                design_shown_.clear();
                refresh_design();
            });
        });
        tools->append(*button);
    }
    auto* gap = Gtk::make_managed<Gtk::Box>();
    gap->set_hexpand(true);
    design_row_.append(*gap);
    if (focused) {
        auto* history = Gtk::make_managed<Gtk::ToggleButton>("History");
        history->add_css_class("panel-tab");
        if (design_history_) history->add_css_class("panel-tab-selected");
        history->set_active(design_history_);
        history->set_tooltip_text("Every version of this frame, newest first");
        history->signal_clicked().connect([this] {
            Glib::signal_idle().connect_once([this] {
                design_history_ = !design_history_;
                design_version_.clear();
                design_version_before_ = false;
                design_shown_.clear();
                refresh_design();
            });
        });
        design_row_.append(*history);
    }
    if (!focused && !design_flow_) add_design_match();
    auto* zoom = design_zoom_button_ = Gtk::make_managed<Gtk::Button>();
    zoom->add_css_class("flat");
    zoom->add_css_class("panel-tab");
    zoom->add_css_class("tabular");
    design_row_.append(*zoom);

    // The frames to show; a focused frame fills the panel.
    std::vector<design::Frame> frames;
    for (const design::Frame& frame : all_frames) {
        if (focused) continue;
        if (frame.variant_of.empty()) frames.push_back(frame);
    }
    const int available = std::max(320, (side_.get_width() > 0 ? side_.get_width() : 720) - 40);
    if (all_frames.empty()) {
        // The empty tab.
        clear_design_board();
        show_design_board(false);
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
        if (design::has_code(Workspace(session->workspace).root())) {
            // design-live.md §4: with code in the project, the first step is "Read it from this project".
            auto* read = Gtk::make_managed<Gtk::Button>(design::kReadFromProject);
            read->add_css_class("header-button");
            read->set_tooltip_text("Propose colours, type, spacing, radius, shadows and components from the project's own styles; keep or drop each");
            read->set_sensitive(!controller_.running);
            read->signal_clicked().connect([this] { Glib::signal_idle().connect_once([this] { design_read_system(); }); });
            ways->append(*read);
        }
        ways->append(*system);
        empty->append(*ways);
        design_canvas_.append(*empty);
        zoom->set_visible(false);
        design_hint_.set_text(design::kBoardHint);
        return;
    }
    if (focused) {
        show_design_board(false);
        const std::vector<std::string> variants = design::variants_of(*snapshot, focused->path);
        const bool showing_variants = design_tool_ == "variants" && !variants.empty();
        const bool knobs = design_tool_ == "knobs";
        const int room = available - (knobs || design_tool_ == "select" ? 280 : 0);
        // §8: a page can be shown at another width; a slide, a piece and a drawing in progress cannot.
        const std::vector<design::Card> group = design_group(focused->path);
        const auto card = std::find_if(group.begin(), group.end(), [&](const design::Card& made) { return made.path == focused->path; });
        design_open_.sized = card != group.end() && !card->size.empty() && !drawing.count(focused->path) && !showing_variants && design_tool_ != "draw";
#ifndef MASON_HAVE_WEBKIT
        design_open_.sized = false;
#endif
        if (!design_open_.width || !design_open_.sized) design_open_.width = focused->width;
        design_open_.frame = *focused;
        design_open_.over = -1;
        design_open_.room = room;
        fill_design_film();
        design_open_.film = design_film_.get_visible();
        design::Frame open = *focused;
        open.width = design_open_.width;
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
            design_fit_ = design_open_fit(open.width, open.height);
            const double scale = design_zoom_ > 0 ? design_zoom_ : design_fit_;
            auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
            auto* stage = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 10);
            stage->set_hexpand(true);
            // design-live.md §5: a version shown from History has its header over the frame; §7: Draw has its tools.
            if (design_history_ && !design_version_.empty()) stage->append(*design_version_header(*focused));
            if (design_tool_ == "draw") stage->append(*design_draw_tools());
            design_draw_scale_ = scale;
            auto* page = design_tile(open, scale, true);
            page->set_halign(Gtk::Align::CENTER);
            stage->append(*page);
            if (design_history_) stage->append(*design_history_strip(*focused));
            body->append(*stage);
            if (design_tool_ == "select") body->append(*design_properties());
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
                        // The knobs that are shown: a page that Mason wrote again since may have lost others.
                        std::map<std::string, std::map<std::string, std::string>> values;
                        for (const design::Knob& knob : now->knobs(frame_path)) {
                            const std::string& file = knob.source == "tokens" ? tokens_path : frame_path;
                            const auto moved = now->knob_values(file);
                            if (moved.count(knob.variable)) values[file][knob.variable] = moved.at(knob.variable);
                        }
                        // The knobs stay as they are when nothing could be written.
                        if (!values.empty() && !controller_.design_change([&](Session& session) { design::keep_knobs(Workspace(session.workspace), session, values); })) return;
                        now->reset_knobs(frame_path);
                        if (!tokens_path.empty()) now->reset_knobs(tokens_path);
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
                        const auto [at, unit] = design::knob_number(value).value_or(std::pair(0.0, std::string()));
                        const double low = knob.max > knob.min ? knob.min : 0, high = knob.max > knob.min ? knob.max : std::max(1.0, at * 3);
                        auto* slider = Gtk::make_managed<Gtk::Scale>(Gtk::Orientation::HORIZONTAL);
                        slider->set_range(low, high);
                        slider->set_increments(unit.empty() ? 0.05 : 1, unit.empty() ? 0.25 : 4);
                        slider->set_digits(unit.empty() ? 2 : 0);
                        slider->set_draw_value(true);
                        slider->set_value(at);
                        slider->signal_value_changed().connect([slider, apply, unit = unit] { apply(design::knob_text(slider->get_value(), unit)); });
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
            design_hint_.set_text(design_export_open_                ? design::kExportHint
                                  : design_tool_ == "select"         ? "Select: click an element, or drag to select several · S · changes apply live and stay pending"
                                  : design_tool_ == "draw"           ? "Draw: pen, arrow, box and eraser · D · marks go with your next message and clear when the run ends"
                                  : design_history_                  ? "History: click a version to show it · Restore writes it back as your change · named versions are kept"
                                                                     : design::kFocusedHint);
        }
        zoom->set_label(std::to_string(static_cast<int>(std::lround((design_zoom_ > 0 ? design_zoom_ : design_fit_) * 100))) + "%");
    } else {
        // The canvas and Flow share the list. Collapse duplicate anchors to one destination.
        const auto start = design::start_frame(*snapshot);
        const auto find_page = [&](const std::string& path) {
            return std::find_if(frames.begin(), frames.end(), [&](const auto& f) { return f.path == path; });
        };
        if (auto first = find_page(start); first != frames.end()) std::rotate(frames.begin(), first, first + 1);
        design_links_.clear();
        std::set<std::pair<std::string, std::string>> seen;
        for (const auto& link : design_presentation_.routes) {
            if (link.from != link.to && find_page(link.from) != frames.end() && (link.missing || find_page(link.to) != frames.end())
                && seen.emplace(link.from, link.to).second) design_links_.push_back(link);
        }
        if (design_flow_) {
            auto root = find_page(design_source_);
            if (root == frames.end()) root = std::find_if(frames.begin(), frames.end(), [&](const auto& f) {
                return std::any_of(design_links_.begin(), design_links_.end(), [&](const auto& link) { return link.from == f.path; });
            });
            if (root != frames.end()) {
                design_source_ = root->path;
                for (const auto& link : design_links_) if (link.from == design_source_) design_routes_.push_back(link);
            }
        }
        if (!design_routes_.empty()) {
            show_design_board(false);
            const int lane = std::clamp(available / 4, 112, 260);
            const auto& root = *find_page(design_source_);
            design_fit_ = std::min(1.0, (available - lane) * 0.55 / root.width);
            const double scale = design_zoom_ > 0 ? design_zoom_ : design_fit_;
            auto* columns = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, lane);
            auto* from = design_tile(root, scale, false);
            from->set_valign(Gtk::Align::CENTER);
            columns->append(*from);
            auto* destinations = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 24);
            destinations->set_valign(Gtk::Align::CENTER);
            for (const auto& link : design_routes_) {
                auto frame = find_page(link.to);
                if (!link.missing && frame != frames.end()) {
                    const double width = std::clamp((available - lane) * 0.39, 120.0, 200.0);
                    destinations->append(*design_tile(*frame, std::min(scale, width / frame->width), false));
                } else {
                    auto* missing = design_words(design::missing_link_line(design::frame_name(link.to)), "design-missing-link");
                    missing->set_size_request(120, 72);
                    design_missing_[link.to] = missing;
                    destinations->append(*missing);
                }
            }
            columns->append(*destinations);
            design_canvas_.append(*design_links_layer(*columns));
            zoom->set_label(std::to_string(static_cast<int>(std::lround(scale * 100))) + "%");
            design_hint_.set_text("Flow · Click a link count to trace that page · F to fit");
        } else {
            // By size and By page, and Flow while no page links to another. The row has the card size instead of a zoom.
            zoom->set_visible(false);
            design_row_.append(*design_size_slider());
            refresh_design_board(frames, start);
            design_hint_.set_text(design_export_open_ ? design::kExportHint
                                  : design_flow_      ? (controller_.running || !drawing.empty() ? "Flow · Links appear as pages finish" : "No links between these pages")
                                                      : design::kBoardHint);
        }
    }
    if (design_look_.look) design_row_.append(*design_look_toggle());
    fit_design_tools(*tools);
    zoom->set_tooltip_text("Fit, or 100%");
    zoom->signal_clicked().connect([this] {
        design_zoom_ = design_zoom_ > 0 ? 0 : 1;
        Glib::signal_idle().connect_once([this] { design_shown_.clear(); refresh_design(); });
    });
}

/// The tools go to a second row when the first is wider than the tab.
void MainWindow::fit_design_tools(Gtk::Box& tools) {
    int least = 0, natural = 0, above = 0, below = 0;
    design_row_.measure(Gtk::Orientation::HORIZONTAL, -1, least, natural, above, below);
    const int width = side_.get_width() > 0 ? side_.get_width() : 720;
    if (natural <= width) return;
    g_object_ref(tools.gobj());
    design_row_.remove(tools);
    design_tools_row_.append(tools);
    g_object_unref(tools.gobj());
    design_tools_row_.set_visible(true);
}

Gtk::Overlay* MainWindow::design_sheet(DesignTile& tile, const design::Frame& frame, bool focused) {
    auto* overlay = tile.overlay = Gtk::make_managed<Gtk::Overlay>();
    overlay->add_css_class("design-frame");
    overlay->set_halign(Gtk::Align::START);
    overlay->set_valign(Gtk::Align::START);
    overlay->set_hexpand(false);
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
    // The frames share one web process, as on Windows: with 20 pages it takes about a third less memory than one each
    // (design-canvas.md §9). Each still has an origin of its own.
    GtkWidget* beside = nullptr;
    for (const auto& [path, card] : design_board_.cards) beside = beside ? beside : card.tile.view;
    for (const auto& [path, open] : design_tiles_) beside = beside ? beside : open.view;
    GtkWidget* view = project_web_view(manager, beside);
    g_object_set_data(G_OBJECT(manager), "design-view", view);
    WebKitUserStyleSheet* bars = webkit_user_style_sheet_new(kNoScrollbars, WEBKIT_USER_CONTENT_INJECT_TOP_FRAME, WEBKIT_USER_STYLE_LEVEL_USER, nullptr, nullptr);
    webkit_user_content_manager_add_style_sheet(manager, bars);
    webkit_user_style_sheet_unref(bars);
    g_object_unref(manager);
    WebKitSettings* settings = webkit_web_view_get_settings(WEBKIT_WEB_VIEW(view));
    webkit_settings_set_allow_file_access_from_file_urls(settings, FALSE);
    webkit_settings_set_allow_universal_access_from_file_urls(settings, FALSE);
    GtkWidget* shown = scaled_frame_view(view, frame.width, frame.height, 1);
    // Only the focused frame takes clicks; on the canvas a click focuses the frame.
    gtk_widget_set_can_target(view, focused ? TRUE : FALSE);
    // A redraw keeps the frame's scroll position: it was put aside before the reload and is put back here.
    g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer) {
        if (event != WEBKIT_LOAD_FINISHED) return;
        webkit_web_view_evaluate_javascript(web, kRestoreScroll, -1, nullptr, nullptr, nullptr, nullptr, nullptr);
    }), nullptr);
    // §6: a page read again while a look is tried shows it at once.
    g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer self) {
        auto* window = static_cast<MainWindow*>(self);
        if (event != WEBKIT_LOAD_FINISHED || !window->design_look_.state.changed()) return;
        webkit_web_view_evaluate_javascript(web, window->design_look_script(false).c_str(), -1, nullptr, nullptr, nullptr, nullptr, nullptr);
    }), this);
    if (focused) {
        webkit_user_content_manager_register_script_message_handler(manager, "pageOver", nullptr);
        g_signal_connect(manager, "script-message-received::pageOver", G_CALLBACK(+[](WebKitUserContentManager* sender, JSCValue* value, gpointer self) {
            if (jsc_value_is_number(value)) static_cast<MainWindow*>(self)->design_over_measured(static_cast<GtkWidget*>(g_object_get_data(G_OBJECT(sender), "design-view")), jsc_value_to_int32(value));
        }), this);
        g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer) {
            if (event == WEBKIT_LOAD_FINISHED) webkit_web_view_evaluate_javascript(web, kOverScript, -1, nullptr, nullptr, nullptr, nullptr, nullptr);
        }), nullptr);
        g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer self) {
            if (event != WEBKIT_LOAD_FINISHED) return;
            auto* window = static_cast<MainWindow*>(self);
            const std::string script = window->design_mode_script();
            webkit_web_view_evaluate_javascript(web, script.c_str(), -1, nullptr, nullptr, nullptr, nullptr, nullptr);
        }), this);
    }
    if (tile.full_page) {
        // A dedicated numeric channel is bound to this view, never a path supplied by the page.
        webkit_user_content_manager_register_script_message_handler(manager, "pageHeight", nullptr);
        webkit_user_content_manager_register_script_message_handler(manager, "designParts", nullptr);
        g_object_set_data(G_OBJECT(view), "design-height", GINT_TO_POINTER(frame.height));
        g_signal_connect(manager, "script-message-received::designParts", G_CALLBACK(+[](WebKitUserContentManager* sender, JSCValue* value, gpointer self) {
            if (!jsc_value_is_string(value)) return;
            char* report = jsc_value_to_string(value);
            static_cast<MainWindow*>(self)->design_parts_measured(static_cast<GtkWidget*>(g_object_get_data(G_OBJECT(sender), "design-view")), report ? report : "");
            g_free(report);
        }), this);
        g_signal_connect(manager, "script-message-received::pageHeight", G_CALLBACK(+[](WebKitUserContentManager* sender, JSCValue* value, gpointer self) {
            if (!jsc_value_is_number(value)) return;
            auto* view = static_cast<GtkWidget*>(g_object_get_data(G_OBJECT(sender), "design-view"));
            static_cast<MainWindow*>(self)->size_design_page(view, jsc_value_to_int32(value));
        }), this);
        g_signal_connect(view, "load-changed", G_CALLBACK(+[](WebKitWebView* web, WebKitLoadEvent event, gpointer) {
            if (event != WEBKIT_LOAD_FINISHED) return;
            const std::string measure = replace_all(kMeasureScript, "measureParts(H)", "measureParts(" + std::to_string(GPOINTER_TO_INT(g_object_get_data(G_OBJECT(web), "design-height"))) + ")");
            webkit_web_view_evaluate_javascript(web, measure.c_str(), -1, nullptr, nullptr, nullptr, nullptr, nullptr);
        }), nullptr);
    }
    tile.view = view;
    gtk_widget_set_hexpand(view, FALSE);
    gtk_widget_set_vexpand(view, FALSE);
#else
    auto* picture = Gtk::make_managed<Gtk::Picture>();
    picture->set_can_shrink(true);
    picture->set_content_fit(Gtk::ContentFit::CONTAIN);
    tile.view = GTK_WIDGET(picture->gobj());
    GtkWidget* shown = tile.view;
#endif
    // The view is as big as its page; a clip of the tile's size keeps it to the tile.
    tile.clip = Gtk::make_managed<Gtk::ScrolledWindow>();
    tile.clip->set_policy(Gtk::PolicyType::EXTERNAL, Gtk::PolicyType::EXTERNAL);
    tile.clip->set_propagate_natural_width(false);
    tile.clip->set_propagate_natural_height(false);
    tile.clip->set_hexpand(false);
    tile.clip->set_vexpand(false);
    tile.clip->set_halign(Gtk::Align::START);
    tile.clip->set_valign(Gtk::Align::START);
    tile.clip->set_child(*Glib::wrap(shown));
    overlay->set_child(*tile.clip);
    if (!focused) {
        auto click = Gtk::GestureClick::create();
        click->signal_released().connect([this, path = frame.path](int, double, double) {
            Glib::signal_idle().connect_once([this, path] { open_design(path); });
        });
        overlay->add_controller(click);
        overlay->set_cursor(Gdk::Cursor::create("pointer"));
    }
    return overlay;
}

void MainWindow::design_drawing_parts(DesignTile& tile, const std::string& so_far) {
    // design-live.md §0: a moving progress bar along the frame's top edge while it is written.
    tile.progress = Gtk::make_managed<Gtk::ProgressBar>();
    tile.progress->add_css_class("design-progress");
    tile.progress->set_valign(Gtk::Align::START);
    tile.progress->set_pulse_step(0.08);
    tile.progress->set_can_target(false);
    tile.overlay->add_overlay(*tile.progress);
    pulse_design_progress(tile.progress);
    // Until the streamed part draws something, a muted note says what is being written, never a blank frame.
    tile.note = Gtk::make_managed<Gtk::Label>();
    tile.note->add_css_class("dim-label");
    tile.note->add_css_class("design-writing-note");
    tile.note->set_wrap(true);
    tile.note->set_justify(Gtk::Justification::CENTER);
    tile.note->set_halign(Gtk::Align::CENTER);
    tile.note->set_valign(Gtk::Align::CENTER);
    tile.note->set_can_target(false);
    tile.note->set_text(design::writing_styles_label(design::count_lines(so_far)));
    tile.note->set_visible(design::nothing_visible_yet(design::partial_frame(so_far)));
    tile.overlay->add_overlay(*tile.note);
}

void MainWindow::pulse_design_progress(Gtk::ProgressBar* bar) {
    design_progress_.push_back(bar);
    if (design_pulse_.connected()) return;
    design_pulse_ = Glib::signal_timeout().connect([this] {
        for (Gtk::ProgressBar* shown : design_progress_) shown->pulse();
        return !design_progress_.empty();
    }, 120);
}

Gtk::Widget* MainWindow::design_tile(const design::Frame& frame, double scale, bool focused) {
    DesignTile tile;
    tile.path = frame.path;
    tile.scale = scale;
    tile.page_width = frame.width;
    tile.page_height = frame.height;
    tile.full_page = !focused && design_focus_.empty() && frame.kind == "page";
    tile.width = std::max(1, static_cast<int>(std::lround(frame.width * scale)));
    tile.height = std::max(1, static_cast<int>(std::lround(frame.height * scale)));
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 6);
    box->set_halign(Gtk::Align::START);
    box->set_valign(Gtk::Align::START);
    auto* overlay = design_sheet(tile, frame, focused);
    tile.clip->set_size_request(tile.width, tile.height);
    overlay->set_size_request(tile.width, tile.height);
#ifdef MASON_HAVE_WEBKIT
    set_frame_scale(tile.view, frame.width, frame.height, scale);
#else
    gtk_widget_set_size_request(tile.view, tile.width, tile.height);
#endif
    design::DesignState* state = controller_.design_state();
    const std::map<std::string, std::string> drawing = state ? state->drawing() : std::map<std::string, std::string>{};
    const bool being_drawn = drawing.count(frame.path) > 0;
    if (being_drawn || (!design_routes_.empty() && frame.path == design_source_)) overlay->add_css_class("design-frame-drawing");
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
                design_open_.pins.push_back({pin, item.x, item.y});
            }
        }
    }
    if (being_drawn) {
        const auto written = drawing.find(frame.path);
        design_drawing_parts(tile, written->second);
    }
    // §7: the marks sit over the frame, in a layer of their own.
    if (focused && design_tool_ == "draw") overlay->add_overlay(*design_draw_layer(frame, scale));
    // "{name} · {W}×{H} · ✓ Checked", or "Drawing {name} · 212 lines" in the accent colour while it is written.
    const auto partial_now = drawing.find(frame.path);
    Gtk::Label* caption = nullptr;
    auto* title = design_caption(frame, being_drawn, partial_now == drawing.end() ? 0 : design::count_lines(partial_now->second), &caption);
    if (!focused) box->append(*title);
    if (focused && design_open_.sized) {
        // The handle is beside the page and as much room is left on its other side, so the page stays in the middle.
        auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
        overlay->set_margin_start(20);
        row->append(*overlay);
        row->append(*design_grip());
        row->set_halign(Gtk::Align::CENTER);
        title->set_margin_start(20);
        box->append(*row);
    } else {
        box->append(*overlay);
    }
    if (focused) box->append(*title);
    tile.caption = caption;
    tile.box = box;
    auto& kept = design_tiles_[frame.path] = tile;
    const auto partial = drawing.find(frame.path);
    load_design_tile(kept, partial == drawing.end() ? "" : partial->second);
    return box;
}

void MainWindow::size_design_page(GtkWidget* view, int height) {
    for (auto& [path, card] : design_board_.cards) {
        if (card.tile.view != view) continue;
        // A frame being drawn is as high as it will be, and fills in from the top.
        card.full = card.drawing ? card.tile.page_height : std::clamp(height, card.tile.page_height, std::max(card.tile.page_height, 60000));
        fit_design_card(card);
        return;
    }
    for (auto& [path, tile] : design_tiles_) {
        if (tile.view != view || !tile.full_page || !tile.overlay) continue;
        height = std::clamp(height, tile.page_height, std::max(tile.page_height, 60000));
        const int pixels = std::max(1, static_cast<int>(std::lround(height * tile.scale)));
        if (tile.height == pixels) return;
        tile.height = pixels;
#ifdef MASON_HAVE_WEBKIT
        set_frame_scale(view, tile.page_width, height, tile.scale);
#else
        gtk_widget_set_size_request(view, tile.width, pixels);
#endif
        tile.clip->set_size_request(tile.width, pixels);
        tile.overlay->set_size_request(tile.width, pixels);
        return;
    }
}

void MainWindow::load_design_tile(DesignTile& tile, const std::string& partial) {
    const Session* session = controller_.session();
    if (!session || !tile.view) return;
    const std::string folder = design::folder_of(session->workspace);
    const std::string root = (fs::path(Workspace(session->workspace).root()) / folder).string();
#ifdef MASON_HAVE_WEBKIT
    WebKitWebView* web = WEBKIT_WEB_VIEW(tile.view);
    if (tile.full_page) size_design_page(tile.view, tile.page_height);
    std::error_code failure;
    if (!tile.pages && fs::is_directory(root, failure)) {
        // design/ alone is served, and to this frame alone: no files outside design/, a fresh origin per frame.
        tile.pages = std::make_shared<browser::PageServer>(Workspace(root));
    }
    // design-live.md §0: what was written so far, cut at its last whole tag. In a project with no design/ yet the
    // first bytes show before the folder exists; the frame's own address is used once it does.
    const std::string cut = design::partial_frame(partial);
    if (!tile.pages) {
        if (!cut.empty() && cut != tile.loaded) {
            show_html(tile.view, cut);
            tile.loaded = cut;
        }
        return;
    }
    const std::string inside = tile.path.substr(std::min(tile.path.size(), folder.size() + 1));
    const std::string address = tile.pages->address_of(inside);
    const char* now = webkit_web_view_get_uri(web);
    const bool shown = now && address == now;
    if (shown) webkit_web_view_evaluate_javascript(web, kSaveScroll, -1, nullptr, nullptr, nullptr, nullptr, nullptr);
    if (!partial.empty()) {
        // A long write streams: the part written so far, with the frame's own address for its links.
        if (!cut.empty() && cut != tile.loaded) show_html(tile.view, cut, address);
        tile.loaded = cut.empty() ? tile.loaded : cut;
        return;
    }
    // A version from History is shown in place of the file (and the file again for Before/After).
    if (design_history_ && !design_version_.empty() && tile.path == design_focus_ && !design_version_before_) {
        try {
            const std::string text = design::version_text(Workspace(session->workspace).root(), tile.path, design_version_);
            show_html(tile.view, text, address);
            tile.loaded = "version";
            return;
        } catch (const std::exception&) {
        }
    }
    if (tile.loaded == "file" && shown) reload_page(tile.view);
    else show_address(tile.view, address);
    tile.loaded = "file";
#else
    // No built-in web view: the frame is drawn by the browser into a picture.
    const std::string path = tile.path;
    const std::string workspace = session->workspace;
    fs::path picture;
    try {
        picture = Workspace(workspace).resolve(".mason/out/tab-" + fs::path(path).stem().string() + ".png");
    } catch (const std::exception&) {
        return;  // .mason/out is a link that leads out of the project
    }
    GtkWidget* target = tile.view;
    const int width = tile.page_width, height = tile.page_height;
    std::thread([this, path, workspace, picture, target, width, height, full = tile.full_page, alive = std::weak_ptr<bool>(design_alive_)] {
        int measured = height;
        try {
            if (full) measured = browser::render(Workspace(workspace), path, width, height, "", picture, 1, nullptr, true).document_height;
            else design::view(Workspace(workspace), path, "", "", picture);
        } catch (const std::exception&) {
        }
        Glib::signal_idle().connect_once([this, path, picture, target, measured, alive] {
            if (alive.expired()) return;
            const auto tile = design_tiles_.find(path);
            const auto card = design_board_.cards.find(path);
            if ((tile == design_tiles_.end() || tile->second.view != target) && (card == design_board_.cards.end() || card->second.tile.view != target)) return;
            std::error_code failure;
            size_design_page(target, measured);
            if (fs::exists(picture, failure)) gtk_picture_set_filename(GTK_PICTURE(target), picture.c_str());
        });
    }).detach();
    tile.loaded = "file";
#endif
}

std::string MainWindow::design_mode_script() const {
    const std::string mode = design_tool_ == "comment" ? "comment" : design_tool_ == "text" ? "text" : design_tool_ == "select" ? "select" : "";
    std::string script = replace_all(kDesignScript, "MODE", json_text(mode));
    // design-live.md §3: Select, and the adjustments shown live (not while Before is shown).
    script += ";" + design_adjust_script();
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
    const json parsed = outside_json(message);
    if (!parsed.is_object() || design_focus_.empty()) return;
    const std::string kind = parsed.value("kind", "");
    if (kind == "text") {
        controller_.design_text_edit(design_focus_, parsed.value("before", ""), parsed.value("after", ""));
        return;
    }
    if (kind == "select") {
        // design-live.md §3: the elements picked with Select (shift adds), each with its computed values and tokens.
        if (!parsed.value("add", false)) design_selected_.clear();
        if (parsed.contains("items") && parsed["items"].is_array()) {
            for (const json& item : parsed["items"]) {
                if (!item.is_object()) continue;
                const std::string selector = item.value("selector", "");
                design_selected_.erase(std::remove_if(design_selected_.begin(), design_selected_.end(), [&](const json& kept) { return kept.value("selector", "") == selector; }),
                                       design_selected_.end());
                design_selected_.push_back(item);
            }
        }
        design_shown_.clear();
        refresh_design();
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
    const std::map<std::string, std::string> drawing = state->drawing();
    // A tokens file redraws every frame; the canvas's cards wait for it when a frame is open over them.
    const bool tokens = std::any_of(paths.begin(), paths.end(), [](const std::string& path) { return fs::path(path).extension() == ".css"; });
    const auto changed = [&](const std::string& path) { return tokens || std::find(paths.begin(), paths.end(), path) != paths.end(); };
    for (auto& [path, card] : design_board_.cards) card.stale = card.stale || changed(path);
    std::erase_if(design_pictures_, [&](const auto& made) { return changed(made.first); });
    // design-live.md §0: a run's frame opens the Design tab on its first streamed bytes (§9.1 Drawing), focused on that
    // frame, once per request, even in a project with no design/ yet and even when the panel was closed earlier.
    if (controller_.running) {
        for (const std::string& path : paths) {
            static const rx::regex variant("\\.v[0-9]+\\.(html?|svg)$", rx::regex::icase);
            if (drawing.count(path) && !rx::regex_search(path, variant)) {
                design_drawing_started(path);
                break;
            }
        }
    }
    surface_shown_.clear();
    if (changes_toggle_.get_active()) refresh_surface();
    refresh_design_thumbs();
    refresh_adjust_bar();
    if (!changes_toggle_.get_active() || panel_ != "design") return;
    const std::string before = design_shown_;
    refresh_design();
    if (design_shown_ != before) {
        for (const std::string& path : paths) {
            if (drawing.count(path)) design_keep_in_view(path);
        }
        return;
    }
    // The same frames: only the ones that changed redraw.
    for (auto& [path, tile] : design_tiles_) {
        if (!changed(path)) continue;
        redraw_design_tile(tile, drawing);
        if (drawing.count(path)) design_keep_in_view(path);
    }
    if (design_film_.get_visible()) next_design_picture();
    if (!design_board_.shown) return;
    for (auto& [path, card] : design_board_.cards) {
        if (!std::exchange(card.stale, false)) continue;
        redraw_design_tile(card.tile, drawing);
        if (drawing.count(path)) design_keep_in_view(path);
    }
}

void MainWindow::redraw_design_tile(DesignTile& tile, const std::map<std::string, std::string>& drawing) {
    const auto partial = drawing.find(tile.path);
    const bool being_drawn = partial != drawing.end();
    load_design_tile(tile, being_drawn ? partial->second : "");
    // "Drawing home.html · 212 lines" counts up as the frame streams.
    if (being_drawn && tile.caption) tile.caption->set_text(design::drawing_label(design::frame_name(tile.path), design::count_lines(partial->second)));
    if (tile.note) {
        const bool empty = being_drawn && design::nothing_visible_yet(design::partial_frame(partial->second));
        tile.note->set_visible(empty);
        if (empty) tile.note->set_text(design::writing_styles_label(design::count_lines(partial->second)));
    }
}

void MainWindow::design_run_ended() {
    const bool running = controller_.running;
    if (running == design_was_running_) return;
    design_was_running_ = running;
    if (running) return;
    if (design::DesignState* state = controller_.design_state()) {
        for (const auto& [path, partial] : state->drawing()) state->end_drawing(path);
        // design-live.md §7: drawings clear when the answering run ends, as comment pins do.
        if (!design_marks_sent_.empty()) state->clear_marks(design_marks_sent_);
    }
    design_marks_sent_.clear();
    design_shown_.clear();
    // Build it (design-live.md §2): when its run ends with changes, Compare opens: the frame and the built page.
    if (!design_build_turn_.empty()) {
        const std::string turn_id = design_build_turn_;
        design_build_turn_.clear();
        if (const Session* session = controller_.session()) {
            for (const Turn& turn : session->turns) {
                if (turn.id != turn_id && !(turn_id == "latest" && &turn == &session->turns.back())) continue;
                const std::string frame = design::build_frame(turn.request);
                std::string page;
                bool changed = false;
                for (const FileChange& change : turn.changes) {
                    if (change.deleted() || design::in_design(change.path)) continue;
                    changed = true;
                    if (page.empty() && visuals::opens_in_preview(change.path)) page = change.path;
                }
                if (!changed || frame.empty()) return;
                // The page the run named in Preview wins; else the frame's name decides (design::built_page).
                std::string named;
                if (preview_item_.kind == "page" || starts_with(preview_item_.source, "http://")) named = preview_item_.source;
                if (named.empty()) {
                    // No page named: the one whose path matches the frame's name, else the page the run changed.
                    const Workspace workspace(session->workspace);
                    const auto snapshot = controller_.design_state() ? controller_.design_state()->now() : nullptr;
                    const design::Frame* found = snapshot ? snapshot->find(frame) : nullptr;
                    if (!found || design::built_page(workspace, *found, "", design::launch_address(workspace.root())).empty()) named = page;
                }
                design_compare(frame, named);
                return;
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
            AdwToast* toast = adw_toast_new(escape(said.empty() ? "Saved " + saved + " to Downloads" : said).c_str());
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
    if (!state || !session) return nullptr;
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
            const std::string rounded = decimal_text(radius, 2), key = std::to_string(std::hash<std::string>{}("radius:" + rounded + ";accent:" + colour) % 1000000007);
            static std::set<std::string> styled;
            if (styled.insert(key).second) {
                const std::string sample = ".design-sample-" + key;
                const std::string css = sample + " { border-radius: " + rounded + "px; padding: 6px 14px; font-size: 12px; }\n" +
                                        sample + ".filled { background: " + colour + "; color: " + (light ? "black" : "white") + "; }\n" +
                                        sample + ".outlined { border: 1px solid " + colour + "; color: " + colour + "; }\n" +
                                        sample + ".inset { border: 1px solid @mason_seam; background: alpha(@view_fg_color, 0.04); padding: 6px 12px; }\n";
                auto provider = Gtk::CssProvider::create();
                provider->load_from_data(css);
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
        const auto checks = design::present(design::links(*state->now(), state->project()), state->checks(), state->drawing(),
                                            controller_.running && controller_.running_session == session->id,
                                            controller_.live_activities.empty() ? nullptr : &controller_.live_activities.back()).checks;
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
            // design-live.md §1: each frame with its check state, as on the canvas.
            const auto check = checks.find(folder + "/" + name);
            const std::string said = design::check_state(check == checks.end() ? nullptr : &check->second);
            if (!said.empty()) {
                auto* status = design_words(said, said == design::kChecked ? "design-check-ok" : check != checks.end() && !check->second.issues().empty() ? "design-check-issues" : "design-check-none");
                status->set_valign(Gtk::Align::CENTER);
                status->set_size_request(84, -1);
                status->set_xalign(1);
                row->append(*status);
            }
            list->append(*row);
        }
        const std::string first = frames->paths.empty() ? "" : frames->paths.front();
        column->append(*card(frames->headline, frames->line, list, frames->action, [this, first] { open_design(first); }));
    }
    return column;
}

}  // namespace mason::app
