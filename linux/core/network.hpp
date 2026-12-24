// In Auto, commands have no network. With "ask when needed" on, the sandbox may reach one thing: a relay Mason runs
// on this computer (docs/design/sandbox.md §7). Every command has proxy variables pointing at it. It tunnels HTTPS
// (CONNECT) and carries plain HTTP requests to a public, named host and port, only after the user has allowed that
// host and port ("host" for 443, "host:port" otherwise). A command cannot use it to reach this computer or the local network.
#pragma once
#include "question_line.hpp"
#include "session.hpp"
#include "workspace.hpp"

#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <list>
#include <set>

#include <cstdint>
#include <map>
#include <mutex>
#include <thread>

namespace mason {

namespace network_policy {
/// The destination as it will be asked about: a DNS name, lowercased. Anything but HTTPS to a public name is refused.
std::string host(const std::string& value, int port);
/// A destination the relay may carry: the host checked the same way, on any port 1–65535. Returns the key it is
/// asked about and remembered by: the host alone for 443, else "host:port".
std::string destination(const std::string& value, int port);
/// True for an address on the public internet: not this computer, a private network, a link-local, shared,
/// documentation, benchmark or multicast range, nor an IPv6 form that carries one of those inside it.
bool is_public(std::vector<uint8_t> address);
}  // namespace network_policy

/// Internet for sandboxed commands in Auto and for the web tools, the same as Windows (CodeNetworkSettings). Unset, the
/// default since 2.19: commands in Auto and web_fetch/web_search both ask before each host, so a package restore asks
/// instead of failing. "web" (saved as such): only the web tools ask and commands stay offline, the default before
/// 2.19. "off" (saved as "offline"): neither, and the web tools are not offered. Saved for this computer; a session can
/// choose its own ("ask", "web" or "off"; empty follows the computer, and an older "default" reads as web).
namespace network_settings {
extern const char* const kHelp;
/// "ask", "web" or "off". While the computer's setting can't be read it counts as off; `computer_problem` says so then.
std::string mode(const fs::path& home);
std::string computer_problem(const fs::path& home);
/// This session's setting: its own choice when it has made one, otherwise the computer's.
std::string mode(const Session& session, const fs::path& home);
/// The settings in the order the app lists them, and their labels.
const std::array<const char*, 3>& modes();
const std::array<const char*, 3>& labels();
/// What a setting means, in one plain sentence.
std::string describe(const std::string& mode);
/// Saves the computer's setting: ask or default removes it, web and off are saved.
void set_computer(const fs::path& home, const std::string& mode);
/// A project's own setting ("ask", "web" or "off"), saved by "Allow internet for this project"; empty when it has none.
/// A session without its own choice follows its project's, then the computer's.
std::string project_mode(const fs::path& home, const std::string& project);
/// Says that the projects' own settings can't be read; empty when they can. Sessions follow the computer's until then.
std::string projects_problem(const fs::path& home);
void set_project(const fs::path& home, const std::string& project, const std::string& mode);
/// What Chat's tools say while the internet is off on this computer; empty while it isn't.
std::string chat_note(const fs::path& home);
/// Whether sandboxed commands may ask for a host.
bool asks(const fs::path& home);
/// Whether this session's commands ask: its own choice when it has made one, otherwise the computer's.
bool asks(const Session& session, const fs::path& home);
/// Whether the web tools are offered: everywhere but off.
bool web(const fs::path& home);
bool web(const Session& session, const fs::path& home);
/// The hosts the user chose to always allow for this project. A rule names one host exactly. The relay and the web
/// tools share this one list.
std::set<std::string> always_allowed(const fs::path& home, const std::string& workspace);
void forget(const fs::path& home, const std::string& workspace, const std::string& host);
/// The hosts always allowed in Chat, for the whole computer, kept apart from the projects' lists. None when the list can't
/// be read; `chat_hosts_problem` says so then.
std::set<std::string> chat_hosts(const fs::path& home);
std::string chat_hosts_problem(const fs::path& home);
void allow_in_chat(const fs::path& home, const std::string& host);
void forget_in_chat(const fs::path& home, const std::string& host);
/// /network in a session: ask, web and off choose for this session, default goes back to the computer's setting, and
/// "computer ask|web|off|default" changes that setting.
std::string session_command(const std::string& rest, Session& session, const fs::path& home);
/// The /network command for the computer's setting.
std::string command(const std::string& rest, const fs::path& home);
}  // namespace network_settings

struct RelayAddress {
    std::vector<uint8_t> bytes;
    int port = 443;
};

class NetworkRelay {
public:
    /// The user's answer about a host, or nothing when the question was taken back: `over` is set once nobody needs it any
    /// more, because the command that wants to reach the host has ended or the relay ends. That is no "no" of the user's.
    using Approve = std::function<std::optional<bool>(const std::string& host, const CancelToken& over)>;
    using Resolve = std::function<std::vector<RelayAddress>(const std::string& host)>;
    /// The port commands inside the sandbox use; a forwarder there carries it to the relay's socket.
    static constexpr int kInsidePort = 3128;

    /// A command that may use the relay, while it runs. What it wanted to reach is asked about no longer than that
    /// (docs/design/review-fixes.md §16).
    class Command {
    public:
        explicit Command(NetworkRelay& relay) : relay_(relay) { relay_.command_began(); }
        ~Command() { relay_.command_ended(); }
        Command(const Command&) = delete;
        Command& operator=(const Command&) = delete;

    private:
        NetworkRelay& relay_;
    };

    /// `approve` is asked once for each host, on a thread of the relay's. `resolve` and `public_only` exist for tests; a real
    /// relay looks names up with the system and connects only to public addresses.
    explicit NetworkRelay(Approve approve, Resolve resolve = nullptr, bool public_only = true);
    /// Takes back what it still asks, and waits for its connections.
    ~NetworkRelay();
    NetworkRelay(const NetworkRelay&) = delete;
    NetworkRelay& operator=(const NetworkRelay&) = delete;

    /// The folder holding the relay's socket, which the sandbox is given, and the socket in it.
    const fs::path& folder() const { return folder_; }
    fs::path socket_path() const { return folder_ / "relay.sock"; }
    /// What the relay let through and what it refused, in order.
    std::vector<std::string> receipts();
    /// Allows a destination key from now on, without asking (the user chose "Allow <host> for this project").
    void allow(const std::string& key);
    /// Asks again about the hosts the user said no to.
    void forget_declined();
    /// How long questions about hosts have waited for the user so far, one that is open now included.
    std::chrono::milliseconds waited() const { return waits_.waited(); }

private:
    struct Connection {
        std::thread thread;
        std::atomic<bool> ended{false};
    };
    void serve();
    void handle(int client, const CancelToken& over);
    std::optional<bool> allowed(const std::string& host, const CancelToken& over);
    void record(const std::string& line);
    void command_began();
    void command_ended();

    Approve approve_;
    Resolve resolve_;
    bool public_only_;
    fs::path folder_;
    int listener_ = -1;
    /// Can be read once the relay ends, so that nothing waits on after that.
    int stop_ = -1;
    std::thread thread_;
    std::list<Connection> connections_;  ///< only for `serve`, and for the destructor after it
    std::mutex lock_;
    std::condition_variable changed_;    ///< a question about a host has ended
    std::map<std::string, bool> decided_;
    std::set<std::string> asking_;
    CancelToken over_ = make_cancel();   ///< for the command that runs now
    int commands_ = 0;
    WaitClock waits_;
    std::vector<std::string> log_;
};

namespace network {
/// The addresses a name resolves to, with the system's resolver, for port 443.
std::vector<RelayAddress> resolve(const std::string& host);
/// When a program is started as `PROGRAM net-forward SOCKET PORT`, it listens on 127.0.0.1:PORT, carries each
/// connection to the Unix socket, and this returns its exit code. Otherwise this returns nothing and the program goes
/// on as usual. Every Mason program calls it first, because the sandbox starts whichever one is running.
std::optional<int> maybe_forward(int argc, char** argv);
}  // namespace network

}  // namespace mason
