// Taking over the servers a project's .mcp.json lists (docs/design/review-fixes.md §20): what each one needs comes along,
// also its environment variables; what can't be taken over is named with the reason and stops no other server.
#include "mcp_environment.hpp"

#include <algorithm>

namespace mason::mcp {

namespace {

/// One entry of the file: the server it describes, or why Mason can't take it over; and what the user should know about it.
struct Entry {
    McpServer server;
    std::string reason;
    std::vector<std::string> notes;
};

/// Numbers, true and false are taken as they are written.
std::optional<std::string> text(const json& value) {
    if (value.is_string()) return value.get<std::string>();
    return value.is_number() || value.is_boolean() ? std::optional(value.dump()) : std::nullopt;
}
std::optional<std::string> text(const json& object, const char* name) { return object.contains(name) ? text(object[name]) : std::nullopt; }
Environment values(const json& entry, const char* name) {
    Environment found;
    if (!entry.contains(name) || !entry[name].is_object()) return found;
    for (const auto& item : entry[name].items()) {
        const std::optional<std::string> value = text(item.value());
        if (!value) throw Error("the value of " + item.key() + " is not text");
        found[item.key()] = *value;
    }
    return found;
}

/// The server an entry describes. Throws Error with the reason when Mason can't take it over.
void read(const json& entry, const std::string& project, Entry& found) {
    const std::string& name = found.server.name;
    if (!entry.is_object()) throw Error("it doesn't describe a server");
    const std::optional<std::string> url = text(entry, "url"), command = text(entry, "command"), type = text(entry, "type");
    if (!url && !command) throw Error("it names no program and no address");
    const std::string kind = replace_all(replace_all(to_lower(type.value_or("stdio")), "-", ""), "_", "");
    if (kind != "stdio" && kind != "http" && kind != "streamablehttp") throw Error("Mason doesn't know its connection type, " + *type);
    const std::vector<std::string> used = url ? std::vector<std::string>{"type", "url", "headers"} : std::vector<std::string>{"type", "command", "args", "env"};
    std::vector<std::string> unused;
    for (const auto& item : entry.items()) {
        if (!item.value().is_null() && std::find(used.begin(), used.end(), item.key()) == used.end()) unused.push_back(item.key());
    }
    if (!unused.empty()) found.notes.push_back("Mason doesn't use these settings of " + name + ": " + join(unused, ", ") + ".");
    if (url) {
        found.server.endpoint = *url;
        found.server.headers = values(entry, "headers");
        return;
    }
    found.server.env = values(entry, "env");
    if (entry.contains("args") && entry["args"].is_array()) {
        for (const json& argument : entry["args"]) {
            const std::optional<std::string> word = text(argument);
            if (!word) throw Error("one of its arguments is not text");
            found.server.arguments.push_back(*word);
        }
    }
    std::error_code failure;
    found.server.executable = *command;
    // A bare program name is found on PATH, so the registration holds its full path.
    if (references(*command).empty()) {
        if (command->find('/') != std::string::npos && command->front() != '/' && fs::is_regular_file(fs::path(project) / *command, failure)) {
            throw Error(*command + " is a program of this project, so add the server yourself with the program's full path");
        }
        const std::optional<std::string> program = find_program(*command, project);
        if (!program) throw Error(*command + " was not found on this computer");
        found.server.executable = *program;
    }
    for (const std::string& argument : found.server.arguments) {
        if (argument.empty() || argument.size() > 1000 || argument.front() == '/' || !fs::is_regular_file(fs::path(project) / argument, failure)) continue;
        found.notes.push_back("The argument " + argument + " of " + name + " is a file in this project. Give its full path, or the server won't find it.");
    }
}

/// The entries of a project's .mcp.json, or why the file gives none.
std::vector<Entry> entries(const std::string& project, std::string& problem) {
    const fs::path file = fs::path(project) / ".mcp.json";
    std::error_code failure;
    if (!fs::is_regular_file(file, failure)) { problem = "This project has no .mcp.json."; return {}; }
    if (fs::file_size(file, failure) > 262144) { problem = "This project's .mcp.json is larger than 256 KiB."; return {}; }
    json parsed;
    try {
        const std::string text = read_file(file);
        if (nests_too_deep(text)) throw Error("It nests too deep.");
        parsed = json::parse(text, nullptr, true, true);
    } catch (const std::exception&) {
        problem = "This project's .mcp.json can't be read.";
        return {};
    }
    if (!parsed.is_object() || !parsed.contains("mcpServers") || !parsed["mcpServers"].is_object() || parsed["mcpServers"].empty()) { problem = "This project's .mcp.json lists no servers."; return {}; }
    std::vector<Entry> found;
    for (const auto& item : parsed["mcpServers"].items()) {
        Entry& entry = found.emplace_back();
        entry.server.name = item.key();
        try {
            read(item.value(), project, entry);
        } catch (const Error& error) {
            entry.reason = error.what();
        }
    }
    return found;
}

bool known(const std::vector<McpServer>& registered, const std::string& name) {
    return std::any_of(registered.begin(), registered.end(), [&](const McpServer& item) { return to_lower(item.name) == to_lower(name); });
}

void add_once(std::vector<std::string>& names, const std::string& name) {
    if (std::find(names.begin(), names.end(), name) == names.end()) names.push_back(name);
}
std::string listed(const std::vector<std::string>& names) {
    return names.size() == 1 ? names[0] : join({names.begin(), names.end() - 1}, ", ") + " and " + names.back();
}

}  // namespace

std::vector<McpServer> project_servers(const std::string& project) {
    std::string problem;
    std::vector<McpServer> servers;
    for (Entry& entry : entries(project, problem)) {
        if (entry.reason.empty()) servers.push_back(std::move(entry.server));
    }
    return servers;
}

std::vector<std::string> importable(const std::string& project, const fs::path& home) {
    std::vector<std::string> names;
    std::vector<McpServer> registered;
    try {
        registered = all(home);
    } catch (const std::exception&) {
    }
    for (const McpServer& server : project_servers(project)) {
        if (!known(registered, server.name)) names.push_back(server.name);
    }
    return names;
}

std::string import_project(const std::string& project, const fs::path& home) {
    std::string problem;
    const std::vector<Entry> found = entries(project, problem);
    if (!problem.empty()) return problem;
    std::vector<McpServer> registered = to_change(home);
    std::vector<std::string> added, skipped, notes, kept, asked;
    for (const Entry& entry : found) {
        const McpServer& server = entry.server;
        if (known(registered, server.name)) continue;
        std::string reason = entry.reason;
        if (reason.empty()) {
            try {
                validate(server);
                if (registered.size() >= 16) reason = "Mason keeps at most 16 servers";
            } catch (const Error& error) {
                reason = error.what();
                if (ends_with(reason, ".")) reason.pop_back();
            }
        }
        if (!reason.empty()) { skipped.push_back(server.name + " (" + reason + ")"); continue; }
        registered.push_back(server);
        added.push_back(server.name);
        notes.insert(notes.end(), entry.notes.begin(), entry.notes.end());
        std::vector<std::string> texts = server.arguments;
        texts.insert(texts.end(), {server.endpoint, server.executable});
        for (const Environment* group : {&server.env, &server.headers}) {
            for (const auto& [name, value] : *group) {
                if (references(value).empty()) add_once(kept, name);
                texts.push_back(value);
            }
        }
        for (const std::string& written : texts) {
            for (const std::string& name : references(written)) add_once(asked, name);
        }
    }
    if (added.empty() && skipped.empty()) return "Every server in .mcp.json is registered already.";
    std::vector<std::string> said;
    if (!added.empty()) {
        save(registered, home);
        said.push_back("Registered " + join(added, ", ") + " from .mcp.json. No tools are allowed yet: choose them with /mcp allow NAME TOOL… in mason.");
        if (!kept.empty()) said.push_back("Also took over " + listed(kept) + ". " + (kept.size() == 1 ? "It is" : "They are") + " kept in Mason's data folder on this computer.");
        if (!asked.empty()) said.push_back(listed(asked) + (asked.size() == 1 ? " is" : " are") + " read from your environment when the server starts.");
    }
    said.insert(said.end(), notes.begin(), notes.end());
    if (!skipped.empty()) said.push_back("Not registered: " + join(skipped, "; "));
    return join(said, "\n");
}

}  // namespace mason::mcp
