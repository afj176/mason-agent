// What is typed and not sent, and messages that wait for a model (docs/design/review-fixes.md §18 and §25). Every
// session and every chat has a message box of its own: what is typed in one never shows in another, and a message goes
// where it was typed, whatever is open by then.
#pragma once
#include <functional>
#include <map>
#include <optional>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "chat.hpp"
#include "session.hpp"

namespace mason {

class Agent;

namespace message_box {

/// The name of a chat's box; a session's is the session's id.
std::string of_chat(const std::string& id);
bool is_chat(const std::string& box);
/// The id of the session or chat that has this box.
std::string id_of(const std::string& box);

struct Message {
    std::string text;
    std::vector<std::pair<std::string, std::string>> pictures = {};  ///< In a session: each picture's name and data.
    std::vector<ChatAttachment> files = {};                         ///< In a chat.
};

/// What the app starts in a session in place of a request: variants of a page.
using Work = std::function<void(Agent&, Session&, const CancelToken&)>;

/// A message on its way into a session or a chat, which need not be the one in view.
struct Outgoing {
    std::string box;
    Message message;
    Work work = nullptr;
};

/// What is typed and attached in each box.
class Drafts {
public:
    Message& operator[](const std::string& box) { return typed_[box]; }
    /// Whether anything is typed or attached there.
    bool has(const std::string& box) const;
    /// A message that was not sent goes back to the box it came from, in front of what was typed there since.
    void put_back(const std::string& box, const Message& message);
    /// The same for a message on its way. The words of a button (Continue, variants) are not text of the user's: they
    /// don't go in the box, and the button is still there.
    void put_back(const Outgoing& message);
    /// What is typed goes along when another project is picked for a session that has not started.
    void move(const std::string& from, const std::string& to);
    /// A session or chat that is deleted takes its box with it.
    void forget(const std::string& box) { typed_.erase(box); }
    const std::map<std::string, Message>& all() const { return typed_; }

private:
    std::map<std::string, Message> typed_;
};

/// The messages sent while a model loads, oldest first.
class Waiting {
public:
    /// More typed for the same box goes with the message that waits there already; a command stays one of its own.
    void hold(Outgoing message);
    bool holds(const std::string& box) const;
    /// The next message to send, which no longer waits: one request runs at a time, and one chat is answered at a time.
    std::optional<Outgoing> next(bool chat);
    void forget(const std::string& box);
    /// The load failed or was cancelled: every message goes back where it was typed. With `box`, only what waits there.
    void give_back(Drafts& drafts, const std::optional<std::string>& box = std::nullopt);
    /// A message that was taken to be sent and could not go, as when its session is open in another mason: it goes back
    /// where it was typed, in front of what else waits for that box, and the next box has its turn.
    void give_back(Drafts& drafts, const Outgoing& message);
    const std::vector<Outgoing>& all() const { return waiting_; }

private:
    std::vector<Outgoing> waiting_;
};

/// What drafts.json keeps while Mason is closed: the text in every box, with what still waits for a model in front of it.
/// Attachments are not in it: a picture can be megabytes.
std::string saved(const Drafts& drafts, const Waiting& held);
/// Reads that back, for the sessions and chats that are still there.
Drafts read(const std::string& saved, const std::set<std::string>& boxes);
/// The same from the file. One that can't be read is put aside, so what was typed is not written over.
Drafts load(const fs::path& file, const std::set<std::string>& boxes);

/// Whether a chat has the message that was sent. One it refused, or that could not be saved, goes back to the box.
bool took(const ChatConversation& before, const ChatConversation* after);
/// The same for a session, which had `turns` requests before: one that could not begin is not in it. A button's words are
/// never missed.
bool took(const Outgoing& message, size_t turns, const Session& after);
/// The line over a chat's box: why the last message is back in it (`problem`), else what the model does not read of the
/// conversation. A question that got no answer says so in the conversation itself.
std::string over_chat(const ChatConversation& chat, const std::string& problem);

/// Said instead of sending while the request of another session runs, or the answer in another chat is written.
std::string busy(const std::string& title);
std::string chat_busy(const std::string& title);
/// The line above a box whose message waits for a model.
inline constexpr const char* kForModel = "Your message will send when the model is ready.";
/// The same while a model is ready and the request of another session goes first, or the answer in another chat.
std::string after_request(const std::string& title);
inline constexpr const char* kAfterAnswer = "Your message will send after the answer in another chat.";

}  // namespace message_box
}  // namespace mason
