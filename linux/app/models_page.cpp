#include <thread>
#include <unistd.h>
#include <gtkmm/cssprovider.h>
#include "window.hpp"
#include "abilities.hpp"
#include "updates.hpp"

namespace mason::app {

namespace {

/// A titled group of rows with a one-line explanation.
AdwPreferencesGroup* group(Gtk::Box& parent, const std::string& title, const std::string& description) {
    GtkWidget* widget = adw_preferences_group_new();
    adw_preferences_group_set_title(ADW_PREFERENCES_GROUP(widget), title.c_str());
    adw_preferences_group_set_description(ADW_PREFERENCES_GROUP(widget), description.c_str());
    gtk_box_append(parent.gobj(), widget);
    return ADW_PREFERENCES_GROUP(widget);
}

/// A row with a title, a subtitle and buttons at its end.
AdwActionRow* row(AdwPreferencesGroup* into, const std::string& title, const std::string& subtitle) {
    GtkWidget* widget = adw_action_row_new();
    adw_preferences_row_set_title(ADW_PREFERENCES_ROW(widget), Glib::Markup::escape_text(title).c_str());
    adw_action_row_set_subtitle(ADW_ACTION_ROW(widget), Glib::Markup::escape_text(subtitle).c_str());
    adw_action_row_set_subtitle_lines(ADW_ACTION_ROW(widget), 3);
    adw_preferences_group_add(into, widget);
    return ADW_ACTION_ROW(widget);
}

Gtk::Button* button(AdwActionRow* on, const std::string& label, bool enabled, std::function<void()> action, bool suggested = false) {
    auto* widget = Gtk::make_managed<Gtk::Button>(label);
    widget->set_valign(Gtk::Align::CENTER);
    widget->set_sensitive(enabled);
    if (suggested) widget->add_css_class("suggested-action");
    widget->signal_clicked().connect(std::move(action));
    adw_action_row_add_suffix(on, GTK_WIDGET(widget->gobj()));
    return widget;
}

void suffix_text(AdwActionRow* on, const std::string& text, const char* css_class = "dim-label") {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->add_css_class(css_class);
    label->set_valign(Gtk::Align::CENTER);
    adw_action_row_add_suffix(on, GTK_WIDGET(label->gobj()));
}

/// Runs `action` when the row is activated (clicked, or Enter on it).
void on_activated(AdwActionRow* row, std::function<void()> action) {
    gtk_list_box_row_set_activatable(GTK_LIST_BOX_ROW(row), TRUE);
    auto* holder = new std::function<void()>(std::move(action));
    g_signal_connect_data(row, "activated", G_CALLBACK(+[](AdwActionRow*, gpointer data) { (*static_cast<std::function<void()>*>(data))(); }), holder,
                          +[](gpointer data, GClosure*) { delete static_cast<std::function<void()>*>(data); }, GConnectFlags(0));
}

}  // namespace

ModelsPage::ModelsPage(Controller& controller) : Gtk::Box(Gtk::Orientation::VERTICAL), controller_(controller) {
    content_.set_margin(24);
    GtkWidget* clamp = adw_clamp_new();
    adw_clamp_set_maximum_size(ADW_CLAMP(clamp), 860);
    adw_clamp_set_child(ADW_CLAMP(clamp), GTK_WIDGET(content_.gobj()));
    gtk_scrolled_window_set_child(library_.gobj(), clamp);
    library_.set_policy(Gtk::PolicyType::NEVER, Gtk::PolicyType::AUTOMATIC);
    library_.set_vexpand(true);
    // The library, with one model's panel pushed over it when a model is chosen.
    navigation_ = ADW_NAVIGATION_VIEW(adw_navigation_view_new());
    AdwNavigationPage* library_page = adw_navigation_page_new(GTK_WIDGET(library_.gobj()), "Library");
    adw_navigation_page_set_tag(library_page, "library");
    adw_navigation_view_add(navigation_, library_page);
    gtk_widget_set_vexpand(GTK_WIDGET(navigation_), TRUE);
    gtk_box_append(gobj(), GTK_WIDGET(navigation_));
    g_signal_connect(navigation_, "popped", G_CALLBACK(+[](AdwNavigationView*, AdwNavigationPage* page, gpointer self) {
        auto* models = static_cast<ModelsPage*>(self);
        if (page != models->detail_page_) return;
        models->detail_page_ = nullptr;
        models->detail_model_.reset();
        models->detail_ = Detail{};
        models->detail_shown_.clear();
    }), this);
    search_.set_placeholder_text("Search Hugging Face, for example qwen coder");
    search_.set_hexpand(true);
    search_.signal_activate().connect([this] { controller_.search(search_.get_text()); });
    read_gpu();
    gpu_timer_ = Glib::signal_timeout().connect([this] {
        if (get_mapped()) read_gpu();
        return true;
    }, 2000);
    controller_.reload_asked.connect([this](const std::string& model, const std::string& build) { ask_reload(model, build); });
    static bool styled = false;
    if (!styled) {
        styled = true;
        // The llama.cpp card at the top of the page: a card (12 px radius, hairline, 12–14 px padding) with one accent button.
        auto provider = Gtk::CssProvider::create();
        provider->load_from_data(R"css(
.runtime-card { background: @card_bg_color; border: 1px solid alpha(@view_fg_color, 0.12); border-radius: 12px; padding: 12px 14px; }
.runtime-card-title { font-weight: 600; }
.runtime-card-body { font-size: 12px; color: alpha(@view_fg_color, 0.62); }
.runtime-card button { min-height: 28px; padding: 0 10px; font-size: 12px; border-radius: 6px; box-shadow: none; }
.runtime-card button.runtime-link { background: none; color: @accent_color; font-weight: normal; }
)css");
        Gtk::StyleProvider::add_provider_for_display(Gdk::Display::get_default(), provider, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
    }
}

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
    struct Request {
        Controller* controller;
        std::shared_ptr<bool> alive;
    };
    auto* request = new Request{&controller_, alive_};
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* asked = static_cast<Request*>(data);
        if (*asked->alive && std::string(response) == "reload") asked->controller->reload_on_new_runtime();
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(heading.c_str(), nullptr);
    adw_alert_dialog_add_responses(ADW_ALERT_DIALOG(dialog), "later", "Later", "reload", "Reload", nullptr);
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "reload", ADW_RESPONSE_SUGGESTED);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "reload");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "later");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(gobj()));
    GtkWidget* dialog = adw_message_dialog_new(root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr, heading.c_str(), nullptr);
    adw_message_dialog_add_responses(ADW_MESSAGE_DIALOG(dialog), "later", "Later", "reload", "Reload", nullptr);
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "reload", ADW_RESPONSE_SUGGESTED);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "reload");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "later");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

ModelsPage::~ModelsPage() {
    *alive_ = false;
    gpu_timer_.disconnect();
}

/// Takes a reading on another thread, since the driver's tool can take a moment, and shows it when it is back.
void ModelsPage::read_gpu() {
    if (gpu_reading_) return;
    gpu_reading_ = true;
    const std::shared_ptr<bool> alive = alive_;
    std::thread([this, alive] {
        GpuSample sample = gpu::read();
        MemoryReading memory = read_memory();
        Glib::signal_idle().connect_once([this, alive, sample = std::move(sample), memory = std::move(memory)] {
            if (!*alive) return;
            gpu_reading_ = false;
            memory_ = memory;
            update_local_rows();
            update_detail();
            const bool same_shape = sample.adapters.size() == gpu_.adapters.size() && sample.adapters.size() == gpu_rows_.size() && !sample.adapters.empty();
            gpu_ = sample;
            if (same_shape) {
                for (size_t i = 0; i < gpu_rows_.size(); i++) adw_action_row_set_subtitle(gpu_rows_[i], gpu::describe(gpu_.adapters[i]).c_str());
            } else {
                // A different number of processors, or the first reading: the page is laid out again.
                shown_.clear();
                refresh();
            }
        });
    }).detach();
}

std::string ModelsPage::local_subtitle(const LocalModel& model) const {
    // A card that declares a specialty names it first ("OCR · reads images"); the header reading is cached by the scan.
    const DeclaredAbilities declared = abilities::known(model);
    const std::string specialty = abilities::card_specialty(declared).empty() ? "" : abilities::role_label(model, declared) + " \u00b7 ";
    std::string text = specialty + model.verdict() + (model.role() == "vision" ? " · + companion file" : "") + "\n" + byte_text(model.bytes) + " · " + model.source;
    if (model.role() == "projector" || !memory_.usable()) return text;
    // A model that is starting or running is already in the free memory reading, so its fit is not judged against it.
    if (const Controller::PickState pick = controller_.pick_state(model.path); pick.kind != Controller::PickState::Kind::Selectable) return pick.text + "\n" + text;
    if (controller_.starting_path == model.path) return text + " · starting";
    if (controller_.server() && controller_.server()->model.path == model.path) return text + " · running";
    const auto profile = controller_.profiles.find(model.path);
    if (profile == controller_.profiles.end()) return text;
    const FitSummary fit = summarize_fit(model, profile->second, memory_);
    return text + " · " + (model.startable() ? "GPU fit: " : "") + fit.note;
}

void ModelsPage::update_local_rows() {
    for (const auto& [line, model] : local_rows_) adw_action_row_set_subtitle(line, Glib::Markup::escape_text(local_subtitle(model)).c_str());
    if (local_group_) {
        adw_preferences_group_set_description(local_group_, ("Every model file found is listed with what the agent can do with it. Choose one to see the memory it needs at each context length." +
                                                             (memory_.usable() ? " " + memory_.label() + "." : std::string())).c_str());
    }
}

void ModelsPage::refresh() {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();

    // The open model panel: rebuilt when what it offers changes, else brought up to date in place.
    if (detail_model_) {
        const bool listed = std::any_of(c.local_models.begin(), c.local_models.end(), [&](const LocalModel& m) { return m.path == detail_model_->path; });
        if (!listed && c.starting_path != detail_model_->path && c.model_busy.empty()) {
            adw_navigation_view_pop(navigation_);
        } else {
            const std::string fingerprint = detail_model_->path + "|" + (detail_running() ? "running" : "") + "|" + (c.starting_path == detail_model_->path ? "starting" : "") + "|" +
                                            (busy ? "busy" : "") + "|" + c.runtime_path + "|" + (c.endpoint ? c.endpoint->url + c.endpoint->model : "") + "|" +
                                            std::to_string(c.profiles.count(detail_model_->path));
            if (fingerprint != detail_shown_) {
                detail_shown_ = fingerprint;
                build_detail();
            }
            update_detail();
        }
    }
    // Rebuilding on every progress tick would reset scrolling and focus, so the page is rebuilt only when what it lists changes.
    std::string fingerprint = std::to_string(c.servers.size()) + "|" + std::to_string(c.local_models.size()) + "|" + c.runtime_path + "|" + (busy ? "busy" : "idle") + "|" +
                              (c.endpoint ? c.endpoint->url + c.endpoint->model : "") + "|" + (c.server() ? c.server()->model.path : "") + "|" + std::to_string(c.search_results.size()) + "|" +
                              (c.repository ? c.repository->id : "") + "|" + std::to_string(c.suggestions.size()) + "|" + (c.download ? "dl" : "") + "|" +
                              (c.runtime_update ? c.runtime_update->tag : "") + "|" + Preferences::load().runtime;
    for (const LocalModel& item : c.local_models) fingerprint += std::to_string(static_cast<int>(c.pick_state(item.path).kind));
    for (const RunningServer& item : c.servers) fingerprint += item.endpoint.url + item.endpoint.model;
    if (fingerprint == shown_) {
        // Only the progress text and bar change while work runs.
        if (status_label_) status_label_->set_text(c.download ? "Downloading " + c.download->title + " · " + c.download->detail : c.model_busy);
        if (progress_ && c.download) progress_->set_fraction(c.download->fraction);
        return;
    }
    shown_ = fingerprint;
    status_label_ = nullptr;
    progress_ = nullptr;
    gpu_rows_.clear();
    local_rows_.clear();
    local_group_ = nullptr;
    if (search_.get_parent()) search_.unparent();
    clear(content_);

    // What the model side is doing, with its pose: downloading, a model starting, connected, or a model to choose.
    {
        std::string mood, title, detail;
        if (c.download) {
            mood = pose::downloading;
            title = "Downloading " + c.download->title;
            detail = "The model starts when the download is checked.";
        } else if (!c.starting_path.empty()) {
            mood = pose::loading_model;
            title = "Starting " + fs::path(c.starting_path).filename().string();
            detail = c.starting_stage.empty() ? "Loading the model into memory." : c.starting_stage;
        } else if (c.endpoint) {
            mood = pose::connected;
            title = "Connected to " + c.endpoint_name;
            detail = c.endpoint->url;
        } else {
            mood = pose::choose_model;
            title = c.local_models.empty() ? "No models yet" : "Choose a model";
            detail = c.local_models.empty() ? "Search below, or let Mason suggest a coding model that fits this computer." : "Start one of the models on this computer, or use a server that is already running.";
        }
        auto* hero = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 18);
        hero->add_css_class("models-hero");
        hero->append(*pose_picture(mood, 96, title));
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
        words->set_valign(Gtk::Align::CENTER);
        words->set_hexpand(true);
        auto* heading = Gtk::make_managed<Gtk::Label>(title);
        heading->set_xalign(0);
        heading->set_wrap(true);
        heading->add_css_class("models-hero-title");
        auto* line = Gtk::make_managed<Gtk::Label>(detail);
        line->set_xalign(0);
        line->set_wrap(true);
        line->add_css_class("dim-label");
        words->append(*heading);
        words->append(*line);
        hero->append(*words);
        content_.append(*hero);
    }

    if (busy) {
        auto* banner = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
        banner->add_css_class("card");
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        line->set_margin(12);
        auto* spinner = Gtk::make_managed<Gtk::Spinner>();
        spinner->start();
        status_label_ = Gtk::make_managed<Gtk::Label>(c.download ? "Downloading " + c.download->title + " · " + c.download->detail : c.model_busy);
        status_label_->set_xalign(0);
        status_label_->set_hexpand(true);
        status_label_->set_ellipsize(Pango::EllipsizeMode::END);
        auto* cancel = Gtk::make_managed<Gtk::Button>("Cancel");
        cancel->signal_clicked().connect([this] { controller_.cancel_model_work(); });
        line->append(*spinner);
        line->append(*status_label_);
        line->append(*cancel);
        banner->append(*line);
        if (c.download) {
            progress_ = Gtk::make_managed<Gtk::ProgressBar>();
            progress_->set_fraction(c.download->fraction);
            progress_->set_margin_start(12);
            progress_->set_margin_end(12);
            progress_->set_margin_bottom(12);
            banner->append(*progress_);
        }
        content_.append(*banner);
    }

    // ---- a newer llama.cpp (docs/design/updates-models.md §B): only for the build Mason manages ----
    if (c.runtime_update && !c.runtime_path.empty()) {
        const llama::Release release = *c.runtime_update;
        auto* card = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 12);
        card->add_css_class("runtime-card");
        auto* words = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
        words->set_hexpand(true);
        words->set_valign(Gtk::Align::CENTER);
        auto* title = Gtk::make_managed<Gtk::Label>("llama.cpp " + release.tag + " is out");
        title->set_xalign(0);
        title->add_css_class("runtime-card-title");
        auto* body = Gtk::make_managed<Gtk::Label>("You have b" + std::to_string(llama::build_of(c.runtime_path)) + " · " + llama::backend_of(c.runtime_path));
        body->set_xalign(0);
        body->add_css_class("runtime-card-body");
        words->append(*title);
        words->append(*body);
        card->append(*words);
        auto* notes = Gtk::make_managed<Gtk::Button>("Release notes");
        notes->add_css_class("runtime-link");
        notes->set_valign(Gtk::Align::CENTER);
        notes->signal_clicked().connect([page = release.page] { updates::open(page); });
        card->append(*notes);
        auto* install = Gtk::make_managed<Gtk::Button>("Update llama.cpp");
        install->add_css_class("suggested-action");
        install->add_css_class("runtime-button");
        install->set_valign(Gtk::Align::CENTER);
        install->set_sensitive(!busy);
        install->signal_clicked().connect([this] { controller_.update_runtime(); });
        card->append(*install);
        content_.append(*card);
    }

    // ---- running now ----
    AdwPreferencesGroup* running = group(content_, "Running now", "Mason uses any OpenAI-compatible server on this computer: its own, llama.cpp, LM Studio or Ollama.");
    if (c.servers.empty()) row(running, "Nothing is answering", "Start a model below, or start your own server and refresh.");
    for (const RunningServer& item : c.servers) {
        const bool mine = c.server() && c.server()->endpoint == item.endpoint;
        AdwActionRow* line = row(running, mine ? c.server()->model.name : item.endpoint.model, item.name + " · " + item.endpoint.url);
        if (c.endpoint && *c.endpoint == item.endpoint) suffix_text(line, "In use", "success");
        else button(line, "Use", true, [this, item] { controller_.use(item.endpoint, item.endpoint.model); });
        if (mine) button(line, "Stop", !busy, [this] { controller_.stop_server(); });
    }
    auto* refresh_button = Gtk::make_managed<Gtk::Button>("Refresh");
    refresh_button->set_valign(Gtk::Align::CENTER);
    refresh_button->set_sensitive(!busy);
    refresh_button->signal_clicked().connect([this] { controller_.refresh_models(); });
    adw_preferences_group_set_header_suffix(running, GTK_WIDGET(refresh_button->gobj()));

    // ---- graphics ----
    AdwPreferencesGroup* graphics = group(content_, "Graphics", "How busy each graphics processor is and how much of its memory is in use, read every two seconds while this page is open.");
    if (gpu_.adapters.empty()) row(graphics, "Nothing to show", gpu_.note.empty() ? "Reading…" : gpu_.note);
    for (const GpuAdapter& adapter : gpu_.adapters) gpu_rows_.push_back(row(graphics, adapter.name, gpu::describe(adapter)));

    // ---- runtime ----
    // The environment needs the user before a model can start here.
    if (c.runtime_path.empty()) {
        auto* notice = problem_notice(pose::attention, "llama.cpp is not installed", "Mason needs it to start a GGUF model on this computer. Install it below; a server you run yourself still works without it.");
        notice->add_css_class("card");
        content_.append(*notice);
    }
    AdwPreferencesGroup* runtime = group(content_, "Runtime", "llama.cpp runs GGUF models. Mason can install the official build for this computer, verified against its published SHA-256.");
    const bool own_runtime = !c.runtime_path.empty() && !llama::managed(c.runtime_path);
    const int build = llama::build_of(c.runtime_path);
    const std::string installed = own_runtime ? "Your own llama.cpp" : "llama.cpp" + (build > 0 ? " b" + std::to_string(build) + " · " + llama::backend_of(c.runtime_path) : std::string()) + " is installed";
    AdwActionRow* runtime_row = row(runtime, c.runtime_path.empty() ? "llama.cpp is not installed" : installed, c.runtime_path.empty() ? "Needed to start a model from Mason." : c.runtime_path);
    if (!own_runtime) button(runtime_row, c.runtime_path.empty() ? "Install llama.cpp" : "Update", !busy, [this] { controller_.install_runtime(); }, c.runtime_path.empty());
    // A llama-server the user built or installed is used instead of Mason's, and never shadowed by it.
    if (!Preferences::load().runtime.empty()) {
        button(runtime_row, "Use Mason's build", !busy, [this] { controller_.choose_runtime(""); });
    } else {
        button(runtime_row, "Use my own…", !busy, [this] { choose_own_runtime(); });
    }

    // ---- agent readiness ----
    // Per job, the best model here by its record, then by what it declares, and what is missing.
    if (!c.local_models.empty()) {
        AdwPreferencesGroup* ready = group(content_, "Agent readiness", "The best model here for each job, by its record of runs on this computer, then by what it declares.");
        for (const records::Readiness& job : records::readiness(c.local_models)) {
            AdwActionRow* line = row(ready, job.job, job.best.empty() ? job.missing : job.best + " · " + job.why);
            if (job.best.empty() && job.missing == "No model that reads images") {
                button(line, "Find one", !busy, [this] {
                    search_.set_text(records::kImageSearch);
                    controller_.search(records::kImageSearch);
                });
            }
        }
        for (const std::string& special : records::specialties(c.local_models)) row(ready, "Other specialty", special + " · not counted as ready for coding");
    }

    // ---- local models ----
    AdwPreferencesGroup* local = group(content_, "On this computer", "");
    local_group_ = local;
    {
        // Companion files belong to the model beside them; a switch lists them as rows of their own.
        auto* companions = Gtk::make_managed<Gtk::ToggleButton>("Show companion files");
        companions->set_valign(Gtk::Align::CENTER);
        companions->set_active(show_companions_);
        companions->signal_toggled().connect([this, companions] {
            show_companions_ = companions->get_active();
            shown_.clear();
            Glib::signal_idle().connect_once([this] { refresh(); });
        });
        adw_preferences_group_set_header_suffix(local, GTK_WIDGET(companions->gobj()));
    }
    if (c.local_models.empty()) row(local, "No model files were found", "Search below, or let Mason suggest one that fits.");
    for (const LocalModel& item : c.local_models) {
        if (item.role() == "projector" && !show_companions_) continue;
        AdwActionRow* line = row(local, item.name, local_subtitle(item));
        if (c.server() && c.server()->model.path == item.path) button(line, "Stop", !busy, [this] { controller_.stop_server(); });
        // A model this llama.cpp can't run says so, and offers the update instead of a load that would fail.
        const Controller::PickState pick = c.pick_state(item.path);
        if (pick.kind == Controller::PickState::Kind::NeedsRuntime) {
            button(line, "Update and load", !busy, [this, path = item.path] { controller_.update_runtime_and_load(path); });
        } else if (pick.kind == Controller::PickState::Kind::OwnRuntimeTooOld) {
            button(line, "Release page", true, [] { updates::open("https://github.com/ggml-org/llama.cpp/releases/latest"); });
        }
        auto* open = Gtk::make_managed<Gtk::Image>();
        open->set_from_icon_name("go-next-symbolic");
        adw_action_row_add_suffix(line, GTK_WIDGET(open->gobj()));
        on_activated(line, [this, item] { open_detail(item); });
        local_rows_.push_back({line, item});
    }
    update_local_rows();

    // ---- find a model ----
    AdwPreferencesGroup* find = group(content_, "Find a model", "Search Hugging Face. Nothing is hidden: each result says what it is for and whether Mason can run it.");
    auto* search_row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    auto* search_button = Gtk::make_managed<Gtk::Button>("Search");
    search_button->set_sensitive(!busy);
    search_button->signal_clicked().connect([this] { controller_.search(search_.get_text()); });
    auto* suggest_button = Gtk::make_managed<Gtk::Button>("Suggest for This Computer");
    suggest_button->set_sensitive(!busy);
    suggest_button->set_tooltip_text("Find coding models whose best build fits this computer's memory");
    suggest_button->signal_clicked().connect([this] { controller_.suggest(); });
    search_row->append(search_);
    search_row->append(*search_button);
    search_row->append(*suggest_button);
    search_row->set_margin_bottom(12);
    adw_preferences_group_add(find, GTK_WIDGET(search_row->gobj()));

    for (const HubSuggestion& pick : c.suggestions) {
        AdwActionRow* line = row(find, pick.repository.id + " · " + pick.build.file,
                                 pick.build.quant() + " is the highest-quality build that fits · " + byte_text(pick.build.bytes) + " · license " + (pick.repository.license.empty() ? "not stated" : pick.repository.license));
        button(line, "Download and Start", !busy, [this, pick] { controller_.fetch(pick.build, pick.repository); }, true);
    }
    if (c.repository) {
        const HubRepository repository = *c.repository;
        const std::optional<HubBuild> best = repository.suggested();
        AdwActionRow* heading = row(find, repository.id, "license " + (repository.license.empty() ? "not stated" : repository.license) + (repository.gated ? " · access terms apply" : ""));
        button(heading, "Back to Results", true, [this] { controller_.repository.reset(); controller_.changed.emit(); });
        // What the Hugging Face entry declares, before anything is downloaded.
        if (!repository.entry.is_null()) row(find, "What it can do", join(abilities::chip_lines(abilities::parse_hub(repository.entry)), "\n"));
        if (repository.builds.empty()) row(find, "No single-file GGUF builds", "This repository has nothing Mason can download and run directly.");
        for (const HubBuild& build : repository.builds) {
            const std::string fit = build.is_projector() ? "vision companion file" : memory_fits(build.bytes) ? "fits · about " + byte_text(memory_needed_bytes(build.bytes)) : "needs about " + byte_text(memory_needed_bytes(build.bytes));
            AdwActionRow* line = row(find, build.file, byte_text(build.bytes) + " · " + fit + (best && best->file == build.file ? " · suggested" : ""));
            button(line, "Download", !busy, [this, build, repository] { controller_.fetch(build, repository); });
        }
    } else {
        size_t shown = 0;
        for (const HubModel& result : c.search_results) {
            if (++shown > 40) break;
            const DeclaredAbilities declared = abilities::parse_hub(result.entry.is_object() ? result.entry : json{{"pipeline_tag", result.task}, {"tags", result.tags}});
            AdwActionRow* line = row(find, result.id, result.verdict() + "\n" + join(abilities::chip_lines(declared), "\n") + "\n" + std::to_string(result.downloads) + " downloads" + (result.gated ? " · access terms" : ""));
            Gtk::Button* builds = button(line, "Builds", !busy && result.is_gguf(), [this, result] { controller_.inspect(result.id); });
            builds->set_tooltip_text(result.is_gguf() ? "See this repository's builds and which fit" : "Mason runs GGUF builds; look for one of this model");
        }
    }
}

}  // namespace mason::app
