// MCP servers the user registered, and a client that connects, does one thing and disconnects.
#pragma once
#include "model.hpp"

#include <map>

namespace mason {

/// One MCP server the user registered. Servers and their tool allowlists live in Mason's data folder
/// (`mcp-servers.json`), never in a project, so a project cannot add a server or widen what one may do.
/// The file has the same shape as on Windows.
struct McpServer {
    std::string name;
    std::string endpoint;                 ///< For an HTTP server: its address on this computer, such as http://127.0.0.1:8088/mcp.
    std::vector<std::string> tools;       ///< The tools the agent may call.
    std::string executable;               ///< For a server started as a program: its full path. Empty for HTTP.
    std::vector<std::string> arguments;
    std::vector<std::string> resources;   ///< The resource URIs the agent may read.
    bool enabled = true;
    /// docs/design/harness-parity.md §11: headers sent to an HTTPS server (an API key, say), and how long one request
    /// may take, set per server.
    std::map<std::string, std::string> headers;
    double timeout_seconds = 20;
    /// What a server program finds in its environment (docs/design/review-fixes.md §20). ${NAME} and ${NAME:-default} are
    /// kept as written and read from Mason's own environment when the server starts. Kept in the file, as headers are.
    std::map<std::string, std::string> env;
    /// Mason's data folder the registration was read from: where an OAuth sign-in for it is kept. Not saved.
    std::string token_home;

    bool is_program() const { return !executable.empty(); }
    /// How the server is reached, for display and approvals.
    std::string transport() const;
    bool allows_tool(const std::string& tool) const;
    bool allows_resource(const std::string& uri) const;
};

struct McpTool {
    std::string name, description;
    /// The server's readOnlyHint annotation: 1 when it says the tool only reads, 0 when it says it changes things,
    /// -1 when it does not say.
    int read_only = -1;
    json schema = json::object();  ///< the server's inputSchema for the tool
};

namespace mcp {

/// The version of MCP Mason offers. It goes on with older ones a server answers with (mcp_messages.cpp).
constexpr const char* kProtocolVersion = "2025-11-25";

/// Says that the list can't be read; empty when it can.
std::string problem(const fs::path& home);
/// Every registration, including servers that are switched off. Throws Error when the file cannot be read.
std::vector<McpServer> all(const fs::path& home);
/// The same before a change to the list, which `save` refuses when the file cannot be read.
std::vector<McpServer> to_change(const fs::path& home);
/// The servers listed in a file of that format, such as a bundle's mcp.json. Nothing when the file does not exist.
std::vector<McpServer> read_list(const fs::path& path);
/// The servers the agent may use: switched on and valid. A broken file gives no servers.
std::vector<McpServer> enabled(const fs::path& home);
void save(const std::vector<McpServer>& servers, const fs::path& home);
void validate(const McpServer& server);

enum class Operation { Tools, AllTools, Call, Resources, AllResources, Read };
/// Connects, does one thing and disconnects. `name` is the tool or the resource URI; `arguments` is the tool's
/// JSON object. Returns the result as JSON text.
std::string request(const McpServer& server, Operation operation, const std::string& name = "", const json& arguments = json::object(), const CancelToken& cancel = nullptr);
/// What a tool gave back, as JSON text. An error the tool reports is its result too, marked as failed.
struct Result {
    std::string text;
    bool failed = false;
};
Result call(const McpServer& server, const std::string& tool, const json& arguments, const CancelToken& cancel = nullptr);
/// Every tool the server offers, whatever the allowlist says, so the user can choose.
std::vector<McpTool> discover(const McpServer& server, const CancelToken& cancel = nullptr);

/// A native tool's name: mcp__<server>__<tool>, with characters a function name cannot hold turned into _.
std::string native_name(const std::string& server, const std::string& tool);
/// The allowed tools of each server, with their schemas, asked once per process and remembered. A server that does not
/// answer offers nothing. Stop ends the wait and leaves out what has not answered yet.
std::vector<std::pair<McpServer, McpTool>> native_tools(const std::vector<McpServer>& servers, const CancelToken& cancel = nullptr);
/// The host of an HTTPS server, or empty for one on this computer or started as a program.
std::string remote_host(const McpServer& server);
/// The servers a project's .mcp.json lists (Claude Code's format: {"mcpServers": {name: {command, args, env} or {url, headers}}})
/// that Mason can take over. Nothing when there is none.
std::vector<McpServer> project_servers(const std::string& project);
/// The project's .mcp.json servers that can be registered and are not yet, by name; empty when there are none.
std::vector<std::string> importable(const std::string& project, const fs::path& home);
/// Registers the project's .mcp.json servers that are not registered yet, with no tools allowed until the user chooses.
/// Returns what was done, for the user: also the names of the values that came along, never the values.
std::string import_project(const std::string& project, const fs::path& home);
/// Whether the user already let Mason start this stdio server, as it is registered now (name, program, arguments and variables).
/// HTTP servers need no such approval. A changed command needs it again.
bool start_approved(const McpServer& server, const fs::path& home);
/// Remembers that the user let Mason start this stdio server.
void remember_start(const McpServer& server, const fs::path& home);
/// Ends every stdio server kept running.
void stop_all();

}  // namespace mcp

}  // namespace mason
