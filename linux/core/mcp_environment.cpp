#include "mcp_environment.hpp"

#include <algorithm>
#include <unistd.h>

namespace mason::mcp {

namespace {

/// The next ${NAME} or ${NAME:-default} in a text, from `from` on.
struct Reference {
    size_t start, end;
    std::string name;
    std::optional<std::string> fallback;
};
std::optional<Reference> next_reference(const std::string& text, size_t from) {
    for (size_t start = text.find("${", from); start != std::string::npos; start = text.find("${", start + 2)) {
        size_t at = start + 2;
        while (at < text.size() && (std::isalnum(static_cast<unsigned char>(text[at])) || text[at] == '_')) at++;
        const std::string name = text.substr(start + 2, at - start - 2);
        if (name.empty() || std::isdigit(static_cast<unsigned char>(name[0]))) continue;
        if (at < text.size() && text[at] == '}') return Reference{start, at + 1, name, std::nullopt};
        if (text.compare(at, 2, ":-") != 0) continue;
        const size_t end = text.find('}', at);
        if (end != std::string::npos) return Reference{start, end + 1, name, text.substr(at + 2, end - at - 2)};
    }
    return std::nullopt;
}

bool can_start(const fs::path& program) {
    std::error_code failure;
    return program.is_absolute() && fs::is_regular_file(program, failure) && access(program.c_str(), X_OK) == 0;
}

}  // namespace

std::vector<std::string> references(const std::string& text) {
    std::vector<std::string> names;
    for (auto found = next_reference(text, 0); found; found = next_reference(text, found->end)) {
        if (std::find(names.begin(), names.end(), found->name) == names.end()) names.push_back(found->name);
    }
    return names;
}

std::string resolve(const std::string& text, const std::string& server) {
    std::string filled;
    size_t from = 0;
    for (auto found = next_reference(text, 0); found; found = next_reference(text, from)) {
        filled += text.substr(from, found->start - from);
        const char* value = std::getenv(found->name.c_str());
        if (value && (*value || !found->fallback)) filled += value;
        else if (found->fallback) filled += *found->fallback;
        else throw Error(server + " needs the environment variable " + found->name + ", which isn't set.");
        from = found->end;
    }
    return filled + text.substr(from);
}

McpServer resolved(const McpServer& server) {
    McpServer ready = server;
    ready.endpoint = resolve(server.endpoint, server.name);
    ready.executable = resolve(server.executable, server.name);
    for (std::string& argument : ready.arguments) argument = resolve(argument, server.name);
    for (auto& [name, value] : ready.headers) value = resolve(value, server.name);
    for (auto& [name, value] : ready.env) value = resolve(value, server.name);
    return ready;
}

Environment parse_environment(const std::string& text) {
    Environment variables;
    for (const std::string& line : split(replace_all(text, "\r", "\n"), '\n', false)) {
        if (!trim(line).empty()) add_variable(variables, trim(line));
    }
    return variables;
}

void add_variable(Environment& variables, const std::string& line) {
    const size_t equals = line.find('=');
    if (equals == std::string::npos || equals == 0) throw Error("Write each variable as NAME=value.");
    variables[trim(line.substr(0, equals))] = trim(line.substr(equals + 1));
}

std::string variable_names(const McpServer& server) {
    std::vector<std::string> names;
    for (const auto& [name, value] : server.env) names.push_back(name);
    return join(names, ", ");
}

void validate_environment(const McpServer& server) {
    for (const auto& [name, value] : server.env) {
        if (name.empty() || std::any_of(name.begin(), name.end(), [](unsigned char c) { return c <= ' ' || c == '=' || c == 0x7f; })) throw Error("\"" + name + "\" is not a name for an environment variable.");
        if (value.find('\0') != std::string::npos || value.size() > 32000) throw Error("The value of " + name + " can't be used in an environment variable.");
    }
    if (server.env.size() > 64) throw Error(server.name + " has more than 64 environment variables.");
}

std::string environment_key(const McpServer& server) {
    std::string key;
    for (const auto& [name, value] : server.env) key += "\x1e" + name + "=" + value;
    return key;
}

std::optional<std::string> find_program(const std::string& given, const std::string& project) {
    const std::string name = trim(given);
    if (name.empty()) return std::nullopt;
    if (name.find('/') != std::string::npos) return can_start(name) ? std::optional(name) : std::nullopt;
    const std::string inside = project.empty() ? "" : (fs::path(project).lexically_normal() / "").string();
    const char* path = std::getenv("PATH");
    for (const std::string& folder : split(path ? path : "", ':', false)) {
        const fs::path program = (fs::path(folder) / name).lexically_normal();
        if (can_start(program) && (inside.empty() || !starts_with(program.string(), inside))) return program.string();
    }
    return std::nullopt;
}

std::string require_program(const std::string& name) {
    if (const auto program = find_program(name)) return *program;
    std::error_code failure;
    if (!fs::exists(name, failure) && references(name).empty()) throw Error(name + " was not found on this computer.");
    return name;
}

std::vector<std::string> command_words(const std::string& line) {
    std::vector<std::string> words;
    std::string word;
    bool any = false;
    char quote = 0;
    for (size_t i = 0; i < line.size(); i++) {
        const char c = line[i];
        if (c == '\\' && quote != '\'' && i + 1 < line.size() && (!quote || line[i + 1] == '"' || line[i + 1] == '\\')) {
            word += line[++i];
            any = true;
        } else if (quote ? c == quote : c == '"' || c == '\'') {
            quote = quote ? 0 : c;
            any = true;
        } else if (!quote && std::isspace(static_cast<unsigned char>(c))) {
            if (any) words.push_back(word);
            word.clear();
            any = false;
        } else {
            word += c;
            any = true;
        }
    }
    if (any) words.push_back(word);
    return words;
}

McpServer typed(const std::vector<std::string>& words) {
    const Error usage("Use /mcp add NAME http://127.0.0.1:PORT/mcp, or /mcp add NAME [--env NAME=VALUE] PROGRAM [ARGS].");
    McpServer server;
    if (!words.empty()) server.name = words[0];
    size_t at = 1;
    for (; at < words.size() && starts_with(words[at], "-"); at++) {
        if (words[at] == "--") { at++; break; }
        if ((words[at] == "--env" || words[at] == "-e") && at + 1 < words.size()) add_variable(server.env, words[++at]);
        else if (starts_with(words[at], "--env=")) add_variable(server.env, words[at].substr(6));
        else throw usage;
    }
    if (at >= words.size()) throw usage;
    if (words[at].find("://") != std::string::npos) {
        if (!server.env.empty() || at + 1 != words.size()) throw usage;
        server.endpoint = words[at];
        return server;
    }
    server.executable = require_program(words[at]);
    server.arguments.assign(words.begin() + static_cast<std::ptrdiff_t>(at) + 1, words.end());
    return server;
}

}  // namespace mason::mcp
