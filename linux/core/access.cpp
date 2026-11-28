#include "access.hpp"

#include "catalogue.hpp"
#include "mcp.hpp"
#include "network.hpp"
#include "policy.hpp"
#include "shell.hpp"
#include "tools.hpp"

#include <algorithm>

namespace mason::access_tools {

const std::array<Choice, 4>& changes() {
    static const std::array<Choice, 4> list = {{
        {"Look only", "Reads and answers. No edits, no commands.", "Look only", "look"},
        {"Ask before each change", "Shows every edit and command for your OK.", "Ask first", "ask"},
        {"Edit files, ask for commands", "Changes files in this project; asks before running anything.", "Edits", "edits"},
        {"Auto", "Edits and runs commands in a sandbox limited to this project.", "Auto", "auto"},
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

int changes_index(const Session& session) { return session.ask_only ? 0 : std::clamp(static_cast<int>(session.permission), 0, 3); }

Permission permission_at(int index) {
    const Permission order[] = {Permission::ReadOnly, Permission::ReviewEdits, Permission::WorkspaceEdits, Permission::Auto};
    return order[std::clamp(index, 0, 3)];
}

int internet_index(const Session& session, const fs::path& home) {
    const std::string mode = !session.network.empty() ? session.network : home.empty() ? "" : network_settings::mode(home);
    return mode == "off" ? 0 : mode == "ask" ? 2 : 1;
}

// "Web asks" is stored as the session's own choice, so it holds even when this computer's setting is Off or Ask (as on Windows and macOS).
std::string network_value(int index) { return index == 0 ? "off" : index == 2 ? "ask" : "default"; }

std::string label(const Session& session, const fs::path& home) {
    return std::string(changes()[changes_index(session)].short_label) + " · " + internet()[internet_index(session, home)].short_label;
}

std::string shell_path() { return shell::path(); }

std::string shell_name() { return fs::path(shell::path()).filename().string(); }

std::string sandbox_note() {
    return shell::sandbox_available() ? "Auto runs commands in a sandbox limited to this project." : "The sandbox is unavailable here, so Auto refuses commands.";
}

std::string text(const Session& session, const fs::path& home) {
    const int change = changes_index(session), net = internet_index(session, home);
    std::string changes_line = "  Changes   ";
    for (int i = 0; i < 4; i++) changes_line += std::string(i ? "   " : "") + (i == change ? "● " : "○ ") + changes()[i].word;
    // The internet words line up under the changes words where they can.
    const char* words[] = {"off ", "web asks", "all ask"};
    std::string internet_line = "  Internet  ";
    for (int i = 0; i < 3; i++) internet_line += std::string(i ? "   " : "") + (i == net ? "● " : "○ ") + words[i];
    while (!internet_line.empty() && internet_line.back() == ' ') internet_line.pop_back();
    return "What Mason can touch · this session\n" + changes_line + "\n" + internet_line + "\n  Shell     " + shell_path() + "\n/access auto · /access internet off";
}

std::string command(const std::string& rest, Session& session, const fs::path& home) {
    const std::vector<std::string> words = split(to_lower(trim(rest)), ' ', false);
    if (words.empty()) return text(session, home);
    const char* usage = "Use /access look, ask, edits or auto, or /access internet off, web or all.";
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
    for (int i = 0; i < 4; i++) {
        if (words[0] != changes()[i].word) continue;
        session.permission = permission_at(i);
        session.ask_only = i == 0;
        std::string said = std::string("Changes: ") + changes()[i].name + ". " + changes()[i].detail;
        if (i == 3 && !shell::sandbox_available()) said += " The sandbox is unavailable here, so Auto refuses commands.";
        return said;
    }
    throw Error(usage);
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
        {"desktop", "Desktop windows", "Read and, with your OK, operate another app"},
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
    const std::vector<std::string> off = workspace.empty() || home.empty() ? std::vector<std::string>{} : policies::disabled_tools(home, workspace);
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
            row.detail = change == 0 ? "Off in Look only" : change == 3 ? "Runs in the sandbox" : "Asks before each run";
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
            for (const Skill& skill : skills::all(Workspace(workspace), home)) {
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
                row.detail = server.is_program() ? "Local program" : "HTTP on this computer";
                if (!server.tools.empty()) row.detail += " · " + std::to_string(server.tools.size()) + (server.tools.size() == 1 ? " tool" : " tools");
                row.on = server.enabled;
                rows.push_back(row);
            }
        } catch (const std::exception&) {
            // A list that cannot be read shows no connectors; Settings says why.
        }
    }
    return rows;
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
            std::vector<McpServer> all = mcp::all(home);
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

std::string tools_text(const std::vector<ToolRow>& rows) {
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
        if (!any) text += "\n  None yet";
    }
    return text + "\n/tools on NAME · /tools off NAME · /tools add";
}

ToolsSaid tools_command(const std::string& rest, const Session& session, const fs::path& home) {
    const std::vector<std::string> words = split(trim(rest), ' ', false);
    const std::string verb = words.empty() ? "" : to_lower(words[0]);
    ToolsSaid said;
    if (verb.empty() || verb == "list") {
        said.text = tools_text(tool_rows(session, home));
        return said;
    }
    if (verb == "on" || verb == "off") {
        if (words.size() < 2) throw Error("Use /tools " + verb + " NAME. /tools lists the names.");
        const std::string name = join(std::vector<std::string>(words.begin() + 1, words.end()), " ");
        const std::vector<ToolRow> rows = tool_rows(session, home);
        const bool on = verb == "on";
        if (const ToolRow* row = find_row(rows, name)) {
            if (row->always_on) throw Error(row->name + " is always on: Mason cannot work without it.");
            set_row(*row, on, session.workspace, home);
            said.text = row->name + " is " + verb + " in this project.";
            if (on && row->locked) said.text += " " + row->detail + ".";
            return said;
        }
        // A single built-in tool by its own name still works, as before.
        if (const CatalogueTool* tool = tool_catalogue::find(to_lower(name))) {
            if (tool->always_on) throw Error(tool->name + " is always on: Mason cannot work without it.");
            if (session.workspace.empty()) throw Error("Open a project first: tools are switched for each project.");
            policies::set_tool(tool->name, on, session.workspace, home);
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
    return label(session, home) + " · Tools " + std::to_string(tools_on(tool_rows(session, home)));
}

}  // namespace mason::access_tools
