// docs/design/review-fixes.md §20: how MCP servers are taken over from a project, started, spoken with and kept.
#include "mcp_environment.hpp"
#include "mcp_messages.hpp"

namespace mcp_servers {

const std::vector<std::string> kTools = {"about", "fail", "refuse", "big", "noisy", "slow", "hang", "die", "last", "child"};

std::string said(const std::function<void()>& work) {
    try {
        work();
        return "";
    } catch (const std::exception& error) {
        return error.what();
    }
}
std::string text(const std::string& result) { return json::parse(result)["content"][0]["text"].get<std::string>(); }
json about(const McpServer& server, const std::string& name = "") { return json::parse(text(mcp::call(server, "about", {{"name", name}}).text)); }
bool runs(int pid) {
    // One that has ended and waits for its parent to look at it counts as gone.
    std::ifstream state("/proc/" + std::to_string(pid) + "/stat");
    std::string line;
    return std::getline(state, line) && line.find(") Z") == std::string::npos;
}
size_t lines(const fs::path& file) { return fs::exists(file) ? split(read_file(file), '\n', false).size() : 0; }

/// The odd server, started through a script on PATH, as npx is.
struct OddServer {
    Sandbox box;
    const fs::path bin = box.base / "bin & more", log = box.base / "starts.log";
    const std::string path = std::getenv("PATH");
    OddServer() {
        fs::create_directories(bin);
        fs::copy_file(mcp_test_server(), bin / "odd.py");
        std::ofstream(bin / "odd-server") << "#!/bin/sh\npython3 \"$(dirname \"$0\")/odd.py\" odd \"$@\"\n";
        fs::permissions(bin / "odd-server", fs::perms::owner_all);
        setenv("PATH", (bin.string() + ":" + path).c_str(), 1);
        setenv("MASON_CHECK_WORD", "from the environment", 1);
    }
    ~OddServer() {
        setenv("PATH", path.c_str(), 1);
        unsetenv("MASON_CHECK_WORD");
        mcp::stop_all();
    }
    McpServer server(const std::string& name, const std::map<std::string, std::string>& env = {}) const {
        McpServer made;
        made.name = name;
        made.executable = (bin / "odd-server").string();
        made.tools = kTools;
        made.env = env;
        made.env["ODD_LOG"] = log.string();
        return made;
    }
    size_t starts() const { return lines(log); }
};

}  // namespace mcp_servers

static void test_mcp_programs() {
    using namespace mcp_servers;
    OddServer odd;
    CHECK(mcp::find_program("odd-server") == (odd.bin / "odd-server").string() && !mcp::find_program("no-such-program-here"));
    CHECK(!mcp::find_program("odd-server", odd.bin.string()));  // a program inside the project is passed over
    McpServer server = odd.server("odd", {{"WORD", "as it is: $PATH & \"more\""}, {"READ", "${MASON_CHECK_WORD}"}, {"ELSE", "${MASON_CHECK_MISSING:-instead}!"}});
    server.arguments = {"two words", "say \"hi\" & go", "$PATH", "", "it's"};
    const json first = about(server, "WORD");
    CHECK(first["args"] == json(server.arguments) && first["value"] == server.env["WORD"]);
    CHECK(about(server, "READ")["value"] == "from the environment" && about(server, "ELSE")["value"] == "instead!");
    McpServer missing = server;
    missing.env = {{"KEY", "${MASON_CHECK_MISSING}"}};
    CHECK(said([&] { mcp::call(missing, "about", json::object()); }) == "odd needs the environment variable MASON_CHECK_MISSING, which isn't set.");
    CHECK(server.transport().find("as it is") == std::string::npos && server.transport().find("WORD") == std::string::npos);
    // What lies next to the program is found, as npx finds node.
    CHECK(about(server, "PATH")["value"].get<std::string>().find(odd.bin.string()) != std::string::npos);
    setenv("PATH", "/usr/bin:/bin", 1);
    McpServer plain = odd.server("plain");
    CHECK(ends_with(about(plain, "PATH")["value"].get<std::string>(), ":" + odd.bin.string()));

    const int self = first["pid"].get<int>(), child = std::stoi(text(mcp::call(server, "child", json::object()).text));
    CHECK(runs(self) && runs(child));
    mcp::stop_all();
    for (int i = 0; i < 50 && (runs(self) || runs(child)); i++) usleep(100 * 1000);
    CHECK(!runs(self) && !runs(child));  // the script, python and what it started
}

static void test_mcp_conversation() {
    using namespace mcp_servers;
    OddServer odd;
    for (const char* version : {"2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"}) CHECK(mcp::discover(odd.server("known", {{"ODD_VERSION", version}})).size() == 2);
    CHECK(said([&] { mcp::discover(odd.server("new", {{"ODD_VERSION", "2099-01-01"}})); }) == "This server speaks a version of MCP that Mason doesn't know (2099-01-01).");
    CHECK(mcp::discover(odd.server("older", {{"ODD_ONLY", "2025-03-26"}})).size() == 2);  // refuses, and names a version Mason knows
    CHECK(said([&] { mcp::discover(odd.server("newer", {{"ODD_ONLY", "2026-07-28"}})); }) == "This server speaks a version of MCP that Mason doesn't know (2026-07-28).");

    const McpServer server = odd.server("talk");
    size_t first = odd.starts();
    int pid = about(server)["pid"].get<int>();
    const mcp::Result failed = mcp::call(server, "fail", {{"page", "north"}});
    CHECK(failed.failed && text(failed.text) == "There is no page named north");
    CHECK(said([&] { mcp::call(server, "refuse", json::object()); }) == "talk answered with an error: page must be a number");
    for (int i = 0; i < 4; i++) mcp::call(server, "big", {{"size", 400000}});
    CHECK(about(server)["pid"] == pid && odd.starts() == first + 1);  // after both errors and 1.6 MB of answers
    CHECK(said([&] { mcp::call(server, "big", {{"size", 1100000}}); }) == "The reply from talk is larger than 1 MiB.");
    CHECK(about(server)["pid"] == pid);
    CHECK(text(mcp::call(server, "noisy", {{"size", 10}}).text) == "heard" && text(mcp::call(server, "noisy", {{"size", 1200000}}).text) == "heard");
    const json heard = about(server)["heard"];
    CHECK(std::count_if(heard.begin(), heard.end(), [](const json& message) { return message.contains("result"); }) == 2);
    CHECK(std::count_if(heard.begin(), heard.end(), [](const json& message) { return message.contains("error") && message["error"]["code"] == -32601; }) == 2);

    // A request that takes too long ends; the program goes on, and its late answer is not taken for another.
    McpServer hurried = server;
    hurried.timeout_seconds = 1;
    CHECK(said([&] { mcp::call(hurried, "slow", {{"ms", 1400}}); }) == "talk did not answer tools/call within 1 seconds.");
    usleep(700 * 1000);
    CHECK(about(hurried)["pid"] == pid);
    const CancelToken stop = make_cancel();
    std::thread stopper([&] { usleep(300 * 1000); stop->store(true); });
    bool stopped = false;
    try {
        mcp::call(server, "slow", {{"ms", 3000}}, stop);
    } catch (const Cancelled&) {
        stopped = true;
    }
    stopper.join();
    CHECK(stopped);
    usleep(300 * 1000);
    CHECK(about(server)["pid"] == pid);
    // One that says nothing any more is started again on the next call.
    CHECK(said([&] { mcp::call(hurried, "hang", json::object()); }).find("within 1 seconds") != std::string::npos);
    CHECK(about(hurried)["pid"] != pid);
    for (int i = 0; i < 50 && runs(pid); i++) usleep(100 * 1000);
    CHECK(!runs(pid));

    // The call during which a program ends is not sent again; the next one starts the program again, once.
    first = odd.starts();
    CHECK(said([&] { mcp::call(server, "die", json::object()); }) == "talk stopped before answering tools/call." && odd.starts() == first);
    CHECK(about(server)["calls"] == 1 && odd.starts() == first + 1);
    mcp::call(server, "last", json::object());
    usleep(400 * 1000);
    CHECK(about(server)["calls"] == 1 && odd.starts() == first + 2);

    // One that takes long to start, as npx does the first time, goes on starting.
    McpServer slow = odd.server("slow", {{"ODD_WAIT", "1500"}});
    slow.timeout_seconds = 1;
    first = odd.starts();
    CHECK(said([&] { about(slow); }) == "slow is still starting. Try again in a moment.");
    usleep(900 * 1000);
    CHECK(about(slow)["calls"] == 1 && odd.starts() == first + 1);
    McpServer none = odd.server("none");
    none.executable = "/bin/true";
    CHECK(said([&] { about(none); }) == "none stopped before answering initialize.");

    // The agent sees a tool's own error as that step's result.
    mcp::save({server}, odd.box.home);
    SessionStore store(odd.box.home);
    Session session = store.create(Workspace(odd.box.project.string()).root(), Permission::Auto);
    ScriptedModel model;
    model.replies = {call("mcp_call", {{"server", "talk"}, {"tool", "fail"}, {"arguments_json", "{\"page\":\"north\"}"}}), say("No such page.")};
    Agent(store, model, [](const ApprovalRequest&) { return true; }, [](const AgentEvent&) {}).run(session, "Look it up");
    CHECK(session.activities.back().state == "failed" && session.activities.back().result.find("There is no page named north") != std::string::npos);
}

static void test_mcp_over_http() {
    using namespace mcp_servers;
    setenv("MASON_CHECK_WORD", "from the environment", 1);
    struct Seen { std::string verb, method, head; json body; };
    std::mutex lock;
    std::vector<Seen> seen;
    std::string version = "2025-06-18", refusal;
    int call_id = 0, asked = 0;
    FakeHttp http(nullptr, [&](const std::string& request) -> std::tuple<int, std::string, std::string> {
        const size_t head_end = request.find("\r\n\r\n");
        const std::string head = to_lower(request.substr(0, head_end)), verb = request.substr(0, request.find(' '));
        const json body = json::parse(request.substr(head_end + 4), nullptr, false);
        const std::string method = body.is_object() ? body.value("method", "") : "";
        std::lock_guard<std::mutex> hold(lock);
        seen.push_back({verb, method, head, body});
        const std::string stream = "Content-Type: text/event-stream\r\n";
        const int id = body.is_object() && body.contains("id") && body["id"].is_number() ? body["id"].get<int>() : 0;
        auto result = [](int number, const json& value) { return json{{"jsonrpc", "2.0"}, {"id", number}, {"result", value}}.dump(); };
        auto words = [](const std::string& said, bool failed = false) { json value = {{"content", {{{"type", "text"}, {"text", said}}}}}; if (failed) value["isError"] = true; return value; };
        if (verb == "DELETE" || (verb == "POST" && (!id || method.empty()))) return {202, "", ""};
        if (verb == "GET") {
            // Asked again from the last event: one more empty turn, then the answer with the server's own request before it.
            if (++asked == 1) return {200, "id: e2\nretry: 100\ndata:\n\n", stream};
            return {200, "id: e3\ndata: {\"jsonrpc\":\"2.0\",\"id\":\"own\",\"method\":\"ping\"}\n\nid: e4\ndata: " + result(call_id, words("in the end")) + "\n\n", stream};
        }
        if (method == "initialize") {
            if (!refusal.empty()) return {400, refusal, ""};
            return {200, result(id, {{"protocolVersion", version}, {"capabilities", json::object()}}), "Mcp-Session-Id: s1\r\n"};
        }
        call_id = id;
        const std::string tool = body["params"]["name"].get<std::string>();
        if (tool == "fail") return {200, result(id, words("no such page", true)), ""};
        if (tool == "refuse") return {400, R"({"jsonrpc":"2.0","id":null,"error":{"code":-32602,"message":"page must be a number"}})", ""};
        if (tool == "big") return {200, "data: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{\"data\":\"" + std::string(1200000, 'y') + "\"}}\r\n\r\ndata: " + result(id, words("small")) + "\r\n\r\n", stream};
        if (tool == "die") return {200, "data: {\"jsonrpc\"", stream + "Content-Length: 900\r\n"};
        return {200, "id: e1\nretry: 100\ndata:\n\n", stream};
    });
    McpServer server;
    server.name = "web";
    server.endpoint = http.url() + "mcp";
    server.tools = kTools;
    server.headers = {{"X-Key", "${MASON_CHECK_WORD}"}};
    CHECK(text(mcp::call(server, "about", json::object()).text) == "in the end");
    {
        std::lock_guard<std::mutex> hold(lock);
        std::vector<std::string> resumed;
        for (const Seen& one : seen) {
            if (one.verb == "GET") resumed.push_back(one.head);
            CHECK(one.head.find("x-key: from the environment") != std::string::npos);
            CHECK((one.head.find("mcp-protocol-version: 2025-06-18") != std::string::npos) == (one.method != "initialize"));
        }
        CHECK(resumed.size() == 2 && resumed[0].find("last-event-id: e1") != std::string::npos && resumed[1].find("last-event-id: e2") != std::string::npos && resumed[1].find("mcp-session-id: s1") != std::string::npos);
        CHECK(std::any_of(seen.begin(), seen.end(), [](const Seen& one) { return one.verb == "POST" && one.method.empty() && one.body["id"] == "own" && one.body.contains("result"); }));  // its ping is answered
        CHECK(seen.back().verb == "DELETE" && seen.back().head.find("mcp-session-id: s1") != std::string::npos);
    }
    const mcp::Result failed = mcp::call(server, "fail", json::object());
    CHECK(failed.failed && text(failed.text) == "no such page");
    CHECK(said([&] { mcp::call(server, "refuse", json::object()); }) == "web answered with an error: page must be a number");
    CHECK(text(mcp::call(server, "big", json::object()).text) == "small");  // only the answer has a size limit, not what comes before it
    const std::string broken = said([&] { mcp::call(server, "die", json::object()); });
    CHECK(broken == "web stopped before answering tools/call.");
    { std::lock_guard<std::mutex> hold(lock); version = "2099-01-01"; }
    CHECK(said([&] { mcp::call(server, "fail", json::object()); }) == "This server speaks a version of MCP that Mason doesn't know (2099-01-01).");
    { std::lock_guard<std::mutex> hold(lock); refusal = R"({"jsonrpc":"2.0","id":1,"error":{"code":-32022,"message":"Unsupported protocol version","data":{"supported":["2026-07-28"],"requested":"2025-11-25"}}})"; }
    CHECK(said([&] { mcp::call(server, "fail", json::object()); }) == "This server speaks a version of MCP that Mason doesn't know (2026-07-28).");
    McpServer gone = server;
    gone.name = "gone";
    gone.endpoint = "http://127.0.0.1:9/mcp";
    CHECK(said([&] { mcp::call(gone, "about", json::object()); }) == "gone could not be reached.");
    unsetenv("MASON_CHECK_WORD");
}

static void test_mcp_import() {
    using namespace mcp_servers;
    OddServer odd;
    const std::string project = odd.box.project.string();
    const fs::path home = odd.box.home;
    fs::create_directories(home);
    CHECK(mcp::import_project(project, home) == "This project has no .mcp.json.");
    odd.box.write(".mcp.json", "{ \"mcpServers\": ");
    CHECK(mcp::import_project(project, home) == "This project's .mcp.json can't be read.");
    odd.box.write("tools/own", "");
    odd.box.write("server.js", "");
    odd.box.write(".mcp.json", R"({"mcpServers":{
        "github":{"command":"odd-server","args":["-y","@example/github",8],"env":{"GITHUB_TOKEN":"ghp_secret","PORT":3000,"LEVEL":"${MASON_CHECK_LEVEL:-info}"},"cwd":"."},
        "bad":{"command":"no-such-program-here"},
        "own":{"command":"./tools/own"},
        "old":{"type":"sse","url":"https://example.com/sse"},
        "empty":{},
        "list":{"command":"cat","args":[["x"]]},
        "docs":{"type":"http","url":"https://docs.example.com/mcp","headers":{"Authorization":"Bearer ${DOCS_KEY}"}},
        "local":{"command":"cat","args":["server.js"]}
    }})");
    CHECK(mcp::importable(project, home) == std::vector<std::string>({"docs", "github", "local"}));
    const std::string said = mcp::import_project(project, home);
    CHECK(starts_with(said, "Registered docs, github, local from .mcp.json."));
    CHECK(said.find("\nAlso took over GITHUB_TOKEN and PORT. They are kept in Mason's data folder on this computer.\n") != std::string::npos);
    CHECK(said.find("\nDOCS_KEY and MASON_CHECK_LEVEL are read from your environment when the server starts.\n") != std::string::npos && said.find("ghp_secret") == std::string::npos);
    for (const char* left_out : {"bad (no-such-program-here was not found on this computer)", "own (./tools/own is a program of this project, so add the server yourself with the program's full path)",
                                 "old (Mason doesn't know its connection type, sse)", "empty (it names no program and no address)", "list (one of its arguments is not text)",
                                 "Mason doesn't use these settings of github: cwd.", "The argument server.js of local is a file in this project. Give its full path, or the server won't find it."}) CHECK(said.find(left_out) != std::string::npos);
    std::vector<McpServer> servers = mcp::all(home);
    const McpServer github = *std::find_if(servers.begin(), servers.end(), [](const McpServer& item) { return item.name == "github"; });
    CHECK(github.executable == (odd.bin / "odd-server").string() && github.arguments == std::vector<std::string>({"-y", "@example/github", "8"}));
    CHECK(github.env.at("GITHUB_TOKEN") == "ghp_secret" && github.env.at("PORT") == "3000" && github.env.at("LEVEL") == "${MASON_CHECK_LEVEL:-info}");
    CHECK(starts_with(mcp::import_project(project, home), "Not registered: "));
    json many = json::object();
    for (int i = 10; i < 25; i++) many["n" + std::to_string(i)] = {{"command", "cat"}};
    odd.box.write(".mcp.json", json{{"mcpServers", many}}.dump());
    CHECK(mcp::import_project(project, home).find("n23 (Mason keeps at most 16 servers)") != std::string::npos && mcp::all(home).size() == 16);

    // What 2.38.2 saved still counts, and what this version saves without variables reads the same there.
    McpServer plain;
    plain.name = "plain";
    plain.executable = "/bin/cat";
    plain.arguments = {"-u"};
    mcp::save({plain}, home);
    CHECK(read_file(home / "mcp-servers.json").find("Env") == std::string::npos);
    uint64_t hash = 1469598103934665603ULL;
    for (unsigned char c : std::string("/bin/cat\x1f-u")) { hash ^= c; hash *= 1099511628211ULL; }
    std::ostringstream number;
    number << std::hex << std::setw(16) << std::setfill('0') << hash;
    std::ofstream(home / "mcp-started.json") << json{{"plain", number.str()}}.dump();
    CHECK(mcp::start_approved(plain, home));
    McpServer keyed = plain;
    keyed.env = {{"A", "b"}};
    CHECK(!mcp::start_approved(keyed, home));  // new variables ask again
    // A program that is gone stops its own server only.
    McpServer gone = plain;
    gone.name = "gone";
    gone.executable = (odd.bin / "gone").string();
    fs::copy_file("/bin/cat", gone.executable);
    mcp::save({plain, gone}, home);
    fs::remove(gone.executable);
    plain.tools = {"about"};
    mcp::save({plain, gone}, home);
    CHECK(mcp::all(home)[0].tools.size() == 1 && mcp::enabled(home).size() == 1);
    gone.tools = {"about"};
    CHECK_THROWS(mcp::save({plain, gone}, home));  // a change to itself is still checked

    const mcp::Environment typed = mcp::parse_environment("A=1\n\n B = two words \nURL=https://x/?a=b");
    CHECK(typed == mcp::Environment({{"A", "1"}, {"B", "two words"}, {"URL", "https://x/?a=b"}}));
    CHECK(mcp_servers::said([] { mcp::parse_environment("no value"); }) == "Write each variable as NAME=value.");
    CHECK(mcp::command_words(R"(a "b c" 'd e' f\ g "h\"i" "" C:\x)") == std::vector<std::string>({"a", "b c", "d e", "f g", "h\"i", "", "C:x"}));
    const McpServer entered = mcp::typed(mcp::command_words("gh --env TOKEN=${GH_TOKEN} -e \"NOTE=two words\" odd-server -y \"a b\" --env X=1"));
    CHECK(entered.name == "gh" && ends_with(entered.executable, "/odd-server") && entered.arguments == std::vector<std::string>({"-y", "a b", "--env", "X=1"}));
    CHECK(entered.env == std::map<std::string, std::string>({{"NOTE", "two words"}, {"TOKEN", "${GH_TOKEN}"}}));
    CHECK(mcp::typed({"web", "https://example.com/mcp"}).endpoint == "https://example.com/mcp");
    CHECK(mcp_servers::said([] { mcp::typed({"gh", "no-such-program-here"}); }) == "no-such-program-here was not found on this computer.");
}
