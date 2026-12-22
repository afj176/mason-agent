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
    // What the engine is doing right now only changes words and a bar, so it isn't part of this.
    const std::optional<model_card::Notice> problem = graphics_notice();
    std::string print = std::string(c.engine_busy().empty() ? "" : "busy") + "|" + (problem ? problem->heading + problem->text : "") + "|" + c.runtime_path + "|" + (c.runtime_update ? c.runtime_update->tag : "") + "|" + python_state_ + (python_checking_ ? "…" : "") + "|" +
                        Preferences::load().runtime + "|" + c.memory.device + "|" + (c.servers_looking ? "looking" : "") + "|" + (c.server() ? c.server()->model.path : "") + "|" + (c.endpoint ? c.endpoint->url + c.endpoint->model : "");
    for (const LocalModel& model : c.local_models) print += "|" + model.path + std::to_string(static_cast<int>(c.pick_state(model.path).kind));
    for (const RunningServer& server : c.servers) print += "|" + server.endpoint.url + server.endpoint.model;
    for (const auto& [address, seconds] : answered_) print += "|" + address + std::to_string(seconds);
    if (print != engine_shown_) {
        engine_shown_ = print;
        engine_page_bar_ = nullptr;
        engine_page_work_ = nullptr;
        engine_page_notice_ = nullptr;
        clear(*engine_body_);
        build_engine(*engine_body_);
    }
    if (engine_page_notice_ && problem) update_notice(*engine_page_notice_, *problem);
    if (engine_page_work_) update_engine_progress(engine_page_work_, engine_page_bar_);
}

void ModelsPage::build_engine(Gtk::Box& body) {
    Controller& c = controller_;
    const bool busy = !c.engine_busy().empty();
    // A card with its name and what it is.
    auto section = [&](const std::string& title, const std::string& line) {
        auto* card = parts::card(14);
        card->add_css_class("mp-model-card");
        auto* words = column(2);
        words->append(*label(title, {"mp-h2"}));
        words->append(*wrapped(line, {"mp-small-text", "mp-muted"}));
        card->append(*words);
        body.append(*card);
        return card;
    };
    // An engine: its name and facts, how it stands, and what can be done.
    auto engine = [&](const std::string& name, const std::string& facts, const std::string& stands, const char* tone, const std::vector<Gtk::Widget*>& actions) {
        auto* line = row(12);
        auto* words = column(3);
        words->set_hexpand(true);
        words->append(*label(name, {"mp-strong"}));
        words->append(*wrapped(facts, {"mp-small-text", "mp-muted"}));
        line->append(*words);
        if (!stands.empty()) {
            auto* state = row(7);
            state->set_valign(Gtk::Align::CENTER);
            auto* dot = Gtk::make_managed<Gtk::Box>();
            dot->add_css_class("mp-dot");
            dot->add_css_class(tone);
            dot->set_valign(Gtk::Align::CENTER);
            state->append(*dot);
            state->append(*label(stands, {"mp-13", tone}));
            line->append(*state);
        }
        for (Gtk::Widget* action : actions) line->append(*action);
        return line;
    };

    // What needs the person comes first: the graphics problem, then the newer build or the one on its way.
    const std::optional<model_card::Notice> problem = graphics_notice();
    if (problem) {
        engine_page_notice_ = row(14, {"mp-notice", "mp-wide"});
        fill_notice(*engine_page_notice_, *problem);
        body.append(*engine_page_notice_);
    }
    if (busy) {
        auto* line = row(20, {"mp-notice", "mp-new", "mp-wide"});
        auto* work = engine_progress(engine_page_work_, engine_page_bar_);
        work->set_hexpand(true);
        line->append(*work);
        line->append(*button("Cancel", [this] { controller_.cancel_engine(); }));
        body.append(*line);
    } else if (c.runtime_update && !c.runtime_path.empty()) {
        auto* line = row(20, {"mp-notice", "mp-new", "mp-wide"});
        auto* words = column(3);
        words->set_hexpand(true);
        words->append(*label("llama.cpp " + c.runtime_update->tag + " is out", {"mp-h2"}));
        auto* under = row(12);
        under->append(*wrapped("You have b" + std::to_string(llama::build_of(c.runtime_path)) + ". A loaded model keeps using it until you reload.", {"mp-small-text", "mp-muted"}));
        auto* notes = link("Release notes", [page = c.runtime_update->page] { updates::open(page); });
        notes->add_css_class("mp-link-13");
        under->append(*notes);
        words->append(*under);
        line->append(*words);
        line->append(*button("Update llama.cpp", [this] { controller_.update_runtime(); }, true));
        body.append(*line);
    }

    {
        auto* card = section("Engines", "What runs the model files on this computer");
        const bool installed = !c.runtime_path.empty(), managed = llama::managed(c.runtime_path);
        std::string facts = "Runs GGUF files.";
        if (installed) facts = model_panels::engine_build(c.runtime_path) + (managed ? " · managed by Mason" : " · your own at " + fs::path(c.runtime_path).parent_path().string()) + " · runs GGUF files";
        std::vector<Gtk::Widget*> actions;
        // A llama-server the user chose is used instead of Mason's, and never shadowed by it.
        if (!Preferences::load().runtime.empty()) actions.push_back(button("Use Mason's build", [this] { controller_.choose_runtime(""); }, false, !busy));
        else actions.push_back(button("Choose my own…", [this] { choose_own_runtime(); }, false, !busy));
        if (!installed) actions.push_back(button("Set up", [this] { controller_.install_runtime(); }, true, !busy));
        card->append(*engine("llama.cpp", facts, problem ? "Slow" : installed ? "Working" : "Not set up", problem ? "mp-tight" : installed ? "mp-good" : "mp-muted", actions));
        // What it can't load of the models here.
        std::vector<std::string> cannot;
        for (const LocalModel& model : c.local_models) {
            if (c.pick_state(model.path).kind != Controller::PickState::Kind::Selectable) cannot.push_back(model_card::display_name(model));
        }
        if (!cannot.empty()) card->append(*wrapped("Too old for " + join(cannot, ", ") + ".", {"mp-small-text", "mp-tight"}));
        {
            const std::string suffix = to_lower(llama::asset_suffix(c.memory.chip != nullptr || c.memory.shared));
            const std::string backend = suffix.find("vulkan") != std::string::npos ? "Vulkan" : "CPU";
            // Also a chip the engine here can't use yet: this build is the one that can.
            const std::string chip = c.memory.gpu ? c.memory.device : c.memory.chip ? c.memory.chip->device : "";
            auto* built = row(6);
            built->append(*label("Build for this computer:", {"mp-note"}));
            built->append(*label(backend + (chip.empty() ? "" : " (" + short_device_name(chip) + ")"), {"mp-small-text", "mp-strong"}));
            built->append(*label(std::string("Other choice: ") + (backend == "Vulkan" ? "CPU" : "Vulkan"), {"mp-note"}));
            card->append(*built);
        }
        card->append(*column(0, {"mp-rule"}));
        // "● Ready · Python 3.12 · torch 2.5": how it stands, then the versions.
        const bool ready = starts_with(python_state_, "●");
        const size_t dot = python_state_.find(' '), cut = python_state_.find(" · ");
        const std::string stands = python_state_.empty() ? "Checking…" : ready ? "Ready" : "Not set up";
        const std::string more = ready ? (cut == std::string::npos ? "" : python_state_.substr(cut)) : dot == std::string::npos ? "" : " · " + python_state_.substr(dot + 1);
        card->append(*engine("Transformers", "Runs safetensors releases with PyTorch, in your Python" + more, stands, ready ? "mp-good" : "mp-muted", {button("Check again", [this] {
            python_state_.clear();
            check_python();
            refresh();
        }, false, !python_checking_)}));
    }

    // Connections: model servers already running here (loopback only).
    {
        auto* card = section("Connections", "Model servers Mason can use but doesn't start or stop");
        // One row per server address, with the models it lists.
        std::vector<std::pair<std::string, std::vector<RunningServer>>> grouped;
        for (const RunningServer& server : c.servers) {
            if (c.loaded().find(server.endpoint)) continue;  // one of Mason's own
            auto found = std::find_if(grouped.begin(), grouped.end(), [&](const auto& item) { return item.first == server.endpoint.url; });
            if (found == grouped.end()) grouped.push_back({server.endpoint.url, {server}});
            else found->second.push_back(server);
        }
        for (const auto& [address, listed] : grouped) {
            std::string host = address;
            for (const char* scheme : {"http://", "https://"}) {
                if (starts_with(host, scheme)) host = host.substr(std::string(scheme).size());
            }
            if (ends_with(host, "/")) host.pop_back();
            const auto timed = answered_.find(address);
            const bool answers = timed == answered_.end() || timed->second >= 0;
            std::string state = answers ? "Answering" : "Not running";
            if (timed != answered_.end() && answers) {
                char seconds[32];
                std::snprintf(seconds, sizeof seconds, "Answered in %.1f s", timed->second);
                state = seconds;
            }
            Gtk::Widget* action = nullptr;
            if (listed.size() == 1) {
                const RunningServer server = listed.front();
                if (c.endpoint && *c.endpoint == server.endpoint) action = label("In use", {"mp-small-text", "mp-good", "mp-medium"});
                else action = button("Use", [this, server] { controller_.use(server.endpoint, server.endpoint.model); });
            } else {
                auto* show = Gtk::make_managed<Gtk::MenuButton>();
                show->set_child(*Gtk::make_managed<Gtk::Label>("Show models"));
                show->add_css_class("mp-link");
                show->set_valign(Gtk::Align::CENTER);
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
                action = show;
            }
            card->append(*engine(listed.front().name.empty() ? "Local server" : listed.front().name, host + " · " + (listed.size() == 1 ? listed.front().endpoint.model : std::to_string(listed.size()) + " models"), state, answers ? "mp-good" : "mp-muted", {action}));
        }
        auto* last = row(8);
        auto* none = wrapped(!grouped.empty() ? "" : c.servers_looking || !c.servers_known ? "Looking…" : "No other model servers found on this computer.", {"mp-13", "mp-muted"});
        none->set_hexpand(true);
        last->append(*none);
        last->append(*button("Look again", [this] {
            answered_.clear();
            controller_.look_for_servers();
        }, false, !c.servers_looking));
        auto* add = Gtk::make_managed<Gtk::MenuButton>();
        add->set_child(*Gtk::make_managed<Gtk::Label>("Add a server…"));
        add->add_css_class("mp-menu");
        add->set_always_show_arrow(false);
        add->set_valign(Gtk::Align::CENTER);
        fill_add_server(*add);
        last->append(*add);
        card->append(*last);
    }

    // Engine output: today's bounded model log.
    {
        auto* line = row(16, {"mp-card", "mp-model-card"});
        auto* words = column(2);
        words->set_hexpand(true);
        words->append(*label("Engine output", {"mp-h2"}));
        words->append(*wrapped("What the engine printed while loading and running the last model.", {"mp-small-text", "mp-muted"}));
        line->append(*words);
        line->append(*button("Open log", [this] { open_log(); }));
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
