// Mason's model coding test (shared/model-test, docs/design/models-page.md): a small fixed project with four failing
// acceptance scenarios and a one-paragraph request. Mason copies it to a temporary folder, runs the normal agent in
// Auto with the scenarios as the repository's checks, then runs the scenarios itself and records the result in
// model-records.json under the model's "test" job. Every platform uses the same fixture and the same scoring.
#pragma once
#include "agent.hpp"
#include "models_view.hpp"

namespace mason::model_test {

/// The fixture folder: $MASON_MODEL_TEST_DIR, else <prefix>/share/mason-agent/model-test beside the program, else
/// /usr/share/mason-agent/model-test, else the source tree's shared/model-test. Empty when none is there.
fs::path fixture_folder();
/// Copies the fixture without its README into a new folder under `parent` and returns it.
fs::path prepare(const fs::path& fixture, const fs::path& parent);
/// Runs the test with `model` and records it under `key`. `progress` hears what the agent is doing. Throws Error when
/// the fixture or a browser for the checks is missing, Cancelled when cancelled. The temporary copy is removed.
models_view::TestRecord run(ChatModel& model, const std::string& key, const std::string& name, const fs::path& home,
                            const std::function<void(const std::string&)>& progress, const CancelToken& cancel, int minutes = 20);

}  // namespace mason::model_test
