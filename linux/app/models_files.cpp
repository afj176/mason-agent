// Models › Files (docs/design/models-page.md): where the files are, every file Mason found, and the
// downloads on their way. A file Mason can't run stays in the list and says why.
#include "models_page.hpp"

#include <cmath>

#include "models_parts.hpp"

namespace mason::app {

using namespace parts;

namespace {

void soon(std::function<void()> work) { Glib::signal_idle().connect_once(std::move(work)); }

/// The table's columns in hundredths of its width: Model, Reads images, Context that fits, Coding test, Size.
constexpr int kColumns[] = {36, 17, 17, 14, 16};

Gtk::Grid* table_line(const char* css, const std::vector<Gtk::Widget*>& cells) {
    auto* grid = Gtk::make_managed<Gtk::Grid>();
    grid->set_column_homogeneous(true);
    grid->add_css_class(css);
    int at = 0;
    for (size_t i = 0; i < cells.size(); i++) {
        cells[i]->set_valign(Gtk::Align::CENTER);
        cells[i]->set_vexpand(true);
        grid->attach(*cells[i], at, 0, kColumns[i]);
        at += kColumns[i];
    }
    grid->set_vexpand(false);
    return grid;
}

/// "just now", "2 minutes ago", "3 hours ago".
std::string ago(std::time_t at) {
    const long minutes = std::lround(std::difftime(std::time(nullptr), at) / 60);
    if (minutes < 1) return "just now";
    auto count = [](long n, const char* unit) { return std::to_string(n) + " " + unit + (n == 1 ? " ago" : "s ago"); };
    if (minutes < 60) return count(minutes, "minute");
    if (minutes < 24 * 60) return count(minutes / 60, "hour");
    return count(minutes / (24 * 60), "day");
}

std::string speed_text(double bytes_per_second) {
    if (bytes_per_second >= 1048576.0) return std::to_string(std::lround(bytes_per_second / 1048576.0)) + " MB/s";
    return std::to_string(std::lround(bytes_per_second / 1024.0)) + " KB/s";
}

GtkWindow* window_of(Gtk::Widget& widget) {
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(widget.gobj()));
    return root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr;
}

}  // namespace

std::string bytes_of(int64_t done, int64_t total) {
    // Both in the unit of the whole: "205 of 819 MB".
    const std::string whole = models_view::gb_text(static_cast<double>(total));
    if (!ends_with(whole, "MB")) return models_view::gb_number(static_cast<double>(done)) + " of " + whole;
    const std::string part = models_view::gb_text(static_cast<double>(done));
    return part.substr(0, part.find(' ')) + " of " + whole;
}

std::string progress_text(const DownloadState& state, bool speed) {
    std::string text = bytes_of(state.done, state.total);
    if (state.pausing) return text + " · Pausing…";
    if (speed && state.bytes_per_second > 0) text += " · " + speed_text(state.bytes_per_second);
    if (state.seconds_left >= 0) text += " · " + (state.seconds_left < 90 ? std::to_string(std::lround(state.seconds_left)) + " s left" : std::to_string(std::lround(state.seconds_left / 60)) + " min left");
    return text;
}

void ModelsPage::build_files(Gtk::Box& body) {
    filter_.set_placeholder_text("Filter");
    filter_.add_css_class("mp-find");
    filter_.set_size_request(200, -1);
    filter_.set_valign(Gtk::Align::CENTER);
    accessible(filter_, "Filter the files");
    filter_.signal_changed().connect([this] { soon([this] { if (page_ == "files") refresh_files(); }); });
    files_tools_.append(filter_);
    auto* add = button("", [this] { choose_folder(false); });
    auto* words = row(8);
    auto* plus = Gtk::make_managed<Gtk::Image>();
    plus->set_from_icon_name("list-add-symbolic");
    words->append(*plus);
    words->append(*label("Add folder"));
    add->set_child(*words);
    accessible(*add, "Add folder");
    files_tools_.append(*add);
    body.append(*(tabs_["files"] = Gtk::make_managed<ModelsTabs>(controller_, "files", [this](const std::string& name) { show_page(name); }, &files_tools_)));

    auto* sides = row(28);
    folders_.set_size_request(280, -1);
    folders_.set_hexpand(false);
    folders_.set_valign(Gtk::Align::START);
    build_folders();
    sides->append(folders_);
    auto* right = column(0);
    right->set_hexpand(true);
    right->append(files_);
    sides->append(*right);
    body.append(*sides);
}

/// Under the folders: where downloads go, the usual places and Check again. They stay the same widgets.
void ModelsPage::build_folders() {
    folders_.append(folder_list_);
    auto section = [&](Gtk::Box* box) {
        box->set_margin_start(12);
        box->set_margin_end(12);
        box->set_margin_top(18);
        folders_.append(*box);
        return box;
    };
    auto quiet = [](Gtk::Label& line, const char* css) -> Gtk::Label& {
        line.set_xalign(0);
        line.set_wrap(true);
        line.set_wrap_mode(Pango::WrapMode::WORD_CHAR);
        // The words fill the column, and never make it wider.
        line.set_max_width_chars(1);
        line.set_hexpand(true);
        line.add_css_class("mp-small-text");
        line.add_css_class(css);
        return line;
    };
    auto* downloads = section(column(3));
    downloads->append(*label("New downloads go to", {"mp-strong"}));
    downloads->append(quiet(destination_, "mp-muted"));
    auto* where = link("Change", [this] { choose_folder(true); });
    where->add_css_class("mp-link-13");
    where->set_halign(Gtk::Align::START);
    where->set_margin_top(3);
    accessible(*where, "Change where new downloads go");
    downloads->append(*where);

    auto* places = section(row(12));
    auto* said = column(3);
    said->set_hexpand(true);
    auto* usual = wrapped("Also look in the usual places", {"mp-strong"});
    usual->set_max_width_chars(1);
    usual->set_hexpand(true);
    said->append(*usual);
    said->append(quiet(places_, "mp-muted"));
    said->append(quiet(places_note_, "mp-muted"));
    places->append(*said);
    usual_.set_valign(Gtk::Align::CENTER);
    accessible(usual_, "Also look in the usual places");
    usual_.property_active().signal_changed().connect([this] {
        const bool on = usual_.get_active();
        if (on != Preferences::load().include_common) soon([this, on] { change_folders("common", on ? "on" : "off"); });
    });
    places->append(usual_);

    auto* look = section(row(10));
    look->append(quiet(looked_, "mp-muted"));
    // The link stands right after it.
    looked_.set_hexpand(false);
    looked_.set_max_width_chars(-1);
    again_ = link("Check again", [this] { controller_.refresh_models(); });
    again_->add_css_class("mp-link-13");
    look->append(*again_);
}

void ModelsPage::refresh_files() {
    Controller& c = controller_;
    const std::vector<ModelFolder> folders = model_folders();
    fill_folders(folders);
    // The table is made again when a file, its fit or its test changed; the folders beside it stay.
    std::string print = folder_ + "|" + to_lower(trim(filter_.get_text())) + "|" + (c.local_models.empty() && c.scanning_models() ? "scanning" : "") + "|" + c.testing_path + c.testing_status + "|" + c.starting_path + "|" + c.runtime_path;
    for (const ModelFolder& folder : folders) print += "|" + folder.name + folder.path.string();
    const model_card::Room room = c.room();
    for (const LocalModel& model : c.local_models) {
        print += "|" + model.path + std::to_string(model.bytes);
        if (model.startable()) {
            const ModelRow row = row_for(c, model, room);
            print += row.status + row.fit;
        }
    }
    std::error_code failure;
    const auto records = fs::last_write_time(data_home() / records::kFile, failure);
    if (!failure) print += "|" + std::to_string(records.time_since_epoch().count());
    if (print != files_shown_) {
        files_shown_ = print;
        fill_files(folders);
    }
    fill_downloads();
}

void ModelsPage::fill_folders(const std::vector<ModelFolder>& folders) {
    Controller& c = controller_;
    struct Entry {
        std::string name, path, line;
    };
    std::vector<Entry> entries{{"All models", "", model_panels::held(c.local_models, c.companions).text()}};
    size_t usual = 0;
    for (const ModelFolder& folder : folders) {
        const model_panels::Held held = model_panels::held(c.local_models, c.companions, folder.path);
        // The usual places are one switch below; one that has models is a folder to open too.
        if (folder.kind == ModelFolder::Kind::Usual) {
            usual += held.models;
            if (held.models == 0) continue;
        }
        entries.push_back({folder.name, folder.path.string(), fs::exists(folder.path) ? held.text() : "This folder isn't there now"});
    }
    std::string print = folder_;
    for (const Entry& entry : entries) print += "|" + entry.name + "|" + entry.path + "|" + entry.line;
    if (print != folders_shown_) {
        folders_shown_ = print;
        clear(folder_list_);
        for (const Entry& entry : entries) {
            auto* line = row(13);
            auto* icon = Gtk::make_managed<Gtk::Image>();
            icon->set_from_icon_name("folder-symbolic");
            icon->add_css_class("mp-muted");
            line->append(*icon);
            auto* words = column(1);
            words->set_hexpand(true);
            auto* title = label(entry.name, {"mp-strong"});
            title->set_ellipsize(Pango::EllipsizeMode::MIDDLE);
            words->append(*title);
            words->append(*label(entry.line, {"mp-small-text", "mp-muted"}));
            line->append(*words);
            auto* button = Gtk::make_managed<Gtk::Button>();
            button->set_child(*line);
            button->add_css_class("mp-folder");
            if (folder_ == entry.path) button->add_css_class("mp-chosen");
            if (!entry.path.empty()) button->set_tooltip_text(entry.path);
            accessible(*button, entry.name + ", " + entry.line);
            button->signal_clicked().connect([this, path = entry.path] {
                soon([this, path] {
                    folder_ = path;
                    refresh_files();
                });
            });
            folder_list_.append(*button);
        }
    }

    // What is under them only changes its words.
    const fs::path destination = download_folder();
    const std::string home = home_dir();
    const std::string place = destination == data_home() / "Models" ? "Mason's folder" : starts_with(destination.string(), home + "/") ? "~" + destination.string().substr(home.size()) : destination.string();
    const double free = model_panels::free_bytes(destination);
    destination_.set_text(place + (free < 0 ? "" : " · " + models_view::gb_text(free) + " free on this disk"));
    const bool common = Preferences::load().include_common;
    places_.set_text(usual_places());
    places_note_.set_text("Nothing found there yet.");
    places_note_.set_visible(common && usual == 0 && !c.scanning_models());
    if (usual_.get_active() != common) usual_.set_active(common);
    looked_.set_text(c.scanning_models() ? "Looking…" : c.models_checked_at ? "Checked " + ago(c.models_checked_at) : "");
    again_->set_sensitive(!c.scanning_models());
}

void ModelsPage::fill_files(const std::vector<ModelFolder>& folders) {
    Controller& c = controller_;
    if (downloads_.get_parent()) static_cast<Gtk::Box*>(downloads_.get_parent())->remove(downloads_);
    clear(files_);
    const auto folder = std::find_if(folders.begin(), folders.end(), [&](const ModelFolder& item) { return item.path == folder_; });
    const bool all = folder_.empty() || folder == folders.end();
    if (all) folder_.clear();
    auto* head = row(8);
    auto* words = column(3);
    words->set_hexpand(true);
    words->append(*clipped(all ? "All models" : folder->name, {"mp-h2"}));
    auto* where = clipped(all ? "Every model Mason found. Files stay where they are." : folder_, {"mp-small-text", "mp-muted"});
    words->append(*where);
    head->append(*words);
    if (!all) {
        if (folder->kind == ModelFolder::Kind::Added || folder->kind == ModelFolder::Kind::Earlier) {
            head->append(*button("Stop looking here", [this, path = folder_] { soon([this, path] { change_folders("remove", path); }); }));
        }
        head->append(*button("Show in Files", [this, path = folder_] { show_in_folder(path); }));
    }
    files_.append(*head);
    files_.append(downloads_);

    const std::string text = trim(filter_.get_text());
    std::vector<const LocalModel*> shown;
    size_t beside = 0;
    double beside_bytes = 0;
    for (const LocalModel& model : c.local_models) {
        if (!all && !in_folder(model, folder_)) continue;
        // A vision companion belongs to the model it loads with; the line under the list counts them.
        if (c.companions.count(model.path)) {
            beside++;
            beside_bytes += static_cast<double>(model.bytes);
            continue;
        }
        if (contains_ci(model.name + " " + model.repository() + " " + model.role_label(), text)) shown.push_back(&model);
    }
    auto* headings = table_line("mp-table-head", {label("Model"), label("Reads images"), label("Context that fits"), label("Coding test"), label("Size")});
    headings->set_margin_top(12);
    files_.append(*headings);
    const model_card::Room room = c.room();
    const std::map<std::string, ModelRecord> records = records::load();
    for (const LocalModel* model : shown) files_.append(*file_row(*model, room, records));
    if (shown.empty()) {
        auto* none = wrapped(!text.empty() ? "Nothing here matches that." : c.scanning_models() ? "Looking for models…" : all ? "No models yet. Find one in Discover, or add a folder that has some." : "No models in this folder.", {"mp-muted"});
        none->set_margin_top(16);
        none->set_margin_start(10);
        files_.append(*none);
    } else if (beside > 0 && text.empty()) {
        auto* line = wrapped(std::to_string(beside) + (beside == 1 ? " vision file loads with its model, " : " vision files load with their models, ") + models_view::gb_text(beside_bytes) + (beside == 1 ? "." : " together."), {"mp-note"});
        line->set_margin_top(12);
        line->set_margin_start(10);
        files_.append(*line);
    }
}

Gtk::Widget* ModelsPage::file_row(const LocalModel& model, const model_card::Room& room, const std::map<std::string, ModelRecord>& records) {
    Controller& c = controller_;
    const bool runs = model.startable();
    const ModelRow about = row_for(c, model, room);
    auto* name = column(0);
    auto* names = row(8);
    names->append(*clipped(about.name, {"mp-strong"}));
    if (!about.quant.empty()) names->append(*label(about.quant, {"mp-mono", "mp-muted"}));
    if (!about.status.empty()) names->append(*label(about.status, {"mp-small-text", about.status == "In use" ? "mp-good" : "mp-muted"}));
    name->append(*names);
    // Why a file can't run is said under its name, in full.
    if (!runs) {
        name->append(*wrapped(model.verdict() + (ends_with(model.verdict(), ".") ? "" : "."), {"mp-small-text", "mp-tight"}));
        name->set_margin_top(7);
        name->set_margin_bottom(7);
    }
    auto* fit = row(8);
    if (runs) {
        auto* dot = Gtk::make_managed<Gtk::Box>();
        dot->add_css_class("mp-dot");
        dot->add_css_class(tone_class(about.tone));
        dot->set_valign(Gtk::Align::CENTER);
        fit->append(*dot);
        fit->append(*clipped(about.fit, {"mp-muted"}));
    } else {
        fit->append(*label("Doesn't run here", {"mp-muted"}));
    }

    std::optional<models_view::TestRecord> result;
    if (const auto record = records.find(abilities::key_of_file(model.path)); record != records.end()) result = models_view::test_from_json(record->second.test);
    const std::string test = c.testing_path == model.path ? "Testing…" : model_card::coding_test(model, c.declared(model), result);
    auto* tested = clipped(test, {"mp-muted"});
    if (result && !result->failed_scenarios.empty()) tested->set_tooltip_text("Didn't pass: " + join(result->failed_scenarios, ", "));
    if (c.testing_path == model.path) tested->set_tooltip_text(c.testing_status);

    auto* size = row(4);
    auto* bytes = label(about.size, {"mp-muted"});
    bytes->set_hexpand(true);
    size->append(*bytes);
    auto* more = Gtk::make_managed<Gtk::MenuButton>();
    more->set_icon_name("view-more-horizontal-symbolic");
    more->add_css_class("mp-more");
    more->set_valign(Gtk::Align::CENTER);
    more->set_tooltip_text("More for " + about.name);
    accessible(*more, "More for " + about.name);
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    popover->set_has_arrow(false);
    popover->add_css_class("mp-menu");
    popover->set_halign(Gtk::Align::END);
    auto* list = column(2);
    list->set_size_request(180, -1);
    auto item = [&](const std::string& words, bool enabled, std::function<void()> action) {
        auto* entry = Gtk::make_managed<Gtk::Button>();
        entry->set_child(*label(words));
        entry->add_css_class("mp-menu-row");
        entry->set_sensitive(enabled);
        entry->signal_clicked().connect([popover, action = std::move(action)] {
            popover->popdown();
            soon(action);
        });
        list->append(*entry);
    };
    const bool free = c.testing_path.empty() && c.starting_path.empty() && !c.running;
    if (c.testing_path == model.path) item("Stop the coding test", true, [this] { controller_.cancel_test(); });
    else item("Run coding test", runs && free && c.pick_state(model.path).kind == Controller::PickState::Kind::Selectable, [this, model] { controller_.run_test(model); });
    item("Details", true, [this, model] { show_details(model); });
    item("Show in folder", true, [this, model] { show_in_folder(model.path); });
    item("Delete", !room.find(model.path) && c.starting_path != model.path, [this, model] { confirm_trash(model); });
    popover->set_child(*list);
    more->set_popover(*popover);
    size->append(*more);
    return table_line("mp-table-row", {name, label(runs ? model_card::reads_images(c.declared(model)) : "–", {"mp-muted"}), fit, tested, size});
}

// ---- downloads -----------------------------------------------------------------------------------------------------

void ModelsPage::fill_downloads() {
    Controller& c = controller_;
    std::string print = c.download ? c.download->key + (c.download->pausing ? "p" : "") : "";
    for (const UnfinishedDownload& item : c.paused_downloads) print += "|" + item.key() + (item.running() ? "r" : "") + item.problem + std::to_string(item.done());
    if (print == downloads_shown_) {
        // Only the bytes moved.
        if (c.download && download_bar_) {
            download_bar_->set_parts({{c.download->fraction, "accent_bg_color"}});
            download_line_->set_text(progress_text(*c.download));
        }
        return;
    }
    downloads_shown_ = print;
    download_bar_ = nullptr;
    download_line_ = nullptr;
    clear(downloads_);
    if (!c.download && c.paused_downloads.empty()) return;
    auto add = [&](const std::string& key, double fraction, const char* colour, const std::string& said, const char* tone, const std::string& problem, const std::vector<Gtk::Widget*>& actions) {
        auto* line = row(14, {"mp-card", "mp-download"});
        line->set_margin_top(12);
        auto* bear = pose_picture(pose::downloading, 44, "");
        bear->set_valign(Gtk::Align::CENTER);
        line->append(*bear);
        auto* words = column(7);
        words->set_hexpand(true);
        words->set_valign(Gtk::Align::CENTER);
        auto* top = row(12);
        const LocalModel model = coming_model(key);
        auto* names = row(8);
        names->set_hexpand(true);
        names->append(*clipped(model_card::display_name(model), {"mp-strong"}));
        if (const std::string quant = model_card::quant(model, nullptr); !quant.empty()) names->append(*label(quant, {"mp-mono", "mp-muted"}));
        top->append(*names);
        auto* text = label(said, {"mp-small-text", tone});
        top->append(*text);
        words->append(*top);
        auto* bar = Gtk::make_managed<SegmentBar>(5);
        bar->set_parts({{fraction, colour}});
        words->append(*bar);
        if (!problem.empty()) words->append(*wrapped(problem, {"mp-small-text", "mp-tight"}));
        line->append(*words);
        for (Gtk::Widget* action : actions) line->append(*action);
        downloads_.append(*line);
        return std::pair(bar, text);
    };
    if (c.download) {
        const DownloadState& state = *c.download;
        std::tie(download_bar_, download_line_) = add(state.key, state.fraction, "accent_bg_color", progress_text(state), "mp-muted", "",
            {button("Pause", [this] { controller_.pause_download(); }, false, !state.pausing), button("Cancel", [this, key = state.key] { controller_.cancel_download(key); })});
    }
    // One that stopped by itself says why, with Retry.
    for (const UnfinishedDownload& item : downloads::in_list_order(c.paused_downloads)) {
        const int64_t done = item.done(), total = item.total();
        const bool stopped = !item.problem.empty();
        const std::string key = item.key();
        std::vector<Gtk::Widget*> actions;
        if (!item.running()) actions.push_back(button(stopped ? "Retry" : "Resume", [this, key] { controller_.resume_download(key); }));
        actions.push_back(button("Cancel", [this, key] { controller_.cancel_download(key); }));
        add(key, total > 0 ? static_cast<double>(done) / static_cast<double>(total) : 0, stopped ? "mason_fit_tight" : "mason_muted",
            bytes_of(done, total) + (item.running() ? " · Downloading in another Mason window" : stopped ? " · Stopped" : " · Paused"), stopped ? "mp-tight" : "mp-muted", stopped ? item.problem : "", actions);
    }
}

// ---- what can be done ----------------------------------------------------------------------------------------------

void ModelsPage::change_folders(const std::string& action, const std::string& value) {
    try {
        change_model_folder(action, value);
        if (action == "remove") folder_.clear();
        controller_.refresh_models();
    } catch (const std::exception& error) {
        controller_.notice.emit(error.what());
    }
    refresh();
}

void ModelsPage::choose_folder(bool destination) {
    GtkFileDialog* dialog = gtk_file_dialog_new();
    gtk_file_dialog_set_title(dialog, destination ? "Choose where new downloads go" : "Add a folder that has models");
    struct Request {
        ModelsPage* page;
        std::shared_ptr<bool> alive;
        bool destination;
    };
    gtk_file_dialog_select_folder(dialog, window_of(*this), nullptr, +[](GObject* source, GAsyncResult* result, gpointer data) {
        std::unique_ptr<Request> request(static_cast<Request*>(data));
        GError* error = nullptr;
        GFile* file = gtk_file_dialog_select_folder_finish(GTK_FILE_DIALOG(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
        if (!file) return;
        char* path = g_file_get_path(file);
        g_object_unref(file);
        if (!path) return;
        const std::string chosen = path;
        g_free(path);
        if (*request->alive) request->page->change_folders(request->destination ? "downloads" : "add", chosen);
    }, new Request{this, alive_, destination});
}

void ModelsPage::show_in_folder(const std::string& path) {
    GFile* file = g_file_new_for_path(path.c_str());
    GtkFileLauncher* launcher = gtk_file_launcher_new(file);
    g_object_unref(file);
    auto finished = +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_open_containing_folder_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    };
    auto opened = +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_launch_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    };
    // A folder is opened; a file is shown in its folder.
    std::error_code failure;
    if (path == folder_ && fs::is_directory(path, failure)) gtk_file_launcher_launch(launcher, window_of(*this), nullptr, opened, nullptr);
    else gtk_file_launcher_open_containing_folder(launcher, window_of(*this), nullptr, finished, nullptr);
}

void ModelsPage::show_details(const LocalModel& model) {
    const DeclaredAbilities& declared = controller_.declared(model);
    const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
    std::vector<std::string> lines = {model.path};
    const size_t files = model.transformers ? 1 : gguf_parts(model.path).size();
    lines.push_back(models_view::gb_text(static_cast<double>(model.bytes)) + (files > 1 ? " in " + std::to_string(files) + " files" : ""));
    if (!model.startable()) lines.push_back(model.verdict());
    const auto profile = controller_.profiles.find(model.path);
    if (profile != controller_.profiles.end()) {
        if (profile->second.context_declared) lines.push_back("Longest context: " + context_label(profile->second.max_context));
        if (!profile->second.estimated()) lines.push_back("Mason can't estimate the memory it needs.");
        if (const std::string low = precision_warning(profile->second); !low.empty()) lines.push_back(low);
    }
    lines.push_back("");
    // What the file says, then what happened here.
    for (const models_view::AbilityRow& item : models_view::ability_rows(declared, record ? &*record : nullptr, profile == controller_.profiles.end() ? 0 : profile->second.max_context)) {
        lines.push_back(item.ability + ": " + item.declared + (item.proven.empty() ? "" : " · " + item.proven));
    }
    if (record) {
        if (const auto test = models_view::test_from_json(record->test)) {
            lines.push_back("");
            lines.push_back("Coding test: " + models_view::test_tests(*test) + " · " + models_view::test_finished(*test) + " · " + models_view::test_tools(*test) + " · " + models_view::test_speed(*test));
            if (!test->failed_scenarios.empty()) lines.push_back("Didn't pass: " + join(test->failed_scenarios, ", "));
        }
    }
    tell(model_card::display_name(model), join(lines, "\n"));
}

void ModelsPage::confirm_trash(const LocalModel& model) {
    confirm("Move " + model_card::display_name(model) + " to the Trash?", models_view::gb_text(static_cast<double>(model.bytes)) + " is freed when you empty the Trash. Mason stops listing it.", "Move to Trash", true,
            [this, model] { controller_.trash_model(model); });
}

}  // namespace mason::app
