// What the model of a chat reads (docs/design/review-fixes.md §25). A long conversation is shortened for the model and goes
// on; every message stays in the conversation the user sees.
#pragma once
#include <functional>
#include <map>
#include <optional>
#include <string>
#include <utility>
#include <vector>

#include "chat.hpp"
#include "prompt_size.hpp"

namespace mason {

/// Keeps a long conversation within the model's context while its last message is answered. The older messages become a
/// summary with the user's own words beside it, written in one request at most for each message sent. When that is not
/// enough the oldest messages are left out, so a message that fits by itself is always sent. Nothing is removed from the
/// conversation.
class ChatContext {
public:
    /// What the user is told when a message went without all that was said before it.
    static constexpr const char* kFillsMost = "This message fills most of the context, so it was sent without the earlier ones. They stay in the conversation.";
    static constexpr const char* kDidNotFit = "The earlier messages did not fit beside this one, so it was sent without them. They stay in the conversation.";
    static constexpr const char* kSomeDidNotFit = "Some earlier messages did not fit beside this one, so it was sent without them. They stay in the conversation.";
    static constexpr const char* kNoSummary = "The model wrote no summary of the older messages, so it got only what you wrote in them. They stay in the conversation.";
    /// Why a message was not sent.
    static constexpr const char* kTooLong = "This message does not fit the model's context, even without the earlier ones. Shorten it or its attachments, or load a larger context. Nothing was removed.";
    static constexpr const char* kTooLongWithLimit = "This message does not fit the model's context, even without the earlier ones. Shorten it or its attachments, leave the answer's length to the server, or load a larger context. Nothing was removed.";
    /// The longest message a chat takes, in bytes, and with kUnknownMessages what is sent at most to a server that does not
    /// say how large its context is.
    static constexpr size_t kMostText = 4 * 1024 * 1024;
    static constexpr size_t kUnknownMessages = 400;

    /// `event` hears of a summary being written and of what is left out, as a run's viewers do. It may be empty.
    ChatContext(ChatConversation& chat, ChatModel& model, const std::vector<ToolSpec>& tools, std::function<void(const AgentEvent&)> event, CancelToken cancel);

    /// A question that was stopped has no answer. The next message joins it, so turns keep alternating. One too long to be
    /// sent with the new message stays as it is, or it would stop every later message too. Returns whether they were joined.
    bool join();
    /// Chooses what is sent for the message that was just added, and writes a summary of the older ones when the
    /// conversation would take three quarters of the context. A full context is an error when the chat may not be shortened.
    void prepare();
    /// The messages for the model.
    std::vector<ChatMessage> request() const;
    /// The most tokens the answer to `request` may take: as many as the chat allows, or what the prompt leaves of the
    /// context when that is less. 0: the server decides.
    int answer_limit() const;
    /// Takes in the server's count of the prompt that was just answered.
    void counted(int tokens);
    /// The server refused the prompt as larger than its context. The message is prepared once more with the server's own
    /// measure; when that is refused too, it goes without the earlier ones. A prompt that fits beside a shorter answer is
    /// asked again as it is. Returns why it cannot be sent at all, or an empty text when it is to be asked again.
    std::string refused(const prompt_size::Refusal& refusal);
    /// The server takes no tools, so they need no room.
    void without_tools() { tools_ = 0; }
    /// A tool's result as the model reads it: at most half of what the prompt and the answer leave.
    std::string result(const std::string& tool, const std::string& text) const;

    /// The user's own words in the messages before `through`, oldest first, up to this many characters. The newest have
    /// room first.
    static std::vector<std::string> words(const std::vector<ChatMessage>& messages, size_t through, size_t letters);

private:
    std::string plan();
    std::string known_summary(const std::vector<size_t>& starts);
    std::string unmeasured(const std::vector<size_t>& starts);
    int measured();
    void send_from(size_t from, bool remembers);
    void send_alone();
    std::vector<size_t> exchanges() const;
    bool stands(const std::vector<size_t>& starts) const;
    const ChatSummary* remembered() const;
    long long estimate(size_t from, const ChatSummary* summary) const;
    std::map<size_t, const std::string*> thoughts(size_t from) const;
    void drop_thinking(size_t current);
    int size(size_t from, const ChatSummary* summary) const;
    int answer_room() const;
    bool fits(long long tokens) const;
    bool under(long long tokens, int percent) const;
    std::string summarize(size_t first, size_t through, const std::string& prior, int longest);
    void begin(const std::string& label);
    void note(const std::string& text);
    void tell(AgentEvent::Kind kind, const std::string& text, const std::string& state = "");

    ChatConversation& chat_;
    ChatModel& model_;
    std::function<void(const AgentEvent&)> event_;
    CancelToken cancel_;
    /// The model's context in tokens; 0 when nobody said.
    int window_ = 0;
    /// Whether the model's template keeps what it thought in earlier answers. Nothing of it is sent otherwise.
    bool keeps_ = false;
    /// About what the tool definitions take.
    long long tools_ = 0;
    /// The first message sent after the instructions, and whether the summary goes before it.
    size_t from_ = 1;
    bool remembers_ = false;
    /// How the server's count of the last prompt compares with Mason's estimate of it.
    double scale_ = 1;
    /// Whether a summary was asked for already, and how often the server found the prompt too long.
    bool asked_ = false;
    int refusals_ = 0;
    /// The two messages `join` made one of.
    std::optional<std::pair<ChatMessage, ChatMessage>> joined_;
    /// The row in the answer that says what Mason is at.
    std::string row_;
};

}  // namespace mason
