#include "session.hpp"

#include <algorithm>
#include <map>

namespace mason {

std::string permission_label(Permission permission) {
    switch (permission) {
        case Permission::ReadOnly: return "read-only";
        case Permission::ReviewEdits: return "review edits";
        case Permission::WorkspaceEdits: return "workspace edits";
        case Permission::Auto: return "auto (sandboxed)";
    }
    return "";
}

std::string permission_key(Permission permission) {
    switch (permission) {
        case Permission::ReadOnly: return "readOnly";
        case Permission::ReviewEdits: return "reviewEdits";
        case Permission::WorkspaceEdits: return "workspaceEdits";
        case Permission::Auto: return "auto";
    }
    return "reviewEdits";
}

Permission permission_from_key(const std::string& key) {
    if (key == "readOnly") return Permission::ReadOnly;
    if (key == "workspaceEdits") return Permission::WorkspaceEdits;
    if (key == "auto") return Permission::Auto;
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
    return who() + " kept repeating " + call() + " with the same result, so Mason stopped it. " + kept_or_not(kept);
}

std::string RepeatStop::explanation() const {
    return who() + " asked for " + call() + " " + std::to_string(times) + " times in a row and got the same result each time. Mason skipped the last one and stopped here instead of looping. " + kept_or_not(kept);
}

std::optional<EndingStyle> ending_style(const std::string& code) {
    static const std::map<std::string, EndingStyle> table = {
        {"done", {"✓", "success", "Done", "model finished"}},
        {"unverified", {"◐", "warning", "Needs a look", "checks"}},
        {"question", {"?", "accent", "Needs your answer", "model asked"}},
        {"model_loop", {"↻", "warning", "Model looped", "model"}},
        {"model_stuck", {"⊘", "warning", "Model stuck", "model"}},
        {"step_limit", {"⏸", "warning", "Paused at the step limit", "Mason limit"}},
        {"time_limit", {"⏸", "warning", "Paused at the time limit", "Mason limit"}},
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
    if (code == "step_limit" || code == "time_limit") return "Send another message to continue from here.";
    if (code == "model_unavailable") return terminal ? "Start it again with /models, or choose another with /model." : "Start it again in Models, or choose another model.";
    return "";
}

std::string Verification::summary() const {
    if (verdict == "passed") return workflow + " passed";
    if (verdict == "fixed") return workflow + " passes now; it failed before this request";
    if (verdict == "regression") return workflow + " fails now; it passed before this request";
    if (verdict == "failingBefore") return workflow + " fails, as it did before this request";
    if (verdict == "notRun") return workflow + " was not run";
    return workflow + " failed";
}

json message_json(const ChatMessage& message) {
    json item = {{"role", message.role}, {"content", message.content}};
    if (!message.tool_calls.empty()) {
        item["toolCalls"] = json::array();
        for (const ToolCall& call : message.tool_calls) item["toolCalls"].push_back({{"id", call.id}, {"name", call.name}, {"arguments", call.arguments}});
    }
    if (!message.tool_call_id.empty()) item["toolCallId"] = message.tool_call_id;
    if (!message.images.empty()) item["images"] = message.images;
    return item;
}

ChatMessage message_from_json(const json& item) {
    ChatMessage message{item.value("role", ""), item.value("content", ""), {}, item.value("toolCallId", "")};
    for (const json& call : item.value("toolCalls", json::array())) message.tool_calls.push_back({call.value("id", ""), call.value("name", ""), call.value("arguments", "{}")});
    for (const json& image : item.value("images", json::array())) {
        if (image.is_string()) message.images.push_back(image.get<std::string>());
    }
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
    std::vector<Caught> entries;
    if (!list.is_array()) return entries;
    for (const json& item : list) {
        if (item.is_object() && item.value("kind", "") != "") entries.push_back({item.value("kind", ""), item.value("activityId", ""), item.value("at", now_iso()), item.value("detail", "")});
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
    {"script_error", "Caught a JavaScript error", "JavaScript error", "JavaScript errors"},
    {"check_failed", "Handed back a failed check", "failed check handed back", "failed checks handed back"},
    {"visual_no", "Visual check said no", "visual check said no", "visual checks said no"},
    {"early_finish", "Rejected an early finish", "early finish rejected", "early finishes rejected"},
    {"format", "Fixed a malformed reply", "malformed reply fixed", "malformed replies fixed"},
    {"recovered_call", "Recovered a tool call", "tool call recovered", "tool calls recovered"},
    {"escaped_write", "Refused an escaped write", "escaped write refused", "escaped writes refused"},
    {"path", "Corrected a path", "path corrected", "paths corrected"},
    {"stale_edit", "Made it re-read a changed file", "re-read of a changed file", "re-reads of changed files"},
    {"regression", "Blocked a change that broke a check", "change that broke a check blocked", "changes that broke a check blocked"},
    {"type_note", "Reported type errors", "type error report", "type error reports"},
    {"compaction", "Compacted the context", "compaction", "compactions"},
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
    if (entries.empty()) return "";
    std::vector<std::string> parts;
    for (const auto& [kind, count] : breakdown(entries)) parts.push_back(counted(kind, count));
    return "Mason caught " + std::to_string(entries.size()) + ": " + join(parts, ", ");
}
}  // namespace caught

json test_proof_json(const TestProofResult& proof) {
    json suites = json::array(), tests = json::array();
    for (const ProofSuite& suite : proof.suites) {
        suites.push_back({{"key", suite.key}, {"name", suite.name}, {"folder", suite.folder}, {"command", suite.command}, {"reader", suite.reader}, {"comparedBefore", suite.compared_before},
                          {"stillPassing", suite.still_passing}, {"uncompared", suite.uncompared}, {"problem", suite.problem}, {"beforeProblem", suite.before_problem}});
    }
    for (const ProofTest& test : proof.tests) {
        json item = {{"suite", test.suite}, {"id", test.id}, {"verdict", test.verdict}, {"message", test.message}, {"before", test.before}};
        item["file"] = test.file ? json(*test.file) : json(nullptr);
        tests.push_back(std::move(item));
    }
    return {{"suites", suites}, {"tests", tests}, {"conflicts", proof.conflicts}, {"onlyTestsChanged", proof.only_tests_changed}};
}

TestProofResult test_proof_from_json(const json& saved) {
    TestProofResult proof;
    const auto text = [](const json& item, const char* key) { return item.contains(key) && item[key].is_string() ? item[key].get<std::string>() : std::string(); };
    if (saved.contains("suites") && saved["suites"].is_array()) {
        for (const json& item : saved["suites"]) {
            if (!item.is_object()) continue;
            ProofSuite suite{text(item, "key"), text(item, "name"), text(item, "folder"), text(item, "command"), text(item, "reader")};
            suite.compared_before = item.value("comparedBefore", false);
            suite.still_passing = item.value("stillPassing", 0);
            suite.uncompared = item.value("uncompared", 0);
            suite.problem = text(item, "problem");
            suite.before_problem = text(item, "beforeProblem");
            proof.suites.push_back(std::move(suite));
        }
    }
    if (saved.contains("tests") && saved["tests"].is_array()) {
        for (const json& item : saved["tests"]) {
            if (!item.is_object()) continue;
            ProofTest test{text(item, "suite"), text(item, "id"), text(item, "verdict"), text(item, "message"), std::nullopt, text(item, "before")};
            if (item.contains("file") && item["file"].is_string()) test.file = item["file"].get<std::string>();
            proof.tests.push_back(std::move(test));
        }
    }
    if (saved.contains("conflicts") && saved["conflicts"].is_array()) {
        for (const json& item : saved["conflicts"]) if (item.is_string()) proof.conflicts.push_back(item.get<std::string>());
    }
    proof.only_tests_changed = saved.value("onlyTestsChanged", false);
    return proof;
}

json to_json(const Session& session) {
    json messages = json::array();
    for (const ChatMessage& message : session.messages) messages.push_back(message_json(message));
    json activities = json::array();
    for (const Activity& activity : session.activities) {
        json item = {{"id", activity.id}, {"tool", activity.tool}, {"subject", activity.subject}, {"state", activity.state}, {"result", activity.result}};
        if (!activity.image.empty()) item["image"] = activity.image;
        if (!activity.verdict.empty()) item["verdict"] = activity.verdict;
        if (!activity.judge.empty()) item["judge"] = activity.judge;
        if (!activity.helper.empty()) item["helper"] = json::parse(activity.helper, nullptr, false);
        activities.push_back(std::move(item));
    }
    json turns = json::array();
    for (const Turn& turn : session.turns) {
        json changes = json::array();
        for (const FileChange& change : turn.changes) {
            json item = {{"path", change.path}, {"after", change.after}};
            if (change.before) item["before"] = *change.before;
            if (!change.before_blob.empty()) item["beforeBlob"] = change.before_blob;
            if (!change.after_blob.empty()) item["afterBlob"] = change.after_blob;
            if (change.after_missing) item["afterMissing"] = true;
            if (change.by_command) item["byCommand"] = true;
            changes.push_back(std::move(item));
        }
        json saved = {{"id", turn.id}, {"request", turn.request}, {"answer", turn.answer}, {"changes", changes}, {"undone", turn.undone}, {"firstActivity", turn.first_activity}};
        if (turn.verification) {
            const Verification& receipt = *turn.verification;
            saved["verification"] = {{"workflow", receipt.workflow}, {"command", receipt.command}, {"verdict", receipt.verdict}, {"output", receipt.output}, {"repairs", receipt.repairs}};
            if (receipt.exit_code) saved["verification"]["exitCode"] = *receipt.exit_code;
            if (receipt.baseline_exit_code) saved["verification"]["baselineExitCode"] = *receipt.baseline_exit_code;
        }
        if (turn.checks) {
            json results = json::array();
            for (const DerivedResult& result : turn.checks->results) {
                const DerivedCheck& check = result.check;
                results.push_back({{"unit", check.unit}, {"feature", check.feature}, {"kind", check.kind}, {"path", check.path}, {"target", check.target}, {"expected", check.expected},
                                   {"steps", check.steps}, {"application", check.application}, {"state", result.state}, {"detail", result.detail}});
            }
            saved["checks"] = {{"results", results}, {"unverified", turn.checks->unverified}, {"repairs", turn.checks->repairs}};
            if (!turn.checks->looked.empty()) saved["checks"]["looked"] = turn.checks->looked;
        }
        if (turn.planned_checks > 0) saved["plannedChecks"] = turn.planned_checks;
        if (turn.test_proof) saved["testProof"] = test_proof_json(*turn.test_proof);
        if (!turn.caught.empty()) saved["caught"] = caught_json(turn.caught);
        if (turn.steps_saved > 0) saved["stepsSaved"] = turn.steps_saved;
        if (turn.compactions > 0) saved["compactions"] = turn.compactions;
        if (turn.peak_prompt_tokens > 0) saved["peakPromptTokens"] = turn.peak_prompt_tokens;
        if (!turn.started.empty()) saved["started"] = turn.started;
        if (!turn.finished.empty()) saved["finished"] = turn.finished;
        if (!turn.looked_right.empty()) saved["lookedRight"] = turn.looked_right;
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
    if (!session.network.empty()) result["network"] = session.network;
    if (session.compactions > 0) result["compactions"] = session.compactions;
    if (!session.caught.empty()) result["caught"] = caught_json(session.caught);
    if (session.tokens_per_second > 0) result["tokensPerSecond"] = session.tokens_per_second;
    if (!session.automatic_compaction) result["automaticCompaction"] = false;
    if (!session.pending_input.empty()) {
        result["pendingInput"] = json::array();
        for (const FollowUp& item : session.pending_input) result["pendingInput"].push_back({{"id", item.id}, {"text", item.text}, {"steer", item.steer}});
    }
    if (session.desktop) result["desktop"] = {{"pid", session.desktop->pid}, {"app", session.desktop->app}, {"title", session.desktop->title}};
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
            result["comments"].push_back({{"id", item.id}, {"path", item.path}, {"revision", item.revision}, {"original", item.original}, {"line", item.line}, {"quote", item.quote}, {"note", item.note}});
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
    if (!session.archived.empty()) {
        result["archived"] = json::array();
        for (const ChatMessage& message : session.archived) result["archived"].push_back(message_json(message));
    }
    if (!session.project.empty()) result["project"] = session.project;
    if (!session.changes_mode.empty()) result["changesMode"] = session.changes_mode;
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
    session.reasoning = value.value("reasoning", "");
    session.compactions = value.value("compactions", 0);
    session.automatic_compaction = value.value("automaticCompaction", true);
    session.changes_mode = value.value("changesMode", "");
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
    if (value.contains("desktop") && value["desktop"].is_object()) session.desktop = DesktopWindow{value["desktop"].value("pid", 0), value["desktop"].value("app", ""), value["desktop"].value("title", "")};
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
        if (item.is_object()) session.comments.push_back({item.value("id", new_id()), item.value("path", ""), item.value("revision", ""), item.value("original", false), item.value("line", 0), item.value("quote", ""), item.value("note", "")});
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
    for (const json& item : value.value("messages", json::array())) session.messages.push_back(message_from_json(item));
    for (const json& item : value.value("archived", json::array())) session.archived.push_back(message_from_json(item));
    for (const json& item : value.value("activities", json::array())) {
        Activity activity{item.value("id", new_id()), item.value("tool", ""), item.value("subject", ""), item.value("state", "completed"), item.value("result", "")};
        activity.image = item.value("image", "");
        activity.verdict = item.value("verdict", "");
        activity.judge = item.value("judge", "");
        if (item.contains("helper") && item["helper"].is_object()) activity.helper = item["helper"].dump();
        session.activities.push_back(std::move(activity));
    }
    for (const json& item : value.value("turns", json::array())) {
        Turn turn;
        turn.id = item.value("id", new_id());
        turn.request = item.value("request", "");
        turn.answer = item.value("answer", "");
        turn.undone = item.value("undone", false);
        turn.first_activity = item.value("firstActivity", size_t{0});
        turn.planned_checks = item.value("plannedChecks", 0);
        turn.caught = caught_from_json(item.value("caught", json::array()));
        turn.steps_saved = item.value("stepsSaved", 0);
        turn.compactions = item.value("compactions", 0);
        turn.peak_prompt_tokens = item.value("peakPromptTokens", 0);
        turn.started = item.value("started", "");
        turn.finished = item.value("finished", "");
        turn.looked_right = item.value("lookedRight", std::vector<std::string>{});
        if (item.contains("notes") && item["notes"].is_array()) {
            for (const json& one : item["notes"]) {
                if (!one.is_object()) continue;
                turn.notes.push_back({one.value("kind", ""), one.value("text", ""), one.value("at", size_t{0}), one.value("seconds", 0), one.value("state", "")});
            }
        }
        if (item.contains("verification") && item["verification"].is_object()) {
            const json& saved = item["verification"];
            Verification receipt;
            receipt.workflow = saved.value("workflow", "");
            receipt.command = saved.value("command", "");
            receipt.verdict = saved.value("verdict", "");
            receipt.output = saved.value("output", "");
            receipt.repairs = saved.value("repairs", 0);
            if (saved.contains("exitCode") && saved["exitCode"].is_number_integer()) receipt.exit_code = saved["exitCode"].get<int>();
            if (saved.contains("baselineExitCode") && saved["baselineExitCode"].is_number_integer()) receipt.baseline_exit_code = saved["baselineExitCode"].get<int>();
            turn.verification = std::move(receipt);
        }
        for (const json& change : item.value("changes", json::array())) {
            FileChange entry{change.value("path", ""), std::nullopt, change.value("after", "")};
            if (change.contains("before") && change["before"].is_string()) entry.before = change["before"].get<std::string>();
            entry.before_blob = change.value("beforeBlob", "");
            entry.after_blob = change.value("afterBlob", "");
            entry.after_missing = change.value("afterMissing", false);
            entry.by_command = change.value("byCommand", false);
            turn.changes.push_back(std::move(entry));
        }
        if (item.contains("checks") && item["checks"].is_object()) {
            DerivedReceipt receipt;
            receipt.unverified = item["checks"].value("unverified", std::vector<std::string>{});
            receipt.repairs = item["checks"].value("repairs", 0);
            receipt.looked = item["checks"].value("looked", std::vector<std::string>{});
            for (const json& row : item["checks"].value("results", json::array())) {
                if (!row.is_object()) continue;
                DerivedCheck check{row.value("unit", 0), row.value("feature", ""), row.value("kind", ""), row.value("path", ""), row.value("target", ""), row.value("expected", ""),
                                   row.value("steps", std::vector<std::vector<std::string>>{}), row.value("application", "")};
                receipt.results.push_back({check, row.value("state", ""), row.value("detail", "")});
            }
            turn.checks = receipt;
        }
        if (item.contains("testProof") && item["testProof"].is_object()) turn.test_proof = test_proof_from_json(item["testProof"]);
        session.turns.push_back(std::move(turn));
    }
    return session;
}

SessionStore::SessionStore(fs::path home) : home_(std::move(home)), folder_(home_ / "sessions") {
    fs::create_directories(folder_);
    std::error_code failure;
    for (fs::directory_iterator it(folder_, failure), end; !failure && it != end; it.increment(failure)) {
        if (it->path().extension() != ".json") continue;
        try {
            Session session = session_from_json(json::parse(read_file(it->path())));
            if (session.state == "Running" || session.state == "Awaiting review") {
                session.state = "Interrupted";
                session.detail = "The previous run was interrupted. Check the changes before continuing; nothing has been replayed.";
                for (Activity& activity : session.activities) {
                    if (activity.state == "running") activity.state = "failed";
                }
            }
            sessions_.push_back(std::move(session));
        } catch (const std::exception&) {
            // A file that is not a session is left alone; it is neither loaded nor deleted.
        }
    }
    std::sort(sessions_.begin(), sessions_.end(), [](const Session& a, const Session& b) { return a.updated > b.updated; });
}

SessionStore::SessionStore(fs::path home, bool persist) : home_(std::move(home)), folder_(home_ / "sessions"), persist_(persist) {}

std::unique_ptr<SessionStore> SessionStore::in_memory(fs::path home) { return std::unique_ptr<SessionStore>(new SessionStore(std::move(home), false)); }

std::optional<Session> SessionStore::reload(const std::string& id) {
    if (!persist_ || id.empty() || id.find('/') != std::string::npos || id.find("..") != std::string::npos) return std::nullopt;
    std::optional<Session> found;
    try {
        found = session_from_json(json::parse(read_file(folder_ / (id + ".json"))));
    } catch (const std::exception&) {
        return std::nullopt;
    }
    std::lock_guard<std::mutex> guard(lock_);
    auto existing = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == id; });
    if (existing != sessions_.end()) *existing = *found;
    else sessions_.insert(sessions_.begin(), *found);
    return found;
}

bool untouched(const Session& session) {
    return session.turns.empty() && session.messages.empty() && session.activities.empty() && session.pending_input.empty() && session.comments.empty() &&
           session.milestones.empty() && session.archived.empty() && session.project.empty() && session.title == "New session";
}

bool listed_in_sidebar(const Session& session, const std::string& open_id) { return !untouched(session) || session.id == open_id; }

std::vector<Session> SessionStore::sessions_in(const std::string& workspace) const {
    std::lock_guard<std::mutex> guard(lock_);
    std::vector<Session> mine;
    for (const Session& session : sessions_) {
        if (session.workspace == workspace || session.project == workspace) mine.push_back(session);
    }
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
    std::lock_guard<std::mutex> guard(lock_);
    session.updated = now_iso();
    if (persist_) write_file_atomic(folder_ / (session.id + ".json"), to_json(session).dump(1, ' ', false, json::error_handler_t::replace));
    auto existing = std::find_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == session.id; });
    if (existing != sessions_.end()) *existing = session;
    else sessions_.insert(sessions_.begin(), session);
}

void SessionStore::remove(const std::string& id) {
    std::lock_guard<std::mutex> guard(lock_);
    std::error_code failure;
    fs::remove(folder_ / (id + ".json"), failure);
    sessions_.erase(std::remove_if(sessions_.begin(), sessions_.end(), [&](const Session& s) { return s.id == id; }), sessions_.end());
}

}  // namespace mason
