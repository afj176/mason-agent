#include "prompt_size.hpp"

#include <algorithm>

#include "harness.hpp"
#include "numbers.hpp"
#include "rx.hpp"

namespace mason::prompt_size {

long long tokens(const std::vector<ChatMessage>& messages, size_t from, size_t to, bool dense) {
    long long sum = 0;
    for (size_t index = from; index < to; index++) {
        const ChatMessage& message = messages[index];
        long long letters = static_cast<long long>(message.content.size() + message.reasoning.size());
        for (const ToolCall& call : message.tool_calls) letters += static_cast<long long>(call.name.size() + call.arguments.size());
        sum += (dense ? letters * 2 / 5 : letters / 4) + static_cast<long long>(message.images.size()) * 1000;
    }
    return sum;
}

long long tool_tokens(const std::vector<ToolSpec>& tools) {
    long long letters = 0;
    for (const ToolSpec& tool : tools) letters += static_cast<long long>(tool.name.size() + tool.description.size() + tool.parameters.dump().size());
    return letters / 4;
}

namespace {

/// A size as servers write it: "65536" or "65,536".
int size_in(std::string text) {
    std::erase(text, ',');
    return whole_number(text).value_or(0);
}

int size_of(const json& fields, const char* name) {
    const auto found = fields.find(name);
    return found != fields.end() && found->is_number_integer() ? static_cast<int>(std::clamp<long long>(found->get<long long>(), 0, 1 << 30)) : 0;
}

}  // namespace

std::optional<Refusal> refusal(const std::exception& error) {
    // Most servers answer with an error of HTTP; some start the reply and say it there.
    std::string answer;
    if (const auto* failure = dynamic_cast<const ModelUnavailable*>(&error)) {
        if (failure->status < 400 || failure->status == 429) return std::nullopt;
        answer = failure->answer.empty() ? failure->what() : failure->answer;
    } else if (starts_with(error.what(), "The model server reported: ")) {
        answer = error.what();
    } else {
        return std::nullopt;
    }
    const std::string said = to_lower(answer);
    const auto says = [&](std::initializer_list<const char*> words) {
        return std::any_of(words.begin(), words.end(), [&](const char* word) { return said.find(word) != std::string::npos; });
    };
    if (!says({"context", "maximum model length", "maximum allowed length", "max_seq_len"})) return std::nullopt;
    if (!says({"exceed", "maximum", "overflow", "too long", "too large", "longer than", "greater than", "length of only"})) return std::nullopt;

    Refusal refusal;
    if (const json object = json::parse(answer, nullptr, false); object.is_object()) {
        const auto inner = object.find("error");
        const json& fields = inner != object.end() && inner->is_object() ? *inner : object;
        refusal.prompt = size_of(fields, "n_prompt_tokens");
        refusal.window = size_of(fields, "n_ctx");
    }
    static const rx::regex named(R"((context (size|length|window)|model length|allowed length|max_seq_len)[^0-9]{0,40}([0-9][0-9,]*))");
    rx::smatch match;
    if (refusal.window == 0 && rx::regex_search(said, match, named)) refusal.window = size_in(match.str(3));
    if (refusal.window < 256) refusal.window = 0;
    // A server that wants room for the answer too says what each takes: "(39,000 in the messages, 1,000 in the completion)".
    static const rx::regex prompt(R"(([0-9][0-9,]*) (input tokens|prompt tokens|tokens (from|in) the (input|messages|prompt)|in (the|your) (input|messages|prompt)))");
    if (refusal.prompt == 0 && refusal.window > 0 && rx::regex_search(said, match, prompt)) refusal.prompt = size_in(match.str(1));
    // Otherwise it is the largest number of tokens the server names beside its context's.
    if (refusal.prompt == 0 && refusal.window > 0) {
        static const rx::regex counted(R"(([0-9][0-9,]*) (input |prompt )?tokens)");
        for (auto at = said.cbegin(); rx::regex_search(at, said.cend(), match, counted); at = match.suffix().first) {
            if (const int size = size_in(match.str(1)); size > refusal.window) refusal.prompt = std::max(refusal.prompt, size);
        }
    }
    return refusal;
}

int learn(const Refusal& refusal, int& prompt_tokens, const std::vector<ChatMessage>& messages, int window) {
    const int asked = refusal.prompt > 0 ? refusal.prompt : compaction::next_prompt(prompt_tokens, messages);
    const int known = refusal.window > 0 ? refusal.window : window > 0 ? window : std::max({1, asked / 2, prompt_tokens});
    // next_prompt adds the newest messages to the count by their size.
    const int newest = compaction::next_prompt(1, messages) - 1;
    prompt_tokens = std::max(1, std::max(asked, known) - newest);
    return known;
}

Measure::Measure(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, int counted, size_t since) {
    tools_ = tool_tokens(tools);
    if (counted <= 0) return;
    since_ = std::min(since, messages.size());
    rate_ = static_cast<double>(counted) / static_cast<double>(std::max<long long>(1, tokens(messages, 0, messages.size() - since_) + tools_));
}

int Measure::operator()(const std::vector<ChatMessage>& messages) const { return reckon(messages, true); }
int Measure::usual(const std::vector<ChatMessage>& messages) const { return reckon(messages, false); }

int Measure::reckon(const std::vector<ChatMessage>& messages, bool dense) const {
    const size_t newer = messages.size() - std::min(since_, messages.size());
    const double before = static_cast<double>(tokens(messages, 0, newer) + tools_) * rate_;
    const double usual = static_cast<double>(tokens(messages, newer, messages.size()));
    const double after = dense ? std::max(usual * rate_, static_cast<double>(tokens(messages, newer, messages.size(), true))) : usual;
    return static_cast<int>(std::min(before + after, 1e9));
}

int next(int counted, const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, bool counts) {
    if (counted > 0) return compaction::next_prompt(counted, messages);
    const long long all = compaction::next_prompt(0, messages) + tool_tokens(tools);
    return static_cast<int>(std::min<long long>(counts ? all : all * 4 / 3, 1 << 30));
}

size_t since_last_reply(const std::vector<ChatMessage>& messages) {
    const auto reply = std::find_if(messages.rbegin(), messages.rend(), [](const ChatMessage& message) { return message.role == "assistant"; });
    return reply == messages.rend() ? messages.size() : static_cast<size_t>(reply - messages.rbegin()) + 1;
}

}  // namespace mason::prompt_size
