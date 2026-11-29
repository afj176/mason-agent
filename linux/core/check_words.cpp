#include "check_words.hpp"

#include <algorithm>
#include <cmath>
#include <regex>
#include <set>

#include "derived.hpp"
#include "test_proof.hpp"

namespace mason::check_words {

namespace {

std::string trim_end(std::string text, const std::string& chars) {
    while (!text.empty() && chars.find(text.back()) != std::string::npos) text.pop_back();
    return text;
}

std::string trim_start(const std::string& text, const std::string& chars) {
    size_t i = 0;
    while (i < text.size() && chars.find(text[i]) != std::string::npos) i++;
    return text.substr(i);
}

std::string sentence(const std::string& text) {
    std::string s = trim_end(trim(text), ".");
    if (!s.empty() && s[0] >= 'a' && s[0] <= 'z') s[0] = static_cast<char>(s[0] - 'a' + 'A');
    return s;
}

std::string lower_first(std::string text) {
    if (!text.empty() && text[0] >= 'A' && text[0] <= 'Z') text[0] = static_cast<char>(text[0] - 'A' + 'a');
    return text;
}

std::string shorten(const std::string& text, size_t limit) {
    if (utf8_length(text) <= limit) return text;
    return trim(utf8_prefix(text, limit - 3)) + "…";
}

std::string plain_quotes(std::string text) {
    for (const char* curly : {"“", "”"}) text = replace_all(text, curly, "\"");
    for (const char* curly : {"‘", "’"}) text = replace_all(text, curly, "'");
    return text;
}

bool same(const std::string& a, const std::string& b) {
    return to_lower(plain_quotes(trim_end(trim(a), "."))) == to_lower(plain_quotes(trim_end(trim(b), ".")));
}

std::string file_of(const DerivedCheck& check) { return trim_start(check.path, "./"); }

bool independent(const DerivedCheck& check) { return starts_with(check.feature, "Independent review"); }

std::string how(const DerivedCheck& check) {
    const std::string file = file_of(check);
    if (starts_with(check.kind, "browser_")) {
        // Linux opens pages in the Chromium-family browser it finds; a scenario runs at both widths, a single check at desktop width.
        const std::string where = "Opened " + file + " in Chromium";
        if (check.kind == "browser_canvas") return where + " · measured what the canvas draws";
        if (independent(check)) return where + " · a test the model wrote after the work";
        return where + (check.kind == "browser_flow" ? " · phone and desktop width" : " · desktop width");
    }
    if (check.kind == "document_text") return "Read " + file;
    if (check.kind == "python_test") return "Ran the Python tests";
    if (check.kind == "project_test") return "Ran the project's tests";
    return "Checked " + file;
}

std::string details(const DerivedCheck& check, const std::string& detail) {
    std::vector<std::string> parts;
    const std::string file = file_of(check);
    if (!file.empty()) parts.push_back(file);
    if (starts_with(check.kind, "browser_")) {
        parts.push_back("Chromium");
        parts.push_back(check.kind == "browser_flow" ? "390 and 1280 px wide" : "1280 px wide");
    }
    std::smatch exit;
    if (std::regex_search(detail, exit, std::regex(R"((?:· exit|exited) (-?\d+))"))) parts.push_back("exit code " + exit[1].str());
    return join(parts, " · ");
}

std::optional<std::string> expected_of(const DerivedCheck& check) {
    if (check.kind == "browser_flow") return std::string("Every step of the test passes");
    if (check.kind == "python_test" || check.kind == "project_test") return std::string("The tests pass");
    if (trim(check.expected).empty()) return std::nullopt;
    return check.expected;
}

std::string not_run_why(const std::string& detail) {
    if (detail.find("No Chrome, Chromium") != std::string::npos) return "No browser on this computer to open the page";
    if (detail.find("sandbox is unavailable") != std::string::npos) return "The sandbox is unavailable here, so it didn't run";
    if (detail.find("requires Auto or approval") != std::string::npos) return "Needs Auto, or your OK, to open the page";
    if (detail.find("changed during") != std::string::npos) return "Files changed while checking · run again";
    if (detail.find("changed after planning") != std::string::npos) return "The test changed after planning";
    return "Not checked automatically";
}

std::pair<Tone, std::pair<std::string, std::string>> headline(const std::vector<Group>& groups, int passed, int failed, int total, int ran, const std::string& state, const std::string& detail, bool running) {
    const std::string checks = total == 1 ? "check" : "checks";
    if (running) return {Tone::Running, {"Checking…", std::to_string(passed + failed) + " of " + std::to_string(total) + " done"}};
    if (total == 0) return {Tone::Idle, {"No checks for this request", "Nothing in it could be checked automatically."}};
    if (ran == 0) {
        const std::string why = reason(detail);
        return {Tone::Idle, {"Checks didn't run", why.empty() ? "The run stopped before checking." : sentence(why) + "."}};
    }
    if (failed > 0) {
        for (const Group& group : groups) {
            for (const Row& row : group.rows) {
                if (row.mark == Mark::Failed) return {Tone::Bad, {std::to_string(failed) + " of " + std::to_string(total) + " " + checks + " failed", row.what}};
            }
        }
    }
    if (state == "Needs verification" || state == "Stopped" || state == "Blocked" || passed < total) {
        const std::string why = reason(detail);
        const std::string lead = std::to_string(passed) + (passed == 1 ? " check passed" : " checks passed");
        return {Tone::Look, {"Works, but take a look", why.empty() ? lead : lead + " · " + why}};
    }
    bool browser = true, both = true;
    for (const Group& group : groups) {
        for (const Row& row : group.rows) {
            browser = browser && row.how.find(" in Chromium") != std::string::npos;
            both = both && row.how.find("phone and desktop width") != std::string::npos;
        }
    }
    const std::string sub = !browser ? "Each one ran after the last change" : both ? "In Chromium at phone and desktop width" : "In Chromium at desktop width";
    return {Tone::Good, {total == 1 ? "The check passed" : "All " + std::to_string(total) + " checks passed", sub}};
}

}  // namespace

std::string reason(const std::string& detail) {
    if (trim(detail).empty()) return "";
    if (detail.find("could not design valid independent browser tests") != std::string::npos) return "the extra review couldn't run on this page";
    if (contains_ci(detail, "disagree")) return "the model and Mason's checks disagree";
    if (detail.find("kept repeating") != std::string::npos) return "Mason stopped a loop";
    std::string text = std::regex_replace(detail, std::regex(R"(^\s*\d+ feature checks? passed\.\s*)"), "");
    text = std::regex_replace(text, std::regex(R"(^(Completed|Needs verification)\s*·\s*)"), "");
    text = replace_all(text, "\n", " ");
    const size_t stop = text.find(". ");
    if (stop != std::string::npos && stop > 0) text = text.substr(0, stop);
    text = trim_end(text, ".");
    text = shorten(text, 90);
    return lower_first(text);
}

std::string what(const DerivedCheck& check) {
    const std::string feature = trim(std::regex_replace(check.feature, std::regex(R"(^Independent review\s*·\s*)"), ""));
    const std::string file = file_of(check);
    if (check.kind == "browser_heading" && !check.expected.empty()) return "Heading reads “" + check.expected + "”";
    if (check.kind == "browser_text" && !check.expected.empty()) return "Page says “" + check.expected + "”";
    if (check.kind == "browser_click" && !check.target.empty()) {
        const int clicks = derived::clicks_for(check);
        return "Clicking “" + check.target + "”" + (clicks > 1 ? " " + std::to_string(clicks) + " times" : "") + " shows “" + check.expected + "”";
    }
    if (check.kind == "document_text" && !check.expected.empty()) return file + " contains “" + check.expected + "”";
    if (check.kind == "browser_canvas") return !feature.empty() ? sentence(feature) : "The canvas draws a picture";
    if (check.kind == "python_test" || check.kind == "project_test") return !feature.empty() ? sentence(feature) + " · tests pass" : "The project's tests pass";
    return !feature.empty() ? sentence(feature) : "Check on " + file;
}

std::string saw(const DerivedCheck& check, const std::string& detail) {
    // A scenario's step: "at 390px, step 2, text #cart: expected '1 item', observed '' (0 visible)", or Windows'
    // "Step 2 after click #add, text #cart: expected '1 item', observed '' (0 visible)".
    std::smatch step;
    if (std::regex_search(detail, step, std::regex(R"([Ss]tep (\d+)(?: after [^,]+)?, [^:]+: expected '([^']*)', observed '([^']*)' \((\d+) visible\))"))) {
        const std::string observed = step[3].str();
        const std::string seen = step[4].str() == "0" ? "Nothing matching was on the page" : observed.empty() ? "It was empty" : "“" + observed + "”";
        return seen + ", at step " + step[1].str();
    }
    std::smatch timeout;
    if (std::regex_search(detail, timeout, std::regex(R"(Timeout (\d+)ms exceeded)"))) {
        const double seconds = std::round(std::stoi(timeout[1].str()) / 100.0) / 10.0;
        char text[48];
        if (seconds == std::floor(seconds)) std::snprintf(text, sizeof text, "Not on the page after %d seconds", static_cast<int>(seconds));
        else std::snprintf(text, sizeof text, "Not on the page after %.1f seconds", seconds);
        return text;
    }
    std::smatch clicked;
    if (std::regex_search(detail, clicked, std::regex(R"(Clicked '[^']*' (\d+) times\. The page never displayed)"))) return "Not on the page after " + clicked[1].str() + " clicks";
    if (detail.find("is already shown before the click") != std::string::npos || detail.find("expect_no_text") != std::string::npos) return "It was already on the page before the click";
    if (detail.find("the page does not show it") != std::string::npos) return "Not on the page";
    if (detail.find("no visible heading reads exactly that") != std::string::npos) return "No visible heading reads that";
    if (detail.find("nothing on the page matches") != std::string::npos || detail.find("nothing visible matches") != std::string::npos)
        return check.target.empty() || check.kind == "browser_flow" ? "Nothing on the page matched" : "Nothing on the page called “" + check.target + "”";
    if (detail.find("text missing") != std::string::npos || detail.find("The file does not contain it") != std::string::npos) return "The file doesn't contain it";
    if (ends_with(trim(detail), " does not exist.")) return file_of(check) + " doesn't exist";
    if (detail.find("A pinned test has to pass as it was written") != std::string::npos) return "The test's own files changed during the request";
    std::smatch exit;
    if (std::regex_search(detail, exit, std::regex(R"((?:· exit|exited) (-?\d+))"))) return "The tests failed (exit code " + exit[1].str() + ")";
    if (detail.find("did not finish within") != std::string::npos || detail.find("exceeded its time budget") != std::string::npos) return "The page didn't finish loading in time";
    if (detail.find("WebGL") != std::string::npos) return "The browser couldn't draw WebGL, so the canvas wasn't checked";
    if (detail.find("No visible canvas") != std::string::npos) return "No visible canvas on the page";
    if (detail.find("shows a single colour") != std::string::npos) return "The canvas shows a single colour: nothing is drawn";
    std::smatch raised;
    if (std::regex_search(detail, raised, std::regex(R"([Tt]he page raised: (.+))"))) {
        std::string what = trim(raised[1].str());
        what = std::regex_replace(what, std::regex(R"((?:^|\b)(?:Uncaught )?(?:\w*Error|Exception):\s*)"), "");
        return "The page raised an error: " + shorten(trim(what), 110);
    }
    // The last clause of "path · assertion · reason", without code-ish noise.
    std::string tail = detail;
    if (const size_t at = tail.rfind(" · "); at != std::string::npos) tail = tail.substr(at + std::string(" · ").size());
    tail = trim(replace_all(tail, "\n", " "));
    tail = std::regex_replace(tail, std::regex(R"(^at \d+px,? (?:step \d+, )?)"), "");
    tail = std::regex_replace(tail, std::regex(R"(^[a-z]+_[a-z_]+(?: [^:]+)?: )"), "");
    tail = trim(std::regex_replace(tail, std::regex(R"(\b[0-9a-f]{16,}\b)"), ""));
    tail = std::regex_replace(tail, std::regex(R"(^(?:[Ee]rror|[Ee]xception|[Ii]nvalid\w*[Ee]xception):\s*)"), "");
    tail = shorten(tail, 140);
    return tail.empty() ? "It didn't match" : sentence(tail);
}

Row row_for(const DerivedResult& result, bool running, const std::string& judge) {
    (void)judge;
    const DerivedCheck& check = result.check;
    Row row;
    row.what = what(check);
    if (result.state == "notRun") {
        row.mark = Mark::NotChecked;
        row.how = not_run_why(result.detail);
        return row;
    }
    if (result.state != "passed" && result.state != "failed") {
        row.mark = running ? Mark::Pending : Mark::NotChecked;
        row.how = running ? "Waiting to run" : "Not run yet";
        return row;
    }
    row.how = how(check);
    row.details = details(check, result.detail);
    if (result.state == "passed") {
        row.mark = Mark::Passed;
        return row;
    }
    row.mark = Mark::Failed;
    row.expected = expected_of(check);
    row.saw = saw(check, result.detail);
    return row;
}

std::string model_name(const std::string& judge) {
    std::string name = trim(judge);
    if (ends_with(to_lower(name), ".gguf")) name = name.substr(0, name.size() - 5);
    if (name.empty() || std::regex_match(name, std::regex(R"(^mason-[a-z]+-[0-9a-f]{6,}$)")) || name.find('|') != std::string::npos || name.find("://") != std::string::npos ||
        std::regex_search(name, std::regex(R"([0-9a-f]{12,})")))
        return "The model";
    return name;
}

Card build(const DerivedReceipt& receipt, const std::vector<std::string>& units, const std::string& state, const std::string& detail, bool running, const std::string& judge) {
    return build(&receipt, units, nullptr, state, detail, running, judge);
}

std::string problem(const std::string& problem) {
    if (starts_with(problem, "timed out")) return "They ran for more than 10 minutes";
    const size_t module = problem.find("No module named");
    if (module != std::string::npos) {
        std::string name = trim(problem.substr(module + 16));
        while (!name.empty() && (name.front() == '\'' || name.front() == '"' || name.front() == ' ')) name.erase(0, 1);
        while (!name.empty() && (name.back() == '\'' || name.back() == '"' || name.back() == ' ')) name.pop_back();
        return "A module they need isn't installed: " + name;
    }
    if (problem.find("not recognized") != std::string::npos || problem.find("not found") != std::string::npos) return "Their program isn't installed";
    return utf8_length(problem) > 120 ? utf8_prefix(problem, 117) + "…" : problem;
}

Group tests(const TestProofResult& proof) {
    std::vector<Row> rows;
    std::vector<std::string> names;
    for (const ProofSuite& suite : proof.suites) {
        if (std::find(names.begin(), names.end(), suite.name) == names.end()) names.push_back(suite.name);
    }
    const auto where = [](const ProofSuite& suite) { return suite.name + (suite.folder.empty() ? "" : " in " + suite.folder); };
    const auto details_of = [&](const ProofTest& t) {
        std::vector<std::string> parts;
        if (!t.id.empty()) parts.push_back(t.id);
        for (const ProofSuite& suite : proof.suites) {
            if (suite.key == t.suite) { parts.push_back(where(suite)); break; }
        }
        return join(parts, " · ");
    };
    const auto first = [](const std::string& message) {
        std::string line;
        for (const std::string& part : split(replace_all(message, "\r", ""), '\n')) {
            if (!trim(part).empty()) { line = trim(part); break; }
        }
        if (utf8_length(line) > 140) return trim(utf8_prefix(line, 137)) + "…";
        return line.empty() ? std::string("It failed") : line;
    };
    const auto each = [&](const char* verdict, const std::function<Row(const ProofTest&)>& make) {
        for (const ProofTest& t : proof.tests) if (t.verdict == verdict) rows.push_back(make(t));
    };
    const auto name = [](const ProofTest& t) { return test_proof::display(t); };
    each("broke", [&](const ProofTest& t) { return Row{Mark::Failed, name(t) + " broke", "Passed before your change", std::string("Passes, as before"), first(t.message), details_of(t)}; });
    each("fails", [&](const ProofTest& t) { return Row{Mark::Failed, t.id.empty() ? "The project's tests fail" : name(t) + " fails", "Ran after your change", std::string("Passes"), first(t.message), details_of(t)}; });
    each("proven", [&](const ProofTest& t) {
        return Row{Mark::Passed, t.id.empty() ? "The project's tests prove the change" : name(t) + " proves the change",
                   t.before == "missing" ? "Couldn't run before your change, passes now" : "Failed before your change, passes now", std::nullopt, std::nullopt, details_of(t)};
    });
    each("new", [&](const ProofTest& t) { return Row{Mark::Passed, name(t) + " passes", "Added with the change", std::nullopt, std::nullopt, details_of(t)}; });
    each("doesnt-prove", [&](const ProofTest& t) { return Row{Mark::NotChecked, name(t) + " passes with or without your change", "So it doesn't show the change works", std::nullopt, std::nullopt, details_of(t)}; });
    each("flaky", [&](const ProofTest& t) { return Row{Mark::NotChecked, name(t) + " is flaky", "It has passed and failed on the same code", std::nullopt, std::nullopt, details_of(t)}; });
    each("already-failing", [&](const ProofTest& t) {
        return Row{Mark::NotChecked, t.id.empty() ? "The project's tests were already failing" : name(t) + " was already failing", "It failed before your change too", std::nullopt, std::nullopt, details_of(t)};
    });
    int still = 0;
    bool compared = false, all_exit = true;
    std::vector<std::string> wheres;
    for (const ProofSuite& suite : proof.suites) {
        still += suite.still_passing;
        compared = compared || suite.compared_before;
        all_exit = all_exit && suite.reader == "exit";
        wheres.push_back(where(suite));
    }
    if (still > 0) {
        const bool others = std::any_of(rows.begin(), rows.end(), [](const Row& row) { return row.mark == Mark::Passed; });
        std::string what = still == 1 && proof.tests.empty() && all_exit ? "The project's tests pass"
                                                                         : std::to_string(still) + " " + (others ? "other " : "") + (still == 1 ? "test still passes" : "tests still pass");
        if (proof.only_tests_changed) what = std::to_string(still) + " " + (still == 1 ? "test passes" : "tests pass");
        rows.push_back(Row{Mark::Passed, what, proof.only_tests_changed ? "Only tests changed, so there's nothing to compare" : compared ? "Ran before and after your change" : "Ran after your change",
                           std::nullopt, std::nullopt, join(wheres, " · ")});
    }
    for (const ProofSuite& suite : proof.suites) {
        if (!suite.problem.empty()) {
            rows.push_back(Row{Mark::NotChecked, "The tests couldn't run", problem(suite.problem), std::nullopt, std::nullopt, where(suite)});
        } else if (suite.uncompared > 0) {
            const bool built = suite.before_problem.empty();
            rows.push_back(Row{Mark::NotChecked, "The tests don't run on the old code", built ? "Nothing to compare" : "Usually because they use something the change adds", std::nullopt, std::nullopt,
                               where(suite) + (built ? "" : " · " + suite.before_problem)});
        }
    }
    if (!proof.conflicts.empty()) {
        const std::vector<std::string> shown(proof.conflicts.begin(), proof.conflicts.begin() + static_cast<std::ptrdiff_t>(std::min<size_t>(3, proof.conflicts.size())));
        rows.push_back(Row{Mark::NotChecked, "Some files changed while the tests ran", "They were left as they were: " + join(shown, ", "), std::nullopt, std::nullopt, ""});
    }
    return Group{names.size() == 1 ? "Tests · " + names[0] : "Tests", rows};
}

Card build(const DerivedReceipt* receipt_given, const std::vector<std::string>& units, const TestProofResult* proof, const std::string& state, const std::string& detail, bool running, const std::string& judge) {
    static const DerivedReceipt none;
    const DerivedReceipt& receipt = receipt_given ? *receipt_given : none;
    // Each row with the request part it belongs to, so rows are grouped in the order the request states them.
    struct Entry { size_t unit; Row row; bool ran; };
    std::vector<Entry> entries;
    const auto unit_of = [&](const std::string& text) {
        for (size_t i = 0; i < units.size(); i++) if (same(units[i], text)) return i + 1;
        return units.size() + 1;
    };
    std::string page;
    for (const DerivedResult& result : receipt.results) {
        entries.push_back({result.check.unit > 0 ? static_cast<size_t>(result.check.unit) : units.size() + 1, row_for(result, running, judge), result.state != "notRun"});
        if (page.empty() && result.state == "passed" && starts_with(result.check.kind, "browser_")) page = file_of(result.check);
    }
    for (const std::string& unit : receipt.looked) {
        Row row{Mark::Looked, sentence(unit), model_name(judge) + " looked at the page", std::nullopt, std::nullopt, "Looked at " + (page.empty() ? std::string("the page") : page) + " at desktop width"};
        entries.push_back({unit_of(unit), row, true});
    }
    for (const std::string& unit : receipt.unverified) {
        entries.push_back({unit_of(unit), Row{Mark::NotChecked, sentence(unit), "No automatic check for this", std::nullopt, std::nullopt, ""}, false});
    }
    std::stable_sort(entries.begin(), entries.end(), [](const Entry& a, const Entry& b) { return a.unit < b.unit; });

    Card card;
    std::set<std::string> seen;
    int ran = 0;
    for (const Entry& entry : entries) {
        if (entry.ran) ran++;
        const std::string label = entry.unit >= 1 && entry.unit <= units.size() ? sentence(units[entry.unit - 1]) : "";
        if (!seen.insert(label + "\n" + std::to_string(static_cast<int>(entry.row.mark)) + "\n" + entry.row.what).second) continue;
        auto group = std::find_if(card.groups.begin(), card.groups.end(), [&](const Group& item) { return item.label == label; });
        if (group == card.groups.end()) {
            card.groups.push_back({label, {}});
            group = card.groups.end() - 1;
        }
        group->rows.push_back(entry.row);
    }
    // A group with one label for the whole request reads as noise: drop the label when there is only one group, and
    // when a group's row already says the same thing.
    if (card.groups.size() == 1) card.groups[0].label.clear();
    for (Group& group : card.groups) {
        if (std::any_of(group.rows.begin(), group.rows.end(), [&](const Row& row) { return same(group.label, row.what); })) group.label.clear();
    }
    // The before-and-after test proof is its own group (docs/design/test-proof.md §5).
    if (proof) {
        Group group = tests(*proof);
        if (!group.rows.empty()) {
            card.groups.push_back(std::move(group));
            ran++;
        }
    }
    for (const Group& group : card.groups) {
        for (const Row& row : group.rows) {
            card.total++;
            if (row.mark == Mark::Passed || row.mark == Mark::Looked) card.passed++;
            if (row.mark == Mark::Failed) card.failed++;
        }
    }
    const auto [tone, words] = headline(card.groups, card.passed, card.failed, card.total, ran, state, detail, running);
    card.tone = tone;
    card.headline = words.first;
    card.subline = words.second;
    return card;
}

std::optional<Card> for_turn(const Turn& turn, const std::string& state, const std::string& detail, bool running, const std::string& judge) {
    if (turn.checks || turn.test_proof) {
        return build(turn.checks ? &*turn.checks : nullptr, derived::units(turn.request), turn.test_proof ? &*turn.test_proof : nullptr, state, detail, running, judge);
    }
    if (turn.planned_checks <= 0) return std::nullopt;
    Card card;
    card.total = turn.planned_checks;
    if (running) {
        card.tone = Tone::Running;
        card.headline = "Checking…";
        card.subline = "0 of " + std::to_string(card.total) + " done";
    } else {
        const std::string why = reason(detail);
        card.tone = Tone::Idle;
        card.headline = "Checks didn't run";
        card.subline = why.empty() ? "The run stopped before checking." : sentence(why) + ".";
    }
    return card;
}

std::string status_line(const std::string& detail) {
    std::smatch match;
    if (!std::regex_search(detail, match, std::regex(R"(^\s*(\d+) feature checks? passed\.\s*\S)"))) return detail;
    const int n = std::stoi(match[1].str());
    const std::string why = reason(detail);
    return std::to_string(n) + (n == 1 ? " check passed" : " checks passed") + (why.empty() ? "" : " · " + why);
}

std::string replaced(const std::string& line) {
    std::smatch match;
    if (std::regex_match(line, match, std::regex(R"(^(.*?) \[[a-z_]+\] · expected: (.*)$)"))) {
        return match[2].str().empty() ? sentence(match[1].str()) : sentence(match[1].str()) + " · “" + match[2].str() + "”";
    }
    return std::regex_replace(line, std::regex(R"( \[[a-z_]+\])"), "");
}

std::string text(const Card& card, bool show_details) {
    std::string out = card.headline + "\n";
    if (!card.subline.empty()) out += "  " + card.subline + "\n";
    for (const Group& group : card.groups) {
        out += "\n";
        if (!group.label.empty()) out += group.label + "\n";
        for (const Row& row : group.rows) {
            const char* mark = row.mark == Mark::Passed ? "✓" : row.mark == Mark::Looked ? "◉" : row.mark == Mark::Failed ? "✗" : row.mark == Mark::Pending ? "…" : "·";
            out += std::string("  ") + mark + " " + row.what + "\n";
            out += "      " + row.how + "\n";
            if (row.expected) out += "      Expected  " + *row.expected + "\n";
            if (row.saw) out += "      Saw       " + *row.saw + "\n";
            if (show_details && !row.details.empty()) out += "      " + row.details + "\n";
        }
    }
    if (!card.replaced.empty()) {
        out += "\nReplaced by a later request (" + std::to_string(card.replaced.size()) + ")\n";
        for (const std::string& line : card.replaced) out += "  " + line + "\n";
    }
    return trim_end(out, "\n \t");
}

}  // namespace mason::check_words
