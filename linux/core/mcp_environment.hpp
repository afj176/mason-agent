// The programs MCP servers run as, and the environment variables they get (docs/design/review-fixes.md §20).
#pragma once
#include "mcp.hpp"

namespace mason::mcp {

/// The variables a text names as ${NAME} or ${NAME:-default}, each once. They stay as written in a registration and are
/// read from Mason's own environment when the server is used, so a key that lives in the environment is never copied.
std::vector<std::string> references(const std::string& text);
/// The text with its references filled in. An empty variable counts as missing when there is a default.
std::string resolve(const std::string& text, const std::string& server);
/// The registration with every reference filled in, for connecting only: it is never shown or saved.
McpServer resolved(const McpServer& server);

using Environment = std::map<std::string, std::string>;
/// Variables as the forms take them: one NAME=value a line.
Environment parse_environment(const std::string& text);
/// Takes one NAME=value into the variables.
void add_variable(Environment& variables, const std::string& line);
/// The names of a server's variables, to show; their values never are.
std::string variable_names(const McpServer& server);
/// Throws Error when a name or value can't be in an environment.
void validate_environment(const McpServer& server);
/// What tells two registrations apart by their variables, as written; empty without any, so approvals saved before
/// servers had variables still hold.
std::string environment_key(const McpServer& server);

/// The full path of a program: as given, or for a bare name such as npx the first one on PATH that didn't come with
/// `project` (programs.hpp). Nothing when there is none Mason can start.
std::optional<std::string> find_program(const std::string& name, const std::string& project = "");
/// The program a person typed, by its full path; throws Error when it is not there. One that names a variable is left as
/// typed and looked at when it starts.
std::string require_program(const std::string& name);
/// Splits a line into words as a shell does: quotes keep words together, and a backslash keeps the next character.
std::vector<std::string> command_words(const std::string& line);
/// A server as typed: NAME [--env NAME=VALUE]… PROGRAM [ARGS], or NAME and an address.
McpServer typed(const std::vector<std::string>& words);

}  // namespace mason::mcp
