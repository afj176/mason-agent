#include "model_test.hpp"

#include <chrono>
#include <thread>

#include "browser.hpp"

#ifndef MASON_SHARED_SOURCE
#define MASON_SHARED_SOURCE ""
#endif

namespace mason::model_test {

namespace {

/// The coding test's own step budget, so runs of it compare across models (not a default for anyone's work).
constexpr int kTestSteps = 200;

/// The fixture's scenarios: for each, a page and the steps that show a requirement holds.
constexpr const char* kScenarios = "mason.acceptance.json";
const int kWidths[] = {390, 1280};

struct Scenario {
    std::string page, id;
    json steps = json::array();
};

/// Field names are matched without regard to case, as the Windows app does.
const json* field(const json& object, const std::string& name) {
    for (auto it = object.begin(); it != object.end(); ++it) {
        if (to_lower(it.key()) == name) return &it.value();
    }
    return nullptr;
}

std::string text_field(const json& object, const std::string& name) {
    const json* value = field(object, name);
    return value && value->is_string() ? value->get<std::string>() : "";
}

std::vector<Scenario> scenarios(const fs::path& fixture) {
    const json object = json::parse(read_file(fixture / kScenarios), nullptr, false);
    const json* listed = object.is_object() ? field(object, "scenarios") : nullptr;
    if (!listed || !listed->is_array() || listed->empty()) throw Error("Mason's coding test has no scenarios to score with (shared/model-test).");
    std::vector<Scenario> found;
    for (const json& item : *listed) {
        const json* steps = item.is_object() ? field(item, "steps") : nullptr;
        if (!steps || !steps->is_array() || steps->empty() || text_field(item, "page").empty()) throw Error("A scenario of Mason's coding test has no page or no steps.");
        Scenario scenario{text_field(item, "page"), text_field(item, "id")};
        for (const json& step : *steps) scenario.steps.push_back({{"action", "accept"}, {"op", text_field(step, "op")}, {"target", text_field(step, "target")}, {"value", text_field(step, "value")}});
        found.push_back(std::move(scenario));
    }
    return found;
}

}  // namespace

fs::path fixture_folder() {
    std::vector<fs::path> candidates;
    if (const char* named = std::getenv("MASON_MODEL_TEST_DIR"); named && *named) candidates.push_back(named);
    std::error_code failure;
    const fs::path program = fs::read_symlink("/proc/self/exe", failure);
    if (!failure) candidates.push_back(program.parent_path().parent_path() / "share" / "mason-agent" / "model-test");
    candidates.push_back("/usr/share/mason-agent/model-test");
    if (std::string(MASON_SHARED_SOURCE).size() > 0) candidates.push_back(fs::path(MASON_SHARED_SOURCE) / "model-test");
    for (const fs::path& candidate : candidates) {
        if (fs::exists(candidate / "request.txt", failure) && fs::exists(candidate / kScenarios, failure)) return candidate;
    }
    return {};
}

fs::path prepare(const fs::path& fixture, const fs::path& parent) {
    const fs::path folder = parent / ("mason-model-test-" + new_id());
    fs::create_directories(folder);
    for (const fs::directory_entry& entry : fs::directory_iterator(fixture)) {
        if (!entry.is_regular_file() || entry.path().filename() == "README.md" || entry.path().filename() == kScenarios) continue;
        fs::copy_file(entry.path(), folder / entry.path().filename(), fs::copy_options::overwrite_existing);
    }
    return folder;
}

Score score(const fs::path& fixture, const fs::path& folder, const CancelToken& cancel) {
    const Workspace workspace(folder.string());
    Score score;
    for (const Scenario& scenario : scenarios(fixture)) {
        check_cancel(cancel);
        score.total++;
        bool holds = true;
        for (const int width : kWidths) {
            json steps = json::array({{{"action", "viewport"}, {"width", width}}});
            steps.insert(steps.end(), scenario.steps.begin(), scenario.steps.end());
            // A missing page is a model miss. Browser failures must leave the previous score intact.
            if (!workspace.exists(scenario.page)) { holds = false; break; }
            const auto report = browser::run(workspace, scenario.page, steps, cancel);
            holds = report.passed();
            if (holds && report.steps.size() != scenario.steps.size())
                throw Error("The browser did not report all coding test steps. No score was saved.");
            if (!holds) break;
        }
        if (holds) score.passing++;
        else score.failed.push_back(scenario.id);
    }
    return score;
}

models_view::TestRecord run(ChatModel& model, const std::string& key, const std::string& name, const fs::path& home,
                            const std::function<void(const std::string&)>& progress, const CancelToken& cancel, int minutes) {
    const fs::path fixture = fixture_folder();
    if (fixture.empty()) throw Error("Mason's coding test is missing from this installation (shared/model-test).");
    if (browser::find().empty()) throw Error("Mason's coding test scores the page in a browser, and none was found. Install Chromium or Google Chrome.");
    const std::string request = trim(read_file(fixture / "request.txt"));
    const fs::path folder = prepare(fixture, fs::temp_directory_path());
    struct Remove {
        fs::path folder;
        ~Remove() {
            std::error_code ignored;
            fs::remove_all(folder, ignored);
        }
    } remove{folder};

    // The run stops at the time limit or when the user cancels.
    const CancelToken stop = make_cancel();
    std::atomic<bool> finished{false};
    std::thread watch([&] {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::minutes(minutes);
        while (!finished && std::chrono::steady_clock::now() < deadline) {
            if (is_cancelled(cancel)) break;
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
        }
        if (!finished) stop->store(true);
    });
    struct Join {
        std::thread& thread;
        std::atomic<bool>& done;
        ~Join() {
            done = true;
            if (thread.joinable()) thread.join();
        }
    } join{watch, finished};

    // A private store: the test's conversation is not listed with the user's sessions.
    std::unique_ptr<SessionStore> store = SessionStore::in_memory(home);
    Session session = store->create(folder.string(), Permission::Auto);
    Agent agent(*store, model, [](const ApprovalRequest&) { return false; }, [&](const AgentEvent& event) {
        if (!progress) return;
        if (event.kind == AgentEvent::Kind::ActivityStarted) progress(replace_all(event.activity.tool, "_", " ") + " " + event.activity.subject);
        else if (event.kind == AgentEvent::Kind::Status) progress(event.text);
    });
    // The coding test is Mason's own fixed measurement, not a user's run: it keeps its 200-step budget.
    agent.action_limit = kTestSteps;
    const auto started = std::chrono::steady_clock::now();
    try {
        const RequestPurpose purpose("test");  // X-Mason-Purpose: test
        agent.run(session, request, stop);
    } catch (const Cancelled&) {
        if (is_cancelled(cancel)) throw;
    }
    if (is_cancelled(cancel)) throw Cancelled();
    const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();

    finished = true;
    // The fixture's scenarios decide the score, not the model's word.
    if (progress) progress("Scoring the page");
    const Score scored = score(fixture, folder, cancel);
    check_cancel(cancel);
    models_view::TestRecord result = models_view::score(session, scored.passing, scored.total, seconds);
    result.failed_scenarios = scored.failed;
    if (seconds >= minutes * 60.0 || is_cancelled(stop)) result.finished = false;
    models_view::save_test(key, name, result, home);
    return models_view::load_test(key, home).value_or(result);
}

}  // namespace mason::model_test
