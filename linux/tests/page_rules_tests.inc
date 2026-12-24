// What a page of the project may load while Mason shows it: from this computer only (docs/design/design-tools.md §6).
#include "preview.hpp"

#ifdef MASON_HAVE_WEBKIT
std::string webkit_refuses(const std::string& rules, const std::string& folder);
#endif

void test_page_rules() {
    const json rules = json::parse(preview::kLoopbackOnly, nullptr, false);
    CHECK(rules.is_array() && rules.size() > 1);
    CHECK(rules[0]["trigger"]["url-filter"] == ".*" && rules[0]["action"]["type"] == "block");
    for (const json& rule : rules) {
        // WebKit refuses the whole list for one filter it doesn't take, and then nothing is blocked at all.
        const std::string filter = rule["trigger"]["url-filter"];
        std::string plain;
        for (size_t i = 0; i < filter.size(); i++) {
            CHECK(static_cast<unsigned char>(filter[i]) < 0x80);
            if (filter[i] != '\\') { plain += filter[i]; continue; }
            i++;
            CHECK(i < filter.size() && !std::isalnum(static_cast<unsigned char>(filter[i])));  // no classes, no word boundaries, no references
        }
        CHECK(plain.find('|') == std::string::npos && plain.find('{') == std::string::npos && plain.find("(?") == std::string::npos);
        CHECK(plain.find('^', 1) == std::string::npos && plain.find('$') >= plain.size() - 1);
    }
    // The last rule that fits an address decides.
    const auto loads = [&](const std::string& address) {
        bool open = true;
        for (const json& rule : rules) {
            if (rx::regex_search(address, rx::regex(rule["trigger"]["url-filter"].get<std::string>(), rx::regex::icase))) open = rule["action"]["type"] != "block";
        }
        return open;
    };
    for (const char* own : {"http://127.0.0.1:3000/", "http://localhost/index.html", "https://localhost:8443/a.js", "http://[::1]:8080/x?y", "ws://127.0.0.1:5173/", "wss://localhost:1/", "data:image/png;base64,AA", "blob:http://127.0.0.1:1/x", "about:blank"}) CHECK(loads(own));
    for (const char* other : {"https://example.com/?q=secret", "http://127.0.0.1.evil.example/", "http://localhost.evil.example:80/", "http://localhost:80@evil.example/", "http://localhost@evil.example/", "wss://evil.example/", "https://evil.example/http://127.0.0.1/", "ftp://127.0.0.1/", "http://192.168.1.10/"}) CHECK(!loads(other));
    // And where the views go: the pages of this computer, whatever an address looks like at its start.
    for (const char* own : {"http://127.0.0.1", "http://127.0.0.1:3000/", "http://localhost/index.html", "http://localhost:5173?x", "http://[::1]:8080/x@y", "http://localhost/a@b", "about:blank"}) CHECK(preview::loopback(own));
    for (const char* other : {"http://localhost:80@evil.example/", "http://localhost@evil.example/", "http://127.0.0.1:x@evil.example", "http://127.0.0.1.evil.example/", "http://localhost.evil.example:80/", "http://127.0.0.10/", "https://example.com/", "file:///etc/passwd", "about:config", "http://", ""}) CHECK(!preview::loopback(other));
#ifdef MASON_HAVE_WEBKIT
    // And the WebKit of this computer takes them.
    Sandbox box;
    CHECK(webkit_refuses(preview::kLoopbackOnly, (box.base / "rules").string()).empty());
    CHECK(!webkit_refuses(R"([{"trigger":{"url-filter":"^(about|data):"},"action":{"type":"block"}}])", (box.base / "rules").string()).empty());
#endif
}
