#include "asks.hpp"

#include <algorithm>
#include <set>

namespace mason::asks {

namespace {

/// A whole number from a JSON number or a string of digits; nothing otherwise.
std::optional<int> whole(const json& value) {
    if (value.is_number_integer()) return value.get<int>();
    if (value.is_number_float()) {
        const double number = value.get<double>();
        if (number == static_cast<double>(static_cast<int>(number))) return static_cast<int>(number);
        return std::nullopt;
    }
    if (value.is_string()) {
        const std::string digits = trim(value.get<std::string>());
        if (!digits.empty() && digits.size() <= 3 && digits.find_first_not_of("0123456789") == std::string::npos) return std::stoi(digits);
    }
    return std::nullopt;
}

bool present(const json& arguments, const char* key) { return arguments.is_object() && arguments.contains(key) && !arguments[key].is_null(); }

struct AccessAnswer {
    const char* answer;
    const char* detail;
    std::optional<access_tools::Level> level;
};

const std::vector<AccessAnswer>& access_answers() {
    static const std::vector<AccessAnswer> list = {
        {"Edit files", "still asks before commands", access_tools::Level::Edits},
        {"Ask before changes", "you OK each one", access_tools::Level::Ask},
        {"Auto", "sandboxed to this project", access_tools::Level::Auto},
        {"Stay in Plan", "describe it instead", std::nullopt},
    };
    return list;
}

}  // namespace

OpenAsk question(const json& arguments) {
    OpenAsk ask;
    ask.text = trim(present(arguments, "question") && arguments["question"].is_string() ? arguments["question"].get<std::string>() : "");
    if (ask.text.empty() || utf8_length(ask.text) > kMaxQuestion) throw Error("ask_user needs a question of up to 2,000 characters.");
    const char* rule = "options must be 2–4 short answers, each a nonblank string of at most 80 characters, with no two the same.";
    if (present(arguments, "options")) {
        const json& options = arguments["options"];
        if (!options.is_array() || options.size() < kMinOptions || options.size() > kMaxOptions) throw Error(std::string("ask_user ") + rule);
        std::set<std::string> seen;
        for (const json& option : options) {
            const std::string answer = option.is_string() ? trim(option.get<std::string>()) : "";
            if (answer.empty() || utf8_length(answer) > kMaxOption || !seen.insert(to_lower(answer)).second) throw Error(std::string("ask_user ") + rule);
            ask.options.push_back(answer);
        }
    }
    if (present(arguments, "recommended")) {
        if (ask.options.empty()) throw Error("ask_user's recommended only goes with options: give the options, or leave recommended out.");
        const std::optional<int> number = whole(arguments["recommended"]);
        if (!number || *number < 1 || *number > static_cast<int>(ask.options.size())) {
            throw Error("ask_user's recommended is the 1-based number of one of the options, from 1 to " + std::to_string(ask.options.size()) + ".");
        }
        ask.recommended = *number;
    }
    return ask;
}

OpenAsk access(const json& arguments) {
    OpenAsk ask;
    ask.kind = "access";
    ask.text = trim(present(arguments, "reason") && arguments["reason"].is_string() ? arguments["reason"].get<std::string>() : "");
    if (ask.text.empty() || utf8_length(ask.text) > kMaxReason) throw Error("request_access needs a reason of up to 300 characters: what the request needs to change and why.");
    return ask;
}

std::vector<Row> rows(const OpenAsk& ask) {
    std::vector<Row> list;
    if (ask.access()) {
        for (size_t i = 0; i < access_answers().size(); i++) list.push_back({access_answers()[i].answer, access_answers()[i].detail, i == 0});
        return list;
    }
    for (size_t i = 0; i < ask.options.size(); i++) list.push_back({ask.options[i], "", static_cast<int>(i) + 1 == ask.recommended});
    return list;
}

std::string title(const OpenAsk& ask) {
    if (ask.access()) return kAccessTitle;
    const std::string line = trim(ask.text);
    return !line.empty() && utf8_length(line) <= kTitleLength && line.find('\n') == std::string::npos ? line : "Mason is asking";
}

std::string hint(const OpenAsk& ask) {
    const std::string range = "1–" + std::to_string(rows(ask).size()) + " or Enter";
    return ask.access() ? range + " · sets the access chip" : range;
}

int first_highlight(const OpenAsk& ask) {
    const std::vector<Row> list = rows(ask);
    for (size_t i = 0; i < list.size(); i++) {
        if (list[i].recommended) return static_cast<int>(i);
    }
    return 0;
}

std::optional<Picked> pick(const OpenAsk& ask, int number) {
    const std::vector<Row> list = rows(ask);
    if (number < 1 || number > static_cast<int>(list.size())) return std::nullopt;
    if (!ask.access()) return Picked{list[static_cast<size_t>(number - 1)].answer, std::nullopt};
    const AccessAnswer& answer = access_answers()[static_cast<size_t>(number - 1)];
    if (!answer.level) return Picked{kStayInPlan, std::nullopt};
    return Picked{std::string("Access is now ") + access_tools::choice(*answer.level).name + ". Go ahead.", answer.level};
}

Picked reply(const OpenAsk& ask, const std::string& typed) {
    const std::string text = trim(typed);
    if (!text.empty() && text.size() <= 2 && text.find_first_not_of("0123456789") == std::string::npos) {
        if (const std::optional<Picked> picked = pick(ask, std::stoi(text))) return *picked;
    }
    return Picked{typed, std::nullopt};
}

}  // namespace mason::asks
