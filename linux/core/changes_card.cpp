#include "changes_card.hpp"

#include <algorithm>

namespace mason::changes_card {

namespace {
std::string plural(int n, const char* one, const char* many) { return std::to_string(n) + " " + (n == 1 ? one : many); }
}  // namespace

std::string files_figure(int files, int added, int removed) {
    if (files <= 0) return "";
    return plural(files, "file changed", "files changed") + " +" + std::to_string(added) + " −" + std::to_string(removed);
}

std::string preview_page(const std::vector<Activity>& activities, const std::string& changed_page) {
    if (!changed_page.empty()) return changed_page;
    for (const Activity& activity : activities) {
        if (activity.tool != "check_page" && activity.tool != "browse_page" && activity.tool != "open_preview") continue;
        const std::string page = trim(replace_all(activity.subject, "\n", " "));
        if (!page.empty()) return page;
    }
    return "";
}

std::optional<Card> build(const Turn& turn, const std::vector<Activity>& activities, const RunFacts& facts) {
    Card card;
    if (turn.undone) {
        card.outcome = Outcome::Undone;
        card.pose = "restored";
        card.headline = "Run undone";
        card.count = "Its files were put back";
        return card;
    }
    if (facts.ask_only || facts.files == 0) return std::nullopt;
    card.files = files_figure(facts.files, facts.added, facts.removed);
    card.page = preview_page(activities, facts.page);
    card.pose = "ready-to-review";
    const bool decided = facts.undecided == 0 && facts.kept + facts.undone > 0;
    if (facts.mode == "review" && !decided) {
        card.outcome = Outcome::Ready;
        card.headline = "Ready to review";
        card.actions = {"Review changes", "Keep all", "Undo all", "Commit…"};
        card.primary = true;
    } else {
        card.outcome = Outcome::Kept;
        const int kept = facts.mode == "review" ? facts.kept : facts.files - facts.undone;
        card.headline = "Kept " + plural(std::max(kept, 0), "file", "files");
        card.actions = {"See changes", "Undo run"};
    }
    if (!card.page.empty()) card.actions.insert(card.actions.end() - (card.outcome == Outcome::Ready ? 1 : 0), "Open preview");
    return card;
}

std::string text(const Card& card) {
    std::string out = card.headline;
    if (!card.files.empty()) out += "  ·  " + card.files;
    if (!card.count.empty()) out += "\n  " + card.count;
    return out;
}

}  // namespace mason::changes_card
