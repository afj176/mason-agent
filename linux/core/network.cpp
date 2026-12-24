#include "network.hpp"

#include "agent.hpp"
#include "sandbox.hpp"
#include "saved_file.hpp"
#include "shell.hpp"

#include <algorithm>
#include <cctype>
#include <cstring>

#include <arpa/inet.h>
#include <fcntl.h>
#include <netdb.h>
#include <netinet/in.h>
#include <poll.h>
#include <sys/eventfd.h>
#include <sys/socket.h>
#include <sys/stat.h>
#include <sys/un.h>
#include <unistd.h>

namespace mason {

namespace {

/// Waits until a socket can be read, or written. False when that takes too long, or once `stop` can be read: the relay ends.
bool ready(int descriptor, short events, int stop, int milliseconds) {
    pollfd waiting[2] = {{descriptor, events, 0}, {stop, POLLIN, 0}};
    int found = 0;
    while ((found = poll(waiting, 2, milliseconds)) < 0 && errno == EINTR) {}
    return found > 0 && waiting[1].revents == 0;
}

bool send_all(int descriptor, int stop, const char* data, size_t size) {
    size_t sent = 0;
    while (sent < size) {
        const ssize_t count = ::send(descriptor, data + sent, size - sent, MSG_NOSIGNAL | MSG_DONTWAIT);
        if (count > 0) sent += static_cast<size_t>(count);
        else if (count == 0 || (errno != EAGAIN && errno != EINTR) || !ready(descriptor, POLLOUT, stop, 120000)) return false;
    }
    return true;
}

bool send_all(int descriptor, int stop, const std::string& text) { return send_all(descriptor, stop, text.data(), text.size()); }

/// Carries bytes both ways until one side closes, two minutes pass in silence, the limit is reached or the relay ends.
long long pump(int a, int b, long long moved, long long limit, int stop = -1) {
    pollfd waiting[3] = {{a, POLLIN, 0}, {b, POLLIN, 0}, {stop, POLLIN, 0}};
    char chunk[32 * 1024];
    while (moved < limit) {
        const int found = poll(waiting, 3, 120000);
        if (found < 0 && errno == EINTR) continue;
        if (found <= 0 || waiting[2].revents != 0) break;
        bool ended = false;
        for (int side = 0; side < 2 && !ended; side++) {
            if (waiting[side].revents == 0) continue;
            const ssize_t count = recv(waiting[side].fd, chunk, sizeof chunk, 0);
            if (count <= 0 || !send_all(side == 0 ? b : a, stop, chunk, static_cast<size_t>(count))) ended = true;
            else moved += count;
        }
        if (ended) break;
    }
    return moved;
}

std::vector<RelayAddress> lookup(const std::string& host) {
    std::vector<RelayAddress> found;
    addrinfo hints{};
    hints.ai_socktype = SOCK_STREAM;
    addrinfo* list = nullptr;
    if (getaddrinfo(host.c_str(), "443", &hints, &list) != 0) return found;
    for (addrinfo* entry = list; entry; entry = entry->ai_next) {
        if (entry->ai_family == AF_INET) {
            const auto* address = reinterpret_cast<const sockaddr_in*>(entry->ai_addr);
            const auto* bytes = reinterpret_cast<const uint8_t*>(&address->sin_addr);
            found.push_back({std::vector<uint8_t>(bytes, bytes + 4), 443});
        } else if (entry->ai_family == AF_INET6) {
            const auto* address = reinterpret_cast<const sockaddr_in6*>(entry->ai_addr);
            const auto* bytes = reinterpret_cast<const uint8_t*>(&address->sin6_addr);
            found.push_back({std::vector<uint8_t>(bytes, bytes + 16), 443});
        }
    }
    freeaddrinfo(list);
    return found;
}

/// Looks a name up while the relay lives. The system's lookup can't be stopped and may take half a minute, so it has a
/// thread of its own, which knows nothing of the relay and is left behind when the relay ends first.
std::vector<RelayAddress> looked_up(const std::string& host, int stop) {
    struct Found {
        std::mutex lock;
        std::condition_variable there;
        std::optional<std::vector<RelayAddress>> addresses;
    };
    const auto found = std::make_shared<Found>();
    std::thread([found, host] {
        std::vector<RelayAddress> addresses = lookup(host);
        const std::lock_guard<std::mutex> hold(found->lock);
        found->addresses = std::move(addresses);
        found->there.notify_all();
    }).detach();
    std::unique_lock<std::mutex> hold(found->lock);
    while (!found->there.wait_for(hold, std::chrono::milliseconds(50), [&] { return found->addresses.has_value(); })) {
        pollfd ending{stop, POLLIN, 0};
        if (poll(&ending, 1, 0) > 0) return {};
    }
    return *found->addresses;
}

/// Connects within 15 seconds, unless the relay ends before that.
int connected(const RelayAddress& target, int stop) {
    const bool six = target.bytes.size() == 16;
    const int descriptor = socket(six ? AF_INET6 : AF_INET, SOCK_STREAM | SOCK_CLOEXEC | SOCK_NONBLOCK, 0);
    if (descriptor < 0) return -1;
    int result = -1;
    if (six) {
        sockaddr_in6 address{};
        address.sin6_family = AF_INET6;
        address.sin6_port = htons(static_cast<uint16_t>(target.port));
        std::memcpy(&address.sin6_addr, target.bytes.data(), 16);
        result = connect(descriptor, reinterpret_cast<sockaddr*>(&address), sizeof address);
    } else if (target.bytes.size() == 4) {
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_port = htons(static_cast<uint16_t>(target.port));
        std::memcpy(&address.sin_addr, target.bytes.data(), 4);
        result = connect(descriptor, reinterpret_cast<sockaddr*>(&address), sizeof address);
    }
    if (result != 0 && errno == EINPROGRESS && ready(descriptor, POLLOUT, stop, 15000)) {
        int problem = 0;
        socklen_t size = sizeof problem;
        if (getsockopt(descriptor, SOL_SOCKET, SO_ERROR, &problem, &size) == 0 && problem == 0) result = 0;
    }
    if (result != 0) { close(descriptor); return -1; }
    fcntl(descriptor, F_SETFL, fcntl(descriptor, F_GETFL) & ~O_NONBLOCK);
    return descriptor;
}

int unix_socket(const std::string& path, bool listening) {
    sockaddr_un address{};
    address.sun_family = AF_UNIX;
    if (path.size() >= sizeof address.sun_path) return -1;
    std::strncpy(address.sun_path, path.c_str(), sizeof address.sun_path - 1);
    const int descriptor = socket(AF_UNIX, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (descriptor < 0) return -1;
    const int result = listening ? bind(descriptor, reinterpret_cast<sockaddr*>(&address), sizeof address) : connect(descriptor, reinterpret_cast<sockaddr*>(&address), sizeof address);
    if (result != 0 || (listening && listen(descriptor, 32) != 0)) { close(descriptor); return -1; }
    return descriptor;
}

}  // namespace

namespace network_policy {

std::string destination(const std::string& value, int port) {
    if (port < 1 || port > 65535) throw Error("A destination needs a port from 1 to 65535.");
    const std::string name = host(value, 443);
    return port == 443 ? name : name + ":" + std::to_string(port);
}

std::string host(const std::string& value, int port) {
    if (port != 443 || value.size() < 3 || value.size() > 253 || value != trim(value) || value.back() == '.' || value.find(':') != std::string::npos) {
        throw Error("Only HTTPS (port 443) to a named host is relayed.");
    }
    const std::string name = to_lower(value);
    const std::vector<std::string> labels = split(name, '.');
    bool numeric = true, well_formed = true;
    for (const std::string& label : labels) {
        if (label.empty() || label.size() > 63 || label.front() == '-' || label.back() == '-') well_formed = false;
        for (unsigned char c : label) {
            if (!std::isdigit(c)) numeric = false;
            if (c >= 0x80 || (!std::isalnum(c) && c != '-')) well_formed = false;
        }
    }
    if (labels.size() < 2 || numeric || !well_formed || name == "localhost" || ends_with(name, ".localhost") || ends_with(name, ".local") || ends_with(name, ".internal")) {
        throw Error("A local or malformed destination is not relayed.");
    }
    return name;
}

bool is_public(std::vector<uint8_t> b) {
    if (b.size() == 16 && std::all_of(b.begin(), b.begin() + 10, [](uint8_t byte) { return byte == 0; }) && b[10] == 0xff && b[11] == 0xff) b.erase(b.begin(), b.begin() + 12);
    if (b.size() == 4) {
        return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224 && !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) && !(b[0] == 192 && (b[1] == 168 || b[1] == 0 || b[1] == 2)) &&
               !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) && !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100))) && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }
    // Global unicast only; documentation, Teredo and 6to4 are refused.
    return b.size() == 16 && (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8))) && !(b[0] == 0x20 && b[1] == 0x02);
}

}  // namespace network_policy

namespace network_settings {

const char* const kHelp = "Internet for commands in Auto and for web_fetch/web_search: ask before each host, or off";

namespace {
constexpr const char* kComputer = "The internet setting of this computer";
constexpr const char* kProjects = "The internet settings of your projects";
/// What network.json says; "ask" when nothing was chosen, or by a word Mason doesn't know.
std::string mode_from(const json& saved) {
    const json value = saved_file::object(saved);
    const std::string word = value.contains("mode") && !value["mode"].is_null() ? value["mode"].get<std::string>() : "";
    return word == "offline" || word == "off" ? "off" : word == "web" ? "web" : "ask";
}
}  // namespace

std::string mode(const fs::path& home) {
    // "off" may be what a file says that can't be read, so it counts as off until then (docs/design/review-fixes.md §26).
    try {
        return saved_file::read(home / "network.json", kComputer, mode_from);
    } catch (const std::exception&) {
        return "off";
    }
}

std::string computer_problem(const fs::path& home) { return saved_file::problem(home / "network.json", kComputer, mode_from); }

std::string mode(const Session& session, const fs::path& home) {
    // "default" is what the access picker saved for web only before 2.19.
    if (session.network == "ask" || session.network == "off" || session.network == "web") return session.network;
    if (session.network == "default") return "web";
    if (home.empty()) return "ask";
    const std::string project = project_mode(home, session.project.empty() ? session.workspace : session.project);
    return project.empty() ? mode(home) : project;
}

namespace {
std::string project_key(const std::string& project) {
    std::error_code ignored;
    const fs::path resolved = fs::weakly_canonical(project, ignored);
    return resolved.empty() ? project : resolved.string();
}
}  // namespace

std::string project_mode(const fs::path& home, const std::string& project) {
    if (project.empty()) return "";
    const json value = saved_file::read_or_nothing(home / "network-projects.json", saved_file::object);
    const std::string key = project_key(project);
    if (!value.contains(key) || !value[key].is_string()) return "";
    const std::string word = value[key].get<std::string>();
    return word == "ask" || word == "web" || word == "off" ? word : "";
}

std::string projects_problem(const fs::path& home) { return saved_file::problem(home / "network-projects.json", kProjects, saved_file::object); }

void set_project(const fs::path& home, const std::string& project, const std::string& mode) {
    if (project.empty()) return;
    if (!mode.empty() && mode != "ask" && mode != "web" && mode != "off") throw Error("Use ask, web or off.");
    json value = saved_file::to_change(home / "network-projects.json", kProjects, saved_file::object);
    if (mode.empty()) value.erase(project_key(project));
    else value[project_key(project)] = mode;
    saved_file::write(home / "network-projects.json", value.dump(2), kProjects, saved_file::object);
}

const std::array<const char*, 3>& modes() {
    static const std::array<const char*, 3> list = {"ask", "web", "off"};
    return list;
}

const std::array<const char*, 3>& labels() {
    static const std::array<const char*, 3> list = {"Default: commands and web ask", "Web only: commands offline, web asks", "Off: no internet"};
    return list;
}

std::string describe(const std::string& mode) {
    if (mode == "ask") return "Commands in Auto and web_fetch/web_search ask before each new host.";
    if (mode == "off") return "No internet: commands in Auto are offline and web_fetch/web_search are not offered.";
    return "Web only: commands in Auto are offline; web_fetch/web_search ask before each new host.";
}

void set_computer(const fs::path& home, const std::string& mode) {
    if (mode != "ask" && mode != "default" && mode != "web" && mode != "off") throw Error("Use ask, web, off or default.");
    const fs::path file = home / "network.json";
    saved_file::to_change(file, kComputer, mode_from);
    if (mode == "ask" || mode == "default") {
        std::error_code ignored;
        fs::remove(file, ignored);
        return;
    }
    fs::create_directories(home);
    saved_file::write(file, json{{"mode", mode == "web" ? "web" : "offline"}}.dump(), kComputer, mode_from);
}

std::string chat_note(const fs::path& home) {
    const std::string unread = home.empty() ? "" : computer_problem(home);
    if (!unread.empty()) return "Saved with this conversation. " + unread + " It counts as off, so Web stays off.";
    return !home.empty() && web(home) ? "" : "The internet is off on this computer, so the web tools are not offered. Change it in Settings, under Internet.";
}

bool asks(const fs::path& home) { return mode(home) == "ask"; }

bool web(const fs::path& home) { return mode(home) != "off"; }

// Full access opens any site without asking (docs/design/access.md), whatever the session's internet choice.
bool web(const Session& session, const fs::path& home) { return (session.permission == Permission::FullAccess && !session.ask_only) || mode(session, home) != "off"; }

void forget(const fs::path& home, const std::string& workspace, const std::string& host) {
    ApprovalRules saved(home, workspace);
    saved.may_change();
    for (size_t index = saved.rules().size(); index-- > 0;) {
        if (saved.rules()[index].tool == "network" && to_lower(saved.rules()[index].prefix) == to_lower(host)) saved.remove(index);
    }
}

namespace {
constexpr const char* kChatHosts = "The sites always allowed in Chat";
std::set<std::string> hosts_from(const json& saved) {
    std::set<std::string> hosts;
    for (const json& item : saved_file::list(saved)) hosts.insert(to_lower(item.get<std::string>()));
    return hosts;
}
void save_chat_hosts(const fs::path& home, const std::set<std::string>& hosts) {
    saved_file::write(home / "chat-hosts.json", json(std::vector<std::string>(hosts.begin(), hosts.end())).dump(1), kChatHosts, hosts_from);
}
}  // namespace

std::set<std::string> chat_hosts(const fs::path& home) { return saved_file::read_or_nothing(home / "chat-hosts.json", hosts_from); }

std::string chat_hosts_problem(const fs::path& home) { return saved_file::problem(home / "chat-hosts.json", kChatHosts, hosts_from); }

void allow_in_chat(const fs::path& home, const std::string& host) {
    std::set<std::string> hosts = saved_file::to_change(home / "chat-hosts.json", kChatHosts, hosts_from);
    if (hosts.size() >= 512) throw Error("At most 512 hosts can be always allowed in Chat.");
    hosts.insert(network_policy::host(host, 443));
    save_chat_hosts(home, hosts);
}

void forget_in_chat(const fs::path& home, const std::string& host) {
    std::set<std::string> hosts = saved_file::to_change(home / "chat-hosts.json", kChatHosts, hosts_from);
    hosts.erase(to_lower(host));
    save_chat_hosts(home, hosts);
}

bool asks(const Session& session, const fs::path& home) { return mode(session, home) == "ask"; }

std::set<std::string> always_allowed(const fs::path& home, const std::string& workspace) {
    std::set<std::string> hosts;
    const ApprovalRules saved(home, workspace);
    for (const ApprovalRules::Rule& rule : saved.rules()) {
        if (rule.tool == "network" && rule.allow) hosts.insert(to_lower(rule.prefix));
    }
    return hosts;
}

std::string session_command(const std::string& rest, Session& session, const fs::path& home) {
    const std::vector<std::string> words = split(to_lower(trim(rest)), ' ', false);
    if (!words.empty()) {
        if (words[0] == "ask" || words[0] == "off" || words[0] == "web") session.network = words[0];
        // default: this computer's setting, followed as it changes.
        else if (words[0] == "default") session.network.clear();
        else if (words[0] == "computer") return command(words.size() > 1 ? join(std::vector<std::string>(words.begin() + 1, words.end()), " ") : "", home);
        else {
            return std::string("/network                      ") + kHelp + "\n" +
                   "/network ask                  Commands in Auto and web_fetch/web_search ask before each new host\n"
                   "/network web                  Commands in Auto are offline; web_fetch/web_search ask before each new host\n"
                   "/network off                  No internet: commands are offline and the web tools are not offered\n"
                   "/network default              This computer's setting\n"
                   "/network computer ask|web|off|default   The setting new sessions and Chat start with (default: ask)";
        }
    }
    const std::string now = mode(session, home);
    std::string said = "This session: " + describe(now);
    if (now != "off") said += " An answer lasts for that request; Always keeps a host for this project.";
    const std::string unread_computer = computer_problem(home);
    said += "\n" + (unread_computer.empty() ? "The computer's setting is " + mode(home) + "." : unread_computer + " It counts as off.");
    const std::set<std::string> allowed = always_allowed(home, session.listed_under());
    if (!allowed.empty()) said += "\nAlways allowed in this project: " + join(std::vector<std::string>(allowed.begin(), allowed.end()), ", ");
    for (const std::string& unread : {ApprovalRules(home, session.listed_under()).problem(), projects_problem(home)}) {
        if (!unread.empty()) said += "\n" + unread;
    }
    return said;
}

std::string command(const std::string& rest, const fs::path& home) {
    const std::string word = to_lower(trim(rest));
    if (word == "ask" || word == "web" || word == "off" || word == "default") set_computer(home, word);
    else if (!word.empty()) {
        return "/network computer ask       New sessions: commands and web tools ask (the default). Chat: web tools ask\n"
               "/network computer web       New sessions: commands offline, web tools ask. Chat: web tools ask\n"
               "/network computer off       New sessions and Chat have no internet\n"
               "/network computer default   Back to ask";
    }
    const std::string now = mode(home), unread = computer_problem(home);
    return (unread.empty() ? "On this computer, new sessions start with: " + describe(now) + (now == "off" ? " Chat has no web tools." : " In Chat, web_fetch/web_search ask before each new host.")
                           : unread + " It counts as off, so new sessions and Chat have no web tools.") +
           "\nOnly HTTPS to public hosts is reachable: not this computer, not your local network, not plain HTTP.";
}

}  // namespace network_settings

NetworkRelay::NetworkRelay(Approve approve, Resolve resolve, bool public_only) : approve_(std::move(approve)), resolve_(std::move(resolve)), public_only_(public_only) {
    folder_ = fs::temp_directory_path() / ("mason-relay-" + new_id().substr(0, 12));
    fs::create_directories(folder_);
    ::chmod(folder_.c_str(), 0700);
    listener_ = unix_socket(socket_path().string(), true);
    stop_ = eventfd(0, EFD_CLOEXEC);
    if (listener_ < 0 || stop_ < 0) {
        if (listener_ >= 0) close(listener_);
        if (stop_ >= 0) close(stop_);
        std::error_code ignored;
        fs::remove_all(folder_, ignored);
        throw Error("The network relay could not start.");
    }
    thread_ = std::thread([this] { serve(); });
}

NetworkRelay::~NetworkRelay() {
    {
        const std::lock_guard<std::mutex> guard(lock_);
        over_->store(true);
    }
    changed_.notify_all();
    const uint64_t one = 1;
    if (write(stop_, &one, sizeof one) < 0) {}
    if (thread_.joinable()) thread_.join();
    for (Connection& connection : connections_) connection.thread.join();
    close(listener_);
    close(stop_);
    std::error_code ignored;
    fs::remove_all(folder_, ignored);
}

std::vector<std::string> NetworkRelay::receipts() {
    std::lock_guard<std::mutex> guard(lock_);
    return log_;
}

void NetworkRelay::record(const std::string& line) {
    std::lock_guard<std::mutex> guard(lock_);
    if (log_.size() < 128) log_.push_back(line);
}

void NetworkRelay::allow(const std::string& key) {
    std::lock_guard<std::mutex> guard(lock_);
    decided_[to_lower(key)] = true;
}

void NetworkRelay::forget_declined() {
    std::lock_guard<std::mutex> guard(lock_);
    std::erase_if(decided_, [](const auto& item) { return !item.second; });
}

void NetworkRelay::command_began() {
    const std::lock_guard<std::mutex> guard(lock_);
    if (commands_++ == 0 && over_->load()) over_ = make_cancel();
}

void NetworkRelay::command_ended() {
    std::set<std::string> unanswered;
    {
        const std::lock_guard<std::mutex> guard(lock_);
        if (--commands_ > 0) return;
        over_->store(true);
        unanswered = asking_;
    }
    changed_.notify_all();
    // The command's result says why it did not get there.
    for (const std::string& host : unanswered) record("not answered in time: " + host);
}

void NetworkRelay::serve() {
    while (ready(listener_, POLLIN, stop_, -1)) {
        const int client = accept4(listener_, nullptr, nullptr, SOCK_CLOEXEC);
        if (client < 0) {
            // Too many files are open, say. It is tried again in a moment.
            ready(-1, 0, stop_, 100);
            continue;
        }
        CancelToken over;
        {
            const std::lock_guard<std::mutex> guard(lock_);
            over = over_;
        }
        connections_.remove_if([](Connection& earlier) {
            if (!earlier.ended) return false;
            earlier.thread.join();
            return true;
        });
        Connection& made = connections_.emplace_back();
        try {
            // Each connection has its own thread, which ends with it.
            made.thread = std::thread([this, client, over, &made] {
                try { handle(client, over); } catch (const std::exception&) {}
                close(client);
                made.ended = true;
            });
        } catch (const std::system_error&) {
            connections_.pop_back();
            close(client);
        }
    }
}

std::optional<bool> NetworkRelay::allowed(const std::string& host, const CancelToken& over) {
    const WaitClock::Wait waiting(waits_);
    std::unique_lock<std::mutex> guard(lock_);
    // One question for each host, however many connections want it, and one answer while this relay lives.
    changed_.wait(guard, [&] { return over->load() || !asking_.count(host); });
    if (const auto earlier = decided_.find(host); earlier != decided_.end()) return earlier->second;
    if (over->load()) return std::nullopt;
    asking_.insert(host);
    guard.unlock();
    std::optional<bool> answer;
    try { answer = approve_ ? approve_(host, over) : false; } catch (const std::exception&) {}
    guard.lock();
    asking_.erase(host);
    if (answer) decided_[host] = *answer;
    guard.unlock();
    changed_.notify_all();
    return answer;
}

void NetworkRelay::handle(int client, const CancelToken& over) {
    std::string head;
    char buffer[2048];
    size_t end = std::string::npos;
    while (head.size() < 8192 && (end = head.find("\r\n\r\n")) == std::string::npos) {
        const ssize_t count = ready(client, POLLIN, stop_, 15000) ? recv(client, buffer, sizeof buffer, 0) : -1;
        if (count <= 0) return;
        head.append(buffer, static_cast<size_t>(count));
    }
    auto refuse = [&](const std::string& status, const std::string& reason) {
        send_all(client, stop_, "HTTP/1.1 " + status + "\r\nContent-Type: text/plain\r\nConnection: close\r\nContent-Length: " + std::to_string(reason.size() + 1) + "\r\n\r\n" + reason + "\n");
    };
    const std::vector<std::string> words = split(head.substr(0, head.find("\r\n")), ' ', false);
    if (end == std::string::npos || words.size() != 3 || !starts_with(words[2], "HTTP/")) {
        record("refused: a request that was not HTTP");
        return refuse("405 Method Not Allowed", "Mason relays HTTPS through CONNECT and plain HTTP requests with a full http:// address.");
    }
    // CONNECT host:port tunnels; any other method carries one plain HTTP request to http://host[:port]/path.
    const bool tunnel = words[0] == "CONNECT";
    std::string authority = words[1], path = "/";
    if (!tunnel) {
        if (!starts_with(to_lower(words[1]), "http://")) {
            record("refused: " + words[0] + " " + utf8_prefix(words[1], 80));
            return refuse("405 Method Not Allowed", "Mason relays plain HTTP only as a proxy request with a full http:// address.");
        }
        authority = words[1].substr(7);
        const size_t slash = authority.find('/');
        if (slash != std::string::npos) { path = authority.substr(slash); authority.erase(slash); }
        if (authority.find('@') != std::string::npos) return refuse("403 Forbidden", "Addresses with a user name are not relayed.");
        if (authority.find(':') == std::string::npos) authority += ":80";
    }
    const size_t colon = authority.rfind(':');
    const std::string digits = colon == std::string::npos ? "" : authority.substr(colon + 1);
    if (digits.empty() || digits.size() > 5 || digits.find_first_not_of("0123456789") != std::string::npos) {
        record("refused: " + utf8_prefix(authority, 80));
        return refuse("400 Bad Request", "A destination needs a host and a port.");
    }
    const int port = std::stoi(digits);
    std::string key, name;
    try {
        key = network_policy::destination(authority.substr(0, colon), port);
        name = network_policy::host(authority.substr(0, colon), 443);
    } catch (const Error& error) {
        record("refused: " + utf8_prefix(authority, 80));
        return refuse("403 Forbidden", error.what());
    }
    const std::optional<bool> answer = allowed(key, over);
    if (!answer) return;  // nobody waits for it any more
    if (!*answer) {
        record("denied by you: " + key);
        return refuse("403 Forbidden", "The user did not allow " + key + ".");
    }
    // The name is looked up here, outside the sandbox, and only a public address is connected to.
    int upstream = -1;
    for (RelayAddress target : resolve_ ? resolve_(name) : looked_up(name, stop_)) {
        if (!resolve_) target.port = port;
        if (public_only_ && !network_policy::is_public(target.bytes)) continue;
        upstream = connected(target, stop_);
        break;
    }
    if (upstream < 0) {
        record("allowed but unreachable: " + key);
        return refuse("502 Bad Gateway", key + " could not be reached at a public address.");
    }
    std::string early = head.substr(end + 4);
    if (tunnel) {
        send_all(client, stop_, "HTTP/1.1 200 Connection established\r\n\r\n");
    } else {
        // The request goes on in origin form, one request per connection, without anything meant for the proxy.
        std::string forwarded = words[0] + " " + path + " " + words[2] + "\r\n";
        const std::vector<std::string> lines = split(head.substr(0, end), '\n');
        for (size_t index = 1; index < lines.size(); index++) {
            const std::string header = to_lower(trim(lines[index]));
            if (header.empty() || starts_with(header, "proxy-") || starts_with(header, "connection:") || starts_with(header, "keep-alive:")) continue;
            forwarded += trim(lines[index]) + "\r\n";
        }
        early = forwarded + "Connection: close\r\n\r\n" + early;
    }
    // Anything the client sent after the request's head already belongs to the exchange.
    long long moved = static_cast<long long>(early.size());
    if (early.empty() || send_all(upstream, stop_, early)) moved = pump(client, upstream, moved, 4LL * 1024 * 1024 * 1024, stop_);
    close(upstream);
    record("allowed: " + key + ", " + std::to_string(moved) + " bytes");
}

namespace network {

std::vector<RelayAddress> resolve(const std::string& host) { return lookup(host); }

std::optional<int> maybe_forward(int argc, char** argv) {
    // The sandbox's first process and the shared network's door are this program too.
    if (const auto started = sandbox::maybe_exec(argc, argv)) return started;
    if (argc != 4 || std::string(argv[1]) != "net-forward") return std::nullopt;
    const std::string path = argv[2], digits = argv[3];
    if (digits.empty() || digits.size() > 5 || digits.find_first_not_of("0123456789") != std::string::npos) return 2;
    const int listener = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
    sockaddr_in address{};
    address.sin_family = AF_INET;
    address.sin_port = htons(static_cast<uint16_t>(std::stoi(digits)));
    address.sin_addr.s_addr = inet_addr("127.0.0.1");
    const int reuse = 1;
    setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &reuse, sizeof reuse);
    if (listener < 0 || bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof address) != 0 || listen(listener, 32) != 0) return 1;
    // It is listening: the starter may go on, and a copy stays behind to do the carrying until the sandbox ends.
    const pid_t child = fork();
    if (child < 0) return 1;
    if (child > 0) return 0;
    const int null = open("/dev/null", O_RDWR);
    dup2(null, 0); dup2(null, 1); dup2(null, 2);
    while (true) {
        const int client = accept4(listener, nullptr, nullptr, SOCK_CLOEXEC);
        if (client < 0) continue;
        std::thread([client, path] {
            const int relay = unix_socket(path, false);
            if (relay >= 0) {
                pump(client, relay, 0, 8LL * 1024 * 1024 * 1024);
                close(relay);
            }
            close(client);
        }).detach();
    }
}

}  // namespace network

}  // namespace mason
