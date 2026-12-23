// What goes back and forth with an MCP server, whichever way it is reached (docs/design/review-fixes.md §20): replies to
// Mason's requests, and between them the server's own requests and notifications.
#pragma once
#include "util.hpp"

namespace mason::mcp {

/// The most one message may hold. A server may send any number of them.
constexpr size_t kMessageLimit = 1024 * 1024;

/// A server answered one request with an error. The server goes on.
struct AnswerError : Error {
    AnswerError(const std::string& server, const json& error);
    std::vector<std::string> versions;  ///< The versions of MCP the error names: its list, or else what its words say.
};
/// The program had ended before it could take a request in, so the request can go to a new one.
struct EndedError : Error {
    using Error::Error;
};
Error too_large(const std::string& server);

/// One message as text. An id of 0 makes it a notification.
std::string message_text(const std::string& method, const json& parameters, int id);
/// The messages in a piece of text: one, or several in an array (2025-03-26). Text that is no message, such as a line a
/// server printed for people, gives none.
std::vector<json> read_messages(const std::string& text);
/// Whether the message answers this request of Mason's. A request of the server's may carry the same number, so a message
/// with a method never does.
bool answers(const json& message, int id);
/// What an answer holds. An error the server answered with is thrown: it is about this one request.
json result_of(const json& answer, const std::string& server);
/// What Mason says to a request of the server's own: it is still there (ping), and it offers nothing else. Nothing for a
/// notification.
std::optional<std::string> reply_to(const json& message);
/// Whether a message that was cut at the limit is an answer, from its beginning.
bool starts_answer(const std::string& beginning);

/// Agrees on a version with a server that has just been reached. `agreed` hears it before anything else is sent.
void greet(const std::function<json(const std::string& method, const json& parameters, int id)>& send, const std::function<void(const std::string& version)>& agreed = nullptr);

/// Cuts what a server writes into lines. A line longer than one message may be is handed over cut at the limit, and the
/// rest of it is passed over.
class Lines {
public:
    void add(const char* data, size_t count, const std::function<void(const std::string& text, bool cut)>& take);
    /// What came after the last line break.
    void rest(const std::function<void(const std::string& text, bool cut)>& take);

private:
    std::string line_;
    bool cut_ = false;
};

}  // namespace mason::mcp
