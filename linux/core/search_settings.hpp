// Where web_search sends searches (docs/design/search-providers.md): one computer-wide choice shared by Coding, Chat
// and `mason`. The choice is `web-search.json` in Mason's data folder; API keys are `web-search-keys.json` beside it,
// created 0600 like MCP sign-ins, and never appear in the choice file, the model's context, logs or error text.
#pragma once
#include "util.hpp"

namespace mason::search_settings {

constexpr const char* kDuckDuckGo = "duckduckgo";
constexpr const char* kSearxng = "searxng";
constexpr const char* kBrave = "brave";
constexpr const char* kTavily = "tavily";

/// The words shared by every platform (§6).
constexpr const char* kIntro = "Where web_search sends searches, in Coding, Chat and mason. Pages opened from the results still ask per site.";
constexpr const char* kFooter = "Your search words go to the provider you choose. Mason never switches to another one on its own.";
constexpr const char* kTestQuery = "mason agent";
/// Said when a typed SearXNG address is not one.
constexpr const char* kBadAddress = "Give the SearXNG address as http://host:port, for example http://localhost:8888.";

struct Choice {
    std::string provider = kDuckDuckGo;
    std::string searxng;  ///< Kept when another provider is chosen.
};

/// The four providers in the order Settings shows them.
const std::vector<std::string>& providers();
bool known(const std::string& provider);
/// "DuckDuckGo", "SearXNG", "Brave Search", "Tavily".
std::string name(const std::string& provider);
/// The provider's line from §1.
std::string note(const std::string& provider);
bool needs_key(const std::string& provider);
/// Where to get a key, and the link's words ("Get a Brave Search key"); empty for providers without a key.
std::string key_link(const std::string& provider);
std::string key_link_text(const std::string& provider);

/// The choice; a missing or unreadable file, or an unknown provider, is DuckDuckGo.
Choice load(const fs::path& home);
/// Says that the choice, or the key it needs, can't be read; empty when it can. Nothing is searched for then: the words
/// would go to a provider the user did not choose.
std::string problem(const fs::path& home);
/// Written atomically. Refused while the saved choice can't be read (docs/design/review-fixes.md §26); so are the keys.
void save(const fs::path& home, const Choice& choice);
/// The choice to change; throws when it can't be read.
Choice to_change(const fs::path& home);

/// The saved key for `provider`, or "" when there is none.
std::string key(const fs::path& home, const std::string& provider);
/// Saves (an empty key removes) the key in `web-search-keys.json`, mode 0600.
void save_key(const fs::path& home, const std::string& provider, const std::string& key);
void remove_key(const fs::path& home, const std::string& provider);
fs::path keys_path(const fs::path& home);

/// A SearXNG address as saved: http:// or https://, a host, an optional port and path prefix, no user name, password,
/// query or fragment; the trailing slash dropped. Nothing when the address is not one.
std::optional<std::string> searxng_address(const std::string& typed);

/// One line for `/search`: "DuckDuckGo", "SearXNG · http://localhost:8888", "Brave Search · key saved" or
/// "Tavily · no key".
std::string summary(const fs::path& home);

}  // namespace mason::search_settings
