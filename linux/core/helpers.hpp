// Helpers: a run hands one task to a child agent with the same model and a fresh context (delegate_task). The helper
// may edit only the files it is given and reports back as JSON. What the app's card and the command line say about a
// helper is written here once, so both say the same.
#pragma once
#include "session.hpp"

namespace mason::helpers {

inline constexpr int kStepBudget = 16;
inline constexpr size_t kTaskLimit = 2000, kCheckLimit = 500, kSummaryLimit = 600, kMaxFiles = 12;
/// What the helper's fresh context holds of each listed file, and of all of them together.
inline constexpr size_t kFileLimit = 16000, kFilesLimit = 48000;

struct FileChanged {
    std::string path;
    int added = 0, removed = 0;
};
struct Check {
    std::string what;
    bool passed = false;
};

/// What goes back to the parent run as the tool's result.
struct Report {
    bool done = false;
    std::string summary;  ///< The helper's own words, at most 600 characters.
    std::vector<FileChanged> files_changed;
    std::vector<Check> checks;
    int caught = 0, steps = 0;
    std::string stopped_because;  ///< "step limit", "loop", "stuck", "time limit", "stopped", "failed", … or empty when done.
    json to_json() const;
};

/// One step of the helper, as its card lists it.
struct Row {
    std::string tool, subject, state;
    int added = 0, removed = 0;
};

/// The helper's card, kept on the parent's delegate_task activity and updated while the helper works.
struct Card {
    std::string task, model;
    int context_k = 0;  ///< The fresh context it started with, in thousands of tokens (about four characters each).
    std::vector<std::string> files;
    int step = 0;
    bool running = true;
    std::vector<Row> rows;
    std::vector<Caught> caught;
    std::vector<Check> checks;
    std::optional<Report> report;
    std::string to_text() const;
    static std::optional<Card> from_text(const std::string& text);
};

/// The task's first line, clipped for a title.
std::string first_line(const std::string& task, size_t limit = 80);
/// "Helper · <task first line>"
std::string title(const Card& card);
/// "<model> · fresh context <N>K · may edit <files> · same permissions as this run"
std::string subtitle(const Card& card);
/// The command line's live line: "↳ helper · <task> · <files> only · running step N"
std::string live_line(const Card& card);
/// "Report sent back to the main run: <summary>"
std::string closing(const Card& card);
/// What a helper is told when it writes outside its files: "Not written: this helper may only change a.js, b.css."
std::string not_written(const std::vector<std::string>& files);
/// A path as the scope compares it: forward slashes, no "./" and no leading slash.
std::string normalize(const std::string& path);
bool in_scope(const std::vector<std::string>& files, const std::string& path);
/// How a run ending reads in a report: model_loop → "loop", step_limit → "step limit", …
std::string stopped_because(const std::string& ending_code);
/// The report of a finished helper session (its only request).
Report report_of(const Session& helper);
/// The tools that count as a check of the helper's work: commands, workflows and page checks.
bool is_check(const std::string& tool);
/// What the helper is told before its task: who it is, what it may change, and the files as they are now.
std::string system_prompt(const std::vector<std::string>& files, const std::string& contents);

}  // namespace mason::helpers
