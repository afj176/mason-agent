// Models › the two panels under the card (docs/design/models-page.md, Files and Engine up front). What they say comes
// from core/model_panels. A panel's parts are made again only when what is in it changes; a download that moves changes
// its words and its bar.
#include "models_page.hpp"

#include "models_parts.hpp"

namespace mason::app {

using namespace parts;
using model_panels::Beside;

namespace {

void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

Gtk::Image* icon(const char* name, int size, const char* css = "") {
    auto* picture = Gtk::make_managed<Gtk::Image>();
    picture->set_from_icon_name(name);
    picture->set_pixel_size(size);
    if (*css) picture->add_css_class(css);
    return picture;
}

void say(Gtk::Label& label, const std::string& text) {
    if (label.get_text().raw() != text) label.set_text(text);
}

/// A panel's icon, its name and the line under it. What stands at the right is appended by the caller.
Gtk::Box* panel_head(const char* picture, const std::string& name, Gtk::Widget& line) {
    auto* head = row(13);
    head->append(*icon(picture, 17));
    auto* words = column(0);
    words->set_hexpand(true);
    words->append(*label(name, {"mp-h2"}));
    words->append(line);
    head->append(*words);
    return head;
}

/// The last line of a panel, at the bottom however tall the panel beside it is.
Gtk::Box* panel_foot(Gtk::Label& line, Gtk::Button& go) {
    auto* foot = row(12, {"mp-foot"});
    foot->set_vexpand(true);
    foot->set_valign(Gtk::Align::END);
    line.set_xalign(0);
    line.set_hexpand(true);
    line.set_wrap(true);
    line.add_css_class("mp-note");
    foot->append(line);
    go.add_css_class("mp-link-13");
    foot->append(go);
    return foot;
}

/// A notice's heading with something under it, and a button.
Gtk::Box* notice_box(const std::string& heading, Gtk::Widget& under, Gtk::Button& action, bool warn) {
    auto* box = row(12, {"mp-notice"});
    if (warn) box->append(*icon("dialog-warning-symbolic", 16, "mp-tight"));
    else box->add_css_class("mp-new");
    auto* words = column(2);
    words->set_hexpand(true);
    words->set_valign(Gtk::Align::CENTER);
    words->append(*wrapped(heading, {"mp-strong"}));
    words->append(under);
    box->append(*words);
    box->append(action);
    return box;
}

/// "Graphics", what it is, and a link when there is something to do.
Gtk::Box* fact(const std::string& name, const std::string& said, Gtk::Button* go = nullptr) {
    auto* line = row(11);
    line->set_size_request(-1, 30);
    // Without room for both, the name gives way before a short answer does.
    line->append(*clipped(name, {"mp-13"}));
    auto* value = clipped(said, {"mp-13", "mp-muted"});
    value->set_hexpand(true);
    value->set_xalign(1);
    value->set_width_chars(static_cast<int>(std::min<size_t>(said.size(), 12)));
    line->append(*value);
    if (!go) return line;
    go->add_css_class("mp-link-13");
    accessible(*go, go->get_label() + ". " + name);
    line->append(*go);
    return line;
}

}  // namespace

// ---- the graphics problem, on the card, in the panel and on the Engine page ---------------------------------

std::optional<model_card::Notice> ModelsPage::graphics_notice() const { return notice_now_ ? notice_now_ : model_card::engine_notice(controller_.memory, false); }

void ModelsPage::fill_notice(Gtk::Box& box, const model_card::Notice& notice) {
    box.append(*icon("dialog-warning-symbolic", 16, "mp-tight"));
    auto* words = column(2);
    words->set_hexpand(true);
    words->append(*wrapped(notice.heading, {"mp-strong"}));
    auto* line = wrapped("", {"mp-small-text", "mp-muted"});
    line->set_name("notice-line");
    words->append(*line);
    box.append(*words);
    if (!notice.button.empty()) {
        box.append(*button(notice.button, [this, fix = notice.fix] {
            soon([this, fix] {
                if (fix == model_card::Notice::Fix::GetVulkan) controller_.get_vulkan_engine();
                else if (fix == model_card::Notice::Fix::UpdateEngine) controller_.update_runtime();
                else if (fix == model_card::Notice::Fix::OpenReleases) updates::open("https://github.com/ggml-org/llama.cpp/releases");
                else controller_.check_engine();
            });
        }, true));
    }
    accessible(box, notice.heading + ". " + notice.text);
    update_notice(box, notice);
}

void ModelsPage::update_notice(Gtk::Box& box, const model_card::Notice& notice) {
    const std::string& busy = controller_.engine_busy();
    for (Gtk::Widget* child = box.get_first_child(); child; child = child->get_next_sibling()) {
        if (auto* fix = dynamic_cast<Gtk::Button*>(child)) fix->set_sensitive(busy.empty());
        auto* line = child->get_last_child();
        if (line && line->get_name() == "notice-line") {
            const std::string& text = busy.empty() ? notice.text : busy;
            say(static_cast<Gtk::Label&>(*line), text);
            line->set_visible(!text.empty());
        }
    }
}

Gtk::Box* ModelsPage::engine_progress(Gtk::Label*& words, SegmentBar*& bar) {
    auto* box = column(7);
    auto* line = row(8);
    words = label("", {"mp-strong", "mp-13"});
    line->append(*words);
    // The build in use stays until the new one is here.
    if (!controller_.runtime_path.empty()) {
        auto* note = clipped("Your models keep working", {"mp-note"});
        note->set_hexpand(true);
        note->set_xalign(1);
        line->append(*note);
    }
    box->append(*line);
    bar = Gtk::make_managed<SegmentBar>(5);
    box->append(*bar);
    update_engine_progress(words, bar);
    return box;
}

void ModelsPage::update_engine_progress(Gtk::Label* words, SegmentBar* bar) {
    // The bar says how much; the bytes in the words are left out.
    const std::string& busy = controller_.engine_busy();
    if (words) say(*words, busy.substr(0, busy.find(" · ")));
    if (bar) bar->set_parts({{controller_.engine_fraction, "accent_bg_color"}});
}

// ---- the panels ----------------------------------------------------------------------------------------------------

void ModelsPage::build_panels(Gtk::Box& body) {
    panels_.set_homogeneous(true);
    auto panel = [this] {
        auto* box = column(14, {"mp-card", "mp-panel"});
        box->set_hexpand(true);
        panels_.append(*box);
        return box;
    };
    auto to = [this](const char* words, const char* page) { return link(words, [this, page = std::string(page)] { soon([this, page] { show_page(page); }); }); };
    {
        auto* files = panel();
        files_line_.set_xalign(0);
        files_line_.add_css_class("mp-note");
        auto* head = panel_head("folder-symbolic", "Files", files_line_);
        auto* add = button("", [this] { choose_folder(false); });
        auto* words = row(8);
        words->append(*icon("list-add-symbolic", 14));
        words->append(*label("Add folder"));
        add->set_child(*words);
        accessible(*add, "Add folder");
        head->append(*add);
        files->append(*head);
        files->append(files_part_);
        files->append(*panel_foot(disk_line_, *to("All files and folders", "files")));
    }
    {
        auto* engine = panel();
        auto* head = panel_head("application-x-executable-symbolic", "Engine", *label("What runs your models", {"mp-note"}));
        engine_beside_.set_valign(Gtk::Align::CENTER);
        // As tall as a button, so the panel keeps its height while something installs.
        engine_beside_.set_size_request(-1, 30);
        engine_beside_.set_spacing(7);
        head->append(engine_beside_);
        engine->append(*head);
        engine->append(engine_part_);
        engine->append(*panel_foot(checked_line_, *to("Engines, connections and log", "engine")));
    }
    // As high as the taller one needs, not as high as the page.
    panels_.set_vexpand(false);
    body.append(panels_);
}

void ModelsPage::refresh_panels() {
    refresh_files_panel();
    refresh_engine_panel();
}

void ModelsPage::refresh_files_panel() {
    Controller& c = controller_;
    const model_panels::Held all = model_panels::held(c.local_models, c.companions);
    const bool looking = all.models == 0 && c.scanning_models();
    const model_panels::Disk disk = c.download_disk();
    say(files_line_, model_panels::files_line(all, looking));
    say(disk_line_, disk.foot);

    // One that stopped comes first, then the one that moves, then what is paused.
    const std::vector<UnfinishedDownload> waiting = downloads::in_list_order(c.paused_downloads);
    const UnfinishedDownload* first = !waiting.empty() && (!c.download || !waiting.front().problem.empty()) ? &waiting.front() : nullptr;
    const size_t others = waiting.size() + (c.download ? 1 : 0) - (first || c.download ? 1 : 0);
    const bool elsewhere = first && first->running(), stopped = first && !elsewhere && !first->problem.empty();

    std::vector<ModelRow> rows;
    std::vector<std::string> paths;
    if (disk.title.empty()) {
        const model_card::Room room = c.room();
        std::vector<model_panels::Choice> choices;
        std::map<std::string, ModelRow> about;
        for (const LocalModel& model : c.local_models) {
            if (!model.startable() || c.companions.count(model.path) || model.path == selected_ || c.pick_state(model.path).kind != Controller::PickState::Kind::Selectable) continue;
            const ModelRow& one = about[model.path] = row_for(c, model, room);
            choices.push_back({model.path, one.context, static_cast<double>(model.bytes)});
        }
        for (const model_panels::Choice& choice : model_panels::to_choose(std::move(choices), selected_)) {
            rows.push_back(about[choice.path]);
            paths.push_back(choice.path);
        }
    }

    std::string print = (first ? first->key() + (elsewhere ? "|elsewhere" : "|" + first->problem) : c.download ? c.download->key + (c.download->note.empty() ? "" : "|note") : "") + "|" + std::to_string(others) + (disk.title.empty() ? "" : "|disk") + (all.models ? "" : looking ? "|looking" : "|none");
    for (size_t i = 0; i < rows.size(); i++) print += "|" + paths[i] + rows[i].fit + rows[i].size;
    if (print != files_part_shown_) {
        files_part_shown_ = print;
        panel_bar_ = nullptr;
        panel_line_ = panel_note_ = disk_title_ = disk_text_ = nullptr;
        clear(files_part_);
        if (first || c.download) {
            const std::string name = model_card::display_name(coming_model(first ? first->key() : c.download->key));
            auto* line = row(12);
            auto* words = column(7);
            words->set_hexpand(true);
            words->set_valign(Gtk::Align::CENTER);
            auto* top = row(12);
            auto* title = clipped(name, {"mp-strong", "mp-13"});
            title->set_hexpand(true);
            top->append(*title);
            panel_line_ = label("", {"mp-note"});
            top->append(*panel_line_);
            words->append(*top);
            panel_bar_ = Gtk::make_managed<SegmentBar>(5);
            words->append(*panel_bar_);
            if (stopped) words->append(*wrapped(first->problem, {"mp-small-text", "mp-tight"}));
            if (elsewhere) words->append(*wrapped("Downloading in another Mason window", {"mp-note"}));
            if (!first && !c.download->note.empty()) {
                panel_note_ = wrapped(c.download->note, {"mp-note"});
                words->append(*panel_note_);
            }
            if (others > 0) words->append(*label("and " + std::to_string(others) + " more", {"mp-note"}));
            line->append(*words);
            if (first && !elsewhere) {
                auto* again = button(stopped ? "Retry" : "Resume", [this, key = first->key()] { soon([this, key] { controller_.resume_download(key); }); });
                accessible(*again, (stopped ? "Retry " : "Resume ") + name);
                line->append(*again);
            }
            files_part_.append(*line);
        }
        if (!disk.title.empty()) {
            disk_text_ = wrapped(disk.text, {"mp-small-text", "mp-muted"});
            auto* box = notice_box(disk.title, *disk_text_, *button("Free up space", [this] {
                soon([this] {
                    folder_.clear();
                    show_page("files");
                });
            }), true);
            disk_title_ = static_cast<Gtk::Label*>(disk_text_->get_prev_sibling());
            files_part_.append(*box);
        }
        if (all.models == 0 && !looking) {
            auto* line = row(14);
            auto* words = wrapped("Get one that fits this computer, or add a folder you already have.", {"mp-13", "mp-muted"});
            words->set_hexpand(true);
            line->append(*words);
            line->append(*button("Find a model", [this] { soon([this] { show_page("discover"); }); }, true));
            files_part_.append(*line);
        }
        if (!rows.empty()) {
            auto* list = column(4);
            for (size_t i = 0; i < rows.size(); i++) {
                auto* line = row(12);
                line->set_size_request(-1, 38);
                auto* words = column(0);
                words->set_hexpand(true);
                words->set_valign(Gtk::Align::CENTER);
                auto* name = clipped(rows[i].name, {"mp-strong", "mp-13"});
                name->set_tooltip_text(rows[i].name + (rows[i].quant.empty() ? "" : " " + rows[i].quant));
                words->append(*name);
                auto* fit = row(6);
                auto* dot = Gtk::make_managed<Gtk::Box>();
                dot->add_css_class("mp-dot");
                dot->add_css_class(tone_class(rows[i].tone));
                dot->set_valign(Gtk::Align::CENTER);
                fit->append(*dot);
                fit->append(*clipped(rows[i].fit, {"mp-note"}));
                words->append(*fit);
                line->append(*words);
                line->append(*label(rows[i].size, {"mp-note"}));
                // It goes on the card, and nothing loads.
                auto* choose = button("Choose", [this, path = paths[i]] {
                    soon([this, path] {
                        select(path);
                        if (auto* scroll = dynamic_cast<Gtk::ScrolledWindow*>(card_.get_ancestor(GTK_TYPE_SCROLLED_WINDOW))) scroll->get_vadjustment()->set_value(0);
                    });
                });
                choose->add_css_class("mp-small-button");
                accessible(*choose, join(std::vector<std::string>{"Choose", rows[i].name, rows[i].quant}, " "));
                line->append(*choose);
                list->append(*line);
            }
            files_part_.append(*list);
        }
        files_part_.set_visible(files_part_.get_first_child() != nullptr);
    }
    if (panel_line_) {
        const int64_t done = first ? first->done() : 0, total = first ? first->total() : 0;
        say(*panel_line_, first ? bytes_of(done, total) : progress_text(*c.download, false));
        panel_bar_->set_parts({{first ? total > 0 ? static_cast<double>(done) / static_cast<double>(total) : 0 : c.download->fraction, stopped ? "mason_fit_tight" : "accent_bg_color"}});
    }
    if (panel_note_) say(*panel_note_, c.download->note);
    if (disk_title_) say(*disk_title_, disk.title), say(*disk_text_, disk.text);
}

void ModelsPage::refresh_engine_panel() {
    Controller& c = controller_;
    // Asked once, when the panel is first shown.
    if (python_state_.empty()) check_python();
    if (!c.servers_known && !c.scanning_models()) c.look_for_servers();

    const model_panels::Engine engine = c.engine_state();
    say(checked_line_, model_panels::checked_text(c.runtime_path, c.runtime_checked_at));

    const Beside beside = model_panels::engine_beside(engine);
    const std::string beside_print = std::to_string(static_cast<int>(beside));
    if (beside_print != engine_beside_shown_) {
        engine_beside_shown_ = beside_print;
        clear(engine_beside_);
        if (beside == Beside::Cancel) engine_beside_.append(*button("Cancel", [this] { controller_.cancel_engine(); }));
        else if (beside != Beside::None) {
            const char* tone = beside == Beside::Slow ? "mp-tight" : "mp-good";
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("mp-dot");
            dot->add_css_class(tone);
            dot->set_valign(Gtk::Align::CENTER);
            engine_beside_.append(*dot);
            engine_beside_.append(*label(beside == Beside::Slow ? "Slow" : "Working", {"mp-13", tone}));
        }
    }

    const model_panels::Notice kind = model_panels::engine_notice(engine);
    const std::optional<model_card::Notice> problem = kind == model_panels::Notice::Graphics ? model_panels::graphics_notice(c.memory) : std::nullopt;
    const std::string graphics = !c.memory_read && !c.memory.usable() ? "" : problem || !c.memory.gpu ? "Processor only" : short_device_name(c.memory.device) + (engine.installed ? ", in use" : "");
    const bool python = starts_with(python_state_, "●"), python_known = !python_state_.empty();
    std::vector<std::string> names;
    for (const RunningServer& server : c.servers) {
        const std::string name = server.name.empty() ? "Local server" : server.name;
        if (!c.loaded().find(server.endpoint) && std::find(names.begin(), names.end(), name) == names.end()) names.push_back(name);
    }
    const std::string servers = !names.empty() ? join(names, ", ") : c.servers_looking || !c.servers_known ? "Looking…" : "None found";
    const std::string facts = model_panels::engine_facts(c.runtime_path, c.runtime_update, c.runtime_checked_at);

    const std::string print = std::to_string(static_cast<int>(kind)) + "|" + (problem ? problem->heading + problem->text : "") + "|" + (c.runtime_update ? c.runtime_update->tag : "") + "|" + facts + "|" + graphics + "|" +
                              (python_known ? python ? "ready" : "not" : "") + "|" + servers;
    if (print != engine_part_shown_) {
        engine_part_shown_ = print;
        engine_bar_ = nullptr;
        engine_work_ = nullptr;
        engine_notice_ = nullptr;
        clear(engine_part_);
        switch (kind) {
            case model_panels::Notice::Graphics:
                engine_notice_ = row(12, {"mp-notice"});
                fill_notice(*engine_notice_, *problem);
                engine_part_.append(*engine_notice_);
                break;
            case model_panels::Notice::Working: engine_part_.append(*engine_progress(engine_work_, engine_bar_)); break;
            case model_panels::Notice::SetUp:
                engine_part_.append(*notice_box("llama.cpp isn't set up", *label("It runs GGUF files.", {"mp-note"}), *button("Set up", [this] { soon([this] { controller_.install_runtime(); }); }, true), false));
                break;
            case model_panels::Notice::Update: {
                auto* under = row(10);
                under->append(*clipped("You have " + model_panels::engine_build(c.runtime_path), {"mp-note"}));
                under->append(*link("Release notes", [page = c.runtime_update->page] { updates::open(page); }));
                engine_part_.append(*notice_box("llama.cpp " + c.runtime_update->tag + " is out", *under, *button("Update", [this] { soon([this] { controller_.update_runtime(); }); }, true), false));
                break;
            }
            case model_panels::Notice::None: break;
        }
        auto* rows = column(0);
        if (engine.installed && (kind == model_panels::Notice::None || kind == model_panels::Notice::Graphics)) rows->append(*fact("llama.cpp", facts));
        if (!graphics.empty()) rows->append(*fact("Graphics", graphics));
        rows->append(*fact("Transformers", !python_known ? "Checking…" : python ? "Ready" : "Not set up", python_known && !python ? link("Set up", [this] { soon([this] { show_page("engine"); }); }) : nullptr));
        rows->append(*fact("Other servers on this computer", servers, servers == "None found" ? link("Look again", [this] { soon([this] { controller_.look_for_servers(); }); }) : nullptr));
        engine_part_.append(*rows);
    }
    if (engine_notice_ && problem) update_notice(*engine_notice_, *problem);
    if (engine_work_) update_engine_progress(engine_work_, engine_bar_);
}

}  // namespace mason::app
