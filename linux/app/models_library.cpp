// Models › Library (M3): every model file on this PC, where it was found, a job filter, and the detail panel of the
// selected model with its fit, what it can do, its files and what can be done with it.
#include <cmath>

#include "window.hpp"
#include "models_parts.hpp"
#include "abilities.hpp"
#include "roles.hpp"
#include "semantic.hpp"
#include "updates.hpp"

namespace mason::app {

using namespace models_view;
using namespace parts;

namespace {

/// "~/.cache/huggingface/hub" for a folder under the home folder.
std::string short_path(const fs::path& path) {
    const std::string home = home_dir(), text = path.string();
    if (!home.empty() && starts_with(text, home)) return "~" + text.substr(home.size());
    return text;
}

/// "1 min ago", "just now", "3 h ago".
std::string ago(std::time_t at) {
    if (at == 0) return "";
    const double seconds = std::difftime(std::time(nullptr), at);
    if (seconds < 45) return "just now";
    if (seconds < 3600) return std::to_string(std::max(1, static_cast<int>(std::lround(seconds / 60)))) + " min ago";
    if (seconds < 86400) return std::to_string(static_cast<int>(std::lround(seconds / 3600))) + " h ago";
    return std::to_string(static_cast<int>(std::lround(seconds / 86400))) + " days ago";
}

GtkWindow* window_of(Gtk::Widget& widget) {
    GtkRoot* root = gtk_widget_get_root(GTK_WIDGET(widget.gobj()));
    return root && GTK_IS_WINDOW(root) ? GTK_WINDOW(root) : nullptr;
}

}  // namespace

void ModelsPage::build_library(Gtk::Box& body) {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    body.set_spacing(14);
    if (!c.testing_path.empty()) {
        auto* progress = row(10);
        progress->append(*label(c.testing_status, {"mp-strong"}));
        progress->append(*spacer());
        progress->append(*button("Cancel test", [this] { controller_.cancel_test(); }));
        body.append(*progress);
    }
    std::vector<LocalModel> models;
    for (const LocalModel& model : c.local_models) {
        if (model.role() != "projector") models.push_back(model);
    }

    // <n> models on this PC · size · found in <n> places · checked <when>, <what changed>.
    std::map<std::string, std::pair<int, double>> places;
    double all_bytes = 0;
    for (const LocalModel& model : models) {
        places[model.source].first++;
        places[model.source].second += static_cast<double>(model.bytes);
        all_bytes += static_cast<double>(model.bytes);
    }
    {
        auto* line = row(10);
        line->append(*label("Your library   " + std::to_string(models.size()), {"mp-h2"}));
        std::string facts = gb_text(all_bytes) + " · found in " + std::to_string(places.size()) + (places.size() == 1 ? " place" : " places");
        if (c.models_checked_at != 0) facts += " · checked " + ago(c.models_checked_at) + ", " + c.models_change;
        line->append(*clipped(facts, {"mp-muted"}));
        line->append(*spacer());
        line->append(*button("Look again", [this] { controller_.refresh_models(); }, false, !busy));
        line->append(*button("Add folder", [this] { choose_folder(); }, false, !busy));
        body.append(*line);
    }
    // Places: name, count · size · path, and what Mason does with them.
    if (!places.empty()) {
        auto* flow = Gtk::make_managed<Gtk::FlowBox>();
        flow->set_selection_mode(Gtk::SelectionMode::NONE);
        flow->set_column_spacing(8);
        flow->set_row_spacing(8);
        flow->set_max_children_per_line(4);
        flow->set_homogeneous(false);
        flow->set_halign(Gtk::Align::START);
        flow->add_css_class("mp-places");
        const auto folders = common_model_folders();
        for (const auto& [source, totals] : places) {
            auto* chip = row(8, {"mp-card", "mp-place"});
            chip->set_valign(Gtk::Align::CENTER);
            chip->set_halign(Gtk::Align::START);
            chip->append(*label(source, {"mp-small-text", "mp-strong"}));
            std::string where = std::to_string(totals.first) + (totals.first == 1 ? " model" : " models") + " · " + gb_text(totals.second);
            for (const auto& [name, folder] : folders) {
                std::error_code failure;
                if (name == source && fs::is_directory(folder, failure) && source != "Mason downloads") {
                    where += " · " + short_path(folder);
                    break;
                }
            }
            chip->append(*label(where, {"mp-small-text", "mp-muted"}));
            chip->append(*label(source == "Mason downloads" ? "· the only ones Mason can delete" : "· used where they are, never copied", {"mp-note"}));
            flow->append(*chip);
        }
        body.append(*flow);
    }

    // The job filter with counts, and the filter field.
    std::vector<std::vector<std::string>> jobs;
    for (const LocalModel& model : models) jobs.push_back(jobs_of(model, declared_of(model)));
    {
        auto* line = row(8);
        std::vector<std::pair<std::string, std::string>> choices;
        for (const std::string& key : job_keys()) {
            int count = 0;
            for (const auto& item : jobs) count += in_job(item, key) ? 1 : 0;
            choices.push_back({key, job_title(key) + " " + std::to_string(count)});
        }
        line->append(*segmented(choices, library_job_, [this](const std::string& key) {
            if (key == library_job_) return;
            library_job_ = key; library_page_ = 0;
            Glib::signal_idle().connect_once([this] { refresh(); });
        }));
        line->append(*spacer());
        library_entry_ = Gtk::make_managed<Gtk::Entry>();
        library_entry_->set_placeholder_text("Filter by name, publisher or architecture");
        library_entry_->add_css_class("mp-filter");
        library_entry_->set_size_request(280, -1);
        library_entry_->set_text(library_text_);
        accessible(*library_entry_, "Filter models");
        library_entry_->signal_changed().connect([this] {
            library_text_ = library_entry_->get_text(); library_page_ = 0;
            // Rebuilt when typing pauses, keeping the field focused.
            Glib::signal_timeout().connect_once([this, text = library_text_] {
                if (text != library_text_) return;
                refresh();
                if (library_entry_) {
                    library_entry_->grab_focus_without_selecting();
                    library_entry_->set_position(-1);
                }
            }, 300);
        });
        line->append(*library_entry_);
        body.append(*line);
    }

    // The table and the detail panel.
    auto* split = row(14);
    split->set_vexpand(true);
    auto* table = parts::card();
    table->set_hexpand(true);
    table->set_valign(Gtk::Align::START);
    // Fixed columns, so every row lines up and the table shrinks (the model column gives way, names end in "…") instead
    // of widening the window when the detail panel opens. In a narrow window Job and Your runs step aside; the detail
    // panel says both.
    const int widths[] = {-1, 114, 138, 108, 68, 128};
    const bool narrow = library_narrow_;
    auto make_row = [&](std::initializer_list<const char*> classes) {
        auto* grid = Gtk::make_managed<Gtk::Grid>();
        grid->set_column_spacing(12);
        for (const char* css : classes) grid->add_css_class(css);
        return grid;
    };
    {
        auto* head = make_row({"mp-head-row"});
        const char* const titles[] = {"MODEL", "JOB", "CODING TEST", "YOUR RUNS", "ON DISK", "ACTION"};
        for (int i = 0; i < 6; i++) {
            auto* heading = label(titles[i], {"mp-caps"});
            heading->set_size_request(widths[i], 32);
            heading->set_hexpand(i == 0);
            if (i == 4) heading->set_xalign(1);
            if (narrow && (i == 1 || i == 3)) continue;
            head->attach(*heading, i, 0);
        }
        table->append(*head);
    }
    const std::map<std::string, ModelRecord> all = records::load();
    const auto search = semantic::load();
    const std::string filter = to_lower(trim(library_text_));
    std::vector<const LocalModel*> shown;
    for (size_t i = 0; i < models.size(); i++) {
        if (!in_job(jobs[i], library_job_)) continue;
        if (!filter.empty()) {
            const MemoryProfile* profile = profile_of(models[i].path);
            const std::string haystack = to_lower(models[i].name + " " + models[i].repository() + " " + (profile ? profile->architecture : "") + " " + models[i].source);
            if (haystack.find(filter) == std::string::npos) continue;
        }
        shown.push_back(&models[i]);
    }
    auto* pages = pager(library_page_,shown.size(),6);
    for (size_t index = library_page_ * 6; index < std::min(shown.size(),library_page_ * 6 + 6); index++) {
        const LocalModel& model = *shown[index];
        const std::vector<std::string> model_jobs = jobs_of(model, declared_of(model));
        const DeclaredAbilities declared = declared_of(model);
        const MemoryProfile* profile = profile_of(model.path);
        const bool not_for_mason = in_job(model_jobs, "none");
        auto* grid = make_row({"mp-row", "mp-row-54"});
        if (index + 1 == shown.size()) grid->add_css_class("mp-row-last");
        if (model.path == selected_path_) grid->add_css_class("mp-row-selected");
        // Model: name and quantisation, then publisher · architecture · shape, or why llama.cpp can't load it.
        auto* name = column(2);
        name->set_hexpand(true);
        name->set_size_request(100, -1);
        name->set_valign(Gtk::Align::CENTER);
        auto* top = row(6);
        const std::string quant = quant_in_name(fs::path(model.path).filename().string());
        std::string shown_name = model.name;
        if (!quant.empty() && ends_with(to_lower(shown_name), to_lower(quant)) && shown_name.size() > quant.size()) {
            shown_name = shown_name.substr(0, shown_name.size() - quant.size());
            while (!shown_name.empty() && std::string("-._ ").find(shown_name.back()) != std::string::npos) shown_name.pop_back();
        }
        top->append(*clipped(shown_name, {"mp-strong", not_for_mason ? "mp-muted" : "mp-plain"}));
        // "IQ1_S · 1.6 bits/weight" from the header, with the low-precision line under it below 3.0.
        const std::string precision = profile ? precision_label(*profile, fs::path(model.path).filename().string()) : quant;
        if (!precision.empty()) top->append(*label(precision, {"mp-mono-small", "mp-muted"}));
        name->append(*top);
        if (profile && !precision_warning(*profile).empty()) name->append(*clipped(precision_warning(*profile), {"mp-note", "mp-tight"}));
        const Controller::PickState pick = c.pick_state(model.path);
        if (pick.kind != Controller::PickState::Kind::Selectable) {
            name->append(*clipped(pick.text, {"mp-note", "mp-tight"}));
        } else if (not_for_mason) {
            const std::string specialty = abilities::card_specialty(declared);
            name->append(*clipped(!specialty.empty() ? abilities::role_label(model, declared) + "; doesn't write code with Mason" : "Doesn't call tools", {"mp-note"}));
        } else {
            std::vector<std::string> facts;
            const std::string repository = model.repository();
            facts.push_back(!repository.empty() ? repository.substr(0, repository.find('/')) : model.source == "Mason downloads" ? "Mason download" : model.source);
            const std::string architecture = !declared.architecture.empty() ? declared.architecture : profile ? profile->architecture : "";
            if (!architecture.empty()) facts.push_back(architecture);
            const int64_t parameters = declared.parameters > 0 ? declared.parameters : profile ? profile->parameters : 0;
            if (parameters > 0) facts.push_back(abilities::parameter_words(parameters));
            if (in_job(model_jobs, "search")) facts.push_back(model.role() == "reranker" ? "reranker" : "embedding");
            if (!model.projector().empty()) facts.push_back("+ picture reader");
            name->append(*clipped(join(facts, " · "), {"mp-note"}));
        }
        grid->attach(*name, 0, 0);
        auto cell = [&](Gtk::Widget* widget, int at) {
            widget->set_size_request(widths[at], -1);
            widget->set_visible(!(narrow && (at == 1 || at == 3)));
            // A label asks for no more than its column: longer words end in "…" with the whole text as a tooltip.
            if (auto* text = dynamic_cast<Gtk::Label*>(widget)) {
                text->set_ellipsize(Pango::EllipsizeMode::END);
                text->set_max_width_chars(1);
                text->set_tooltip_text(text->get_text());
            }
            widget->set_valign(Gtk::Align::CENTER);
            grid->attach(*widget, at, 0);
        };
        cell(label(job_column(model_jobs), {not_for_mason ? "mp-muted" : "mp-plain"}), 1);
        const double weights = static_cast<double>(model.bytes);
        const auto record = all.find(abilities::key_of_file(model.path));
        const auto score = record == all.end() ? std::nullopt : test_from_json(record->second.test);
        if (!in_job(model_jobs,"code")) cell(label("—",{"mp-note"}),2);
        else if (c.testing_path == model.path) cell(label("Testing…",{"mp-note"}),2);
        else {
            std::string result = !score ? "Run test" : score->needs_retest() ? "Retest needed" : test_tests(*score);
            auto* test = button(result,[this,model,score] {
                std::string message = "Run the local coding test with " + model.name + "? This loads the model and checks count, clear, add and empty at two widths.";
                if (score && !score->needs_retest()) {
                    message += "\nLast test: " + test_tests(*score) + " · " + test_tools(*score) + " · " + test_speed(*score);
                    if (!score->failed_scenarios.empty()) message += "\nFailed: " + join(score->failed_scenarios,", ");
                }
                confirm(message,"Run test",[this,model] { controller_.run_test(model); });
            },false,!busy && !c.running && c.testing_path.empty() && model.startable() && pick.kind == Controller::PickState::Kind::Selectable);
            cell(test,2);
        }
        const ModelRecord* runs = record == all.end() ? nullptr : &record->second;
        if (not_for_mason || in_job(model_jobs, "search")) cell(label("—", {"mp-small-text", "mp-muted"}), 3);
        else cell(label(runs_text(runs), {"mp-small-text", !runs || runs->coding.runs == 0 ? "mp-muted" : runs_poor(runs) ? "mp-over" : "mp-plain"}), 3);
        auto* size = label(gb_text(weights), {"mp-mono", not_for_mason ? "mp-muted" : "mp-plain"});
        size->set_xalign(1);
        cell(size, 4);
        // The one action that fits the row.
        auto* action = row(0);
        action->set_halign(Gtk::Align::END);
        const bool loaded = c.server() && c.server()->model.path == model.path;
        const bool searching = search && (contains_ci(model.name, search->model) || contains_ci(search->model, model.name));
        if (loaded) action->append(*button("Details", [this,path = model.path] { selected_path_ = path; refresh(); }));
        else if (c.starting_path == model.path) action->append(*label("Loading", {"mp-small-text", "mp-tight", "mp-medium"}));
        else if (searching) action->append(*label("In use", {"mp-small-text", "mp-good", "mp-medium"}));
        else if (pick.kind == Controller::PickState::Kind::NeedsRuntime) action->append(*button("Update and load", [this, path = model.path] { controller_.update_runtime_and_load(path); }, false, !busy));
        else if (pick.kind == Controller::PickState::Kind::OwnRuntimeTooOld) action->append(*button("Release page", [this] { updates::open("https://github.com/ggml-org/llama.cpp/releases/latest"); }));
        else if (not_for_mason) {
            auto* why = Gtk::make_managed<Gtk::MenuButton>();
            why->set_child(*Gtk::make_managed<Gtk::Label>("Why?"));
            why->add_css_class("mp-link");
            auto* popover = Gtk::make_managed<Gtk::Popover>();
            auto* words = wrapped(model.verdict() + (abilities::card_specialty(declared).empty() ? ". Its model file doesn't declare tool calls, which Mason needs to write code." : ". Its card says it is for " + abilities::card_specialty(declared) + "."), {"mp-small-text"});
            words->set_max_width_chars(44);
            words->set_margin(10);
            popover->set_child(*words);
            why->set_popover(*popover);
            action->append(*why);
        } else if (in_job(model_jobs, "code")) action->append(*button("Load", [this, model] { prepare(model); }, false, !busy && model.startable()));
        else if (in_job(model_jobs, "pages")) action->append(*button("Use for pages", [this, model] { controller_.use_for_pages(model); }, false, !busy && model.startable()));
        cell(action, 5);
        // Choosing a row shows it in the panel.
        auto click = Gtk::GestureClick::create();
        click->signal_released().connect([this, path = model.path](int, double, double) {
            if (selected_path_ == path) return;
            selected_path_ = path;
            Glib::signal_idle().connect_once([this] { refresh(); });
        });
        grid->add_controller(click);
        parts::center_cells(*grid);
        table->append(*grid);
    }
    if (shown.empty()) {
        auto* empty = column(6, {"mp-row"});
        empty->set_margin_top(10);
        empty->append(*label(models.empty() ? "No model files were found on this PC." : "No model matches this filter.", {"mp-muted"}));
        table->append(*empty);
    }
    split->append(*table);
    body.append(*split);
    body.append(*pages);
}

Gtk::Widget* ModelsPage::detail_panel(const LocalModel& model) {
    Controller& c = controller_;
    const bool busy = !c.model_busy.empty() || c.download.has_value();
    const DeclaredAbilities declared = declared_of(model);
    const std::vector<std::string> jobs = jobs_of(model, declared);
    const MemoryProfile profile = profile_of(model.path) ? *profile_of(model.path) : read_profile(model);
    const std::optional<ModelRecord> record = records::find(abilities::key_of_file(model.path));
    auto* panel = column(12, {"mp-card", "mp-pad"});
    panel->set_size_request(360, -1);
    panel->set_valign(Gtk::Align::START);

    auto* title = row(8);
    const std::string quant = quant_in_name(fs::path(model.path).filename().string());
    auto* name = wrapped(model.name, {"mp-panel-name"});
    name->set_selectable(true);
    title->append(*name);
    const std::string precision = precision_label(profile, fs::path(model.path).filename().string());
    if (!precision.empty() && (precision != quant || !contains_ci(model.name, quant))) title->append(*label(precision, {"mp-mono-small", "mp-muted"}));
    panel->append(*title);
    if (const std::string warning = precision_warning(profile); !warning.empty()) panel->append(*wrapped(warning, {"mp-note"}));

    // A plain sentence from what it declares and its record.
    {
        std::string sentence;
        const bool code = in_job(jobs, "code"), pages = in_job(jobs, "pages");
        if (code && pages) sentence = "Writes code and reads pictures.";
        else if (code) sentence = "Writes code.";
        else if (pages) sentence = "Reads pictures; it doesn't write code with Mason.";
        else if (in_job(jobs, "search")) sentence = "Finds code by meaning for code search.";
        else sentence = model.verdict() + ".";
        if (record && record->coding.runs > 0) {
            sentence += " Finished " + std::to_string(record->coding.completed) + " of your " + std::to_string(record->coding.runs) + " coding runs";
            int wrong = 0;
            for (const auto& [family, tally] : record->tools) wrong += tally.failed;
            sentence += wrong > 0 ? ": " + std::to_string(wrong) + " tool calls went wrong in them." : ".";
        } else if (code) {
            sentence += std::string(" ") + records::kNoRuns;
        }
        panel->append(*wrapped(sentence, {"mp-note"}));
    }

    // FIT ON THIS PC at 8k, 32k and 128k (or the model's maximum).
    if (model.startable()) {
        panel->append(*label("FIT ON THIS PC", {"mp-caps"}));
        auto* rows = column(6);
        for (const FitRow& fit : fit_rows(profile, static_cast<double>(model.bytes), machine_)) {
            auto* line = Gtk::make_managed<Gtk::Grid>();
            line->set_column_spacing(8);
            auto* size = label(fit.label, {"mp-small-text"});
            size->set_size_request(44, -1);
            line->attach(*size, 0, 0);
            auto* bar = Gtk::make_managed<SegmentBar>(6, false);
            bar->set_parts({{fit.share, fit.tone == Tone::Good ? "mason_fit_good" : fit.tone == Tone::Tight ? "mason_fit_tight" : "mason_fit_over", 0.85}});
            line->attach(*bar, 1, 0);
            const auto estimate = assess(profile, memory_, fit.tokens);
            const bool tight = estimate.fit == Fit::Tight;
            auto* words = label(tight ? "tight fit" : fit.words, {"mp-small-text", tone_class(tight ? Tone::Tight : fit.tone)});
            line->set_tooltip_text(fit_detail(estimate, profile, false));
            words->set_size_request(90, -1);
            line->attach(*words, 2, 0);
            accessible(*line, fit.label + " context: " + (tight ? "tight fit" : fit.words));
            rows->append(*line);
        }
        // What the record says about the context used last, or the estimate.
        if (record) {
            for (const auto& [tokens, at] : record->contexts) {
                if (at.starts > 0 || at.start_failures > 0) {
                    rows->append(*wrapped(k_text(tokens) + " · " + records::context_note(tokens, &*record), {"mp-note"}));
                    break;
                }
            }
        }
        panel->append(*rows);
    }

    // WHAT IT CAN DO: declared, and your runs.
    panel->append(*label("WHAT IT CAN DO", {"mp-caps"}));
    {
        auto* list = column(5);
        int right = 0, wrong = 0;
        if (record) {
            for (const auto& [family, tally] : record->tools) {
                right += tally.ok;
                wrong += tally.failed;
            }
        }
        auto item = [&](bool yes, const std::string& ability, const std::string& rest) {
            auto* line = row(5);
            line->append(*label(yes ? "✓" : "○", {"mp-small-text", yes ? "mp-good" : "mp-muted"}));
            line->append(*label(ability, {"mp-small-text"}));
            line->append(*wrapped("· " + rest, {"mp-note"}));
            list->append(*line);
        };
        const bool tools = declared.tool_calls.value_or(false);
        item(tools, "Tool calls", std::string(tools ? "declared" : "not declared") + (right + wrong > 0 ? " · " + std::to_string(right) + " right, " + std::to_string(wrong) + " wrong in your runs" : " · not used yet"));
        const bool images = declared.reads_images();
        item(images, "Reads pictures", images ? "declared" : "not declared");
        const bool thinks = declared.reasons || !declared.reasoning.empty();
        item(thinks, "Thinking", thinks ? "declared" : "not declared");
        panel->append(*list);
    }

    // FILES, with their sizes; companion files are shown here, not as rows.
    panel->append(*label("FILES", {"mp-caps"}));
    {
        std::vector<std::string> files;
        if (model.transformers) files.push_back(fs::path(model.path).filename().string() + "/ · " + gb_text(static_cast<double>(model.bytes)));
        else {
            for (const fs::path& part : gguf_parts(model.path)) {
                std::error_code failure;
                files.push_back(part.filename().string() + " · " + gb_text(static_cast<double>(fs::file_size(part, failure))));
            }
        }
        if (!model.projector().empty()) {
            std::error_code failure;
            files.push_back(fs::path(model.projector()).filename().string() + " · " + gb_text(static_cast<double>(fs::file_size(model.projector(), failure))));
        }
        auto* text = wrapped(join(files, "\n"), {"mp-mono-small", "mp-muted"});
        text->set_selectable(true);
        panel->append(*text);
    }

    // Actions: one accent, and ⋯.
    auto* actions = row(8);
    actions->set_margin_top(4);
    const bool loaded = c.server() && c.server()->model.path == model.path;
    const Controller::PickState pick = c.pick_state(model.path);
    if (pick.kind == Controller::PickState::Kind::NeedsRuntime) {
        actions->append(*button("Update and load", [this, path = model.path] { controller_.update_runtime_and_load(path); }, true, !busy));
    } else if (loaded) {
        actions->append(*button("Open in chat", [this] {
            if (const ModelServer* server = controller_.server()) controller_.use(server->endpoint, server->model.name);
            open_chat.emit();
        }, true, c.model_ready()));
        actions->append(*button("Unload", [this] { controller_.stop_server(); }, false, !busy));
    } else if (in_job(jobs, "code") && in_job(jobs, "pages")) {
        actions->append(*button("Use for pages", [this, model] { controller_.use_for_pages(model); }, true, !busy && model.startable()));
        actions->append(*button("Set up for code", [this, model] { prepare(model); }, false, !busy && model.startable()));
    } else if (in_job(jobs, "code")) {
        actions->append(*button("Set up for code", [this, model] { prepare(model); }, true, !busy && model.startable()));
    } else if (in_job(jobs, "pages")) {
        actions->append(*button("Use for pages", [this, model] { controller_.use_for_pages(model); }, true, !busy && model.startable()));
    }
    for (Gtk::Widget* child = actions->get_first_child(); child; child = child->get_next_sibling()) child->add_css_class("mp-tall");
    auto* more = Gtk::make_managed<Gtk::MenuButton>();
    more->set_child(*Gtk::make_managed<Gtk::Label>("⋯"));
    more->add_css_class("mp-button");
    more->set_always_show_arrow(false);
    accessible(*more, "More");
    auto* popover = Gtk::make_managed<Gtk::Popover>();
    auto* menu = column(2);
    menu->set_margin(6);
    auto entry = [&](const std::string& text, std::function<void()> action, bool enabled = true) {
        auto* item = Gtk::make_managed<Gtk::Button>(text);
        item->add_css_class("flat");
        item->add_css_class("mp-menu-item");
        item->set_sensitive(enabled);
        if (auto* words = dynamic_cast<Gtk::Label*>(item->get_child())) words->set_xalign(0);
        item->signal_clicked().connect([popover, action] {
            popover->popdown();
            action();
        });
        menu->append(*item);
    };
    entry("Show in folder", [this, path = model.path] { show_in_folder(path); });
    entry("Copy path", [this, path = model.path] {
        get_clipboard()->set_text(path);
        controller_.notice.emit("Copied " + path);
    });
    entry("Copy model ID", [this, model] {
        const std::string id = controller_.server() && controller_.server()->model.path == model.path ? controller_.server()->endpoint.model : model.name;
        get_clipboard()->set_text(id);
        controller_.notice.emit("Copied " + id);
    });
    if (const std::string repository = model.repository(); !repository.empty()) {
        entry("View on Hugging Face", [this, repository] { open_uri(*this, "https://huggingface.co/" + repository); });
    }
    // Delete only what Mason downloaded; a folder the user added can be taken out of the library.
    if (model.source == "Mason downloads") entry("Delete", [this, model] { confirm_trash(model); }, !loaded && !busy);
    for (const std::string& folder : Preferences::load().model_folders) {
        if (starts_with(model.path, folder)) {
            entry("Remove from library", [this, folder] {
                Preferences preferences = Preferences::load();
                preferences.model_folders.erase(std::remove(preferences.model_folders.begin(), preferences.model_folders.end(), folder), preferences.model_folders.end());
                preferences.save();
                controller_.refresh_models();
            }, !busy);
            break;
        }
    }
    popover->set_child(*menu);
    more->set_popover(*popover);
    actions->append(*more);
    panel->append(*actions);
    return panel;
}

void ModelsPage::show_in_folder(const std::string& path) {
    GFile* file = g_file_new_for_path(path.c_str());
    GtkFileLauncher* launcher = gtk_file_launcher_new(file);
    g_object_unref(file);
    gtk_file_launcher_open_containing_folder(launcher, window_of(*this), nullptr, +[](GObject* source, GAsyncResult* result, gpointer) {
        GError* error = nullptr;
        gtk_file_launcher_open_containing_folder_finish(GTK_FILE_LAUNCHER(source), result, &error);
        if (error) g_error_free(error);
        g_object_unref(source);
    }, nullptr);
}

void ModelsPage::choose_folder() {
    GtkFileDialog* dialog = gtk_file_dialog_new();
    gtk_file_dialog_set_title(dialog, "Add a folder or drive to the library");
    struct Request {
        ModelsPage* page;
        std::shared_ptr<bool> alive;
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
        if (*request->alive) request->page->controller_.add_model_folder(chosen);
    }, new Request{this, alive_});
}

void ModelsPage::confirm_trash(const LocalModel& model) {
    const std::string heading = "Move " + model.name + " to the Trash?";
    const std::string body = gb_text(static_cast<double>(model.bytes)) + " will be freed. Mason stops listing it.";
    struct Request {
        ModelsPage* page;
        LocalModel model;
        std::shared_ptr<bool> alive;
    };
    auto* request = new Request{this, model, alive_};
    auto respond = +[](GObject*, const char* response, gpointer data) {
        auto* asked = static_cast<Request*>(data);
        if (!*asked->alive || std::string(response) != "trash") return;
        asked->page->selected_path_.clear();
        asked->page->controller_.trash_model(asked->model);
    };
    auto release = +[](gpointer data, GClosure*) { delete static_cast<Request*>(data); };
#if ADW_CHECK_VERSION(1, 5, 0)
    AdwDialog* dialog = adw_alert_dialog_new(heading.c_str(), body.c_str());
    adw_alert_dialog_add_responses(ADW_ALERT_DIALOG(dialog), "trash", "Move to Trash", "cancel", "Cancel", nullptr);
    adw_alert_dialog_set_response_appearance(ADW_ALERT_DIALOG(dialog), "trash", ADW_RESPONSE_DESTRUCTIVE);
    adw_alert_dialog_set_default_response(ADW_ALERT_DIALOG(dialog), "cancel");
    adw_alert_dialog_set_close_response(ADW_ALERT_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    adw_dialog_present(dialog, GTK_WIDGET(gobj()));
#else
    GtkWidget* dialog = adw_message_dialog_new(window_of(*this), heading.c_str(), body.c_str());
    adw_message_dialog_add_responses(ADW_MESSAGE_DIALOG(dialog), "trash", "Move to Trash", "cancel", "Cancel", nullptr);
    adw_message_dialog_set_response_appearance(ADW_MESSAGE_DIALOG(dialog), "trash", ADW_RESPONSE_DESTRUCTIVE);
    adw_message_dialog_set_default_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    adw_message_dialog_set_close_response(ADW_MESSAGE_DIALOG(dialog), "cancel");
    g_signal_connect_data(dialog, "response", G_CALLBACK(respond), request, release, GConnectFlags(0));
    gtk_window_present(GTK_WINDOW(dialog));
#endif
}

}  // namespace mason::app
