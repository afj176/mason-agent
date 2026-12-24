#include "access.hpp"

#include "catalogue.hpp"
#include "keep.hpp"
#include "mcp.hpp"
#include "network.hpp"
#include "policy.hpp"
#include "shell.hpp"
#include "tools.hpp"

#include <algorithm>
#include <mutex>
#include <set>

namespace mason::access_tools {

const std::array<Choice, kLevels>& levels() {
    static const std::array<Choice, kLevels> list = {{
        {"Plan", "Reads and answers. Changes nothing, runs nothing.", "Plan", "plan"},
        {"Ask before changes", "You OK each edit and each command.", "Ask before changes", "ask"},
        {"Edit files", "Edits land; asks before running commands.", "Edit files", "edits"},
        {"Auto", "Edits and runs commands in a sandbox limited to this project.", "Auto", "auto"},
        {"Full access", "Edits, runs any command and opens any site without asking.", "Full access", "full"},
    }};
    return list;
}

const std::array<Choice, 3>& internet() {
    static const std::array<Choice, 3> list = {{
        {"Off", "No internet. Web tools are off and commands stay offline.", "Offline", "off"},
        {"Web asks", "Web search and page reading ask before each new site. Commands stay offline.", "Internet asks", "web"},
        {"All ask", "Web tools and commands both ask before each new site, HTTPS only.", "All ask", "all"},
    }};
    return list;
}

Level level_of(const Session& session) {
    if (session.ask_only) return Level::Plan;
    switch (session.permission) {
        case Permission::ReadOnly: return Level::Plan;
        case Permission::ReviewEdits: return Level::Ask;
        case Permission::WorkspaceEdits: return Level::Edits;
        case Permission::Auto: return Level::Auto;
        case Permission::FullAccess: return Level::Full;
    }
    return Level::Ask;
}

void apply(Session& session, Level level) {
    if (level == Level::Plan) {
        session.ask_only = true;
        // Picking Plan also ends "Allow all commands this session".
        set_commands_allowed(session.id, false);
        return;
    }
    session.ask_only = false;
    session.permission = level == Level::Full ? Permission::FullAccess : level == Level::Auto ? Permission::Auto : level == Level::Edits ? Permission::WorkspaceEdits : Permission::ReviewEdits;
}

Level next(Level level) { return static_cast<Level>((static_cast<int>(level) + 1) % kLevels); }

std::optional<Level> level_from(const std::string& word) {
    const std::string text = to_lower(trim(word));
    if (text == "look") return Level::Plan;
    if (text == "full-access" || text == "full access") return Level::Full;
    for (int i = 0; i < kLevels; i++) {
        if (text == levels()[i].word) return static_cast<Level>(i);
    }
    return std::nullopt;
}

const Choice& choice(Level level) { return levels()[static_cast<int>(level)]; }

bool full_access_confirmed(const fs::path& home) {
    std::error_code failure;
    return !home.empty() && fs::exists(home / "full-access-confirmed", failure);
}

void confirm_full_access(const fs::path& home) {
    std::error_code failure;
    fs::create_directories(home, failure);
    write_file_atomic(home / "full-access-confirmed", now_iso() + "\n");
}

const std::array<const char*, 3>& full_bullets() {
    static const std::array<const char*, 3> list = {"Your \"Always deny\" rules still block what they name.", "Every change can still be undone from the result card.",
                                                    "Pick another level any time to start asking again."};
    return list;
}

namespace {
std::mutex allowed_lock;
std::set<std::string>& allowed_sessions() {
    static std::set<std::string> ids;
    return ids;
}
}  // namespace

void set_commands_allowed(const std::string& session_id, bool on) {
    std::lock_guard<std::mutex> guard(allowed_lock);
    if (on) allowed_sessions().insert(session_id);
    else allowed_sessions().erase(session_id);
}

bool commands_allowed(const std::string& session_id) {
    std::lock_guard<std::mutex> guard(allowed_lock);
    return allowed_sessions().count(session_id) > 0;
}

// The session's own review/keep choice, else the default from Settings; like Windows and macOS it does not depend on
// the access level (an older stored "ask" reads as no choice).
bool review_when_done(const Session& session, const fs::path& home) {
    const std::optional<keep::Mode> chosen = keep::mode_from(session.changes_mode);
    if (chosen && *chosen != keep::Mode::Ask) return *chosen == keep::Mode::Review;
    return keep::defaults(home).mode != keep::Mode::Keep;
}

void set_review_when_done(Session& session, bool on) { session.changes_mode = keep::key(on ? keep::Mode::Review : keep::Mode::Keep); }

void start(Session& session, const fs::path& home) {
    apply(session, Level::Ask);
    set_review_when_done(session, keep::defaults(home).mode != keep::Mode::Keep);
}

void start_after(const Session& before, Session& session, const fs::path& home) {
    start(session, home);
    session.ask_only = before.ask_only;
    if (before.permission != Permission::FullAccess) session.permission = before.permission;
}

std::string prompt_line(const Session& session) {
    const Level now = level_of(session);
    const Choice& level = choice(now);
    // At Plan the model asks for a level with request_access (docs/design/asks.md §2); above it, it names the level.
    const std::string more = now == Level::Plan ? " Plan doesn't change files or run commands. If the request needs changes, call request_access with the reason."
                                                : " If the request needs more access than this level allows, say which level it needs and ask the user to pick it from the access chip.";
    return std::string("Access level: ") + level.name + ". " + level.detail +
           " The user sets it with the access chip under the message box (Plan, Ask before changes, Edit files, Auto, Full access; Shift+Tab switches), or /access in the terminal."
           " You cannot change it." + more;
}

int changes_index(const Session& session) { return static_cast<int>(level_of(session)); }

int internet_index(const Session& session, const fs::path& home) {
    const std::string mode = network_settings::mode(session, home);
    return mode == "off" ? 0 : mode == "ask" ? 2 : 1;
}

// "Web asks" is stored as the session's own choice, so it holds even when this computer's setting is Off or Ask (as on Windows and macOS).
std::string network_value(int index) { return index == 0 ? "off" : index == 2 ? "ask" : "web"; }

std::string label(const Session& session, const fs::path& home) {
    const Level now = level_of(session);
    return std::string(choice(now).short_label) + " · " + (now == Level::Full ? kFullInternet : internet()[internet_index(session, home)].short_label);
}

std::string shell_path() { return shell::path(); }

std::string shell_name() { return fs::path(shell::path()).filename().string(); }

std::string sandbox_note() {
    return shell::sandbox_available() ? "Auto runs commands in a sandbox limited to this project." : "The sandbox is unavailable here, so Auto refuses commands.";
}

std::string text(const Session& session, const fs::path& home) {
    const int change = changes_index(session), net = internet_index(session, home);
    std::string level_line = "  Level     ";
    for (int i = 0; i < kLevels; i++) level_line += std::string(i ? "   " : "") + (i == change ? "● " : "○ ") + levels()[i].word;
    // The internet words line up under the level words where they can.
    const char* words[] = {"off ", "web asks", "all ask"};
    std::string internet_line = "  Internet  ";
    if (level_of(session) == Level::Full) internet_line += kFullInternet;
    else for (int i = 0; i < 3; i++) internet_line += std::string(i ? "   " : "") + (i == net ? "● " : "○ ") + words[i];
    while (!internet_line.empty() && internet_line.back() == ' ') internet_line.pop_back();
    const auto on_off = [](bool on) { return std::string(on ? "on" : "off"); };
    const std::string switches = std::string("  ") + keep::kReviewLabel + ": " + on_off(review_when_done(session, home)) + " · " + keep::kCommitLabel + ": " + on_off(keep::commits(session, home));
    const std::string allowed = commands_allowed(session.id) ? std::string("\n  ") + kCommandsAllowedPill + " for this session · /access ask-commands asks again" : "";
    return label(session, home) + "\n" + levels()[change].detail + "\n" + level_line + "\n" + internet_line + "\n" + switches + allowed + "\n  Shell     " + shell_path() +
           "\n/access plan|ask|edits|auto|full · /access internet off|web|all · /changes review|keep";
}

std::string command(const std::string& rest, Session& session, const fs::path& home) {
    const std::vector<std::string> words = split(to_lower(trim(rest)), ' ', false);
    if (words.empty()) return text(session, home);
    const char* usage = "Use /access plan, ask, edits, auto or full, /access ask-commands, or /access internet off, web or all.";
    if (words.size() == 1 && words[0] == "ask-commands") {
        set_commands_allowed(session.id, false);
        return std::string("Commands ask again in this session. ") + label(session, home);
    }
    if (words[0] == "internet") {
        if (words.size() < 2) throw Error(usage);
        for (int i = 0; i < 3; i++) {
            if (words[1] != internet()[i].word) continue;
            session.network = network_value(i);
            const Choice& now = internet()[internet_index(session, home)];
            return std::string("Internet: ") + now.name + ". " + now.detail;
        }
        throw Error(usage);
    }
    if (words.size() != 1) throw Error(usage);
    const std::optional<Level> level = level_from(words[0]);
    if (!level) throw Error(usage);
    apply(session, *level);
    std::string said = label(session, home) + "\n" + choice(*level).detail;
    if (*level == Level::Auto && !shell::sandbox_available()) said += " The sandbox is unavailable here, so Auto refuses commands.";
    return said;
}

// ---- tools -----------------------------------------------------------------------------------------------------

const std::array<const char*, 3>& sections() {
    static const std::array<const char*, 3> list = {"Built in", "Skills", "Connectors · MCP"};
    return list;
}

namespace {

/// The row a built-in tool belongs to. The catalogue's core group is split in two, so files and commands each have a
/// row; every command-running tool joins Run commands.
std::string row_of(const CatalogueTool& tool) {
    if (tool.name == "run_shell" || tool.name == "run_command" || tool.name == "run_workflow" || tool.group == "jobs") return "commands";
    if (tool.group == "core") return "files";
    return tool.group;
}

struct BuiltIn {
    const char* id;
    const char* name;  ///< Empty for the catalogue group's own title.
    const char* detail;
};

const std::vector<BuiltIn>& built_in() {
    static const std::vector<BuiltIn> list = {
        {"files", "Files and search", "Read, list and search this project"},
        {"commands", "Run commands", ""},
        {"code", "", ""},
        {"docs", "", ""},
        {"workflows", "", ""},
        {"browser", "Browser preview", "Open and check pages of your app"},
        {"computer", "Computer use", "See and use apps you allow"},
        {"mcp", "", ""},
        {"web", "Web search and pages", ""},
    };
    return list;
}

std::string group_title(const std::string& key) {
    for (const auto& [group, title] : tool_catalogue::groups()) {
        if (group == key) return title;
    }
    return key;
}

}  // namespace

std::vector<ToolRow> tool_rows(const Session& session, const fs::path& home) {
    std::vector<ToolRow> rows;
    const std::string workspace = session.workspace;
    std::vector<std::string> off;
    try {
        if (!workspace.empty() && !home.empty()) off = policies::disabled_tools(home, session.listed_under());
    } catch (const std::exception&) {
        // `unreadable` says that nobody knows what is switched off.
    }
    const int change = changes_index(session);
    const int net = internet_index(session, home);
    for (const BuiltIn& spec : built_in()) {
        ToolRow row;
        row.id = spec.id;
        row.name = *spec.name ? spec.name : group_title(spec.id);
        row.detail = spec.detail;
        int switchable = 0, enabled = 0;
        for (const CatalogueTool& tool : tool_catalogue::all()) {
            if (row_of(tool) != row.id) continue;
            row.tools.push_back(tool.name);
            if (tool.always_on) continue;
            switchable++;
            if (std::find(off.begin(), off.end(), tool.name) == off.end()) enabled++;
        }
        if (row.tools.empty()) continue;
        row.always_on = switchable == 0;
        row.on = row.always_on || enabled > 0;
        if (row.id == "commands") {
            row.locked = change == 0;
            row.detail = change == 0 ? "Off in Plan" : change == 3 ? "Runs in the sandbox" : "Asks before each run";
        } else if (row.id == "web") {
            row.locked = net == 0;
            row.detail = net == 0 ? "Off while Internet is off" : "Asks before each new site";
        } else if (row.detail.empty()) {
            row.detail = std::to_string(row.tools.size()) + (row.tools.size() == 1 ? " tool" : " tools");
        }
        if (row.always_on) row.detail = row.detail.empty() ? "Always on" : row.detail;
        rows.push_back(row);
    }
    if (!workspace.empty()) {
        try {
            for (const Skill& skill : skills::all(Workspace(workspace, session.project), home)) {
                if (skill.shadowed()) continue;
                ToolRow row;
                row.kind = ToolRow::Kind::Skill;
                row.id = skill.name;
                row.name = skill.name;
                const bool project = skill.source == "project" || skill.source == ".claude" || skill.source == ".agents";
                row.detail = project ? "Project skill" : "Your skill";
                row.on = skill.enabled;
                rows.push_back(row);
            }
        } catch (const std::exception&) {
            // A project that cannot be read lists no skills.
        }
    }
    if (!home.empty()) {
        try {
            for (const McpServer& server : mcp::all(home)) {
                ToolRow row;
                row.kind = ToolRow::Kind::Connector;
                row.id = server.name;
                row.name = server.name;
                const std::string host = mcp::remote_host(server);
                row.detail = server.is_program() ? "Local program" : host.empty() ? "HTTP on this computer" : "HTTPS on " + host;
                if (!server.tools.empty()) row.detail += " · " + std::to_string(server.tools.size()) + (server.tools.size() == 1 ? " tool" : " tools");
                row.on = server.enabled;
                rows.push_back(row);
            }
        } catch (const std::exception&) {
            // `unreadable` says why there are none.
        }
    }
    return rows;
}

std::string unreadable(ToolRow::Kind section, const Session& session, const fs::path& home) {
    if (home.empty()) return "";
    if (section == ToolRow::Kind::Connector) return mcp::problem(home);
    return session.workspace.empty() ? "" : policies::problem(home, session.listed_under());
}

int tools_on(const std::vector<ToolRow>& rows) {
    return static_cast<int>(std::count_if(rows.begin(), rows.end(), [](const ToolRow& row) { return row.effective(); }));
}

void set_row(const ToolRow& row, bool on, const std::string& workspace, const fs::path& home) {
    switch (row.kind) {
        case ToolRow::Kind::BuiltIn:
            if (workspace.empty()) throw Error("Open a project first: tools are switched for each project.");
            for (const std::string& name : row.tools) {
                const CatalogueTool* tool = tool_catalogue::find(name);
                if (tool && !tool->always_on) policies::set_tool(name, on, workspace, home);
            }
            break;
        case ToolRow::Kind::Skill:
            if (workspace.empty()) throw Error("Open a project first: skills are switched for each project.");
            policies::set_skill(row.id, on, workspace, home);
            break;
        case ToolRow::Kind::Connector: {
            std::vector<McpServer> all = mcp::to_change(home);
            for (McpServer& server : all) {
                if (server.name == row.id) server.enabled = on;
            }
            mcp::save(all, home);
            break;
        }
    }
}

const ToolRow* find_row(const std::vector<ToolRow>& rows, const std::string& name) {
    const std::string wanted = to_lower(trim(name));
    for (const ToolRow& row : rows) {
        if (to_lower(row.id) == wanted) return &row;
    }
    for (const ToolRow& row : rows) {
        if (to_lower(row.name) == wanted) return &row;
    }
    return nullptr;
}

std::string tools_text(const std::vector<ToolRow>& rows, const std::string& connectors_problem) {
    size_t id_width = 0, name_width = 0;
    for (const ToolRow& row : rows) {
        id_width = std::max(id_width, utf8_length(row.id));
        name_width = std::max(name_width, utf8_length(row.name));
    }
    std::string text = "What Mason can use · in this project · " + std::to_string(tools_on(rows)) + " on";
    const ToolRow::Kind kinds[] = {ToolRow::Kind::BuiltIn, ToolRow::Kind::Skill, ToolRow::Kind::Connector};
    for (int section = 0; section < 3; section++) {
        // The group's title in caps.
        std::string title = sections()[section];
        for (char& letter : title) letter = static_cast<char>(std::toupper(static_cast<unsigned char>(letter)));
        text += "\n" + title;
        bool any = false;
        for (const ToolRow& row : rows) {
            if (row.kind != kinds[section]) continue;
            any = true;
            text += std::string("\n  ") + (row.effective() ? "● " : "○ ") + row.id + std::string(id_width + 2 - utf8_length(row.id), ' ') + row.name +
                    std::string(name_width + 2 - utf8_length(row.name), ' ') + (row.always_on && row.detail != "Always on" ? row.detail + " · Always on" : row.detail);
        }
        if (!any) text += "\n  " + (kinds[section] == ToolRow::Kind::Connector && !connectors_problem.empty() ? connectors_problem : "None yet");
    }
    return text + "\n/tools on NAME · /tools off NAME · /tools add";
}

ToolsSaid tools_command(const std::string& rest, const Session& session, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    ToolsSaid said;
    if (verb.empty() || verb == "list") {
        if (const std::string unread = unreadable(ToolRow::Kind::BuiltIn, session, home); !unread.empty()) throw Error(unread);
        said.text = tools_text(tool_rows(session, home), unreadable(ToolRow::Kind::Connector, session, home));
        return said;
    }
    if (verb == "on" || verb == "off") {
        if (words.size() < 2) throw Error("Use /tools " + verb + " NAME. /tools lists the names.");
        const std::string name = join(std::vector<std::string>(words.begin() + 1, words.end()), " ");
        const std::vector<ToolRow> rows = tool_rows(session, home);
        const bool on = verb == "on";
        if (const ToolRow* row = find_row(rows, name)) {
            if (row->always_on) throw Error(row->name + " is always on: Mason cannot work without it.");
            set_row(*row, on, session.listed_under(), home);
            said.text = row->name + " is " + verb + " in this project.";
            if (on && row->locked) said.text += " " + row->detail + ".";
            return said;
        }
        // A single built-in tool by its own name still works, as before.
        if (const CatalogueTool* tool = tool_catalogue::find(to_lower(name))) {
            if (tool->always_on) throw Error(tool->name + " is always on: Mason cannot work without it.");
            if (session.workspace.empty()) throw Error("Open a project first: tools are switched for each project.");
            policies::set_tool(tool->name, on, session.listed_under(), home);
            said.text = tool->name + " is " + verb + " in this project.";
            return said;
        }
        throw Error("No tool named " + name + ". /tools lists them.");
    }
    if (verb == "add") {
        const std::string kind = words.size() > 1 ? to_lower(words[1]) : "";
        if (kind.empty()) {
            said.text = "Add tools\n"
                        "/tools add skill        Instructions for recurring work (as /skills new)\n"
                        "/tools add connector    Tool servers (MCP) on this computer (as /mcp add)\n"
                        "/tools add extension    Bundles of skills and connectors (as /bundle install)\n"
                        "/tools add language     Precise code navigation (as /languages install)";
            return said;
        }
        if (kind != "skill" && kind != "connector" && kind != "extension" && kind != "language") throw Error("Use /tools add skill, connector, extension or language.");
        said.add = kind;
        said.add_rest = join(std::vector<std::string>(words.begin() + 2, words.end()), " ");
        return said;
    }
    said.text = "/tools                  What Mason can use in this project, on or off\n"
                "/tools on NAME          Switch a row on, by its short id or name\n"
                "/tools off NAME         Switch a row off for this project\n"
                "/tools add              Add a skill, connector, extension or language";
    return said;
}

std::string status(const Session& session, const fs::path& home) {
    return label(session, home) + (commands_allowed(session.id) ? std::string(" · ") + kCommandsAllowedPill : std::string()) + " · Tools " + std::to_string(tools_on(tool_rows(session, home)));
}

}  // namespace mason::access_tools
