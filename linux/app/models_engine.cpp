// Models › Engine (docs/design/models-page.md): llama.cpp and Transformers, the model servers already running on this
// computer, and the engine's log.
#include "models_page.hpp"

#include <chrono>
#include <unistd.h>

#include "models_parts.hpp"

namespace mason::app {

using namespace parts;

namespace {

GtkWindow* window_of(Gtk::Widget& widget) {
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(widget.gobj()));
    return root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr;
}

}  // namespace

void ModelsPage::check_python() {
    if (python_checking_) return;
    python_checking_ = true;
    const auto alive = alive_;
    std::thread([this, alive] {
        std::string state;
        const std::string python = transformers::python();
        if (python.empty()) {
            state = "○ No Python found";
        } else {
            const std::string version = trim(program_output({python, "-c", "import sys; print(sys.version.split()[0])"}));
            const std::string torch = trim(program_output({python, "-c", "import torch, transformers; print(torch.__version__.split('+')[0])"}));
            auto short_version = [](const std::string& text) {
                const std::vector<std::string> parts = split(text, '.', false);
                return parts.size() >= 2 ? parts[0] + "." + parts[1] : text;
            };
            if (!torch.empty()) state = "● Ready · Python " + short_version(version) + " · torch " + short_version(torch);
            else state = "○ Needs PyTorch and Transformers · Python " + short_version(version);
        }
        Glib::signal_idle().connect_once([this, alive, state] {
            if (!*alive) return;
            python_checking_ = false;
            python_state_ = state;
            refresh();
        });
    }).detach();
}

void ModelsPage::probe_servers() {
    if (probing_) return;
    probing_ = true;
    std::vector<std::string> addresses;
    for (const RunningServer& server : controller_.servers) {
        if (std::find(addresses.begin(), addresses.end(), server.endpoint.url) == addresses.end()) addresses.push_back(server.endpoint.url);
    }
    const auto alive = alive_;
    std::thread([this, alive, addresses] {
        std::map<std::string, double> answered;
        for (const std::string& address : addresses) {
            const auto began = std::chrono::steady_clock::now();
            const auto listed = OpenAIClient::models(address, "", 3);
            answered[address] = listed ? std::chrono::duration<double>(std::chrono::steady_clock::now() - began).count() : -1;
        }
        Glib::signal_idle().connect_once([this, alive, answered] {
            if (!*alive) return;
            probing_ = false;
            answered_ = answered;
            refresh();
        });
    }).detach();
}

void ModelsPage::refresh_engine() {
    Controller& c = controller_;
    std::string print = c.engine_busy() + "|" + c.runtime_path + "|" + (c.runtime_update ? c.runtime_update->tag : "") + "|" + python_state_ + "|" + Preferences::load().runtime + "|" + c.memory.device + "|" +
                        (c.server() ? c.server()->model.path : "") + "|" + (c.endpoint ? c.endpoint->url + c.endpoint->model : "");
    for (const LocalModel& model : c.local_models) print += "|" + model.path + std::to_string(static_cast<int>(c.pick_state(model.path).kind));
    for (const RunningServer& server : c.servers) print += "|" + server.endpoint.url + server.endpoint.model;
    for (const auto& [address, seconds] : answered_) print += "|" + address + std::to_string(seconds);
    if (print == engine_shown_) return;
    engine_shown_ = print;
    clear(*engine_body_);
    build_engine(*engine_body_);
}

void ModelsPage::build_engine(Gtk::Box& body) {
    Controller& c = controller_;
    const bool busy = !c.engine_busy().empty();
    body.append(*breadcrumb("Engine"));
    const int widths[] = {-1, 260, 260};
    auto make_row = [&](std::initializer_list<const char*> classes) {
        auto* grid = Gtk::make_managed<Gtk::Grid>();
        grid->set_column_spacing(16);
        for (const char* css : classes) grid->add_css_class(css);
        return grid;
    };

    // Engines: llama.cpp, the build for this PC, and Transformers.
    {
        auto* section = column(8);
        section->append(*label("What runs the model files on this computer", {"mp-small-text", "mp-muted"}));
        auto* card = parts::card();
        {
            auto* grid = make_row({"mp-cell-line"});
            grid->set_margin_start(18);
            grid->set_margin_end(18);
            auto* about = column(3);
            about->set_hexpand(true);
            about->set_margin_top(16);
            about->set_margin_bottom(16);
            auto* head = row(8);
            head->append(*label("llama.cpp", {"mp-h2"}));
            const bool managed = llama::managed(c.runtime_path);
            const int build = llama::build_of(c.runtime_path);
            std::string facts;
            if (c.runtime_path.empty()) facts = "not installed";
            else if (managed) facts = (build > 0 ? "b" + std::to_string(build) + " · " : std::string()) + llama::backend_of(c.runtime_path) + " · managed by Mason";
            else facts = llama::backend_of(c.runtime_path) + " · your own at " + fs::path(c.runtime_path).parent_path().string();
            head->append(*clipped(facts, {"mp-mono", "mp-muted"}));
            about->append(*head);
            // What it can't load in the user's library.
            std::vector<std::string> cannot;
            for (const LocalModel& model : c.local_models) {
                if (c.pick_state(model.path).kind != Controller::PickState::Kind::Selectable) cannot.push_back(model.name);
            }
            std::string line = "Runs GGUF files.";
            if (!c.runtime_path.empty() && !c.local_models.empty()) line += cannot.empty() ? " Loads every model you have." : " Loads every model you have except " + join(cannot, ", ") + ".";
            about->append(*wrapped(busy ? c.engine_busy() : line, {"mp-note"}));
            grid->attach(*about, 0, 0);
            auto* update = column(2);
            update->set_valign(Gtk::Align::CENTER);
            if (c.runtime_update && !c.runtime_path.empty()) {
                update->set_size_request(widths[1], -1);
                update->append(*label(c.runtime_update->tag + " is out", {"mp-small-text", "mp-strong", "mp-tight"}));
                auto* notes = link("Release notes", [page = c.runtime_update->page] { updates::open(page); });
                notes->set_halign(Gtk::Align::START);
                update->append(*notes);
            }
            grid->attach(*update, 1, 0);
            auto* actions = row(8);
            actions->set_size_request(widths[2], -1);
            actions->set_halign(Gtk::Align::END);
            actions->set_valign(Gtk::Align::CENTER);
            // A llama-server the user chose is used instead of Mason's, and never shadowed by it.
            if (!Preferences::load().runtime.empty()) actions->append(*button("Use Mason's build", [this] { controller_.choose_runtime(""); }, false, !busy));
            else actions->append(*button("Choose my own…", [this] { choose_own_runtime(); }, false, !busy));
            if (c.runtime_path.empty()) actions->append(*button("Install llama.cpp", [this] { controller_.install_runtime(); }, true, !busy));
            else if (managed) actions->append(*button("Update llama.cpp", [this] { controller_.update_runtime(); }, c.runtime_update.has_value(), !busy));
            grid->attach(*actions, 2, 0);
            card->append(*grid);
        }
        {
            auto* sub = row(16, {"mp-subrow"});
            const std::string suffix = to_lower(llama::asset_suffix(c.memory.chip != nullptr || c.memory.shared));
            const std::string backend = suffix.find("vulkan") != std::string::npos ? "Vulkan" : "CPU";
            auto* built = row(4);
            built->append(*label("Build for this computer:", {"mp-note"}));
            built->append(*label(backend, {"mp-small-text", "mp-strong"}));
            // Also a chip the engine here can't use yet: this build is the one that can.
            const std::string chip = c.memory.gpu ? c.memory.device : c.memory.chip ? c.memory.chip->device : "";
            if (!chip.empty()) built->append(*label("(" + short_device_name(chip) + ")", {"mp-note"}));
            sub->append(*built);
            sub->append(*label(std::string("Other choices: ") + (backend == "Vulkan" ? "CPU" : "Vulkan"), {"mp-note"}));
            sub->append(*spacer());
            if (c.runtime_update && llama::build_of(c.runtime_path) > 0) sub->append(*label("Keeps b" + std::to_string(llama::build_of(c.runtime_path)) + " until " + c.runtime_update->tag + " has answered a test reply", {"mp-note"}));
            card->append(*sub);
        }
        {
            auto* grid = make_row({});
            grid->set_margin_start(18);
            grid->set_margin_end(18);
            auto* about = column(3);
            about->set_hexpand(true);
            about->set_margin_top(14);
            about->set_margin_bottom(14);
            about->append(*label("Transformers", {"mp-strong"}));
            about->append(*wrapped("Runs safetensors models from Hugging Face in Python. Slower to start; for models with no GGUF yet.", {"mp-note"}));
            grid->attach(*about, 0, 0);
            const std::string state = python_state_.empty() ? "Checking…" : python_state_;
            auto* status = wrapped(state, {"mp-small-text", starts_with(state, "●") ? "mp-good" : "mp-muted"});
            status->set_size_request(widths[1], -1);
            status->set_valign(Gtk::Align::CENTER);
            grid->attach(*status, 1, 0);
            auto* actions = row(0);
            actions->set_size_request(widths[2], -1);
            actions->set_halign(Gtk::Align::END);
            actions->set_valign(Gtk::Align::CENTER);
            auto* again = button("Check again", [this] {
                python_state_.clear();
                check_python();
                refresh();
            }, false, !python_checking_);
            actions->append(*spacer());
            actions->append(*again);
            grid->attach(*actions, 2, 0);
            card->append(*grid);
        }
        section->append(*card);
        body.append(*section);
    }

    // Connections: model servers already running here (loopback only).
    {
        auto* section = column(8);
        auto* head = section_head("Connections", "Model servers already running on this computer, and no others");
        head->append(*spacer());
        auto* add = Gtk::make_managed<Gtk::MenuButton>();
        add->set_child(*Gtk::make_managed<Gtk::Label>("Add a server…"));
        add->add_css_class("mp-button");
        add->set_always_show_arrow(false);
        fill_add_server(*add);
        head->append(*add);
        section->append(*head);
        auto* card = parts::card();
        // One row per server address, with the models it lists.
        std::vector<std::pair<std::string, std::vector<RunningServer>>> grouped;
        for (const RunningServer& server : c.servers) {
            if (c.loaded().find(server.endpoint)) continue;  // one of Mason's own
            auto found = std::find_if(grouped.begin(), grouped.end(), [&](const auto& item) { return item.first == server.endpoint.url; });
            if (found == grouped.end()) grouped.push_back({server.endpoint.url, {server}});
            else found->second.push_back(server);
        }
        if (grouped.empty()) {
            auto* none = label("No other model server is answering on this computer.", {"mp-note"});
            none->set_margin(18);
            card->append(*none);
        }
        for (size_t i = 0; i < grouped.size(); i++) {
            const auto& [address, listed] = grouped[i];
            auto* grid = make_row({"mp-row"});
            grid->set_column_spacing(14);
            if (i + 1 == grouped.size()) grid->add_css_class("mp-row-last");
            auto* name = clipped(listed.front().name.empty() ? "Local server" : listed.front().name, {"mp-strong"});
            name->set_size_request(200, -1);
            grid->attach(*name, 0, 0);
            std::string host = address;
            for (const char* scheme : {"http://", "https://"}) {
                if (starts_with(host, scheme)) host = host.substr(std::string(scheme).size());
            }
            if (ends_with(host, "/")) host.pop_back();
            auto* where = clipped(host + " · " + (listed.size() == 1 ? listed.front().endpoint.model : std::to_string(listed.size()) + " models"), {"mp-mono", "mp-muted"});
            where->set_hexpand(true);
            grid->attach(*where, 1, 0);
            const auto timed = answered_.find(address);
            std::string state = "● Answering";
            const char* tone = "mp-good";
            if (timed != answered_.end() && timed->second >= 0) {
                char seconds[16];
                std::snprintf(seconds, sizeof seconds, "%.1f", timed->second);
                state = std::string("● Answered in ") + seconds + " s";
            } else if (timed != answered_.end()) {
                state = "○ Not running";
                tone = "mp-muted";
            }
            auto* status = label(state, {"mp-small-text", tone});
            status->set_size_request(200, -1);
            grid->attach(*status, 2, 0);
            auto* action = row(0);
            action->set_size_request(150, -1);
            action->set_halign(Gtk::Align::END);
            if (listed.size() == 1) {
                const RunningServer server = listed.front();
                if (c.endpoint && *c.endpoint == server.endpoint) action->append(*label("In use", {"mp-small-text", "mp-good", "mp-medium"}));
                else action->append(*button("Use", [this, server] { controller_.use(server.endpoint, server.endpoint.model); }));
            } else {
                auto* show = Gtk::make_managed<Gtk::MenuButton>();
                show->set_child(*Gtk::make_managed<Gtk::Label>("Show models"));
                show->add_css_class("mp-link");
                auto* popover = Gtk::make_managed<Gtk::Popover>();
                auto* list = column(6);
                list->set_margin(10);
                for (const RunningServer& server : listed) {
                    auto* line = row(10);
                    auto* model = label(server.endpoint.model);
                    model->set_hexpand(true);
                    line->append(*model);
                    if (c.endpoint && *c.endpoint == server.endpoint) line->append(*label("In use", {"mp-small-text", "mp-good"}));
                    else line->append(*button("Use", [this, server, popover] {
                        popover->popdown();
                        controller_.use(server.endpoint, server.endpoint.model);
                    }));
                    list->append(*line);
                }
                popover->set_child(*list);
                show->set_popover(*popover);
                action->append(*show);
            }
            grid->attach(*action, 3, 0);
            parts::center_cells(*grid);
            card->append(*grid);
        }
        section->append(*card);
        body.append(*section);
    }

    // Runtime output: today's bounded model log.
    {
        auto* line = row(16, {"mp-card", "mp-pad"});
        line->append(*label("Runtime output", {"mp-small-text", "mp-strong"}));
        const std::string model = c.server() ? model_card::display_name(c.server()->model) : "";
        auto* words = wrapped(model.empty() ? "What the engine printed while loading and running models." : "What the engine printed while loading and running " + model + ".", {"mp-note"});
        words->set_hexpand(true);
        line->append(*words);
        line->append(*link("Open log", [this] { open_log(); }));
        body.append(*line);
    }
}

void ModelsPage::fill_add_server(Gtk::MenuButton& menu) {
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* form = column(8);
    form->set_margin(12);
    form->append(*label("Add a server", {"mp-strong"}));
    form->append(*wrapped("A server on this computer that speaks the OpenAI API, such as llama-server, LM Studio or Ollama.", {"mp-note"}));
    auto* address = Gtk::make_managed<Gtk::Entry>();
    address->set_placeholder_text("http://127.0.0.1:8080");
    accessible(*address, "Server address");
    auto* model = Gtk::make_managed<Gtk::Entry>();
    model->set_placeholder_text("Model name (optional)");
    accessible(*model, "Model name");
    form->append(*address);
    form->append(*model);
    auto* add = button("Add", [this, address, model, popover] {
        try {
            const std::string url = validated_endpoint(address->get_text());
            std::string name = trim(model->get_text());
            if (name.empty()) {
                const auto listed = OpenAIClient::models(url, "", 3);
                if (!listed || listed->empty()) throw Error("Nothing answered at " + url + ".");
                name = listed->front();
            }
            popover->popdown();
            controller_.use(ModelEndpoint{url, name, ""}, name);
            controller_.refresh_models();
        } catch (const std::exception& error) {
            controller_.notice.emit(error.what());
        }
    }, true);
    add->set_halign(Gtk::Align::END);
    form->append(*add);
    popover->set_child(*form);
    menu.set_popover(*popover);
}

void ModelsPage::open_log() {
    const ModelServer* server = controller_.server();
    const fs::path target = server && !server->log.empty() ? server->log : data_home() / "model-servers";
    std::error_code failure;
    if (!fs::exists(target, failure)) {
        controller_.notice.emit("No model log yet. It starts when Mason starts a model.");
        return;
    }
    GFile* file = g_file_new_for_path(target.c_str());
    GtkFileLauncher* launcher = gtk_file_launcher_new(file);
    g_object_unref(file);
    gtk_file_launcher_launch(launcher, window_of(*this), nullptr, +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_launch_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    }, nullptr);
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

}  // namespace mason::app
