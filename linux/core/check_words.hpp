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

/// ToTry: a requirement with no automatic check, for the user to try. It never counts as failed or as checked.
enum class Mark { Passed, Looked, Failed, NotChecked, Pending, ToTry };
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

// ---- the result card (docs/design/thread-first.md §2 and §4, docs/design/asks.md §3) ----
// Only when Mason has something for you to look at: a run that changed files. The headline comes only from the checks,
// never from the model saying it is done. Only checks that ran are shown; a requirement with no automatic check is not
// a row and never counts as failed.

enum class Outcome { Kept, Ready, Failed, Undone };

/// One row: a status mark, the sentence, and how it was checked in a word or two ("browser", "12 clicks tried").
struct ResultRow {
    Mark mark = Mark::Passed;
    std::string what, how;
    std::optional<std::string> expected, saw;
    std::string details;
};

/// What the run left, for the state and the files figure: its files and the user's decisions about them.
struct RunFacts {
    int files = 0, added = 0, removed = 0;
    int undecided = 0, kept = 0, undone = 0;
    std::string mode = "review";  ///< "ask", "review" or "keep" (keep::key)
    bool ask_only = false;        ///< A Plan request: it reads and answers, so it gets no card.
    std::string page = "";        ///< A page the run changed (an HTML file), for Open preview; empty when none.
};

struct Result {
    Outcome outcome = Outcome::Ready;
    std::string pose;       ///< ready-to-review, needs-attention or restored
    std::string headline;   ///< "Ready to review", "Kept 2 files", "1 check failed", "Run undone"
    std::string count;      ///< Only an undone run's "Its files were put back"; otherwise empty
    std::string files;      ///< "6 files changed +620 −0", or empty
    std::string page;       ///< The page Open preview shows, when the card offers it
    int checked = 0, failed = 0;
    std::vector<ResultRow> rows;
    /// The footer's actions in order; the first is the primary one when `primary` is set.
    std::vector<std::string> actions;
    bool primary = false;
};

/// Mason's own page checks during the turn: one row per page from check_page, newest result wins.
std::vector<ResultRow> page_rows(const std::vector<Activity>& activities);
/// Every check of a run that ran: the request's checks, the page checks, tests and the verify workflow, failures first.
std::vector<ResultRow> rows_for(const Turn& turn, const std::vector<Activity>& activities);
/// The page a run has for Open preview: the changed page given, else the page it checked or showed; empty when none.
std::string preview_page(const std::vector<Activity>& activities, const std::string& changed_page);
/// The card for a finished run, or nothing when it gets none (no files changed, or a Plan request).
std::optional<Result> result(const Turn& turn, const std::vector<Activity>& activities, const RunFacts& facts);
/// The footer's "Mason ran" chips: the sentence of each check that passed.
std::vector<std::string> ran(const Result& result);
/// The card as text for the CLI: the headline and files, each failed check with Expected / Saw, then what passed.
std::string result_text(const Result& result);
/// "6 files changed +620 −0".
std::string files_figure(int files, int added, int removed);

}  // namespace mason::check_words
