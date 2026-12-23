// How large a prompt is (docs/design/review-fixes.md §9): about what the next one takes while a conversation is being
// shortened, and what a model server says about one it turned down.
#pragma once
#include <exception>
#include <optional>

#include "model.hpp"

namespace mason::prompt_size {

/// About how many tokens the messages from `from` to `to` take: four characters a token, or two and a half when they may be
/// `dense`; a picture counts as a thousand tokens.
long long tokens(const std::vector<ChatMessage>& messages, size_t from, size_t to, bool dense = false);
/// About what the tool definitions take.
long long tool_tokens(const std::vector<ToolSpec>& tools);

/// What a server said when a prompt was longer than its context, as far as it named the sizes. 0: it did not.
struct Refusal {
    int prompt = 0, window = 0;
};
/// Reads such an answer from what the model client threw; nothing for any other error. llama.cpp names both sizes, most
/// others say them in words.
std::optional<Refusal> refusal(const std::exception& error);
/// Takes in what a refusal says. `prompt_tokens` becomes a count with which the next prompt is as large as the server found
/// it. Returns the size of the context: the one the server named, else `window`, else (it is 0) what the last accepted
/// prompt took or half of what was turned down.
int learn(const Refusal& refusal, int& prompt_tokens, const std::vector<ChatMessage>& messages, int window);

/// About what the next prompt takes: the server's last count and what came after it. Without a count everything that is sent
/// is reckoned, the tools too. A server that never `counts` can't put that right, so it is taken at three bytes a token.
int next(int counted, const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, bool counts);

/// About what a prompt takes while a conversation is being shortened. A server's count tells how many tokens this
/// conversation takes for its length. What came after it is reckoned with the most that code, figures and lists usually
/// take, so that the prompt fits.
class Measure {
public:
    /// `counted` is the server's count of a prompt with these tools and all messages but the newest `since`; 0 when no
    /// server counted yet.
    Measure(const std::vector<ChatMessage>& messages, const std::vector<ToolSpec>& tools, int counted, size_t since);
    int operator()(const std::vector<ChatMessage>& messages) const;
    /// The same with what came after the count reckoned as in `next`: for what the model must not miss as long as it may fit.
    /// The server turns the prompt down when it does not.
    int usual(const std::vector<ChatMessage>& messages) const;

private:
    int reckon(const std::vector<ChatMessage>& messages, bool dense) const;

    double rate_ = 1;
    long long tools_ = 0;
    size_t since_ = 0;
};
/// How many of the newest messages the last accepted prompt did not hold: the model's last reply and what followed it.
size_t since_last_reply(const std::vector<ChatMessage>& messages);

}  // namespace mason::prompt_size
