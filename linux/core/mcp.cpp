#include "mcp.hpp"
#include "mcp_environment.hpp"
#include "mcp_links.hpp"
#include "rx.hpp"
#include "saved_file.hpp"

#include <algorithm>
#include <chrono>
#include <future>
#include <map>
#include <mutex>
#include <set>
#include <unistd.h>

namespace mason {

std::string McpServer::transport() const {
    if (!is_program()) return endpoint;
    std::string text = executable;
    for (const std::string& argument : arguments) text += " " + argument;
    return text;
}
bool McpServer::allows_tool(const std::string& tool) const { return std::find(tools.begin(), tools.end(), tool) != tools.end(); }
bool McpServer::allows_resource(const std::string& uri) const { return std::find(resources.begin(), resources.end(), uri) != resources.end(); }

namespace mcp {
namespace {

fs::path file(const fs::path& home) { return home / "mcp-servers.json"; }

/// Keys are matched without regard to case, as the Windows app does.
const json* field(const json& object, const char* name) {
    for (auto item = object.begin(); item != object.end(); ++item) {
        if (to_lower(item.key()) == name) return &item.value();
    }
    return nullptr;
}

std::vector<std::string> strings(const json* value) {
    std::vector<std::string> found;
    if (value && value->is_array()) {
        for (const json& item : *value) {
            if (item.is_string()) found.push_back(item.get<std::string>());
        }
    }
    return found;
}

std::mutex& pool_lock() {
    static std::mutex lock;
    return lock;
}
/// The programs kept running for the session (docs/design/harness-parity.md §11).
std::map<std::string, std::shared_ptr<ProgramLink>>& pool() {
    static std::map<std::string, std::shared_ptr<ProgramLink>> links;
    return links;
}
/// The program's link: the one running, or a new one when there is none or it has ended.
std::shared_ptr<ProgramLink> started(const McpServer& server, const McpServer& ready) {
    const std::string key = server.name + "\x1f" + server.executable + "\x1f" + join(server.arguments, "\x1f") + environment_key(server);
    std::shared_ptr<ProgramLink> ended;  // let go of after the lock
    std::lock_guard<std::mutex> guard(pool_lock());
    std::shared_ptr<ProgramLink>& link = pool()[key];
    if (link && link->over()) ended.swap(link);
    if (!link) link = std::make_shared<ProgramLink>(ready);
    return link;
}

}  // namespace

void stop_all() {
    std::map<std::string, std::shared_ptr<ProgramLink>> all;
    std::lock_guard<std::mutex> guard(pool_lock());
    all.swap(pool());
}

std::string native_name(const std::string& server, const std::string& tool) {
    std::string name = "mcp__" + server + "__" + tool;
    for (char& c : name) {
        if (!std::isalnum(static_cast<unsigned char>(c)) && c != '_' && c != '-') c = '_';
    }
    return name.size() > 64 ? name.substr(0, 64) : name;
}

std::string remote_host(const McpServer& server) {
    if (server.is_program()) return "";
    std::string endpoint;
    try {
        endpoint = resolve(server.endpoint, server.name);
    } catch (const Error&) {
        return "";  // the request itself then says which variable is missing
    }
    if (!starts_with(endpoint, "https://")) return "";
    const std::string rest = endpoint.substr(8);
    return to_lower(rest.substr(0, rest.find_first_of(":/")));
}

std::vector<std::pair<McpServer, McpTool>> native_tools(const std::vector<McpServer>& servers, const CancelToken& cancel) {
    struct Known {
        std::vector<McpTool> tools;
        std::chrono::steady_clock::time_point at;
    };
    static std::mutex lock;
    static std::map<std::string, Known> known;
    // Asked side by side, so several slow ones take no longer than one.
    std::vector<std::vector<McpTool>> offered(servers.size());
    std::vector<std::future<void>> asked;
    for (size_t i = 0; i < servers.size(); i++) {
        McpServer server = servers[i];
        const std::string key = server.name + "\x1f" + server.endpoint + server.executable + "\x1f" + join(server.arguments, "\x1f") + environment_key(server);
        {
            std::lock_guard<std::mutex> guard(lock);
            if (const auto before = known.find(key); before != known.end()) {
                offered[i] = before->second.tools;
                // One that did not answer is asked again after a minute: npx may still have been downloading it. Its full
                // time is waited out once, so a server that hangs doesn't hold up every request.
                if (!offered[i].empty() || std::chrono::steady_clock::now() - before->second.at < std::chrono::minutes(1)) continue;
                server.timeout_seconds = std::min(server.timeout_seconds, 2.0);
            }
        }
        asked.push_back(std::async(std::launch::async, [&offered, &cancel, i, key, server] {
            try {
                offered[i] = discover(server, cancel);
            } catch (const Cancelled&) {
                return;  // it had no time to answer
            } catch (const std::exception&) {
            }
            std::lock_guard<std::mutex> guard(lock);
            known[key] = {offered[i], std::chrono::steady_clock::now()};
        }));
    }
    for (std::future<void>& one : asked) one.get();
    std::vector<std::pair<McpServer, McpTool>> found;
    for (size_t i = 0; i < servers.size(); i++) {
        for (const McpTool& tool : offered[i]) {
            if (servers[i].allows_tool(tool.name)) found.emplace_back(servers[i], tool);
        }
    }
    return found;
}

static std::vector<McpServer> servers_from(const json& saved);
constexpr const char* kServers = "The list of MCP servers";

static std::vector<McpServer> of_home(std::vector<McpServer> servers, const fs::path& home) {
    for (McpServer& server : servers) server.token_home = home.string();
    return servers;
}

std::vector<McpServer> all(const fs::path& home) { return of_home(saved_file::read(file(home), kServers, servers_from), home); }

std::string problem(const fs::path& home) { return saved_file::problem(file(home), kServers, servers_from); }

std::vector<McpServer> to_change(const fs::path& home) { return of_home(saved_file::to_change(file(home), kServers, servers_from), home); }

namespace {
std::string start_key(const McpServer& server) {
    std::string text = server.executable;
    for (const std::string& argument : server.arguments) text += "\x1f" + argument;
    text += environment_key(server);
    uint64_t hash = 1469598103934665603ULL;
    for (unsigned char c : text) {
        hash ^= c;
        hash *= 1099511628211ULL;
    }
    char out[17];
    std::snprintf(out, sizeof out, "%016llx", static_cast<unsigned long long>(hash));
    return out;
}
fs::path started_file(const fs::path& home) { return home / "mcp-started.json"; }
}  // namespace

bool start_approved(const McpServer& server, const fs::path& home) {
    if (!server.is_program()) return true;
    std::error_code failure;
    if (!fs::is_regular_file(started_file(home), failure)) return false;
    const json saved = json::parse(read_file(started_file(home)), nullptr, false);
    return saved.is_object() && saved.contains(server.name) && saved[server.name] == start_key(server);
}

void remember_start(const McpServer& server, const fs::path& home) {
    if (!server.is_program()) return;
    json saved = saved_file::read_or_put_aside(started_file(home), saved_file::object);
    saved[server.name] = start_key(server);
    write_file_atomic(started_file(home), saved.dump(1));
}

std::vector<McpServer> read_list(const fs::path& path) {
    std::error_code failure;
    if (!fs::exists(path, failure)) return {};
    if (fs::file_size(path, failure) > 262144) throw Error("The MCP configuration is larger than 256 KiB.");
    const json parsed = json::parse(read_file(path), nullptr, false);
    if (!parsed.is_array()) throw Error("The MCP configuration in " + path.string() + " is not a list of servers.");
    return servers_from(parsed);
}

static std::vector<McpServer> servers_from(const json& saved) {
    std::vector<McpServer> servers;
    for (const json& item : saved_file::list(saved)) {
        if (!item.is_object()) throw Error("An MCP registration is not an object.");
        McpServer server;
        const json* name = field(item, "name");
        if (!name || !name->is_string()) throw Error("An MCP registration has no name.");
        server.name = name->get<std::string>();
        if (const json* value = field(item, "endpoint"); value && value->is_string()) server.endpoint = value->get<std::string>();
        if (const json* value = field(item, "executable"); value && value->is_string()) server.executable = value->get<std::string>();
        if (const json* value = field(item, "enabled"); value && value->is_boolean()) server.enabled = value->get<bool>();
        server.tools = strings(field(item, "tools"));
        server.arguments = strings(field(item, "arguments"));
        server.resources = strings(field(item, "resources"));
        if (const json* value = field(item, "headers"); value && value->is_object()) {
            for (auto header = value->begin(); header != value->end(); ++header) {
                if (header.value().is_string()) server.headers[header.key()] = header.value().get<std::string>();
            }
        }
        if (const json* value = field(item, "env"); value && value->is_object()) {
            for (auto variable = value->begin(); variable != value->end(); ++variable) {
                if (variable.value().is_string()) server.env[variable.key()] = variable.value().get<std::string>();
            }
        }
        if (const json* value = field(item, "timeoutseconds"); value && value->is_number()) server.timeout_seconds = std::clamp(value->get<double>(), 1.0, 600.0);
        servers.push_back(std::move(server));
    }
    return servers;
}

static bool distinct(const std::vector<McpServer>& servers) {
    std::set<std::string> names;
    for (const McpServer& server : servers) names.insert(server.name);
    return names.size() == servers.size();
}

std::vector<McpServer> enabled(const fs::path& home) {
    std::vector<McpServer> usable;
    try {
        const std::vector<McpServer> servers = all(home);
        if (servers.size() > 16 || !distinct(servers)) return {};
        for (const McpServer& server : servers) {
            if (!server.enabled) continue;
            try {
                validate(server);
                usable.push_back(server);
            } catch (const Error&) {
            }
        }
    } catch (const std::exception&) {
    }
    return usable;
}

static json entry(const McpServer& server) {
    json item = {{"Name", server.name}, {"Endpoint", server.endpoint}, {"Tools", server.tools}, {"Enabled", server.enabled}};
    if (server.is_program()) {
        item["Executable"] = server.executable;
        item["Arguments"] = server.arguments;
    }
    if (!server.resources.empty()) item["Resources"] = server.resources;
    if (!server.headers.empty()) item["Headers"] = server.headers;
    if (server.timeout_seconds != 20) item["TimeoutSeconds"] = server.timeout_seconds;
    if (!server.env.empty()) item["Env"] = server.env;
    return item;
}

void save(const std::vector<McpServer>& servers, const fs::path& home) {
    if (servers.size() > 16 || !distinct(servers)) throw Error("Register up to 16 MCP servers with distinct names.");
    json list = json::array(), before;
    for (const McpServer& server : to_change(home)) before.push_back(entry(server));
    for (const McpServer& server : servers) {
        json item = entry(server);
        // One that is saved already as it is was checked then. Its program may be gone since, which stops no change to another.
        if (server.enabled && std::find(before.begin(), before.end(), item) == before.end()) validate(server);
        list.push_back(std::move(item));
    }
    const std::string text = list.dump(2);
    if (text.size() > 262144) throw Error("The MCP configuration is larger than 256 KiB.");
    saved_file::write(file(home), text, kServers, servers_from);
}

void validate(const McpServer& server) {
    const std::string name = trim(server.name);
    if (name.empty() || utf8_length(name) > 64 || name.find('/') != std::string::npos || server.tools.size() > 64) {
        throw Error("An MCP server needs a short name without a slash and at most 64 tools.");
    }
    if (server.resources.size() > 64) throw Error("The resource list of " + server.name + " is not valid.");
    for (const std::string& uri : server.resources) {
        if (trim(uri).empty() || uri.size() > 2000) throw Error("The resource list of " + server.name + " is not valid.");
    }
    if (server.is_program()) {
        const std::string program = resolve(server.executable, server.name);
        std::error_code failure;
        if (program.empty() || program.front() != '/' || access(program.c_str(), X_OK) != 0 || fs::is_directory(program, failure)) {
            throw Error("Register a program by its full path. " + program + " is not a program Mason can start.");
        }
        if (server.arguments.size() > 40 || std::any_of(server.arguments.begin(), server.arguments.end(), [](const std::string& argument) { return argument.size() > 4000; })) {
            throw Error(server.name + " has more than 40 arguments, or one that is too long.");
        }
        validate_environment(server);
        return;
    }
    // Plain http only to a literal loopback address (a name could be pointed somewhere else); anything else is https,
    // and each new host asks before Mason talks to it (§11).
    static const rx::regex pattern(R"(^http://(127(\.\d{1,3}){3}|\[::1\])(:\d{1,5})?(/[^#\s]*)?$)");
    static const rx::regex secure(R"(^https://[A-Za-z0-9.\-]+(:\d{1,5})?(/[^#\s]*)?$)");
    const std::string endpoint = resolve(server.endpoint, server.name);
    if (!rx::regex_match(endpoint, pattern) && !rx::regex_match(endpoint, secure)) {
        throw Error("Register an MCP server by its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.");
    }
    for (const auto& [header, value] : server.headers) {
        if (header.empty() || header.find_first_of(":\r\n ") != std::string::npos || value.find_first_of("\r\n") != std::string::npos) throw Error("A header of " + server.name + " is not valid.");
    }
}

namespace {

/// Does the one thing with a server that is ready for it.
Result operate(const McpServer& server, const std::function<json(const std::string&, const json&, int)>& send, Operation operation, const std::string& name, const json& arguments) {
    static std::atomic<int> next_id = 100;
    const int base = next_id += 32;
    if (operation == Operation::Read) return {send("resources/read", {{"uri", name}}, base).dump()};
    if (operation == Operation::Call) {
        const json result = send("tools/call", {{"name", name}, {"arguments", arguments}}, base);
        return {result.dump(), result.is_object() && result.contains("isError") && result["isError"] == true};
    }
    const bool resources = operation == Operation::Resources || operation == Operation::AllResources;
    const bool everything = operation == Operation::AllTools || operation == Operation::AllResources;
    json found = json::array();
    std::string cursor;
    for (int page = 0; page < 16; page++) {
        const json listed = send(resources ? "resources/list" : "tools/list", cursor.empty() ? json::object() : json{{"cursor", cursor}}, base + 1 + page);
        const char* key = resources ? "resources" : "tools";
        if (listed.is_object() && listed.contains(key) && listed[key].is_array()) {
            for (const json& item : listed[key]) {
                const char* called = resources ? "uri" : "name";
                if (!item.is_object() || !item.contains(called) || !item[called].is_string()) continue;
                const std::string id = item[called].get<std::string>();
                if (everything || (resources ? server.allows_resource(id) : server.allows_tool(id))) found.push_back(item);
            }
        }
        cursor = listed.is_object() && listed.contains("nextCursor") && listed["nextCursor"].is_string() ? listed["nextCursor"].get<std::string>() : "";
        if (cursor.empty()) return {found.dump()};
    }
    throw Error(server.name + " listed more pages than Mason reads.");
}

Result run(const McpServer& server, Operation operation, const std::string& name, const json& arguments, const CancelToken& cancel) {
    validate(server);
    if (operation == Operation::Call && !server.allows_tool(name)) throw Error(name + " is not in the tools allowed for " + server.name + ".");
    if (operation == Operation::Read && !server.allows_resource(name)) throw Error(name + " is not in the resources allowed for " + server.name + ".");
    const McpServer ready = resolved(server);
    if (!server.is_program()) {
        HttpLink link(ready, cancel);
        link.open();
        return operate(server, [&](const std::string& method, const json& parameters, int id) { return link.send(method, parameters, id); }, operation, name, arguments);
    }
    // A stdio server stays running for the session (harness-parity.md §11): every request goes to it in turn. One that
    // has ended before it could take this request in is started again, once (review-fixes.md §20).
    for (bool again = false;; again = true) {
        const std::shared_ptr<ProgramLink> link = started(server, ready);
        link->wait_ready(server.timeout_seconds, cancel);
        while (!link->turn.try_lock_for(std::chrono::milliseconds(50))) check_cancel(cancel);
        std::lock_guard<std::timed_mutex> turn(link->turn, std::adopt_lock);
        if (!again && !link->alive()) continue;
        try {
            return operate(server, [&](const std::string& method, const json& parameters, int id) { return link->send(method, parameters, id, server.timeout_seconds, cancel); }, operation, name, arguments);
        } catch (const EndedError&) {
            if (again) throw;
        }
    }
}

}  // namespace

std::string request(const McpServer& server, Operation operation, const std::string& name, const json& arguments, const CancelToken& cancel) { return run(server, operation, name, arguments, cancel).text; }
Result call(const McpServer& server, const std::string& tool, const json& arguments, const CancelToken& cancel) { return run(server, Operation::Call, tool, arguments, cancel); }

std::vector<McpTool> discover(const McpServer& server, const CancelToken& cancel) {
    std::vector<McpTool> tools;
    const json listed = json::parse(request(server, Operation::AllTools, "", json::object(), cancel), nullptr, false);
    if (listed.is_array()) {
        for (const json& item : listed) {
            if (!item.is_object()) continue;
            McpTool tool{item.value("name", ""), item.contains("description") && item["description"].is_string() ? item["description"].get<std::string>() : ""};
            if (item.contains("inputSchema") && item["inputSchema"].is_object()) tool.schema = item["inputSchema"];
            if (item.contains("annotations") && item["annotations"].is_object() && item["annotations"].contains("readOnlyHint") && item["annotations"]["readOnlyHint"].is_boolean())
                tool.read_only = item["annotations"]["readOnlyHint"].get<bool>() ? 1 : 0;
            tools.push_back(tool);
        }
    }
    return tools;
}

}  // namespace mcp

}  // namespace mason
