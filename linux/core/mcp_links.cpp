#include "mcp_links.hpp"
#include "mcp_oauth.hpp"

#include <algorithm>
#include <chrono>
#include <csignal>
#include <fcntl.h>
#include <poll.h>
#include <sys/wait.h>
#include <unistd.h>

extern char** environ;

namespace mason::mcp {

namespace {

using Clock = std::chrono::steady_clock;
Clock::time_point after(double seconds) { return Clock::now() + std::chrono::milliseconds(static_cast<long long>(seconds * 1000)); }
double seconds_to(Clock::time_point moment) { return std::chrono::duration<double>(moment - Clock::now()).count(); }

/// Holds SIGPIPE back in this thread: writing to a program that has gone fails, and does not end Mason.
class HoldPipeSignal {
public:
    HoldPipeSignal() {
        sigemptyset(&pipe_);
        sigaddset(&pipe_, SIGPIPE);
        pthread_sigmask(SIG_BLOCK, &pipe_, &before_);
    }
    ~HoldPipeSignal() {
        const timespec none{0, 0};
        while (sigtimedwait(&pipe_, nullptr, &none) > 0) {
        }
        pthread_sigmask(SIG_SETMASK, &before_, nullptr);
    }

private:
    sigset_t pipe_, before_;
};

/// What a server program finds in its environment: Mason's own, without the variables that would change what it loads,
/// and the registration's.
std::vector<std::string> environment_for(const McpServer& server) {
    std::map<std::string, std::string> variables;
    for (char** variable = environ; variable && *variable; variable++) {
        const std::string entry = *variable;
        if (const size_t equals = entry.find('='); equals != std::string::npos) variables[entry.substr(0, equals)] = entry.substr(equals + 1);
    }
    for (const char* name : {"NODE_OPTIONS", "NODE_PATH", "PYTHONPATH", "PYTHONHOME"}) variables.erase(name);
    // npx looks for node, which lies next to it, on PATH. The folder may not be there when Mason was started from the desktop.
    const std::string folder = fs::path(server.executable).parent_path().string();
    std::string& path = variables["PATH"];
    const std::vector<std::string> folders = split(path, ':', false);
    if (std::find(folders.begin(), folders.end(), folder) == folders.end()) path += (path.empty() ? "" : ":") + folder;
    for (const auto& [name, value] : server.env) variables[name] = value;
    std::vector<std::string> entries;
    for (const auto& [name, value] : variables) entries.push_back(name + "=" + value);
    return entries;
}

std::vector<char*> pointers(std::vector<std::string>& texts) {
    std::vector<char*> found;
    for (std::string& text : texts) found.push_back(text.data());
    found.push_back(nullptr);
    return found;
}

}  // namespace

// ---- a program ---------------------------------------------------------------------------------------------------

ProgramLink::ProgramLink(const McpServer& server) : name_(server.name) {
    int in[2], out[2];
    if (pipe2(in, O_CLOEXEC) != 0) throw Error(name_ + " could not be started.");
    if (pipe2(out, O_CLOEXEC) != 0) { close(in[0]); close(in[1]); throw Error(name_ + " could not be started."); }
    std::vector<std::string> arguments = {server.executable}, environment = environment_for(server);
    arguments.insert(arguments.end(), server.arguments.begin(), server.arguments.end());
    const std::vector<char*> argv = pointers(arguments), envp = pointers(environment);
    const std::string folder = fs::path(server.executable).parent_path().string();
    child_ = fork();
    if (child_ < 0) { close(in[0]); close(in[1]); close(out[0]); close(out[1]); throw Error(name_ + " could not be started."); }
    if (child_ == 0) {
        setsid();
        dup2(in[0], STDIN_FILENO);
        dup2(out[1], STDOUT_FILENO);
        const int null = open("/dev/null", O_WRONLY);
        if (null >= 0) dup2(null, STDERR_FILENO);
        if (chdir(folder.c_str()) != 0) _exit(126);
        execve(server.executable.c_str(), argv.data(), envp.data());
        _exit(127);
    }
    close(in[0]);
    close(out[1]);
    to_child_ = in[1];
    from_child_ = out[0];
    fcntl(to_child_, F_SETFL, O_NONBLOCK);
    // npx and uvx may have to download a server before it gives its first answer.
    ready_ = std::async(std::launch::async, [this, limit = std::max(120.0, server.timeout_seconds)] {
        try {
            greet([&](const std::string& method, const json& parameters, int id) { return send(method, parameters, id, limit, leaving_); });
        } catch (...) {
            over_ = true;
            stop();
            throw;
        }
    }).share();
}

ProgramLink::~ProgramLink() {
    leaving_->store(true);
    ready_.wait();
    stop();
    if (from_child_ >= 0) close(from_child_);
}

/// Ends the program and everything it started.
void ProgramLink::stop() {
    if (to_child_ >= 0) close(to_child_);  // a well-behaved server exits when its input ends
    to_child_ = -1;
    if (child_ <= 0) return;
    // It is looked at without being taken off the system's list, so its number still names its group when that is ended.
    for (int waited = 0; waited < 25; waited++) {
        siginfo_t ended{};
        if (waitid(P_PID, static_cast<id_t>(child_), &ended, WEXITED | WNOHANG | WNOWAIT) != 0 || ended.si_pid != 0) break;
        usleep(10 * 1000);
    }
    kill(-child_, SIGKILL);
    waitpid(child_, nullptr, 0);
    child_ = -1;
}

void ProgramLink::wait_ready(double seconds, const CancelToken& cancel) {
    const auto deadline = after(seconds);
    while (ready_.wait_for(std::chrono::milliseconds(50)) != std::future_status::ready) {
        check_cancel(cancel);
        if (seconds_to(deadline) <= 0) throw Error(name_ + " is still starting. Try again in a moment.");
    }
    ready_.get();
}

bool ProgramLink::alive() {
    if (over_) return false;
    // What it wrote since the last request: its own requests are answered, and anything at all shows that it is there.
    for (bool more = true; more && !over_;) {
        pollfd wait{from_child_, POLLIN, 0};
        more = poll(&wait, 1, 0) > 0;
        if (more && !read(0)) over_ = true;
    }
    siginfo_t ended{};
    if (waitid(P_PID, static_cast<id_t>(child_), &ended, WEXITED | WNOHANG | WNOWAIT) == 0 && ended.si_pid != 0) over_ = true;
    if (silent_) over_ = true;
    return !over_;
}

bool ProgramLink::write(const std::string& line, double seconds) {
    const HoldPipeSignal held;
    const auto deadline = after(seconds);
    size_t written = 0;
    while (written < line.size()) {
        const ssize_t count = ::write(to_child_, line.data() + written, line.size() - written);
        if (count > 0) {
            written += static_cast<size_t>(count);
        } else if (count < 0 && errno == EAGAIN && seconds_to(deadline) > 0) {
            pollfd wait{to_child_, POLLOUT, 0};
            poll(&wait, 1, 100);
        } else if (count >= 0 || errno != EINTR) {
            return false;
        }
    }
    return true;
}

bool ProgramLink::read(int milliseconds) {
    pollfd wait{from_child_, POLLIN, 0};
    if (poll(&wait, 1, milliseconds) <= 0) return true;
    char data[8192];
    const ssize_t count = ::read(from_child_, data, sizeof data);
    if (count < 0 && errno == EINTR) return true;
    if (count <= 0) return false;
    silent_ = false;
    lines_.add(data, static_cast<size_t>(count), [this](const std::string& text, bool cut) { take(text, cut); });
    return true;
}

void ProgramLink::take(const std::string& text, bool cut) {
    if (cut) {
        if (wanted_ && starts_answer(text)) answer_too_large_ = true;
        return;
    }
    for (const json& message : read_messages(text)) {
        if (const auto reply = reply_to(message)) write(*reply + "\n", 5);
        else if (wanted_ && answers(message, wanted_)) answer_ = message;
    }
}

json ProgramLink::send(const std::string& method, const json& parameters, int id, double seconds, const CancelToken& cancel) {
    const std::string line = message_text(method, parameters, id) + "\n", stopped = name_ + " stopped before answering " + method + ".";
    if (line.size() > 32768) throw Error("The request to " + name_ + " is larger than 32 KiB.");
    wanted_ = id;
    answer_.reset();
    answer_too_large_ = false;
    if (!write(line, seconds)) { over_ = true; throw EndedError(stopped); }
    if (!id) return nullptr;
    const auto deadline = after(seconds);
    while (!answer_ && !answer_too_large_) {
        const bool cancelled = is_cancelled(cancel);
        const double left = seconds_to(deadline);
        if (cancelled || left <= 0) {
            wanted_ = 0;
            // The program is told that nobody waits any more, and asked whether it is still there.
            if (method != "initialize") {
                silent_ = true;
                write(message_text("notifications/cancelled", {{"requestId", id}, {"reason", cancelled ? "Stopped by the user." : "Took too long."}}, 0) + "\n" + message_text("ping", json::object(), id + 1000000) + "\n", 1);
            }
            check_cancel(cancel);
            throw Error(name_ + " did not answer " + method + " within " + std::to_string(static_cast<int>(seconds)) + " seconds.");
        }
        if (!read(static_cast<int>(std::min(left * 1000 + 1, 200.0)))) { over_ = true; throw Error(stopped); }
    }
    wanted_ = 0;
    if (answer_too_large_) throw too_large(name_);
    return result_of(*answer_, name_);
}

// ---- an address --------------------------------------------------------------------------------------------------

/// What has come back for one request so far.
struct HttpLink::Heard {
    long status = 0;
    std::map<std::string, std::string> headers;
    std::string body;  ///< a reply that is no stream
    Lines lines;       ///< a stream, line by line
    std::string data;  ///< the event being read
    bool cut = false;
    std::string last;  ///< the last event that had a number
    int pause = 1000;  ///< how long the server asks to wait before it is asked again, in milliseconds
    std::optional<json> answer;

    bool good() const { return status >= 200 && status < 300; }
    bool streams() const {
        const auto type = headers.find("content-type");
        return good() && type != headers.end() && starts_with(to_lower(type->second), "text/event-stream");
    }
};

HttpLink::HttpLink(const McpServer& server, const CancelToken& cancel) : server_(server), cancel_(cancel) {
    // OAuth (harness-parity.md §11): a token from an earlier sign-in goes with every request; a 401 starts the sign-in once.
    signs_in_ = !server.token_home.empty() && std::none_of(server.headers.begin(), server.headers.end(), [](const auto& header) { return to_lower(header.first) == "authorization"; });
}

HttpLink::~HttpLink() {
    // Stop does not wait long for a server that says nothing.
    const double patience = is_cancelled(cancel_) ? 1 : 5;
    if (is_cancelled(cancel_)) leaving_->store(true);
    for (std::thread& thread : told_) thread.join();
    try {
        if (!farewell_.empty()) http_send("POST", server_.endpoint, headers("POST"), farewell_, patience, kMessageLimit);
        if (!session_.empty()) http_send("DELETE", server_.endpoint, headers("DELETE"), "", patience, kMessageLimit);
    } catch (const std::exception&) {
    }
}

std::vector<std::string> HttpLink::headers(const std::string& verb) const {
    std::vector<std::string> sent;
    if (verb == "POST") sent = {"Content-Type: application/json", "Accept: application/json, text/event-stream"};
    else sent = {"Accept: text/event-stream"};
    for (const auto& [header, value] : server_.headers) sent.push_back(header + ": " + value);
    if (bearer_) sent.push_back("Authorization: Bearer " + *bearer_);
    if (!session_.empty()) sent.push_back("Mcp-Session-Id: " + session_);
    if (!version_.empty()) sent.push_back("MCP-Protocol-Version: " + version_);
    return sent;
}

void HttpLink::open() {
    if (signs_in_) bearer_ = oauth::access_token(server_.token_home, server_.endpoint);
    greet([this](const std::string& method, const json& parameters, int id) { return send(method, parameters, id); }, [this](const std::string& version) { version_ = version; });
}

StreamEnd HttpLink::ask(const std::string& verb, const std::string& body, int id, double seconds, Heard& heard) {
    auto event = [&] {
        std::string text;
        text.swap(heard.data);
        const bool cut = heard.cut;
        heard.cut = false;
        if (cut) {
            if (starts_answer(text)) throw too_large(server_.name);
            return;
        }
        for (const json& message : read_messages(text)) {
            if (id && answers(message, id)) heard.answer = message;
            else if (const auto reply = reply_to(message)) {
                // Beside the stream, which the server may keep open until it has heard this.
                told_.emplace_back([url = server_.endpoint, sent = headers("POST"), text = *reply, leaving = leaving_] {
                    try {
                        http_send("POST", url, sent, text, 5, kMessageLimit, nullptr, leaving);
                    } catch (const std::exception&) {
                    }
                });
            }
        }
    };
    auto line = [&](const std::string& text, bool cut) {
        if (text.empty()) {
            event();
        } else if (starts_with(text, "data:")) {
            if (!heard.data.empty()) heard.data += '\n';
            const std::string part = text.substr(text.size() > 5 && text[5] == ' ' ? 6 : 5);
            const size_t room = kMessageLimit - std::min(kMessageLimit, heard.data.size());
            heard.cut = heard.cut || cut || part.size() > room;
            heard.data += part.substr(0, room);
        } else if (starts_with(text, "id:")) {
            heard.last = trim(text.substr(3));
        } else if (starts_with(text, "retry:")) {
            heard.pause = std::clamp(std::atoi(text.c_str() + 6), 100, 60000);
        }
    };
    heard.lines = Lines();
    heard.data.clear();
    heard.cut = false;
    heard.headers.clear();
    std::vector<std::string> sent = headers(verb);
    if (verb == "GET") sent.push_back("Last-Event-ID: " + heard.last);
    const StreamEnd end = http_stream(verb, server_.endpoint, sent, body, seconds, [&](const char* data, size_t count) {
        if (!heard.streams()) {
            if (heard.body.size() + count > kMessageLimit) throw too_large(server_.name);
            heard.body.append(data, count);
            return true;
        }
        heard.lines.add(data, count, line);
        return !heard.answer;
    }, heard.status, heard.headers, cancel_);
    if (end == StreamEnd::Whole && heard.streams() && !heard.answer) {
        heard.lines.rest(line);
        event();
    }
    return end;
}

json HttpLink::send(const std::string& method, const json& parameters, int id) {
    const std::string body = message_text(method, parameters, id), stopped = server_.name + " stopped before answering " + method + ".";
    auto give_up = [&](const std::string& reason) {
        if (id && method != "initialize") farewell_ = message_text("notifications/cancelled", {{"requestId", id}, {"reason", reason}}, 0);
    };
    try {
        auto deadline = after(server_.timeout_seconds);
        Heard heard;
        StreamEnd end = ask("POST", body, id, server_.timeout_seconds, heard);
        if (heard.status == 401 && signs_in_) {
            // The person in the browser has their own time; the request's time starts again afterwards.
            bearer_ = oauth::sign_in(server_.token_home, server_.endpoint, heard.headers["www-authenticate"], 300, cancel_).access_token;
            deadline = after(server_.timeout_seconds);
            heard = Heard();
            end = ask("POST", body, id, server_.timeout_seconds, heard);
        }
        if (end == StreamEnd::Unreached) throw Error(server_.name + " could not be reached.");
        if (heard.status && !heard.good()) {
            // Why it was refused: the error the server wrote, or else the answer's number.
            for (const json& answer : read_messages(heard.body)) {
                if (answer.contains("jsonrpc") && answer.contains("error") && answer["error"].is_object()) throw AnswerError(server_.name, answer["error"]);
            }
            throw Error(server_.name + " answered " + method + " with HTTP " + std::to_string(heard.status) + ".");
        }
        if (method == "initialize" && heard.headers.count("mcp-session-id")) session_ = heard.headers["mcp-session-id"];
        while (true) {
            if (heard.answer) return result_of(*heard.answer, server_.name);
            if (end == StreamEnd::TimedOut) {
                give_up("Took too long.");
                throw Error(server_.name + " did not answer " + method + " within " + std::to_string(static_cast<int>(server_.timeout_seconds)) + " seconds.");
            }
            if (!id) return nullptr;
            if (!heard.streams()) {
                if (end == StreamEnd::Broken) throw Error(stopped);
                const std::vector<json> messages = read_messages(heard.body);
                for (const json& answer : messages) {
                    if (answers(answer, id)) return result_of(answer, server_.name);
                }
                // An error that names no request can only be about this one.
                for (const json& answer : messages) {
                    if (answer.contains("error")) return result_of(answer, server_.name);
                }
                throw Error(server_.name + " did not answer " + method + ".");
            }
            // The stream has ended without the answer: it is asked for again from the last event that had a number, after
            // the pause the server asks for, for as long as the request may take.
            if (heard.last.empty()) throw Error(end == StreamEnd::Broken ? stopped : server_.name + " did not answer " + method + ".");
            for (const auto again = after(heard.pause / 1000.0); seconds_to(again) > 0 && seconds_to(deadline) > 0;) {
                check_cancel(cancel_);
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
            }
            if (seconds_to(deadline) <= 0) { end = StreamEnd::TimedOut; continue; }
            end = ask("GET", "", id, seconds_to(deadline), heard);
            if (end != StreamEnd::TimedOut && !heard.streams()) throw Error(stopped);
        }
    } catch (const Cancelled&) {
        give_up("Stopped by the user.");
        throw;
    }
}

}  // namespace mason::mcp
