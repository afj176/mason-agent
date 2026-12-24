#include "helpers.hpp"

#include "workspace.hpp"

#include <algorithm>
#include <set>

namespace mason::helpers {

namespace {

std::string clip(const std::string& text, size_t limit) { return utf8_length(text) > limit ? utf8_prefix(text, limit - 1) + "…" : text; }

json check_json(const Check& check) { return {{"what", check.what}, {"passed", check.passed}}; }

Check check_from(const json& item) { return {item.value("what", ""), item.value("passed", false)}; }

/// "a.js", "a.js and b.css", "a.js, b.css and 3 more"
std::string file_words(const std::vector<std::string>& files) {
    if (files.empty()) return "no files";
    if (files.size() == 1) return files[0];
    if (files.size() == 2) return files[0] + " and " + files[1];
    if (files.size() == 3) return files[0] + ", " + files[1] + " and " + files[2];
    return files[0] + ", " + files[1] + " and " + std::to_string(files.size() - 2) + " more";
}

}  // namespace

json Report::to_json() const {
    json changed = json::array();
    for (const FileChanged& file : files_changed) changed.push_back({{"path", file.path}, {"added", file.added}, {"removed", file.removed}});
    json ran = json::array();
    for (const Check& check : checks) ran.push_back(check_json(check));
    json value = {{"done", done}, {"summary", summary}, {"files_changed", changed}, {"checks", ran}, {"caught", caught}, {"steps", steps}};
    if (!stopped_because.empty()) value["stopped_because"] = stopped_because;
    return value;
}

std::string Card::to_text() const {
    json listed = json::array();
    for (const Row& row : rows) listed.push_back({{"tool", row.tool}, {"subject", row.subject}, {"state", row.state}, {"added", row.added}, {"removed", row.removed}});
    json entries = json::array();
    for (const Caught& entry : caught) entries.push_back({{"kind", entry.kind}, {"detail", entry.detail}, {"at", entry.at}});
    json ran = json::array();
    for (const Check& check : checks) ran.push_back(check_json(check));
    json value = {{"task", task}, {"model", model}, {"contextK", context_k}, {"files", files}, {"step", step}, {"running", running}, {"rows", listed}, {"caught", entries}, {"checks", ran}};
    if (report) value["report"] = report->to_json();
    return value.dump(-1, ' ', false, json::error_handler_t::replace);
}

std::optional<Card> Card::from_text(const std::string& text) {
    if (text.empty()) return std::nullopt;
    const json value = json::parse(text, nullptr, false);
    if (!value.is_object()) return std::nullopt;
    Card card;
    card.task = value.value("task", "");
    card.model = value.value("model", "");
    card.context_k = value.value("contextK", 0);
    for (const json& item : value.value("files", json::array())) {
        if (item.is_string()) card.files.push_back(item.get<std::string>());
    }
    card.step = value.value("step", 0);
    card.running = value.value("running", false);
    for (const json& item : value.value("rows", json::array())) {
        if (item.is_object()) card.rows.push_back({item.value("tool", ""), item.value("subject", ""), item.value("state", ""), item.value("added", 0), item.value("removed", 0)});
    }
    for (const json& item : value.value("caught", json::array())) {
        if (item.is_object()) card.caught.push_back({item.value("kind", ""), "", item.value("at", ""), item.value("detail", "")});
    }
    for (const json& item : value.value("checks", json::array())) {
        if (item.is_object()) card.checks.push_back(check_from(item));
    }
    if (value.contains("report") && value["report"].is_object()) {
        const json& saved = value["report"];
        Report report;
        report.done = saved.value("done", false);
        report.summary = saved.value("summary", "");
        for (const json& item : saved.value("files_changed", json::array())) {
            if (item.is_object()) report.files_changed.push_back({item.value("path", ""), item.value("added", 0), item.value("removed", 0)});
        }
        for (const json& item : saved.value("checks", json::array())) {
            if (item.is_object()) report.checks.push_back(check_from(item));
        }
        report.caught = saved.value("caught", 0);
        report.steps = saved.value("steps", 0);
        report.stopped_because = saved.value("stopped_because", "");
        card.report = report;
    }
    return card;
}

std::string first_line(const std::string& task, size_t limit) {
    const std::string trimmed = trim(task);
    const size_t end = trimmed.find('\n');
    return clip(trim(trimmed.substr(0, end)), limit);
}

std::string title(const Card& card) { return "Helper · " + first_line(card.task); }

std::string subtitle(const Card& card) {
    return (card.model.empty() ? std::string("The same model") : card.model) + " · fresh context " + std::to_string(std::max(1, card.context_k)) + "K · may edit " + file_words(card.files) +
           " · same access level as this run";
}

std::string live_line(const Card& card) {
    return "↳ helper · " + first_line(card.task, 60) + " · " + file_words(card.files) + " only · " +
           (card.running ? "running step " + std::to_string(std::max(1, card.step)) : (card.report && card.report->done ? "done" : "stopped"));
}

std::string closing(const Card& card) {
    if (!card.report) return "";
    const std::string summary = trim(card.report->summary);
    return "Report sent back to the main run: " + (summary.empty() ? (card.report->done ? "done." : "stopped: " + card.report->stopped_because + ".") : clip(replace_all(summary, "\n", " "), 300));
}

std::string not_written(const std::vector<std::string>& files) {
    std::string listed;
    for (size_t i = 0; i < files.size(); i++) listed += (i ? ", " : "") + files[i];
    return "Not written: this helper may only change " + listed + ".";
}

std::string normalize(const std::string& path) {
    std::string text = replace_all(trim(path), "\\", "/");
    while (starts_with(text, "./")) text = text.substr(2);
    while (starts_with(text, "/")) text = text.substr(1);
    std::string clean = fs::path(text).lexically_normal().generic_string();
    if (clean == ".") clean.clear();
    while (!clean.empty() && clean.back() == '/') clean.pop_back();
    return clean;
}

bool in_scope(const std::vector<std::string>& files, const std::string& path) {
    const std::string wanted = normalize(path);
    return !wanted.empty() && std::any_of(files.begin(), files.end(), [&](const std::string& file) { return normalize(file) == wanted; });
}

std::string stopped_because(const std::string& code) {
    if (code == "done") return "";
    if (code == "model_loop") return "loop";
    if (code == "step_limit") return "step limit";
    if (code == "time_limit") return "time limit";
    if (code == "model_stuck") return "stuck";
    if (code == "model_unavailable") return "model unavailable";
    if (code == "model_dropped") return "model server dropped";
    if (code == "empty_reply") return "empty replies";
    if (code == "blocked") return "blocked";
    if (code == "question") return "question";
    if (code == "stopped") return "stopped";
    return code.empty() ? "failed" : code == "failed" ? "failed" : code;
}

bool is_check(const std::string& tool) {
    static const std::set<std::string> checks = {"run_shell", "run_command", "run_workflow", "check_page", "browse_page", "poll_job"};
    return checks.count(tool) > 0;
}

Report report_of(const Session& helper) {
    Report report;
    if (helper.turns.empty()) {
        report.stopped_because = "failed";
        report.summary = clip(helper.detail, kSummaryLimit);
        return report;
    }
    const Turn& turn = helper.turns.back();
    const std::string code = helper.ending ? helper.ending->code : "";
    report.done = helper.state == "Completed";
    if (!report.done) report.stopped_because = stopped_because(code);
    std::string summary = trim(turn.answer);
    if (summary.empty()) summary = trim(helper.detail);
    report.summary = clip(summary, kSummaryLimit);
    for (const FileChange& change : turn.changes) {
        const DiffCounts counts = change.opaque() ? DiffCounts{} : diff_counts(change.from(), change.deleted() ? "" : change.after);
        report.files_changed.push_back({change.path, counts.added, counts.removed});
    }
    for (size_t i = turn.first_activity; i < helper.activities.size(); i++) {
        const Activity& activity = helper.activities[i];
        if (activity.state == "skipped") continue;
        report.steps++;
        if (is_check(activity.tool) && (activity.state == "completed" || activity.state == "failed")) report.checks.push_back({clip(activity.subject, 160), activity.state == "completed"});
    }
    if (report.checks.size() > 8) report.checks.erase(report.checks.begin(), report.checks.end() - 8);
    report.caught = static_cast<int>(turn.caught.size());
    return report;
}

std::string system_prompt(const std::vector<std::string>& files, const std::string& contents) {
    std::string listed;
    for (const std::string& file : files) listed += "\n- " + file;
    return "You are a helper of Mason Agent, a coding agent on Linux. Another run gave you one task. Workspace root is '.': write every path relative to it.\n"
           "You may change only these files (create them if they do not exist yet):" + listed + "\n"
           "You may read any file in the project. Any edit to another file is refused. Call one tool at a time. You cannot start another helper.\n"
           "Make the change the task asks for, check it when the task says how or a quick check exists, then reply in plain text with a short summary "
           "(at most a few sentences) of what you did and what you checked. Do not claim a check passed unless you ran it.\n"
           "The listed files as they are now:\n" + contents;
}

}  // namespace mason::helpers
