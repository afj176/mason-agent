#include "numbers.hpp"

#include <charconv>
#include <cmath>

namespace mason {

std::optional<int> whole_number(const std::string& text) {
    int value = 0;
    const char* const end = text.data() + text.size();
    const auto [stopped, problem] = std::from_chars(text.data(), end, value);
    if (problem != std::errc() || stopped != end) return std::nullopt;
    return value;
}

std::optional<double> decimal_number(const std::string& text) {
    size_t at = text.find_first_not_of(" \t\r\n\f\v");
    if (at == std::string::npos) return std::nullopt;
    if (text[at] == '+' && at + 1 < text.size() && text[at + 1] != '-') at++;
    double value = 0;
    const auto [stopped, problem] = std::from_chars(text.data() + at, text.data() + text.size(), value);
    if (problem != std::errc() || !std::isfinite(value)) return std::nullopt;
    return value;
}

std::string fixed_text(double value, int places) {
    // The largest double has 309 digits before its point.
    char buffer[400];
    const auto [end, problem] = std::to_chars(buffer, buffer + sizeof buffer, value, std::chars_format::fixed, places < 0 ? 0 : places > 60 ? 60 : places);
    return problem == std::errc() ? std::string(buffer, end) : std::string();
}

std::string decimal_text(double value, int places) {
    std::string text = fixed_text(value, places);
    if (text.find('.') != std::string::npos) {
        while (text.back() == '0') text.pop_back();
        if (text.back() == '.') text.pop_back();
    }
    return text == "-0" ? "0" : text;
}

std::string grouped_text(long long value) {
    std::string text = std::to_string(value);
    const size_t first = value < 0 ? 1 : 0;
    for (size_t at = text.size(); at > first + 3;) text.insert(at -= 3, ",");
    return text;
}

}  // namespace mason
