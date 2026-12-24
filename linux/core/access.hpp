// What Mason can touch and what it can use, as the request box's Access and Tools chips, /access and /tools show it.
// The words here are the ones every platform uses. Nothing new is stored: Changes is the session's permission,
// Internet is the session's network choice (as /network), and the tool switches are the project policy, the skill
// switches and the MCP registrations Settings already uses.
#pragma once
#include "session.hpp"

#include <array>
#include <optional>

namespace mason::access_tools {

/// One choice in the access menu: its name, the line under it, the chip's short label and the command word.
struct Choice {
    const char* name;
    const char* detail;
    const char* short_label;
    const char* word;
};

/// What Mason may do (docs/design/access.md): one level, shown as the access chip in the request box. Nothing new is
/// stored: Plan is the session's ask-only switch (its permission is left as it was); the others turn ask-only off and
/// set the permission. A session that is not ask-only but has the read-only permission shows as Plan.
enum class Level { Plan, Ask, Edits, Auto, Full };
inline constexpr int kLevels = 5;

/// Plan, Ask before changes, Edit files, Auto, Full access: in the order of `Level`.
const std::array<Choice, kLevels>& levels();
/// Off, Web asks, All ask.
const std::array<Choice, 3>& internet();

/// The session's level.
Level level_of(const Session& session);
/// Sets the session's level as the table in docs/design/access.md says. The caller saves the session.
void apply(Session& session, Level level);
/// The level after `level`, wrapping round after Full access: what Shift+Tab moves to.
Level next(Level level);
/// The level a word names: plan, ask, edits, auto or full, and look (the old word) for plan. Case-insensitive.
std::optional<Level> level_from(const std::string& word);
const Choice& choice(Level level);
/// "Review changes when done" (keep::kReviewLabel): on is the changes mode review, off is keep.
bool review_when_done(const Session& session, const fs::path& home);
void set_review_when_done(Session& session, bool on);
/// A new session: Ask before changes, with "Review changes when done" as Settings says (on unless Settings says keep).
void start(Session& session, const fs::path& home);
/// A new session that takes the place of another one in the terminal: as start(), at the access level of the one before.
/// Full access belongs to the session it was given and doesn't go on.
void start_after(const Session& before, Session& session, const fs::path& home);

/// The line every request's system prompt carries in place of any mode or permission words ("What the model is told"
/// in docs/design/access.md): "Access level: Ask before changes. You OK each edit and each command. The user sets it…".
std::string prompt_line(const Session& session);

/// The tool refusals the model sees, in the level's words (docs/design/access.md).
inline constexpr const char* kPlanWrites =
    "Plan doesn't change files. If the request needs changes, call request_access with the reason.";
inline constexpr const char* kPlanCommands = "Plan doesn't run commands. If the request needs changes, call request_access with the reason.";
inline constexpr const char* kPlanLanguageServers = "Plan doesn't start language servers. Use find_symbol with a name for text matches.";
inline constexpr const char* kPlanPreviews = "Plan doesn't open browser previews. Use the Website button to open a local page manually.";
inline constexpr const char* kNeedsAuto = "This tool needs the Auto access level. If it is needed, ask the user to pick Auto from the access chip.";
/// Follows what needs it, as "Handing work to a helper needs an access level…".
inline constexpr const char* kNeedsChanges = " needs an access level that can change files: Ask before changes, Edit files or Auto.";

/// The internet line while Full access is on (docs/design/access.md): every site is allowed without asking.
inline constexpr const char* kFullInternet = "Allowed by Full access";
/// The step notes for a step nobody was asked about (docs/design/access.md).
inline constexpr const char* kAllowedByFull = "Allowed by Full access";
inline constexpr const char* kAllowedForSession = "Allowed for this session";

/// Full access asks once per computer (docs/design/access.md): whether `full-access-confirmed` is in the settings
/// folder, and saving it when the user confirms the warning.
bool full_access_confirmed(const fs::path& home);
void confirm_full_access(const fs::path& home);
/// The warning's words, shared by the app's dialog and the CLI.
inline constexpr const char* kFullTitle = "Give Mason full access?";
inline constexpr const char* kFullBody = "For the rest of this session Mason will run any command and open any site without asking. Commands run as you, with your files and internet.";
const std::array<const char*, 3>& full_bullets();
inline constexpr const char* kFullConfirm = "Turn on full access";

/// "Allow all commands this session" (docs/design/access.md, board B): kept in memory only, per session id, so nothing
/// is written, closing the app or the CLI clears it, and a background run (its own session) does not inherit it.
void set_commands_allowed(const std::string& session_id, bool on);
bool commands_allowed(const std::string& session_id);
inline constexpr const char* kAllowAllCommands = "Allow all commands this session";
inline constexpr const char* kCommandsAllowedPill = "Commands allowed";
inline constexpr const char* kAskCommandsAgain = "Ask before commands again";

/// The session's level as an index into `levels()`.
int changes_index(const Session& session);
/// The session's effective Internet choice, an index into `internet()`: its own choice, or else the computer's setting.
int internet_index(const Session& session, const fs::path& home);
/// What `Session::network` holds for an Internet choice: "off", "web" or "ask".
std::string network_value(int index);
/// The level and the Internet choice: "Ask before changes · Internet asks", as /access starts.
std::string label(const Session& session, const fs::path& home);
/// The shell commands run in, and the line after it in Advanced.
std::string shell_path();
std::string shell_name();
std::string sandbox_note();

/// /access as text: the level and Internet first, then the choices with ● and ○.
std::string text(const Session& session, const fs::path& home);
/// /access, /access plan|ask|edits|auto|full (look means plan), /access ask-commands and /access internet off|web|all.
/// Changes `session`; the caller saves it. The caller asks the one-time Full access warning before passing "full".
std::string command(const std::string& rest, Session& session, const fs::path& home);

/// One row of the Tools popover.
struct ToolRow {
    enum class Kind { BuiltIn, Skill, Connector };
    Kind kind = Kind::BuiltIn;
    std::string id;      ///< The short id /tools on|off takes.
    std::string name;    ///< The display name.
    std::string detail;  ///< The line under the name; for a locked row, why it is off.
    bool on = false;         ///< The stored switch.
    bool locked = false;     ///< Shown off and disabled; the stored switch is unchanged.
    bool always_on = false;  ///< Every tool in it is always on: an Always on pill instead of a switch.
    std::vector<std::string> tools;  ///< For a built-in row: the catalogue tools it switches.
    /// Whether the row counts as on: switched on and not locked.
    bool effective() const { return always_on || (on && !locked); }
};

/// The groups' titles in order: Built in, Skills, Connectors · MCP.
const std::array<const char*, 3>& sections();
/// Every row for the session's project, in section order.
std::vector<ToolRow> tool_rows(const Session& session, const fs::path& home);
/// Why a section's list can't be read: the project's policy, which has the switches of tools and skills, or the list of
/// MCP servers. Empty when it can (docs/design/review-fixes.md §26).
std::string unreadable(ToolRow::Kind section, const Session& session, const fs::path& home);
/// The Tools chip's count: the rows that are effectively on.
int tools_on(const std::vector<ToolRow>& rows);
/// Switches a row with the functions Settings uses: the project policy, the skill switch or the MCP registration.
void set_row(const ToolRow& row, bool on, const std::string& workspace, const fs::path& home);
/// The row a name matches, by short id or display name, case-insensitive.
const ToolRow* find_row(const std::vector<ToolRow>& rows, const std::string& name);

/// What /tools says, and for /tools add KIND what to add ("skill", "connector", "extension" or "language") with the
/// rest of the line, which the caller hands to its own flow.
struct ToolsSaid {
    std::string text;
    std::string add;
    std::string add_rest;
};
/// /tools, /tools on|off NAME, /tools add [KIND …].
ToolsSaid tools_command(const std::string& rest, const Session& session, const fs::path& home);
/// /tools as text: groups in caps, ● or ○, the short id, the name and the detail.
/// A section that has no rows says `connectors_problem`, or that there is nothing yet.
std::string tools_text(const std::vector<ToolRow>& rows, const std::string& connectors_problem = "");
/// The line a status bar or prompt shows: "Auto · Internet asks · Tools 12", with "Commands allowed" while the session allow is on.
std::string status(const Session& session, const fs::path& home);

}  // namespace mason::access_tools
