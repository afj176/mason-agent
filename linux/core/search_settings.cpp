#include "search_settings.hpp"
#include "saved_file.hpp"

#include <algorithm>

#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>

namespace mason::search_settings {

namespace {

fs::path choice_path(const fs::path& home) { return home / "web-search.json"; }

constexpr const char* kSettings = "The web search settings";
constexpr const char* kKeys = "The saved web search keys";

Choice choice_from(const json& given) {
    Choice choice;
    const json saved = saved_file::object(given);
    if (const std::string provider = saved.value("provider", ""); known(provider)) choice.provider = provider;
    choice.searxng = saved.value("searxng", "");
    return choice;
}

void write_keys(const fs::path& home, const json& keys) {
    const fs::path file = keys_path(home);
    if (file.has_parent_path()) fs::create_directories(file.parent_path());
    const std::string text = keys.dump(1);
    // Created 0600 from the start, as MCP sign-ins: a key is never readable by others, not even for a moment.
    const fs::path temporary = file.string() + "." + new_id().substr(0, 8) + ".tmp";
    const int fd = ::open(temporary.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    if (fd < 0) throw Error("The key could not be saved.");
    const ssize_t written = ::write(fd, text.data(), text.size());
    ::close(fd);
    std::error_code failure;
    if (written != static_cast<ssize_t>(text.size())) {
        fs::remove(temporary, failure);
        throw Error("The key could not be saved.");
    }
    fs::rename(temporary, file, failure);
    if (failure) {
        std::error_code ignored;
        fs::remove(temporary, ignored);
        throw Error("The key could not be saved.");
    }
    ::chmod(file.c_str(), 0600);
}

}  // namespace

const std::vector<std::string>& providers() {
    static const std::vector<std::string> list = {kDuckDuckGo, kSearxng, kBrave, kTavily};
    return list;
}

bool known(const std::string& provider) {
    const auto& list = providers();
    return std::find(list.begin(), list.end(), provider) != list.end();
}

std::string name(const std::string& provider) {
    if (provider == kSearxng) return "SearXNG";
    if (provider == kBrave) return "Brave Search";
    if (provider == kTavily) return "Tavily";
    return "DuckDuckGo";
}

std::string note(const std::string& provider) {
    if (provider == kSearxng) return "Free and private: your own metasearch server. Its JSON output must be switched on.";
    if (provider == kBrave) return "Brave's own index. Free monthly credit, then paid per search.";
    if (provider == kTavily) return "Made for AI agents. 1,000 searches a month free, no card.";
    return "Free, no key. Often refuses automated searches.";
}

bool needs_key(const std::string& provider) { return provider == kBrave || provider == kTavily; }

std::string key_link(const std::string& provider) {
    if (provider == kBrave) return "https://brave.com/search/api/";
    if (provider == kTavily) return "https://app.tavily.com/";
    return "";
}

std::string key_link_text(const std::string& provider) { return needs_key(provider) ? "Get a " + name(provider) + " key" : ""; }

Choice load(const fs::path& home) { return saved_file::read_or_nothing(choice_path(home), choice_from); }

Choice to_change(const fs::path& home) { return saved_file::to_change(choice_path(home), kSettings, choice_from); }

std::string problem(const fs::path& home) {
    const std::string choice = saved_file::problem(choice_path(home), kSettings, choice_from);
    return choice.empty() && needs_key(load(home).provider) ? saved_file::problem(keys_path(home), kKeys, saved_file::object) : choice;
}

void save(const fs::path& home, const Choice& choice) {
    json saved = {{"provider", known(choice.provider) ? choice.provider : std::string(kDuckDuckGo)}};
    if (!choice.searxng.empty()) saved["searxng"] = choice.searxng;
    saved_file::write(choice_path(home), saved.dump(), kSettings, choice_from);
}

fs::path keys_path(const fs::path& home) { return home / "web-search-keys.json"; }

std::string key(const fs::path& home, const std::string& provider) {
    if (!needs_key(provider)) return "";
    const json keys = saved_file::read_or_nothing(keys_path(home), saved_file::object);
    return keys.contains(provider) && keys[provider].is_string() ? trim(keys[provider].get<std::string>()) : "";
}

void save_key(const fs::path& home, const std::string& provider, const std::string& value) {
    if (!needs_key(provider)) return;
    json keys = saved_file::to_change(keys_path(home), kKeys, saved_file::object);
    const std::string kept = trim(value);
    if (kept.empty()) keys.erase(provider);
    else keys[provider] = kept;
    write_keys(home, keys);
}

void remove_key(const fs::path& home, const std::string& provider) { save_key(home, provider, ""); }

std::optional<std::string> searxng_address(const std::string& typed) {
    std::string text = trim(typed);
    const size_t colon = text.find("://");
    if (colon == std::string::npos) return std::nullopt;
    const std::string scheme = to_lower(text.substr(0, colon));
    if (scheme != "http" && scheme != "https") return std::nullopt;
    if (text.find_first_of("?#") != std::string::npos) return std::nullopt;
    const size_t slash = text.find('/', colon + 3);
    const std::string authority = text.substr(colon + 3, slash == std::string::npos ? std::string::npos : slash - colon - 3);
    if (authority.empty() || authority.find('@') != std::string::npos || authority.find_first_of(" \t") != std::string::npos) return std::nullopt;
    std::string host = authority, port;
    if (host.front() == '[') {
        const size_t close = host.find(']');
        if (close == std::string::npos || close < 2) return std::nullopt;
        if (close + 1 < host.size()) {
            if (host[close + 1] != ':') return std::nullopt;
            port = host.substr(close + 2);
        }
    } else {
        const size_t at = host.rfind(':');
        if (at != std::string::npos) {
            port = host.substr(at + 1);
            host = host.substr(0, at);
        }
        if (host.empty() || host.find(':') != std::string::npos) return std::nullopt;
    }
    if (authority.find(':') != std::string::npos && authority.back() != ']') {
        if (port.empty() || port.size() > 5 || port.find_first_not_of("0123456789") != std::string::npos || std::stoi(port) == 0 || std::stoi(port) > 65535) return std::nullopt;
    }
    std::string path = slash == std::string::npos ? "" : text.substr(slash);
    while (!path.empty() && path.back() == '/') path.pop_back();
    return scheme + "://" + to_lower(authority) + path;
}

std::string summary(const fs::path& home) {
    if (const std::string unread = problem(home); !unread.empty()) return unread;
    const Choice choice = load(home);
    const std::string shown = name(choice.provider);
    if (choice.provider == kSearxng) return shown + " · " + (choice.searxng.empty() ? std::string("no address") : choice.searxng);
    if (needs_key(choice.provider)) return shown + " · " + (key(home, choice.provider).empty() ? "no key" : "key saved");
    return shown;
}

}  // namespace mason::search_settings
