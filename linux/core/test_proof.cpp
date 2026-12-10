// The before-and-after test proof (docs/design/test-proof.md): finding the suites, the runs, putting the change back
// safely, the flaky record and the verdicts. The rules and words are Windows' CodeTestProof and CodeTestFrameworks.
#include "test_proof.hpp"

#include <algorithm>
#include <fstream>
#include <unistd.h>

#include "check_words.hpp"
#include "git_state.hpp"
#include "shell.hpp"
#include "test_catalog.hpp"

namespace mason {

namespace {

constexpr int kMaxDepth = 3;

std::string lower(const std::string& text) { return to_lower(text); }

bool skipped_folder(const std::string& name) {
    static const std::set<std::string> names = {"node_modules", ".git", ".hg", ".svn", "vendor", ".venv", "venv", "target", "build", "dist", "bin", "obj", "out", ".gradle", ".idea", ".vs",
                                                "__pycache__", ".mason-sandbox", ".mason", ".cache", ".tox", ".nox", ".pytest_cache", "_build", "deps", ".dart_tool", ".build", "zig-cache",
                                                ".zig-cache", "dist-newstyle", ".stack-work"};
    return names.count(lower(name)) > 0;
}

bool by_name(const fs::path& a, const fs::path& b) {
    const std::string x = lower(a.filename().string()), y = lower(b.filename().string());
    return x == y ? a.filename().string() < b.filename().string() : x < y;
}

/// The entries of a folder: its regular files and its folders (links to folders are not followed).
void entries(const fs::path& folder, std::vector<fs::path>* files, std::vector<fs::path>* dirs) {
    std::error_code failure;
    fs::directory_iterator it(folder, fs::directory_options::skip_permission_denied, failure);
    if (failure) return;
    for (const fs::directory_entry& entry : it) {
        std::error_code status_failure;
        const fs::file_status link = entry.symlink_status(status_failure);
        if (status_failure) continue;
        if (fs::is_directory(link)) {
            if (dirs) dirs->push_back(entry.path());
        } else if (files && fs::is_regular_file(entry.status(status_failure)) && !status_failure) {
            files->push_back(entry.path());
        }
    }
    if (files) std::sort(files->begin(), files->end(), by_name);
    if (dirs) std::sort(dirs->begin(), dirs->end(), by_name);
}

std::string normal(const fs::path& path) {
    std::string text = fs::absolute(path).lexically_normal().string();
    while (text.size() > 1 && text.back() == '/') text.pop_back();
    return text;
}

std::string relative_to(const std::string& folder, const std::string& path) { return fs::path(path).lexically_relative(folder).generic_string(); }

/// The root and its folders up to three levels down, skipping dependency, build and tool folders.
std::vector<std::string> folders(const std::string& root) {
    std::vector<std::string> found;
    std::vector<std::pair<std::string, int>> pending{{root, 0}};
    for (size_t next = 0; next < pending.size(); next++) {
        const auto [folder, depth] = pending[next];
        found.push_back(folder);
        if (depth >= kMaxDepth) continue;
        std::vector<fs::path> children;
        entries(folder, nullptr, &children);
        for (const fs::path& child : children) {
            const std::string name = child.filename().string();
            if (skipped_folder(name) || starts_with(name, ".")) continue;
            pending.push_back({child.string(), depth + 1});
        }
    }
    return found;
}

bool matches(const std::string& folder, const TestMarker& marker) {
    for (const std::string& file : test_frameworks::glob(folder, marker.file)) {
        if (!marker.contains && !marker.lacks) return true;
        std::string text;
        try {
            std::error_code failure;
            if (fs::file_size(file, failure) > 2'000'000 || failure) continue;
            text = replace_all(read_file(file), "\r\n", "\n");
        } catch (const std::exception&) {
            continue;
        }
        if (marker.contains && text.find(*marker.contains) == std::string::npos) continue;
        if (marker.lacks && text.find(*marker.lacks) != std::string::npos) continue;
        return true;
    }
    return false;
}

/// A marker that names test files (test_*.py, spec/*_spec.lua) rather than a project file.
bool is_test_pattern(const TestFramework& framework, const std::string& marker) {
    for (const std::string& tests : framework.tests) {
        if (std::regex_match(marker, test_frameworks::glob_regex(tests))) return true;
    }
    return false;
}

std::string quote(const std::string& path) {
    if (path.find_first_not_of("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789/._-+=:@,") == std::string::npos && !path.empty()) return path;
    return shell::quote(path);
}

std::optional<std::string> local(const std::string& folder, const std::string& relative) {
    const std::string candidate = starts_with(relative, "./") ? relative.substr(2) : relative;
    const fs::path full = fs::path(folder) / candidate;
    std::error_code failure;
    if (fs::is_regular_file(full, failure)) return normal(full);
    return std::nullopt;
}

std::optional<std::string> on_path(const std::string& name) {
    const char* path = std::getenv("PATH");
    for (const std::string& directory : split(path ? path : "", ':', false)) {
        if (directory.empty() || directory[0] != '/') continue;
        const fs::path full = fs::path(directory) / name;
        std::error_code failure;
        if (fs::is_regular_file(full, failure) && access(full.c_str(), X_OK) == 0) return full.string();
    }
    return std::nullopt;
}

std::string sha(const std::string& data) {
    Sha256 hasher;
    hasher.update(data.data(), data.size());
    return hasher.hex();
}

}  // namespace

// ---- the catalog and finding suites ----------------------------------------------------------------------------

namespace test_frameworks {

const char* catalog_text() { return test_proof::kCatalogJson; }

std::vector<TestFramework> parse(const std::string& json_text) {
    const json document = json::parse(json_text);
    std::vector<TestFramework> rows;
    const auto list = [](const json& e, const char* name) {
        std::vector<std::string> out;
        if (e.contains(name)) for (const json& item : e[name]) out.push_back(item.is_string() ? item.get<std::string>() : "");
        return out;
    };
    for (const json& e : document.at("frameworks")) {
        TestFramework row;
        row.key = e.at("key").get<std::string>();
        row.name = e.at("name").get<std::string>();
        row.language = e.at("language").get<std::string>();
        row.group = e.at("group").get<std::string>();
        for (const json& m : e.at("markers")) {
            TestMarker marker{m.at("file").get<std::string>(), std::nullopt, std::nullopt};
            if (m.contains("contains")) marker.contains = m["contains"].get<std::string>();
            if (m.contains("lacks")) marker.lacks = m["lacks"].get<std::string>();
            row.markers.push_back(std::move(marker));
        }
        row.tests = list(e, "tests");
        row.program = list(e, "program");
        row.command = e.at("command").get<std::string>();
        row.report = e.at("report").get<std::string>();
        row.reader = e.at("reader").get<std::string>();
        if (e.contains("buildDirs")) row.build_dirs = list(e, "buildDirs");
        row.exclusive = e.contains("exclusive") && e["exclusive"].is_boolean() && e["exclusive"].get<bool>();
        rows.push_back(std::move(row));
    }
    return rows;
}

const std::vector<TestFramework>& catalog() {
    static const std::vector<TestFramework> rows = parse(catalog_text());
    return rows;
}

std::regex glob_regex(const std::string& pattern) {
    std::string out = "^";
    for (size_t i = 0; i < pattern.size(); i++) {
        const char c = pattern[i];
        if (c == '*' && i + 1 < pattern.size() && pattern[i + 1] == '*') {
            const bool slash = i + 2 < pattern.size() && pattern[i + 2] == '/';
            out += slash ? "(?:.*/)?" : ".*";
            i += slash ? 2 : 1;
        } else if (c == '*') {
            out += "[^/]*";
        } else if (c == '?') {
            out += "[^/]";
        } else {
            if (std::string("\\^$.|?*+()[]{}/").find(c) != std::string::npos) out += '\\';
            out += c;
        }
    }
    return std::regex(out + "$", std::regex::icase);
}

std::vector<std::string> glob(const std::string& folder, const std::string& pattern) {
    const std::regex regex = glob_regex(pattern);
    const int depth = pattern.find("**") != std::string::npos ? kMaxDepth : static_cast<int>(std::count(pattern.begin(), pattern.end(), '/'));
    std::vector<std::string> found;
    std::vector<std::pair<fs::path, int>> pending{{fs::path(folder), 0}};
    while (!pending.empty()) {
        const auto [current, level] = pending.back();
        pending.pop_back();
        std::vector<fs::path> files, dirs;
        entries(current, &files, level < depth ? &dirs : nullptr);
        for (const fs::path& file : files) {
            if (std::regex_match(file.lexically_relative(folder).generic_string(), regex)) found.push_back(file.string());
        }
        for (const fs::path& dir : dirs) {
            if (!skipped_folder(dir.filename().string())) pending.push_back({dir, level + 1});
        }
    }
    return found;
}

bool is_test_file(const TestSuite& suite, const std::string& root, const std::string& path) {
    const std::string full = normal(fs::path(root) / path);
    if (!starts_with(full, suite.folder + "/")) return false;
    const std::string relative = relative_to(suite.folder, full);
    for (const std::string& tests : suite.framework.tests) {
        if (std::regex_match(relative, glob_regex(tests))) return true;
    }
    return false;
}

std::optional<std::string> find_program(const TestFramework& framework, const std::string& folder, const std::function<bool(const std::string&)>& has_workflow) {
    for (const std::string& alternative : framework.program) {
        if (starts_with(alternative, "workflow:")) {
            if (has_workflow && has_workflow(alternative.substr(9))) return alternative;
            continue;
        }
        const size_t space = alternative.find(' ');
        const std::string first = alternative.substr(0, space);
        const std::optional<std::string> found = first.find('/') != std::string::npos ? local(folder, first) : on_path(first);
        if (!found) continue;
        return quote(*found) + (space == std::string::npos ? "" : alternative.substr(space));
    }
    return std::nullopt;
}

std::vector<TestSuite> detect(const std::string& given_root, const std::vector<std::string>& changed, const std::function<bool(const std::string&)>& has_workflow, const Find& find) {
    const std::string root = normal(given_root);
    std::vector<std::pair<std::string, std::vector<TestSuite>>> by_folder;
    for (const std::string& folder : folders(root)) {
        std::vector<TestSuite> found;
        std::set<std::string> groups;
        // Groups a parent folder already runs: a nested folder of the same kind counts only with its own project file
        // (a nested package.json), not because it holds test files (a pytest project's tests/ folder).
        std::set<std::string> inherited;
        for (const auto& [parent, suites] : by_folder) {
            if (!starts_with(folder, parent + "/")) continue;
            for (const TestSuite& suite : suites) inherited.insert(lower(suite.framework.group));
        }
        for (const TestFramework& framework : catalog()) {
            if (groups.count(lower(framework.group))) continue;
            const bool nested = inherited.count(lower(framework.group)) > 0;
            bool marked = false;
            for (const TestMarker& marker : framework.markers) {
                if (nested && is_test_pattern(framework, marker.file)) continue;
                if (matches(folder, marker)) { marked = true; break; }
            }
            if (!marked) continue;
            const std::optional<std::string> program = find ? find(framework, folder) : find_program(framework, folder, has_workflow);
            if (!program) continue;
            std::optional<std::string> build;
            if (framework.build_dirs && !framework.build_dirs->empty()) {
                for (const std::string& dir : *framework.build_dirs) {
                    std::error_code failure;
                    if (fs::is_directory(fs::path(folder) / dir, failure)) { build = normal(fs::path(folder) / dir); break; }
                }
                if (!build) continue;
            }
            TestSuite suite{framework, folder, *program, build, folder == root ? "" : relative_to(root, folder)};
            if (framework.exclusive) {
                found = {suite};
                break;
            }
            found.push_back(std::move(suite));
            groups.insert(lower(framework.group));
        }
        if (!found.empty()) by_folder.push_back({folder, std::move(found)});
    }
    std::vector<TestSuite> chosen;
    for (const std::string& path : changed) {
        const std::string full = normal(fs::path(root) / path);
        const std::vector<TestSuite>* owner = nullptr;
        size_t longest = 0;
        for (const auto& [folder, suites] : by_folder) {
            if ((full == folder || starts_with(full, folder + "/")) && (folder.size() > longest || !owner)) {
                owner = &suites;
                longest = folder.size();
            }
        }
        if (!owner) continue;
        for (const TestSuite& suite : *owner) {
            if (std::find(chosen.begin(), chosen.end(), suite) == chosen.end()) chosen.push_back(suite);
        }
    }
    if (chosen.size() > kMaxSuites) chosen.resize(kMaxSuites);
    return chosen;
}

}  // namespace test_frameworks

// ---- the flaky record ------------------------------------------------------------------------------------------

fs::path TestRecords::path_for(const fs::path& home, const std::string& root) { return home / "test-records" / (snapshot::project_key(normal(root)) + ".json"); }

TestRecords TestRecords::load(const fs::path& home, const std::string& root) {
    TestRecords records;
    records.path_ = path_for(home, root);
    try {
        std::error_code failure;
        if (!fs::exists(records.path_, failure)) return records;
        const json saved = json::parse(read_file(records.path_));
        for (const auto& [key, list] : saved.at("tests").items()) {
            if (!list.is_array()) continue;
            for (const json& item : list) {
                if (!item.is_object()) continue;
                records.tests_[key].push_back({item.value("fingerprint", ""), item.value("outcome", ""), item.value("at", "")});
            }
        }
    } catch (const std::exception&) {
        records.tests_.clear();
    }
    return records;
}

void TestRecords::add(const std::string& suite, const TestRun& run, const std::string& fingerprint) {
    if (!run.usable) return;
    const std::string now = now_iso();
    for (const TestOutcome& result : run.results) {
        if (result.outcome != "passed" && result.outcome != "failed") continue;
        std::vector<Entry>& list = tests_[suite + "::" + result.id];
        list.push_back({fingerprint, result.outcome, now});
        if (list.size() > kKeep) list.erase(list.begin(), list.end() - static_cast<std::ptrdiff_t>(kKeep));
    }
}

bool TestRecords::is_flaky(const std::string& suite, const std::string& id) const {
    const auto found = tests_.find(suite + "::" + id);
    if (found == tests_.end()) return false;
    std::map<std::string, std::pair<bool, bool>> seen;
    for (const Entry& entry : found->second) {
        auto& [passed, failed] = seen[entry.fingerprint];
        passed = passed || entry.outcome == "passed";
        failed = failed || entry.outcome == "failed";
        if (passed && failed) return true;
    }
    return false;
}

void TestRecords::save() const {
    // Keep the file bounded: the 5000 most recently run tests.
    std::vector<std::pair<std::string, const std::vector<Entry>*>> kept;
    for (const auto& [key, list] : tests_) kept.push_back({key, &list});
    if (kept.size() > 5000) {
        std::sort(kept.begin(), kept.end(), [](const auto& a, const auto& b) {
            return (a.second->empty() ? "" : a.second->back().at) > (b.second->empty() ? "" : b.second->back().at);
        });
        kept.resize(5000);
    }
    json tests = json::object();
    for (const auto& [key, list] : kept) {
        json items = json::array();
        for (const Entry& entry : *list) items.push_back({{"fingerprint", entry.fingerprint}, {"outcome", entry.outcome}, {"at", entry.at}});
        tests[key] = std::move(items);
    }
    write_file_atomic(path_, json{{"version", 1}, {"tests", tests}}.dump());
}

// ---- the proof -------------------------------------------------------------------------------------------------

namespace test_proof {

namespace {

std::string last_line(const std::string& output) {
    std::vector<std::string> lines;
    for (const std::string& line : split(replace_all(output, "\r", ""), '\n')) {
        const std::string trimmed = trim(line);
        if (!trimmed.empty()) lines.push_back(trimmed);
    }
    std::string line = lines.empty() ? "" : lines.back();
    for (auto it = lines.rbegin(); it != lines.rend(); ++it) {
        if (it->find("rror") != std::string::npos || it->find("not found") != std::string::npos || it->find("not recognized") != std::string::npos || it->find("No module") != std::string::npos) {
            line = *it;
            break;
        }
    }
    return utf8_length(line) > 160 ? utf8_prefix(line, 157) + "…" : line;
}

std::string tail(const std::string& output) { return output.size() <= 1200 ? trim(output) : "…" + trim(utf8_suffix(output, 1200)); }

/// A test's file as a path relative to the project root, from an absolute path or one relative to its suite.
std::optional<std::string> root_relative(const std::string& root, const TestSuite& suite, const std::optional<std::string>& file) {
    if (!file) return std::nullopt;
    const std::string path = replace_all(*file, "\\", "/");
    if (!path.empty() && path[0] == '/') return relative_to(root, fs::path(path).lexically_normal().string());
    return !suite.relative.empty() && !starts_with(path, suite.relative + "/") ? suite.relative + "/" + path : path;
}

/// pytest's JUnit ids carry the module ("tests.test_calc.TestCalc.test_total"); the module's file is the test's file.
std::optional<std::string> guess_file(const TestSuite& suite, const std::string& id) {
    const std::vector<std::string> parts = split(id, '.');
    for (size_t n = parts.size() - 1; n >= 1 && n < parts.size(); n--) {
        const std::string candidate = join(std::vector<std::string>(parts.begin(), parts.begin() + static_cast<std::ptrdiff_t>(n)), "/") + ".py";
        std::error_code failure;
        if (fs::is_regular_file(fs::path(suite.folder) / candidate, failure)) return candidate;
    }
    return std::nullopt;
}

/// The fixed part of an absolute glob: the folder up to the first segment with a wildcard.
std::string glob_root(const std::string& pattern) {
    std::string fixed = pattern.substr(0, pattern.find('*'));
    while (!fixed.empty() && fixed.back() == '/') fixed.pop_back();
    return fs::path(fixed + "/x").parent_path().string();
}

TestRun run_suite(const Context& c, const TestSuite& suite, const fs::path& folder, const CancelToken& cancel) {
    fs::create_directories(folder / "reports");
    const std::string report_dir = (folder / "reports").string(), report = (folder / "report.xml").string();
    const auto started = fs::file_time_type::clock::now() - std::chrono::seconds(2);
    TestCommandResult run;
    if (starts_with(suite.program, "workflow:")) {
        if (!c.workflow) return {false, "The project's workflows can't run here.", {}, -1};
        run = c.workflow(suite.program.substr(9), cancel);
    } else {
        run = c.run(command(suite, quote(report), quote(report_dir)), suite.folder, c.limit, cancel);
    }
    if (run.timed_out) return {false, "timed out after " + std::to_string(c.limit.count() / 60) + " minutes", {}, run.exit_code};
    if (run.exit_code == 127) {
        const std::string said = last_line(run.output);
        return {false, said.empty() ? "its program didn't start" : said, {}, run.exit_code};
    }
    const TestFramework& framework = suite.framework;
    if (framework.reader == "exit") return {true, "", {TestOutcome{"", run.exit_code == 0 ? "passed" : "failed", run.exit_code == 0 ? "" : tail(run.output), std::nullopt}}, run.exit_code};

    std::vector<std::string> documents;
    if (framework.report == "stdout") {
        documents.push_back(run.output);
    } else {
        const std::string pattern = replace_all(replace_all(replace_all(framework.report, "{report}", report), "{reportDir}", report_dir), "{buildDir}", suite.build_dir.value_or(""));
        std::vector<std::string> files;
        if (!pattern.empty() && pattern[0] == '/' && pattern.find('*') == std::string::npos) {
            std::error_code failure;
            if (fs::is_regular_file(pattern, failure)) files.push_back(pattern);
        } else if (!pattern.empty() && pattern[0] == '/') {
            const std::string base = glob_root(pattern);
            std::string rest = pattern.substr(base.size());
            while (!rest.empty() && rest[0] == '/') rest.erase(0, 1);
            files = test_frameworks::glob(base, rest);
        } else {
            files = test_frameworks::glob(suite.folder, pattern);
        }
        if (files.size() > 2000) files.resize(2000);
        for (const std::string& file : files) {
            std::error_code failure;
            const auto modified = fs::last_write_time(file, failure);
            if (failure || modified < started || fs::file_size(file, failure) > (64u << 20) || failure) continue;
            try {
                documents.push_back(read_file(file));
            } catch (const std::exception&) {
            }
        }
    }
    std::vector<TestOutcome> results = test_reports::read(framework.reader, documents);
    for (TestOutcome& result : results) {
        if (!result.file) result.file = guess_file(suite, result.id);
    }
    const bool any_failed = std::any_of(results.begin(), results.end(), [](const TestOutcome& r) { return r.outcome == "failed"; });
    // A run that stops with an error and prints nothing still says so, never an empty reason that reads as "no checks".
    std::string said = last_line(run.output);
    if (said.empty()) said = "it stopped without printing anything";
    if (results.empty() && run.exit_code != 0) {
        return {false, documents.empty() && framework.report != "stdout" ? "it wrote no results · " + said : said, {}, run.exit_code};
    }
    if (!results.empty() && run.exit_code != 0 && !any_failed) return {false, said, {}, run.exit_code};
    return {true, "", std::move(results), run.exit_code};
}

void write_preserving(const fs::path& file, const std::string& data) {
    std::error_code failure;
    const fs::file_status status = fs::status(file, failure);
    const bool existed = !failure && fs::exists(status);
    fs::create_directories(file.parent_path());
    write_file_atomic(file, data);
    if (existed) fs::permissions(file, status.permissions(), failure);
}

}  // namespace

fs::path journal_path(const fs::path& home, const std::string& root) { return home / "test-proof" / (snapshot::project_key(normal(root)) + ".json"); }

std::vector<std::string> recover(const fs::path& home, const std::string& root) {
    const fs::path path = journal_path(home, root);
    std::error_code failure;
    if (!fs::exists(path, failure)) return {};
    std::vector<std::string> conflicts;
    try {
        const json swap = json::parse(read_file(path));
        const Workspace workspace(root);
        conflicts = snapshot::restore(home, workspace, swap.at("from").get<std::string>(), swap.at("after").get<std::string>());
    } catch (const Error&) {
        // A project that is gone, or a manifest Mason cannot read: nothing to put back.
    } catch (const json::exception&) {
    }
    fs::remove(path, failure);
    return conflicts;
}

std::string command(const TestSuite& suite, const std::string& report, const std::string& report_dir) {
    std::string line = suite.framework.command;
    line = replace_all(line, "{program}", suite.program);
    line = replace_all(line, "{report}", report);
    line = replace_all(line, "{reportDir}", report_dir);
    line = replace_all(line, "{buildDir}", suite.build_dir ? quote(*suite.build_dir) : "");
    return line;
}

std::string fingerprint(const snapshot::Stored& stored, const TestSuite& suite) {
    const std::string prefix = suite.relative.empty() ? "" : suite.relative + "/";
    std::string text;
    for (const auto& [path, hash] : stored.files) {
        if (!starts_with(path, prefix)) continue;
        text += path;
        text += '\0';
        text += hash + "\n";
    }
    return sha(text).substr(0, 24);
}

bool mentions(const std::string& text, const std::string& id) {
    if (id.empty()) return true;
    if (id.find(' ') == std::string::npos) return text.find(short_name(id)) != std::string::npos;
    const std::vector<std::string> words = split(id, ' ', false);
    const size_t least = std::min<size_t>(2, words.size());
    for (size_t k = words.size(); k >= least && k > 0; k--) {
        const std::string tail_words = join(std::vector<std::string>(words.end() - static_cast<std::ptrdiff_t>(k), words.end()), " ");
        if (text.find(tail_words) != std::string::npos) return true;
    }
    return false;
}

Judged judge(const TestSuite& suite, const TestRun& after, const TestRun* before, const TestRun* confirm, const std::set<std::string>& test_files, const std::set<std::string>& source_files,
             const std::string& root, const std::function<bool(const std::string&)>& flaky, const std::function<bool(const TestOutcome&)>& is_new) {
    (void)source_files;
    Judged judged;
    if (!after.usable) return judged;
    const std::string key = suite.framework.key;
    const auto changed_in = [&](const TestOutcome& t, const std::set<std::string>& set) {
        const std::optional<std::string> file = root_relative(root, suite, t.file);
        return file && set.count(*file) > 0;
    };
    for (const TestOutcome& a : after.results) {
        if (a.outcome == "skipped") continue;
        const bool is_flaky = flaky && flaky(a.id);
        const auto verdict = [&](const std::string& word, const std::string& before_outcome = "") {
            const bool softened = is_flaky && (word == "proven" || word == "broke" || word == "fails");
            return ProofTest{key, a.id, softened ? "flaky" : word, a.message, a.file, before_outcome};
        };
        if (!before) {
            if (a.outcome == "passed") judged.still_passing++;
            else judged.tests.push_back(verdict("fails"));
            continue;
        }
        if (!before->usable) {
            if (a.outcome == "passed") judged.uncompared++;
            else judged.tests.push_back(verdict("fails"));
            continue;
        }
        const TestOutcome* b = before->find(a.id);
        if (a.outcome == "passed") {
            if (b && b->outcome == "failed") judged.tests.push_back(verdict("proven", "failed"));
            else if (!b) {
                // Missing before: a new test that needs the new code counts as failing before, as SWE-bench counts it.
                // A test whose own file was put back did not exist then, so it proves nothing.
                if (changed_in(a, test_files)) judged.tests.push_back(verdict("proven", "missing"));
                else judged.tests.push_back(verdict("new"));
            } else if (b->outcome == "passed" && is_new && is_new(a)) {
                judged.tests.push_back(verdict("doesnt-prove"));
            } else {
                judged.still_passing++;
            }
        } else {
            if (b && b->outcome == "passed") {
                const TestOutcome* again = confirm ? confirm->find(a.id) : nullptr;
                if (again && again->outcome == "passed") judged.tests.push_back(ProofTest{key, a.id, "flaky", a.message, a.file, ""});
                else judged.tests.push_back(verdict("broke", "passed"));
            } else if (b && b->outcome == "failed") {
                judged.tests.push_back(verdict("already-failing", "failed"));
            } else {
                judged.tests.push_back(verdict("fails"));
            }
        }
    }
    return judged;
}

std::optional<TestProofResult> prove(const Context& c, const CancelToken& cancel) {
    recover(c.home, c.root);
    const Workspace workspace(c.root);
    const std::string root = normal(workspace.root());
    bool complete = true;
    const snapshot::Map after = snapshot::capture(workspace, c.start, &complete);
    // Past the snapshot limits a file missing on one side may only have been left out, so only files on both sides count.
    const bool whole = complete && c.start_complete;
    std::vector<std::string> changed;
    std::map<std::string, snapshot::Change> change_of;
    for (const snapshot::Change& change : snapshot::changes(c.start, after)) {
        if (!whole && (!change.before || !change.after)) continue;
        changed.push_back(change.path);
        change_of[change.path] = change;
    }
    if (changed.empty()) return std::nullopt;
    const std::vector<TestSuite> suites = test_frameworks::detect(root, changed, c.has_workflow);
    if (suites.empty()) return std::nullopt;

    std::set<std::string> test_files, source_files;
    for (const std::string& path : changed) {
        const bool is_test = std::any_of(suites.begin(), suites.end(), [&](const TestSuite& suite) { return test_frameworks::is_test_file(suite, root, path); });
        (is_test ? test_files : source_files).insert(path);
    }
    TestProofResult result;
    result.only_tests_changed = source_files.empty();

    const snapshot::Stored start_stored = snapshot::store(c.home, workspace, c.start);
    const snapshot::Stored after_stored = snapshot::store(c.home, workspace, after);
    const fs::path scratch = fs::path(root) / ".mason-sandbox" / ("test-proof-" + new_id().substr(0, 12));
    // The "before" side runs in a temporary Git worktree (docs/design/agent-loop.md §2): the user's files are never
    // swapped. It is HEAD with the request's starting state laid over it, plus the current tests.
    const fs::path tree = scratch / "before";
    bool tree_made = false;
    fs::create_directories(scratch);
    const auto cleanup = [&] {
        std::error_code ignored;
        if (tree_made) git_state::remove_worktree(workspace, tree);
        fs::remove_all(scratch, ignored);
        snapshot::discard(c.home, workspace, start_stored.id);
        snapshot::discard(c.home, workspace, after_stored.id);
    };
    try {
        std::map<std::string, TestRun> after_runs, before_runs, confirm_runs;
        const auto id_of = [](const TestSuite& suite) { return suite.framework.key + "@" + suite.folder; };
        for (const TestSuite& suite : suites) {
            if (c.progress) c.progress("Running " + suite.framework.name + " on your change");
            after_runs[id_of(suite)] = run_suite(c, suite, scratch / ("after-" + suite.framework.key), cancel);
        }
        const bool any_usable = std::any_of(after_runs.begin(), after_runs.end(), [](const auto& run) { return run.second.usable; });
        if (!source_files.empty() && any_usable && git_state::is_repository(root)) {
            if (c.progress) c.progress("Making a temporary copy of the code before your change");
            tree_made = git_state::add_worktree(workspace, tree);
            if (tree_made) {
                const auto put = [&](const std::string& path, const std::shared_ptr<const std::string>& data) {
                    const fs::path full = tree / path;
                    std::error_code ignored;
                    if (!data) {
                        fs::remove(full, ignored);
                        return;
                    }
                    fs::create_directories(full.parent_path(), ignored);
                    write_preserving(full, *data);
                };
                // The request's starting state: HEAD plus what already differed from it when the request began.
                for (const auto& [path, entry] : c.start) put(path, entry.missing ? nullptr : entry.data);
                // A file the request changed that the start capture left out is as HEAD has it, which the worktree already is.
                // The current tests, so a new test runs against the old code.
                for (const std::string& path : test_files) put(path, change_of[path].after);
                for (const TestSuite& suite : suites) {
                    check_cancel(cancel);
                    if (!after_runs[id_of(suite)].usable) continue;
                    if (starts_with(suite.program, "workflow:")) {
                        before_runs[id_of(suite)] = TestRun{false, "the project's workflow runs only in the project folder", {}, -1};
                        continue;
                    }
                    TestSuite there = suite;
                    there.folder = (tree / suite.relative).lexically_normal().string();
                    // A program inside the project (node_modules/.bin/jest) is not in a fresh worktree: the project's own is used.
                    if (!there.program.empty() && there.program.find('/') != std::string::npos && there.program[0] != '/' && !fs::exists(fs::path(there.folder) / there.program))
                        there.program = (fs::path(suite.folder) / suite.program).string();
                    if (there.build_dir && starts_with(*there.build_dir, root + "/")) there.build_dir = (tree / there.build_dir->substr(root.size() + 1)).string();
                    if (c.progress) c.progress("Running " + suite.framework.name + " on the code before your change");
                    before_runs[id_of(suite)] = run_suite(c, there, scratch / ("before-" + suite.framework.key), cancel);
                }
            }
        }

        // A test that passed before and fails now is run once more, so a flaky one is not taken for a break.
        for (const TestSuite& suite : suites) {
            const auto b = before_runs.find(id_of(suite));
            if (b == before_runs.end() || !b->second.usable) continue;
            const TestRun& a = after_runs[id_of(suite)];
            const bool broke = std::any_of(a.results.begin(), a.results.end(), [&](const TestOutcome& t) {
                const TestOutcome* was = b->second.find(t.id);
                return t.outcome == "failed" && was && was->outcome == "passed";
            });
            if (!broke) continue;
            if (c.progress) c.progress("Running " + suite.framework.name + " again to confirm a failure");
            confirm_runs[id_of(suite)] = run_suite(c, suite, scratch / ("confirm-" + suite.framework.key), cancel);
        }

        TestRecords records = TestRecords::load(c.home, root);
        for (const TestSuite& suite : suites) {
            const std::string print = fingerprint(after_stored, suite);
            records.add(suite.framework.key, after_runs[id_of(suite)], print);
            const auto b = before_runs.find(id_of(suite));
            if (b != before_runs.end()) records.add(suite.framework.key, b->second, fingerprint(start_stored, suite));
            const auto again = confirm_runs.find(id_of(suite));
            if (again != confirm_runs.end()) records.add(suite.framework.key, again->second, print);
        }
        try {
            records.save();
        } catch (const std::exception&) {
            // A record that cannot be written never changes the proof.
        }

        for (const TestSuite& suite : suites) {
            const TestRun& a = after_runs[id_of(suite)];
            const auto b = before_runs.find(id_of(suite));
            const auto again = confirm_runs.find(id_of(suite));
            const TestRun* before = b == before_runs.end() ? nullptr : &b->second;
            const auto is_new = [&](const TestOutcome& test) {
                const std::optional<std::string> file = root_relative(root, suite, test.file);
                if (!file || !test_files.count(*file)) return false;
                const std::shared_ptr<const std::string> original = change_of[*file].before;
                if (!original) return true;
                return !mentions(*original, test.id);
            };
            Judged judged = judge(suite, a, before, again == confirm_runs.end() ? nullptr : &again->second, test_files, source_files, root,
                                  [&](const std::string& id) { return records.is_flaky(suite.framework.key, id); }, is_new);
            result.tests.insert(result.tests.end(), judged.tests.begin(), judged.tests.end());
            ProofSuite shown{suite.framework.key, suite.framework.name, suite.relative, command(suite, "{report}", "{reportDir}"), suite.framework.reader};
            shown.compared_before = before && before->usable;
            shown.still_passing = judged.still_passing;
            shown.uncompared = judged.uncompared;
            shown.problem = a.usable ? "" : a.problem;
            shown.before_problem = before && !before->usable ? before->problem : "";
            result.suites.push_back(std::move(shown));
        }
    } catch (...) {
        cleanup();
        throw;
    }
    cleanup();
    return result;
}

std::optional<std::string> handback(const TestProofResult& proof) {
    const std::vector<ProofTest> blocking = proof.blocking();
    if (blocking.empty()) return std::nullopt;
    std::string out = "The project's tests do not pass yet. Fix the code (or the test, if the test is wrong), then finish to run them again.\n";
    for (size_t i = 0; i < blocking.size() && i < 8; i++) {
        const ProofTest& t = blocking[i];
        out += "- " + display(t) + (t.verdict == "broke" ? ": it passed before your change and fails now." : ": it fails.");
        if (!t.message.empty()) {
            const std::string message = utf8_length(t.message) > 800 ? utf8_prefix(t.message, 800) + "…" : t.message;
            std::vector<std::string> lines = split(replace_all(message, "\r", ""), '\n');
            if (lines.size() > 12) lines.resize(12);
            for (std::string& line : lines) line = "    " + line;
            out += "\n" + join(lines, "\n");
        }
        out += "\n";
    }
    if (blocking.size() > 8) out += "…and " + std::to_string(blocking.size() - 8) + " more.\n";
    return out;
}

std::optional<std::string> weak_tests(const TestProofResult& proof) {
    std::vector<std::string> names;
    for (const ProofTest& t : proof.tests) {
        if (t.verdict == "doesnt-prove" && names.size() < 6) names.push_back(display(t));
    }
    if (names.empty()) return std::nullopt;
    const bool one = names.size() == 1;
    return join(names, ", ") + (one ? " passes" : " pass") + " on the code before your change too, so " + (one ? "it doesn't" : "they don't") + " show the change works. " +
           "If a test is meant to prove the change, make it check the new behaviour. Otherwise, finish again.";
}

std::string display(const ProofTest& test) { return test.id.empty() ? "The project's tests" : "`" + short_name(test.id) + "`"; }

std::string short_name(const std::string& id) {
    std::string trimmed = id;
    while (!trimmed.empty() && std::isspace(static_cast<unsigned char>(trimmed.back()))) trimmed.pop_back();
    const auto last = [&](const std::string& needle) { const size_t at = trimmed.rfind(needle); return at == std::string::npos ? -1L : static_cast<long>(at); };
    const long cut = std::max({last("."), last("/"), last("::"), last("#")});
    // Sentences (rspec, jest) read better whole.
    if (trimmed.find(' ') != std::string::npos) return utf8_length(trimmed) > 80 ? utf8_prefix(trimmed, 77) + "…" : trimmed;
    std::string name = cut >= 0 && cut < static_cast<long>(trimmed.size()) - 1 ? trimmed.substr(static_cast<size_t>(cut) + 1) : trimmed;
    while (!name.empty() && name[0] == ':') name.erase(0, 1);
    return utf8_length(name) > 80 ? utf8_prefix(name, 77) + "…" : name;
}

std::string receipt(const TestProofResult& proof) { return check_words::text(check_words::build(nullptr, {}, &proof, "Completed", "", false), true); }

std::string subject(const std::vector<TestSuite>& suites) {
    std::vector<std::string> names;
    for (const TestSuite& suite : suites) {
        if (std::find(names.begin(), names.end(), suite.framework.name) == names.end()) names.push_back(suite.framework.name);
    }
    return join(names, ", ") + " before and after your change";
}

}  // namespace test_proof
}  // namespace mason
