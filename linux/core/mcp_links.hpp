// The two ways an MCP server is reached: as a program Mason starts, or by its address.
#pragma once
#include "mcp_messages.hpp"
#include "mcp.hpp"

#include <atomic>
#include <future>
#include <mutex>
#include <sys/types.h>

namespace mason::mcp {

/// A server started as a program: one JSON message per line on its standard input and output. It stays running for the
/// session (docs/design/harness-parity.md §11). Only its end, or a broken stream, is the end of it: not an error it
/// answers with, and not a request it takes too long over (docs/design/review-fixes.md §20).
class ProgramLink {
public:
    /// Starts the program; it says hello in the background. `server` has its references filled in.
    explicit ProgramLink(const McpServer& server);
    ~ProgramLink();
    ProgramLink(const ProgramLink&) = delete;
    ProgramLink& operator=(const ProgramLink&) = delete;

    /// Waits until the program has answered for the first time. It goes on starting when the wait is over, so trying
    /// again a little later finds it running.
    void wait_ready(double seconds, const CancelToken& cancel);
    /// Whether the next request may go to this program. One that has said nothing since a request was given up, not even
    /// to the question whether it is still there, hangs and is started again. Only for the one whose turn it is.
    bool alive();
    /// Whether it is known to have ended.
    bool over() const { return over_; }
    /// Sends one message. With an id it waits for that answer and returns its result; id 0 is a notification.
    json send(const std::string& method, const json& parameters, int id, double seconds, const CancelToken& cancel);

    /// Held while one caller's requests go through: they are answered in turn.
    std::timed_mutex turn;

private:
    bool write(const std::string& line, double seconds);
    /// Waits up to `milliseconds` for something to read and takes it in. False when the program has closed its output.
    bool read(int milliseconds);
    void take(const std::string& text, bool cut);
    void stop();

    const std::string name_;
    pid_t child_ = -1;
    int to_child_ = -1, from_child_ = -1;
    Lines lines_;
    int wanted_ = 0;  ///< the request whose answer is waited for
    std::optional<json> answer_;
    bool answer_too_large_ = false, silent_ = false;
    std::atomic<bool> over_ = false;
    CancelToken leaving_ = make_cancel();
    std::shared_future<void> ready_;
};

/// A server reached by its address (MCP's Streamable HTTP): each message is a POST, answered with JSON or with a stream
/// of events. The server may close that stream before it has answered and go on when it is asked for again
/// (MCP 2025-11-25), and it may send its own requests in between (docs/design/review-fixes.md §20).
class HttpLink {
public:
    HttpLink(const McpServer& server, const CancelToken& cancel);
    /// Ends the session with the server.
    ~HttpLink();
    HttpLink(const HttpLink&) = delete;
    HttpLink& operator=(const HttpLink&) = delete;

    /// Says hello; to be called first.
    void open();
    json send(const std::string& method, const json& parameters, int id);

private:
    struct Heard;
    StreamEnd ask(const std::string& verb, const std::string& body, int id, double seconds, Heard& heard);
    std::vector<std::string> headers(const std::string& verb) const;

    const McpServer server_;
    const CancelToken cancel_;
    bool signs_in_ = false;
    std::string session_, version_, farewell_;
    std::optional<std::string> bearer_;
    std::vector<std::thread> told_;
    CancelToken leaving_ = make_cancel();
};

}  // namespace mason::mcp
