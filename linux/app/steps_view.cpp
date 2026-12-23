// Steps in the thread (docs/design/steps-and-rewind.md §2, board S1): the "Worked …" line opens to one row per step —
// consecutive calls of one kind are one step — and each row opens in place under itself: a file's first changed lines
// with "Open in Changes", a command's output in a dark terminal box, the files read, the pages checked.
// "Show full step details" (the ⋯ menu) opens every row with its whole output.
#include "window.hpp"

#include "scenes.hpp"

#include <set>

namespace mason::app {

namespace {

using scenes::Kind;
using scenes::Scene;

Gtk::Label* words(const std::string& text, const char* css) {
    auto* label = Gtk::make_managed<Gtk::Label>(text);
    label->set_xalign(0);
    if (css && *css) label->add_css_class(css);
    return label;
}

std::string base_name(const std::string& path) {
    const size_t slash = path.find_last_of('/');
    return slash == std::string::npos ? path : path.substr(slash + 1);
}

std::string stem(const std::string& path) {
    const std::string name = base_name(path);
    const size_t dot = name.find_last_of('.');
    return dot == std::string::npos || dot == 0 ? name : name.substr(0, dot);
}

/// The files a scene touched, in order, each once.
std::vector<std::string> scene_paths(const std::vector<Activity>& activities, const Scene& scene) {
    std::vector<std::string> paths;
    for (size_t i = scene.first; i <= scene.last() && i < activities.size(); i++) {
        if (scenes::is_search(activities[i].tool)) continue;
        const auto path = scenes::path_of(activities[i]);
        if (path && std::find(paths.begin(), paths.end(), *path) == paths.end()) paths.push_back(*path);
    }
    return paths;
}

const FileChange* change_of(const Turn& turn, const std::string& path) {
    for (const FileChange& change : turn.changes) {
        if (scenes::normalize(change.path) == path) return &change;
    }
    return nullptr;
}

/// What the edit scene made, as the board says it: "Created style.css", "Created 5 pages", "Edited app.js".
std::string edit_label(const Turn& turn, const std::vector<std::string>& paths, const std::string& fallback) {
    if (paths.empty()) return fallback;
    bool all_created = true, all_pages = true;
    for (const std::string& path : paths) {
        const FileChange* change = change_of(turn, path);
        all_created = all_created && change && change->created();
        all_pages = all_pages && (ends_with(to_lower(path), ".html") || ends_with(to_lower(path), ".htm"));
    }
    const std::string verb = all_created ? "Created " : "Edited ";
    if (paths.size() == 1) return verb + base_name(paths[0]);
    return verb + std::to_string(paths.size()) + (all_pages ? " pages" : " files");
}

/// "+19", "+12 −2": the lines the scene's files gained and lost in this request.
std::pair<int, int> edit_counts(const Turn& turn, const std::vector<std::string>& paths) {
    int added = 0, removed = 0;
    for (const std::string& path : paths) {
        const FileChange* change = change_of(turn, path);
        if (!change || change->opaque()) continue;
        const DiffCounts counts = diff_counts(change->before, change->deleted() ? "" : change->after);
        added += counts.added;
        removed += counts.removed;
    }
    return {added, removed};
}

/// The pages a page scene looked at, and the errors it found.
std::pair<size_t, size_t> page_counts(const std::vector<Activity>& activities, const Scene& scene) {
    std::set<std::string> pages;
    size_t errors = 0;
    for (size_t i = scene.first; i <= scene.last() && i < activities.size(); i++) {
        const Activity& call = activities[i];
        if (!trim(call.subject).empty()) pages.insert(trim(call.subject));
        if (scenes::failed(call)) errors++;
        const std::string result = to_lower(call.result);
        if (result.find("error") != std::string::npos && result.find("no error") == std::string::npos && result.find("0 error") == std::string::npos) errors++;
    }
    return {std::max<size_t>(1, pages.size()), errors};
}

/// The first changed lines of a file, then "N more lines · Open in Changes".
Gtk::Widget* diff_peek(const FileChange& change, bool full, const std::function<void()>& open_in_changes) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    box->add_css_class("step-diff");
    if (change.opaque()) {
        box->append(*words("A binary or large file, so there are no lines to show.", "step-note"));
        return box;
    }
    const std::vector<DiffLine> rows = visible_rows(diff_lines(change.before, change.deleted() ? "" : change.after));
    size_t changed = 0;
    for (const DiffLine& row : rows) changed += row.kind == '+' || row.kind == '-' ? 1 : 0;
    const size_t limit = full ? std::min<size_t>(rows.size(), 400) : std::min<size_t>(rows.size(), change.created() ? 4 : 8);
    auto* lines = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    lines->add_css_class("step-diff-lines");
    size_t shown_changed = 0;
    for (size_t i = 0; i < limit; i++) {
        const DiffLine& row = rows[i];
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 0);
        line->add_css_class("step-diff-row");
        if (row.kind == '+') line->add_css_class("step-added");
        else if (row.kind == '-') line->add_css_class("step-removed");
        auto* number = words(row.kind == 0 ? "" : std::to_string(row.number), "step-line-number");
        number->set_xalign(1);
        number->set_size_request(34, -1);
        line->append(*number);
        auto* text = words(row.kind == 0 ? "⋯" : replace_all(row.text, "\t", "    "), "step-line-text");
        text->set_selectable(true);
        text->set_hexpand(true);
        line->append(*text);
        lines->append(*line);
        shown_changed += row.kind == '+' || row.kind == '-' ? 1 : 0;
    }
    auto* scroll = Gtk::make_managed<Gtk::ScrolledWindow>();
    scroll->set_policy(Gtk::PolicyType::AUTOMATIC, Gtk::PolicyType::NEVER);
    scroll->set_child(*lines);
    box->append(*scroll);
    const size_t more = changed > shown_changed ? changed - shown_changed : 0;
    auto* footer = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 8);
    footer->add_css_class("step-diff-footer");
    auto* count = words(more == 0 ? (change.created() ? "The whole file" : "Every changed line") : std::to_string(more) + (more == 1 ? " more line" : " more lines"), "");
    count->set_hexpand(true);
    footer->append(*count);
    auto* open = Gtk::make_managed<Gtk::Button>("Open in Changes");
    open->add_css_class("flat");
    open->add_css_class("result-link");
    open->signal_clicked().connect([open_in_changes] { Glib::signal_idle().connect_once(open_in_changes); });
    footer->append(*open);
    box->append(*footer);
    return box;
}

/// A command's output in a dark terminal box: the command line first, the last lines, and how it ended.
Gtk::Widget* terminal_box(const Activity& call, bool full) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    box->add_css_class("step-terminal");
    box->append(*words("$ " + trim(replace_all(scenes::command_text(call), "\n", " ")), "step-terminal-command"));
    const scenes::CommandSummary summary = scenes::command(call);
    std::vector<std::string> lines;
    for (const std::string& line : split(replace_all(trim(summary.output), "\r\n", "\n"), '\n')) lines.push_back(line);
    while (!lines.empty() && trim(lines.back()).empty()) lines.pop_back();
    const size_t keep = full ? 400 : 12;
    std::string shown;
    if (lines.size() > keep) shown = "… " + std::to_string(lines.size() - keep) + " earlier lines\n";
    for (size_t i = lines.size() > keep ? lines.size() - keep : 0; i < lines.size(); i++) shown += lines[i] + (i + 1 < lines.size() ? "\n" : "");
    if (!trim(shown).empty()) {
        auto* output = words(shown, "step-terminal-output");
        output->set_selectable(true);
        output->set_wrap(true);
        output->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
        box->append(*output);
    }
    std::string ending;
    if (call.state == "running") ending = "Running…";
    else if (call.state == "denied") ending = call.rule.empty() ? "Declined" : call.rule;
    else if (call.state == "skipped") ending = "Skipped: the model asked for this exact call three times in a row";
    else if (summary.exit_code) ending = *summary.exit_code == 0 ? "Finished · exit 0" : "Exit " + std::to_string(*summary.exit_code);  // a nonzero exit is a result, not a failure to run
    else ending = call.state == "failed" ? "Failed" : "Finished";
    if (summary.passed || summary.failed) ending += " · " + std::to_string(summary.passed.value_or(0)) + " passed" + (summary.failed && *summary.failed > 0 ? ", " + std::to_string(*summary.failed) + " failed" : "");
    box->append(*words(ending, "step-terminal-command"));
    return box;
}

}  // namespace

Gtk::Widget* MainWindow::steps_view(const Turn& turn, const std::vector<Activity>& activities) {
    auto* list = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 0);
    list->add_css_class("step-list");
    const std::vector<Scene> found = scenes::group(activities);
    // Compactions are muted lines between the steps where they happened (small-model-harness.md §6).
    size_t next_note = 0;
    const auto notes_until = [&](size_t at) {
        for (; next_note < turn.notes.size() && turn.notes[next_note].at <= at; next_note++) {
            const TurnNote& note = turn.notes[next_note];
            if (note.kind != "check" || note.state != kNoteState) continue;
            auto* line = words(note.text, "step-note");
            line->add_css_class("dim-label");
            line->set_margin_start(30);
            line->set_margin_top(4);
            line->set_margin_bottom(4);
            list->append(*line);
        }
    };
    for (const Scene& scene : found) {
        notes_until(turn.first_activity + scene.first);
        const std::string key = turn.id + "|" + std::to_string(scene.first);
        const bool open = full_steps_ || steps_open_.count(key) > 0;
        const std::vector<std::string> paths = scene_paths(activities, scene);
        // The row: chevron, kind glyph, label, and the detail at the right.
        auto* button = Gtk::make_managed<Gtk::Button>();
        button->add_css_class("flat");
        button->add_css_class("step-row");
        if (open) button->add_css_class("step-row-open");
        auto* line = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
        auto* chevron = Gtk::make_managed<Gtk::Image>();
        chevron->set_from_icon_name(open ? "pan-down-symbolic" : "pan-end-symbolic");
        chevron->set_pixel_size(10);
        chevron->add_css_class(open ? "step-chevron-open" : "step-chevron");
        line->append(*chevron);
        const char* glyph = "•";
        const char* glyph_css = "step-glyph";
        std::string label = scenes::label(scene, activities);
        std::string detail;
        int added = 0, removed = 0;
        bool failed = false;
        for (size_t i = scene.first; i <= scene.last() && i < activities.size(); i++) failed = failed || scenes::failed(activities[i]);
        switch (scene.kind) {
            case Kind::Read: {
                glyph = "◔";
                std::vector<std::string> names;
                for (const std::string& path : paths) names.push_back(base_name(path));
                if (names.size() > 3) names = {names[0], names[1], names[2], "and " + std::to_string(paths.size() - 3) + " more"};
                detail = join(names, ", ");
                break;
            }
            case Kind::Edit: {
                glyph = "✎";
                glyph_css = "step-glyph-good";
                label = edit_label(turn, paths, label);
                std::tie(added, removed) = edit_counts(turn, paths);
                if (paths.size() > 1) {
                    std::vector<std::string> names;
                    for (const std::string& path : paths) names.push_back(stem(path));
                    if (names.size() > 5) names = {names[0], names[1], names[2], names[3], "and " + std::to_string(paths.size() - 4) + " more"};
                    detail = join(names, ", ");
                }
                break;
            }
            case Kind::Command: {
                glyph = ">_";
                glyph_css = "step-glyph-command";
                if (scene.count == 1) {
                    const Activity& call = activities[scene.first];
                    const scenes::CommandSummary summary = scenes::command(call);
                    const bool bad = scenes::command_failed(call);
                    failed = bad;
                    detail = call.state == "running" ? "Running" : bad ? (summary.exit_code ? "Exit " + std::to_string(*summary.exit_code) : "Failed") : "Finished";
                } else {
                    size_t bad = 0;
                    for (size_t i = scene.first; i <= scene.last(); i++) bad += scenes::command_failed(activities[i]) ? 1 : 0;
                    failed = bad > 0;
                    detail = bad == 0 ? "All finished" : std::to_string(bad) + " failed";
                }
                break;
            }
            case Kind::Page: {
                glyph = "◎";
                glyph_css = "step-glyph-good";
                label = "Checked in a browser";
                const auto [pages, errors] = page_counts(activities, scene);
                detail = std::to_string(pages) + (pages == 1 ? " page" : " pages") + " · " + (errors == 0 ? std::string("no errors") : std::to_string(errors) + (errors == 1 ? " error" : " errors"));
                failed = errors > 0;
                break;
            }
            case Kind::Helper: glyph = "⚑"; break;
            case Kind::Computer: {
                // "Used Paint · 3 steps" (computer-use.md §11.4); a refusal marks the row.
                glyph = "▣";
                glyph_css = "step-glyph-good";
                std::vector<Activity> calls(activities.begin() + static_cast<long>(scene.first), activities.begin() + static_cast<long>(std::min(scene.last() + 1, activities.size())));
                size_t refused = 0;
                for (const std::string& step : scenes::computer_steps(calls)) refused += starts_with(step, "✕") ? 1 : 0;
                failed = refused > 0;
                if (refused > 0) detail = std::to_string(refused) + " refused";
                break;
            }
            case Kind::Other: break;
        }
        // A step a saved rule refused says which one (review-fixes.md §1).
        for (size_t i = scene.first; i <= scene.last() && i < activities.size(); i++) {
            if (!activities[i].rule.empty()) detail = activities[i].rule;
        }
        auto* mark = words(glyph, failed && scene.kind != Kind::Read ? "step-glyph-bad" : glyph_css);
        mark->set_size_request(14, -1);
        mark->set_xalign(0.5);
        line->append(*mark);
        auto* title = Gtk::make_managed<Gtk::Label>();
        if (scene.kind == Kind::Command && scene.count == 1 && starts_with(label, "Ran ")) {
            title->set_markup("Ran <span font_family=\"monospace\" size=\"92%\">" + escape(label.substr(4)) + "</span>");
        } else {
            title->set_text(label);
        }
        title->set_xalign(0);
        title->set_hexpand(true);
        title->set_ellipsize(Pango::EllipsizeMode::END);
        title->add_css_class("step-label");
        line->append(*title);
        if (!detail.empty()) {
            auto* right = words(detail, failed ? "step-detail-bad" : scene.kind == Kind::Command || scene.kind == Kind::Page ? "step-detail-good" : "step-detail");
            right->set_ellipsize(Pango::EllipsizeMode::END);
            right->set_max_width_chars(48);
            line->append(*right);
        }
        if (scene.kind == Kind::Edit && (added > 0 || removed > 0)) {
            auto* figures = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 4);
            if (added > 0) figures->append(*words("+" + std::to_string(added), "figure-added"));
            if (removed > 0) figures->append(*words("−" + std::to_string(removed), "figure-removed"));
            figures->add_css_class("monospace-figure");
            line->append(*figures);
        }
        button->set_child(*line);
        button->set_tooltip_text(open ? "Fold this step" : "Show this step");
        gtk_accessible_update_property(GTK_ACCESSIBLE(button->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, (label + (detail.empty() ? "" : ", " + detail) + (open ? ", open" : ", folded")).c_str(), -1);
        button->signal_clicked().connect([this, key] {
            if (full_steps_) return;
            if (!steps_open_.erase(key)) steps_open_.insert(key);
            Glib::signal_idle().connect_once([this] { refresh_transcript(); });
        });
        if (full_steps_) button->set_can_target(false);
        list->append(*button);
        // A search that failed says why in its result (search-providers.md §4) and offers the way to change provider.
        {
            const Activity* failed_search = nullptr;
            for (size_t i = scene.first; i <= scene.last() && i < activities.size(); i++) {
                if (activities[i].tool == "web_search" && activities[i].state == "failed") failed_search = &activities[i];
            }
            if (failed_search) {
                auto* why = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 6);
                why->add_css_class("step-search-failed");
                why->set_margin_start(36);
                if (!trim(failed_search->result).empty()) {
                    auto* said = words(utf8_prefix(trim(failed_search->result), 300), "step-note");
                    said->set_wrap(true);
                    said->set_hexpand(true);
                    said->set_xalign(0);
                    why->append(*said);
                }
                auto* link = Gtk::make_managed<Gtk::Button>("Search settings");
                link->add_css_class("flat");
                link->add_css_class("note-text-button");
                link->set_valign(Gtk::Align::START);
                link->signal_clicked().connect([this] { open_settings(); });
                why->append(*link);
                list->append(*why);
            }
        }
        if (!open) continue;
        // The step opened in place.
        auto* body = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
        body->add_css_class("step-body");
        switch (scene.kind) {
            case Kind::Edit: {
                size_t shown = 0;
                for (const std::string& path : paths) {
                    const FileChange* change = change_of(turn, path);
                    if (!change) continue;
                    if (++shown > (full_steps_ ? 40u : 3u)) {
                        body->append(*words(std::to_string(paths.size() - shown + 1) + " more files are in Changes.", "step-note"));
                        break;
                    }
                    if (paths.size() > 1) body->append(*words(change->path, "step-file-name"));
                    const std::string target = change->path;
                    body->append(*diff_peek(*change, full_steps_, [this, target] {
                        review_path_ = target;
                        changes_filter_.reset();
                        open_panel("changes");
                    }));
                }
                if (shown == 0) {
                    const Activity& last = activities[scene.last()];
                    body->append(*words(trim(last.result).empty() ? "No change was kept for this step." : utf8_prefix(trim(last.result), 600), "step-note"));
                }
                break;
            }
            case Kind::Command:
                for (size_t i = scene.first; i <= scene.last(); i++) body->append(*terminal_box(activities[i], full_steps_));
                break;
            case Kind::Read: {
                auto* files = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 2);
                for (size_t i = scene.first; i <= scene.last(); i++) {
                    const Activity& call = activities[i];
                    const std::string what = scenes::is_search(call.tool) ? "Searched " + trim(call.subject) : trim(call.subject).empty() ? label_of(call.tool) : trim(call.subject);
                    files->append(*words(what + (call.state == "completed" ? "" : " · " + call.state), "step-file-name"));
                    if (full_steps_ && !trim(call.result).empty()) {
                        auto* result = words(utf8_prefix(trim(call.result), 4000), "step-output");
                        result->set_selectable(true);
                        result->set_wrap(true);
                        result->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
                        files->append(*result);
                    }
                }
                body->append(*files);
                break;
            }
            case Kind::Computer:
                // One line a step; a refusal in plain words with ✕; the screenshot on click (board C).
                for (size_t i = scene.first; i <= scene.last() && i < activities.size(); i++) {
                    const Activity& call = activities[i];
                    for (const std::string& step : scenes::computer_steps({call})) {
                        const bool refused = starts_with(step, "✕");
                        auto* text = words(refused ? step : "✓ " + step, refused ? "computer-step-refused" : "computer-step");
                        text->set_wrap(true);
                        text->set_xalign(0);
                        body->append(*text);
                    }
                    std::error_code missing;
                    if (!call.image.empty() && fs::exists(call.image, missing)) {
                        auto* holder = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
                        auto* show = Gtk::make_managed<Gtk::Button>("Show the screenshot");
                        show->add_css_class("flat");
                        show->add_css_class("note-text-button");
                        show->set_halign(Gtk::Align::START);
                        const std::string image = call.image;
                        show->signal_clicked().connect([holder, show, image] {
                            auto* picture = Gtk::make_managed<Gtk::Picture>();
                            picture->set_filename(image);
                            picture->set_can_shrink(true);
                            picture->set_content_fit(Gtk::ContentFit::CONTAIN);
                            picture->set_size_request(-1, 300);
                            holder->append(*picture);
                            show->set_visible(false);
                        });
                        holder->append(*show);
                        body->append(*holder);
                    }
                }
                break;
            default:
                for (size_t i = scene.first; i <= scene.last(); i++) {
                    const Activity& call = activities[i];
                    body->append(*words(label_of(call.tool) + (trim(call.subject).empty() ? "" : " · " + utf8_prefix(trim(replace_all(call.subject, "\n", " ")), 160)), "step-file-name"));
                    const std::string result = trim(call.result);
                    if (!result.empty()) {
                        auto* text = words(full_steps_ ? utf8_prefix(result, 12000) : utf8_prefix(result, 600), "step-output");
                        text->set_selectable(true);
                        text->set_wrap(true);
                        text->set_wrap_mode(Pango::WrapMode::WORD_CHAR);
                        body->append(*text);
                    }
                }
        }
        list->append(*body);
    }
    notes_until(static_cast<size_t>(-1));
    return list;
}

std::string MainWindow::steps_print(const Turn& turn) const {
    std::string print = full_steps_ ? "F" : "-";
    for (const std::string& key : steps_open_) {
        if (starts_with(key, turn.id + "|")) print += key.substr(turn.id.size()) + ",";
    }
    return print;
}

}  // namespace mason::app
