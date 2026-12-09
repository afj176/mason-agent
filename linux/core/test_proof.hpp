// The before-and-after test proof (docs/design/test-proof.md), the "Prove changes with tests" setting of
// docs/design/agent-loop.md §2, off by default. Mason finds the project's own test suites from the shared catalog, runs
// them on the change, runs them again on the code from before the change (with the current tests) in a temporary Git
// worktree, never in the user's files, and says what each test showed. The same rules as Windows' CodeTestProof.
#pragma once
#include <chrono>
#include <map>
#include <regex>
#include <set>

#include "harness.hpp"
#include "session.hpp"

namespace mason {

struct TestMarker {
    std::string file;
    std::optional<std::string> contains, lacks;
};

/// One row of the shared catalog (shared/test-proof/frameworks.json).
struct TestFramework {
    std::string key, name, language, group;
    std::vector<TestMarker> markers;
    std::vector<std::string> tests, program;
    std::string command, report, reader;
    std::optional<std::vector<std::string>> build_dirs;
    bool exclusive = false;
};

/// A framework found in a folder of the project, with the program that runs it.
struct TestSuite {
    TestFramework framework;
    std::string folder;  ///< Absolute.
    std::string program;
    std::optional<std::string> build_dir;
    std::string relative;  ///< The folder relative to the project, "" for the root.
    std::string label() const { return framework.name + (relative.empty() ? "" : " in " + relative); }
    bool operator==(const TestSuite& other) const { return framework.key == other.framework.key && folder == other.folder; }
};

/// One test's result.
struct TestOutcome {
    std::string id, outcome;  ///< outcome: passed, failed or skipped
    std::string message = "";
    std::optional<std::string> file = std::nullopt;
};

/// A test command's result, as the proof needs it.
struct TestCommandResult {
    int exit_code = 0;
    std::string output;
    bool timed_out = false;
    bool truncated = false;
};

/// One run of one suite: the per-test results, or why it could not be used.
struct TestRun {
    bool usable = false;
    std::string problem;
    std::vector<TestOutcome> results;
    int exit_code = 0;
    const TestOutcome* find(const std::string& id) const {
        for (const TestOutcome& result : results) if (result.id == id) return &result;
        return nullptr;
    }
};

namespace test_frameworks {
constexpr size_t kMaxSuites = 4;
/// The built-in catalog, parsed from the copy of the shared file this build carries.
const std::vector<TestFramework>& catalog();
/// The catalog text exactly as built in.
const char* catalog_text();
std::vector<TestFramework> parse(const std::string& json_text);
/// Finds a row's program in a folder; tests pass their own so detection does not depend on what is installed.
using Find = std::function<std::optional<std::string>(const TestFramework&, const std::string&)>;
/// The suites that cover `changed` (paths relative to the root): each changed file belongs to the suites of the deepest
/// folder that has any. At most four.
std::vector<TestSuite> detect(const std::string& root, const std::vector<std::string>& changed, const std::function<bool(const std::string&)>& has_workflow = nullptr, const Find& find = nullptr);
std::regex glob_regex(const std::string& pattern);
/// Files under `folder` matching a relative glob (*, ?, **/), at most three levels down and never inside skipped folders.
std::vector<std::string> glob(const std::string& folder, const std::string& pattern);
/// Whether a changed file (relative to the project root) is one of the suite's test files.
bool is_test_file(const TestSuite& suite, const std::string& root, const std::string& path);
/// The first of the row's programs that exists: a relative path in the suite folder, or a name on the PATH.
std::optional<std::string> find_program(const TestFramework& framework, const std::string& folder, const std::function<bool(const std::string&)>& has_workflow = nullptr);
}  // namespace test_frameworks

namespace test_reports {
constexpr size_t kMaxTests = 20000;
/// Per-test results from what a framework wrote. A test reported twice keeps its worst outcome. Never throws on odd
/// content: what cannot be read is left out.
std::vector<TestOutcome> read(const std::string& reader, const std::vector<std::string>& documents);
}  // namespace test_reports

/// The per-project record of results (test-records/<project key>.json in the data home): for each suite::test the last
/// 20 results with the fingerprint of the code they ran on. Passed and failed on the same fingerprint is flaky.
class TestRecords {
public:
    static constexpr size_t kKeep = 20;
    static fs::path path_for(const fs::path& home, const std::string& root);
    static TestRecords load(const fs::path& home, const std::string& root);
    void add(const std::string& suite, const TestRun& run, const std::string& fingerprint);
    bool is_flaky(const std::string& suite, const std::string& id) const;
    void save() const;
private:
    struct Entry { std::string fingerprint, outcome, at; };
    fs::path path_;
    std::map<std::string, std::vector<Entry>> tests_;
};

namespace test_proof {

struct Context {
    std::string root;
    fs::path home;
    /// The project as it was when the request started.
    snapshot::Map start;
    /// False when the start capture left files out at its limits.
    bool start_complete = true;
    /// Runs a command line from a folder through the shell, within a time limit.
    std::function<TestCommandResult(const std::string& line, const std::string& folder, std::chrono::seconds limit, const CancelToken& cancel)> run;
    /// Runs one of the project's workflows by name (the verify workflow).
    std::function<TestCommandResult(const std::string& name, const CancelToken& cancel)> workflow = nullptr;
    std::function<bool(const std::string&)> has_workflow = nullptr;
    std::chrono::seconds limit = std::chrono::minutes(10);
    /// Told before each run, for the status line.
    std::function<void(const std::string&)> progress = nullptr;
};

/// Puts a change back if Mason stopped while the original code was in place. Returns the files it could not restore
/// because they changed meanwhile.
std::vector<std::string> recover(const fs::path& home, const std::string& root);
fs::path journal_path(const fs::path& home, const std::string& root);
/// The proof for the change since `start`, or nothing when nothing changed or no suite covers the change.
std::optional<TestProofResult> prove(const Context& context, const CancelToken& cancel = nullptr);

/// The verdicts for one suite (§3). `before` is null when only tests changed; `confirm` is the repeated after run.
struct Judged {
    std::vector<ProofTest> tests;
    int still_passing = 0, uncompared = 0;
};
Judged judge(const TestSuite& suite, const TestRun& after, const TestRun* before, const TestRun* confirm, const std::set<std::string>& test_files, const std::set<std::string>& source_files,
             const std::string& root, const std::function<bool(const std::string&)>& flaky, const std::function<bool(const TestOutcome&)>& is_new);
/// A hash of the suite folder's files as a stored capture recorded them.
std::string fingerprint(const snapshot::Stored& stored, const TestSuite& suite);
std::string command(const TestSuite& suite, const std::string& report, const std::string& report_dir);
/// Whether source text names a test: its last name part, or for a sentence-like id its last words.
bool mentions(const std::string& text, const std::string& id);
/// What the model is told when the proof sends the work back, or nothing when nothing blocks.
std::optional<std::string> handback(const TestProofResult& proof);
/// The once-per-request note for new or edited tests that pass with or without the change.
std::optional<std::string> weak_tests(const TestProofResult& proof);
/// A test's name for people: "`test_total`", or "The project's tests" for a whole suite.
std::string display(const ProofTest& test);
std::string short_name(const std::string& id);
/// The activity's result: the card's words as text.
std::string receipt(const TestProofResult& proof);
/// The activity's subject: "pytest before and after your change".
std::string subject(const std::vector<TestSuite>& suites);

}  // namespace test_proof
}  // namespace mason
