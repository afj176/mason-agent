#include "ignore.hpp"

namespace mason {

namespace {

/// A gitignore glob as a regular expression over a path relative to the rule's folder.
std::string to_regex(const std::string& glob) {
    std::string out;
    for (size_t i = 0; i < glob.size(); i++) {
        const char c = glob[i];
        if (c == '*') {
            if (i + 1 < glob.size() && glob[i + 1] == '*') {
                const bool slash_after = i + 2 < glob.size() && glob[i + 2] == '/';
                const bool at_start = i == 0 || glob[i - 1] == '/';
                if (at_start && slash_after) { out += "(?:.*/)?"; i += 2; }
                else { out += ".*"; i += 1; }
            } else {
                out += "[^/]*";
            }
        } else if (c == '?') {
            out += "[^/]";
        } else if (c == '[') {
            const size_t close = glob.find(']', i + 1);
            if (close == std::string::npos) { out += "\\["; continue; }
            std::string inside = glob.substr(i + 1, close - i - 1);
            if (!inside.empty() && inside[0] == '!') inside[0] = '^';
            out += "[" + inside + "]";
            i = close;
        } else if (c == '\\' && i + 1 < glob.size()) {
            out += "\\";
            out += glob[++i];
        } else if (std::string(".^$|()+{}").find(c) != std::string::npos) {
            out += "\\";
            out += c;
        } else {
            out += c;
        }
    }
    return out;
}

std::string read_or_empty(const fs::path& file) {
    std::error_code failure;
    if (!fs::is_regular_file(file, failure)) return "";
    try {
        return read_file(file);
    } catch (const std::exception&) {
        return "";
    }
}

/// core.excludesFile from the user's git configuration, else git's default ($XDG_CONFIG_HOME/git/ignore).
fs::path global_excludes() {
    const std::string home = home_dir();
    for (const fs::path& config : {fs::path(home) / ".gitconfig", fs::path(std::getenv("XDG_CONFIG_HOME") ? std::getenv("XDG_CONFIG_HOME") : home + "/.config") / "git" / "config"}) {
        bool core = false;
        for (const std::string& raw : split(read_or_empty(config), '\n')) {
            const std::string line = trim(raw);
            if (starts_with(line, "[")) core = to_lower(line) == "[core]";
            else if (core && starts_with(to_lower(line), "excludesfile")) {
                const size_t equals = line.find('=');
                if (equals == std::string::npos) continue;
                std::string value = trim(line.substr(equals + 1));
                if (value.size() >= 2 && value.front() == '"' && value.back() == '"') value = value.substr(1, value.size() - 2);
                if (starts_with(value, "~/")) value = home + value.substr(1);
                return value;
            }
        }
    }
    const char* xdg = std::getenv("XDG_CONFIG_HOME");
    return fs::path(xdg && *xdg ? xdg : home + "/.config") / "git" / "ignore";
}

bool matches(const IgnoreRules::Rule& rule, const std::string& relative, bool directory) {
    if (rule.directory_only && !directory) return false;
    std::string subject = relative;
    if (!rule.base.empty()) {
        if (!starts_with(relative, rule.base + "/")) return false;
        subject = relative.substr(rule.base.size() + 1);
    }
    if (!rule.anchored) {
        const size_t slash = subject.rfind('/');
        if (slash != std::string::npos) subject = subject.substr(slash + 1);
    }
    return rx::regex_match(subject, rule.match);
}

}  // namespace

std::vector<IgnoreRules::Rule> IgnoreRules::parse(const std::string& text, const std::string& base) {
    std::vector<Rule> rules;
    for (std::string line : split(text, '\n')) {
        if (!line.empty() && line.back() == '\r') line.pop_back();
        // Trailing spaces go unless escaped.
        while (!line.empty() && line.back() == ' ' && !(line.size() > 1 && line[line.size() - 2] == '\\')) line.pop_back();
        if (line.empty() || line[0] == '#') continue;
        Rule rule;
        rule.base = base;
        if (line[0] == '!') { rule.negate = true; line.erase(0, 1); }
        else if (line[0] == '\\' && line.size() > 1 && (line[1] == '#' || line[1] == '!')) line.erase(0, 1);
        if (!line.empty() && line.back() == '/') { rule.directory_only = true; line.pop_back(); }
        if (line.empty()) continue;
        if (line.find('/') != std::string::npos) rule.anchored = true;
        if (line[0] == '/') line.erase(0, 1);
        if (starts_with(line, "**/")) rule.anchored = true;
        try {
            rule.match = rx::regex(to_regex(line));
        } catch (const rx::regex_error&) {
            continue;
        }
        rules.push_back(std::move(rule));
    }
    return rules;
}

IgnoreRules::IgnoreRules(const std::string& root) : root_(root) {
    for (const fs::path& file : {global_excludes(), fs::path(root) / ".git" / "info" / "exclude"}) {
        const std::vector<Rule> read = parse(read_or_empty(file), "");
        global_.insert(global_.end(), read.begin(), read.end());
    }
}

const std::vector<IgnoreRules::Rule>& IgnoreRules::rules_in(const std::string& folder) const {
    std::lock_guard<std::mutex> guard(lock_);
    auto found = folders_.find(folder);
    if (found != folders_.end()) return found->second;
    const fs::path where = folder.empty() ? fs::path(root_) : fs::path(root_) / folder;
    std::vector<Rule> rules = parse(read_or_empty(where / ".gitignore"), folder);
    // .masonignore comes after .gitignore, so it can add to it and take things out of it.
    const std::vector<Rule> mason = parse(read_or_empty(where / ".masonignore"), folder);
    rules.insert(rules.end(), mason.begin(), mason.end());
    return folders_.emplace(folder, std::move(rules)).first->second;
}

bool IgnoreRules::holds_rules(const std::string& path) {
    const std::string name = path.substr(path.rfind('/') + 1);
    return name == ".gitignore" || name == ".masonignore";
}

bool IgnoreRules::ignored_here(const std::string& relative, bool directory) const {
    std::optional<bool> decided;
    for (const Rule& rule : global_) {
        if (matches(rule, relative, directory)) decided = !rule.negate;
    }
    // Each folder from the project down to the path's own; deeper files win.
    std::vector<std::string> folders = {""};
    const std::vector<std::string> parts = split(relative, '/', false);
    std::string walked;
    for (size_t i = 0; i + 1 < parts.size(); i++) {
        walked += (walked.empty() ? "" : "/") + parts[i];
        folders.push_back(walked);
    }
    for (const std::string& folder : folders) {
        for (const Rule& rule : rules_in(folder)) {
            if (matches(rule, relative, directory)) decided = !rule.negate;
        }
    }
    return decided.value_or(false);
}

bool IgnoreRules::ignored(const std::string& relative, bool directory) const {
    const std::vector<std::string> parts = split(relative, '/', false);
    std::string walked;
    for (size_t i = 0; i < parts.size(); i++) {
        walked += (walked.empty() ? "" : "/") + parts[i];
        const bool last = i + 1 == parts.size();
        if (ignored_here(walked, last ? directory : true)) return true;
    }
    return false;
}

}  // namespace mason
