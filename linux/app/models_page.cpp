// The Models page frame, In use (M1) and Picks for this PC (M2). Library is in models_library.cpp; Discover and
// Engines in models_discover.cpp. Words are the boards' (docs/design/models-page.md); values come from this PC,
// Hugging Face and Mason's records.
#include <cmath>
#include <thread>
#include <unistd.h>

#include "window.hpp"
#include "models_parts.hpp"
#include "abilities.hpp"
#include "model_test.hpp"
#include "roles.hpp"
#include "semantic.hpp"
#include "updates.hpp"

namespace mason::app {

using namespace models_view;
using namespace parts;

namespace {

const char* const kTabs[][2] = {{"in-use", "In use"}, {"picks", "Picks for this PC"}, {"library", "Library"}, {"discover", "Discover"}, {"engines", "Engines"}};

// The page's own styles, over the theme family's colours: they follow light, dark and every family.
const char* const kCss = R"css(
.mp-header { padding: 18px 32px 0 32px; border-bottom: 1px solid @mason_seam; }
.mp-title { font-size: 20px; font-weight: 600; margin: 0 24px 10px 0; }
.mp-tab { min-height: 36px; padding: 0 12px; border-radius: 0; background: none; box-shadow: none; color: @mason_muted; font-weight: 400; }
.mp-tab:hover { color: @window_fg_color; background: none; }
.mp-tab:checked { color: @window_fg_color; font-weight: 500; background: none; box-shadow: inset 0 -2px 0 @accent_bg_color; }
.mp-count { font-size: 11px; color: @mason_muted; }
.mp-dot { min-width: 6px; min-height: 6px; border-radius: 3px; background: @accent_bg_color; }
.mp-dot-good { background: @mason_fit_good; }
menubutton.mp-chip { margin-bottom: 8px; }
menubutton.mp-chip > button { min-height: 28px; padding: 0 10px; border: 1px solid @mason_seam; border-radius: 6px; background: @card_bg_color; box-shadow: none; font-size: 12px; font-weight: 400; }
menubutton.mp-chip > button:hover { background: alpha(@view_fg_color, 0.05); }
.mp-body { padding: 24px 32px; }
.mp-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; }
.mp-small { border-radius: 10px; padding: 12px 14px; }
.mp-pad { padding: 16px 18px; }
.mp-accent-card { border: 1.5px solid @accent_bg_color; }
.mp-caps { font-size: 11px; font-weight: 600; letter-spacing: 0.05em; color: @mason_muted; }
.mp-h2 { font-size: 14px; font-weight: 600; }
.mp-name { font-size: 24px; font-weight: 600; letter-spacing: -0.01em; }
.mp-pick-name { font-size: 20px; font-weight: 600; }
.mp-panel-name { font-size: 16px; font-weight: 600; }
.mp-repo-name { font-size: 18px; font-weight: 600; }
.mp-strong { font-weight: 600; }
.mp-medium { font-weight: 500; }
.mp-note { font-size: 12px; color: @mason_muted; }
.mp-small-text { font-size: 12px; }
.mp-mono { font-family: monospace; font-size: 12px; }
.mp-mono-small { font-family: monospace; font-size: 11px; }
.mp-tag { font-family: monospace; font-size: 11px; padding: 3px 7px; border: 1px solid @mason_seam; border-radius: 5px; color: @mason_muted; }
.mp-good { color: @mason_fit_good; }
.mp-tight { color: @mason_fit_tight; }
.mp-over { color: @mason_fit_over; }
.mp-muted { color: @mason_muted; }
.mp-row { min-height: 46px; padding: 0 16px; border-bottom: 1px solid alpha(@mason_seam, 0.7); }
.mp-row-54 { min-height: 54px; }
.mp-row-40 { min-height: 40px; padding: 0; }
.mp-row-last { border-bottom: none; }
.mp-row-selected { background: alpha(@accent_bg_color, 0.07); box-shadow: inset 2px 0 0 @accent_bg_color; }
.mp-best-row { background: alpha(@mason_fit_good, 0.07); }
.mp-head-row { min-height: 32px; padding: 0 16px; border-bottom: 1px solid alpha(@mason_seam, 0.7); }
.mp-divider { border-right: 1px solid alpha(@mason_seam, 0.7); }
.mp-split { border-top: 1px solid alpha(@mason_seam, 0.7); padding-top: 8px; }
.mp-subrow { padding: 10px 18px; border-bottom: 1px solid alpha(@mason_seam, 0.7); background: alpha(@view_fg_color, 0.02); }
.mp-dashed { border: 1px dashed @mason_seam; border-radius: 12px; padding: 14px 18px; }
.mp-strip { padding: 12px 18px; border-top: 1px solid alpha(@mason_seam, 0.7); background: alpha(@view_fg_color, 0.02); }
.mp-pill { padding: 2px 6px; border-radius: 4px; background: alpha(@mason_fit_good, 0.14); color: @mason_fit_good; font-size: 11px; font-weight: 600; }
button.mp-button { min-height: 28px; padding: 0 10px; font-size: 12px; font-weight: 400; border-radius: 6px; box-shadow: none; }
button.mp-button:not(.suggested-action) { border: 1px solid @mason_seam; background: @card_bg_color; }
button.mp-button:not(.suggested-action):hover { background: mix(@card_bg_color, @view_fg_color, 0.04); }
button.mp-button.suggested-action { font-weight: 500; }
.mp-place { min-height: 30px; padding: 0 10px; border-radius: 6px; }
.mp-places > flowboxchild { padding: 0; min-height: 0; }
button.mp-tall { min-height: 30px; padding: 0 12px; font-size: 13px; }
button.mp-wide { min-height: 32px; font-size: 13px; font-weight: 500; }
button.mp-link, menubutton.mp-link > button { background: none; box-shadow: none; color: @accent_color; padding: 0; min-height: 0; min-width: 0; font-size: 12px; font-weight: 400; }
button.mp-link:disabled { color: @mason_muted; }
.mp-try { min-height: 24px; padding: 0 8px; border-radius: 12px; border: 1px solid @mason_seam; background: @card_bg_color; box-shadow: none; font-size: 12px; font-weight: 400; }
.mp-segmented { background: alpha(@view_fg_color, 0.06); border-radius: 7px; padding: 2px; }
.mp-segment { min-height: 26px; padding: 0 10px; border-radius: 5px; background: none; box-shadow: none; font-size: 12px; font-weight: 400; color: @mason_muted; }
.mp-segment:checked { background: @card_bg_color; color: @window_fg_color; font-weight: 500; box-shadow: 0 1px 1px alpha(black, 0.06); }
.mp-search { min-height: 36px; font-size: 14px; border-radius: 8px; }
.mp-filter { min-height: 30px; font-size: 12px; }
dropdown.mp-select > button { min-height: 30px; font-size: 13px; }
.mp-cell-line { border-bottom: 1px solid alpha(@mason_seam, 0.7); }
.mp-accent { color: @accent_color; }
.mp-blue { color: @blue_4; }
.mp-accent-soft { border-color: alpha(@accent_bg_color, 0.35); }
.mp-menu-item { font-weight: 400; }
.runtime-card { background: @card_bg_color; border: 1px solid alpha(@view_fg_color, 0.12); border-radius: 12px; padding: 12px 14px; }
)css";

std::string to_upper_ascii(std::string text) {
    for (char& c : text) c = static_cast<char>(std::toupper(static_cast<unsigned char>(c)));
    return text;
}

}  // namespace

// ---- a bar in parts ------------------------------------------------------------------------------------------------

SegmentBar::SegmentBar(int height, bool layered) : layered_(layered), height_(height) {
    set_content_height(height);
    set_hexpand(true);
    set_valign(Gtk::Align::CENTER);
    set_draw_func([this](const Cairo::RefPtr<Cairo::Context>& cr, int width, int height) {
        auto colour = [this](const std::string& name, double alpha) {
            GdkRGBA rgba{0.5f, 0.5f, 0.5f, 1.0f};
            if (!name.empty() && name[0] == '#') {
                gdk_rgba_parse(&rgba, name.c_str());
            } else {
                G_GNUC_BEGIN_IGNORE_DEPRECATIONS
                if (!gtk_style_context_lookup_color(gtk_widget_get_style_context(GTK_WIDGET(gobj())), name.c_str(), &rgba)) {
                    const Gdk::RGBA fg = get_color();
                    rgba = {fg.get_red(), fg.get_green(), fg.get_blue(), 1.0f};
                }
                G_GNUC_END_IGNORE_DEPRECATIONS
            }
            return std::array<double, 4>{rgba.red, rgba.green, rgba.blue, rgba.alpha * alpha};
        };
        const double radius = height / 2.0;
        auto rounded = [&](double x, double w) {
            cr->begin_new_sub_path();
            cr->arc(x + w - radius, radius, radius, -M_PI / 2, M_PI / 2);
            cr->arc(x + radius, radius, radius, M_PI / 2, 3 * M_PI / 2);
            cr->close_path();
        };
        // The track, then the parts clipped to it.
        const Gdk::RGBA fg = get_color();
        cr->set_source_rgba(fg.get_red(), fg.get_green(), fg.get_blue(), 0.08);
        rounded(0, width);
        cr->fill_preserve();
        cr->clip();
        double x = 0;
        for (const Part& part : parts_) {
            const double w = std::clamp(part.fraction, 0.0, 1.0) * width;
            const auto c = colour(part.color, part.alpha);
            cr->set_source_rgba(c[0], c[1], c[2], c[3]);
            cr->rectangle(layered_ ? 0 : x, 0, w, height);
            cr->fill();
            if (!layered_) x += w;
        }
    });
}

void SegmentBar::set_parts(std::vector<Part> parts) {
    parts_ = std::move(parts);
    queue_draw();
}

// ---- the frame -----------------------------------------------------------------------------------------------------

ModelsPage::ModelsPage(Controller& controller) : Gtk::Box(Gtk::Orientation::VERTICAL), controller_(controller) {
    static bool styled = false;
    if (!styled) {
        styled = true;
        auto provider = Gtk::CssProvider::create();
        provider->load_from_data(kCss);
        Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
    }
    build_header();
    append(header_);
    stack_.set_vexpand(true);
    stack_.set_transition_type(Gtk::StackTransitionType::NONE);
    for (const auto& tab : kTabs) {
        auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
        // A page wider than the room scrolls across instead of growing the window.
        scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::AUTOMATIC);
        auto* body = column(20, {"mp-body"});
        scroll->set_child(*body);
        if (std::string(tab[0]) == "library") {
            // The table and the 360 px detail panel need about 1,160 px of page; below that the table drops two columns
            // rather than the window growing.
            auto across = scroll->get_hadjustment();
            across->signal_changed().connect([this, across] {
                const bool narrow = across->get_page_size() > 0 && across->get_page_size() < 1154;
                if (narrow == library_narrow_) return;
                library_narrow_ = narrow;
                Glib::signal_idle().connect_once([this] { refresh(); });
            });
        }
        bodies_[tab[0]] = body;
        stack_.add(*scroll, tab[0]);
    }
    append(stack_);
    search_.set_placeholder_text("Search Hugging Face");
    search_.add_css_class("mp-search");
    search_.set_hexpand(true);
    search_.signal_activate().connect([this] { controller_.search(search_.get_text()); });
    controller_.reload_asked.connect([this](const std::string& model, const std::string& build) { ask_reload(model, build); });
    read_machine();
    timer_ = Glib::signal_timeout().connect([this] {
        if (get_mapped()) read_machine();
        // A finished download shows `Ready · Use` for a minute.
        if (controller_.finished_download && std::chrono::steady_clock::now() - controller_.finished_download->at > std::chrono::minutes(1)) {
            controller_.finished_download.reset();
            refresh();
        }
        return true;
    }, 2000);
}

ModelsPage::~ModelsPage() {
    *alive_ = false;
    timer_.disconnect();
}

void ModelsPage::build_header() {
    header_.add_css_class("mp-header");
    header_.set_valign(Gtk::Align::START);
    auto* title = label("Models", {"mp-title"});
    title->set_valign(Gtk::Align::END);
    header_.append(*title);
    Gtk::ToggleButton* first = nullptr;
    for (const auto& tab : kTabs) {
        auto* toggle = Gtk::make_managed<Gtk::ToggleButton>();
        toggle->add_css_class("mp-tab");
        toggle->set_valign(Gtk::Align::END);
        auto* inside = row(6);
        inside->append(*label(tab[1]));
        if (std::string(tab[0]) == "library") {
            library_count_.add_css_class("mp-count");
            inside->append(library_count_);
        }
        if (std::string(tab[0]) == "engines") {
            engines_dot_.add_css_class("mp-dot");
            engines_dot_.set_valign(Gtk::Align::CENTER);
            engines_dot_.set_size_request(6, 6);
            engines_dot_.set_visible(false);
            accessible(engines_dot_, "A newer llama.cpp is out");
            inside->append(engines_dot_);
        }
        toggle->set_child(*inside);
        if (first) toggle->set_group(*first);
        else first = toggle;
        const std::string name = tab[0];
        toggle->signal_toggled().connect([this, toggle, name] {
            if (!toggle->get_active() || switching_) return;
            show_tab(name);
        });
        tabs_[name] = toggle;
        header_.append(*toggle);
    }
    tabs_["in-use"]->set_active(true);
    header_.append(*spacer());
    // Downloads: while one runs, a 44 × 4 bar and `Downloading <name> · <n>%`; otherwise how many are paused or need
    // attention, or `Ready · <name>` for a minute. It opens the Downloads popover, the same on every tab.
    auto* chip = row(8);
    chip_bar_.set_size_request(44, 4);
    chip_bar_.set_hexpand(false);
    chip_bar_.set_valign(Gtk::Align::CENTER);
    chip->append(chip_bar_);
    chip->append(chip_label_);
    download_chip_.set_child(*chip);
    download_chip_.add_css_class("mp-chip");
    download_chip_.set_valign(Gtk::Align::END);
    download_chip_.set_visible(false);
    auto* sheet = column(10);
    sheet->set_margin(14);
    sheet->set_size_request(400, -1);
    sheet->append(*label("Downloads", {"mp-strong"}));
    sheet->append(downloads_list_);
    downloads_popover_.set_child(*sheet);
    downloads_popover_.set_position(Gtk::PositionType::BOTTOM);
    download_chip_.set_popover(downloads_popover_);
    header_.append(download_chip_);
}

void ModelsPage::show_tab(const std::string& name) {
    if (!bodies_.count(name)) return;
    tab_ = name;
    switching_ = true;
    tabs_[name]->set_active(true);
    switching_ = false;
    stack_.set_visible_child(name);
    // Picks are read from Hugging Face the first time the tab is opened.
    if (name == "picks" && !controller_.picks_searched && controller_.model_busy.empty() && !controller_.download) controller_.find_picks();
    if (name == "engines") {
        check_python();
        probe_servers();
    }
    refresh();
}

void ModelsPage::refresh() {
    Controller& c = controller_;
    // The header: the library count, the llama.cpp dot and the download chip.
    size_t count = 0;
    for (const LocalModel& model : c.local_models) count += model.role() == "projector" ? 0 : 1;
    library_count_.set_text(std::to_string(count));
    engines_dot_.set_visible(c.runtime_update.has_value() && !c.runtime_path.empty());
    refresh_downloads();
    // What a server declares is written down once it has loaded (model-declared.json): read it again then, so the
    // In use card offers Thinking for a model that declares it without a restart.
    {
        std::error_code failure;
        const auto written = fs::last_write_time(data_home() / "model-declared.json", failure);
        const long long stamp = failure ? 0 : static_cast<long long>(written.time_since_epoch().count());
        if (stamp != declared_stamp_) {
            declared_stamp_ = stamp;
            declared_cache_.clear();
            shown_.clear();
        }
    }
    const std::string print = fingerprint(tab_);
    if (shown_[tab_] == print) return;
    shown_[tab_] = print;
    build(tab_);
}

std::string ModelsPage::fingerprint(const std::string& tab) const {
    const Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    std::string print = tab + "|" + (busy ? "busy" : "") + "|" + (c.endpoint ? c.endpoint->url + c.endpoint->model : "") + "|" + (c.server() ? c.server()->model.path + std::to_string(c.server()->context) + (c.server()->cpu_only ? "c" : "g") : "") +
                        "|" + c.starting_path + c.starting_stage + "|" + c.runtime_path + "|" + (c.runtime_update ? c.runtime_update->tag : "") + "|" + std::to_string(c.local_models.size()) + "|" +
                        c.testing_path + "|" + std::to_string(machine_.has_gpu()) + gb_number(machine_.gpu_total) + gb_number(machine_.ram_total);
    for (const LocalModel& model : c.local_models) print += std::to_string(static_cast<int>(c.pick_state(model.path).kind));
    if (tab == "in-use") {
        print += "|" + c.load_failure + "|" + std::to_string(c.ready_seconds) + "|" + (c.last_speed ? std::to_string(c.last_speed->tokens_per_second) : "") + (c.speed_testing ? "s" : "") + "|" + [] {
                     try {
                         return read_file(data_home() / "model-thinking.json");
                     } catch (const std::exception&) {
                         return std::string();
                     }
                 }() + "|" +
                 std::to_string(use_context_) + (use_cpu_ ? "c" : "g") + use_for_ + setup_path_ + draft_cache_.kv + std::to_string(draft_cache_.layers) + draft_thinking_ + "|" + gib_text(memory_.free_gib()) + "|" + (c.download ? std::to_string(static_cast<int>(c.download->fraction * 100)) : "") + "|" + std::to_string(c.profiles.size());
    } else if (tab == "picks") {
        print += "|" + std::to_string(smallest_first_) + std::to_string(c.picks_searched) + std::to_string(c.pick_candidates.size()) + "|" + c.testing_status + "|" + std::to_string(c.models_checked_at);
        try {
            print += std::to_string(fs::last_write_time(data_home() / records::kFile).time_since_epoch().count());
        } catch (const std::exception&) {
        }
    } else if (tab == "library") {
        print += "|" + library_job_ + "|" + library_text_ + "|" + selected_path_ + "|" + std::to_string(c.models_checked_at) + c.models_change + "|" + std::to_string(c.profiles.size()) + "|" + Preferences::load().runtime + (library_narrow_ ? "|narrow" : "|wide");
        for (const LocalModel& model : c.local_models) print += model.path;
    } else if (tab == "discover") {
        print += "|" + discover_job_ + "|" + std::to_string(picture_reader_) + "|" + (c.repository ? c.repository->id : "") + "|" + std::to_string(c.search_results.size()) + "|" +
                 (c.download ? c.download->key + std::to_string(static_cast<int>(c.download->fraction * 100)) : "") + "|" + (c.finished_download ? c.finished_download->path : "") + (c.download && c.download->pausing ? "|pausing" : "");
        for (const HubModel& result : c.search_results) print += result.id;
        for (const UnfinishedDownload& paused : c.paused_downloads) print += "|" + paused.key() + paused.problem + (paused.running() ? "r" : "");
    } else if (tab == "engines") {
        print += "|" + setup_path_ + "|" + python_state_ + "|" + Preferences::load().runtime + "|" + std::to_string(c.servers.size());
        for (const RunningServer& server : c.servers) print += server.endpoint.url + server.endpoint.model;
        for (const auto& [address, seconds] : answered_) print += address + std::to_string(seconds);
    }
    return print;
}

void ModelsPage::build(const std::string& tab) {
    Gtk::Box* body = bodies_[tab];
    if (!body) return;
    if (search_.get_parent()) search_.unparent();
    if (tab == "in-use") live_ = Live{};
    clear(*body);
    if (tab == "in-use") build_in_use(*body);
    else if (tab == "picks") build_picks(*body);
    else if (tab == "library") build_library(*body);
    else if (tab == "discover") build_discover(*body);
    else build_engines(*body);
    if (tab == "in-use") update_live();
}

// ---- readings ------------------------------------------------------------------------------------------------------

void ModelsPage::read_machine() {
    if (reading_) return;
    reading_ = true;
    const auto alive = alive_;
    const std::string before = cpu_before_;
    std::thread([this, alive, before] {
        Machine machine = models_view::read_machine();
        MemoryReading memory = read_memory();
        std::string now;
        try {
            const std::string stat = read_file("/proc/stat");
            now = stat.substr(0, stat.find('\n'));
        } catch (const std::exception&) {
        }
        machine.cpu_percent = before.empty() ? -1 : cpu_busy_percent(before, now);
        Glib::signal_idle().connect_once([this, alive, machine, memory, now] {
            if (!*alive) return;
            reading_ = false;
            cpu_before_ = now;
            const bool shape = machine.has_gpu() != machine_.has_gpu() || gb_number(machine.gpu_total) != gb_number(machine_.gpu_total) || gb_number(machine.ram_total) != gb_number(machine_.ram_total);
            machine_ = machine;
            memory_ = memory;
            if (shape || (tab_ == "in-use" && !setup_path_.empty())) refresh();
            else update_live();
        });
    }).detach();
}

void ModelsPage::update_live() {
    const Controller& c = controller_;
    const Machine& m = machine_;
    // The loaded model's graphics memory: weights, context, other apps and free.
    if (live_.memory && c.server()) {
        const LocalModel& model = c.server()->model;
        const double total = m.has_gpu() ? m.gpu_total : m.ram_total;
        const double used = m.has_gpu() ? m.gpu_used : m.ram_used;
        const double weights = static_cast<double>(model.bytes);
        const MemoryProfile* profile = profile_of(model.path);
        double context = profile && profile->estimated() ? need_at(*profile, weights, c.server()->context) - profile->weight_bytes : 0;
        if (const auto record = records::find(abilities::key_of_file(model.path)); record) {
            const auto at = record->contexts.find(c.server()->context);
            if (at != record->contexts.end() && at->second.memory_gib) context = std::max(0.0, *at->second.memory_gib * kGiB - weights);
        }
        const bool on_card = m.has_gpu() && !c.server()->cpu_only;
        const double mine = on_card ? std::min(used, weights + context) : 0;
        const double other = on_card ? std::max(0.0, used - mine) : used;
        const double need = weights + context;
        const double free = std::max(0.0, total - used);
        if (total > 0) {
            live_.memory->set_parts({{on_card ? std::min(weights, used) / total : 0, "mason_fit_good", 0.85}, {on_card ? context / total : 0, "mason_fit_good", 0.4}, {other / total, "mason_fit_tight", 0.35}});
            live_.used->set_text(gb_number(used) + " of " + gb_number(total) + " GB");
        }
        live_.weights->set_text("weights " + gb_number(weights));
        live_.context->set_text(context > 0 ? "context " + gb_number(context) : "");
        live_.context->set_visible(context > 0);
        live_.other->set_text("other apps " + gb_number(other));
        for (const char* css : {"mp-good", "mp-tight"}) live_.spare->remove_css_class(css);
        if (!on_card && m.has_gpu()) {
            live_.spare->set_text("Spills " + gb_number(need) + " GB to memory");
            live_.spare->add_css_class("mp-tight");
        } else if (total > 0) {
            live_.spare->set_text(gb_number(free) + " GB to spare");
            live_.spare->add_css_class("mp-good");
        }
    }
    if (live_.gpu_bar) {
        live_.gpu_bar->set_parts({{m.gpu_total > 0 ? m.gpu_used / m.gpu_total : 0, "mason_fit_good", 0.85}});
        live_.gpu_line->set_text(m.has_gpu() ? gb_number(m.gpu_used) + " / " + gb_number(m.gpu_total) + " GB" : "No graphics card Mason can read");
    }
    if (live_.ram_bar) {
        live_.ram_bar->set_parts({{m.ram_total > 0 ? m.ram_used / m.ram_total : 0, "mason_muted", 0.9}});
        live_.ram_line->set_text(gb_number(m.ram_used) + " / " + gb_number(m.ram_total) + " GB in use");
    }
    if (live_.cpu_bar) {
        live_.cpu_bar->set_parts({{m.cpu_percent >= 0 ? m.cpu_percent / 100.0 : 0, "mason_muted", 0.9}});
        live_.cpu_line->set_text((m.cpu_percent >= 0 ? std::to_string(m.cpu_percent) + "% · " : std::string()) + std::to_string(m.cores) + " cores");
    }
}

// ---- shared lookups ------------------------------------------------------------------------------------------------

const MemoryProfile* ModelsPage::profile_of(const std::string& path) const {
    const auto found = controller_.profiles.find(path);
    return found == controller_.profiles.end() ? nullptr : &found->second;
}

DeclaredAbilities ModelsPage::declared_of(const LocalModel& model) const {
    const auto found = declared_cache_.find(model.path);
    if (found != declared_cache_.end()) return found->second;
    DeclaredAbilities declared;
    try {
        declared = abilities::known(model);
    } catch (const std::exception&) {
    }
    declared_cache_[model.path] = declared;
    return declared;
}

std::vector<std::pair<double, double>> ModelsPage::measured_speeds() const {
    std::vector<std::pair<double, double>> speeds;
    const std::map<std::string, ModelRecord> all = records::load();
    for (const LocalModel& model : controller_.local_models) {
        const auto record = all.find(abilities::key_of_file(model.path));
        if (record == all.end()) continue;
        if (const auto test = test_from_json(record->second.test); test && test->tokens_per_second > 0) speeds.push_back({static_cast<double>(model.bytes), test->tokens_per_second});
    }
    return speeds;
}

// ---- M1 In use -----------------------------------------------------------------------------------------------------

void ModelsPage::build_in_use(Gtk::Box& body) {
    Controller& c = controller_;
    // A newer llama.cpp (updates-models.md §B): the card at the top of the page.
    if (c.runtime_update && !c.runtime_path.empty()) {
        const llama::Release release = *c.runtime_update;
        auto* card = row(12, {"runtime-card"});
        auto* words = column(2);
        words->set_hexpand(true);
        words->append(*label("llama.cpp " + release.tag + " is out", {"mp-strong"}));
        words->append(*label("You have b" + std::to_string(llama::build_of(c.runtime_path)) + " · " + llama::backend_of(c.runtime_path), {"mp-note"}));
        card->append(*words);
        card->append(*link("Release notes", [page = release.page] { updates::open(page); }));
        card->append(*button("Update llama.cpp", [this] { controller_.update_runtime(); }, true, c.model_busy.empty() && !c.download));
        body.append(*card);
    }
    if (!setup_path_.empty() && ((c.server() && c.server()->model.path == setup_path_) ||
        std::none_of(c.local_models.begin(), c.local_models.end(), [&](const auto& item) { return item.path == setup_path_; }))) {
        setup_path_.clear();
        use_for_.clear();
    }
    if (setup_path_.empty() && !c.endpoint && c.starting_path.empty() && c.load_failure.empty()) {
        for (const auto& item : c.local_models)
            if (item.startable() && in_job(jobs_of(item, declared_of(item)), "code")) { setup_path_ = item.path; break; }
    }
    body.append(*(!setup_path_.empty() || c.endpoint || !c.starting_path.empty() || !c.load_failure.empty() ? loaded_card() : empty_card()));
    body.append(*jobs_list());
    body.append(*pc_strip());
}

Gtk::Widget* ModelsPage::loaded_card() {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    auto* card = Gtk::make_managed<Gtk::Grid>();
    card->add_css_class("mp-card");
    card->set_column_homogeneous(false);
    auto* left = column(14);
    left->set_margin_start(22);
    left->set_margin_end(22);
    left->set_margin_top(20);
    left->set_margin_bottom(20);
    left->set_hexpand(true);
    auto* right = column(10);
    right->set_margin_start(22);
    right->set_margin_end(22);
    right->set_margin_top(20);
    right->set_margin_bottom(20);
    right->set_size_request(380, -1);

    // The model on screen: the one Mason started, the one loading, or a server's.
    std::optional<LocalModel> model;
    const bool preparing = !setup_path_.empty() && c.starting_path.empty();
    const std::string path = !c.starting_path.empty() ? c.starting_path : preparing ? setup_path_ : c.server() ? c.server()->model.path : "";
    for (const LocalModel& item : c.local_models) {
        if (item.path == path) model = item;
    }
    if (!model && c.server()) model = c.server()->model;
    const Controller::ModelChip chip = c.model_chip();
    const DeclaredAbilities declared = model ? declared_of(*model) : DeclaredAbilities{};

    // The state line: WRITES CODE · READY · ANSWERED IN 0.4 S, or loading and failed from §D.
    {
        auto* state = row(8);
        auto* dot = Gtk::make_managed<Gtk::Box>();
        dot->add_css_class("mp-dot");
        dot->set_size_request(6, 6);
        dot->set_valign(Gtk::Align::CENTER);
        std::string words;
        const char* tone = "mp-good";
        if (preparing) {
            words = "SET UP FOR CODING";
        } else if (chip.state == Controller::ModelChip::State::Ready) {
            words = "WRITES CODE · READY";
            if (c.ready_seconds > 0) {
                char seconds[16];
                std::snprintf(seconds, sizeof seconds, "%.1f", c.ready_seconds);
                words += std::string(" · ANSWERED IN ") + seconds + " S";
            }
            dot->add_css_class("mp-dot-good");
        } else if (chip.state == Controller::ModelChip::State::Failed) {
            words = to_upper_ascii(chip.text);
            tone = "mp-over";
        } else {
            words = to_upper_ascii(chip.text);
            tone = chip.state == Controller::ModelChip::State::WarmingUp ? "mp-tight" : "mp-muted";
        }
        auto* text = label(words, {"mp-caps", tone});
        state->append(*dot);
        state->append(*text);
        left->append(*state);
        if (chip.state == Controller::ModelChip::State::Failed && !chip.reason.empty()) left->append(*wrapped(chip.reason, {"mp-note"}));
    }
    // Name, then quantisation and publisher.
    {
        auto* title = row(10);
        const std::string name = model ? model->name : c.endpoint ? c.endpoint->model : "";
        auto* big = label(name, {"mp-name"});
        big->set_ellipsize(Pango::EllipsizeMode::END);
        big->set_selectable(true);
        title->append(*big);
        std::vector<std::string> facts;
        if (model) {
            const MemoryProfile* read = profile_of(model->path);
            const std::string precision = read ? precision_label(*read, fs::path(model->path).filename().string()) : quant_in_name(fs::path(model->path).filename().string());
            if (!precision.empty()) facts.push_back(precision);
            const std::string repository = model->repository();
            if (!repository.empty()) facts.push_back(repository.substr(0, repository.find('/')));
        } else if (!c.endpoint_name.empty()) {
            facts.push_back(c.endpoint_name);
        }
        if (!facts.empty()) {
            auto* line = label(join(facts, " · "), {"mp-mono", "mp-muted"});
            line->set_valign(Gtk::Align::BASELINE);
            title->append(*line);
        }
        left->append(*title);
        if (const MemoryProfile* read = model ? profile_of(model->path) : nullptr; read && !precision_warning(*read).empty()) left->append(*wrapped(precision_warning(*read), {"mp-note"}));
    }
    // Tags: architecture, parameters, size, max context.
    if (model) {
        const MemoryProfile* profile = profile_of(model->path);
        auto* tags = row(6);
        std::vector<std::string> texts;
        const std::string architecture = !declared.architecture.empty() ? declared.architecture : profile ? profile->architecture : "";
        if (!architecture.empty()) texts.push_back(architecture);
        const int64_t parameters = declared.parameters > 0 ? declared.parameters : profile ? profile->parameters : 0;
        if (parameters > 0) texts.push_back(abilities::parameter_words(parameters));
        texts.push_back(gb_text(static_cast<double>(model->bytes)));
        const int64_t context = declared.context_train > 0 ? declared.context_train : profile && profile->context_declared ? profile->max_context : 0;
        if (context > 0) texts.push_back(k_text(static_cast<int>(std::min<int64_t>(context, 2147483647))) + " max context");
        for (const std::string& text : texts) tags->append(*label(text, {"mp-tag"}));
        left->append(*tags);
    }
    if (preparing) {
        if (c.endpoint) left->append(*wrapped("Running now: " + c.endpoint->model + ". Switching will release the current local model.", {"mp-note"}));
        left->append(*link("Choose model", [this] { show_tab("library"); }));
        if (c.endpoint) left->append(*link("Cancel switch", [this] { setup_path_.clear(); refresh(); }));
    } else if (c.server()) {
        auto* memory = column(6);
        live_.memory = Gtk::make_managed<SegmentBar>(8, false);
        memory->append(*live_.memory);
        auto* line = row(14);
        auto* used = row(4);
        live_.used = label("", {"mp-small-text", "mp-strong"});
        used->append(*live_.used);
        used->append(*label(machine_.has_gpu() ? "graphics memory" : "memory", {"mp-note"}));
        line->append(*used);
        live_.weights = label("", {"mp-note"});
        live_.context = label("", {"mp-note"});
        live_.other = label("", {"mp-note"});
        live_.spare = label("", {"mp-small-text", "mp-medium"});
        line->append(*live_.weights);
        line->append(*live_.context);
        line->append(*live_.other);
        line->append(*spacer());
        line->append(*live_.spare);
        memory->append(*line);
        left->append(*memory);
    }
    // Three selects with a hint under each.
    if (model && model->startable()) {
        const MemoryProfile base = profile_of(model->path) ? *profile_of(model->path) : MemoryProfile{};
        if (use_for_ != model->path) {
            draft_cache_ = c.server() && c.server()->model.path == model->path ? c.server()->cache : CachePlan{};
            if (preparing) {
                const auto saved = Preferences::load();
                if (saved.setups.count(model->path)) draft_cache_ = saved.setups.at(model->path).cache;
            }
        }
        try { draft_cache_.validate(base.blocks); } catch (const Error&) { draft_cache_ = {}; }
        auto profile = configured(base, draft_cache_);
        load_fit(profile, fit_file(*model, c.runtime_path, memory_, draft_cache_, false));
        // docs/design/run-fixes.md §3: the record, the estimate, else the largest size not yet seen failing.
        const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model->path));
        const Recommendation suggestion = records::suggest(profile, memory_, record ? &*record : nullptr);
        const int best_context = suggestion.context;
        if (use_for_ != model->path) {
            use_for_ = model->path;
            draft_thinking_ = c.thinking(*model);
            use_context_ = c.server() && c.server()->model.path == model->path ? c.server()->context : best_context;
            use_cpu_ = c.server() && c.server()->model.path == model->path ? c.server()->cpu_only : !machine_.has_gpu() || !suggestion.gpu;
            if (preparing) {
                const auto saved = Preferences::load();
                if (auto it = saved.setups.find(model->path); it != saved.setups.end() && it->second.context <= profile.context_cap()) {
                    use_context_ = it->second.context;
                    use_cpu_ = it->second.cpu || !machine_.has_gpu();
                }
            }
        }
        std::vector<int> steps = ladder_steps(profile);
        if (std::find(steps.begin(), steps.end(), best_context) == steps.end()) { steps.push_back(best_context); std::sort(steps.begin(), steps.end()); }
        if (std::find(steps.begin(), steps.end(), use_context_) == steps.end() && use_context_ > 0) {
            steps.push_back(use_context_);
            std::sort(steps.begin(), steps.end());
        }
        auto* selects = Gtk::make_managed<Gtk::Grid>();
        selects->set_column_spacing(12);
        selects->set_column_homogeneous(true);
        auto select = [&](int column_at, const std::string& title, std::vector<Glib::ustring> options, guint chosen, const std::string& hint, bool hint_good, std::function<void(guint)> picked, bool enabled) {
            auto* cell = column(5);
            cell->append(*label(title, {"mp-note"}));
            auto* drop = Gtk::make_managed<Gtk::DropDown>(Gtk::StringList::create(options));
            drop->add_css_class("mp-select");
            drop->set_selected(chosen);
            drop->set_sensitive(enabled);
            accessible(*drop, title);
            drop->property_selected().signal_changed().connect([drop, picked] { picked(drop->get_selected()); });
            cell->append(*drop);
            auto* under = label(hint, {"mp-note"});
            if (hint_good) under->add_css_class("mp-good");
            cell->append(*under);
            selects->attach(*cell, column_at, 0);
        };
        std::vector<Glib::ustring> sizes;
        guint at = 0;
        for (size_t i = 0; i < steps.size(); i++) {
            sizes.push_back(tokens_text(steps[i]));
            if (steps[i] == use_context_) at = static_cast<guint>(i);
        }
        select(0, "Context window", sizes, at, use_context_ == best_context ? "Best for this PC" : "", use_context_ == best_context, [this, steps](guint index) {
            if (index < steps.size() && steps[index] != use_context_) {
                use_context_ = steps[index];
                Glib::signal_idle().connect_once([this] { refresh(); });
            }
        }, true);
        select(1, "On the graphics card", {"All layers", "No layers · memory only"}, use_cpu_ ? 1 : 0, use_cpu_ == !suggestion.gpu ? "Best for this PC" : "", use_cpu_ == !suggestion.gpu, [this](guint index) {
            if ((index == 1) != use_cpu_) {
                use_cpu_ = index == 1;
                Glib::signal_idle().connect_once([this] { refresh(); });
            }
        }, machine_.has_gpu());
        // "On for planning only" is offered only when the model declares thinking; Off and On always.
        const std::vector<std::pair<std::string, std::string>> options = thinking_options(declares_thinking(declared));
        std::vector<Glib::ustring> choices;
        guint chosen = 0;
        const std::string current = preparing ? draft_thinking_ : c.thinking(*model);
        for (size_t i = 0; i < options.size(); i++) {
            choices.push_back(options[i].second);
            if (options[i].first == current) chosen = static_cast<guint>(i);
        }
        select(2, "Thinking", choices, chosen, options[chosen].first == "planning" ? "Faster edits, careful plans" : "", false,
               [this, chosen_model = *model, options, preparing](guint index) {
                   if (index >= options.size()) return;
                   if (preparing) draft_thinking_ = options[index].first;
                   else controller_.set_thinking(chosen_model, options[index].first);
               }, true);
        left->append(*selects);
        if (preparing && !model->transformers) {
            auto* advanced = row(10);
            auto option = [&](const std::string& name, std::vector<Glib::ustring> labels, guint index, std::function<void(guint)> change) {
                auto* drop = Gtk::make_managed<Gtk::DropDown>(Gtk::StringList::create(labels));
                drop->set_selected(index);
                drop->set_sensitive(!use_cpu_);
                accessible(*drop, name);
                drop->property_selected().signal_changed().connect([this, drop, change, alive = alive_] {
                    change(drop->get_selected());
                    Glib::signal_idle().connect_once([this, alive] { if (*alive) refresh(); });
                });
                advanced->append(*label(name, {"mp-note"}));
                advanced->append(*drop);
            };
            option("KV cache", {"f16", "q8_0", "q4_0"}, draft_cache_.kv == "q8_0" ? 1 : draft_cache_.kv == "q4_0" ? 2 : 0,
                   [this](guint i) { draft_cache_.kv = i == 1 ? "q8_0" : i == 2 ? "q4_0" : "f16"; });
            std::vector<int> counts{-1};
            std::vector<Glib::ustring> names{"All"};
            for (int n : {base.blocks/4, base.blocks/2, base.blocks*3/4, draft_cache_.layers}) {
                if (n <= 0 || std::find(counts.begin(), counts.end(), n) != counts.end()) continue;
                counts.push_back(n);
                names.push_back(std::to_string(n));
            }
            option("GPU layers", names, std::find(counts.begin(), counts.end(), draft_cache_.layers) - counts.begin(),
                   [this, counts](guint i) { if (i < counts.size()) draft_cache_.layers = counts[i]; });
            left->append(*advanced);
            if (!use_cpu_) left->append(*wrapped(plan_detail(draft_cache_, base), {"mp-note"}));
        }

        // Reload with changes, Test speed, Unload, and the last run.
        auto* actions = row(8);
        const bool running_here = c.server() && c.server()->model.path == model->path;
        const bool changed = running_here && (use_context_ != c.server()->context || use_cpu_ != c.server()->cpu_only);
        const auto fit = assess(profile, memory_, use_context_);
        if (preparing || changed) {
            if (!use_cpu_ && !profile.evidence(use_context_).empty()) left->append(*label(profile.evidence(use_context_), {"mp-good"}));
            left->append(*wrapped((use_cpu_ ? "" : fit.fit == Fit::Tight ? std::string("Possible / tight fit  ") : fit.label() + "  ") + fit_detail(fit, profile, use_cpu_), {"mp-note"}));
            if (!use_cpu_ && fit.estimated && fit.free_gib > 0) {
                auto* meter = Gtk::make_managed<SegmentBar>(8, false);
                meter->set_parts({{std::min(1.0, fit.low_gib / fit.free_gib), fit.fit == Fit::Likely ? "mason_fit_good" : "mason_fit_tight"}});
                left->append(*meter);
            }
            left->append(*link("Use recommended: " + context_label(best_context) + (machine_.has_gpu() && suggestion.gpu ? " GPU" : " CPU"), [this, suggestion] {
                use_context_ = suggestion.context;
                use_cpu_ = !machine_.has_gpu() || !suggestion.gpu;
                refresh();
            }));
        }
        if (preparing) {
            auto* remember = Gtk::make_managed<Gtk::CheckButton>("Remember context and compute after a successful load");
            remember->set_active(remember_setup_);
            remember->signal_toggled().connect([this, remember] { remember_setup_ = remember->get_active(); });
            left->append(*remember);
        }
        auto* reload = button(preparing ? (c.endpoint ? "Switch model" : "Load model") : "Reload with changes",
            [this, chosen_model = *model, preparing, fit] {
                auto launch = [this, chosen_model, remember = preparing && remember_setup_, cache = draft_cache_, context = use_context_, cpu = use_cpu_, thinking = preparing ? draft_thinking_ : std::string{}] {
                    if (controller_.running) { controller_.notice.emit("Wait for the active request to finish before switching models."); return; }
                    controller_.start_model(chosen_model, context, cpu, thinking, remember, cache);
                };
                if (controller_.endpoint || (!use_cpu_ && (fit.fit == Fit::Tight || fit.fit == Fit::TooLarge)))
                    confirm((controller_.endpoint ? "Replace " + controller_.endpoint->model + " with " : "Try loading ") +
                            chosen_model.name + " at " + context_label(use_context_) + (use_cpu_ ? " on CPU?" : " on GPU?"), "Load", launch);
                else launch();
            }, true, (preparing || changed) && !busy);
        reload->add_css_class("mp-tall");
        auto* speed = button(c.speed_testing ? "Testing speed…" : "Test speed", [this] { controller_.test_speed(); }, false, c.model_ready() && !c.speed_testing);
        speed->add_css_class("mp-tall");
        auto* unload = button("Unload", [this] { controller_.stop_server(); }, false, running_here && !busy);
        unload->add_css_class("mp-tall");
        actions->append(*reload);
        if (preparing && c.runtime_path.empty() && !model->transformers) {
            reload->set_visible(false);
            actions->append(*button("Set up engine", [this] { show_tab("engines"); }, true));
        }
        speed->set_visible(!preparing);
        unload->set_visible(!preparing);
        actions->append(*speed);
        actions->append(*unload);
        actions->append(*spacer());
        // The latest run: Test speed's reading, else the newest session's speed with this model.
        double speed_value = c.last_speed ? c.last_speed->tokens_per_second : 0, first = c.last_speed ? c.last_speed->first_token : 0;
        if (speed_value <= 0) {
            for (const Session& session : c.sessions()) {
                if (session.tokens_per_second > 0) {
                    speed_value = session.tokens_per_second;
                    break;
                }
            }
        }
        if (!preparing && speed_value > 0) {
            auto* last = row(4);
            last->append(*label("Last run", {"mp-note"}));
            last->append(*label(std::to_string(static_cast<int>(std::lround(speed_value))) + " tok/s", {"mp-small-text", "mp-strong"}));
            if (first > 0) {
                char seconds[16];
                std::snprintf(seconds, sizeof seconds, "%.2f", first);
                last->append(*label(std::string("· first token ") + seconds + " s", {"mp-note"}));
            }
            actions->append(*last);
        }
        left->append(*actions);
    } else if (c.endpoint && !c.server()) {
        // A server Mason didn't start: it can be tested but its settings are the server's own.
        auto* actions = row(8);
        actions->append(*button(c.speed_testing ? "Testing speed…" : "Test speed", [this] { controller_.test_speed(); }, false, c.model_ready() && !c.speed_testing));
        left->append(*actions);
    }

    // WHAT IT CAN DO.
    right->append(*label("WHAT IT CAN DO", {"mp-caps"}));
    {
        const std::optional<ModelRecord> record = model ? records::find(abilities::key_of_file(model->path)) : std::nullopt;
        const MemoryProfile* profile = model ? profile_of(model->path) : nullptr;
        const int64_t context = profile && profile->context_declared ? profile->max_context : 0;
        auto* table = Gtk::make_managed<Gtk::Grid>();
        table->set_column_spacing(14);
        int line = 0;
        const std::vector<AbilityRow> rows = ability_rows(declared, record ? &*record : nullptr, context);
        for (const AbilityRow& item : rows) {
            const bool last = line + 1 == static_cast<int>(rows.size());
            auto cell = [&](Gtk::Widget* widget, int column_at, bool expand) {
                widget->set_margin_top(7);
                widget->set_margin_bottom(7);
                widget->set_hexpand(expand);
                if (!last) widget->add_css_class("mp-cell-line");
                table->attach(*widget, column_at, line);
            };
            cell(label(item.ability), 0, true);
            cell(label(item.declared, {"mp-note"}), 1, false);
            if (item.pick_helper) {
                auto* pick = Gtk::make_managed<Gtk::MenuButton>();
                parts::link_menu(*pick, item.proven);
                job_picker(*pick, "pages");
                cell(pick, 2, false);
            } else {
                cell(label(item.proven, {"mp-small-text", item.proven_good ? "mp-good" : "mp-muted"}), 2, false);
            }
            line++;
        }
        right->append(*table);
    }
    auto* footnote = wrapped(kAbilityNote, {"mp-note"});
    footnote->set_vexpand(true);
    footnote->set_valign(Gtk::Align::END);
    right->append(*footnote);

    left->add_css_class("mp-divider");
    card->attach(*left, 0, 0);
    card->attach(*right, 1, 0);
    return card;
}

void ModelsPage::prepare(const LocalModel& model) {
    setup_path_ = model.path;
    use_for_.clear();
    show_tab("in-use");
}

void ModelsPage::take_pick(const Pick& pick) {
    if (!pick.local_path.empty()) {
        for (const LocalModel& model : controller_.local_models)
            if (model.path == pick.local_path) { prepare(model); return; }
        return;
    }
    confirm("Download " + pick.repository.id + " (" + gb_text(pick.download) + ") without loading it?", "Download",
            [this, pick] { controller_.fetch(pick.build, pick.repository, false); });
}

Gtk::Widget* ModelsPage::empty_card() {
    // No model loaded: the choose-model pose, the words, and the best pick with its button.
    Controller& c = controller_;
    auto* card = row(22, {"mp-card"});
    card->set_margin_bottom(0);
    auto* pose_view = pose_picture(pose::choose_model, 88, "No model is loaded");
    pose_view->set_margin_start(22);
    pose_view->set_margin_top(18);
    pose_view->set_margin_bottom(18);
    card->append(*pose_view);
    auto* words = column(8);
    words->set_valign(Gtk::Align::CENTER);
    words->set_hexpand(true);
    words->append(*label("No model is loaded", {"mp-pick-name"}));
    const std::vector<Pick> found = picks();
    const auto best = std::find_if(found.begin(), found.end(), [](const Pick& pick) { return pick.recommended; });
    if (best != found.end()) {
        words->append(*label("TOP PICK", {"mp-caps"}));
        words->append(*label(best->name, {"mp-strong"}));
        words->append(*label(best->publisher + " · " + (best->quant.empty() ? "" : best->quant + " · ") + gb_text(best->download), {"mp-mono", "mp-muted"}));
        words->append(*label(best->fit + " · " + best->checklist.front().second, {"mp-note"}));
        card->append(*words);
        auto* act = button(best->local_path.empty() ? "Review download" : "Set up model", [this, pick = *best] { take_pick(pick); }, true, c.model_busy.empty() && !c.download);
        act->add_css_class("mp-tall");
        act->set_margin_end(22);
        card->append(*act);
    } else {
        words->append(*link("Picks for this PC", [this] { show_tab("picks"); }));
        words->get_last_child()->set_halign(Gtk::Align::START);
        card->append(*words);
    }
    return card;
}

void ModelsPage::job_picker(Gtk::Widget& anchor, const std::string& job) {
    auto* menu = dynamic_cast<Gtk::MenuButton*>(&anchor);
    if (!menu) return;
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* list = column(6);
    list->set_margin(10);
    list->append(*label(job_title(job), {"mp-caps"}));
    int shown = 0;
    for (const LocalModel& model : controller_.local_models) {
        if (!in_job(jobs_of(model, declared_of(model)), job) || !model.startable()) continue;
        const Placement where = place(need_at(profile_of(model.path) ? *profile_of(model.path) : MemoryProfile{}, static_cast<double>(model.bytes), 16384), machine_);
        if (where == Placement::TooLarge) continue;
        auto* line = row(10);
        auto* name = column(2);
        name->set_hexpand(true);
        name->append(*label(model.name, {"mp-strong"}));
        name->append(*label(placement_text(where, machine_), {"mp-note", tone_class(placement_tone(where))}));
        line->append(*name);
        const bool pages = job == "pages";
        line->append(*button(pages ? "Use for pages" : "Load", [this, model, pages, popover] {
            popover->popdown();
            if (pages) controller_.use_for_pages(model);
            else prepare(model);
        }, false, controller_.model_busy.empty() && !controller_.download));
        list->append(*line);
        shown++;
    }
    if (shown == 0) {
        list->append(*label("Nothing on this PC fits this job yet.", {"mp-note"}));
        list->append(*link("Discover", [this, job, popover] {
            popover->popdown();
            discover_job_ = job;
            show_tab("discover");
        }));
    }
    popover->set_child(*list);
    menu->set_popover(*popover);
}

Gtk::Widget* ModelsPage::jobs_list() {
    Controller& c = controller_;
    auto* section = column(8);
    section->append(*section_head("Jobs", "Which model does what while Mason works"));
    auto* card = parts::card();
    struct Line {
        std::string job, key, name, note, state;
        Tone tone;
        bool change = true;
    };
    std::vector<Line> lines;
    // Writes code: the model in use, and its state.
    {
        const Controller::ModelChip chip = c.model_chip();
        Line line{"Writes code", "code", "None", "", "○ Not loaded", Tone::Muted};
        if (chip.state == Controller::ModelChip::State::Ready) {
            line.name = c.server() ? c.server()->model.name : c.endpoint ? c.endpoint->model : "";
            line.note = "· loaded";
            line.state = "● Ready";
            line.tone = Tone::Good;
        } else if (chip.state == Controller::ModelChip::State::Loading || chip.state == Controller::ModelChip::State::WarmingUp) {
            for (const LocalModel& model : c.local_models) {
                if (model.path == c.starting_path) line.name = model.name;
            }
            line.state = chip.state == Controller::ModelChip::State::WarmingUp ? "◐ Warming up" : "◐ Loading" + (c.load_percent >= 0 ? " · " + std::to_string(c.load_percent) + "%" : std::string());
            line.tone = Tone::Tight;
        } else if (chip.state == Controller::ModelChip::State::Failed) {
            line.name = c.load_failure_model;
            line.state = "● Couldn't load";
            line.tone = Tone::Over;
        }
        lines.push_back(line);
    }
    // Looks at pages: the visual model when one is named, else the coding model when it reads pictures.
    {
        Line line{"Looks at pages", "pages", "None", "", "○ Optional", Tone::Muted};
        const ModelRoles roles = roles::load(data_home());
        if (roles.visual) {
            line.name = roles.visual->model;
            line.note = "· loads when a check needs it";
            const bool answering = std::any_of(c.servers.begin(), c.servers.end(), [&](const RunningServer& s) { return s.endpoint == *roles.visual; });
            line.state = answering ? "● Ready" : "○ Not running";
            line.tone = answering ? Tone::Good : Tone::Muted;
        } else if (c.server() && c.model_ready() && declared_of(c.server()->model).reads_images()) {
            line.name = c.server()->model.name;
            line.note = "· loaded";
            line.state = "● Ready";
            line.tone = Tone::Good;
        }
        // A picture model downloading now.
        if (c.download && line.name == "None") {
            line.name = c.download->name;
            line.state = "◐ Downloading · " + std::to_string(static_cast<int>(std::lround(c.download->fraction * 100))) + "%";
            line.tone = Tone::Tight;
        }
        lines.push_back(line);
    }
    // Searches code: the embeddings model chosen for code search.
    {
        Line line{"Searches code", "search", "None", "", "○ Optional", Tone::Muted};
        if (const auto settings = semantic::load()) {
            line.name = settings->model;
            for (const LocalModel& model : c.local_models) {
                if (contains_ci(model.name, settings->model) || contains_ci(settings->model, model.name)) line.note = "· " + gb_text(static_cast<double>(model.bytes));
            }
            line.state = "● Ready";
            line.tone = Tone::Good;
        }
        lines.push_back(line);
    }
    lines.push_back({"Drafts ahead", "", "None", "", "○ Optional", Tone::Muted, false});

    for (size_t i = 0; i < lines.size(); i++) {
        const Line& line = lines[i];
        auto* grid = Gtk::make_managed<Gtk::Grid>();
        grid->set_column_spacing(14);
        grid->add_css_class("mp-row");
        if (i + 1 == lines.size()) grid->add_css_class("mp-row-last");
        auto* job = label(line.job, {"mp-medium"});
        job->set_size_request(180, -1);
        job->set_valign(Gtk::Align::CENTER);
        grid->attach(*job, 0, 0);
        auto* name = row(4);
        name->set_hexpand(true);
        name->set_valign(Gtk::Align::CENTER);
        name->append(*clipped(line.name, {line.name == "None" ? "mp-muted" : "mp-plain"}));
        if (!line.note.empty()) name->append(*label(line.note, {"mp-note"}));
        grid->attach(*name, 1, 0);
        auto* state = label(line.state, {"mp-small-text", tone_class(line.tone)});
        state->set_size_request(220, -1);
        state->set_valign(Gtk::Align::CENTER);
        grid->attach(*state, 2, 0);
        auto* action = row(0);
        action->set_size_request(150, -1);
        action->set_halign(Gtk::Align::END);
        action->set_valign(Gtk::Align::CENTER);
        if (line.change && line.key == "search") {
            action->append(*link("Change", [this] {
                discover_job_ = "search";
                search_.set_text("embedding");
                controller_.search("embedding");
                show_tab("discover");
            }));
        } else if (line.change) {
            auto* change = Gtk::make_managed<Gtk::MenuButton>();
            parts::link_menu(*change, "Change");
            job_picker(*change, line.key);
            action->append(*change);
        }
        grid->attach(*action, 3, 0);
        parts::center_cells(*grid);
        card->append(*grid);
    }
    section->append(*card);
    return section;
}

Gtk::Widget* ModelsPage::pc_strip() {
    Controller& c = controller_;
    const Machine& m = machine_;
    auto* strip = Gtk::make_managed<Gtk::Grid>();
    strip->set_column_spacing(12);
    strip->set_column_homogeneous(true);
    auto small = [&](int at, const std::string& caps, const std::string& badge, const std::string& title) {
        auto* box = column(6, {"mp-card", "mp-small"});
        auto* head = row(0);
        head->append(*label(caps, {"mp-caps"}));
        head->append(*spacer());
        if (!badge.empty()) head->append(*label(badge, {"mp-caps", "mp-good"}));
        box->append(*head);
        box->append(*clipped(title, {"mp-medium"}));
        strip->attach(*box, at, 0);
        return box;
    };
    {
        const std::string backend = llama::managed(c.runtime_path) ? llama::backend_of(c.runtime_path) : "";
        const bool runs = m.has_gpu() && c.server() && !c.server()->cpu_only;
        Gtk::Box* box = small(0, "GRAPHICS CARD", runs ? "RUNS MODELS" : "", m.has_gpu() ? short_device_name(m.gpu) + (backend.empty() ? "" : " · " + backend) : "None found");
        live_.gpu_bar = Gtk::make_managed<SegmentBar>(4, false);
        live_.gpu_line = label("", {"mp-mono-small", "mp-muted"});
        box->append(*live_.gpu_bar);
        box->append(*live_.gpu_line);
    }
    {
        Gtk::Box* box = small(1, "MEMORY", "", std::to_string(static_cast<int>(std::lround(m.ram_total / kGiB))) + " GB");
        live_.ram_bar = Gtk::make_managed<SegmentBar>(4, false);
        live_.ram_line = label("", {"mp-mono-small", "mp-muted"});
        box->append(*live_.ram_bar);
        box->append(*live_.ram_line);
    }
    {
        Gtk::Box* box = small(2, "PROCESSOR", "", m.cpu.empty() ? "Processor" : m.cpu);
        live_.cpu_bar = Gtk::make_managed<SegmentBar>(4, false);
        live_.cpu_line = label("", {"mp-mono-small", "mp-muted"});
        box->append(*live_.cpu_bar);
        box->append(*live_.cpu_line);
    }
    {
        const int build = llama::build_of(c.runtime_path);
        std::string title = c.runtime_path.empty() ? "Not installed" : !llama::managed(c.runtime_path) ? "Your own llama-server" : "b" + std::to_string(build) + " · " + llama::backend_of(c.runtime_path);
        Gtk::Box* box = small(3, "LLAMA.CPP", "", title);
        if (c.runtime_update && !c.runtime_path.empty()) {
            box->add_css_class("mp-accent-soft");
            box->append(*wrapped(c.runtime_update->tag + " is out", {"mp-small-text", "mp-tight"}));
            auto* update = link("Update", [this] { show_tab("engines"); });
            update->set_halign(Gtk::Align::START);
            box->append(*update);
        } else if (c.runtime_path.empty()) {
            auto* install = link("Install llama.cpp", [this] { controller_.install_runtime(); }, c.model_busy.empty() && !c.download);
            install->set_halign(Gtk::Align::START);
            box->append(*install);
        }
    }
    return strip;
}

// ---- M2 Picks for this PC ------------------------------------------------------------------------------------------

std::vector<Pick> ModelsPage::picks() const {
    const Controller& c = controller_;
    if (c.pick_candidates.empty()) return {};
    std::map<std::string, std::string> architectures;
    for (const LocalModel& model : c.local_models) {
        if (const MemoryProfile* profile = profile_of(model.path); profile && !profile->architecture.empty()) architectures[model.path] = profile->architecture;
    }
    std::string loaded;
    if (c.server()) {
        if (const auto found = architectures.find(c.server()->model.path); found != architectures.end()) loaded = found->second;
    }
    return choose_picks(c.pick_candidates, machine_, c.local_models, architectures, records::load(), loaded, measured_speeds());
}

void ModelsPage::build_picks(Gtk::Box& body) {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    const Machine& m = machine_;
    auto found = picks();
    const double usable = usable_bytes(m);
    const double total = m.has_gpu() ? m.gpu_total : m.ram_total;

    // This PC: the device, memory and backend, and the memory models can use.
    {
        auto* card = Gtk::make_managed<Gtk::Grid>();
        card->add_css_class("mp-card");
        card->add_css_class("mp-pad");
        card->set_column_spacing(24);
        auto* about = column(4);
        about->set_hexpand(true);
        about->set_valign(Gtk::Align::CENTER);
        about->append(*label("THIS PC", {"mp-caps"}));
        about->append(*clipped(m.has_gpu() ? m.gpu : m.cpu.empty() ? "This computer" : m.cpu, {"mp-panel-name"}));
        std::vector<std::string> facts;
        if (m.has_gpu()) facts.push_back(gb_number(m.gpu_total) + " GB graphics memory");
        if (m.ram_total > 0) facts.push_back(gb_number(m.ram_total) + " GB system memory");
        if (llama::managed(c.runtime_path)) facts.push_back(llama::backend_of(c.runtime_path));
        about->append(*label(join(facts, " · "), {"mp-muted"}));
        card->attach(*about, 0, 0);
        auto* bar_side = column(6);
        bar_side->set_size_request(460, -1);
        bar_side->set_valign(Gtk::Align::CENTER);
        auto* head = row(0);
        head->append(*label(m.has_gpu() ? "Graphics memory models can use" : "Memory models can use", {"mp-note"}));
        head->append(*spacer());
        head->append(*label("about " + gb_text(usable), {"mp-note"}));
        bar_side->append(*head);
        auto* bar = Gtk::make_managed<SegmentBar>(8, true);
        std::vector<SegmentBar::Part> layers;
        auto* legend = row(16);
        auto key = [&](const std::string& colour, double alpha, const std::string& text) {
            auto* item = row(5);
            auto* swatch = Gtk::make_managed<SegmentBar>(7, false);
            swatch->set_size_request(7, 7);
            swatch->set_hexpand(false);
            swatch->set_parts({{1, colour, alpha}});
            item->append(*swatch);
            item->append(*label(text, {"mp-note"}));
            legend->append(*item);
        };
        if (total > 0) layers.push_back({usable / total, "mason_muted", 0.25});
        if (c.server() && total > 0) {
            const double weights = static_cast<double>(c.server()->model.bytes);
            layers.push_back({weights / total, "mason_muted", 0.6});
            key("mason_muted", 0.6, "In use now: " + c.server()->model.name + " · " + gb_text(weights));
        }
        const auto balanced = std::find_if(found.begin(), found.end(), [](const Pick& pick) { return pick.recommended; });
        if (balanced != found.end() && total > 0) {
            const double need = balanced->needed;
            layers.push_back({need / total, "accent_bg_color", 0.85});
            key("accent_bg_color", 0.85, "Top pick · about " + gb_text(need));
        }
        bar->set_parts(layers);
        bar_side->append(*bar);
        bar_side->append(*legend);
        card->attach(*bar_side, 1, 0);
        body.append(*card);
    }

    // All fitting models in one list.
    if (found.empty()) {
        auto* card = column(10, {"mp-card", "mp-pad"});
        if (!c.picks_searched || busy) {
            auto* line = row(10);
            auto* spinner = Gtk::make_managed<Gtk::Spinner>();
            spinner->set_spinning(busy);
            line->append(*spinner);
            line->append(*label(busy ? c.model_busy.empty() ? "Finding models for this PC…" : c.model_busy : "Picks are read from Hugging Face when you ask.", {"mp-muted"}));
            card->append(*line);
            if (!busy) {
                auto* look = button("Find picks for this PC", [this] { controller_.find_picks(); }, true);
                look->set_halign(Gtk::Align::START);
                card->append(*look);
            }
        } else {
            card->append(*label(c.pick_candidates.empty() ? "Couldn’t load model details from Hugging Face." : "None of the models checked fit the current budget, even at 4k context.", {"mp-muted"}));
            auto* look = button("Look again", [this] { controller_.find_picks(true); }, false, !busy);
            look->set_halign(Gtk::Align::START);
            card->append(*look);
        }
        body.append(*card);
    } else {
        auto* header = row(10);
        header->append(*label(std::to_string(found.size()) + (found.size() == 1 ? " model likely to fit" : " models likely to fit"), {"mp-strong"}));
        header->append(*spacer());
        header->append(*button(smallest_first_ ? "Sort by recommendation" : "Smallest download first", [this] {
            smallest_first_ = !smallest_first_;
            Glib::signal_idle().connect_once([this] { refresh(); });
        }));
        header->append(*button("Look again", [this] { controller_.find_picks(true); }, false, !busy));
        body.append(*header);
        if (smallest_first_) std::stable_sort(found.begin(), found.end(), [](const Pick& a, const Pick& b) { return a.download < b.download; });
        auto* list = column(8);
        for (const Pick& pick : found) {
            auto* line = row(16, {"mp-card", "mp-pad"});
            if (pick.recommended) line->add_css_class("mp-accent-card");
            auto* name = column(4);
            name->set_hexpand(true);
            if (pick.recommended) name->append(*label("TOP PICK", {"mp-caps", "mp-accent"}));
            name->append(*clipped(pick.name, {"mp-strong"}));
            name->append(*clipped(pick.publisher + " · " + pick.quant + " · " + gb_text(pick.download), {"mp-mono", "mp-muted"}));
            line->append(*name);
            auto* facts = column(4);
            facts->set_size_request(200, -1);
            for (const auto& check : pick.checklist) facts->append(*wrapped(check.second, {"mp-small-text"}));
            line->append(*facts);
            auto* memory = column(6);
            memory->append(*label(pick.fit, {"mp-note"}));
            auto* bar = Gtk::make_managed<SegmentBar>(6, false);
            bar->set_parts({{pick.share, pick.tight ? "mason_fit_tight" : "mason_fit_good", 0.85}});
            memory->append(*bar);
            line->append(*memory);
            auto* act = button(pick.local_path.empty() ? "Review download" : "Set up model", [this, pick] { take_pick(pick); }, pick.recommended, !busy);
            act->set_valign(Gtk::Align::CENTER);
            line->append(*act);
            list->append(*line);
        }
        auto* note = wrapped(kPicksNote, {"mp-note"});
        note->set_margin_top(-6);
        body.append(*note);
        body.append(*list);
    }

    // How your models do on Mason's coding test, and the code-search model.
    auto* bottom = Gtk::make_managed<Gtk::Grid>();
    bottom->set_column_spacing(14);
    {
        auto* card = column(10, {"mp-card", "mp-pad"});
        card->set_hexpand(true);
        auto* head = column(2);
        head->append(*label("How your models do on Mason's coding test", {"mp-h2"}));
        head->append(*wrapped("The same small task each time: add a feature to a sample project and make its tests pass. Runs on this PC; nothing leaves it.", {"mp-note"}));
        card->append(*head);
        auto* table = Gtk::make_managed<Gtk::Grid>();
        table->set_column_spacing(10);
        const char* const headings[] = {"MODEL", "FINISHED", "TOOL CALLS", "TESTS", "SPEED", ""};
        const int widths[] = {-1, 90, 120, 90, 80, 100};
        for (int i = 0; i < 6; i++) {
            auto* heading = label(headings[i], {"mp-caps", "mp-cell-line"});
            heading->set_size_request(widths[i], -1);
            heading->set_margin_bottom(0);
            heading->set_hexpand(i == 0);
            table->attach(*heading, i, 0);
        }
        int line = 1;
        const std::map<std::string, ModelRecord> all = records::load();
        std::vector<const LocalModel*> rows;
        for (const LocalModel& model : c.local_models) {
            if (model.role() != "projector") rows.push_back(&model);
        }
        for (const LocalModel* model : rows) {
            const std::vector<std::string> jobs = jobs_of(*model, declared_of(*model));
            const bool codes = in_job(jobs, "code");
            const bool last = line == static_cast<int>(rows.size());
            auto cell = [&](Gtk::Widget* widget, int at) {
                widget->set_size_request(widths[at], 40);
                widget->set_valign(Gtk::Align::FILL);
                if (!last) widget->add_css_class("mp-cell-line");
                table->attach(*widget, at, line);
            };
            auto* name = row(4);
            name->set_hexpand(true);
            name->append(*clipped(model->name + (quant_in_name(fs::path(model->path).filename().string()).empty() || contains_ci(model->name, quant_in_name(fs::path(model->path).filename().string())) ? "" : " " + quant_in_name(fs::path(model->path).filename().string()))));
            const bool in_use = c.server() && c.server()->model.path == model->path;
            if (in_use) name->append(*label("· in use", {"mp-note"}));
            if (!codes) name->append(*label(in_job(jobs, "pages") ? "· reads pictures, can't write code" : "· can't write code", {"mp-note"}));
            cell(name, 0);
            const auto record = all.find(abilities::key_of_file(model->path));
            const std::optional<TestRecord> test = record == all.end() ? std::nullopt : test_from_json(record->second.test);
            if (!codes) {
                cell(label("not for coding", {"mp-small-text", "mp-muted"}), 1);
                for (int i = 2; i < 6; i++) cell(label(""), i);
            } else if (c.testing_path == model->path) {
                auto* status = clipped(c.testing_status.empty() ? "testing…" : c.testing_status, {"mp-small-text", "mp-muted"});
                table->attach(*status, 1, line, 4, 1);
                if (!last) status->add_css_class("mp-cell-line");
                auto* stop = link("Stop", [this] { controller_.cancel_test(); });
                auto* holder = row(0);
                holder->append(*stop);
                cell(holder, 5);
            } else if (test) {
                cell(label(test_finished(*test), {"mp-small-text", test->finished ? "mp-good" : "mp-over"}), 1);
                cell(label(test_tools(*test), {"mp-small-text"}), 2);
                cell(label(test_tests(*test), {"mp-small-text", test->passing == test->of ? "mp-good" : "mp-over"}), 3);
                cell(label(test_speed(*test), {"mp-mono"}), 4);
                auto* holder = row(0);
                holder->append(*link("Run again", [this, chosen = *model] { controller_.run_test(chosen); }, !busy && c.testing_path.empty()));
                cell(holder, 5);
            } else {
                cell(label("not tested", {"mp-small-text", "mp-muted"}), 1);
                for (int i = 2; i < 5; i++) cell(label(""), i);
                auto* holder = row(0);
                auto* test_button = button(models_view::test_button(static_cast<double>(model->bytes)), [this, chosen = *model] { controller_.run_test(chosen); }, false, !busy && c.testing_path.empty() && model->startable());
                test_button->set_valign(Gtk::Align::CENTER);
                holder->append(*test_button);
                cell(holder, 5);
            }
            for (Gtk::Widget* child = table->get_first_child(); child; child = child->get_next_sibling()) {
                if (auto* text = dynamic_cast<Gtk::Label*>(child)) text->set_valign(Gtk::Align::CENTER);
            }
            line++;
        }
        if (rows.empty()) table->attach(*label("No models on this PC yet.", {"mp-note"}), 0, 1, 6, 1);
        card->append(*table);
        bottom->attach(*card, 0, 0);
    }
    {
        auto* card = column(8, {"mp-card", "mp-pad"});
        card->set_size_request(320, -1);
        card->append(*label("SEARCHES CODE", {"mp-caps", "mp-blue"}));
        const auto settings = semantic::load();
        if (settings) {
            std::string line = settings->model;
            for (const LocalModel& model : c.local_models) {
                if (contains_ci(model.name, settings->model) || contains_ci(settings->model, model.name)) line += " · " + gb_text(static_cast<double>(model.bytes)) + " · installed";
            }
            card->append(*wrapped(line, {"mp-strong"}));
            card->append(*wrapped("Small and quick; a larger code-search model finds looser matches and handles more languages. Choosing one re-indexes in the background.", {"mp-muted"}));
        } else {
            card->append(*wrapped("No code-search model yet", {"mp-strong"}));
            card->append(*wrapped("A code-search model finds code by meaning, not exact words.", {"mp-muted"}));
        }
        auto* see = button("See code-search models", [this] {
            discover_job_ = "search";
            search_.set_text("embedding");
            controller_.search("embedding");
            show_tab("discover");
        }, false, !busy);
        see->set_halign(Gtk::Align::START);
        card->append(*see);
        bottom->attach(*card, 1, 0);
    }
    body.append(*bottom);
}

// ---- llama.cpp choices ---------------------------------------------------------------------------------------------

void ModelsPage::choose_own_runtime() {
    GtkFileDialog* dialog = gtk_file_dialog_new();
    gtk_file_dialog_set_title(dialog, "Choose your llama-server");
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
    struct Request {
        ModelsPage* page;
        std::shared_ptr<bool> alive;
    };
    gtk_file_dialog_open(dialog, root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, nullptr, +[](GObject* source, GAsyncResult* result, gpointer data) {
        std::unique_ptr<Request> request(static_cast<Request*>(data));
        GError* error = nullptr;
        GFile* file = gtk_file_dialog_open_finish(GTK_FILE_DIALOG(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
        if (!file) return;
        char* path = g_file_get_path(file);
        g_object_unref(file);
        if (!path) return;
        const std::string chosen = path;
        g_free(path);
        if (!*request->alive) return;
        if (::access(chosen.c_str(), X_OK) != 0) {
            request->page->controller_.notice.emit(chosen + " is not a program Mason can run.");
            return;
        }
        request->page->controller_.choose_runtime(chosen);
    }, new Request{this, alive_});
}

void ModelsPage::ask_reload(const std::string& model, const std::string& build) {
    const std::string heading = "Reload " + model + " on " + build + "?";
    confirm(heading, "Reload", [this] { controller_.reload_on_new_runtime(); });
}

void ModelsPage::confirm(const std::string& heading, const char* action, std::function<void()> accepted) {
    struct Request {
        std::function<void()> accepted;
        std::shared_ptr<bool> alive;
    };
    auto* request = new Request{std::move(accepted), alive_};
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* asked = static_cast<Request*>(data);
        if (*asked->alive && std::string(response) == "reload") asked->accepted();
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(heading.c_str(), nullptr);
    adw_alert_dialog_add_responses(ADW_ALERT_DIALOG(dialog), "later", "Cancel", "reload", action, nullptr);
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "reload", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "reload");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "later");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
    GtkWidget* dialog = adw_message_dialog_new(root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, heading.c_str(), nullptr);
    adw_message_dialog_add_responses(ADW_MESSAGE_DIALOG(dialog), "later", "Cancel", "reload", action, nullptr);
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "reload", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "reload");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "later");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

}  // namespace mason::app
