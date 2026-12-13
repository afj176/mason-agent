// Models › Discover (M4): Hugging Face search with job facts, a repository's files with their fit on this PC, and the
// downloads strip. Models › Engines (M5): llama.cpp and Transformers, the model servers on this PC, and the log.
#include <chrono>
#include <cmath>
#include <thread>

#include "window.hpp"
#include "models_parts.hpp"
#include "abilities.hpp"
#include "updates.hpp"

namespace mason::app {

using namespace models_view;
using namespace parts;

namespace {

GtkWindow* window_of(Gtk::Widget& widget) {
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(widget.gobj()));
    return root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr;
}

/// Whether a search result can take the chosen job, from what it declares.
bool takes_job(const HubModel& result, const std::string& job) {
    if (job == "any") return true;
    const DeclaredAbilities declared = abilities::parse_hub(result.entry.is_object() ? result.entry : json{{"pipeline_tag", result.task}, {"tags", result.tags}});
    if (job == "code") return declared.tool_calls.value_or(false) && abilities::card_specialty(declared).empty();
    if (job == "pages") return declared.reads_images();
    if (job == "search") {
        if (result.task == "feature-extraction" || result.task == "sentence-similarity" || result.task == "text-ranking") return true;
        return std::any_of(result.tags.begin(), result.tags.end(), [](const std::string& tag) { return contains_ci(tag, "embedding") || contains_ci(tag, "rerank"); });
    }
    return true;
}

std::string publisher_of(const std::string& id) { return id.substr(0, id.find('/')); }
std::string name_of(const std::string& id) { return id.substr(id.find('/') + 1); }

/// "38 MB/s".
std::string speed_text(double bytes_per_second) {
    if (bytes_per_second >= 1048576.0) return std::to_string(static_cast<int>(std::lround(bytes_per_second / 1048576.0))) + " MB/s";
    return std::to_string(static_cast<int>(std::lround(bytes_per_second / 1024.0))) + " KB/s";
}

/// "2 min left", "40 s left".
std::string left_text(double seconds) {
    if (seconds < 0) return "";
    if (seconds < 90) return std::to_string(static_cast<int>(std::lround(seconds))) + " s left";
    return std::to_string(static_cast<int>(std::lround(seconds / 60))) + " min left";
}

}  // namespace

// ---- M4 Discover -----------------------------------------------------------------------------------------------------

void ModelsPage::build_discover(Gtk::Box& body) {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    body.set_spacing(12);
    {
        auto* line = row(10);
        line->append(search_);
        line->append(*segmented({{"code", "Writes code"}, {"pages", "Looks at pages"}, {"search", "Searches code"}, {"any", "Any"}}, discover_job_, [this](const std::string& key) {
            if (key == discover_job_) return;
            discover_job_ = key;
            Glib::signal_idle().connect_once([this] { refresh(); });
        }));
        body.append(*line);
    }
    {
        auto* line = row(6);
        line->append(*label("Try", {"mp-note"}));
        for (const char* publisher : {"unsloth", "bartowski", "ggml-org", "Qwen"}) {
            auto* chip = Gtk::make_managed<Gtk::Button>(publisher);
            chip->add_css_class("mp-try");
            chip->set_sensitive(!busy);
            chip->signal_clicked().connect([this, publisher] {
                search_.set_text(publisher);
                controller_.search(publisher);
            });
            line->append(*chip);
        }
        line->append(*spacer());
        line->append(*label(discover_note(machine_), {"mp-note"}));
        body.append(*line);
    }

    auto* split = row(14);
    split->set_vexpand(true);
    // The results: name, publisher, downloads, date and job facts.
    {
        auto* list = parts::card();
        list->set_size_request(440, -1);
        list->set_valign(Gtk::Align::START);
        std::vector<const HubModel*> results;
        for (const HubModel& result : c.search_results) {
            if (result.is_gguf() && takes_job(result, discover_job_)) results.push_back(&result);
        }
        auto* head = label(std::to_string(results.size()) + " RESULTS · MOST DOWNLOADED", {"mp-caps", "mp-cell-line"});
        head->set_margin_start(14);
        head->set_margin_end(14);
        head->set_margin_top(10);
        head->set_margin_bottom(0);
        list->append(*head);
        if (c.search_results.empty()) {
            auto* hint = wrapped(busy && c.download == std::nullopt ? c.model_busy : "Search Hugging Face for a model, or try a publisher above.", {"mp-note"});
            hint->set_margin(14);
            list->append(*hint);
        }
        const std::time_t now = std::time(nullptr);
        auto* pages = pager(result_page_,results.size(),5);
        for (size_t i = result_page_*5; i < std::min(results.size(),result_page_*5+5); i++) {
            const HubModel& result = *results[i];
            auto* item = column(3, {"mp-result"});
            item->set_margin_start(0);
            if (i + 1 < results.size()) item->add_css_class("mp-cell-line");
            if (c.repository && c.repository->id == result.id) item->add_css_class("mp-row-selected");
            auto* inner = column(3);
            inner->set_margin_start(14);
            inner->set_margin_end(14);
            inner->set_margin_top(10);
            inner->set_margin_bottom(10);
            auto* top = row(8);
            top->append(*clipped(name_of(result.id), {"mp-strong"}));
            top->append(*label(publisher_of(result.id), {"mp-note"}));
            inner->append(*top);
            auto* facts = row(10);
            facts->append(*label("↓ " + downloads_text(result.downloads), {"mp-small-text", "mp-muted"}));
            if (const std::string when = date_text(result.modified, now); !when.empty()) facts->append(*label(when, {"mp-small-text", "mp-muted"}));
            int here = 0;
            for (const LocalModel& model : c.local_models) here += model.repository() == result.id && model.role() != "projector" ? 1 : 0;
            for (const Fact& fact : result_facts(result, here)) facts->append(*label(fact.text, {"mp-small-text", fact.plain ? "mp-plain" : tone_class(fact.tone)}));
            inner->append(*facts);
            item->append(*inner);
            auto click = Gtk::GestureClick::create();
            click->signal_released().connect([this, id = result.id](int, double, double) {
                if (controller_.model_busy.empty() && !controller_.download) controller_.inspect(id);
            });
            item->add_controller(click);
            list->append(*item);
        }
        list->append(*pages);
        split->append(*list);
    }
    // The repository panel (downloads are in the header's Downloads popover).
    {
        auto* panel = parts::card();
        panel->set_hexpand(true);
        panel->set_valign(Gtk::Align::FILL);
        auto* top = column(8, {"mp-cell-line"});
        top->set_margin_start(18);
        top->set_margin_end(18);
        top->set_margin_top(16);
        top->set_margin_bottom(0);
        if (c.repository) {
            const HubRepository repository = *c.repository;
            auto* title = row(10);
            title->append(*clipped(name_of(repository.id), {"mp-repo-name"}));
            title->append(*label(publisher_of(repository.id), {"mp-muted"}));
            title->append(*spacer());
            title->append(*link("Open on Hugging Face ↗", [this, id = repository.id] { open_uri(*this, "https://huggingface.co/" + id); }));
            top->append(*title);
            // A plain summary: shape, what it is good for, and Mason's record for files of this repository here.
            const DeclaredAbilities declared = abilities::parse_hub(repository.entry.is_object() ? repository.entry : json{{"pipeline_tag", repository.pipeline_tag}, {"tags", repository.tags}});
            std::string summary;
            std::vector<std::string> shape;
            if (!declared.architecture.empty()) shape.push_back(declared.architecture);
            if (declared.parameters > 0) shape.push_back(abilities::parameter_words(declared.parameters) + " parameters");
            if (declared.context_train > 0) shape.push_back(abilities::context_words(declared.context_train) + " context");
            if (!shape.empty()) summary = "A " + join(shape, ", ") + " model. ";
            const bool tools = declared.tool_calls.value_or(false);
            const bool thinks = declared.reasons || !declared.reasoning.empty();
            if (tools && abilities::card_specialty(declared).empty()) summary += std::string("Declares tool calls") + (thinks ? " and thinking." : ".");
            else if (!abilities::card_specialty(declared).empty()) summary += "Its card says it is for " + abilities::card_specialty(declared) + ", not for writing code.";
            else summary += "Tool calls not declared. Mason uses its action format and may miss steps.";
            if (declared.reads_images()) summary += " Reads pictures.";
            for (const LocalModel& model : c.local_models) {
                if (model.repository() != repository.id || model.role() == "projector") continue;
                const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
                const std::string quant = quant_in_name(fs::path(model.path).filename().string());
                if (record && record->coding.runs > 0) summary += " Mason's record on this PC: the " + (quant.empty() ? model.name : quant) + " file finished " + std::to_string(record->coding.completed) + " of " + std::to_string(record->coding.runs) + " runs.";
            }
            top->append(*wrapped(summary));
            // The picture reader: a companion file downloaded beside the model.
            // F16, else BF16, else F32 (docs/design/run-fixes.md §4). A repository whose card says image-text-to-text
            // always takes it along.
            const std::optional<HubBuild> projector = repository.projector();
            if (projector && !repository.reads_images()) {
                auto* check = Gtk::make_managed<Gtk::CheckButton>("Include the picture reader (+" + gb_text(static_cast<double>(projector->bytes)) + ") so it can also look at pages");
                check->add_css_class("mp-small-text");
                check->set_active(picture_reader_);
                check->signal_toggled().connect([this, check] {
                    picture_reader_ = check->get_active();
                    Glib::signal_idle().connect_once([this] { refresh(); });
                });
                top->append(*check);
            }
            top->set_margin_bottom(14);
            panel->append(*top);
            // Files: FILE, SIZE, ON THIS PC, action.
            const int widths[] = {150, 90, -1, 170};
            auto make_row = [&](std::initializer_list<const char*> classes) {
                auto* grid = Gtk::make_managed<Gtk::Grid>();
                grid->set_column_spacing(12);
                for (const char* css : classes) grid->add_css_class(css);
                return grid;
            };
            {
                auto* head = make_row({"mp-head-row"});
                const char* const titles[] = {"FILE", "SIZE", "ON THIS PC", ""};
                for (int i = 0; i < 4; i++) {
                    auto* heading = label(titles[i], {"mp-caps"});
                    heading->set_size_request(widths[i], 30);
                    heading->set_hexpand(i == 2);
                    if (i == 1) heading->set_xalign(1);
                    head->attach(*heading, i, 0);
                }
                panel->append(*head);
            }
            const std::optional<std::string> best = best_fit(repository, machine_, picture_reader_);
            const std::vector<std::pair<double, double>> speeds = measured_speeds();
            if (repository.builds.empty()) {
                auto* none = wrapped("This repository has no GGUF builds Mason can download and run directly.", {"mp-note"});
                none->set_margin(18);
                panel->append(*none);
            }
            const auto total_builds = std::count_if(repository.builds.begin(),repository.builds.end(),[](const HubBuild& b) { return !b.is_projector() && !draft_head(b); });
            auto* build_pages = pager(file_page_,total_builds,6);
            size_t ordinal = 0;
            for (const HubBuild& build : repository.builds) {
                if (build.is_projector() || draft_head(build)) continue;  // a prediction head is not a model
                if (ordinal++ < file_page_ * 6 || ordinal > (file_page_ + 1) * 6) continue;
                const bool is_best = best && *best == build.file;
                auto* grid = make_row({"mp-row"});
                if (is_best) grid->add_css_class("mp-best-row");
                const std::string quant = quant_of(build).empty() ? fs::path(build.file).filename().string() : quant_of(build);
                const FileFit fit = file_fit(build, machine_, speeds, declared.context_train, projector && (picture_reader_ || repository.reads_images()) ? projector->bytes : 0);
                const bool too_large = fit.placement == Placement::TooLarge;
                auto* file = clipped(quant, {"mp-mono", too_large ? "mp-muted" : "mp-plain"});
                if (is_best) file->add_css_class("mp-medium");
                file->set_size_request(widths[0], -1);
                file->set_tooltip_text(build.file);
                grid->attach(*file, 0, 0);
                auto* size = label(gb_text(static_cast<double>(build.bytes)), {"mp-mono", too_large ? "mp-muted" : "mp-plain"});
                size->set_xalign(1);
                size->set_size_request(widths[1], -1);
                grid->attach(*size, 1, 0);
                auto* where = row(6);
                where->set_hexpand(true);
                // A file in Downloads says where its download is instead of how it would fit.
                const std::string key = repository.id + "/" + build.file;
                const std::string queued = queue_state(key);
                if (queued.empty()) where->append(*clipped(fit.text, {"mp-small-text", tone_class(fit.tone)}));
                else where->append(*clipped(queued, {"mp-small-text", queued == "Needs attention" ? "mp-over" : "mp-muted"}));
                if (is_best) where->append(*label("BEST FIT", {"mp-pill"}));
                grid->attach(*where, 2, 0);
                auto* action = row(0);
                action->set_size_request(widths[3], -1);
                action->set_halign(Gtk::Align::END);
                bool here = false;
                for (const LocalModel& model : c.local_models) here = here || fs::path(model.path).filename() == fs::path(build.file).filename();
                if (here) {
                    action->append(*label("✓ On this PC", {"mp-small-text", "mp-muted"}));
                } else if (queued == "Paused" || queued == "Needs attention") {
                    action->append(*link(queued == "Paused" ? "Resume" : "Retry", [this, key] { controller_.resume_download(key); }, !busy));
                } else if (!queued.empty()) {
                    action->append(*link("Downloads", [this] { download_chip_.popup(); }));
                } else {
                    const bool with_reader = projector && (picture_reader_ || repository.reads_images());
                    const double total = static_cast<double>(build.bytes) + (with_reader ? static_cast<double>(projector->bytes) : 0);
                    std::optional<HubBuild> companion;
                    if (with_reader) companion = projector;
                    action->append(*button("Review " + gb_text(total), [this, build, repository, companion, total, too_large] {
                        confirm("Download " + repository.id + " (" + gb_text(total) + ")? " +
                            (too_large ? "This may exceed available memory. " : "") + "Set up after download.",
                            "Download", [this, build, repository, companion] { controller_.fetch(build, repository, false, companion); });
                    }, is_best, !busy));
                }
                grid->attach(*action, 3, 0);
                parts::center_cells(*grid);
                panel->append(*grid);
            }
            panel->append(*build_pages);
        } else {
            top->append(*label("Choose a result to see its files and how each fits this PC.", {"mp-note"}));
            top->set_margin_bottom(16);
            panel->append(*top);
        }
        auto* fill = Gtk::make_managed<Gtk::Box>();
        fill->set_vexpand(true);
        panel->append(*fill);
        split->append(*panel);
    }
    body.append(*split);
}

namespace {

/// "4.2 of 16.6 GB".
std::string bytes_of(int64_t done, int64_t total) { return gb_number(static_cast<double>(done)) + " of " + gb_text(static_cast<double>(total)); }

}  // namespace

void ModelsPage::refresh_downloads() {
    Controller& c = controller_;
    const bool ready = !c.download && c.finished_download.has_value();
    chip_bar_.set_visible(c.download.has_value());
    if (c.download) chip_bar_.set_parts({{c.download->fraction, "accent_bg_color"}});
    const std::string text = downloads::button_text(c.download ? (c.download->name.empty() ? c.download->title : c.download->name) : "",
                                                    c.download ? static_cast<int>(std::lround(c.download->fraction * 100)) : 0, c.paused_downloads,
                                                    ready ? c.finished_download->name : "");
    chip_label_.set_text(text.empty() ? "Downloads" : text);
    download_chip_.set_visible(true);
    fill_downloads();
}

void ModelsPage::fill_downloads() {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    // The rows are built again only when what they are changes; while one runs, its bar and bytes move in place.
    std::string print = std::string(busy ? "busy" : "") + "|" + (c.download ? c.download->key + (c.download->pausing ? "p" : "") : "") + "|" +
                        (c.finished_download && !c.download ? c.finished_download->path : "") + "|" + (c.server() ? c.server()->model.path : "");
    for (const UnfinishedDownload& item : c.paused_downloads) print += "|" + item.key() + (item.running() ? "r" : "") + item.problem + std::to_string(item.done());
    if (print == downloads_shown_ && running_bar_ && running_facts_ && c.download) {
        const DownloadState& d = *c.download;
        running_bar_->set_parts({{d.fraction, "accent_bg_color"}});
        std::vector<std::string> facts = {bytes_of(d.done, d.total)};
        if (d.bytes_per_second > 0) facts.push_back(speed_text(d.bytes_per_second));
        if (const std::string left = left_text(d.seconds_left); !left.empty()) facts.push_back(left);
        running_facts_->set_text(join(facts, " · "));
        return;
    }
    if (print == downloads_shown_) return;
    downloads_shown_ = print;
    running_bar_ = nullptr;
    running_facts_ = nullptr;
    while (Gtk::Widget* child = downloads_list_.get_first_child()) downloads_list_.remove(*child);
    downloads_list_.set_spacing(14);
    if (!c.download && !c.finished_download && c.paused_downloads.empty()) downloads_list_.append(*label("No downloads in progress", {"mp-note"}));
    // One row: the name, then a bar across, then the bytes or the state under it; what can be done at the right.
    auto row_for = [&](const std::string& name, double fraction, const char* colour) {
        auto* item = column(6);
        auto* top = row(12);
        auto* title = clipped(name, {"mp-small-text", "mp-medium"});
        title->set_hexpand(true);
        top->append(*title);
        item->append(*top);
        auto* bar = Gtk::make_managed<SegmentBar>(4, false);
        bar->set_size_request(-1, 4);
        bar->set_hexpand(true);
        bar->set_parts({{fraction, colour}});
        item->append(*bar);
        downloads_list_.append(*item);
        return std::make_tuple(item, top, bar);
    };
    if (c.download) {
        const DownloadState& d = *c.download;
        auto [item, top, bar] = row_for(d.name.empty() ? d.title : d.name, d.fraction, "accent_bg_color");
        top->append(*link("Pause", [this] { controller_.pause_download(); }, !d.pausing && !d.key.empty()));
        top->append(*link("Cancel", [this, key = d.key] { controller_.cancel_download(key); }, !d.key.empty()));
        std::vector<std::string> facts = {bytes_of(d.done, d.total)};
        if (d.pausing) facts.push_back("Pausing…");
        else {
            if (d.bytes_per_second > 0) facts.push_back(speed_text(d.bytes_per_second));
            if (const std::string left = left_text(d.seconds_left); !left.empty()) facts.push_back(left);
        }
        auto* says = label(join(facts, " · "), {"mp-small-text", "mp-muted"});
        item->append(*says);
        running_bar_ = bar;
        running_facts_ = d.pausing ? nullptr : says;
    }
    // Paused ones keep their bytes, here and after a restart, until Resume or Cancel; one that stopped by itself needs
    // attention and says why, with Retry.
    // Running first, then those needing attention, then the paused ones, then one just finished.
    for (const UnfinishedDownload& waiting : downloads::in_list_order(c.paused_downloads)) {
        const int64_t done = waiting.done(), total = waiting.total();
        const bool attention = !waiting.problem.empty();
        auto [item, top, bar] = row_for(waiting.name, total > 0 ? static_cast<double>(done) / static_cast<double>(total) : 0, attention ? "mason_fit_over" : "mason_muted");
        (void)bar;
        const std::string key = waiting.key();
        if (waiting.running()) {
            item->append(*label(bytes_of(done, total) + " · Downloading in another Mason window", {"mp-small-text", "mp-muted"}));
        } else {
            top->append(*link(attention ? "Retry" : "Resume", [this, key] { controller_.resume_download(key); }, !busy));
            item->append(*wrapped(bytes_of(done, total) + (attention ? " · Needs attention · " + waiting.problem : " · Paused"), {"mp-small-text", attention ? "mp-over" : "mp-muted"}));
        }
        top->append(*link("Cancel", [this, key] { controller_.cancel_download(key); }));
    }
    if (!c.download && c.finished_download) {
        const FinishedDownload finished = *c.finished_download;
        auto [item, top, bar] = row_for(finished.name, 1, "mason_fit_good");
        (void)bar;
        const bool loaded = c.server() && c.server()->model.path == finished.path;
        top->append(*link(loaded ? "In use" : "Use", [this, path = finished.path] {
            downloads_popover_.popdown();
            for (const LocalModel& model : controller_.local_models) {
                if (model.path == path) prepare(model);
            }
        }, !loaded && c.model_busy.empty()));
        item->append(*label("Ready · in the Library", {"mp-small-text", "mp-good"}));
    }
}

/// What the file table says for a file that is downloading, paused or needs attention; empty for any other file.
std::string ModelsPage::queue_state(const std::string& key) const {
    const Controller& c = controller_;
    if (c.download && c.download->key == key) return c.download->pausing ? "Pausing…" : "Downloading · " + std::to_string(static_cast<int>(std::lround(c.download->fraction * 100))) + "%";
    for (const UnfinishedDownload& item : c.paused_downloads) {
        if (item.key() != key) continue;
        if (item.running()) return "Downloading in another window";
        return item.problem.empty() ? "Paused" : "Needs attention";
    }
    return "";
}

// ---- M5 Engines ------------------------------------------------------------------------------------------------------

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

void ModelsPage::build_engines(Gtk::Box& body) {
    if (!setup_path_.empty()) body.append(*link("Return to model setup", [this] { show_tab("in-use"); }));
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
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
        section->append(*section_head("Engines", "What runs the model files on this PC"));
        auto* card = parts::card();
        {
            auto* grid = make_row({"mp-engine-row", "mp-cell-line"});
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
            else facts = "your own at " + fs::path(c.runtime_path).parent_path().string();
            head->append(*clipped(facts, {"mp-mono", "mp-muted"}));
            about->append(*head);
            // What it can't load in the user's library.
            std::vector<std::string> cannot;
            for (const LocalModel& model : c.local_models) {
                if (c.pick_state(model.path).kind != Controller::PickState::Kind::Selectable) cannot.push_back(model.name);
            }
            std::string line = "Runs GGUF files.";
            if (!c.runtime_path.empty() && !c.local_models.empty()) line += cannot.empty() ? " Loads every model in your library." : " Loads every model in your library except " + join(cannot, ", ") + ".";
            about->append(*wrapped(line, {"mp-note"}));
            grid->attach(*about, 0, 0);
            auto* update = column(2);
            update->set_size_request(widths[1], -1);
            update->set_valign(Gtk::Align::CENTER);
            if (c.runtime_update && !c.runtime_path.empty()) {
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
            for (Gtk::Widget* child = actions->get_first_child(); child; child = child->get_next_sibling()) child->add_css_class("mp-tall");
            grid->attach(*actions, 2, 0);
            card->append(*grid);
        }
        {
            auto* sub = row(16, {"mp-subrow"});
            const std::string suffix = to_lower(llama::asset_suffix());
            const std::string backend = suffix.find("vulkan") != std::string::npos ? "Vulkan" : "CPU";
            auto* built = row(4);
            built->append(*label("Build for this PC:", {"mp-note"}));
            built->append(*label(backend, {"mp-small-text", "mp-strong"}));
            if (machine_.has_gpu()) built->append(*label("(" + short_device_name(machine_.gpu) + ")", {"mp-note"}));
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
            again->add_css_class("mp-tall");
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
        auto* head = section_head("Connections", "Model servers already running on this PC. Mason finds the common ones; only this computer can be reached.");
        head->append(*spacer());
        auto* add = Gtk::make_managed<Gtk::MenuButton>();
        add->set_child(*Gtk::make_managed<Gtk::Label>("Add a server…"));
        add->add_css_class("mp-button");
        add->set_always_show_arrow(false);
        add_server(*add);
        head->append(*add);
        section->append(*head);
        auto* card = parts::card();
        // One row per server address, with the models it lists.
        std::vector<std::pair<std::string, std::vector<RunningServer>>> grouped;
        for (const RunningServer& server : c.servers) {
            auto found = std::find_if(grouped.begin(), grouped.end(), [&](const auto& item) { return item.first == server.endpoint.url; });
            if (found == grouped.end()) grouped.push_back({server.endpoint.url, {server}});
            else found->second.push_back(server);
        }
        if (grouped.empty()) {
            auto* none = label("No model server is answering on this PC.", {"mp-note"});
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
                else action->append(*button("Use for code", [this, server] { controller_.use(server.endpoint, server.endpoint.model); }));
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
                    else line->append(*button("Use for code", [this, server, popover] {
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
        auto* line = row(16, {"mp-dashed"});
        line->append(*label("Runtime output", {"mp-small-text", "mp-strong"}));
        const std::string model = c.server() ? c.server()->model.name : "";
        auto* words = wrapped(model.empty() ? "What llama.cpp printed while loading and running models. Kept to the last 10 MB per model." : "What llama.cpp printed while loading and running " + model + ". Kept to the last 10 MB per model.", {"mp-note"});
        words->set_hexpand(true);
        line->append(*words);
        line->append(*link("Open log", [this] { open_log(); }));
        body.append(*line);
    }
}

void ModelsPage::add_server(Gtk::Widget& anchor) {
    auto* menu = dynamic_cast<Gtk::MenuButton*>(&anchor);
    if (!menu) return;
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
    menu->set_popover(*popover);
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

}  // namespace mason::app
