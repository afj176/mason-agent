#include "mcp_messages.hpp"
#include "mcp.hpp"

#include <algorithm>
#include <regex>

namespace mason::mcp {

namespace {

/// The versions Mason goes on with when a server answers with one, newest first. 2026-07-28 is not among them: it has no
/// initialize, and servers that speak it still answer the older handshake.
const std::vector<std::string>& versions() {
    static const std::vector<std::string> known = {kProtocolVersion, "2025-06-18", "2025-03-26", "2024-11-05"};
    return known;
}

/// What an error says.
std::string said(const json& error) {
    if (error.is_string()) return trim(error.get<std::string>());
    return error.is_object() && error.contains("message") && error["message"].is_string() ? trim(error["message"].get<std::string>()) : "";
}

}  // namespace

AnswerError::AnswerError(const std::string& server, const json& error)
    : Error(said(error).empty() ? server + " answered with an error." : server + " answered with an error: " + said(error)) {
    if (error.is_object() && error.contains("data") && error["data"].is_object() && error["data"].contains("supported") && error["data"]["supported"].is_array()) {
        for (const json& version : error["data"]["supported"]) {
            if (version.is_string()) versions.push_back(version.get<std::string>());
        }
        return;
    }
    const std::string text = said(error);
    if (!contains_ci(text, "version") && !contains_ci(text, "protocol")) return;
    static const std::regex pattern(R"(\b20\d\d-\d\d-\d\d\b)");
    for (std::sregex_iterator match(text.begin(), text.end(), pattern), end; match != end; ++match) {
        if (std::find(versions.begin(), versions.end(), match->str()) == versions.end()) versions.push_back(match->str());
    }
}

Error too_large(const std::string& server) { return Error("The reply from " + server + " is larger than 1 MiB."); }

std::string message_text(const std::string& method, const json& parameters, int id) {
    json message = {{"jsonrpc", "2.0"}, {"method", method}, {"params", parameters}};
    if (id) message["id"] = id;
    return message.dump();
}

std::vector<json> read_messages(const std::string& text) {
    const json parsed = json::parse(text, nullptr, false);
    if (parsed.is_object()) return {parsed};
    std::vector<json> messages;
    if (parsed.is_array()) std::copy_if(parsed.begin(), parsed.end(), std::back_inserter(messages), [](const json& item) { return item.is_object(); });
    return messages;
}

bool answers(const json& message, int id) { return !message.contains("method") && message.contains("id") && message["id"].is_number_integer() && message["id"] == id; }

json result_of(const json& answer, const std::string& server) {
    if (answer.contains("error") && !answer["error"].is_null()) throw AnswerError(server, answer["error"]);
    if (!answer.contains("result")) throw Error(server + " sent an answer without a result.");
    return answer["result"];
}

std::optional<std::string> reply_to(const json& message) {
    if (!message.contains("method") || !message.contains("id") || !(message["id"].is_number() || message["id"].is_string())) return std::nullopt;
    json reply = {{"jsonrpc", "2.0"}, {"id", message["id"]}};
    if (message["method"] == "ping") reply["result"] = json::object();
    else reply["error"] = {{"code", -32601}, {"message", "Mason does not offer this."}};
    return reply.dump();
}

bool starts_answer(const std::string& beginning) {
    const size_t first = beginning.find_first_not_of(" \t");
    if (first == std::string::npos || (beginning[first] != '{' && beginning[first] != '[')) return false;
    int depth = 0;
    for (size_t i = first; i < beginning.size(); i++) {
        const char c = beginning[i];
        if (c == '{' || c == '[') depth++;
        else if (c == '}' || c == ']') depth--;
        if (c != '"') continue;
        const size_t from = i + 1;
        for (i++; i < beginning.size() && beginning[i] != '"'; i++) {
            if (beginning[i] == '\\') i++;
        }
        // A name of the message itself: a string directly inside it, before a colon.
        const size_t next = depth == 1 && i < beginning.size() ? beginning.find_first_not_of(" \t", i + 1) : std::string::npos;
        if (next == std::string::npos || beginning[next] != ':') continue;
        const std::string name = beginning.substr(from, i - from);
        if (name == "method") return false;
        if (name == "result" || name == "error") return true;
    }
    return true;
}

void greet(const std::function<json(const std::string&, const json&, int)>& send, const std::function<void(const std::string&)>& agreed) {
    std::string offer = versions().front(), answered;
    while (true) {
        try {
            const json hello = send("initialize", {{"protocolVersion", offer}, {"capabilities", json::object()}, {"clientInfo", {{"name", "Mason Agent"}, {"version", "2.0"}}}}, 1);
            answered = hello.is_object() && hello.contains("protocolVersion") && hello["protocolVersion"].is_string() ? hello["protocolVersion"].get<std::string>() : "";
        } catch (const AnswerError& refused) {
            // Some servers refuse instead of answering with the version they know.
            std::vector<std::string> others = refused.versions;
            others.erase(std::remove(others.begin(), others.end(), offer), others.end());
            if (others.empty()) throw;
            const auto known = std::find_first_of(versions().begin(), versions().end(), others.begin(), others.end());
            if (offer == versions().front() && known != versions().end()) {
                offer = *known;
                continue;
            }
            answered = join(others, ", ");
        }
        break;
    }
    if (std::find(versions().begin(), versions().end(), answered) == versions().end()) {
        throw Error("This server speaks a version of MCP that Mason doesn't know" + (answered.empty() ? std::string(".") : " (" + answered + ")."));
    }
    if (agreed) agreed(answered);
    send("notifications/initialized", json::object(), 0);
}

void Lines::add(const char* data, size_t count, const std::function<void(const std::string&, bool)>& take) {
    const char *from = data, *const end = data + count;
    while (from < end) {
        const char* stop = std::find(from, end, '\n');
        const size_t length = static_cast<size_t>(stop - from), room = kMessageLimit - line_.size();
        cut_ = cut_ || length > room;
        line_.append(from, std::min(length, room));
        if (stop == end) return;
        rest(take);
        from = stop + 1;
    }
}

void Lines::rest(const std::function<void(const std::string&, bool)>& take) {
    std::string text;
    text.swap(line_);
    const bool cut = cut_;
    cut_ = false;
    if (!text.empty() && text.back() == '\r') text.pop_back();
    take(text, cut);
}

}  // namespace mason::mcp
