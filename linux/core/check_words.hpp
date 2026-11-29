// The checks card in plain words (docs/design/run-screen.md): a headline that follows the run's state, and one row per
// check saying what was checked and how, with Expected / Saw for a failure. Check kinds, hashes, requirement IDs and raw
// exception text never reach these strings. The app's card and the CLI's list both read from here, and the wording
// matches Windows' CodeCheckWords.
#pragma once
#include <optional>
#include <string>
#include <vector>

#include "session.hpp"

namespace mason::check_words {

enum class Mark { Passed, Looked, Failed, NotChecked, Pending };
enum class Tone { Good, Look, Bad, Running, Idle };

struct Row {
    Mark mark = Mark::NotChecked;
    std::string what, how;
    std::optional<std::string> expected, saw;
    std::string details;
};

struct Group {
    std::string label;
    std::vector<Row> rows;
};

struct Card {
    Tone tone = Tone::Idle;
    std::string headline, subline;
    int passed = 0, failed = 0, total = 0;
    std::vector<Group> groups;
    std::vector<std::string> replaced;
};

/// The card for one request's checks. `units` are the request's parts (derived::units), which group the rows;
/// `state` and `detail` are the session's, `judge` names the model that looked at the page (a served alias says "The model").
Card build(const DerivedReceipt& receipt, const std::vector<std::string>& units, const std::string& state, const std::string& detail, bool running, const std::string& judge = "");
/// The card for a request's checks and its test proof (docs/design/test-proof.md §5); either may be missing.
Card build(const DerivedReceipt* receipt, const std::vector<std::string>& units, const TestProofResult* proof, const std::string& state, const std::string& detail, bool running, const std::string& judge = "");
/// The Tests group: one row per test that matters, and one row for the rest.
Group tests(const TestProofResult& proof);
/// Why a suite couldn't run, in plain words.
std::string problem(const std::string& problem);
/// The card for a request: its receipt when the checks ran, else the planned checks as still to run (while running) or
/// as not run. Nothing when the request planned no checks.
std::optional<Card> for_turn(const Turn& turn, const std::string& state, const std::string& detail, bool running, const std::string& judge = "");

/// The reason clause of a session detail, shortened, starting lower case.
std::string reason(const std::string& detail);
Row row_for(const DerivedResult& result, bool running, const std::string& judge = "");
/// What was checked, as a sentence.
std::string what(const DerivedCheck& check);
/// What Mason saw, in plain words, from a failure's raw detail.
std::string saw(const DerivedCheck& check, const std::string& detail);
/// A served alias such as "mason-chat-2ab9a710f231", or a server key, is not a name a person knows: "The model".
std::string model_name(const std::string& judge);
/// The status line: "6 feature checks passed. The model could not…" becomes "6 checks passed · the extra review couldn't
/// run on this page"; other details are left as they are.
std::string status_line(const std::string& detail);
/// A replaced check ("Feature [kind] · expected: X") without its kind.
std::string replaced(const std::string& line);
/// The card as text for the CLI: headline, then each group's rows with a mark, the how-line, and Expected / Saw for failures.
std::string text(const Card& card, bool details = false);

}  // namespace mason::check_words
