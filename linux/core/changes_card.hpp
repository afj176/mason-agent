// The card that ends a run that changed files (docs/design/thread-first.md §2 and §4, docs/design/asks.md §3): a
// headline that says where the changes stand, the files figure, and Review / Keep / Undo. A run that changed nothing
// gets no card: its reply ends the turn. The app's card and the CLI's lines both read from here, and the wording
// matches the Windows and macOS apps.
#pragma once
#include <optional>
#include <string>
#include <vector>

#include "session.hpp"

namespace mason::changes_card {

enum class Outcome { Kept, Ready, Undone };

/// What the run left: its files and the user's decisions about them.
struct RunFacts {
    int files = 0, added = 0, removed = 0;
    int undecided = 0, kept = 0, undone = 0;
    std::string mode = "review";  ///< "ask", "review" or "keep" (keep::key)
    bool ask_only = false;        ///< A Plan request: it reads and answers, so it gets no card.
    std::string page = "";        ///< A page the run changed (an HTML file), for Open preview; empty when none.
};

struct Card {
    Outcome outcome = Outcome::Ready;
    std::string pose;       ///< ready-to-review or restored
    std::string headline;   ///< "Ready to review", "Kept 2 files", "Run undone"
    std::string count;      ///< Only an undone run's "Its files were put back"; otherwise empty
    std::string files;      ///< "6 files changed +620 −0", or empty
    std::string page;       ///< The page Open preview shows, when the card offers it
    /// The footer's actions in order; the first is the primary one when `primary` is set.
    std::vector<std::string> actions;
    bool primary = false;
};

/// The page a run has for Open preview: the changed page given, else the page it checked or showed; empty when none.
std::string preview_page(const std::vector<Activity>& activities, const std::string& changed_page);
/// The card for a finished run, or nothing when it gets none (no files changed, or a Plan request).
std::optional<Card> build(const Turn& turn, const std::vector<Activity>& activities, const RunFacts& facts);
/// The card as text for the CLI: the headline and the files figure.
std::string text(const Card& card);
/// "6 files changed +620 −0".
std::string files_figure(int files, int added, int removed);

}  // namespace mason::changes_card
