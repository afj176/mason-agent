// Look and Match on the design canvas (docs/design/design-canvas.md §6 and §7): what a design system lets the user change
// at once, the values a change gives its tokens, and where the pages of one size disagree. Pure rules; the app's Design tab
// reads them, and shared/tests/design-look.json holds the cases of every platform.
#pragma once
#include "design_board.hpp"

namespace mason::design {

// ---- §6 Look -------------------------------------------------------------------------------------------------------

/// One colour family of the design system: a base colour and the colours named after it.
struct Colours {
    std::string base, label;
    std::vector<std::string> names;
};

/// What the Look bar has changed so far.
struct LookState {
    std::map<std::string, std::string> colours;  ///< a family's base → #rrggbb
    double spacing = 1, titles = 1;
    std::optional<double> corners;               ///< the largest corner in px; nothing leaves them
    bool changed() const { return !colours.empty() || spacing != 1 || titles != 1 || corners; }
};

using Values = std::vector<std::pair<std::string, std::string>>;

/// The design system's tokens by what the pages use them for.
class Look {
public:
    /// `css` is tokens.css; `pages` the text of every frame.
    static Look read(const std::string& css, const std::vector<std::string>& pages);

    std::vector<Colours> colours;
    /// Token names in file order. Empty: no page uses such a token, and the slider is not offered.
    std::vector<std::string> spaces, corners, sizes;
    bool own_corners = false;  ///< no page takes its corners from a token, and at least one sets its own
    double corner = 0;         ///< the largest corner in px that is not a pill: where the Corners slider starts
    std::vector<std::pair<std::string, double>> font_sizes;  ///< tokens used as a font size, in px: what Match may name

    bool any() const { return !colours.empty() || !spaces.empty() || !corners.empty() || !sizes.empty(); }
    /// The colour a well shows: the one chosen, or the token's own.
    std::string shown(const Colours& family, const LookState& state) const;
    /// A new hue for each family, which keeps its lightness and strength. The caller picks angle (0–360) and set (0–3).
    LookState shuffled(LookState state, double angle, int set) const;
    /// Each token whose value the look changes, in file order.
    Values changes(const LookState& state) const;

private:
    Values values_;
    const std::string& value(const std::string& name) const;
};

/// The look of the design system in use, or nothing without a tokens file.
std::optional<Look> look_of(const Snapshot& snapshot, const std::string& project, const std::map<std::string, std::string>& drawing);
/// Keep: writes every value into the tokens file as one user change (recorded, noted for the model). Returns how many it
/// wrote. A value that could leave its declaration is refused.
int keep_look(const Workspace& workspace, Session& session, const std::string& file, const Values& values);

// ---- §7 Match ------------------------------------------------------------------------------------------------------

/// What a page's shared parts measure at its own size: the title in px, the bar at its top, its footer and the main button
/// on its first screen. Nothing: the page has no such part.
struct Parts {
    std::optional<double> title, header, footer, button;
    int header_links = 0, footer_links = 0;
};
/// What the frame's script reports, or no parts at all when it is not a report.
std::optional<Parts> parts_of(const json& report);

/// One way to settle a finding: a token the other pages can use.
struct MatchUse {
    std::string label, token;
    double px = 0;
    std::vector<std::string> paths;
};
/// A part that most pages of a size agree on, and the pages that differ. A suggestion, never an issue.
struct Finding {
    std::string key, title, detail;
    std::vector<std::string> odd;
    std::vector<MatchUse> uses;
    std::string request;
};
/// The findings, in group order: titles, header, footer, buttons. `tokens` are Look::font_sizes, `linked` the pages that
/// use the system's tokens.
std::vector<Finding> find_matches(const std::vector<Card>& cards, const std::map<std::string, Parts>& parts, const std::vector<std::pair<std::string, double>>& tokens,
                                  const std::set<std::string>& linked);
/// The findings for the project now, without those the user left.
std::vector<Finding> matches_of(const Snapshot& snapshot, const std::string& project, const std::vector<Card>& cards, const std::map<std::string, Parts>& parts, const std::optional<Look>& look);
/// The page with its title at a token: in the page's one own rule for its h1 when there is exactly one, else on the h1.
std::string use_title(const std::string& html, const std::string& token);
/// Use 72 px: every page that differs gets the token, as one user change. Returns "Titles use 72 px on 4 more pages."
std::string use_match(const Workspace& workspace, Session& session, const MatchUse& use);
/// Leave it: the findings the user left. One comes back when the pages or the value in it change.
std::vector<std::string> left_matches(const std::string& project);
void leave_match(const std::string& project, const std::string& key);

// ---- words ---------------------------------------------------------------------------------------------------------

inline constexpr const char* kLook = "Look";
inline constexpr const char* kLookColours = "Colours";
inline constexpr const char* kShuffle = "Shuffle";
inline constexpr const char* kSpacing = "Spacing";
inline constexpr const char* kCorners = "Corners";
inline constexpr const char* kTitles = "Titles";
inline constexpr const char* kHoldForBefore = "Hold for before";
inline constexpr const char* kResetLook = "Reset";
inline constexpr const char* kKeepLook = "Keep";
inline constexpr const char* kOwnCorners = "Set in the pages";
inline constexpr const char* kAllMatch = "✓ All match";
inline constexpr const char* kAskToMatch = "Ask Mason to match";
inline constexpr const char* kLeaveIt = "Leave it";
/// §8: the name of the handle that changes how wide the open page is shown, and what its caption says.
inline constexpr const char* kPageWidth = "Page width";
inline constexpr const char* kFits = "fits";
std::string kept_look(int tokens, const std::string& file);  ///< "Kept the look: 14 values in tokens.css."
std::string to_match(size_t count);                          ///< "2 to match"
std::string matched(double px, size_t pages);                ///< "Titles use 72 px on 4 more pages."
std::string runs_off(int pixels);                            ///< "runs 116 px off the edge"
/// §8: the width a drag gives an open page of `own` width: 320 to 1440, caught at 390, 834 and 1440.
int stretched_width(double width, int own);

}  // namespace mason::design
