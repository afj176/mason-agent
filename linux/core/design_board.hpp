// The aligned canvas (docs/design/design-canvas.md, part 1): which frames belong together, the places a run has promised,
// the request that draws what is missing, and where each card goes in By size and By page. Pure rules: the app's canvas
// and the mason CLI's /design both read them, and shared/tests/design-board.json holds the cases of every platform.
#pragma once
#include "design.hpp"

namespace mason::design {

inline constexpr const char* kDesktop = "Desktop";
inline constexpr const char* kTablet = "Tablet";
inline constexpr const char* kPhone = "Phone";
inline constexpr const char* kGraphics = "Graphics";

/// One card on the canvas (§1): its group, the page it is when the group is a size, its title, and whether it is only a
/// reserved place (§4).
struct Card {
    std::string path;
    int width = 0, height = 0;
    std::string group;
    int rank = 0;            ///< Desktop, Tablet, Phone, decks, declared and own-size groups, Graphics
    std::string page, size;  ///< empty for what is not a page
    std::string title;
    bool waiting = false;
    /// What a count of this group's cards is counted in: page, slide or piece.
    std::string unit() const { return !size.empty() ? "page" : rank == 3 ? "slide" : "piece"; }
};

/// §1: a frame's group. The first rule that fits decides.
Card card(const Frame& frame, const std::string& folder);
/// Every card in canvas order: groups by rank, then the start page first and the rest by page, or by path. `places` are
/// §4's promised frames.
std::vector<Card> cards(const std::vector<Frame>& frames, const std::string& folder, const std::string& start, const std::vector<Card>& places = {});
/// §4: while a run draws, a place for each frame that finished frames link to and that does not exist yet, at the size of
/// the page that links to it. `links` are the project's links (design::links); nothing when no run draws.
std::vector<Card> places(const Snapshot& snapshot, const std::vector<Link>& links, const std::map<std::string, std::string>& drawing, bool running);
/// §4: a frame being drawn that is not on disk yet. Until its text says its size it keeps the place it had, so nothing jumps.
Frame placed_frame(const std::string& path, const std::string& partial, const Snapshot& snapshot, const std::vector<Link>& links);
/// §5: the pages not drawn at a size other pages have, in canvas order. Empty with fewer than two sizes.
std::vector<Card> missing(const std::vector<Card>& cards, const std::string& size);
/// §5: the request that draws pages at a size they do not have, named the way the project names that size.
std::string draw_request(const std::vector<Card>& cards, const std::string& size, const std::vector<Card>& pages);
/// "9 pages", "1 slide", "2 of 9 pages".
std::string count_words(size_t count, const std::string& unit, size_t of = 0);

// ---- §2 and §3 where each card goes --------------------------------------------------------------------------------

struct BoardBox {
    double x = 0, y = 0, width = 0, height = 0;
};
struct BoardHead {
    std::string key, title;
    size_t count = 0;
    std::string unit;
    size_t of = 0;     ///< pages in the project when this size lacks some, else 0
    std::string draw;  ///< the size to draw the others at, or empty
    double x = 0, y = 0;
};
/// By page: a size a page has not been drawn at.
struct BoardSlot {
    std::string page, title, size;
    BoardBox box;
};
struct Board {
    std::vector<BoardBox> boxes;  ///< one for each card, in the cards' order
    std::vector<BoardHead> heads;
    std::vector<BoardSlot> slots;
    double height = 0;
    double zoom = 0;  ///< the card size used, a percentage
};
inline constexpr double kSmallestCards = 60, kLargestCards = 190;
/// The same rules as board() in windows/src/Mason.Code.Core/CodeDesignCanvas.cs. `zoom` is a percentage, or 0 for
/// automatic: the largest cards that show every group without scrolling.
Board board(const std::vector<Card>& cards, bool by_page, double width, double height, double zoom = 0);

// ---- words -------------------------------------------------------------------------------------------------------

inline constexpr const char* kBySize = "By size";
inline constexpr const char* kByPage = "By page";
inline constexpr const char* kFlow = "Flow";
inline constexpr const char* kCardSize = "Card size";
inline constexpr const char* kBoardHint = "Point at a page to scroll it · Click to open it · F to fit";

}  // namespace mason::design
