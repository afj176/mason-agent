// Mason's model coding test (shared/model-test, docs/design/models-page.md): a small fixed project with a one-paragraph
// request, and four browser scenarios that score it. Mason copies the project, without the scenarios, to a temporary
// folder, runs the normal agent in Auto, then scores the page against the fixture's scenarios and records the result
// in model-records.json under the model's "test" job. Every platform uses the same fixture and the same scoring.
#pragma once
#include "agent.hpp"
#include "models_view.hpp"

namespace mason::model_test {

/// The fixture folder: $MASON_MODEL_TEST_DIR, else <prefix>/share/mason-agent/model-test beside the program, else
/// /usr/share/mason-agent/model-test, else the source tree's shared/model-test. Empty when none is there.
fs::path fixture_folder();
/// Copies the fixture's project (not its README or its scenarios) into a new folder under `parent` and returns it.
fs::path prepare(const fs::path& fixture, const fs::path& parent);
/// How many of the fixture's scenarios hold for the project in `folder`.
struct Score {
    int passing = 0, total = 0;
    std::vector<std::string> failed;
};
/// Runs each of the fixture's scenarios against `folder` in a real browser, at a phone width and a desktop width. A
/// scenario holds when every step does at both widths and the page raises no script error. Throws Error when the
/// fixture's scenarios cannot be read.
Score score(const fs::path& fixture, const fs::path& folder, const CancelToken& cancel = nullptr);
/// Runs the test with `model` and records it under `key`. `progress` hears what the agent is doing. Throws Error when
/// the fixture or a browser for the checks is missing, Cancelled when cancelled. The temporary copy is removed.
models_view::TestRecord run(ChatModel& model, const std::string& key, const std::string& name, const fs::path& home,
                            const std::function<void(const std::string&)>& progress, const CancelToken& cancel, int minutes = 20);

}  // namespace mason::model_test
