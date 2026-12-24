#include "visible.hpp"
#include "util.hpp"

#include <cstdio>

namespace mason::visible {

namespace {

/// The bytes of the character that starts here; 0 when they are no UTF-8.
size_t length_at(const std::string& text, size_t at) {
    const auto byte = [&](size_t index) { return index < text.size() ? static_cast<unsigned char>(text[index]) : 0u; };
    const unsigned first = byte(at), second = byte(at + 1);
    const auto follows = [&](size_t index) { return (byte(index) & 0xc0) == 0x80; };
    if (first < 0x80) return 1;
    if (first < 0xc2) return 0;
    if (first < 0xe0) return follows(at + 1) ? 2 : 0;
    if (first < 0xf0) return follows(at + 1) && follows(at + 2) && !(first == 0xe0 && second < 0xa0) && !(first == 0xed && second >= 0xa0) ? 3 : 0;
    if (first < 0xf5) return follows(at + 1) && follows(at + 2) && follows(at + 3) && !(first == 0xf0 && second < 0x90) && !(first == 0xf4 && second >= 0x90) ? 4 : 0;
    return 0;
}

std::string named(unsigned code) {
    char name[16];
    std::snprintf(name, sizeof name, "<U+%04X>", code);
    return name;
}

constexpr unsigned kBroken = 0xfffd;

/// The text with what `sign` gives for each character a terminal acts on and each mark that turns text around.
template <typename Sign>
std::string replaced(const std::string& given, const Sign& sign) {
    std::string shown;
    size_t from = 0;
    const auto show = [&](size_t at, size_t bytes, unsigned code) {
        shown.append(given, from, at - from);
        shown += sign(code);
        from = at + bytes;
    };
    for (size_t i = 0; i < given.size();) {
        const auto c = static_cast<unsigned char>(given[i]);
        if ((c >= ' ' && c < 0x7f) || c == '\n' || c == '\t' || (c == '\r' && i + 1 < given.size() && given[i + 1] == '\n')) {
            i++;
            continue;
        }
        const size_t bytes = length_at(given, i);
        if (bytes < 2) {
            show(i, 1, bytes ? c : kBroken);
            i++;
            continue;
        }
        const unsigned second = static_cast<unsigned char>(given[i + 1]), third = bytes > 2 ? static_cast<unsigned char>(given[i + 2]) : 0;
        if (bytes == 2 && c == 0xc2 && second < 0xa0) show(i, 2, second);
        else if (bytes == 3 && c == 0xe2 && second == 0x80 && third >= 0xaa && third <= 0xae) show(i, 3, 0x2000 + (third & 0x3f));
        else if (bytes == 3 && c == 0xe2 && second == 0x81 && third >= 0xa6 && third <= 0xa9) show(i, 3, 0x2040 + (third & 0x3f));
        i += bytes;
    }
    if (from == 0) return given;
    shown.append(given, from, std::string::npos);
    return shown;
}

}  // namespace

std::string text(const std::string& given) {
    return replaced(given, [](unsigned code) -> std::string {
        if (code == kBroken) return "\xef\xbf\xbd";  // no character at all
        // The signs for the control characters stand in their order from U+2400; the one for delete is U+2421.
        return code < 0x80 ? std::string("\xe2\x90") + static_cast<char>(0x80 + (code == 0x7f ? 0x21 : code)) : named(code);
    });
}

std::string json(const std::string& given) {
    return replaced(given, [](unsigned code) -> std::string {
        char escape[16];
        std::snprintf(escape, sizeof escape, "\\u%04x", code);
        return escape;
    });
}

std::string line(const std::string& given) { return replace_all(replace_all(replace_all(text(given), "\r\n", "␊"), "\n", "␊"), "\t", " "); }

std::string part(const std::string& given, size_t most) {
    const size_t length = given.size() <= most ? 0 : utf8_length(given);
    if (length <= most) return given;
    return utf8_prefix(given, most) + "\n… " + std::to_string(length - most) + (length - most == 1 ? " more character" : " more characters");
}

std::string print(const std::string& given, const std::string& mark) {
    const std::string shown = text(given);
    size_t at = shown.find(mark + "[");
    if (at == std::string::npos) return shown;
    std::string printed;
    size_t from = 0;
    for (; at != std::string::npos; at = shown.find(mark + "[", at + mark.size())) {
        const size_t end = shown.find_first_not_of("0123456789;", at + mark.size() + 1);
        if (end == std::string::npos || shown[end] != 'm') continue;
        printed.append(shown, from, at - from);
        printed += '\x1b';
        from = at + mark.size();
    }
    printed.append(shown, from, std::string::npos);
    return printed;
}

}  // namespace mason::visible
