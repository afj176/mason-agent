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
enum class Level { Plan, Ask, Edits, Auto };

/// Plan, Ask before changes, Edit files, Auto: in the order of `Level`.
const std::array<Choice, 4>& levels();
/// Off, Web asks, All ask.
const std::array<Choice, 3>& internet();

/// The session's level.
Level level_of(const Session& session);
/// Sets the session's level as the table in docs/design/access.md says. The caller saves the session.
void apply(Session& session, Level level);
/// The level after `level`, wrapping round after Auto: what Shift+Tab moves to.
Level next(Level level);
/// The level a word names: plan, ask, edits or auto, and look (the old word) for plan. Case-insensitive.
std::optional<Level> level_from(const std::string& word);
const Choice& choice(Level level);
/// "Review changes when done" (keep::kReviewLabel): on is the changes mode review, off is keep.
bool review_when_done(const Session& session, const fs::path& home);
void set_review_when_done(Session& session, bool on);
/// A new session: Ask before changes, with "Review changes when done" as Settings says (on unless Settings says keep).
void start(Session& session, const fs::path& home);

/// The line every request's system prompt carries in place of any mode or permission words ("What the model is told"
/// in docs/design/access.md): "Access level: Ask before changes. You OK each edit and each command. The user sets it…".
std::string prompt_line(const Session& session);

/// The tool refusals the model sees, in the level's words (docs/design/access.md).
inline constexpr const char* kPlanWrites =
    "Plan doesn't change files. If the request needs changes, ask the user to pick Ask before changes, Edit files or Auto from the access chip under the message box.";
inline constexpr const char* kPlanCommands =
    "Plan doesn't run commands. If the request needs them, ask the user to pick Ask before changes, Edit files or Auto from the access chip under the message box.";
inline constexpr const char* kPlanLanguageServers = "Plan doesn't start language servers. Use navigate_code for text matches.";
inline constexpr const char* kPlanPreviews = "Plan doesn't open browser previews. Use the Website button to open a local page manually.";
inline constexpr const char* kNeedsAuto = "This tool needs the Auto access level. If it is needed, ask the user to pick Auto from the access chip.";
/// Follows what needs it, as "Handing work to a helper needs an access level…".
inline constexpr const char* kNeedsChanges = " needs an access level that can change files: Ask before changes, Edit files or Auto.";

/// The session's level as an index into `levels()`.
int changes_index(const Session& session);
/// The session's effective Internet choice, an index into `internet()`: its own choice, or else the computer's setting.
int internet_index(const Session& session, const fs::path& home);
/// What `Session::network` holds for an Internet choice: "off", "" (the default) or "ask".
std::string network_value(int index);
/// The level and the Internet choice: "Ask before changes · Internet asks", as /access starts.
std::string label(const Session& session, const fs::path& home);
/// The shell commands run in, and the line after it in Advanced.
std::string shell_path();
std::string shell_name();
std::string sandbox_note();

/// /access as text: the level and Internet first, then the choices with ● and ○.
std::string text(const Session& session, const fs::path& home);
/// /access, /access plan|ask|edits|auto (look means plan) and /access internet off|web|all. Changes `session`; the caller saves it.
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
std::string tools_text(const std::vector<ToolRow>& rows);
/// The line a status bar or prompt shows: "Auto · Internet asks · Tools 12".
std::string status(const Session& session, const fs::path& home);

}  // namespace mason::access_tools
