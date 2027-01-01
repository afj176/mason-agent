#include "session.hpp"
#include "chat.hpp"
#include "planning.hpp"
#include "session_changes.hpp"
#include "session_lock.hpp"
#include "visible.hpp"

#include <algorithm>
#include <condition_variable>
#include <map>
#include <set>
#include <thread>

namespace mason {

std::string permission_label(Permission permission) {
    switch (permission) {
        case Permission::ReadOnly: return "read-only";
        case Permission::ReviewEdits: return "review edits";
        case Permission::WorkspaceEdits: return "workspace edits";
        case Permission::Auto: return "auto (sandboxed)";
        case Permission::FullAccess: return "full access";
    }
    return "";
}

std::string permission_key(Permission permission) {
    switch (permission) {
        case Permission::ReadOnly: return "readOnly";
        case Permission::ReviewEdits: return "reviewEdits";
        case Permission::WorkspaceEdits: return "workspaceEdits";
        case Permission::Auto: return "auto";
        case Permission::FullAccess: return "full";
    }
    return "reviewEdits";
}

Permission permission_from_key(const std::string& key) {
    if (key == "readOnly") return Permission::ReadOnly;
    if (key == "workspaceEdits") return Permission::WorkspaceEdits;
    if (key == "auto") return Permission::Auto;
    if (key == "full") return Permission::FullAccess;
    return Permission::ReviewEdits;
}

std::string RepeatStop::call() const {
    const std::string label = replace_all(tool, "_", " ");
    const std::string about = replace_all(subject, "\n", " ");
    return about.empty() ? label : label + " " + about;
}

namespace {
std::string kept_or_not(bool kept) { return kept ? "Your work so far is kept." : "Nothing was changed."; }
}  // namespace

std::string RepeatStop::detail() const {
    if (tool.empty()) return who() + " kept repeating itself, so Mason stopped it. " + kept_or_not(kept);
    return who() + " kept repeating " + call() + " with the same result, so Mason stopped it. " + kept_or_not(kept);
}

std::string RepeatStop::explanation() const {
    if (tool.empty()) return who() + " wrote the same text over and over" + (times > 1 ? ", " + std::to_string(times) + " replies in a row" : "") + ". Mason stopped here instead of looping. " + kept_or_not(kept);
    return who() + " asked for " + call() + " " + std::to_string(times) + " times in a row and got the same result each time. Mason skipped the last one and stopped here instead of looping. " + kept_or_not(kept);
}

std::optional<EndingStyle> ending_style(const std::string& code) {
    static const std::map<std::string, EndingStyle> table = {
        {"done", {"✓", "success", "Done", "model finished"}},
        {"question", {"?", "accent", "Needs your answer", "model asked"}},
        {"model_loop", {"↻", "warning", "Model looped", "model"}},
        {"model_stuck", {"⊘", "warning", "Model stuck", "model"}},
        {"step_limit", {"⏸", "warning", "Paused at the step limit", "Mason limit"}},
        {"time_limit", {"⏸", "warning", "Paused at the time limit", "Mason limit"}},
        {"model_dropped", {"⏸", "warning", "Paused: the model server dropped", "model server"}},
        {"empty_reply", {"⏸", "warning", "Paused: the model sent no answer", "model"}},
        {"blocked", {"⊘", "warning", "Blocked by checks", "project"}},
        {"stopped", {"■", "neutral", "Stopped by you", "you"}},
        {"model_unavailable", {"✗", "danger", "Model unavailable", "model server"}},
        {"failed", {"✗", "danger", "Failed", "Mason"}},
    };
    const auto found = table.find(code);
    if (found == table.end()) return std::nullopt;
    return found->second;
}

std::string ending_hint(const std::string& code, bool terminal) {
    // The app has no slash commands, so its hints name the place instead.
    const std::string larger = terminal ? "choose a larger model with /model." : "choose a larger model.";
    if (code == "model_loop") return std::string(RepeatStop::kOrigin) + " Send another message to continue, or " + larger;
    if (code == "model_stuck") return std::string(RepeatStop::kOrigin) + " Try rephrasing, or " + larger;
    if (code == "step_limit" || code == "time_limit") return terminal ? "Type /continue to resume this request with a fresh step budget, or send another message." : "Continue resumes this request with a fresh step budget, or send another message.";
    if (code == "model_dropped") return terminal ? "Type /continue when the model server is back to ask for the same step again." : "Continue asks for the same step again once the model server is back.";
    if (code == "empty_reply") return terminal ? "Type /continue to ask again, or choose another model with /model." : "Continue asks again, or choose another model.";
    if (code == "model_unavailable") return terminal ? "Start it again with /models, or choose another with /model." : "Start it again in Models, or choose another model.";
    return "";
}

std::string finished_note(const Session& session) {
    if (session.state != "Completed" || !session.ending || session.ending->code != "done") return "";
    const bool check = !session.verification.empty() && starts_with(session.detail, session.verification);
    return visible::line(trim(check ? session.detail.substr(session.verification.size()) : session.detail));
}

json message_json(const ChatMessage& message) {
    json item = {{"role", message.role}, {"content", message.content}};
    if (!message.tool_calls.empty()) {
        item["toolCalls"] = json::array();
        for (const ToolCall& call : message.tool_calls) item["toolCalls"].push_back({{"id", call.id}, {"name", call.name}, {"arguments", call.arguments}});
    }
    if (!message.tool_call_id.empty()) item["toolCallId"] = message.tool_call_id;
    if (!message.images.empty()) item["images"] = message.images;
    if (!message.reasoning.empty()) item["reasoning"] = message.reasoning;
    return item;
}

ChatMessage message_from_json(const json& item) {
    ChatMessage message{item.value("role", ""), item.value("content", ""), {}, item.value("toolCallId", "")};
    for (const json& call : item.value("toolCalls", json::array())) message.tool_calls.push_back({call.value("id", ""), call.value("name", ""), call.value("arguments", "{}")});
    for (const json& image : item.value("images", json::array())) {
        if (image.is_string()) message.images.push_back(image.get<std::string>());
    }
    message.reasoning = item.value("reasoning", "");
    return message;
}

namespace {
json caught_json(const std::vector<Caught>& entries) {
    json list = json::array();
    for (const Caught& entry : entries) {
        json item = {{"kind", entry.kind}, {"at", entry.at}, {"detail", entry.detail}};
        if (!entry.activity_id.empty()) item["activityId"] = entry.activity_id;
        list.push_back(std::move(item));
    }
    return list;
}
std::vector<Caught> caught_from_json(const json& list) {
    // Kinds only sessions from older versions hold: results of checks Mason no longer runs. They are not read.
    static const std::set<std::string> retired = {"visual_no", "early_finish", "regression"};
    std::vector<Caught> entries;
    if (!list.is_array()) return entries;
    for (const json& item : list) {
        if (item.is_object() && item.value("kind", "") != "" && !retired.count(item.value("kind", ""))) entries.push_back({item.value("kind", ""), item.value("activityId", ""), item.value("at", now_iso()), item.value("detail", "")});
    }
    return entries;
}
}  // namespace

namespace caught {
namespace {
struct KindWords {
    const char* kind;
    const char* label;
    const char* one;
    const char* many;
};
const KindWords kWords[] = {
    {"loop", "Stopped a loop", "loop stopped", "loops stopped"},
    // A repeat the model was told about (or the user let go on), with nothing skipped or stopped.
    {"loop_warned", "Warned about a loop", "loop warned", "loops warned"},
    {"script_error", "Caught a JavaScript error", "JavaScript error", "JavaScript errors"},
    {"check_failed", "Handed back a failed check", "failed check handed back", "failed checks handed back"},
    {"format", "Fixed a malformed reply", "malformed reply fixed", "malformed replies fixed"},
    {"recovered_call", "Recovered a tool call", "tool call recovered", "tool calls recovered"},
    {"escaped_write", "Refused an escaped write", "escaped write refused", "escaped writes refused"},
    {"path", "Corrected a path", "path corrected", "paths corrected"},
    {"stale_edit", "Made it re-read a changed file", "re-read of a changed file", "re-reads of changed files"},
    {"type_note", "Reported type errors", "type error report", "type error reports"},
    // A compaction is not on the ledger (small-model-harness.md §6): it is a muted line in the thread. Entries older
    // sessions recorded for it are left out of the counts.
};
const KindWords* words(const std::string& kind) {
    for (const KindWords& item : kWords) {
        if (kind == item.kind) return &item;
    }
    return nullptr;
}
}  // namespace

const std::vector<std::string>& kinds() {
    static const std::vector<std::string> list = [] {
        std::vector<std::string> names;
        for (const KindWords& item : kWords) names.push_back(item.kind);
        return names;
    }();
    return list;
}

std::string label(const std::string& kind) {
    const KindWords* found = words(kind);
    return found ? found->label : kind;
}

std::string counted(const std::string& kind, int count) {
    const KindWords* found = words(kind);
    return std::to_string(count) + " " + (found ? (count == 1 ? found->one : found->many) : kind);
}

std::vector<std::pair<std::string, int>> breakdown(const std::vector<Caught>& entries) {
    std::vector<std::pair<std::string, int>> rows;
    for (const std::string& kind : kinds()) {
        const int count = static_cast<int>(std::count_if(entries.begin(), entries.end(), [&](const Caught& entry) { return entry.kind == kind; }));
        if (count > 0) rows.emplace_back(kind, count);
    }
    return rows;
}

std::string outcome(const std::vector<Caught>& entries) {
    std::vector<std::string> parts;
    int total = 0;
    for (const auto& [kind, count] : breakdown(entries)) {
        parts.push_back(counted(kind, count));
        total += count;
    }
    if (total == 0) return "";
    return "Mason caught " + std::to_string(total) + ": " + join(parts, ", ");
}
}  // namespace caught

namespace {
json change_json(const FileChange& change) {
    json item = {{"path", change.path}, {"after", change.after}};
    if (change.before) item["before"] = *change.before;
    if (!change.before_blob.empty()) item["beforeBlob"] = change.before_blob;
    if (!change.after_blob.empty()) item["afterBlob"] = change.after_blob;
    if (change.after_missing) item["afterMissing"] = true;
    if (change.by_command) item["byCommand"] = true;
    if (change.noted) item["noted"] = true;
    if (change.yours) item["yours"] = true;
    if (change.executable) item["executable"] = true;
    if (change.since) {
        item["since"] = json::object();
        if (change.since->text) item["since"]["text"] = *change.since->text;
        if (!change.since->blob.empty()) item["since"]["blob"] = change.since->blob;
    }
    return item;
}

FileChange change_from_json(const json& change) {
    FileChange entry{change.value("path", ""), std::nullopt, change.value("after", "")};
    if (change.contains("before") && change["before"].is_string()) entry.before = change["before"].get<std::string>();
    entry.before_blob = change.value("beforeBlob", "");
    entry.after_blob = change.value("afterBlob", "");
    entry.after_missing = change.value("afterMissing", false);
    entry.by_command = change.value("byCommand", false);
    entry.noted = change.value("noted", false);
    entry.yours = change.value("yours", false);
    entry.executable = change.value("executable", false);
    if (change.contains("since") && change["since"].is_object()) {
        const json& since = change["since"];
        entry.since = FileChange::Version{std::nullopt, since.value("blob", "")};
        if (since.contains("text") && since["text"].is_string()) entry.since->text = since["text"].get<std::string>();
    }
    return entry;
}
}  // namespace

bool FileChange::left(const std::string* text, const std::string& blob) const {
    const bool there = text || !blob.empty();
    if (after_missing || !there) return after_missing && !there;
    if (after_blob.empty() && blob.empty()) return after == *text;
    return (after_blob.empty() ? sha256_hex(after) : after_blob) == (blob.empty() ? sha256_hex(*text) : blob);
}

void Turn::add(FileChange change) {
    // While the request was paused, the user may have changed the file in the Design tab. Its own change begins after that.
    std::erase_if(design, [&](const FileChange& item) { return item.path == change.path; });
    const auto known = std::find_if(changes.begin(), changes.end(), [&](const FileChange& item) { return item.path == change.path; });
    if (known == changes.end()) {
        changes.push_back(std::move(change));
        return;
    }
    if (change.since) known->since = std::move(change.since);
    else if (!known->left(change.before ? &*change.before : nullptr, change.before_blob)) known->since = FileChange::Version{std::move(change.before), change.before_blob};
    known->after = std::move(change.after);
    known->after_blob = std::move(change.after_blob);
    known->after_missing = change.after_missing;
    known->by_command = known->by_command || change.by_command;
    known->executable = known->executable || change.executable;
}

std::vector<const FileChange*> Turn::listed(bool tab) const {
    std::vector<const FileChange*> found;
    for (const FileChange& change : changes) {
        if (!undone) found.push_back(&change);
    }
    for (const FileChange& change : design) {
        if (tab) found.push_back(&change);
    }
    return found;
}

void add_change(Session& session, FileChange change) {
    const auto of = [&](std::vector<FileChange>& changes) {
        return std::find_if(changes.begin(), changes.end(), [&](const FileChange& item) { return item.path == change.path; });
    };
    Turn& latest = session.turns.back();
    // A turn that the Design tab made is the user's own, and so are all changes in it.
    if (change.yours && std::none_of(latest.changes.begin(), latest.changes.end(), [](const FileChange& item) { return item.yours; })) {
        const auto known = of(latest.design);
        if (known != latest.design.end()) {
            // When the user typed in the file in between, the change begins there now.
            if (known->left(change.before ? &*change.before : nullptr)) {
                change.before = std::move(known->before);
                change.before_blob = std::move(known->before_blob);
                change.since = std::move(known->since);
            }
            latest.design.erase(known);
        }
        // Nothing is left of it when the file is again as it was.
        if (!change.left(change.from() ? &*change.from() : nullptr, change.since ? change.since->blob : change.before_blob)) latest.design.push_back(std::move(change));
        return;
    }
    if (!change.yours && !change.since && !change.lost()) {
        for (auto turn = session.turns.rbegin(); turn != session.turns.rend(); ++turn) {
            const bool after = of(turn->design) != turn->design.end();
            const auto last = of(turn->changes);
            if (!after && (turn->undone || last == turn->changes.end())) continue;
            if (after || last->yours) change.since = FileChange::Version{change.before, change.before_blob};
            break;
        }
    }
    latest.add(std::move(change));
}

void Turn::add_unread(const FileChange& file) {
    if (std::none_of(unread.begin(), unread.end(), [&](const FileChange& known) { return known.path == file.path; })) unread.push_back(file);
}

json to_json(const Session& session) {
    json messages = json::array();
    for (const ChatMessage& message : session.messages) messages.push_back(message_json(message));
    json activities = json::array();
    for (const Activity& activity : session.activities) {
        json item = {{"id", activity.id}, {"tool", activity.tool}, {"subject", activity.subject}, {"state", activity.state}, {"result", activity.result}};
        if (!activity.image.empty()) item["image"] = activity.image;
        if (!activity.helper.empty()) item["helper"] = json::parse(activity.helper, nullptr, false);
        if (!activity.rule.empty()) item["rule"] = activity.rule;
        activities.push_back(std::move(item));
    }
    json turns = json::array();
    for (const Turn& turn : session.turns) {
        json changes = json::array(), unread = json::array();
        for (const FileChange& change : turn.changes) changes.push_back(change_json(change));
        for (const FileChange& file : turn.unread) unread.push_back(change_json(file));
        json saved = {{"id", turn.id}, {"request", turn.request}, {"answer", turn.answer}, {"changes", changes}, {"undone", turn.undone}, {"firstActivity", turn.first_activity}};
        if (!unread.empty()) saved["unread"] = std::move(unread);
        if (turn.undo_number) saved["undoNumber"] = *turn.undo_number;
        if (turn.first_message) saved["firstMessage"] = *turn.first_message;
        for (const FileChange& change : turn.design) saved["design"].push_back(change_json(change));
        if (turn.others) {
            json& others = saved["others"] = {{"repository", turn.others->repository}, {"since", json::object()}, {"partly", json::array()}};
            if (turn.others->inside) others["inside"] = true;
            for (const auto& [path, commit] : turn.others->files) (commit ? others["since"][*commit] : others["partly"]).push_back(path);
        }
        if (!turn.steering.empty()) saved["steering"] = turn.steering;
        if (!turn.caught.empty()) saved["caught"] = caught_json(turn.caught);
        if (turn.steps_saved > 0) saved["stepsSaved"] = turn.steps_saved;
        if (turn.compactions > 0) saved["compactions"] = turn.compactions;
        if (!turn.skills.empty()) saved["skills"] = turn.skills;
        if (turn.peak_prompt_tokens > 0) saved["peakPromptTokens"] = turn.peak_prompt_tokens;
        if (!turn.started.empty()) saved["started"] = turn.started;
        if (!turn.finished.empty()) saved["finished"] = turn.finished;
        if (!turn.notes.empty()) {
            json notes = json::array();
            for (const TurnNote& note : turn.notes) {
                json one = {{"kind", note.kind}, {"text", note.text}, {"at", note.at}};
                if (note.seconds > 0) one["seconds"] = note.seconds;
                if (!note.state.empty()) one["state"] = note.state;
                notes.push_back(std::move(one));
            }
            saved["notes"] = std::move(notes);
        }
        turns.push_back(std::move(saved));
    }
    json result = {{"version", 1}, {"id", session.id}, {"title", session.title}, {"workspace", session.workspace},
                   {"permission", permission_key(session.permission)}, {"askOnly", session.ask_only}, {"state", session.state},
                   {"detail", session.detail}, {"updated", session.updated}, {"messages", messages}, {"activities", activities},
                   {"turns", turns}, {"promptTokens", session.prompt_tokens}, {"pendingNote", session.pending_note}};
    if (!session.suggested_note.empty()) result["suggestedNote"] = session.suggested_note;
    if (!session.agent.empty()) result["agent"] = session.agent;
    if (!session.reasoning.empty()) result["reasoning"] = session.reasoning;
    if (session.asked_for_images) result["askedForImages"] = true;
    if (!session.network.empty()) result["network"] = session.network;
    if (session.compactions > 0) result["compactions"] = session.compactions;
    if (session.earlier) result["earlier"] = {{"summary", session.earlier->summary}, {"requests", session.earlier->requests}};
    if (!session.caught.empty()) result["caught"] = caught_json(session.caught);
    if (session.tokens_per_second > 0) result["tokensPerSecond"] = session.tokens_per_second;
    if (!session.automatic_compaction) result["automaticCompaction"] = false;
    if (!session.pending_input.empty()) {
        result["pendingInput"] = json::array();
        for (const FollowUp& item : session.pending_input) result["pendingInput"].push_back({{"id", item.id}, {"text", item.text}, {"steer", item.steer}});
    }
    if (session.repeat_stop) result["repeatStop"] = {{"tool", session.repeat_stop->tool}, {"subject", session.repeat_stop->subject}, {"times", session.repeat_stop->times}, {"model", session.repeat_stop->model}, {"kept", session.repeat_stop->kept}};
    if (session.ending) result["ending"] = {{"code", session.ending->code}, {"kept", session.ending->kept}};
    if (session.ask) {
        json ask = {{"kind", session.ask->kind}, {"text", session.ask->text}};
        if (!session.ask->options.empty()) ask["options"] = session.ask->options;
        if (session.ask->recommended > 0) ask["recommended"] = session.ask->recommended;
        result["openAsk"] = std::move(ask);
    }
    if (!session.comments.empty()) {
        result["comments"] = json::array();
        for (const ReviewComment& item : session.comments) {
            json saved = {{"id", item.id}, {"path", item.path}, {"revision", item.revision}, {"original", item.original}, {"line", item.line}, {"quote", item.quote}, {"note", item.note}};
            // A comment on an element of a design frame (docs/design/design-tools.md §9.1).
            if (item.design()) {
                saved["selector"] = item.selector;
                saved["description"] = item.description;
                saved["x"] = item.x;
                saved["y"] = item.y;
            }
            result["comments"].push_back(std::move(saved));
        }
    }
    if (!session.milestones.empty()) {
        result["milestones"] = json::array();
        for (const Milestone& item : session.milestones) {
            json saved = {{"id", item.id}, {"title", item.title}, {"decision", item.decision}, {"files", item.files}, {"dependsOn", item.depends_on}, {"workflow", item.workflow}};
            if (item.receipt) saved["receipt"] = {{"id", item.receipt->id}, {"at", item.receipt->at}, {"revision", item.receipt->revision}, {"detail", item.receipt->detail}, {"manual", item.receipt->manual}};
            result["milestones"].push_back(std::move(saved));
        }
    }
    if (!session.plan_steps.empty()) {
        result["planSteps"] = json::array();
        for (const Session::PlanStep& item : session.plan_steps) result["planSteps"].push_back({{"step", item.step}, {"status", item.status}});
    }
    if (!session.archived.empty()) {
        result["archived"] = json::array();
        for (const ChatMessage& message : session.archived) result["archived"].push_back(message_json(message));
    }
    if (!session.project.empty()) result["project"] = session.project;
    if (!session.changes_mode.empty()) result["changesMode"] = session.changes_mode;
    if (!session.verification.empty()) result["verification"] = session.verification;
    if (session.commit_after_run) result["commitAfterRun"] = *session.commit_after_run;
    if (!session.decisions.empty()) {
        result["decisions"] = json::array();
        for (const FileDecision& item : session.decisions) result["decisions"].push_back({{"path", item.path}, {"state", item.state}, {"version", item.version}});
    }
    if (!session.references.empty()) result["references"] = session.references;
    return result;
}

Session session_from_json(const json& value) {
    Session session;
    session.id = value.at("id").get<std::string>();
    session.title = value.value("title", "New session");
    session.workspace = value.at("workspace").get<std::string>();
    session.project = value.value("project", "");
    session.permission = permission_from_key(value.value("permission", "reviewEdits"));
    session.ask_only = value.value("askOnly", false);
    session.network = value.value("network", "");
    session.state = value.value("state", "Ready");
    session.detail = value.value("detail", "");
    session.updated = value.value("updated", now_iso());
    session.prompt_tokens = value.value("promptTokens", 0);
    session.pending_note = value.value("pendingNote", "");
    session.suggested_note = value.value("suggestedNote", "");
    session.agent = value.value("agent", "");
    session.reasoning = thinking::level_of(value.value("reasoning", ""));
    session.asked_for_images = value.value("askedForImages", false);
    session.compactions = value.value("compactions", 0);
    session.automatic_compaction = value.value("automaticCompaction", true);
    session.changes_mode = value.value("changesMode", "");
    session.verification = value.value("verification", "");
    if (value.contains("commitAfterRun") && value["commitAfterRun"].is_boolean()) session.commit_after_run = value["commitAfterRun"].get<bool>();
    for (const json& item : value.value("decisions", json::array())) {
        if (item.is_object()) session.decisions.push_back({item.value("path", ""), item.value("state", ""), item.value("version", "")});
    }
    for (const json& item : value.value("references", json::array())) {
        if (item.is_string() && session.references.size() < 6) session.references.push_back(item.get<std::string>());
    }
    session.caught = caught_from_json(value.value("caught", json::array()));
    if (value.contains("tokensPerSecond") && value["tokensPerSecond"].is_number()) session.tokens_per_second = value["tokensPerSecond"].get<double>();
    for (const json& item : value.value("pendingInput", json::array())) {
        if (item.is_object()) session.pending_input.push_back({item.value("id", new_id()), item.value("text", ""), item.value("steer", false)});
    }
    if (value.contains("repeatStop") && value["repeatStop"].is_object()) {
        const json& stop = value["repeatStop"];
        session.repeat_stop = RepeatStop{stop.value("tool", ""), stop.value("subject", ""), stop.value("times", 3), stop.value("model", ""), stop.value("kept", false)};
    }
    if (value.contains("ending") && value["ending"].is_object() && value["ending"].value("code", "") != "") {
        session.ending = RunEnding{value["ending"].value("code", ""), value["ending"].value("kept", 0)};
    }
    if (value.contains("openAsk") && value["openAsk"].is_object()) {
        const json& saved = value["openAsk"];
        OpenAsk ask;
        ask.kind = saved.value("kind", "question") == "access" ? "access" : "question";
        ask.text = saved.value("text", "");
        for (const json& option : saved.value("options", json::array())) {
            if (option.is_string()) ask.options.push_back(option.get<std::string>());
        }
        if (ask.options.size() < 2 || ask.options.size() > 4) ask.options.clear();
        const int recommended = saved.contains("recommended") && saved["recommended"].is_number_integer() ? saved["recommended"].get<int>() : 0;
        ask.recommended = recommended >= 1 && recommended <= static_cast<int>(ask.options.size()) ? recommended : 0;
        if (!ask.text.empty() || ask.access()) session.ask = std::move(ask);
    }
    for (const json& item : value.value("comments", json::array())) {
        if (!item.is_object()) continue;
        ReviewComment comment{item.value("id", new_id()), item.value("path", ""), item.value("revision", ""), item.value("original", false), item.value("line", 0), item.value("quote", ""), item.value("note", "")};
        comment.selector = item.value("selector", "");
        comment.description = item.value("description", "");
        comment.x = item.value("x", 0.0);
        comment.y = item.value("y", 0.0);
        session.comments.push_back(std::move(comment));
    }
    for (const json& item : value.value("planSteps", json::array())) {
        if (item.is_object()) session.plan_steps.push_back({item.value("step", ""), item.value("status", "pending")});
    }
    for (const json& item : value.value("milestones", json::array())) {
        if (!item.is_object()) continue;
        Milestone milestone;
        milestone.id = item.value("id", new_id());
        milestone.title = item.value("title", "");
        milestone.decision = item.value("decision", "");
        milestone.files = item.value("files", std::vector<std::string>{});
        milestone.depends_on = item.value("dependsOn", std::vector<std::string>{});
        milestone.workflow = item.value("workflow", "");
        if (item.contains("receipt") && item["receipt"].is_object()) {
            const json& receipt = item["receipt"];
            milestone.receipt = MilestoneReceipt{receipt.value("id", new_id()), receipt.value("at", now_iso()), receipt.value("revision", ""), receipt.value("detail", ""), receipt.value("manual", false)};
        }
        session.milestones.push_back(std::move(milestone));
    }
    if (value.contains("earlier") && value["earlier"].is_object()) session.earlier = Session::Earlier{value["earlier"].value("summary", ""), value["earlier"].value("requests", "")};
    for (const json& item : value.value("messages", json::array())) session.messages.push_back(message_from_json(item));
    for (const json& item : value.value("archived", json::array())) session.archived.push_back(message_from_json(item));
    for (const json& item : value.value("activities", json::array())) {
        Activity activity{item.value("id", new_id()), item.value("tool", ""), item.value("subject", ""), item.value("state", "completed"), item.value("result", "")};
        activity.image = item.value("image", "");
        if (item.contains("helper") && item["helper"].is_object()) activity.helper = item["helper"].dump();
        if (item.contains("rule") && item["rule"].is_string()) activity.rule = item["rule"].get<std::string>();
        session.activities.push_back(std::move(activity));
    }
    for (const json& item : value.value("turns", json::array())) {
        Turn turn;
        turn.id = item.value("id", new_id());
        turn.request = item.value("request", "");
        turn.answer = item.value("answer", "");
        turn.undone = item.value("undone", false);
        if (item.contains("undoNumber") && item["undoNumber"].is_number_integer()) turn.undo_number = item["undoNumber"].get<int>();
        turn.first_activity = item.value("firstActivity", size_t{0});
        if (item.contains("firstMessage") && item["firstMessage"].is_number_integer()) turn.first_message = item["firstMessage"].get<std::ptrdiff_t>();
        if (item.contains("steering") && item["steering"].is_array()) {
            for (const json& text : item["steering"]) {
                if (text.is_string()) turn.steering.push_back(text.get<std::string>());
            }
        }
        turn.caught = caught_from_json(item.value("caught", json::array()));
        turn.steps_saved = item.value("stepsSaved", 0);
        turn.compactions = item.value("compactions", 0);
        if (item.contains("skills") && item["skills"].is_array()) {
            for (const json& name : item["skills"]) {
                if (name.is_string()) turn.skills.push_back(name.get<std::string>());
            }
        }
        turn.peak_prompt_tokens = item.value("peakPromptTokens", 0);
        turn.started = item.value("started", "");
        turn.finished = item.value("finished", "");
        if (item.contains("notes") && item["notes"].is_array()) {
            for (const json& one : item["notes"]) {
                if (!one.is_object()) continue;
                turn.notes.push_back({one.value("kind", ""), one.value("text", ""), one.value("at", size_t{0}), one.value("seconds", 0), one.value("state", "")});
            }
        }
        for (const json& change : item.value("changes", json::array())) turn.changes.push_back(change_from_json(change));
        for (const json& change : item.value("design", json::array())) turn.design.push_back(change_from_json(change));
        if (item.contains("others") && item["others"].is_object()) {
            turn.others.emplace();
            turn.others->repository = item["others"].value("repository", true);
            turn.others->inside = item["others"].value("inside", false);
            const json since = item["others"].value("since", json::object());
            for (const auto& [commit, paths] : since.items()) {
                for (const json& path : paths) turn.others->files[path.get<std::string>()] = commit;
            }
            for (const json& path : item["others"].value("partly", json::array())) turn.others->files[path.get<std::string>()] = std::nullopt;
        }
        for (const json& file : item.value("unread", json::array())) turn.unread.push_back(change_from_json(file));
        session.turns.push_back(std::move(turn));
    }
    return session;
}

namespace {

/// A session the last run left running is shown as interrupted; nothing is replayed.
void mark_interrupted(Session& session) {
    if (session.state != "Running" && session.state != "Awaiting review") return;
    session.state = "Interrupted";
    session.detail = "The previous run was interrupted. Check the changes before continuing; nothing has been replayed.";
    for (Activity& activity : session.activities) {
        if (activity.state == "running") activity.state = "failed";
    }
}

/// A file's modification time, as a count (it may be negative: the file clock's epoch can be in the future).
std::optional<int64_t> stamp_of(const fs::path& file, uintmax_t* size) {
    std::error_code failure;
    *size = fs::file_size(file, failure);
    if (failure) return std::nullopt;
    const auto modified = fs::last_write_time(file, failure);
    if (failure) return std::nullopt;
    return static_cast<int64_t>(modified.time_since_epoch().count());
}

/// A session's summary, as the index keeps it: everything but the heavy parts.
json light_json(const Session& session) {
    json light = to_json(session);
    for (const char* heavy : {"messages", "activities", "turns", "archived", "caught", "earlier"}) light.erase(heavy);
    return light;
}

/// The session from an index entry: its summary, marked partial.
Session from_entry(const json& entry) {
    Session stub = session_from_json(entry.at("light"));
    stub.partial = true;
    stub.partial_turns = entry.value("turns", static_cast<size_t>(0));
    stub.partial_untouched = entry.value("untouched", false);
    return stub;
}

/// Writes sessions and the index on one thread for the whole process. A newer save of a session replaces the one
/// still waiting; flush() waits until everything saved so far is written.
class Writer {
public:
    struct Job {
        fs::path home;
        std::string id;
        std::shared_ptr<const Session> session;  ///< null: the session was removed
        bool write = true;                       ///< false: only its index entry is refreshed
        /// For an index refresh: the file's size and time when `session` was read from it. A file that changed since
        /// is left for the next start to read.
        uintmax_t read_size = 0;
        std::optional<int64_t> read_stamp;
    };
    ~Writer() {
        {
            std::unique_lock<std::mutex> guard(lock_);
            stopping_ = true;
        }
        wake_.notify_all();
        if (thread_.joinable()) thread_.join();
    }
    void add(Job job) {
        std::lock_guard<std::mutex> guard(lock_);
        auto key = std::make_pair(job.home.string(), job.id);
        auto waiting = pending_.find(key);
        // An index refresh never replaces a write that is still waiting.
        if (waiting != pending_.end() && !job.write && job.session && waiting->second.write) return;
        pending_[key] = std::move(job);
        if (!thread_.joinable()) thread_ = std::thread([this] { loop(); });
        wake_.notify_all();
    }
    void flush() {
        std::unique_lock<std::mutex> guard(lock_);
        idle_.wait(guard, [this] { return pending_.empty() && !busy_; });
    }
    /// Why the last write of this session failed, until one succeeds.
    /// Why the last write of this session failed, said once: a later failure is said again.
    std::string take_error(const fs::path& home, const std::string& id) {
        std::lock_guard<std::mutex> guard(lock_);
        const auto found = errors_.find({home.string(), id});
        if (found == errors_.end()) return "";
        std::string error = found->second;
        errors_.erase(found);
        return error;
    }
    /// Any write that failed and has not succeeded since, as one line.
    std::string errors() {
        std::lock_guard<std::mutex> guard(lock_);
        std::string all;
        for (const auto& [key, error] : errors_) all += (all.empty() ? "" : "; ") + error;
        return all;
    }
    /// The newest copy not yet on disk: waiting to be written, or whose write failed. Kept until a write succeeds.
    std::shared_ptr<const Session> unwritten(const fs::path& home, const std::string& id) {
        std::lock_guard<std::mutex> guard(lock_);
        const auto key = std::make_pair(home.string(), id);
        if (const auto waiting = pending_.find(key); waiting != pending_.end() && waiting->second.write) return waiting->second.session;
        if (const auto failed = failed_.find(key); failed != failed_.end()) return failed->second;
        return nullptr;
    }

private:
    void loop() {
        while (true) {
            std::map<std::pair<std::string, std::string>, Job> taken;
            {
                std::unique_lock<std::mutex> guard(lock_);
                wake_.wait(guard, [this] { return stopping_ || !pending_.empty(); });
                if (pending_.empty() && stopping_) return;
                taken.swap(pending_);
                busy_ = true;
            }
            std::set<std::string> homes;
            for (auto& [key, job] : taken) {
                std::string error;
                try {
                    write(job);
                    homes.insert(key.first);
                } catch (const std::exception& failure) {
                    error = failure.what();
                }
                // A failed write keeps its copy (load() returns it, not the older file) and its reason, which the next
                // save of the session reports; a later write that succeeds clears both.
                std::lock_guard<std::mutex> guard(lock_);
                if (!error.empty() && job.write && job.session) {
                    failed_[key] = job.session;
                    errors_[key] = error;
                } else if (job.write || !job.session) {
                    failed_.erase(key);
                    errors_.erase(key);
                }
            }
            for (const std::string& home : homes) {
                try {
                    // A folder removed meanwhile (a test's sandbox, say) is not made again.
                    if (fs::exists(fs::path(home) / "sessions")) write_file_atomic(fs::path(home) / "session-index.json", index_of(home).dump(-1, ' ', false, json::error_handler_t::replace));
                } catch (const std::exception& failure) {
                    std::lock_guard<std::mutex> guard(lock_);
                    errors_[{home, ""}] = std::string("The session list could not be written: ") + failure.what();
                    continue;
                }
                std::lock_guard<std::mutex> guard(lock_);
                errors_.erase({home, ""});
            }
            {
                std::lock_guard<std::mutex> guard(lock_);
                busy_ = false;
            }
            idle_.notify_all();
        }
    }
    json& index_of(const std::string& home) {
        auto found = indexes_.find(home);
        if (found != indexes_.end()) return found->second;
        json loaded = json::parse(read_or_empty(fs::path(home) / "session-index.json"), nullptr, false);
        if (!loaded.is_object() || !loaded.contains("sessions") || !loaded["sessions"].is_object()) loaded = {{"version", 1}, {"sessions", json::object()}};
        return indexes_[home] = std::move(loaded);
    }
    static std::string read_or_empty(const fs::path& file) {
        try {
            return read_file(file);
        } catch (const std::exception&) {
            return "";
        }
    }
    void write(const Job& job) {
        const fs::path folder = job.home / "sessions";
        const fs::path file = folder / (job.id + ".json");
        json& sessions = index_of(job.home.string())["sessions"];
        if (!job.session) {
            std::error_code ignored;
            fs::remove(file, ignored);
            sessions.erase(job.id);
            return;
        }
        if (job.write) {
            if (!fs::exists(folder)) return;
            write_file_atomic(file, to_json(*job.session).dump(-1, ' ', false, json::error_handler_t::replace));
        }
        uintmax_t size = 0;
        const std::optional<int64_t> modified = stamp_of(file, &size);
        if (!modified) return;
        // An index refresh is for the file as it was read: one changed since is not described by this summary.
        if (!job.write && (job.read_stamp != modified || job.read_size != size)) return;
        sessions[job.id] = {{"size", size}, {"modified", *modified}, {"turns", job.session->turns.size()}, {"untouched", untouched(*job.session)}, {"light", light_json(*job.session)}};
    }

    std::mutex lock_;
    std::condition_variable wake_, idle_;
    std::map<std::pair<std::string, std::string>, Job> pending_;
    std::map<std::pair<std::string, std::string>, std::shared_ptr<const Session>> failed_;
    std::map<std::pair<std::string, std::string>, std::string> errors_;
    std::map<std::string, json> indexes_;
    bool busy_ = false, stopping_ = false;
    std::thread thread_;
};

Writer& writer() {
    static Writer one;
    return one;
}

}  // namespace

void SessionStore::flush() { writer().flush(); }

std::string SessionStore::take_write_error(const std::string& id) {
    if (!persist_) return "";
    const std::string failed = writer().take_error(home_, id);
    return failed.empty() ? "" : "The session could not be saved: " + failed + " It is kept in memory and saved again with the next change.";
}

std::string SessionStore::write_errors() {
    writer().flush();
    return writer().errors();
}

SessionStore::SessionStore(fs::path home) : home_(std::move(home)), folder_(home_ / "sessions") {
    fs::create_directories(folder_);
    flush();  // what this process saved is on disk before it is read
    json index = json::object();
    try {
        const json read = json::parse(read_file(home_ / "session-index.json"), nullptr, false);
        if (read.is_object() && read.contains("sessions") && read["sessions"].is_object()) index = read["sessions"];
    } catch (const std::exception&) {
    }
    std::error_code failure;
    for (fs::directory_iterator it(folder_, failure), end; !failure && it != end; it.increment(failure)) {
        if (it->path().extension() != ".json") continue;
        const std::string id = it->path().stem().string();
        try {
            // A session whose file is as the index recorded it is listed from the index without decoding it.
            uintmax_t size = 0;
            const std::optional<int64_t> modified = stamp_of(it->path(), &size);
            const auto entry = index.find(id);
            if (modified && entry != index.end() && entry->is_object() && entry->contains("modified") && entry->value("size", static_cast<uintmax_t>(0)) == size && entry->value("modified", static_cast<int64_t>(0)) == *modified &&
                entry->contains("light")) {
                Session stub = from_entry(*entry);
                if (stub.id == id) {
                    if (!running_elsewhere(stub)) mark_interrupted(stub);
                    sessions_.push_back(std::move(stub));
                    continue;
                }
            }
            auto session = std::make_shared<const Session>(session_from_json(json::parse(read_file(it->path()))));
            // Its index entry is brought up to date in the background, from the file as it is.
            writer().add({home_, session->id, session, false, size, modified});
            Session shown = *session;
            if (!running_elsewhere(shown)) mark_interrupted(shown);
            sessions_.push_back(std::move(shown));
        } catch (const std::exception&) {
            // A file that is not a session is left alone; it is neither loaded nor deleted.
            unreadable_.insert(it->path().filename().string());
        }
    }
    std::sort(sessions_.begin(), sessions_.end(), [](const Session& a, const Session& b) { return a.updated > b.updated; });
}

SessionStore::SessionStore(fs::path home, bool persist) : home_(std::move(home)), folder_(home_ / "sessions"), persist_(persist) {}

SessionStore::~SessionStore() = default;

std::unique_ptr<SessionStore> SessionStore::in_memory(fs::path home) { return std::unique_ptr<SessionStore>(new SessionStore(std::move(home), false)); }

std::optional<Session> SessionStore::whole(const Session& stub) const {
    if (!stub.partial) return stub;
    if (const auto kept = kept_.find(stub.id); kept != kept_.end()) return *kept->second;
    if (const auto recent = recent_.find(stub.id); recent != recent_.end()) {
        if (const std::shared_ptr<const Session> latest = recent->second.lock()) return *latest;
    }
    if (!persist_) return std::nullopt;
    // A copy whose write failed is newer than the file.
    if (const std::shared_ptr<const Session> latest = writer().unwritten(home_, stub.id)) return *latest;
    flush();
    try {
        Session found = session_from_json(json::parse(read_file(folder_ / (stub.id + ".json"))));
        if (!running_elsewhere(found)) mark_interrupted(found);
        return found;
    } catch (const std::exception&) {
        return std::nullopt;
    }
}

std::vector<std::string> SessionStore::unreadable() const {
    std::lock_guard<std::mutex> guard(lock_);
    return {unreadable_.begin(), unreadable_.end()};
}

std::string SessionStore::unreadable_words() const {
    const std::vector<std::string> names = unreadable();
    if (names.empty()) return "";
    return names.size() == 1 ? "1 session could not be read: " + names[0] : std::to_string(names.size()) + " sessions could not be read: " + join(names, ", ");
}

void SessionStore::leave_out(const std::string& id) const {
    if (!persist_) return;
    std::error_code failure;
    if (fs::exists(folder_ / (id + ".json"), failure)) unreadable_.insert(id + ".json");
    std::erase_if(sessions_, [&](const Session& item) { return item.id == id && item.partial; });
}

std::optional<Session> SessionStore::load(const std::string& id) {
    std::lock_guard<std::mutex> guard(lock_);
    const auto found = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == id; });
    if (found == sessions_.end()) return std::nullopt;
    std::optional<Session> full = whole(*found);
    if (!full) leave_out(id);
    return full;
}

const std::vector<Session>& SessionStore::sessions() const {
    std::lock_guard<std::mutex> guard(lock_);
    std::vector<std::string> damaged;
    for (Session& session : sessions_) {
        if (!session.partial) continue;
        if (std::optional<Session> full = whole(session)) session = std::move(*full);
        else damaged.push_back(session.id);
    }
    for (const std::string& id : damaged) leave_out(id);
    return sessions_;
}

std::optional<Session> SessionStore::reload(const std::string& id) { return read_again(id, false); }

std::optional<Session> SessionStore::read_again(const std::string& id, bool interrupted) {
    if (!persist_ || id.empty() || id.find('/') != std::string::npos || id.find("..") != std::string::npos) return std::nullopt;
    flush();
    std::optional<Session> found;
    try {
        found = session_from_json(json::parse(read_file(folder_ / (id + ".json"))));
    } catch (const std::exception&) {
        std::lock_guard<std::mutex> guard(lock_);
        leave_out(id);
        return std::nullopt;
    }
    if (interrupted) mark_interrupted(*found);
    std::lock_guard<std::mutex> guard(lock_);
    unreadable_.erase(id + ".json");
    recent_.erase(id);
    auto existing = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == id; });
    if (existing != sessions_.end()) *existing = *found;
    else sessions_.insert(sessions_.begin(), *found);
    return found;
}

bool SessionStore::take(const std::string& id) { return !persist_ || session_lock::take(lock_file(id)); }

bool SessionStore::has(const std::string& id) const { return !persist_ || session_lock::held(lock_file(id)); }

bool SessionStore::elsewhere(const std::string& id) const { return persist_ && session_lock::elsewhere(lock_file(id)); }

std::vector<std::string> SessionStore::leave(const std::set<std::string>& keep) {
    std::vector<std::string> leaving;
    if (!persist_) return leaving;
    for (const fs::path& file : session_lock::held_in(folder_)) {
        if (!keep.count(file.stem().string())) leaving.push_back(file.stem().string());
    }
    if (leaving.empty()) return leaving;
    flush();
    // A session that could not be written is newer here than its file, so nobody else may open it.
    leaving.erase(std::remove_if(leaving.begin(), leaving.end(), [&](const std::string& id) { return writer().unwritten(home_, id) != nullptr; }), leaving.end());
    for (const std::string& id : leaving) session_lock::release(lock_file(id));
    return leaving;
}

bool SessionStore::running_elsewhere(const Session& session) const { return (session.state == "Running" || session.state == "Awaiting review") && elsewhere(session.id); }

std::optional<Session> SessionStore::open(const std::string& id) {
    const bool had = has(id);
    if (!take(id)) throw Error(session_lock::kElsewhere);
    // No other program has it, so a run it says is going on ended with its program.
    std::optional<Session> found = read_again(id, true);
    if (!found && !had) session_lock::release(lock_file(id));
    return found;
}

std::optional<Session> SessionStore::open_newest(const std::string& workspace, bool used, std::vector<std::string>& skipped) {
    std::vector<std::pair<std::string, std::string>> known;
    {
        std::lock_guard<std::mutex> guard(lock_);
        for (const Session& item : sessions_) {
            // A background run's session can be gone on with, but is never the start of something new.
            const bool here = item.workspace == workspace && (used || !starts_with(item.title, "Background: "));
            if ((here || (used && item.project == workspace)) && (item.turn_count() > 0) == used) known.emplace_back(item.id, item.title);
        }
    }
    for (const auto& [id, title] : known) {
        if (!take(id)) {
            skipped.push_back(title);
            continue;
        }
        // The program that had it may have used it since the list was read.
        std::optional<Session> found = read_again(id, true);
        if (found && !found->turns.empty() == used) return found;
        session_lock::release(lock_file(id));
    }
    return std::nullopt;
}

bool untouched(const Session& session) {
    if (session.partial) return session.partial_untouched;
    return session.turns.empty() && session.messages.empty() && session.activities.empty() && session.pending_input.empty() && session.comments.empty() &&
           session.milestones.empty() && session.archived.empty() && session.project.empty() && session.title == "New session";
}

bool listed_in_sidebar(const Session& session, const std::string& open_id) { return !untouched(session) || session.id == open_id; }

RowMark row_mark(const Session& session, const std::string& running, const std::string& asking, const std::set<std::string>& waiting, bool review) {
    if (session.id == asking || waiting.count(session.id)) return RowMark::NeedsYou;
    if (session.id == running) return RowMark::Working;
    if (session.ask) return RowMark::NeedsYou;
    return review ? RowMark::Review : RowMark::None;
}

std::vector<Session> SessionStore::sessions_in(const std::string& workspace) const {
    std::lock_guard<std::mutex> guard(lock_);
    std::vector<Session> mine;
    std::vector<std::string> damaged;
    for (const Session& session : sessions_) {
        if (session.workspace != workspace && session.project != workspace) continue;
        // Only this project's sessions are read whole.
        if (std::optional<Session> full = whole(session)) mine.push_back(std::move(*full));
        else damaged.push_back(session.id);
    }
    for (const std::string& id : damaged) leave_out(id);
    return mine;
}

Session SessionStore::create(const std::string& workspace, Permission permission) {
    Session session;
    session.workspace = workspace;
    session.permission = permission;
    save(session);
    return session;
}

void SessionStore::save(Session& session) {
    if (!take(session.id)) throw Error(session_lock::kElsewhere);
    std::lock_guard<std::mutex> guard(lock_);
    const auto changed = meanwhile_.find(session.id);
    if (changed == meanwhile_.end()) return write(session);
    // A run saves its own copy, which stays as it is while the run works on it.
    Session copy = session;
    for (const SessionChange& change : changed->second) session_changes::make(change, copy);
    write(copy);
    session.updated = copy.updated;
}

void SessionStore::change_during_run(const Session& before, const Session& after) {
    std::lock_guard<std::mutex> guard(lock_);
    std::vector<SessionChange>& changes = meanwhile_[after.id];
    changes.push_back(session_changes::between(before, after));
    // On disk at once, so it is not lost with the run. One that can't be read now gets it with the run's next save.
    const auto listed = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == after.id; });
    std::optional<Session> latest = listed != sessions_.end() ? whole(*listed) : std::nullopt;
    if (!latest || latest->partial) return;
    // Read from disk, a session that runs is taken for one that was cut off.
    latest->state = listed->state;
    latest->detail = listed->detail;
    for (const SessionChange& change : changes) session_changes::make(change, *latest);
    write(*latest);
}

Session SessionStore::with_changes(Session session) const {
    std::lock_guard<std::mutex> guard(lock_);
    if (const auto changed = meanwhile_.find(session.id); changed != meanwhile_.end()) {
        for (const SessionChange& change : changed->second) session_changes::make(change, session);
    }
    return session;
}

void SessionStore::end_run(Session& session) {
    std::lock_guard<std::mutex> guard(lock_);
    const auto changed = meanwhile_.find(session.id);
    if (changed == meanwhile_.end()) return;
    for (const SessionChange& change : changed->second) session_changes::make(change, session);
    meanwhile_.erase(changed);
    write(session);
}

void SessionStore::write(Session& session) {
    // A summary from the index is never written as the session: its conversation, activities and turns are read
    // first and kept, with the summary's own changes on top.
    if (session.partial) {
        const auto listed = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == session.id; });
        std::optional<Session> full = listed != sessions_.end() ? whole(*listed) : std::nullopt;
        if (!full || full->partial) throw Error("The session " + session.title + " could not be read whole, so it was not saved.");
        session.messages = std::move(full->messages);
        session.activities = std::move(full->activities);
        session.turns = std::move(full->turns);
        session.archived = std::move(full->archived);
        session.caught = std::move(full->caught);
        session.earlier = std::move(full->earlier);
        session.partial = false;
    }
    session.updated = now_iso();
    // One copy of the whole session, shared with the writer; the list keeps only its summary (the conversation and
    // file bodies are not copied again).
    auto latest = std::make_shared<const Session>(session);
    Session stub;
    {
        std::vector<ChatMessage> messages = std::move(session.messages), archived = std::move(session.archived);
        std::vector<Activity> activities = std::move(session.activities);
        std::vector<Turn> turns = std::move(session.turns);
        std::vector<Caught> caught = std::move(session.caught);
        std::optional<Session::Earlier> earlier = std::move(session.earlier);
        session.messages.clear(), session.archived.clear(), session.activities.clear(), session.turns.clear(), session.caught.clear(), session.earlier.reset();
        stub = session;
        session.messages = std::move(messages), session.archived = std::move(archived), session.activities = std::move(activities);
        session.turns = std::move(turns), session.caught = std::move(caught), session.earlier = std::move(earlier);
    }
    stub.partial = true;
    stub.partial_turns = latest->turns.size();
    stub.partial_untouched = untouched(*latest);
    if (persist_) {
        recent_[session.id] = latest;
        unreadable_.erase(session.id + ".json");
        writer().add({home_, session.id, latest, true});
    } else {
        kept_[session.id] = latest;
    }
    auto existing = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == session.id; });
    if (existing != sessions_.end()) *existing = std::move(stub);
    else sessions_.insert(sessions_.begin(), std::move(stub));
}

void SessionStore::remove(const std::string& id) {
    if (!take(id)) throw Error(session_lock::kElsewhere);
    std::lock_guard<std::mutex> guard(lock_);
    std::error_code failure;
    fs::remove(folder_ / (id + ".json"), failure);
    // A write of it still waiting is replaced by the removal.
    if (persist_) writer().add({home_, id, nullptr, true});
    kept_.erase(id);
    recent_.erase(id);
    meanwhile_.erase(id);
    sessions_.erase(std::remove_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == id; }), sessions_.end());
    if (persist_) session_lock::release(lock_file(id));
}

}  // namespace mason
