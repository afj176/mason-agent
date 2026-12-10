#include "model_test.hpp"

#include <chrono>
#include <thread>

#include "acceptance.hpp"
#include "browser.hpp"

#ifndef MASON_SHARED_SOURCE
#define MASON_SHARED_SOURCE ""
#endif

namespace mason::model_test {

fs::path fixture_folder() {
    std::vector<fs::path> candidates;
    if (const char* named = std::getenv("MASON_MODEL_TEST_DIR"); named && *named) candidates.push_back(named);
    std::error_code failure;
    const fs::path program = fs::read_symlink("/proc/self/exe", failure);
    if (!failure) candidates.push_back(program.parent_path().parent_path() / "share" / "mason-agent" / "model-test");
    candidates.push_back("/usr/share/mason-agent/model-test");
    if (std::string(MASON_SHARED_SOURCE).size() > 0) candidates.push_back(fs::path(MASON_SHARED_SOURCE) / "model-test");
    for (const fs::path& candidate : candidates) {
        if (fs::exists(candidate / "request.txt", failure) && fs::exists(candidate / acceptance::kFilename, failure)) return candidate;
    }
    return {};
}

fs::path prepare(const fs::path& fixture, const fs::path& parent) {
    const fs::path folder = parent / ("mason-model-test-" + new_id());
    fs::create_directories(folder);
    for (const fs::directory_entry& entry : fs::directory_iterator(fixture)) {
        if (!entry.is_regular_file() || entry.path().filename() == "README.md") continue;
        fs::copy_file(entry.path(), folder / entry.path().filename(), fs::copy_options::overwrite_existing);
    }
    return folder;
}

models_view::TestRecord run(ChatModel& model, const std::string& key, const std::string& name, const fs::path& home,
                            const std::function<void(const std::string&)>& progress, const CancelToken& cancel, int minutes) {
    const fs::path fixture = fixture_folder();
    if (fixture.empty()) throw Error("Mason's coding test is missing from this installation (shared/model-test).");
    if (browser::find().empty()) throw Error("Mason's coding test checks the page in a browser, and none was found. Install Chromium or Google Chrome.");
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
    const auto started = std::chrono::steady_clock::now();
    try {
        const RequestPurpose purpose("test");  // X-Mason-Purpose: test
        agent.run(session, request, stop);
    } catch (const Cancelled&) {
        if (is_cancelled(cancel)) throw;
    }
    if (is_cancelled(cancel)) throw Cancelled();
    const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - started).count();

    // Mason's own checks decide the score, not the model's word.
    if (progress) progress("Checking the page");
    const Workspace workspace(folder.string());
    const AcceptanceContract contract = acceptance::read(workspace);
    int passing = 0;
    for (const AcceptanceResult& result : acceptance::run(workspace, contract, nullptr, cancel)) passing += result.passed ? 1 : 0;
    const models_view::TestRecord result = models_view::score(session, passing, static_cast<int>(contract.scenarios.size()), seconds);
    models_view::save_test(key, name, result, home);
    return models_view::load_test(key, home).value_or(result);
}

}  // namespace mason::model_test
