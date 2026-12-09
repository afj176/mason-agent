#include "mcp.hpp"
#include "mcp_oauth.hpp"

#include <algorithm>
#include <chrono>
#include <exception>
#include <map>
#include <mutex>
#include <csignal>
#include <fcntl.h>
#include <poll.h>
#include <regex>
#include <set>
#include <sys/wait.h>
#include <unistd.h>

extern char** environ;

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

constexpr size_t kReplyLimit = 1024 * 1024;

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

/// The reply with this id out of one JSON-RPC message; nothing when the message is something else.
std::optional<json> match(const std::string& text, int id) {
    const json object = json::parse(text, nullptr, false);
    if (!object.is_object() || !object.contains("id") || !object["id"].is_number_integer() || object["id"].get<int>() != id) return std::nullopt;
    if (object.contains("error")) throw Error("The MCP server answered with an error: " + object["error"].dump());
    if (!object.contains("result")) throw Error("The MCP server sent a reply without a result.");
    return object["result"];
}

struct Link {
    virtual ~Link() = default;
    /// Sends one message. With an id it waits for and returns that reply's result; id 0 is a notification.
    virtual json send(const std::string& method, const json& parameters, int id) = 0;
};

/// Streamable HTTP: each message is a POST, answered with JSON or a short event stream.
struct HttpLink : Link {
    const McpServer server;
    const CancelToken cancel;
    std::string session;
    HttpLink(const McpServer& s, const CancelToken& c) : server(s), cancel(c) {}

    ~HttpLink() override {
        if (session.empty()) return;
        try {
            http_send("DELETE", server.endpoint, {"Mcp-Session-Id: " + session, std::string("MCP-Protocol-Version: ") + kProtocolVersion}, "", 5, kReplyLimit);
        } catch (const std::exception&) {
        }
    }

    json send(const std::string& method, const json& parameters, int id) override {
        json message = {{"jsonrpc", "2.0"}, {"method", method}, {"params", parameters}};
        if (id) message["id"] = id;
        std::vector<std::string> headers = {"Content-Type: application/json", "Accept: application/json, text/event-stream"};
        bool authorized = false;
        for (const auto& [header, value] : server.headers) {
            headers.push_back(header + ": " + value);
            authorized = authorized || to_lower(header) == "authorization";
        }
        if (!session.empty()) headers.push_back("Mcp-Session-Id: " + session);
        if (method != "initialize") headers.push_back(std::string("MCP-Protocol-Version: ") + kProtocolVersion);
        // OAuth (§11): a token from an earlier sign-in goes with every request; a 401 starts the sign-in once.
        const bool signs_in = !authorized && !server.token_home.empty();
        std::optional<std::string> token = signs_in ? oauth::access_token(server.token_home, server.endpoint) : std::nullopt;
        std::map<std::string, std::string> reply_headers;
        std::vector<std::string> sent = headers;
        if (token) sent.push_back("Authorization: Bearer " + *token);
        HttpResponse response = http_send("POST", server.endpoint, sent, message.dump(), server.timeout_seconds, kReplyLimit, &reply_headers, cancel);
        if (response.status == 401 && signs_in) {
            const oauth::Token signed_in = oauth::sign_in(server.token_home, server.endpoint, reply_headers["www-authenticate"], 300, cancel);
            sent = headers;
            sent.push_back("Authorization: Bearer " + signed_in.access_token);
            reply_headers.clear();
            response = http_send("POST", server.endpoint, sent, message.dump(), server.timeout_seconds, kReplyLimit, &reply_headers, cancel);
        }
        if (response.status < 200 || response.status >= 300) throw Error(server.name + " answered " + method + " with HTTP " + std::to_string(response.status) + ".");
        if (method == "initialize" && reply_headers.count("mcp-session-id")) session = reply_headers["mcp-session-id"];
        if (!id) return nullptr;
        if (starts_with(to_lower(reply_headers["content-type"]), "text/event-stream")) {
            const std::string body = replace_all(response.body, "\r\n", "\n");
            size_t from = 0;
            while (from <= body.size()) {
                const size_t end = body.find("\n\n", from);
                const std::string event = body.substr(from, end == std::string::npos ? std::string::npos : end - from);
                std::string data;
                for (const std::string& line : split(event, '\n', false)) {
                    if (starts_with(line, "data:")) data += (data.empty() ? "" : "\n") + trim(line.substr(5));
                }
                if (!data.empty()) {
                    if (auto result = match(data, id)) return *result;
                }
                if (end == std::string::npos) break;
                from = end + 2;
            }
        } else if (auto result = match(response.body, id)) {
            return *result;
        }
        throw Error(server.name + " did not answer " + method + ".");
    }
};

/// A server started as a program: one JSON message per line on its standard input and output.
struct ProgramLink : Link {
    const McpServer server;
    CancelToken cancel;
    pid_t child = -1;
    int to_child = -1, from_child = -1;
    std::string pending;
    size_t received = 0;

    ProgramLink(const McpServer& s, const CancelToken& c) : server(s), cancel(c) {
        int in[2], out[2];
        if (pipe2(in, O_CLOEXEC) != 0) throw Error(server.name + " could not be started.");
        if (pipe2(out, O_CLOEXEC) != 0) { close(in[0]); close(in[1]); throw Error(server.name + " could not be started."); }
        std::vector<std::string> arguments = {server.executable};
        arguments.insert(arguments.end(), server.arguments.begin(), server.arguments.end());
        std::vector<char*> argv;
        for (std::string& argument : arguments) argv.push_back(argument.data());
        argv.push_back(nullptr);
        // The same variables the Windows app removes: they would let the environment change what the server loads.
        std::vector<std::string> kept;
        for (char** variable = environ; variable && *variable; variable++) {
            const std::string entry = *variable;
            if (starts_with(entry, "NODE_OPTIONS=") || starts_with(entry, "NODE_PATH=") || starts_with(entry, "PYTHONPATH=") || starts_with(entry, "PYTHONHOME=")) continue;
            kept.push_back(entry);
        }
        std::vector<char*> envp;
        for (std::string& entry : kept) envp.push_back(entry.data());
        envp.push_back(nullptr);
        const std::string folder = fs::path(server.executable).parent_path().string();
        child = fork();
        if (child < 0) { close(in[0]); close(in[1]); close(out[0]); close(out[1]); throw Error(server.name + " could not be started."); }
        if (child == 0) {
            setsid();
            dup2(in[0], STDIN_FILENO);
            dup2(out[1], STDOUT_FILENO);
            const int null = open("/dev/null", O_WRONLY);
            if (null >= 0) dup2(null, STDERR_FILENO);
            if (chdir(folder.c_str()) != 0) _exit(126);
            execve(server.executable.c_str(), argv.data(), envp.data());
            _exit(127);
        }
        close(in[0]);
        close(out[1]);
        to_child = in[1];
        from_child = out[0];
    }

    ~ProgramLink() override {
        if (to_child >= 0) close(to_child);  // a well-behaved server exits when its input ends
        if (child > 0) {
            int status = 0;
            for (int waited = 0; waited < 25 && waitpid(child, &status, WNOHANG) == 0; waited++) usleep(10 * 1000);
            if (waitpid(child, &status, WNOHANG) == 0) {
                kill(-child, SIGKILL);
                waitpid(child, &status, 0);
            }
        }
        if (from_child >= 0) close(from_child);
    }

    json send(const std::string& method, const json& parameters, int id) override {
        json message = {{"jsonrpc", "2.0"}, {"method", method}, {"params", parameters}};
        if (id) message["id"] = id;
        const std::string line = message.dump() + "\n";
        if (line.size() > 32768) throw Error("The request to " + server.name + " is larger than 32 KiB.");
        // A server that has already gone must not end Mason with SIGPIPE.
        struct sigaction ignore {}, previous {};
        ignore.sa_handler = SIG_IGN;
        sigaction(SIGPIPE, &ignore, &previous);
        size_t written = 0;
        while (written < line.size()) {
            const ssize_t count = write(to_child, line.data() + written, line.size() - written);
            if (count <= 0) break;
            written += static_cast<size_t>(count);
        }
        sigaction(SIGPIPE, &previous, nullptr);
        if (written < line.size()) throw Error(server.name + " stopped before answering " + method + ".");
        if (!id) return nullptr;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(static_cast<long long>(server.timeout_seconds * 1000));
        while (true) {
            size_t end;
            while ((end = pending.find('\n')) != std::string::npos) {
                const std::string text = trim(pending.substr(0, end));
                pending.erase(0, end + 1);
                if (text.empty()) continue;
                if (auto result = match(text, id)) return *result;
            }
            check_cancel(cancel);
            const auto left = std::chrono::duration_cast<std::chrono::milliseconds>(deadline - std::chrono::steady_clock::now()).count();
            if (left <= 0) throw Error(server.name + " did not answer " + method + " within " + std::to_string(static_cast<int>(server.timeout_seconds)) + " seconds.");
            pollfd wait{from_child, POLLIN, 0};
            if (poll(&wait, 1, static_cast<int>(std::min<long long>(left, 200))) <= 0) continue;
            char buffer[4096];
            const ssize_t count = read(from_child, buffer, sizeof buffer);
            if (count <= 0) throw Error(server.name + " stopped before answering " + method + ".");
            received += static_cast<size_t>(count);
            if (received > kReplyLimit) throw Error("The reply from " + server.name + " is larger than 1 MiB.");
            pending.append(buffer, static_cast<size_t>(count));
        }
    }
};

struct Pooled {
    std::shared_ptr<ProgramLink> link;
    std::shared_ptr<std::mutex> lock;
};
std::mutex& pool_lock() {
    static std::mutex lock;
    return lock;
}
std::map<std::string, Pooled>& pool() {
    static std::map<std::string, Pooled> links;
    return links;
}

}  // namespace

void stop_all() {
    std::lock_guard<std::mutex> guard(pool_lock());
    pool().clear();
}

std::string native_name(const std::string& server, const std::string& tool) {
    std::string name = "mcp__" + server + "__" + tool;
    for (char& c : name) {
        if (!std::isalnum(static_cast<unsigned char>(c)) && c != '_' && c != '-') c = '_';
    }
    return name.size() > 64 ? name.substr(0, 64) : name;
}

std::string remote_host(const McpServer& server) {
    if (server.is_program() || !starts_with(server.endpoint, "https://")) return "";
    const std::string rest = server.endpoint.substr(8);
    return to_lower(rest.substr(0, rest.find_first_of(":/")));
}

std::vector<std::pair<McpServer, McpTool>> native_tools(const std::vector<McpServer>& servers, const CancelToken& cancel) {
    static std::mutex lock;
    static std::map<std::string, std::vector<McpTool>> known;
    std::vector<std::pair<McpServer, McpTool>> found;
    for (const McpServer& server : servers) {
        const std::string key = server.name + "\x1f" + server.endpoint + server.executable;
        std::vector<McpTool> offered;
        {
            std::lock_guard<std::mutex> guard(lock);
            if (const auto cached = known.find(key); cached != known.end()) offered = cached->second;
        }
        if (!known.count(key)) {
            try {
                offered = discover(server, cancel);
            } catch (const std::exception&) {
            }
            std::lock_guard<std::mutex> guard(lock);
            known[key] = offered;
        }
        for (const McpTool& tool : offered) {
            if (server.allows_tool(tool.name)) found.emplace_back(server, tool);
        }
    }
    return found;
}

std::vector<McpServer> project_servers(const std::string& project) {
    std::vector<McpServer> servers;
    const fs::path file = fs::path(project) / ".mcp.json";
    std::error_code failure;
    if (!fs::is_regular_file(file, failure) || fs::file_size(file, failure) > 262144) return servers;
    const json parsed = json::parse(read_file(file), nullptr, false);
    if (!parsed.is_object() || !parsed.contains("mcpServers") || !parsed["mcpServers"].is_object()) return servers;
    for (auto item = parsed["mcpServers"].begin(); item != parsed["mcpServers"].end(); ++item) {
        const json& entry = item.value();
        if (!entry.is_object()) continue;
        McpServer server;
        server.name = item.key();
        if (entry.contains("url") && entry["url"].is_string()) {
            server.endpoint = entry["url"].get<std::string>();
        } else if (entry.contains("command") && entry["command"].is_string()) {
            std::string command = entry["command"].get<std::string>();
            // A bare program name is found on PATH, so the registration holds its full path.
            if (command.find('/') == std::string::npos) {
                const char* path = std::getenv("PATH");
                for (const std::string& folder : split(path ? path : "", ':', false)) {
                    if (access((fs::path(folder) / command).c_str(), X_OK) == 0) { command = (fs::path(folder) / command).string(); break; }
                }
            }
            server.executable = command;
            if (entry.contains("args") && entry["args"].is_array()) {
                for (const json& argument : entry["args"]) {
                    if (argument.is_string()) server.arguments.push_back(argument.get<std::string>());
                }
            }
        } else {
            continue;
        }
        if (entry.contains("headers") && entry["headers"].is_object()) {
            for (auto header = entry["headers"].begin(); header != entry["headers"].end(); ++header) {
                if (header.value().is_string()) server.headers[header.key()] = header.value().get<std::string>();
            }
        }
        servers.push_back(std::move(server));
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
        const bool known = std::any_of(registered.begin(), registered.end(), [&](const McpServer& item) { return to_lower(item.name) == to_lower(server.name); });
        if (!known) names.push_back(server.name);
    }
    return names;
}

std::string import_project(const std::string& project, const fs::path& home) {
    std::vector<McpServer> registered = all(home);
    std::vector<std::string> added, skipped;
    for (McpServer server : project_servers(project)) {
        const bool known = std::any_of(registered.begin(), registered.end(), [&](const McpServer& item) { return to_lower(item.name) == to_lower(server.name); });
        if (known) continue;
        try {
            validate(server);
        } catch (const Error& error) {
            skipped.push_back(server.name + " (" + error.what() + ")");
            continue;
        }
        registered.push_back(server);
        added.push_back(server.name);
    }
    if (added.empty() && skipped.empty()) return "Every server in .mcp.json is registered already.";
    if (!added.empty()) save(registered, home);
    std::string said = added.empty() ? "" : "Registered " + join(added, ", ") + " from .mcp.json. No tools are allowed yet: choose them with /mcp allow NAME TOOL… in mason.";
    if (!skipped.empty()) said += std::string(said.empty() ? "" : "\n") + "Not registered: " + join(skipped, "; ");
    return said;
}

std::vector<McpServer> all(const fs::path& home) {
    std::vector<McpServer> servers = read_list(file(home));
    for (McpServer& server : servers) server.token_home = home.string();
    return servers;
}

namespace {
std::string start_key(const McpServer& server) {
    std::string text = server.executable;
    for (const std::string& argument : server.arguments) text += "\x1f" + argument;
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
    std::error_code failure;
    json saved = fs::is_regular_file(started_file(home), failure) ? json::parse(read_file(started_file(home)), nullptr, false) : json::object();
    if (!saved.is_object()) saved = json::object();
    saved[server.name] = start_key(server);
    fs::create_directories(home);
    write_file_atomic(started_file(home), saved.dump(1));
}

std::vector<McpServer> read_list(const fs::path& path) {
    std::error_code failure;
    if (!fs::exists(path, failure)) return {};
    if (fs::file_size(path, failure) > 262144) throw Error("The MCP configuration is larger than 256 KiB.");
    const json parsed = json::parse(read_file(path), nullptr, false);
    if (!parsed.is_array()) throw Error("The MCP configuration in " + path.string() + " is not a list of servers.");
    std::vector<McpServer> servers;
    for (const json& item : parsed) {
        if (!item.is_object()) continue;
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

void save(const std::vector<McpServer>& servers, const fs::path& home) {
    if (servers.size() > 16 || !distinct(servers)) throw Error("Register up to 16 MCP servers with distinct names.");
    json list = json::array();
    for (const McpServer& server : servers) {
        if (server.enabled) validate(server);
        json item = {{"Name", server.name}, {"Endpoint", server.endpoint}, {"Tools", server.tools}, {"Enabled", server.enabled}};
        if (server.is_program()) {
            item["Executable"] = server.executable;
            item["Arguments"] = server.arguments;
        }
        if (!server.resources.empty()) item["Resources"] = server.resources;
        if (!server.headers.empty()) item["Headers"] = server.headers;
        if (server.timeout_seconds != 20) item["TimeoutSeconds"] = server.timeout_seconds;
        list.push_back(std::move(item));
    }
    const std::string text = list.dump(2);
    if (text.size() > 262144) throw Error("The MCP configuration is larger than 256 KiB.");
    fs::create_directories(home);
    write_file_atomic(file(home), text);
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
        bool long_argument = false;
        for (const std::string& argument : server.arguments) long_argument = long_argument || argument.size() > 4000;
        if (server.executable.front() != '/' || access(server.executable.c_str(), X_OK) != 0 || fs::is_directory(server.executable) || server.arguments.size() > 40 || long_argument) {
            throw Error("Register a program by its full path. " + server.executable + " is not a program Mason can start.");
        }
        return;
    }
    // Plain http only to a literal loopback address (a name could be pointed somewhere else); anything else is https,
    // and each new host asks before Mason talks to it (§11).
    static const std::regex pattern(R"(^http://(127(\.\d{1,3}){3}|\[::1\])(:\d{1,5})?(/[^#\s]*)?$)");
    static const std::regex secure(R"(^https://[A-Za-z0-9.\-]+(:\d{1,5})?(/[^#\s]*)?$)");
    if (!std::regex_match(server.endpoint, pattern) && !std::regex_match(server.endpoint, secure)) {
        throw Error("Register an MCP server by its https address, or its http address on this computer such as http://127.0.0.1:8088/mcp.");
    }
    for (const auto& [header, value] : server.headers) {
        if (header.empty() || header.find_first_of(":\r\n ") != std::string::npos || value.find_first_of("\r\n") != std::string::npos) throw Error("A header of " + server.name + " is not valid.");
    }
}

std::string request(const McpServer& server, Operation operation, const std::string& name, const json& arguments, const CancelToken& cancel) {
    validate(server);
    if (operation == Operation::Call && !server.allows_tool(name)) throw Error(name + " is not in the tools allowed for " + server.name + ".");
    if (operation == Operation::Read && !server.allows_resource(name)) throw Error(name + " is not in the resources allowed for " + server.name + ".");
    // A stdio server stays running for the session (§11): started once, then every request goes to it in turn.
    std::shared_ptr<Link> link;
    std::unique_lock<std::mutex> turn;
    static int next_id = 100;
    if (server.is_program()) {
        std::lock_guard<std::mutex> guard(pool_lock());
        const std::string key = server.name + "\x1f" + server.executable + "\x1f" + join(server.arguments, "\x1f");
        auto& slot = pool()[key];
        if (!slot.link) {
            auto started = std::make_shared<ProgramLink>(server, cancel);
            const json hello = started->send("initialize", {{"protocolVersion", kProtocolVersion}, {"capabilities", json::object()}, {"clientInfo", {{"name", "Mason Agent"}, {"version", "2.0"}}}}, 1);
            if (!hello.is_object() || hello.value("protocolVersion", "") != kProtocolVersion) throw Error(server.name + " does not speak MCP " + kProtocolVersion + ".");
            started->send("notifications/initialized", json::object(), 0);
            slot.link = started;
            slot.lock = std::make_shared<std::mutex>();
        }
        link = slot.link;
        turn = std::unique_lock<std::mutex>(*slot.lock);
        static_cast<ProgramLink&>(*link).cancel = cancel;
    } else {
        link = std::make_shared<HttpLink>(server, cancel);
        const json hello = link->send("initialize", {{"protocolVersion", kProtocolVersion}, {"capabilities", json::object()}, {"clientInfo", {{"name", "Mason Agent"}, {"version", "2.0"}}}}, 1);
        if (!hello.is_object() || hello.value("protocolVersion", "") != kProtocolVersion) throw Error(server.name + " does not speak MCP " + kProtocolVersion + ".");
        link->send("notifications/initialized", json::object(), 0);
    }
    // A stdio server that failed mid-request is started again next time.
    struct Drop {
        const McpServer& server;
        bool done = false;
        ~Drop() {
            if (done || !server.is_program()) return;
            std::lock_guard<std::mutex> guard(pool_lock());
            pool().erase(server.name + "\x1f" + server.executable + "\x1f" + join(server.arguments, "\x1f"));
        }
    };
    struct Done {
        Drop& drop;
        ~Done() { if (!std::uncaught_exceptions()) drop.done = true; }
    };
    Drop drop{server};
    Done done{drop};
    const int base = (next_id += 32);
    if (operation == Operation::Read) return link->send("resources/read", {{"uri", name}}, base).dump();
    if (operation == Operation::Call) {
        const json result = link->send("tools/call", {{"name", name}, {"arguments", arguments}}, base);
        if (result.is_object() && result.value("isError", false)) throw Error("The MCP tool reported a failure: " + result.dump());
        return result.dump();
    }
    const bool resources = operation == Operation::Resources || operation == Operation::AllResources;
    const bool everything = operation == Operation::AllTools || operation == Operation::AllResources;
    json found = json::array();
    std::string cursor;
    for (int page = 0; page < 16; page++) {
        const json listed = link->send(resources ? "resources/list" : "tools/list", cursor.empty() ? json::object() : json{{"cursor", cursor}}, base + 1 + page);
        const char* key = resources ? "resources" : "tools";
        if (listed.is_object() && listed.contains(key) && listed[key].is_array()) {
            for (const json& item : listed[key]) {
                const std::string id = item.is_object() ? item.value(resources ? "uri" : "name", "") : "";
                if (everything || (resources ? server.allows_resource(id) : server.allows_tool(id))) found.push_back(item);
            }
        }
        cursor = listed.is_object() && listed.contains("nextCursor") && listed["nextCursor"].is_string() ? listed["nextCursor"].get<std::string>() : "";
        if (cursor.empty()) return found.dump();
    }
    throw Error(server.name + " listed more pages than Mason reads.");
}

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
